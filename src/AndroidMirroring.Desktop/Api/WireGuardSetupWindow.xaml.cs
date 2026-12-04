using System.ComponentModel;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AndroidMirroring.Desktop;

public partial class WireGuardSetupWindow : Window
{
    private static readonly string[] StepNames = ["安装客户端", "配置隧道", "云端配置", "绑定 API", "云端验收"];
    private readonly WireGuardService _service;
    private readonly Func<WireGuardProfile, CancellationToken, Task> _applyApi;
    private readonly Func<WireGuardProfile, CancellationToken, Task<string>> _verifyApi;
    private readonly int _httpsPort;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Panel[] _sections;
    private readonly bool _verificationOnly;
    private WireGuardProfile? _profile;
    private byte[]? _privateKey;
    private int _step;
    private bool _installed;
    private bool _busy;
    private bool _checkingHandshake;
    private bool _closed;

    private bool CanClose => !_busy || _checkingHandshake;

    internal WireGuardSetupWindow(WireGuardService service, Func<WireGuardProfile, CancellationToken, Task> applyApi,
        Func<WireGuardProfile, CancellationToken, Task<string>> verifyApi, int httpsPort = 8766,
        bool skipToVerification = false)
    {
        _service = service;
        _applyApi = applyApi;
        _verifyApi = verifyApi;
        _httpsPort = httpsPort;
        InitializeComponent();
        _sections = [InstallStep, TunnelStep, CloudStep, BindingStep, ValidationStep];
        _profile = service.LoadProfile();
        if (_profile is { } saved)
        {
            Endpoint.Text = saved.Endpoint;
            CloudIp.Text = saved.CloudAddress;
            LocalIp.Text = saved.LocalAddress;
            CloudPublicKey.Text = saved.CloudPublicKey;
        }
        _verificationOnly = skipToVerification && _profile != null;
        ShowStep(_verificationOnly ? 4 : 0);
        if (_verificationOnly)
            PrepareValidation(_profile!);
        else
            Loaded += DetectClient;
        Closing += CloseDuringOperation;
        Closed += (_, _) =>
        {
            _closed = true;
            ClearPrivateKey();
            if (_busy)
                _lifetime.Cancel();
            else
                _lifetime.Dispose();
        };
    }

    private void ShowStep(int step)
    {
        if (_step != step)
            StepScroll.ScrollToTop();
        _step = step;
        for (int index = 0; index < _sections.Length; index++)
            _sections[index].Visibility = index == step ? Visibility.Visible : Visibility.Collapsed;
        var muted = (Brush)FindResource("MutedBrush");
        var foreground = (Brush)FindResource("TextBrush");
        var blue = (Brush)FindResource("BlueBrush");
        var green = (Brush)FindResource("GreenBrush");
        var completedText = (Brush)FindResource("CanvasBrush");
        var inactive = (Brush)FindResource("HoverBrush");
        Steps.ItemsSource = StepNames.Select((label, index) => new StepDisplay(label, (index + 1).ToString(),
            index == step ? blue : !_verificationOnly && index < step ? green : inactive,
            !_verificationOnly && index < step ? completedText : foreground, index == step ? foreground : muted)).ToArray();
        Back.Visibility = step is 0 or 4 ? Visibility.Collapsed : Visibility.Visible;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        Next.Content = _step switch
        {
            0 when !_installed => "安装 WireGuard",
            2 when _checkingHandshake => "检测中…",
            2 => "检测握手",
            3 => "绑定 API",
            4 => "完成",
            _ => "下一步"
        };
        Cancel.Content = _step == 4 || _checkingHandshake ? "关闭" : "取消";
        Cancel.IsEnabled = CanClose;
        Back.IsEnabled = !_busy;
        Next.IsEnabled = !_busy && (_step != 2 || CloudPublicKey.Text.Trim().Length == 44);
        foreach (var panel in _sections) panel.IsEnabled = !_busy;
    }

    private async void DetectClient(object sender, RoutedEventArgs e) => await WorkAsync(UpdateClientAsync);

    private async Task UpdateClientAsync()
    {
        var status = await _service.ReadStatusAsync(_lifetime.Token);
        _installed = status.Installed;
        ClientState.Text = _installed ? $"已安装 WireGuard {status.Version}".TrimEnd() : "尚未安装 WireGuard";
        ClientState.Foreground = (Brush)FindResource(_installed ? "GreenBrush" : "AmberBrush");
        ShowStep(0);
    }

