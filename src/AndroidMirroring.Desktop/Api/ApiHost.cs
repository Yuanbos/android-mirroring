using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AndroidMirroring.Desktop;

internal sealed class ApiRequestException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

internal sealed partial class ApiHost : IAsyncDisposable
{
    private const int MultipartOverheadBytes = 65_536;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly LocalDatabase _database;
    private readonly DeviceRegistry _devices;
    private readonly AdbClient _adb;
    private readonly DeviceOperationQueue _operations;
    private readonly ApiCallbackDispatcher _callbacks;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Lock _admission = new();
    private int _requestCount;
    private int _uploadCount;
    private int _streamCount;
    private readonly SemaphoreSlim _downloads = new(4, 4);
    private readonly SemaphoreSlim _deviceProbe = new(1, 1);
    private readonly CancellationTokenSource _toolchainStop = new();
    private Task _toolchainRefresh = Task.CompletedTask;
    private (string Java, string BuildTools)? _toolchainConfiguration;
    private HashSet<string>? _connectedEndpoints;
    private DateTimeOffset _deviceProbeAt;
    private WebApplication? _server;
    private X509Certificate2? _certificate;
    private volatile ApiServerSettings? _activeSettings;
    private volatile bool _acceptingRequests;
    private volatile bool _preparingDataReset;
    private bool _disposed;

    public ApiStore Store { get; }
    public ApiBatchService Batches { get; }
    internal ApiAdbTaskService AdbTasks { get; }
    internal ApkToolchain ApkToolchain { get; }
    internal bool HasAcceptedApkSdkLicense =>
        _database.LoadApkSdkLicenseVersion() == ApkToolchain.SdkLicenseVersion;
    public bool IsRunning => Volatile.Read(ref _server) != null;
    public string Status { get; private set; } = "已停用";
    internal ApiAdbResources AdbResources { get; }

    public ApiHost(LocalDatabase database, DeviceRegistry devices, AdbClient adb, DeviceOperationQueue operations,
        System.Net.Http.HttpMessageHandler? callbackHandler = null)
    {
        _database = database;
        _devices = devices;
        _adb = adb;
        _operations = operations;
        Store = new ApiStore(database);
        ApkToolchain = new ApkToolchain(database);
        _callbacks = new ApiCallbackDispatcher(Store, callbackHandler);
        Batches = new ApiBatchService(database, devices, adb, operations, Store, Store.LoadSettings, ApkToolchain, _callbacks);
        AdbResources = new ApiAdbResources(database, adb, Store);
        AdbTasks = new ApiAdbTaskService(database, adb, operations, Store, AdbResources, _callbacks);
    }

    internal void AcceptApkSdkLicense() => _database.SaveApkSdkLicenseVersion(ApkToolchain.SdkLicenseVersion);

