using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media.Imaging;

namespace AndroidMirroring.Desktop;

public sealed partial class MainWindowViewModel
{
    private bool _isPopupRuleLibrary;
    private bool _isWorkflowPopupBinding;
    private bool _workflowPopupBindingsDirty;
    private string _popupSettingsFeedback = "";
    private WorkflowPopupRuleSet? _selectedPopupRuleSet;
    private WorkflowPopupRuleRow? _selectedPopupRule;
    private string? _editingPopupRuleSetId;
    private string? _editingPopupRuleId;
    private string _workflowPopupBindingPackageName = "";
    private WorkflowPopupRunRow? _activeWorkflowPopupRunDevice;
    private bool _isWorkflowPopupRuleDraftOpen;
    private WorkflowPopupRunRow? _workflowPopupDraftSource;
    private string _workflowPopupDraftFeedback = "";

    public ObservableCollection<WorkflowPopupRuleSet> PopupRuleSets { get; } = [];
    public ObservableCollection<WorkflowPopupRuleRow> PopupRules { get; } = [];
    public ObservableCollection<WorkflowPopupBindingRow> WorkflowPopupBindings { get; } = [];
    public ObservableCollection<WorkflowPopupRunRow> WorkflowPopupRunDevices { get; } = [];

    public bool IsPopupRuleLibrary => _isPopupRuleLibrary;
    public bool IsWorkflowPopupBinding => _isWorkflowPopupBinding;
    public string PopupSettingsFeedback
    {
        get => _popupSettingsFeedback;
        private set => Update(ref _popupSettingsFeedback, value);
    }
    public WorkflowPopupRuleSet? SelectedPopupRuleSet
    {
        get => _selectedPopupRuleSet;
        set
        {
            if (!Update(ref _selectedPopupRuleSet, value))
                return;
            PopupRules.Clear();
            if (value != null)
            {
                foreach (var rule in value.Rules)
                    PopupRules.Add(new(rule));
            }
            SelectedPopupRule = PopupRules.FirstOrDefault();
            EditPopupRuleSet();
        }
    }
    public WorkflowPopupRuleRow? SelectedPopupRule
    {
        get => _selectedPopupRule;
        set
        {
            if (Update(ref _selectedPopupRule, value))
                EditPopupRule();
        }
    }

    public string PopupRuleSetName { get; set; } = "";
    public string PopupRuleSetPackageName { get; set; } = "";
    public string PopupRuleName { get; set; } = "";
    public string PopupRuleDialogTitle { get; set; } = "";
    public string PopupRuleDialogResourceId { get; set; } = "";
    public string PopupRuleDialogDescription { get; set; } = "";
    public bool PopupRuleRecognitionOnly { get; set; }
    public string PopupRuleAnchorText { get; set; } = "";
    public string PopupRuleAnchorResourceId { get; set; } = "";
    public string PopupRuleAnchorDescription { get; set; } = "";
    public string PopupRuleCloseText { get; set; } = "";
    public string PopupRuleCloseResourceId { get; set; } = "";
    public string PopupRuleCloseDescription { get; set; } = "";
    public bool PopupRuleEnabled { get; set; } = true;

    public string WorkflowPopupBindingPackageName
    {
        get => _workflowPopupBindingPackageName;
        set => Update(ref _workflowPopupBindingPackageName, value ?? "");
    }
    public IReadOnlyList<string> WorkflowPopupApplicationChoices => WorkflowSteps
        .Where(row => row.Form.Action == "openApp").Select(row => row.Form.Value.Trim())
        .Where(WorkflowRunner.IsAppPackageName).Distinct(StringComparer.Ordinal).ToArray();
    public bool DisableStepPopupAutoClose
    {
        get => StepForm.DisablePopupAutoDismiss;
        set => ApplyStepForm(StepForm with { DisablePopupAutoDismiss = value });
    }
    public string StepPopupRuleSummary
    {
        get
        {
            if (WorkflowPopupBindings.Count == 0)
                return "当前工作流尚未绑定应用弹窗规则集。";
            var package = WorkflowSteps.Take((ActiveStep?.Index ?? -1) + 1)
                .LastOrDefault(row => row.Form.Action == "openApp")?.Form.Value.Trim();
            var set = WorkflowPopupBindings.FirstOrDefault(row => row.PackageName == package)?.SelectedRuleSet;
            return set == null ? "根据运行时应用使用工作流绑定。" : $"当前绑定：{set.Name}";
        }
    }

