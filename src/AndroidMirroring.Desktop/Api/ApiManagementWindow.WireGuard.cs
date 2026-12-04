using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Media;

namespace AndroidMirroring.Desktop;

public partial class ApiManagementWindow
{
    private readonly WireGuardService _wireGuard = new();
    private bool _checkingWireGuard;
    private bool _changingWireGuard;

    private async Task RefreshWireGuardCardAsync()
    {
        if (_checkingWireGuard || _lifetime is not { } lifetime)
            return;

        _checkingWireGuard = true;
        try
        {
            var status = await _wireGuard.ReadStatusAsync(lifetime.Token);
            if (_lifetime != lifetime || lifetime.IsCancellationRequested)
                return;

            var settings = Store.LoadSettings();
            var profile = _wireGuard.LoadProfile();
            var binding = settings.WireGuardBinding;
            bool listening = _services.Api.IsRunning && settings.HttpsPort != null &&
                profile != null && profile.LocalAddress == settings.ListenAddress;
            var cloudLog = listening ? FindCloudHealthCheck(profile!, settings) : null;
            SetWireGuardState(WireGuardClientState, !status.Installed ? "未安装" : "已安装",
                status.Installed ? "GreenBrush" : "MutedBrush");
            SetWireGuardState(WireGuardHandshakeState,
                status.HasHandshake ? "已握手" : status.Running ? "等待握手" : "未启动",
                status.HasHandshake ? "GreenBrush" : "AmberBrush");
            SetWireGuardState(WireGuardCloudState, cloudLog != null ? "已验收" : listening ? "待验收" : "待绑定",
                cloudLog != null ? "GreenBrush" : "AmberBrush");
            WireGuardCloudAddress.Text = profile?.CloudAddress ?? "—";
            WireGuardLocalAddress.Text = profile?.LocalAddress ?? "—";
            WireGuardApiAddress.Text = listening ? $"https://{settings.ListenAddress}:{settings.HttpsPort}" : "—";
            WireGuardConfigurationButton.Content = status.Installed ? "配置向导" : "安装 WireGuard";
            WireGuardCloudVerificationButton.IsEnabled = listening;
            WireGuardCopyAddressButton.IsEnabled = listening;
            WireGuardConfigurationButton.ToolTip = status.Version;
            WireGuardHandshakeState.ToolTip = status.Status;
            WireGuardCloudState.ToolTip = cloudLog == null ? null : $"最近成功请求 {cloudLog.Timestamp.ToLocalTime():g}";
            WireGuardRestoreListenerButton.IsEnabled = binding is not null && binding.LocalAddress == settings.ListenAddress;
            WireGuardStopTunnelButton.IsEnabled = status.Running;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException or
            UnauthorizedAccessException or NetworkInformationException or OperationCanceledException)
        {
            if (_lifetime == lifetime && !lifetime.IsCancellationRequested)
            {
                SetWireGuardState(WireGuardHandshakeState, "检测失败", "AmberBrush");
                WireGuardHandshakeState.ToolTip = error.Message;
                WireGuardCloudVerificationButton.IsEnabled = WireGuardCopyAddressButton.IsEnabled = false;
            }
        }
        finally { _checkingWireGuard = false; }
    }

    private void SetWireGuardState(System.Windows.Controls.TextBlock text, string value, string brush)
    {
        text.Text = value;
        text.Foreground = (Brush)FindResource(brush);
    }

    private async void OpenWireGuardWizard(object sender, RoutedEventArgs args) => await ShowWireGuardWizardAsync(false);

    private async void VerifyWireGuardFromCloud(object sender, RoutedEventArgs args) => await ShowWireGuardWizardAsync(true);

