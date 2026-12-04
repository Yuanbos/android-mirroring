using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;

namespace AndroidMirroring.Desktop;

public sealed partial class MainWindowViewModel : ViewState
{
    private const int MinimumWallRows = 5;
    private const int MinimumWallColumns = 10;
    private const int MaximumWallRows = 15;
    private const int MaximumWallColumns = 20;
    private const int WallCapacity = MaximumWallRows * MaximumWallColumns;
    private const string UsbPrefix = "usb:";
    private static readonly WallBatchAction[] BuiltInWallBatchActions =
    [
        new("home", "回到主页", "常用动作", "\uE80F"),
        new("back", "返回", "常用动作", "\uE72B")
    ];
    private readonly ApplicationServices _services;
    private readonly Func<DeviceLink, RecordingProfile, Action<DeviceFrame>, CancellationToken, Task> _runDetailPreview;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, DeviceFrame> _frames = new();
    private readonly Dictionary<string, DeviceTile> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _connectionGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecordingProfile> _profiles = new(StringComparer.Ordinal);
    private readonly HashSet<(string DeviceId, long Version)> _recovering = [];
    private readonly HashSet<string> _removing = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _frameClock;
    private long _performanceSampleTime = Environment.TickCount64;
    private TimeSpan? _previousProcessorTime;
    private DetailPreviewRequest? _sampledDetail;
    private long _sampledDetailFrames;
    private string _previewPerformanceSummary = "正在采集投屏性能…";
    private string _activePreviewPerformance = "";
    private string _activePreviewPerformanceDetails = "";
    private readonly SemaphoreSlim _connectionCapacity = new(5);
    private readonly DeviceTile _emptyTile = new(null);
    private readonly List<string> _selectedIds = [];
    private string[] _deviceWallOrder;
    private AppSettings _settings;
    private DeviceTile? _activeTile;
    private bool _detailPreviewVisible;
    private DetailPreviewRequest? _detailPreview;
    private IDisposable? _controlLease;
    private string? _controlDeviceId;
    private int _controlWork;
    private bool _releaseControl;
    private string _searchText = "";
    private string _deviceFilter = "all";
    private string _statusMessage = "";
    private WorkflowDefinition? _activeWorkflow;
    private WorkflowStepRow? _activeStep;
    private string _workflowSearchText = "";
    private string? _workflowDirectorySelectionId;
    private bool _refreshingWorkflowDirectory;
    private bool _isNewWorkflow;
    private bool _isWorkflowEditing;
    private bool _workflowDraftDirty;
    private CommandTemplate? _activeAdbTemplate;
    private OperationRow? _activeAdbResult;
    private OperationRow? _activeRunResult;
    private ElementRow? _selectedElement;
    private string _elementStatus = "";
    private string _elementCaptureStatus = "";
    private string _elementSearchText = "";
    private string _elementFilter = "all";
    private ElementTree? _elementSnapshot;
    private ElementTree? _elementPointSnapshot;
    private BitmapSource? _elementBrowseFrame;
    private BitmapSource? _elementPointFrame;
    private BitmapSource? _elementFrozenFrame;
    private IReadOnlyList<Choice<ElementWindow>> _elementWindowChoices = [];
    private ElementWindow? _selectedElementWindow;
    private bool _showElementLayoutNodes;
    private IReadOnlyList<Choice<ElementSelector>> _elementLocators = [];
    private ElementSelector? _selectedElementLocator;
    private ElementSelector? _verifiedElementLocator;
    private string _elementLocatorFeedback = "";
    private string _elementTestAction = "click";
    private string _elementTestText = "";
    private bool _elementActionInFlight;
    private ElementRow? _elementRoot;
    private ElementRow? _elementPointRoot;
    private ElementRow? _visibleElementPointRoot;
    private long _elementSnapshotEpoch;
    private bool _elementBrowseStale;
    private (double Width, double Height) _elementBrowseSize;
    private (double Width, double Height) _elementPointSize;
    private readonly Dictionary<int, ElementRow> _elementIndex = new();
    private readonly Dictionary<int, ElementRow> _elementPointIndex = new();
    private readonly Dictionary<ElementNode, ElementRow> _visibleElements = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ElementNode, ElementRow> _visiblePointElements = new(ReferenceEqualityComparer.Instance);
    private readonly List<ElementNode> _elementCandidates = [];
    private bool _showElementAgentInstall;
    private bool _elementAgentUpdateRequired;
    private ElementAgentVersionCheck? _elementAgentVersion;
    private DeviceTile? _elementInstallTarget;
    private string _adbCommandText = "";
    private bool _adbTemplateShowInDeviceWall;
    private string _selectedBatchAction = "home";
    private string _adbSelectionSearch = "";
    private string _adbSelectionStatus = "all";
    private bool _editingAdbSelection;
    private bool _updatingAdbChoices;
    private bool _isRunning;
    private bool _hasRun;
    private bool _connectionBusy;
    private DiscoveredAdbDevice? _selectedDiscoveredDevice;
    private CancellationTokenSource? _discoveryRequest;
    private readonly List<AdbImportRow> _adbImportRows = [];
    private CancellationTokenSource? _adbImportRequest;
    private string _adbImportSearch = "";
    private bool _showAbnormalAdbDevices;
    private bool _closed;

    private CancellationTokenSource? _runCancellation;
    private CancellationTokenSource? _elementCancellation;

    public MainWindowViewModel(ApplicationServices services) : this(services, services.Mirroring.RunDetailAsync)
    {
    }

    internal MainWindowViewModel(ApplicationServices services,
        Func<DeviceLink, RecordingProfile, Action<DeviceFrame>, CancellationToken, Task> runDetailPreview)
    {
        _services = services;
        _runDetailPreview = runDetailPreview;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _settings = _services.Database.LoadSettings();

        QualitySettings =
        [
            new("预览长边", [new(360, "360 px"), new(480, "480 px"), new(640, "640 px"), new(720, "720 px")]),
            new("预览帧率", [new(5, "5 帧/秒"), new(8, "8 帧/秒"), new(10, "10 帧/秒"), new(15, "15 帧/秒")]),
            new("预览码率", [new(250_000, "0.25 Mbps"), new(500_000, "0.5 Mbps"), new(750_000, "0.75 Mbps"), new(1_000_000, "1 Mbps")]),
            new("高清预览", [new(1280, "720p · 24 帧/秒"), new(1920, "1080p · 30 帧/秒"), new(2560, "1440p · 30 帧/秒")]),
            new("硬件解码", [new(1, "自动"), new(0, "软件解码")]),
            new("小窗解码", [new(0, "跟随硬件解码设置"), new(1, "软件解码")])
        ];
        ConnectionSettings =
        [
            new("首选连接", [new(1, "有线优先"), new(0, "Wi-Fi 优先")]),
            new("最大并发动作", [new(2, "2 台"), new(5, "5 台"), new(8, "8 台"), new(10, "10 台"), new(15, "15 台")])
        ];
        ResetSettingsDraft(_settings);

        var registeredDevices = _services.Devices.List();
        foreach (var device in registeredDevices)
        {
            _devices[device.Id] = new DeviceTile(device);
        }
        _deviceWallOrder = _services.Database.LoadDeviceWallOrder()
            .Where(id => id != null && _devices.ContainsKey(id))
            .Concat(registeredDevices.Select(device => device.Id))
            .Distinct(StringComparer.Ordinal).ToArray();

        foreach (var workflow in _services.Database.LoadWorkflows())
        {
            WorkflowCatalog.Add(workflow);
        }
        foreach (var ruleSet in _services.Database.LoadPopupRuleSets())
            PopupRuleSets.Add(ruleSet);
        SelectedPopupRuleSet = PopupRuleSets.FirstOrDefault();
        RefreshWorkflowDirectory();

        var templates = _services.Database.LoadCommandTemplates().ToList();
        if (!templates.Any(item => item.Id is "foreground-app" or "builtin-foreground"))
        {
            templates.Add(new("builtin-foreground", "查看前台应用", "shell dumpsys activity activities"));
        }
        foreach (var template in templates.OrderBy(item => item.Id switch
        {
            "device-model" => 0, "android-version" => 1, "foreground-app" or "builtin-foreground" => 2,
            "installed-apps" => 3, _ => 4
        }))
        {
            AdbTemplates.Add(template);
        }
        ActiveAdbTemplate = AdbTemplates.FirstOrDefault();

        RefreshWall();
        _services.Mirroring.FrameReceived += ReceiveFrame;
        _services.Mirroring.StateChanged += ReceiveState;
        _frameClock = new DispatcherTimer(DispatcherPriority.Render, _dispatcher) { Interval = TimeSpan.FromMilliseconds(75) };
        _frameClock.Tick += ApplyFrames;
        _frameClock.Start();
    }

    public ObservableCollection<DeviceTile> Tiles { get; } = [];
    public int WallRows { get; private set; } = MinimumWallRows;
    public int WallColumns { get; private set; } = MinimumWallColumns;
    public bool IsDenseWall => WallRows > MinimumWallRows || WallColumns > MinimumWallColumns;
    public ObservableCollection<DeviceTile> SelectedTiles { get; } = [];
    public ObservableCollection<DeviceChoice> DeviceChoices { get; } = [];
    public ObservableCollection<WorkflowDefinition> WorkflowCatalog { get; } = [];
    public ObservableCollection<WorkflowStepRow> WorkflowSteps { get; } = [];
    public ObservableCollection<CommandTemplate> AdbTemplates { get; } = [];
    public ObservableCollection<OperationRow> AdbResults { get; } = [];
    public ObservableCollection<OperationRow> RunResults { get; } = [];
    public ObservableCollection<DeviceTile> RunTargets { get; } = [];
    public ObservableCollection<ElementRow> ElementRoots { get; } = [];
    public ObservableCollection<ElementPropertyGroup> ElementPropertyGroups { get; } = [];
    public IReadOnlyList<SettingRow> QualitySettings { get; }
    public IReadOnlyList<SettingRow> ConnectionSettings { get; }

