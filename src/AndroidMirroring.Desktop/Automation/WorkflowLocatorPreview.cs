using System.Windows;

namespace AndroidMirroring.Desktop;

public sealed partial class MainWindowViewModel
{
    private ElementTree? _workflowLocatorSnapshot;
    private ElementTree? _workflowTargetSnapshot;
    private ElementNode? _workflowExplicitTarget;
    private WorkflowClickCandidate? _selectedWorkflowClickCandidate;
    private WorkflowClickCandidate? _workflowCompareWith;
    private int? _workflowCandidateCursor;
    private string _workflowCandidatePageStatus = "";
    private string _workflowCandidateSearch = "";
    private bool _showOnlyWorkflowPointCandidates;
    private bool _showWorkflowCandidateDifferences = true;
    private CancellationTokenSource? _workflowRelationRequest;
    private WorkflowClickCandidate? _selectedWorkflowRelationCandidate;
    private IReadOnlyDictionary<WorkflowClickCandidate, WorkflowRelation> _workflowRelationOptions =
        new Dictionary<WorkflowClickCandidate, WorkflowRelation>();
    private (ElementNode Target, ElementTree Snapshot)? _workflowRelationTarget;

    private ElementNode? WorkflowExpectedTarget => _workflowExplicitTarget ?? CurrentWorkflowPick;
    public IReadOnlyList<WorkflowClickCandidate> WorkflowClickCandidates { get; private set; } = [];
    public int WorkflowLocatorCandidateCount { get; private set; }
    public bool HasWorkflowClickCandidates => WorkflowLocatorCandidateCount > 1;
    public bool HasMoreWorkflowLocatorCandidates => _workflowCandidateCursor != null;
    public bool IsLoadingWorkflowLocatorCandidates { get; private set; }
    public string WorkflowLocatorCandidateProgress => $"已加载 {WorkflowClickCandidates.Count} / {WorkflowLocatorCandidateCount} 个" +
        (_workflowCandidatePageStatus.Length == 0 ? "" : $" · {_workflowCandidatePageStatus}");
    public IReadOnlyList<WorkflowClickCandidate> VisibleWorkflowLocatorCandidates =>
        WorkflowClickCandidates.Where(WorkflowCandidateIsVisible).ToArray();

    private bool WorkflowCandidateIsVisible(WorkflowClickCandidate row) =>
        (!ShowOnlyWorkflowPointCandidates || row.CoversPoint) &&
        (string.IsNullOrWhiteSpace(WorkflowLocatorCandidateSearch) ||
         new[] { row.Label, row.Node.Text, row.Node.ResourceId, row.Node.ClassName }
             .Any(value => value.Contains(WorkflowLocatorCandidateSearch, StringComparison.OrdinalIgnoreCase)));

    public string WorkflowLocatorCandidateSearch
    {
        get => _workflowCandidateSearch;
        set
        {
            if (Update(ref _workflowCandidateSearch, value, nameof(WorkflowLocatorCandidateSearch)))
            {
                if (IsWorkflowRelationPickerOpen)
                    CloseWorkflowRelationCandidates();
                Notify(nameof(VisibleWorkflowLocatorCandidates), nameof(CanUseWorkflowLocatorCandidate));
            }
        }
    }

    public bool ShowOnlyWorkflowPointCandidates
    {
        get => _showOnlyWorkflowPointCandidates;
        set
        {
            if (Update(ref _showOnlyWorkflowPointCandidates, value, nameof(ShowOnlyWorkflowPointCandidates)))
            {
                if (IsWorkflowRelationPickerOpen)
                    CloseWorkflowRelationCandidates();
                Notify(nameof(VisibleWorkflowLocatorCandidates), nameof(CanUseWorkflowLocatorCandidate));
            }
        }
    }

    public WorkflowClickCandidate? SelectedWorkflowClickCandidate
    {
        get => _selectedWorkflowClickCandidate;
        set
        {
            if (value == null || !WorkflowClickCandidates.Contains(value) || value == _selectedWorkflowClickCandidate)
                return;
            _selectedWorkflowClickCandidate = value;
            CloseWorkflowRelationCandidates();
            NotifyWorkflowCandidateSelection();
        }
    }