    private async Task ShowWireGuardWizardAsync(bool verifyOnly)
    {
        if (_changingWireGuard || _savingSettings || _lifetime is not { } lifetime)
            return;
        _changingWireGuard = true;
        try
        {
            int port = Store.LoadSettings().HttpsPort ?? 8766;
            var wizard = new WireGuardSetupWindow(_wireGuard, ApplyWireGuardBindingAsync, VerifyWireGuardCloudAsync,
                port, skipToVerification: verifyOnly);
            if (Window.GetWindow(this) is { } owner)
                wizard.Owner = owner;
            using var registration = lifetime.Token.Register(() => Dispatcher.InvokeAsync(wizard.Close));
            wizard.ShowDialog();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or Win32Exception or UnauthorizedAccessException)
        {
            ServicePageFeedback.Text = error.Message;
        }
        finally
        {
            _changingWireGuard = false;
            await RefreshWireGuardCardAsync();
        }
    }

    private async void CheckWireGuardConnection(object sender, RoutedEventArgs args)
    {
        if (_checkingWireGuard || _changingWireGuard || _lifetime is not { } lifetime)
            return;
        WireGuardConnectionButton.IsEnabled = false;
        try
        {
            var checkedStatus = await _wireGuard.CheckHandshakeAsync(lifetime.Token);
            if (_lifetime == lifetime)
                ServicePageFeedback.Text = checkedStatus.Status;
            await RefreshWireGuardCardAsync();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_lifetime == lifetime)
                ServicePageFeedback.Text = error.Message;
        }
        finally { WireGuardConnectionButton.IsEnabled = true; }
    }

    private void CopyWireGuardApiAddress(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        if (WireGuardCopyAddressButton.IsEnabled && Uri.TryCreate(WireGuardApiAddress.Text, UriKind.Absolute, out var uri))
        {
            Clipboard.SetText(uri.GetLeftPart(UriPartial.Authority));
            ServicePageFeedback.Text = "已复制 WireGuard API 地址。";
        }
    });

    private async Task ApplyWireGuardBindingAsync(WireGuardProfile profile, CancellationToken cancellationToken)
    {
        await WireGuardApiBinding.WaitForLocalAddressAsync(profile.LocalAddress, cancellationToken);
        var status = await _wireGuard.ReadStatusAsync(cancellationToken);
        if (!status.HasHandshake || !string.Equals(status.LocalAddress, profile.LocalAddress, StringComparison.Ordinal))
            throw new InvalidOperationException("请先完成项目隧道握手，再绑定 API。");

        var settings = Store.LoadSettings();
        int port = settings.HttpsPort ?? 8766;
        var certificates = ApiCertificates.Find(profile.LocalAddress);
        var certificate = certificates.FirstOrDefault(item => item.MatchesHost &&
            item.Thumbprint == settings.CertificateThumbprint) ?? certificates.FirstOrDefault(item => item.MatchesHost);
        string certificateNotice = certificate == null ? "\n将生成与隧道 IP 匹配的 HTTPS 证书。" : "";
        string restartNotice = _services.Api.IsRunning && (settings.ListenAddress != profile.LocalAddress ||
            settings.HttpPort != null || settings.TrustedProxyAddress.Length > 0 ||
            certificate?.Thumbprint != settings.CertificateThumbprint || settings.CertificateHost != profile.LocalAddress)
            ? "\n监听会重新启动，当前 API 连接可能中断。" : "";
        if (!ConfirmWireGuardChange("应用 WireGuard 监听",
                $"启用 HTTPS 监听 {profile.LocalAddress}:{port} 并关闭 HTTP。新增入站规则允许云端 {profile.CloudAddress} 访问该端口。{certificateNotice}{restartNotice}"))
            throw new InvalidOperationException("已取消绑定。");

        cancellationToken.ThrowIfCancellationRequested();
        certificate ??= ApiCertificates.Generate(profile.LocalAddress);
        await _wireGuard.ConfigureFirewallAsync(profile, port, cancellationToken);
        var binding = WireGuardApiBinding.Capture(settings, profile.LocalAddress, DateTimeOffset.UtcNow);
        await _services.Api.ApplySettingsAsync(settings with
        {
            Enabled = true,
            ListenAddress = profile.LocalAddress,
            HttpPort = null,
            HttpsPort = port,
            CertificateHost = profile.LocalAddress,
            CertificateThumbprint = certificate.Thumbprint,
            TrustedProxyAddress = "",
            WireGuardBinding = binding
        });
        LoadServiceSettings(Store.LoadSettings());
        ServicePageFeedback.Text = "已应用 WireGuard HTTPS 监听，请从云服务器验收。";
        await RefreshWireGuardCardAsync();
    }

    private Task<string> VerifyWireGuardCloudAsync(WireGuardProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = Store.LoadSettings();
        if (!_services.Api.IsRunning || settings.ListenAddress != profile.LocalAddress || settings.HttpsPort == null)
            throw new InvalidOperationException("请先启动绑定到 WireGuard 地址的 HTTPS API。");
        var log = FindCloudHealthCheck(profile, settings) ?? throw new InvalidOperationException(
            "尚未收到该云服务器成功的 HTTPS 健康检查，请在云端运行验收命令后重试。");
        return Task.FromResult($"云端验收通过 · 来源 {log.ClientIp} · 请求 ID {log.Id}");
    }

    private ApiRequestLog? FindCloudHealthCheck(WireGuardProfile profile, ApiServerSettings settings)
    {
        if (settings.WireGuardBinding is not { } binding || binding.LocalAddress != profile.LocalAddress ||
            settings.HttpPort != null || settings.TrustedProxyAddress.Length != 0)
            return null;
        return Store.ListRequestLogs(clientIp: profile.CloudAddress, since: binding.AppliedAt,
                httpStatus: 200, method: "GET", limit: 200)
            .FirstOrDefault(log => log.KeyId != null && log.Path == "/api/v3/health");
    }

    private async void RestoreWireGuardListener(object sender, RoutedEventArgs args)
    {
        if (_savingSettings || _changingWireGuard)
            return;
        ApiServerSettings? candidate = null;
        RunUi(() => candidate = Store.LoadSettings());
        if (candidate is not { } current)
            return;
        if (current.WireGuardBinding is not { } binding || current.ListenAddress != binding.LocalAddress ||
            !ConfirmWireGuardChange("恢复原 API 监听",
                $"将恢复原监听 {binding.PreviousListenAddress}。当前通过 WireGuard 调用的连接可能中断。"))
            return;
        await ApplyWireGuardStopAsync(stopTunnel: false);
    }

    private async void StopWireGuardTunnel(object sender, RoutedEventArgs args)
    {
        if (_savingSettings || _changingWireGuard)
            return;
        bool stopConfirmed = false, disableApi = false;
        RunUi(() =>
        {
            var current = Store.LoadSettings();
            bool usesTunnel = _wireGuard.LoadProfile()?.LocalAddress == current.ListenAddress;
            disableApi = usesTunnel && current.Enabled;
            if (disableApi && current.WireGuardBinding?.LocalAddress == current.ListenAddress)
            {
                var choice = ShowWireGuardQuestion("停止 WireGuard 隧道",
                    "通过项目隧道调用 API 的连接将中断。\n\n选「是」恢复原监听，选「否」停用 API。", MessageBoxButton.YesNoCancel);
                stopConfirmed = choice is MessageBoxResult.Yes or MessageBoxResult.No;
                disableApi = choice == MessageBoxResult.No;
            }
            else
            {
                stopConfirmed = ConfirmWireGuardChange("停止 WireGuard 隧道", disableApi
                    ? "API 正在使用该隧道地址。确认停用 API 后再停止项目隧道。"
                    : "停止项目隧道后，云服务器将暂时无法通过此隧道访问本机。");
            }
        });
        if (stopConfirmed)
            await ApplyWireGuardStopAsync(stopTunnel: true, disableApi: disableApi);
    }

    private async Task ApplyWireGuardStopAsync(bool stopTunnel, bool disableApi = false)
    {
        if (_lifetime is not { } lifetime)
            return;
        _changingWireGuard = true;
        bool apiChanged = false;
        try
        {
            var current = Store.LoadSettings();
            if (current.WireGuardBinding is { } binding && current.ListenAddress == binding.LocalAddress)
            {
                var restored = binding.Restore(current);
                if (stopTunnel && (disableApi || !current.Enabled))
                    restored = restored with { Enabled = false };
                await _services.Api.ApplySettingsAsync(restored);
                apiChanged = true;
                LoadServiceSettings(Store.LoadSettings());
            }
            else if (stopTunnel && current.Enabled && _wireGuard.LoadProfile()?.LocalAddress == current.ListenAddress)
            {
                if (!disableApi)
                    throw new InvalidOperationException("请先停用监听在隧道地址上的 API。");
                await _services.Api.ApplySettingsAsync(current with { Enabled = false });
                apiChanged = true;
                LoadServiceSettings(Store.LoadSettings());
            }
            if (stopTunnel)
                await _wireGuard.StopAsync(lifetime.Token);
            ServicePageFeedback.Text = stopTunnel ? "已停止项目 WireGuard 隧道。" : "已恢复原 API 监听。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_lifetime == lifetime)
                ServicePageFeedback.Text = stopTunnel && apiChanged
                    ? $"API 配置已应用，停止隧道未完成。{error.Message}"
                    : error.Message;
        }
        finally
        {
            _changingWireGuard = false;
            await RefreshWireGuardCardAsync();
        }
    }

    private static bool ConfirmWireGuardChange(string title, string message) =>
        ShowWireGuardQuestion(title, message, MessageBoxButton.OKCancel) == MessageBoxResult.OK;

    private static MessageBoxResult ShowWireGuardQuestion(string title, string message, MessageBoxButton buttons)
    {
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ??
            Application.Current.MainWindow;
        return owner == null
            ? MessageBox.Show(message, title, buttons, MessageBoxImage.Information)
            : MessageBox.Show(owner, message, title, buttons, MessageBoxImage.Information);
    }
}