    public IReadOnlyList<Choice<string>> WorkflowActions { get; } =
    [
        new("openApp", "打开应用"), new("waitElement", "等待元素"), new("clickElement", "点击元素"),
        new("assertElement", "检查元素"), new("setText", "输入文字"), new("swipe", "滑动"),
        new("tap", "点击坐标"), new("wait", "等待"), new("home", "回到主页"),
        new("back", "返回"), new("adb", "运行 ADB 命令")
    ];
    public IReadOnlyList<Choice<string>> WorkflowSwipeModes { get; } =
    [
        new("container", "按可滚动区域"), new("trajectory", "按画面轨迹"), new("absolute", "按绝对坐标")
    ];
    public IReadOnlyList<Choice<string>> WorkflowSwipeDirections { get; } =
    [
        new("up", "从下往上"), new("down", "从上往下"), new("left", "从右往左"), new("right", "从左往右")
    ];
    public string DeviceSummary
    {
        get
        {
            int online = _devices.Values.Count(device => device.IsOnline);
            int disabled = _devices.Values.Count(device => !device.IsEnabled);
            return $"{_devices.Count} 台设备  ·  {online} 在线  ·  {_devices.Count - online - disabled} 离线" +
                (disabled == 0 ? "" : $"  ·  {disabled} 停用");
        }
    }
    public bool HasEmptyWall => Tiles.All(tile => !tile.HasDevice);
    public string PreviewPerformanceSummary => _previewPerformanceSummary;
    public string ActivePreviewPerformance => _activePreviewPerformance;
    public string ActivePreviewPerformanceDetails => _activePreviewPerformanceDetails;
    public string EmptyWallText => _devices.Count == 0 ? "尚未连接设备" : "没有匹配的设备";
    public bool HasSelection => SelectedTiles.Count > 0;
    public string SelectionSummary => $"已选 {SelectedTiles.Count} 台";
    public IReadOnlyList<DeviceTile> AdbSelectionPreview => SelectedTiles.Take(3).ToArray();
    public string AdbSelectionMoreLabel => SelectedTiles.Count > 3 ? $"另 {SelectedTiles.Count - 3} 台" : "";
    public IReadOnlyList<DeviceChoice> AdbSelectionRows { get; private set; } = [];
    public string AdbSelectionSearch
    {
        get => _adbSelectionSearch;
        set
        {
            if (Update(ref _adbSelectionSearch, value ?? "") && _editingAdbSelection)
                RefreshAdbSelectionRows();
        }
    }
    public string AdbSelectionStatus
    {
        get => _adbSelectionStatus;
        set
        {
            if (Update(ref _adbSelectionStatus, value ?? "all") && _editingAdbSelection)
                RefreshAdbSelectionRows();
        }
    }
    public string AdbSelectionDeviceCount => $"共 {DeviceChoices.Count} 台 · {DeviceChoices.Count(choice => choice.CanSelect)} 台可选";
    public string AdbSelectionSelectAllLabel =>
        $"{(string.IsNullOrWhiteSpace(AdbSelectionSearch) && AdbSelectionStatus == "all" ? "全选" : "全选结果")} {AdbSelectionRows.Count(choice => choice.CanSelect)} 台";
    public bool AdbSelectionCanSelectAll => AdbSelectionRows.Any(choice => choice.CanSelect && !choice.IsChecked);
    public bool AdbSelectionHasSelectableResults => AdbSelectionRows.Any(choice => choice.CanSelect);
    public bool? AdbSelectionAllChecked
    {
        get
        {
            if (!AdbSelectionRows.Any(choice => choice.IsChecked))
                return false;
            return AdbSelectionCanSelectAll ? null : true;
        }
    }
    public bool AdbSelectionHasSelected => DeviceChoices.Any(choice => choice.IsChecked);
    public string AdbSelectionSummary => $"已选 {DeviceChoices.Count(choice => choice.IsChecked)} 台";
    public string AdbSelectionOfflineSummary
    {
        get
        {
            int offline = DeviceChoices.Count(choice => choice.IsChecked && !choice.IsOnline);
            return offline == 0 ? "" : $"含离线 {offline} 台";
        }
    }
    public string AdbSelectionEmptyMessage => DeviceChoices.Count == 0 ? "请先在设备墙连接设备。"
        : AdbSelectionRows.Count == 0 ? "没有匹配的设备。" : "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Update(ref _searchText, value))
            {
                RefreshWall();
            }
        }
    }

    public DeviceTile? ActiveTile
    {
        get => _activeTile;
        private set
        {
            if (Update(ref _activeTile, value))
            {
                CancelElementCapture();
                ClearElementSnapshot();
                _selectedElementWindow = null;
                _elementWindowChoices = [];
                Notify(nameof(SelectedElementWindow), nameof(ElementWindowChoices));
                ElementStatus = "";
                _elementAgentUpdateRequired = false;
                SetElementAgentVersion(null);
                UpdateDetailPreview();
                Update(ref _activePreviewPerformance, "", nameof(ActivePreviewPerformance));
                Update(ref _activePreviewPerformanceDetails, "", nameof(ActivePreviewPerformanceDetails));
                NotifyActiveDevice();
            }
        }
    }
    public bool HasActiveDevice => ActiveTile?.Device != null;
    public bool HasActivePreview => ActiveTile?.Preview != null;
    public WriteableBitmap? ActiveDisplayPreview =>
        (_detailPreviewVisible ? DetailPreviewFor(ActiveTile)?.Preview : null) ?? ActiveTile?.Preview;
    public string ActiveDisplayStatus => (_detailPreviewVisible ? DetailPreviewFor(ActiveTile) : null) switch
    {
        { Preview: not null } => "高清投屏",
        { WaitingForWall: true } => "普通预览",
        { Finished: false } => "高清加载中",
        { Finished: true } => "普通预览",
        _ => "实时投屏"
    };
    public bool CanInspectActive => ActiveTile is { IsEnabled: true, Link: not null };
    public bool CanReconnectActive => ActiveTile?.IsEnabled == true;
    public bool IsControlling => _controlLease != null && !_releaseControl &&
        ActiveTile is { IsEnabled: true, Device: { } device } && _controlDeviceId == device.Id;
    public bool CanControlActive => IsControlling || ActiveTile?.IsOnline == true && ActiveTile.Preview != null && !HasPendingControl;
    public bool HasPendingControl => ActiveTile?.Device is { } device && _services.Operations.HasPending(device.Id);
    public bool CanUseDevicePower => ActiveTile is { IsEnabled: true, Link: not null, ToolbarActionInProgress: false } && !HasPendingControl;
    public bool CanSetDisplayPower => ActiveTile is { } tile && CanUseDevicePower && (tile.IsOnline || tile.DisplayPowerOffRequested);
    public string DisplayButtonLabel => ActiveTile?.DisplayPowerOffRequested == true ? "恢复实体屏幕" : "关闭实体屏幕";
    public string ActiveTitle => ActiveTile?.Name ?? "设备详情";
    public string ActiveLinkSummary => ActiveTile switch
    {
        { IsEnabled: false } tile => tile.StateLabel,
        { IsOnline: true, Link: not null } tile => $"{tile.LinkLabel} · ADB 已授权",
        { Link: not null } tile => $"{tile.LinkLabel} · {tile.StateLabel}",
        { } tile => tile.StateLabel,
        _ => "未选择设备"
    };
    public string ActiveStatus
    {
        get
        {
            if (ActiveTile is not { } tile)
            {
                return "未选择设备";
            }
            return tile.Link == null ? $"{tile.Name}  ·  {tile.StateLabel}" : $"{tile.Name}  ·  {tile.StateLabel}  ·  {tile.LinkLabel}";
        }
    }
    public string ActiveConnectionStatus => ActiveTile?.ConnectionMessage ?? "";
    public string ActiveConnectionLabel => ActiveTile?.IsOnline == true ? "重新连接" : "连接设备";
    public string PhoneHint => ActiveTile is null ? "选择设备以查看画面" : ActiveTile.Preview == null ? ActiveTile.StateLabel : "";
    public string ControlButtonLabel => IsControlling ? "结束控制" : "开始控制";
    public string StatusMessage
    {
        get => _statusMessage;
        set => Update(ref _statusMessage, value, nameof(StatusMessage), nameof(HasStatus));
    }
    public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);
    public string DataDirectory => _services.Database.DataDirectory;
    public string AdbEnvironment => _services.Adb.IsAvailable ? "已就绪" : "不可用";
    public string DecoderEnvironment => !_services.Mirroring.IsDecoderAvailable ? "解码器不可用"
        : !_settings.EnableHardwareDecoding ? "软件解码"
        : _settings.UseSoftwarePreviewDecoding ? "小窗软解 · 高清硬解优先"
        : _devices.Values.Any(tile => tile.IsOnline && tile.LastFrameIsHardware) ? "硬件解码运行中" : "等待解码验证";

    public string ConnectionTitle => IsEditingConnection ? "编辑连接" : "连接设备";
    public string ConnectionName { get; set; } = "";
    public string ConnectionHost { get; set; } = "";
    public string ConnectionPort { get; set; } = "5555";
    public bool IsUsbConnection => ConnectionType == ConnectionKind.Wired
        && ConnectionHost.StartsWith(UsbPrefix, StringComparison.OrdinalIgnoreCase);
    public bool CanEditConnectionPort => !IsUsbConnection;
    public string ConnectionAddressLabel => IsUsbConnection ? "USB 序列号" : "设备地址";
    public string ConnectionAddress
    {
        get => IsUsbConnection ? ConnectionHost[UsbPrefix.Length..] : ConnectionHost;
        set
        {
            bool wasUsb = IsUsbConnection;
            ConnectionHost = wasUsb && !value.StartsWith(UsbPrefix, StringComparison.OrdinalIgnoreCase)
                ? UsbPrefix + value : value;
            if (!wasUsb && IsUsbConnection)
            {
                ConnectionPort = "";
                NotifyConnectionEndpoint();
            }
        }
    }
    public string ConnectionGroup { get; set; } = "";
    public string ConnectionFeedback { get; private set; } = "";
    public Brush ConnectionFeedbackBrush { get; private set; } = Brushes.LightSlateGray;
    private DeviceEntry? ConnectionDevice { get; set; }
    private string ConnectionDraftId { get; set; } = "";
    public ConnectionKind ConnectionType { get; private set; } = ConnectionKind.Wired;
    public bool IsWifiConnection => ConnectionType == ConnectionKind.Wifi;
    public bool IsEditingConnection => ConnectionDevice != null;
    public bool ConnectionActionsEnabled => !_connectionBusy;
    public IReadOnlyList<DiscoveredAdbDevice> DiscoveredDevices { get; private set; } = [];
    public string DiscoveryStatus { get; private set; } = "";
    public bool CanRefreshDiscovery => _discoveryRequest == null && ConnectionActionsEnabled;
    public bool CanSelectDiscoveredDevice => CanRefreshDiscovery && DiscoveredDevices.Count > 0;

    public string AdbImportSearch
    {
        get => _adbImportSearch;
        set
        {
            if (Update(ref _adbImportSearch, value))
                Notify(nameof(AdbImportRows));
        }
    }

    public bool ShowAbnormalAdbDevices
    {
        get => _showAbnormalAdbDevices;
        set
        {
            if (Update(ref _showAbnormalAdbDevices, value))
                Notify(nameof(AdbImportRows));
        }
    }

    public IReadOnlyList<AdbImportRow> AdbImportRows
    {
        get
        {
            string search = AdbImportSearch.Trim();
            return _adbImportRows.Where(row => (ShowAbnormalAdbDevices || row.IsConnected || row.WasConnected || row.IsSelected) &&
                (search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                 row.Model.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                 row.AddressLabel.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        }
    }

    public IReadOnlyList<AdbImportRow> SelectedAdbImportRows =>
        _adbImportRows.Where(row => row.IsSelected && row.CanSelect).ToArray();
    public IReadOnlyList<string> AdbImportGroups => _devices.Values
        .Select(tile => tile.Device?.Group ?? "").Where(group => group.Length > 0)
        .Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture).ToArray();
    public int AdbImportSelectedCount => _adbImportRows.Count(row => row.IsSelected);
    public int AdbImportConnectedCount => _adbImportRows.Count(row => row.IsConnected);
    public bool AdbImportBusy => _adbImportRequest != null;
    public bool CanApplyAdbImport => !AdbImportBusy && SelectedAdbImportRows.Count != 0;
    public string AdbImportApplyLabel => SelectedAdbImportRows.Any(row => !row.IsRegistered) ? "保存并连接" : "保存修改";
    public string AdbImportFeedback { get; private set; } = "";

    public DiscoveredAdbDevice? SelectedDiscoveredDevice
    {
        get => _selectedDiscoveredDevice;
        set
        {
            if (value != null && (!CanSelectDiscoveredDevice || !DiscoveredDevices.Contains(value)))
            {
                return;
            }
            if (!Update(ref _selectedDiscoveredDevice, value) || value == null)
            {
                return;
            }
            var preferred = value.IsUsb ? ConnectionKind.Wired : value.ConnectionType;
            if (preferred is { } kind && kind != ConnectionType)
            {
                ConnectionType = kind;
                Notify(nameof(ConnectionType), nameof(IsWifiConnection));
            }
            if (value.IsUsb)
            {
                ConnectionHost = value.Endpoint;
                ConnectionPort = "";
            }
            else if (Uri.TryCreate("tcp://" + value.Endpoint, UriKind.Absolute, out var address) && address.Port > 0)
            {
                ConnectionHost = address.Host;
                ConnectionPort = address.Port.ToString(CultureInfo.InvariantCulture);
            }
            NotifyConnectionEndpoint();
            SetConnectionFeedback("");
        }
    }
    public string SelectionFeedback { get; private set; } = "";
    public string NameDialogTitle { get; set; } = "";
    public string DraftName { get; set; } = "";
    public string NameFeedback { get; set; } = "";
    public string ConfirmTitle { get; set; } = "";
    public string ConfirmMessage { get; set; } = "";

    public string WorkflowSearchText
    {
        get => _workflowSearchText;
        set
        {
            value ??= "";
            if (IsWorkflowEditing || _workflowSearchText == value)
                return;
            _workflowSearchText = value;
            RefreshWorkflowDirectory();
            Notify(nameof(WorkflowSearchText));
        }
    }

    public IReadOnlyList<WorkflowDefinition> FilteredWorkflowCatalog { get; private set; } = [];
    public bool HasFilteredWorkflows => FilteredWorkflowCatalog.Count > 0;
    public string WorkflowDirectoryEmptyText => WorkflowCatalog.Count == 0
        ? "还没有工作流，点击「新建工作流」开始。" : "没有找到匹配的工作流。";
    public IReadOnlyList<WorkflowPreviewStep> WorkflowPreviewSteps { get; private set; } = [];
    public bool HasWorkflowPreviewSteps => WorkflowPreviewSteps.Count > 0;

    public WorkflowDefinition? ActiveWorkflow
    {
        get => _activeWorkflow;
        set
        {
            if (IsWorkflowEditing || _refreshingWorkflowDirectory || value == null || !FilteredWorkflowCatalog.Contains(value))
                return;
            _workflowDirectorySelectionId = value.Id;
            if (!ReferenceEquals(_activeWorkflow, value))
            {
                _activeWorkflow = value;
                NotifyActiveWorkflow();
            }
        }
    }
    public bool HasWorkflow => ActiveWorkflow != null;
    public bool HasWorkflowSteps => ActiveWorkflow is { Steps.Count: > 0 } && !_isRunning;
    public string ActiveWorkflowTitle => ActiveWorkflow?.Name ?? "选择或新建工作流";
    public bool IsWorkflowEditing => _isWorkflowEditing;
    public bool HasUnsavedWorkflowChanges => IsWorkflowEditing && (_isNewWorkflow || _workflowDraftDirty || _workflowPopupBindingsDirty);
    public string WorkflowDraftSummary
    {
        get
        {
            int confirmed = WorkflowSteps.Count(row => row.IsConfirmed);
            int pending = WorkflowSteps.Count - confirmed;
            return pending == 0 ? $"已确认 {confirmed} 步" : $"已确认 {confirmed} 步 · {pending} 步待确认";
        }
    }

    public WorkflowStepRow? ActiveStep
    {
        get => _activeStep;
        set
        {
            if (Update(ref _activeStep, value))
                LoadStepEditor();
        }
    }
    public bool HasWorkflowStep => ActiveStep != null;
    public string WorkflowCurrentStepTitle => ActiveStep is { } row ? $"第 {row.Number} 步" : "当前步骤";
    private WorkflowStepForm StepForm => ActiveStep?.Form ?? WorkflowStepForm.Empty;
    public string StepAction
    {
        get => StepForm.Action;
        set
        {
            if (ApplyStepForm(StepForm with
            {
                Action = value,
                SwipeMode = value == "swipe" && StepForm.Action != "swipe" ? "container" : StepForm.SwipeMode
            }))
            {
                ResetWorkflowCapture();
                NotifyStepFields();
            }
        }
    }
    public string StepName { get => StepForm.Name; set => ApplyStepForm(StepForm with { Name = value }); }
    public string StepValue
    {
        get => StepForm.Value;
        set
        {
            if (ApplyStepForm(StepForm with { Value = value }, locatorChanged: true) && StepAction == "openApp" && CanChooseWorkflowApp)
            {
                WorkflowAppChoices = [];
                Notify(nameof(WorkflowAppChoices), nameof(CanChooseWorkflowApp));
                SetWorkflowCaptureFeedback("已使用手动填写的应用包名。");
            }
        }
    }
    public string StepResourceId { get => StepForm.ResourceId; set => ApplyStepForm(StepForm with { ResourceId = value }, locatorChanged: true); }
    public string StepContentDescription { get => StepForm.ContentDescription; set => ApplyStepForm(StepForm with { ContentDescription = value }, locatorChanged: true); }
    public string StepClassName { get => StepForm.ClassName; set => ApplyStepForm(StepForm with { ClassName = value }, locatorChanged: true); }
    public ElementSelector? StepScope => IsElementStep ? StepForm.Scope : null;
    public WorkflowRelation[]? StepRelations => IsElementStep ? StepForm.Relations : null;
    public string WorkflowScopeHeading => StepScope == null ? "定位范围 · 当前前台窗口" : "定位范围 · 指定容器";
    public string StepScopeResourceId
    {
        get => StepScope?.ResourceId ?? "";
        set => SetWorkflowScope((StepScope ?? new()) with { ResourceId = WorkflowOptional(value.Trim()) });
    }
    public string StepScopeText
    {
        get => StepScope?.Text ?? "";
        set => SetWorkflowScope((StepScope ?? new()) with { Text = WorkflowOptional(value.Trim()) });
    }
    public string StepScopeClassName
    {
        get => StepScope?.ClassName ?? "";
        set => SetWorkflowScope((StepScope ?? new()) with { ClassName = WorkflowOptional(value.Trim()) });
    }
    public string StepScopeDescription
    {
        get => StepScope?.ContentDescription ?? "";
        set => SetWorkflowScope((StepScope ?? new()) with { ContentDescription = WorkflowOptional(value.Trim()) });
    }
    public ObservableCollection<WorkflowRelationEditor> WorkflowRelationRows { get; } = [];
    public bool CanAddWorkflowRelation => IsElementStep && WorkflowRelationRows.Count < 8;
    public bool CanAddPickedWorkflowRelation => CanAddWorkflowRelation &&
        WorkflowPointElement is { Password: not true, Sensitive: not true } point && HasWorkflowSelectorFields(WorkflowAnchorProperties(point));
    public bool CanUsePickedWorkflowScope => IsElementStep && PickedWorkflowScope is { } scope && scope != StepScope;
    public bool HasAdvancedWorkflowLocator => StepForm.UsesRelationLocator;
    public bool IsAdvancedWorkflowLocatorApplied => ActiveStep?.AdvancedLocatorApplied == true;
    public bool CanApplyVerifiedWorkflowLocator => HasAdvancedWorkflowLocator && WorkflowLocatorCanApply && !IsAdvancedWorkflowLocatorApplied;

    private void SetWorkflowScope(ElementSelector scope)
    {
        if (IsElementStep && ApplyStepForm(StepForm with { Scope = HasWorkflowSelectorFields(scope) ? scope : null }, locatorChanged: true))
            Notify(nameof(StepScope), nameof(WorkflowScopeHeading), nameof(CanUsePickedWorkflowScope));
    }

    private void NotifyWorkflowScopeFields() => Notify(nameof(StepScope), nameof(StepScopeResourceId), nameof(StepScopeText),
        nameof(StepScopeClassName), nameof(StepScopeDescription), nameof(WorkflowScopeHeading), nameof(CanUsePickedWorkflowScope));

    public async Task UsePickedWorkflowScopeAsync()
    {
        if (!CanUsePickedWorkflowScope || PickedWorkflowScope is not { } scope)
            return;
        SetWorkflowScope(scope);
        NotifyWorkflowScopeFields();
        await ValidateWorkflowLocatorAsync();
    }

    public void AddWorkflowRelation(bool fromPoint = false, string kind = "descendant")
    {
        if (!CanAddWorkflowRelation)
            return;
        var relation = new WorkflowRelation(kind, new());
        if (fromPoint)
        {
            if (!CanAddPickedWorkflowRelation || WorkflowPointElement is not { } point)
                return;
            var selector = WorkflowAnchorProperties(point);
            relation = CurrentWorkflowPick is { } target && WorkflowDescendant(point, target, selector) is { } descendant
                ? descendant : relation with { Selector = selector };
            if (FillMatchingWorkflowAnchor(relation))
                return;
        }
        var editor = new WorkflowRelationEditor(relation, UpdateWorkflowRelations);
        WorkflowRelationRows.Add(editor);
        UpdateWorkflowRelations(editor);
    }

    private bool FillMatchingWorkflowAnchor(WorkflowRelation picked)
    {
        var fields = picked.Selector;
        int match = -1;
        for (int index = 0; index < WorkflowRelationRows.Count; index++)
        {
            var relation = WorkflowRelationRows[index].Value;
            var existing = relation.Selector;
            if (relation.Kind != picked.Kind && !(relation.Kind == "descendant" && picked.Kind == "child") ||
                relation.Depth < picked.Depth ||
                existing.Text == null && existing.ResourceId == null && existing.ContentDescription == null ||
                existing.Text != null && existing.Text != fields.Text ||
                existing.ResourceId != null && existing.ResourceId != fields.ResourceId ||
                existing.ContentDescription != null && existing.ContentDescription != fields.ContentDescription ||
                existing.ClassName != null && existing.ClassName != fields.ClassName)
                continue;
            if (match >= 0)
                return false;
            match = index;
        }
        if (match < 0)
            return false;
        // 补全已采集的同一锚点，保留原规则的关系、查找层数和手工条件。
        var current = WorkflowRelationRows[match].Value;
        var updated = current with { Selector = fields with { InputLabel = current.Selector.InputLabel } };
        if (current != updated)
        {
            WorkflowRelationRows[match] = new WorkflowRelationEditor(updated, UpdateWorkflowRelations);
            PersistWorkflowRelationDraft();
        }
        return true;
    }

    public void RemoveWorkflowRelation(WorkflowRelationEditor editor)
    {
        if (WorkflowRelationRows.Remove(editor))
            PersistWorkflowRelationDraft();
    }

    public void MoveWorkflowRelation(WorkflowRelationEditor editor, int offset)
    {
        int index = WorkflowRelationRows.IndexOf(editor);
        int target = index + offset;
        if (index >= 0 && target >= 0 && target < WorkflowRelationRows.Count)
        {
            WorkflowRelationRows.Move(index, target);
            PersistWorkflowRelationDraft();
        }
    }

    private void UpdateWorkflowRelations(WorkflowRelationEditor editor)
    {
        if (WorkflowRelationRows.Contains(editor))
            PersistWorkflowRelationDraft();
    }

    private void PersistWorkflowRelationDraft()
    {
        var relations = WorkflowRelationRows.Select(row => row.Value).ToArray();
        ApplyStepForm(StepForm with { Relations = relations.Length == 0 ? null : relations }, locatorChanged: true);
        Notify(nameof(StepRelations), nameof(CanAddWorkflowRelation), nameof(CanAddPickedWorkflowRelation));
    }

    private void LoadWorkflowRelationEditors()
    {
        WorkflowRelationRows.Clear();
        foreach (var relation in StepForm.Relations ?? [])
            WorkflowRelationRows.Add(new WorkflowRelationEditor(relation, UpdateWorkflowRelations));
        Notify(nameof(StepRelations), nameof(CanAddWorkflowRelation), nameof(CanAddPickedWorkflowRelation));
    }

    public void ApplyVerifiedWorkflowLocator()
    {
        if (CanApplyVerifiedWorkflowLocator && ActiveStep is { } row)
        {
            row.AdvancedLocatorApplied = true;
            Notify(nameof(IsAdvancedWorkflowLocatorApplied), nameof(CanApplyVerifiedWorkflowLocator));
            StatusMessage = "已应用本步骤的定位条件。";
        }
    }

    private static bool HasWorkflowSelectorFields(ElementSelector? selector) => selector != null &&
        (!string.IsNullOrWhiteSpace(selector.ResourceId) || !string.IsNullOrWhiteSpace(selector.Text) ||
         !string.IsNullOrWhiteSpace(selector.ClassName) || !string.IsNullOrWhiteSpace(selector.ContentDescription) ||
         !string.IsNullOrWhiteSpace(selector.InputLabel));

    public string StepClickAnchorText
    {
        get => StepForm.ClickAnchorText;
        set => ApplyStepForm(StepForm with { ClickAnchorText = value }, locatorChanged: true);
    }
    public string StepInputLabel
    {
        get => StepForm.InputLabel;
        set => ApplyStepForm(StepForm with { InputLabel = value }, locatorChanged: true);
    }
    public string StepInputText { get => StepForm.InputText; set => ApplyStepForm(StepForm with { InputText = value }); }
    public bool StepDismissKeyboardAfterInput
    {
        get => StepForm.DismissKeyboardAfterInput;
        set => ApplyStepForm(StepForm with { DismissKeyboardAfterInput = value });
    }
    public string StepKeyboardDismissResourceId
    {
        get => StepForm.KeyboardDismissSelector?.ResourceId ?? "";
        set => SetKeyboardDismissSelector((StepForm.KeyboardDismissSelector ?? new()) with { ResourceId = WorkflowOptional(value) });
    }
    public string StepKeyboardDismissText
    {
        get => StepForm.KeyboardDismissSelector?.Text ?? "";
        set => SetKeyboardDismissSelector((StepForm.KeyboardDismissSelector ?? new()) with { Text = WorkflowOptional(value) });
    }
    public string StepKeyboardDismissDescription
    {
        get => StepForm.KeyboardDismissSelector?.ContentDescription ?? "";
        set => SetKeyboardDismissSelector((StepForm.KeyboardDismissSelector ?? new()) with { ContentDescription = WorkflowOptional(value) });
    }

    private void SetKeyboardDismissSelector(ElementSelector selector, [CallerMemberName] string property = "")
    {
        ApplyStepForm(StepForm with { KeyboardDismissSelector = HasWorkflowSelectorFields(selector) ? selector : null }, property: property);
    }

    public string StepX { get => StepForm.X; set => ApplyStepForm(StepForm with { X = value }); }
    public string StepY { get => StepForm.Y; set => ApplyStepForm(StepForm with { Y = value }); }
    public string StepToX { get => StepForm.ToX; set => ApplyStepForm(StepForm with { ToX = value }); }
    public string StepToY { get => StepForm.ToY; set => ApplyStepForm(StepForm with { ToY = value }); }
    public string StepDuration { get => StepForm.Duration; set => ApplyStepForm(StepForm with { Duration = value }); }
    public string StepTimeout { get => StepForm.Timeout; set => ApplyStepForm(StepForm with { Timeout = value }); }
    public bool StepWaitForTargetReady
    {
        get => StepForm.WaitForTargetReady;
        set => ApplyStepForm(StepForm with { WaitForTargetReady = value });
    }
    public string StepSwipeMode
    {
        get => StepForm.SwipeMode;
        set
        {
            if (ApplyStepForm(StepForm with { SwipeMode = value }))
            {
                ResetWorkflowCapture();
                NotifyStepFields();
            }
        }
    }
    public string StepSwipeDirection { get => StepForm.SwipeDirection; set => ApplyStepForm(StepForm with { SwipeDirection = value }); }
    public string StepSwipeDistance { get => StepForm.SwipeDistance; set => ApplyStepForm(StepForm with { SwipeDistance = value }); }
    public bool WorkflowUsesScrollableContainer => IsSwipeStep && StepSwipeMode == "container";
    public bool WorkflowUsesTrajectory => IsSwipeStep && StepSwipeMode == "trajectory";
    public string WorkflowTrajectorySummary => StepForm.TrajectoryStart is { } start && StepForm.TrajectoryEnd is { } end
        ? $"({start.X:P0}, {start.Y:P0}) → ({end.X:P0}, {end.Y:P0})" : "在设备画面上拖动以采集轨迹";
    public bool IsElementStep => StepAction is "waitElement" or "assertElement" or "clickElement" or "setText" ||
        WorkflowUsesScrollableContainer;
    public bool IsWorkflowClickStep => HasWorkflowStep && StepAction == "clickElement";
    public bool IsInputStep => StepAction == "setText";
    public bool CanWaitForWorkflowTarget => IsWorkflowClickStep || IsInputStep || WorkflowUsesScrollableContainer;
    public bool IsCoordinateStep => StepAction == "tap" || IsSwipeStep && StepSwipeMode == "absolute";
    public bool IsSwipeStep => StepAction == "swipe";
    public bool HasStepValue => IsElementStep || StepAction is "openApp" or "adb" or "wait";
    public string StepValueLabel => StepAction switch
    {
        "openApp" => "应用包名",
        "adb" => "命令参数",
        "wait" => "等待时长（秒）",
        _ when IsElementStep => "定位文本",
        _ => "参数（可留空）"
    };

    public CommandTemplate? ActiveAdbTemplate
    {
        get => _activeAdbTemplate;
        set
        {
            if (Update(ref _activeAdbTemplate, value))
            {
                AdbCommandText = value?.Command ?? "";
                AdbTemplateShowInDeviceWall = value?.ShowInDeviceWall ?? false;
                Notify(nameof(AdbTemplateTitle), nameof(HasAdbTemplate));
            }
        }
    }
    public string AdbTemplateTitle => ActiveAdbTemplate?.Name ?? "选择或新建命令模板";
    public bool HasAdbTemplate => ActiveAdbTemplate != null;
    public string AdbCommandText
    {
        get => _adbCommandText;
        set => Update(ref _adbCommandText, value, nameof(AdbCommandText), nameof(CanRunAdb));
    }
    public bool AdbTemplateShowInDeviceWall
    {
        get => _adbTemplateShowInDeviceWall;
        set => Update(ref _adbTemplateShowInDeviceWall, value);
    }
    public bool CanRunAdb => HasSelection && !string.IsNullOrWhiteSpace(AdbCommandText) && !_isRunning;
    public string AdbResultsSummary => AdbResults.Count > 0 ? $"{AdbResults.Count} 台已返回" : "";
    public OperationRow? ActiveAdbResult
    {
        get => _activeAdbResult;
        set => Update(ref _activeAdbResult, value, nameof(ActiveAdbResult), nameof(AdbDetailTitle));
    }
    public string AdbDetailTitle => ActiveAdbResult is { } row ? $"输出详情（{row.DeviceName}）" : "输出详情";

    public string RunOverlayTitle { get; private set; } = "批量操作";
    public string RunSelectionSummary => $"已选 {RunTargets.Count} 台";
    public bool IsBatchAction { get; private set; }
    public IReadOnlyList<WallBatchAction> WallBatchActions { get; private set; } = BuiltInWallBatchActions;
    public string SelectedBatchAction
    {
        get => _selectedBatchAction;
        set
        {
            if (CanChangeWallBatchAction)
                Update(ref _selectedBatchAction, value ?? "", nameof(SelectedBatchAction), nameof(WallBatchActionName),
                    nameof(WallBatchCommandPreview), nameof(HasWallBatchCommandPreview), nameof(RunCanStart));
        }
    }
    private WallBatchAction? SelectedWallBatchAction => WallBatchActions.FirstOrDefault(action => action.Value == SelectedBatchAction);
    public string WallBatchActionName => SelectedWallBatchAction?.Label ?? "";
    public string WallBatchCommandPreview => SelectedWallBatchAction?.Command ?? "";
    public bool HasWallBatchCommandPreview => SelectedWallBatchAction?.Command != null;
    public bool HasWallAdbActions => WallBatchActions.Count > BuiltInWallBatchActions.Length;
    public IReadOnlyList<DeviceTile> WallBatchTargetPreview => RunTargets.Take(3).ToArray();
    public string WallBatchMoreTargetsLabel => RunTargets.Count > 3 ? $"另 {RunTargets.Count - 3} 台" : "";
    public string WallBatchSelectionSummary => $"已选 {RunTargets.Count} 台设备";
    public bool CanChangeWallBatchAction => RunActionsEnabled && ShowExecuteButton;
    public string RunFeedback { get; private set; } = "";
    public bool IsRunning => _isRunning;
    public bool RunActionsEnabled => !_isRunning;
    public bool ShowExecuteButton => !_hasRun;
    public bool RunCanStart => RunTargets.Count > 0 && !_isRunning && !_hasRun &&
        (!IsBatchAction || SelectedWallBatchAction != null);
    public bool HasRunResults => RunResults.Count > 0;
    public OperationRow? ActiveRunResult
    {
        get => _activeRunResult;
        set => Update(ref _activeRunResult, value, nameof(ActiveRunResult), nameof(HasActiveRunResult));
    }
    public bool HasActiveRunResult => ActiveRunResult != null;

    public ElementRow? SelectedElement
    {
        get => _selectedElement;
        set
        {
            if (!Update(ref _selectedElement, value, nameof(SelectedElement), nameof(CanCopyElement),
                    nameof(ElementSelectorStatus), nameof(CanSelectElementParent), nameof(CanCycleElementCandidate),
                    nameof(ElementScreenWidth), nameof(ElementScreenHeight)))
            {
                return;
            }
            ElementPropertyGroups.Clear();
            if (IsInspectorFrozen && value?.Node is { } selected)
                SetInspectorFrozenFrame((IsPointElement(selected) ? _elementPointFrame : _elementBrowseFrame) ?? _elementFrozenFrame);
            UpdateElementLocators(value?.Node);
            if (value?.Node is { } node)
            {
                PopulateElementProperties(node);
            }
        }
    }
    public BitmapSource? InspectorPreview => _elementFrozenFrame ?? ActiveDisplayPreview;
    public bool IsInspectorFrozen => _elementFrozenFrame != null;
    public string InspectorFreezeLabel => IsInspectorFrozen ? "恢复实时" : "冻结画面";
    public bool CanFreezeInspector => InspectorPreview != null;
    public IReadOnlyList<Choice<ElementWindow>> ElementWindowChoices => _elementWindowChoices;
    public ElementWindow? SelectedElementWindow
    {
        get => _selectedElementWindow;
        set
        {
            if (value != null && Update(ref _selectedElementWindow, value))
                ResetElementCaptureScope();
        }
    }
    public bool ShowElementLayoutNodes
    {
        get => _showElementLayoutNodes;
        set
        {
            if (Update(ref _showElementLayoutNodes, value))
                ResetElementCaptureScope();
        }
    }
    public bool IsElementCapturing => _elementCancellation != null;
    public bool CanCancelElementCapture => IsElementCapturing && !_elementActionInFlight;
    public bool CanChangeInspectorWindow => CanRefreshElements && !IsElementCapturing;
    public bool CanReadElementBranch => !IsElementCapturing && _elementSnapshot is not null && !_elementBrowseStale &&
        SelectedElement?.Node is { Path: { Count: > 0 }, ChildCount: > 0 } node && !IsPointElement(node);
    public bool CanRefreshInspectorDetails => !IsElementCapturing && !_elementBrowseStale && CanInspectActive &&
        SelectedElement?.Node?.Path != null;
    public bool IsElementBranch => _elementSnapshot?.ScopeRootPath is { Count: > 0 };
    public bool CanExportElementTree => _elementSnapshot is { Nodes.Count: > 0 };
    public bool CanExportElementImage => SelectedElement?.Node is { Password: not true, Sensitive: not true,
        VisibleToUser: true, Bounds: { } bounds } node && bounds.Left < bounds.Right && bounds.Top < bounds.Bottom &&
        !IsPointElement(node) && !_elementBrowseStale && _elementSnapshot is { Truncated: false, ScopeRootPath: null or { Count: 0 } } tree &&
        _selectedElementWindow is { Active: true } && _elementBrowseFrame != null && _elementBrowseSize.Width > 0 && _elementBrowseSize.Height > 0 &&
        !tree.Nodes.Any(other => IsProtectedInspectorNode(other) && (other.Bounds is not { } protectedBounds ||
            bounds.Left < protectedBounds.Right && bounds.Right > protectedBounds.Left &&
            bounds.Top < protectedBounds.Bottom && bounds.Bottom > protectedBounds.Top));
    public IReadOnlyList<Choice<ElementSelector>> ElementLocators => _elementLocators;
    public ElementSelector? SelectedElementLocator
    {
        get => _selectedElementLocator;
        set
        {
            if (Update(ref _selectedElementLocator, value))
                SetElementLocatorFeedback("");
        }
    }
    public string ElementLocatorFeedback => _elementLocatorFeedback;
    public bool CanVerifyElementLocator => !IsElementCapturing && !_elementBrowseStale && _selectedElementLocator != null && CanInspectActive;
    public IReadOnlyList<Choice<string>> ElementTestActions { get; } =
        [new("click", "点击"), new("longClick", "长按"), new("setText", "输入文字"), new("scrollForward", "向前滚动"), new("scrollBackward", "向后滚动")];
    public string ElementTestAction
    {
        get => _elementTestAction;
        set => Update(ref _elementTestAction, value, nameof(ElementTestAction), nameof(ElementTestNeedsText), nameof(CanTestElementAction));
    }
    public bool ElementTestNeedsText => _elementTestAction == "setText";
    public string ElementTestText { get => _elementTestText; set => Update(ref _elementTestText, value); }
    public bool CanTestElementAction => CanVerifyElementLocator && _verifiedElementLocator != null && !HasPendingControl &&
        _selectedElementWindow is null or { Active: true } &&
        SelectedElement?.Node is { Enabled: true } node && NodeSupportsInspectorAction(node, ElementTestAction) &&
        (!ElementTestNeedsText || !IsProtectedInspectorNode(node));
    public bool CanCopyElement => _selectedElementLocator != null;
    public string ElementSelectorStatus
    {
        get
        {
            if (SelectedElement?.Node is not { } node)
                return "";
            if (_selectedElementLocator is not { } selector)
                return "此节点没有可复制的定位条件。";
            if (IsPointElement(node))
            {
                int pointCount = _elementCandidates.Count(candidate => InspectorSelectorMatches(selector, candidate));
                return $"按点候选中匹配 {pointCount} 个节点，无法确认窗口内唯一性。";
            }
            if (_elementSnapshot is not { } tree)
                return "";
            int count = tree.Nodes.Count(candidate => InspectorSelectorMatches(selector, candidate));
            if (_elementBrowseStale)
                return $"上次刷新时已读节点匹配 {count} 个，画面已变化，请刷新确认。";
            return $"{(tree.Truncated || IsElementBranch ? "已采集部分" : "当前快照")}匹配 {count} 个节点 · 可提交手机核验";
        }
    }
    public IReadOnlyList<Choice<string>> ElementFilters { get; } =
        [new("all", "全部节点"), new("visible", "仅可见"), new("actionable", "仅可操作")];
    public string ElementSearchText
    {
        get => _elementSearchText;
        set
        {
            if (Update(ref _elementSearchText, value))
                ProjectElementTree(SelectedElement?.Node);
        }
    }
    public string ElementFilter
    {
        get => _elementFilter;
        set
        {
            if (Update(ref _elementFilter, value))
                ProjectElementTree(SelectedElement?.Node);
        }
    }
    public bool CanSelectElementParent => SelectedElement?.Node is { ParentIndex: >= 0 } node &&
        (IsPointElement(node) ? _elementPointIndex : _elementIndex).ContainsKey(node.ParentIndex);
    public bool CanCycleElementCandidate => _elementCandidates.Count > 1 && SelectedElement?.Node is { } node &&
        _elementCandidates.Any(candidate => ReferenceEquals(node, candidate) || ReferenceEquals(node, FindBrowseElement(candidate)));
    public string ElementCaptureStatus
    {
        get => _elementCaptureStatus;
        private set => Update(ref _elementCaptureStatus, value);
    }
    public string ElementStatus
    {
        get => _elementStatus;
        private set => Update(ref _elementStatus, value);
    }
    public string ElementAgentVersionStatus => _elementAgentVersion?.Message ?? "";
    public bool ShowElementAgentInstall
    {
        get => _showElementAgentInstall;
        private set => Update(ref _showElementAgentInstall, value, nameof(ShowElementAgentInstall), nameof(CanInstallElementAgent));
    }
    public bool CanInstallElementAgent => ShowElementAgentInstall && _elementInstallTarget is null && !IsElementCapturing
        && CanInspectActive && !HasPendingControl;
    public bool CanRefreshElements => CanInspectActive && ActiveTile != _elementInstallTarget && !_elementActionInFlight;
    private bool ElementAgentNeedsUpdate => _elementAgentVersion?.State != ElementAgentVersionState.Newer &&
        (_elementAgentUpdateRequired || _elementAgentVersion?.State == ElementAgentVersionState.UpdateAvailable);
    public string ElementAgentInstallLabel => ActiveTile is not null && ActiveTile == _elementInstallTarget
        ? ElementAgentNeedsUpdate ? "正在更新…" : "正在安装…"
        : ElementAgentNeedsUpdate ? "更新元素服务" : "安装元素服务";

    private (double Width, double Height) SelectedElementSize =>
        SelectedElement?.Node is { } node && IsPointElement(node) ? _elementPointSize : _elementBrowseSize;

    public double ElementScreenWidth => SelectedElementSize.Width;
    public double ElementScreenHeight => SelectedElementSize.Height;
    public bool AutoReconnectDraft { get; set; }

    public async Task InitializeAsync()
    {
        var tiles = _devices.Values.Take(WallCapacity).Where(tile => tile.IsEnabled).ToArray();
        await Task.WhenAll(tiles.Select(tile => ConnectTileAsync(tile, null, false)));
    }

    public void SetDetailPreviewVisible(bool visible)
    {
        if (_detailPreviewVisible == visible)
            return;
        _detailPreviewVisible = visible;
        UpdateDetailPreview();
        Notify(nameof(ActiveDisplayPreview), nameof(ActiveDisplayStatus), nameof(InspectorPreview), nameof(CanFreezeInspector));
    }

    private DeviceTile? DetailPreviewTarget => _workflowDevicePageVisible ? _workflowDevice : _detailPreviewVisible ? ActiveTile : null;

    private DetailPreviewRequest? DetailPreviewFor(DeviceTile? tile) =>
        _detailPreview is { } detail && detail.Tile == tile && detail.WallEpoch == detail.Tile.StreamEpoch &&
        detail.Tile.IsOnline && detail.Tile.Link == detail.Link ? detail : null;

    private void UpdateDetailPreview()
    {
        var tile = DetailPreviewTarget;
        var link = tile?.Link;
        var profile = new RecordingProfile(_settings.HighDefinitionMaxSize, _settings.HighDefinitionMaxFps,
            _settings.HighDefinitionBitRate, _settings.EnableHardwareDecoding);
        bool available = !_closed && tile is { IsOnline: true, Preview: not null, Device: { } device } && link != null &&
            _devices.GetValueOrDefault(device.Id) == tile && !_removing.Contains(device.Id);
        if (available && _detailPreview is { } current && current.Tile == tile && current.Link == link &&
            current.Profile == profile && current.WallEpoch == tile!.StreamEpoch)
        {
            return;
        }
        if (!available && _detailPreview == null)
        {
            return;
        }
        var previous = _detailPreview;
        _detailPreview = null;
        if (previous is { Finished: false })
            previous.Cancellation.Cancel();

        if (available)
        {
            var request = new DetailPreviewRequest(tile!, link!, profile, _lifetime.Token);
            _detailPreview = request;
            _ = RunDetailPreviewAsync(request);
        }
        NotifyDetailPreview();
    }

    private void NotifyDetailPreview()
    {
        Notify(nameof(ActiveDisplayPreview), nameof(ActiveDisplayStatus), nameof(InspectorPreview), nameof(CanFreezeInspector));
        NotifyWorkflowDisplay();
    }

    private async Task RunDetailPreviewAsync(DetailPreviewRequest request)
    {
        try
        {
            await Task.Run(() => _runDetailPreview(request.Link, request.Profile,
                frame => ReceiveDetailFrame(request, frame), request.Cancellation.Token));
        }
        catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"高清投屏回退至普通预览：{CleanError(error)}");
        }
        finally
        {
            request.Finished = true;
            request.Cancellation.Dispose();
            if (!_closed && _detailPreview == request)
            {
                request.Preview = null;
                NotifyDetailPreview();
            }
        }
    }

    private void ReceiveDetailFrame(DetailPreviewRequest request, DeviceFrame frame)
    {
        if (_closed)
            return;
        Interlocked.Exchange(ref request.IncomingFrame, frame);
        if (Interlocked.Exchange(ref request.ApplyScheduled, 1) != 0)
            return;
        // 高清只排队绘制最新帧，设备墙继续使用原来的刷新频率。
        _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            Interlocked.Exchange(ref request.ApplyScheduled, 0);
            if (!_closed && _detailPreview == request)
                ApplyDetailPreview();
        }));
    }

    private void ApplyDetailPreview()
    {
        if (_detailPreview is not { Finished: false, WaitingForWall: false } detail ||
            detail.Tile != DetailPreviewTarget || detail.WallEpoch != detail.Tile.StreamEpoch || detail.Tile.Link != detail.Link ||
            detail.Tile.Preview is not { } wall || Interlocked.Exchange(ref detail.IncomingFrame, null) is not { } frame)
        {
            return;
        }
        if (detail.Preview != null && detail.PreviewEpoch != frame.StreamEpoch)
        {
            // 两路旋转通知可能先后到达，先回普通画面，由普通流的新会话重新请求高清。
            detail.WaitingForWall = true;
            detail.Preview = null;
            detail.Cancellation.Cancel();
            if (detail.Tile == ActiveTile && (_elementSnapshot != null || _elementPointSnapshot != null))
            {
                ClearElementSnapshot();
                ElementStatus = "手机画面方向正在切换，请稍后重新点选。";
            }
            NotifyDetailPreview();
            return;
        }
        if ((wall.PixelWidth > wall.PixelHeight) != (frame.Width > frame.Height))
        {
            return;
        }
        var previous = detail.Preview;
        if (DeviceTile.TryWriteFrame(frame, ref detail.Preview))
        {
            detail.PreviewEpoch = frame.StreamEpoch;
            detail.DisplayedFrames++;
            if (previous != detail.Preview)
                NotifyDetailPreview();
        }
    }

    private sealed class DetailPreviewRequest(DeviceTile tile, DeviceLink link, RecordingProfile profile, CancellationToken lifetime)
    {
        public readonly DeviceTile Tile = tile;
        public readonly DeviceLink Link = link;
        public readonly RecordingProfile Profile = profile;
        public readonly long WallEpoch = tile.StreamEpoch;
        public readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public DeviceFrame? IncomingFrame;
        public int ApplyScheduled;
        public WriteableBitmap? Preview;
        public long PreviewEpoch;
        public long DisplayedFrames;
        public bool WaitingForWall;
        public bool Finished;
    }

    public void SetFilter(string filter)
    {
        if (_deviceFilter == filter)
        {
            return;
        }
        _deviceFilter = filter;
        RefreshWall();
    }

    public bool MoveTile(DeviceTile source, DeviceTile target, bool insertAfter)
    {
        if (_closed || source == target || !Tiles.Contains(target))
            return false;

        var visible = Tiles.Where(tile => tile.HasDevice).ToList();
        int from = visible.IndexOf(source);
        if (from < 0)
            return false;

        int to = visible.Count - 1;
        if (target != _emptyTile)
        {
            int targetIndex = visible.IndexOf(target);
            if (targetIndex < 0)
                return false;
            to = targetIndex + (insertAfter ? 1 : 0) - (targetIndex > from ? 1 : 0);
        }
        if (to == from)
            return false;

        visible.RemoveAt(from);
        visible.Insert(to, source);
        var visibleTiles = visible.ToHashSet();
        int next = 0;
        // 筛选时只替换可见设备占据的位置，隐藏设备仍保留原位。
        var order = GetOrderedWallTiles()
            .Select(tile => (visibleTiles.Contains(tile) ? visible[next++] : tile).Device!.Id)
            .ToArray();
        _services.Database.SaveDeviceWallOrder(order);
        _deviceWallOrder = order;
        Tiles.Move(from, to);
        return true;
    }

    public async Task SelectTileAsync(DeviceTile tile, bool multiSelect)
    {
        if (tile.Device is not { } device)
        {
            return;
        }
        if (!tile.IsEnabled)
        {
            if (!multiSelect)
                FocusTile(tile);
            return;
        }
        if (!multiSelect)
        {
            _selectedIds.Clear();
        }
        if (multiSelect && _selectedIds.Contains(device.Id))
        {
            _selectedIds.Remove(device.Id);
        }
        else if (!_selectedIds.Contains(device.Id))
        {
            _selectedIds.Add(device.Id);
        }
        RefreshSelection();
        FocusTile(tile);
        if (!tile.IsOnline && !tile.IsConnecting)
        {
            await ConnectTileAsync(tile, null, false, onlyIfFocusedAndOffline: true);
        }
    }

    internal string[] GetDeviceWallSelection() => _selectedIds.ToArray();

    internal void SetDeviceWallSelection(IEnumerable<string> ids)
    {
        if (_closed)
            return;
        var selection = ids.Where(id => _devices.GetValueOrDefault(id) is { IsEnabled: true } && !_removing.Contains(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (_selectedIds.SequenceEqual(selection, StringComparer.Ordinal))
            return;

        // 框选仅更新批量操作的设备集合，保持当前详情和投屏会话。
        _selectedIds.Clear();
        _selectedIds.AddRange(selection);
        RefreshSelection();
    }

    private void FocusTile(DeviceTile tile)
    {
        if (ActiveTile == tile)
        {
            return;
        }
        StopControl();
        ActiveTile = tile;
    }

    public async Task ReconnectActiveAsync()
    {
        if (ActiveTile is { IsEnabled: true } tile)
        {
            StopControl();
            await ConnectTileAsync(tile, null, true);
        }
    }

    public async Task SetDeviceEnabledAsync(DeviceTile tile, bool enabled)
    {
        if (_closed || tile.Device is not { } device || device.IsEnabled == enabled ||
            !_devices.TryGetValue(device.Id, out var current) || current != tile)
        {
            return;
        }

        // 管理启停可保留待核实记录，但仍须与正在执行的手机操作互斥。
        using var lease = _services.Operations.TryAcquire(device.Id, allowPending: true);
        if (lease == null || _connectionBusy && ConnectionDevice?.Id == device.Id)
        {
            StatusMessage = $"「{device.Name}」有操作进行中，结束后可{(enabled ? "启用" : "停用")}。";
            return;
        }

        var updated = device with { IsEnabled = enabled };
        _services.Devices.Save(updated);
        tile.UpdateDevice(updated);
        if (enabled)
        {
            DeviceStatusChanged(tile);
            await ConnectTileAsync(tile, null, false);
            if (!_closed)
                StatusMessage = string.IsNullOrWhiteSpace(tile.ConnectionMessage) || tile.IsConnecting
                    ? $"已启用「{tile.Name}」。"
                    : $"已启用「{tile.Name}」。{tile.ConnectionMessage}";
            return;
        }

        tile.ConnectionCancellation?.Cancel();
        tile.SetStatus(new(MirroringState.Disconnected));
        tile.SetLink(null);
        if (_selectedIds.Remove(device.Id))
            RefreshSelection();
        if (RunTargets.Remove(tile))
        {
            Notify(nameof(RunSelectionSummary), nameof(WallBatchTargetPreview), nameof(WallBatchMoreTargetsLabel), nameof(WallBatchSelectionSummary));
            NotifyRun();
        }
        if (ActiveTile == tile)
        {
            _elementCancellation?.Cancel();
            ClearElementSnapshot();
            _elementAgentUpdateRequired = false;
            SetElementAgentVersion(null);
            ElementStatus = "设备已停用。";
        }
        DeviceStatusChanged(tile);

        var gate = ConnectionGate(device.Id);
        await gate.WaitAsync();
        try
        {
            _profiles.Remove(device.Id);
            await _services.Mirroring.StopAsync(device.Id);
            // 在允许重新启用前处理旧会话已提交到界面队列的状态。
            if (!_closed)
                await _dispatcher.InvokeAsync(() => _frames.TryRemove(device.Id, out _));
        }
        finally
        {
            gate.Release();
        }
        if (!_closed)
            StatusMessage = $"已停用「{tile.Name}」。";
    }

    public void BeginConnection(bool edit)
    {
        EndConnectionDiscovery();
        EndAdbImport();
        ConnectionDevice = edit ? ActiveTile?.Device : null;
        ConnectionDraftId = ConnectionDevice?.Id ?? Guid.NewGuid().ToString("N");
        ConnectionName = ConnectionDevice?.Name ?? "";
        ConnectionGroup = ConnectionDevice?.Group ?? "";
        ConnectionType = edit ? ActiveTile?.Link?.Kind ?? ConnectionKind.Wired : ConnectionKind.Wired;
        LoadConnectionEndpoint();
        SetConnectionFeedback("");
        Notify(nameof(ConnectionTitle), nameof(IsEditingConnection), nameof(ConnectionName), nameof(ConnectionGroup),
            nameof(ConnectionType), nameof(IsWifiConnection));
    }

    public void ChangeConnectionType(ConnectionKind kind)
    {
        if (ConnectionType == kind)
        {
            return;
        }
        ConnectionType = kind;
        if (SelectedDiscoveredDevice is not { ConnectionType: null })
        {
            SelectedDiscoveredDevice = null;
            LoadConnectionEndpoint();
        }
        SetConnectionFeedback("");
        Notify(nameof(ConnectionType), nameof(IsWifiConnection));
    }

    private void LoadConnectionEndpoint()
    {
        string? endpoint = ConnectionType == ConnectionKind.Wired ? ConnectionDevice?.WiredEndpoint : ConnectionDevice?.WifiEndpoint;
        ConnectionHost = endpoint ?? "";
        ConnectionPort = IsWifiConnection || IsUsbConnection ? "" : "5555";
        if (!IsUsbConnection && endpoint != null && Uri.TryCreate("tcp://" + endpoint, UriKind.Absolute, out var uri) && uri.Port > 0)
        {
            ConnectionHost = uri.Host;
            ConnectionPort = uri.Port.ToString(CultureInfo.InvariantCulture);
        }
        NotifyConnectionEndpoint();
    }

    public void UseNetworkAddress()
    {
        SelectedDiscoveredDevice = null;
        ConnectionHost = "";
        ConnectionPort = "5555";
        SetConnectionFeedback("");
        NotifyConnectionEndpoint();
    }

    private void NotifyConnectionEndpoint() =>
        Notify(nameof(ConnectionHost), nameof(ConnectionAddress), nameof(ConnectionAddressLabel), nameof(ConnectionPort),
            nameof(IsUsbConnection), nameof(CanEditConnectionPort));

    public async Task DiscoverConnectionDevicesAsync()
    {
        if (!CanRefreshDiscovery)
        {
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _discoveryRequest = request;
        DiscoveryStatus = "正在查询 ADB 设备…";
        NotifyDiscovery();
        try
        {
            var devices = await _services.Adb.DiscoverAsync(request.Token);
            if (_discoveryRequest != request || request.IsCancellationRequested)
            {
                return;
            }
            SelectedDiscoveredDevice = null;
            DiscoveredDevices = devices;
            DiscoveryStatus = devices.Count == 0 ? "未发现 ADB 设备，可手动填写网络地址。"
                : $"发现 {devices.Count} 台 ADB 设备，请选择。";
        }
        catch (Exception error)
        {
            if (_discoveryRequest == request && !request.IsCancellationRequested)
            {
                DiscoveryStatus = $"查询失败：{CleanError(error)}";
            }
        }
        finally
        {
            if (_discoveryRequest == request)
            {
                _discoveryRequest = null;
                NotifyDiscovery();
            }
        }
    }

    public void EndConnectionDiscovery()
    {
        var request = _discoveryRequest;
        _discoveryRequest = null;
        request?.Cancel();
        SelectedDiscoveredDevice = null;
        DiscoveredDevices = [];
        DiscoveryStatus = "";
        NotifyDiscovery();
    }

    private void NotifyDiscovery() =>
        Notify(nameof(DiscoveredDevices), nameof(DiscoveryStatus), nameof(CanRefreshDiscovery), nameof(CanSelectDiscoveredDevice));

    public async Task RefreshAdbImportAsync()
    {
        if (AdbImportBusy || _closed)
            return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _adbImportRequest = request;
        AdbImportFeedback = "正在读取 ADB 设备…";
        NotifyAdbImport();
        try
        {
            var discovered = await _services.Adb.DiscoverAsync(request.Token);
            var fingerprints = await ReadAdbImportFingerprintsAsync(discovered, request.Token);
            if (_adbImportRequest != request || request.IsCancellationRequested)
                return;

            var registered = _devices.Values.Select(tile => tile.Device!).ToDictionary(device => device.Id, StringComparer.Ordinal);
            var endpoints = RegisteredAdbEndpoints(registered.Values);
            var groups = discovered.Select(device =>
            {
                var fingerprint = fingerprints.GetValueOrDefault(device.Endpoint);
                var endpointOwner = endpoints.GetValueOrDefault(device.Endpoint);
                bool conflict = fingerprint != null && endpointOwner != null &&
                    !_services.Devices.MatchFingerprint(endpointOwner.Id, fingerprint, remember: false);
                string? fingerprintOwner = fingerprint == null || endpointOwner != null
                    ? null : _services.Devices.FindDeviceIdByFingerprint(fingerprint);
                var owner = conflict ? null : endpointOwner ?? (fingerprintOwner == null ? null : registered.GetValueOrDefault(fingerprintOwner));
                string key = conflict ? "conflict:" + device.Endpoint
                    : owner != null ? "device:" + owner.Id
                    : fingerprint != null ? "identity:" + fingerprint : "endpoint:" + device.Endpoint;
                return (Key: key, Transport: device, Fingerprint: fingerprint, Registered: owner, Conflict: conflict);
            }).ToArray();
            // 旧记录没有保存指纹时，也能按本次核实的身份合并同一台设备的连接。
            var ownersByFingerprint = groups.Where(item => item.Registered != null && item.Fingerprint != null)
                .ToLookup(item => item.Fingerprint!, item => item.Registered!, StringComparer.Ordinal);
            groups = groups.Select(item =>
            {
                if (item.Conflict || item.Fingerprint == null)
                    return item;
                var owners = ownersByFingerprint[item.Fingerprint].DistinctBy(device => device.Id).Take(2).ToArray();
                return owners.Length switch
                {
                    1 when item.Registered == null => ("device:" + owners[0].Id, item.Transport, item.Fingerprint, owners[0], false),
                    2 => ("conflict:" + item.Transport.Endpoint, item.Transport, item.Fingerprint, null, true),
                    _ => item
                };
            }).ToArray();
            // 旧记录尚无指纹时，两个已登记端点也可能对应不同的手机。
            var conflicts = groups.Where(item => item.Registered != null && item.Fingerprint != null)
                .GroupBy(item => item.Registered!.Id, StringComparer.Ordinal)
                .Where(group => group.Select(item => item.Fingerprint).Distinct(StringComparer.Ordinal).Skip(1).Any())
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var grouped = groups.Select(item => item.Registered != null && conflicts.Contains(item.Registered.Id)
                ? (Key: "conflict:" + item.Transport.Endpoint, item.Transport, item.Fingerprint, Registered: (DeviceEntry?)null, Conflict: true)
                : item).ToLookup(item => item.Key, StringComparer.OrdinalIgnoreCase);

            var next = new List<AdbImportRow>();
            var reusable = new List<AdbImportRow>(_adbImportRows);
            foreach (var group in grouped)
            {
                var transports = group.Select(item => item.Transport).ToArray();
                var identity = group.FirstOrDefault(item => item.Fingerprint != null).Fingerprint;
                var owner = group.First().Registered;
                bool conflict = group.First().Conflict;
                var matchingTransports = reusable.Where(item => !grouped.Contains(item.Key) &&
                    item.CanReuse(owner?.Id, identity, transports, conflict)).ToArray();
                var row = reusable.FirstOrDefault(item => string.Equals(item.Key, group.Key, StringComparison.OrdinalIgnoreCase) &&
                    (item.Fingerprint == null || identity == null || item.Fingerprint == identity)) ??
                    matchingTransports.FirstOrDefault();
                if (row == null)
                {
                    row = new AdbImportRow(group.Key, transports, identity, owner, conflict);
                    row.PropertyChanged += AdbImportRowChanged;
                }
                else
                {
                    row.UpdateDiscovery(group.Key, transports, identity, owner?.Id, conflict);
                    reusable.Remove(row);
                }
                foreach (var merged in matchingTransports)
                {
                    if (merged == row)
                        continue;
                    row.MergeDraft(merged);
                    merged.PropertyChanged -= AdbImportRowChanged;
                    reusable.Remove(merged);
                }
                next.Add(row);
            }
            foreach (var disconnected in reusable)
            {
                if (!disconnected.WasConnected)
                {
                    disconnected.PropertyChanged -= AdbImportRowChanged;
                    continue;
                }
                disconnected.MarkDisconnected();
                next.Add(disconnected);
            }
            _adbImportRows.Clear();
            _adbImportRows.AddRange(next);
            AdbImportFeedback = AdbImportConnectedCount == 0 ? "没有发现已连接且已授权的 ADB 设备。" : "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (_adbImportRequest == request)
                AdbImportFeedback = $"读取 ADB 设备失败：{CleanError(error)}";
        }
        finally
        {
            if (_adbImportRequest == request)
            {
                _adbImportRequest = null;
                NotifyAdbImport();
            }
        }
    }

    public async Task<bool> SaveAdbImportAsync()
    {
        if (_closed || !CanApplyAdbImport)
            return false;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _adbImportRequest = request;
        var rows = _adbImportRows.Where(row => row.IsSelected).ToArray();
        AdbImportFeedback = "正在核对设备并保存资料…";
        NotifyAdbImport();
        try
        {
            var fingerprints = await ReadAdbImportFingerprintsAsync(rows.Where(row => row.CanSelect)
                .SelectMany(row => row.Transports).DistinctBy(device => device.Endpoint, StringComparer.OrdinalIgnoreCase), request.Token);
            var endpoints = RegisteredAdbEndpoints(_devices.Values.Select(tile => tile.Device!));
            var added = new List<(AdbImportRow Row, DeviceTile Tile)>();
            int saved = 0;
            int failed = 0;
            foreach (var row in rows)
            {
                request.Token.ThrowIfCancellationRequested();
                try
                {
                    if (!row.CanSelect)
                        throw new InvalidOperationException("设备未就绪，请检查 ADB 连接后刷新。");
                    var verified = row.Transports.Where(device => fingerprints.GetValueOrDefault(device.Endpoint) != null).ToArray();
                    if (verified.Length == 0)
                        throw new InvalidOperationException("无法确认设备身份，请检查 ADB 连接后刷新。");
                    if (row.Name.Trim().Length is 0 or > 70)
                        throw new InvalidOperationException("设备名称须为 1 至 70 个字符。");
                    var fingerprint = fingerprints[verified[0].Endpoint]!;
                    if (row.Fingerprint != null && fingerprint != row.Fingerprint ||
                        verified.Any(device => fingerprints[device.Endpoint] != fingerprint))
                        throw new InvalidOperationException("设备身份已变化，请刷新列表后重试。");
                    var identityOwner = _services.Devices.FindDeviceIdByFingerprint(fingerprint);
                    if (verified.Any(device => endpoints.TryGetValue(device.Endpoint, out var owner) && owner.Id != row.RegisteredId))
                        throw new InvalidOperationException("此地址已登记给其他设备，请刷新列表。");

                    if (row.RegisteredId is { } id)
                    {
                        if (!_devices.TryGetValue(id, out var current) ||
                            (identityOwner != id && !verified.Any(device => endpoints.GetValueOrDefault(device.Endpoint)?.Id == id)) ||
                            !_services.Devices.MatchFingerprint(id, fingerprint, remember: false))
                            throw new InvalidOperationException("设备登记或身份已变化，请刷新列表。");
                        SaveDeviceMetadata(current, row.Name, row.Group, row.Note);
                    }
                    else
                    {
                        if (identityOwner != null)
                            throw new InvalidOperationException("该设备已登记，请刷新列表后修改资料。");
                        if (_devices.Count >= WallCapacity)
                            throw new InvalidOperationException($"设备墙最多登记 {WallCapacity} 台设备。");

                        var wired = verified.FirstOrDefault(device => device.IsUsb) ??
                            verified.FirstOrDefault(device => device.ConnectionType != ConnectionKind.Wifi);
                        var wifi = verified.FirstOrDefault(device => device.ConnectionType == ConnectionKind.Wifi);
                        var entry = new DeviceEntry(Guid.NewGuid().ToString("N"), row.Name.Trim(), row.Group.Trim(), wired?.Endpoint, wifi?.Endpoint)
                        {
                            Note = row.Note.Trim()
                        };
                        _services.Devices.RegisterDiscoveredDevice(entry, fingerprint);
                        var tile = new DeviceTile(entry);
                        _devices.Add(entry.Id, tile);
                        _deviceWallOrder = [.. _deviceWallOrder, entry.Id];
                        if (wired != null)
                            endpoints.Add(wired.Endpoint, entry);
                        if (wifi != null)
                            endpoints.Add(wifi.Endpoint, entry);
                        row.MarkRegistered(entry.Id, fingerprint);
                        added.Add((row, tile));
                    }

                    row.IsSelected = false;
                    row.SetOperationStatus(null);
                    saved++;
                }
                catch (Exception error)
                {
                    row.SetOperationStatus(CleanError(error));
                    failed++;
                }
            }

            if (added.Count != 0)
            {
                RefreshWall();
                await Task.WhenAll(added.Select(item => ConnectTileAsync(item.Tile, null, false)));
            }
            if (_adbImportRequest != request || request.IsCancellationRequested)
                return false;

            int projectionFailures = 0;
            foreach (var (row, tile) in added)
            {
                if (!tile.HasConnectionError)
                    continue;
                row.SetOperationStatus($"已登记，投屏未建立：{tile.ConnectionMessage}");
                projectionFailures++;
            }
            string summary = failed == 0 ? $"已保存 {saved} 台设备。" : $"已保存 {saved} 台，{failed} 台保存失败。";
            if (projectionFailures != 0)
                summary += $" {projectionFailures} 台新设备尚未建立投屏。";
            StatusMessage = AdbImportFeedback = summary;
            return failed == 0 && projectionFailures == 0;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error)
        {
            if (_adbImportRequest == request)
                AdbImportFeedback = $"保存失败：{CleanError(error)}";
            return false;
        }
        finally
        {
            if (_adbImportRequest == request)
            {
                _adbImportRequest = null;
                NotifyAdbImport();
            }
        }
    }

    private async Task<Dictionary<string, string>> ReadAdbImportFingerprintsAsync(IEnumerable<DiscoveredAdbDevice> devices,
        CancellationToken cancellationToken)
    {
        var identities = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(devices.Where(device => device.IsConnected),
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 5 },
            async (device, token) =>
            {
                if (await _services.Adb.ReadDiscoveredFingerprintAsync(device, token) is { } fingerprint)
                    identities[device.Endpoint] = fingerprint;
            });
        return new Dictionary<string, string>(identities, StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, DeviceEntry> RegisteredAdbEndpoints(IEnumerable<DeviceEntry> devices)
    {
        var endpoints = new Dictionary<string, DeviceEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (device.WiredEndpoint != null)
                endpoints.TryAdd(device.WiredEndpoint, device);
            if (device.WifiEndpoint != null)
                endpoints.TryAdd(device.WifiEndpoint, device);
        }
        return endpoints;
    }

    public void EndAdbImport(bool clear = true)
    {
        var request = _adbImportRequest;
        _adbImportRequest = null;
        request?.Cancel();
        if (clear)
        {
            foreach (var row in _adbImportRows)
                row.PropertyChanged -= AdbImportRowChanged;
            _adbImportRows.Clear();
            AdbImportSearch = "";
            ShowAbnormalAdbDevices = false;
        }
        AdbImportFeedback = "";
        NotifyAdbImport();
    }

    private void AdbImportRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AdbImportRow.IsSelected))
            Notify(nameof(SelectedAdbImportRows), nameof(AdbImportSelectedCount), nameof(CanApplyAdbImport), nameof(AdbImportApplyLabel));
    }

    private void NotifyAdbImport() => Notify(nameof(AdbImportRows), nameof(AdbImportConnectedCount), nameof(AdbImportSelectedCount),
        nameof(SelectedAdbImportRows), nameof(AdbImportGroups), nameof(CanApplyAdbImport), nameof(AdbImportApplyLabel),
        nameof(AdbImportBusy), nameof(AdbImportFeedback));

    public async Task<bool> SubmitConnectionAsync(bool save)
    {
        if (_connectionBusy)
        {
            return false;
        }
        string name = ConnectionName.Trim();
        string host = ConnectionHost.Trim();
        string port = ConnectionPort.Trim();
        if (name.Length is 0 or > 70 || host.Length is 0 or > 250 || host.Any(char.IsWhiteSpace))
        {
            SetConnectionFeedback("请填写设备名称和有效的地址或 USB 序列号。", false);
            return false;
        }
        string endpoint;
        if (IsUsbConnection)
        {
            if (host.Length <= UsbPrefix.Length)
            {
                SetConnectionFeedback("请输入 USB 设备序列号。", false);
                return false;
            }
            endpoint = UsbPrefix + host[UsbPrefix.Length..];
        }
        else if (!int.TryParse(port, out int number) || number is < 1 or > 65535 ||
                 Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown)
        {
            SetConnectionFeedback("请输入有效的设备地址和 1 至 65535 之间的端口。", false);
            return false;
        }
        else
        {
            endpoint = (host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host) + ":" + number;
        }
        var previous = ConnectionDevice;
        if (previous != null)
        {
            if (!_devices.TryGetValue(previous.Id, out var editingTile) || !editingTile.IsEnabled)
            {
                SetConnectionFeedback("请先启用设备，再编辑连接。", false);
                return false;
            }
            previous = editingTile.Device;
        }
        var candidate = new DeviceEntry(ConnectionDraftId, name, ConnectionGroup.Trim(),
            ConnectionType == ConnectionKind.Wired ? endpoint : previous?.WiredEndpoint,
            ConnectionType == ConnectionKind.Wifi ? endpoint : previous?.WifiEndpoint)
        {
            Note = previous?.Note ?? "",
            IsEnabled = previous?.IsEnabled ?? true
        };
        var probe = ConnectionType == ConnectionKind.Wired
            ? candidate with { WifiEndpoint = null }
            : candidate with { WiredEndpoint = null };
        if (previous == null && _devices.Count >= WallCapacity)
        {
            SetConnectionFeedback($"设备墙最多登记 {WallCapacity} 台设备，请先移除一台设备。", false);
            return false;
        }
        if (_devices.Values.Any(tile => tile.Device is { } device && device.Id != candidate.Id &&
            (device.WiredEndpoint == endpoint || device.WifiEndpoint == endpoint)))
        {
            SetConnectionFeedback("此连接地址已登记，请编辑对应设备。", false);
            return false;
        }

        _connectionBusy = true;
        Notify(nameof(ConnectionActionsEnabled), nameof(CanRefreshDiscovery), nameof(CanSelectDiscoveredDevice));
        SetConnectionFeedback(save ? "正在连接设备…" : "正在检测连接…");
        try
        {
            var link = await _services.Adb.ConnectAsync(probe, ConnectionType, _lifetime.Token, rememberIdentity: false);
            if (!save)
            {
                SetConnectionFeedback("连接检测通过", true);
                return false;
            }
            using var lease = previous == null ? null : _services.Operations.TryAcquire(candidate.Id);
            if (previous != null && lease == null)
            {
                SetConnectionFeedback("设备有动作正在执行或待核实，暂时无法编辑连接。", false);
                return false;
            }
            _services.Devices.Save(candidate);
            try
            {
                link = await _services.Adb.ConnectAsync(probe, ConnectionType, _lifetime.Token);
            }
            catch
            {
                if (previous == null)
                {
                    _services.Devices.Remove(candidate.Id);
                }
                else
                {
                    _services.Devices.Save(previous);
                }
                throw;
            }
            if (!_devices.TryGetValue(candidate.Id, out var tile))
            {
                tile = new DeviceTile(candidate);
                _devices.Add(candidate.Id, tile);
                _deviceWallOrder = [.. _deviceWallOrder, candidate.Id];
            }
            else
            {
                await _services.Mirroring.StopAsync(candidate.Id);
                _profiles.Remove(candidate.Id);
                tile.UpdateDevice(candidate);
            }
            tile.SetLink(link);
            RefreshWall();
            _selectedIds.Clear();
            _selectedIds.Add(candidate.Id);
            RefreshSelection();
            FocusTile(tile);
            await ConnectTileAsync(tile, link.Kind, false, verifiedLink: link);
            StatusMessage = $"已登记 {name}";
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error)
        {
            SetConnectionFeedback(CleanError(error), false);
            return false;
        }
        finally
        {
            _connectionBusy = false;
            Notify(nameof(ConnectionActionsEnabled), nameof(CanRefreshDiscovery), nameof(CanSelectDiscoveredDevice));
        }
    }

    public async Task RemoveActiveAsync()
    {
        if (ActiveTile?.Device is not { } device)
        {
            return;
        }
        if (HasPendingControl)
        {
            StatusMessage = "设备存在待核实操作，请先核实原结果。";
            return;
        }
        if (IsControlling)
        {
            StatusMessage = "请先结束控制会话。";
            return;
        }
        using var removal = _services.Operations.TryAcquire(device.Id);
        if (removal == null)
        {
            StatusMessage = "设备有动作正在执行，请稍后移除。";
            return;
        }
        _removing.Add(device.Id);
        try
        {
            await _services.Mirroring.StopAsync(device.Id);
            _services.Devices.Remove(device.Id);
            _devices.Remove(device.Id);
            _deviceWallOrder = _deviceWallOrder.Where(id => id != device.Id).ToArray();
            _profiles.Remove(device.Id);
            _selectedIds.Remove(device.Id);
            _frames.TryRemove(device.Id, out _);
            ActiveTile = null;
            RefreshWall();
            RefreshSelection();
            StatusMessage = $"已移除 {device.Name}";
        }
        finally
        {
            _removing.Remove(device.Id);
        }
    }

    private void SetConnectionFeedback(string message, bool? successful = null)
    {
        ConnectionFeedback = message;
        ConnectionFeedbackBrush = successful == true ? Brushes.LightGreen : successful == false ? Brushes.LightCoral : Brushes.LightSlateGray;
        Notify(nameof(ConnectionFeedback), nameof(ConnectionFeedbackBrush));
    }

    public void BeginDeviceChoices(bool includeDisabled = false)
    {
        EndAdbDeviceChoices();
        DeviceChoices.Clear();
        _editingAdbSelection = includeDisabled;
        foreach (var tile in _devices.Values.Where(tile => includeDisabled || tile.IsEnabled))
        {
            var choice = new DeviceChoice(tile, tile.IsSelected);
            if (includeDisabled)
            {
                tile.PropertyChanged += AdbChoiceTileChanged;
                choice.PropertyChanged += AdbChoiceChanged;
            }
            DeviceChoices.Add(choice);
        }
        if (includeDisabled)
        {
            _adbSelectionSearch = "";
            _adbSelectionStatus = "all";
            Notify(nameof(AdbSelectionSearch), nameof(AdbSelectionStatus));
            RefreshAdbSelectionRows();
        }
        SelectionFeedback = DeviceChoices.Count > 0 ? "" : "请先在设备墙连接设备。";
        Notify(nameof(SelectionFeedback));
    }

    public bool SaveDeviceChoices(bool allowEmpty = false)
    {
        var chosen = DeviceChoices.Where(choice => choice.IsChecked &&
            _devices.ContainsKey(choice.Tile.Device!.Id)).ToArray();
        if (chosen.Length == 0 && !allowEmpty)
        {
            SelectionFeedback = "请至少选择一台设备。";
            Notify(nameof(SelectionFeedback));
            return false;
        }
        _selectedIds.Clear();
        _selectedIds.AddRange(chosen.Select(choice => choice.Tile.Device!.Id));
        RefreshSelection();
        return true;
    }

    public void SelectAllAdbChoices() => SetAdbChoicesChecked(AdbSelectionRows, true);

    public void ToggleAllAdbChoices() => SetAdbChoicesChecked(AdbSelectionRows, AdbSelectionAllChecked != true);

    public void ClearAdbDeviceChoices() => SetAdbChoicesChecked(DeviceChoices, false);

    public void EndAdbDeviceChoices()
    {
        if (!_editingAdbSelection)
            return;
        _editingAdbSelection = false;
        foreach (var choice in DeviceChoices)
        {
            choice.Tile.PropertyChanged -= AdbChoiceTileChanged;
            choice.PropertyChanged -= AdbChoiceChanged;
        }
        DeviceChoices.Clear();
        RefreshAdbSelectionRows();
    }

    private void RefreshAdbSelectionRows()
    {
        string search = AdbSelectionSearch.Trim();
        var rows = DeviceChoices.Where(choice =>
            (AdbSelectionStatus switch
            {
                "online" => choice.IsOnline,
                "offline" => choice.CanSelect && !choice.IsOnline,
                "disabled" => !choice.CanSelect,
                _ => true
            }) &&
            (search.Length == 0 || choice.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             choice.GroupLabel.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!AdbSelectionRows.SequenceEqual(rows))
        {
            AdbSelectionRows = rows;
            Notify(nameof(AdbSelectionRows));
        }
        Notify(nameof(AdbSelectionDeviceCount), nameof(AdbSelectionSelectAllLabel),
            nameof(AdbSelectionHasSelectableResults), nameof(AdbSelectionEmptyMessage));
        NotifyAdbChoiceSelection();
    }

    private void SetAdbChoicesChecked(IEnumerable<DeviceChoice> choices, bool isChecked)
    {
        if (!_editingAdbSelection)
            return;
        _updatingAdbChoices = true;
        try
        {
            foreach (var choice in choices)
                choice.IsChecked = isChecked;
        }
        finally
        {
            _updatingAdbChoices = false;
            NotifyAdbChoiceSelection();
        }
    }

    private void AdbChoiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_updatingAdbChoices && args.PropertyName == nameof(DeviceChoice.IsChecked))
            NotifyAdbChoiceSelection();
    }

    private void AdbChoiceTileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(DeviceTile.StateLabel) or nameof(DeviceTile.LinkLabel) or nameof(DeviceTile.Device)))
            return;
        DeviceChoices.FirstOrDefault(choice => choice.Tile == sender)?.RefreshTile();
        RefreshAdbSelectionRows();
    }

    private void NotifyAdbChoiceSelection() => Notify(nameof(AdbSelectionAllChecked), nameof(AdbSelectionCanSelectAll),
        nameof(AdbSelectionHasSelected), nameof(AdbSelectionSummary), nameof(AdbSelectionOfflineSummary));

    public void StartControl()
    {
        if (ActiveTile?.Device is not { } device || !CanControlActive || _controlLease != null)
        {
            return;
        }
        _controlLease = _services.Operations.TryAcquire(device.Id);
        if (_controlLease == null)
        {
            StatusMessage = HasPendingControl ? "请先核实上一次操作的结果。" : "设备有动作正在执行，请稍后再试。";
            return;
        }
        _controlDeviceId = device.Id;
        _releaseControl = false;
        StatusMessage = "";
        NotifyActiveDevice();
    }

    public void StopControl()
    {
        _releaseControl = true;
        ReleaseControlIfIdle();
        NotifyActiveDevice();
    }

    private void ReleaseControlIfIdle()
    {
        if (_releaseControl && _controlWork == 0)
        {
            _controlLease?.Dispose();
            _controlLease = null;
            _controlDeviceId = null;
        }
    }

    public async Task SendTouchAsync(MouseAction action, int x, int y, int width, int height, long? expectedStreamEpoch = null) =>
        await RunControlAsync(id => _services.Mirroring.SendTouchAsync(id, action, x, y, width, height, _lifetime.Token, expectedStreamEpoch));

    public async Task SendPinchAsync(MouseAction action, int x, int y, int width, int height, long? expectedStreamEpoch = null) =>
        await RunControlAsync(id => _services.Mirroring.SendPinchAsync(id, action, x, y, width, height, _lifetime.Token, expectedStreamEpoch));

    public async Task SendKeyAsync(int keyCode) =>
        await RunControlAsync(id => _services.Mirroring.SendKeyAsync(id, keyCode, _lifetime.Token));

    public async Task SendTextAsync(string text) =>
        await RunControlAsync(id => _services.Mirroring.SendTextAsync(id, text, _lifetime.Token));

    public async Task RotateActiveAsync() =>
        await RunControlAsync(id => _services.Mirroring.RotateAsync(id, _lifetime.Token));

    public Task SendPowerKeyAsync(bool wake)
    {
        if (!CanUseDevicePower || ActiveTile is not { Link: { } link, Device: { } device } tile)
            return Task.CompletedTask;

        var action = wake ? "唤醒" : "休眠";
        return RunToolbarActionAsync(tile, action, async deviceId =>
        {
            var readyLink = await _services.Adb.ConnectAsync(device, link.Kind, _lifetime.Token, rememberIdentity: false);
            if (_closed || ActiveTile != tile)
                return null;

            if (!_services.Database.BeginOperation(deviceId))
                return "请先核实上一次操作的结果。";

            bool uncertain = false;
            try
            {
                var result = await _services.Adb.RunForDeviceAsync(readyLink,
                    ["shell", "input", "keyevent", wake ? "224" : "223"], _lifetime.Token);
                uncertain = AdbClient.IsUncertainDeviceResult(result);
                if (result.ExitCode == 0)
                    return $"已发送{action}指令，请核对手机。";

                var reason = AdbClient.DescribeError(result, "手机未能执行该指令。");
                return uncertain ? $"{action}结果待核实：{reason}" : $"{action}失败：{reason}";
            }
            catch (DeviceCommandInterruptedException)
            {
                uncertain = true;
                throw;
            }
            finally
            {
                if (!uncertain)
                    _services.Database.CompleteOperation(deviceId);
                else if (_controlDeviceId == deviceId)
                    StopControl();
            }
        });
    }

    public Task ToggleDisplayPowerAsync()
    {
        if (!CanSetDisplayPower || ActiveTile is not { } tile)
            return Task.CompletedTask;

        bool on = tile.DisplayPowerOffRequested;
        var action = on ? "恢复实体屏幕" : "关闭实体屏幕";
        return RunToolbarActionAsync(tile, action, async deviceId =>
        {
            if (on && !tile.IsOnline && !_profiles.ContainsKey(deviceId))
            {
                await ConnectTileAsync(tile, null, true);
                if (ActiveTile != tile)
                    return null;
            }
            await _services.Mirroring.SetDisplayPowerAsync(deviceId, on, _lifetime.Token);
            tile.DisplayPowerOffRequested = !on;
            return $"已发送{action}指令，请核对手机。";
        });
    }

    public Task ToggleNotificationsAsync()
    {
        if (ActiveTile is not { IsOnline: true } tile)
            return Task.CompletedTask;

        bool expand = !tile.NotificationsExpandedRequested;
        var action = expand ? "展开通知栏" : "收起通知栏";
        return RunToolbarActionAsync(tile, action, async deviceId =>
        {
            await _services.Mirroring.SetNotificationPanelAsync(deviceId, expand, _lifetime.Token);
            tile.NotificationsExpandedRequested = expand;
            return $"已发送{action}指令，请核对画面。";
        });
    }

    private async Task RunToolbarActionAsync(DeviceTile tile, string action, Func<string, Task<string?>> send)
    {
        if (_closed || ActiveTile != tile || !tile.IsEnabled || tile.Device is not { } device || tile.ToolbarActionInProgress)
            return;

        var reuseControl = IsControlling;
        using var lease = reuseControl ? null : _services.Operations.TryAcquire(device.Id);
        if (!reuseControl && lease == null)
        {
            StatusMessage = HasPendingControl ? "请先核实上一次操作的结果。" : "设备有动作正在执行，请稍后再试。";
            return;
        }

        if (reuseControl)
            _controlWork++;
        tile.ToolbarActionInProgress = true;
        NotifyActiveDevice();
        try
        {
            var message = await send(device.Id);
            if (!_closed && ActiveTile == tile && message != null)
                StatusMessage = message;
        }
        catch (DeviceCommandInterruptedException error) when (!_closed && ActiveTile == tile)
        {
            StatusMessage = $"{action}结果待核实：{CleanError(error)}";
        }
        catch (Exception error)
        {
            if (!_closed && ActiveTile == tile)
                StatusMessage = $"{action}未确认：{CleanError(error)}";
        }
        finally
        {
            tile.ToolbarActionInProgress = false;
            if (reuseControl)
            {
                _controlWork--;
                ReleaseControlIfIdle();
            }
            if (!_closed && ActiveTile == tile)
                NotifyActiveDevice();
        }
    }

    private async Task RunControlAsync(Func<string, Task> send)
    {
        if (!IsControlling || _controlDeviceId == null)
        {
            return;
        }
        _controlWork++;
        try
        {
            await send(_controlDeviceId);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            StopControl();
            StatusMessage = CleanError(error);
        }
        finally
        {
            _controlWork--;
            ReleaseControlIfIdle();
        }
    }

    public void AcknowledgeActivePending()
    {
        if (ActiveTile?.Device is { } device)
        {
            _services.Operations.AcknowledgePending(device.Id);
            NotifyActiveDevice();
            StatusMessage = "已记录设备操作由人工核实。";
        }
    }

    public Task RefreshElementsAsync() => ReadElementsAsync(null);

    public Task ReadElementBranchAsync() => CanReadElementBranch && SelectedElement?.Node?.Path is { } path
        ? ReadElementsAsync(null, path) : Task.CompletedTask;

    public void CancelElementCapture()
    {
        if (!_elementActionInFlight)
            _elementCancellation?.Cancel();
    }

    public void CloseElementInspector()
    {
        CancelElementCapture();
        SetInspectorFrozenFrame(null);
    }

    public void ToggleInspectorFreeze()
    {
        SetInspectorFrozenFrame(IsInspectorFrozen ? null :
            (SelectedElement?.Node is { } node && IsPointElement(node) ? _elementPointFrame : _elementBrowseFrame) ??
            CaptureInspectorFrame());
    }

    private BitmapSource? CaptureInspectorFrame()
    {
        if (ActiveDisplayPreview is not { } source)
            return null;
        var copy = new WriteableBitmap(source);
        copy.Freeze();
        return copy;
    }

    private void SetInspectorFrozenFrame(BitmapSource? frame)
    {
        if (!ReferenceEquals(_elementFrozenFrame, frame))
        {
            _elementFrozenFrame = frame;
            Notify(nameof(InspectorPreview), nameof(IsInspectorFrozen), nameof(InspectorFreezeLabel), nameof(CanFreezeInspector));
        }
    }

    private void ResetElementCaptureScope()
    {
        CancelElementCapture();
        ClearElementSnapshot();
    }

    private void NotifyElementCaptureState() => Notify(nameof(IsElementCapturing), nameof(CanCancelElementCapture), nameof(CanRefreshElements),
        nameof(CanInstallElementAgent),
        nameof(CanChangeInspectorWindow), nameof(CanReadElementBranch), nameof(IsElementBranch),
        nameof(CanExportElementTree), nameof(CanExportElementImage), nameof(CanVerifyElementLocator), nameof(CanTestElementAction),
        nameof(CanRefreshInspectorDetails));

    public Task PickElementAtAsync(double relativeX, double relativeY)
    {
        if (relativeX is not (>= 0 and < 1) || relativeY is not (>= 0 and < 1) || ActiveDisplayPreview == null)
            return Task.CompletedTask;
        if (IsInspectorFrozen)
        {
            ElementStatus = "已冻结检查画面，请恢复实时后再按点定位。";
            return Task.CompletedTask;
        }
        if (_selectedElementWindow is { DisplayId: not 0 })
        {
            ElementStatus = "所选窗口在其他屏幕上，可通过元素树检查。";
            return Task.CompletedTask;
        }
        if (_detailPreviewVisible && DetailPreviewFor(ActiveTile) is { WaitingForWall: true })
        {
            ElementStatus = "手机画面方向正在切换，请稍后重新点选。";
            return Task.CompletedTask;
        }
        return ReadElementsAsync((relativeX, relativeY));
    }

    private async Task ReadElementsAsync((double X, double Y)? point, IReadOnlyList<int>? rootPath = null)
    {
        if (_elementActionInFlight)
            return;
        if (_elementInstallTarget != null && _elementInstallTarget == ActiveTile)
            return;
        if (ActiveTile is not { IsEnabled: true, Link: { } link } tile)
        {
            _elementAgentUpdateRequired = false;
            SetElementAgentVersion(null);
            ElementStatus = ActiveTile?.IsEnabled == false ? "设备已停用。" : "请先通过 ADB 连接并授权手机。";
            return;
        }

        var previous = _elementPointSnapshot ?? (_elementBrowseStale ? null : _elementSnapshot);
        var branchSource = rootPath != null ? _elementSnapshot : null;
        var preview = ActiveDisplayPreview;
        var frame = point == null ? null : CaptureInspectorFrame();
        long streamEpoch = tile.StreamEpoch;
        bool checkAgent = point == null && rootPath == null || _elementSnapshot == null && previous == null;
        _elementCancellation?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _elementCancellation = request;
        NotifyElementCaptureState();
        SetElementLocatorFeedback("");
        if (checkAgent)
            SetElementAgentVersion(null);
        if (point == null)
        {
            SetElementAgentUpdateRequired(false);
            ElementStatus = rootPath == null ? "正在检查手机的元素服务…" : "正在读取选中的分支…";
        }
        else
        {
            ClearElementPointResult(keepSnapshot: true);
            ProjectElementTree(null, pointOnly: true);
            Notify(nameof(CanCycleElementCandidate));
            ElementStatus = "正在定位画面中的元素…";
        }

        try
        {
            if (point != null && (_elementAgentUpdateRequired || _elementSnapshot is { SupportsPointQuery: not true }))
            {
                SetElementAgentUpdateRequired(true);
                ElementStatus = "请更新手机端元素服务，再使用画面定位。";
                return;
            }

            if (checkAgent)
            {
                var version = await _services.Elements.CheckAgentVersionAsync(link, request.Token);
                if (!IsCurrentRequest())
                    return;
                SetElementAgentVersion(version);
                bool installed = version.State != ElementAgentVersionState.Missing &&
                    (version.State != ElementAgentVersionState.Unknown ||
                     await _services.Elements.IsAgentInstalledAsync(link, request.Token));
                if (!IsCurrentRequest())
                    return;
                if (!installed)
                {
                    ClearElementSnapshot();
                    ShowElementAgentInstall = true;
                    ElementStatus = "这台手机尚未安装同屏元素服务。安装后需在手机上开启无障碍授权。";
                    return;
                }
                var enabled = await _services.Elements.IsAgentAccessibilityEnabledAsync(link, request.Token);
                if (!IsCurrentRequest())
                    return;
                if (!enabled)
                {
                    ClearElementSnapshot();
                    ElementStatus = "已安装同屏元素服务。请在手机上开启它的无障碍服务，再点「刷新」。";
                    return;
                }
                if (point == null)
                    ElementStatus = "正在读取当前窗口…";
            }
            if (!IsCurrentRequest())
                return;
            var window = _selectedElementWindow;
            if (point == null && rootPath == null)
            {
                var windows = await _services.Elements.ListWindowsAsync(link, request.Token);
                if (!IsCurrentRequest())
                    return;
                window = windows.FirstOrDefault(item => item.WindowId == window?.WindowId && item.DisplayId == window?.DisplayId)
                    ?? windows.FirstOrDefault(item => item.Active) ?? windows.FirstOrDefault();
                _selectedElementWindow = window;
                _elementWindowChoices = windows.OrderBy(item => item.DisplayId).ThenByDescending(item => item.Layer)
                    .Select(item => new Choice<ElementWindow>(item, item.Label))
                    .ToArray();
                Notify(nameof(ElementWindowChoices), nameof(SelectedElementWindow));
            }
            if (point == null && window?.DisplayId is null or 0)
                frame = CaptureInspectorFrame();
            ElementStatus = point == null ? "正在分批读取元素…" : ElementStatus;
            int loaded = 0;
            var tree = point is { } hit
                ? await _services.Elements.GetElementsAtPointAsync(link, hit.X, hit.Y, request.Token,
                    windowId: window?.WindowId, displayId: window?.DisplayId)
                : await _services.Elements.CaptureTreeAsync(link, request.Token, window?.WindowId, window?.DisplayId,
                    ShowElementLayoutNodes, rootPath, page =>
                    {
                        int count = Interlocked.Add(ref loaded, page.Nodes.Count);
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (IsCurrentRequest())
                                ElementStatus = $"正在分批读取元素，已接收 {count} 个节点…";
                        });
                    });
            if (!IsCurrentRequest())
                return;
            if (branchSource != null && (tree.WindowId != branchSource.WindowId || tree.DisplayId != branchSource.DisplayId ||
                tree.PackageName != branchSource.PackageName || tree.Revision != branchSource.Revision))
            {
                MarkElementBrowseStale();
                ElementStatus = "选中分支所属的页面已变化，请刷新整窗后重新选择。";
                return;
            }

            if (point is { } position)
            {
                if (tree.SupportsPointQuery != true)
                {
                    SetElementAgentUpdateRequired(true);
                    ElementStatus = "请更新手机端元素服务，再使用画面定位。";
                    return;
                }
                if (!ReferenceEquals(preview, ActiveDisplayPreview))
                {
                    ClearElementPointResult();
                    ElementStatus = "手机画面已切换，请在新画面上重新点选。";
                    return;
                }
                if (previous != null && (previous.WindowId != tree.WindowId || previous.PackageName != tree.PackageName ||
                    previous.DisplayId is int oldDisplay && tree.DisplayId is int display && oldDisplay != display ||
                    previous.Rotation is int oldRotation && tree.Rotation is int rotation && oldRotation != rotation))
                {
                    MarkElementBrowseStale();
                    ElementStatus = "前台窗口或手机画面已变化，请在新画面上重新点击，或刷新元素树。";
                    return;
                }
                _elementPointFrame = frame;
                ApplyElementPointResult(tree, tile, position);
            }
            else
            {
                bool updateFrozenFrame = IsInspectorFrozen;
                ClearElementSnapshot();
                _elementBrowseFrame = tree.DisplayId is null or 0 ? frame : null;
                ApplyElementSnapshot(tree, tile);
                if (updateFrozenFrame)
                    SetInspectorFrozenFrame(_elementBrowseFrame);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (_elementCancellation == request && ActiveTile == tile)
                ElementStatus = "已取消元素采集。";
        }
        catch (Exception error)
        {
            if (IsCurrentRequest())
            {
                if (point == null)
                {
                    if (error is NotSupportedException)
                    {
                        SetElementAgentUpdateRequired(true);
                        ElementStatus = "请更新手机端元素服务，再读取窗口和分批元素树。";
                    }
                    else
                    {
                        ElementStatus = CleanError(error);
                    }
                }
                else
                {
                    ClearElementPointResult();
                    ProjectElementTree(null, pointOnly: true);
                    if (error is NotSupportedException)
                    {
                        SetElementAgentUpdateRequired(true);
                        ElementStatus = "请更新手机端元素服务，再使用画面定位。";
                    }
                    else if (error.Message.StartsWith("[STALE_WINDOW]", StringComparison.Ordinal))
                    {
                        MarkElementBrowseStale();
                        ElementStatus = "前台窗口已变化，请在新画面上重新点击，或刷新元素树。";
                    }
                    else if (error.Message.StartsWith("[SCREEN_GEOMETRY_UNAVAILABLE]", StringComparison.Ordinal))
                    {
                        MarkElementBrowseStale();
                        ElementStatus = "无法核对画面和元素坐标，请刷新后重试。";
                    }
                    else
                    {
                        ElementStatus = CleanError(error);
                    }
                }
            }
        }
        finally
        {
            if (_elementCancellation == request)
            {
                _elementCancellation = null;
                NotifyElementCaptureState();
            }
        }

        bool IsCurrentRequest() => _elementCancellation == request && !request.IsCancellationRequested &&
            ActiveTile == tile && tile.Link == link && (tile.StreamEpoch == streamEpoch || streamEpoch == 0 && point == null);
    }

    private void SetElementAgentUpdateRequired(bool required)
    {
        _elementAgentUpdateRequired = required;
        UpdateElementAgentInstallState();
    }

    private void SetElementAgentVersion(ElementAgentVersionCheck? version)
    {
        _elementAgentVersion = version;
        Notify(nameof(ElementAgentVersionStatus));
        UpdateElementAgentInstallState();
    }

    private void UpdateElementAgentInstallState()
    {
        ShowElementAgentInstall = ElementAgentNeedsUpdate || _elementAgentVersion?.State == ElementAgentVersionState.Missing;
        Notify(nameof(ElementAgentInstallLabel));
    }

    private void ApplyElementSnapshot(ElementTree tree, DeviceTile tile)
    {
        _elementSnapshot = tree;
        _elementSnapshotEpoch = tile.StreamEpoch;
        _elementBrowseSize = tree.DisplayId is null or 0 ? ReadElementGeometryForPreview(tree, _elementBrowseFrame ?? ActiveDisplayPreview) : default;
        _elementRoot = BuildElementRoot(tree, string.IsNullOrEmpty(tree.PackageName) ? "当前窗口" : tree.PackageName, _elementIndex);
        SetElementAgentUpdateRequired(tree.SupportsPointQuery != true);
        var captured = tree.CapturedAtUnixMs is > 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(tree.CapturedAtUnixMs.Value).ToLocalTime().ToString("HH:mm:ss")
            : DateTime.Now.ToString("HH:mm:ss");
        ElementCaptureStatus = $"窗口 {tree.WindowId} · {captured} · {(IsElementBranch ? "分支" : "整窗")} · {tree.Nodes.Count} 个节点" +
            (tree.Truncated ? " · 采集不完整" : " · 采集完成") +
            (tree.CaptureLimitReached ? " · 已达采集上限" : "") +
            (tree.UnreadableChildren is > 0 ? $" · {tree.UnreadableChildren} 个子项未返回" : "") +
            (tree.DepthLimitedBranches is > 0 ? $" · {tree.DepthLimitedBranches} 个深层分支待展开" : "");
        ProjectElementTree(null);
        Notify(nameof(ElementScreenWidth), nameof(ElementScreenHeight));
        ElementStatus = tree.Nodes.Count == 0 ? "当前窗口没有可读取的元素。"
            : _elementAgentUpdateRequired ? "请更新手机端元素服务，再使用画面定位。" : "";
    }

    private void ApplyElementPointResult(ElementTree tree, DeviceTile tile, (double X, double Y) point)
    {
        _elementPointSnapshot = tree;
        _elementSnapshotEpoch = tile.StreamEpoch;
        _elementPointSize = ReadElementGeometryForPreview(tree, _elementPointFrame ?? ActiveDisplayPreview);
        if (_elementSnapshot == null)
            ElementCaptureStatus = $"窗口 {tree.WindowId} · 按点采集 {DateTime.Now:HH:mm:ss}";

        if (tree.HitSearchComplete != true || tree.HitNodeIndices == null)
        {
            SelectedElement = null;
            ElementStatus = "手机端未完成此位置的元素搜索，请重新点击画面。";
            return;
        }
        var (width, height) = _elementPointSize;
        if (width <= 0 || height <= 0)
        {
            MarkElementBrowseStale();
            ElementStatus = "无法核对画面和元素坐标，请刷新后重试。";
            return;
        }

        double x = point.X * width;
        double y = point.Y * height;
        _elementPointRoot = BuildElementRoot(tree, "按点定位结果", _elementPointIndex);
        var seen = new HashSet<int>();
        foreach (int index in tree.HitNodeIndices)
        {
            if (seen.Add(index) && _elementPointIndex.GetValueOrDefault(index)?.Node is { VisibleToUser: not false, Bounds: { } bounds } node &&
                x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom)
            {
                _elementCandidates.Add(node);
            }
        }

        if (_elementCandidates.Count == 0)
        {
            _elementPointRoot = null;
            _elementPointIndex.Clear();
            SelectedElement = null;
            ElementStatus = "这个位置没有可读取的元素。";
            return;
        }

        var path = new HashSet<ElementNode>(ReferenceEqualityComparer.Instance);
        foreach (var candidate in _elementCandidates)
        {
            for (ElementNode? node = candidate; node != null && path.Add(node);
                node = _elementPointIndex.GetValueOrDefault(node.ParentIndex)?.Node)
            {
            }
        }
        void RemoveOtherBranches(ElementRow row)
        {
            row.Children.RemoveAll(child => child.Node == null || !path.Contains(child.Node));
            foreach (var child in row.Children)
                RemoveOtherBranches(child);
        }
        RemoveOtherBranches(_elementPointRoot);

        var browseNode = FindBrowseElement(_elementCandidates[0]);
        if (browseNode == null)
            ProjectElementTree(_elementCandidates[0], pointOnly: true);
        else
            ProjectElementTree(browseNode, reveal: true);
        ElementStatus = _elementCandidates.Count > 1
            ? $"上次画面定位命中 {_elementCandidates.Count} 个候选节点，可在按点结果中切换。"
            : "上次画面定位命中一个候选，可点「刷新」重新采集元素树。";
    }

    private static ElementRow BuildElementRoot(ElementTree tree, string name, Dictionary<int, ElementRow> index)
    {
        var root = new ElementRow(name, null, []);
        foreach (var node in tree.Nodes)
        {
            var label = (IsProtectedInspectorNode(node) ? new[] { node.ResourceId, node.ClassName }
                : new[] { node.Text, node.InputLabel, node.HintText, node.ContentDescription, node.ResourceId, node.ClassName })
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "未命名控件";
            var row = new ElementRow(label, node, []);
            var parent = index.GetValueOrDefault(node.ParentIndex) ?? root;
            parent.Children.Add(row);
            if (node.Index >= 0)
                index.TryAdd(node.Index, row);
        }
        return root;
    }

    private static (double Width, double Height) ReadElementGeometryForPreview(ElementTree tree, BitmapSource? picture,
        (int Width, int Height)? reported = null)
    {
        if (tree.DisplayId is not (null or 0))
            return default;

        double width = tree.ScreenWidth.GetValueOrDefault();
        double height = tree.ScreenHeight.GetValueOrDefault();
        if ((width <= 0 || height <= 0) && reported is { } size)
        {
            bool landscape = picture != null && picture.PixelWidth > picture.PixelHeight;
            width = landscape ? Math.Max(size.Width, size.Height) : Math.Min(size.Width, size.Height);
            height = landscape ? Math.Min(size.Width, size.Height) : Math.Max(size.Width, size.Height);
        }
        if (width <= 0 || height <= 0 || picture != null &&
            Math.Abs(picture.PixelWidth / (double)picture.PixelHeight / (width / height) - 1) > 0.08)
            return default;
        return (width, height);
    }

    private void MarkElementBrowseStale()
    {
        ClearElementPointResult();
        SelectedElement = null;
        if (_elementSnapshot != null && !_elementBrowseStale)
        {
            _elementBrowseStale = true;
            ElementCaptureStatus += " · 画面已变化";
        }
        else if (_elementSnapshot == null)
        {
            ElementCaptureStatus = "";
        }
        _elementBrowseSize = default;
        SetElementLocatorFeedback("");
        Notify(nameof(ElementScreenWidth), nameof(ElementScreenHeight), nameof(ElementSelectorStatus));
        NotifyElementCaptureState();
    }

    private void ClearElementPointResult(bool keepSnapshot = false)
    {
        if (!keepSnapshot)
            _elementPointSnapshot = null;
        _elementPointRoot = null;
        _elementPointFrame = null;
        _elementPointIndex.Clear();
        _elementPointSize = default;
        _elementCandidates.Clear();
        if (_elementSnapshot == null)
            ElementCaptureStatus = "";
    }

    private void ClearElementSnapshot()
    {
        _elementSnapshot = null;
        _elementRoot = null;
        _elementBrowseFrame = null;
        SetInspectorFrozenFrame(null);
        _elementBrowseSize = default;
        _elementBrowseStale = false;
        _elementIndex.Clear();
        ClearElementPointResult();
        _visibleElements.Clear();
        _visiblePointElements.Clear();
        _visibleElementPointRoot = null;
        SelectedElement = null;
        ElementRoots.Clear();
        Notify(nameof(ElementScreenWidth), nameof(ElementScreenHeight), nameof(CanCycleElementCandidate));
        NotifyElementCaptureState();
    }

    private void ProjectElementTree(ElementNode? selected, bool reveal = false, bool pointOnly = false)
    {
        if (!pointOnly)
        {
            ElementRoots.Clear();
            _visibleElements.Clear();
        }
        else if (_visibleElementPointRoot != null)
        {
            ElementRoots.Remove(_visibleElementPointRoot);
        }
        _visibleElementPointRoot = null;
        _visiblePointElements.Clear();

        var query = ElementSearchText.Trim();
        ElementRow? Project(ElementRow row, Dictionary<ElementNode, ElementRow> visible, bool pointPath)
        {
            var children = row.Children.Select(child => Project(child, visible, pointPath)).OfType<ElementRow>().ToList();
            if (row.Node is not { } node)
                return new ElementRow(row.Label, null, children);
            bool filterMatch = ElementFilter switch
            {
                "visible" => node.VisibleToUser == true,
                "actionable" => node.Enabled && (node.Clickable || node.LongClickable || node.Editable || node.Scrollable || node.Checkable == true),
                _ => true
            };
            bool searchMatch = query.Length == 0 ||
                (IsProtectedInspectorNode(node) ? new[] { node.ResourceId, node.ClassName }
                    : new[] { node.Text, node.InputLabel, node.HintText, node.ResourceId, node.ClassName, node.ContentDescription })
                    .Any(value => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
            if (!pointPath && children.Count == 0 &&
                ((!ShowElementLayoutNodes && node.LayoutOnly == true && node.ChildCount is not > 0) || !(filterMatch && searchMatch)) &&
                !(reveal && ReferenceEquals(node, selected)))
                return null;
            var projected = new ElementRow(row.Label, node, children);
            visible.TryAdd(node, projected);
            return projected;
        }
        if (!pointOnly && _elementRoot != null && Project(_elementRoot, _visibleElements, false) is { } root)
            ElementRoots.Add(root);

        // 按点索引仅属于这次采集，不能用来合并两次快照的节点。
        if (_elementPointRoot != null && Project(_elementPointRoot, _visiblePointElements, true) is { } pointRoot)
        {
            _visibleElementPointRoot = pointRoot;
            ElementRoots.Insert(0, pointRoot);
        }

        SelectedElement = selected == null ? null
            : _visiblePointElements.GetValueOrDefault(selected) ?? _visibleElements.GetValueOrDefault(selected);
    }

    private bool IsPointElement(ElementNode node) =>
        _elementPointIndex.TryGetValue(node.Index, out var row) && ReferenceEquals(row.Node, node);

    private ElementNode? FindBrowseElement(ElementNode pointNode)
    {
        if (_elementBrowseStale || _elementSnapshot is not { Revision: { } revision } tree ||
            _elementPointSnapshot is not { } point || point.Revision != revision || tree.WindowId != point.WindowId ||
            tree.DisplayId != point.DisplayId || tree.PackageName != point.PackageName || pointNode.Path is not { } path)
            return null;
        return tree.Nodes.FirstOrDefault(node => node.Path?.SequenceEqual(path) == true && node.Bounds == pointNode.Bounds &&
            node.ClassName == pointNode.ClassName && node.ResourceId == pointNode.ResourceId);
    }

    public void CycleElementCandidate()
    {
        if (CanCycleElementCandidate && SelectedElement?.Node is { } node)
        {
            int current = _elementCandidates.FindIndex(candidate => ReferenceEquals(node, candidate) ||
                ReferenceEquals(node, FindBrowseElement(candidate)));
            var candidate = _elementCandidates[(current + 1) % _elementCandidates.Count];
            SelectElementNode(FindBrowseElement(candidate) ?? candidate);
        }
    }

    public void SelectElementParent()
    {
        if (SelectedElement?.Node is { } node &&
            (IsPointElement(node) ? _elementPointIndex : _elementIndex).GetValueOrDefault(node.ParentIndex)?.Node is { } parent)
            SelectElementNode(parent);
    }

    private void SelectElementNode(ElementNode node)
    {
        if ((_visiblePointElements.GetValueOrDefault(node) ?? _visibleElements.GetValueOrDefault(node)) is { } row)
            SelectedElement = row;
        else
            ProjectElementTree(node, reveal: true);
    }

    public async Task InstallElementAgentAsync()
    {
        if (!CanInstallElementAgent || ActiveTile is not { Device: { } device, Link: { } link } tile)
        {
            return;
        }
        bool update = ElementAgentNeedsUpdate;
        long version = tile.AvailabilityVersion;
        _elementInstallTarget = tile;
        var action = update ? "更新" : "安装";
        ElementStatus = $"正在为「{device.Name}」{action}同屏元素服务，请留意手机上的确认提示。";
        NotifyActiveDevice();
        try
        {
            var result = await _services.Operations.RunAsync(device.Id, async token =>
            {
                if (!tile.IsEnabled || tile.AvailabilityVersion != version)
                    return new OperationOutcome(OperationStatus.Skipped, "设备启停状态已变更，安装未发送。");
                var readyLink = await _services.Adb.ConnectAsync(device, link.Kind, token, rememberIdentity: false);
                return await _services.Elements.InstallAgentAsync(readyLink, token, update);
            }, _lifetime.Token);
            if (!_closed && ActiveTile == tile && tile.IsEnabled && tile.AvailabilityVersion == version)
            {
                if (result.Status is OperationStatus.Succeeded or OperationStatus.Skipped)
                {
                    var checkedVersion = await _services.Elements.CheckAgentVersionAsync(link, _lifetime.Token);
                    if (_closed || ActiveTile != tile || !tile.IsEnabled || tile.AvailabilityVersion != version || tile.Link != link)
                        return;
                    if (update)
                        ClearElementSnapshot();
                    _elementAgentUpdateRequired = false;
                    SetElementAgentVersion(checkedVersion);
                    ElementStatus = update ? "同屏元素服务已更新，请点「刷新」。"
                        : "同屏元素服务已安装。请在手机上开启它的无障碍服务，再点「刷新」。";
                }
                else
                {
                    ElementStatus = result.Status == OperationStatus.Unknown
                        ? $"{result.Output}\n重新连接后点「刷新」检查是否已安装。如需重试，请先在设备菜单中点「确认已核实」。"
                        : result.Output;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_closed && ActiveTile == tile && tile.IsEnabled && tile.AvailabilityVersion == version)
                ElementStatus = CleanError(error);
        }
        finally
        {
            _elementInstallTarget = null;
            if (!_closed)
            {
                NotifyActiveDevice();
            }
        }
    }

    public string ElementSelectorText() => _selectedElementLocator is { } selector ?
        JsonSerializer.Serialize(selector, InspectorJson) : "";

    private static readonly JsonSerializerOptions InspectorJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static bool IsProtectedInspectorNode(ElementNode node) => node.Password == true || node.Sensitive == true;

    private void UpdateElementLocators(ElementNode? node)
    {
        List<Choice<ElementSelector>> options = [];
        if (node != null)
        {
            if (!IsProtectedInspectorNode(node) && !string.IsNullOrWhiteSpace(node.InputLabel))
            {
                var id = string.IsNullOrWhiteSpace(node.ResourceId) ? null : node.ResourceId;
                options.Add(new(new(ResourceId: id, InputLabel: node.InputLabel),
                    id == null ? $"输入框标题 · {node.InputLabel}" : $"资源 ID + 输入框标题 · {node.InputLabel}"));
            }
            if (!string.IsNullOrWhiteSpace(node.ResourceId))
                options.Add(new(new(ResourceId: node.ResourceId), $"资源 ID · {node.ResourceId}"));
            if (!IsProtectedInspectorNode(node) && !string.IsNullOrWhiteSpace(node.ContentDescription))
                options.Add(new(new(ContentDescription: node.ContentDescription), $"内容说明 · {node.ContentDescription}"));
            if (!IsProtectedInspectorNode(node) && !node.Editable && !string.IsNullOrWhiteSpace(node.Text))
                options.Add(new(new(Text: node.Text), $"文本 · {node.Text}"));
            if (!string.IsNullOrWhiteSpace(node.ClassName))
                options.Add(new(new(ClassName: node.ClassName), $"类名 · {node.ClassName}"));
        }
        _elementLocators = options;
        _selectedElementLocator = options.FirstOrDefault()?.Value;
        ElementTestText = "";
        SetElementLocatorFeedback("");
        Notify(nameof(ElementLocators), nameof(SelectedElementLocator), nameof(CanReadElementBranch), nameof(CanExportElementImage),
            nameof(CanRefreshInspectorDetails));
    }

    private void SetElementLocatorFeedback(string text, ElementSelector? verified = null)
    {
        _verifiedElementLocator = verified;
        _elementLocatorFeedback = text;
        Notify(nameof(ElementLocatorFeedback), nameof(ElementSelectorStatus), nameof(CanCopyElement),
            nameof(CanVerifyElementLocator), nameof(CanTestElementAction));
    }

    private static bool InspectorSelectorMatches(ElementSelector selector, ElementNode node) =>
        (selector.ResourceId == null || selector.ResourceId == node.ResourceId) &&
        (selector.ClassName == null || selector.ClassName == node.ClassName) &&
        (selector.Text == null || !IsProtectedInspectorNode(node) && selector.Text == node.Text) &&
        (selector.ContentDescription == null || !IsProtectedInspectorNode(node) && selector.ContentDescription == node.ContentDescription) &&
        (selector.InputLabel == null || !IsProtectedInspectorNode(node) && selector.InputLabel == node.InputLabel);

    public async Task InspectElementLocatorAsync(bool performAction = false)
    {
        if ((performAction ? !CanTestElementAction : !CanVerifyElementLocator) || _selectedElementLocator is not { } selector ||
            ActiveTile is not { Link: { } link, Device: { } device } tile || SelectedElement is not { Node: { } node } selected)
            return;

        var source = IsPointElement(node) ? _elementPointSnapshot : _elementSnapshot;
        if (source == null)
            return;
        long epoch = tile.StreamEpoch;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _elementCancellation = request;
        _elementActionInFlight = performAction;
        NotifyElementCaptureState();
        string action = ElementTestAction;
        string? text = ElementTestNeedsText ? ElementTestText : null;
        SetElementLocatorFeedback(performAction ? "正在执行已确认的操作…" : "正在手机上核验定位…");

        try
        {
            if (performAction)
            {
                var outcome = await _services.Operations.RunAsync(device.Id, token => IsCurrent()
                    ? _services.Elements.TestElementActionAsync(link, selector, action, text, token,
                        source.WindowId, source.DisplayId, expectedBounds: node.Bounds)
                    : Task.FromResult(new OperationOutcome(OperationStatus.Skipped, "目标设备或定位条件已变化，操作未发送。")), request.Token);
                if (IsCurrent())
                {
                    MarkElementBrowseStale();
                    ElementTestText = "";
                    ElementStatus = outcome.Output;
                }
                return;
            }

            var timer = Stopwatch.StartNew();
            var result = await _services.Elements.VerifyLocatorAsync(link, selector, request.Token, source.WindowId, source.DisplayId);
            if (!IsCurrent())
                return;
            if (result.Truncated || result.MatchedCount == null)
                SetElementLocatorFeedback("当前窗口未核验完整，无法确认唯一性。");
            else if (result.MatchedCount != 1)
                SetElementLocatorFeedback($"手机实查匹配 {result.MatchedCount} 个节点 · {timer.ElapsedMilliseconds} 毫秒");
            else
            {
                var target = result.Nodes.Count == 1 ? result.Nodes[0] : null;
                bool same = target != null && node.Bounds == target.Bounds && node.ClassName == target.ClassName &&
                    node.ResourceId == target.ResourceId && node.InputLabel == target.InputLabel &&
                    (node.Path == null || target.Path == null || node.Path.SequenceEqual(target.Path));
                SetElementLocatorFeedback(same ? $"手机实查唯一 · {timer.ElapsedMilliseconds} 毫秒"
                    : "手机实查唯一，但与选中节点不一致，请刷新后重试。", same ? selector : null);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (_elementCancellation == request && ActiveTile == tile)
                SetElementLocatorFeedback("已取消。");
        }
        catch (Exception error)
        {
            if (IsCurrent())
            {
                if (performAction)
                    MarkElementBrowseStale();
                SetElementLocatorFeedback(CleanError(error));
            }
        }
        finally
        {
            if (_elementCancellation == request)
            {
                _elementCancellation = null;
                _elementActionInFlight = false;
                NotifyElementCaptureState();
            }
        }

        bool IsCurrent() => _elementCancellation == request && !request.IsCancellationRequested && ActiveTile == tile &&
            tile.Link == link && tile.StreamEpoch == epoch && ReferenceEquals(selected, SelectedElement) && _selectedElementLocator == selector;
    }

    private static bool NodeSupportsInspectorAction(ElementNode node, string action) => action switch
    {
        "click" => node.Actions?.Any(item => item.Id == 16) == true,
        "longClick" => node.Actions?.Any(item => item.Id == 32) == true,
        "setText" => node.Actions?.Any(item => item.Id == 0x200000) == true,
        "scrollForward" => node.Actions?.Any(item => item.Id == 4096) == true,
        "scrollBackward" => node.Actions?.Any(item => item.Id == 8192) == true,
        _ => false
    };

    public async Task RefreshInspectorDetailsAsync()
    {
        if (!CanRefreshInspectorDetails || ActiveTile is not { Link: { } link } tile ||
            SelectedElement is not { Node: { Path: { } path } node } selected)
            return;
        var snapshot = IsPointElement(node) ? _elementPointSnapshot : _elementSnapshot;
        if (snapshot == null)
            return;
        long epoch = tile.StreamEpoch;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _elementCancellation = request;
        NotifyElementCaptureState();
        ElementStatus = "正在读取节点属性…";
        try
        {
            var details = await _services.Elements.GetNodeDetailsAsync(link, request.Token, snapshot.WindowId,
                snapshot.DisplayId, path, snapshot.Revision);
            if (!IsCurrent())
                return;
            ElementPropertyGroups.Clear();
            PopulateElementProperties(details, node);
            ElementStatus = "节点属性已刷新。";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (_elementCancellation == request && ActiveTile == tile)
                ElementStatus = "已取消属性读取。";
        }
        catch (Exception error)
        {
            if (IsCurrent())
                ElementStatus = CleanError(error);
        }
        finally
        {
            if (_elementCancellation == request)
            {
                _elementCancellation = null;
                NotifyElementCaptureState();
            }
        }

        bool IsCurrent() => _elementCancellation == request && !request.IsCancellationRequested &&
            ActiveTile == tile && tile.Link == link && tile.StreamEpoch == epoch && ReferenceEquals(SelectedElement, selected);
    }

    public Task<string> ExportElementTreeAsync(bool xml) => _elementSnapshot is { Nodes.Count: > 0 } tree
        ? Task.Run(() => SerializeElementTree(tree, xml)) : Task.FromResult("");

    private static string SerializeElementTree(ElementTree tree, bool xml)
    {
        var nodes = tree.Nodes.Select(node =>
        {
            if (!IsProtectedInspectorNode(node))
                return node.Editable ? node with { Text = "" } : node;
            return node with
            {
                Text = "", ContentDescription = "", InputLabel = null, HintText = null,
                TooltipText = null, PaneTitle = null, ErrorText = null, StateDescription = null,
                RangeMin = null, RangeMax = null, RangeCurrent = null,
                Actions = node.Actions?.Select(action => action with { Label = null }).ToList()
            };
        }).ToList();
        if (!xml)
            return JsonSerializer.Serialize(tree with { Nodes = nodes }, InspectorJson);

        var root = new XElement("hierarchy",
            new XAttribute("package", XmlText(tree.PackageName)), new XAttribute("window-id", tree.WindowId),
            new XAttribute("truncated", tree.Truncated),
            new XAttribute("scope", tree.ScopeRootPath is { Count: > 0 } ? "branch" : "window"));
        var index = new Dictionary<int, XElement>();
        foreach (var node in nodes)
        {
            var element = new XElement("node", new XAttribute("index", node.Index),
                new XAttribute("resource-id", XmlText(node.ResourceId)), new XAttribute("class", XmlText(node.ClassName)),
                new XAttribute("text", XmlText(node.Text)), new XAttribute("content-desc", XmlText(node.ContentDescription)),
                new XAttribute("enabled", node.Enabled), new XAttribute("clickable", node.Clickable),
                new XAttribute("editable", node.Editable), new XAttribute("scrollable", node.Scrollable),
                new XAttribute("protected", IsProtectedInspectorNode(node)));
            if (node.Bounds is { } bounds)
                element.Add(new XAttribute("bounds", $"[{bounds.Left},{bounds.Top}][{bounds.Right},{bounds.Bottom}]"));
            if (node.InputLabel != null)
                element.Add(new XAttribute("input-label", XmlText(node.InputLabel)));
            if (node.HintText != null)
                element.Add(new XAttribute("hint", XmlText(node.HintText)));
            if (node.VisibleToUser is bool visible)
                element.Add(new XAttribute("displayed", visible));
            (index.GetValueOrDefault(node.ParentIndex) ?? root).Add(element);
            index.TryAdd(node.Index, element);
        }
        return new XDocument(root).ToString();

        static string XmlText(string? text) => text == null ? "" : string.Concat(text.EnumerateRunes()
            .Where(rune => rune.Value is 9 or 10 or 13 or >= 0x20 and <= 0xD7FF or >= 0xE000 and <= 0xFFFD or >= 0x10000)
            .Select(rune => rune.ToString()));
    }

    public BitmapSource? ExportElementImage()
    {
        if (!CanExportElementImage || SelectedElement?.Node?.Bounds is not { } bounds || _elementBrowseFrame is not { } frame)
            return null;
        var region = PixelBounds(bounds);
        if (region.IsEmpty || region.Width == 0 || region.Height == 0)
            return null;

        var image = new CroppedBitmap(frame, region);
        image.Freeze();
        return image;

        Int32Rect PixelBounds(ElementBounds value)
        {
            double scaleX = frame.PixelWidth / _elementBrowseSize.Width;
            double scaleY = frame.PixelHeight / _elementBrowseSize.Height;
            int left = (int)Math.Clamp(Math.Floor(value.Left * scaleX), 0, frame.PixelWidth);
            int right = (int)Math.Clamp(Math.Ceiling(value.Right * scaleX), left, frame.PixelWidth);
            int top = (int)Math.Clamp(Math.Floor(value.Top * scaleY), 0, frame.PixelHeight);
            int bottom = (int)Math.Clamp(Math.Ceiling(value.Bottom * scaleY), top, frame.PixelHeight);
            return new Int32Rect(left, top, right - left, bottom - top);
        }
    }

    private void PopulateElementProperties(ElementNode node, ElementNode? snapshotNode = null)
    {
        var owner = snapshotNode ?? node;
        bool point = IsPointElement(owner);
        var index = point ? _elementPointIndex : _elementIndex;
        int depth = 0;
        for (var current = owner; depth < index.Count &&
            index.GetValueOrDefault(current.ParentIndex)?.Node is { } parent; current = parent)
        {
            depth++;
        }
        foreach (var group in DescribeElement(node, point ? _elementPointSnapshot : _elementSnapshot, depth,
                     index.GetValueOrDefault(owner.Index)?.Children.Count, owner))
            ElementPropertyGroups.Add(group);
    }

    private static IEnumerable<ElementPropertyGroup> DescribeElement(ElementNode node, ElementTree? snapshot,
        int? depth, int? readChildren = null, ElementNode? owner = null)
    {
        static string TextValue(string? value) => value == null ? "未提供" : value.Length == 0 ? "—" : value;
        static string Flag(bool? value) => value switch { true => "是", false => "否", _ => "未提供" };
        static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "未提供";
        static string Range(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "未提供";
        bool protectedNode = IsProtectedInspectorNode(node);
        string SafeText(string? value) => protectedNode ? "受保护" : TextValue(value);

        owner ??= node;
        var bounds = node.Bounds;
        var location = bounds == null ? "未提供" : $"({bounds.Left}, {bounds.Top}) — ({bounds.Right}, {bounds.Bottom}) px";
        var size = bounds == null ? "未提供" : $"{(long)bounds.Right - bounds.Left} × {(long)bounds.Bottom - bounds.Top} px";
        var center = bounds == null ? "未提供" : $"({((long)bounds.Left + bounds.Right) / 2d:0.#}, {((long)bounds.Top + bounds.Bottom) / 2d:0.#}) px";
        var actions = node.Actions == null ? "未提供" : node.Actions.Count == 0 ? "无"
            : string.Join("、", node.Actions.Select(action => ElementActionLabel(action, protectedNode)));
        yield return new("基本信息",
        [
            new("文本", SafeText(node.Text)), new("内容说明", SafeText(node.ContentDescription)),
            new("输入提示", SafeText(node.HintText)), new("输入框标题", SafeText(node.InputLabel)),
            new("资源 ID", TextValue(node.ResourceId)), new("类名", TextValue(node.ClassName)),
            new("应用包名", TextValue(snapshot?.PackageName)), new("窗口 ID", Number(snapshot?.WindowId))
        ]);
        yield return new("状态与能力",
        [
            new("可点击", Flag(node.Clickable)), new("可长按", Flag(node.LongClickable)),
            new("可输入", Flag(node.Actions == null ? null : NodeSupportsInspectorAction(node, "setText"))),
            new("可编辑标志", Flag(node.Editable)),
            new("可滚动", Flag(node.Scrollable)), new("已启用", Flag(node.Enabled)), new("可见", Flag(node.VisibleToUser)),
            new("可聚焦", Flag(node.Focusable)), new("输入焦点", Flag(node.Focused)), new("无障碍焦点", Flag(node.AccessibilityFocused)),
            new("已选中", Flag(node.Selected)), new("可勾选", Flag(node.Checkable)), new("已勾选", Flag(node.Checked)),
            new("密码元素", Flag(node.Password)), new("敏感元素", Flag(node.Sensitive)), new("布局节点", Flag(node.LayoutOnly)),
            new("标题节点", Flag(node.Heading)), new("状态说明", SafeText(node.StateDescription))
        ]);
        yield return new("位置与层级",
        [
            new("屏幕边界", location), new("宽高", size), new("中心坐标", center),
            new("屏幕编号", Number(snapshot?.DisplayId)),
            new("屏幕方向", snapshot?.Rotation is >= 0 and <= 3 ? $"{snapshot.Rotation.Value * 90}°" : "未提供"),
            new("节点序号", Number(owner.Index >= 0 ? owner.Index : null)),
            new("父节点序号", owner.ParentIndex < 0 ? "—" : Number(owner.ParentIndex)),
            new("层级", Number(depth)),
            new("直接子节点（已读取）", Number(readChildren)),
            new("设备报告子节点数", Number(node.ChildCount)),
            new("节点路径", node.Path == null ? "未提供" : node.Path.Count == 0 ? "/" : $"/{string.Join("/", node.Path)}"),
            new("父节点内的位置", Number(node.ChildSlot)), new("同级绘制顺序", Number(node.DrawingOrder))
        ]);
        yield return new("输入与操作",
        [
            new("支持操作", actions), new("输入类型", Number(node.InputType)), new("最大输入长度", Number(node.MaxTextLength)),
            new("区域标题", SafeText(node.PaneTitle)), new("控件提示", SafeText(node.TooltipText)), new("校验错误", SafeText(node.ErrorText))
        ]);
        if (node.CollectionRowCount != null || node.CollectionColumnCount != null || node.RowIndex != null ||
            node.ColumnIndex != null || node.RowSpan != null || node.ColumnSpan != null)
        {
            yield return new("列表与表格",
            [
                new("总行数", Number(node.CollectionRowCount)), new("总列数", Number(node.CollectionColumnCount)),
                new("行索引（从 0 开始）", Number(node.RowIndex)), new("列索引（从 0 开始）", Number(node.ColumnIndex)),
                new("跨行数", Number(node.RowSpan)), new("跨列数", Number(node.ColumnSpan))
            ]);
        }
        if (!protectedNode && (node.RangeMin != null || node.RangeMax != null || node.RangeCurrent != null))
            yield return new("范围",
            [
                new("最小值", Range(node.RangeMin)), new("最大值", Range(node.RangeMax)), new("当前值", Range(node.RangeCurrent))
            ]);
    }

    private static string ElementActionLabel(ElementAction action, bool password) =>
        !password && !string.IsNullOrEmpty(action.Label) ? action.Label : action.Id switch
        {
            1 => "聚焦", 2 => "清除焦点", 16 => "点击", 32 => "长按", 64 => "获取无障碍焦点",
            128 => "清除无障碍焦点", 4096 => "向前滚动", 8192 => "向后滚动", 16384 => "复制",
            32768 => "粘贴", 65536 => "剪切", 131072 => "设置选区", 262144 => "展开",
            524288 => "收起", 1048576 => "关闭", 2097152 => "设置文本",
            _ => $"操作 {action.Id}"
        };

    public void PrepareRun(string title, bool quickAction, bool trial)
    {
        RunOverlayTitle = title;
        IsBatchAction = quickAction;
        _hasRun = false;
        if (quickAction)
        {
            WallBatchActions = [.. BuiltInWallBatchActions, .. AdbTemplates.Where(template => template.ShowInDeviceWall)
                .Select(template => new WallBatchAction("template:" + template.Id, template.Name, "自定义 ADB", "\uE756", template.Command))];
            Notify(nameof(WallBatchActions), nameof(HasWallAdbActions));
        }
        SelectedBatchAction = "home";
        RunResults.Clear();
        RunTargets.Clear();
        PrepareWorkflowPopupRun([]);
        var targets = trial ? SelectedTiles.Take(1) : SelectedTiles;
        foreach (var tile in targets)
        {
            RunTargets.Add(tile);
        }
        ActiveRunResult = null;
        RunFeedback = RunTargets.Count > 0 ? "" : "请先选择设备。";
        Notify(nameof(RunOverlayTitle), nameof(RunSelectionSummary), nameof(IsBatchAction), nameof(SelectedBatchAction),
            nameof(WallBatchTargetPreview), nameof(WallBatchMoreTargetsLabel), nameof(WallBatchSelectionSummary));
        NotifyRun();
    }

    public Task RunQuickActionAsync()
    {
        if (!IsBatchAction || !RunCanStart || SelectedWallBatchAction is not { } action)
            return Task.CompletedTask;

        // 使用打开弹窗时读取的已保存命令，确保执行内容与预览一致。
        if (action.Command is { } command)
        {
            AdbCommandRunner.Parse(command);
            return RunAdbCommandAsync(command, trial: false, showOnAdbPage: false);
        }

        return RunWorkflowAsync(new WorkflowDefinition(Guid.NewGuid().ToString("N"), action.Label,
            [new WorkflowStep(action.Value)]), false);
    }

    public async Task RunNamedWorkflowAsync(bool trial) => await RunWorkflowAsync(ActiveWorkflow, trial);

    private async Task RunWorkflowAsync(WorkflowDefinition? workflow, bool trial)
    {
        if (workflow == null || workflow.Steps.Count == 0)
        {
            RunFeedback = "请先添加并保存工作流步骤。";
            NotifyRun();
            return;
        }
        var snapshot = workflow with { Steps = [.. workflow.Steps], PopupBindings = [.. workflow.PopupBindings ?? []] };
        var ruleSets = new Dictionary<string, WorkflowPopupRuleSet>(StringComparer.Ordinal);
        foreach (var binding in snapshot.PopupBindings)
        {
            var set = PopupRuleSets.FirstOrDefault(item => item.Id == binding.RuleSetId && item.PackageName == binding.PackageName);
            if (set == null || !ruleSets.TryAdd(set.Id, set with { Rules = [.. set.Rules] }))
            {
                RunFeedback = "应用弹窗规则集绑定无效，请在工作流编辑器中修正后再运行。";
                NotifyRun();
                return;
            }
        }
        bool checkAgent = _services.Elements.HasBundledAgentVersion && (ruleSets.Count > 0 || snapshot.Steps.Any(step =>
            step.Action is "waitElement" or "assertElement" or "clickElement" or "setText" ||
            step.Action == "swipe" && !string.IsNullOrWhiteSpace(step.SwipeDirection)));
        await RunOperationAsync(false, trial, (device, token) => ExecuteWorkflowAsync(device, token),
            ruleSets.Count == 0 ? null : (device, row, slot, token) => ExecuteWorkflowAsync(device, token,
                new WorkflowPopupHooks(ruleSets, update => ReportWorkflowPopupRun(row, update),
                    (update, requestToken) => RequestWorkflowPopupDecisionAsync(row, update, slot, requestToken))));

        async Task<OperationOutcome> ExecuteWorkflowAsync(DeviceEntry device, CancellationToken token, WorkflowPopupHooks? hooks = null)
        {
            var link = await GetOperationLinkAsync(device, token);
            var version = checkAgent ? await _services.Elements.CheckAgentVersionAsync(link, token) : null;
            var outcome = hooks == null ? await _services.Workflows.RunAsync(device, link, snapshot, token)
                : await _services.Workflows.RunWithPopupsAsync(device, link, snapshot, hooks, token);
            return version == null ? outcome : outcome with { Output = $"{outcome.Output}\n{version.Message}" };
        }
    }

    public async Task RunAdbAsync(bool trial)
    {
        var command = AdbCommandText.Trim();
        if (command.Length == 0)
        {
            StatusMessage = "请输入命令参数。";
            return;
        }
        await RunAdbCommandAsync(command, trial, showOnAdbPage: true);
    }

    private Task RunAdbCommandAsync(string command, bool trial, bool showOnAdbPage) =>
        RunOperationAsync(showOnAdbPage, trial, async (device, token) =>
        {
            var link = await GetOperationLinkAsync(device, token);
            return await _services.AdbCommands.ExecuteAsync(link, command, token);
        });

    private async Task RunOperationAsync(bool showOnAdbPage, bool trial, Func<DeviceEntry, CancellationToken, Task<OperationOutcome>> operation,
        Func<DeviceEntry, WorkflowPopupRunRow, BatchExecutionSlot, CancellationToken, Task<OperationOutcome>>? popupOperation = null)
    {
        if (_isRunning || !showOnAdbPage && _hasRun)
        {
            return;
        }
        var targets = RunTargets.Where(tile => tile.IsEnabled).DistinctBy(tile => tile.Device!.Id)
            .ToDictionary(tile => tile.Device!.Id, tile => (Tile: tile, Version: tile.AvailabilityVersion));
        var devices = targets.Values.Select(target => target.Tile.Device!).ToArray();
        if (devices.Length == 0)
        {
            RunFeedback = "请先选择设备。";
            NotifyRun();
            StatusMessage = RunFeedback;
            return;
        }
        if (devices.Any(device => StringComparer.Ordinal.Equals(device.Id, _controlDeviceId)))
        {
            RunFeedback = "目标设备正在人工控制，请先结束控制会话。";
            NotifyRun();
            StatusMessage = RunFeedback;
            return;
        }
        var results = showOnAdbPage ? AdbResults : RunResults;
        results.Clear();
        if (showOnAdbPage)
        {
            ActiveAdbResult = null;
        }
        else
        {
            ActiveRunResult = null;
        }
        PrepareWorkflowPopupRun(popupOperation == null ? [] : targets.Values.Select(target => target.Tile));
        var popupRows = WorkflowPopupRunDevices.ToDictionary(row => row.DeviceId, StringComparer.Ordinal);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _runCancellation = cancellation;
        _isRunning = true;
        if (IsBatchAction)
            _hasRun = true;
        RunFeedback = trial ? $"正在试跑 {devices[0].Name}…" : $"正在执行 {devices.Length} 台设备…";
        StatusMessage = "";
        NotifyRun();
        try
        {
            var completed = popupOperation == null
                ? await _services.Batches.RunAsync(devices, (device, token) =>
                    IsCurrentTarget(device) ? operation(device, token) : Task.FromResult(UnavailableTarget()),
                    _settings.MaxConcurrency, cancellation.Token)
                : await _services.Batches.RunManagedAsync(devices, (device, slot, token) =>
                    IsCurrentTarget(device) ? popupOperation(device, popupRows[device.Id], slot, token)
                        : Task.FromResult(UnavailableTarget()), _settings.MaxConcurrency, cancellation.Token,
                    result => _ = _dispatcher.InvokeAsync(() => CompletePopupRunRow(result)));
            foreach (var result in completed)
            {
                var linkLabel = _devices.GetValueOrDefault(result.DeviceId)?.LinkLabel ?? "—";
                results.Add(new OperationRow(result, linkLabel));
                CompletePopupRunRow(result);
            }
            _hasRun = !showOnAdbPage;
            var unknown = completed.Count(result => result.Status == OperationStatus.Unknown);
            RunFeedback = unknown > 0 ? $"执行结果 · {unknown} 台待核实" : "执行结果";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _hasRun = !showOnAdbPage;
            RunFeedback = "批次已停止，请核实设备端可能已执行的操作。";
            StatusMessage = RunFeedback;
        }
        catch (Exception error)
        {
            _hasRun = !showOnAdbPage;
            RunFeedback = CleanError(error);
            StatusMessage = RunFeedback;
        }
        finally
        {
            _isRunning = false;
            _runCancellation = null;
            if (showOnAdbPage)
            {
                ActiveAdbResult = results.FirstOrDefault();
            }
            NotifyRun();
            NotifyActiveDevice();
        }

        bool IsCurrentTarget(DeviceEntry device)
        {
            var target = targets[device.Id];
            return target.Tile.IsEnabled && target.Tile.AvailabilityVersion == target.Version;
        }

        void CompletePopupRunRow(OperationResult result)
        {
            if (!_closed && popupRows.TryGetValue(result.DeviceId, out var row) && !row.IsFinished && WorkflowPopupRunDevices.Contains(row))
                row.Complete(new(result.Status, result.Output, result.ExitCode));
        }

        static OperationOutcome UnavailableTarget() => new(OperationStatus.Skipped, "设备启停状态已变更，命令未发送。");
    }

    public void CancelRun() => _runCancellation?.Cancel();

    private Task<DeviceLink> GetOperationLinkAsync(DeviceEntry device, CancellationToken cancellationToken) =>
        _services.Adb.ConnectAsync(device, _settings.PreferWired ? ConnectionKind.Wired : ConnectionKind.Wifi, cancellationToken);

    public void SaveDeviceMetadata(DeviceTile tile, string name, string group, string note)
    {
        if (tile.Device is not { } device || _devices.GetValueOrDefault(device.Id) != tile)
            throw new InvalidOperationException("此设备已移除，请关闭弹窗。");
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("请输入设备名称。");

        var updated = device with { Name = name.Trim(), Group = group.Trim(), Note = note.Trim() };
        if (updated == device)
            return;

        _services.Devices.Save(updated);
        tile.UpdateDevice(updated);
        if (!string.IsNullOrWhiteSpace(SearchText))
            RefreshWall();
        if (tile == ActiveTile)
            Notify(nameof(ActiveTitle));
        StatusMessage = $"已保存「{updated.Name}」的设备信息。";
    }

    internal DevicePropertySnapshot? LoadDeviceProperties(DeviceTile tile) =>
        tile.Device is { } device ? _services.Database.LoadDeviceProperties(device.Id) : null;

    internal async Task<DevicePropertyResult> RefreshDevicePropertiesAsync(DeviceTile tile, CancellationToken cancellationToken)
    {
        if (tile.Device is not { } device || _devices.GetValueOrDefault(device.Id) != tile)
            throw new InvalidOperationException("此设备已移除，请关闭弹窗。");
        if (!tile.IsEnabled)
            return new(null, "未检测", "设备已停用。");

        var link = tile.Link;
        var epoch = tile.StreamEpoch;
        var availabilityVersion = tile.AvailabilityVersion;
        var result = await _services.Adb.ReadDevicePropertiesAsync(device, link, tile.IsOnline, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_devices.GetValueOrDefault(device.Id) != tile || !tile.IsEnabled || tile.Link != link ||
            tile.StreamEpoch != epoch || tile.AvailabilityVersion != availabilityVersion)
            return new(null, "未检测", "设备连接已变化，请重新刷新。");

        if (result.Snapshot is { } snapshot)
            _services.Database.SaveDeviceProperties(device.Id, snapshot);
        return result;
    }

    public void RefreshNameDialog() => Notify(nameof(NameDialogTitle), nameof(DraftName), nameof(NameFeedback));
    public void RefreshConfirmation() => Notify(nameof(ConfirmTitle), nameof(ConfirmMessage));

    public bool SaveWorkflowName(bool rename)
    {
        string name = DraftName.Trim();
        var original = rename ? ActiveWorkflow : null;
        if (string.IsNullOrEmpty(name) || name.Length > 80 ||
            WorkflowCatalog.Any(item => item.Id != original?.Id && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            NameFeedback = "请输入长度不超过 80 且未使用的名称。";
            Notify(nameof(NameFeedback));
            return false;
        }
        var workflow = original == null ? new WorkflowDefinition(Guid.NewGuid().ToString("N"), name, [])
            : original with { Name = name };
        if (rename)
        {
            PersistWorkflow(workflow);
        }
        else
        {
            _isNewWorkflow = true;
            _activeWorkflow = workflow;
            BeginWorkflowEditing();
            NotifyActiveWorkflow();
        }
        return true;
    }

    public void RemoveWorkflow()
    {
        if (!IsWorkflowEditing && ActiveWorkflow is { } workflow)
        {
            _services.Database.RemoveWorkflow(workflow.Id);
            WorkflowCatalog.Remove(workflow);
            RefreshWorkflowDirectory();
            StatusMessage = "工作流已删除。";
        }
    }

    public void BeginWorkflowEditing()
    {
        if (IsWorkflowEditing || ActiveWorkflow is not { } workflow)
            return;
        _isWorkflowEditing = true;
        LoadWorkflowDraft(workflow.Steps);
        LoadWorkflowPopupBindings(workflow);
        Notify(nameof(IsWorkflowEditing), nameof(HasUnsavedWorkflowChanges));
    }

    public void CancelWorkflowEditing()
    {
        if (!IsWorkflowEditing)
            return;
        _isWorkflowEditing = false;
        _workflowDraftDirty = false;
        ActiveStep = null;
        WorkflowSteps.Clear();
        LoadWorkflowPopupBindings(null);
        _isNewWorkflow = false;
        RefreshWorkflowDirectory();
        Notify(nameof(IsWorkflowEditing), nameof(HasUnsavedWorkflowChanges), nameof(WorkflowDraftSummary));
    }

    public void AddStep()
    {
        if (!IsWorkflowEditing)
            return;
        if (WorkflowSteps.LastOrDefault() is { IsEmptyDraft: true } empty)
        {
            ActiveStep = empty;
            return;
        }
        if (WorkflowSteps.Count >= 250)
        {
            StatusMessage = "一个工作流最多支持 250 个执行步骤。";
            return;
        }
        var row = new WorkflowStepRow(WorkflowSteps.Count, WorkflowStepForm.Empty, "新建步骤", confirmed: false);
        WorkflowSteps.Add(row);
        ActiveStep = row;
        SetWorkflowDraftDirty();
    }

    public void MoveStep(int index, int offset)
    {
        int target = index + offset;
        if (!IsWorkflowEditing || index < 0 || index >= WorkflowSteps.Count || target < 0 || target >= WorkflowSteps.Count ||
            offset == 0)
            return;
        WorkflowSteps.Move(index, target);
        UpdateWorkflowStepNumbers(Math.Min(index, target));
        SetWorkflowDraftDirty();
        Notify(nameof(WorkflowCurrentStepTitle));
    }

    public void RemoveStep(int index)
    {
        if (!IsWorkflowEditing || index < 0 || index >= WorkflowSteps.Count)
            return;
        var removed = WorkflowSteps[index];
        bool wasSelected = ReferenceEquals(ActiveStep, removed);
        WorkflowSteps.RemoveAt(index);
        UpdateWorkflowStepNumbers(index);
        if (wasSelected)
            ActiveStep = WorkflowSteps.Count == 0 ? null : WorkflowSteps[Math.Min(index, WorkflowSteps.Count - 1)];
        SetWorkflowDraftDirty();
        Notify(nameof(WorkflowCurrentStepTitle));
    }

    public void ConfirmStep()
    {
        if (!IsWorkflowEditing || ActiveStep is not { } row)
            return;
        if (RejectWorkflowCaptureConflict())
            return;
        try
        {
            BuildWorkflowStepDraft(row.Form);
            row.Change(row.Form, WorkflowStepLabel(row.Form), confirmed: true);
            SetWorkflowDraftDirty();
            StatusMessage = $"已确认第 {row.Number} 步。";
        }
        catch (InvalidOperationException error)
        {
            StatusMessage = error.Message;
        }
    }

    public void SaveStep()
    {
        if (!IsWorkflowEditing || ActiveWorkflow is not { } workflow)
            return;
        if (RejectWorkflowCaptureConflict(checkLocator: ActiveStep is { IsConfirmed: false }))
            return;
        var drafts = WorkflowSteps.Where(row => !row.IsEmptyDraft).ToArray();
        if (drafts.FirstOrDefault(row => row.Form.UsesRelationLocator && !row.AdvancedLocatorApplied) is { } unapplied)
        {
            ActiveStep = unapplied;
            StatusMessage = "请先核验并应用本步骤的定位条件。";
            return;
        }
        if (drafts.FirstOrDefault(row => !row.IsConfirmed &&
            (row.ClickLocatorVerified == false || row.InputLocatorVerified == false)) is { } unresolved)
        {
            ActiveStep = unresolved;
            StatusMessage = unresolved.InputLocatorVerified == false ? "请先验证并确认唯一的输入框。" : "请先验证并确认唯一的可点击目标。";
            return;
        }
        if (drafts.Length > 250)
        {
            StatusMessage = "一个工作流最多支持 250 个执行步骤。";
            return;
        }
        if (_isNewWorkflow && drafts.Length == 0)
        {
            StatusMessage = "请先添加并填写执行步骤。";
            return;
        }

        var steps = new List<WorkflowStep>(drafts.Length);
        foreach (var row in drafts)
        {
            try
            {
                steps.Add(row.UnchangedStep ?? BuildWorkflowStepDraft(row.Form));
            }
            catch (InvalidOperationException error)
            {
                ActiveStep = row;
                StatusMessage = $"第 {row.Number} 步。{error.Message}";
                return;
            }
        }

        if (BuildWorkflowPopupBindings() is not { } popupBindings)
            return;
        int selected = ActiveStep is { } active ? Array.IndexOf(drafts, active) : -1;
        PersistWorkflow(workflow with { Steps = steps, PopupBindings = popupBindings });
        _isNewWorkflow = false;
        _workflowPopupBindingsDirty = false;
        LoadWorkflowDraft(steps, selected < 0 ? steps.Count - 1 : selected);
        StatusMessage = $"已保存 {steps.Count} 个步骤。";
    }

    private bool RejectWorkflowCaptureConflict(bool checkLocator = true)
    {
        if (StepAction == "openApp" && CanChooseWorkflowApp)
        {
            StatusMessage = "请先选择应用候选或手动填写包名。";
            return true;
        }
        if (!checkLocator || !IsElementStep)
            return false;
        if (HasAdvancedWorkflowLocator && !IsAdvancedWorkflowLocatorApplied)
        {
            StatusMessage = "请先核验并应用本步骤的定位条件。";
            return true;
        }
        if (IsWorkflowClickStep && ActiveStep?.ClickLocatorVerified == false)
        {
            StatusMessage = "请先验证并确认唯一的可点击目标。";
            return true;
        }
        if (IsInputStep && ActiveStep?.InputLocatorVerified == false)
        {
            StatusMessage = "请先验证并确认唯一的输入框。";
            return true;
        }
        if (!WorkflowLocatorHasConflict)
            return false;
        StatusMessage = "当前定位条件未唯一命中，请调整条件并重新验证。";
        return true;
    }

    private WorkflowStep BuildWorkflowStepDraft() => ActiveStep is { } row
        ? BuildWorkflowStepDraft(row.Form) : throw new InvalidOperationException("请先选择步骤。");

    private WorkflowStep BuildWorkflowStepDraft(WorkflowStepForm form)
    {
        string action = form.Action;
        string name = form.Name.Trim();
        string value = form.Value.Trim();
        string resourceId = form.ResourceId.Trim();
        string contentDescription = form.ContentDescription.Trim();
        string className = form.ClassName.Trim();
        string clickAnchorText = action == "clickElement" ? form.ClickAnchorText.Trim() : "";
        string inputLabel = action == "setText" ? form.InputLabel.Trim() : "";
        if (!WorkflowActions.Any(item => item.Value == action))
            throw new InvalidOperationException("请选择支持的动作。");
        if (name.Length > 80)
            throw new InvalidOperationException("步骤名称不能超过 80 个字符。");
        if (clickAnchorText.Length > 512)
            throw new InvalidOperationException("所在行标题不能超过 512 个字符。");
        if (inputLabel.Length > 512)
            throw new InvalidOperationException("输入框标题不能超过 512 个字符。");
        int timeout = Number(form.Timeout, 1, 300, "超时请输入 1 至 300 秒。");
        int x = 0, y = 0, toX = 0, toY = 0, duration = 300, swipeDistance = 60;
        string direction = "";
        WorkflowSwipeTrack? trajectory = null;
        bool container = action == "swipe" && form.SwipeMode == "container";
        bool canWaitForTarget = container || action is "clickElement" or "setText";
        bool usesElement = canWaitForTarget || action is "waitElement" or "assertElement";
        var scope = usesElement ? form.Scope : null;
        var relations = usesElement ? form.Relations : null;
        ElementSelector? keyboardDismissSelector = null;
        if (action == "setText" && form.KeyboardDismissSelector is { } dismiss)
        {
            var selector = new ElementSelector(WorkflowOptional(dismiss.ResourceId?.Trim()), WorkflowOptional(dismiss.Text?.Trim()),
                WorkflowOptional(dismiss.ContentDescription?.Trim()));
            if (selector.ResourceId is { Length: > 512 } || selector.Text is { Length: > 512 } ||
                selector.ContentDescription is { Length: > 512 })
                throw new InvalidOperationException("键盘收起按钮的每项定位条件不能超过 512 个字符。");
            if (HasWorkflowSelectorFields(selector))
                keyboardDismissSelector = selector;
        }
        if (usesElement &&
            value.Length == 0 && resourceId.Length == 0 && contentDescription.Length == 0 &&
            className.Length == 0 && inputLabel.Length == 0)
            throw new InvalidOperationException("请至少填写一项元素定位条件。");
        if (relations?.Any(relation => !HasWorkflowSelectorFields(relation.Selector) || relation.Depth is < 1 or > 8 ||
            (relation.Kind is "sameContainer" or "above" or "below") && !HasWorkflowSelectorFields(relation.Container ?? scope)) == true)
            throw new InvalidOperationException("请补全关系锚点和所需的范围条件，查找层数应为 1 至 8。");
        if ((action is "openApp" or "adb") && value.Length == 0)
            throw new InvalidOperationException("请填写当前动作所需的参数。");
        if (action == "openApp" && !WorkflowRunner.IsAppPackageName(value))
            throw new InvalidOperationException("请填写有效的应用包名，或在设备画面中点选桌面应用图标。");
        if (action == "wait")
            Number(value, 0, 299, "等待时长请输入 0 至 299 秒。");
        if (action == "tap" || action == "swipe" && form.SwipeMode == "absolute")
        {
            const string coordinateError = "坐标须为非负整数。";
            x = Number(form.X, 0, int.MaxValue, coordinateError);
            y = Number(form.Y, 0, int.MaxValue, coordinateError);
            if (action == "swipe")
            {
                toX = Number(form.ToX, 0, int.MaxValue, coordinateError);
                toY = Number(form.ToY, 0, int.MaxValue, coordinateError);
            }
        }
        if (action == "swipe")
        {
            duration = Number(form.Duration, 1, 10_000, "滑动时长请输入 1 至 10000 毫秒。");
            switch (form.SwipeMode)
            {
                case "container":
                    if (!WorkflowSwipeDirections.Any(item => item.Value == form.SwipeDirection))
                        throw new InvalidOperationException("请选择手指滑动方向。");
                    direction = form.SwipeDirection;
                    swipeDistance = Number(form.SwipeDistance, 1, 100, "滑动距离请输入 1 至 100 的百分比。");
                    break;
                case "trajectory":
                    if (form.TrajectoryStart is not { } start || form.TrajectoryEnd is not { } end ||
                        !IsRelativePoint(start) || !IsRelativePoint(end) || start == end)
                        throw new InvalidOperationException("请在设备画面中采集有效滑动轨迹。");
                    trajectory = new(start.X, start.Y, end.X, end.Y);
                    break;
                case "absolute":
                    if (x == toX && y == toY)
                        throw new InvalidOperationException("滑动起点与终点须不同。");
                    break;
                default:
                    throw new InvalidOperationException("请选择滑动方式。");
            }
        }
        return new WorkflowStep(action, value, timeout, x, y, toX, toY, duration, resourceId, contentDescription,
            form.InputText, className, direction, swipeDistance, trajectory, name,
            clickAnchorText, action == "clickElement" && form.AllowClickableAncestor, inputLabel, scope, relations,
            action == "setText" && form.DismissKeyboardAfterInput, keyboardDismissSelector,
            canWaitForTarget && form.WaitForTargetReady, form.DisablePopupAutoDismiss);

        static int Number(string input, int minimum, int maximum, string error)
        {
            if (!int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ||
                result < minimum || result > maximum)
                throw new InvalidOperationException(error);
            return result;
        }
    }

    private static bool IsRelativePoint(Point point) => point.X is >= 0 and <= 1 && point.Y is >= 0 and <= 1;

    private void ApplyWorkflowLocator(ElementSelector selector, string? anchor,
        ElementSelector? scope = null, WorkflowRelation[]? relations = null)
    {
        if (!IsElementStep)
            return;
        var form = StepForm with
        {
            Value = selector.Text ?? "",
            ResourceId = selector.ResourceId ?? "",
            ContentDescription = selector.ContentDescription ?? "",
            ClassName = selector.ClassName ?? "",
            Scope = scope ?? StepForm.Scope,
            Relations = relations?.ToArray() ?? StepForm.Relations
        };
        if (IsWorkflowClickStep)
            form = form with { ClickAnchorText = anchor ?? "", AllowClickableAncestor = false };
        else if (IsInputStep)
            form = form with { InputLabel = selector.InputLabel ?? "" };
        ApplyStepForm(form, locatorChanged: true);
        Notify(nameof(StepValue), nameof(StepResourceId), nameof(StepContentDescription), nameof(StepClassName),
            nameof(StepClickAnchorText), nameof(StepInputLabel));
        if (scope != null)
            NotifyWorkflowScopeFields();
        if (relations != null)
            LoadWorkflowRelationEditors();
    }

    private void ApplyWorkflowTrajectory(Point start, Point end, int duration)
    {
        if (!WorkflowUsesTrajectory || !IsRelativePoint(start) || !IsRelativePoint(end) || start == end)
            return;
        ApplyStepForm(StepForm with
        {
            Duration = Math.Clamp(duration, 1, 10_000).ToString(CultureInfo.InvariantCulture),
            TrajectoryStart = start,
            TrajectoryEnd = end
        });
        Notify(nameof(StepDuration), nameof(WorkflowTrajectorySummary));
    }

    private bool ApplyStepForm(WorkflowStepForm form, bool locatorChanged = false, [CallerMemberName] string property = "")
    {
        if (ActiveStep is not { } row || row.Form == form)
            return false;
        if (locatorChanged && row.Form.AllowClickableAncestor &&
            (row.Form.ResourceId != form.ResourceId || row.Form.Value != form.Value ||
             row.Form.ContentDescription != form.ContentDescription || row.Form.ClassName != form.ClassName))
            form = form with { AllowClickableAncestor = false };
        if (row.Form.Action != form.Action)
        {
            row.ClickLocatorVerified = null;
            row.InputLocatorVerified = null;
            row.AdvancedLocatorApplied = false;
        }
        else if (locatorChanged)
        {
            row.AdvancedLocatorApplied = false;
            if (row.ClickLocatorVerified.HasValue)
                row.ClickLocatorVerified = false;
            if (row.InputLocatorVerified.HasValue)
                row.InputLocatorVerified = false;
        }
        row.Change(form, WorkflowStepLabel(form), confirmed: false);
        if (locatorChanged)
            ResetWorkflowLocatorFeedback();
        Notify(nameof(HasAdvancedWorkflowLocator), nameof(IsAdvancedWorkflowLocatorApplied), nameof(CanApplyVerifiedWorkflowLocator));
        if (property.StartsWith("Step", StringComparison.Ordinal))
            Notify(property);
        SetWorkflowDraftDirty();
        return true;
    }

    private void SetWorkflowDraftDirty()
    {
        _workflowDraftDirty = true;
        Notify(nameof(HasUnsavedWorkflowChanges), nameof(WorkflowDraftSummary), nameof(WorkflowPopupApplicationChoices), nameof(StepPopupRuleSummary));
    }

    private void UpdateWorkflowStepNumbers(int start)
    {
        for (int index = start; index < WorkflowSteps.Count; index++)
            WorkflowSteps[index].Index = index;
    }

    private void PersistWorkflow(WorkflowDefinition workflow)
    {
        _services.Database.SaveWorkflow(workflow);
        int current = WorkflowCatalog.ToList().FindIndex(item => item.Id == workflow.Id);
        if (current >= 0)
        {
            WorkflowCatalog[current] = workflow;
        }
        else
        {
            WorkflowCatalog.Add(workflow);
        }
        RefreshWorkflowDirectory(workflow);
    }

    private void RefreshWorkflowDirectory(WorkflowDefinition? savedWorkflow = null)
    {
        string search = WorkflowSearchText.Trim();
        bool clearedSearch = savedWorkflow != null && !savedWorkflow.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
        if (clearedSearch)
            search = _workflowSearchText = "";
        if (savedWorkflow != null)
            _workflowDirectorySelectionId = savedWorkflow.Id;
        else if (!WorkflowCatalog.Any(workflow => workflow.Id == _workflowDirectorySelectionId))
            _workflowDirectorySelectionId = null;

        FilteredWorkflowCatalog = search.Length == 0 ? WorkflowCatalog.ToArray()
            : WorkflowCatalog.Where(workflow => workflow.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (search.Length == 0 && _workflowDirectorySelectionId == null)
            _workflowDirectorySelectionId = FilteredWorkflowCatalog.FirstOrDefault()?.Id;
        _activeWorkflow = savedWorkflow ?? (IsWorkflowEditing ? _activeWorkflow
            : FilteredWorkflowCatalog.FirstOrDefault(workflow => workflow.Id == _workflowDirectorySelectionId)
                ?? FilteredWorkflowCatalog.FirstOrDefault());

        // 列表重新绑定时，WPF 可能暂时清空选中项。
        _refreshingWorkflowDirectory = true;
        try
        {
            Notify(nameof(FilteredWorkflowCatalog), nameof(HasFilteredWorkflows), nameof(WorkflowDirectoryEmptyText));
            NotifyActiveWorkflow();
            if (clearedSearch)
                Notify(nameof(WorkflowSearchText));
        }
        finally
        {
            _refreshingWorkflowDirectory = false;
        }
    }

    private void NotifyActiveWorkflow()
    {
        var steps = ActiveWorkflow?.Steps;
        WorkflowPreviewSteps = steps == null ? [] : steps.Select((step, index) =>
            CreateWorkflowPreviewStep(step, index + 1, index + 1 == steps.Count)).ToArray();
        Notify(nameof(ActiveWorkflow), nameof(ActiveWorkflowTitle), nameof(HasWorkflow), nameof(HasWorkflowSteps),
            nameof(WorkflowPreviewSteps), nameof(HasWorkflowPreviewSteps));
    }

    private WorkflowPreviewStep CreateWorkflowPreviewStep(WorkflowStep step, int number, bool isLast)
    {
        string action = WorkflowActions.FirstOrDefault(item => item.Value == step.Action)?.Label ?? step.Action;
        string Locator() => JoinParameters(Field("资源 ID", step.ResourceId), Field("文本", step.Value),
            Field("内容描述", step.ContentDescription), Field("类名", step.ClassName),
            step.Scope is { } scope ? Field("范围", scope.ResourceId ?? scope.Text ?? scope.ClassName ?? scope.ContentDescription) : "",
            step.Relations is { Length: > 0 } relations ? $"{relations.Length} 项关系条件" : "");
        string ready = step.WaitForTargetReady ? $"执行前等待目标就绪 · 超时 {step.TimeoutSeconds} 秒" : "";
        string Swipe() => step.RelativeSwipe == null && !string.IsNullOrWhiteSpace(step.SwipeDirection)
            ? JoinParameters(WorkflowSwipeDirections.FirstOrDefault(item => item.Value == step.SwipeDirection)?.Label
                ?? step.SwipeDirection, $"距离 {step.SwipeDistancePercent}%", $"{step.DurationMilliseconds} 毫秒", Locator(), ready)
            : step.RelativeSwipe is { } trajectory
                ? $"({trajectory.X:0%}, {trajectory.Y:0%}) → ({trajectory.ToX:0%}, {trajectory.ToY:0%}) · {step.DurationMilliseconds} 毫秒"
                : $"({step.X}, {step.Y}) → ({step.ToX}, {step.ToY}) · {step.DurationMilliseconds} 毫秒";
        string parameters = step.Action switch
        {
            "openApp" or "adb" => step.Value ?? "",
            "waitElement" => JoinParameters(Locator(), $"超时 {step.TimeoutSeconds} 秒"),
            "clickElement" => JoinParameters(Locator(), Field("所在行", step.ClickAnchorText),
                step.AllowClickableAncestor ? "允许使用可点击父节点" : "", ready),
            "assertElement" => Locator(),
            "setText" => JoinParameters(Field("输入文字", step.InputText), Field("输入框标题", step.InputLabel), Locator(),
                step.DismissKeyboardAfterInput ? "输入后收起键盘" : "", ready),
            "swipe" => Swipe(),
            "tap" => $"({step.X}, {step.Y})",
            "wait" => $"{(string.IsNullOrWhiteSpace(step.Value) ? "1" : step.Value)} 秒",
            "home" or "back" => "",
            _ => step.Value ?? ""
        };
        return new(number.ToString("D2", CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(step.Name) ? action : step.Name.Trim(), action, parameters, isLast);

        static string Field(string label, string? value) => string.IsNullOrWhiteSpace(value) ? "" : $"{label} {value}";
        static string JoinParameters(params string[] parts) => string.Join(" · ", parts.Where(part => part.Length > 0));
    }

    private void LoadWorkflowDraft(IReadOnlyList<WorkflowStep> steps, int selected = 0)
    {
        ActiveStep = null;
        WorkflowSteps.Clear();
        for (int index = 0; index < steps.Count; index++)
        {
            var form = WorkflowStepForm.FromStep(steps[index]);
            WorkflowSteps.Add(new(index, form, WorkflowStepLabel(form), confirmed: true, steps[index]));
        }
        if (selected >= 0 && selected < WorkflowSteps.Count)
            ActiveStep = WorkflowSteps[selected];
        _workflowDraftDirty = false;
        Notify(nameof(HasUnsavedWorkflowChanges), nameof(WorkflowDraftSummary));
    }

    private string WorkflowStepLabel(WorkflowStepForm form)
    {
        if (!string.IsNullOrWhiteSpace(form.Name))
            return form.Name.Trim();
        var label = WorkflowActions.FirstOrDefault(action => action.Value == form.Action)?.Label ?? form.Action;
        return string.IsNullOrWhiteSpace(form.Value) ? label : $"{label} · {form.Value}";
    }

    private void LoadStepEditor()
    {
        ResetWorkflowCapture();
        LoadWorkflowRelationEditors();
        NotifyWorkflowScopeFields();
        Notify(nameof(DisableStepPopupAutoClose), nameof(StepPopupRuleSummary));
        Notify(nameof(HasWorkflowStep), nameof(WorkflowCurrentStepTitle), nameof(StepName), nameof(StepValue),
            nameof(StepResourceId), nameof(StepContentDescription), nameof(StepClassName), nameof(StepClickAnchorText),
            nameof(StepInputLabel),
            nameof(StepSwipeDirection), nameof(StepSwipeDistance),
            nameof(StepInputText), nameof(StepDismissKeyboardAfterInput), nameof(StepKeyboardDismissResourceId),
            nameof(StepKeyboardDismissText), nameof(StepKeyboardDismissDescription), nameof(StepX), nameof(StepY),
            nameof(StepToX), nameof(StepToY), nameof(StepTimeout), nameof(StepDuration), nameof(StepWaitForTargetReady));
        Notify(nameof(HasAdvancedWorkflowLocator), nameof(IsAdvancedWorkflowLocatorApplied), nameof(CanApplyVerifiedWorkflowLocator));
        NotifyStepFields();
    }

    private void NotifyStepFields() =>
        Notify(nameof(StepAction), nameof(StepValueLabel), nameof(HasStepValue), nameof(IsElementStep), nameof(IsWorkflowClickStep), nameof(IsInputStep),
            nameof(CanAddWorkflowRelation), nameof(CanAddPickedWorkflowRelation), nameof(HasAdvancedWorkflowLocator),
            nameof(WorkflowScopeHeading),
            nameof(IsCoordinateStep), nameof(IsSwipeStep), nameof(StepSwipeMode), nameof(WorkflowUsesScrollableContainer),
            nameof(WorkflowUsesTrajectory), nameof(WorkflowTrajectorySummary), nameof(CanWaitForWorkflowTarget));

    public bool SaveNewAdbTemplate()
    {
        string name = DraftName.Trim();
        if (name.Length is 0 or > 80 || AdbTemplates.Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            NameFeedback = "请输入长度不超过 80 且未使用的名称。";
            Notify(nameof(NameFeedback));
            return false;
        }
        var template = new CommandTemplate(Guid.NewGuid().ToString("N"), name, AdbCommandText.Trim());
        _services.Database.SaveCommandTemplate(template);
        AdbTemplates.Add(template);
        ActiveAdbTemplate = template;
        return true;
    }

    public void SaveCurrentAdbTemplate()
    {
        if (ActiveAdbTemplate == null)
        {
            return;
        }
        string command = AdbCommandText.Trim();
        if (ActiveAdbTemplate.Id.StartsWith("builtin-", StringComparison.Ordinal) && command != ActiveAdbTemplate.Command)
        {
            StatusMessage = "请使用「新建模板」保存修改后的参数。";
            return;
        }
        if (command.Length == 0)
        {
            StatusMessage = "请输入命令参数。";
            return;
        }
        if (AdbTemplateShowInDeviceWall)
            AdbCommandRunner.Parse(command);
        var template = ActiveAdbTemplate with { Command = command, ShowInDeviceWall = AdbTemplateShowInDeviceWall };
        var index = AdbTemplates.IndexOf(ActiveAdbTemplate);
        _services.Database.SaveCommandTemplate(template);
        AdbTemplates[index] = template;
        ActiveAdbTemplate = template;
        StatusMessage = "模板已保存。";
    }

    public void ResetSettingsDraft() => ResetSettingsDraft(new AppSettings());

    public void ApplyDensePreviewPreset()
    {
        var profile = RecordingProfile.DensePreview;
        QualitySettings[0].SelectedValue = profile.MaxSize;
        QualitySettings[1].SelectedValue = profile.MaxFps;
        QualitySettings[2].SelectedValue = profile.BitRate;
        QualitySettings[5].SelectedValue = profile.EnableHardwareDecoding ? 0 : 1;
        StatusMessage = "已选择密集预览，保存设置后生效。";
    }

    private void ResetSettingsDraft(AppSettings settings)
    {
        QualitySettings[0].Choose(settings.PreviewMaxSize, value => $"{value} px");
        QualitySettings[1].Choose(settings.PreviewMaxFps, value => $"{value} 帧/秒");
        QualitySettings[2].Choose(settings.PreviewBitRate, value => $"{value / 1_000_000d:0.##} Mbps");
        QualitySettings[3].Choose(settings.HighDefinitionMaxSize, value => $"{value}p");
        QualitySettings[4].SelectedValue = settings.EnableHardwareDecoding ? 1 : 0;
        QualitySettings[5].SelectedValue = settings.UseSoftwarePreviewDecoding ? 1 : 0;
        ConnectionSettings[0].SelectedValue = settings.PreferWired ? 1 : 0;
        ConnectionSettings[1].Choose(settings.MaxConcurrency, value => $"{value} 台");
        AutoReconnectDraft = settings.AutoReconnect;
        Notify(nameof(AutoReconnectDraft));
    }

    public async Task SaveSettingsAsync()
    {
        var next = _settings with
        {
            PreviewMaxSize = QualitySettings[0].SelectedValue,
            PreviewMaxFps = QualitySettings[1].SelectedValue,
            PreviewBitRate = QualitySettings[2].SelectedValue,
            HighDefinitionMaxSize = QualitySettings[3].SelectedValue,
            HighDefinitionMaxFps = QualitySettings[3].SelectedValue == _settings.HighDefinitionMaxSize
                ? _settings.HighDefinitionMaxFps : QualitySettings[3].SelectedValue <= 1280 ? 24 : 30,
            EnableHardwareDecoding = QualitySettings[4].SelectedValue == 1,
            UseSoftwarePreviewDecoding = QualitySettings[5].SelectedValue == 1,
            PreferWired = ConnectionSettings[0].SelectedValue == 1,
            MaxConcurrency = ConnectionSettings[1].SelectedValue,
            AutoReconnect = AutoReconnectDraft
        };
        _services.Database.SaveSettings(next);
        _settings = next;
        StatusMessage = "已保存设置。";
        Notify(nameof(DecoderEnvironment));
        var previewProfile = next.GetPreviewProfile();
        var affectedTiles = _devices.Values.Where(tile => tile.IsOnline && tile.Device is { } device &&
            device.Id != _controlDeviceId && _profiles.GetValueOrDefault(device.Id) != previewProfile).ToArray();
        await Task.WhenAll(affectedTiles.Select(tile => ConnectTileAsync(tile, null, false)));
        UpdateDetailPreview();
    }

    internal Task<string> ClearLocalCacheAsync() => Task.Run(() =>
    {
        int snapshots = _services.Database.ClearDeviceProperties();
        try
        {
            var (removed, skipped) = _services.Api.Batches.ClearTemporaryApks();
            var (expired, busy) = _services.Api.AdbResources.ClearExpired();
            string result = $"已清理 {snapshots} 条设备属性缓存和 {removed + expired} 个临时或过期文件。";
            return skipped + busy == 0 ? result : $"{result} 保留了 {skipped + busy} 个暂不可清理的文件。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"已清理 {snapshots} 条设备属性缓存。临时文件清理未完成。{CleanError(error)}";
        }
    });

    public void Close()
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        PrepareWorkflowPopupRun([]);
        SetWorkflowDevicePageVisible(false);
        if (_workflowDevice != null)
            _workflowDevice.PropertyChanged -= WorkflowDeviceChanged;
        UpdateDetailPreview();
        _services.Mirroring.FrameReceived -= ReceiveFrame;
        _services.Mirroring.StateChanged -= ReceiveState;
        EndConnectionDiscovery();
        EndAdbImport();
        EndAdbDeviceChoices();
        _frameClock.Stop();
        _lifetime.Cancel();
        StopControl();
    }

    internal void ReceiveFrame(string deviceId, DeviceFrame frame)
    {
        if (!_closed)
        {
            _frames[deviceId] = frame;
        }
    }

    private void ApplyFrames(object? sender, EventArgs args)
    {
        foreach (var deviceId in _frames.Keys)
        {
            if (!_devices.TryGetValue(deviceId, out var tile) || !tile.IsEnabled)
            {
                _frames.TryRemove(deviceId, out _);
                continue;
            }
            if (!tile.IsOnline || !_frames.TryRemove(deviceId, out var frame))
            {
                continue;
            }
            bool first = tile.Preview == null;
            bool hardwareChanged = frame.IsHardware != tile.LastFrameIsHardware;
            long previousEpoch = tile.StreamEpoch;
            tile.SetFrame(frame);
            if (tile == WorkflowDevice && previousEpoch != tile.StreamEpoch)
            {
                if (_workflowCaptureEpoch != tile.StreamEpoch)
                {
                    _workflowCaptureEpoch = tile.StreamEpoch;
                    ClearWorkflowSelection();
                }
                NotifyWorkflowDisplay();
            }
            if (tile == DetailPreviewTarget && (first || previousEpoch != tile.StreamEpoch))
                UpdateDetailPreview();
            if (tile == ActiveTile && (first || previousEpoch != tile.StreamEpoch))
            {
                InvalidateElementSnapshot(tile);
                NotifyActiveDevice();
            }
            if (hardwareChanged)
            {
                Notify(nameof(DecoderEnvironment));
            }
        }
        SamplePreviewPerformance();
    }

    private void SamplePreviewPerformance()
    {
        long now = Environment.TickCount64;
        double seconds = (now - _performanceSampleTime) / 1_000.0;
        if (seconds < 1)
            return;
        _performanceSampleTime = now;

        long packets = 0, hardware = 0, software = 0, displayed = 0;
        string active = "";
        string activeDetails = "";
        var detail = _detailPreview;
        long detailFrames = detail?.DisplayedFrames ?? 0;
        double detailRate = (detail == _sampledDetail ? detailFrames - _sampledDetailFrames : detailFrames) / seconds;
        _sampledDetail = detail;
        _sampledDetailFrames = detailFrames;
        foreach (var tile in _devices.Values)
        {
            var current = tile.IsEnabled ? _services.Mirroring.ReadPreviewCounters(tile.Device!.Id) : null;
            var previous = tile.PreviousPerformance;
            long received = 0, hard = 0, soft = 0;
            if (current is { } counters)
            {
                var baseline = previous.Counters is { } earlier && earlier.SessionId == counters.SessionId ? earlier : default;
                received = counters.Packets - baseline.Packets;
                hard = counters.HardwareFrames - baseline.HardwareFrames;
                soft = counters.SoftwareFrames - baseline.SoftwareFrames;
            }
            long shown = tile.DisplayedFrames - previous.Displayed;
            tile.PreviousPerformance = (current, tile.DisplayedFrames);
            packets += received;
            hardware += hard;
            software += soft;
            displayed += shown;
            if (tile == ActiveTile && tile.IsOnline)
            {
                active = $"小窗 {shown / seconds:0.0} 帧/秒";
                if (detail is { Finished: false, Preview: not null } && detail.Tile == tile)
                    active += $" · 高清 {detailRate:0.0} 帧/秒";
                activeDetails = $"小窗收包 {received / seconds:0.0} 包/秒 · 解码 {(hard + soft) / seconds:0.0} 帧/秒" +
                    $"（硬解 {hard / seconds:0.0} · 软解 {soft / seconds:0.0}） · {active}";
            }
        }

        using var process = Process.GetCurrentProcess();
        var processorTime = process.TotalProcessorTime;
        string resources = _previousProcessorTime is { } previousCpu
            ? $"CPU {(processorTime - previousCpu).TotalSeconds * 100 / (seconds * Environment.ProcessorCount):0}% · "
            : "";
        _previousProcessorTime = processorTime;
        string summary = $"小窗收包 {packets / seconds:0} 包/秒 · 解码 {(hardware + software) / seconds:0} 帧/秒" +
            $"（硬解 {hardware / seconds:0} · 软解 {software / seconds:0}） · 显示 {displayed / seconds:0} 帧/秒" +
            $" · 进程 {resources}内存 {process.WorkingSet64 / (1024.0 * 1024):0} MB";
        Update(ref _previewPerformanceSummary, summary, nameof(PreviewPerformanceSummary));
        Update(ref _activePreviewPerformance, active, nameof(ActivePreviewPerformance));
        Update(ref _activePreviewPerformanceDetails, activeDetails, nameof(ActivePreviewPerformanceDetails));
    }

    private void ReceiveState(string deviceId, MirroringStatus status)
    {
        if (_closed)
        {
            return;
        }
        if (status.State != MirroringState.Connected)
        {
            _frames.TryRemove(deviceId, out _);
        }
        _dispatcher.BeginInvoke(() =>
        {
            if (_closed || !_devices.TryGetValue(deviceId, out var tile) || !tile.IsEnabled || _removing.Contains(deviceId))
            {
                return;
            }
            tile.SetStatus(status);
            DeviceStatusChanged(tile);
            if (status.State is MirroringState.Disconnected or MirroringState.Error)
            {
                _profiles.Remove(deviceId);
                if (deviceId == _controlDeviceId)
                {
                    StopControl();
                }
                ScheduleReconnect(tile, deviceId);
            }
        });
    }

    private bool IsCurrentConnection(DeviceTile tile, string id, long version) =>
        !_closed && tile.IsEnabled && tile.AvailabilityVersion == version &&
        !_removing.Contains(id) && _devices.TryGetValue(id, out var current) && current == tile;

    private bool CanReconnect(DeviceTile tile, string id, long version) =>
        _settings.AutoReconnect && !tile.IsOnline && IsCurrentConnection(tile, id, version);

    private void ScheduleReconnect(DeviceTile tile, string id)
    {
        long version = tile.AvailabilityVersion;
        if (CanReconnect(tile, id, version) && _recovering.Add((id, version)))
        {
            _ = ReconnectAfterDelayAsync(tile, id, version);
        }
    }

    private async Task ReconnectAfterDelayAsync(DeviceTile tile, string id, long version)
    {
        try
        {
            int attempts = 0;
            while (CanReconnect(tile, id, version))
            {
                if (tile.IsConnecting)
                {
                    await Task.Delay(500, _lifetime.Token);
                    continue;
                }
                if (attempts == 3)
                {
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds((attempts + 1) * 3), _lifetime.Token);
                if (CanReconnect(tile, id, version) && !tile.IsConnecting)
                {
                    attempts++;
                    await ConnectTileAsync(tile, null, false);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _recovering.Remove((id, version));
        }
    }

    private SemaphoreSlim ConnectionGate(string deviceId)
    {
        if (!_connectionGates.TryGetValue(deviceId, out var gate))
        {
            gate = new SemaphoreSlim(1);
            _connectionGates.Add(deviceId, gate);
        }
        return gate;
    }

    private async Task ConnectTileAsync(DeviceTile tile, ConnectionKind? kind, bool force,
        bool onlyIfFocusedAndOffline = false, DeviceLink? verifiedLink = null)
    {
        if (tile.Device is not { IsEnabled: true } device)
        {
            return;
        }
        long version = tile.AvailabilityVersion;
        var gate = ConnectionGate(device.Id);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            await gate.WaitAsync(request.Token);
            try
            {
                if (!IsCurrentConnection(tile, device.Id, version))
                    return;
                tile.ConnectionCancellation = request;
                await _connectionCapacity.WaitAsync(request.Token);
                try
                {
                    if (!IsCurrentConnection(tile, device.Id, version) ||
                        onlyIfFocusedAndOffline && (tile != ActiveTile || tile.IsOnline || tile.IsConnecting))
                    {
                        return;
                    }
                    var settings = _settings;
                    var profile = settings.GetPreviewProfile();
                    if (!force && (tile.IsOnline || tile.IsConnecting) &&
                        _profiles.TryGetValue(device.Id, out var current) && current == profile)
                    {
                        return;
                    }
                    var existingLink = verifiedLink ?? (!force && tile.IsOnline ? tile.Link : null);
                    _frames.TryRemove(device.Id, out _);
                    tile.SetStatus(new MirroringStatus(MirroringState.Connecting, "正在建立投屏"));
                    DeviceStatusChanged(tile);
                    var link = existingLink ?? await _services.Adb.ConnectAsync(device,
                        kind ?? (settings.PreferWired ? ConnectionKind.Wired : ConnectionKind.Wifi), request.Token);
                    if (!IsCurrentConnection(tile, device.Id, version))
                        return;
                    tile.SetLink(link);
                    if (tile == ActiveTile)
                        Notify(nameof(CanUseDevicePower), nameof(CanSetDisplayPower), nameof(CanInspectActive),
                            nameof(CanRefreshElements), nameof(CanInstallElementAgent));
                    _profiles[device.Id] = profile;
                    await _services.Mirroring.StartAsync(device, link, profile, request.Token);
                }
                finally
                {
                    _connectionCapacity.Release();
                }
            }
            finally
            {
                if (tile.ConnectionCancellation == request)
                    tile.ConnectionCancellation = null;
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!IsCurrentConnection(tile, device.Id, version))
                return;
            _profiles.Remove(device.Id);
            tile.SetStatus(new MirroringStatus(MirroringState.Error, CleanError(error)));
            DeviceStatusChanged(tile);
            ScheduleReconnect(tile, device.Id);
        }
    }

    private IEnumerable<DeviceTile> GetOrderedWallTiles() => _deviceWallOrder.Select(id => _devices[id]);

    private void RefreshWall()
    {
        string search = SearchText.Trim();
        var visible = GetOrderedWallTiles().Where(tile => tile.Device is { } device &&
            (_deviceFilter == "all" || _deviceFilter == "wired" && device.WiredEndpoint != null ||
             _deviceFilter == "wifi" && device.WifiEndpoint != null) &&
            (search.Length == 0 || device.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             device.Group.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             device.WiredEndpoint?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
             device.WifiEndpoint?.Contains(search, StringComparison.OrdinalIgnoreCase) == true))
            .Take(WallCapacity).ToArray();
        int rows = MinimumWallRows;
        int columns = MinimumWallColumns;
        // 交替扩充行列，避免设备增多时某一方向反而收缩。
        while (rows * columns < visible.Length)
        {
            if (columns - MinimumWallColumns <= rows - MinimumWallRows)
                columns++;
            else
                rows++;
        }
        if (WallRows != rows || WallColumns != columns)
        {
            WallRows = rows;
            WallColumns = columns;
            Notify(nameof(WallRows), nameof(WallColumns), nameof(IsDenseWall));
        }

        int slots = rows * columns;
        while (Tiles.Count > slots)
            Tiles.RemoveAt(Tiles.Count - 1);
        for (int index = 0; index < slots; index++)
        {
            var tile = index < visible.Length ? visible[index] : _emptyTile;
            if (index == Tiles.Count)
                Tiles.Add(tile);
            else if (Tiles[index] != tile)
                Tiles[index] = tile;
        }
        Notify(nameof(DeviceSummary), nameof(HasEmptyWall), nameof(EmptyWallText));
    }

    private void RefreshSelection()
    {
        SelectedTiles.Clear();
        foreach (var tile in _devices.Values)
        {
            tile.IsSelected = tile.IsEnabled && _selectedIds.Contains(tile.Device!.Id);
            if (tile.IsSelected)
            {
                SelectedTiles.Add(tile);
            }
        }
        Notify(nameof(HasSelection), nameof(SelectionSummary), nameof(CanRunAdb), nameof(RunCanStart),
            nameof(AdbSelectionPreview), nameof(AdbSelectionMoreLabel));
    }

    private void DeviceStatusChanged(DeviceTile tile)
    {
        Notify(nameof(DeviceSummary), nameof(DecoderEnvironment));
        if (tile == ActiveTile)
        {
            InvalidateElementSnapshot(tile);
            UpdateDetailPreview();
            NotifyActiveDevice();
        }
    }

    private void InvalidateElementSnapshot(DeviceTile tile)
    {
        if ((_elementSnapshot != null || _elementPointSnapshot != null) && _elementSnapshotEpoch != tile.StreamEpoch)
        {
            ClearElementSnapshot();
            ElementStatus = "手机画面已变化，请刷新元素树或重新点击画面。";
        }
    }

    private void NotifyActiveDevice() =>
        Notify(nameof(HasActiveDevice), nameof(HasActivePreview), nameof(CanInspectActive), nameof(CanReconnectActive), nameof(IsControlling),
            nameof(CanControlActive),
            nameof(ActiveDisplayPreview), nameof(ActiveDisplayStatus), nameof(InspectorPreview), nameof(CanFreezeInspector),
            nameof(ActiveTitle), nameof(ActiveLinkSummary), nameof(ActiveStatus), nameof(ActiveConnectionStatus), nameof(ActiveConnectionLabel),
            nameof(PhoneHint), nameof(ControlButtonLabel), nameof(HasPendingControl), nameof(CanUseDevicePower),
            nameof(CanSetDisplayPower), nameof(DisplayButtonLabel), nameof(CanRefreshElements),
            nameof(CanInstallElementAgent), nameof(ElementAgentInstallLabel), nameof(CanVerifyElementLocator), nameof(CanTestElementAction),
            nameof(CanChangeInspectorWindow), nameof(CanRefreshInspectorDetails));

    private void NotifyRun() =>
        Notify(nameof(RunFeedback), nameof(IsRunning), nameof(RunActionsEnabled), nameof(ShowExecuteButton),
            nameof(RunCanStart), nameof(CanChangeWallBatchAction), nameof(HasRunResults), nameof(AdbResultsSummary),
            nameof(CanRunAdb), nameof(HasWorkflowSteps));

    private static string CleanError(Exception error) => string.IsNullOrWhiteSpace(error.Message) ? "操作失败。" : error.Message;
}

public abstract class ViewState : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Update<T>(ref T target, T value, [CallerMemberName] string property = "", params string[] related)
    {
        if (EqualityComparer<T>.Default.Equals(target, value))
        {
            return false;
        }
        target = value;
        Notify(property);
        Notify(related);
        return true;
    }

    protected void Notify(params string[] properties)
    {
        foreach (string property in properties)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }
}

public sealed class AdbImportRow : ViewState
{
    private bool _isSelected;
    private bool _identityConflict;
    private string? _operationStatus;
    private string _name;
    private string _group;
    private string _note;
    private readonly (string Name, string Group, string Note) _initialMetadata;

    internal AdbImportRow(string key, DiscoveredAdbDevice[] transports, string? fingerprint, DeviceEntry? registered, bool conflict)
    {
        Key = key;
        Transports = transports;
        Fingerprint = fingerprint;
        RegisteredId = registered?.Id;
        WasConnected = IsConnected;
        _identityConflict = conflict;
        _name = registered?.Name ?? Model;
        _group = registered?.Group ?? "";
        _note = registered?.Note ?? "";
        _initialMetadata = (_name, _group, _note);
    }

    internal string Key { get; private set; }
    internal IReadOnlyList<DiscoveredAdbDevice> Transports { get; private set; }
    internal string? Fingerprint { get; private set; }
    internal string? RegisteredId { get; private set; }
    internal bool IsPresent { get; private set; } = true;
    internal bool WasConnected { get; private set; }
    internal bool IsConnected => IsPresent && Transports.Any(device => device.IsConnected);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!value || CanSelect)
                Update(ref _isSelected, value);
        }
    }

    public bool IsRegistered => RegisteredId != null;
    public bool CanSelect => IsConnected && !_identityConflict;
    public string Model => (Transports.FirstOrDefault(device => device.IsConnected) ?? Transports[0]).DisplayName;
    public string ConnectionLabel => string.Join(" + ", Transports.Select(device => device.IsUsb ? "USB"
        : device.ConnectionType == ConnectionKind.Wifi ? "Wi-Fi" : "网络 ADB").Distinct(StringComparer.Ordinal));
    public string AddressLabel => string.Join(" · ", Transports.Select(device => device.IsUsb ? device.Endpoint[4..] : device.Endpoint));
    public string StatusLabel => _operationStatus ?? (!IsPresent ? "已断开"
        : _identityConflict ? "设备身份冲突"
        : IsConnected ? IsRegistered ? "已登记" : "待添加"
        : Transports.Any(device => device.State == AdbDiscoveryState.Unauthorized) ? "未授权"
        : Transports.Any(device => device.State == AdbDiscoveryState.Offline) ? "ADB 离线" : "未连接");

    public string Name { get => _name; set => Update(ref _name, value); }
    public string Group { get => _group; set => Update(ref _group, value); }
    public string Note { get => _note; set => Update(ref _note, value); }

    internal bool CanReuse(string? registeredId, string? identity, IReadOnlyList<DiscoveredAdbDevice> transports, bool conflict) =>
        !_identityConflict && !conflict &&
        (RegisteredId == null || registeredId == null || RegisteredId == registeredId) &&
        (Fingerprint == null || identity == null || Fingerprint == identity) &&
        Transports.Any(previous => transports.Any(current => string.Equals(previous.Endpoint, current.Endpoint, StringComparison.OrdinalIgnoreCase)));

    internal void UpdateDiscovery(string key, DiscoveredAdbDevice[] transports, string? identity, string? registeredId, bool conflict)
    {
        Key = key;
        Transports = transports;
        Fingerprint = identity ?? Fingerprint;
        RegisteredId = registeredId;
        IsPresent = true;
        WasConnected |= IsConnected;
        _identityConflict = conflict;
        _operationStatus = null;
        Notify(nameof(Model), nameof(ConnectionLabel), nameof(AddressLabel), nameof(IsRegistered), nameof(CanSelect), nameof(StatusLabel));
    }

    internal void MergeDraft(AdbImportRow other)
    {
        // 新发现的身份关联可合并旧行，已编辑的字段优先于默认值。
        if (Name == _initialMetadata.Name && other.Name != other._initialMetadata.Name)
            Name = other.Name;
        if (Group == _initialMetadata.Group && other.Group != other._initialMetadata.Group)
            Group = other.Group;
        if (Note == _initialMetadata.Note && other.Note != other._initialMetadata.Note)
            Note = other.Note;
        if (other.IsSelected)
            IsSelected = true;
    }

    internal void MarkDisconnected()
    {
        IsPresent = false;
        _operationStatus = null;
        Notify(nameof(CanSelect), nameof(StatusLabel));
    }

    internal void MarkRegistered(string id, string fingerprint)
    {
        Key = "device:" + id;
        RegisteredId = id;
        Fingerprint = fingerprint;
        Notify(nameof(IsRegistered), nameof(StatusLabel));
    }

    internal void SetOperationStatus(string? status) => Update(ref _operationStatus, status, nameof(StatusLabel));
}

public sealed class DeviceTile(DeviceEntry? device) : ViewState
{
    private bool _isSelected;
    private MirroringStatus _status = new(MirroringState.Disconnected);
    private WriteableBitmap? _preview;
    public DeviceEntry? Device { get; private set; } = device;
    public DeviceLink? Link { get; private set; }
    public bool HasDevice => Device != null;
    public bool IsEnabled => Device?.IsEnabled == true;
    public string Name => Device?.Name ?? "";
    public bool IsOnline => IsEnabled && _status.State == MirroringState.Connected;
    internal bool IsConnecting => IsEnabled && _status.State == MirroringState.Connecting;
    internal bool HasConnectionError => _status.State == MirroringState.Error;
    internal long AvailabilityVersion { get; private set; }
    internal CancellationTokenSource? ConnectionCancellation { get; set; }
    public bool LastFrameIsHardware { get; private set; }
    internal long StreamEpoch { get; private set; }
    internal long DisplayedFrames { get; private set; }
    internal (PreviewCounters? Counters, long Displayed) PreviousPerformance { get; set; }
    public WriteableBitmap? Preview => _preview;
    public bool ShowPlaceholder => HasDevice && Preview == null;
    internal bool ToolbarActionInProgress { get; set; }
    internal bool DisplayPowerOffRequested { get; set; }
    internal bool NotificationsExpandedRequested { get; set; }
    public bool IsSelected
    {
        get => _isSelected;
        set => Update(ref _isSelected, value);
    }
    public string StateLabel => HasDevice && !IsEnabled ? "已停用" : _status.State switch
    {
        MirroringState.Connecting => "连接中",
        MirroringState.Connected => "在线",
        MirroringState.Error => "连接异常",
        _ => "离线"
    };
    public string ConnectionMessage => _status.Message ?? "";
    public string LinkLabel => Link?.Kind switch
    {
        ConnectionKind.Wired => "有线",
        ConnectionKind.Wifi => "Wi-Fi",
        _ => "—"
    };
    public string LinkGlyph => Link?.Kind switch
    {
        ConnectionKind.Wired => "\uE88E",
        ConnectionKind.Wifi => "\uE701",
        _ => ""
    };

    internal void UpdateDevice(DeviceEntry value)
    {
        bool enabledChanged = IsEnabled != value.IsEnabled;
        Device = value;
        if (enabledChanged)
        {
            AvailabilityVersion++;
            Notify(nameof(IsEnabled), nameof(IsOnline), nameof(StateLabel));
        }
        Notify(nameof(Name), nameof(Device));
    }

    internal void SetLink(DeviceLink? link)
    {
        Link = link;
        Notify(nameof(Link), nameof(LinkLabel), nameof(LinkGlyph));
    }

    internal void SetStatus(MirroringStatus value)
    {
        if (_status == value)
        {
            return;
        }
        _status = value;
        if (value.State != MirroringState.Connected && _preview != null)
        {
            _preview = null;
            StreamEpoch = 0;
            Notify(nameof(Preview), nameof(ShowPlaceholder));
        }
        Notify(nameof(IsOnline), nameof(StateLabel), nameof(ConnectionMessage));
    }

    internal void SetFrame(DeviceFrame frame)
    {
        var previous = _preview;
        if (!TryWriteFrame(frame, ref _preview))
            return;
        LastFrameIsHardware = frame.IsHardware;
        StreamEpoch = frame.StreamEpoch;
        DisplayedFrames++;
        if (previous != _preview)
            Notify(nameof(Preview), nameof(ShowPlaceholder));
    }

    internal static bool TryWriteFrame(DeviceFrame frame, ref WriteableBitmap? preview)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < (long)frame.Width * 4 ||
            frame.Pixels.LongLength < (long)frame.Stride * frame.Height)
        {
            return false;
        }
        if (preview == null || preview.PixelWidth != frame.Width || preview.PixelHeight != frame.Height)
        {
            preview = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
        }
        preview.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Stride, 0);
        return true;
    }
}