    public void ShowPopupRuleLibrary(bool show)
    {
        if (!IsWorkflowEditing)
        {
            PopupSettingsFeedback = "";
            Update(ref _isPopupRuleLibrary, show, nameof(IsPopupRuleLibrary));
        }
    }

    public void ShowWorkflowPopupBinding(bool show)
    {
        if (IsWorkflowEditing)
        {
            PopupSettingsFeedback = "";
            Update(ref _isWorkflowPopupBinding, show, nameof(IsWorkflowPopupBinding));
            Notify(nameof(WorkflowPopupApplicationChoices));
        }
    }

    public void NewPopupRuleSet() => LoadRuleSetEditor(null);
    public void EditPopupRuleSet() => LoadRuleSetEditor(SelectedPopupRuleSet);

    private void LoadRuleSetEditor(WorkflowPopupRuleSet? set)
    {
        _editingPopupRuleSetId = set?.Id;
        PopupRuleSetName = set?.Name ?? "";
        PopupRuleSetPackageName = set?.PackageName ?? "";
        PopupSettingsFeedback = "";
        Notify(nameof(PopupRuleSetName), nameof(PopupRuleSetPackageName));
    }

    public bool SavePopupRuleSet()
    {
        string name = PopupRuleSetName.Trim();
        string package = PopupRuleSetPackageName.Trim();
        if (name.Length is 0 or > 80 || !WorkflowRunner.IsAppPackageName(package))
            return RejectPopupSettings("请输入不超过 80 字的名称和有效的应用包名。");
        if (PopupRuleSets.Any(set => set.Id != _editingPopupRuleSetId && set.PackageName == package &&
            set.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return RejectPopupSettings("同一应用内已经有同名规则集。");
        var previous = PopupRuleSets.FirstOrDefault(set => set.Id == _editingPopupRuleSetId);
        if (previous != null && previous.PackageName != package && IsPopupRuleSetBound(previous.Id))
            return RejectPopupSettings("请先解除工作流绑定，再修改规则集所属应用。");
        StorePopupRuleSet(new(previous?.Id ?? Guid.NewGuid().ToString("N"), name, package, previous?.Rules ?? []));
        return true;
    }

    public bool RemovePopupRuleSet()
    {
        if (SelectedPopupRuleSet is not { } set)
            return false;
        if (IsPopupRuleSetBound(set.Id))
            return RejectPopupSettings("该规则集仍有工作流绑定，请先解除绑定。");
        _services.Database.RemovePopupRuleSet(set.Id);
        PopupRuleSets.Remove(set);
        SelectedPopupRuleSet = PopupRuleSets.FirstOrDefault();
        RefreshWorkflowPopupChoices();
        return true;
    }

    private bool IsPopupRuleSetBound(string id) =>
        WorkflowCatalog.Any(workflow => workflow.PopupBindings?.Any(binding => binding.RuleSetId == id) == true) ||
        WorkflowPopupBindings.Any(row => row.SelectedRuleSet?.Id == id);

    public void NewPopupRule() => LoadPopupRuleEditor(null);
    public void EditPopupRule() => LoadPopupRuleEditor(SelectedPopupRule?.Rule);

    private void LoadPopupRuleEditor(WorkflowPopupRule? rule)
    {
        _editingPopupRuleId = rule?.Id;
        PopupRuleName = rule?.Name ?? "";
        PopupRuleDialogTitle = rule?.Popup.Text ?? "";
        PopupRuleDialogResourceId = rule?.Popup.ResourceId ?? "";
        PopupRuleDialogDescription = rule?.Popup.ContentDescription ?? "";
        PopupRuleRecognitionOnly = rule is { Dismiss: null };
        PopupRuleAnchorText = rule?.PopupAnchor?.Text ?? "";
        PopupRuleAnchorResourceId = rule?.PopupAnchor?.ResourceId ?? "";
        PopupRuleAnchorDescription = rule?.PopupAnchor?.ContentDescription ?? "";
        PopupRuleCloseText = rule?.Dismiss?.Text ?? "";
        PopupRuleCloseResourceId = rule?.Dismiss?.ResourceId ?? "";
        PopupRuleCloseDescription = rule?.Dismiss?.ContentDescription ?? "";
        PopupRuleEnabled = rule?.IsEnabled ?? true;
        PopupSettingsFeedback = "";
        Notify(nameof(PopupRuleName), nameof(PopupRuleDialogTitle), nameof(PopupRuleDialogResourceId), nameof(PopupRuleDialogDescription),
            nameof(PopupRuleRecognitionOnly), nameof(PopupRuleAnchorText), nameof(PopupRuleAnchorResourceId), nameof(PopupRuleAnchorDescription),
            nameof(PopupRuleCloseText), nameof(PopupRuleCloseResourceId), nameof(PopupRuleCloseDescription), nameof(PopupRuleEnabled));
    }

    public bool SavePopupRule()
    {
        if (SelectedPopupRuleSet is not { } set)
            return RejectPopupSettings("请先选择规则集。");
        var popup = new ElementSelector(Text: WorkflowOptional(PopupRuleDialogTitle.Trim()),
            ResourceId: WorkflowOptional(PopupRuleDialogResourceId.Trim()), ContentDescription: WorkflowOptional(PopupRuleDialogDescription.Trim()));
        var anchor = PopupRuleRecognitionOnly ? new ElementSelector(Text: WorkflowOptional(PopupRuleAnchorText.Trim()),
            ResourceId: WorkflowOptional(PopupRuleAnchorResourceId.Trim()), ContentDescription: WorkflowOptional(PopupRuleAnchorDescription.Trim())) : null;
        var dismiss = PopupRuleRecognitionOnly ? null : new ElementSelector(Text: WorkflowOptional(PopupRuleCloseText.Trim()),
            ResourceId: WorkflowOptional(PopupRuleCloseResourceId.Trim()), ContentDescription: WorkflowOptional(PopupRuleCloseDescription.Trim()));
        if (BuildPopupRule(set, _editingPopupRuleId, PopupRuleName, popup, dismiss, PopupRuleEnabled, anchor) is not { } rule)
            return false;
        var rules = set.Rules.ToList();
        int index = rules.FindIndex(existing => existing.Id == rule.Id);
        if (index == -1)
            rules.Add(rule);
        else
            rules[index] = rule;
        StorePopupRuleSet(set with { Rules = rules }, rule.Id);
        return true;
    }

    public bool RemovePopupRule()
    {
        if (SelectedPopupRuleSet is not { } set || SelectedPopupRule is not { } row)
            return false;
        StorePopupRuleSet(set with { Rules = set.Rules.Where(rule => rule.Id != row.Rule.Id).ToList() });
        return true;
    }

    private WorkflowPopupRule? BuildPopupRule(WorkflowPopupRuleSet set, string? id, string draftName,
        ElementSelector popup, ElementSelector? dismiss, bool enabled, ElementSelector? anchor = null)
    {
        string name = draftName.Trim();
        var secondary = dismiss ?? anchor;
        if (name.Length is 0 or > 80 ||
            !HasWorkflowSelectorFields(popup) || !HasWorkflowSelectorFields(secondary) ||
            new[] { popup.Text, popup.ResourceId, popup.ContentDescription,
                secondary?.Text, secondary?.ResourceId, secondary?.ContentDescription }.Any(field => field is { Length: > 512 }))
        {
            RejectPopupSettings(dismiss == null
                ? "请填写规则名称、弹窗条件及同一弹窗内的确认元素。每项定位条件最多 512 字。"
                : "请填写规则名称、弹窗条件和专用关闭控件。每项定位条件最多 512 字。");
            return null;
        }
        if (set.Rules.Any(rule => rule.Id != id && rule.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            RejectPopupSettings("该规则集已经有同名规则。");
            return null;
        }
        if (id == null && set.Rules.Count >= 12)
        {
            RejectPopupSettings("每个规则集最多可保存 12 条弹窗规则。");
            return null;
        }
        return new(id ?? Guid.NewGuid().ToString("N"), name, popup, dismiss, enabled, anchor);
    }

    private void StorePopupRuleSet(WorkflowPopupRuleSet set, string? selectedRuleId = null)
    {
        _services.Database.SavePopupRuleSet(set);
        int index = PopupRuleSets.ToList().FindIndex(existing => existing.Id == set.Id);
        if (index >= 0)
            PopupRuleSets[index] = set;
        else
            PopupRuleSets.Add(set);
        SelectedPopupRuleSet = set;
        if (selectedRuleId != null)
            SelectedPopupRule = PopupRules.FirstOrDefault(row => row.Rule.Id == selectedRuleId);
        RefreshWorkflowPopupChoices();
    }

    public void AddWorkflowPopupBinding()
    {
        if (!IsWorkflowEditing)
            return;
        string package = WorkflowPopupBindingPackageName.Trim();
        if (!WorkflowRunner.IsAppPackageName(package) || WorkflowPopupBindings.Any(row => row.PackageName == package))
        {
            RejectPopupSettings("请选择尚未绑定的应用，或填写有效的应用包名。");
            return;
        }
        var sets = PopupRuleSets.Where(set => set.PackageName == package).ToArray();
        if (sets.Length == 0)
        {
            RejectPopupSettings("该应用还没有规则集，请先在应用弹窗规则集中创建。");
            return;
        }
        WorkflowPopupBindings.Add(new(package, sets, sets.Length == 1 ? sets[0].Id : null, MarkPopupBindingsDirty));
        WorkflowPopupBindingPackageName = "";
        PopupSettingsFeedback = "";
        MarkPopupBindingsDirty();
    }

    public void RemoveWorkflowPopupBinding(WorkflowPopupBindingRow row)
    {
        if (IsWorkflowEditing && WorkflowPopupBindings.Remove(row))
            MarkPopupBindingsDirty();
    }

    public void SaveWorkflowPopupBindings()
    {
        if (!IsWorkflowEditing || ActiveWorkflow is not { } workflow)
            return;
        if (BuildWorkflowPopupBindings() is not { } bindings)
            return;
        if (_isNewWorkflow)
        {
            PopupSettingsFeedback = "应用绑定已记录，将随首次保存工作流步骤一起保存。";
            return;
        }
        PersistWorkflow(workflow with { PopupBindings = bindings });
        _workflowPopupBindingsDirty = false;
        Notify(nameof(HasUnsavedWorkflowChanges));
        PopupSettingsFeedback = "应用绑定已保存。";
    }

    private List<WorkflowPopupBinding>? BuildWorkflowPopupBindings()
    {
        if (WorkflowPopupBindings.Any(row => row.SelectedRuleSet == null))
        {
            RejectPopupSettings("请为每个已添加的应用选择规则集，或移除未设置的绑定。");
            StatusMessage = PopupSettingsFeedback;
            return null;
        }
        return WorkflowPopupBindings.Select(row => new WorkflowPopupBinding(row.PackageName, row.SelectedRuleSet!.Id)).ToList();
    }

    private void LoadWorkflowPopupBindings(WorkflowDefinition? workflow)
    {
        WorkflowPopupBindings.Clear();
        foreach (var binding in workflow?.PopupBindings ?? [])
        {
            WorkflowPopupBindings.Add(new(binding.PackageName, PopupRuleSets.Where(set => set.PackageName == binding.PackageName),
                binding.RuleSetId, MarkPopupBindingsDirty));
        }
        _workflowPopupBindingsDirty = false;
        WorkflowPopupBindingPackageName = "";
        Update(ref _isWorkflowPopupBinding, false, nameof(IsWorkflowPopupBinding));
        PopupSettingsFeedback = "";
        Notify(nameof(WorkflowPopupApplicationChoices), nameof(StepPopupRuleSummary));
    }

    private void MarkPopupBindingsDirty()
    {
        _workflowPopupBindingsDirty = true;
        Notify(nameof(HasUnsavedWorkflowChanges), nameof(StepPopupRuleSummary));
    }

    private void RefreshWorkflowPopupChoices()
    {
        foreach (var row in WorkflowPopupBindings)
            row.RefreshRuleSets(PopupRuleSets.Where(set => set.PackageName == row.PackageName));
        Notify(nameof(StepPopupRuleSummary));
    }

    private bool RejectPopupSettings(string message)
    {
        PopupSettingsFeedback = message;
        return false;
    }

    public bool ShowWorkflowPopupRun => WorkflowPopupRunDevices.Count > 0;
    public WorkflowPopupRunRow? ActiveWorkflowPopupRunDevice
    {
        get => _activeWorkflowPopupRunDevice;
        set
        {
            if (Update(ref _activeWorkflowPopupRunDevice, value))
                CancelWorkflowPopupRuleDraft();
        }
    }
    public bool IsWorkflowPopupRuleDraftOpen => _isWorkflowPopupRuleDraftOpen;
    public string WorkflowPopupDraftRuleName { get; set; } = "";
    public string WorkflowPopupDraftDialogTitle { get; set; } = "";
    public string WorkflowPopupDraftDismissText { get; set; } = "";
    public string WorkflowPopupDraftDismissId { get; set; } = "";
    public string WorkflowPopupDraftFeedback
    {
        get => _workflowPopupDraftFeedback;
        private set => Update(ref _workflowPopupDraftFeedback, value);
    }

    private void PrepareWorkflowPopupRun(IEnumerable<DeviceTile> tiles)
    {
        foreach (var row in WorkflowPopupRunDevices)
            row.Dispose();
        WorkflowPopupRunDevices.Clear();
        foreach (var tile in tiles)
            WorkflowPopupRunDevices.Add(new(tile));
        ActiveWorkflowPopupRunDevice = WorkflowPopupRunDevices.FirstOrDefault();
        Notify(nameof(ShowWorkflowPopupRun));
    }

    private void ReportWorkflowPopupRun(WorkflowPopupRunRow row, WorkflowRunUpdate update)
    {
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (_closed || !WorkflowPopupRunDevices.Contains(row) || row.IsFinished)
                return;
            row.Apply(update);
            if (update.Stage == WorkflowRunStage.PopupPaused && ActiveWorkflowPopupRunDevice?.IsWaiting != true)
                ActiveWorkflowPopupRunDevice = row;
        });
    }

    private async Task<WorkflowPopupDecision> RequestWorkflowPopupDecisionAsync(WorkflowPopupRunRow row, WorkflowRunUpdate update,
        BatchExecutionSlot slot, CancellationToken token)
    {
        var decision = new TaskCompletionSource<WorkflowPopupDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 暂停期间只释放批量并发名额，维持设备原有工作流独占。
        slot.Suspend();
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_closed || !WorkflowPopupRunDevices.Contains(row) || row.IsFinished)
                    decision.TrySetResult(WorkflowPopupDecision.Stop);
                else
                {
                    row.AwaitDecision(update, decision);
                    if (ActiveWorkflowPopupRunDevice?.IsWaiting != true)
                        ActiveWorkflowPopupRunDevice = row;
                }
            }, System.Windows.Threading.DispatcherPriority.Normal, token);
            var answer = await decision.Task.WaitAsync(token).ConfigureAwait(false);
            if (answer != WorkflowPopupDecision.Stop)
                await slot.ResumeAsync(token).ConfigureAwait(false);
            return answer;
        }
        finally
        {
            _ = _dispatcher.InvokeAsync(() => row.ClearDecision(decision));
        }
    }

    public Task RecheckWorkflowPopupAsync()
    {
        if (ActiveWorkflowPopupRunDevice is { CanRecheck: true } row)
            row.Decide(WorkflowPopupDecision.Verify);
        return Task.CompletedTask;
    }

    public void ContinueWorkflowPopup()
    {
        if (ActiveWorkflowPopupRunDevice is { CanContinue: true } row)
            row.Decide(WorkflowPopupDecision.Continue);
    }

    public void StopWorkflowPopupDevice()
    {
        if (ActiveWorkflowPopupRunDevice is { CanStop: true } row)
            row.Decide(WorkflowPopupDecision.Stop);
    }

    public void BeginWorkflowPopupRuleDraft()
    {
        if (ActiveWorkflowPopupRunDevice is not { CanSaveRule: true } row ||
            !PopupRuleSets.Any(set => set.Id == row.RuleSetId))
            return;
        _workflowPopupDraftSource = row;
        WorkflowPopupDraftRuleName = row.PopupTitle == "未知弹窗" ? "" : row.PopupTitle[..Math.Min(row.PopupTitle.Length, 80)];
        WorkflowPopupDraftDialogTitle = row.PopupTitle == "未知弹窗" ? "" : row.PopupTitle;
        WorkflowPopupDraftDismissText = "";
        WorkflowPopupDraftDismissId = "";
        WorkflowPopupDraftFeedback = "保存为停用规则。请在规则集管理中检查关闭控件后启用。";
        Update(ref _isWorkflowPopupRuleDraftOpen, true, nameof(IsWorkflowPopupRuleDraftOpen));
        Notify(nameof(WorkflowPopupDraftRuleName), nameof(WorkflowPopupDraftDialogTitle),
            nameof(WorkflowPopupDraftDismissText), nameof(WorkflowPopupDraftDismissId));
    }

    public bool SaveWorkflowPopupRuleDraft()
    {
        if (_workflowPopupDraftSource is not { CanSaveRule: true } row || ActiveWorkflowPopupRunDevice != row ||
            PopupRuleSets.FirstOrDefault(set => set.Id == row.RuleSetId) is not { } set)
        {
            WorkflowPopupDraftFeedback = "当前弹窗状态已变化，请重新选择待处理设备。";
            return false;
        }
        var popup = new ElementSelector(Text: WorkflowOptional(WorkflowPopupDraftDialogTitle.Trim()));
        var dismiss = new ElementSelector(Text: WorkflowOptional(WorkflowPopupDraftDismissText.Trim()),
            ResourceId: WorkflowOptional(WorkflowPopupDraftDismissId.Trim()));
        if (BuildPopupRule(set, null, WorkflowPopupDraftRuleName, popup, dismiss, enabled: false) is not { } rule)
        {
            WorkflowPopupDraftFeedback = PopupSettingsFeedback;
            return false;
        }
        StorePopupRuleSet(set with { Rules = [.. set.Rules, rule] }, rule.Id);
        CancelWorkflowPopupRuleDraft();
        StatusMessage = "已保存为停用规则。";
        return true;
    }

    public void CancelWorkflowPopupRuleDraft()
    {
        _workflowPopupDraftSource = null;
        WorkflowPopupDraftFeedback = "";
        Update(ref _isWorkflowPopupRuleDraftOpen, false, nameof(IsWorkflowPopupRuleDraftOpen));
    }
}