internal sealed record WireGuardApiBinding(string LocalAddress, DateTimeOffset AppliedAt, bool PreviousEnabled,
    string PreviousListenAddress, int? PreviousHttpPort, int? PreviousHttpsPort, string PreviousCertificateThumbprint,
    string PreviousCertificateHost, string PreviousTrustedProxyAddress)
{
    internal static WireGuardApiBinding Capture(ApiServerSettings settings, string localAddress, DateTimeOffset appliedAt) =>
        settings.WireGuardBinding is { } previous && previous.LocalAddress == settings.ListenAddress
            ? previous with { LocalAddress = localAddress, AppliedAt = appliedAt }
            : new(localAddress, appliedAt, settings.Enabled, settings.ListenAddress, settings.HttpPort, settings.HttpsPort,
                settings.CertificateThumbprint, settings.CertificateHost, settings.TrustedProxyAddress);

    internal ApiServerSettings Restore(ApiServerSettings current) => current with
    {
        Enabled = PreviousEnabled,
        ListenAddress = PreviousListenAddress,
        HttpPort = PreviousHttpPort,
        HttpsPort = PreviousHttpsPort,
        CertificateThumbprint = PreviousCertificateThumbprint,
        CertificateHost = PreviousCertificateHost,
        TrustedProxyAddress = PreviousTrustedProxyAddress,
        WireGuardBinding = null
    };

    internal static async Task WaitForLocalAddressAsync(string address, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(address, out _))
            throw new InvalidOperationException("WireGuard 本机隧道地址无效。");

        var deadline = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (WireGuardService.IsAddressReady(address))
                return;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(10));

        throw new InvalidOperationException("WireGuard 本机地址尚未就绪。请检查项目隧道，再重新启用 API 或恢复原监听。");
    }
}
