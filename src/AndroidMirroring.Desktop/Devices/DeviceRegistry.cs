namespace AndroidMirroring.Desktop;

public sealed class DeviceRegistry(LocalDatabase database)
{
    public IReadOnlyList<DeviceEntry> List() => database.LoadDevices();

    public void Save(DeviceEntry entry) => database.SaveDevice(Validate(entry));

    internal void RegisterDiscoveredDevice(DeviceEntry entry, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        database.RegisterDiscoveredDevice(Validate(entry), fingerprint);
    }

    private DeviceEntry Validate(DeviceEntry entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Name);
        var wired = NormalizeEndpoint(entry.WiredEndpoint);
        var wifi = NormalizeEndpoint(entry.WifiEndpoint);
        if (wired is null && wifi is null)
            throw new ArgumentException("请至少填写一个 ADB 连接地址。");
        if (wifi?.StartsWith("usb:", StringComparison.Ordinal) == true)
            throw new ArgumentException("USB 直连设备请登记在有线方式下。");
        foreach (var device in List())
        {
            if (device.Id == entry.Id)
                continue;
            foreach (var endpoint in new[] { wired, wifi })
            {
                if (endpoint is not null &&
                    (string.Equals(endpoint, device.WiredEndpoint, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(endpoint, device.WifiEndpoint, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"连接地址已登记给「{device.Name}」。");
            }
        }
        return entry with { Name = entry.Name.Trim(), WiredEndpoint = wired, WifiEndpoint = wifi };
    }

    public void Remove(string id) => database.RemoveDevice(id);

    internal bool MatchFingerprint(string id, string fingerprint, bool remember = true) =>
        database.MatchFingerprint(id, fingerprint, remember);

    internal bool MatchesRegisteredFingerprint(string id, string fingerprint) =>
        database.MatchesRegisteredFingerprint(id, fingerprint);

    internal string? FindDeviceIdByFingerprint(string fingerprint) =>
        database.FindDeviceIdByFingerprint(fingerprint);

    internal static string? NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return null;
        var value = endpoint.Trim();
        if (value.StartsWith("usb:", StringComparison.OrdinalIgnoreCase))
        {
            var serial = value[4..];
            if (!IsUsbSerial(serial))
                throw new ArgumentException("USB 设备序列号无效。请从发现列表选择。");
            return $"usb:{serial}";
        }
        var separator = value.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(value.AsSpan(separator + 1), out var port) || port is < 1 or > 65535)
            throw new ArgumentException("ADB 地址格式应为主机:端口，例如 192.168.50.10:5555。");
        var host = value[..separator];
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        var kind = Uri.CheckHostName(host);
        if (kind == UriHostNameType.Unknown || host.Any(char.IsWhiteSpace))
            throw new ArgumentException("ADB 主机地址无效。");
        return kind == UriHostNameType.IPv6 ? $"[{host}]:{port}" : $"{host.ToLowerInvariant()}:{port}";
    }

    internal static bool IsUsbSerial(string serial) => serial.Length is >= 1 and <= 128 &&
        !serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) &&
        !serial.Contains("._adb", StringComparison.OrdinalIgnoreCase) &&
        !serial.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
        serial.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
}
