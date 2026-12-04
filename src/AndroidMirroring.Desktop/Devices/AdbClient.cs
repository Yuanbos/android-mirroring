using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AndroidMirroring.Desktop;

public sealed class AdbClient
{
    private const int OutputLimit = 96 * 1024;
    private const string DeviceIdentityCommand = """
        printf 'serial=%s\n' "$(getprop ro.serialno)"
        printf 'android_id=%s\n' "$(settings get secure android_id)"
        """;
    private const string DevicePropertiesCommand = DeviceIdentityCommand + "\n" + """
        printf 'brand=%s\n' "$(getprop ro.product.brand)"
        printf 'model=%s\n' "$(getprop ro.product.model)"
        printf 'release=%s\n' "$(getprop ro.build.version.release)"
        printf 'sdk=%s\n' "$(getprop ro.build.version.sdk)"
        wm size || :
        """;
    private readonly DeviceRegistry _devices;
    private readonly string? _path;

    public bool IsAvailable => _path is not null && File.Exists(_path);
    public string? ExecutablePath => _path;

    public AdbClient(DeviceRegistry devices, string? adbPath = null)
    {
        _devices = devices;
        _path = adbPath ?? FindExecutable();
    }

    public async Task<DeviceLink> ConnectAsync(DeviceEntry device, ConnectionKind? preferred, CancellationToken cancellationToken,
        bool rememberIdentity = true, bool requireRegisteredIdentity = false)
    {
        var order = preferred == ConnectionKind.Wifi
            ? new[] { (device.WifiEndpoint, ConnectionKind.Wifi), (device.WiredEndpoint, ConnectionKind.Wired) }
            : new[] { (device.WiredEndpoint, ConnectionKind.Wired), (device.WifiEndpoint, ConnectionKind.Wifi) };
        var failures = new List<string>();
        foreach (var (endpoint, kind) in order)
        {
            if (DeviceRegistry.NormalizeEndpoint(endpoint) is not { } normalized)
                continue;
            try
            {
                var link = new DeviceLink(normalized, kind);
                var connectionResult = link.IsUsb ? null :
                    await RunAsync(["connect", normalized], cancellationToken, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                var state = await RunAsync(["-s", link.AdbSerial, "get-state"], cancellationToken,
                    TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                for (var attempt = 1; attempt <= 2 && !IsDeviceReady(state)
                    && !IsAuthorizationFailure(state, connectionResult); attempt++)
                {
                    // 已发现的端点可能还在完成 ADB 握手，短暂等待后重新读取状态。
                    await Task.Delay(250 * attempt, cancellationToken).ConfigureAwait(false);
                    state = await RunAsync(["-s", link.AdbSerial, "get-state"], cancellationToken,
                        TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                }
                if (!IsDeviceReady(state))
                {
                    failures.Add($"{normalized}：{DescribeConnectionFailure(link, state, connectionResult)}");
                    continue;
                }

                var serial = await RunForDeviceAsync(link, ["shell", "getprop", "ro.serialno"], cancellationToken)
                    .ConfigureAwait(false);
                var identifier = await RunForDeviceAsync(link, ["shell", "settings", "get", "secure", "android_id"], cancellationToken)
                    .ConfigureAwait(false);
                var hardwareId = serial.ExitCode == 0 ? serial.Output.Trim() : "";
                var androidId = identifier.ExitCode == 0 ? identifier.Output.Trim() : "";
                if (DeviceFingerprint(hardwareId, androidId) is not { } fingerprint)
                    throw new InvalidOperationException("无法读取设备标识，已停止连接。");
                bool matches = requireRegisteredIdentity
                    ? _devices.MatchesRegisteredFingerprint(device.Id, fingerprint)
                    : _devices.MatchFingerprint(device.Id, fingerprint, rememberIdentity);
                if (!matches)
                    throw new InvalidOperationException("手机标识不一致或已登记为其他设备。请检查有线与 Wi-Fi 的设备归属。");
                return link;
            }
            catch (DeviceCommandInterruptedException) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{normalized}：连接超时。");
            }
        }
        throw new InvalidOperationException(failures.Count == 0 ? "请先登记设备的连接地址。" : string.Join("\n", failures));
    }

    internal async Task<DevicePropertyResult> ReadDevicePropertiesAsync(DeviceEntry device, DeviceLink? link, bool readPhone,
        CancellationToken cancellationToken)
    {
        if (!device.IsEnabled)
            return new(null, "已停用");
        if (!IsAvailable)
            return new(null, "ADB 不可用", "未找到 ADB。");

        DeviceLink?[] candidates = link is not null ? [link] :
        [
            device.WiredEndpoint is { } wired ? new DeviceLink(wired, ConnectionKind.Wired) : null,
            device.WifiEndpoint is { } wifi ? new DeviceLink(wifi, ConnectionKind.Wifi) : null
        ];
        var unavailable = new DevicePropertyResult(null, "未连接");
        foreach (var candidate in candidates.OfType<DeviceLink>())
        {
            try
            {
                var state = await RunAsync(["-s", candidate.AdbSerial, "get-state"], cancellationToken, TimeSpan.FromSeconds(4))
                    .ConfigureAwait(false);
                if (!IsDeviceReady(state))
                {
                    var details = ConnectionDetails(state, null);
                    var status = IsAuthorizationFailure(state, null) ? "未授权" :
                        details.Contains("offline", StringComparison.OrdinalIgnoreCase) ? "离线" : "未连接";
                    if (status == "未授权" || unavailable.AdbStatus == "未连接")
                        unavailable = new(null, status, DescribeConnectionFailure(candidate, state, null));
                    continue;
                }
                if (!readPhone || link is null)
                    return new(null, "链路已授权");

                // 在同一次 shell 调用中读取指纹与属性，避免地址被另一台手机接管后用错快照。
                var response = await RunAsync(["-s", candidate.AdbSerial, "shell", DevicePropertiesCommand.ReplaceLineEndings("\n")],
                    cancellationToken, TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                if (response.ExitCode != 0)
                {
                    var status = IsAuthorizationFailure(response, null) ? "未授权" : "未就绪";
                    return new(null, status, DescribeConnectionFailure(candidate, response, null));
                }

                var lines = response.Output.Split('\n', StringSplitOptions.TrimEntries);
                string RawValue(string prefix) =>
                    lines.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim() ?? "";
                string? Value(string prefix)
                {
                    var value = RawValue(prefix);
                    return value is "" or "unknown" or "null" ? null : value;
                }
                string? Resolution(string prefix)
                {
                    if (Value(prefix)?.Split('x', StringSplitOptions.TrimEntries) is [var width, var height] &&
                        int.TryParse(width, NumberStyles.None, CultureInfo.InvariantCulture, out int w) && w > 0 &&
                        int.TryParse(height, NumberStyles.None, CultureInfo.InvariantCulture, out int h) && h > 0)
                        return $"{w} × {h}";
                    return null;
                }

                if (DeviceFingerprint(RawValue("serial="), RawValue("android_id=")) is not { } fingerprint ||
                    !_devices.MatchesRegisteredFingerprint(device.Id, fingerprint))
                    return new(null, "身份未核实", "当前 ADB 设备与登记身份不符，无法读取手机属性。");

                return new(new(Value("brand="), Value("model="), Value("release="), Value("sdk="),
                    Value("serial=") ?? (candidate.IsUsb ? candidate.AdbSerial : null),
                    Resolution("Override size:") ?? Resolution("Physical size:"), DateTimeOffset.UtcNow), "已授权");
            }
            catch (DeviceCommandInterruptedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (unavailable.AdbStatus != "未授权")
                    unavailable = new(null, "未能确认", "读取设备属性超时。");
            }
        }
        return unavailable;
    }

    private static string? DeviceFingerprint(string serial, string androidId) =>
        (serial is "" or "unknown") && (androidId is "" or "null") ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{serial}\n{androidId}")));

    internal static bool IsDeviceReady(AdbResult state) => state.ExitCode == 0 && state.Output.Trim() == "device";

    internal static string DescribeConnectionFailure(DeviceLink link, AdbResult state, AdbResult? connection)
    {
        if (IsAuthorizationFailure(state, connection))
        {
            if (link.IsUsb)
                return "手机尚未授权此电脑。请解锁手机并确认「允许 USB 调试」。";
            return link.Kind == ConnectionKind.Wifi
                ? "无线调试认证失败。请在手机的「无线调试」中重新配对此电脑，再刷新设备。"
                : "网络 ADB 认证失败。请确认手机已授权此电脑的 ADB 调试。";
        }

        var details = ConnectionDetails(state, connection);
        if (details.Contains("offline", StringComparison.OrdinalIgnoreCase))
            return link.IsUsb ? "设备已识别，但当前离线。请检查 USB 数据连接后刷新设备。"
                : "设备当前离线。请刷新设备，并选用手机当前显示的连接地址和端口。";
        if (details.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("no devices", StringComparison.OrdinalIgnoreCase))
        {
            if (link.IsUsb)
                return "ADB 已找不到该 USB 设备。请检查数据线连接，再刷新设备。";
            return "ADB 尚未在该地址建立连接。请刷新设备，核对手机当前的 IP 和连接端口。";
        }

        var reason = DescribeError(state, "设备尚未进入可用状态。");
        return $"ADB 连接失败：{reason}";
    }

    private static bool IsAuthorizationFailure(AdbResult state, AdbResult? connection)
    {
        var details = ConnectionDetails(state, connection);
        return details.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("authenticate", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("authorisation failed", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("authorization failed", StringComparison.OrdinalIgnoreCase);
    }

    private static string ConnectionDetails(AdbResult state, AdbResult? connection) =>
        string.Join("\n", state.Output, state.Error, connection?.Output, connection?.Error);

    public Task<AdbResult> RunForDeviceAsync(DeviceLink link, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken) => RunAsync(["-s", link.AdbSerial, .. arguments], cancellationToken);

    public async Task<IReadOnlyList<DiscoveredAdbDevice>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var devices = await RunAsync(["devices", "-l"], cancellationToken, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        if (devices.ExitCode != 0)
            throw new InvalidOperationException(DescribeError(devices, "无法读取本机的 ADB 设备列表。"));

        try
        {
            var services = await RunAsync(["mdns", "services"], cancellationToken, TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
            return ParseDiscoveredDevices(devices.Output, services.ExitCode == 0 ? services.Output : "");
        }
        catch (DeviceCommandInterruptedException) when (!cancellationToken.IsCancellationRequested)
        {
            return ParseDiscoveredDevices(devices.Output, "");
        }
    }

    internal async Task<string?> ReadDiscoveredFingerprintAsync(DiscoveredAdbDevice device, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!device.IsConnected)
            return null;

        // 直接查询已连接的 ADB 传输，避免通过 IP 地址重新连接或改动设备登记。
        var serial = device.TransportSerial ?? (device.IsUsb ? device.Endpoint[4..] : device.Endpoint);
        try
        {
            var result = await RunAsync(["-s", serial, "shell", DeviceIdentityCommand.ReplaceLineEndings("\n")],
                cancellationToken, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return null;
            var lines = result.Output.Split('\n', StringSplitOptions.TrimEntries);
            return DeviceFingerprint(
                lines.FirstOrDefault(line => line.StartsWith("serial=", StringComparison.Ordinal))?[7..].Trim() ?? "",
                lines.FirstOrDefault(line => line.StartsWith("android_id=", StringComparison.Ordinal))?[11..].Trim() ?? "");
        }
        catch (Exception error) when (error is DeviceCommandInterruptedException or InvalidOperationException or
            System.ComponentModel.Win32Exception or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static IReadOnlyList<DiscoveredAdbDevice> ParseDiscoveredDevices(string devices, string services)
    {
        var transports = new Dictionary<string, (string Serial, string? Model, AdbDiscoveryState State)>(StringComparer.OrdinalIgnoreCase);
        var discovered = new Dictionary<string, DiscoveredAdbDevice>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in devices.Split('\n'))
        {
            var fields = SplitFields(line);
            if (fields.Length < 2 || fields[1] is not ("device" or "offline" or "unauthorized"))
                continue;

            var serial = fields[0];
            var lookupSerial = serial.TrimEnd('.');
            var state = fields[1] switch
            {
                "device" => AdbDiscoveryState.Connected,
                "unauthorized" => AdbDiscoveryState.Unauthorized,
                _ => AdbDiscoveryState.Offline
            };
            var modelField = fields.Skip(2).FirstOrDefault(field => field.StartsWith("model:", StringComparison.Ordinal));
            var model = modelField?[6..].Replace('_', ' ');
            transports[lookupSerial] = (serial, model, state);
            if (TryNormalizeNetworkEndpoint(lookupSerial) is { } endpoint)
                discovered[endpoint] = new(endpoint, model ?? "网络设备", null, state == AdbDiscoveryState.Connected)
                {
                    TransportSerial = serial,
                    State = state
                };
            else if (DeviceRegistry.IsUsbSerial(lookupSerial))
            {
                var usbEndpoint = $"usb:{lookupSerial}";
                discovered[usbEndpoint] = new(usbEndpoint, model ?? "USB 设备", ConnectionKind.Wired, state == AdbDiscoveryState.Connected)
                {
                    TransportSerial = serial,
                    State = state
                };
            }
        }

        foreach (var line in services.Split('\n'))
        {
            var fields = SplitFields(line);
            if (fields.Length < 3)
                continue;

            var service = fields[1].TrimEnd('.');
            if (service is not ("_adb._tcp" or "_adb-tls-connect._tcp") ||
                TryNormalizeNetworkEndpoint(fields[2]) is not { } endpoint)
                continue;

            var instance = fields[0].TrimEnd('.');
            var alias = $"{instance}.{service}";
            var hasTransport = transports.TryGetValue(alias, out var transport) ||
                transports.TryGetValue($"{alias}.local", out transport);
            discovered.TryGetValue(endpoint, out var direct);
            var name = transport.Model ?? (direct?.DisplayName is { } display && display != "网络设备" ? display : instance);
            var kind = service == "_adb-tls-connect._tcp" ? ConnectionKind.Wifi : direct?.ConnectionType;
            var useTransport = hasTransport && (transport.State == AdbDiscoveryState.Connected || direct?.IsConnected != true);
            var state = useTransport ? transport.State : direct?.State ?? AdbDiscoveryState.Discovered;
            discovered[endpoint] = new(endpoint, name, kind, state == AdbDiscoveryState.Connected)
            {
                TransportSerial = useTransport ? transport.Serial : direct?.TransportSerial,
                State = state
            };
        }

        return discovered.Values
            .OrderByDescending(device => device.IsConnected)
            .ThenBy(device => device.Endpoint, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string[] SplitFields(string line) =>
        line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static string? TryNormalizeNetworkEndpoint(string value)
    {
        if (!value.Contains(':'))
            return null;
        try
        {
            return DeviceRegistry.NormalizeEndpoint(value);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    internal async Task<int> ForwardAsync(DeviceLink link, string socketName, CancellationToken cancellationToken)
    {
        var result = await RunForDeviceAsync(link, ["forward", "tcp:0", $"localabstract:{socketName}"], cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 || !int.TryParse(result.Output.Trim(), out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException(DescribeError(result, "无法建立 ADB 转发。"));
        return port;
    }

    internal async Task RemoveForwardAsync(DeviceLink link, int port)
    {
        try
        {
            await RunAsync(["-s", link.AdbSerial, "forward", "--remove", $"tcp:{port}"],
                CancellationToken.None, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is DeviceCommandInterruptedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 设备断开时转发通常已由 ADB 清理。
        }
    }

    internal Process StartDeviceProcess(DeviceLink link, IReadOnlyList<string> arguments) =>
        StartProcess(["-s", link.AdbSerial, .. arguments]);

    internal async Task<AdbResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        cancellationToken.ThrowIfCancellationRequested();
        using var process = StartProcess(arguments);
        var output = ReadOutputAsync(process.StandardOutput, deadline.Token);
        var error = ReadOutputAsync(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException errorInfo)
        {
            StopProcess(process);
            throw new DeviceCommandInterruptedException(cancellationToken.IsCancellationRequested
                ? "ADB 命令发出后已取消，手机端结果须核实。"
                : "ADB 命令超时，手机端结果须核实。", errorInfo);
        }
    }

    internal static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 进程可能在检查退出状态后自行结束。
        }
    }

    private Process StartProcess(IReadOnlyList<string> arguments)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("未找到 ADB。请安装 Android Platform Tools，或设置 ANDROID_MIRRORING_ADB。");
        var start = new ProcessStartInfo(_path!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动 ADB。");
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) is var read && read > 0)
        {
            var length = Math.Min(read, OutputLimit - output.Length);
            output.Append(buffer, 0, length);
            truncated |= length < read;
        }
        if (truncated)
            output.Append("\n[输出已截断]");
        return output.ToString();
    }

    internal static string DescribeError(AdbResult result, string defaultMessage) =>
        string.IsNullOrWhiteSpace(result.Error)
            ? string.IsNullOrWhiteSpace(result.Output) ? defaultMessage : result.Output.Trim()
            : result.Error.Trim();

    internal static bool IsUncertainDeviceResult(AdbResult result) => result.ExitCode != 0 &&
        (result.Error.Contains("error: closed", StringComparison.OrdinalIgnoreCase) ||
         result.Error.Contains("connection reset", StringComparison.OrdinalIgnoreCase) ||
         result.Error.Contains("broken pipe", StringComparison.OrdinalIgnoreCase));

    private static string? FindExecutable()
    {
        var roots = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_MIRRORING_ADB"),
            Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
            Environment.GetEnvironmentVariable("ANDROID_HOME") is { Length: > 0 } sdk
                ? Path.Combine(sdk, "platform-tools", "adb.exe") : null
        };
        foreach (var path in roots)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return Path.GetFullPath(path);
        }
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Path.Combine(path.Trim('"'), "adb.exe")).FirstOrDefault(File.Exists);
    }
}

public sealed class DeviceCommandInterruptedException(string message, Exception inner) : Exception(message, inner);

internal sealed record DevicePropertySnapshot(string? Brand, string? Model, string? AndroidVersion, string? ApiLevel,
    string? Serial, string? ScreenResolution, DateTimeOffset ReadAt);

internal sealed record DevicePropertyResult(DevicePropertySnapshot? Snapshot, string AdbStatus, string? Message = null);

public enum AdbDiscoveryState { Discovered, Connected, Unauthorized, Offline }

public sealed record DiscoveredAdbDevice(string Endpoint, string DisplayName, ConnectionKind? ConnectionType, bool IsConnected)
{
    public AdbDiscoveryState State { get; init; } = IsConnected ? AdbDiscoveryState.Connected : AdbDiscoveryState.Discovered;
    public string? TransportSerial { get; init; }
    public bool IsUsb => Endpoint.StartsWith("usb:", StringComparison.Ordinal);

    public string Label => IsUsb
        ? $"{DisplayName} · {Endpoint[4..]} · {(IsConnected ? "USB 已连接" : "USB 未就绪")}"
        : $"{DisplayName} · {Endpoint} · {(IsConnected ? "ADB 已连接" :
            ConnectionType == ConnectionKind.Wifi ? "无线调试" : "网络 ADB")}";
}
