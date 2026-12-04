using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AndroidMirroring.Desktop;

public partial class ApiManagementWindow : UserControl
{
    private static readonly HttpClient PublicClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions DisplayJson = new(JsonSerializerDefaults.Web)
        { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    private readonly ApplicationServices _services;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _lifetime;
    private bool _ready;
    private bool _savingSettings;
    private bool _checkingApkTools;
    private bool _automaticApkCheckIssued;
    private bool _refreshingCertificates;
    private string _certificateThumbprint = "";
    private string? _lastCertificateHost;
    private Action? _dialogAction;
    private IInputElement? _returnFocus;
    private string? _editKeyId;
    private DateTimeOffset? _editOriginalExpiry;
    private LogFilter _logFilter = new(null, null, null, null, null, DateTimeOffset.UtcNow);
    private int _logPage;
    private ApiRequestLog? _requestDetails;
    private AdbCommandOption[] _commandOptions = [];
    private AdbCommandOption[] _visibleCommandOptions = [];
    private HashSet<string> _savedAdbCommands = new(StringComparer.Ordinal);
    private IReadOnlyList<ApiDocumentEndpoint> _documentEndpoints = [];
    private ApiDocumentEndpoint? _installationCallback;
    private ApiDocumentEndpoint? _documentEndpoint;
    private (string Method, string Path) _preferredEndpoint = ("POST", "/api/v3/adb/instant");
    private readonly HashSet<string> _expandedDocumentGroups = ["即时 ADB 命令"];
    private bool _updatingDocumentCatalog;
    private bool _documentSearchActive;

    private ApiStore Store => _services.Api.Store;

    internal event EventHandler? DialogVisibilityChanged;
    internal bool IsDialogOpen => DialogOverlay.Visibility == Visibility.Visible;

    public ApiManagementWindow(ApplicationServices services)
    {
        _services = services;
        InitializeComponent();
        _statusTimer.Tick += RefreshApiStatus;
    }

    private void PanelLoaded(object sender, RoutedEventArgs args)
    {
        if (_lifetime != null)
            return;

        _lifetime = new();
        if (!_ready)
        {
            RunUi(() =>
            {
                var settings = Store.LoadSettings();
                LoadServiceSettings(settings);
                LoadConfigurationSettings(settings);
                LoadCommandSettings(settings);
                LoadKeys();
                LogAge.ItemsSource = new Choice<int?>[] { new(24, "最近 24 小时"), new(168, "最近 7 天"), new(null, "全部时间") };
                LogMethod.ItemsSource = new Choice<string?>[] { new(null, "全部"), new("GET", "GET"), new("POST", "POST") };
                LogPageSize.ItemsSource = new Choice<int>[] { new(20, "每页 20 条"), new(50, "每页 50 条") };
                LogAge.SelectedIndex = LogMethod.SelectedIndex = LogPageSize.SelectedIndex = 0;
                LocalAdbChoices.ItemsSource = new Choice<string[]>[]
                {
                    new(["version"], "ADB 版本"), new(["help"], "命令帮助"),
                    new(["server-status"], "服务状态"), new(["host-features"], "主机功能"),
                    new(["mdns", "check"], "mDNS 状态"), new(["mdns", "services"], "mDNS 发现结果"),
                    new(["forward", "--list"], "现有正向转发")
                };
                LocalAdbChoices.SelectedIndex = 0;
                _ready = true;
            });
        }
        UpdatePanelVisibility();
    }

    private void PanelUnloaded(object sender, RoutedEventArgs args)
    {
        var lifetime = _lifetime;
        _lifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
        UpdatePanelVisibility();
        DiagnosticButton.IsEnabled = TestButton.IsEnabled = true;
        TestHttpsButton.IsEnabled = true;
        _automaticApkCheckIssued = false;
    }

    private void PanelVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => UpdatePanelVisibility();

    private void UpdatePanelVisibility()
    {
        if (!_ready)
            return;
        if (_lifetime != null && IsVisible)
        {
            RefreshApiStatus(this, EventArgs.Empty);
            _statusTimer.Start();
            StartAutomaticApkCheck();
            if (ApiNavigation.SelectedItem == ApiServiceTab)
                _ = RefreshWireGuardCardAsync();
            return;
        }

        _statusTimer.Stop();
        TemporaryKey.Clear();
        if (IsDialogOpen)
            CloseOverlay(restoreFocus: false);
    }

    private void NavigationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || args.OriginalSource != ApiNavigation)
            return;

