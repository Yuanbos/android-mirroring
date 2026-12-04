using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace AndroidMirroring.Desktop;

internal sealed class ApiCallbackDispatcher : IAsyncDisposable
{
    internal const string InstallEvent = "installation.batch.completed";
    private readonly ApiStore _store;
    private readonly HttpClient? _injectedClient;
    private HttpClient? _http;
    private int _connectTimeoutSeconds;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private Task? _worker;

    public ApiCallbackDispatcher(ApiStore store, HttpMessageHandler? handler = null)
    {
        _store = store;
        if (handler != null)
            _injectedClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private HttpClient ClientFor(int connectTimeoutSeconds)
    {
        if (_injectedClient is { } injected)
            return injected;
        if (_http is { } current && _connectTimeoutSeconds == connectTimeoutSeconds)
            return current;
        // 调度器等上一组投递结束才更换客户端，已发送的请求仍按原有超时完成。
        _http?.Dispose();
        _connectTimeoutSeconds = connectTimeoutSeconds;
        return _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = ConnectPublicAsync,
            ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutSeconds),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 16
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal void Start() => _worker ??= Task.Run(DispatchAsync);

    internal void Wake() => _wake.Writer.TryWrite(0);

    internal bool Queue(SqliteConnection connection, SqliteTransaction transaction, string callerId,
        string requestId, string taskId, string eventName, string status, ApiBatchCounts counts)
    {
        if (_store.FindCallbackKey(connection, transaction, callerId) is not { IsActive: true } key ||
            ParseEndpoint(key.Policy.CallbackUrl) is not { } uri)
            return false;

        var body = eventName == InstallEvent
            ? JsonSerializer.Serialize(new { @event = eventName, batchId = taskId, status, counts }, ApiLogPayload.JsonOptions)
            : JsonSerializer.Serialize(new { @event = eventName, taskId, status, counts }, ApiLogPayload.JsonOptions);
        return _store.QueueCallback(connection, transaction, new(requestId, DateTimeOffset.UtcNow, uri.AbsoluteUri, 1,
            "queued", null, body, null, taskId, callerId, key.ActivationVersion));
    }

    private async Task DispatchAsync()
    {
        var token = _stop.Token;
        bool recovered = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!recovered)
                    {
                        _store.RecoverCallbackLogs();
                        recovered = true;
                    }

                    var (settings, callbacks) = _store.ClaimCallbacks();
                    if (callbacks.Count == 0)
                        await _wake.Reader.ReadAsync(token).ConfigureAwait(false);
                    else
                    {
                        var client = ClientFor(settings.CallbackConnectTimeoutSeconds);
                        await Task.WhenAll(callbacks.Select(log => SendAsync(log, client, settings, token))).ConfigureAwait(false);
                    }
                }
                catch (SqliteException error)
                {
                    Trace.TraceWarning("回调数据库暂不可用：{0}", error.SqliteErrorCode);
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task SendAsync(ApiCallbackLog log, HttpClient client, ApiServerSettings settings, CancellationToken cancellationToken)
    {
        ApiCallbackLog result;
        try
        {
            result = await DeliverAsync(log, client, settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not SqliteException)
        {
            Trace.TraceWarning("任务 {0} 的回调未取得回执：{1}", log.BatchId, error.GetType().Name);
            result = log with
            {
                Status = "unconfirmed",
                ResponseJson = ApiLogPayload.Format(new { message = "投递未取得回执。请向接收方核实。" })
            };
        }
        _store.FinishCallback(result);
    }

    private async Task<ApiCallbackLog> DeliverAsync(ApiCallbackLog log, HttpClient client, ApiServerSettings settings,
        CancellationToken cancellationToken)
    {
        if (!_store.LoadSettings().Enabled || log.CallerId is not { } callerId ||
            _store.FindKey(callerId) is not { IsActive: true } key || log.ActivationVersion != key.ActivationVersion ||
            ParseEndpoint(key.Policy.CallbackUrl) is not { } uri || log.RequestJson is not { } body ||
            !string.Equals(ApiStore.CallbackLogUrl(uri), log.Url, StringComparison.Ordinal) ||
            _store.LoadCallbackSecret(callerId, key.ActivationVersion) is not { } secret)
            return log with
            {
                Status = "skipped",
                ResponseJson = ApiLogPayload.Format(new { message = "API 服务、回调密钥或回调地址已变更或不可用。" })
            };

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(secret);
        string signature;
        try
        {
            signature = Convert.ToHexStringLower(HMACSHA256.HashData(bytes, Encoding.UTF8.GetBytes($"{timestamp}.{body}")));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("X-Mirror-Event-Id", log.BatchId!);
        request.Headers.Add("X-Mirror-Timestamp", timestamp);
        request.Headers.Add("X-Mirror-Signature", $"sha256={signature}");
        request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.CallbackTimeoutSeconds));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        string? responseJson;
        try
        {
            responseJson = await CaptureResponseAsync(response, settings.CallbackResponseKiB * 1024, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            responseJson = ApiLogPayload.Format(new { message = "已收到 HTTP 状态，响应体未完整读取。" });
        }
        return log with
        {
            Status = response.IsSuccessStatusCode ? "delivered" : "failed",
            ResponseStatus = (int)response.StatusCode,
            ResponseJson = responseJson
        };
    }

    private static Uri? ParseEndpoint(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    private static async Task<string?> CaptureResponseAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength == 0)
            return null;
        if (response.Content.Headers.ContentType?.MediaType is not { } mediaType ||
            !(mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            return ApiLogPayload.Format(new { message = "响应体不是 JSON，仅记录 HTTP 状态。" });
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        byte[] buffer = new byte[maxBytes + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (length == 0)
            return null;
        if (length > maxBytes)
            return ApiLogPayload.Format(new { truncated = true, message = "回调响应超过日志大小限制。" });
        try
        {
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 20 });
            return ApiLogPayload.Format(json.RootElement, maxBytes);
        }
        catch (JsonException)
        {
            return ApiLogPayload.Format(new { message = "回调响应无法解析为 JSON。" });
        }
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var address = context.DnsEndPoint;
        var resolved = await Dns.GetHostAddressesAsync(address.Host, token).ConfigureAwait(false);
        var allowed = resolved.Where(IsPublicAddress).ToArray();
        if (allowed.Length == 0 || allowed.Length != resolved.Length)
            throw new HttpRequestException("回调地址未解析为允许的公网 IP。");

        // 连接已检查的地址，HTTPS 仍由 HttpClient 根据原域名验证证书，避免二次解析绕开检查。
        foreach (var ip in allowed)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, address.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("无法连接回调地址。");
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            int first = bytes[0], second = bytes[1], third = bytes[2];
            return first is > 0 and < 224 and not (10 or 127) &&
                !(first == 100 && second is >= 64 and <= 127) && !(first == 169 && second == 254) &&
                !(first == 172 && second is >= 16 and <= 31) &&
                !(first == 192 && (second == 168 || second == 0 && third is 0 or 2 || second == 88 && third == 99)) &&
                !(first == 198 && (second is 18 or 19 || second == 51 && third == 100)) &&
                !(first == 203 && second == 0 && third == 113);
        }
        return bytes[0] is >= 0x20 and <= 0x3f &&
            !(bytes[0] == 0x20 && (bytes[1] == 2 ||
                bytes[1] == 1 && (bytes[2] < 2 || bytes[2] == 0x0d && bytes[3] == 0xb8)));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_worker is not null)
                await _worker.ConfigureAwait(false);
        }
        finally
        {
            _http?.Dispose();
            _injectedClient?.Dispose();
            _stop.Dispose();
        }
    }
}

internal static class ApiLogPayload
{
    private const int MaximumLength = 16_384;
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static string? Format(object? value, int maximumLength = MaximumLength)
    {
        if (value == null)
            return null;
        string json = JsonSerializer.Serialize(value, JsonOptions);
        return Encoding.UTF8.GetByteCount(json) <= maximumLength ? json :
            """{"truncated":true,"message":"参数超过日志大小限制。"}""";
    }
}
