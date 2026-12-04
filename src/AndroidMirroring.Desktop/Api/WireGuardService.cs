using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace AndroidMirroring.Desktop;

internal sealed record WireGuardProfile(string Endpoint, string LocalAddress, string CloudAddress, string CloudPublicKey)
{
    public string LocalPublicKey { get; init; } = "";
}

internal sealed record WireGuardStatus(bool Installed, bool Running, bool HasHandshake, string LocalAddress,
    string CloudAddress, string Version, string Status);

internal sealed class WireGuardService
{
    internal const string TunnelName = "AndroidMirroring";
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private const string AdminArgument = "--wireguard-admin";
    private const string FirewallName = "AndroidMirroring WireGuard API";
    private const string FirewallGroup = "AndroidMirroring.WireGuard";
    private const string InstallerUrl = "https://download.wireguard.com/windows-client/wireguard-installer.exe";
    private const string ServiceRegistryPath = @"SYSTEM\CurrentControlSet\Services\WireGuardTunnel$" + TunnelName;
    private const int AdminCollision = 20;
    private const int AdminBusy = 21;
    private const int AdminNetworkConflict = 22;
    private const int AdminNotReady = 23;
    private const int AdminInvalid = 24;
    private const int AdminFailed = 25;
    private const int AdminFirewallUnavailable = 26;
    private const int AdminProfileInUse = 27;
    private const int AdminInvalidEndpoint = 28;
    private const string ProfileInUseMessage = "Windows 端配置冲突。向导中的配置尚未用于握手。";
    private const string ProfileInUseAction = "请先核对向导配置，关闭向导后到「服务 → WireGuard 私网连接 → 隧道管理」停止项目隧道，再重新应用并检测。";
    private const string InvalidEndpointMessage = "云服务器地址请填写可达的公网 IP 或域名和 UDP 端口，不能填写本机地址或两端的 WireGuard 隧道地址。";
    private static readonly byte[] StageEntropy = "AndroidMirroring.WireGuard.Stage.v1"u8.ToArray();
    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Client = Path.Combine(ProgramFiles, "WireGuard", "wireguard.exe");
    private static readonly string Tool = Path.Combine(ProgramFiles, "WireGuard", "wg.exe");
    private static readonly string DirectoryPath = Path.Combine(ProgramFiles, "AndroidMirroring.WireGuard");
    private static readonly string ConfigPath = Path.Combine(DirectoryPath, TunnelName + ".conf.dpapi");
    private static readonly string ProfilePath = Path.Combine(DirectoryPath, "profile.json");
    private static readonly string HandshakePath = Path.Combine(DirectoryPath, "handshake");

    public WireGuardProfile? LoadProfile() => ReadProfile();
    public static bool IsConfiguredAddress(string address) => ReadProfile()?.LocalAddress == address;
    public static bool IsAddressReady(string address) => HasTunnelAddress(address);