public sealed record Choice<T>(T Value, string Label);
public sealed class SettingRow(string label, IReadOnlyList<Choice<int>> choices) : ViewState
{
    private int _selectedValue;
    public string Label { get; } = label;
    public ObservableCollection<Choice<int>> Choices { get; } = new(choices);
    public int SelectedValue
    {
        get => _selectedValue;
        set => Update(ref _selectedValue, value);
    }

    internal void Choose(int value, Func<int, string> labelFor)
    {
        if (!Choices.Any(choice => choice.Value == value))
        {
            Choices.Add(new(value, labelFor(value)));
        }
        SelectedValue = value;
    }
}

public sealed class DeviceChoice(DeviceTile tile, bool isChecked) : ViewState
{
    private bool _isChecked = isChecked && tile.IsEnabled;
    public DeviceTile Tile { get; } = tile;
    public string Name => Tile.Name;
    public string LinkLabel => Tile.IsOnline ? Tile.LinkLabel : Tile.StateLabel;
    public string GroupLabel => Tile.Device?.Group is { Length: > 0 } group ? group : "未分组";
    public string StateLabel => Tile.StateLabel;
    public bool IsOnline => Tile.IsOnline;
    public bool CanSelect => Tile.IsEnabled;
    public string ConnectionLabel => Tile.Link != null ? Tile.LinkLabel : Tile.Device switch
    {
        { WiredEndpoint: not null, WifiEndpoint: not null } => "有线 / Wi-Fi",
        { WiredEndpoint: not null } => "有线",
        { WifiEndpoint: not null } => "Wi-Fi",
        _ => "—"
    };
    public bool IsChecked
    {
        get => _isChecked && CanSelect;
        set => Update(ref _isChecked, value && CanSelect);
    }