    public IReadOnlyList<ElementPropertyGroup> WorkflowLocatorDetailGroups => SelectedWorkflowClickCandidate is { } row
        ? DescribeElement(row.Node, _workflowLocatorSnapshot, row.Node.Path?.Count).ToArray() : [];
    public WorkflowClickCandidate? WorkflowLocatorComparisonLeft => WorkflowLocatorCandidateCount == 2
        ? WorkflowClickCandidates.FirstOrDefault() : _workflowCompareWith;
    public WorkflowClickCandidate? WorkflowLocatorComparisonRight => WorkflowLocatorCandidateCount == 2
        ? WorkflowClickCandidates.ElementAtOrDefault(1)
        : SelectedWorkflowClickCandidate != _workflowCompareWith ? SelectedWorkflowClickCandidate : null;
    public bool HasWorkflowLocatorComparison => WorkflowLocatorComparisonLeft != null && WorkflowLocatorComparisonRight != null;
    public string WorkflowLocatorCompareButtonText => _workflowCompareWith == null ? "对比此候选" : "取消对比";
    public string WorkflowLocatorComparisonHint => _workflowCompareWith != null && !HasWorkflowLocatorComparison
        ? "请选择另一个候选进行对比。" : "";
    public bool ShowWorkflowCandidateDifferences
    {
        get => _showWorkflowCandidateDifferences;
        set
        {
            if (Update(ref _showWorkflowCandidateDifferences, value, nameof(ShowWorkflowCandidateDifferences)))
                Notify(nameof(WorkflowLocatorComparisonRows));
        }
    }
    public IReadOnlyList<WorkflowLocatorComparisonRow> WorkflowLocatorComparisonRows
    {
        get
        {
            if (WorkflowLocatorComparisonLeft is not { } left || WorkflowLocatorComparisonRight is not { } right)
                return [];
            var a = DescribeElement(left.Node, _workflowLocatorSnapshot, left.Node.Path?.Count)
                .SelectMany(group => group.Properties).ToDictionary(property => property.Label, property => property.Value);
            var b = DescribeElement(right.Node, _workflowLocatorSnapshot, right.Node.Path?.Count)
                .SelectMany(group => group.Properties).ToDictionary(property => property.Label, property => property.Value);
            return a.Keys.Union(b.Keys).Select(label => new WorkflowLocatorComparisonRow(label,
                a.GetValueOrDefault(label, "未提供"), b.GetValueOrDefault(label, "未提供")))
                .Where(row => !ShowWorkflowCandidateDifferences || row.IsDifferent).ToArray();
        }
    }
    public bool CanUseWorkflowLocatorCandidate => IsElementStep && _workflowLocatorSnapshot?.CandidateCount != null &&
        SelectedWorkflowClickCandidate is { Node.Path: not null } row && WorkflowCandidateIsVisible(row) &&
        HasWorkflowSelectorFields(WorkflowTargetProperties(row.Node));

    public void ToggleWorkflowLocatorComparison()
    {
        if (WorkflowLocatorCandidateCount <= 2)
            return;
        _workflowCompareWith = _workflowCompareWith == null ? SelectedWorkflowClickCandidate : null;
        NotifyWorkflowCandidateSelection();
    }

    private void ShowWorkflowLocatorCandidates(ElementTree tree, (double Width, double Height) size, int count)
    {
        _workflowLocatorSnapshot = tree;
        _workflowCandidateCursor = tree.NextCandidateCursor;
        _workflowCandidatePageStatus = tree.Nodes.Count == 0 ? "手机端未提供详情，可检查元素服务版本" : "";
        WorkflowLocatorCandidateCount = tree.CandidateCount ?? count;
        WorkflowClickCandidates = tree.Nodes.Select((node, index) => WorkflowPreviewRow(node, index + 1,
            _workflowPickPoint is { } point && WorkflowPointContains(node, point.X * size.Width, point.Y * size.Height))).ToArray();
        if (tree.NextCandidateCursor == null && tree.Nodes.Count > 0 && tree.Nodes.Count < count)
            _workflowCandidatePageStatus = "手机端仅提供部分详情";
        _selectedWorkflowClickCandidate = (_workflowExplicitTarget is { } target
                ? WorkflowClickCandidates.FirstOrDefault(row => IsSameWorkflowLocatorTarget(target, row.Node, IsInputStep))
                : null)
            ?? WorkflowClickCandidates.FirstOrDefault(row => row.CoversPoint)
            ?? WorkflowClickCandidates.FirstOrDefault();
        NotifyWorkflowCandidateList();
        NotifyWorkflowCandidateSelection();
    }

