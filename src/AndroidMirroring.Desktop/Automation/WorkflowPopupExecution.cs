namespace AndroidMirroring.Desktop;

internal enum WorkflowRunStage { Running, PopupPaused, CheckingRecovery, ReadyToResume, PendingVerification, Finished }
internal enum WorkflowPopupDecision { Verify, Continue, Stop }

internal sealed record WorkflowRunUpdate(string DeviceId, int StepNumber, string StepName, WorkflowRunStage Stage, string Message,
    string? PackageName = null, string? PopupTitle = null, string? RuleSetId = null);

internal sealed record WorkflowPopupHooks(IReadOnlyDictionary<string, WorkflowPopupRuleSet> RuleSets, Action<WorkflowRunUpdate> Report,
    Func<WorkflowRunUpdate, CancellationToken, Task<WorkflowPopupDecision>> Request);

internal sealed record WorkflowPopupPage(string PackageName, int WindowId, int DisplayId, string Key, bool HasStructure = false,
    string? StructureKey = null);
internal sealed record WorkflowPopupHit(string Key, string PackageName, string Title, int WindowId, int DisplayId, string? RuleId,
    IReadOnlyList<int>? ScopePath = null, bool ManualOnly = false);
internal sealed record WorkflowPopupObservation(string? ActivePackage, WorkflowPopupPage? Page, WorkflowPopupHit? Popup,
    int? ActiveWindowId = null, int? ActiveDisplayId = null);
internal delegate Task<WorkflowPopupPage> WorkflowForegroundCheck(ElementClient.ElementSession? session, CancellationToken token);