        bool showingLogs = ApiNavigation.SelectedItem == ApiLogsTab;
        LogRefresh.Visibility = showingLogs ? Visibility.Visible : Visibility.Collapsed;
        PageFeedback.Text = "";
        TemporaryKey.Clear();
        if (showingLogs)
            RunUi(StartLogQuery);
        else if (ApiNavigation.SelectedItem == ApiConfigurationTab && IsVisible)
            StartAutomaticApkCheck();
        else if (ApiNavigation.SelectedItem == ApiServiceTab && IsVisible)
            _ = RefreshWireGuardCardAsync();
    }

    private void LoadKeys()
    {
        var keys = Store.ListKeys();
        KeyGrid.ItemsSource = keys.Select(key => new KeyRow(key, KeyStateBrush(key))).ToArray();
        KeyEmpty.Visibility = keys.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string? selected = (LogKey.SelectedItem as Choice<string?>)?.Value;
        LogKey.ItemsSource = new Choice<string?>[] { new(null, "全部密钥") }
            .Concat(keys.Select(key => new Choice<string?>(key.Id, $"{key.Policy.Name} · {Mask(key.Suffix)}"))).ToArray();
        LogKey.SelectedItem = LogKey.Items.Cast<Choice<string?>>().FirstOrDefault(item => item.Value == selected);
    }
    private Brush KeyStateBrush(ApiKeyInfo key) => (Brush)FindResource(key.IsActive ? "GreenBrush"
        : key.IsRevoked || IsExpired(key) ? "AmberBrush" : "MutedBrush");

    private static bool IsExpired(ApiKeyInfo key) => key.Policy.ExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow;

    private static string Mask(string? suffix) => string.IsNullOrWhiteSpace(suffix) ? "—" : $"•••• {suffix}";

    private static DateTime? ExpirationDate(DateTimeOffset? expiry)
    {
        if (expiry is not { } value)
            return null;

        var local = value.LocalDateTime;
        return local.Date > DateTime.MinValue.Date && value == StartOfLocalDate(local.Date)
            ? local.Date.AddDays(-1) : local.Date;
    }

    private static DateTimeOffset? ReadExpiration(DatePicker picker, bool hasExpiry, DateTimeOffset? previous = null)
    {
        if (!hasExpiry)
            return null;
        if (picker.SelectedDate is not { } date || date.Date == DateTime.MaxValue.Date)
            throw new ArgumentException("请选择有效日期。");
        if (ExpirationDate(previous) == date.Date)
            return previous;

        return StartOfLocalDate(date.Date.AddDays(1));
    }

    private static DateTimeOffset StartOfLocalDate(DateTime date)
    {
        var start = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
        var zone = TimeZoneInfo.Local;
        // 某些时区在午夜切换夏令时，按次日首次存在的本地时间到期。
        while (zone.IsInvalidTime(start))
            start = start.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(start) ? zone.GetAmbiguousTimeOffsets(start).Max() : zone.GetUtcOffset(start);
        return new DateTimeOffset(start, offset);
    }

    private void CreateKeyClicked(object sender, RoutedEventArgs args)
    {
        CreateName.Clear();
        CreateNeverExpires.IsChecked = true;
        CreateExpiry.SelectedDate = null;
        CreateExpiry.DisplayDate = DateTime.Today;
        ShowOverlay(CreatePanel, "创建 API Key", 610, "创建密钥", CreateKey, initialFocus: CreateName);
    }

    private void CreateKey()
    {
        string name = CreateName.Text.Trim();
        if (name.Length == 0)
            throw new ArgumentException("请输入调用方名称。");
        var expiry = ReadExpiration(CreateExpiry, CreateSpecificExpiry.IsChecked == true);
        if (expiry is { } date && date <= DateTimeOffset.UtcNow)
            throw new ArgumentException("新密钥的有效期必须晚于当前时间。");
        ShowCreated(Store.CreateKey(name, expiry), "API Key 已创建");
        LoadKeys();
    }

    private void ShowCreated(ApiKeyCreation creation, string heading)
    {
        var key = creation.Key;
        CreatedDescription.Text = $"{key.Policy.Name} · {(key.IsActive ? "已启用" : "未启用")}";
        CreatedKey.Text = creation.Secret;
        CreatedSigningKey.Text = creation.CallbackSecret;
        ShowOverlay(CreatedPanel, heading, 740, "设置权限", () => EditKey(key.Id), "完成");
    }

    private void EditKeyClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: KeyRow row })
            RunUi(() => EditKey(row.Key.Id));
    }

    private void EditKey(string id)
    {
        var key = ReadKey(id);
        var policy = key.Policy;
        _editKeyId = id;
        DialogKeySuffix.Text = Mask(key.Suffix);
        _editOriginalExpiry = policy.ExpiresAt;
        EditPermissionTabs.SelectedIndex = 0;
        EditName.Text = policy.Name;
        EditNeverExpires.IsChecked = policy.ExpiresAt == null;
        EditSpecificExpiry.IsChecked = policy.ExpiresAt != null;
        EditExpiry.SelectedDate = ExpirationDate(policy.ExpiresAt);
        EditExpiry.DisplayDate = EditExpiry.SelectedDate ?? DateTime.Today;
        HttpsOnlyInput.IsChecked = policy.HttpsOnly;
        CallbackInput.Text = policy.CallbackUrl;
        PermissionList.ItemsSource = ApiOpenApi.Permissions.GroupBy(option => option.Category)
            .Select(group => new PermissionGroupOption(group.Key, group.Select(option =>
                new PermissionOption(option.Label, option.Permission, key.HasPermission(option.Permission))).ToArray())).ToArray();
        var commandOptions = BuildAdbCommandOptions(Store.LoadSettings().EnabledAdbCommands,
            policy.InstantAdbCommands, policy.DeferredAdbCommands);
        KeyAdbCommandChoices.ItemsSource = commandOptions.Where(command => command.SupportsInstant || command.SupportsDeferred).ToArray();
        var installOptions = commandOptions.Where(command => command.UsesApkEndpoint && command.Name != "uninstall").ToArray();
        KeyApkInstallChoices.ItemsSource = installOptions;
        foreach (var command in installOptions)
            if (policy.ApkInstallCommands?.Contains(command.Name, StringComparer.Ordinal) == true)
                KeyApkInstallChoices.SelectedItems.Add(command);
        SplitApkUploadInput.IsChecked = policy.AllowSplitApkUpload;

        var devices = _services.Devices.List();
        GroupChoices.ItemsSource = devices.Select(device => device.Group).Concat(policy.DeviceGroups)
            .Select(group => string.IsNullOrWhiteSpace(group) ? ApiKeyPolicy.UngroupedDeviceGroup : group)
            .Append(ApiKeyPolicy.UngroupedDeviceGroup).Distinct(StringComparer.Ordinal)
            .Select(group => new Choice<string>(group, GroupLabel(group))).OrderBy(group => group.Label).ToArray();
        var deviceOptions = devices.Select(device => new DevicePermissionOption(device.Id, device.Name, device.Group, true))
            .Concat(policy.DeviceIds.Select(deviceId => new DevicePermissionOption(deviceId, deviceId, null, false)))
            .DistinctBy(device => device.Id).ToArray();
        var deviceView = CollectionViewSource.GetDefaultView(deviceOptions);
        deviceView.SortDescriptions.Add(new(nameof(DevicePermissionOption.ScopeOrder), ListSortDirection.Ascending));
        deviceView.SortDescriptions.Add(new(nameof(DevicePermissionOption.Label), ListSortDirection.Ascending));
        if (deviceView is ICollectionViewLiveShaping { CanChangeLiveSorting: true } sortable)
            sortable.IsLiveSorting = true;
        DeviceChoices.ItemsSource = deviceView;
        foreach (Choice<string> group in GroupChoices.Items)
        {
            if (policy.DeviceGroups.Contains(group.Value, StringComparer.Ordinal))
                GroupChoices.SelectedItems.Add(group);
        }
        foreach (var device in deviceOptions)
        {
            if (policy.DeviceIds.Contains(device.Id, StringComparer.Ordinal))
                DeviceChoices.SelectedItems.Add(device);
        }
        LegacyPolicyNotice.Visibility = policy.UseExpandedScopes ? Visibility.Collapsed : Visibility.Visible;
        ShowOverlay(EditPanel, "编辑权限", 1120, "保存权限", SaveKey, initialFocus: EditName);
        UpdatePermissionPreview();
    }

    private ApiKeyInfo ReadKey(string? id) => id != null && Store.FindKey(id) is { IsRevoked: false } key
        ? key : throw new InvalidOperationException("密钥已撤销或不存在。");

    private void SaveKey()
    {
        var key = ReadKey(_editKeyId);
        var name = EditName.Text.Trim();
        if (name.Length == 0)
            throw new ArgumentException("请输入调用方名称。");
        var permissions = PermissionList.Items.Cast<PermissionGroupOption>().SelectMany(group => group.Permissions).Where(item => item.Selected)
            .Aggregate(ApiPermission.None, (value, item) => value | item.Permission);
        var commands = KeyAdbCommandChoices.Items.Cast<AdbCommandOption>().ToArray();
        string callback = CallbackInput.Text.Trim();
        if (callback.Length != 0 && (!TryHttps(callback, out var callbackUri) || callbackUri.Port != 443 ||
            callbackUri.Query.Length != 0 || callbackUri.Fragment.Length != 0))
            throw new ArgumentException("回调地址须使用 HTTPS 和 443 端口，且不能包含账户信息、查询参数或片段。");

        var expiry = ReadExpiration(EditExpiry, EditSpecificExpiry.IsChecked == true, key.Policy.ExpiresAt);
        if (expiry is { } date && expiry != key.Policy.ExpiresAt && date <= DateTimeOffset.UtcNow)
            throw new ArgumentException("请选择尚未到期的有效日期。");
        Store.SaveKey(key.Id, key.Policy with
        {
            Name = name,
            ExpiresAt = expiry,
            UseExpandedScopes = true,
            DeviceGroups = SelectedDeviceGroups(),
            DeviceIds = SelectedDevices(),
            Permissions = permissions,
            AllowSplitApkUpload = SplitApkUploadInput.IsChecked == true && (permissions & ApiPermission.UploadApk) != 0,
            ApkInstallCommands = KeyApkInstallChoices.SelectedItems.Cast<AdbCommandOption>().Select(command => command.Name).ToArray(),
            InstantAdbCommands = commands.Where(command => command.Instant && command.SupportsInstant).Select(command => command.Name).ToArray(),
            DeferredAdbCommands = commands.Where(command => command.Deferred && command.SupportsDeferred).Select(command => command.Name).ToArray(),
            HttpsOnly = HttpsOnlyInput.IsChecked == true,
            CallbackUrl = callback
        });
        CloseOverlay();
        LoadKeys();
        PageFeedback.Text = "权限已保存。";
    }

    private static string GroupLabel(string group) => group == ApiKeyPolicy.UngroupedDeviceGroup ? "未分组" : group;

    private string[] SelectedDeviceGroups() => GroupChoices.SelectedItems.Cast<Choice<string>>().Select(item => item.Value).ToArray();

    private string[] SelectedDevices() => DeviceChoices.SelectedItems.Cast<DevicePermissionOption>().Select(item => item.Id).ToArray();

    private void EditPermissionChanged(object sender, RoutedEventArgs args)
    {
        if (EditPanel is { IsVisible: true })
            UpdatePermissionPreview();
    }

    private void PermissionListWheel(object sender, MouseWheelEventArgs args)
    {
        if (sender is ScrollViewer list && (args.Delta > 0 ? list.VerticalOffset == 0 : list.VerticalOffset >= list.ScrollableHeight))
        {
            args.Handled = true;
            DialogScroll.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
                { RoutedEvent = MouseWheelEvent });
        }
    }

    private void ScopeToggleKeyPressed(object sender, KeyEventArgs args)
    {
        if (sender is ToggleButton toggle && args.Key is Key.Down or Key.Enter)
        {
            args.Handled = true;
            toggle.IsChecked = true;
        }
    }

    private void ScopePopupOpened(object? sender, EventArgs args)
    {
        if (sender is not Popup popup)
            return;
        var choices = popup == GroupPopup ? GroupChoices : popup == DevicePopup ? DeviceChoices : KeyApkInstallChoices;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!popup.IsOpen)
                return;
            choices.Focus();
            if (choices.Items.Count == 0)
                return;
            var option = choices.SelectedItem ?? choices.Items[0];
            choices.ScrollIntoView(option);
            choices.UpdateLayout();
            (choices.ItemContainerGenerator.ContainerFromItem(option) as ListBoxItem)?.Focus();
        }));
    }

    private void ScopeChoicesKeyPressed(object sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Escape or Key.Enter or Key.Tab))
            return;
        args.Handled = true;
        var toggle = sender == GroupChoices ? GroupDropDown : sender == DeviceChoices ? DeviceDropDown : ApkInstallDropDown;
        toggle.IsChecked = false;
        toggle.Focus();
        if (args.Key == Key.Tab)
            toggle.MoveFocus(new TraversalRequest(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
    }

    private void UpdatePermissionPreview()
    {
        var groups = SelectedDeviceGroups();
        var devices = SelectedDevices();
        var groupLabels = groups.Select(GroupLabel).ToArray();
        var deviceLabels = DeviceChoices.SelectedItems.Cast<DevicePermissionOption>().Select(device => device.Label).ToArray();
        GroupDropDown.Content = RangeLabel(groupLabels, "全部分组", "个分组");
        DeviceDropDown.Content = RangeLabel(deviceLabels, "全部设备", "台设备");
        GroupDropDown.ToolTip = groupLabels.Length == 0 ? null : string.Join("、", groupLabels);
        DeviceDropDown.ToolTip = deviceLabels.Length == 0 ? null : string.Join("、", deviceLabels);
        var groupScope = new ApiKeyInfo("", "", new ApiKeyPolicy { UseExpandedScopes = true, DeviceGroups = groups });
        var deviceScope = groupScope with { Policy = groupScope.Policy with { DeviceIds = devices } };
        int count = 0;
        // 就地调整排序优先级，避免更换列表导致已勾选的组外设备被清空。
        foreach (var device in DeviceChoices.Items.Cast<DevicePermissionOption>().ToArray())
        {
            device.ScopeHint = !device.IsRegistered ? "未登记"
                : !groupScope.AllowsDevice(device.Id, device.Group) ? "不在当前分组范围" : "";
            if (device.IsRegistered && deviceScope.AllowsDevice(device.Id, device.Group))
                count++;
        }

        var permissions = PermissionList.Items.Cast<PermissionGroupOption>().SelectMany(group => group.Permissions).Where(item => item.Selected).ToArray();
        bool canUploadApk = permissions.Any(permission => permission.Permission == ApiPermission.UploadApk);
        bool canInstallApk = permissions.Any(permission => permission.Permission == ApiPermission.CreateInstallTask);
        SplitApkUploadInput.IsEnabled = canUploadApk;
        ApkInstallDropDown.IsEnabled = canInstallApk;
        var adbCommands = KeyAdbCommandChoices.Items.Cast<AdbCommandOption>().ToArray();
        int instant = adbCommands.Count(command => command.Enabled && command.Instant);
        int deferred = adbCommands.Count(command => command.Enabled && command.Deferred);
        int unavailable = adbCommands.Count(command => !command.Enabled && (command.Instant || command.Deferred));
        var installCommands = KeyApkInstallChoices.SelectedItems.Cast<AdbCommandOption>().ToArray();
        var installLabels = installCommands.Select(command => command.InstallLabel).ToArray();
        ApkInstallDropDown.Content = RangeLabel(installLabels, "未选择", "种安装方式");
        ApkInstallDropDown.ToolTip = canInstallApk
            ? installLabels.Length == 0 ? null : string.Join("、", installLabels)
            : "请先授权「提交安装任务」。";
        int install = canInstallApk ? installCommands.Count(command => command.Enabled) : 0;
        if (canInstallApk)
            unavailable += installCommands.Count(command => !command.Enabled);
        string expiry = EditSpecificExpiry.IsChecked != true ? "长期有效" : "待选择日期";
        if (EditSpecificExpiry.IsChecked == true && EditExpiry.SelectedDate is { } date && date.Date < DateTime.MaxValue.Date)
            expiry = _editOriginalExpiry is { } original && ExpirationDate(original) == date.Date &&
                original < StartOfLocalDate(date.Date.AddDays(1)).AddTicks(-1)
                ? $"有效至 {original.LocalDateTime:yyyy-MM-dd HH:mm}（本机时间）"
                : $"有效至 {date:yyyy-MM-dd}（含当日）";
        string groupSummary = groups.Length == 0 ? "分组不限" : $"分组 {string.Join("、", groups.Select(GroupLabel))}";
        string deviceSummary = devices.Length == 0 ? "设备不限" : $"已选 {devices.Length} 台设备";
        PermissionPreview.Text = $"{groupSummary} · {deviceSummary} · 匹配 {count} 台 · {expiry}"
            + (HttpsOnlyInput.IsChecked == true ? " · 仅允许 HTTPS" : "")
            + $"\nAPI 接口 {permissions.Length} 项 · ADB 即时 {instant} 项 · 延时 {deferred} 项"
            + (canUploadApk ? (SplitApkUploadInput.IsChecked == true ? " · 允许拆分 APK 上传" : " · 仅上传独立 APK") : "")
            + (canInstallApk ? $" · APK 安装方式 {install} 项" : "")
            + (unavailable > 0 ? $" · {unavailable} 项尚未全局启用" : "");
    }

    private static string RangeLabel(IReadOnlyList<string> labels, string unrestricted, string unit) => labels.Count switch
    {
        0 => unrestricted,
        1 => labels[0],
        _ => $"已选 {labels.Count} {unit}"
    };

    private void TogglePermissionPreview(object sender, RoutedEventArgs args)
    {
        PermissionPreviewPanel.Visibility = PermissionPreviewPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenKeyOperations(object sender, RoutedEventArgs args)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void CallbackHelpStateChanged(object sender, RoutedEventArgs args)
    {
        if (sender is Button { ToolTip: ToolTip tip } button)
        {
            tip.PlacementTarget = button;
            tip.IsOpen = args.RoutedEvent != Keyboard.LostKeyboardFocusEvent;
        }
    }

    private void ToggleKeyClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: KeyRow row })
            return;
        RunUi(() =>
        {
            var key = ReadKey(row.Key.Id);
            if (!key.Policy.Enabled && IsExpired(key))
                throw new InvalidOperationException("密钥已过期，请先编辑有效期。");
            Store.SaveKey(key.Id, key.Policy with { Enabled = !key.Policy.Enabled });
            LoadKeys();
        });
    }

    private void RotateKeyClicked(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        var key = ReadKey(_editKeyId);
        if (MessageBox.Show(Window.GetWindow(this), "轮换后原 API 密钥将立即失效。是否继续？", "轮换密钥",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        ShowCreated(Store.RotateKey(key.Id), "API Key 已轮换");
        LoadKeys();
    });

    private void RevokeKeyClicked(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        var key = ReadKey(_editKeyId);
        if (MessageBox.Show(Window.GetWindow(this), $"撤销「{key.Policy.Name}」后此密钥无法再次启用。是否继续？", "撤销密钥",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        Store.RevokeKey(key.Id);
        CloseOverlay();
        LoadKeys();
        PageFeedback.Text = "密钥已撤销。";
    });

    private void CopyCreatedKey(object sender, RoutedEventArgs args) => Copy(CreatedKey.Text, "密钥已复制。");

    private void CopyCreatedSigningKey(object sender, RoutedEventArgs args) => Copy(CreatedSigningKey.Text, "回调签名密钥已复制。");

    private void LoadServiceSettings(ApiServerSettings settings)
    {
        PublicUrlInput.Text = settings.PublicUrl;
        ListenAddressInput.Text = settings.ListenAddress;
        HttpPortSwitch.IsChecked = settings.HttpPort.HasValue;
        HttpsPortSwitch.IsChecked = settings.HttpsPort.HasValue;
        HttpPortInput.Text = (settings.HttpPort ?? 8765).ToString(CultureInfo.InvariantCulture);
        HttpsPortInput.Text = (settings.HttpsPort ?? 8766).ToString(CultureInfo.InvariantCulture);
        RequestHeadersTimeoutInput.Text = settings.RequestHeadersTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        KeepAliveTimeoutInput.Text = settings.KeepAliveTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        _certificateThumbprint = CleanThumbprint(settings.CertificateThumbprint);
        CertificateHostInput.Text = string.Equals(settings.CertificateHost, settings.ListenAddress, StringComparison.OrdinalIgnoreCase)
            ? "" : settings.CertificateHost;
        ProxyInput.Text = settings.TrustedProxyAddress;
        TestAddress.Text = GetPublicEndpoint(settings.PublicUrl, "/api/v3/devices")?.AbsoluteUri ?? "尚未保存公网 HTTPS 地址";
        CertificateDiagnostic.Text = "";
        UpdatePublicState();
        RefreshCertificateChoices();
        UpdateServiceStatus(settings);
        LoadDocument(settings);
    }

    private void LoadConfigurationSettings(ApiServerSettings settings)
    {
        UploadLimitInput.Text = settings.MaxApkSizeMiB.ToString(CultureInfo.InvariantCulture);
        BuildToolsInput.Text = settings.AndroidBuildToolsPath;
        JavaInput.Text = settings.JavaPath;
        var priorityIds = settings.ExecutorPriorityDeviceIds ?? [];
        ExecutorPriorityChoices.ItemsSource = _services.Devices.List().Select(device => new Choice<string>(device.Id, device.Name))
            .Concat(priorityIds.Select(id => new Choice<string>(id, id))).DistinctBy(item => item.Value)
            .OrderBy(item => item.Label).ToArray();
        foreach (Choice<string> device in ExecutorPriorityChoices.Items)
        {
            if (priorityIds.Contains(device.Value, StringComparer.Ordinal))
                ExecutorPriorityChoices.SelectedItems.Add(device);
        }
        BatchLimits.Text = $"单批最多 50 台 · 当前设备并发 {Math.Clamp(_services.Database.LoadSettings().MaxConcurrency, 1, 50)} 台\n普通 APK 120 秒 · APK 集合 300 秒 · 安装核实 120 秒";
        UpdateExecutorPrioritySummary();
        LoadRequestLimits(settings);
        LoadCallbackLimits(settings);
        LoadLogLimits(settings);
        ShowApkToolStatus(_services.Api.ApkToolchain.GetStatus(ReadApkToolDraft()));
    }

    private void ExecutorPrioritySelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateExecutorPrioritySummary();

    private void UpdateExecutorPrioritySummary()
    {
        if (ExecutorPrioritySummary != null && ExecutorPriorityChoices != null)
            ExecutorPrioritySummary.Text = ExecutorPriorityChoices.SelectedItems.Count == 0
                ? "选择设备" : $"已选 {ExecutorPriorityChoices.SelectedItems.Count} 台";
    }

    private void LoadRequestLimits(ApiServerSettings settings)
    {
        RequestConcurrencyInput.Text = settings.RequestConcurrency.ToString(CultureInfo.InvariantCulture);
        UploadConcurrencyInput.Text = settings.UploadConcurrency.ToString(CultureInfo.InvariantCulture);
        InstantStreamConcurrencyInput.Text = settings.InstantStreamConcurrency.ToString(CultureInfo.InvariantCulture);
        MaxJsonBodyKiBInput.Text = settings.MaxJsonBodyKiB.ToString(CultureInfo.InvariantCulture);
    }

    private void LoadCallbackLimits(ApiServerSettings settings)
    {
        CallbackConnectTimeoutInput.Text = settings.CallbackConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        CallbackTimeoutInput.Text = settings.CallbackTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        CallbackConcurrencyInput.Text = settings.CallbackConcurrency.ToString(CultureInfo.InvariantCulture);
        CallbackResponseKiBInput.Text = settings.CallbackResponseKiB.ToString(CultureInfo.InvariantCulture);
        CallbackQueueLimitInput.Text = settings.CallbackQueueLimit.ToString(CultureInfo.InvariantCulture);
    }

    private void LoadLogLimits(ApiServerSettings settings)
    {
        RequestLogLimitInput.Text = settings.RequestLogLimit.ToString(CultureInfo.InvariantCulture);
        CallbackLogLimitInput.Text = settings.CallbackLogLimit.ToString(CultureInfo.InvariantCulture);
        LogContentKiBInput.Text = settings.LogContentKiB.ToString(CultureInfo.InvariantCulture);
    }

    private void RestoreRuntimeDefaults(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string section })
            return;
        ApiServerSettings defaults = new();
        switch (section)
        {
            case "requests": LoadRequestLimits(defaults); break;
            case "callbacks": LoadCallbackLimits(defaults); break;
            case "logs": LoadLogLimits(defaults); break;
        }
        ConfigurationPageFeedback.Text = "已恢复该组默认值，保存配置后生效。";
    }

    private void OpenCallbackKeySettings(object sender, RoutedEventArgs args) => ApiNavigation.SelectedItem = ApiKeysTab;

    private void OpenAdbTools(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        var executable = _services.Adb.ExecutablePath;
        if (executable == null || !_services.Adb.IsAvailable ||
            Path.GetDirectoryName(Path.GetFullPath(executable)) is not { } directory)
            throw new InvalidOperationException("本机未找到 ADB 工具。");
        Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
    });

    private async void RunLocalAdb(object sender, RoutedEventArgs args)
    {
        if (_lifetime is not { } lifetime || LocalAdbChoices.SelectedItem is not Choice<string[]> command)
            return;
        RunLocalAdbButton.IsEnabled = false;
        LocalAdbOutput.Text = "正在运行本机诊断…";
        try
        {
            var result = await _services.Adb.RunAsync(command.Value, lifetime.Token, TimeSpan.FromSeconds(6));
            string output = string.Join("\n", new[] { result.Output.Trim(), result.Error.Trim() }.Where(value => value.Length > 0));
            LocalAdbOutput.Text = output.Length > 4096 ? output[..4096] + "\n…输出已截断" :
                output.Length == 0 ? $"退出码 {result.ExitCode}" : output;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or Win32Exception or OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested)
                LocalAdbOutput.Text = error.Message;
        }
        finally { RunLocalAdbButton.IsEnabled = true; }
    }

    private void UpdateServiceStatus(ApiServerSettings settings)
    {
        ServiceSwitch.IsChecked = settings.Enabled;
        RefreshApiStatus(this, EventArgs.Empty);
    }

    private void RefreshApiStatus(object? sender, EventArgs args)
    {
        ServiceLabel.Text = _services.Api.IsRunning ? "运行中" : _services.Api.Status;
        ServiceDot.Fill = (Brush)FindResource(_services.Api.IsRunning ? "GreenBrush" : "MutedBrush");
        RetryServiceButton.Visibility = ServiceSwitch.IsChecked == true && !_services.Api.IsRunning
            ? Visibility.Visible : Visibility.Collapsed;
        if (!_ready || _savingSettings)
            return;
        if (ApiNavigation.SelectedItem == ApiServiceTab &&
            !string.Equals(CertificateHost(), _lastCertificateHost, StringComparison.OrdinalIgnoreCase))
            RunUi(() => RefreshCertificateChoices());
        if (ApiNavigation.SelectedItem == ApiConfigurationTab && !_checkingApkTools)
            ShowApkToolStatus(_services.Api.ApkToolchain.GetStatus(ReadApkToolDraft()));
    }

    private void SetUploadPreset(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string value })
            UploadLimitInput.Text = value;
    }

    private void SetCustomUploadLimit(object sender, RoutedEventArgs args)
    {
        UploadLimitInput.Focus();
        UploadLimitInput.SelectAll();
    }

    private void DiscardConnectionSettings(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        LoadServiceSettings(Store.LoadSettings());
        ServicePageFeedback.Text = "";
    });

    private void DiscardConfigurationSettings(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        LoadConfigurationSettings(Store.LoadSettings());
        ConfigurationPageFeedback.Text = "";
    });

    private async void ServiceSwitchClicked(object sender, RoutedEventArgs args)
    {
        bool enabled = ServiceSwitch.IsChecked == true;
        await SaveApiSettingsAsync(() => _services.Api.ApplySettingsAsync(Store.LoadSettings() with { Enabled = enabled }));
    }

    private async void RetryServiceStart(object sender, RoutedEventArgs args) =>
        await SaveApiSettingsAsync(_services.Api.StartConfiguredAsync);

    private async void SaveConnectionClicked(object sender, RoutedEventArgs args) =>
        await SaveApiSettingsAsync(() =>
        {
            var settings = Store.LoadSettings();
            string listenAddress = ListenAddressInput.Text.Trim();
            bool useHttps = HttpsPortSwitch.IsChecked == true;
            if (useHttps && _certificateThumbprint.Length == 0)
                RefreshCertificateChoices();
            string? certificateHost = ApiCertificates.NormalizeHost(CertificateHostInput.Text);
            // 已在使用的旧证书可保留原配置，新增或更换监听时按当前访问地址校验 SAN。
            if (certificateHost == null && useHttps && (settings.HttpsPort == null || settings.CertificateHost.Length != 0 ||
                _certificateThumbprint != CleanThumbprint(settings.CertificateThumbprint) ||
                !string.Equals(listenAddress, settings.ListenAddress, StringComparison.OrdinalIgnoreCase)))
                certificateHost = ApiCertificates.NormalizeHost(listenAddress);
            var next = settings with
            {
                PublicUrl = PublicUrlInput.Text.Trim(),
                ListenAddress = listenAddress,
                HttpPort = HttpPortSwitch.IsChecked == true ? ParsePort(HttpPortInput.Text, "HTTP") : null,
                HttpsPort = useHttps ? ParsePort(HttpsPortInput.Text, "HTTPS") : null,
                CertificateThumbprint = _certificateThumbprint,
                CertificateHost = certificateHost ?? "",
                TrustedProxyAddress = ProxyInput.Text.Trim(),
                RequestHeadersTimeoutSeconds = ReadPositiveSetting(RequestHeadersTimeoutInput),
                KeepAliveTimeoutSeconds = ReadPositiveSetting(KeepAliveTimeoutInput)
            };
            bool listenerChanged = ApiHost.ListenerSettingsChanged(settings, next);
            if (settings.WireGuardBinding is { } binding)
            {
                if (!string.Equals(binding.LocalAddress, next.ListenAddress, StringComparison.OrdinalIgnoreCase))
                    next = next with { WireGuardBinding = null };
                else if (listenerChanged || settings.CertificateHost != next.CertificateHost)
                    next = next with { WireGuardBinding = binding with { AppliedAt = DateTimeOffset.UtcNow } };
            }
            ApiHost.ValidateSettings(next);
            if (_services.Api.IsRunning && listenerChanged &&
                !ConfirmSettingsChange("保存服务配置", "本次修改需要重启 API 监听，正在传输的请求或流式连接可能中断。是否继续？"))
                return null;
            return _services.Api.ApplySettingsAsync(next);
        }, SaveSettingsPage.Service);

    private async void SaveConfigurationClicked(object sender, RoutedEventArgs args) =>
        await SaveApiSettingsAsync(() =>
        {
            var settings = Store.LoadSettings();
            var next = settings with
            {
                MaxApkSizeMiB = ParseUploadLimit(UploadLimitInput.Text),
                AndroidBuildToolsPath = BuildToolsInput.Text.Trim(),
                JavaPath = JavaInput.Text.Trim(),
                ExecutorPriorityDeviceIds = ExecutorPriorityChoices.SelectedItems.Cast<Choice<string>>().Select(item => item.Value).ToArray(),
                RequestConcurrency = ReadPositiveSetting(RequestConcurrencyInput),
                UploadConcurrency = ReadPositiveSetting(UploadConcurrencyInput),
                InstantStreamConcurrency = ReadPositiveSetting(InstantStreamConcurrencyInput),
                MaxJsonBodyKiB = ReadPositiveSetting(MaxJsonBodyKiBInput),
                CallbackConnectTimeoutSeconds = ReadPositiveSetting(CallbackConnectTimeoutInput),
                CallbackTimeoutSeconds = ReadPositiveSetting(CallbackTimeoutInput),
                CallbackConcurrency = ReadPositiveSetting(CallbackConcurrencyInput),
                CallbackResponseKiB = ReadPositiveSetting(CallbackResponseKiBInput),
                CallbackQueueLimit = ReadPositiveSetting(CallbackQueueLimitInput),
                RequestLogLimit = ReadPositiveSetting(RequestLogLimitInput),
                CallbackLogLimit = ReadPositiveSetting(CallbackLogLimitInput),
                LogContentKiB = ReadPositiveSetting(LogContentKiBInput)
            };
            ApiHost.ValidateSettings(next);
            if (next.RequestLogLimit < settings.RequestLogLimit || next.CallbackLogLimit < settings.CallbackLogLimit)
            {
                var (requests, callbacks) = Store.GetLogTrimCounts(next);
                if (!ConfirmSettingsChange("降低日志保留上限",
                    $"预计清理 {requests} 条旧请求日志和 {callbacks} 条已结束回调记录。清理后无法恢复。是否继续？"))
                    return null;
            }
            return _services.Api.ApplySettingsAsync(next);
        }, SaveSettingsPage.Configuration);

    private bool ConfirmSettingsChange(string title, string message) =>
        MessageBox.Show(Window.GetWindow(this), message, title, MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static int ReadPositiveSetting(TextBox input) =>
        int.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value : throw new ArgumentException($"{AutomationProperties.GetName(input)}必须为正整数。");

    private void LoadCommandSettings(ApiServerSettings settings)
    {
        _commandOptions = BuildAdbCommandOptions(settings.EnabledAdbCommands);
        _savedAdbCommands = (settings.EnabledAdbCommands ?? []).ToHashSet(StringComparer.Ordinal);
        var categories = _commandOptions.GroupBy(command => command.Category)
            .Select(group => new CommandCategory(group.Key, group.ToArray()));
        CommandCategories.ItemsSource = new[] { new CommandCategory("全部命令", _commandOptions) }.Concat(categories).ToArray();
        CommandCategories.SelectedIndex = 0;
    }

    private void CommandCategoryChanged(object sender, SelectionChangedEventArgs args) => CommandFiltersChanged(sender, args);

    private void CommandFiltersChanged(object sender, RoutedEventArgs args)
    {
        if (_commandOptions.Length == 0)
            return;
        foreach (var command in _visibleCommandOptions)
            command.Selected = false;
        RefreshCommandRows();
        CommandScroll.ScrollToTop();
    }

    private void RefreshCommandRows()
    {
        var category = CommandCategories.SelectedItem as CommandCategory;
        var words = CommandSearch.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool isAdbCommand = words.Length > 0 && words[0].Equals("adb", StringComparison.OrdinalIgnoreCase);
        string commandPrefix = isAdbCommand && words.Length > 1 ? words[1] : "";
        var matches = (category?.Commands ?? _commandOptions).Where(command =>
        {
            bool statusMatches = CommandStatusFilter.SelectedIndex switch
            {
                1 => command.Supported && command.Enabled,
                2 => command.Supported && !command.Enabled,
                3 => command.IsDedicated,
                4 => !command.Supported && !command.IsDedicated,
                _ => true
            };
            bool modeMatches = CommandModeFilter.SelectedIndex switch
            {
                1 => command.SupportsInstant,
                2 => command.SupportsDeferred,
                3 => command.UsesApkEndpoint,
                _ => true
            };
            return statusMatches && modeMatches && (isAdbCommand
                ? command.Name.StartsWith(commandPrefix, StringComparison.OrdinalIgnoreCase)
                : words.All(word => command.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                    command.Description.Contains(word, StringComparison.OrdinalIgnoreCase)));
        }).ToArray();
        if (!_visibleCommandOptions.SequenceEqual(matches))
        {
            foreach (var command in _visibleCommandOptions.Except(matches))
                command.Selected = false;
            _visibleCommandOptions = matches;
            CommandRows.ItemsSource = matches;
        }
        CommandEmpty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CommandResultCount.Text = $"显示 {matches.Length} 项";
        foreach (CommandCategory item in CommandCategories.Items)
            item.RefreshCount();
        UpdateCommandControls();
    }

    private void CommandRowChanged(object sender, RoutedEventArgs args)
    {
        if (_savingSettings || sender is not CheckBox { DataContext: AdbCommandOption { Supported: true } command } checkBox)
            return;
        if (checkBox.Tag is "enabled")
        {
            command.Enabled = checkBox.IsChecked == true;
            CommandFeedback.Text = "";
            RefreshCommandRows();
        }
        else
        {
            command.Selected = checkBox.IsChecked == true;
            UpdateCommandControls();
        }
    }

    private void ToggleAllVisibleCommands(object sender, RoutedEventArgs args)
    {
        var eligible = _visibleCommandOptions.Where(command => command.Supported).ToArray();
        bool select = eligible.Any(command => !command.Selected);
        foreach (var command in eligible)
            command.Selected = select;
        UpdateCommandControls();
    }

    private void ToggleSelectedCommands(object sender, RoutedEventArgs args)
    {
        if (_savingSettings || sender is not Button { Tag: string operation })
            return;
        foreach (var command in _visibleCommandOptions.Where(command => command.Selected))
            command.Enabled = operation == "enable";
        CommandFeedback.Text = "";
        RefreshCommandRows();
    }

    private void UpdateCommandControls()
    {
        int eligible = _visibleCommandOptions.Count(command => command.Supported);
        var selected = _visibleCommandOptions.Where(command => command.Selected).ToArray();
        CommandSelectAll.IsEnabled = eligible > 0;
        CommandSelectAll.IsChecked = selected.Length == 0 ? false : selected.Length == eligible ? true : null;
        string selectionCount = selected.Length > 0 ? $"（{selected.Length}）" : "";
        CommandEnableSelected.Content = $"批量启用{selectionCount}";
        CommandDisableSelected.Content = $"批量停用{selectionCount}";
        CommandEnableSelected.IsEnabled = selected.Any(command => !command.Enabled);
        CommandDisableSelected.IsEnabled = selected.Any(command => command.Enabled);

        int changed = _commandOptions.Count(command => command.Enabled != _savedAdbCommands.Contains(command.Name));
        CommandPending.Text = changed == 0 ? "没有待保存的修改" : $"已修改 {changed} 项";
        CommandSave.IsEnabled = CommandRevert.IsEnabled = changed > 0 && !_savingSettings;
    }

    private void RevertCommandChanges(object sender, RoutedEventArgs args)
    {
        if (_savingSettings)
            return;
        foreach (var command in _commandOptions)
            command.Enabled = _savedAdbCommands.Contains(command.Name);
        CommandFeedback.Text = "已恢复上次保存的设置。";
        RefreshCommandRows();
    }

    private async void SaveCommandChanges(object sender, RoutedEventArgs args)
    {
        var enabled = _commandOptions.Where(command => command.Enabled).Select(command => command.Name).ToArray();
        if (_savedAdbCommands.SetEquals(enabled))
            return;
        await SaveApiSettingsAsync(() => _services.Api.SaveAdbCommandSettingsAsync(enabled), SaveSettingsPage.Commands);
    }

    private void OpenCommandDocument(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AdbCommandOption { HasDocument: true } command })
            SelectDocumentEndpoint(command.IsDedicated ? "GET" : "POST", command.Endpoint);
    }

    private enum SaveSettingsPage { Switch, Service, Configuration, Commands }

    private async Task SaveApiSettingsAsync(Func<Task?> save, SaveSettingsPage page = SaveSettingsPage.Switch)
    {
        if (_lifetime is not { } lifetime || _savingSettings)
            return;

        _savingSettings = true;
        ServiceEditor.IsEnabled = SaveConnectionButton.IsEnabled = DiscardConnectionButton.IsEnabled =
            ConfigurationEditor.IsEnabled = SaveConfigurationButton.IsEnabled = DiscardConfigurationButton.IsEnabled = false;
        CommandEditor.IsEnabled = false;
        UpdateCommandControls();
        var feedback = page switch
        {
            SaveSettingsPage.Commands => CommandFeedback,
            SaveSettingsPage.Configuration => ConfigurationPageFeedback,
            _ => ServicePageFeedback
        };
        try
        {
            if (save() is not { } operation)
                return;
            await operation;
            if (_lifetime != lifetime)
                return;

            var applied = Store.LoadSettings();
            switch (page)
            {
                case SaveSettingsPage.Service:
                    LoadServiceSettings(applied);
                    _ = RefreshWireGuardCardAsync();
                    feedback.Text = "服务配置已保存。";
                    break;
                case SaveSettingsPage.Configuration:
                    LoadConfigurationSettings(applied);
                    LoadDocument(applied);
                    feedback.Text = "基础配置已保存。";
                    break;
                case SaveSettingsPage.Commands:
                    _savedAdbCommands = (applied.EnabledAdbCommands ?? []).ToHashSet(StringComparer.Ordinal);
                    feedback.Text = "命令设置已保存。";
                    break;
                default:
                    UpdateServiceStatus(applied);
                    feedback.Text = applied.Enabled && !_services.Api.IsRunning ? _services.Api.Status : "";
                    _ = RefreshWireGuardCardAsync();
                    break;
            }
        }
        catch (Exception error)
        {
            if (_lifetime == lifetime)
            {
                RunUi(() => UpdateServiceStatus(Store.LoadSettings()));
                feedback.Text = error.Message;
            }
        }
        finally
        {
            _savingSettings = false;
            ServiceEditor.IsEnabled = SaveConnectionButton.IsEnabled = DiscardConnectionButton.IsEnabled =
                ConfigurationEditor.IsEnabled = SaveConfigurationButton.IsEnabled = DiscardConfigurationButton.IsEnabled = true;
            CommandEditor.IsEnabled = true;
            UpdateCommandControls();
        }
    }

    private static int ParsePort(string text, string protocol) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value is >= 1 and <= 65535
            ? value : throw new ArgumentException($"{protocol} 端口必须介于 1 和 65535。");

    private static int ParseUploadLimit(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value : throw new ArgumentException("请输入以 MiB 为单位的单文件大小上限，必须为正整数。");

    private void PublicUrlChanged(object sender, TextChangedEventArgs args)
    {
        if (_ready)
            UpdatePublicState();
    }

    private void UpdatePublicState()
    {
        PublicState.Text = string.IsNullOrWhiteSpace(PublicUrlInput.Text) ? "未配置" : "待检测";
        PublicDiagnostic.Text = "";
    }

    private async void CheckConnection(object sender, RoutedEventArgs args)
    {
        if (_lifetime is not { } lifetime)
            return;
        var address = PublicUrlInput.Text.Trim();
        if (GetPublicEndpoint(address, "/api/v3/health") is not { } url)
        {
            PublicDiagnostic.Text = "请填写有效的 HTTPS 根地址。";
            return;
        }

        DiagnosticButton.IsEnabled = false;
        PublicDiagnostic.Text = "正在测试公网 HTTPS…";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await PublicClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, request.Token);
            if (_lifetime == lifetime && PublicUrlInput.Text.Trim() == address)
            {
                PublicState.Text = response.StatusCode == HttpStatusCode.Unauthorized || response.IsSuccessStatusCode ? "已响应" : "待核对";
                PublicDiagnostic.Text = response.StatusCode == HttpStatusCode.Unauthorized
                    ? "HTTPS 已响应 · 401（未提供密钥）"
                    : $"HTTPS 已响应 · HTTP {(int)response.StatusCode}";
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (_lifetime == lifetime && PublicUrlInput.Text.Trim() == address)
            {
                PublicState.Text = "不可达";
                PublicDiagnostic.Text = error is OperationCanceledException ? "公网 HTTPS 测试超时。" : "无法建立 HTTPS 连接，请核对地址和证书。";
            }
        }
        finally
        {
            if (_lifetime == lifetime)
                DiagnosticButton.IsEnabled = true;
        }
    }

    private string CertificateHost()
    {
        var host = CertificateHostInput.Text.Trim();
        return host.Length == 0 ? ListenAddressInput.Text.Trim() : host;
    }

    private static string CleanThumbprint(string value) =>
        string.Concat(value.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();

    private void CheckLocalCertificate(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        RefreshCertificateChoices();
        if (_certificateThumbprint.Length == 0)
            CertificateDiagnostic.Text = "请选择可用证书，也可以生成证书或导入 PFX。";
    });

    private void RefreshCertificateChoices()
    {
        string host = CertificateHost();
        _lastCertificateHost = host;
        string? normalizedHost;
        try
        {
            normalizedHost = ApiCertificates.NormalizeHost(host);
        }
        catch (ArgumentException error)
        {
            CertificateDiagnostic.Text = error.Message;
            return;
        }
        var certificates = ApiCertificates.Find(normalizedHost);
        var choices = new List<CertificateChoice> { new("", "选择本地证书", null) };
        choices.AddRange(certificates.Select(item => new CertificateChoice(item.Thumbprint,
            $"{item.Name} · {item.ExpiresAt:yyyy-MM-dd} · {item.StoreLabel}", item)));
        if (_certificateThumbprint.Length > 0 && !choices.Any(item => item.Thumbprint == _certificateThumbprint))
            choices.Add(new(_certificateThumbprint, "已配置的证书不可用", null));

        if (_certificateThumbprint.Length == 0 && HttpsPortSwitch.IsChecked == true && normalizedHost != null &&
            certificates.Where(item => item.MatchesHost).Take(2).ToArray() is [var candidate])
            _certificateThumbprint = candidate.Thumbprint;

        _refreshingCertificates = true;
        try
        {
            CertificateSelection.ItemsSource = choices;
            CertificateSelection.SelectedItem = choices.First(item => item.Thumbprint == _certificateThumbprint);
        }
        finally
        {
            _refreshingCertificates = false;
        }
        CertificateDiagnostic.Text = "";
        ShowCertificateStatus();
    }

    private void CertificateChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingCertificates || CertificateSelection.SelectedItem is not CertificateChoice choice)
            return;

        _certificateThumbprint = choice.Thumbprint;
        CertificateDiagnostic.Text = "";
        ShowCertificateStatus();
    }

    private void ShowCertificateStatus()
    {
        var info = (CertificateSelection.SelectedItem as CertificateChoice)?.Certificate;
        CertificateAvailability.Text = info == null
            ? _certificateThumbprint.Length == 0 ? "未选择证书" : "证书不可用"
            : info.MatchesHost ? "证书可用" : "访问主机不匹配";
        CertificateAvailability.Foreground = (Brush)FindResource(info?.MatchesHost == true ? "GreenBrush" : "AmberBrush");
        CertificateTrust.Text = info == null ? "" : info.IsTrusted ? "本机已信任" : "本机未信任";
        CertificateTrust.Foreground = (Brush)FindResource(info?.IsTrusted == true ? "GreenBrush" : "AmberBrush");
        CertificateAddresses.Text = info?.Addresses ?? "—";
        CertificateExpiry.Text = info == null ? "—" : info.ExpiresAt.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        CertificateExpiry.Foreground = (Brush)FindResource(info != null && info.ExpiresAt <= DateTimeOffset.Now.AddDays(30)
            ? "AmberBrush" : "MutedBrush");
        TrustCertificateButton.IsEnabled = info is { CanTrust: true, IsTrusted: false };
        ExportCertificateButton.IsEnabled = info != null;
    }

    private void OpenCertificateGeneration(object sender, RoutedEventArgs args)
    {
        string host = CertificateHost();
        GenerateCertificateHostInput.Text = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address) ? "" : host;
        ShowOverlay(GenerateCertificatePanel, "生成本地 HTTPS 证书", 535, "生成证书", () =>
        {
            string? generatedHost = ApiCertificates.NormalizeHost(GenerateCertificateHostInput.Text);
            var certificate = ApiCertificates.Generate(generatedHost);
            if (generatedHost != null)
                CertificateHostInput.Text = generatedHost;
            _certificateThumbprint = certificate.Thumbprint;
            CloseOverlay();
            RefreshCertificateChoices();
            CertificateDiagnostic.Text = "本地证书已生成。保存配置后生效。";
        }, initialFocus: GenerateCertificateHostInput);
    }

    private void OpenCertificateImport(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        var dialog = new OpenFileDialog { Filter = "PFX 证书文件 (*.pfx;*.p12)|*.pfx;*.p12", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        string path = dialog.FileName;
        ImportCertificateFile.Text = Path.GetFileName(path);
        ImportCertificatePassword.Clear();
        ShowOverlay(ImportCertificatePanel, "导入 HTTPS 证书", 535, "导入证书", () =>
        {
            string password = ImportCertificatePassword.Password;
            ImportCertificatePassword.Clear();
            var certificate = ApiCertificates.Import(path, password, CertificateHost());
            _certificateThumbprint = certificate.Thumbprint;
            CloseOverlay();
            RefreshCertificateChoices();
            CertificateDiagnostic.Text = "证书已导入。保存配置后生效。";
        }, initialFocus: ImportCertificatePassword);
    });

    private void TrustLocalCertificate(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        if (CertificateSelection.SelectedItem is not CertificateChoice { Certificate: { CanTrust: true, IsTrusted: false } info })
            return;

        if (MessageBox.Show(Window.GetWindow(this), "将当前选中的同屏控制台证书加入当前 Windows 用户的受信任证书库。是否继续？",
                "信任本地 HTTPS 证书", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        ApiCertificates.Trust(info.Thumbprint);
        RefreshCertificateChoices();
        CertificateDiagnostic.Text = "当前 Windows 用户已信任此证书。";
    });

    private void ExportLocalCertificate(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        var dialog = new SaveFileDialog
        {
            FileName = "android-mirroring-https",
            Filter = "公共证书 (*.cer)|*.cer|PEM 公共证书 (*.pem)|*.pem",
            AddExtension = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        ApiCertificates.ExportPublic(_certificateThumbprint, dialog.FileName);
        CertificateDiagnostic.Text = "公共证书已导出。";
    });

    private async void TestLocalHttps(object sender, RoutedEventArgs args)
    {
        if (_lifetime is not { } lifetime)
            return;
        ApiServerSettings? settings = null;
        RunUi(() => settings = Store.LoadSettings());
        if (settings == null)
            return;
        if (!_services.Api.IsRunning || settings.HttpsPort is not int port ||
            !IPAddress.TryParse(settings.ListenAddress, out var listenAddress))
        {
            CertificateDiagnostic.Text = "请先保存 HTTPS 配置并启动 API 服务。";
            return;
        }
        string host = settings.CertificateHost.Length == 0 ? settings.ListenAddress : settings.CertificateHost;
        if (HttpsPortSwitch.IsChecked != true ||
            !string.Equals(_certificateThumbprint, CleanThumbprint(settings.CertificateThumbprint), StringComparison.Ordinal) ||
            !string.Equals(CertificateHost(), host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ListenAddressInput.Text.Trim(), settings.ListenAddress, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(HttpsPortInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int draftPort) || draftPort != port)
        {
            CertificateDiagnostic.Text = "请先保存当前证书和监听配置。";
            return;
        }

        string thumbprint = CleanThumbprint(settings.CertificateThumbprint);
        TestHttpsButton.IsEnabled = false;
        CertificateDiagnostic.Text = "正在验证 HTTPS 连接…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            // 按访问主机校验证书，但只连接已保存的本机监听地址。
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(listenAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(listenAddress, port), token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                errors == SslPolicyErrors.None && certificate != null &&
                string.Equals(certificate.GetCertHashString(), thumbprint, StringComparison.OrdinalIgnoreCase);
            using var client = new HttpClient(handler, disposeHandler: false);
            using var response = await client.GetAsync(new UriBuilder("https", host, port, "/api/v3/health").Uri,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (_lifetime == lifetime)
                CertificateDiagnostic.Text = response.StatusCode == HttpStatusCode.Unauthorized || response.IsSuccessStatusCode
                    ? "HTTPS 连接和证书校验通过。"
                    : $"HTTPS 连接通过，健康检查返回 HTTP {(int)response.StatusCode}。";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or UriFormatException)
        {
            if (_lifetime == lifetime)
                CertificateDiagnostic.Text = error is OperationCanceledException ? "HTTPS 测试超时。"
                    : "无法完成 HTTPS 测试，请核对监听地址、证书有效期、访问主机和本机信任状态。";
        }
        finally
        {
            if (_lifetime == lifetime)
                TestHttpsButton.IsEnabled = true;
        }
    }

    private ApiServerSettings ReadApkToolDraft() => new()
    {
        AndroidBuildToolsPath = BuildToolsInput.Text.Trim(),
        JavaPath = JavaInput.Text.Trim()
    };

    private bool HasApkToolDraft(ApiServerSettings settings) =>
        settings.AndroidBuildToolsPath == BuildToolsInput.Text.Trim() && settings.JavaPath == JavaInput.Text.Trim();

    private void StartAutomaticApkCheck()
    {
        if (_automaticApkCheckIssued || ApiNavigation.SelectedItem != ApiConfigurationTab)
            return;
        _automaticApkCheckIssued = true;
        _ = CheckApkToolsAsync(installMissing: true, offerLicense: false);
    }

    private async void CheckApkToolPaths(object sender, RoutedEventArgs args) =>
        await CheckApkToolsAsync(installMissing: false, offerLicense: false);

    private async void InstallApkTools(object sender, RoutedEventArgs args) =>
        await CheckApkToolsAsync(installMissing: true, offerLicense: true);

    private void OpenToolPaths(object sender, RoutedEventArgs args)
    {
        ApkToolsOptions.Visibility = Visibility.Visible;
        ApkToolsOptions.IsExpanded = !ApkToolsOptions.IsExpanded;
        if (ApkToolsOptions.IsExpanded)
            BuildToolsInput.Focus();
    }

    private async Task CheckApkToolsAsync(bool installMissing, bool offerLicense)
    {
        if (_lifetime is not { } lifetime || _checkingApkTools)
            return;
        var draft = ReadApkToolDraft();
        _checkingApkTools = true;
        CheckToolsButton.IsEnabled = InstallToolsButton.IsEnabled = false;
        ApkToolsProgress.Visibility = Visibility.Visible;
        ApkToolsStatus.Text = "正在检查验签工具…";
        try
        {
            var progress = new Progress<ApkToolchainStatus>(status =>
            {
                if (_lifetime == lifetime && _checkingApkTools && HasApkToolDraft(draft))
                    ShowApkToolStatus(status);
            });
            var status = await _services.Api.ApkToolchain.CheckAsync(draft, installMissing,
                _services.Api.HasAcceptedApkSdkLicense, lifetime.Token, progress);
            if (_lifetime != lifetime || !HasApkToolDraft(draft))
                return;

            ShowApkToolStatus(status);
            if (offerLicense && status.NeedsSdkLicense && IsVisible && ApiNavigation.SelectedItem == ApiConfigurationTab && !IsDialogOpen)
                ShowOverlay(SdkLicensePanel, "Android SDK 许可", 525, "同意并安装", AcceptApkSdkLicense);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (_lifetime == lifetime)
                ApkToolsStatus.Text = error.Message;
        }
        finally
        {
            _checkingApkTools = false;
            if (_lifetime == lifetime)
            {
                var status = _services.Api.ApkToolchain.GetStatus(ReadApkToolDraft());
                CheckToolsButton.IsEnabled = InstallToolsButton.IsEnabled = !status.IsBusy;
                ApkToolsProgress.Visibility = status.IsBusy ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void AcceptApkSdkLicense()
    {
        _services.Api.AcceptApkSdkLicense();
        CloseOverlay();
        _ = CheckApkToolsAsync(installMissing: true, offerLicense: false);
    }

    private void OpenSdkLicense(object sender, RoutedEventArgs args) => RunUi(() =>
        Process.Start(new ProcessStartInfo(ApkToolchain.SdkLicenseUrl) { UseShellExecute = true }));

    private void ShowApkToolStatus(ApkToolchainStatus status)
    {
        JavaToolState.Text = status.Java.IsReady ? "已就绪" : status.Java.Message;
        JavaToolState.Foreground = (Brush)FindResource(status.Java.IsReady ? "GreenBrush" : "AmberBrush");
        JavaToolDetail.Text = string.Join(" · ", new[] { status.Java.Version, status.Java.Source }.Where(value => !string.IsNullOrEmpty(value)));
        JavaToolDetail.ToolTip = status.Java.Path;
        BuildToolState.Text = status.BuildTools.IsReady ? "已就绪" : status.BuildTools.Message;
        BuildToolState.Foreground = (Brush)FindResource(status.BuildTools.IsReady ? "GreenBrush" : "AmberBrush");
        BuildToolDetail.Text = string.Join(" · ", new[] { status.BuildTools.Version, status.BuildTools.Source }.Where(value => !string.IsNullOrEmpty(value)));
        BuildToolDetail.ToolTip = status.BuildTools.Path;
        ApkToolsStatus.Text = status.Message;
        ApkToolsProgress.Visibility = status.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        CheckToolsButton.IsEnabled = InstallToolsButton.IsEnabled = !status.IsBusy && !_checkingApkTools;
        InstallToolsButton.Content = status.NeedsSdkLicense ? "查看许可并安装" : "自动检查并安装";
    }

    private static bool TryHttps(string input, out Uri uri)
    {
        return Uri.TryCreate(input, UriKind.Absolute, out uri!) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length != 0 && uri.UserInfo.Length == 0;
    }

    private static Uri? GetPublicEndpoint(string address, string path)
    {
        return TryHttps(address, out var baseUrl) &&
            baseUrl.AbsolutePath == "/" && baseUrl.Query.Length == 0 && baseUrl.Fragment.Length == 0
            ? new Uri(baseUrl, path) : null;
    }

    private void LoadDocument(ApiServerSettings settings)
    {
        var selectedOrigin = (DocEndpointOrigin.SelectedItem as ApiDocumentServer)?.Url;
        var origins = ApiOpenApi.ReadServers(settings).Select(server =>
        {
            var address = new UriBuilder(server.Url);
            if (address.Host is not ("0.0.0.0" or "[::]" or "::"))
                return server;
            address.Host = address.Host == "0.0.0.0" ? "127.0.0.1" : "::1";
            return new ApiDocumentServer(address.Uri.GetLeftPart(UriPartial.Authority),
                $"{server.Description} 此处使用本机访问地址。");
        }).DistinctBy(server => server.Url).ToArray();
        DocEndpointOrigin.ItemsSource = origins;
        DocEndpointOrigin.SelectedItem = origins.FirstOrDefault(origin => origin.Url == selectedOrigin) ?? origins.FirstOrDefault();
        var documentation = ApiOpenApi.ReadDocumentation(settings);
        _documentEndpoints = documentation.Endpoints;
        _installationCallback = documentation.Callbacks.FirstOrDefault();
        RefreshDocumentCatalog();
    }

    private void DocumentSearchChanged(object sender, TextChangedEventArgs args)
    {
        if (_documentEndpoints.Count != 0)
            RefreshDocumentCatalog();
    }

    private void ClearDocumentSearch(object sender, RoutedEventArgs args)
    {
        DocSearch.Clear();
        DocSearch.Focus();
    }

    private void RefreshDocumentCatalog()
    {
        var terms = DocSearch.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!_documentSearchActive && DocTree.Items.Count != 0)
        {
            _expandedDocumentGroups.Clear();
            foreach (TreeViewItem group in DocTree.Items)
            {
                if (group.IsExpanded && group.Header is DocumentGroup header)
                    _expandedDocumentGroups.Add(header.Name);
            }
        }
        _documentSearchActive = terms.Length > 0;
        var matches = _documentEndpoints.Where(endpoint => terms.All(term =>
            endpoint.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            endpoint.Category.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            endpoint.Method.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            endpoint.Path.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            endpoint.Parameters.Any(parameter => parameter.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            endpoint.RequestContent.Any(content => content.Fields.Any(field => field.Name.Contains(term, StringComparison.OrdinalIgnoreCase))))).ToArray();
        var selected = matches.FirstOrDefault(endpoint => (endpoint.Method, endpoint.Path) == _preferredEndpoint) ?? matches.FirstOrDefault();
        DocSearchMatches.Text = _documentSearchActive ? $"匹配 {matches.Length} 个接口" : "";

        var itemStyle = (Style)FindResource("DocTreeItem");
        var groupTemplate = (DataTemplate)FindResource("DocGroupLabel");
        var endpointTemplate = (DataTemplate)FindResource("DocOperationLabel");
        TreeViewItem? selectedItem = null;
        _updatingDocumentCatalog = true;
        try
        {
            DocTree.Items.Clear();
            foreach (var group in matches.GroupBy(endpoint => endpoint.Category))
            {
                var groupItem = new TreeViewItem
                {
                    Header = new DocumentGroup(group.Key, group.Count()), HeaderTemplate = groupTemplate, Style = itemStyle,
                    IsExpanded = _documentSearchActive || _expandedDocumentGroups.Contains(group.Key) || selected?.Category == group.Key
                };
                AutomationProperties.SetName(groupItem, group.Key);
                foreach (var endpoint in group)
                {
                    var item = new TreeViewItem
                    {
                        Header = endpoint, HeaderTemplate = endpointTemplate, Style = itemStyle, ToolTip = $"{endpoint.Method} {endpoint.Path}"
                    };
                    AutomationProperties.SetName(item, endpoint.Title);
                    groupItem.Items.Add(item);
                    if (endpoint == selected)
                        selectedItem = item;
                }
                DocTree.Items.Add(groupItem);
            }
            if (selectedItem != null)
                selectedItem.IsSelected = true;
        }
        finally
        {
            _updatingDocumentCatalog = false;
        }
        ShowDocumentEndpoint(selected);
    }

    private void DocumentSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> args)
    {
        if (_updatingDocumentCatalog || args.NewValue is not TreeViewItem { Header: ApiDocumentEndpoint endpoint })
            return;
        _preferredEndpoint = (endpoint.Method, endpoint.Path);
        ShowDocumentEndpoint(endpoint);
    }

    private void ShowDocumentEndpoint(ApiDocumentEndpoint? endpoint)
    {
        if (ReferenceEquals(_documentEndpoint, endpoint))
            return;
        bool changed = (_documentEndpoint?.Method, _documentEndpoint?.Path) != (endpoint?.Method, endpoint?.Path);
        _documentEndpoint = endpoint;
        DocTitleArea.Visibility = DocDetail.Visibility = endpoint is null ? Visibility.Collapsed : Visibility.Visible;
        DocEmpty.Visibility = endpoint is null ? Visibility.Visible : Visibility.Collapsed;
        if (endpoint is null)
            return;

        DocHeading.Text = endpoint.Title;
        DocMethod.Text = endpoint.Method;
        DocPath.Text = endpoint.Path;
        DocSummary.Text = endpoint.Description;
        var headers = endpoint.Parameters.Where(parameter => parameter.Location == "header").Select(parameter => parameter.Name switch
        {
            "Authorization" => parameter with { Description = parameter.Example },
            "Idempotency-Key" => parameter with { Description = "新任务使用新值，同一请求重试时沿用原值。" },
            _ => parameter
        }).ToArray();
        DocHeaderCard.Visibility = headers.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DocHeaders.ItemsSource = headers;
        var urlParameters = endpoint.Parameters.Where(parameter => parameter.Location is "path" or "query").ToArray();
        DocRequestTitle.Text = endpoint.RequestContent.Count > 0 ? "请求体" : urlParameters.Length > 0 ? "路径与查询参数" : "请求参数";
        DocRequestHint.Text = endpoint.RequestContent.Count > 0 ? endpoint.BodyDescription : urlParameters.Length == 0 ? "无需请求体或路径与查询参数。" : "";
        DocUrlParameters.ItemsSource = endpoint.RequestContent.Count == 0 ? urlParameters : [];

        var examples = endpoint.RequestContent.SelectMany(content => content.Examples).ToArray();
        DocRequestExamples.ItemsSource = examples;
        DocRequestExamples.Visibility = examples.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        DocRequestExamples.SelectedIndex = examples.Length > 0 ? 0 : -1;
        UpdateDocumentRequestExample();
        DocParameterDetails.ItemsSource = endpoint.Parameters;
        DocRequestFields.ItemsSource = endpoint.RequestContent;

        var responses = endpoint.Responses.OrderBy(response => response.Status, StringComparer.Ordinal).ToArray();
        var success = responses.FirstOrDefault(response => response.Status.StartsWith('2'));
        var stream = success?.Content.FirstOrDefault(content => content.MediaType == "text/event-stream");
        DocSse.Visibility = stream is null ? Visibility.Collapsed : Visibility.Visible;
        DocResponseOverview.Visibility = stream is null ? Visibility.Visible : Visibility.Collapsed;
        DocResponseTitle.Text = stream != null ? $"{success!.Status} · SSE 返回"
            : success != null ? $"{success.Status} · 响应" : "响应";
        DocSseEvents.ItemsSource = stream?.Examples.FirstOrDefault()?.Text.Split('\n')
            .Where(line => line.StartsWith("event:", StringComparison.Ordinal)).Select(line => line[6..].Trim()).Distinct()
            .Select(name => new DocumentLabel(name, name switch
            {
                "task.accepted" => "任务已受理", "device.completed" => "单台设备完成", "task.completed" => "任务结束", _ => ""
            })).ToArray();
        DocResponseBrief.Text = success?.Description ?? "";
        DocResponsePreview.Text = success?.Content.SelectMany(content => content.Examples).FirstOrDefault()?.Text ?? "";
        DocResponsePreview.Visibility = DocResponsePreview.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DocConflict.Visibility = responses.Any(response => response.Status == "409" &&
            response.Content.SelectMany(content => content.Examples).Any(example => example.Key == "IDEMPOTENCY_CONFLICT"))
            ? Visibility.Visible : Visibility.Collapsed;
        DocResponses.ItemsSource = responses;
        DocResponses.SelectedItem = success ?? responses.FirstOrDefault();

        var callback = _installationCallback;
        bool showCallback = callback != null && endpoint.Path == "/api/v3/apk-install-tasks" && endpoint.Method == "POST";
        DocCallbacks.Visibility = showCallback ? Visibility.Visible : Visibility.Collapsed;
        if (showCallback)
        {
            DocCallbackDescription.Text = callback!.Description;
            DocCallbackHeaders.ItemsSource = callback.Parameters;
            DocCallbackFields.ItemsSource = callback.RequestContent;
            DocCallbackResponse.ItemsSource = callback.Responses.Select(response =>
                new ApiDocumentParameter(response.Status, "", false, "", response.Description, "")).ToArray();
        }
        if (changed)
            DocDetail.ScrollToTop();
    }

    private void DocumentRequestExampleChanged(object sender, SelectionChangedEventArgs args) => UpdateDocumentRequestExample();

    private void UpdateDocumentRequestExample()
    {
        if (_documentEndpoint is not { } endpoint)
            return;
        DocRequestPreview.Text = (DocRequestExamples.SelectedItem as ApiDocumentExample)?.Text ?? "";
        DocCopyBody.Visibility = DocRequestPreview.Visibility = DocRequestPreview.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (endpoint.RequestContent.Count > 0 && endpoint.BodyDescription.Length == 0)
        {
            string formats = string.Join(" / ", endpoint.RequestContent.Select(content => content.MediaType));
            DocRequestHint.Text = endpoint.BodyRequired ? $"{formats} · 必填" : formats;
        }
        UpdateEndpointCommand();
    }

    private void DocumentResponseChanged(object sender, SelectionChangedEventArgs args)
    {
        var response = DocResponses.SelectedItem as ApiDocumentResponse;
        DocResponseDescription.Text = response?.Description ?? "";
        DocResponseHeaders.ItemsSource = response?.Headers;
        DocResponseFormats.ItemsSource = response?.Content;
    }

    private void DocumentOriginChanged(object sender, SelectionChangedEventArgs args) => UpdateEndpointCommand();

    private void UpdateEndpointCommand()
    {
        var origin = DocEndpointOrigin.SelectedItem as ApiDocumentServer;
        DocOriginHint.Text = origin?.Description ?? "请先在基础配置中保存监听地址或公网 HTTPS 地址。";
        DocCopyCommand.IsEnabled = origin != null && _documentEndpoint != null;
        if (origin is null || _documentEndpoint is not { } endpoint)
        {
            EndpointExample.Clear();
            DocCommandHint.Text = "";
            return;
        }

        var pathParameters = endpoint.Parameters.Where(parameter => parameter.Location == "path").ToArray();
        string path = endpoint.Path;
        foreach (var parameter in pathParameters)
            path = path.Replace($"{{{parameter.Name}}}", Uri.EscapeDataString(parameter.Example.Length == 0 ? $"example-{parameter.Name}" : parameter.Example), StringComparison.Ordinal);
        var query = endpoint.Parameters.Where(parameter => parameter.Location == "query" && parameter.Required)
            .Select(parameter => $"{Uri.EscapeDataString(parameter.Name)}={Uri.EscapeDataString(parameter.Example)}").ToArray();
        if (query.Length > 0)
            path += "?" + string.Join("&", query);
        string url = origin.Url.TrimEnd('/') + path;
        var options = new List<string> { $"curl.exe --request {endpoint.Method} '{url.Replace("'", "''", StringComparison.Ordinal)}'" };
        var hints = new List<string>();
        if (endpoint.Parameters.Any(parameter => parameter.Name == "Authorization"))
        {
            options.Add("-H \"Authorization: Bearer $env:MIRROR_API_KEY\"");
            hints.Add("先设置环境变量 MIRROR_API_KEY。");
        }
        if (endpoint.Parameters.Any(parameter => parameter.Name == "Idempotency-Key"))
        {
            options.Add("-H \"Idempotency-Key: $env:MIRROR_IDEMPOTENCY_KEY\"");
            hints.Add("新任务给 MIRROR_IDEMPOTENCY_KEY 设置新值，重试时沿用原值。");
        }
        if (pathParameters.Length > 0)
            hints.Add("请将路径中的示例编号换成实际编号。");
        if (endpoint.Responses.Any(response => response.Content.Any(content => content.MediaType == "text/event-stream")))
            options.Add("--no-buffer -H 'Accept: text/event-stream'");
        if (endpoint.RequestContent.Any(content => content.MediaType == "multipart/form-data"))
        {
            string file = endpoint.Path == "/api/v3/apks" ? "release.apk" : "sample.txt";
            options.Add($"--form 'file=@{file}'");
            hints.Add("将示例文件名换为实际文件路径。");
        }
        else if (endpoint.RequestContent.Any(content => content.MediaType == "application/json"))
        {
            options.Add("-H 'Content-Type: application/json' --data-binary '@request.json'");
            hints.Add("将请求体保存为 UTF-8 编码的 request.json，并替换其中的示例值。");
        }
        if (endpoint.Path == "/api/v3/adb/files/{fileId}")
            options.Add("--output 'download'");
        EndpointExample.Text = string.Join(" `\n  ", options);
        DocCommandHint.Text = string.Join(" ", hints);
    }

    private void OpenDocumentTaskResult(object sender, RoutedEventArgs args) => SelectDocumentEndpoint("GET", "/api/v3/adb/tasks/{taskId}");

    private void SelectDocumentEndpoint(string method, string path)
    {
        _preferredEndpoint = (method, path);
        ApiNavigation.SelectedItem = ApiDocumentationTab;
        if (DocSearch.Text.Length != 0)
            DocSearch.Clear();
        else
            RefreshDocumentCatalog();
    }

    private void CopyEndpointPath(object sender, RoutedEventArgs args) => Copy(DocPath.Text, "接口路径已复制。");

    private void CopyEndpointBody(object sender, RoutedEventArgs args) => Copy(DocRequestPreview.Text, "请求体示例已复制。");

    private void CopyDocumentExample(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is ApiDocumentExample example)
            Copy(example.Text, "示例已复制。");
    }

    private void CopyEndpointExample(object sender, RoutedEventArgs args) => Copy(EndpointExample.Text, "请求示例已复制。");

    private void ExportOpenApiClicked(object sender, RoutedEventArgs args) => RunUi(() =>
    {
        var dialog = new SaveFileDialog
        {
            FileName = "openapi.json",
            Filter = "OpenAPI JSON (*.json)|*.json",
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var settings = Store.LoadSettings();
        using var stream = File.Create(dialog.FileName);
        ApiOpenApi.Export(stream, settings);
        PageFeedback.Text = $"OpenAPI 已导出 · APK 单文件上限 {settings.MaxApkSizeMiB} MiB。";
    });

    private async void TestPublicAccess(object sender, RoutedEventArgs args)
    {
        if (_lifetime is not { } lifetime)
            return;
        TestResponse.Clear();
        TestResponse.Visibility = Visibility.Collapsed;
        Uri? url = null;
        RunUi(() => url = GetPublicEndpoint(Store.LoadSettings().PublicUrl, "/api/v3/devices"));
        if (url == null)
        {
            TestFeedback.Text = "请先在「基础配置」保存公网 HTTPS 根地址。";
            return;
        }
        var secret = TemporaryKey.Password.Trim();
        TemporaryKey.Clear();
        if (secret.Length == 0 || secret.Length > 512 || secret.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
        {
            TestFeedback.Text = "请输入有效的临时 API 密钥。";
            return;
        }

        TestButton.IsEnabled = false;
        TestFeedback.Text = "正在查询公网设备列表…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            using var response = await PublicClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            const int maxBytes = 32_768;
            var bytes = new byte[maxBytes + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token);
            if (_lifetime != lifetime)
                return;

            TestFeedback.Text = response.StatusCode == HttpStatusCode.OK
                ? "200 OK · 设备查询收到响应"
                : $"HTTP {(int)response.StatusCode} · {response.ReasonPhrase?.Replace(secret, "•••", StringComparison.Ordinal)}";
            string body = Encoding.UTF8.GetString(bytes, 0, Math.Min(count, maxBytes)).Replace(secret, "•••", StringComparison.Ordinal);
            TestResponse.Text = DisplayPayload(body) + (count > maxBytes ? "\n响应已截断。" : "");
            TestResponse.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            if (_lifetime == lifetime)
                TestFeedback.Text = error is OperationCanceledException ? "公网查询超时。" : "未能完成公网 HTTPS 查询。";
        }
        finally
        {
            if (_lifetime == lifetime)
                TestButton.IsEnabled = true;
        }
    }

    private void StartLogQuery()
    {
        var until = DateTimeOffset.UtcNow;
        int? hours = (LogAge.SelectedItem as Choice<int?>)?.Value;
        var statusText = LogStatus.Text.Trim();
        int? status = null;
        if (statusText.Length != 0)
        {
            if (!int.TryParse(statusText, NumberStyles.None, CultureInfo.InvariantCulture, out int code) || code is < 100 or > 599)
                throw new ArgumentException("HTTP 状态请填写 100 至 599 的状态码。");
            status = code;
        }

        var ipText = LogIp.Text.Trim();
        string? ip = ipText.Length == 0 ? null : IPAddress.TryParse(ipText, out var address)
            ? address.ToString() : throw new ArgumentException("请输入完整的来源 IP。");
        _logFilter = new((LogKey.SelectedItem as Choice<string?>)?.Value, ip,
            (LogMethod.SelectedItem as Choice<string?>)?.Value, status, hours is int value ? until.AddHours(-value) : null, until);
        LoadLogPage(0);
    }

    private void LoadLogPage(int page)
    {
        var filters = _logFilter;
        int size = (LogPageSize.SelectedItem as Choice<int>)?.Value ?? 20;
        var logs = Store.ListRequestLogs(filters.KeyId, filters.ClientIp, size + 1, checked(page * size),
            filters.Since, filters.Method, filters.Status, filters.Until);
        if (logs.Count == 0 && page > 0)
        {
            LoadLogPage(page - 1);
            return;
        }
        LogGrid.ItemsSource = logs.Take(size).Select(log => new LogRow(log)).ToArray();
        LogEmpty.Visibility = logs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _logPage = page;
        LogPageLabel.Text = $"第 {page + 1} 页";
        PreviousLogPage.IsEnabled = page > 0;
        NextLogPage.IsEnabled = logs.Count > size;
        PageFeedback.Text = "";
    }

    private void SearchLogs(object sender, RoutedEventArgs args) => RunUi(StartLogQuery);

    private void ResetLogs(object sender, RoutedEventArgs args)
    {
        LogAge.SelectedIndex = LogKey.SelectedIndex = LogMethod.SelectedIndex = 0;
        LogIp.Clear();
        LogStatus.Clear();
        RunUi(StartLogQuery);
    }

    private void PreviousLogs(object sender, RoutedEventArgs args) => RunUi(() => LoadLogPage(Math.Max(0, _logPage - 1)));

    private void NextLogs(object sender, RoutedEventArgs args) => RunUi(() => LoadLogPage(_logPage + 1));

    private void LogPageSizeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_ready)
            RunUi(() => LoadLogPage(0));
    }
    private void LogDetailsClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: LogRow row })
            RunUi(() => ShowRequestDetails(row.Log.Id));
    }

    private void ShowRequestDetails(string requestId)
    {
        var log = Store.FindRequestLog(requestId) ?? throw new InvalidOperationException("该请求的日志已清理。");
        _requestDetails = log;
        var row = new LogRow(log);
        var isInstall = log.BatchId is { } batchId && _services.Api.Batches.GetBatchForAdmin(batchId) != null;
        var relatedTask = log.BatchId == null ? "" : $"    {(isInstall ? "安装批次" : "任务")} ID {log.BatchId}";
        DetailHeading.Text = $"{row.Request}    ·    HTTP {log.HttpStatus}    ·    {row.Duration}";
        DetailMetadata.Text = $"调用方 {row.KeyLabel}    来源 {log.ClientIp}    请求 ID {log.Id}{relatedTask}";
        DetailRequest.Text = DisplayPayload(log.RequestJson);
        DetailResponse.Text = DisplayPayload(log.ResponseJson);
        DetailTabs.SelectedIndex = 0;
        var callbacks = Store.ListCallbackLogs(log.Id, log.BatchId);
        CallbackList.ItemsSource = callbacks.Select(callback => new Choice<ApiCallbackLog>(callback,
            $"{callback.Timestamp.LocalDateTime:MM-dd HH:mm:ss} · 第 {callback.Attempt} 次 · {CallbackState(callback.Status)}")).ToArray();
        CallbackList.SelectedIndex = callbacks.Count == 0 ? -1 : 0;
        if (callbacks.Count == 0)
            CallbackDetails.Text = "还没有回调记录。";

        ShowOverlay(DetailsPanel, "请求详情", 970, isInstall && log.BatchId != null ? "查看安装批次" : null, OpenAssociatedBatch, "关闭");
    }

    private void CallbackChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CallbackList.SelectedItem is not Choice<ApiCallbackLog> row)
            return;

        var callback = row.Value;
        CallbackDetails.Text = $"地址 {callback.Url}\n状态 {CallbackState(callback.Status)}\nHTTP 状态 {callback.ResponseStatus?.ToString(CultureInfo.InvariantCulture) ?? "—"}" +
            $"\n\n回调请求\n{DisplayPayload(callback.RequestJson)}\n\n回调响应\n{DisplayPayload(callback.ResponseJson)}";
    }

    private static string CallbackState(string state) => state switch
    {
        "queued" => "待发送",
        "sending" => "发送中",
        "delivered" => "已送达",
        "failed" => "发送失败",
        "unconfirmed" => "待核实",
        "skipped" => "已跳过",
        _ => state
    };

    private void OpenAssociatedBatch()
    {
        if (_requestDetails is not { BatchId: { } batchId } request)
            return;
        var batch = _services.Api.Batches.GetBatchForAdmin(batchId)
            ?? throw new InvalidOperationException("关联批次已清理或不存在。");
        var counts = batch.Counts;
        BatchSummary.Text = $"{batch.BatchId} · {BatchState(batch.Status)} · {batch.PackageName}\n" +
            $"共 {counts.Total} 台 · 成功 {counts.Succeeded} · 失败 {counts.Failed} · 待核实 {counts.Unknown} · 跳过 {counts.Skipped} · 取消 {counts.Cancelled}";
        BatchDetails.Text = string.Join("\n\n", batch.Devices.Select(device =>
            $"{device.DeviceName} · {BatchState(device.Status)}{(string.IsNullOrWhiteSpace(device.Output) ? "" : $"\n{device.Output}")}"));
        ShowOverlay(BatchPanel, "关联安装批次", 800, "返回请求详情", () => ShowRequestDetails(request.Id), "关闭");
    }

    private static string BatchState(string state) => state switch
    {
        "queued" => "排队中",
        "running" => "执行中",
        "succeeded" => "成功",
        "failed" => "失败",
        "unknown" => "待核实",
        "skipped" => "跳过",
        "completed" => "已完成",
        "cancelled" => "已取消",
        _ => state
    };

    private static string DisplayPayload(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "—";
        try
        {
            using var document = JsonDocument.Parse(value);
            return JsonSerializer.Serialize(document.RootElement, DisplayJson);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private void ShowOverlay(FrameworkElement panel, string title, int width, string? actionLabel, Action? action,
        string cancel = "取消", Control? initialFocus = null)
    {
        bool opening = !IsDialogOpen;
        if (opening)
            _returnFocus = Keyboard.FocusedElement;
        if (panel != CreatedPanel)
            ClearCreatedSecrets();

        GroupDropDown.IsChecked = DeviceDropDown.IsChecked = ApkInstallDropDown.IsChecked = false;
        PermissionPreviewPanel.Visibility = Visibility.Collapsed;
        foreach (var item in new FrameworkElement[] { CreatePanel, CreatedPanel, EditPanel, DetailsPanel, BatchPanel,
                     GenerateCertificatePanel, ImportCertificatePanel, SdkLicensePanel })
            item.Visibility = item == panel ? Visibility.Visible : Visibility.Collapsed;
        DialogCard.Width = width;
        DialogTitle.Text = title;
        DialogFeedback.Text = "";
        DialogCancel.Content = cancel;
        DialogPrimary.Content = actionLabel ?? "";
        DialogPrimary.Visibility = actionLabel == null ? Visibility.Collapsed : Visibility.Visible;
        DialogPrimary.IsDefault = actionLabel != null;
        _dialogAction = action;
        DialogOverlay.Visibility = Visibility.Visible;
        DialogScroll.ScrollToTop();
        ApiContent.IsEnabled = false;
        if (opening)
            DialogVisibilityChanged?.Invoke(this, EventArgs.Empty);
        (initialFocus ?? DialogCancel).Focus();
    }

    private void CloseOverlay(bool restoreFocus = true)
    {
        CreateExpiry.IsDropDownOpen = EditExpiry.IsDropDownOpen = false;
        GroupDropDown.IsChecked = DeviceDropDown.IsChecked = ApkInstallDropDown.IsChecked = false;
        if (KeyOperationsButton.ContextMenu is { } menu)
            menu.IsOpen = false;
        if (CallbackHelpButton.ToolTip is ToolTip tip)
            tip.IsOpen = false;
        DialogPrimary.IsDefault = false;
        DialogOverlay.Visibility = Visibility.Collapsed;
        ApiContent.IsEnabled = true;
        _dialogAction = null;
        _editKeyId = null;
        _editOriginalExpiry = null;
        _requestDetails = null;
        ClearCreatedSecrets();
        ImportCertificatePassword.Clear();
        DialogVisibilityChanged?.Invoke(this, EventArgs.Empty);
        if (restoreFocus && _returnFocus is { } target)
            Keyboard.Focus(target);
        _returnFocus = null;
    }

    private void ClearCreatedSecrets()
    {
        CreatedKey.Clear();
        CreatedSigningKey.Clear();
    }

    private void DialogPrimaryClicked(object sender, RoutedEventArgs args)
    {
        if (_dialogAction is { } action)
            RunUi(action);
    }

    private void CancelDialog(object sender, RoutedEventArgs args) => CloseOverlay();

    private void PanelKeyPressed(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && DialogOverlay.Visibility == Visibility.Visible)
        {
            args.Handled = true;
            if (CallbackHelpButton.ToolTip is ToolTip { IsOpen: true } tip)
                tip.IsOpen = false;
            else if (CreateExpiry.IsDropDownOpen || EditExpiry.IsDropDownOpen)
                CreateExpiry.IsDropDownOpen = EditExpiry.IsDropDownOpen = false;
            else if (GroupPopup.IsOpen || DevicePopup.IsOpen || ApkInstallPopup.IsOpen)
            {
                var toggle = GroupPopup.IsOpen ? GroupDropDown : DevicePopup.IsOpen ? DeviceDropDown : ApkInstallDropDown;
                toggle.IsChecked = false;
                toggle.Focus();
            }
            else
                CloseOverlay();
        }
    }

    private void Copy(string value, string feedback)
    {
        if (string.IsNullOrEmpty(value))
            return;
        RunUi(() =>
        {
            Clipboard.SetText(value);
            Feedback.Text = feedback;
        });
    }

    private TextBlock Feedback => DialogOverlay.Visibility == Visibility.Visible ? DialogFeedback : PageFeedback;

    private void RunUi(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            Feedback.Text = error.Message;
        }
    }

    private sealed record CertificateChoice(string Thumbprint, string Label, ApiCertificateInfo? Certificate);

    private sealed record KeyRow(ApiKeyInfo Key, Brush StateBrush)
    {
        public string Name => Key.Policy.Name;
        public string Mask => ApiManagementWindow.Mask(Key.Suffix);
        public string Scope
        {
            get
            {
                string groups = string.Join("、", Key.Policy.DeviceGroups.Select(GroupLabel));
                string devices = Key.Policy.DeviceIds.Length == 0 ? "" : $"{Key.Policy.DeviceIds.Length} 台设备";
                if (groups.Length == 0 && devices.Length == 0)
                    return Key.Policy.UseExpandedScopes ? "全部设备" : "未分配（旧版）";
                if (!Key.Policy.UseExpandedScopes)
                    return string.Join(" 或 ", new[] { groups, devices }.Where(value => value.Length > 0)) + "（旧版）";
                return groups.Length == 0 ? devices : devices.Length == 0 ? groups : $"{groups} 且 {devices}";
            }
        }
        public string Expiry => ExpirationDate(Key.Policy.ExpiresAt)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "长期有效";
        public string State => Key.IsRevoked ? "已撤销" : IsExpired(Key) ? "已过期" : Key.IsActive ? "已启用" : "未启用";
        public string ToggleLabel => Key.Policy.Enabled ? "停用" : "启用";
        public bool CanEdit => !Key.IsRevoked;
        public bool CanToggle => !Key.IsRevoked && (Key.Policy.Enabled || !IsExpired(Key));
    }

    private sealed record LogRow(ApiRequestLog Log)
    {
        public string Time => Log.Timestamp.LocalDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        public string KeyLabel => string.IsNullOrEmpty(Log.KeyName) ? "未识别" : $"{Log.KeyName} · {Mask(Log.KeySuffix)}";
        public string Request => $"{Log.Method} {Log.Path}";
        public string Duration => $"{Log.DurationMs} ms";
        public int StatusFamily => Log.HttpStatus / 100;
    }

    private sealed record LogFilter(string? KeyId, string? ClientIp, string? Method, int? Status, DateTimeOffset? Since, DateTimeOffset Until);

    private sealed class DevicePermissionOption(string id, string label, string? group, bool isRegistered) : ViewState
    {
        private string _scopeHint = "";
        public string Id { get; } = id;
        public string Label { get; } = label;
        public string? Group { get; } = group;
        public bool IsRegistered { get; } = isRegistered;
        public string ScopeHint { get => _scopeHint; set => Update(ref _scopeHint, value, nameof(ScopeHint), nameof(ScopeOrder)); }
        public int ScopeOrder => !IsRegistered ? 2 : _scopeHint.Length > 0 ? 1 : 0;
    }

    private sealed class PermissionOption(string label, ApiPermission permission, bool selected)
    {
        public string Label { get; } = label;
        public ApiPermission Permission { get; } = permission;
        public bool Selected { get; set; } = selected;
    }

    private sealed record PermissionGroupOption(string Category, PermissionOption[] Permissions);

    private AdbCommandOption[] BuildAdbCommandOptions(string[]? enabled, string[]? instant = null, string[]? deferred = null) =>
        ApiAdbTaskService.Commands.Select(command =>
        {
            string path = ApiHost.PreferredCommandEndpoint(command.Name);
            string method = command.Name == "devices" ? "GET" : "POST";
            string? title = _documentEndpoints.FirstOrDefault(endpoint => endpoint.Method == method && endpoint.Path == path)?.Title;
            return new AdbCommandOption(command, path, title,
                enabled?.Contains(command.Name, StringComparer.Ordinal) == true,
                instant?.Contains(command.Name, StringComparer.Ordinal) == true,
                deferred?.Contains(command.Name, StringComparer.Ordinal) == true);
        }).ToArray();

    private sealed class AdbCommandOption(ApiAdbCommand command, string path, string? endpointLabel, bool enabled, bool instant, bool deferred) : ViewState
    {
        private bool _enabled = enabled && command.HasApiSwitch;
        private bool _selected;
        public string Name => command.Name;
        public string Category => command.Category;
        public string Description => command.Description;
        public string InstallLabel => Name switch
        {
            "install" => "常规安装",
            "install-multiple" => "安装拆分 APK",
            "install-multi-package" => "安装多个 APK",
            _ => Name
        };
        public string Endpoint => path.Length > 0 ? path : "本机 ADB 工具";
        public string EndpointLabel => endpointLabel ?? Endpoint;
        public bool HasDocument => endpointLabel != null;
        public bool IsDedicated => Name == "devices";
        public bool SupportsInstant => command.SupportsInstant;
        public bool SupportsDeferred => command.SupportsDeferred;
        public bool UsesApkEndpoint => command.UsesApkEndpoint;
        public bool Supported => command.HasApiSwitch;
        public string ModeLabel => UsesApkEndpoint ? "APK 专用" : SupportsInstant && SupportsDeferred ? "即时 / 延时"
            : SupportsInstant ? "即时" : SupportsDeferred ? "延时" : "—";
        public bool Enabled { get => _enabled; set => Update(ref _enabled, Supported && value, nameof(Enabled), nameof(Status)); }
        public bool Selected { get => _selected; set => Update(ref _selected, Supported && value); }
        public string Status => Supported ? Enabled ? "已启用" : "已停用" : IsDedicated ? "专用接口" : "仅本机";
        public bool Instant { get; set; } = instant && command.SupportsInstant;
        public bool Deferred { get; set; } = deferred && command.SupportsDeferred;
    }

    private sealed class CommandCategory(string name, AdbCommandOption[] commands) : ViewState
    {
        private readonly int _supportedCount = commands.Count(command => command.Supported);
        public string Name { get; } = name;
        public AdbCommandOption[] Commands { get; } = commands;
        public string CountLabel => _supportedCount == 0 ? "—" : $"{Commands.Count(command => command.Enabled)}/{_supportedCount}";
        public void RefreshCount() => Notify(nameof(CountLabel));
    }

    private sealed record DocumentGroup(string Name, int Count);
    private sealed record DocumentLabel(string Name, string Description);
}
