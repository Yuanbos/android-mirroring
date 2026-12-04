using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Imaging;

namespace AndroidMirroring.Desktop;

public sealed partial class MainWindowViewModel
{
    private const string WorkflowPhoneBusyFeedback = "手机操作正在完成，请稍后点选元素。";
    private DeviceTile? _workflowDevice;
    private bool _workflowDevicePageVisible;
    private bool _workflowDeviceActionBusy;
    private long _workflowInteractionVersion;
    private CancellationTokenSource? _workflowQueuedAction;
    private bool _workflowAgentUpdate;
    private bool _workflowAgentInstallRecommended;
    private DeviceLink? _workflowAgentVersionLink;
    private CancellationTokenSource? _workflowAgentVersionRequest;
    private Task? _workflowAgentVersionTask;
    private ElementAgentVersionCheck? _workflowAgentVersion;
    private string _workflowAgentVersionStatus = "";
    private CancellationTokenSource? _workflowCaptureRequest;
    private string _workflowCaptureMode = "element";
    private string _workflowCaptureFeedback = "";
    private string _workflowMatchFeedback = "";
    private long _workflowCaptureEpoch;
    private (BitmapSource? Preview, long Epoch) _workflowDisplayContext;
    private (double Width, double Height) _workflowPickSize;
    private (string Package, int Window, int? Display, int? Rotation) _workflowPickedWindow;
    private (ElementSelector Selector, IReadOnlyList<int> Path)? _workflowScopeHint;
    private Point? _workflowPickPoint;
    private ElementNode? _workflowPointNode;
    private IReadOnlyList<ElementNode> _workflowCandidates = [];
    private IReadOnlyList<string> _workflowAnchorTexts = [];
    private int _workflowCandidateIndex;
    private bool _workflowClickableAncestorAvailable;

    public IReadOnlyList<DeviceTile> WorkflowDevices => GetOrderedWallTiles().Where(tile => tile.IsEnabled).ToArray();
    public DeviceTile? WorkflowDevice => _workflowDevice;
    public BitmapSource? WorkflowDisplayPreview => _workflowDevicePageVisible
        ? DetailPreviewFor(_workflowDevice)?.Preview ?? _workflowDevice?.Preview : null;
    internal long WorkflowDisplayEpoch => !_workflowDevicePageVisible ? 0
        : DetailPreviewFor(_workflowDevice) is { Preview: not null } detail ? detail.PreviewEpoch : _workflowDevice?.StreamEpoch ?? 0;
    public string WorkflowDisplayStatus => !_workflowDevicePageVisible || _workflowDevice == null ? ""
        : DetailPreviewFor(_workflowDevice) switch
        {
            { Preview: not null } => "高帧率预览",
            { Finished: false, WaitingForWall: false } => "高帧率加载中",
            _ when _workflowDevice.Preview != null => "普通预览",
            _ => _workflowDevice.StateLabel
        };
    public string WorkflowCaptureMode => _workflowCaptureMode;
    public string WorkflowCaptureFeedback => _workflowCaptureFeedback;
    public string WorkflowMatchFeedback => _workflowMatchFeedback;
    public bool WorkflowLocatorHasConflict { get; private set; }
    public string WorkflowLocatorOutcome { get; private set; } = "待核验";
    public bool WorkflowLocatorCanApply { get; private set; }
    public bool WorkflowClickLocatorIsVerified { get; private set; }
    public bool CanUseWorkflowClickableAncestor => IsWorkflowClickStep &&
        (_workflowClickableAncestorAvailable || StepForm.AllowClickableAncestor);
    public string WorkflowClickableAncestorButtonText => StepForm.AllowClickableAncestor
        ? "取消使用父节点" : "使用可点击父节点";
    public ElementNode? WorkflowPickedElement { get; private set; }
    public ElementNode? WorkflowPointElement => _workflowPointNode;
    public Rect WorkflowPointHighlight { get; private set; } = Rect.Empty;
    public int WorkflowPointCandidateCount { get; private set; }
    public Rect WorkflowElementHighlight { get; private set; } = Rect.Empty;
    public Point? WorkflowGestureStart { get; private set; }
    public Point? WorkflowGestureEnd { get; private set; }
    public bool CanCycleWorkflowElement => _workflowCandidates.Count > 1 && !_workflowDeviceActionBusy;
    public string WorkflowElementAgentVersionStatus => _workflowAgentVersionStatus;
    public bool CanInstallWorkflowElementAgent => _workflowDevicePageVisible && _workflowCaptureMode == "element" &&
        !_workflowDeviceActionBusy && _workflowAgentVersion?.State != ElementAgentVersionState.Newer &&
        (_workflowAgentInstallRecommended ||
            _workflowAgentVersion?.State is ElementAgentVersionState.Missing or ElementAgentVersionState.UpdateAvailable);
    private bool ShouldUpdateWorkflowAgent => _workflowAgentVersion?.State switch
    {
        ElementAgentVersionState.UpdateAvailable => true,
        ElementAgentVersionState.Missing => false,
        _ => _workflowAgentUpdate
    };
    public string WorkflowElementAgentInstallLabel => ShouldUpdateWorkflowAgent ? "更新元素服务" : "安装元素服务";
    public IReadOnlyList<InstalledLauncherApp> WorkflowAppChoices { get; private set; } = [];
    public bool CanChooseWorkflowApp => WorkflowAppChoices.Count > 1;
    public bool CanTryWorkflowSwipe => _workflowDevicePageVisible && !_workflowDeviceActionBusy &&
        StepAction == "swipe" && _workflowDevice is { IsOnline: true, Link: not null };

    public void SetWorkflowDevicePageVisible(bool visible)
    {
        if (_workflowDevicePageVisible == visible)
            return;
        _workflowDevicePageVisible = visible;
        if (visible)
        {
            if (_workflowDevice?.Device is { } device && (!_devices.ContainsKey(device.Id) || !_workflowDevice.IsEnabled))
                _ = SelectWorkflowDeviceAsync(null);
            Notify(nameof(WorkflowDevices), nameof(CanTryWorkflowSwipe));
        }
        else
        {
            ResetWorkflowCapture();
        }
        BeginWorkflowAgentVersionCheck();
        UpdateDetailPreview();
        NotifyWorkflowDisplay();
    }

    public async Task SelectWorkflowDeviceAsync(DeviceTile? tile)
    {
        if (tile != null && (tile.Device is not { IsEnabled: true } device || _devices.GetValueOrDefault(device.Id) != tile))
            return;
        if (_workflowDevice != tile)
        {
            if (_workflowDevice != null)
                _workflowDevice.PropertyChanged -= WorkflowDeviceChanged;
            _workflowDevice = tile;
            if (tile != null)
                tile.PropertyChanged += WorkflowDeviceChanged;
            _workflowCaptureEpoch = tile?.StreamEpoch ?? 0;
            ResetWorkflowCapture();
            BeginWorkflowAgentVersionCheck(force: true);
            Notify(nameof(WorkflowDevice), nameof(CanTryWorkflowSwipe));
            UpdateDetailPreview();
            NotifyWorkflowDisplay();
        }
        if (_workflowDevicePageVisible && tile is { IsOnline: false, IsConnecting: false })
            await ConnectTileAsync(tile, null, false);
    }

    public Task ReconnectWorkflowDeviceAsync()
    {
        if (!_workflowDevicePageVisible)
            return Task.CompletedTask;
        if (_workflowDevice is { IsOnline: false, IsConnecting: false } tile)
            return ConnectTileAsync(tile, null, false);
        if (_workflowDevice is { IsOnline: true })
            BeginWorkflowAgentVersionCheck(force: true);
        return _workflowAgentVersionTask ?? Task.CompletedTask;
    }

    public void SetWorkflowCaptureMode(string mode)
    {
        if (mode is not ("element" or "control" or "trajectory") || mode == "trajectory" && StepAction != "swipe")
            return;
        if (mode == "trajectory" && !WorkflowUsesTrajectory)
            StepSwipeMode = "trajectory";
        if (Update(ref _workflowCaptureMode, mode, nameof(WorkflowCaptureMode)))
        {
            ClearWorkflowSelection(keepGesture: true);
            if (mode == "element")
                BeginWorkflowAgentVersionCheck();
            SetWorkflowCaptureFeedback("");
        }
    }

    private bool CanReadWorkflowElement()
    {
        if (_workflowCaptureMode != "element")
        {
            SetWorkflowCaptureFeedback("请切换到「点选元素」后再采集或验证。");
            return false;
        }
        if (_workflowDeviceActionBusy)
        {
            SetWorkflowCaptureFeedback(WorkflowPhoneBusyFeedback);
            return false;
        }
        return true;
    }

