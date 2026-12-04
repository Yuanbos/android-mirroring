using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AndroidMirroring.Desktop;

public sealed class ElementClient(AdbClient adb)
{
    private const string AgentPackage = "org.example.androidmirroring.agent";
    private const string AgentService = ".ElementAccessibilityService";
    private const string AgentApkName = "AndroidMirroring.Agent-debug.apk";
    private const string SocketName = "androidmirroring.elements";
    private const int ProtocolVersion = 2;
    private const int MaxCaptureNodes = 8192;
    private const int MaxCaptureBytes = 16 * 1024 * 1024;
    private const int MaxPageNodes = 128;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private readonly Dictionary<string, (SemaphoreSlim Gate, int Users)> _requests = new(StringComparer.Ordinal);
    private readonly Lazy<(long Code, string Name)?> _bundledAgentVersion =
        new(() => ReadBundledAgentVersion(Path.Combine(AppContext.BaseDirectory, AgentApkName)));

    internal bool HasBundledAgentVersion => _bundledAgentVersion.Value.HasValue;

    internal async Task<ElementAgentVersionCheck> CheckAgentVersionAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        if (_bundledAgentVersion.Value is not { } bundled)
            return new(ElementAgentVersionState.Unknown, "无法读取桌面内置元素服务版本。");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            int user = await ReadAndroidNumberAsync(link, ["shell", "am", "get-current-user"],
                "无法读取当前 Android 用户。", timeout.Token).ConfigureAwait(false);
            if (!await IsAgentInstalledAsync(link, user, timeout.Token).ConfigureAwait(false))
                return new(ElementAgentVersionState.Missing, $"当前 Android 用户未安装元素服务，桌面内置 {DisplayVersion(bundled)}。");