internal sealed class WorkflowPopupExecution(DeviceEntry device, DeviceLink link, ElementClient elements,
    IReadOnlyList<WorkflowPopupBinding> bindings, WorkflowPopupHooks hooks)
{
    private string? _package;
    private WorkflowPopupPage? _page;

    internal async Task<OperationOutcome> RunStepAsync(WorkflowStep step, IReadOnlyList<WorkflowStep> steps, int number, CancellationToken cancellationToken,
        Func<WorkflowStep, CancellationToken, WorkflowForegroundCheck?, Task<OperationOutcome>> execute,
        Func<WorkflowStep, WorkflowPopupPage, CancellationToken, ElementClient.ElementSession?, IReadOnlyList<int>?, Task<bool>> verifyTarget)
    {
        string name = string.IsNullOrWhiteSpace(step.Name) ? step.Action : step.Name;
        var update = new WorkflowRunUpdate(device.Id, number, name, WorkflowRunStage.Running, "正在执行当前步骤。");
        hooks.Report(update);
        if (step.Action is "openApp" or "home")
        {
            using var timeout = NewStepDeadline(step, cancellationToken);
            var navigation = await execute(step, timeout.Token, null).ConfigureAwait(false);
            if (navigation.Status == OperationStatus.Succeeded)
            {
                _package = step.Action == "openApp" ? step.Value.Trim() : null;
                _page = null;
            }
            return navigation;
        }
        if (_package == null && bindings.Count != 0)
        {
            using var discovery = NewStepDeadline(step, cancellationToken);
            var windows = await elements.ListWindowsAsync(link, discovery.Token).ConfigureAwait(false);
            var active = windows.FirstOrDefault(window => window.Active && window.Type == 1);
            _package = active?.PackageName ?? windows.OrderByDescending(window => window.Layer).FirstOrDefault(window =>
                window.Type == 1 && bindings.Any(binding => binding.PackageName == window.PackageName))?.PackageName;
        }
        var binding = bindings.FirstOrDefault(candidate => candidate.PackageName == _package);
        if (binding == null)
        {
            using var timeout = NewStepDeadline(step, cancellationToken);
            var outcome = await execute(step, timeout.Token, null).ConfigureAwait(false);
            if (step.Action == "back" && outcome.Status == OperationStatus.Succeeded)
                (_package, _page) = (null, null);
            return outcome;
        }
        if (!hooks.RuleSets.TryGetValue(binding.RuleSetId, out var rules) || rules.PackageName != binding.PackageName)
            return new(OperationStatus.Failed, "当前应用的弹窗规则集绑定已失效，请重新设置。");

        var enabledRules = rules.Rules.Where(rule => rule.IsEnabled).ToArray();
        var dismissed = new HashSet<string>(StringComparer.Ordinal);
        var handled = new List<string>();
        bool semanticAction = step.Action is "clickElement" or "setText" ||
            step.Action == "swipe" && !string.IsNullOrWhiteSpace(step.SwipeDirection);
        var protectedStep = semanticAction ? step with { WaitForTargetReady = true } : step;
        WorkflowPopupPage? stepPage = null;
        WorkflowPopupPage? confirmedForeground = null;
        update = update with { PackageName = binding.PackageName, RuleSetId = binding.RuleSetId };
        var deadline = NewStepDeadline(step, cancellationToken);
        try
        {
            while (true)
            {
                try
                {
                    var outcome = await execute(protectedStep, deadline.Token, BeforeReadOrActionAsync).ConfigureAwait(false);
                    if (step.Action == "back" && outcome.Status == OperationStatus.Succeeded)
                        (_package, _page) = (null, null);
                    else if (outcome.Status == OperationStatus.Succeeded && step.Action is not ("wait" or "waitElement" or "assertElement"))
                        _page = null;
                    return handled.Count == 0 ? outcome : outcome with { Output = string.Join(" ", handled.Append(outcome.Output)) };
                }
                catch (PopupDetected blocking)
                {
                    if (!step.DisablePopupAutoDismiss && !blocking.Hit.ManualOnly && blocking.Hit.RuleId is { } ruleId &&
                        dismissed.Add(ruleId) && await TryDismissAsync(blocking, ruleId, deadline.Token, cancellationToken).ConfigureAwait(false))
                    {
                        handled.Add($"已按规则收起弹窗「{blocking.Hit.Title}」。");
                        continue;
                    }

                    string reason = blocking.Hit.ManualOnly ? "已识别仅人工处理的弹层，请在手机上关闭。" :
                        blocking.Hit.RuleId == null ? "未匹配到可安全执行的弹窗规则，请在手机上处理。" :
                        step.DisablePopupAutoDismiss ? "本步骤已停用自动关闭，请在手机上处理弹窗。" :
                        "未确认弹窗已消失且页面已恢复，请在手机上核对。";
                    var paused = update with
                    {
                        Stage = WorkflowRunStage.PopupPaused, Message = reason, PopupTitle = blocking.Hit.Title
                    };
                    bool resumed = await WaitForRecoveryAsync(paused, blocking.OriginalPage, cancellationToken).ConfigureAwait(false);
                    if (!resumed)
                        return new(OperationStatus.Skipped, "已停止当前设备，受阻动作尚未发送。");
                    handled.Add($"已人工处理弹窗并复核第 {number} 步。");
                    deadline.Dispose();
                    deadline = NewStepDeadline(step, cancellationToken);
                    hooks.Report(update);
                }
            }
        }
        finally
        {
            deadline.Dispose();
        }

        async Task<WorkflowPopupPage> BeforeReadOrActionAsync(ElementClient.ElementSession? session, CancellationToken token)
        {
            await using var owned = session == null ? await elements.OpenSessionAsync(link, token).ConfigureAwait(false) : null;
            session ??= owned;
            WorkflowPopupPage? candidate = null;
            WorkflowPopupHit? unknownCandidate = null;
            int unknownSamples = 0;
            string? lastPackage = null;
            try
            {
                while (true)
                {
                    var observed = await elements.ObserveWorkflowPopupAsync(link, binding.PackageName, _page?.WindowId,
                        enabledRules, token, session).ConfigureAwait(false);
                    lastPackage = observed.ActivePackage;
                    if (observed.Popup is { } popup)
                    {
                        confirmedForeground = null;
                        candidate = null;
                        if (popup.RuleId == null && !popup.ManualOnly)
                        {
                            // 启动和切页时可能短暂出现紧凑窗口，连续读取同一未知弹窗后才暂停。
                            unknownSamples = unknownCandidate is { } previous && previous.Key == popup.Key &&
                                previous.PackageName == popup.PackageName && previous.WindowId == popup.WindowId &&
                                previous.DisplayId == popup.DisplayId ? unknownSamples + 1 : 1;
                            unknownCandidate = popup;
                            if (unknownSamples < 4)
                            {
                                await Task.Delay(200, token).ConfigureAwait(false);
                                continue;
                            }
                        }
                        var original = stepPage ?? (observed.Page is { HasStructure: true } ? observed.Page : _page);
                        var popupPage = new WorkflowPopupPage(popup.PackageName, popup.WindowId, popup.DisplayId, popup.Key);
                        // 同窗弹层须用节点路径证明动作目标属于弹层。
                        if (step.DisablePopupAutoDismiss && !popup.ManualOnly && semanticAction && popup.RuleId != null &&
                            popup.PackageName == binding.PackageName && original != null && popup.DisplayId == original.DisplayId &&
                            (popup.WindowId != original.WindowId || popup.ScopePath is { Count: > 0 }) &&
                            await CanVerifyAsync(step, popupPage, token, session, popup.ScopePath).ConfigureAwait(false))
                            return popupPage;
                        throw new PopupDetected(popup, original);
                    }

                    unknownCandidate = null;
                    unknownSamples = 0;
                    var foreground = ForegroundPage(observed, binding.PackageName);
                    if (foreground != null && (SameForeground(confirmedForeground, foreground) || SameForeground(candidate, foreground)))
                    {
                        confirmedForeground = foreground;
                        if (foreground.HasStructure)
                            _page = stepPage = foreground;
                        return foreground;
                    }

                    confirmedForeground = null;
                    candidate = foreground;
                    await Task.Delay(200, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"等待 {binding.PackageName} 的前台页面就绪超时。最后读取的前台应用：{lastPackage ?? "未知"}。");
            }
        }

        async Task<bool> TryDismissAsync(PopupDetected blocking, string ruleId, CancellationToken token, CancellationToken runToken)
        {
            try
            {
                await elements.DismissWorkflowPopupAsync(link, binding.PackageName, blocking.OriginalPage?.WindowId,
                    enabledRules, blocking.Hit.Key, ruleId, token).ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("[TARGET_NOT_READY]", StringComparison.Ordinal) ||
                error.Message.StartsWith("[ACTION_REJECTED]", StringComparison.Ordinal)) { return false; }
            catch (OperationCanceledException) when (!runToken.IsCancellationRequested) { return false; }
            try
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                    var current = await elements.ObserveWorkflowPopupAsync(link, binding.PackageName, blocking.OriginalPage?.WindowId,
                        enabledRules, token).ConfigureAwait(false);
                    if (blocking.OriginalPage is { HasStructure: true } && current.Page is { HasStructure: true } page &&
                        SameForeground(blocking.OriginalPage, page) &&
                        (current.Popup == null ? ForegroundPage(current, binding.PackageName) != null : current.Popup.Key != blocking.Hit.Key))
                        return true;
                    // 应用刚启动便出现已知弹窗时，关闭后仍由本步骤等待页面和目标就绪。
                    if (blocking.OriginalPage == null && current.Popup == null &&
                        ForegroundPage(current, binding.PackageName) is { HasStructure: true } &&
                        (semanticAction || step.Action is "wait" or "waitElement" or "assertElement"))
                        return true;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException) { }
            catch (OperationCanceledException) when (!runToken.IsCancellationRequested) { }
            return false;
        }

        async Task<bool> WaitForRecoveryAsync(WorkflowRunUpdate paused, WorkflowPopupPage? original, CancellationToken token)
        {
            var state = paused;
            while (true)
            {
                var choice = await hooks.Request(state, token).ConfigureAwait(false);
                if (choice == WorkflowPopupDecision.Stop)
                    return false;
                bool continuing = state.Stage == WorkflowRunStage.ReadyToResume && choice == WorkflowPopupDecision.Continue;
                if (!continuing && choice != WorkflowPopupDecision.Verify)
                    continue;
                hooks.Report(paused with { Stage = WorkflowRunStage.CheckingRecovery, Message = "正在复核弹窗、原页面和目标。" });
                string? problem = await RecoveryProblemAsync(original, token).ConfigureAwait(false);
                if (problem == null)
                {
                    if (continuing)
                        return true;
                    state = paused with { Stage = WorkflowRunStage.ReadyToResume, Message = "弹窗已消失，原页面和目标均已确认。" };
                }
                else
                    state = paused with { Message = problem };
            }
        }

        async Task<string?> RecoveryProblemAsync(WorkflowPopupPage? original, CancellationToken token)
        {
            if (original is not { HasStructure: true })
                return "受阻页面缺少可复核的结构信息，请停止当前设备并核对手机状态。";
            using var timeout = NewStepDeadline(step, token);
            try
            {
                await using var session = await elements.OpenSessionAsync(link, timeout.Token).ConfigureAwait(false);
                WorkflowPopupPage? recovered = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var result = await elements.ObserveWorkflowPopupAsync(link, binding.PackageName, original.WindowId,
                        enabledRules, timeout.Token, session).ConfigureAwait(false);
                    if (result.Popup != null)
                        return "当前仍有弹窗，请处理后再复核。";
                    var foreground = ForegroundPage(result, binding.PackageName);
                    if (foreground == null)
                        return "原应用的前台窗口尚未就绪，请回到原页面后再复核。";
                    if (!SameLogicalPage(original, foreground))
                        return "当前页面与受阻时不一致，请回到原页面。";
                    if (recovered != null && !SameForeground(recovered, foreground))
                        return "当前页面仍在变化，请稳定后再复核。";
                    recovered = foreground;
                    if (attempt == 0)
                        await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                }

                if (!semanticAction && step.Action is not ("waitElement" or "assertElement" or "wait" or "back"))
                    return "原页面已确认。当前动作没有元素定位条件，无法复核目标，请停止当前设备并核对手机状态。";
                IEnumerable<WorkflowStep> targetSteps = step.Action switch
                {
                    "back" => [],
                    "wait" when number >= steps.Count => [],
                    "wait" when steps[number].Action == "assertElement" => steps.Skip(number).TakeWhile(next => next.Action == "assertElement"),
                    "wait" => CanVerifyTarget(steps[number]) ? [steps[number]] : [],
                    _ => [step]
                };
                bool targetVerified = false;
                foreach (var targetStep in targetSteps)
                {
                    if (!await CanVerifyAsync(targetStep, recovered!, timeout.Token, session).ConfigureAwait(false))
                        return string.IsNullOrWhiteSpace(targetStep.Name)
                            ? "原页面已确认，但未找到唯一且就绪的目标。"
                            : $"原页面已确认，但「{targetStep.Name}」的目标尚未唯一或未就绪。";
                    targetVerified = true;
                }
                if (!targetVerified && !SameForeground(original, recovered!))
                    return "页面实例已变化，当前步骤没有可交叉复核的目标，请核对手机状态。";
                _page = stepPage = recovered;
                return null;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return "恢复复核超时，请在手机画面稳定后重试。";
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or NotSupportedException)
            {
                return $"暂时无法复核原页面。{error.Message}";
            }
        }

        async Task<bool> CanVerifyAsync(WorkflowStep targetStep, WorkflowPopupPage window, CancellationToken token,
            ElementClient.ElementSession? session,
            IReadOnlyList<int>? scopePath = null)
        {
            try { return await verifyTarget(targetStep, window, token, session, scopePath).ConfigureAwait(false); }
            catch (InvalidOperationException) { return false; }
        }
    }

    private static bool CanVerifyTarget(WorkflowStep step) =>
        WorkflowRunner.HasElementSelector(step) && (step.Action is "clickElement" or "setText" or "assertElement" or "waitElement" ||
            step.Action == "swipe" && !string.IsNullOrWhiteSpace(step.SwipeDirection));

    private static WorkflowPopupPage? ForegroundPage(WorkflowPopupObservation observed, string packageName) =>
        observed.Page is { } page && observed.ActivePackage == packageName && page.PackageName == packageName &&
        (observed.ActiveWindowId == null || observed.ActiveWindowId == page.WindowId) &&
        (observed.ActiveDisplayId == null || observed.ActiveDisplayId == page.DisplayId) ? page : null;

    private static bool SameForeground(WorkflowPopupPage? previous, WorkflowPopupPage current) =>
        previous != null && previous.PackageName == current.PackageName && previous.WindowId == current.WindowId &&
        previous.DisplayId == current.DisplayId && previous.Key == current.Key;

    private static bool SameLogicalPage(WorkflowPopupPage original, WorkflowPopupPage? current) =>
        current is { HasStructure: true } && original.PackageName == current.PackageName && original.DisplayId == current.DisplayId &&
        (SameForeground(original, current) || original.StructureKey is { Length: > 0 } && original.StructureKey == current.StructureKey);

    private static CancellationTokenSource NewStepDeadline(WorkflowStep step, CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(step.TimeoutSeconds, 1, 300)));
        return timeout;
    }

    private sealed class PopupDetected(WorkflowPopupHit hit, WorkflowPopupPage? originalPage) : Exception
    {
        public WorkflowPopupHit Hit { get; } = hit;
        public WorkflowPopupPage? OriginalPage { get; } = originalPage;
    }
}