    internal void RefreshTile()
    {
        if (!CanSelect)
            IsChecked = false;
        Notify(nameof(Name), nameof(GroupLabel), nameof(LinkLabel), nameof(ConnectionLabel),
            nameof(StateLabel), nameof(IsOnline), nameof(CanSelect));
    }
}

public sealed record WallBatchAction(string Value, string Label, string Group, string Icon, string? Command = null);

public sealed record WorkflowPreviewStep(string Number, string Name, string Action, string Parameters, bool IsLast);

public sealed class WorkflowRelationEditor : ViewState
{
    private static readonly IReadOnlyList<Choice<string>> Kinds =
    [
        new("parent", "父节点"), new("ancestor", "祖先"), new("child", "直接子节点"), new("descendant", "后代"),
        new("sibling", "同级"), new("previousSibling", "前一个同级"), new("nextSibling", "后一个同级"),
        new("sameContainer", "同一容器"), new("above", "上方"), new("below", "下方")
    ];

    private readonly Action<WorkflowRelationEditor> _onChanged;
    private WorkflowRelation _relation;
    private string _depth;

    internal WorkflowRelationEditor(WorkflowRelation relation, Action<WorkflowRelationEditor> onChanged)
    {
        _relation = relation;
        _onChanged = onChanged;
        _depth = relation.Depth > 0 ? relation.Depth.ToString(CultureInfo.InvariantCulture) : "";
    }