    internal void PrepareDataReset()
    {
        if (!_lifecycle.Wait(0))
            throw new InvalidOperationException("API 服务正在切换，请稍后重试。");

        // 先挡住新请求，再检查已经取得执行许可的请求和安装批次。
        try
        {
            lock (_admission)
            {
                _preparingDataReset = true;
                if (_requestCount != 0 || _streamCount != 0)
                    throw new InvalidOperationException("API 请求或设备任务正在处理，请等待完成后重试。");
            }
            if (Batches.HasActiveInstallBatches() || AdbTasks.HasActiveTasks())
                throw new InvalidOperationException("API 请求或设备任务正在处理，请等待完成后重试。");
        }
        catch
        {
            _preparingDataReset = false;
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StartConfiguredAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _preparingDataReset || _server != null)
                return;
            var settings = Store.LoadSettings();
            if (!settings.Enabled)
                return;
            try
            {
                if (settings.WireGuardBinding?.LocalAddress == settings.ListenAddress)
                    await WireGuardApiBinding.WaitForLocalAddressAsync(settings.ListenAddress, _toolchainStop.Token)
                        .ConfigureAwait(false);
                await StartServerAsync(settings).ConfigureAwait(false);
                _callbacks.Start();
                Batches.Start();
                AdbTasks.Start();
                _acceptingRequests = true;
                ScheduleToolchainCheck(settings);
            }
            catch (Exception error)
            {
                await StopServerAsync().ConfigureAwait(false);
                Status = $"启动失败：{error.Message}";
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task ApplySettingsAsync(ApiServerSettings settings)
    {
        settings = settings with { EnabledAdbCommands = ApiStore.NormalizeAdbCommands(settings.EnabledAdbCommands) };
        ValidateSettings(settings);
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_preparingDataReset)
                throw new InvalidOperationException("本地数据正在初始化。");
            var saved = Store.LoadSettings();
            var previous = _activeSettings;
            if (!settings.Enabled)
            {
                Store.SaveSettings(settings);
                await StopServerAsync().ConfigureAwait(false);
                _toolchainConfiguration = null;
                return;
            }
            if (settings.HttpsPort != null)
            {
                using var candidate = ApiCertificates.Load(settings.CertificateThumbprint, settings.CertificateHost);
            }
            if (previous != null && !ListenerSettingsChanged(previous, settings))
            {
                Store.SaveSettings(settings);
                SetActiveSettings(settings);
                ScheduleToolchainCheck(settings);
                return;
            }

            await StopServerAsync().ConfigureAwait(false);
            try
            {
                if (settings.Enabled)
                    await StartServerAsync(settings).ConfigureAwait(false);
                Store.SaveSettings(settings);
                if (settings.Enabled)
                {
                    _callbacks.Start();
                    Batches.Start();
                    AdbTasks.Start();
                }
                _acceptingRequests = true;
                ScheduleToolchainCheck(settings);
            }
            catch
            {
                await StopServerAsync().ConfigureAwait(false);
                Store.SaveSettings(saved);
                if (previous != null)
                {
                    try
                    {
                        await StartServerAsync(previous).ConfigureAwait(false);
                        _acceptingRequests = true;
                    }
                    catch (Exception error)
                    {
                        Status = $"恢复原监听失败：{error.Message}";
                    }
                }
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal async Task SaveAdbCommandSettingsAsync(string[] commands)
    {
        var normalized = ApiStore.NormalizeAdbCommands(commands);
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_preparingDataReset)
                throw new InvalidOperationException("本地数据正在初始化。");

            var saved = Store.LoadSettings();
            Store.SaveSettings(saved with { EnabledAdbCommands = normalized });
            if (_activeSettings is { } active)
                SetActiveSettings(active with { EnabledAdbCommands = normalized });
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private void ScheduleToolchainCheck(ApiServerSettings settings)
    {
        var configuration = (settings.JavaPath, settings.AndroidBuildToolsPath);
        if (_toolchainConfiguration == configuration)
            return;
        _toolchainConfiguration = configuration;
        var check = Task.Run(async () =>
        {
            try
            {
                await ApkToolchain.CheckAsync(settings, installMissing: true, sdkLicenseAccepted: HasAcceptedApkSdkLicense,
                    cancellationToken: _toolchainStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_toolchainStop.IsCancellationRequested) { }
            catch (Exception error)
            {
                Trace.TraceError("APK 验签环境检测失败：{0}", error.GetType().Name);
            }
        });
        _toolchainRefresh = _toolchainRefresh.IsCompleted ? check : Task.WhenAll(_toolchainRefresh, check);
    }

    internal static bool ListenerSettingsChanged(ApiServerSettings first, ApiServerSettings second) =>
        first.ListenAddress != second.ListenAddress || first.HttpPort != second.HttpPort ||
        first.HttpsPort != second.HttpsPort || first.CertificateThumbprint != second.CertificateThumbprint ||
        first.TrustedProxyAddress != second.TrustedProxyAddress ||
        first.RequestHeadersTimeoutSeconds != second.RequestHeadersTimeoutSeconds ||
        first.KeepAliveTimeoutSeconds != second.KeepAliveTimeoutSeconds;

    private void SetActiveSettings(ApiServerSettings? settings)
    {
        lock (_admission)
            _activeSettings = settings;
    }

    private bool TryReserve(ref int active, Func<ApiServerSettings, int> limit, out ApiServerSettings? settings)
    {
        lock (_admission)
        {
            settings = _acceptingRequests && !_preparingDataReset ? _activeSettings : null;
            // 调低配额只影响下一次领取，正在处理的请求仍释放原先的计数。
            if (settings == null || active >= limit(settings))
                return false;
            active++;
            return true;
        }
    }

    private void Release(ref int active)
    {
        lock (_admission)
            active--;
    }

    internal static void ValidateSettings(ApiServerSettings settings)
    {
        if (!IPAddress.TryParse(settings.ListenAddress, out var listen) || !IsSpecificAddress(listen))
            throw new ArgumentException("监听地址应为本机的具体 IP，默认使用 127.0.0.1。");
        if (settings.HttpPort is < 1 or > 65_535 || settings.HttpsPort is < 1 or > 65_535 ||
            settings.HttpPort != null && settings.HttpPort == settings.HttpsPort)
            throw new ArgumentException("HTTP 与 HTTPS 端口应为不同的 1 至 65535 的整数。");
        if (settings.Enabled && settings.HttpPort == null && settings.HttpsPort == null)
            throw new ArgumentException("请至少设置一个监听端口。");
        if (settings.MaxApkSizeMiB <= 0)
            throw new ArgumentException("单文件大小上限必须为正整数，单位为 MiB。");
        if (settings.HttpsPort != null)
        {
            if (string.IsNullOrWhiteSpace(settings.CertificateThumbprint))
                throw new ArgumentException("启用本机 HTTPS 监听前，请选择、生成或导入 Windows 证书。");
            ApiCertificates.NormalizeHost(settings.CertificateHost);
        }
        if (!string.IsNullOrWhiteSpace(settings.TrustedProxyAddress) &&
            (!IPAddress.TryParse(settings.TrustedProxyAddress, out var proxy) || !IsSpecificAddress(proxy)))
            throw new ArgumentException("受信任网关应为明确的 IP，例如网关的 WireGuard 地址。");
        if (!string.IsNullOrWhiteSpace(settings.PublicUrl) &&
            (!Uri.TryCreate(settings.PublicUrl, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Query.Length != 0 ||
                url.Fragment.Length != 0 || url.AbsolutePath != "/"))
            throw new ArgumentException("公网地址应为 HTTPS 根地址，例如 https://mirror-api.example.com。");

        Range(settings.RequestConcurrency, "普通请求并发", 128);
        Range(settings.UploadConcurrency, "上传并发", 8);
        Range(settings.InstantStreamConcurrency, "即时 ADB SSE 连接数", 64);
        Range(settings.MaxJsonBodyKiB, "JSON 请求体上限（KiB）", 1024);
        Range(settings.RequestHeadersTimeoutSeconds, "请求头超时（秒）", 120);
        Range(settings.KeepAliveTimeoutSeconds, "空闲连接超时（秒）", 3600);
        Range(settings.CallbackConnectTimeoutSeconds, "回调连接超时（秒）", 120);
        Range(settings.CallbackTimeoutSeconds, "回调总超时（秒）", 300);
        if (settings.CallbackConnectTimeoutSeconds > settings.CallbackTimeoutSeconds)
            throw new ArgumentException("回调连接超时不能大于总超时。");
        Range(settings.CallbackConcurrency, "回调投递并发", 32);
        Range(settings.CallbackResponseKiB, "回调响应记录上限（KiB）", 256);
        Range(settings.CallbackQueueLimit, "待投递队列上限", 50_000);
        Range(settings.RequestLogLimit, "请求日志保留条数", 50_000);
        Range(settings.CallbackLogLimit, "已结束回调日志保留条数", 50_000);
        Range(settings.LogContentKiB, "单段日志内容上限（KiB）", 256);

        static void Range(int value, string field, int maximum)
        {
            if (value < 1 || value > maximum)
                throw new ArgumentException($"「{field}」应为 1 至 {maximum} 的整数。");
        }
    }

    private static bool IsSpecificAddress(IPAddress address) => !address.Equals(IPAddress.Any) &&
        !address.Equals(IPAddress.IPv6Any) && !address.Equals(IPAddress.Broadcast) &&
        !address.IsIPv6Multicast && !(address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            address.GetAddressBytes()[0] is >= 224);

    private async Task StartServerAsync(ApiServerSettings settings)
    {
        ValidateSettings(settings);
        var address = IPAddress.Parse(settings.ListenAddress);
        var trustedProxy = IPAddress.TryParse(settings.TrustedProxyAddress, out var parsedProxy) ? Normalize(parsedProxy) : null;
        var certificate = settings.HttpsPort == null ? null :
            ApiCertificates.Load(settings.CertificateThumbprint, settings.CertificateHost);
        WebApplication? app = null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production
            });
            builder.Configuration["ForwardedHeaders_Enabled"] = "false";
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Configure(new ConfigurationBuilder().Build());
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = settings.MaxApkBytes + MultipartOverheadBytes;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(settings.RequestHeadersTimeoutSeconds);
                options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(settings.KeepAliveTimeoutSeconds);
                if (settings.HttpPort is { } http)
                    options.Listen(address, http);
                if (settings.HttpsPort is { } https)
                    options.Listen(address, https, endpoint => endpoint.UseHttps(certificate!));
            });
            app = builder.Build();
            MapV3Routes(app, trustedProxy);
            await app.StartAsync().ConfigureAwait(false);
            _certificate = certificate;
            SetActiveSettings(settings);
            Volatile.Write(ref _server, app);
            Status = "已启用";
        }
        catch
        {
            if (app != null)
                await app.DisposeAsync().ConfigureAwait(false);
            certificate?.Dispose();
            throw;
        }
    }