public sealed class WorkflowPopupRuleRow(WorkflowPopupRule rule)
{
    internal WorkflowPopupRule Rule { get; } = rule;
    public string Name => Rule.Name;
    public bool IsEnabled => Rule.IsEnabled;
    public string StatusLabel => Rule.IsEnabled ? "已启用" : "已停用";
    public string PopupSummary => Rule.PopupAnchor is { } anchor
        ? $"{Display(Rule.Popup)} · 确认元素 {Display(anchor)}" : Display(Rule.Popup);
    public string HandlingSummary => Rule.Dismiss is { } dismiss ? $"自动关闭 · {Display(dismiss)}" : "仅识别并暂停";

    private static string Display(ElementSelector selector) =>
        string.Join(" · ", new[] { selector.Text, selector.ResourceId, selector.ContentDescription }.Where(value => !string.IsNullOrEmpty(value)));
}

public sealed class WorkflowPopupBindingRow : ViewState
{
    private readonly Action _changed;
    private WorkflowPopupRuleSet? _selectedRuleSet;

    internal WorkflowPopupBindingRow(string packageName, IEnumerable<WorkflowPopupRuleSet> ruleSets, string? ruleSetId, Action changed)
    {
        PackageName = packageName;
        RuleSets = ruleSets.ToArray();
        _selectedRuleSet = RuleSets.FirstOrDefault(set => set.Id == ruleSetId);
        _changed = changed;
    }