    internal WorkflowRelation Value => _relation;
    public IReadOnlyList<Choice<string>> Choices => Kinds;
    public string Kind
    {
        get => _relation.Kind;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _relation.Kind)
                return;
            Set(_relation with { Kind = value, Container = UsesContainer(value) ? _relation.Container : null });
            Notify(nameof(ShowContainer));
        }
    }
    public bool ShowContainer => UsesContainer(Kind);
    public bool HasExtraAnchorFields => _relation.Selector.ResourceId != null || _relation.Selector.ContentDescription != null || _relation.Selector.ClassName != null;
    public bool HasContainerFields => _relation.Container != null;
    public string Depth
    {
        get => _depth;
        set
        {
            if (Update(ref _depth, value))
                Set(_relation with { Depth = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int depth) ? depth : 0 });
        }
    }
    public string Text { get => _relation.Selector.Text ?? ""; set => SetSelector(_relation.Selector with { Text = Optional(value) }); }
    public string ResourceId { get => _relation.Selector.ResourceId ?? ""; set => SetSelector(_relation.Selector with { ResourceId = Optional(value) }); }
    public string ClassName { get => _relation.Selector.ClassName ?? ""; set => SetSelector(_relation.Selector with { ClassName = Optional(value) }); }
    public string Description { get => _relation.Selector.ContentDescription ?? ""; set => SetSelector(_relation.Selector with { ContentDescription = Optional(value) }); }
    public string ContainerText { get => _relation.Container?.Text ?? ""; set => SetContainer((_relation.Container ?? new()) with { Text = Optional(value) }); }
    public string ContainerResourceId
    {
        get => _relation.Container?.ResourceId ?? "";
        set => SetContainer((_relation.Container ?? new()) with { ResourceId = Optional(value) });
    }
    public string ContainerClassName
    {
        get => _relation.Container?.ClassName ?? "";
        set => SetContainer((_relation.Container ?? new()) with { ClassName = Optional(value) });
    }
    public string ContainerDescription
    {
        get => _relation.Container?.ContentDescription ?? "";
        set => SetContainer((_relation.Container ?? new()) with { ContentDescription = Optional(value) });
    }

    private void SetSelector(ElementSelector selector) => Set(_relation with { Selector = selector });
    private void SetContainer(ElementSelector selector) => Set(_relation with { Container = selector == new ElementSelector() ? null : selector });

    private void Set(WorkflowRelation relation)
    {
        if (_relation == relation)
            return;
        _relation = relation;
        _onChanged(this);
    }

    private static bool UsesContainer(string kind) => kind is "sameContainer" or "above" or "below";
    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record WorkflowStepForm
{
    internal static WorkflowStepForm Empty { get; } = new() { WaitForTargetReady = true };

    internal string Action { get; init; } = "clickElement";
    internal string Name { get; init; } = "";
    internal string Value { get; init; } = "";
    internal string ResourceId { get; init; } = "";
    internal string ContentDescription { get; init; } = "";
    internal string ClassName { get; init; } = "";
    internal string ClickAnchorText { get; init; } = "";
    internal bool AllowClickableAncestor { get; init; }
    internal string InputLabel { get; init; } = "";
    internal ElementSelector? Scope { get; init; }
    internal WorkflowRelation[]? Relations { get; init; }
    internal bool UsesRelationLocator => (Scope != null || Relations is { Length: > 0 }) &&
        (Action is "waitElement" or "assertElement" or "clickElement" or "setText" || Action == "swipe" && SwipeMode == "container");
    internal string InputText { get; init; } = "";
    internal bool DismissKeyboardAfterInput { get; init; }
    internal ElementSelector? KeyboardDismissSelector { get; init; }
    internal bool WaitForTargetReady { get; init; }
    internal bool DisablePopupAutoDismiss { get; init; }
    internal string X { get; init; } = "0";
    internal string Y { get; init; } = "0";
    internal string ToX { get; init; } = "0";
    internal string ToY { get; init; } = "0";
    internal string Duration { get; init; } = "300";
    internal string Timeout { get; init; } = "5";
    internal string SwipeMode { get; init; } = "container";
    internal string SwipeDirection { get; init; } = "up";
    internal string SwipeDistance { get; init; } = "60";
    internal Point? TrajectoryStart { get; init; }
    internal Point? TrajectoryEnd { get; init; }

    internal static WorkflowStepForm FromStep(WorkflowStep step) => new()
    {
        Action = step.Action,
        Name = step.Name ?? "",
        Value = step.Value ?? "",
        ResourceId = step.ResourceId ?? "",
        ContentDescription = step.ContentDescription ?? "",
        ClassName = step.ClassName ?? "",
        ClickAnchorText = step.ClickAnchorText ?? "",
        AllowClickableAncestor = step.AllowClickableAncestor,
        InputLabel = step.InputLabel ?? "",
        Scope = step.Scope,
        Relations = step.Relations?.ToArray(),
        InputText = step.InputText ?? "",
        DismissKeyboardAfterInput = step.Action == "setText" && step.DismissKeyboardAfterInput,
        KeyboardDismissSelector = step.Action == "setText" ? step.KeyboardDismissSelector : null,
        WaitForTargetReady = step.WaitForTargetReady && (step.Action is "clickElement" or "setText" ||
            step.Action == "swipe" && step.RelativeSwipe == null && !string.IsNullOrWhiteSpace(step.SwipeDirection)),
        DisablePopupAutoDismiss = step.DisablePopupAutoDismiss,
        X = step.X.ToString(CultureInfo.InvariantCulture),
        Y = step.Y.ToString(CultureInfo.InvariantCulture),
        ToX = step.ToX.ToString(CultureInfo.InvariantCulture),
        ToY = step.ToY.ToString(CultureInfo.InvariantCulture),
        Duration = step.DurationMilliseconds.ToString(CultureInfo.InvariantCulture),
        Timeout = step.TimeoutSeconds.ToString(CultureInfo.InvariantCulture),
        SwipeMode = step.RelativeSwipe != null ? "trajectory" : string.IsNullOrEmpty(step.SwipeDirection)
            ? "absolute" : "container",
        SwipeDirection = string.IsNullOrEmpty(step.SwipeDirection) ? "up" : step.SwipeDirection,
        SwipeDistance = step.SwipeDistancePercent.ToString(CultureInfo.InvariantCulture),
        TrajectoryStart = step.RelativeSwipe is { } start ? new Point(start.X, start.Y) : null,
        TrajectoryEnd = step.RelativeSwipe is { } end ? new Point(end.ToX, end.ToY) : null
    };
}