    private async void NextClicked(object sender, RoutedEventArgs e)
    {
        if (_step == 4)
        {
            if (!_busy) Close();
            return;
        }

        await WorkAsync(async () =>
        {
            switch (_step)
            {
                case 0:
                    if (!_installed)
                    {
                        SetFeedback("正在下载安装包，随后会请求管理员授权。");
                        await _service.InstallClientAsync(_lifetime.Token);
                        await UpdateClientAsync();
                    }
                    if (_installed) ShowStep(1);
                    break;
                case 1:
                    await PrepareProfileAsync();
                    ShowStep(2);
                    break;
                case 2:
                    await CheckHandshakeAsync();
                    break;
                case 3:
                    SetFeedback("正在核对防火墙和 API 监听配置。");
                    await _applyApi(_profile!, _lifetime.Token);
                    PrepareValidation(_profile!);
                    SetFeedback("API 已绑定。请从云服务器发起只读验收请求。");
                    ShowStep(4);
                    break;
            }
        }, checkingHandshake: _step == 2);
    }

    private async Task CheckHandshakeAsync()
    {
        var profile = WireGuardService.ValidateProfile(_profile! with { CloudPublicKey = CloudPublicKey.Text }, requirePeer: true);
        var token = _lifetime.Token;
        SetFeedback($"Windows 正在检测 WireGuard 握手，最多等待 {WireGuardService.HandshakeTimeout.TotalSeconds:0} 秒。请处理管理员授权提示，也可关闭向导取消等待。");
        // 允许关闭向导时立即清理界面持有的私钥，后台调用只使用自己的副本。
        byte[]? privateKey = _privateKey?.ToArray();
        try
        {
            var status = await _service.ActivateAsync(profile, privateKey, token);
            token.ThrowIfCancellationRequested();
            if (!status.HasHandshake)
            {
                SetFeedback(status.Running
                    ? $"Windows 隧道已启动，但尚未完成握手（{profile.Endpoint}）。仅凭这一结果无法判断故障在哪一端。请检查 Windows 的 VPN 路由，并在云端核对 UDP 放行和公钥配置。"
                    : "Windows 未检测到项目隧道已就绪。请先检查本机 WireGuard 服务、隧道地址和管理员授权，再检测云端握手。",
                    error: true);
                return;
            }
            _profile = profile;
            ClearPrivateKey();
            ApiAddress.Text = GetApiAddress(profile);
            SetFeedback("WireGuard 已握手。现在可以绑定 Windows 的 HTTPS API。");
            ShowStep(3);
        }
        catch (TimeoutException error)
        {
            token.ThrowIfCancellationRequested();
            SetFeedback(error.Message, error: true);
        }
        finally
        {
            if (privateKey != null)
                CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    private async Task PrepareProfileAsync()
    {
        var draft = WireGuardService.ValidateProfile(new(Endpoint.Text, LocalIp.Text, CloudIp.Text, ""), requirePeer: false);
        WireGuardService.ValidateRemoteEndpoint(draft);
        WireGuardService.ValidateRoutes(draft);
        var saved = _service.LoadProfile();
        if (saved != null)
        {
            var draftWithSavedKeys = draft with { LocalPublicKey = saved.LocalPublicKey, CloudPublicKey = saved.CloudPublicKey };
            if (saved != draftWithSavedKeys && (await _service.ReadStatusAsync(_lifetime.Token)).Running)
                throw new InvalidOperationException(WireGuardService.DescribeProfileConflict(saved, draftWithSavedKeys));
        }
        // 编辑地址时保留已保存的身份，用户主动换钥后的草稿也能继续使用。
        var existing = _privateKey != null ? _profile : saved;
        if (existing != null)
            _profile = draft with
            {
                LocalPublicKey = existing.LocalPublicKey,
                CloudPublicKey = string.IsNullOrWhiteSpace(CloudPublicKey.Text) ? existing.CloudPublicKey : CloudPublicKey.Text
            };
        else
        {
            _profile = draft;
            await GenerateLocalKeyAsync();
        }
        RefreshCloudFields();
    }

    private async Task GenerateLocalKeyAsync()
    {
        var key = await _service.GenerateKeyAsync(_lifetime.Token);
        ClearPrivateKey();
        _privateKey = key.PrivateKey;
        _profile = _profile! with { LocalPublicKey = key.PublicKey, CloudPublicKey = "" };
    }

    private void RefreshCloudFields()
    {
        if (_profile is not { } profile) return;
        PublicKey.Text = profile.LocalPublicKey;
        CloudPublicKey.Text = profile.CloudPublicKey;
        int port = new Uri("udp://" + profile.Endpoint).Port;
        CloudSummary.Text = $"隧道名称    wg-mirror\n云端隧道 IP {profile.CloudAddress}/30\n监听端口    UDP {port}\nWindows Peer {profile.LocalAddress}/32";
    }

    private async void RegenerateKey(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        if ((await _service.ReadStatusAsync(_lifetime.Token)).Running)
            throw new InvalidOperationException("当前专用隧道仍在运行。请先恢复原 API 监听并停止隧道，再重新生成公钥。");
        await GenerateLocalKeyAsync();
        RefreshCloudFields();
        SetFeedback("已生成新公钥。请在云端应用更新后的 Peer 配置。");
    });

    private void PrepareValidation(WireGuardProfile profile)
    {
        CloudValidation.Text = $"""
            read -rs -p '输入 API 密钥：' mirror_key; printf '\n'
            printf 'header = "Authorization: Bearer %s"\n' "$mirror_key" |
              curl --config - --noproxy '*' --cacert ./mirror-api.pem -i --connect-timeout 5 --max-time 10 \
              '{GetApiAddress(profile)}/api/v3/health'
            unset mirror_key
            """;
    }

    private string GetApiAddress(WireGuardProfile profile) => $"https://{profile.LocalAddress}:{_httpsPort}";

    private async void CheckValidation(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        if (_profile != null)
            SetFeedback(await _verifyApi(_profile, _lifetime.Token));
    });