    public Task<WireGuardStatus> ReadStatusAsync(CancellationToken token) => Task.Run(() =>
    {
        var installed = File.Exists(Client) && File.Exists(Tool);
        var profile = ReadProfile();
        var running = profile != null && OwnService() && HasTunnelAddress(profile.LocalAddress);
        long handshake = running ? ReadHandshake() : 0;
        if (running && !IsRecentHandshake(handshake))
        {
            try { handshake = ReadLiveHandshake(TimeSpan.FromSeconds(3), token); }
            catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException) { }
        }
        var connected = IsRecentHandshake(handshake);
        return new WireGuardStatus(installed, running, connected, profile?.LocalAddress ?? "", profile?.CloudAddress ?? "",
            installed ? FileVersionInfo.GetVersionInfo(Client).ProductVersion ?? "" : "",
            !installed ? "未安装" : profile == null ? "未配置" : !running ? "已停止" : connected ? "已握手" : "等待握手");
    }, token);

    public Task<WireGuardStatus> CheckHandshakeAsync(CancellationToken token) =>
        CheckWithinDeadlineAsync(CheckHandshakeCoreAsync, token);

    private async Task<WireGuardStatus> CheckHandshakeCoreAsync(CancellationToken token)
    {
        var status = await ReadStatusAsync(token).ConfigureAwait(false);
        if (!status.Running)
            return status;
        if (LoadProfile() is { } profile)
            ValidateRemoteEndpoint(profile);
        return await ProbeAsync(token).ConfigureAwait(false);
    }

    private static async Task<WireGuardStatus> CheckWithinDeadlineAsync(
        Func<CancellationToken, Task<WireGuardStatus>> check, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandshakeTimeout);
        try { return await check(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("检测超时，尚未确认握手成功。请检查 Windows 管理员授权和 VPN 路由，再核对云端隧道、UDP 端口和两端公钥。");
        }
    }

    public async Task InstallClientAsync(CancellationToken token)
    {
        if ((await ReadStatusAsync(token)).Installed)
            return;
        var path = Path.Combine(Path.GetTempPath(), $"wireguard-installer-{Guid.NewGuid():N}.exe");
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(30),
                MaxResponseContentBufferSize = 4 * 1024 * 1024
            };
            var bytes = await http.GetByteArrayAsync(InstallerUrl, token);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.WriteAsync(bytes, token);
            // 验签和启动期间禁止写入或替换临时安装包。
            using var installedFile = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await Task.Run(() => VerifyPublisherSignature(path), token))
                throw new InvalidOperationException("WireGuard 安装包未通过签名或发布者校验。");
            int exit = await RunElevatedAsync(path, [], token);
            if (exit != 0 || !(await ReadStatusAsync(token)).Installed)
                throw new InvalidOperationException("未检测到 WireGuard 安装完成，请完成官方安装后重新检测。");
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }

    public async Task<(byte[] PrivateKey, string PublicKey)> GenerateKeyAsync(CancellationToken token)
    {
        if (!File.Exists(Tool) || !await Task.Run(() => VerifyPublisherSignature(Tool), token))
            throw new InvalidOperationException("未找到签名有效的官方 WireGuard 密钥工具。");
        var privateKey = await RunToolAsync("genkey", null, token);
        try
        {
            if (!IsKey(privateKey))
                throw new InvalidOperationException("WireGuard 未能生成有效密钥。");
            var publicKey = await RunToolAsync("pubkey", privateKey, token);
            if (!IsKey(publicKey))
                throw new InvalidOperationException("WireGuard 未能生成有效公钥。");
            return (privateKey, Encoding.ASCII.GetString(publicKey));
        }
        catch
        {
            CryptographicOperations.ZeroMemory(privateKey);
            throw;
        }
    }

    public Task<WireGuardStatus> ActivateAsync(WireGuardProfile profile, byte[]? privateKey, CancellationToken token) =>
        CheckWithinDeadlineAsync(deadline => ActivateCoreAsync(profile, privateKey, deadline), token);

    private async Task<WireGuardStatus> ActivateCoreAsync(WireGuardProfile profile, byte[]? privateKey, CancellationToken token)
    {
        profile = ValidateProfile(profile, requirePeer: true);
        ValidateRemoteEndpoint(profile);
        var saved = LoadProfile();
        if (saved is not null)
        {
            var status = await ReadStatusAsync(token).ConfigureAwait(false);
            if (status.Running)
            {
                if (saved != profile)
                    throw new InvalidOperationException(DescribeProfileConflict(saved, profile));
                return await ProbeAsync(token).ConfigureAwait(false);
            }
            if (saved.LocalPublicKey == profile.LocalPublicKey)
                privateKey = null;
        }
        if (saved?.LocalPublicKey != profile.LocalPublicKey && privateKey == null)
            throw new InvalidOperationException("更换隧道配置前，请生成本机新密钥并在云端应用对应公钥。");
        token.ThrowIfCancellationRequested();
        var payload = new Activation(profile, privateKey == null ? null :
            ProtectedData.Protect(privateKey, StageEntropy, DataProtectionScope.LocalMachine));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var path = Path.Combine(Path.GetTempPath(), $"andromirror-wg-{Guid.NewGuid():N}.json");
        try
        {
            // 交接文件允许当前用户和授权后的系统管理进程读取；自定义 TEMP 也不放宽访问权限。
            using var identity = WindowsIdentity.GetCurrent();
            var security = PrivateFileSecurity();
            if (identity.User != null)
                security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
            await using (var file = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.Asynchronous, security))
                await file.WriteAsync(bytes, token).ConfigureAwait(false);
            await RunAdminAsync("activate", token, path, Convert.ToHexString(SHA256.HashData(bytes))).ConfigureAwait(false);
            return await ReadStatusAsync(token).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }

    private async Task<WireGuardStatus> ProbeAsync(CancellationToken token)
    {
        await RunAdminAsync("probe", token).ConfigureAwait(false);
        return await ReadStatusAsync(token).ConfigureAwait(false);
    }

    public async Task ConfigureFirewallAsync(WireGuardProfile profile, int port, CancellationToken token)
    {
        if (LoadProfile() != profile || !(await ReadStatusAsync(token)).HasHandshake)
            throw new InvalidOperationException("请先确认专属隧道已握手。");
        await RunAdminAsync("firewall", token, port.ToString(CultureInfo.InvariantCulture));
    }

    public Task StopAsync(CancellationToken token) => RunAdminAsync("stop", token);

    internal static string DescribeProfileConflict(WireGuardProfile running, WireGuardProfile draft)
    {
        var fields = new List<string>();
        if (running.Endpoint != draft.Endpoint) fields.Add("云服务器公网地址或 UDP 端口");
        if (running.LocalAddress != draft.LocalAddress) fields.Add("Windows 隧道地址");
        if (running.CloudAddress != draft.CloudAddress) fields.Add("云端隧道地址");
        if (running.LocalPublicKey != draft.LocalPublicKey) fields.Add("Windows 公钥");
        if (running.CloudPublicKey != draft.CloudPublicKey) fields.Add("云服务器公钥");
        return $"Windows 端配置冲突。正在运行的隧道与向导中的{string.Join("、", fields)}不一致，新配置尚未用于握手。{ProfileInUseAction}";
    }

    internal static WireGuardProfile ValidateProfile(WireGuardProfile profile, bool requirePeer)
    {
        string endpoint = profile.Endpoint?.Trim() ?? "";
        if (endpoint.Length > 260 || endpoint.Any(character => !char.IsAscii(character) || char.IsWhiteSpace(character)) ||
            !Uri.TryCreate("udp://" + endpoint, UriKind.Absolute, out var uri) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.Port is < 1 or > 65_535 || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || !string.Equals(endpoint, uri.Authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请输入云服务器的 WireGuard 地址和 UDP 端口，例如 vpn.example.com:51820。");
        string localAddress = profile.LocalAddress?.Trim() ?? "";
        string cloudAddress = profile.CloudAddress?.Trim() ?? "";
        var local = ReadPrivateHost(localAddress);
        var cloud = ReadPrivateHost(cloudAddress);
        if (local == cloud || (local & ~3u) != (cloud & ~3u) || (local & 3u) is 0 or 3 || (cloud & 3u) is 0 or 3)
            throw new InvalidOperationException("本机和云端须使用同一私有 /30 网段内两个不同的主机地址。");
        string peer = profile.CloudPublicKey?.Trim() ?? "";
        string publicKey = profile.LocalPublicKey?.Trim() ?? "";
        if (requirePeer && (!IsKey(Encoding.ASCII.GetBytes(peer)) || !IsKey(Encoding.ASCII.GetBytes(publicKey)) || peer == publicKey))
            throw new InvalidOperationException("本机和云服务器公钥须为两个不同的有效 WireGuard 公钥。");
        return profile with { Endpoint = uri.Authority.ToLowerInvariant(), LocalAddress = localAddress, CloudAddress = cloudAddress,
            CloudPublicKey = peer, LocalPublicKey = publicKey };
    }

    internal static void ValidateRemoteEndpoint(WireGuardProfile profile)
    {
        if (IsLocalEndpoint(profile))
            throw new InvalidOperationException(InvalidEndpointMessage);
    }

    private static bool IsLocalEndpoint(WireGuardProfile profile)
    {
        var host = new Uri("udp://" + profile.Endpoint).IdnHost;
        if (string.Equals(host.TrimEnd('.'), "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var address))
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.Broadcast) || address.ToString() == profile.LocalAddress ||
            address.ToString() == profile.CloudAddress ||
            NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.GetIPProperties().UnicastAddresses
                .Any(local => local.Address.Equals(address)));
    }

    internal static void ValidateRoutes(WireGuardProfile profile)
    {
        uint network = ReadPrivateHost(profile.LocalAddress) & ~3u;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.Name == TunnelName || adapter.OperationalStatus == OperationalStatus.Down)
                continue;
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.PrefixLength is < 1 or > 32)
                    continue;
                uint mask = uint.MaxValue << (32 - Math.Min(30, address.PrefixLength));
                if ((ToNumber(address.Address) & mask) == (network & mask))
                    throw new InvalidOperationException($"私网网段与网卡「{adapter.Name}」冲突，请更换两端的隧道地址。");
            }
        }
    }

    public static string BuildCloudPeer(WireGuardProfile profile)
    {
        profile = ValidateProfile(profile, requirePeer: false);
        if (!IsKey(Encoding.ASCII.GetBytes(profile.LocalPublicKey)))
            throw new InvalidOperationException("请先生成 Windows 公钥。");
        return $"[Peer]\nPublicKey = {profile.LocalPublicKey}\nAllowedIPs = {profile.LocalAddress}/32\n";
    }

    public static string BuildCloudSetup(WireGuardProfile profile)
    {
        string peer = BuildCloudPeer(profile);
        int port = new Uri("udp://" + profile.Endpoint).Port;
        return $"""
            sudo apt update
            sudo apt install wireguard
            sudo install -d -m 700 /etc/wireguard
            sudo sh <<'MIRROR'
            set -euC
            umask 077
            cloud_private=$(wg genkey)
            cat > /etc/wireguard/wg-mirror.conf <<CONFIG
            [Interface]
            Address = {profile.CloudAddress.Trim()}/30
            ListenPort = {port}
            PrivateKey = $cloud_private

            {peer.TrimEnd()}
            CONFIG
            systemctl enable --now wg-quick@wg-mirror
            printf '%s\n' "$cloud_private" | wg pubkey
            MIRROR
            """;
    }

    internal static string BuildCloudCheck() =>
        """
        sudo systemctl is-active wg-quick@wg-mirror
        ip -4 -o addr show dev wg-mirror
        sudo wg show wg-mirror listen-port
        sudo wg show wg-mirror public-key
        sudo wg show wg-mirror allowed-ips
        sudo wg show wg-mirror latest-handshakes
        """ + "\n";

    internal static Task<int>? StartElevatedOperation(string[] args) => args is [AdminArgument, ..]
        ? Task.Run(() => HandleElevatedOperation(args)) : null;

    private static int HandleElevatedOperation(string[] args)
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            return AdminInvalid;
        try
        {
            using var guard = new Mutex(false, @"Global\AndroidMirroring.WireGuard.Management");
            try
            {
                if (!guard.WaitOne(TimeSpan.FromSeconds(3)))
                    return AdminBusy;
            }
            catch (AbandonedMutexException) { }
            try
            {
                bool needsTool = args.Length >= 2 && args[1] is "activate" or "probe";
                if (!File.Exists(Client) || !VerifyPublisherSignature(Client) ||
                    needsTool && (!File.Exists(Tool) || !VerifyPublisherSignature(Tool)))
                    return AdminInvalid;
                return args switch
                {
                    [_, "activate", var path, var hash] => Activate(ReadActivation(path, hash)),
                    [_, "probe"] => WithOwnedProfile(Probe),
                    [_, "firewall", var port] when int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
                        value is >= 1 and <= 65_535 => WithOwnedProfile(profile => SetFirewall(profile, value)),
                    [_, "stop"] => Stop(),
                    _ => AdminInvalid
                };
            }
            finally
            {
                guard.ReleaseMutex();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            Win32Exception or CryptographicException or JsonException or FormatException or ArgumentException or COMException)
        {
            // 不传播系统命令或加密配置内容。
            return AdminFailed;
        }
    }

    private static async Task RunAdminAsync(string operation, CancellationToken token, params string[] values)
    {
        int exit = await RunElevatedAsync(Environment.ProcessPath ?? throw new InvalidOperationException("找不到同屏控制台程序。"),
            [AdminArgument, operation, .. values], token).ConfigureAwait(false);
        if (exit != 0)
            throw new InvalidOperationException(exit switch
            {
                AdminCollision => "同名隧道或防火墙规则已被其他工具使用，无法接管。",
                AdminBusy => "另一项 WireGuard 管理操作尚未结束，请稍后重试。",
                AdminNetworkConflict => "隧道地址与现有网卡冲突，请更换私网地址。",
                AdminNotReady => "专属 WireGuard 隧道尚未启动或尚未就绪。",
                AdminInvalid => "无法应用 WireGuard 配置，请重新核对配置。",
                AdminFirewallUnavailable => "无法配置 Windows 防火墙入站规则，请检查 Windows 防火墙服务和组策略。",
                AdminProfileInUse => ProfileInUseMessage + ProfileInUseAction,
                AdminInvalidEndpoint => InvalidEndpointMessage,
                _ => "WireGuard 系统操作失败，请检查 Windows 服务、权限和防火墙。"
            });
    }

    private static Task<int> RunElevatedAsync(string executable, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return WaitForElevatedProcessAsync(() => Process.Start(start) ??
            throw new InvalidOperationException("无法启动 Windows 管理操作。"), token);
    }

    internal static async Task<int> WaitForElevatedProcessAsync(Func<Process> launch, CancellationToken token)
    {
        // ShellExecute 可能等待 UAC。启动和退出等待都在后台，取消后由已启动的助手自行完成回滚。
        var operation = Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var process = launch();
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                return process.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("管理员授权已取消。");
            }
        }, token);
        try
        {
            return await operation.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = operation.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static Activation ReadActivation(string path, string expectedHash)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        const string prefix = "andromirror-wg-";
        if (!Path.IsPathFullyQualified(path) || new Uri(path).IsUnc || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..], "N", out _) || Path.GetExtension(path) != ".json" ||
            expectedHash.Length != 64 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("WireGuard 配置交接无效。");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is < 1 or > 16_384)
            throw new InvalidOperationException("WireGuard 配置交接无效。");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException("WireGuard 配置交接已变更。");
        return JsonSerializer.Deserialize<Activation>(bytes) ?? throw new InvalidOperationException("WireGuard 配置交接无效。");
    }

    private static int Activate(Activation request)
    {
        if (request.Profile is null)
            return AdminInvalid;
        var profile = ValidateProfile(request.Profile, requirePeer: true);
        if (IsLocalEndpoint(profile))
            return AdminInvalidEndpoint;
        if (!File.Exists(Client) || !File.Exists(Tool))
            return AdminNotReady;
        if (HasService() && !OwnService())
            return AdminCollision;
        bool hadService = HasService();
        var previous = ReadProfile();
        if (previous == profile && HasTunnelAddress(profile.LocalAddress))
            return Probe(profile);
        if (previous != null && previous != profile && HasTunnelAddress(previous.LocalAddress))
            return AdminProfileInUse;
        try { ValidateRoutes(profile); }
        catch (InvalidOperationException) { return AdminNetworkConflict; }
        EnsureServiceDirectory();
        if ((File.Exists(ConfigPath) && !IsDirectPath(ConfigPath)) || (File.Exists(ProfilePath) && !IsDirectPath(ProfilePath)))
            return AdminCollision;
        byte[]? previousConfig = null;
        byte[]? encrypted = null;
        if (request.ProtectedKey != null || previous != profile)
        {
            previousConfig = File.Exists(ConfigPath) ? ReadServiceConfig() : null;
            byte[] key;
            if (request.ProtectedKey != null)
                key = ProtectedData.Unprotect(request.ProtectedKey, StageEntropy, DataProtectionScope.LocalMachine);
            else if (previousConfig != null && previous?.LocalPublicKey == profile.LocalPublicKey)
                key = ReadSavedTunnelKey(previousConfig);
            else
                return AdminInvalid;
            try
            {
                if (!IsKey(key) || Encoding.ASCII.GetString(RunToolAsync("pubkey", key, CancellationToken.None).GetAwaiter().GetResult())
                    != profile.LocalPublicKey)
                    return AdminInvalid;
                encrypted = ProtectTunnelConfiguration(profile, key);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        else if (!File.Exists(ConfigPath))
        {
            return AdminInvalid;
        }
        bool ready = false;
        try
        {
            if (encrypted != null)
            {
                WriteServiceFile(ConfigPath, encrypted, privateData: true);
                WriteServiceFile(ProfilePath, JsonSerializer.SerializeToUtf8Bytes(profile));
                File.Delete(HandshakePath);
            }
            if (RunCommand(Client, "/installtunnelservice", ConfigPath) != 0)
                return AdminFailed;
            for (int attempt = 0; attempt < 28 && !HasTunnelAddress(profile.LocalAddress); attempt++)
                Thread.Sleep(250);
            ready = OwnService() && HasTunnelAddress(profile.LocalAddress);
            return ready ? Probe(profile) : AdminNotReady;
        }
        finally
        {
            if (!ready && (encrypted != null || !hadService))
            {
                // 若注册后网卡未就绪，撤回本次服务，同时恢复上一份项目配置。
                bool removed = !OwnService() || RunCommand(Client, "/uninstalltunnelservice", TunnelName) == 0;
                if (removed && encrypted != null)
                {
                    if (previousConfig != null) WriteServiceFile(ConfigPath, previousConfig, privateData: true);
                    else File.Delete(ConfigPath);
                    if (previous != null) WriteServiceFile(ProfilePath, JsonSerializer.SerializeToUtf8Bytes(previous));
                    else File.Delete(ProfilePath);
                }
            }
        }
    }

    private static byte[] ReadServiceConfig()
    {
        using var file = File.OpenRead(ConfigPath);
        if (file.Length is < 1 or > 16_384)
            throw new InvalidOperationException("专用隧道配置文件无效。");
        byte[] encrypted = new byte[file.Length];
        file.ReadExactly(encrypted);
        return encrypted;
    }

    private static byte[] ReadSavedTunnelKey(byte[] encrypted)
    {
        byte[] configuration = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine);
        try
        {
            // 只读取本项目生成的加密配置，公钥仍由官方工具重新核对。
            ReadOnlySpan<byte> prefix = "[Interface]\nPrivateKey = "u8;
            var bytes = configuration.AsSpan();
            if (bytes.Length <= prefix.Length + 44 || !bytes.StartsWith(prefix) ||
                bytes[prefix.Length + 44] != '\n' || !IsKey(bytes.Slice(prefix.Length, 44)))
                throw new InvalidDataException("专属隧道保存的密钥无效。");
            return bytes.Slice(prefix.Length, 44).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(configuration); }
    }

    private static int WithOwnedProfile(Func<WireGuardProfile, int> apply)
    {
        if (!OwnService() || ReadProfile() is not { } profile || !HasTunnelAddress(profile.LocalAddress))
            return AdminNotReady;
        return apply(profile);
    }

    private static int Probe(WireGuardProfile profile)
    {
        // 主动发送一个隧道内探测包触发握手，连通性以官方工具的握手时间为准。
        var elapsed = Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(6);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var ping = new Ping();
            try { ping.Send(IPAddress.Parse(profile.CloudAddress), 450); }
            catch (PingException) { }
            var remaining = budget - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
                break;
            long latest = ReadLiveHandshake(remaining < TimeSpan.FromSeconds(3) ? remaining : TimeSpan.FromSeconds(3));
            if (IsRecentHandshake(latest))
            {
                WriteServiceFile(HandshakePath, Encoding.ASCII.GetBytes(latest.ToString(CultureInfo.InvariantCulture)));
                return 0;
            }
            if (attempt < 3 && budget - elapsed.Elapsed > TimeSpan.FromMilliseconds(650))
                Thread.Sleep(650);
            else
                break;
        }
        File.Delete(HandshakePath);
        return 0;
    }

    private static int Stop()
    {
        if (HasService() && !OwnService())
            return AdminCollision;
        if (OwnService() && RunCommand(Client, "/uninstalltunnelservice", TunnelName) != 0)
            return AdminFailed;
        if (ReadProfile() is null)
            return 0;
        File.Delete(HandshakePath);
        return SetFirewall(null, 0);
    }

    private static int SetFirewall(WireGuardProfile? profile, int port)
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;
            dynamic? existing;
            try { existing = policy.Rules.Item(FirewallName); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { existing = null; }
            if (existing is not null && (string)existing.Grouping != FirewallGroup)
                return AdminCollision;
            if (profile == null)
            {
                if (existing is not null) policy.Rules.Remove(FirewallName);
                return 0;
            }

            dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwRule", throwOnError: true)!)!;
            rule.Name = FirewallName;
            rule.Grouping = FirewallGroup;
            rule.Protocol = 6;
            rule.LocalAddresses = profile.LocalAddress;
            rule.RemoteAddresses = profile.CloudAddress;
            rule.LocalPorts = port.ToString(CultureInfo.InvariantCulture);
            rule.Direction = 1;
            rule.Action = 1;
            rule.Profiles = int.MaxValue;
            rule.Enabled = true;
            if (existing is not null) policy.Rules.Remove(FirewallName);
            try
            {
                policy.Rules.Add(rule);
            }
            catch (COMException)
            {
                if (existing is not null) policy.Rules.Add(existing);
                return AdminFirewallUnavailable;
            }
            return 0;
        }
        catch (COMException) { return AdminFirewallUnavailable; }
    }

    private static bool HasService()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath);
        return key != null;
    }

    private static bool OwnService()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath);
        return key?.GetValue("ImagePath") is string command && string.Equals(command,
            $"\"{Client}\" /tunnelservice \"{ConfigPath}\"", StringComparison.OrdinalIgnoreCase);
    }

    private static WireGuardProfile? ReadProfile()
    {
        try
        {
            if (!Directory.Exists(DirectoryPath) || !IsDirectPath(DirectoryPath) || !File.Exists(ProfilePath) || !IsDirectPath(ProfilePath))
                return null;
            using var file = File.OpenRead(ProfilePath);
            return file.Length <= 4_096 && JsonSerializer.Deserialize<WireGuardProfile>(file) is { } profile
                ? ValidateProfile(profile, requirePeer: true) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    private static bool HasTunnelAddress(string address) => NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
        adapter.Name == TunnelName && adapter.OperationalStatus == OperationalStatus.Up &&
        adapter.GetIPProperties().UnicastAddresses.Any(local => local.Address.ToString() == address));

    private static uint ReadPrivateHost(string value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != value)
            throw new InvalidOperationException("请输入标准格式的私网 IPv4 地址。");
        uint number = ToNumber(address);
        if ((number & 0xff000000u) != 0x0a000000u && (number & 0xfff00000u) != 0xac100000u &&
            (number & 0xffff0000u) != 0xc0a80000u)
            throw new InvalidOperationException("隧道地址须位于 10.0.0.0/8、172.16.0.0/12 或 192.168.0.0/16。");
        return number;
    }

    private static uint ToNumber(IPAddress address) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static bool IsKey(ReadOnlySpan<byte> key)
    {
        Span<byte> data = stackalloc byte[32];
        bool valid = key.Length == 44 && System.Buffers.Text.Base64.DecodeFromUtf8(key, data, out _, out int written) ==
            System.Buffers.OperationStatus.Done && written == 32 && data.IndexOfAnyExcept((byte)0) >= 0;
        CryptographicOperations.ZeroMemory(data);
        return valid;
    }

    private static long ReadHandshake()
    {
        try
        {
            return File.Exists(HandshakePath) && IsDirectPath(HandshakePath) &&
                new FileInfo(HandshakePath).Length <= 24 &&
                long.TryParse(File.ReadAllText(HandshakePath), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                ? value : 0;
        }
        catch (IOException) { return 0; }
    }

    private static bool IsRecentHandshake(long handshake)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return handshake >= now - 180 && handshake <= now + 5;
    }

    private static long ReadLiveHandshake(TimeSpan timeout, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var start = CreateCommand(Tool, "show", TunnelName, "latest-handshakes");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法查询 WireGuard 状态。");
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error)
                .WaitAsync(deadline.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            token.ThrowIfCancellationRequested();
            return 0;
        }
        string[] columns = output.GetAwaiter().GetResult().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return process.ExitCode == 0 && columns.Length == 2 && ReadProfile()?.CloudPublicKey == columns[0] &&
            long.TryParse(columns[1], NumberStyles.None, CultureInfo.InvariantCulture, out long timestamp) ? timestamp : 0;
    }

    private static async Task<byte[]> RunToolAsync(string command, byte[]? input, CancellationToken token)
    {
        if (!File.Exists(Tool))
            throw new InvalidOperationException("请先安装官方 WireGuard 客户端。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var start = CreateCommand(Tool, command);
        start.RedirectStandardInput = input != null;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法运行 WireGuard 工具。");
        using var stdout = new MemoryStream();
        try
        {
            var read = process.StandardOutput.BaseStream.CopyToAsync(stdout, timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            if (input != null)
            {
                await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.WriteAsync("\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), read, error).ConfigureAwait(false);
            if (process.ExitCode != 0 || stdout.Length is < 44 or > 46)
                throw new InvalidOperationException("WireGuard 工具未返回有效密钥。");
            return stdout.GetBuffer().AsSpan(0, 44).ToArray();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("WireGuard 工具执行超时。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stdout.GetBuffer());
        }
    }

    private static ProcessStartInfo CreateCommand(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ProgramFiles };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static int RunCommand(string executable, params string[] args)
    {
        using var process = Process.Start(CreateCommand(executable, args)) ?? throw new InvalidOperationException("无法启动 WireGuard。");
        if (process.WaitForExit(15_000)) return process.ExitCode;
        process.Kill();
        return AdminFailed;
    }

    private static bool IsDirectPath(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static void EnsureServiceDirectory()
    {
        var directory = Directory.CreateDirectory(DirectoryPath);
        if (!IsDirectPath(DirectoryPath))
            throw new InvalidOperationException("WireGuard 配置目录无效。");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var account in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.BuiltinUsersSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(account, null),
                account == WellKnownSidType.BuiltinUsersSid ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static void WriteServiceFile(string path, byte[] data, bool privateData = false)
    {
        var temporary = new FileInfo(path + "." + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = privateData
                ? temporary.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, PrivateFileSecurity())
                : temporary.Open(FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(data);
            temporary.MoveTo(path, overwrite: true);
        }
        finally
        {
            if (temporary.Exists && temporary.FullName != path)
                temporary.Delete();
        }
    }

    private static FileSecurity PrivateFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var account in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(account, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private static unsafe byte[] ProtectTunnelConfiguration(WireGuardProfile profile, byte[] privateKey)
    {
        byte[] start = "[Interface]\nPrivateKey = "u8.ToArray();
        byte[] rest = Encoding.ASCII.GetBytes($"\nAddress = {profile.LocalAddress}/30\n\n[Peer]\n" +
            $"PublicKey = {profile.CloudPublicKey}\nAllowedIPs = {profile.CloudAddress}/32\nEndpoint = {profile.Endpoint}\nPersistentKeepalive = 25\n");
        byte[] configuration = [.. start, .. privateKey, .. rest];
        try
        {
            fixed (byte* pointer = configuration)
            {
                // 官方隧道格式要求 DPAPI 描述为隧道名，系统服务须能跨用户解密。
                var data = new DataBlob { Size = configuration.Length, Data = (IntPtr)pointer };
                if (!CryptProtectData(ref data, TunnelName, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 5, out var result))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var encrypted = new byte[result.Size];
                    Marshal.Copy(result.Data, encrypted, 0, encrypted.Length);
                    return encrypted;
                }
                finally { _ = LocalFree(result.Data); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(configuration); }
    }

    private static unsafe bool VerifyPublisherSignature(string path)
    {
        fixed (char* filePath = path)
        {
            var file = new TrustFile { Size = (uint)sizeof(TrustFile), Path = (IntPtr)filePath };
            var data = new TrustData { Size = (uint)sizeof(TrustData), UiChoice = 2, UnionChoice = 1, File = (IntPtr)(&file) };
            var verify = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(IntPtr.Zero, ref verify, ref data) != 0)
                return false;
#pragma warning disable SYSLIB0057
            using var signedFile = X509Certificate.CreateFromSignedFile(path);
            using var signer = new X509Certificate2(signedFile);
#pragma warning restore SYSLIB0057
            return signer.GetNameInfo(X509NameType.SimpleName, forIssuer: false) == "WireGuard LLC";
        }
    }

    private sealed record Activation(WireGuardProfile Profile, byte[]? ProtectedKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Size; public IntPtr Data; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public IntPtr Path, FileHandle, Subject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr Policy, Sip;
        public uint UiChoice, Revocation, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State, Url;
        public uint Flags, Context;
        public IntPtr SignatureSettings;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