public sealed class WorkflowStepRow : ViewState
{
    private readonly WorkflowStepForm _initialForm;
    private readonly WorkflowStep? _savedStep;
    private int _index;
    private string _label;
    private bool _isConfirmed;

    internal WorkflowStepRow(int index, WorkflowStepForm form, string label, bool confirmed, WorkflowStep? savedStep = null)
    {
        _index = index;
        _initialForm = form;
        _savedStep = savedStep;
        Form = form;
        _label = label;
        _isConfirmed = confirmed;
        AdvancedLocatorApplied = savedStep != null && form.UsesRelationLocator;
    }

    public int Index
    {
        get => _index;
        internal set
        {
            if (Update(ref _index, value))
                Notify(nameof(Number));
        }
    }

    public int Number => Index + 1;
    public string Label => _label;
    public bool IsConfirmed => _isConfirmed;
    // 空值允许保留从未联网验证的旧步骤和手动草稿。
    internal bool? ClickLocatorVerified { get; set; }
    internal bool? InputLocatorVerified { get; set; }
    internal bool AdvancedLocatorApplied { get; set; }
    internal bool IsEmptyDraft => !IsConfirmed && Form == WorkflowStepForm.Empty;
    internal WorkflowStep? UnchangedStep => Form == _initialForm ? _savedStep : null;
    internal WorkflowStepForm Form { get; private set; }