    public string PackageName { get; }
    public IReadOnlyList<WorkflowPopupRuleSet> RuleSets { get; private set; }
    public WorkflowPopupRuleSet? SelectedRuleSet
    {
        get => _selectedRuleSet;
        set
        {
            if (value != null && !RuleSets.Contains(value))
                return;
            if (Update(ref _selectedRuleSet, value))
                _changed();
        }
    }

    internal void RefreshRuleSets(IEnumerable<WorkflowPopupRuleSet> sets)
    {
        var selectedId = _selectedRuleSet?.Id;
        RuleSets = sets.ToArray();
        _selectedRuleSet = RuleSets.FirstOrDefault(set => set.Id == selectedId);
        Notify(nameof(RuleSets), nameof(SelectedRuleSet));
    }
}

public sealed class WorkflowPopupRunRow : ViewState, IDisposable
{
    private readonly DeviceTile _tile;
    private WorkflowRunUpdate? _progress;
    private OperationOutcome? _outcome;
    private TaskCompletionSource<WorkflowPopupDecision>? _decision;

    internal WorkflowPopupRunRow(DeviceTile tile)
    {
        _tile = tile;
        DeviceId = tile.Device!.Id;
        _tile.PropertyChanged += TileChanged;
    }

    internal string DeviceId { get; }
    internal string? RuleSetId => _progress?.RuleSetId;
    internal bool IsFinished => _outcome != null;
    internal bool IsWaiting => _decision != null;
    public string DeviceName => _tile.Name;
    public BitmapSource? Preview => _tile.Preview;
    public string State => _outcome is { Status: OperationStatus.Unknown } ? nameof(WorkflowRunStage.PendingVerification)
        : _outcome != null ? nameof(WorkflowRunStage.Finished) : _progress?.Stage.ToString() ?? "Queued";
    public string StatusLabel => _outcome?.Status switch
    {
        OperationStatus.Succeeded => "已完成",
        OperationStatus.Failed => "失败",
        OperationStatus.Skipped => "已停止",
        OperationStatus.Unknown => "待核实",
        _ => _progress?.Stage switch
        {
            WorkflowRunStage.Running => "运行中",
            WorkflowRunStage.PopupPaused => "已暂停",
            WorkflowRunStage.CheckingRecovery => "复核中",
            WorkflowRunStage.ReadyToResume => "待继续",
            WorkflowRunStage.PendingVerification => "待核实",
            WorkflowRunStage.Finished => "已结束",
            _ => "排队中"
        }
    };
    public string StepLabel => _progress is { StepNumber: > 0 } value ? $"第 {value.StepNumber} 步 · {value.StepName}" : "等待执行";
    public string PopupTitle => _progress?.PopupTitle ?? (CanStop ? "未知弹窗" : "");
    public string ApplicationLabel => _progress?.PackageName ?? "";
    public string Reason => _outcome?.Output ?? _progress?.Message ?? "等待设备执行。";
    public string ActionState => State switch
    {
        nameof(WorkflowRunStage.PendingVerification) => "结果待核实",
        nameof(WorkflowRunStage.PopupPaused) or nameof(WorkflowRunStage.CheckingRecovery) or nameof(WorkflowRunStage.ReadyToResume) => "尚未发出",
        _ => StatusLabel
    };
    public bool CanRecheck => _decision != null && _progress?.Stage == WorkflowRunStage.PopupPaused;
    public bool CanContinue => _decision != null && _progress?.Stage == WorkflowRunStage.ReadyToResume;
    public bool CanStop => _decision != null;
    public bool CanSaveRule => CanRecheck && RuleSetId != null;