    public async Task LoadMoreWorkflowLocatorCandidatesAsync()
    {
        if (IsLoadingWorkflowLocatorCandidates || _workflowLocatorSnapshot is not { } snapshot ||
            _workflowCandidateCursor is not { } cursor || !CanReadWorkflowElement() ||
            !TryGetWorkflowPreview(out var tile, out var link))
            return;
        if (IsWorkflowRelationPickerOpen)
            CloseWorkflowRelationCandidates();
        _workflowCaptureRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workflowCaptureRequest = request;
        var frame = WorkflowDisplayPreview;
        var epoch = WorkflowDisplayEpoch;
        IsLoadingWorkflowLocatorCandidates = true;
        Notify(nameof(IsLoadingWorkflowLocatorCandidates));
        try
        {
            var page = await _services.Elements.ReadLocatorCandidatesAsync(link, snapshot, cursor, request.Token);
            if (!IsCurrentWorkflowPreview(request, tile, link, frame, epoch) || _workflowLocatorSnapshot != snapshot)
                return;
            var paths = WorkflowClickCandidates.Where(row => row.Node.Path != null)
                .Select(row => string.Join("/", row.Node.Path!)).ToHashSet(StringComparer.Ordinal);
            if (page.Nodes.Any(node => !paths.Add(string.Join("/", node.Path!))))
                throw new System.IO.InvalidDataException("手机重复返回了同一候选。");
            var size = ReadWorkflowElementGeometry(page, tile);
            var rows = page.Nodes.Select((node, index) => WorkflowPreviewRow(node, WorkflowClickCandidates.Count + index + 1,
                _workflowPickPoint is { } point && WorkflowPointContains(node, point.X * size.Width, point.Y * size.Height)));
            WorkflowClickCandidates = [.. WorkflowClickCandidates, .. rows];
            _workflowCandidateCursor = page.NextCandidateCursor;
            _workflowCandidatePageStatus = "";
            NotifyWorkflowCandidateList();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrentWorkflowPreview(request, tile, link, frame, epoch) && _workflowLocatorSnapshot == snapshot)
            {
                _workflowCandidateCursor = null;
                _workflowCandidatePageStatus = "无法继续加载，请重新核验";
                NotifyWorkflowCandidateList();
            }
        }
        finally
        {
            if (_workflowCaptureRequest == request)
                _workflowCaptureRequest = null;
            if (_workflowLocatorSnapshot == snapshot)
            {
                IsLoadingWorkflowLocatorCandidates = false;
                Notify(nameof(IsLoadingWorkflowLocatorCandidates));
            }
        }
    }

    public Task UseWorkflowLocatorCandidateAsync()
    {
        if (!CanUseWorkflowLocatorCandidate || !CanReadWorkflowElement() ||
            SelectedWorkflowClickCandidate is not { } row || _workflowLocatorSnapshot is not { } snapshot ||
            !TryGetWorkflowPreview(out var tile, out _))
            return Task.CompletedTask;
        SetWorkflowTarget(row.Node, snapshot, ReadWorkflowElementGeometry(snapshot, tile));
        ApplyWorkflowLocator(WorkflowTargetProperties(row.Node), WorkflowOptional(StepClickAnchorText));
        return ValidateWorkflowLocatorAsync();
    }

    public bool IsWorkflowRelationPickerOpen { get; private set; }
    public string WorkflowRelationCandidateKind { get; private set; } = "";
    public string WorkflowRelationPickerTitle => WorkflowRelationCandidateKind switch
    {
        "ancestor" or "parent" => "选择上级锚点",
        "descendant" or "child" => "选择下级锚点",
        "sibling" => "选择同级锚点",
        _ => "选择共同容器内的锚点"
    };
    public string WorkflowRelationCandidateStatus { get; private set; } = "";
    public IReadOnlyList<WorkflowClickCandidate> WorkflowRelationCandidates { get; private set; } = [];
    public WorkflowClickCandidate? SelectedWorkflowRelationCandidate
    {
        get => _selectedWorkflowRelationCandidate;
        set
        {
            if (value == null || !WorkflowRelationCandidates.Contains(value) ||
                !Update(ref _selectedWorkflowRelationCandidate, value, nameof(SelectedWorkflowRelationCandidate)))
                return;
            ShowWorkflowPreviewOutline(value.Node, _workflowRelationTarget?.Snapshot);
            Notify(nameof(WorkflowRelationDetailGroups), nameof(CanUseWorkflowRelationCandidate));
        }
    }
    public IReadOnlyList<ElementPropertyGroup> WorkflowRelationDetailGroups => SelectedWorkflowRelationCandidate is { } row
        ? DescribeElement(row.Node, _workflowRelationTarget?.Snapshot, row.Node.Path?.Count).ToArray() : [];
    public bool CanUseWorkflowRelationCandidate => CanAddWorkflowRelation && SelectedWorkflowRelationCandidate is { } row &&
        _workflowRelationOptions.ContainsKey(row);

    public async Task OpenWorkflowRelationCandidatesAsync(string kind)
    {
        if (!CanAddWorkflowRelation || !CanReadWorkflowElement() || !TryGetWorkflowPreview(out var tile, out var link))
            return;
        if (kind is not ("ancestor" or "parent" or "descendant" or "child" or "sibling" or "sameContainer"))
            return;
        ClearWorkflowRelationPicker();
        IsWorkflowRelationPickerOpen = true;
        WorkflowRelationCandidateKind = kind;
        var selected = SelectedWorkflowClickCandidate;
        if (selected != null && !WorkflowCandidateIsVisible(selected))
            selected = null;
        var target = selected?.Node ?? WorkflowExpectedTarget;
        var snapshot = selected != null ? _workflowLocatorSnapshot : _workflowTargetSnapshot;
        if (target?.Path is not { } path || snapshot == null)
        {
            WorkflowRelationCandidateStatus = "请先点选目标元素，或在核验结果中选择候选。";
            NotifyWorkflowRelationPicker();
            return;
        }
        WorkflowRelationCandidateStatus = "正在读取关系节点…";
        NotifyWorkflowRelationPicker();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _workflowRelationRequest = request;
        var frame = WorkflowDisplayPreview;
        var epoch = WorkflowDisplayEpoch;
        try
        {
            int rootDepth = kind is "descendant" or "child" ? path.Count
                : Math.Max(0, path.Count - (kind is "sibling" or "parent" ? 1 : 3));
            var tree = await _services.Elements.CaptureTreeAsync(link, request.Token, snapshot.WindowId, snapshot.DisplayId,
                includeLayoutNodes: true, rootPath: path.Take(rootDepth).ToArray(), requireForeground: true);
            if (!IsCurrentPicker())
                return;
            var size = ReadWorkflowElementGeometry(tree, tile);
            var current = tree.Nodes.FirstOrDefault(node => node.Path?.SequenceEqual(path) == true);
            if ((snapshot.PackageName, snapshot.WindowId, snapshot.DisplayId, snapshot.Rotation) !=
                (tree.PackageName, tree.WindowId, tree.DisplayId, tree.Rotation) ||
                size.Width <= 0 || size.Height <= 0 || size != ReadWorkflowElementGeometry(snapshot, tile) ||
                current == null || !IsSameWorkflowLocatorTarget(target, current, IsInputStep))
            {
                WorkflowRelationCandidateStatus = "目标或窗口已变化，请重新点选或核验。";
                NotifyWorkflowRelationPicker();
                return;
            }
            _workflowRelationTarget = (current, tree);
            var candidates = tree.Nodes.Where(node => node.Path != null && node.VisibleToUser != false &&
                WorkflowHighlightBounds(node.Bounds, size) is { IsEmpty: false, Width: > 0, Height: > 0 })
                .Select(node => (Node: node, Path: node.Path!, Common: SharedWorkflowPathDepth(path, node.Path!)))
                .Where(item => kind switch
                {
                    "parent" => item.Common == item.Path.Count && path.Count - item.Common == 1,
                    "ancestor" => item.Common == item.Path.Count && path.Count - item.Common is >= 1 and <= 8,
                    "child" => item.Common == path.Count && item.Path.Count == path.Count + 1,
                    "descendant" => item.Common == path.Count && item.Path.Count - item.Common is >= 1 and <= 8,
                    "sibling" => item.Common == path.Count - 1 && item.Path.Count == path.Count,
                    _ => item.Common < Math.Min(path.Count, item.Path.Count) &&
                         Math.Max(path.Count, item.Path.Count) - item.Common <= 8
                }).OrderBy(item => path.Count + item.Path.Count - 2 * item.Common).ToArray();
            var options = new Dictionary<WorkflowClickCandidate, WorkflowRelation>();
            var containers = kind == "sameContainer"
                ? tree.Nodes.Where(node => node.Path is { } parentPath && parentPath.Count < path.Count &&
                    SharedWorkflowPathDepth(path, parentPath) == parentPath.Count).ToDictionary(node => node.Path!.Count) : null;
            WorkflowRelationCandidates = candidates.Select((item, index) =>
            {
                var row = WorkflowPreviewRow(item.Node, index + 1);
                var selector = WorkflowTargetProperties(item.Node) with { InputLabel = null };
                if (!HasWorkflowSelectorFields(selector))
                    return row;
                int depth = Math.Max(path.Count, item.Path.Count) - item.Common;
                string relationKind = kind switch
                {
                    "ancestor" or "parent" => depth == 1 ? "parent" : "ancestor",
                    "descendant" or "child" => depth == 1 ? "child" : "descendant",
                    _ => kind
                };
                ElementSelector? container = null;
                if (kind == "sameContainer")
                {
                    var parent = containers?.GetValueOrDefault(item.Common);
                    container = parent == null ? null : WorkflowTargetProperties(parent) with { InputLabel = null };
                    if (!HasWorkflowSelectorFields(container))
                        return row;
                }
                options[row] = new WorkflowRelation(relationKind, selector, depth, container);
                return row;
            }).ToArray();
            _workflowRelationOptions = options;
            WorkflowRelationCandidateStatus = WorkflowRelationCandidates.Count == 0 ? "当前目标没有可预览的关系节点。"
                : $"已读取 {WorkflowRelationCandidates.Count} 个关系节点" +
                  (kind is "ancestor" or "sameContainer" ? " · 最近 3 层上级范围" : "") +
                  (tree.Truncated ? " · 当前仅显示部分节点" : "");
            NotifyWorkflowRelationPicker();
            SelectedWorkflowRelationCandidate = WorkflowRelationCandidates.FirstOrDefault(options.ContainsKey)
                ?? WorkflowRelationCandidates.FirstOrDefault();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrentPicker())
            {
                WorkflowRelationCandidateStatus = "无法读取关系节点，请重新点选目标后再试。";
                NotifyWorkflowRelationPicker();
            }
        }
        finally
        {
            if (_workflowRelationRequest == request)
                _workflowRelationRequest = null;
        }

        bool IsCurrentPicker() => _workflowRelationRequest == request && !request.IsCancellationRequested &&
            tile == _workflowDevice && tile.Link == link && tile.IsOnline && _workflowDevicePageVisible &&
            ReferenceEquals(WorkflowDisplayPreview, frame) && WorkflowDisplayEpoch == epoch;
    }

    public Task UseWorkflowRelationCandidateAsync()
    {
        if (!CanUseWorkflowRelationCandidate || !CanReadWorkflowElement() ||
            _workflowRelationTarget is not { } source || SelectedWorkflowRelationCandidate is not { } row ||
            !_workflowRelationOptions.TryGetValue(row, out var relation) || !TryGetWorkflowPreview(out var tile, out _))
            return Task.CompletedTask;
        var relations = StepRelations ?? [];
        if (relations.Contains(relation))
        {
            WorkflowRelationCandidateStatus = "该关系已加入定位条件。";
            Notify(nameof(WorkflowRelationCandidateStatus));
            return Task.CompletedTask;
        }
        var draft = WorkflowLocatorDraft();
        var selector = WorkflowRunner.HasElementSelector(draft) ? WorkflowRunner.SelectorFor(draft)
            : WorkflowTargetProperties(source.Target);
        if (!HasWorkflowSelectorFields(selector))
        {
            WorkflowRelationCandidateStatus = "请先填写目标属性，再使用关系锚点。";
            Notify(nameof(WorkflowRelationCandidateStatus));
            return Task.CompletedTask;
        }
        SetWorkflowTarget(source.Target, source.Snapshot, ReadWorkflowElementGeometry(source.Snapshot, tile));
        ApplyWorkflowLocator(selector, WorkflowOptional(StepClickAnchorText), StepScope, [.. relations, relation]);
        return ValidateWorkflowLocatorAsync();
    }

    public void CloseWorkflowRelationCandidates()
    {
        ClearWorkflowRelationPicker();
        ShowWorkflowPreviewOutline(SelectedWorkflowClickCandidate is { } row && WorkflowCandidateIsVisible(row)
            ? row.Node : null, _workflowLocatorSnapshot);
    }

    private void ClearWorkflowRelationPicker()
    {
        _workflowRelationRequest?.Cancel();
        _workflowRelationRequest = null;
        _workflowRelationTarget = null;
        _selectedWorkflowRelationCandidate = null;
        _workflowRelationOptions = new Dictionary<WorkflowClickCandidate, WorkflowRelation>();
        WorkflowRelationCandidates = [];
        IsWorkflowRelationPickerOpen = false;
        NotifyWorkflowRelationPicker();
    }

    private void SetWorkflowTarget(ElementNode node, ElementTree snapshot, (double Width, double Height) size)
    {
        _workflowExplicitTarget = node;
        _workflowTargetSnapshot = snapshot;
        _workflowPickedWindow = (snapshot.PackageName, snapshot.WindowId, snapshot.DisplayId, snapshot.Rotation);
        _workflowPickSize = size;
    }

    private void ResetWorkflowLocatorPreview()
    {
        _workflowLocatorSnapshot = null;
        _workflowCandidateCursor = null;
        _workflowCandidatePageStatus = "";
        _workflowCandidateSearch = "";
        _showOnlyWorkflowPointCandidates = false;
        _selectedWorkflowClickCandidate = _workflowCompareWith = null;
        WorkflowClickCandidates = [];
        WorkflowLocatorCandidateCount = 0;
        IsLoadingWorkflowLocatorCandidates = false;
        ClearWorkflowRelationPicker();
        ShowWorkflowPreviewOutline(null, null);
        NotifyWorkflowCandidateList();
        NotifyWorkflowCandidateSelection();
        Notify(nameof(WorkflowLocatorCandidateSearch), nameof(ShowOnlyWorkflowPointCandidates), nameof(IsLoadingWorkflowLocatorCandidates));
    }

    private void ShowWorkflowPreviewOutline(ElementNode? node, ElementTree? snapshot)
    {
        WorkflowPointHighlight = node != null && snapshot != null && _workflowDevice != null
            ? WorkflowHighlightBounds(node.Bounds, ReadWorkflowElementGeometry(snapshot, _workflowDevice))
            : _workflowPointNode != null ? WorkflowHighlightBounds(_workflowPointNode.Bounds, _workflowPickSize) : Rect.Empty;
        Notify(nameof(WorkflowPointHighlight));
    }

    private void NotifyWorkflowCandidateList() =>
        Notify(nameof(WorkflowClickCandidates), nameof(VisibleWorkflowLocatorCandidates), nameof(WorkflowLocatorCandidateCount),
            nameof(WorkflowLocatorCandidateProgress), nameof(HasWorkflowClickCandidates), nameof(HasMoreWorkflowLocatorCandidates));

    private void NotifyWorkflowCandidateSelection()
    {
        ShowWorkflowPreviewOutline(SelectedWorkflowClickCandidate?.Node, _workflowLocatorSnapshot);
        Notify(nameof(SelectedWorkflowClickCandidate), nameof(WorkflowLocatorDetailGroups), nameof(WorkflowLocatorComparisonRows),
            nameof(WorkflowLocatorComparisonLeft), nameof(WorkflowLocatorComparisonRight), nameof(HasWorkflowLocatorComparison),
            nameof(WorkflowLocatorCompareButtonText), nameof(WorkflowLocatorComparisonHint), nameof(CanUseWorkflowLocatorCandidate));
    }

    private void NotifyWorkflowRelationPicker() =>
        Notify(nameof(IsWorkflowRelationPickerOpen), nameof(WorkflowRelationCandidateKind), nameof(WorkflowRelationPickerTitle),
            nameof(WorkflowRelationCandidateStatus), nameof(WorkflowRelationCandidates), nameof(SelectedWorkflowRelationCandidate),
            nameof(WorkflowRelationDetailGroups), nameof(CanUseWorkflowRelationCandidate));

    private static int SharedWorkflowPathDepth(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        int common = 0;
        while (common < a.Count && common < b.Count && a[common] == b[common])
            common++;
        return common;
    }

    private static WorkflowClickCandidate WorkflowPreviewRow(ElementNode node, int number, bool point = false)
    {
        node = VisibleWorkflowProperties(node);
        string label = WorkflowOptional(node.InputLabel) ?? (!node.Editable ? WorkflowOptional(node.Text) : null)
            ?? WorkflowOptional(node.ContentDescription) ?? WorkflowOptional(node.ResourceId) ?? node.ClassName;
        return new($"候选 {number} · {label}", node, point);
    }

    private ElementSelector WorkflowTargetProperties(ElementNode node)
    {
        node = VisibleWorkflowProperties(node);
        var selector = WorkflowAnchorProperties(node, automatic: true);
        return selector with
        {
            InputLabel = IsInputStep && node.Editable && node.InputLabel is { Length: > 0 and <= 512 }
                ? WorkflowOptional(node.InputLabel) : null
        };
    }
}

public sealed record WorkflowLocatorComparisonRow(string Label, string Left, string Right)
{
    public bool IsDifferent => Left != Right;
}