    internal void Change(WorkflowStepForm form, string label, bool confirmed)
    {
        Form = form;
        Update(ref _label, label, nameof(Label));
        Update(ref _isConfirmed, confirmed, nameof(IsConfirmed));
    }
}

public sealed record ElementRow(string Label, ElementNode? Node, List<ElementRow> Children);
public sealed record ElementProperty(string Label, string Value);
public sealed record ElementPropertyGroup(string Name, IReadOnlyList<ElementProperty> Properties);

public sealed class OperationRow(OperationResult value, string linkLabel)
{
    public string DeviceName => value.DeviceName;
    public string LinkLabel { get; } = linkLabel;
    public string Output => value.Output;
    public string OutputPreview => string.IsNullOrWhiteSpace(Output) ? "—" : Output.Split('\n', 2)[0].Trim();
    public string ExitCodeLabel => value.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string DurationLabel => $"{value.Duration.TotalMilliseconds:0} ms";
    public string StatusText => value.Status switch
    {
        OperationStatus.Succeeded => "已完成",
        OperationStatus.Unknown => "待核实",
        OperationStatus.Skipped => "已跳过",
        _ => "失败"
    };
    public Brush StatusBrush => value.Status switch
    {
        OperationStatus.Succeeded => Brushes.LightGreen,
        OperationStatus.Unknown => Brushes.Orange,
        OperationStatus.Skipped => Brushes.LightSlateGray,
        _ => Brushes.LightCoral
    };
}