    private async Task StopServerAsync()
    {
        _acceptingRequests = false;
        var server = Interlocked.Exchange(ref _server, null);
        SetActiveSettings(null);
        Status = "已停用";
        if (server != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await server.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
            }
            finally
            {
                await server.DisposeAsync().ConfigureAwait(false);
                _certificate?.Dispose();
                _certificate = null;
            }
        }
    }

    private async Task<ApiReply> ListDevicesAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context)
    {
        string? group = ReadGroup(context.Request);
        if (group != null)
            audit.Parameters = new { group };
        var devices = _devices.List().Where(key.AllowsDevice)
            .Where(device => group == null || string.Equals(device.Group, group, StringComparison.Ordinal)).ToArray();
        var endpoints = devices.Any(device => device.IsEnabled)
            ? await ReadConnectedEndpointsAsync(context.RequestAborted).ConfigureAwait(false) : null;
        var priorities = Store.LoadSettings().ExecutorPriorityDeviceIds ?? [];
        return new ApiReply(new
        {
            devices = devices.Select(device => new
            {
                deviceId = device.Id, device.Name, device.Group, enabled = device.IsEnabled,
                connectionStatus = !device.IsEnabled ? "disabled" : endpoints == null ? "unknown" :
                    endpoints.Contains(device.WiredEndpoint ?? "") || endpoints.Contains(device.WifiEndpoint ?? "")
                        ? "online" : "offline",
                executorPriority = priorities.Contains(device.Id, StringComparer.Ordinal),
                pendingConfirmation = _operations.HasPending(device.Id)
            }).ToArray()
        });
    }

    private Task<ApiReply> ListApksAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context)
    {
        var (limit, offset) = Page(context.Request);
        audit.Parameters = new { limit, offset };
        return Reply(new { items = Batches.ListApks(key, limit, offset), limit, offset });
    }

    private Task<ApiReply> GetApkAsync(RequestAudit _, ApiKeyInfo key, HttpContext context) =>
        Reply(Batches.GetApk(RouteId(context, "apkId"), key));

    private async Task<HashSet<string>?> ReadConnectedEndpointsAsync(CancellationToken token)
    {
        await _deviceProbe.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow - _deviceProbeAt < TimeSpan.FromSeconds(3))
                return _connectedEndpoints;
            try
            {
                var discovered = await _adb.DiscoverAsync(token).ConfigureAwait(false);
                _connectedEndpoints = discovered.Where(device => device.IsConnected)
                    .Select(device => device.Endpoint).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is InvalidOperationException or DeviceCommandInterruptedException or IOException)
            {
                _connectedEndpoints = null;
            }
            _deviceProbeAt = DateTimeOffset.UtcNow;
            return _connectedEndpoints;
        }
        finally
        {
            _deviceProbe.Release();
        }
    }

    private async Task<ApiReply> UploadApkAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context)
    {
        if (!context.Request.HasFormContentType ||
            context.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
            throw new ApiRequestException(400, "INVALID_UPLOAD", "请使用 multipart/form-data 的 file 字段上传 APK。");

        var settings = audit.Settings!;
        long requestLimit = settings.MaxApkBytes + MultipartOverheadBytes;
        audit.Parameters = new { contentLengthBytes = context.Request.ContentLength, settings.MaxApkSizeMiB };
        if (context.Request.ContentLength > requestLimit)
            throw ApkArtifactService.ApkTooLarge(settings.MaxApkSizeMiB);
        var tools = ApkToolchain.RequireReady(settings);

        if (!TryReserve(ref _uploadCount, static config => config.UploadConcurrency, out _))
            throw new ApiRequestException(429, "UPLOAD_BUSY", "当前上传较多，请稍后重试。");
        try
        {
            var file = await ReadUploadFileAsync(context, requestLimit).ConfigureAwait(false);
            audit.Parameters = new { fileName = Path.GetFileName(file.FileName), sizeBytes = file.Length, settings.MaxApkSizeMiB };
            if (file.Length > settings.MaxApkBytes)
                throw ApkArtifactService.ApkTooLarge(settings.MaxApkSizeMiB);
            await using var stream = file.OpenReadStream();
            var (apk, alreadyUploaded) = await Batches.UploadApkAsync(key, stream, file.FileName, settings.MaxApkSizeMiB,
                context.RequestAborted, tools).ConfigureAwait(false);
            var location = $"{V3}/apks/{apk.ApkId}";
            return alreadyUploaded
                ? new ApiReply(apk with { AlreadyUploaded = true, Message = "该版本 APK 已上传。" }, 200, location)
                : new ApiReply(apk, 201, location);
        }
        catch (BadHttpRequestException error) when (error.StatusCode == 413)
        {
            throw ApkArtifactService.ApkTooLarge(settings.MaxApkSizeMiB);
        }
        finally
        {
            Release(ref _uploadCount);
        }
    }

    private static async Task<IFormFile> ReadUploadFileAsync(HttpContext context, long limit)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = limit;
        context.Features.Set<IFormFeature>(new FormFeature(context.Request, new FormOptions
        {
            MultipartBodyLengthLimit = limit,
            ValueCountLimit = 1,
            ValueLengthLimit = 1_024
        }));
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        if (form.Files.Count != 1 || form.Count != 0 || form.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ApiRequestException(400, "INVALID_UPLOAD", "请通过 file 字段上传一个非空文件。");
        return file;
    }

    private static string ReadIdempotencyKey(HttpRequest request) =>
        request.Headers.TryGetValue("Idempotency-Key", out var values) && values.Count == 1 &&
        values[0] is { Length: > 0 and <= 128 } idempotencyKey &&
        idempotencyKey.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? idempotencyKey
            : throw new ApiRequestException(400, "IDEMPOTENCY_KEY_REQUIRED", "请提供有效的 Idempotency-Key。");

    private async Task DispatchAsync(HttpContext context, IPAddress? trustedProxy, ApiPermission permission,
        Func<RequestAudit, ApiKeyInfo, HttpContext, Task<ApiReply>> action, bool stream = false)
    {
        var started = Stopwatch.GetTimestamp();
        var timestamp = DateTimeOffset.UtcNow;
        var (clientIp, isHttps) = ReadConnection(context, trustedProxy);
        string? token = null;
        ApiKeyInfo? key = null;
        ApiReply reply;
        bool reserved = TryReserve(ref _requestCount, static config => config.RequestConcurrency, out var settings);
        var audit = new RequestAudit(Guid.NewGuid().ToString("N"), settings);
        bool streamReserved = false;
        try
        {
            if (settings == null)
                throw new ApiRequestException(503, "SERVICE_UNAVAILABLE", "API 服务暂不可用。");
            if (!reserved)
                throw new ApiRequestException(429, "TOO_MANY_REQUESTS", "请求过多，请稍后重试。");
            var header = context.Request.Headers.Authorization;
            if (header.Count == 1 && header[0] is { Length: > 7 and <= 256 } authorization &&
                authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                token = authorization[7..];
                key = Store.Authenticate(token);
            }
            if (key?.IsActive != true)
                throw new ApiRequestException(401, "UNAUTHORIZED", "API Key 无效、已停用或已过期。");
            if (key.Policy.HttpsOnly && !isHttps)
                throw new ApiRequestException(403, "HTTPS_REQUIRED", "此 API Key 仅允许 HTTPS。");
            if (permission != ApiPermission.None && !key.HasPermission(permission))
                throw new ApiRequestException(403, "FORBIDDEN", "此 API Key 无权调用该接口。");
            if (stream && key.Policy.InstantAdbCommands is not { Length: > 0 })
                throw new ApiRequestException(403, "FORBIDDEN", "此 API Key 无权执行即时 ADB 命令。");
            if (stream && !(streamReserved = TryReserve(ref _streamCount, static config => config.InstantStreamConcurrency, out _)))
                throw new ApiRequestException(429, "STREAM_BUSY", "当前结果流连接较多，请稍后重试。");
            reply = await action(audit, key, context).ConfigureAwait(false);
        }
        catch (ApiRequestException error)
        {
            reply = new ApiReply(new { code = error.Code.ToUpperInvariant(), message = error.Message }, error.StatusCode);
        }
        catch (BadHttpRequestException error)
        {
            reply = new ApiReply(new { code = "INVALID_REQUEST", message = "请求内容无法读取或超出大小限制。" }, error.StatusCode);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            reply = new ApiReply(new { code = "INVALID_REQUEST", message = "请求内容格式错误或超出限制。" }, 400);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            reply = new ApiReply(new { code = "CLIENT_DISCONNECTED", message = "调用方已断开连接。" }, 499);
        }
        catch (Exception error)
        {
            Trace.TraceError("API 请求 {0} 失败：{1}", audit.Id, error.GetType().Name);
            reply = new ApiReply(new { code = "INTERNAL_ERROR", message = "处理请求时发生内部错误。" }, 500);
        }
        var download = reply.Body as AdbFileDownload;
        try
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            context.Response.StatusCode = reply.StatusCode;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Request-Id"] = audit.Id;
            if (reply.StatusCode == 401)
                context.Response.Headers.WWWAuthenticate = "Bearer";
            if (reply.Location != null)
                context.Response.Headers.Location = reply.Location;
            if ((reply.StatusCode is 429 or 503) && context.Request.Path.StartsWithSegments(V3))
                context.Response.Headers.RetryAfter = "1";
            if (reply.StreamTaskId is { } taskId)
            {
                // 流观察者仅占用独立连接配额，不占短请求槽或设备执行槽。
                Release(ref _requestCount);
                reserved = false;
                await ObserveAdbTaskAsync(context, audit, token!, key!.ActivationVersion, isHttps, taskId, reply.Body)
                    .ConfigureAwait(false);
            }
            else if (download != null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                context.Response.ContentType = download.File.ContentType;
                context.Response.ContentLength = download.File.SizeBytes;
                var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
                disposition.SetHttpFileName(download.File.FileName);
                context.Response.Headers.ContentDisposition = disposition.ToString();
                await download.Stream.CopyToAsync(context.Response.Body, deadline.Token).ConfigureAwait(false);
            }
            else
            {
                await context.Response.WriteAsJsonAsync(reply.Body, JsonOptions, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException)
        {
            if ((reply.StreamTaskId != null || download != null) && !context.RequestAborted.IsCancellationRequested)
                context.Abort();
            reply = new ApiReply(new { code = "CLIENT_DISCONNECTED", responseStatus = reply.StatusCode }, 499);
        }
        catch (Exception error) when (reply.StreamTaskId != null)
        {
            Trace.TraceError("API 结果流 {0} 失败：{1}", audit.Id, error.GetType().Name);
            context.Abort();
            reply = new ApiReply(new { code = "STREAM_INTERRUPTED", responseStatus = reply.StatusCode }, 500);
        }
        finally
        {
            try
            {
                if (download != null)
                {
                    try { download.Stream.Dispose(); }
                    finally { _downloads.Release(); }
                }
                // 日志仅记录选定的参数和上传元数据。认证头和文件内容不进入日志。
                int maxLogBytes = settings?.LogContentKiB * 1024 ?? 16_384;
                Store.AddRequestLog(new ApiRequestLog(audit.Id, timestamp, key?.Id, key?.Policy.Name, key?.Suffix,
                    clientIp, context.Request.Method, AuditPath(context), reply.StatusCode,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    ApiLogPayload.Format(audit.Parameters, maxLogBytes), ApiLogPayload.Format(audit.Response ?? reply.Body, maxLogBytes), audit.BatchId));
            }
            catch (Exception error)
            {
                Trace.TraceError("API 请求 {0} 的日志写入失败：{1}", audit.Id, error.GetType().Name);
            }
            finally
            {
                if (reserved)
                    Release(ref _requestCount);
                if (streamReserved)
                    Release(ref _streamCount);
            }
        }
    }

    internal static (string ClientIp, bool IsHttps) ReadConnection(HttpContext context, IPAddress? trustedProxy)
    {
        var remote = Normalize(context.Connection.RemoteIpAddress);
        bool isHttps = context.Request.IsHttps;
        // 受信网关须覆盖转发头。只接受单个 IP 和协议，避免采纳外部请求夹带的链路。
        if (trustedProxy != null && remote?.Equals(Normalize(trustedProxy)) == true)
        {
            var forwardedFor = context.Request.Headers["X-Forwarded-For"];
            if (forwardedFor.Count == 1 && IPAddress.TryParse(forwardedFor[0], out var original))
                remote = Normalize(original);
            var forwardedProto = context.Request.Headers["X-Forwarded-Proto"];
            if (forwardedProto.Count == 1 && forwardedProto[0] is "http" or "https")
                isHttps = forwardedProto[0] == "https";
        }
        return (remote?.ToString() ?? "未知", isHttps);
    }

    private static IPAddress? Normalize(IPAddress? address) => address?.IsIPv4MappedToIPv6 == true
        ? address.MapToIPv4() : address;

    private static string AuditPath(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint || endpoint.RoutePattern.RawText is not { } route ||
            !route.StartsWith(V3 + "/", StringComparison.Ordinal))
            return "/未匹配路径";
        foreach (var parameter in endpoint.RoutePattern.Parameters)
        {
            var value = context.Request.RouteValues[parameter.Name]?.ToString();
            route = route.Replace("{" + parameter.Name + "}", IsIdentifier(value) ? value : "[已隐藏]",
                StringComparison.Ordinal);
        }
        return route;
    }

    private static async Task<T> ReadJsonAsync<T>(HttpContext context, RequestAudit audit)
    {
        if (!context.Request.HasJsonContentType())
            throw new ApiRequestException(415, "JSON_REQUIRED", "请使用 application/json。");
        int maxBytes = audit.Settings!.MaxJsonBodyKiB * 1024;
        if (context.Request.ContentLength > maxBytes)
            throw new ApiRequestException(413, "REQUEST_TOO_LARGE", "请求 JSON 超过大小限制。");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = maxBytes;
        return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, JsonOptions, context.RequestAborted)
            .ConfigureAwait(false) ?? throw new ApiRequestException(400, "INVALID_JSON", "请提供请求参数。");
    }

    private static (int Limit, int Offset) Page(HttpRequest request) =>
        (QueryNumber(request, "limit", 50, 1, 100), QueryNumber(request, "offset", 0, 0, 100_000));

    private static int QueryNumber(HttpRequest request, string name, int fallback, int min, int max)
    {
        if (!request.Query.TryGetValue(name, out var value))
            return fallback;
        if (value.Count == 1 && int.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
            parsed >= min && parsed <= max)
            return parsed;
        throw new ApiRequestException(400, "INVALID_QUERY", "分页参数超出允许范围。");
    }

    private static string? ReadGroup(HttpRequest request)
    {
        if (!request.Query.TryGetValue("group", out var group))
            return null;
        if (group.Count != 1 || group[0] is not { Length: >= 1 and <= 100 } value || value.Any(char.IsControl))
            throw new ApiRequestException(400, "INVALID_QUERY", "设备分组无效。");
        return value;
    }

    private static bool IsIdentifier(string? id) => id is { Length: >= 1 and <= 80 } &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string RouteId(HttpContext context, string name) =>
        context.Request.RouteValues[name]?.ToString() is { } id && IsIdentifier(id)
            ? id : throw new ApiRequestException(404, "NOT_FOUND", "记录不存在。");

    private static Task<ApiReply> Reply(object body, int status = 200) => Task.FromResult(new ApiReply(body, status));

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await _toolchainStop.CancelAsync().ConfigureAwait(false);
                await StopServerAsync().ConfigureAwait(false);
                await AdbTasks.DisposeAsync().ConfigureAwait(false);
                await Batches.DisposeAsync().ConfigureAwait(false);
                await _toolchainRefresh.ConfigureAwait(false);
            }
            finally
            {
                _toolchainStop.Dispose();
                await _callbacks.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private sealed record ApiReply(object Body, int StatusCode = 200, string? Location = null, string? StreamTaskId = null);
    private sealed record AdbFileDownload(Stream Stream, ApiAdbFile File);

    private sealed class RequestAudit(string id, ApiServerSettings? settings)
    {
        public string Id { get; } = id;
        public ApiServerSettings? Settings { get; } = settings;
        public object? Parameters { get; set; }
        public object? Response { get; set; }
        public string? BatchId { get; set; }
    }
}