    internal void Apply(WorkflowRunUpdate update)
    {
        _progress = update;
        NotifyRunState();
    }

    internal void Complete(OperationOutcome outcome)
    {
        _outcome = outcome;
        Decide(WorkflowPopupDecision.Stop);
        NotifyRunState();
    }

    internal void AwaitDecision(WorkflowRunUpdate update, TaskCompletionSource<WorkflowPopupDecision> decision)
    {
        _decision = decision;
        Apply(update);
    }

    internal void ClearDecision(TaskCompletionSource<WorkflowPopupDecision> decision)
    {
        if (_decision == decision)
        {
            _decision = null;
            NotifyRunState();
        }
    }

    internal void Decide(WorkflowPopupDecision value)
    {
        var decision = _decision;
        if (decision == null)
            return;
        _decision = null;
        decision.TrySetResult(value);
        NotifyRunState();
    }

    private void NotifyRunState() => Notify(nameof(State), nameof(StatusLabel), nameof(StepLabel),
        nameof(PopupTitle), nameof(ApplicationLabel), nameof(Reason), nameof(ActionState),
        nameof(CanRecheck), nameof(CanContinue), nameof(CanStop), nameof(CanSaveRule));

    private void TileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DeviceTile.Preview))
            Notify(nameof(Preview));
    }

    public void Dispose()
    {
        _tile.PropertyChanged -= TileChanged;
        Decide(WorkflowPopupDecision.Stop);
    }
}