            var result = await adb.RunForDeviceAsync(link, ["shell", "dumpsys", "package", AgentPackage],
                timeout.Token).ConfigureAwait(false);
            if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
                ReadInstalledAgentVersion(result.Output) is not { } installed)
                return new(ElementAgentVersionState.Unknown, "无法确认手机上的元素服务版本。");

            string deviceVersion = DisplayVersion(installed);
            string bundledVersion = DisplayVersion(bundled);
            return installed.Code.CompareTo(bundled.Code) switch
            {
                < 0 => new(ElementAgentVersionState.UpdateAvailable, $"元素服务 {deviceVersion}，桌面内置 {bundledVersion}，可更新。"),
                > 0 => new(ElementAgentVersionState.Newer, $"元素服务 {deviceVersion}，高于桌面内置 {bundledVersion}。"),
                _ => new(ElementAgentVersionState.Current, $"元素服务 {deviceVersion}，已是桌面内置最新版。")
            };
        }
        catch (Exception error) when (error is InvalidOperationException or DeviceCommandInterruptedException or
            IOException or System.ComponentModel.Win32Exception or OperationCanceledException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(ElementAgentVersionState.Unknown, "暂时无法确认手机上的元素服务版本。");
        }
    }

    private static string DisplayVersion((long Code, string Name) version) =>
        version.Name.Length == 0 ? $"版本号 {version.Code}" : version.Name;

    internal static (long Code, string Name)? ReadInstalledAgentVersion(string output)
    {
        bool packageFound = false;
        long code = 0;
        string name = "";
        foreach (var entry in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (entry.StartsWith("Package [", StringComparison.Ordinal))
            {
                if (packageFound)
                    break;
                packageFound = entry.StartsWith($"Package [{AgentPackage}] (", StringComparison.Ordinal);
            }
            else if (packageFound && entry.StartsWith("versionCode=", StringComparison.Ordinal) && code == 0)
            {
                var value = entry.AsSpan("versionCode=".Length);
                int separator = value.IndexOf(' ');
                if (!long.TryParse(separator < 0 ? value : value[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out code))
                    return null;
            }
            else if (packageFound && entry.StartsWith("versionName=", StringComparison.Ordinal) && name.Length == 0)
            {
                var value = entry["versionName=".Length..];
                if (value.Length <= 128 && value != "null")
                    name = value;
            }
            if (code > 0 && name.Length != 0)
                break;
        }
        return code > 0 ? (code, name) : null;
    }

    internal static (long Code, string Name)? ReadBundledAgentVersion(string apk)
    {
        try
        {
            if (!File.Exists(apk))
                return null;
            using var archive = ZipFile.OpenRead(apk);
            if (archive.GetEntry("AndroidManifest.xml") is not { Length: > 8 and <= 131072 } manifest)
                return null;
            var bytes = new byte[(int)manifest.Length];
            using var stream = manifest.Open();
            stream.ReadExactly(bytes);
            return ReadAgentManifest(bytes);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    // 直接读取 APK 的二进制清单，发布和版本检测都无需额外安装 Android SDK。
    private static (long Code, string Name)? ReadAgentManifest(ReadOnlySpan<byte> xml)
    {
        const ushort xmlDocument = 0x0003, stringPool = 0x0001, startElement = 0x0102;
        const string android = "http://schemas.android.com/apk/res/android";
        int length = checked((int)ReadManifestUInt(xml, 4));
        if (ReadManifestUShort(xml, 0) != xmlDocument || length != xml.Length)
            return null;
        ReadOnlySpan<byte> strings = default;
        for (int offset = ReadManifestUShort(xml, 2); offset <= length - 8;)
        {
            var remaining = xml[offset..];
            ushort type = ReadManifestUShort(remaining, 0);
            int header = ReadManifestUShort(remaining, 2);
            int size = checked((int)ReadManifestUInt(remaining, 4));
            if (header < 8 || size < header || size > remaining.Length)
                return null;
            var chunk = remaining[..size];
            if (type == stringPool)
                strings = chunk;
            if (type == startElement)
            {
                var element = chunk[header..];
                if (ReadManifestString(strings, ReadManifestUInt(element, 4)) != "manifest")
                    return null;
                int first = ReadManifestUShort(element, 8), stride = ReadManifestUShort(element, 10);
                int count = ReadManifestUShort(element, 12);
                if (first < 20 || stride < 20 || (long)first + (long)stride * count > element.Length)
                    return null;
                string? package = null;
                string name = "";
                uint code = 0, major = 0;
                for (int index = 0; index < count; index++)
                {
                    var attribute = element.Slice(first + index * stride, stride);
                    uint ns = ReadManifestUInt(attribute, 0);
                    string? attributeName = ReadManifestString(strings, ReadManifestUInt(attribute, 4));
                    byte dataType = attribute[15];
                    uint data = ReadManifestUInt(attribute, 16);
                    if (ns == uint.MaxValue && attributeName == "package" && dataType == 3)
                        package = ReadManifestString(strings, data);
                    else if (ReadManifestString(strings, ns) == android)
                    {
                        if (attributeName == "versionName" && dataType == 3)
                            name = ReadManifestString(strings, data) ?? "";
                        else if (attributeName == "versionCode" && dataType is 16 or 17)
                            code = data;
                        else if (attributeName == "versionCodeMajor" && dataType is 16 or 17)
                            major = data;
                    }
                }
                return package == AgentPackage && major <= int.MaxValue && (major != 0 || code != 0)
                    ? (((long)major << 32) | code, name.Length <= 128 ? name : "") : null;
            }
            offset += size;
        }
        return null;
    }

    private static string? ReadManifestString(ReadOnlySpan<byte> pool, uint index)
    {
        if (pool.Length < 28 || index >= ReadManifestUInt(pool, 8))
            return null;
        int header = ReadManifestUShort(pool, 2);
        int offset = checked((int)ReadManifestUInt(pool, 20) +
            (int)ReadManifestUInt(pool, checked(header + (int)index * 4)));
        var value = pool[offset..];
        if ((ReadManifestUInt(pool, 16) & 0x100) != 0)
        {
            int position = (value[0] & 0x80) == 0 ? 1 : 2;
            int length = value[position++];
            if ((length & 0x80) != 0)
                length = (length & 0x7F) << 8 | value[position++];
            return Encoding.UTF8.GetString(value.Slice(position, length));
        }
        int chars = ReadManifestUShort(value, 0);
        int bytes = 2;
        if ((chars & 0x8000) != 0)
        {
            chars = (chars & 0x7FFF) << 16 | ReadManifestUShort(value, 2);
            bytes = 4;
        }
        return Encoding.Unicode.GetString(value.Slice(bytes, checked(chars * 2)));
    }

    private static ushort ReadManifestUShort(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint ReadManifestUInt(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    public async Task<bool> IsAgentInstalledAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        try
        {
            var userId = await ReadAndroidNumberAsync(link, ["shell", "am", "get-current-user"],
                "无法读取当前 Android 用户。", cancellationToken).ConfigureAwait(false);
            return await IsAgentInstalledAsync(link, userId, cancellationToken).ConfigureAwait(false);
        }
        catch (DeviceCommandInterruptedException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("ADB 查询中断，无法确认元素服务是否已安装。", error);
        }
    }

    public async Task<bool> IsAgentAccessibilityEnabledAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        try
        {
            var userId = await ReadAndroidNumberAsync(link, ["shell", "am", "get-current-user"],
                "无法读取当前 Android 用户。", cancellationToken).ConfigureAwait(false);
            var result = await adb.RunForDeviceAsync(link,
                ["shell", "settings", "--user", userId.ToString(CultureInfo.InvariantCulture), "get", "secure", "enabled_accessibility_services"],
                cancellationToken).ConfigureAwait(false);
            var setting = result.Output.Trim();
            var components = setting.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
                setting is not ("" or "null") && (setting.Contains('\n') || components.Any(component => !component.Contains('/'))))
                throw new InvalidOperationException($"无法确认无障碍服务是否启用。{AdbClient.DescribeError(result, "Android 设置查询失败。")}");
            return components.Contains($"{AgentPackage}/{AgentService}", StringComparer.Ordinal) ||
                components.Contains($"{AgentPackage}/{AgentPackage}{AgentService}", StringComparer.Ordinal);
        }
        catch (DeviceCommandInterruptedException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("ADB 查询中断，无法确认无障碍服务是否启用。", error);
        }
    }

    public async Task<OperationOutcome> InstallAgentAsync(DeviceLink link, CancellationToken cancellationToken, bool update = false)
    {
        var apk = Path.Combine(AppContext.BaseDirectory, AgentApkName);
        if (!File.Exists(apk))
            return new(OperationStatus.Failed, $"安装包缺失。请使用包含 {AgentApkName} 的完整发布包。");

        bool installStarted = false;
        try
        {
            var userId = await ReadAndroidNumberAsync(link, ["shell", "am", "get-current-user"],
                "无法读取当前 Android 用户。", cancellationToken).ConfigureAwait(false);
            bool installed = await IsAgentInstalledAsync(link, userId, cancellationToken).ConfigureAwait(false);
            if (installed && !update)
                return new(OperationStatus.Skipped, "当前 Android 用户已安装元素服务。");

            var userArgument = userId.ToString(CultureInfo.InvariantCulture);
            string[] arguments;
            if (installed)
            {
                arguments = ["install", "-r", "--user", userArgument, apk];
            }
            else
            {
                var apiLevel = await ReadAndroidNumberAsync(link, ["shell", "getprop", "ro.build.version.sdk"],
                    "无法读取 Android 系统版本。", cancellationToken).ConfigureAwait(false);
                // Android 9 起默认覆盖同包名应用。Android 8 不支持 -R，且默认保留既有应用。
                arguments = apiLevel >= 28 ? ["install", "-R", "--user", userArgument, apk] : ["install", "--user", userArgument, apk];
            }
            installStarted = true;
            var result = await adb.RunForDeviceAsync(link, arguments, cancellationToken).ConfigureAwait(false);
            var reason = AdbClient.DescribeError(result, "手机没有返回明确的安装结果。");
            if (result.ExitCode == 0 && result.Output.Split('\n', StringSplitOptions.TrimEntries).Contains("Success", StringComparer.Ordinal))
                return new(OperationStatus.Succeeded, installed ? "元素服务已更新，请检查手机上的无障碍授权。"
                    : "元素服务已安装，请在手机的无障碍设置中手动启用。", result.ExitCode);
            if (result.ExitCode == 0 || AdbClient.IsUncertainDeviceResult(result))
                return new(OperationStatus.Unknown, $"安装结果待核实，请查看手机。{reason}", result.ExitCode);
            if (reason.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase))
                return new(OperationStatus.Failed, "手机上的元素服务版本更高，已保留现有版本。", result.ExitCode);
            if (reason.Contains("INSTALL_FAILED_ALREADY_EXISTS", StringComparison.OrdinalIgnoreCase))
                return new(OperationStatus.Failed, "设备已有同包名应用，当前 Android 用户的安装未能完成，请在手机上核对。", result.ExitCode);
            if (reason.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("INSTALL_FAILED_VERIFICATION", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("INSTALL_FAILED_ABORTED", StringComparison.OrdinalIgnoreCase))
                return new(OperationStatus.Failed, $"手机拦截或取消了安装，请查看手机上的安装提示。{reason}", result.ExitCode);
            return new(OperationStatus.Failed, $"元素服务安装失败。{reason}", result.ExitCode);
        }
        catch (DeviceCommandInterruptedException error)
        {
            if (installStarted)
                return new(OperationStatus.Unknown, $"安装过程因 ADB 中断而未确认，请查看手机。{error.Message}");
            cancellationToken.ThrowIfCancellationRequested();
            return new(OperationStatus.Failed, $"安装前的 ADB 查询失败。{error.Message}");
        }
        catch (InvalidOperationException error)
        {
            return new(OperationStatus.Failed, error.Message);
        }
    }

    private async Task<bool> IsAgentInstalledAsync(DeviceLink link, int userId, CancellationToken cancellationToken)
    {
        var result = await adb.RunForDeviceAsync(link,
            ["shell", "cmd", "package", "list", "packages", "--user", userId.ToString(CultureInfo.InvariantCulture), AgentPackage],
            cancellationToken).ConfigureAwait(false);
        var packages = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
            packages.Any(line => !line.StartsWith("package:", StringComparison.Ordinal)))
            throw new InvalidOperationException($"无法确认元素服务是否已安装。{AdbClient.DescribeError(result, "包管理器查询失败。")}");
        return packages.Contains($"package:{AgentPackage}", StringComparer.Ordinal);
    }

    private async Task<int> ReadAndroidNumberAsync(DeviceLink link, string[] arguments, string message, CancellationToken cancellationToken)
    {
        var result = await adb.RunForDeviceAsync(link, arguments, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
            !int.TryParse(result.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new InvalidOperationException($"{message}{AdbClient.DescribeError(result, "ADB 查询失败。")}");
        return value;
    }

    public async Task<IReadOnlyList<ElementWindow>> ListWindowsAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId,
            new { requestId, operation = "listWindows" }, false, cancellationToken).ConfigureAwait(false);
        var windows = result.TryGetProperty("windows", out var entries) && entries.ValueKind == JsonValueKind.Array
            ? entries.Deserialize<ElementWindow[]>(JsonOptions) : null;
        if (windows is not { Length: <= 64 } || windows.Any(window => window == null || window.WindowId < 0 || window.DisplayId < 0) ||
            windows.Select(window => (window.DisplayId, window.WindowId)).Distinct().Count() != windows.Length)
            throw new InvalidDataException("元素服务返回了无效的窗口列表。");
        return windows;
    }

    internal async Task<WorkflowPopupObservation> ObserveWorkflowPopupAsync(DeviceLink link, string packageName, int? expectedPageWindowId,
        IReadOnlyList<WorkflowPopupRule> rules, CancellationToken cancellationToken, ElementSession? session = null)
    {
        string requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId, new
        {
            requestId, operation = "observeWorkflowPopup", packageName, expectedPageWindowId,
            rules = rules.Select(rule => new { rule.Id, rule.Popup, rule.Dismiss, rule.PopupAnchor })
        }, false, cancellationToken, session, requiresWorkflowPopups: true,
            requiresWorkflowPopupRecognition: rules.Any(rule => rule.Dismiss == null)).ConfigureAwait(false);
        var observation = result.Deserialize<WorkflowPopupObservation>(JsonOptions);
        if (observation == null || observation.ActiveWindowId is < 0 || observation.ActiveDisplayId is < 0 ||
            observation.Page is { } page && (page.PackageName != packageName || page.WindowId < 0 || page.DisplayId < 0 ||
                page.Key is not { Length: > 0 and <= 1024 } || page.StructureKey is { Length: 0 or > 1024 }) ||
            observation.Popup is { } popup && (popup.Key is not { Length: > 0 and <= 1024 } ||
                popup.PackageName is not { Length: > 0 } || popup.Title is not { Length: > 0 and <= 512 } ||
                popup.WindowId < 0 || popup.DisplayId < 0 || popup.ScopePath is { } path &&
                (path.Count > 128 || path.Any(index => index < 0)) || (popup.RuleId != null || popup.ManualOnly) &&
                (popup.PackageName != packageName || !rules.Any(rule => rule.Id == popup.RuleId && popup.ManualOnly == (rule.Dismiss == null)))))
            throw new InvalidDataException("手机返回了无效的弹窗核验结果。");
        return observation;
    }

    internal async Task DismissWorkflowPopupAsync(DeviceLink link, string packageName, int? expectedPageWindowId,
        IReadOnlyList<WorkflowPopupRule> rules, string popupKey, string ruleId, CancellationToken cancellationToken)
    {
        if (!rules.Any(rule => rule.Id == ruleId && rule.Dismiss != null))
            throw new InvalidOperationException("[ACTION_REJECTED] 此弹层必须由人工处理。");
        string requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId, new
        {
            requestId, operation = "dismissWorkflowPopup", packageName, expectedPageWindowId, popupKey, ruleId,
            rules = rules.Select(rule => new { rule.Id, rule.Popup, rule.Dismiss, rule.PopupAnchor })
        }, true, cancellationToken, requiresWorkflowPopups: true,
            requiresWorkflowPopupRecognition: rules.Any(rule => rule.Dismiss == null)).ConfigureAwait(false);
        if (!result.TryGetProperty("performed", out var performed) || performed.ValueKind != JsonValueKind.True)
            throw new DeviceCommandInterruptedException("弹窗关闭请求已发送，结果须核实。",
                new InvalidDataException("手机未返回明确的关闭结果。"));
    }

    public async Task<ElementTree> CaptureTreeAsync(DeviceLink link, CancellationToken cancellationToken, int? windowId = null,
        int? displayId = null, bool includeLayoutNodes = false, IReadOnlyList<int>? rootPath = null, Action<ElementTree>? onPage = null,
        bool requireForeground = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(32));
        await using var session = await OpenSessionAsync(link, budget.Token).ConfigureAwait(false);
        List<ElementNode> nodes = [];
        var indices = new Dictionary<int, ElementNode>();
        var slots = new HashSet<(int Parent, int Slot)>();
        IReadOnlyList<int> expectedPath = rootPath ?? [];
        ElementTree? first = null;
        ElementTree? page = null;
        string? snapshotId = null;
        int? cursor = null;
        int bytes = 0;
        try
        {
            for (int batch = 0; ; batch++)
            {
                string requestId = Guid.NewGuid().ToString("N");
                object request = batch == 0
                    ? new { requestId, operation = "beginCapture", windowId, displayId, includeLayoutNodes, rootPath,
                        requireForeground = requireForeground ? (bool?)true : null }
                    : new { requestId, operation = "readCapture", snapshotId, cursor };
                var result = await session.SendAsync(requestId, request, false, budget.Token, retryReads: false).ConfigureAwait(false);
                page = result.Deserialize<ElementTree>(JsonOptions);
                if (page is not { SnapshotId: { } id, Nodes: { Count: <= MaxPageNodes }, WindowId: >= 0,
                    Revision: >= 0, ScopeRootPath: { }, UnreadableChildren: >= 0, DepthLimitedBranches: >= 0 } ||
                    !Guid.TryParseExact(id, "N", out _) || !expectedPath.SequenceEqual(page.ScopeRootPath) ||
                    windowId.HasValue && windowId != page.WindowId || displayId.HasValue && displayId != page.DisplayId ||
                    page.NextCursor is { } next && (!page.Truncated || next <= (cursor ?? -1)))
                    throw new InvalidDataException("手机返回了无效的元素采集批次。");
                snapshotId ??= id;
                first ??= page;
                if (snapshotId != id || (page.WindowId, page.PackageName, page.DisplayId, page.Rotation, page.Revision,
                        page.ScreenWidth, page.ScreenHeight) != (first.WindowId, first.PackageName, first.DisplayId, first.Rotation,
                        first.Revision, first.ScreenWidth, first.ScreenHeight))
                    throw new InvalidDataException("手机返回了不同快照的元素数据，请重新采集。");

                bytes += session.LastResponseByteCount;
                if (nodes.Count + page.Nodes.Count > MaxCaptureNodes || bytes > MaxCaptureBytes || batch >= 2048)
                    return page with { Nodes = nodes, NextCursor = null, Truncated = true, CaptureLimitReached = true };
                foreach (var node in page.Nodes)
                {
                    if (node is not { Index: >= 0, ChildCount: >= 0, Path: { Count: <= 128 } path } ||
                        (node.ParentIndex == -1
                            ? nodes.Count != 0 || !path.SequenceEqual(expectedPath)
                            : !indices.TryGetValue(node.ParentIndex, out var parent) || parent.Path == null ||
                              path.Count == 0 || path.Count != parent.Path.Count + 1 ||
                              node.ChildSlot != path[^1] || node.ChildSlot is not >= 0 || node.ChildSlot >= parent.ChildCount ||
                              !path.Take(path.Count - 1).SequenceEqual(parent.Path) || !slots.Add((parent.Index, node.ChildSlot.Value))) ||
                        !indices.TryAdd(node.Index, node))
                        throw new InvalidDataException("元素采集的节点索引或父子关系无效。");
                    nodes.Add(node);
                }
                onPage?.Invoke(page);
                budget.Token.ThrowIfCancellationRequested();
                cursor = page.NextCursor;
                if (cursor == null)
                {
                    long missing = Math.Max(0, nodes.Sum(node => (long)node.ChildCount!.Value) - Math.Max(0, nodes.Count - 1));
                    int unreadable = !page.Truncated && missing > 0 ? (int)Math.Min(missing, int.MaxValue) : page.UnreadableChildren;
                    return page with { Nodes = nodes, UnreadableChildren = unreadable, Truncated = page.Truncated ||
                        unreadable > 0 || page.DepthLimitedBranches > 0 || page.CaptureLimitReached };
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (page == null) throw new TimeoutException("整窗元素采集未在时限内开始。");
            return page with { Nodes = nodes, NextCursor = null, Truncated = true, CaptureLimitReached = true };
        }
        finally
        {
            if (snapshotId != null)
                await session.CancelCaptureAsync(snapshotId).ConfigureAwait(false);
        }
    }

    public Task<ElementTree> VerifyLocatorAsync(DeviceLink link, ElementSelector selector,
        CancellationToken cancellationToken, int windowId, int? displayId = null) =>
        VerifyLocatorAsync(link, selector, cancellationToken, windowId, displayId, null);

    public async Task<ElementNode> GetNodeDetailsAsync(DeviceLink link, CancellationToken cancellationToken,
        int windowId, int? displayId, IReadOnlyList<int> path, long? revision = null)
    {
        if (path.Count > 128 || path.Any(slot => slot < 0))
            throw new ArgumentException("节点路径无效。", nameof(path));
        var requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId,
            new { requestId, operation = "getNodeDetails", windowId, displayId, path, revision }, false, cancellationToken)
            .ConfigureAwait(false);
        if (result.TryGetProperty("node", out var value) && value.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("revision", out var version) && version.ValueKind == JsonValueKind.Number &&
            version.TryGetInt64(out long actualRevision) && (!revision.HasValue || revision == actualRevision) &&
            value.Deserialize<ElementNode>(JsonOptions) is { Path: { } actualPath } node && path.SequenceEqual(actualPath))
            return node;
        throw new InvalidDataException("手机返回了不同快照的节点详情，请重新采集。");
    }

    private async Task<ElementTree> VerifyLocatorAsync(DeviceLink link, ElementSelector selector,
        CancellationToken cancellationToken, int windowId, int? displayId, ElementSession? session)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId, new { requestId, operation = "verifyLocator", selector, windowId, displayId },
            false, cancellationToken, session).ConfigureAwait(false);
        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree is not { Nodes: { Count: <= 12 } } || tree.WindowId != windowId ||
            (displayId.HasValue && tree.DisplayId != displayId) ||
            (!tree.Truncated && (tree.MatchedCount is not >= 0 || tree.Nodes.Count > tree.MatchedCount)))
            throw new InvalidDataException("元素服务返回了无效的定位验证结果。");
        return tree;
    }

    public Task<ElementTree> GetElementsAtPointAsync(DeviceLink link, double x, double y,
        CancellationToken cancellationToken, bool workflow = false, int? windowId = null, int? displayId = null) =>
        GetElementsAtPointAsync(link, x, y, cancellationToken, workflow, null, windowId, displayId);

    internal async Task<ElementTree> GetElementsAtPointAsync(DeviceLink link, double x, double y,
        CancellationToken cancellationToken, bool workflow, ElementSession? session, int? windowId = null, int? displayId = null)
    {
        if (x is not (>= 0 and < 1) || y is not (>= 0 and < 1))
            throw new ArgumentOutOfRangeException(x is not (>= 0 and < 1) ? nameof(x) : nameof(y));

        var requestId = Guid.NewGuid().ToString("N");
        var request = new { requestId, operation = "getElementsAtPoint", x, y, workflow,
            includeRelatedCandidates = workflow, windowId, displayId };
        JsonElement result;
        try
        {
            result = await RequestAsync(link, requestId, request, false, cancellationToken, session).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (IsUnsupportedOperation(error))
        {
            throw new NotSupportedException("请更新手机端元素服务，再使用画面定位。", error);
        }
        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree is not { SupportsPointQuery: true, HitSearchComplete: not null, HitNodeIndices: not null, Nodes: not null })
            throw new InvalidDataException("元素服务返回了无效的点位查询结果。");
        if (windowId.HasValue && windowId != tree.WindowId || displayId.HasValue && displayId != tree.DisplayId)
            throw new InvalidOperationException("[STALE_WINDOW] 点位对应的窗口已变化，请刷新。");
        if (workflow)
        {
            if (tree.SupportsWorkflowCandidateResolution != true || tree.WorkflowAnchorTexts is not { } anchors)
                throw new NotSupportedException("请更新手机端元素服务，再采集工作流元素。");
            if (anchors.Count > 3 || anchors.Any(anchor => string.IsNullOrWhiteSpace(anchor) || anchor.Length > 512))
                throw new InvalidDataException("元素服务返回了无效的工作流定位锚点。");
        }
        return tree;
    }

    internal async Task<ElementTree> ResolveClickAsync(DeviceLink link, ElementSelector selector, string? anchorText,
        bool allowClickableAncestor, CancellationToken cancellationToken,
        (string PackageName, int WindowId)? expectedWindow = null, ElementSession? session = null,
        bool checkTargetReady = false, bool previewCandidates = false)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new
        {
            requestId, operation = "resolveClick", selector, anchorText, allowClickableAncestor,
            packageName = expectedWindow?.PackageName, windowId = expectedWindow?.WindowId,
            previewCandidates = previewCandidates ? (bool?)true : null,
            checkTargetReady = checkTargetReady ? (bool?)true : null
        };
        JsonElement result;
        try
        {
            result = await RequestAsync(link, requestId, request, false, cancellationToken, session,
                requiresTargetReadiness: checkTargetReady).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (IsUnsupportedOperation(error))
        {
            throw new NotSupportedException("请更新手机端元素服务，再验证或运行点击步骤。", error);
        }

        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree is not
            { SupportsClickResolution: true, PackageName.Length: > 0, WindowId: >= 0, Nodes: not null,
                MatchedCount: >= 0, ClickableCount: >= 0 } ||
            (anchorText != null && tree.AnchorMatchCount is not >= 0) ||
            tree.Nodes.Count > tree.ClickableCount ||
            (!tree.Truncated && tree.ClickableCount == 1 && tree.Nodes.Count != 1) ||
            tree.Nodes.Any(node => node is not { Bounds: { } bounds } || bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom))
        {
            throw new InvalidDataException("元素服务返回了无效的点击定位结果。");
        }
        CheckExpectedWindow(tree, expectedWindow);
        if (previewCandidates)
            CheckLocatorCandidatePage(tree, tree.ClickableCount);
        return tree;
    }

    internal async Task<ElementTree> ResolveElementAsync(DeviceLink link, ElementSelector selector, string action,
        CancellationToken cancellationToken, (string PackageName, int WindowId)? expectedWindow = null,
        ElementSession? session = null, bool checkTargetReady = false, object? swipeTrack = null, bool previewCandidates = false)
    {
        if (action == "assertElement")
            action = "waitElement";
        if (action is not ("setText" or "waitElement" or "swipe"))
            throw new ArgumentOutOfRangeException(nameof(action), "无法验证此类型的工作流元素。");

        var requestId = Guid.NewGuid().ToString("N");
        var request = new
        {
            requestId, operation = "resolveElement", selector, action,
            packageName = expectedWindow?.PackageName, windowId = expectedWindow?.WindowId,
            previewCandidates = previewCandidates ? (bool?)true : null,
            checkTargetReady = checkTargetReady ? (bool?)true : null, swipeTrack
        };
        JsonElement result;
        try
        {
            result = await RequestAsync(link, requestId, request, false, cancellationToken, session,
                requiresTargetReadiness: checkTargetReady).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (IsUnsupportedOperation(error))
        {
            throw new NotSupportedException("请更新手机端元素服务，再验证工作流元素。", error);
        }
        catch (InvalidOperationException error) when (selector.InputLabel != null &&
            error.Message.StartsWith("[INVALID_SELECTOR]", StringComparison.Ordinal))
        {
            throw new NotSupportedException("请更新手机端元素服务，再按输入框标题定位。", error);
        }

        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree is not { SupportsElementResolution: true, PackageName.Length: > 0, WindowId: >= 0, Nodes: not null, MatchedCount: >= 0 } ||
            (!previewCandidates || tree.CandidateCount == null || tree.MatchedCount <= 1 || tree.Truncated) &&
                tree.Nodes.Count != (!tree.Truncated && tree.MatchedCount == 1 ? 1 : 0) ||
            tree.Nodes.Any(node => node is not { Bounds: { } bounds, Enabled: true, VisibleToUser: not false } ||
                bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom))
        {
            throw new InvalidDataException("元素服务返回了无效的工作流元素定位结果。");
        }
        CheckExpectedWindow(tree, expectedWindow);
        if (previewCandidates)
            CheckLocatorCandidatePage(tree, tree.MatchedCount);
        if (selector.InputLabel is { } inputLabel &&
            (tree.SupportsInputLabel != true || tree.Nodes.Any(node => node.InputLabel != inputLabel)))
            throw new InvalidDataException("手机端未确认匹配的输入框标题。");
        return tree;
    }

    internal async Task<ElementTree> ResolveRelatedAsync(DeviceLink link, WorkflowStep step, CancellationToken cancellationToken,
        (string PackageName, int WindowId)? window = null, ElementNode? target = null, ElementSession? session = null,
        bool checkTargetReady = false, object? swipeTrack = null, bool previewCandidates = false)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId, new
        {
            requestId, operation = "resolveRelated", selector = WorkflowRunner.SelectorFor(step),
            scope = step.Scope, relations = step.Relations ?? [],
            action = step.Action == "assertElement" ? "waitElement" : step.Action,
            packageName = window?.PackageName, windowId = window?.WindowId,
            expectedTarget = target == null ? null : TargetIdentity(target, step.Action == "setText" && target.InputLabel != null),
            previewCandidates = previewCandidates ? (bool?)true : null,
            checkTargetReady = checkTargetReady ? (bool?)true : null, swipeTrack
        }, false, cancellationToken, session, requiresRelatedLocators: true,
            requiresTargetReadiness: checkTargetReady).ConfigureAwait(false);
        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree is not { Nodes: { Count: <= 12 }, PackageName.Length: > 0, WindowId: >= 0 } ||
            !tree.Truncated && (tree.MatchedCount is not >= 0 || tree.EligibleCount is not >= 0 ||
                tree.EligibleCount > tree.MatchedCount || tree.Nodes.Count > tree.MatchedCount ||
                step.Scope != null && tree.ScopeMatchCount is not >= 0 ||
                tree.MatchedCount == 1 && tree.EligibleCount == 1 && (tree.Nodes is not [var selected] ||
                    selected is not { Bounds: { } bounds, VisibleToUser: not false } ||
                    bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom)))
            throw new InvalidDataException("手机返回了无效的关系定位结果。");
        CheckExpectedWindow(tree, window);
        if (previewCandidates)
            CheckLocatorCandidatePage(tree, tree.MatchedCount);
        return tree;
    }

    internal async Task<ElementTree> ReadLocatorCandidatesAsync(DeviceLink link, ElementTree initialTree, int cursor,
        CancellationToken cancellationToken)
    {
        if (initialTree.CandidateSnapshotId is not { } snapshotId || initialTree.CandidateCount is not > 12 ||
            cursor < 1 || 12L * cursor >= initialTree.CandidateCount.Value)
            throw new InvalidDataException("定位候选分页已失效，请重新核验。");
        var requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId,
            new { requestId, operation = "readLocatorCandidates", snapshotId, cursor }, false, cancellationToken)
            .ConfigureAwait(false);
        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree == null || tree.CandidateCount != initialTree.CandidateCount ||
            (tree.PackageName, tree.WindowId, tree.DisplayId, tree.Rotation, tree.ScreenWidth, tree.ScreenHeight) !=
            (initialTree.PackageName, initialTree.WindowId, initialTree.DisplayId, initialTree.Rotation,
                initialTree.ScreenWidth, initialTree.ScreenHeight) ||
            tree.CandidateSnapshotId != snapshotId)
            throw new InvalidDataException("定位候选快照已变化，请重新核验。");
        CheckLocatorCandidatePage(tree, initialTree.CandidateCount, cursor);
        return tree;
    }

    private static void CheckLocatorCandidatePage(ElementTree tree, int? total, int cursor = 0)
    {
        if (tree.CandidateCount == null && cursor == 0 && tree.CandidateSnapshotId == null && tree.NextCandidateCursor == null)
            return;
        if (cursor == 0 && tree.CandidateCount == 0 && tree.Nodes is { Count: 0 } &&
            (tree.Truncated || total == 0) && tree.CandidateSnapshotId == null && tree.NextCandidateCursor == null)
            return;
        int remaining = tree.CandidateCount.GetValueOrDefault() - cursor * 12;
        if (tree.Truncated || tree.CandidateCount != total || tree.CandidateCount > MaxCaptureNodes || remaining <= 0 ||
            tree.Nodes == null || tree.Nodes.Count != Math.Min(12, remaining) ||
            tree.Nodes.Any(node => node?.Path is not { Count: <= 128 } path || path.Any(slot => slot < 0)) ||
            tree.Nodes.Select(node => string.Join("/", node.Path!)).Distinct(StringComparer.Ordinal).Count() != tree.Nodes.Count ||
            tree.NextCandidateCursor != (remaining > 12 ? cursor + 1 : (int?)null) ||
            tree.NextCandidateCursor != null && !Guid.TryParseExact(tree.CandidateSnapshotId, "N", out _))
            throw new InvalidDataException("手机返回了无效的定位候选分页，请重新核验。");
    }

    internal Task PerformRelatedAsync(DeviceLink link, WorkflowStep step, ElementTree tree,
        CancellationToken cancellationToken, ElementSession session, bool checkTargetReady = false)
    {
        if (tree.Truncated || tree.MatchedCount != 1 || tree.EligibleCount != 1 || tree.Nodes.Count != 1 ||
            step.Scope != null && tree.ScopeMatchCount != 1)
            throw new InvalidOperationException("关系定位尚未核验到唯一可操作目标。");
        var requestId = Guid.NewGuid().ToString("N");
        var node = tree.Nodes[0];
        bool dismissKeyboard = step.Action == "setText" && step.DismissKeyboardAfterInput;
        return PerformElementActionAsync(link, requestId, new
        {
            requestId, operation = "performRelated", selector = WorkflowRunner.SelectorFor(step),
            scope = step.Scope, relations = step.Relations ?? [], action = step.Action,
            tree.PackageName, tree.WindowId, tree.DisplayId, text = step.Action == "setText" ? step.InputText : null,
            expectedTarget = TargetIdentity(node, step.Action == "setText" && node.InputLabel != null, checkTargetReady),
            checkTargetReady = checkTargetReady ? (bool?)true : null,
            expectedPath = checkTargetReady ? node.Path : null, expectedReadyTargetKey = checkTargetReady ? tree.ReadyTargetKey : null,
            dismissKeyboardAfterInput = dismissKeyboard ? (bool?)true : null,
            keyboardDismissSelector = dismissKeyboard ? step.KeyboardDismissSelector : null
        }, cancellationToken, session, requiresRelatedLocators: true, dismissKeyboardAfterInput: dismissKeyboard,
            requiresTargetReadiness: checkTargetReady);
    }

    internal async Task<ElementTree> ResolveWorkflowCandidatesAsync(DeviceLink link, ElementSession session,
        (string PackageName, int WindowId) window, ElementNode target, string action,
        IReadOnlyList<WorkflowLocatorCandidate> candidates, CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("N");
        var result = await RequestAsync(link, requestId, new
        {
            requestId, operation = "resolveWorkflowCandidates", window.PackageName, window.WindowId,
            expectedTarget = TargetIdentity(target, action == "setText" && target.InputLabel != null),
            action = action == "assertElement" ? "waitElement" : action, candidates
        }, false, cancellationToken, session).ConfigureAwait(false);
        var tree = result.Deserialize<ElementTree>(JsonOptions);
        if (tree is not { CandidateIndex: >= -1 and int index, Nodes: not null } || index >= candidates.Count ||
            tree.Nodes.Count != (index >= 0 ? 1 : 0) || index >= 0 &&
            (tree.Truncated || tree.MatchedCount is not >= 1 ||
                (action == "clickElement" ? tree.ClickableCount != 1 || candidates[index].AnchorText != null && tree.AnchorMatchCount != 1
                    : tree.MatchedCount != 1)))
            throw new InvalidDataException("手机元素服务返回了无效的候选核验结果。");
        CheckExpectedWindow(tree, window);
        return tree;
    }

    private static bool IsUnsupportedOperation(InvalidOperationException error) =>
        error.Message.StartsWith("[INVALID_OPERATION]", StringComparison.Ordinal) ||
        error.Message.StartsWith("[UNSUPPORTED_OPERATION]", StringComparison.Ordinal) ||
        error.Message.StartsWith("[UNKNOWN_OPERATION]", StringComparison.Ordinal);

    private static void CheckExpectedWindow(ElementTree tree, (string PackageName, int WindowId)? expectedWindow)
    {
        if (expectedWindow is { } expected && (tree.PackageName, tree.WindowId) != expected)
            throw new InvalidOperationException("[STALE_WINDOW] 活动窗口已变化，请重新点选。");
    }

    internal async Task<IReadOnlyList<InstalledLauncherApp>> GetLauncherAppsAsync(DeviceLink link, ElementTree tree,
        CancellationToken cancellationToken, ElementSession? session = null)
    {
        var requestId = Guid.NewGuid().ToString("N");
        JsonElement result;
        try
        {
            result = await RequestAsync(link, requestId,
                new { requestId, operation = "getLauncherApps", tree.PackageName, tree.WindowId }, false, cancellationToken, session)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("[INVALID_OPERATION]", StringComparison.Ordinal))
        {
            throw new NotSupportedException("请更新手机端元素服务，再采集应用图标。", error);
        }

        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("apps", out var apps) ||
            apps.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("元素服务返回了无效的可启动应用列表。");
        return apps.Deserialize<InstalledLauncherApp[]>(JsonOptions)
            ?? throw new InvalidDataException("元素服务返回了空的应用列表。");
    }

    public async Task<OperationOutcome> TestElementActionAsync(DeviceLink link, ElementSelector selector,
        string action, string? text, CancellationToken cancellationToken, int windowId, int? displayId = null,
        ElementBounds? expectedBounds = null)
    {
        if (action is not ("click" or "longClick" or "setText" or "scrollForward" or "scrollBackward"))
            throw new ArgumentOutOfRangeException(nameof(action));
        await using var session = await OpenSessionAsync(link, cancellationToken).ConfigureAwait(false);
        var verified = await VerifyLocatorAsync(link, selector, cancellationToken, windowId, displayId, session).ConfigureAwait(false);
        if (verified.Truncated || verified.MatchedCount != 1 || verified.Nodes is not [var node] ||
            node is not { Enabled: true, VisibleToUser: not false, Bounds: { } bounds } ||
            bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom || expectedBounds != null && expectedBounds != bounds)
            return new(OperationStatus.Failed, "当前窗口没有核验到唯一且可见的操作目标。");
        if (action == "setText" && (!WorkflowRunner.CanSetText(node) || node.Sensitive == true || node.Password == true))
            return new(OperationStatus.Failed, "当前元素未提供可验证的输入能力。");
        try
        {
            // 坐标用于核对本次目标，定位条件仍须在完整窗口内唯一。
            var requestId = Guid.NewGuid().ToString("N");
            await PerformElementActionAsync(link, requestId, new
            {
                requestId, operation = "performElementAction", verified.PackageName, verified.WindowId,
                verified.DisplayId, selector, action, text,
                expectedTarget = TargetIdentity(node, action == "setText" && selector.InputLabel != null)
            }, cancellationToken, session).ConfigureAwait(false);
            return new(OperationStatus.Succeeded, "手机已确认元素操作。");
        }
        catch (DeviceCommandInterruptedException error)
        {
            return new(OperationStatus.Unknown, error.Message);
        }
    }

    internal Task PerformResolvedClickAsync(DeviceLink link, ElementTree tree, ElementSelector selector, string? anchorText,
        bool allowClickableAncestor, CancellationToken cancellationToken, ElementSession? session = null, bool checkTargetReady = false)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var target = tree.Nodes.Single();
        return PerformElementActionAsync(link, requestId, new
        {
            requestId, operation = "performElementAction", tree.PackageName, tree.WindowId, selector, action = "click",
            useClickResolution = true, anchorText, allowClickableAncestor,
            expectedTarget = TargetIdentity(target, useStableIdentity: checkTargetReady),
            checkTargetReady = checkTargetReady ? (bool?)true : null,
            expectedPath = checkTargetReady ? target.Path : null, expectedReadyTargetKey = checkTargetReady ? tree.ReadyTargetKey : null
        }, cancellationToken, session, requiresTargetReadiness: checkTargetReady);
    }

    internal Task PerformResolvedSetTextAsync(DeviceLink link, ElementTree tree, ElementSelector selector, string text,
        CancellationToken cancellationToken, ElementSession? session = null, bool dismissKeyboardAfterInput = false,
        ElementSelector? keyboardDismissSelector = null, bool checkTargetReady = false)
    {
        var target = tree.Nodes.Single();
        if (selector.InputLabel is { } inputLabel && (tree.SupportsInputLabel != true || target.InputLabel != inputLabel))
            throw new InvalidDataException("手机端未确认匹配的输入框标题，输入已停止。");
        var requestId = Guid.NewGuid().ToString("N");
        return PerformElementActionAsync(link, requestId, new
        {
            requestId, operation = "performElementAction", tree.PackageName, tree.WindowId, selector, action = "setText", text,
            displayId = dismissKeyboardAfterInput || checkTargetReady ? tree.DisplayId : null,
            expectedTarget = TargetIdentity(target, selector.InputLabel != null, checkTargetReady),
            checkTargetReady = checkTargetReady ? (bool?)true : null,
            expectedPath = checkTargetReady ? target.Path : null, expectedReadyTargetKey = checkTargetReady ? tree.ReadyTargetKey : null,
            dismissKeyboardAfterInput = dismissKeyboardAfterInput ? (bool?)true : null,
            keyboardDismissSelector = dismissKeyboardAfterInput ? keyboardDismissSelector : null
        }, cancellationToken, session, dismissKeyboardAfterInput: dismissKeyboardAfterInput,
            requiresTargetReadiness: checkTargetReady);
    }

    private static ElementSelector TargetIdentity(ElementNode target, bool useInputLabel = false, bool useStableIdentity = false)
    {
        return new(Optional(target.ResourceId), useInputLabel || useStableIdentity ? null : Optional(target.Text),
            useStableIdentity ? null : Optional(target.ContentDescription),
            Optional(target.ClassName), target.Bounds, useInputLabel ? target.InputLabel : null);
        static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private async Task PerformElementActionAsync<T>(DeviceLink link, string requestId, T request,
        CancellationToken cancellationToken, ElementSession? session = null, bool requiresRelatedLocators = false,
        bool dismissKeyboardAfterInput = false, bool requiresTargetReadiness = false)
    {
        await using var owned = dismissKeyboardAfterInput && session == null
            ? await OpenSessionAsync(link, cancellationToken).ConfigureAwait(false) : null;
        session ??= owned;
        var result = await RequestAsync(link, requestId, request, true, cancellationToken, session, requiresRelatedLocators,
            dismissKeyboardAfterInput, requiresTargetReadiness)
            .ConfigureAwait(false);
        if (!result.TryGetProperty("performed", out var performed) || performed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new DeviceCommandInterruptedException("元素操作已发送，手机端结果须核实。",
                new InvalidDataException("手机未返回明确的执行结果。"));
        if (performed.ValueKind == JsonValueKind.False)
            throw new InvalidOperationException("手机明确拒绝了本次元素操作。");
        if (dismissKeyboardAfterInput)
            await CompleteInputKeyboardAsync(session!, result, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CompleteInputKeyboardAsync(ElementSession session, JsonElement inputResult, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            if (!inputResult.TryGetProperty("keyboardInputId", out var identity) || identity.ValueKind != JsonValueKind.String ||
                identity.GetString() is not { Length: 32 } key || !key.All(Uri.IsHexDigit))
                throw new InvalidDataException("手机未返回用于复核本次输入的编号。");
            while (true)
            {
                // Android 输入和键盘切换均异步生效，等待后继续核验同一次输入。
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                var requestId = Guid.NewGuid().ToString("N");
                var state = await session.SendAsync(requestId, new { requestId, operation = "completeInputKeyboard", keyboardInputId = key },
                    true, timeout.Token, requiresKeyboardDismissal: true).ConfigureAwait(false);
                if (state.TryGetProperty("state", out var phase) && phase.ValueKind == JsonValueKind.String)
                {
                    if (phase.GetString() == "pending")
                        continue;
                    if (phase.GetString() == "complete" && state.TryGetProperty("dismissal", out var dismissal) &&
                        dismissal.ValueKind == JsonValueKind.String && dismissal.GetString() is "none" or "system" or "app" or "systemAndApp")
                        return;
                }
                throw new InvalidDataException("手机未返回有效的输入与键盘核验结果。");
            }
        }
        catch (Exception error) when (error is OperationCanceledException or DeviceCommandInterruptedException or InvalidDataException or
            TimeoutException || error is InvalidOperationException expired &&
            expired.Message.StartsWith("[KEYBOARD_INPUT_EXPIRED]", StringComparison.Ordinal))
        {
            throw new DeviceCommandInterruptedException("手机已接受输入，键盘或输入值尚未核实。", error);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException($"手机已接受输入，后续核验失败。{error.Message}", error);
        }
    }

    private async Task<JsonElement> RequestAsync<T>(DeviceLink link, string requestId, T request, bool modifiesDevice,
        CancellationToken cancellationToken, ElementSession? session = null, bool requiresRelatedLocators = false,
        bool requiresKeyboardDismissal = false, bool requiresTargetReadiness = false, bool requiresWorkflowPopups = false,
        bool requiresWorkflowPopupRecognition = false)
    {
        if (session != null)
            return await session.SendAsync(requestId, request, modifiesDevice, cancellationToken,
                requiresRelatedLocators: requiresRelatedLocators, requiresKeyboardDismissal: requiresKeyboardDismissal,
                requiresTargetReadiness: requiresTargetReadiness, requiresWorkflowPopups: requiresWorkflowPopups,
                requiresWorkflowPopupRecognition: requiresWorkflowPopupRecognition)
                .ConfigureAwait(false);

        await using var owned = await OpenSessionAsync(link, cancellationToken).ConfigureAwait(false);
        return await owned.SendAsync(requestId, request, modifiesDevice, cancellationToken,
            requiresRelatedLocators: requiresRelatedLocators, requiresKeyboardDismissal: requiresKeyboardDismissal,
            requiresTargetReadiness: requiresTargetReadiness, requiresWorkflowPopups: requiresWorkflowPopups,
            requiresWorkflowPopupRecognition: requiresWorkflowPopupRecognition)
            .ConfigureAwait(false);
    }

    internal async Task<ElementSession> OpenSessionAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string serial = link.AdbSerial;
        SemaphoreSlim gate;
        lock (_requests)
        {
            var current = _requests.GetValueOrDefault(serial);
            gate = current.Gate ?? new SemaphoreSlim(1, 1);
            _requests[serial] = (gate, current.Users + 1);
        }
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ElementSession(this, adb, link, gate);
        }
        catch
        {
            ReleaseGate(serial);
            throw;
        }
    }

    private void ReleaseGate(string serial)
    {
        lock (_requests)
        {
            var current = _requests[serial];
            if (current.Users == 1)
            {
                _requests.Remove(serial);
                current.Gate.Dispose();
            }
            else
                _requests[serial] = (current.Gate, current.Users - 1);
        }
    }

    internal sealed class ElementSession(ElementClient owner, AdbClient adb, DeviceLink link, SemaphoreSlim gate) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _io = new(1, 1);
        private readonly byte[] _readBuffer = new byte[8192];
        private TcpClient? _client;
        private int? _port;
        private bool _disposed;
        internal bool SupportsRelatedLocators { get; private set; }
        internal bool SupportsLocatorCandidatePreview { get; private set; }
        private bool SupportsKeyboardDismissal { get; set; }
        private bool SupportsTargetReadiness { get; set; }
        private bool SupportsWorkflowPopups { get; set; }
        private bool SupportsWorkflowPopupRecognition { get; set; }
        internal int LastResponseByteCount { get; private set; }

        internal async Task<JsonElement> SendAsync<T>(string requestId, T request, bool modifiesDevice,
            CancellationToken cancellationToken, bool retryReads = true, bool existingConnectionOnly = false,
            bool requiresRelatedLocators = false, bool requiresKeyboardDismissal = false, bool requiresTargetReadiness = false,
            bool requiresWorkflowPopups = false, bool requiresWorkflowPopupRecognition = false)
        {
            await _io.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (existingConnectionOnly && _client == null)
                    return default;
                var payload = EncodeRequest(request);
                for (int attempt = 0; ; attempt++)
                {
                    bool sent = false;
                    try
                    {
                        await ConnectAsync(cancellationToken).ConfigureAwait(false);
                        if (requiresRelatedLocators && !SupportsRelatedLocators)
                            throw new NotSupportedException("请更新手机端元素服务，再使用关系定位。");
                        if (requiresKeyboardDismissal && !SupportsKeyboardDismissal)
                            throw new NotSupportedException("请更新手机端元素服务，再启用输入后收起键盘。");
                        if (requiresTargetReadiness && !SupportsTargetReadiness)
                            throw new NotSupportedException("请更新手机端元素服务，再启用执行前等待目标就绪。");
                        if (requiresWorkflowPopups && !SupportsWorkflowPopups)
                            throw new NotSupportedException("请更新手机端元素服务，再使用工作流弹窗处理。");
                        if (requiresWorkflowPopupRecognition && !SupportsWorkflowPopupRecognition)
                            throw new NotSupportedException("请更新手机端元素服务，再使用仅识别的弹层规则。");
                        using var responseDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        responseDeadline.CancelAfter(TimeSpan.FromSeconds(6));
                        responseDeadline.Token.ThrowIfCancellationRequested();
                        sent = true;
                        return await ExchangeAsync(requestId, payload, modifiesDevice, responseDeadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is SocketException or IOException or OperationCanceledException or JsonException or InvalidDataException)
                    {
                        await CloseTransportAsync().ConfigureAwait(false);
                        if (sent && modifiesDevice)
                            throw new DeviceCommandInterruptedException("元素操作已发送，手机端结果须核实。", error);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (error is OperationCanceledException)
                            throw new TimeoutException("ADB 已连接，但手机元素服务未在响应时限内返回。", error);
                        if (error is JsonException or InvalidDataException)
                            throw new InvalidDataException("手机元素服务返回的响应格式无效。", error);
                        if (!retryReads || modifiesDevice || attempt >= 2 ||
                            error is not (SocketException or EndOfStreamException or IOException { InnerException: SocketException }))
                            throw new InvalidOperationException("已建立 ADB 转发，但手机元素服务连接中断。请重新采集或检查手机端服务。", error);
                        await Task.Delay(TimeSpan.FromMilliseconds(attempt == 0 ? 150 : 450), cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally { _io.Release(); }
        }

        internal async Task CancelCaptureAsync(string snapshotId)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            string requestId = Guid.NewGuid().ToString("N");
            try
            {
                await SendAsync(requestId, new { requestId, operation = "cancelCapture", snapshotId }, false, timeout.Token,
                    retryReads: false, existingConnectionOnly: true).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or TimeoutException or IOException)
            {
                // 已断开的采集由手机回收，清理失败不覆盖原请求结果。
            }
        }

        private static byte[] EncodeRequest<T>(T request)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
            if (payload.Length > 32_768)
                throw new ArgumentException("元素请求超出大小限制。");
            Array.Resize(ref payload, payload.Length + 1);
            payload[^1] = (byte)'\n';
            return payload;
        }

        private async Task<JsonElement> ExchangeAsync(string requestId, byte[] payload, bool modifiesDevice, CancellationToken cancellationToken)
        {
            var stream = _client!.GetStream();
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            using var response = new MemoryStream();
            await ReadResponseAsync(stream, response, _readBuffer, cancellationToken).ConfigureAwait(false);
            LastResponseByteCount = (int)response.Length;
            using var document = JsonDocument.Parse(response.GetBuffer().AsMemory(0, LastResponseByteCount));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("requestId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != requestId ||
                !root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("元素服务响应缺少有效的请求编号或状态。");
            if (!ok.GetBoolean())
            {
                if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(error.GetString()))
                    throw new InvalidDataException("元素服务未返回明确的错误原因。");
                string message = error.GetString()!;
                if (message.StartsWith("[TIMEOUT]", StringComparison.Ordinal))
                {
                    if (modifiesDevice)
                        throw new DeviceCommandInterruptedException(message, new TimeoutException());
                    throw new TimeoutException("手机元素服务处理超时，请在画面稳定后重新点选。");
                }
                if (modifiesDevice && (message.StartsWith("[INTERNAL_ERROR]", StringComparison.Ordinal) ||
                    message.StartsWith("[SERVICE_UNAVAILABLE]", StringComparison.Ordinal)))
                    throw new DeviceCommandInterruptedException("元素操作已发送，手机端结果须核实。", new InvalidOperationException(message));
                throw new InvalidOperationException(message);
            }
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("元素服务返回了无效的结果。");
            return result.Clone();
        }

        private async Task ConnectAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_client != null)
                return;

            using var forwardDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                // 一次采集共用端口。转发创建后要先取得端口，以便取消时仍可清理。
                _port = await adb.ForwardAsync(link, SocketName, forwardDeadline.Token).ConfigureAwait(false);
            }
            catch (DeviceCommandInterruptedException error) when (forwardDeadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("建立 ADB 元素转发超时，请检查设备连接。", error);
            }

            using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectDeadline.CancelAfter(TimeSpan.FromSeconds(3));
            _client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                try
                {
                    await _client.ConnectAsync(IPAddress.Loopback, _port!.Value, connectDeadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("ADB 转发已建立，但连接手机元素服务超时。", error);
                }
                using var handshakeDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshakeDeadline.CancelAfter(TimeSpan.FromSeconds(6));
                string requestId = Guid.NewGuid().ToString("N");
                var hello = await ExchangeAsync(requestId, EncodeRequest(new { requestId, operation = "ping" }), false,
                    handshakeDeadline.Token).ConfigureAwait(false);
                if (!hello.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                    !version.TryGetInt32(out int protocol) || protocol != ProtocolVersion)
                    throw new NotSupportedException("手机元素服务协议版本不兼容，请更新手机端元素服务。");
                SupportsRelatedLocators = hello.TryGetProperty("supportsRelatedLocators", out var related) &&
                    related.ValueKind == JsonValueKind.True;
                SupportsLocatorCandidatePreview = hello.TryGetProperty("supportsLocatorCandidatePreview", out var candidatePreview) &&
                    candidatePreview.ValueKind == JsonValueKind.True;
                SupportsKeyboardDismissal = hello.TryGetProperty("supportsKeyboardDismissal", out var keyboardDismissal) &&
                    keyboardDismissal.ValueKind == JsonValueKind.True;
                SupportsTargetReadiness = hello.TryGetProperty("supportsTargetReadiness", out var targetReadiness) &&
                    targetReadiness.ValueKind == JsonValueKind.True;
                SupportsWorkflowPopups = hello.TryGetProperty("supportsWorkflowPopups", out var workflowPopups) &&
                    workflowPopups.ValueKind == JsonValueKind.True;
                SupportsWorkflowPopupRecognition = hello.TryGetProperty("supportsWorkflowPopupRecognition", out var popupRecognition) &&
                    popupRecognition.ValueKind == JsonValueKind.True;
            }
            catch
            {
                await CloseTransportAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task CloseTransportAsync()
        {
            _client?.Dispose();
            _client = null;
            SupportsRelatedLocators = false;
            SupportsLocatorCandidatePreview = false;
            SupportsKeyboardDismissal = false;
            SupportsTargetReadiness = false;
            SupportsWorkflowPopups = false;
            if (_port is { } port)
            {
                _port = null;
                await adb.RemoveForwardAsync(link, port).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _io.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed)
                    return;
                _disposed = true;
                try { await CloseTransportAsync().ConfigureAwait(false); }
                finally
                {
                    gate.Release();
                    owner.ReleaseGate(link.AdbSerial);
                }
            }
            finally { _io.Release(); }
        }
    }

    private static async Task ReadResponseAsync(Stream stream, MemoryStream response, byte[] buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException();
            var lineEnd = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var length = lineEnd < 0 ? read : lineEnd;
            if (response.Length + length > MaxResponseBytes)
                throw new InvalidDataException("元素服务响应过大。");
            response.Write(buffer, 0, length);
            if (lineEnd >= 0)
                return;
        }
    }
}

internal enum ElementAgentVersionState { Unknown, Missing, Current, UpdateAvailable, Newer }

internal sealed record ElementAgentVersionCheck(ElementAgentVersionState State, string Message);
