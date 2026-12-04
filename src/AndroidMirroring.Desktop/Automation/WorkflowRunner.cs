using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AndroidMirroring.Desktop;

public sealed class WorkflowRunner(AdbClient adb, ElementClient elements, AdbCommandRunner commands)
{
    private const int AndroidSetTextAction = 0x200000;
    private static readonly Regex PackageName = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ActivityName = new(@"^\.?[\p{L}_$][\p{L}\p{M}\p{Nd}_$]*(\.[\p{L}_$][\p{L}\p{M}\p{Nd}_$]*)*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DisplayHeader = new(@"(?:^|\s)Display:\s*mDisplayId=(\d+)\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DisplayDimensions = new(@"\bcur=(\d{1,5})x(\d{1,5})\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public Task<OperationOutcome> RunAsync(DeviceEntry device, DeviceLink link, WorkflowDefinition workflow,
        CancellationToken cancellationToken) => RunCoreAsync(device, link, workflow, null, cancellationToken);

    internal Task<OperationOutcome> RunWithPopupsAsync(DeviceEntry device, DeviceLink link, WorkflowDefinition workflow,
        WorkflowPopupHooks hooks, CancellationToken cancellationToken) => RunCoreAsync(device, link, workflow, hooks, cancellationToken);

    private async Task<OperationOutcome> RunCoreAsync(DeviceEntry device, DeviceLink link, WorkflowDefinition workflow,
        WorkflowPopupHooks? hooks, CancellationToken cancellationToken)
    {
        var steps = workflow.Steps.ToArray();
        if (steps.Length is < 1 or > 250)
            return new(OperationStatus.Failed, "工作流须包含 1 到 250 个步骤。");
        var completed = new List<string>();
        var popups = hooks == null ? null : new WorkflowPopupExecution(device, link, elements, workflow.PopupBindings, hooks);
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            OperationOutcome outcome;
            try
            {
                if (popups == null)
                {
                    using var stepTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    stepTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(step.TimeoutSeconds, 1, 300)));
                    outcome = await ExecuteStepAsync(link, step, stepTimeout.Token).ConfigureAwait(false);
                }
                else
                {
                    outcome = await popups.RunStepAsync(step, steps, index + 1, cancellationToken,
                        (action, token, before) => ExecuteStepAsync(link, action, token, before),
                        (action, page, token, session, scope) => VerifyPopupTargetAsync(link, action, page, token, session, scope)).ConfigureAwait(false);
                }
            }
            catch (DeviceCommandInterruptedException error)
            {
                outcome = new(OperationStatus.Unknown, error.Message);
            }
            catch (OperationCanceledException)
            {
                outcome = new(cancellationToken.IsCancellationRequested ? OperationStatus.Skipped : OperationStatus.Failed,
                    cancellationToken.IsCancellationRequested ? "工作流已取消。" : "步骤等待超时。");
            }
            catch (Exception error)
            {
                outcome = new(OperationStatus.Failed, error.Message);
            }
            if (outcome.Status == OperationStatus.Unknown)
                hooks?.Report(new(device.Id, index + 1, string.IsNullOrWhiteSpace(step.Name) ? step.Action : step.Name,
                    WorkflowRunStage.PendingVerification, outcome.Output));
            if (outcome.Status != OperationStatus.Succeeded)
            {
                completed.Add($"步骤 {index + 1}：{outcome.Output}");
                return outcome with { Output = string.Join("\n", completed) };
            }
            completed.Add($"步骤 {index + 1}：{outcome.Output}");
        }
        return new(OperationStatus.Succeeded, string.Join("\n", completed));
    }

    private async Task<OperationOutcome> ExecuteStepAsync(DeviceLink link, WorkflowStep step,
        CancellationToken cancellationToken, WorkflowForegroundCheck? before = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (step.WaitForTargetReady && (step.Action is "clickElement" or "setText" ||
            step.Action == "swipe" && !string.IsNullOrWhiteSpace(step.SwipeDirection)))
            return await ExecuteReadyTargetStepAsync(link, step, cancellationToken, before).ConfigureAwait(false);
        if (before != null && step.Action is not ("wait" or "waitElement" or "assertElement" or "setText"))
            await before(null, cancellationToken).ConfigureAwait(false);

        switch (step.Action)
        {
            case "wait":
                var seconds = string.IsNullOrWhiteSpace(step.Value) ? 1 :
                    int.Parse(step.Value, CultureInfo.InvariantCulture);
                if (seconds is < 0 or > 299)
                    throw new ArgumentException("等待时间须为 0 至 299 秒。");
                var duration = TimeSpan.FromSeconds(seconds);
                if (before == null)
                    await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
                else
                {
                    await using var session = await elements.OpenSessionAsync(link, cancellationToken).ConfigureAwait(false);
                    await before(session, cancellationToken).ConfigureAwait(false);
                    long started = Stopwatch.GetTimestamp();
                    var interval = TimeSpan.FromSeconds(1);
                    for (var remaining = duration; remaining > TimeSpan.Zero; remaining = duration - Stopwatch.GetElapsedTime(started))
                    {
                        await Task.Delay(remaining < interval ? remaining : interval, cancellationToken).ConfigureAwait(false);
                        await before(session, cancellationToken).ConfigureAwait(false);
                    }
                }
                return new(OperationStatus.Succeeded, "等待结束。");

            case "waitElement":
            case "assertElement":
            case "setText":
                return HasRelatedLocator(step)
                    ? await ExecuteRelatedStepAsync(link, step, cancellationToken, before).ConfigureAwait(false)
                    : await ExecuteElementStepAsync(link, step, cancellationToken, before).ConfigureAwait(false);

            case "clickElement":
                return HasRelatedLocator(step)
                    ? await ExecuteRelatedStepAsync(link, step, cancellationToken).ConfigureAwait(false)
                    : await ExecuteClickStepAsync(link, step, cancellationToken).ConfigureAwait(false);

            case "adb":
                return await commands.ExecuteAsync(link, step.Value, cancellationToken).ConfigureAwait(false);

            case "tap":
                CheckCoordinates(step.X, step.Y);
                return await RunAdbAsync(link, ["shell", "input", "tap", Number(step.X), Number(step.Y)], cancellationToken)
                    .ConfigureAwait(false);

            case "swipe":
                return await ExecuteSwipeAsync(link, step, cancellationToken).ConfigureAwait(false);

            case "back":
            case "home":
                return await RunAdbAsync(link, ["shell", "input", "keyevent", step.Action == "back" ? "4" : "3"],
                    cancellationToken).ConfigureAwait(false);

            case "openApp":
                return await OpenAppAsync(link, step.Value, cancellationToken).ConfigureAwait(false);

            default:
                return new(OperationStatus.Failed, $"不支持的流程动作：{step.Action}。");
        }
    }

    private async Task<OperationOutcome> OpenAppAsync(DeviceLink link, string packageName, CancellationToken cancellationToken)
    {
        if (!IsAppPackageName(packageName))
            return new(OperationStatus.Failed, "请填写有效的应用包名。");

        const string main = "android.intent.action.MAIN", launcher = "android.intent.category.LAUNCHER";
        string userId, component;
        try
        {
            var user = await adb.RunForDeviceAsync(link, ["shell", "am", "get-current-user"], cancellationToken).ConfigureAwait(false);
            if (user.ExitCode != 0 || !int.TryParse(user.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int currentUser))
                return new(OperationStatus.Failed, $"无法确认 {packageName} 的启动用户。{AdbClient.DescribeError(user, "读取 Android 用户失败。")}", user.ExitCode);
            userId = Number(currentUser);

            var resolved = await adb.RunForDeviceAsync(link, ["shell", "cmd", "package", "resolve-activity", "--brief",
                "--user", userId, "-a", main, "-c", launcher, "-p", packageName], cancellationToken).ConfigureAwait(false);
            if (resolved.ExitCode != 0 || resolved.Output.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
                resolved.Error.Contains("Error:", StringComparison.OrdinalIgnoreCase))
                return new(OperationStatus.Failed, $"查询 {packageName} 的启动入口失败。{AdbClient.DescribeError(resolved, "包管理器未返回入口。")}", resolved.ExitCode);

            var entries = resolved.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => !line.StartsWith("priority=", StringComparison.Ordinal)).ToArray();
            if (entries is ["No activity found"])
            {
                var installed = await adb.RunForDeviceAsync(link, ["shell", "pm", "path", "--user", userId, packageName],
                    cancellationToken).ConfigureAwait(false);
                if (installed.ExitCode == 0 && installed.Output.Split('\n', StringSplitOptions.TrimEntries)
                    .Any(line => line.StartsWith("package:/", StringComparison.Ordinal)))
                    return new(OperationStatus.Failed, $"应用 {packageName} 在 Android 用户 {userId} 下没有可用的启动入口。");
                if (installed.ExitCode is 0 or 1 && string.IsNullOrWhiteSpace(installed.Output) && string.IsNullOrWhiteSpace(installed.Error))
                    return new(OperationStatus.Failed, $"Android 用户 {userId} 未安装应用 {packageName}。");
                return new(OperationStatus.Failed, $"无法确认 {packageName} 的安装状态。{AdbClient.DescribeError(installed, "包管理器查询失败。")}", installed.ExitCode);
            }

            if (entries.Length != 1 || !entries[0].StartsWith(packageName + "/", StringComparison.Ordinal))
                return new(OperationStatus.Failed, $"无法为 Android 用户 {userId} 确定 {packageName} 的唯一启动入口。");
            component = entries[0];
            if (component.Length > 1024 || !ActivityName.IsMatch(component.AsSpan(packageName.Length + 1)))
                return new(OperationStatus.Failed, $"应用 {packageName} 的启动入口格式无效。");
        }
        catch (DeviceCommandInterruptedException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(OperationStatus.Failed, $"查询 {packageName} 的启动入口时 ADB 中断。{error.Message}");
        }

        string context = $"应用 {packageName} · Android 用户 {userId} · 启动入口 {component}";
        // adb shell 会拼接远端命令，保护内部类名中的美元符号。
        string componentArg = component.Contains('$') ? $"'{component}'" : component;
        try
        {
            var result = await RunAdbAsync(link, ["shell", "am", "start", "--user", userId, "-a", main, "-c", launcher, "-n",
                componentArg], cancellationToken).ConfigureAwait(false);
            return result with { Output = $"{context}\n{result.Output}" };
        }
        catch (DeviceCommandInterruptedException error)
        {
            return new(OperationStatus.Unknown, $"{context}\n{error.Message}");
        }
    }

    private async Task<OperationOutcome> ExecuteElementStepAsync(DeviceLink link, WorkflowStep step,
        CancellationToken cancellationToken, WorkflowForegroundCheck? before = null)
    {
        if (!HasElementSelector(step))
            throw new ArgumentException("请至少填写一个元素定位条件。");

        var selector = SelectorFor(step);
        bool dismissKeyboard = step.Action == "setText" && step.DismissKeyboardAfterInput;
        await using var session = dismissKeyboard || before != null
            ? await elements.OpenSessionAsync(link, cancellationToken).ConfigureAwait(false) : null;
        while (true)
        {
            ElementTree tree;
            try
            {
                var foreground = before == null ? null : await before(session, cancellationToken).ConfigureAwait(false);
                tree = await elements.ResolveElementAsync(link, selector, step.Action, cancellationToken, WindowOf(foreground),
                    session: session).ConfigureAwait(false);
                RequireForegroundTarget(foreground, tree);
            }
            catch (InvalidOperationException error) when ((before != null || step.Action == "waitElement") && IsWindowPreflightError(error))
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (tree.Truncated)
            {
                if (step.Action != "waitElement")
                    return new(OperationStatus.Failed, "当前窗口的元素未读取完整，无法确认目标唯一。");
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (tree.MatchedCount > 1)
                return new(OperationStatus.Failed, "定位条件匹配多个元素，请补充条件。");
            if (tree.MatchedCount == 1)
            {
                if (step.Action == "setText")
                {
                    await elements.PerformResolvedSetTextAsync(link, tree, selector, step.InputText, cancellationToken,
                        session, dismissKeyboard, step.KeyboardDismissSelector)
                        .ConfigureAwait(false);
                    return new(OperationStatus.Succeeded, dismissKeyboard ? "已核对输入内容和键盘状态。" : "手机已确认元素操作。");
                }
                return new(OperationStatus.Succeeded, "已找到目标元素。");
            }
            if (step.Action != "waitElement")
                return new(OperationStatus.Failed, selector.InputLabel == null ? "当前页面没有匹配元素。"
                    : "未找到指定标题的可输入控件。若控件需先激活，请在输入前添加点击步骤。");
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<OperationOutcome> ExecuteRelatedStepAsync(DeviceLink link, WorkflowStep step,
        CancellationToken cancellationToken, WorkflowForegroundCheck? before = null)
    {
        if (!HasElementSelector(step))
            return new(OperationStatus.Failed, "请至少填写一项目标属性，再验证关系定位。");
        await using var session = await elements.OpenSessionAsync(link, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            ElementTree tree;
            try
            {
                var foreground = before == null ? null : await before(session, cancellationToken).ConfigureAwait(false);
                tree = await elements.ResolveRelatedAsync(link, step, cancellationToken, WindowOf(foreground), session: session)
                    .ConfigureAwait(false);
                RequireForegroundTarget(foreground, tree);
            }
            catch (InvalidOperationException error) when ((before != null || step.Action == "waitElement") && IsWindowPreflightError(error))
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var failure = RelatedLocatorFailure(step, tree);
            if (failure == null)
            {
                if (step.Action is "clickElement" or "setText")
                {
                    await elements.PerformRelatedAsync(link, step, tree, cancellationToken, session).ConfigureAwait(false);
                    return new(OperationStatus.Succeeded, step.Action == "setText" && step.DismissKeyboardAfterInput
                        ? "已核对输入内容和键盘状态。" : "手机已确认关系定位操作。");
                }
                return new(OperationStatus.Succeeded, "已找到符合全部关系条件的唯一目标。");
            }
            if (step.Action != "waitElement" || !tree.Truncated && (tree.ScopeMatchCount > 1 || tree.MatchedCount != 0))
                return new(OperationStatus.Failed, failure);
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsWindowPreflightError(InvalidOperationException error) =>
        error.Message.StartsWith("[SCREEN_GEOMETRY_UNAVAILABLE]", StringComparison.Ordinal) ||
         error.Message.StartsWith("[WINDOW_UNAVAILABLE]", StringComparison.Ordinal) ||
         error.Message.StartsWith("[STALE_WINDOW]", StringComparison.Ordinal);

    private async Task<OperationOutcome> ExecuteReadyTargetStepAsync(DeviceLink link, WorkflowStep step,
        CancellationToken cancellationToken, WorkflowForegroundCheck? before = null)
    {
        bool swipe = step.Action == "swipe";
        if (swipe)
            ValidateContainerSwipe(step);
        else if (!HasElementSelector(step))
            throw new ArgumentException("请至少填写一个元素定位条件。");

        bool related = HasRelatedLocator(step);
        bool click = step.Action == "clickElement";
        var selector = SelectorFor(step);
        var anchor = click ? Optional(step.ClickAnchorText) : null;
        await using var session = await elements.OpenSessionAsync(link, cancellationToken).ConfigureAwait(false);
        ElementTree? previous = null;
        (int X, int Y, int ToX, int ToY) points;
        while (true)
        {
            try
            {
                var foreground = before == null ? null : await before(session, cancellationToken).ConfigureAwait(false);
                var current = await ReadReadyTargetAsync(window: WindowOf(foreground)).ConfigureAwait(false);
                RequireForegroundTarget(foreground, current);
                if (!IsReadyTarget(current))
                    previous = null;
                else if (previous == null || !IsSameReadyTarget(previous, current))
                    previous = current;
                else if (swipe)
                {
                    if (before != null)
                        RequireForegroundTarget(await before(session, cancellationToken).ConfigureAwait(false), current, foreground);
                    if (current.DisplayId != 0)
                        return new(OperationStatus.Failed, "可滚动容器不在主屏幕上。");
                    points = GetContainerSwipeTrack(current.Nodes[0].Bounds,
                        (current.ScreenWidth!.Value, current.ScreenHeight!.Value), step.SwipeDirection, step.SwipeDistancePercent);
                    // 普通滑动仍使用用户指定的距离和时长，发送前复核实际轨迹所在的分支。
                    var verified = await ReadReadyTargetAsync(new { points.X, points.Y, points.ToX, points.ToY },
                        (current.PackageName, current.WindowId)).ConfigureAwait(false);
                    RequireForegroundTarget(foreground, verified);
                    if (IsReadyTarget(verified) && IsSameReadyTarget(current, verified))
                        break;
                    previous = null;
                }
                else
                {
                    if (before != null)
                        RequireForegroundTarget(await before(session, cancellationToken).ConfigureAwait(false), current, foreground);
                    if (related)
                        await elements.PerformRelatedAsync(link, step, current, cancellationToken, session, checkTargetReady: true)
                            .ConfigureAwait(false);
                    else if (click)
                        await elements.PerformResolvedClickAsync(link, current, selector, anchor, step.AllowClickableAncestor,
                            cancellationToken, session, checkTargetReady: true).ConfigureAwait(false);
                    else
                        await elements.PerformResolvedSetTextAsync(link, current, selector, step.InputText,
                            cancellationToken, session, step.DismissKeyboardAfterInput, step.KeyboardDismissSelector,
                            checkTargetReady: true).ConfigureAwait(false);
                    return new(OperationStatus.Succeeded, !click && step.DismissKeyboardAfterInput
                        ? "已核对输入内容和键盘状态。" : "目标就绪，手机已确认元素操作。");
                }
            }
            catch (InvalidOperationException error) when (IsReadyTargetPreflightError(error))
            {
                // 这些错误由手机在发送点击或输入前返回，需重新取得两次连续有效的读取。
                previous = null;
            }
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        // 手势命令发出后直接返回结果，连接中断或结果不明时也不回到等待循环。
        return await RunSwipeAsync(link, points, step.DurationMilliseconds, cancellationToken).ConfigureAwait(false);

        Task<ElementTree> ReadReadyTargetAsync(object? track = null, (string PackageName, int WindowId)? window = null) => related
            ? elements.ResolveRelatedAsync(link, step, cancellationToken, window, session: session, checkTargetReady: true, swipeTrack: track)
            : click
                ? elements.ResolveClickAsync(link, selector, anchor, step.AllowClickableAncestor, cancellationToken,
                    window, session, checkTargetReady: true)
                : elements.ResolveElementAsync(link, selector, step.Action, cancellationToken,
                    window, session, checkTargetReady: true, swipeTrack: track);

        bool IsReadyTarget(ElementTree tree) => tree is
            { Truncated: false, ReadyTargetKey.Length: > 0 and <= 1024,
                DisplayId: >= 0, Rotation: >= 0, ScreenWidth: > 0, ScreenHeight: > 0,
                Nodes: [{ Enabled: true, VisibleToUser: true, Path.Count: <= 128 }] } &&
            (related ? RelatedLocatorFailure(step, tree) == null : click
                ? tree.ClickableCount == 1 && (anchor == null || tree.AnchorMatchCount == 1)
                : tree.MatchedCount == 1);
    }

    private static (string PackageName, int WindowId)? WindowOf(WorkflowPopupPage? foreground) =>
        foreground == null ? null : (foreground.PackageName, foreground.WindowId);

    private static void RequireForegroundTarget(WorkflowPopupPage? foreground, ElementTree tree, WorkflowPopupPage? previous = null)
    {
        if (foreground != null && (foreground.WindowId != tree.WindowId || foreground.DisplayId != tree.DisplayId ||
            foreground.PackageName != tree.PackageName || previous != null && previous.Key != foreground.Key))
            throw new InvalidOperationException("[STALE_WINDOW] 前台页面已变化，请重新确认目标。");
    }

    private async Task<bool> VerifyPopupTargetAsync(DeviceLink link, WorkflowStep step, WorkflowPopupPage page,
        CancellationToken cancellationToken, ElementClient.ElementSession? session, IReadOnlyList<int>? scopePath)
    {
        bool action = step.Action is "clickElement" or "setText" ||
            step.Action == "swipe" && !string.IsNullOrWhiteSpace(step.SwipeDirection);
        if (!HasElementSelector(step) || !action && step.Action is not ("waitElement" or "assertElement"))
            return false;
        bool related = HasRelatedLocator(step);
        bool click = step.Action == "clickElement";
        var window = (page.PackageName, page.WindowId);
        var selector = SelectorFor(step);
        var anchor = click ? Optional(step.ClickAnchorText) : null;
        var tree = related
            ? await elements.ResolveRelatedAsync(link, step, cancellationToken, window, session: session, checkTargetReady: action).ConfigureAwait(false)
            : click
                ? await elements.ResolveClickAsync(link, selector, anchor, step.AllowClickableAncestor, cancellationToken,
                    window, session, checkTargetReady: true).ConfigureAwait(false)
                : await elements.ResolveElementAsync(link, selector, step.Action, cancellationToken, window, session,
                    checkTargetReady: action).ConfigureAwait(false);
        return !tree.Truncated && tree.PackageName == page.PackageName && tree.WindowId == page.WindowId &&
            tree.DisplayId == page.DisplayId && tree.Nodes is [{ Enabled: true, VisibleToUser: true } node] &&
            (scopePath is not { Count: > 0 } || node.Path is { } path && path.Count >= scopePath.Count &&
                path.Take(scopePath.Count).SequenceEqual(scopePath)) &&
            (!action || !string.IsNullOrWhiteSpace(tree.ReadyTargetKey)) &&
            (related ? RelatedLocatorFailure(step, tree) == null
                : click ? tree.ClickableCount == 1 && (anchor == null || tree.AnchorMatchCount == 1) : tree.MatchedCount == 1);
    }

    private static bool IsSameReadyTarget(ElementTree previous, ElementTree current)
    {
        var oldNode = previous.Nodes[0];
        var node = current.Nodes[0];
        // 只比较目标本身，避免页面其他区域的行情刷新重置等待。
        return previous.PackageName == current.PackageName && previous.WindowId == current.WindowId &&
            previous.DisplayId == current.DisplayId && previous.Rotation == current.Rotation &&
            previous.ScreenWidth == current.ScreenWidth && previous.ScreenHeight == current.ScreenHeight &&
            previous.ReadyTargetKey == current.ReadyTargetKey && oldNode.Bounds == node.Bounds &&
            oldNode.ResourceId == node.ResourceId && oldNode.ClassName == node.ClassName &&
            oldNode.Path!.SequenceEqual(node.Path!);
    }

    private static bool IsReadyTargetPreflightError(InvalidOperationException error)
    {
        string message = error.Message;
        int end = message.IndexOf(']');
        return end > 0 && message[..(end + 1)] is
            "[TARGET_NOT_READY]" or "[SCREEN_GEOMETRY_UNAVAILABLE]" or "[WINDOW_UNAVAILABLE]" or "[STALE_WINDOW]" or
            "[STALE_ELEMENT]" or "[NODE_UNAVAILABLE]" or "[ELEMENT_NOT_FOREGROUND]" or "[WINDOW_NOT_FOREGROUND]" or
            "[TREE_LIMIT]" or "[AMBIGUOUS_ELEMENT]" or "[AMBIGUOUS_SCOPE]" or "[AMBIGUOUS_ANCHOR]" or "[ANCHOR_NOT_FOUND]" or
            "[ELEMENT_NOT_FOUND]" or "[SCOPE_NOT_FOUND]" or "[ACTION_UNAVAILABLE]";
    }

    internal static bool HasRelatedLocator(WorkflowStep step) => step.Scope != null || step.Relations is { Length: > 0 };

    internal static string? RelatedLocatorFailure(WorkflowStep step, ElementTree tree)
    {
        if (tree.Truncated) return "核验未完成，无法确认关系定位唯一。请缩小范围或等画面稳定后重试。";
        if (step.Scope != null && tree.ScopeMatchCount != 1)
            return tree.ScopeMatchCount == 0 ? "范围条件没有匹配到节点，请核对上级容器。"
                : $"范围条件匹配了 {tree.ScopeMatchCount} 个节点，请指定唯一的上级容器。";
        if (tree.MatchedCount != 1)
            return tree.MatchedCount == 0 ? "当前范围没有符合全部关系条件的目标。"
                : $"关系条件匹配多个目标（{tree.MatchedCount} 个），请补充条件。";
        return tree.EligibleCount == 1 ? null : "唯一目标当前不支持所选动作。";
    }

    private async Task<OperationOutcome> ExecuteClickStepAsync(DeviceLink link, WorkflowStep step,
        CancellationToken cancellationToken)
    {
        if (!HasElementSelector(step))
            throw new ArgumentException("请至少填写一个元素定位条件。");

        var selector = SelectorFor(step);
        var anchorText = Optional(step.ClickAnchorText);
        var tree = await elements.ResolveClickAsync(link, selector, anchorText, step.AllowClickableAncestor, cancellationToken)
            .ConfigureAwait(false);
        if (tree.Truncated)
            return new(OperationStatus.Failed, "当前页面的元素未读取完整，无法确认点击目标唯一。");
        if (anchorText != null && tree.AnchorMatchCount != 1)
            return new(OperationStatus.Failed, tree.AnchorMatchCount == 0 ? "当前页面未找到行标题锚点。" : "行标题锚点有多个匹配，请补充条件。");
        if (tree.ClickableCount == 0)
            return new(OperationStatus.Failed, "当前页面没有可点击的匹配元素。");
        if (tree.ClickableCount > 1)
            return new(OperationStatus.Failed, "定位条件匹配多个可点击元素，请补充条件。");

        // 手机在执行前重新定位，并检查活动窗口是否与本次验证一致。
        await elements.PerformResolvedClickAsync(link, tree, selector, anchorText, step.AllowClickableAncestor, cancellationToken)
            .ConfigureAwait(false);
        return new(OperationStatus.Succeeded, "手机已确认元素操作。");
    }

    internal static bool IsAppPackageName(string? value) => value is { Length: > 0 and <= 255 } && PackageName.IsMatch(value);

    internal static bool HasElementSelector(WorkflowStep step) =>
        !string.IsNullOrWhiteSpace(step.ResourceId) || !string.IsNullOrWhiteSpace(step.Value) ||
        !string.IsNullOrWhiteSpace(step.ContentDescription) || !string.IsNullOrWhiteSpace(step.ClassName) ||
        step.Action == "setText" && !string.IsNullOrWhiteSpace(step.InputLabel);

    internal static ElementSelector SelectorFor(WorkflowStep step) =>
        new(Optional(step.ResourceId), Optional(step.Value), Optional(step.ContentDescription), Optional(step.ClassName),
            InputLabel: step.Action == "setText" ? Optional(step.InputLabel) : null);

    internal static bool CanSetText(ElementNode node) =>
        node.Actions?.Any(action => action.Id == AndroidSetTextAction) ?? node.Editable;

    private async Task<OperationOutcome> ExecuteSwipeAsync(DeviceLink link, WorkflowStep step,
        CancellationToken cancellationToken)
    {
        (int X, int Y, int ToX, int ToY) points = (step.X, step.Y, step.ToX, step.ToY);
        if (!string.IsNullOrWhiteSpace(step.SwipeDirection))
        {
            ValidateContainerSwipe(step);

            bool related = HasRelatedLocator(step);
            var tree = related
                ? await elements.ResolveRelatedAsync(link, step, cancellationToken).ConfigureAwait(false)
                : await elements.ResolveElementAsync(link, SelectorFor(step), step.Action, cancellationToken).ConfigureAwait(false);
            if (related && RelatedLocatorFailure(step, tree) is { } failure)
                return new(OperationStatus.Failed, failure);
            if (tree.Truncated)
                return new(OperationStatus.Failed, "当前元素树已截断，无法确认容器唯一，请改用画面轨迹。");
            if (tree.MatchedCount > 1)
                return new(OperationStatus.Failed, "定位条件匹配多个可滚动容器，请补充条件。");
            if (tree.MatchedCount == 0)
                return new(OperationStatus.Failed, "当前页面没有匹配的可滚动容器。");
            if (tree.DisplayId is not (null or 0))
                return new(OperationStatus.Failed, "可滚动容器不在主屏幕上。");

            var size = tree.ScreenWidth is > 0 && tree.ScreenHeight is > 0
                ? (tree.ScreenWidth.Value, tree.ScreenHeight.Value)
                : tree.CapturedAtUnixMs == null
                    ? await ReadDisplaySizeAsync(link, cancellationToken).ConfigureAwait(false)
                    : throw new InvalidOperationException("采集期间手机画面发生变化，请刷新后重试。");
            points = GetContainerSwipeTrack(tree.Nodes[0].Bounds, size, step.SwipeDirection, step.SwipeDistancePercent);
        }
        else if (step.RelativeSwipe is { } track)
        {
            if (!IsRelativeCoordinate(track.X) || !IsRelativeCoordinate(track.Y) ||
                !IsRelativeCoordinate(track.ToX) || !IsRelativeCoordinate(track.ToY))
                throw new ArgumentException("画面轨迹坐标须为 0 至 1 的比例值。");
            var (width, height) = await ReadDisplaySizeAsync(link, cancellationToken).ConfigureAwait(false);
            points = (ToPixel(track.X, width), ToPixel(track.Y, height),
                ToPixel(track.ToX, width), ToPixel(track.ToY, height));
            if (points.X == points.ToX && points.Y == points.ToY)
                throw new ArgumentException("滑动轨迹过短，请重新采集。");
        }
        else
        {
            CheckCoordinates(step.X, step.Y);
            CheckCoordinates(step.ToX, step.ToY);
        }
        return await RunSwipeAsync(link, points, step.DurationMilliseconds, cancellationToken).ConfigureAwait(false);
    }

    private Task<OperationOutcome> RunSwipeAsync(DeviceLink link, (int X, int Y, int ToX, int ToY) points, int duration,
        CancellationToken cancellationToken) => RunAdbAsync(link,
            ["shell", "input", "swipe", Number(points.X), Number(points.Y), Number(points.ToX), Number(points.ToY),
             Number(Math.Clamp(duration, 1, 10_000))], cancellationToken);

    private static void ValidateContainerSwipe(WorkflowStep step)
    {
        if (!HasElementSelector(step) || step.RelativeSwipe != null)
            throw new ArgumentException("请为容器滑动填写定位条件，并选择一种滑动方式。");
        if (step.SwipeDirection is not ("up" or "down" or "left" or "right") ||
            step.SwipeDistancePercent is < 1 or > 100)
            throw new ArgumentException("请选择有效的手指滑动方向，距离须为 1% 至 100%。");
    }

    private static bool IsRelativeCoordinate(double value) => value is >= 0 and <= 1;

    private async Task<(int Width, int Height)> ReadDisplaySizeAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        try
        {
            // wm size 返回自然方向。工作流轨迹需要按当前横竖屏的逻辑尺寸换算。
            var result = await adb.RunForDeviceAsync(link, ["shell", "dumpsys", "window", "displays"], cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode == 0 && ParseDefaultDisplaySize(result.Output) is { } size)
                return size;
        }
        catch (DeviceCommandInterruptedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        throw new InvalidOperationException("无法读取手机主屏幕的当前尺寸，请检查连接后重试。");
    }

    internal static (int Width, int Height)? ParseDefaultDisplaySize(string output)
    {
        using var reader = new StringReader(output);
        bool mainDisplay = false;
        while (reader.ReadLine() is { } line)
        {
            var header = DisplayHeader.Match(line);
            if (header.Success)
                mainDisplay = header.Groups[1].Value == "0";
            if (!mainDisplay)
                continue;
            var match = DisplayDimensions.Match(line);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int width) && width > 0 &&
                int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int height) && height > 0)
                return (width, height);
        }
        return null;
    }

    private static int ToPixel(double ratio, int size) => Math.Min(size - 1, (int)(ratio * size));

    internal static (int X, int Y, int ToX, int ToY) GetContainerSwipeTrack(ElementBounds bounds,
        (int Width, int Height) screen, string direction, int distancePercent)
    {
        int left = Math.Clamp(bounds.Left, 0, screen.Width);
        int top = Math.Clamp(bounds.Top, 0, screen.Height);
        int right = Math.Clamp(bounds.Right, 0, screen.Width);
        int bottom = Math.Clamp(bounds.Bottom, 0, screen.Height);
        bool vertical = direction is "up" or "down";
        int first = vertical ? top : left;
        int span = (vertical ? bottom : right) - first - 1;
        if (right <= left || bottom <= top || span < 1)
            throw new InvalidOperationException("可滚动容器的可见范围过小，无法完成滑动。");

        // 将滑动轨迹放在可见区域中间，并留出边缘以避开系统手势。
        int travel = span - 2 * (span / 10);
        int distance = Math.Max(1, (int)Math.Round(travel * distancePercent / 100.0));
        int start = first + (span - distance) / 2;
        int end = start + distance;
        if (direction is "up" or "left")
            (start, end) = (end, start);
        int center = vertical ? left + (right - left - 1) / 2 : top + (bottom - top - 1) / 2;
        return vertical ? (center, start, center, end) : (start, center, end, center);
    }

    private async Task<OperationOutcome> RunAdbAsync(DeviceLink link, IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        var result = await adb.RunForDeviceAsync(link, args, cancellationToken).ConfigureAwait(false);
        if (AdbClient.IsUncertainDeviceResult(result))
            return new(OperationStatus.Unknown, "设备连接在命令执行期间断开，请核实操作结果。", result.ExitCode);
        if (result.ExitCode != 0 || result.Output.Contains("Error:", StringComparison.OrdinalIgnoreCase)
            || result.Error.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            return new(OperationStatus.Failed, AdbClient.DescribeError(result, "ADB 操作失败。"), result.ExitCode);
        return new(OperationStatus.Succeeded, string.IsNullOrWhiteSpace(result.Output) ? "命令已执行。" : result.Output.Trim(),
            result.ExitCode);
    }

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);
    private static void CheckCoordinates(int x, int y)
    {
        if (x < 0 || y < 0)
            throw new ArgumentException("屏幕坐标不得为负数。");
    }
}