    public async Task PickWorkflowElementAsync(Point point)
    {
        if (!CanReadWorkflowElement() || !IsWorkflowPoint(point) || !TryGetWorkflowPreview(out var tile, out var link))
            return;
        if (!HasWorkflowStep)
        {
            SetWorkflowCaptureFeedback("请先新建或选择一个步骤。");
            return;
        }
        if (!IsElementStep && StepAction != "openApp")
        {
            SetWorkflowCaptureFeedback(StepAction == "swipe" ? "请选择按区域滑动，或切换到轨迹采集。"
                : "当前动作使用右侧参数，元素采集适用于点击、输入、等待和容器滑动。");
            return;
        }

        ClearWorkflowSelection();
        InvalidateAppliedWorkflowLocator();
        if (IsWorkflowClickStep)
            ActiveStep!.ClickLocatorVerified = false;
        if (IsInputStep)
            ActiveStep!.InputLocatorVerified = false;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workflowCaptureRequest = request;
        long epoch = WorkflowDisplayEpoch;
        var frame = WorkflowDisplayPreview;
        bool captureApp = StepAction == "openApp";
        string initialAppPackage = captureApp ? StepValue : "";
        SetWorkflowCaptureFeedback(captureApp ? "正在识别选中的应用图标…" : "正在读取选中位置…");
        try
        {
            if (!await WaitForWorkflowAgentVersionAsync(tile, link, request, frame, epoch))
                return;
            await using var session = await _services.Elements.OpenSessionAsync(link, request.Token);
            var tree = await _services.Elements.GetElementsAtPointAsync(link, point.X, point.Y, request.Token, !captureApp, session);
            if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch))
                return;
            var geometry = ReadWorkflowElementGeometry(tree, tile);
            if (tree.HitSearchComplete != true || !captureApp && tree.Truncated && tree.WorkflowFrontHitIndices == null ||
                geometry.Width <= 0 || geometry.Height <= 0)
            {
                SetWorkflowLocatorOutcome("核验未完成");
                SetWorkflowCaptureFeedback("无法核对当前画面，请等画面稳定后重新点选。");
                return;
            }
            double x = point.X * geometry.Width, y = point.Y * geometry.Height;
            if (captureApp)
            {
                var apps = await _services.Elements.GetLauncherAppsAsync(link, tree, request.Token, session);
                if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch))
                {
                    if (StepValue == initialAppPackage)
                        UseWorkflowLauncherIcon(tree, apps, geometry, x, y);
                    else
                        SetWorkflowCaptureFeedback("已保留手动填写的应用包名。");
                }
                return;
            }
            var indexed = tree.Nodes.Where(node => node.Index >= 0)
                .GroupBy(node => node.Index).ToDictionary(group => group.Key, group => group.First());
            var rawHits = (tree.HitNodeIndices ?? []).Select(index => indexed.GetValueOrDefault(index))
                .OfType<ElementNode>().Where(node => WorkflowPointContains(node, x, y)).ToArray();
            var frontHits = (tree.WorkflowFrontHitIndices ?? tree.HitNodeIndices ?? []).Select(index => indexed.GetValueOrDefault(index))
                .OfType<ElementNode>().Where(node => WorkflowPointContains(node, x, y)).ToArray();
            var pointNode = frontHits.FirstOrDefault() ?? rawHits.FirstOrDefault();
            _workflowPointNode = pointNode is { } hitNode ? VisibleWorkflowProperties(hitNode) : null;
            WorkflowPointHighlight = pointNode == null ? Rect.Empty : WorkflowHighlightBounds(pointNode.Bounds, geometry);
            WorkflowPointCandidateCount = rawHits.Length;
            Notify(nameof(WorkflowPointElement), nameof(WorkflowPointHighlight), nameof(CanAddPickedWorkflowRelation),
                nameof(WorkflowPointCandidateCount));
            var hits = frontHits;
            bool input = IsInputStep;
            bool scroll = WorkflowUsesScrollableContainer;
            if (scroll || StepAction is "clickElement" or "setText")
            {
                // 保留原始点选证据，只沿可信前景分支推荐可操作目标。
                hits = hits.Select(hit =>
                {
                    for (int remaining = indexed.Count; remaining > 0 && hit.ParentIndex >= 0; remaining--)
                    {
                        const int clickAction = 16;
                        bool actionAvailable = scroll ? hit.Scrollable : input
                            ? WorkflowRunner.CanSetText(hit)
                            : !hit.Scrollable && (hit.Clickable || hit.Actions?.Any(action => action.Id == clickAction) == true);
                        if (actionAvailable && WorkflowContains(hit, x, y))
                            return hit;
                        if (!indexed.TryGetValue(hit.ParentIndex, out var parent) || parent == hit)
                            break;
                        hit = parent;
                    }
                    return null;
                }).OfType<ElementNode>().Distinct().ToArray();
            }
            if (hits.Length == 0)
            {
                if (input && pointNode is { Password: not true, Sensitive: not true } marker &&
                    !WorkflowRunner.HasRelatedLocator(WorkflowLocatorDraft()))
                {
                    var label = WorkflowOptional(marker.Text) ?? WorkflowOptional(marker.ContentDescription);
                    if (tree.SupportsInputLabel == true && label is { Length: <= 512 } &&
                        indexed.TryGetValue(marker.ParentIndex, out var container) &&
                        container is { Clickable: true, Scrollable: false, Bounds: { } field } &&
                        WorkflowContains(container, x, y))
                    {
                        var draft = WorkflowLocatorDraft();
                        var selector = new ElementSelector(InputLabel: label);
                        var result = await _services.Elements.ResolveElementAsync(link, selector, "setText", request.Token,
                            (tree.PackageName, tree.WindowId), session);
                        if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch) || draft != WorkflowLocatorDraft())
                            return;
                        // 标题附近的输入框必须在点选字段容器内，避免匹配到其他字段。
                        if (!result.Truncated && result.MatchedCount == 1 && result.Nodes[0].Bounds is { } edit &&
                            field.Left <= edit.Left && field.Top <= edit.Top && field.Right >= edit.Right && field.Bottom >= edit.Bottom &&
                            (tree.DisplayId, tree.Rotation, geometry) ==
                            (result.DisplayId, result.Rotation, ReadWorkflowElementGeometry(result, tile)))
                        {
                            SetWorkflowTarget(result.Nodes[0], result, geometry);
                            ApplyWorkflowLocator(selector, null);
                            ShowWorkflowElementResolution(result, geometry, null);
                            SetWorkflowCaptureFeedback("已高亮标题关联的输入框。");
                            return;
                        }
                    }
                    SetWorkflowLocatorOutcome("状态不符");
                    SetWorkflowLocatorConflict("此处尚未找到可输入控件。先切到「操作手机」点开输入框，再切回「点选元素」。");
                    SetWorkflowCaptureFeedback(WorkflowMatchFeedback);
                    return;
                }
                if (input)
                    SetWorkflowLocatorConflict("未点中可输入控件，请重新点选。");
                SetWorkflowLocatorOutcome(pointNode == null ? "零匹配" : "状态不符");
                SetWorkflowCaptureFeedback(scroll ? "此处没有可读取的滚动区域，可使用轨迹采集。" : StepAction switch
                {
                    "clickElement" => "这个位置的前景区域没有可点击元素。",
                    "setText" => "这个位置的前景区域没有可输入元素。",
                    _ => "此处没有可读取的元素。"
                });
                return;
            }

            _workflowPickSize = geometry;
            _workflowPickedWindow = (tree.PackageName, tree.WindowId, tree.DisplayId, tree.Rotation);
            _workflowTargetSnapshot = tree;
            _workflowPickPoint = point;
            _workflowCandidates = hits;
            _workflowAnchorTexts = tree.WorkflowAnchorTexts ?? [];
            _workflowCandidateIndex = 0;
            for (var parentIndex = hits[0].ParentIndex; indexed.TryGetValue(parentIndex, out var current) &&
                current.ParentIndex < parentIndex; parentIndex = current.ParentIndex)
            {
                if (WorkflowOptional(current.ResourceId) is { Length: <= 512 } id && current.Path is { } path)
                {
                    var scope = (new ElementSelector(ResourceId: id, ClassName: WorkflowOptional(current.ClassName)), path);
                    _workflowScopeHint ??= scope;
                    if (current.Scrollable || current.CollectionRowCount.HasValue || current.CollectionColumnCount.HasValue)
                    {
                        _workflowScopeHint = scope;
                        break;
                    }
                }
            }
            await UseWorkflowCandidateAsync(tile, link, frame, epoch, request, session);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidOperationException error) when (error.Message.StartsWith("[NOT_LAUNCHER]", StringComparison.Ordinal))
        {
            if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch))
                SetWorkflowCaptureFeedback("请先切到手机桌面或应用抽屉，再点选应用图标。");
        }
        catch (Exception error)
        {
            if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch))
                await ExplainWorkflowCaptureErrorAsync(link, error, request);
        }
        finally
        {
            if (_workflowCaptureRequest == request)
                _workflowCaptureRequest = null;
        }
    }

    public void ApplyWorkflowAppChoice(InstalledLauncherApp choice)
    {
        if (!_workflowDevicePageVisible || StepAction != "openApp" || !WorkflowAppChoices.Contains(choice))
            return;
        WorkflowAppChoices = [];
        Notify(nameof(WorkflowAppChoices), nameof(CanChooseWorkflowApp));
        StepValue = choice.PackageName;
        SetWorkflowCaptureFeedback($"已填入「{choice.Label}」的应用包名。");
    }

    private void UseWorkflowLauncherIcon(ElementTree tree, IReadOnlyList<InstalledLauncherApp> apps,
        (double Width, double Height) geometry, double x, double y)
    {
        var (icon, matchingApps) = FindWorkflowLauncherAppMatches(tree, apps, x, y);
        if (icon == null || matchingApps.Count == 0)
        {
            SetWorkflowCaptureFeedback("没有找到与此图标匹配的应用。请点选带名称的应用图标，或手动填写包名。");
            return;
        }

        HighlightWorkflowElement(icon, geometry);
        WorkflowAppChoices = matchingApps;
        if (matchingApps.Count == 1)
            ApplyWorkflowAppChoice(matchingApps[0]);
        else
        {
            Notify(nameof(WorkflowAppChoices), nameof(CanChooseWorkflowApp));
            SetWorkflowCaptureFeedback("此图标对应多个应用，请按包名选择。");
        }
    }

    internal static (ElementNode? Icon, IReadOnlyList<InstalledLauncherApp> Apps) FindWorkflowLauncherAppMatches(
        ElementTree tree, IReadOnlyList<InstalledLauncherApp> apps, double x, double y)
    {
        if (tree.HitSearchComplete != true)
            return (null, []);
        var indexed = tree.Nodes.Where(node => node.Index >= 0)
            .GroupBy(node => node.Index).ToDictionary(group => group.Key, group => group.First());
        foreach (int hitIndex in tree.HitNodeIndices ?? [])
        {
            if (!indexed.TryGetValue(hitIndex, out var hit) || !WorkflowContains(hit, x, y))
                continue;
            // 图标的名称有时出现在内部文本节点，沿命中分支找到最近可点击的图标。
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var node = hit;
            for (int remaining = indexed.Count; remaining > 0; remaining--)
            {
                if (!WorkflowContains(node, x, y) || node.Scrollable || node.Editable || node.Password == true ||
                    node.ResourceId?.Contains("folder", StringComparison.OrdinalIgnoreCase) == true ||
                    node.ClassName?.Contains("folder", StringComparison.OrdinalIgnoreCase) == true)
                    break;
                if (WorkflowOptional(node.Text?.Trim()) is { } text)
                    labels.Add(text);
                if (WorkflowOptional(node.ContentDescription?.Trim()) is { } description)
                    labels.Add(description);
                if (node.Clickable && node.ParentIndex >= 0)
                {
                    if (labels.Count == 0)
                        break;
                    var matched = apps.Where(app => app != null && app.Label != null && app.PackageName != null &&
                        labels.Contains(app.Label.Trim()) && app.PackageName != tree.PackageName &&
                        WorkflowRunner.IsAppPackageName(app.PackageName))
                        .DistinctBy(app => app.PackageName, StringComparer.Ordinal).ToArray();
                    return (node, matched);
                }
                if (!indexed.TryGetValue(node.ParentIndex, out var parent))
                    break;
                node = parent;
            }
        }
        return (null, []);
    }

    public async Task CycleWorkflowElementAsync()
    {
        if (!CanReadWorkflowElement() || !CanCycleWorkflowElement || !TryGetWorkflowPreview(out var tile, out var link))
            return;
        _workflowCaptureRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workflowCaptureRequest = request;
        _workflowCandidateIndex = (_workflowCandidateIndex + 1) % _workflowCandidates.Count;
        _workflowExplicitTarget = null;
        var frame = WorkflowDisplayPreview;
        var epoch = WorkflowDisplayEpoch;
        try
        {
            if (!await WaitForWorkflowAgentVersionAsync(tile, link, request, frame, epoch))
                return;
            await using var session = await _services.Elements.OpenSessionAsync(link, request.Token);
            await UseWorkflowCandidateAsync(tile, link, frame, epoch, request, session);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch))
                await ExplainWorkflowCaptureErrorAsync(link, error, request);
        }
        finally
        {
            if (_workflowCaptureRequest == request)
                _workflowCaptureRequest = null;
        }
    }

    private async Task UseWorkflowCandidateAsync(DeviceTile tile, DeviceLink link, object? frame, long epoch,
        CancellationTokenSource request, ElementClient.ElementSession session)
    {
        if (IsWorkflowClickStep)
            ActiveStep!.ClickLocatorVerified = false;
        ResetWorkflowLocatorFeedback();
        Notify(nameof(CanUsePickedWorkflowScope));
        var node = _workflowCandidates[_workflowCandidateIndex];
        var properties = HighlightWorkflowElement(node, _workflowPickSize);
        var draft = WorkflowLocatorDraft();
        bool click = IsWorkflowClickStep;
        var window = (_workflowPickedWindow.Package, _workflowPickedWindow.Window);
        SetWorkflowCaptureFeedback(_workflowCandidates.Count == 1 ? "已高亮点中的元素。"
            : $"点位候选 {_workflowCandidateIndex + 1} / {_workflowCandidates.Count}，可切换同一分支的控件。");
        SetWorkflowLocatorConflict("正在核对定位条件…");
        SetWorkflowLocatorOutcome("正在核验");

        WorkflowRelation? relation = null;
        if (click && session.SupportsRelatedLocators &&
            _workflowPointNode is { Password: not true, Sensitive: not true, Editable: false } anchor)
        {
            var anchorSelector = WorkflowAnchorProperties(anchor, automatic: true);
            if (anchorSelector.Text != null || anchorSelector.ResourceId != null || anchorSelector.ContentDescription != null)
                relation = WorkflowDescendant(anchor, node, anchorSelector);
        }

        bool hasDraft = WorkflowRunner.HasRelatedLocator(draft);
        if (hasDraft || relation != null)
        {
            if (relation != null)
            {
                if (draft.Relations is { Length: > 0 })
                    FillMatchingWorkflowAnchor(relation);
                else
                {
                    var selector = hasDraft && WorkflowRunner.HasElementSelector(draft) ? WorkflowRunner.SelectorFor(draft)
                        : new ElementSelector(ResourceId: WorkflowOptional(node.ResourceId), ClassName: WorkflowOptional(node.ClassName));
                    ApplyWorkflowLocator(selector, null, draft.Scope ?? PickedWorkflowScope, [relation]);
                }
            }
            SetWorkflowLocatorOutcome("正在核验");
            await VerifyWorkflowRelationsAsync(tile, link, frame, epoch, request, WorkflowLocatorDraft(), node, session);
            return;
        }

        var pointLabel = _workflowPointNode is { Password: not true, Sensitive: not true } marker && marker != node
            ? WorkflowOptional(marker.Text) ?? WorkflowOptional(marker.ContentDescription) ?? "" : "";
        if (pointLabel == properties.Text || pointLabel == properties.ContentDescription)
            pointLabel = "";
        var anchors = click ? new[] { draft.ClickAnchorText, pointLabel }.Concat(_workflowAnchorTexts)
            .Where(value => value.Length <= 512 && !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Take(3).ToArray() : [];
        var selectors = WorkflowSelectorOptions(properties, anchors.Length > 0, draft.Action == "setText");
        var options = anchors.Length == 0
            ? selectors.Select(selector => (Selector: selector, Anchor: (string?)null))
            : selectors.SelectMany(selector => anchors.Select(anchor => (Selector: selector, Anchor: (string?)anchor))).Take(4);
        if (anchors.Length > 0 && draft.ClickAnchorText.Length == 0 && selectors.LastOrDefault() is { } specific &&
            (specific.Text != null || specific.ContentDescription != null))
            options = options.Append((specific, null));
        var candidates = options.Select(option => new WorkflowLocatorCandidate(option.Selector, option.Anchor)).ToArray();
        if (candidates.Length > 0)
        {
            var result = await _services.Elements.ResolveWorkflowCandidatesAsync(link, session, window, node, draft.Action, candidates, request.Token);
            var candidate = result.CandidateIndex is >= 0 ? candidates[result.CandidateIndex.Value] : null;
            if (ApplyIfVerified(result, candidate))
                return;
        }
        var previewSelector = WorkflowRunner.HasElementSelector(draft) ? WorkflowRunner.SelectorFor(draft) :
            selectors.FirstOrDefault() ?? WorkflowTargetProperties(node);
        if (session.SupportsLocatorCandidatePreview && HasWorkflowSelectorFields(previewSelector))
        {
            var tree = click
                ? await _services.Elements.ResolveClickAsync(link, previewSelector, WorkflowOptional(draft.ClickAnchorText),
                    draft.AllowClickableAncestor, request.Token, window, session, previewCandidates: true)
                : await _services.Elements.ResolveElementAsync(link, previewSelector, draft.Action, request.Token,
                    window, session, previewCandidates: true);
            if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch) || draft != WorkflowLocatorDraft())
                return;
            if ((click ? tree.ClickableCount : tree.MatchedCount) > 1)
            {
                var size = ReadWorkflowElementGeometry(tree, tile);
                if (click)
                    ShowWorkflowClickResolution(tree, size, node);
                else
                    ShowWorkflowElementResolution(tree, size, node);
                return;
            }
        }
        SetWorkflowLocatorConflict(selectors.Length == 0 ? "目标缺少稳定的定位属性，请补充定位条件。"
            : click ? "只能确认点位，尚无法唯一定位同一控件。请补充同行标题或其他条件。"
            : "只能确认点位，尚无法唯一定位同一控件。请补充定位条件。");
        SetWorkflowLocatorOutcome("待核验");

        bool ApplyIfVerified(ElementTree result, WorkflowLocatorCandidate? candidate)
        {
            if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch) || draft != WorkflowLocatorDraft())
                return true;
            var size = ReadWorkflowElementGeometry(result, tile);
            if (!IsSameWorkflowWindow(result, size))
            {
                SetWorkflowLocatorOutcome("画面已变化");
                SetWorkflowLocatorConflict("窗口、方向或画面尺寸已变化，请重新点选。");
                return true;
            }
            if (result.Truncated)
            {
                SetWorkflowLocatorOutcome("核验未完成");
                SetWorkflowLocatorConflict("手机端未完成定位核验，请重新点选或补充条件。");
                return true;
            }
            bool unique = click ? result.ClickableCount == 1 && (candidate?.AnchorText == null || result.AnchorMatchCount == 1)
                : result.MatchedCount == 1;
            if (candidate == null || !unique || result.Nodes.Count != 1 ||
                !IsSameWorkflowLocatorTarget(node, result.Nodes[0], draft.Action == "setText", allowMissingPath: !session.SupportsLocatorCandidatePreview))
                return false;

            if (result.Nodes[0].Path == null && node.Path != null)
                result = result with { Nodes = [result.Nodes[0] with { Path = node.Path, ChildSlot = node.ChildSlot }] };
            ApplyWorkflowLocator(candidate.Selector, candidate.AnchorText);
            if (click)
                ShowWorkflowClickResolution(result, size, node);
            else
                ShowWorkflowElementResolution(result, size, node);
            return true;
        }
    }

    private static ElementSelector WorkflowAnchorProperties(ElementNode node, bool automatic = false)
    {
        // 行情数值和输入内容不会进入自动规则，其他已暴露的节点属性一起参与匹配。
        return new(AnchorField(node.ResourceId),
            node.Editable ? null : AnchorField(node.Text, automatic),
            node.Editable ? null : AnchorField(node.ContentDescription, automatic),
            AnchorField(node.ClassName));

        static string? AnchorField(string? value, bool requireLetter = false) =>
            value is { Length: <= 512 } && !string.IsNullOrWhiteSpace(value) && (!requireLetter || value.Any(char.IsLetter))
                ? value : null;
    }

    private static WorkflowRelation? WorkflowDescendant(ElementNode anchor, ElementNode target, ElementSelector selector) =>
        anchor.Path is { } anchorPath && target.Path is { } targetPath &&
        anchorPath.Count - targetPath.Count is >= 1 and <= 8 && anchorPath.Take(targetPath.Count).SequenceEqual(targetPath)
            ? new(anchorPath.Count == targetPath.Count + 1 ? "child" : "descendant", selector, anchorPath.Count - targetPath.Count)
            : null;

    private ElementSelector? PickedWorkflowScope => _workflowScopeHint is { } hint && WorkflowExpectedTarget?.Path is { } path &&
        path.Count > hint.Path.Count && path.Take(hint.Path.Count).SequenceEqual(hint.Path) ? hint.Selector : null;

    private static ElementSelector[] WorkflowSelectorOptions(ElementNode node, bool hasAnchor, bool input)
    {
        var fields = new ElementSelector(WorkflowOptional(node.ResourceId.Trim()), WorkflowOptional(node.Text.Trim()),
            WorkflowOptional(node.ContentDescription.Trim()), WorkflowOptional(node.ClassName.Trim()));
        if (input)
        {
            if (WorkflowOptional(node.InputLabel) is { Length: <= 512 } inputLabel)
                return [new(ResourceId: fields.ResourceId, ClassName: fields.ClassName, InputLabel: inputLabel)];
            fields = fields with { Text = null };
        }
        ElementSelector? primary = fields.ResourceId != null ? new(ResourceId: fields.ResourceId)
            : fields.ContentDescription != null ? new(ContentDescription: fields.ContentDescription)
            : fields.Text != null ? new(Text: fields.Text) : hasAnchor && fields.ClassName != null ? new(ClassName: fields.ClassName) : null;
        if (primary == null)
            return [];
        var enriched = fields.ContentDescription != null
            ? primary with { ContentDescription = fields.ContentDescription }
            : primary with { Text = fields.Text };
        return new[] { primary, enriched, fields }.Distinct().ToArray();
    }

    private bool IsSameWorkflowWindow(ElementTree tree, (double Width, double Height) size) =>
        _workflowPickedWindow == (tree.PackageName, tree.WindowId, tree.DisplayId, tree.Rotation) && size == _workflowPickSize;

    private static bool IsSameWorkflowTarget(ElementNode expected, ElementNode actual, bool input = false) =>
        expected.Bounds == actual.Bounds && expected.ResourceId == actual.ResourceId && expected.ClassName == actual.ClassName &&
        (input && expected.Editable ? expected.InputLabel == actual.InputLabel : expected.Text == actual.Text) &&
        expected.ContentDescription == actual.ContentDescription;

    private static bool IsSameWorkflowLocatorTarget(ElementNode expected, ElementNode actual, bool input = false, bool allowMissingPath = false) =>
        IsSameWorkflowTarget(expected, actual, input) &&
        (expected.Path is not { } path || (actual.Path is { } actualPath ? path.SequenceEqual(actualPath) : allowMissingPath));

    private ElementNode? CurrentWorkflowPick => _workflowPickPoint != null && _workflowCandidateIndex < _workflowCandidates.Count
        ? _workflowCandidates[_workflowCandidateIndex] : null;

    private void SetWorkflowLocatorConflict(string feedback)
    {
        WorkflowLocatorHasConflict = true;
        if (WorkflowLocatorCanApply)
            SetWorkflowLocatorOutcome(WorkflowLocatorOutcome);
        Notify(nameof(WorkflowLocatorHasConflict));
        SetWorkflowMatchFeedback(feedback);
    }

    private ElementNode HighlightWorkflowElement(ElementNode node, (double Width, double Height) geometry)
    {
        WorkflowElementHighlight = WorkflowHighlightBounds(node.Bounds, geometry);
        var properties = VisibleWorkflowProperties(node);
        WorkflowPickedElement = properties;
        Notify(nameof(WorkflowPickedElement), nameof(WorkflowElementHighlight), nameof(CanCycleWorkflowElement));
        return properties;
    }

    private static Rect WorkflowHighlightBounds(ElementBounds bounds, (double Width, double Height) size)
    {
        var (width, height) = size;
        if (width <= 0 || height <= 0 || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            return Rect.Empty;
        double left = Math.Clamp(bounds.Left / width, 0, 1), top = Math.Clamp(bounds.Top / height, 0, 1);
        double right = Math.Clamp(bounds.Right / width, left, 1), bottom = Math.Clamp(bounds.Bottom / height, top, 1);
        return new Rect(left, top, right - left, bottom - top);
    }

    private static ElementNode VisibleWorkflowProperties(ElementNode node) =>
        node.Password == true || node.Sensitive == true ? node with { Text = "", ContentDescription = "", HintText = null, InputLabel = null } : node;

    private void SetWorkflowLocatorOutcome(string outcome, bool canApply = false)
    {
        WorkflowLocatorOutcome = outcome;
        WorkflowLocatorCanApply = canApply;
        Notify(nameof(WorkflowLocatorOutcome), nameof(WorkflowLocatorCanApply), nameof(CanApplyVerifiedWorkflowLocator));
    }

    public async Task ValidateWorkflowLocatorAsync()
    {
        if (!CanReadWorkflowElement() || !HasWorkflowStep || !IsElementStep || !TryGetWorkflowPreview(out var tile, out var link))
            return;
        if (IsInputStep)
        {
            ActiveStep!.InputLocatorVerified = false;
            if (_workflowPointNode != null && WorkflowExpectedTarget == null && string.IsNullOrWhiteSpace(StepInputLabel) &&
                !WorkflowRunner.HasRelatedLocator(WorkflowLocatorDraft()))
            {
                SetWorkflowLocatorConflict("点选位置尚无可输入控件，请先激活输入框再重新点选。");
                return;
            }
        }
        var step = WorkflowLocatorDraft();
        InvalidateAppliedWorkflowLocator();
        if (!WorkflowRunner.HasElementSelector(step))
        {
            SetWorkflowMatchFeedback("请至少填写一项定位条件。");
            return;
        }
        _workflowCaptureRequest?.Cancel();
        ResetWorkflowLocatorFeedback();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workflowCaptureRequest = request;
        var frame = WorkflowDisplayPreview;
        var epoch = WorkflowDisplayEpoch;
        var expected = WorkflowExpectedTarget;
        if (expected != null)
            HighlightWorkflowElement(expected, _workflowPickSize);
        SetWorkflowLocatorConflict("正在验证定位条件…");
        SetWorkflowLocatorOutcome("正在核验");
        try
        {
            if (!await WaitForWorkflowAgentVersionAsync(tile, link, request, frame, epoch))
                return;
            if (WorkflowRunner.HasRelatedLocator(step))
            {
                if (IsWorkflowClickStep)
                    ActiveStep!.ClickLocatorVerified = false;
                await VerifyWorkflowRelationsAsync(tile, link, frame, epoch, request, step, expected);
                return;
            }
            if (IsWorkflowClickStep)
            {
                await VerifyWorkflowClickLocatorAsync(tile, link, frame, epoch, request, step);
                return;
            }
            var window = expected == null ? ((string, int)?)null : (_workflowPickedWindow.Package, _workflowPickedWindow.Window);
            var tree = await _services.Elements.ResolveElementAsync(link, WorkflowRunner.SelectorFor(step), step.Action,
                request.Token, window, previewCandidates: true);
            if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch) && step == WorkflowLocatorDraft())
                ShowWorkflowElementResolution(tree, ReadWorkflowElementGeometry(tree, tile), expected);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch) && step == WorkflowLocatorDraft())
            {
                SetWorkflowLocatorOutcome("核验未完成");
                SetWorkflowLocatorConflict("当前无法验证定位。");
                await ExplainWorkflowCaptureErrorAsync(link, error, request);
            }
        }
        finally
        {
            if (_workflowCaptureRequest == request)
                _workflowCaptureRequest = null;
        }
    }

    private async Task VerifyWorkflowRelationsAsync(DeviceTile tile, DeviceLink link, object? frame, long epoch,
        CancellationTokenSource request, WorkflowStep step, ElementNode? expected, ElementClient.ElementSession? session = null)
    {
        if (!WorkflowRunner.HasElementSelector(step))
        {
            SetWorkflowLocatorConflict("请至少填写一项目标属性，再验证关系定位。");
            SetWorkflowLocatorOutcome("待核验");
            return;
        }
        var window = expected == null ? ((string, int)?)null : (_workflowPickedWindow.Package, _workflowPickedWindow.Window);
        var tree = await _services.Elements.ResolveRelatedAsync(link, step, request.Token, window, expected, session, previewCandidates: true);
        if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch) || step != WorkflowLocatorDraft())
            return;
        var size = ReadWorkflowElementGeometry(tree, tile);
        if (size.Width <= 0 || size.Height <= 0 || expected != null && !IsSameWorkflowWindow(tree, size))
        {
            SetWorkflowLocatorConflict("窗口或屏幕方向已变化，请重新点选。");
            SetWorkflowLocatorOutcome("画面已变化");
            return;
        }
        if (WorkflowRunner.RelatedLocatorFailure(step, tree) is { } failure)
        {
            if (!tree.Truncated && tree.MatchedCount is > 1 and int count)
                ShowWorkflowLocatorCandidates(tree, size, count);
            SetWorkflowLocatorConflict(failure);
            SetWorkflowLocatorOutcome(tree.Truncated ? "核验未完成" : tree.ScopeMatchCount > 1 ? "范围多匹配"
                : tree.ScopeMatchCount == 0 ? "范围未找到" : tree.MatchedCount > 1 ? "目标多匹配"
                : tree.MatchedCount == 0 ? "零匹配" : "状态不符");
            return;
        }
        var target = tree.Nodes[0];
        // 行情等无关内容会更新窗口版本，跨请求用实际控件身份和树路径确认同一目标。
        if (expected != null && (expected.Path == null || !IsSameWorkflowLocatorTarget(expected, target, IsInputStep)))
        {
            SetWorkflowLocatorConflict("唯一结果与原点选控件不一致，请重新点选或补充条件。");
            SetWorkflowLocatorOutcome("目标不一致");
            return;
        }
        HighlightWorkflowElement(target, size);
        SetWorkflowTarget(target, tree, size);
        if (IsWorkflowClickStep)
        {
            ActiveStep!.ClickLocatorVerified = true;
            WorkflowClickLocatorIsVerified = true;
        }
        if (IsInputStep)
            ActiveStep!.InputLocatorVerified = true;
        WorkflowLocatorHasConflict = false;
        Notify(nameof(WorkflowLocatorHasConflict), nameof(WorkflowClickLocatorIsVerified));
        SetWorkflowMatchFeedback(step.Scope != null ? "范围容器 1 个 · 符合全部条件且可操作的目标 1 个。"
            : "当前窗口内符合全部条件且可执行的目标 1 个。");
        SetWorkflowLocatorOutcome("唯一匹配", true);
    }

    private void InvalidateAppliedWorkflowLocator()
    {
        if (ActiveStep is not { AdvancedLocatorApplied: true } row || !HasAdvancedWorkflowLocator)
            return;
        row.AdvancedLocatorApplied = false;
        Notify(nameof(IsAdvancedWorkflowLocatorApplied), nameof(CanApplyVerifiedWorkflowLocator));
    }

    public Task UseWorkflowClickableAncestorAsync()
    {
        if (!CanUseWorkflowClickableAncestor || !CanReadWorkflowElement() || !TryGetWorkflowPreview(out _, out _))
            return Task.CompletedTask;
        ApplyStepForm(StepForm with { AllowClickableAncestor = !StepForm.AllowClickableAncestor }, locatorChanged: true);
        return ValidateWorkflowLocatorAsync();
    }

    private async Task VerifyWorkflowClickLocatorAsync(DeviceTile tile, DeviceLink link, object? frame, long epoch,
        CancellationTokenSource request, WorkflowStep step)
    {
        ActiveStep!.ClickLocatorVerified = false;
        var expected = WorkflowExpectedTarget;
        if (step.ClickAnchorText.Length > 512)
        {
            SetWorkflowMatchFeedback("所在行标题不能超过 512 个字符。");
            return;
        }
        SetWorkflowMatchFeedback("正在查找可点击元素…");
        var window = expected == null ? ((string, int)?)null : (_workflowPickedWindow.Package, _workflowPickedWindow.Window);
        var resolution = await _services.Elements.ResolveClickAsync(link, WorkflowRunner.SelectorFor(step),
            WorkflowOptional(step.ClickAnchorText), step.AllowClickableAncestor, request.Token, window, previewCandidates: true);
        if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch) || step != WorkflowLocatorDraft())
            return;
        ShowWorkflowClickResolution(resolution, ReadWorkflowElementGeometry(resolution, tile), expected);
    }

    private void ShowWorkflowClickResolution(ElementTree tree, (double Width, double Height) size, ElementNode? expected)
    {
        int matches = tree.MatchedCount.GetValueOrDefault(), clickable = tree.ClickableCount.GetValueOrDefault();
        var point = _workflowExplicitTarget == null ? _workflowPickPoint : null;
        string scope = tree.AnchorMatchCount == 1 ? "指定行内" : "其中";
        if (tree.Truncated)
            SetWorkflowMatchFeedback("元素扫描未完成，暂时无法确认唯一的点击目标。");
        else if (expected != null && !IsSameWorkflowWindow(tree, size))
            SetWorkflowMatchFeedback("窗口、方向或画面尺寸已变化，请重新点选。");
        else if (tree.AnchorMatchCount is 0)
            SetWorkflowMatchFeedback("当前页面找不到这个所在行标题。");
        else if (tree.AnchorMatchCount is > 1)
            SetWorkflowMatchFeedback("所在行标题匹配多处，请填写唯一的标题。");
        else if (clickable == 0)
        {
            _workflowClickableAncestorAvailable = tree.CanUseClickableAncestor;
            string result = $"命中 {matches} 个元素，{scope}没有可点击元素。";
            SetWorkflowMatchFeedback(_workflowClickableAncestorAvailable
                ? result + "可尝试使用可点击父节点。" : result);
        }
        else if (size.Width <= 0 || size.Height <= 0)
            SetWorkflowMatchFeedback("画面已变化，请等投屏稳定后重新验证。");
        else if (clickable == 1)
        {
            var target = tree.Nodes[0];
            if (expected != null && !IsSameWorkflowLocatorTarget(expected, target, allowMissingPath: tree.CandidateCount == null) ||
                point is { } picked && !WorkflowContains(target, picked.X * size.Width, picked.Y * size.Height))
                SetWorkflowMatchFeedback("唯一可点击目标与原点选控件不一致，请重新点选或补充定位条件。");
            else
            {
                HighlightWorkflowElement(target, size);
                SetWorkflowTarget(target, tree, size);
                WorkflowClickLocatorIsVerified = true;
                ActiveStep!.ClickLocatorVerified = true;
                SetWorkflowMatchFeedback(tree.UsedClickableAncestor ? "已定位并高亮唯一的可点击父节点。"
                    : $"命中 {matches} 个元素，{scope}有 1 个可点击。已高亮目标。");
            }
        }
        else
        {
            ShowWorkflowLocatorCandidates(tree, size, clickable);
            SetWorkflowMatchFeedback($"命中 {matches} 个元素，{scope}有 {clickable} 个可点击。请查看匹配候选并补充条件。");
        }
        WorkflowLocatorHasConflict = !WorkflowClickLocatorIsVerified;
        SetWorkflowLocatorOutcome(WorkflowClickLocatorIsVerified ? "唯一匹配" : tree.Truncated ? "核验未完成"
            : clickable > 1 || tree.AnchorMatchCount > 1 ? "多匹配" : matches == 0 ? "零匹配" : "状态不符",
            WorkflowClickLocatorIsVerified);
        Notify(nameof(WorkflowLocatorHasConflict), nameof(WorkflowClickLocatorIsVerified),
            nameof(WorkflowClickCandidates), nameof(HasWorkflowClickCandidates), nameof(CanUseWorkflowClickableAncestor));
    }

    public void CaptureWorkflowTrajectory(Point start, Point end, int duration)
    {
        if (_workflowCaptureMode != "trajectory" || !WorkflowUsesTrajectory || !TryGetWorkflowPreview(out _, out _) ||
            !IsRelativePoint(start) || !IsRelativePoint(end))
            return;
        if ((start - end).Length < 0.01)
        {
            SetWorkflowCaptureFeedback("请按住鼠标，从滑动起点拖到终点。");
            return;
        }
        ApplyWorkflowTrajectory(start, end, Math.Clamp(duration, 100, 10_000));
        WorkflowGestureStart = start;
        WorkflowGestureEnd = end;
        Notify(nameof(WorkflowGestureStart), nameof(WorkflowGestureEnd));
        SetWorkflowCaptureFeedback("已采集滑动轨迹。可以试滑一次或确认当前步骤。");
    }

    public async Task TryWorkflowSwipeAsync()
    {
        if (!CanTryWorkflowSwipe || !TryGetWorkflowPreview(out var tile, out var link))
            return;
        var step = BuildWorkflowStepDraft();
        await RunWorkflowDeviceActionAsync(tile, link, step, "试滑已执行。画面更新后可继续点选元素。");
    }

    public async Task OperateWorkflowPhoneAsync(Point start, Point end, int duration)
    {
        if (_workflowCaptureMode != "control" || _workflowDeviceActionBusy ||
            !IsRelativePoint(start) || !IsRelativePoint(end) || !TryGetWorkflowPreview(out var tile, out var link))
            return;
        if ((start - end).Length >= 0.01)
        {
            var swipe = new WorkflowStep("swipe", DurationMilliseconds: Math.Clamp(duration, 100, 10_000),
                RelativeSwipe: new WorkflowSwipeTrack(start.X, start.Y, end.X, end.Y));
            await RunWorkflowDeviceActionAsync(tile, link, swipe, "");
            return;
        }

        var device = tile.Device!;
        using var lease = _services.Operations.TryAcquire(device.Id);
        if (lease == null)
        {
            SetWorkflowCaptureFeedback("设备忙，或有操作待核实。");
            return;
        }
        var frame = tile.Preview!;
        var epoch = tile.StreamEpoch;
        int x = Math.Min((int)(start.X * frame.PixelWidth), frame.PixelWidth - 1);
        int y = Math.Min((int)(start.Y * frame.PixelHeight), frame.PixelHeight - 1);
        ClearWorkflowSelection(keepGesture: true);
        long interaction = _workflowInteractionVersion;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (!_services.Database.BeginOperation(device.Id))
        {
            SetWorkflowCaptureFeedback("请先核实上一次操作的结果。");
            return;
        }
        _workflowQueuedAction = waiting;
        _workflowDeviceActionBusy = true;
        bool uncertain = false;
        Notify(nameof(CanTryWorkflowSwipe), nameof(CanCycleWorkflowElement));
        try
        {
            bool sent = await _services.Mirroring.SendTapAsync(device.Id, x, y, frame.PixelWidth, frame.PixelHeight, epoch,
                waiting.Token, _lifetime.Token);
            if (!sent && _workflowInteractionVersion == interaction)
                SetWorkflowCaptureFeedback("手机画面已变化，请重新操作。");
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
        catch (DeviceCommandInterruptedException error)
        {
            uncertain = true;
            if (_workflowInteractionVersion == interaction)
                SetWorkflowCaptureFeedback(error.Message);
        }
        finally
        {
            _workflowQueuedAction = null;
            try
            {
                if (!uncertain)
                    _services.Database.CompleteOperation(device.Id);
                else if (ActiveTile == tile)
                    NotifyActiveDevice();
            }
            finally
            {
                FinishWorkflowDeviceAction();
            }
        }
    }

    public Task SendWorkflowNavigationKeyAsync(int keyCode)
    {
        if (_workflowCaptureMode != "control" || _workflowDeviceActionBusy || keyCode is not (3 or 4) ||
            !TryGetWorkflowPreview(out var tile, out var link))
            return Task.CompletedTask;
        return RunWorkflowDeviceActionAsync(tile, link, new WorkflowStep(keyCode == 3 ? "home" : "back"), "");
    }

    public async Task InstallWorkflowElementAgentAsync()
    {
        if (!CanInstallWorkflowElementAgent || !TryGetWorkflowAgentLink(out var tile, out var link))
            return;
        var device = tile.Device!;
        bool update = ShouldUpdateWorkflowAgent;
        long interaction = _workflowInteractionVersion;
        _workflowDeviceActionBusy = true;
        Notify(nameof(CanTryWorkflowSwipe), nameof(CanCycleWorkflowElement), nameof(CanInstallWorkflowElementAgent));
        try
        {
            var outcome = await _services.Operations.RunAsync(device.Id,
                token => _services.Elements.InstallAgentAsync(link, token, update), _lifetime.Token);
            if (outcome.Status == OperationStatus.Succeeded && _workflowDevicePageVisible && _workflowDevice == tile && tile.Link == link)
                BeginWorkflowAgentVersionCheck(force: true);
            if (_workflowInteractionVersion == interaction && _workflowDevice == tile && _workflowDevicePageVisible)
            {
                SetWorkflowCaptureFeedback(outcome.Output);
            }
        }
        finally
        {
            FinishWorkflowDeviceAction();
        }
    }

    private async Task RunWorkflowDeviceActionAsync(DeviceTile tile, DeviceLink link, WorkflowStep step, string success)
    {
        var device = tile.Device!;
        long streamEpoch = tile.StreamEpoch;
        var preview = WorkflowDisplayPreview;
        long displayEpoch = WorkflowDisplayEpoch;
        ClearWorkflowSelection(keepGesture: true);
        long interaction = _workflowInteractionVersion;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workflowQueuedAction = waiting;
        _workflowDeviceActionBusy = true;
        Notify(nameof(CanTryWorkflowSwipe), nameof(CanCycleWorkflowElement), nameof(CanInstallWorkflowElementAgent));
        try
        {
            var outcome = await _services.Operations.RunAsync(device.Id, async _ =>
            {
                // 取得设备后在界面线程复核。模式切换只取消等待，已开始的手机动作继续收尾。
                Task<OperationOutcome> operation;
                try
                {
                    operation = await _dispatcher.InvokeAsync(() => IsCurrent() && !waiting.IsCancellationRequested
                        ? _services.Workflows.RunAsync(device, link, new WorkflowDefinition("", "工作流采集", [step]), _lifetime.Token)
                        : Task.FromResult(new OperationOutcome(OperationStatus.Skipped, "操作所对应的画面已变化。")));
                }
                catch (OperationCanceledException)
                {
                    return new OperationOutcome(OperationStatus.Skipped, "操作所对应的画面已关闭。");
                }
                return await operation.ConfigureAwait(false);
            }, waiting.Token);
            if (IsCurrent())
                SetWorkflowCaptureFeedback(outcome.Status == OperationStatus.Succeeded ? success : outcome.Output);
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
        finally
        {
            _workflowQueuedAction = null;
            FinishWorkflowDeviceAction();
        }

        bool IsCurrent() => _workflowInteractionVersion == interaction && _workflowDevicePageVisible &&
            _workflowDevice == tile && tile.Link == link && tile.StreamEpoch == streamEpoch &&
            ReferenceEquals(WorkflowDisplayPreview, preview) && WorkflowDisplayEpoch == displayEpoch;
    }

    private void FinishWorkflowDeviceAction()
    {
        _workflowDeviceActionBusy = false;
        Notify(nameof(CanTryWorkflowSwipe), nameof(CanCycleWorkflowElement), nameof(CanInstallWorkflowElementAgent));
        if (_workflowDevicePageVisible && _workflowCaptureMode == "element" && WorkflowCaptureFeedback == WorkflowPhoneBusyFeedback)
            SetWorkflowCaptureFeedback("手机操作已结束，可以继续点选元素。");
    }

    private async Task ExplainWorkflowCaptureErrorAsync(DeviceLink link, Exception error, CancellationTokenSource request)
    {
        bool install = false;
        string feedback = CleanError(error);
        try
        {
            if (error is NotSupportedException)
            {
                install = true;
            }
            else if (error is not TimeoutException && !await _services.Elements.IsAgentInstalledAsync(link, request.Token))
            {
                install = true;
                feedback = "请安装同屏元素服务，然后在手机上开启无障碍授权。";
            }
            else if (error is not TimeoutException && !await _services.Elements.IsAgentAccessibilityEnabledAsync(link, request.Token))
            {
                feedback = "元素服务已安装，请在手机上开启它的无障碍授权。";
            }
        }
        catch (Exception diagnostic) when (diagnostic is OperationCanceledException or InvalidOperationException or
            DeviceCommandInterruptedException or IOException or System.ComponentModel.Win32Exception)
        {
            if (request.IsCancellationRequested)
                return;
        }
        if (_workflowCaptureRequest != request || request.IsCancellationRequested)
            return;
        _workflowAgentUpdate = error is NotSupportedException;
        _workflowAgentInstallRecommended = install;
        Notify(nameof(CanInstallWorkflowElementAgent), nameof(WorkflowElementAgentInstallLabel));
        SetWorkflowCaptureFeedback(feedback);
    }

    private void WorkflowDeviceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_workflowDevice is not { } tile || sender != tile)
            return;
        if (args.PropertyName is nameof(DeviceTile.Link) or nameof(DeviceTile.IsOnline) or nameof(DeviceTile.Preview))
        {
            if (args.PropertyName != nameof(DeviceTile.Preview))
                BeginWorkflowAgentVersionCheck();
            if (_workflowCaptureEpoch != tile.StreamEpoch || args.PropertyName != nameof(DeviceTile.Preview))
            {
                _workflowCaptureEpoch = tile.StreamEpoch;
                ClearWorkflowSelection(keepGesture: true);
            }
            if (_workflowDevicePageVisible)
            {
                UpdateDetailPreview();
                NotifyWorkflowDisplay();
            }
            Notify(nameof(CanTryWorkflowSwipe));
        }
    }

    private void NotifyWorkflowDisplay()
    {
        var current = (WorkflowDisplayPreview, WorkflowDisplayEpoch);
        if (current != _workflowDisplayContext)
        {
            _workflowDisplayContext = current;
            if (_workflowCaptureRequest != null || _workflowRelationRequest != null || _workflowTargetSnapshot != null ||
                _workflowLocatorSnapshot != null)
            {
                ClearWorkflowSelection(keepGesture: true);
                SetWorkflowCaptureFeedback("画面已切换，请重新点选。");
            }
            else
                InvalidateWorkflowInteraction();
            Notify(nameof(WorkflowDisplayPreview), nameof(WorkflowDisplayEpoch));
        }
        Notify(nameof(WorkflowDisplayStatus));
    }

    private (double Width, double Height) ReadWorkflowElementGeometry(ElementTree tree, DeviceTile tile) =>
        tile == _workflowDevice && WorkflowDisplayPreview is { } display ? ReadElementGeometryForPreview(tree, display) : default;

    private bool TryGetWorkflowPreview(out DeviceTile tile, out DeviceLink link)
    {
        if (TryGetWorkflowAgentLink(out tile, out link) && tile.Preview != null && WorkflowDisplayPreview != null)
        {
            if (DetailPreviewFor(tile) is { WaitingForWall: true, Finished: false })
            {
                SetWorkflowCaptureFeedback("手机画面方向正在切换，请稍后重试。");
                tile = null!;
                link = null!;
                return false;
            }
            return true;
        }
        tile = null!;
        link = null!;
        SetWorkflowCaptureFeedback("请先选择设备并等待投屏画面。");
        return false;
    }

    private bool TryGetWorkflowAgentLink(out DeviceTile tile, out DeviceLink link)
    {
        if (_workflowDevicePageVisible && _workflowDevice is { IsEnabled: true, IsOnline: true, Device: { } device, Link: { } live } current &&
            !_removing.Contains(device.Id) && _devices.GetValueOrDefault(device.Id) == current)
        {
            tile = current;
            link = live;
            return true;
        }
        tile = null!;
        link = null!;
        return false;
    }

    private void BeginWorkflowAgentVersionCheck(bool force = false)
    {
        bool connected = TryGetWorkflowAgentLink(out var tile, out var link);
        var nextLink = connected ? link : null;
        if (!force && _workflowAgentVersionLink == nextLink)
            return;

        // 版本结果属于设备连接，画面刷新或重新选择步骤不影响这次查询。
        _workflowAgentVersionRequest?.Cancel();
        _workflowAgentVersionRequest = null;
        _workflowAgentVersionTask = null;
        _workflowAgentVersionLink = nextLink;
        _workflowAgentVersion = null;
        _workflowAgentInstallRecommended = false;
        _workflowAgentUpdate = false;
        bool canCheck = connected && _services.Elements.HasBundledAgentVersion;
        _workflowAgentVersionStatus = !connected ? "" : canCheck ? "正在检查同屏元素服务版本…" : "无法确认桌面端内置的元素服务版本。";
        if (canCheck)
        {
            var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _workflowAgentVersionRequest = request;
            _workflowAgentVersionTask = CheckWorkflowAgentVersionAsync(tile, link, request);
        }
        Notify(nameof(WorkflowElementAgentVersionStatus), nameof(CanInstallWorkflowElementAgent), nameof(WorkflowElementAgentInstallLabel));
    }

    private async Task CheckWorkflowAgentVersionAsync(DeviceTile tile, DeviceLink link, CancellationTokenSource request)
    {
        try
        {
            var status = await _services.Elements.CheckAgentVersionAsync(link, request.Token);
            if (_workflowAgentVersionRequest == request && !request.IsCancellationRequested && TryGetWorkflowAgentLink(out var current, out var live) &&
                current == tile && live == link)
            {
                _workflowAgentVersion = status;
                _workflowAgentVersionStatus = status.Message;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_workflowAgentVersionRequest == request)
            {
                _workflowAgentVersionRequest = null;
                Notify(nameof(WorkflowElementAgentVersionStatus), nameof(CanInstallWorkflowElementAgent), nameof(WorkflowElementAgentInstallLabel));
            }
            request.Dispose();
        }
    }

    private async Task<bool> WaitForWorkflowAgentVersionAsync(DeviceTile tile, DeviceLink link,
        CancellationTokenSource request, object? frame, long epoch)
    {
        BeginWorkflowAgentVersionCheck();
        if (_workflowAgentVersionTask is { } checking)
            await checking.WaitAsync(request.Token);
        if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch))
            return false;
        if (_workflowAgentVersion is not { State: ElementAgentVersionState.Missing } status)
            return true;
        SetWorkflowCaptureFeedback(status.Message);
        return false;
    }

    private bool IsCurrentWorkflowPreview(CancellationTokenSource request, DeviceTile tile, DeviceLink link, object? frame, long epoch) =>
        _workflowCaptureRequest == request && !request.IsCancellationRequested && _workflowDevicePageVisible &&
        _workflowDevice == tile && tile.IsOnline && tile.Link == link && ReferenceEquals(WorkflowDisplayPreview, frame) && WorkflowDisplayEpoch == epoch;

    private WorkflowStep WorkflowLocatorDraft() => new(StepAction, StepValue.Trim(),
        ResourceId: StepResourceId.Trim(), ContentDescription: StepContentDescription.Trim(), ClassName: StepClassName.Trim(),
        SwipeDirection: WorkflowUsesScrollableContainer ? StepSwipeDirection : "",
        ClickAnchorText: IsWorkflowClickStep ? StepClickAnchorText.Trim() : "",
        AllowClickableAncestor: IsWorkflowClickStep && StepForm.AllowClickableAncestor,
        InputLabel: IsInputStep ? StepInputLabel.Trim() : "", Scope: StepScope, Relations: StepRelations);

    private void ShowWorkflowElementResolution(ElementTree tree, (double Width, double Height) size, ElementNode? expected)
    {
        if (tree.Truncated)
        {
            SetWorkflowLocatorOutcome("核验未完成");
            SetWorkflowLocatorConflict("手机端未完成定位核验，请重新点选或补充条件。");
            return;
        }
        if (size.Width <= 0 || size.Height <= 0 || expected != null && !IsSameWorkflowWindow(tree, size))
        {
            SetWorkflowLocatorOutcome("画面已变化");
            SetWorkflowLocatorConflict("窗口、方向或画面尺寸已变化，请重新点选。");
            return;
        }
        int count = tree.MatchedCount.GetValueOrDefault();
        if (count != 1)
        {
            SetWorkflowLocatorOutcome(count == 0 ? "零匹配" : "目标多匹配");
            if (count > 1)
                ShowWorkflowLocatorCandidates(tree, size, count);
            SetWorkflowLocatorConflict(count == 0 && IsInputStep && !string.IsNullOrWhiteSpace(StepInputLabel)
                ? "未找到该标题的可输入控件。若需先激活，请在输入前添加点击步骤。"
                : count == 0 ? "当前页面没有命中可用于此步骤的元素。"
                : $"命中 {count} 个元素，请补充定位条件。");
            return;
        }
        var target = tree.Nodes[0];
        if (expected != null && !IsSameWorkflowLocatorTarget(expected, target, IsInputStep, allowMissingPath: tree.CandidateCount == null))
        {
            SetWorkflowLocatorOutcome("目标不一致");
            SetWorkflowLocatorConflict("唯一结果与原点选控件不一致，请重新点选或补充定位条件。");
            return;
        }
        HighlightWorkflowElement(target, size);
        SetWorkflowTarget(target, tree, size);
        if (IsInputStep)
            ActiveStep!.InputLocatorVerified = true;
        WorkflowLocatorHasConflict = false;
        Notify(nameof(WorkflowLocatorHasConflict));
        SetWorkflowMatchFeedback("已验证唯一目标并高亮。");
        SetWorkflowLocatorOutcome("唯一匹配", true);
    }

    private void ResetWorkflowCapture()
    {
        Update(ref _workflowCaptureMode, WorkflowUsesTrajectory ? "trajectory" : "element", nameof(WorkflowCaptureMode));
        ClearWorkflowSelection();
        if (WorkflowUsesTrajectory)
        {
            WorkflowGestureStart = StepForm.TrajectoryStart;
            WorkflowGestureEnd = StepForm.TrajectoryEnd;
            Notify(nameof(WorkflowGestureStart), nameof(WorkflowGestureEnd));
        }
        SetWorkflowCaptureFeedback("");
        Notify(nameof(CanTryWorkflowSwipe));
    }

    private void ClearWorkflowSelection(bool keepGesture = false)
    {
        InvalidateWorkflowInteraction();
        _workflowCaptureRequest?.Cancel();
        _workflowCaptureRequest = null;
        _workflowCandidates = [];
        _workflowAnchorTexts = [];
        _workflowCandidateIndex = 0;
        _workflowPickPoint = null;
        _workflowPointNode = null;
        _workflowExplicitTarget = null;
        _workflowTargetSnapshot = null;
        _workflowScopeHint = null;
        WorkflowPointHighlight = Rect.Empty;
        WorkflowPointCandidateCount = 0;
        WorkflowPickedElement = null;
        WorkflowElementHighlight = Rect.Empty;
        WorkflowAppChoices = [];
        _workflowAgentInstallRecommended = false;
        if (!keepGesture)
            WorkflowGestureStart = WorkflowGestureEnd = null;
        ResetWorkflowLocatorFeedback();
        Notify(nameof(WorkflowPickedElement), nameof(WorkflowElementHighlight), nameof(CanCycleWorkflowElement),
            nameof(WorkflowGestureStart), nameof(WorkflowGestureEnd), nameof(CanInstallWorkflowElementAgent),
            nameof(WorkflowAppChoices), nameof(CanChooseWorkflowApp), nameof(WorkflowPointElement), nameof(WorkflowPointHighlight),
            nameof(CanAddPickedWorkflowRelation), nameof(CanUsePickedWorkflowScope), nameof(WorkflowPointCandidateCount));
    }

    private void InvalidateWorkflowInteraction()
    {
        _workflowInteractionVersion++;
        _workflowQueuedAction?.Cancel();
    }

    private void ResetWorkflowLocatorFeedback()
    {
        ResetWorkflowLocatorPreview();
        WorkflowClickLocatorIsVerified = false;
        _workflowClickableAncestorAvailable = false;
        Notify(nameof(WorkflowClickLocatorIsVerified), nameof(CanUseWorkflowClickableAncestor), nameof(WorkflowClickableAncestorButtonText));
        if (WorkflowLocatorHasConflict)
        {
            WorkflowLocatorHasConflict = false;
            Notify(nameof(WorkflowLocatorHasConflict));
        }
        SetWorkflowMatchFeedback("");
        SetWorkflowLocatorOutcome("待核验");
    }

    private void SetWorkflowCaptureFeedback(string value) => Update(ref _workflowCaptureFeedback, value, nameof(WorkflowCaptureFeedback));
    private void SetWorkflowMatchFeedback(string value) => Update(ref _workflowMatchFeedback, value, nameof(WorkflowMatchFeedback));
    private static string? WorkflowOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static bool IsWorkflowPoint(Point point) => point.X is >= 0 and < 1 && point.Y is >= 0 and < 1;
    private static bool WorkflowContains(ElementNode node, double x, double y) => node.Enabled && WorkflowPointContains(node, x, y);
    private static bool WorkflowPointContains(ElementNode node, double x, double y) => node.VisibleToUser != false &&
        node.Bounds is { } bounds && x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom;
}

public sealed record WorkflowClickCandidate(string Label, ElementNode Node, bool CoversPoint = false);
