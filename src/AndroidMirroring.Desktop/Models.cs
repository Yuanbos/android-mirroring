namespace AndroidMirroring.Desktop;

public enum ConnectionKind { Wired, Wifi }
public enum MirroringState { Connecting, Connected, Disconnected, Error }
public enum MouseAction { Down, Up, Move }
public enum OperationStatus { Succeeded, Failed, Unknown, Skipped }

public sealed record DeviceEntry(
    string Id, string Name, string Group, string? WiredEndpoint, string? WifiEndpoint)
{
    public string Note { get; init; } = "";
    public bool IsEnabled { get; init; } = true;
}

public sealed record DeviceLink(string Endpoint, ConnectionKind Kind)
{
    public bool IsUsb => Endpoint.StartsWith("usb:", StringComparison.Ordinal);
    internal string AdbSerial => IsUsb ? Endpoint[4..] : Endpoint;
}
public sealed record DeviceFrame(int Width, int Height, int Stride, byte[] Pixels, bool IsHardware)
{
    internal long StreamEpoch { get; set; }
}
public sealed record MirroringStatus(MirroringState State, string? Message = null);

public sealed record RecordingProfile(int MaxSize, int MaxFps, int BitRate, bool EnableHardwareDecoding = true)
{
    public static RecordingProfile Preview { get; } = new(640, 10, 500_000);
    public static RecordingProfile DensePreview { get; } = new(360, 5, 250_000, EnableHardwareDecoding: false);
    public static RecordingProfile HighDefinition { get; } = new(1920, 30, 4_000_000);
}

public sealed record AppSettings
{
    public int PreviewMaxSize { get; init; } = 640;
    public int PreviewMaxFps { get; init; } = 10;
    public int PreviewBitRate { get; init; } = 500_000;
    public int HighDefinitionMaxSize { get; init; } = 1920;
    public int HighDefinitionMaxFps { get; init; } = 30;
    public int HighDefinitionBitRate { get; init; } = 4_000_000;
    public bool PreferWired { get; init; } = true;
    public bool AutoReconnect { get; init; } = true;
    public bool EnableHardwareDecoding { get; init; } = true;
    public bool UseSoftwarePreviewDecoding { get; init; }
    public int MaxConcurrency { get; init; } = 8;

    internal RecordingProfile GetPreviewProfile() =>
        new(PreviewMaxSize, PreviewMaxFps, PreviewBitRate, EnableHardwareDecoding && !UseSoftwarePreviewDecoding);
}

public sealed record AdbResult(int ExitCode, string Output, string Error);
public sealed record OperationOutcome(OperationStatus Status, string Output, int? ExitCode = null);
public sealed record OperationResult(string DeviceId, string DeviceName, OperationStatus Status,
    string Output, int? ExitCode, TimeSpan Duration);

public sealed record CommandTemplate(string Id, string Name, string Command)
{
    public bool ShowInDeviceWall { get; init; }
}

public sealed record WorkflowDefinition(string Id, string Name, List<WorkflowStep> Steps)
{
    public List<WorkflowPopupBinding> PopupBindings { get; init; } = [];
}

public sealed record WorkflowPopupBinding(string PackageName, string RuleSetId);

public sealed record WorkflowPopupRuleSet(string Id, string Name, string PackageName, List<WorkflowPopupRule> Rules);

public sealed record WorkflowPopupRule(string Id, string Name, ElementSelector Popup, ElementSelector? Dismiss,
    bool IsEnabled = true, ElementSelector? PopupAnchor = null);

public sealed record WorkflowStep(string Action, string Value = "", int TimeoutSeconds = 5, int X = 0,
    int Y = 0, int ToX = 0, int ToY = 0, int DurationMilliseconds = 300, string ResourceId = "",
    string ContentDescription = "", string InputText = "", string ClassName = "", string SwipeDirection = "",
    int SwipeDistancePercent = 60, WorkflowSwipeTrack? RelativeSwipe = null, string Name = "",
    string ClickAnchorText = "", bool AllowClickableAncestor = false, string InputLabel = "",
    ElementSelector? Scope = null, WorkflowRelation[]? Relations = null, bool DismissKeyboardAfterInput = false,
    ElementSelector? KeyboardDismissSelector = null, bool WaitForTargetReady = false, bool DisablePopupAutoDismiss = false);

public sealed record WorkflowRelation(string Kind, ElementSelector Selector, int Depth = 3, ElementSelector? Container = null);

public sealed record WorkflowSwipeTrack(double X, double Y, double ToX, double ToY);