    private void CopyCloudSetup(object sender, RoutedEventArgs e) => Copy(() => WireGuardService.BuildCloudSetup(_profile!),
        "已复制首次部署命令，请到自有 Ubuntu 云服务器终端运行。");
    private void CopyCloudPeer(object sender, RoutedEventArgs e) => Copy(() => WireGuardService.BuildCloudPeer(_profile!),
        "已复制 Windows Peer 配置，请在云端现有隧道中添加或更新对应的 Peer。");
    private void CopyCloudCheck(object sender, RoutedEventArgs e) => Copy(WireGuardService.BuildCloudCheck,
        "已复制只读检查命令，请到自有 Ubuntu 云服务器终端运行。");
    private void CopyPublicKey(object sender, RoutedEventArgs e) => Copy(() => PublicKey.Text,
        "已复制 Windows 公钥，对应云端 Windows Peer 的 PublicKey。");
    private void CopyValidation(object sender, RoutedEventArgs e) => Copy(() => CloudValidation.Text,
        "已复制验收命令，请在云端保存证书的目录下运行。");

    private void Copy(Func<string> read, string feedback)
    {
        try
        {
            Clipboard.SetText(read());
            SetFeedback(feedback);
        }
        catch (ExternalException)
        {
            SetFeedback("剪贴板暂不可用，请重试。", error: true);
        }
        catch (InvalidOperationException error)
        {
            SetFeedback(error.Message, error: true);
        }
    }

    private void CloudPublicKeyChanged(object sender, TextChangedEventArgs e)
    {
        if (_sections != null) UpdateButtons();
    }

    private void SetFeedback(string message, bool error = false)
    {
        Feedback.Text = message;
        Feedback.Foreground = (Brush)FindResource(error ? "AmberBrush" : "MutedBrush");
    }

    private async Task WorkAsync(Func<Task> action, bool checkingHandshake = false)
    {
        if (_busy || _closed) return;
        _busy = true;
        _checkingHandshake = checkingHandshake;
        UpdateButtons();
        SetFeedback("");
        try { await action(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException)
        {
            if (!_closed)
                SetFeedback(error.Message, error: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
            HttpRequestException or CryptographicException or OperationCanceledException)
        {
            if (!_closed)
                SetFeedback("操作未完成。请检查网络、Windows 权限和 WireGuard 客户端状态后重试。", error: true);
        }
        finally
        {
            _busy = false;
            _checkingHandshake = false;
            if (_closed)
                _lifetime.Dispose();
            else
                UpdateButtons();
        }
    }

    private void GoBack(object sender, RoutedEventArgs e)
    {
        if (!_busy && _step is > 0 and < 4)
        {
            SetFeedback("");
            ShowStep(_step - 1);
        }
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (CanClose) Close();
    }

    private void CloseOnEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !CanClose)
            return;
        e.Handled = true;
        Close();
    }

    private void CloseDuringOperation(object? sender, CancelEventArgs e) => e.Cancel = !CanClose;

    private void ClearPrivateKey()
    {
        if (_privateKey != null)
            CryptographicOperations.ZeroMemory(_privateKey);
        _privateKey = null;
    }

    private sealed record StepDisplay(string Label, string Number, Brush Background, Brush Foreground, Brush LabelBrush);
}