public sealed record ElementBounds(int Left, int Top, int Right, int Bottom);
public sealed record ElementNode(string ResourceId, string Text, string ContentDescription, string ClassName,
    ElementBounds Bounds, bool Clickable, bool Editable, bool LongClickable, bool Scrollable, bool Enabled,
    int Index = -1, int ParentIndex = -1)
{
    public bool? VisibleToUser { get; init; }
    public bool? Focusable { get; init; }
    public bool? Focused { get; init; }
    public bool? AccessibilityFocused { get; init; }
    public bool? Selected { get; init; }
    public bool? Checkable { get; init; }
    public bool? Checked { get; init; }
    public bool? Password { get; init; }
    public bool? Sensitive { get; init; }
    public bool? LayoutOnly { get; init; }
    public int? ChildCount { get; init; }
    public int? ChildSlot { get; init; }
    public IReadOnlyList<int>? Path { get; init; }
    public string? HintText { get; init; }
    public string? InputLabel { get; init; }
    public int? InputType { get; init; }
    public int? MaxTextLength { get; init; }
    public int? DrawingOrder { get; init; }
    public string? StateDescription { get; init; }
    public bool? Heading { get; init; }
    public string? PaneTitle { get; init; }
    public string? TooltipText { get; init; }
    public string? ErrorText { get; init; }
    public double? RangeMin { get; init; }
    public double? RangeMax { get; init; }
    public double? RangeCurrent { get; init; }
    public int? CollectionRowCount { get; init; }
    public int? CollectionColumnCount { get; init; }
    public int? RowIndex { get; init; }
    public int? ColumnIndex { get; init; }
    public int? RowSpan { get; init; }
    public int? ColumnSpan { get; init; }
    public List<ElementAction>? Actions { get; init; }
}

public sealed record ElementAction(int Id, string? Label);

public sealed record ElementTree(string PackageName, int WindowId, bool Truncated, List<ElementNode> Nodes)
{
    public string? SnapshotId { get; init; }
    public int? NextCursor { get; init; }
    public long? Revision { get; init; }
    public IReadOnlyList<int>? ScopeRootPath { get; init; }
    public int UnreadableChildren { get; init; }
    public int DepthLimitedBranches { get; init; }
    public bool CaptureLimitReached { get; init; }
    public int? ScreenWidth { get; init; }
    public int? ScreenHeight { get; init; }
    public int? DisplayId { get; init; }
    public int? Rotation { get; init; }
    public long? CapturedAtUnixMs { get; init; }
    public bool? SupportsPointQuery { get; init; }
    public IReadOnlyList<int>? HitNodeIndices { get; init; }
    public IReadOnlyList<int>? WorkflowFrontHitIndices { get; init; }
    public bool? HitSearchComplete { get; init; }
    public IReadOnlyList<string>? WorkflowAnchorTexts { get; init; }
    public bool? SupportsWorkflowCandidateResolution { get; init; }
    public bool? SupportsInputLabel { get; init; }
    public int? CandidateIndex { get; init; }
    public int? CandidateCount { get; init; }
    public string? CandidateSnapshotId { get; init; }
    public int? NextCandidateCursor { get; init; }
    public bool? SupportsClickResolution { get; init; }
    public bool? SupportsElementResolution { get; init; }
    public int? MatchedCount { get; init; }
    public int? ScopeMatchCount { get; init; }
    public int? EligibleCount { get; init; }
    public int? ClickableCount { get; init; }
    public int? AnchorMatchCount { get; init; }
    public string? ReadyTargetKey { get; init; }
    public bool UsedClickableAncestor { get; init; }
    public bool CanUseClickableAncestor { get; init; }
}

public sealed record ElementWindow(int WindowId, int DisplayId, int Type, int Layer, string? Title,
    string? PackageName, bool Active, bool Focused, ElementBounds? Bounds)
{
    public string Label => $"{(Active ? "当前 · " : "")}{Type switch
    {
        1 => "应用", 2 => "输入法", 3 => "系统", 4 => "无障碍浮层", 5 => "分屏", _ => "窗口"
    }} · {(!string.IsNullOrWhiteSpace(Title) ? Title : PackageName ?? $"窗口 {WindowId}")} · 屏幕 {DisplayId}";
}

public sealed record ElementSelector(string? ResourceId = null, string? Text = null, string? ContentDescription = null,
    string? ClassName = null, ElementBounds? Bounds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? InputLabel = null);

internal sealed record WorkflowLocatorCandidate(ElementSelector Selector, string? AnchorText);

public sealed record InstalledLauncherApp(string PackageName, string Label);
