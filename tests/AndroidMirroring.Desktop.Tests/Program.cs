using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using AndroidMirroring.Desktop;
using Microsoft.Data.Sqlite;

const string workflowClickTestPort = "ANDROID_MIRRORING_TEST_CLICK_PORT";
const string workflowReadySwipeLog = "ANDROID_MIRRORING_TEST_READY_SWIPE_LOG";
if (Environment.GetEnvironmentVariable(workflowClickTestPort) is { } clickTestPort)
{
    if (args is ["-s", "WorkflowClickTestDevice", "forward", "tcp:0", "localabstract:androidmirroring.elements"])
        Console.WriteLine(clickTestPort);
    else if (args is ["-s", "WorkflowClickTestDevice", "shell", "am", "get-current-user"])
        Console.WriteLine("0");
    else if (args is ["-s", "WorkflowClickTestDevice", "shell", "cmd", "package", "resolve-activity", "--brief",
        "--user", "0", "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", "-p", "com.example.test"])
        Console.WriteLine("com.example.test/.Launcher");
    else if (args is ["-s", "WorkflowClickTestDevice", "shell", "am", "start", "--user", "0", "-a", "android.intent.action.MAIN",
        "-c", "android.intent.category.LAUNCHER", "-n", "com.example.test/.Launcher"])
        Console.WriteLine("Starting: Intent { cmp=com.example.test/.Launcher }");
    else if (args is ["-s", "WorkflowClickTestDevice", "shell", "cmd", "package", "list", "packages", "--user", "0", "org.example.androidmirroring.agent"])
        Console.WriteLine("package:org.example.androidmirroring.agent");
    else if (args is ["-s", "WorkflowClickTestDevice", "shell", "settings", "--user", "0", "get", "secure", "enabled_accessibility_services"])
        Console.WriteLine("org.example.androidmirroring.agent/.ElementAccessibilityService");
    else if (args is ["-s", "WorkflowClickTestDevice", "shell", "input", "swipe", var x, var y, var toX, var toY, var duration] &&
        Environment.GetEnvironmentVariable(workflowReadySwipeLog) is { } swipeLog)
        File.AppendAllLines(swipeLog, [string.Join(" ", x, y, toX, toY, duration)]);
    else if (args is not ["-s", "WorkflowClickTestDevice", "forward", "--remove", _])
        Environment.ExitCode = 1;
    return;
}

const string workflowLaunchTestLog = "ANDROID_MIRRORING_TEST_LAUNCH_LOG";
if (Environment.GetEnvironmentVariable(workflowLaunchTestLog) is { } launchTestLog)
{
    File.AppendAllText(launchTestLog, JsonSerializer.Serialize(args) + "\n");
    string? output = args switch
    {
        ["-s", "WorkflowLaunchTestDevice", "shell", "am", "get-current-user"] => "10",
        ["-s", "WorkflowLaunchTestDevice", "shell", "cmd", "package", "resolve-activity", "--brief", "--user", "10",
            "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", "-p", var packageName] => packageName switch
        {
            "com.example.inventory" => "priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=false\ncom.example.inventory/.LauncherAlias",
            "com.example.nested" => "com.example.nested/com.example.nested.Launcher$Alias",
            "com.example.noentry" or "com.example.missing" => "No activity found",
            "com.example.chooser" => "android/com.android.internal.app.ResolverActivity",
            "com.example.malformed" => "com.example.malformed/.Launcher;exit",
            _ => null
        },
        ["-s", "WorkflowLaunchTestDevice", "shell", "am", "start", "--user", "10", "-a", "android.intent.action.MAIN",
            "-c", "android.intent.category.LAUNCHER", "-n", "com.example.inventory/.LauncherAlias"] => "Starting: Intent { cmp=com.example.inventory/.LauncherAlias }",
        ["-s", "WorkflowLaunchTestDevice", "shell", "am", "start", "--user", "10", "-a", "android.intent.action.MAIN",
            "-c", "android.intent.category.LAUNCHER", "-n", "'com.example.nested/com.example.nested.Launcher$Alias'"] => "Starting: Intent",
        ["-s", "WorkflowLaunchTestDevice", "shell", "pm", "path", "--user", "10", "com.example.noentry"] => "package:/data/app/com.example.noentry/base.apk",
        _ => null
    };
    if (output != null)
        Console.WriteLine(output);
    Environment.ExitCode = output == null ? 1 : 0;
    return;
}

if (Environment.GetEnvironmentVariable("ANDROID_MIRRORING_TEST_API_ADB") == "1")
{
    string? output = args switch
    {
        ["devices", "-l"] => "List of devices attached\nApiV3TestDevice device\nApiV3TestPeer device",
        ["-s", "ApiV3TestDevice", "get-state"] => "device",
        ["-s", "ApiV3TestPeer", "get-state"] => "device",
        ["-s", "ApiV3TestDevice", "shell", "getprop", "ro.serialno"] => "ApiV3TestDevice",
        ["-s", "ApiV3TestPeer", "shell", "getprop", "ro.serialno"] => "ApiV3TestPeer",
        ["-s", "ApiV3TestDevice", "shell", "settings", "get", "secure", "android_id"] => "0123456789abcdef",
        ["-s", "ApiV3TestPeer", "shell", "settings", "get", "secure", "android_id"] => "fedcba9876543210",
        ["-s", "ApiV3TestDevice", "shell", "getprop", "ro.product.model"] => "Test-ADB-Model",
        ["-s", "ApiV3TestPeer", "shell", "getprop", "ro.product.model"] => "Test-ADB-Peer",
        ["-s", "ApiV3TestDevice", "shell", "getprop", "ro.build.version.release"] => "16",
        ["-s", "ApiV3TestDevice", "shell", "am", "get-current-user"] => "0",
        ["-s", "ApiV3TestDevice", "shell", "getprop", "ro.build.version.sdk"] => "36",
        ["-s", "ApiV3TestDevice", "install", "-R", "--user", "0", _] => "Success",
        ["-s", "ApiV3TestDevice", "get-serialno"] => "ApiV3TestDevice",
        ["-s", "ApiV3TestDevice", "features"] => "shell_v2,stat_v2",
        ["-s", "ApiV3TestDevice", "shell", "dumpsys", "battery"] => "  level: 67\n  scale: 100",
        ["-s", "ApiV3TestDevice", "shell", "input", "keyevent", "KEYCODE_HOME"] => "",
        ["-s", "ApiV3TestDevice", "shell", "pm", "list", "packages", ..] => "package:org.example.qa",
        ["-s", "ApiV3TestDevice", "shell", "pm", "uninstall", "-k", "--user", "0", "org.example.qa"] => "Success",
        ["-s", "ApiV3TestDevice", "install-multiple", ..] => "Success",
        ["-s", "ApiV3TestDevice", "install-multi-package", ..] => "Success",
        ["-s", "ApiV3TestDevice", "shell", var script] when script.Contains("android_id", StringComparison.Ordinal) =>
            "serial=ApiV3TestDevice\nandroid_id=0123456789abcdef",
        ["-s", "ApiV3TestPeer", "shell", var script] when script.Contains("android_id", StringComparison.Ordinal) =>
            "serial=ApiV3TestPeer\nandroid_id=fedcba9876543210",
        ["-s", "ApiV3TestDevice", "logcat", "-d", "-t", ..] => "W/ElementService(1): 诊断测试内容",
        _ => null
    };
    if (output != null)
        Console.WriteLine(output);
    Environment.ExitCode = output == null ? 1 : 0;
    return;
}

var directory = Path.Combine(Path.GetTempPath(), $"android-mirroring-tests-{Guid.NewGuid():N}");
try
{
    if (args is ["--replay-stress", .. var replayArguments])
    {
        await ReplayStress.RunAsync(replayArguments, directory);
        return;
    }

    CheckScrcpyProtocol();
    CheckDeviceCommands();
    CheckDeviceDiscovery();
    CheckConnectionMessages();
    CheckRestartClearsPreview();
    CheckElementAgentVersions(directory);
    CheckWorkflowPopupPersistence(directory);
    await CheckSelectingDevicesAsync(directory);
    await CheckManagingDeviceCardsOnDispatcherAsync(directory, workflowClickTestPort);
    await CheckApiAccessAndAuditAsync(directory);
    await CheckApiRuntimeSettingsAsync(directory);
    await CheckWireGuardProcessCancellationAsync();
    await CheckApiPolicyMigrationAsync(directory);
    await CheckApiV3Async(directory);
    await CheckApkVersionDeduplicationAsync(directory);
    await CheckLocalDataMaintenanceAsync(directory);
    var database = new LocalDatabase(Path.Combine(directory, "check.db"));
    var registry = new DeviceRegistry(database);
    var first = new DeviceEntry("first", "设备一", "测试", "192.168.12.1:5555", "192.168.12.10:37109");
    var second = new DeviceEntry("second", "设备二", "测试", null, "[2001:db8::2]:40001");
    registry.Save(first);
    registry.Save(second);
    Require(registry.List().SequenceEqual(new[] { first, second }), "设备登记未持久化。");
    Expect<ArgumentException>(() => registry.Save(second with { WifiEndpoint = "usb:Usb123" }));
    Expect<InvalidOperationException>(() => registry.Save(first with { Id = "duplicate" }));
    Require(registry.MatchFingerprint(first.Id, "phone1"), "无法绑定设备标识。");
    Require(!registry.MatchFingerprint(first.Id, "phone2"), "不同设备复用了已绑定标识。");
    Require(!registry.MatchFingerprint(second.Id, "phone1"), "同台设备使用两个登记编号。");
    Require(!registry.MatchFingerprint("candidate", "phone1", remember: false), "检测没有识别已登记手机。");
    Require(registry.MatchFingerprint("candidate", "phone3", remember: false), "新设备不能先检测再登记。");
    Require(registry.FindDeviceIdByFingerprint("phone1") == first.Id &&
        registry.FindDeviceIdByFingerprint("phone3") == null, "按指纹查找设备没有使用已登记的唯一身份。");
    database.SaveSettings(new AppSettings { PreviewMaxFps = 12 });
    Require(database.LoadSettings().PreviewMaxFps == 12, "设置未持久化。");

    var queue = new DeviceOperationQueue(database);
    var batch = new BatchRunner(queue, database);
    using (var manual = queue.TryAcquire(first.Id) ?? throw new Exception("无法取得手动操作权。"))
    {
        Require(queue.TryAcquire(first.Id) is null, "同台设备重复取得操作权。");
        var waiting = queue.RunAsync(first.Id, _ => Task.FromResult(123), CancellationToken.None);
        Require(!waiting.IsCompleted, "任务绕开了人工操作权。");
        manual.Dispose();
        Require(await waiting == 123, "释放后任务未继续。");
    }

    var results = await batch.RunAsync([first, first, second], (device, _) => Task.FromResult(
        device.Id == first.Id ? new OperationOutcome(OperationStatus.Unknown, "等待核实")
            : new OperationOutcome(OperationStatus.Succeeded, "完成")), 2, CancellationToken.None);
    Require(results.Count == 2 && results[0].Status == OperationStatus.Unknown, "批量设备没有去重或报告不确定状态。");
    Require(database.LoadRecentResults().Count == 2, "批量结果没有逐台持久化。");
    Require(new DeviceOperationQueue(database).TryAcquire(first.Id) is null, "待核实记录未在重启后生效。");
    using (var other = queue.TryAcquire(second.Id))
        Require(other is not null, "单台待核实影响了其他设备。");
    queue.AcknowledgePending(first.Id);
    using (var resumed = queue.TryAcquire(first.Id))
        Require(resumed is not null, "设备核实后仍未恢复。");

    var workflow = new WorkflowDefinition("test", "检查流程", [new WorkflowStep("wait", "0")]);
    database.SaveWorkflow(workflow);
    Require(database.LoadWorkflows().Single().Steps.Single().Action == "wait", "流程模板没有持久化。");
    var adb = new AdbClient(registry, Path.Combine(directory, "not-installed.exe"));
    var elements = new ElementClient(adb);
    await CheckElementPointProtocolAsync(elements);
    await CheckElementCaptureProtocolAsync(directory, workflowClickTestPort);
    await CheckLocatorCandidatePreviewAsync(directory, workflowClickTestPort);
    await CheckWorkflowClickResolutionAsync(directory, workflowClickTestPort);
    await CheckWorkflowRelatedResolutionAsync(directory, workflowClickTestPort);
    await CheckWorkflowTargetReadinessAsync(directory, workflowClickTestPort, workflowReadySwipeLog);
    await CheckWorkflowPopupRuntimeAsync(directory, workflowClickTestPort);
    await CheckWorkflowLaunchAsync(directory, workflowLaunchTestLog);
    var runner = new WorkflowRunner(adb, elements, new AdbCommandRunner(adb));
    var result = await runner.RunAsync(first, new DeviceLink(first.WiredEndpoint!, ConnectionKind.Wired), workflow,
        CancellationToken.None);
    Require(result.Status == OperationStatus.Succeeded, "本地工作流步骤未执行。");
    var nodeBounds = new ElementBounds(0, 50, 100, 250);
    var containerStep = new WorkflowStep("swipe", ResourceId: "list", ClassName: "android.widget.ListView", SwipeDirection: "up");
    Require(WorkflowRunner.SelectorFor(containerStep) is { ResourceId: "list", ClassName: "android.widget.ListView" },
        "容器滑动应把资源 ID 和类名一起提交给元素服务核验。");
    Require(WorkflowRunner.ParseDefaultDisplaySize("""
        Display: mDisplayId=5
          init=288x640 cur=288x640
        mInputMethodWindow=null  Display: mDisplayId=0 (organized)
          init=1440x3200 cur=1080x2400
        """) == (1080, 2400), "小米主屏幕逻辑尺寸应使用当前有效分辨率。");
    var track = WorkflowRunner.GetContainerSwipeTrack(nodeBounds, (100, 220), "up", 60);
    Require(track.X == track.ToX && track.X is >= 0 and < 100 && track.Y is >= 50 and < 220 &&
        track.ToY >= 50 && track.ToY < track.Y, "容器滑动轨迹应裁切到主屏可见范围并保持方向。");
    var launcherIcon = new ElementNode("com.miui.home:id/icon", "库存查询", "", "android.widget.TextView",
        new ElementBounds(10, 20, 100, 120), true, false, true, false, true, 1, 0)
        { VisibleToUser = true };
    var launcherTree = new ElementTree("com.miui.home", 1, false, [launcherIcon])
        { HitSearchComplete = true, HitNodeIndices = [1] };
    var launchable = new InstalledLauncherApp("com.example.inventory", "库存查询");
    var singleApp = MainWindowViewModel.FindWorkflowLauncherAppMatches(launcherTree, [launchable], 50, 70);
    Require(singleApp.Icon == launcherIcon && singleApp.Apps is [{ PackageName: "com.example.inventory" }],
        "图标应匹配操作系统返回的应用包名。");
    var alsoLaunchable = new InstalledLauncherApp("com.example.inventory.beta", "库存查询");
    var ambiguousApp = MainWindowViewModel.FindWorkflowLauncherAppMatches(launcherTree, [launchable, alsoLaunchable], 50, 70);
    Require(ambiguousApp.Apps.Count == 2 &&
        MainWindowViewModel.FindWorkflowLauncherAppMatches(launcherTree, [launchable], 105, 70).Apps.Count == 0,
        "同名应用应保留全部候选，外部坐标不可套用图标。");

    Console.WriteLine("通过：视频协议、控制包、ADB 参数、设备发现、设备卡片管理与排序、元素点位协议、SQLite、设备互斥、待核实恢复、批量、设备墙快捷动作、工作流、API 鉴权审计、v3 ADB 批次与本地数据维护。");
}
finally
{
    SqliteConnection.ClearAllPools();
    if (Directory.Exists(directory))
        Directory.Delete(directory, recursive: true);
}

static void CheckWorkflowPopupPersistence(string directory)
{
    var database = new LocalDatabase(Path.Combine(directory, "workflow-popup.db"));
    var legacy = JsonSerializer.Deserialize<WorkflowDefinition>(
        """{"id":"legacy","name":"已有流程","steps":[{"action":"clickElement"}]}""",
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    Require(legacy.PopupBindings.Count == 0 && !legacy.Steps[0].DisablePopupAutoDismiss,
        "旧工作流必须默认保留继承行为。");
    database.SaveWorkflow(legacy);

    const string package = "com.example.inventory";
    var rule = new WorkflowPopupRule("update", "版本更新", new(Text: "版本更新"), new(ResourceId: package + ":id/later"));
    var ruleSet = new WorkflowPopupRuleSet("inventory", "库存应用规则", package, [rule]);
    database.SavePopupRuleSet(ruleSet);
    var binding = new WorkflowPopupBinding(package, ruleSet.Id);
    var first = new WorkflowDefinition("first", "流程一", [new("clickElement")]) { PopupBindings = [binding] };
    var second = new WorkflowDefinition("second", "流程二", [new("clickElement", DisablePopupAutoDismiss: true)])
        { PopupBindings = [binding] };
    database.SaveWorkflow(first);
    database.SaveWorkflow(second);

    database.SavePopupRuleSet(ruleSet with { Rules = [rule with { IsEnabled = false }] });
    var saved = database.LoadPopupRuleSets().Single();
    var workflows = database.LoadWorkflows().ToDictionary(workflow => workflow.Id);
    Require(saved.Id == ruleSet.Id && saved.PackageName == package && saved.Rules.SequenceEqual([rule with { IsEnabled = false }]) &&
        workflows[first.Id].PopupBindings.SequenceEqual([binding]) && workflows[second.Id].PopupBindings.SequenceEqual([binding]) &&
        !workflows[first.Id].Steps[0].DisablePopupAutoDismiss && workflows[second.Id].Steps[0].DisablePopupAutoDismiss,
        "两个流程应复用同一规则集，并单独保存本步是否停用自动关闭。");
    Expect<ArgumentException>(() => database.SaveWorkflow(first with { PopupBindings = [binding, binding] }));
    Expect<InvalidOperationException>(() => database.SaveWorkflow(first with
        { PopupBindings = [binding with { RuleSetId = "missing" }] }));
    Expect<InvalidOperationException>(() => database.SaveWorkflow(first with
        { PopupBindings = [binding with { PackageName = "com.example.other" }] }));
    Expect<ArgumentException>(() => database.SavePopupRuleSet(ruleSet with
        { Rules = [rule with { Dismiss = new(ClassName: "android.widget.Button") }] }));
    var recognition = new WorkflowPopupRule("fee", "资金费率", new(Text: "资金费率"), null,
        PopupAnchor: new(ResourceId: package + ":id/feeHistory"));
    Expect<ArgumentException>(() => database.SavePopupRuleSet(ruleSet with { Rules = [recognition with { PopupAnchor = null }] }));
    Expect<ArgumentException>(() => database.SavePopupRuleSet(ruleSet with { Rules = [recognition with { Dismiss = rule.Dismiss }] }));
    database.SavePopupRuleSet(ruleSet with { Rules = [rule, recognition] });
    Require(database.LoadPopupRuleSets().Single().Rules.SequenceEqual([rule, recognition]),
        "自动关闭与仅识别规则应可共存，且仅识别规则应原样保留确认锚点。");
    string longText = new('测', 512);
    var longSelector = new ElementSelector(ResourceId: longText, Text: longText, ContentDescription: longText, ClassName: longText);
    Expect<ArgumentException>(() => database.SavePopupRuleSet(ruleSet with
        { Rules = Enumerable.Range(0, 12).Select(index => rule with { Id = index.ToString(), Popup = longSelector, Dismiss = longSelector }).ToList() }));
    Expect<InvalidOperationException>(() => database.SavePopupRuleSet(ruleSet with { PackageName = "com.example.other" }));
    Expect<InvalidOperationException>(() => database.RemovePopupRuleSet(ruleSet.Id));

    database.RemoveWorkflow(first.Id);
    Expect<InvalidOperationException>(() => database.RemovePopupRuleSet(ruleSet.Id));
    database.SaveWorkflow(second with { PopupBindings = [] });
    database.RemovePopupRuleSet(ruleSet.Id);
    Require(database.LoadPopupRuleSets().Count == 0, "解除全部引用后应允许删除规则集。");
}

static void CheckElementAgentVersions(string directory)
{
    const string agentPackage = "org.example.androidmirroring.agent";
    const string otherPackage = "org.example.androidmirroring.agent.preview";
    const string versionName = "0.10.3 测试";
    Directory.CreateDirectory(directory);
    byte[] manifest = BuildManifest(agentPackage, versionName, utf8: true);
    long versionCode = (1L << 32) | 13;
    Require(ReadApk("agent-utf8.apk", manifest) == (versionCode, versionName) &&
        ReadApk("agent-utf16.apk", BuildManifest(agentPackage, versionName, utf8: false)) == (versionCode, versionName),
        "应从 APK 的两种字符串池读取完整版本号和版本名称。");
    Require(ReadApk("other-agent.apk", BuildManifest(otherPackage, versionName, utf8: true)) == null &&
        ReadApk("damaged-agent.apk", manifest[..(manifest.Length / 2)]) == null &&
        ElementClient.ReadBundledAgentVersion(Path.Combine(directory, "missing-agent.apk")) == null,
        "不相关、残缺或缺失的 APK 都不能用于判断元素服务版本。");

    string otherVersion = $"""
        Package [{otherPackage}] (abcdef):
          versionCode=99 minSdk=26 targetSdk=36
          versionName=9.9.9
        """;
    string installed = $"""
        Packages:
          {otherVersion}
          Package [{agentPackage}] (fedcba):
            versionCode={versionCode} minSdk=26 targetSdk=36
            versionName={versionName}
        """;
    Require(ElementClient.ReadInstalledAgentVersion(installed) == (versionCode, versionName),
        "应仅读取精确包名对应的已安装版本。");
    Require(ElementClient.ReadInstalledAgentVersion(otherVersion) == null &&
        ElementClient.ReadInstalledAgentVersion($"Package [{agentPackage}] (fedcba):\n  versionName=null\n{otherVersion}") == null,
        "不得将前缀相同的包或后一个包的版本当作元素服务版本。");

    (long Code, string Name)? ReadApk(string name, byte[] contents)
    {
        var path = Path.Combine(directory, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var entry = archive.CreateEntry("AndroidManifest.xml").Open())
            entry.Write(contents);
        return ElementClient.ReadBundledAgentVersion(path);
    }

    static byte[] BuildManifest(string package, string label, bool utf8)
    {
        string[] strings = ["manifest", "package", package, "http://schemas.android.com/apk/res/android",
            "versionCode", "versionName", label, "versionCodeMajor"];
        var encoded = strings.Select((utf8 ? Encoding.UTF8 : Encoding.Unicode).GetBytes).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteChunk(0x0003, 8, () =>
        {
            WriteChunk(0x0001, 28, () =>
            {
                writer.Write(strings.Length);
                writer.Write(0);
                writer.Write(utf8 ? 0x100 : 0);
                writer.Write(28 + 4 * strings.Length);
                writer.Write(0);
                int offset = 0;
                foreach (var value in encoded)
                {
                    writer.Write(offset);
                    offset += value.Length + (utf8 ? 3 : 4);
                }
                for (int i = 0; i < strings.Length; i++)
                {
                    if (utf8)
                    {
                        writer.Write((byte)strings[i].Length);
                        writer.Write((byte)encoded[i].Length);
                        writer.Write(encoded[i]);
                        writer.Write((byte)0);
                    }
                    else
                    {
                        writer.Write((ushort)strings[i].Length);
                        writer.Write(encoded[i]);
                        writer.Write((ushort)0);
                    }
                }
            });
            WriteChunk(0x0102, 16, () =>
            {
                writer.Write(1);
                writer.Write(-1);
                writer.Write(-1);
                writer.Write(0);
                writer.Write((ushort)20);
                writer.Write((ushort)20);
                writer.Write((ushort)4);
                writer.Write(new byte[6]);
                WriteAttribute(-1, 1, 3, 2);
                WriteAttribute(3, 4, 16, 13);
                WriteAttribute(3, 5, 3, 6);
                WriteAttribute(3, 7, 17, 1);
            });
            WriteChunk(0x0103, 16, () =>
            {
                writer.Write(1);
                writer.Write(-1);
                writer.Write(-1);
                writer.Write(0);
            });
        });
        return stream.ToArray();

        void WriteAttribute(int ns, int name, byte type, int value)
        {
            writer.Write(ns);
            writer.Write(name);
            writer.Write(type == 3 ? value : -1);
            writer.Write((ushort)8);
            writer.Write((byte)0);
            writer.Write(type);
            writer.Write(value);
        }

        void WriteChunk(ushort kind, ushort headerSize, Action body)
        {
            long start = stream.Position;
            writer.Write(kind);
            writer.Write(headerSize);
            writer.Write(0);
            body();
            while (stream.Position % 4 != 0)
                writer.Write((byte)0);
            long end = stream.Position;
            stream.Position = start + 4;
            writer.Write((int)(end - start));
            stream.Position = end;
        }
    }
}

static void CheckDeviceCommands()
{
    var arguments = AdbCommandRunner.Parse("adb install -r \"C:\\Test data\\mobile.apk\"");
    Require(arguments.SequenceEqual(["install", "-r", @"C:\Test data\mobile.apk"]), "ADB 引号被错误拆分。");
    Expect<ArgumentException>(() => AdbCommandRunner.Parse("kill-server"));
    Expect<ArgumentException>(() => AdbCommandRunner.Parse("shell \"not closed"));
    Expect<ArgumentException>(() => AdbCommandRunner.Parse("shell getprop\nanother command"));
}

static void CheckDeviceDiscovery()
{
    var devices = """
        List of devices attached
        192.0.2.10:5555 device product:test model:Wired_Phone transport_id:1
        adb-paired-code._adb-tls-connect._tcp.local. device model:Paired_Phone transport_id:2
        usb123 unauthorized usb:1-2 transport_id:3
        Usb456 device product:test model:Usb_Phone transport_id:4
        emulator-5554 device model:sdk_phone transport_id:5
        usb-offline offline transport_id:6
        """;
    var broadcasts = """
        List of discovered mdns services
        legacy-phone     _adb._tcp                          192.0.2.10:5555
        adb-paired-code  _adb-tls-connect._tcp               192.0.2.11:37895
        adb-new-code     _adb-tls-connect._tcp               [2001:db8::12]:40111
        adb-new-code     _adb-tls-pairing._tcp               [2001:db8::12]:40112
        unknown          _printer._tcp                      192.0.2.13:631
        broken           _adb._tcp                          invalid
        """;
    var found = AdbClient.ParseDiscoveredDevices(devices, broadcasts);
    Require(found.Count == 6, "发现结果重复，或误识别了配对端口、模拟器或非 ADB 服务。");
    Require(found[0] is { Endpoint: "192.0.2.10:5555", DisplayName: "Wired Phone", IsConnected: true, ConnectionType: null },
        "已连接的 ADB 地址未正确显示，或错误推断了物理链路。");
    Require(found[1] is { Endpoint: "192.0.2.11:37895", DisplayName: "Paired Phone", IsConnected: true, ConnectionType: ConnectionKind.Wifi },
        "已连接的无线调试别名没有匹配到广播地址。");
    Require(found[1] is { State: AdbDiscoveryState.Connected, TransportSerial: "adb-paired-code._adb-tls-connect._tcp.local." },
        "无线调试需保留当前已连接的 ADB 传输别名。");
    Require(found.Single(device => device.Endpoint == "[2001:db8::12]:40111") is
        { IsConnected: false, ConnectionType: ConnectionKind.Wifi, State: AdbDiscoveryState.Discovered },
        "广播地址应保留待检测状态。");
    Require(found.Single(device => device.Endpoint == "usb:Usb456") is
        { IsUsb: true, IsConnected: true, ConnectionType: ConnectionKind.Wired, DisplayName: "Usb Phone" },
        "USB 直连设备未正确识别。");
    Require(found.Single(device => device.Endpoint == "usb:usb123") is
        { IsUsb: true, IsConnected: false, State: AdbDiscoveryState.Unauthorized },
        "USB 待授权设备不应显示已连接。");
    Require(found.Single(device => device.Endpoint == "usb:usb-offline").State == AdbDiscoveryState.Offline,
        "离线设备应与未授权和只发现的设备区分。");
    var usbLink = new DeviceLink(DeviceRegistry.NormalizeEndpoint(" USB:Usb456 ")!, ConnectionKind.Wired);
    Require(usbLink.IsUsb && usbLink.AdbSerial == "Usb456", "直接 ADB 命令应使用原始 USB 序列号。");
    Require(AdbClient.ParseDiscoveredDevices("", "phone _adb._tcp 192.0.2.12:5555").Single().ConnectionType is null,
        "网络 ADB 广播不应强制推断为无线连接。");
}

static void CheckConnectionMessages()
{
    var usb = new DeviceLink("usb:Usb123", ConnectionKind.Wired);
    var wifi = new DeviceLink("192.0.2.20:40425", ConnectionKind.Wifi);
    Require(AdbClient.IsDeviceReady(new AdbResult(0, "device\r\n", "")), "可用的 ADB 状态误判。");
    Require(!AdbClient.IsDeviceReady(new AdbResult(1, "device", "")), "非零退出码不应视为连接成功。");
    Require(AdbClient.DescribeConnectionFailure(usb, new AdbResult(1, "", "error: device unauthorized"), null)
        .Contains("允许 USB 调试"), "USB 未授权应提示手机侧确认。");
    Require(AdbClient.DescribeConnectionFailure(wifi, new AdbResult(1, "", "error: device not found"),
        new AdbResult(1, "failed to authenticate to device", "")).Contains("重新配对"),
        "无线认证失败不应被随后的未找到状态掩盖。");
    Require(AdbClient.DescribeConnectionFailure(wifi, new AdbResult(1, "", "error: device offline"), null)
        .Contains("离线"), "离线设备应提供准确提示。");
    Require(AdbClient.DescribeConnectionFailure(wifi, new AdbResult(1, "", "error: no devices/emulators found"), null)
        .Contains("刷新设备"), "找不到网络地址时应提示刷新。");
}

static void CheckRestartClearsPreview()
{
    var tile = new DeviceTile(new DeviceEntry("preview", "测试设备", "", "usb:preview", null));
    tile.SetStatus(new MirroringStatus(MirroringState.Connected));
    tile.SetFrame(new DeviceFrame(1, 1, 4, [0, 0, 0, 255], false));
    Require(tile.Preview is not null && tile.IsOnline, "连接后未显示已解码画面。");

    tile.SetStatus(new MirroringStatus(MirroringState.Connecting));
    Require(tile.IsConnecting && tile.ShowPlaceholder && tile.Preview is null,
        "重连时没有清除上一次会话的画面。");
}

static async Task CheckSelectingDevicesAsync(string directory)
{
    await using var services = new ApplicationServices(Path.Combine(directory, "selection"),
        Path.Combine(directory, "missing-adb.exe"));
    services.Devices.Save(new DeviceEntry("phone-a", "设备一", "", "usb:PhoneA", null));
    services.Devices.Save(new DeviceEntry("phone-b", "设备二", "", "usb:PhoneB", null));
    services.Devices.Save(new DeviceEntry("phone-c", "设备三", "", "usb:PhoneC", null));
    services.Devices.Save(new DeviceEntry("phone-d", "已停用设备", "", "usb:PhoneD", null) { IsEnabled = false });
    services.Devices.Save(new DeviceEntry("phone-e", "离线设备", "", "usb:PhoneE", null));
    var viewModel = new MainWindowViewModel(services);
    try
    {
        var first = viewModel.Tiles[0];
        var second = viewModel.Tiles[1];
        var connecting = viewModel.Tiles[2];
        var disabled = viewModel.Tiles[3];
        var offline = viewModel.Tiles[4];
        foreach (var tile in new[] { first, second })
        {
            tile.SetStatus(new MirroringStatus(MirroringState.Connected));
            tile.SetFrame(new DeviceFrame(1, 1, 4, [0, 0, 0, 255], false));
        }
        var firstPreview = first.Preview;
        var secondPreview = second.Preview;
        connecting.SetStatus(new MirroringStatus(MirroringState.Connecting));

        await viewModel.SelectTileAsync(first, false);
        await viewModel.SelectTileAsync(second, false);
        await viewModel.SelectTileAsync(connecting, false);

        Require(viewModel.ActiveTile == connecting && connecting.IsConnecting, "选择连接中的手机重复发起了连接。");
        Require(first.IsOnline && first.Preview == firstPreview &&
            second.IsOnline && second.Preview == secondPreview, "选择其他手机时中断了在线设备的投屏。");

        var beforeDrag = viewModel.GetDeviceWallSelection();
        viewModel.SetDeviceWallSelection(["phone-b", "phone-d", "phone-e", "unknown", "phone-b"]);
        Require(viewModel.SelectedTiles.SequenceEqual([second, offline]) &&
            viewModel.SelectionSummary == "已选 2 台" && !disabled.IsSelected,
            "框选只应设置有效设备并去重。");
        Require(viewModel.ActiveTile == connecting && connecting.IsConnecting && !offline.IsConnecting &&
            first.Preview == firstPreview && second.Preview == secondPreview,
            "框选不应切换右侧设备或重新连接任何设备。");

        viewModel.SetDeviceWallSelection(beforeDrag.Concat(["phone-b"]));
        Require(viewModel.SelectedTiles.Contains(connecting) && viewModel.SelectedTiles.Contains(second),
            "追加框选应保留开始时的选择。");
        viewModel.SetDeviceWallSelection(beforeDrag);
        Require(viewModel.SelectedTiles.SequenceEqual([connecting]), "取消框选应恢复开始时的选择。");
    }
    finally
    {
        viewModel.Close();
    }
}

static Task CheckManagingDeviceCardsOnDispatcherAsync(string directory, string workflowClickTestPort)
{
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        _ = dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await CheckManagingDeviceCardsAsync(directory);
                await CheckReorderingDeviceCardsAsync(directory);
                await CheckBatchAdbDeviceChoicesAsync(directory);
                await CheckDeviceWallShortcutsAsync(directory);
                await CheckWorkflowDirectoryAsync(directory);
                await CheckWorkflowHighFrameRateAsync(directory);
                await CheckInspectorHighFrameRateAsync(directory, workflowClickTestPort);
                await CheckWorkflowPointCaptureAsync(directory, workflowClickTestPort);
                await CheckWorkflowLocatorCandidateEditorAsync(directory, workflowClickTestPort);
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
        Dispatcher.Run();
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
}

static async Task CheckWorkflowHighFrameRateAsync(string directory)
{
    await using var services = new ApplicationServices(Path.Combine(directory, "workflow-preview"), Path.Combine(directory, "missing-adb.exe"));
    services.Devices.Save(new DeviceEntry("workflow-a", "采集设备一", "", "usb:WorkflowA", null));
    services.Devices.Save(new DeviceEntry("workflow-b", "采集设备二", "", "usb:WorkflowB", null));
    var sessions = System.Threading.Channels.Channel.CreateUnbounded<(DeviceLink Link, RecordingProfile Profile,
        Action<DeviceFrame> Receive, CancellationToken Stop)>();
    var viewModel = new MainWindowViewModel(services, async (link, profile, receive, stop) =>
    {
        await sessions.Writer.WriteAsync((link, profile, receive, stop), stop);
        await Task.Delay(Timeout.Infinite, stop);
    });
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var dispatcher = Dispatcher.CurrentDispatcher;
    try
    {
        var first = viewModel.Tiles[0];
        var second = viewModel.Tiles[1];
        first.SetLink(new DeviceLink("usb:WorkflowA", ConnectionKind.Wired));
        second.SetLink(new DeviceLink("usb:WorkflowB", ConnectionKind.Wired));
        first.SetStatus(new MirroringStatus(MirroringState.Connected));
        second.SetStatus(new MirroringStatus(MirroringState.Connected));
        first.SetFrame(Frame(2, 4, 11));
        second.SetFrame(Frame(2, 4, 21));
        var firstWall = first.Preview;
        var secondWall = second.Preview;
        await viewModel.SelectTileAsync(second, false);
        viewModel.SetWorkflowDevicePageVisible(true);
        await viewModel.SelectWorkflowDeviceAsync(first);

        var firstStream = await sessions.Reader.ReadAsync(deadline.Token);
        Require(firstStream.Link == first.Link && firstStream.Profile.MaxFps == 30 && viewModel.ActiveTile == second &&
            viewModel.WorkflowDisplayPreview == firstWall && viewModel.WorkflowDisplayStatus == "高帧率加载中",
            "工作流应以普通画面先显示采集设备，并为它请求独立高帧率流。");
        firstStream.Receive(Frame(8, 4, 101));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, deadline.Token);
        Require(viewModel.WorkflowDisplayPreview == firstWall, "方向不一致的高清帧遮盖了普通预览。");
        firstStream.Receive(Frame(4, 8, 101));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, deadline.Token);
        Require(viewModel.WorkflowDisplayPreview is { PixelHeight: 8 } && viewModel.WorkflowDisplayEpoch == 101 &&
            viewModel.WorkflowDisplayStatus == "高帧率预览", "高清首帧就绪后工作流没有自动切换。");

        await viewModel.SelectWorkflowDeviceAsync(second);
        var secondStream = await sessions.Reader.ReadAsync(deadline.Token);
        firstStream.Receive(Frame(4, 8, 101));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, deadline.Token);
        Require(firstStream.Stop.IsCancellationRequested && secondStream.Link == second.Link &&
            viewModel.WorkflowDisplayPreview == secondWall && first.Preview == firstWall && second.Preview == secondWall &&
            first.IsOnline && second.IsOnline && first.StreamEpoch == 11 && second.StreamEpoch == 21,
            "切换采集设备后，旧高清画面或设备墙会话受到了影响。");

        secondStream.Receive(Frame(4, 8, 201));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, deadline.Token);
        Require(viewModel.WorkflowDisplayPreview is { PixelHeight: 8 }, "第二台采集设备未切换至高清画面。");
        secondStream.Receive(Frame(8, 4, 202));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, deadline.Token);
        Require(secondStream.Stop.IsCancellationRequested && viewModel.WorkflowDisplayPreview == secondWall,
            "高清流先收到旋转时应等待普通流切换方向。");
        viewModel.ReceiveFrame(second.Device!.Id, Frame(4, 2, 22));
        var rotatedStream = await sessions.Reader.ReadAsync(deadline.Token);
        Require(rotatedStream.Link == second.Link && viewModel.WorkflowDisplayPreview == second.Preview,
            "设备墙旋转后没有重建相应的独立高清流。");

        viewModel.SetWorkflowDevicePageVisible(false);
        Require(rotatedStream.Stop.IsCancellationRequested && viewModel.WorkflowDisplayPreview == null &&
            first.IsOnline && first.Preview == firstWall && second.IsOnline && second.StreamEpoch == 22,
            "退出编辑应停止高清会话，同时保留普通设备墙会话。");
    }
    finally
    {
        viewModel.Close();
    }

    static DeviceFrame Frame(int width, int height, long epoch) =>
        new DeviceFrame(width, height, width * 4, new byte[width * height * 4], false) { StreamEpoch = epoch };
}

static async Task CheckInspectorHighFrameRateAsync(string directory, string portVariable)
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "inspector-preview"), fakeAdb);
        services.Devices.Save(new DeviceEntry("inspector-a", "检查设备", "", "usb:WorkflowClickTestDevice", null));
        services.Devices.Save(new DeviceEntry("inspector-b", "其他设备", "", "usb:InspectorB", null));
        var sessions = System.Threading.Channels.Channel.CreateUnbounded<(DeviceLink Link, RecordingProfile Profile,
            Action<DeviceFrame> Receive, CancellationToken Stop)>();
        var viewModel = new MainWindowViewModel(services, async (link, profile, receive, stop) =>
        {
            await sessions.Writer.WriteAsync((link, profile, receive, stop), stop);
            await Task.Delay(Timeout.Infinite, stop);
        });
        try
        {
            var first = viewModel.Tiles.Single(tile => tile.Device?.Id == "inspector-a");
            var second = viewModel.Tiles.Single(tile => tile.Device?.Id == "inspector-b");
            first.SetLink(new DeviceLink(first.Device!.WiredEndpoint!, ConnectionKind.Wired));
            second.SetLink(new DeviceLink(second.Device!.WiredEndpoint!, ConnectionKind.Wired));
            first.SetStatus(new MirroringStatus(MirroringState.Connected));
            second.SetStatus(new MirroringStatus(MirroringState.Connected));
            // 两路画面的宽高比不同，用于验证点位几何确实取自当前显示源。
            first.SetFrame(Frame(8, 20, 11));
            second.SetFrame(Frame(10, 20, 21));
            var firstWall = first.Preview;
            var secondWall = second.Preview;
            await viewModel.SelectTileAsync(first, false);
            viewModel.SetDetailPreviewVisible(true);
            var session = await sessions.Reader.ReadAsync(deadline.Token);
            Require(session.Link == first.Link && session.Profile.MaxFps == 30 && viewModel.ActiveDisplayPreview == firstWall,
                "元素检查应先显示普通流，并沿用当前设备的高清帧率配置。");
            viewModel.SetDetailPreviewVisible(true);

            var target = new ElementNode("inspector-target", "目标", "", "android.widget.TextView", new(40, 90, 70, 140),
                false, false, false, false, true, Index: 1, ParentIndex: -1) { VisibleToUser = true };
            var result = new ElementTree("com.example.inspector", 18, false, [target])
            {
                ScreenWidth = 100, ScreenHeight = 200, Rotation = 0, DisplayId = 0,
                SupportsPointQuery = true, HitNodeIndices = [1], HitSearchComplete = true
            };

            var stalePick = viewModel.PickElementAtAsync(.5, .5);
            await ReplyToPointAsync(result, Frame(20, 40, 101));
            await stalePick.WaitAsync(deadline.Token);
            Require(viewModel.ActiveDisplayPreview is { PixelWidth: 20 } && viewModel.SelectedElement == null &&
                !session.Stop.IsCancellationRequested && !sessions.Reader.TryRead(out _),
                "进入元素检查应复用同一高清会话，画面切换前发出的点选结果应丢弃。");

            var highRatePick = viewModel.PickElementAtAsync(.5, .5);
            await ReplyToPointAsync(result, Frame(20, 40, 101));
            await highRatePick.WaitAsync(deadline.Token);
            Require(viewModel.SelectedElement?.Node?.ResourceId == target.ResourceId &&
                viewModel.ElementScreenWidth == 100 && viewModel.ElementScreenHeight == 200 && !listener.Pending(),
                "同一高清源的逐帧更新不应打断点选，定位应使用显示画面的几何并保持只读。");

            viewModel.SetDetailPreviewVisible(false);
            Require(session.Stop.IsCancellationRequested && first.IsOnline && second.IsOnline &&
                first.Preview == firstWall && second.Preview == secondWall && first.StreamEpoch == 11 && second.StreamEpoch == 21,
                "退出详情和检查页只应释放高清会话，两台设备的普通投屏应继续。");

            async Task ReplyToPointAsync(ElementTree tree, DeviceFrame nextFrame)
            {
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                using var request = await ReadElementRequestAsync(stream, reader, deadline.Token);
                var body = request.RootElement;
                Require(body.GetProperty("operation").GetString() == "getElementsAtPoint" &&
                    body.GetProperty("x").GetDouble() == .5 && body.GetProperty("y").GetDouble() == .5,
                    "元素检查应发送坐标定位请求。");
                session.Receive(nextFrame);
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, deadline.Token);
                string response = JsonSerializer.Serialize(new { requestId = body.GetProperty("requestId").GetString(), ok = true, result = tree },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
            }
        }
        finally
        {
            viewModel.Close();
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }

    static DeviceFrame Frame(int width, int height, long epoch) =>
        new DeviceFrame(width, height, width * 4, new byte[width * height * 4], false) { StreamEpoch = epoch };
}

static async Task CheckWorkflowDirectoryAsync(string directory)
{
    await using var services = new ApplicationServices(Path.Combine(directory, "workflow-directory"));
    var inventory = new WorkflowDefinition("inventory", "查询商品库存",
    [
        new WorkflowStep("openApp", "com.example.inventory", Name: "打开库存应用"),
        new WorkflowStep("clickElement", ResourceId: "com.example.inventory:id/input_sku"),
        new WorkflowStep("setText", InputText: "SKU-1024", Name: "输入商品编号"),
        new WorkflowStep("swipe", SwipeDirection: "up", SwipeDistancePercent: 60, ResourceId: "list"),
        new WorkflowStep("swipe", RelativeSwipe: new WorkflowSwipeTrack(.5, .8, .5, .2))
    ]);
    var login = new WorkflowDefinition("login", "LOGIN 检查", []);
    services.Database.SaveWorkflow(inventory);
    services.Database.SaveWorkflow(login);
    var vm = new MainWindowViewModel(services);
    try
    {
        vm.ActiveWorkflow = vm.WorkflowCatalog.Single(item => item.Id == inventory.Id);
        var preview = vm.WorkflowPreviewSteps;
        Require(preview.Count == 5 && preview[0].Number == "01" && preview[0].Name == "打开库存应用" &&
            preview[0].Action == "打开应用" && preview[0].Parameters.Contains("com.example.inventory", StringComparison.Ordinal) &&
            preview[1].Parameters.Contains("input_sku", StringComparison.Ordinal) &&
            preview[2].Parameters.Contains("SKU-1024", StringComparison.Ordinal) &&
            preview[3].Parameters.Contains("60", StringComparison.Ordinal) &&
            preview[4].Parameters.Length > 0, "主页面步骤预览应展示已保存的动作、参数和顺序。");

        vm.WorkflowSearchText = "  login  ";
        Require(vm.FilteredWorkflowCatalog is [{ Id: "login" }] && vm.ActiveWorkflow?.Id == "login" &&
            !vm.HasWorkflowPreviewSteps && !vm.HasWorkflowSteps, "按名称筛选后应显示匹配项，空流程不可运行。");
        vm.WorkflowSearchText = "没有匹配";
        Require(!vm.HasFilteredWorkflows && vm.ActiveWorkflow == null && vm.WorkflowPreviewSteps.Count == 0 &&
            vm.WorkflowDirectoryEmptyText.Length > 0, "没有匹配时应清空详情并显示空结果。");
        vm.WorkflowSearchText = "";
        Require(vm.FilteredWorkflowCatalog.Count == 2 && vm.ActiveWorkflow?.Id == inventory.Id &&
            vm.HasWorkflowPreviewSteps, "清除筛选后应恢复之前的工作流。");

        vm.DraftName = "库存核对";
        Require(vm.SaveWorkflowName(rename: true) && vm.ActiveWorkflow?.Name == "库存核对" &&
            vm.FilteredWorkflowCatalog.Any(item => item.Name == "库存核对"), "重命名后目录和当前详情应同步。");

        vm.DraftName = "新增工作流检查";
        Require(vm.SaveWorkflowName(rename: false) && vm.IsWorkflowEditing, "从目录新建应进入编辑器。");
        vm.AddStep();
        vm.StepAction = "wait";
        vm.StepValue = "0";
        var waitStep = vm.ActiveStep;
        vm.ConfirmStep();
        Require(vm.WorkflowSteps.Count == 1 && vm.ActiveStep == waitStep && waitStep?.IsConfirmed == true,
            "确认步骤应保留当前选中步骤和列表长度。");
        vm.AddStep();
        Require(vm.WorkflowSteps.Count == 2 && vm.ActiveStep?.IsEmptyDraft == true,
            "通过加号才能在确认后新建步骤。");
        vm.SaveStep();
        vm.CancelWorkflowEditing();
        Require(vm.ActiveWorkflow?.Name == "新增工作流检查" && vm.FilteredWorkflowCatalog.Count == 3 &&
            vm.WorkflowPreviewSteps is [{ Action: "等待" }], "退出编辑后应预览新保存的步骤。");
        vm.RemoveWorkflow();
        Require(vm.FilteredWorkflowCatalog.Count == 2 &&
            services.Database.LoadWorkflows().All(item => item.Name != "新增工作流检查"), "删除后列表和存储应同步。");

        vm.ActiveWorkflow = vm.WorkflowCatalog.Single(item => item.Id == inventory.Id);
        vm.BeginWorkflowEditing();
        vm.AddStep();
        Require(vm.CanWaitForWorkflowTarget && vm.StepWaitForTargetReady, "新建点击步骤应默认勾选等待目标就绪。");
        vm.StepAction = "setText";
        Require(vm.CanWaitForWorkflowTarget && vm.StepWaitForTargetReady, "新建输入步骤应默认勾选等待目标就绪。");
        vm.StepAction = "swipe";
        Require(vm.CanWaitForWorkflowTarget && vm.StepWaitForTargetReady, "新建容器滑动步骤应默认勾选等待目标就绪。");
        vm.StepAction = "clickElement";
        vm.StepResourceId = "details";
        var conflict = vm.ActiveStep!;
        conflict.ClickLocatorVerified = false;
        vm.AddStep();
        vm.StepAction = "wait";
        vm.StepValue = "0";
        vm.SaveStep();
        Require(vm.ActiveStep == conflict && services.Database.LoadWorkflows().Single(item => item.Id == inventory.Id).Steps.Count == 5,
            "切换步骤后保存应提示处理之前已知不唯一的点击条件。");
        conflict.ClickLocatorVerified = true;
        vm.StepClickAnchorText = "商品甲";
        Require(conflict.ClickLocatorVerified == false, "更改已验证的定位条件后应重新验证。");
        conflict.ClickLocatorVerified = true;
        vm.SaveStep();
        var saved = services.Database.LoadWorkflows().Single(item => item.Id == inventory.Id);
        Require(saved.Steps.Count == 7 && saved.Steps[5].ClickAnchorText == "商品甲" && saved.Steps[5].WaitForTargetReady &&
            !saved.Steps[6].WaitForTargetReady, "保存时应保留点击步骤的默认勾选，普通等待步骤不使用目标就绪等待。");
        vm.ActiveStep = vm.WorkflowSteps[1];
        Require(vm.CanWaitForWorkflowTarget && !vm.StepWaitForTargetReady, "旧有点击步骤默认关闭就绪等待。");
        vm.StepWaitForTargetReady = true;
        vm.ActiveStep = vm.WorkflowSteps[2];
        Require(vm.CanWaitForWorkflowTarget && !vm.StepWaitForTargetReady, "输入步骤可以独立设置就绪等待。");
        vm.ActiveStep = vm.WorkflowSteps[3];
        Require(vm.CanWaitForWorkflowTarget, "容器滑动应显示就绪等待选项。");
        vm.ActiveStep = vm.WorkflowSteps[4];
        Require(!vm.CanWaitForWorkflowTarget, "画面轨迹滑动不应显示就绪等待选项。");
        vm.ActiveStep = vm.WorkflowSteps[5];
        vm.StepWaitForTargetReady = false;
        vm.SaveStep();
        saved = services.Database.LoadWorkflows().Single(item => item.Id == inventory.Id);
        Require(!saved.Steps[5].WaitForTargetReady, "手动取消的勾选应随步骤保存。");
        Require(saved.Steps[1].WaitForTargetReady &&
            vm.WorkflowPreviewSteps[1].Parameters.Contains("执行前等待目标就绪", StringComparison.Ordinal),
            "就绪等待应随当前动作保存并出现在步骤预览中。");
    }
    finally
    {
        vm.Close();
    }
}

static async Task CheckBatchAdbDeviceChoicesAsync(string directory)
{
    await using var services = new ApplicationServices(Path.Combine(directory, "batch-adb-selection"),
        Path.Combine(directory, "missing-adb.exe"));
    for (int number = 1; number <= 50; number++)
    {
        services.Devices.Save(new DeviceEntry($"phone-{number}", $"小米{number:D2}", number <= 25 ? "测试组" : "发布组",
            $"usb:BatchPhone{number}", null) { IsEnabled = number is not (4 or 28 or 50) });
    }

    var viewModel = new MainWindowViewModel(services);
    try
    {
        foreach (var tile in viewModel.Tiles.Where(tile => tile.Device?.Id is "phone-1" or "phone-2" or "phone-3" or "phone-26"))
            tile.SetStatus(new MirroringStatus(MirroringState.Connected));

        viewModel.BeginDeviceChoices(includeDisabled: true);
        var releaseDevice = viewModel.AdbSelectionRows.Single(row => row.Name == "小米26");
        Require(viewModel.AdbSelectionRows.Count() == 50 &&
            viewModel.AdbSelectionRows.Count(row => row.CanSelect) == 47 &&
            viewModel.AdbSelectionRows.Single(row => row.Name == "小米04") is { CanSelect: false, StateLabel: "已停用" },
            "批量 ADB 选择未展示全部登记设备，或停用设备仍可选。");

        viewModel.AdbSelectionStatus = "online";
        Require(viewModel.AdbSelectionRows.Count() == 4, "在线筛选结果不正确。");
        viewModel.AdbSelectionStatus = "offline";
        Require(viewModel.AdbSelectionRows.Count() == 43 &&
            viewModel.AdbSelectionRows.All(row => row.CanSelect), "未在线筛选应保留已启用的离线设备。");
        viewModel.AdbSelectionStatus = "disabled";
        Require(viewModel.AdbSelectionRows.Count() == 3 && !viewModel.AdbSelectionCanSelectAll &&
            viewModel.AdbSelectionRows.All(row => !row.CanSelect), "全部停用的结果不应启用全选。");
        viewModel.AdbSelectionStatus = "all";

        releaseDevice.IsChecked = true;
        viewModel.AdbSelectionSearch = "测试组";
        Require(viewModel.AdbSelectionRows.Count() == 25 && viewModel.AdbSelectionAllChecked == false,
            "分组搜索有误，或隐藏的勾选影响了表头状态。");
        viewModel.AdbSelectionRows.Single(row => row.Name == "小米01").IsChecked = true;
        Require(viewModel.AdbSelectionAllChecked == null, "部分勾选时，表头应显示三态中的半选。");
        viewModel.SelectAllAdbChoices();
        Require(viewModel.AdbSelectionRows.Count(row => row.IsChecked) == 24 &&
            viewModel.AdbSelectionRows.Any(row => row is { IsChecked: true, StateLabel: "离线" }) &&
            releaseDevice.IsChecked && viewModel.AdbSelectionAllChecked == true && !viewModel.HasSelection,
            "全选应覆盖所有可选筛选结果，保留隐藏勾选，并且只更新草稿。");
        viewModel.ToggleAllAdbChoices();
        Require(viewModel.AdbSelectionRows.All(row => !row.IsChecked) && releaseDevice.IsChecked,
            "取消当前结果的全选不应影响隐藏的勾选。");
        viewModel.ToggleAllAdbChoices();
        Require(viewModel.SaveDeviceChoices(allowEmpty: true) && viewModel.SelectedTiles.Count == 25 &&
            viewModel.SelectedTiles.Any(tile => tile.Device?.Id == "phone-26") &&
            viewModel.AdbSelectionPreview.Count() == 3 && viewModel.AdbSelectionMoreLabel.Contains("22", StringComparison.Ordinal),
            "保存遗漏了隐藏勾选，或执行设备摘要未正确折叠。");
        viewModel.EndAdbDeviceChoices();

        viewModel.BeginDeviceChoices(includeDisabled: true);
        Require(viewModel.AdbSelectionRows.Count() == 50 && viewModel.AdbSelectionRows.Count(row => row.IsChecked) == 25,
            "重新打开弹窗应恢复已提交目标并重置筛选。");
        viewModel.SelectAllAdbChoices();
        Require(viewModel.AdbSelectionRows.Count(row => row.IsChecked) == 47,
            "无筛选时应全选 50 台设备中的全部 47 台可选设备。");
        viewModel.ClearAdbDeviceChoices();
        viewModel.EndAdbDeviceChoices();
        Require(viewModel.SelectedTiles.Count == 25, "取消弹窗后不应保存清空的草稿。");

        viewModel.BeginDeviceChoices(includeDisabled: true);
        viewModel.ClearAdbDeviceChoices();
        Require(viewModel.SaveDeviceChoices(allowEmpty: true) && !viewModel.HasSelection,
            "确认清空后应移除全部批量 ADB 执行设备。");
        viewModel.EndAdbDeviceChoices();

        viewModel.BeginDeviceChoices();
        Require(viewModel.DeviceChoices.Count == 47 && !viewModel.SaveDeviceChoices(),
            "工作流选择应继续排除停用设备，并要求至少选择一台。");
    }
    finally
    {
        viewModel.Close();
    }
}

static async Task CheckDeviceWallShortcutsAsync(string directory)
{
    const string templateId = "test-shortcut";
    const string actionId = "template:" + templateId;
    const string originalCommand = "shell getprop ro.product.model";
    const string updatedCommand = "shell getprop ro.build.version.release";
    await using var services = new ApplicationServices(Path.Combine(directory, "wall-shortcuts"),
        Path.Combine(directory, "missing-adb.exe"));
    using (var connection = services.Database.Open())
    using (var insert = connection.CreateCommand())
    {
        insert.CommandText = "INSERT INTO store(category,id,value) VALUES ('command',$id,$value)";
        insert.Parameters.AddWithValue("$id", templateId);
        insert.Parameters.AddWithValue("$value", """
            {"id":"test-shortcut","name":"测试快捷命令","command":"shell getprop ro.product.model"}
            """);
        insert.ExecuteNonQuery();
    }
    services.Devices.Save(new DeviceEntry("shortcut-a", "设备一", "", "usb:ShortcutA", null));
    services.Devices.Save(new DeviceEntry("shortcut-b", "设备二", "", "usb:ShortcutB", null));

    var viewModel = new MainWindowViewModel(services);
    try
    {
        var first = viewModel.Tiles[0];
        var second = viewModel.Tiles[1];
        first.SetStatus(new MirroringStatus(MirroringState.Connected));
        second.SetStatus(new MirroringStatus(MirroringState.Connected));
        await viewModel.SelectTileAsync(first, false);

        viewModel.ActiveAdbTemplate = viewModel.AdbTemplates.Single(item => item.Id == templateId);
        Require(viewModel.ActiveAdbTemplate is { ShowInDeviceWall: false } && !viewModel.AdbTemplateShowInDeviceWall,
            "旧模板缺少快捷开关时应默认为关闭。");
        viewModel.AdbTemplateShowInDeviceWall = true;
        viewModel.PrepareRun("批量操作", quickAction: true, trial: false);
        Require(viewModel.WallBatchActions.Select(item => (item.Value, item.Group)).SequenceEqual(
                [("home", "常用动作"), ("back", "常用动作")]) && viewModel.SelectedBatchAction == "home",
            "未保存的快捷开关不应改变内置动作和弹窗默认选择。");

        viewModel.AdbCommandText = "kill-server";
        Expect<ArgumentException>(viewModel.SaveCurrentAdbTemplate);
        Require(services.Database.LoadCommandTemplates().Single(item => item.Id == templateId) is
            { ShowInDeviceWall: false, Command: originalCommand }, "非法快捷命令不应被保存或加入设备墙。");
        viewModel.AdbCommandText = originalCommand;
        viewModel.SaveCurrentAdbTemplate();
        Require(services.Database.LoadCommandTemplates().Single(item => item.Id == templateId).ShowInDeviceWall,
            "已保存的快捷开关未持久化。");
        viewModel.PrepareRun("批量操作", quickAction: true, trial: false);
        Require(viewModel.WallBatchActions.Single(item => item.Value == actionId) is
            { Label: "测试快捷命令", Group: "自定义 ADB" }, "设备墙应按模板 ID 显示已保存的自定义动作。");
        viewModel.SelectedBatchAction = actionId;
        viewModel.AdbCommandText = updatedCommand;
        Require(viewModel.WallBatchCommandPreview == originalCommand, "设备墙预览读到了尚未保存的 ADB 草稿。");

        await viewModel.SelectTileAsync(second, false);
        Task running;
        using (services.Operations.TryAcquire(first.Device!.Id) ?? throw new Exception("无法模拟设备操作互斥。"))
        {
            running = viewModel.RunQuickActionAsync();
            Require(viewModel.IsRunning && viewModel.RunTargets.SequenceEqual([first]),
                "快捷动作应使用打开弹窗时的设备快照，并等待目标设备上的操作完成。");
            await viewModel.RunQuickActionAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        await viewModel.RunQuickActionAsync();
        Require(viewModel.RunResults is [{ DeviceName: "设备一" }] && viewModel.AdbResults.Count == 0 &&
            services.Database.LoadRecentResults() is [{ DeviceId: "shortcut-a" }],
            "快捷动作重复创建批次、使用了变更后的设备选择，或写入了独立的批量 ADB 结果。");

        viewModel.SaveCurrentAdbTemplate();
    }
    finally
    {
        viewModel.Close();
    }

    var reopened = new MainWindowViewModel(services);
    try
    {
        reopened.ActiveAdbTemplate = reopened.AdbTemplates.Single(item => item.Id == templateId);
        reopened.PrepareRun("批量操作", quickAction: true, trial: false);
        reopened.SelectedBatchAction = actionId;
        Require(reopened.AdbTemplateShowInDeviceWall && reopened.WallBatchCommandPreview == updatedCommand,
            "重新打开后未加载模板的最新命令和显示状态。");

        reopened.AdbTemplateShowInDeviceWall = false;
        reopened.SaveCurrentAdbTemplate();
        reopened.PrepareRun("批量操作", quickAction: true, trial: false);
        Require(reopened.WallBatchActions.All(item => item.Value != actionId) &&
            services.Database.LoadCommandTemplates().Single(item => item.Id == templateId) is
            { ShowInDeviceWall: false, Command: updatedCommand },
            "关闭设备墙显示后，自定义动作未下架或原 ADB 模板被改变。");
    }
    finally
    {
        reopened.Close();
    }
}

static async Task CheckManagingDeviceCardsAsync(string directory)
{
    var dataDirectory = Path.Combine(directory, "device-wall-management");
    await using var services = new ApplicationServices(dataDirectory, Path.Combine(directory, "missing-adb.exe"));
    services.Database.SaveSettings(new AppSettings { AutoReconnect = false });
    var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDirectory, "console.db") };
    using (var connection = new SqliteConnection(connectionString.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO devices(id, value) VALUES ('phone-a', $value)";
        command.Parameters.AddWithValue("$value", """
            {"id":"phone-a","name":"设备一","group":"","wiredEndpoint":"usb:PhoneA","wifiEndpoint":null}
            """);
        command.ExecuteNonQuery();
    }
    var legacy = services.Devices.List().Single();
    Require(legacy is { IsEnabled: true, Note: "" }, "旧设备记录应默认启用且备注为空。");
    var secondEntry = new DeviceEntry("phone-b", "设备二", "分组一", "usb:PhoneB", "192.0.2.11:5555");
    services.Devices.Save(secondEntry);
    Require(services.Devices.MatchFingerprint(secondEntry.Id, "phone-b-fingerprint"), "无法登记测试设备指纹。");

    var viewModel = new MainWindowViewModel(services);
    try
    {
        var first = viewModel.Tiles[0];
        var second = viewModel.Tiles[1];
        foreach (var tile in new[] { first, second })
        {
            tile.SetStatus(new MirroringStatus(MirroringState.Connected));
            tile.SetFrame(new DeviceFrame(1, 1, 4, [0, 0, 0, 255], false));
        }
        var firstPreview = first.Preview;
        var secondPreview = second.Preview;
        await viewModel.SelectTileAsync(second, false);
        await viewModel.SelectTileAsync(first, true);

        viewModel.SaveDeviceMetadata(second, "设备二已修改", "分组二", "测试备注");
        Require(viewModel.ActiveTile == first && viewModel.SelectedTiles.Count == 2 &&
            viewModel.Tiles[1] == second && second.Preview == secondPreview && second.IsOnline &&
            first.Preview == firstPreview && first.IsOnline, "编辑其他卡片影响了选中设备或投屏。");
        var expected = secondEntry with { Name = "设备二已修改", Group = "分组二", Note = "测试备注" };
        Require(second.Device == expected && services.Devices.List().Single(device => device.Id == secondEntry.Id) == expected,
            "设备资料没有保存，或编辑改变了设备标识、端点或启用状态。");
        Require(!services.Devices.MatchFingerprint(secondEntry.Id, "wrong-fingerprint", remember: false),
            "编辑设备资料时丢失了已登记的设备指纹。");

        using (var busy = services.Operations.TryAcquire(secondEntry.Id) ?? throw new Exception("无法模拟正在执行的操作。"))
        {
            await viewModel.SetDeviceEnabledAsync(second, false);
            Require(second.IsEnabled && second.Preview == secondPreview,
                "停用中断了目标设备正在执行的操作。");
        }
        await services.Operations.RunAsync(secondEntry.Id,
            _ => Task.FromResult(new OperationOutcome(OperationStatus.Unknown, "待核实测试")), CancellationToken.None);
        await viewModel.SetDeviceEnabledAsync(second, false);
        Require(!second.IsEnabled && second.StateLabel == "已停用" && second.Preview == null && viewModel.Tiles[1] == second,
            "停用设备没有保留原卡片、清除预览或显示停用状态。");
        Require(viewModel.ActiveTile == first && viewModel.SelectedTiles.SequenceEqual([first]) &&
            first.IsOnline && first.Preview == firstPreview, "停用一台设备影响了其他设备的投屏或选择。");
        Require(services.Operations.HasPending(secondEntry.Id), "停用设备清除了待核实操作。");

        viewModel.SaveDeviceMetadata(second, "停用后的设备二", "分组二", "停用备注");
        Require(services.Devices.List().Single(device => device.Id == secondEntry.Id) ==
            (expected with { Name = "停用后的设备二", Note = "停用备注", IsEnabled = false }),
            "编辑停用设备没有保留其登记状态。");
        var reopened = new MainWindowViewModel(services);
        try
        {
            await reopened.InitializeAsync();
            Require(reopened.Tiles[1] is { IsEnabled: false, StateLabel: "已停用" } restored &&
                !restored.ConnectionMessage.Contains("未找到 ADB", StringComparison.Ordinal),
                "重新启动时没有从数据库保留停用设备或仍尝试连接。");
        }
        finally
        {
            reopened.Close();
        }

        await viewModel.SetDeviceEnabledAsync(second, true);
        Require(second.IsEnabled && second.ConnectionMessage.Contains("未找到 ADB", StringComparison.Ordinal) &&
            services.Devices.List().Single(device => device.Id == secondEntry.Id).IsEnabled,
            "重新启用没有保存状态或发起目标设备的连接。");
        Require(viewModel.ActiveTile == first && viewModel.Tiles[1] == second && first.IsOnline &&
            first.Preview == firstPreview && services.Operations.HasPending(secondEntry.Id),
            "重新启用影响了其他设备的投屏、选择或目标的待核实记录。");
    }
    finally
    {
        viewModel.Close();
    }
}

static async Task CheckReorderingDeviceCardsAsync(string directory)
{
    var dataDirectory = Path.Combine(directory, "device-wall-order");
    var adbPath = Path.Combine(directory, "missing-adb.exe");
    await using var services = new ApplicationServices(dataDirectory, adbPath);
    services.Devices.Save(new DeviceEntry("a", "设备一", "拖动组", "usb:OrderA", null));
    services.Devices.Save(new DeviceEntry("b", "设备二", "", null, "192.0.2.20:5555"));
    services.Devices.Save(new DeviceEntry("c", "设备三", "拖动组", "usb:OrderC", null));
    services.Devices.Save(new DeviceEntry("d", "设备四", "拖动组", "usb:OrderD", null) { IsEnabled = false });
    var viewModel = new MainWindowViewModel(services);
    try
    {
        var first = viewModel.Tiles[0];
        var hidden = viewModel.Tiles[1];
        var third = viewModel.Tiles[2];
        var disabled = viewModel.Tiles[3];
        var empty = viewModel.Tiles[4];
        Require(DeviceOrder(viewModel).SequenceEqual(["a", "b", "c", "d"]) && !disabled.IsEnabled,
            "未保存排序时应保留设备登记顺序。");

        first.SetStatus(new MirroringStatus(MirroringState.Connected));
        third.SetStatus(new MirroringStatus(MirroringState.Connected));
        first.SetFrame(new DeviceFrame(1, 1, 4, [0, 0, 0, 255], false) { StreamEpoch = 11 });
        third.SetFrame(new DeviceFrame(1, 1, 4, [0, 0, 0, 255], false) { StreamEpoch = 22 });
        var firstPreview = first.Preview;
        var thirdPreview = third.Preview;
        var cardChanges = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        viewModel.Tiles.CollectionChanged += (_, args) => cardChanges.Add(args.Action);
        await viewModel.SelectTileAsync(first, false);
        await viewModel.SelectTileAsync(third, true);

        Require(viewModel.MoveTile(disabled, first, insertAfter: false) && DeviceOrder(viewModel).SequenceEqual(["d", "a", "b", "c"]),
            "停用设备卡片无法插入到目标之前。");
        Require(viewModel.MoveTile(disabled, first, insertAfter: true) && DeviceOrder(viewModel).SequenceEqual(["a", "d", "b", "c"]),
            "卡片无法插入到目标之后。");
        Require(viewModel.MoveTile(disabled, empty, insertAfter: false) && DeviceOrder(viewModel).SequenceEqual(["a", "b", "c", "d"]),
            "拖到空槽位应把卡片移到可见设备末尾。");
        Require(!viewModel.MoveTile(disabled, empty, insertAfter: false) && !viewModel.MoveTile(empty, first, insertAfter: true),
            "无变化的拖动或空卡片作为来源应被忽略。");
        Require(cardChanges.Count == 3 && cardChanges.All(action => action == System.Collections.Specialized.NotifyCollectionChangedAction.Move),
            "排序应只移动现有卡片，避免重建预览控件。");

        viewModel.SetFilter("wired");
        Require(!viewModel.MoveTile(disabled, hidden, insertAfter: false), "排序接受了当前筛选下隐藏的目标。");
        Require(viewModel.MoveTile(disabled, first, insertAfter: false) && DeviceOrder(viewModel).SequenceEqual(["d", "a", "c"]),
            "连接方式筛选后的可见卡片排序不正确。");
        viewModel.SetFilter("all");
        Require(DeviceOrder(viewModel).SequenceEqual(["d", "b", "a", "c"]), "筛选排序改变了隐藏设备的全局位置。");
        viewModel.SearchText = "拖动组";
        Require(viewModel.MoveTile(first, third, insertAfter: true) && DeviceOrder(viewModel).SequenceEqual(["d", "c", "a"]),
            "搜索结果中的可见卡片排序不正确。");
        viewModel.SearchText = "";
        Require(DeviceOrder(viewModel).SequenceEqual(["d", "b", "c", "a"]), "搜索排序改变了隐藏设备的全局位置。");
        Require(viewModel.ActiveTile == third && viewModel.SelectedTiles.ToHashSet().SetEquals([first, third]) &&
            first.IsOnline && third.IsOnline && first.Preview == firstPreview && third.Preview == thirdPreview &&
            first.StreamEpoch == 11 && third.StreamEpoch == 22, "拖动排序改变了设备选择或投屏会话。");
    }
    finally
    {
        viewModel.Close();
    }

    await using var reopened = new ApplicationServices(dataDirectory, adbPath);
    var restored = new MainWindowViewModel(reopened);
    try
    {
        Require(DeviceOrder(restored).SequenceEqual(["d", "b", "c", "a"]), "重启后未恢复设备墙排序。");
    }
    finally
    {
        restored.Close();
    }

    reopened.Devices.Remove("b");
    reopened.Devices.Save(new DeviceEntry("e", "设备五", "", "usb:OrderE", null));
    restored = new MainWindowViewModel(reopened);
    try
    {
        Require(DeviceOrder(restored).SequenceEqual(["d", "c", "a", "e"]), "移除和新增设备后没有保留既有排序。");
    }
    finally
    {
        restored.Close();
    }

    static IEnumerable<string> DeviceOrder(MainWindowViewModel model) =>
        model.Tiles.Select(tile => tile.Device?.Id).OfType<string>();
}

static void CheckScrcpyProtocol()
{
    Span<byte> header = stackalloc byte[12];
    BinaryPrimitives.WriteUInt32BigEndian(header, 0x80000000u);
    BinaryPrimitives.WriteInt32BigEndian(header[4..], 320);
    BinaryPrimitives.WriteInt32BigEndian(header[8..], 640);
    var session = ScrcpyProtocol.ParseHeader(header);
    Require(session.IsSession && session.Width == 320 && session.Height == 640, "视频会话包解析错误。");
    BinaryPrimitives.WriteUInt64BigEndian(header, (1UL << 61) | 123UL);
    BinaryPrimitives.WriteInt32BigEndian(header[8..], 20);
    var packet = ScrcpyProtocol.ParseHeader(header);
    Require(packet.Length == 20 && packet.PtsUs == 123 && packet.Flags == 2, "视频帧包解析错误。");
    Expect<InvalidDataException>(() => ScrcpyProtocol.ParseHeader(new byte[12]));

    var touch = ScrcpyProtocol.Touch(MouseAction.Up, 15, 40, 320, 640);
    Require(touch.Length == 32 && touch[0] == 2 && touch[1] == 1 &&
        BinaryPrimitives.ReadInt64BigEndian(touch.AsSpan(2)) == -2 &&
        BinaryPrimitives.ReadInt32BigEndian(touch.AsSpan(10)) == 15 &&
        BinaryPrimitives.ReadInt16BigEndian(touch.AsSpan(22)) == 0, "触控包编码错误。");
    Require(ScrcpyProtocol.DisplayPower(false).AsSpan().SequenceEqual(new byte[] { 10, 0 }) &&
        ScrcpyProtocol.DisplayPower(true).AsSpan().SequenceEqual(new byte[] { 10, 1 }), "实体屏幕电源包编码错误。");
    Require(ScrcpyProtocol.NotificationPanel(true).AsSpan().SequenceEqual(new byte[] { 5 }) &&
        ScrcpyProtocol.NotificationPanel(false).AsSpan().SequenceEqual(new byte[] { 7 }), "通知栏控制包编码错误。");
    var text = ScrcpyProtocol.Paste("测试");
    Require(text[0] == 9 && text[9] == 1 && BinaryPrimitives.ReadInt32BigEndian(text.AsSpan(10)) == 6 &&
        Encoding.UTF8.GetString(text.AsSpan(14)) == "测试", "中文粘贴编码错误。");
}

static async Task CheckElementPointProtocolAsync(ElementClient elements)
{
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    var legacy = JsonSerializer.Deserialize<ElementTree>("""
        {"packageName":"com.example","windowId":7,"truncated":false,"nodes":[]}
        """, json);
    var full = JsonSerializer.Deserialize<ElementTree>("""
        {"packageName":"com.example","windowId":7,"truncated":true,"nodes":[],"supportsPointQuery":true}
        """, json);
    var hit = JsonSerializer.Deserialize<ElementTree>("""
        {"packageName":"com.example","windowId":7,"truncated":true,"nodes":[],"supportsPointQuery":true,
         "hitNodeIndices":[700,101],"hitSearchComplete":false}
        """, json);
    var empty = JsonSerializer.Deserialize<ElementTree>("""
        {"packageName":"com.example","windowId":7,"truncated":false,"nodes":[],"supportsPointQuery":true,
         "hitNodeIndices":[],"hitSearchComplete":true}
        """, json);
    Require(legacy is { SupportsPointQuery: null, HitNodeIndices: null, HitSearchComplete: null } &&
        full is { SupportsPointQuery: true, HitNodeIndices: null, HitSearchComplete: null }, "旧版和全量元素树应保留缺失的点位字段。");
    Require(hit is { HitSearchComplete: false, Truncated: true, HitNodeIndices: { } indices } &&
        indices.SequenceEqual(new[] { 700, 101 }), "点位结果应保留服务端推荐顺序和扫描未完成状态。");
    Require(empty is { HitSearchComplete: true, HitNodeIndices.Count: 0 }, "点位无匹配应与旧版缺少命中列表区分。");

    var link = new DeviceLink("usb:offline-test", ConnectionKind.Wired);
    foreach (var (x, y, parameter) in new[] { (double.NaN, 0.5, "x"), (1.0, 0.5, "x"), (0.5, -0.01, "y") })
    {
        try
        {
            await elements.GetElementsAtPointAsync(link, x, y, CancellationToken.None);
        }
        catch (ArgumentOutOfRangeException error) when (error.ParamName == parameter)
        {
            continue;
        }
        throw new InvalidOperationException($"无效归一化坐标应在查询设备前拒绝（{parameter}）。");
    }
}

static async Task CheckElementCaptureProtocolAsync(string directory, string portVariable)
{
    const string packageName = "com.example.inspector";
    const int windowId = 12;
    const int displayId = 2;
    const int pageSize = 128;
    const string snapshotId = "1234567890abcdef1234567890abcdef";
    const string otherSnapshot = "abcdef1234567890abcdef1234567890";
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "element-capture"), fakeAdb);
        var link = new DeviceLink("usb:WorkflowClickTestDevice", ConnectionKind.Wired);
        var bounds = new ElementBounds(0, 0, 1080, 2400);
        var nodes = Enumerable.Range(0, 520).Select(index => new ElementNode(index is 1 or 2 ? "item" : $"item-{index}",
            "", "", "android.view.View", bounds, false, false, false, false, true, Index: index, ParentIndex: index == 0 ? -1 : 0)
        {
            Path = index == 0 ? [] : [index - 1], ChildSlot = index - 1, ChildCount = index == 0 ? 519 : 0,
            VisibleToUser = true, Sensitive = index == 519
        }).ToArray();

        var list = services.Elements.ListWindowsAsync(link, deadline.Token);
        await OnConnectionAsync((stream, reader) => ReplyAsync(stream, reader, "listWindows", new
        {
            windows = new[] { new { windowId, displayId, type = 1, layer = 5, title = "应用窗口", active = true, focused = true, bounds, packageName } }
        }, requirePing: true));
        var window = (await list.WaitAsync(deadline.Token)).Single();
        Require(window.WindowId == windowId && window.DisplayId == displayId && window.PackageName == packageName,
            "窗口列表须保留显示器、窗口和应用标识。");

        var selector = new ElementSelector(ResourceId: "item");
        var verified = services.Elements.VerifyLocatorAsync(link, selector, deadline.Token, windowId, displayId);
        await OnConnectionAsync((stream, reader) => ReplyAsync(stream, reader, "verifyLocator",
            new ElementTree(packageName, windowId, false, [nodes[1], nodes[2]]) { DisplayId = displayId, MatchedCount = 2 },
            CheckLocatorRequest, requirePing: true));
        Require((await verified.WaitAsync(deadline.Token)).MatchedCount == 2, "同一窗口中两个相符控件不能当作唯一匹配。");

        foreach (var (matchedCount, expectedBounds, status) in new[]
        {
            (2, bounds, OperationStatus.Failed),
            (1, bounds with { Left = 1 }, OperationStatus.Failed),
            (1, bounds, OperationStatus.Succeeded)
        })
        {
            var action = services.Elements.TestElementActionAsync(link, selector, "click", null, deadline.Token,
                windowId, displayId, expectedBounds);
            await OnConnectionAsync(async (stream, reader) =>
            {
                await ReplyAsync(stream, reader, "verifyLocator", new ElementTree(packageName, windowId, false,
                    nodes[1..(1 + matchedCount)].Select(node => node with { Clickable = true }).ToList())
                    { DisplayId = displayId, MatchedCount = matchedCount }, CheckLocatorRequest, requirePing: true);
                if (status == OperationStatus.Succeeded)
                {
                    await ReplyAsync(stream, reader, "performElementAction", new { performed = true }, body =>
                    {
                        CheckLocatorRequest(body);
                        Require(body.GetProperty("packageName").GetString() == packageName && body.GetProperty("action").GetString() == "click" &&
                            body.GetProperty("selector").GetProperty("bounds").ValueKind == JsonValueKind.Null &&
                            body.GetProperty("expectedTarget").GetProperty("bounds").Deserialize<ElementBounds>(json) == expectedBounds,
                            "测试动作应在同一窗口核对原定位条件和已经验证的目标边界。");
                    });
                }
                Require(await reader.ReadLineAsync(deadline.Token) == null, "动作核验完成后不应存在其他写请求。");
            });
            Require((await action.WaitAsync(deadline.Token)).Status == status && !listener.Pending(),
                "测试动作仅在核验到原位置的唯一元素之后才能下发。");
        }

        int pageCallbacks = 0;
        var capture = services.Elements.CaptureTreeAsync(link, deadline.Token, windowId, displayId, includeLayoutNodes: true,
            onPage: _ => Interlocked.Increment(ref pageCallbacks));
        await OnConnectionAsync(async (stream, reader) =>
        {
            await ReplyAsync(stream, reader, "beginCapture", Page(0), body =>
            {
                CheckScope(body);
                Require(body.GetProperty("includeLayoutNodes").GetBoolean(), "采集应传递布局节点选项。");
            }, requirePing: true);
            for (int cursor = pageSize; cursor < nodes.Length; cursor += pageSize)
            {
                await ReplyAsync(stream, reader, "readCapture", Page(cursor), body => CheckCursor(body, cursor));
            }
            await ReadCaptureCleanupAsync(stream, reader);
        });
        var complete = await capture.WaitAsync(deadline.Token);
        Require(!complete.Truncated && complete.NextCursor == null && complete.Nodes.Count == 520 &&
            complete.Nodes[^1] is { ParentIndex: 0, Sensitive: true, Path: { } path } && path.SequenceEqual([518]) &&
            pageCallbacks == 5 && !listener.Pending(),
            "采集应在同一连接按游标读取所有页，超过 512 个节点时仍保留父子索引和完整状态。");

        var wrongSnapshot = services.Elements.CaptureTreeAsync(link, deadline.Token);
        await OnConnectionAsync(async (stream, reader) =>
        {
            await ReplyAsync(stream, reader, "beginCapture", Page(0), requirePing: true);
            await ReplyAsync(stream, reader, "readCapture", Page(pageSize) with { SnapshotId = otherSnapshot }, body => CheckCursor(body, pageSize));
            await ReadCaptureCleanupAsync(stream, reader);
        });
        await ExpectFailureAsync<InvalidDataException>(wrongSnapshot, "不得把两份快照的节点合在一起。");

        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            var cancelled = services.Elements.CaptureTreeAsync(link, stop.Token, onPage: _ => stop.Cancel());
            await OnConnectionAsync(async (stream, reader) =>
            {
                await ReplyAsync(stream, reader, "beginCapture", Page(0), requirePing: true);
                await ReplyAsync(stream, reader, "cancelCapture", new { cancelled = true }, CheckSnapshot);
                Require(await reader.ReadLineAsync(deadline.Token) == null, "取消快照后应释放连接。");
            });
            await ExpectFailureAsync<OperationCanceledException>(cancelled, "用户取消后不得返回一份看似完整的元素树。");
        }

        var disconnected = services.Elements.CaptureTreeAsync(link, deadline.Token);
        await OnConnectionAsync(async (stream, reader) =>
        {
            await ReplyAsync(stream, reader, "beginCapture", Page(0), requirePing: true);
            await ReplyAsync(stream, reader, "readCapture", null, body => CheckCursor(body, pageSize));
        });
        await ExpectFailureAsync<InvalidOperationException>(disconnected, "断开快照连接时应终止采集。");
        Require(!listener.Pending(), "连接中断后不得重连或重放旧快照游标。");

        var unsupported = services.Elements.CaptureTreeAsync(link, deadline.Token);
        await OnConnectionAsync(async (stream, reader) =>
        {
            using var ping = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
            await ReplyElementPingAsync(stream, ping.RootElement, 1, deadline.Token);
            Require(await reader.ReadLineAsync(deadline.Token) == null, "旧协议握手后不应发送采集请求。");
        });
        await ExpectFailureAsync<NotSupportedException>(unsupported, "旧手机端协议应明确要求更新。");

        var branch = services.Elements.CaptureTreeAsync(link, deadline.Token, windowId, displayId, rootPath: [7]);
        await OnConnectionAsync((stream, reader) => ReplyAsync(stream, reader, "beginCapture", Page(0) with
        {
            NextCursor = null, UnreadableChildren = 1, ScopeRootPath = [7], Nodes = [nodes[0] with { Path = [7], ChildSlot = 7, ChildCount = 1 }]
        }, body =>
        {
            CheckScope(body);
            Require(body.GetProperty("rootPath").EnumerateArray().Select(item => item.GetInt32()).SequenceEqual([7]), "分支采集应传递原节点路径。");
        }, requirePing: true));
        var partial = await branch.WaitAsync(deadline.Token);
        Require(partial.Truncated && partial.NextCursor == null && partial.UnreadableChildren == 1 && partial.ScopeRootPath!.SequenceEqual([7]),
            "重新采集应能恢复，且没有后续页时仍应显式保留真实的不可读子节点。");

        ElementTree Page(int start)
        {
            int end = Math.Min(start + pageSize, nodes.Length);
            return new(packageName, windowId, end < nodes.Length, nodes[start..end].ToList())
            {
                DisplayId = displayId, ScreenWidth = 1080, ScreenHeight = 2400, Rotation = 0, CapturedAtUnixMs = 1234,
                SnapshotId = snapshotId, Revision = 1, NextCursor = end < nodes.Length ? end : null, ScopeRootPath = [],
                UnreadableChildren = 0, DepthLimitedBranches = 0, CaptureLimitReached = false
            };
        }

        static void CheckScope(JsonElement body) => Require(body.GetProperty("windowId").GetInt32() == windowId &&
            body.GetProperty("displayId").GetInt32() == displayId, "采集应限定所选显示器和窗口。");

        static void CheckLocatorRequest(JsonElement body)
        {
            CheckScope(body);
            Require(body.GetProperty("selector").GetProperty("resourceId").GetString() == "item", "定位验证应发送原定位条件。");
        }

        static void CheckSnapshot(JsonElement body) => Require(body.GetProperty("snapshotId").GetString() == snapshotId,
            "读页和取消应携带本次采集的快照编号。");

        static void CheckCursor(JsonElement body, int cursor)
        {
            CheckSnapshot(body);
            Require(body.GetProperty("cursor").GetInt32() == cursor, "读页应使用上一页的游标。");
        }

        async Task ReadCaptureCleanupAsync(NetworkStream stream, StreamReader reader)
        {
            if (await reader.ReadLineAsync(deadline.Token) is not { } line)
                return;
            using var cancel = JsonDocument.Parse(line);
            Require(cancel.RootElement.GetProperty("operation").GetString() == "cancelCapture", "采集结束或快照不一致后不得继续读取。");
            CheckSnapshot(cancel.RootElement);
            await WriteResultAsync(stream, cancel.RootElement, new { cancelled = true });
            Require(await reader.ReadLineAsync(deadline.Token) == null, "清理采集后应释放连接。");
        }

        async Task OnConnectionAsync(Func<NetworkStream, StreamReader, Task> serve)
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            await serve(stream, reader);
        }

        async Task ReplyAsync(NetworkStream stream, StreamReader reader, string operation, object? result,
            Action<JsonElement>? check = null, bool requirePing = false)
        {
            using var request = requirePing
                ? await ReadElementRequestAsync(stream, reader, deadline.Token, requirePing: true)
                : JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
            var body = request.RootElement;
            Require(body.GetProperty("operation").GetString() == operation, $"元素服务预期收到 {operation}。");
            check?.Invoke(body);
            if (result != null)
                await WriteResultAsync(stream, body, result);
        }

        async Task WriteResultAsync(NetworkStream stream, JsonElement request, object result)
        {
            string response = JsonSerializer.Serialize(new { requestId = request.GetProperty("requestId").GetString(), ok = true, result }, json);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
        }

        async Task ExpectFailureAsync<TException>(Task task, string message) where TException : Exception
        {
            try { await task.WaitAsync(deadline.Token); }
            catch (TException) when (!deadline.IsCancellationRequested) { return; }
            throw new InvalidOperationException(message);
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }
}

static async Task CheckWorkflowLaunchAsync(string directory, string logVariable)
{
    const string serial = "WorkflowLaunchTestDevice";
    const string user = "10";
    const string main = "android.intent.action.MAIN";
    const string launcher = "android.intent.category.LAUNCHER";
    string log = Path.Combine(directory, "workflow-launch.log");
    string? previousLog = Environment.GetEnvironmentVariable(logVariable);
    Environment.SetEnvironmentVariable(logVariable, log);
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "workflow-launch"), fakeAdb);
        var device = new DeviceEntry("launch", "测试设备", "", $"usb:{serial}", null);
        var link = new DeviceLink(device.WiredEndpoint!, ConnectionKind.Wired);
        var oldStep = JsonSerializer.Deserialize<WorkflowStep>("""
            {"action":"openApp","value":"com.example.inventory"}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await CheckAsync(oldStep!, OperationStatus.Succeeded,
            ["am", "start", "--user", user, "-a", main, "-c", launcher, "-n", "com.example.inventory/.LauncherAlias"]);
        await CheckAsync(new("openApp", "com.example.nested"), OperationStatus.Succeeded,
            ["am", "start", "--user", user, "-a", main, "-c", launcher, "-n", "'com.example.nested/com.example.nested.Launcher$Alias'"]);
        await CheckAsync(new("openApp", "com.example.noentry"), OperationStatus.Failed,
            ["pm", "path", "--user", user, "com.example.noentry"], "启动入口");
        await CheckAsync(new("openApp", "com.example.missing"), OperationStatus.Failed,
            ["pm", "path", "--user", user, "com.example.missing"], "未安装");
        await CheckAsync(new("openApp", "com.example.chooser"), OperationStatus.Failed, null);
        await CheckAsync(new("openApp", "com.example.malformed"), OperationStatus.Failed, null);

        async Task CheckAsync(WorkflowStep step, OperationStatus status, string[]? last, string? feedback = null)
        {
            File.WriteAllText(log, "");
            var workflow = new WorkflowDefinition("launch", "打开应用", [step]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await services.Workflows.RunAsync(device, link, workflow, deadline.Token);
            List<string[]> expected =
            [
                ["am", "get-current-user"],
                ["cmd", "package", "resolve-activity", "--brief", "--user", user, "-a", main, "-c", launcher, "-p", step.Value]
            ];
            if (last != null)
                expected.Add(last);
            var calls = File.ReadAllLines(log).Select(line => JsonSerializer.Deserialize<string[]>(line)!).ToArray();
            Require(result.Status == status && (feedback == null || result.Output.Contains(feedback, StringComparison.Ordinal)) &&
                calls.Length == expected.Count && calls.Zip(expected,
                    (actual, command) => actual.SequenceEqual(["-s", serial, "shell", .. command])).All(matches => matches),
                $"打开 {step.Value} 时应使用当前用户和同包启动入口，解析失败不得继续启动。{result.Output}");
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(logVariable, previousLog);
    }
}

static async Task CheckWorkflowClickResolutionAsync(string directory, string portVariable)
{
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    var oldStep = JsonSerializer.Deserialize<WorkflowStep>("""
        {"action":"clickElement","resourceId":"button"}
        """, json)!;
    Require(oldStep is { ClickAnchorText: "", AllowClickableAncestor: false, Scope: null, Relations: null, WaitForTargetReady: false },
        "旧点击步骤应按原条件加载，就绪等待默认关闭。");

    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "workflow-click"), fakeAdb);
        var device = new DeviceEntry("click", "测试设备", "", "usb:WorkflowClickTestDevice", null);
        var link = new DeviceLink(device.WiredEndpoint!, ConnectionKind.Wired);
        var step = oldStep with { TimeoutSeconds = 12, ClickAnchorText = "商品甲", AllowClickableAncestor = true };
        var workflow = new WorkflowDefinition("click", "验证点击", [step]);
        services.Database.SaveWorkflow(workflow);
        Require(services.Database.LoadWorkflows().Single().Steps.Single() == step, "行标题和父节点选项应随步骤保存。");

        await CheckAsync(1, OperationStatus.Succeeded, "手机已确认");
        await CheckAsync(2, OperationStatus.Failed, "多个可点击");
        await CheckAsync(0, OperationStatus.Failed, "没有可点击");
        await CheckAsync(1, OperationStatus.Failed, "未读取完整", truncated: true);
        await CheckAsync(0, OperationStatus.Failed, "多个匹配", anchorMatches: 2);
        await CheckAsync(1, OperationStatus.Failed, "目标已变化", changed: true);
        await CheckAsync(0, OperationStatus.Failed, "更新手机端元素服务", oldAgent: true);

        async Task CheckAsync(int count, OperationStatus status, string feedback, bool truncated = false, int anchorMatches = 1,
            bool changed = false, bool oldAgent = false)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var outcome = services.Workflows.RunAsync(device, link, workflow, deadline.Token);
            try
            {
                var bounds = new ElementBounds(10, 20, 80, 70);
                var node = new ElementNode("button", "详情", "", "android.widget.Button", bounds,
                    true, false, false, false, true);
                await ReplyAsync("resolveClick", new
                {
                    packageName = "com.example.test", windowId = 17, truncated, supportsClickResolution = true,
                    matchedCount = 6, clickableCount = count, anchorMatchCount = anchorMatches, usedClickableAncestor = count > 0,
                    nodes = Enumerable.Repeat(node, count).ToArray()
                }, oldAgent ? "[INVALID_OPERATION] 不支持该操作" : null);
                if (count == 1 && !truncated)
                    await ReplyAsync("performElementAction", new { performed = true }, changed ? "[STALE_ELEMENT] 目标已变化" : null);
                var result = await outcome;
                Require(result.Status == status && result.Output.Contains(feedback, StringComparison.Ordinal) && !listener.Pending(),
                    "点击目标的验证与执行状态不一致。" + result.Output);

                async Task ReplyAsync(string operation, object result, string? error)
                {
                    using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                    using var request = await ReadElementRequestAsync(stream, reader, deadline.Token);
                    var body = request.RootElement;
                    Require(body.GetProperty("operation").GetString() == operation &&
                        body.GetProperty("selector").GetProperty("resourceId").GetString() == "button" &&
                        body.GetProperty("anchorText").GetString() == "商品甲" &&
                        body.GetProperty("allowClickableAncestor").GetBoolean(), "验证与运行必须使用相同的定位条件。");
                    if (operation == "performElementAction")
                        Require(body.GetProperty("useClickResolution").GetBoolean() &&
                            body.GetProperty("action").GetString() == "click" && body.GetProperty("windowId").GetInt32() == 17 &&
                            body.GetProperty("expectedTarget").GetProperty("bounds").Deserialize<ElementBounds>(json) == bounds,
                            "执行时应核对窗口和本次定位到的目标。");
                    var response = JsonSerializer.Serialize(new { requestId = body.GetProperty("requestId").GetString(),
                        ok = error == null, result, error }, json);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
                }
            }
            finally
            {
                await deadline.CancelAsync();
                await outcome;
            }
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }
}

static async Task CheckWorkflowPopupRuntimeAsync(string directory, string portVariable)
{
    const string app = "com.example.test";
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    await RunCaseAsync("popup-manual", known: false);
    await RunCaseAsync("popup-recognition-rebuilt-window", known: true, recognitionOnly: true);
    await RunCaseAsync("popup-wait-readonly-anchors", known: true, recognitionOnly: true, waitWithChecks: true);
    await RunCaseAsync("popup-foreground-after-navigation", known: false, navigation: true);
    await RunCaseAsync("popup-automatic", known: true);
    await RunCaseAsync("popup-at-app-start", known: true, hiddenOriginalPage: true);
    await RunCaseAsync("popup-disabled", known: true, disabled: true);
    await RunCaseAsync("popup-explicit-modal-action", known: true, disabled: true, popupTarget: true);
    await RunCaseAsync("popup-unknown-disabled", known: false, disabled: true);
    await RunCaseAsync("popup-unknown-action", known: false, uncertainAction: "disconnect");
    await RunCaseAsync("popup-incomplete-confirmation", known: false, uncertainAction: "missingResult");
    await RunCaseAsync("popup-unconfirmed-service-error", known: false, uncertainAction: "internalError");
    await RunCaseAsync("popup-unknown-dismiss", known: true, loseDismissResponse: true);

    await using var batching = new ApplicationServices(Path.Combine(directory, "popup-batch-slot"));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var first = new DeviceEntry("popup-first", "暂停设备", "", "usb:PopupFirst", null);
    var second = new DeviceEntry("popup-second", "继续设备", "", "usb:PopupSecond", null);
    var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var batch = await batching.Batches.RunManagedAsync([first, second], async (device, slot, token) =>
    {
        if (device.Id == first.Id)
        {
            slot.Suspend();
            await secondCompleted.Task.WaitAsync(token);
            await slot.ResumeAsync(token);
        }
        else
            secondCompleted.TrySetResult();
        return new OperationOutcome(OperationStatus.Succeeded, "完成");
    }, 1, deadline.Token);
    Require(batch.All(result => result.Status == OperationStatus.Succeeded),
        "暂停一台设备应释放批次并发名额，即使并发数为 1，其他设备也要继续。");

    async Task RunCaseAsync(string name, bool known, bool disabled = false, bool popupTarget = false, string? uncertainAction = null,
        bool loseDismissResponse = false, bool hiddenOriginalPage = false, bool recognitionOnly = false, bool navigation = false,
        bool waitWithChecks = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string? oldPort = Environment.GetEnvironmentVariable(portVariable);
        Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        int popup = uncertainAction == null && !navigation ? 1 : 0;
        int wrongPage = 0, missingTarget = 0, verifyClicks = 0, dismissCount = 0, actionCount = 0;
        int windowId = 7, transitionReads = 0, totalTransitionReads = 0;
        var reported = new List<WorkflowRunStage>();
        var rule = recognitionOnly
            ? new WorkflowPopupRule("update", "资金费率", new(Text: "资金费率"), null, PopupAnchor: new(Text: "资金费率历史"))
            : new WorkflowPopupRule("update", "版本更新", new(Text: "版本更新"), new(Text: "稍后"));
        var ruleSet = new WorkflowPopupRuleSet("set", "应用规则", app, [rule]);
        var hooks = new WorkflowPopupHooks(new Dictionary<string, WorkflowPopupRuleSet> { [ruleSet.Id] = ruleSet }, value =>
        {
            reported.Add(value.Stage);
        }, (value, _) =>
        {
            Require(Volatile.Read(ref actionCount) == 0, "复核或人工处理时不得预先发送动作。");
            reported.Add(value.Stage);
            if (value.Stage == WorkflowRunStage.ReadyToResume)
                return Task.FromResult(WorkflowPopupDecision.Continue);
            if (++verifyClicks == 1)
            {
                Volatile.Write(ref popup, 0);
                Volatile.Write(ref wrongPage, 1);
                if (recognitionOnly)
                    Volatile.Write(ref windowId, 8);
            }
            else
            {
                Volatile.Write(ref wrongPage, 0);
                Volatile.Write(ref missingTarget, verifyClicks == 2 ? 1 : 0);
            }
            return Task.FromResult(WorkflowPopupDecision.Verify);
        });
        var target = new ElementNode("item", "目标", "", "android.widget.Button", new(10, 20, 90, 75),
            true, false, false, false, true) { VisibleToUser = true, Path = [0, 1] };
        try
        {
            var server = ServeAsync();
            await using var services = new ApplicationServices(Path.Combine(directory, name),
                Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe"));
            var device = new DeviceEntry("popup", "测试设备", "", "usb:WorkflowClickTestDevice", null);
            var click = new WorkflowStep("clickElement", ResourceId: "item", TimeoutSeconds: 9, DisablePopupAutoDismiss: disabled);
            List<WorkflowStep> steps = navigation
                ? [new("openApp", Value: app), click with { Name = "打开列表" }, click with { Name = "选择条目" }]
                : waitWithChecks
                    ? [new("wait", Value: "0", TimeoutSeconds: 9), new("assertElement", ResourceId: "symbol"),
                        new("assertElement", ResourceId: "item")]
                    : [click];
            var flow = new WorkflowDefinition("popup", "暂停与恢复", steps)
            {
                PopupBindings = [new(app, ruleSet.Id)]
            };
            var outcome = await services.Workflows.RunWithPopupsAsync(device, new(device.WiredEndpoint!, ConnectionKind.Wired), flow, hooks, token);
            timeout.Cancel();
            await server;
            Require(actionCount == (loseDismissResponse || waitWithChecks ? 0 : navigation ? 2 : 1),
                "关闭回执丢失后必须冻结，正常动作每步只下发一次。" + outcome.Output);
            if (uncertainAction != null || loseDismissResponse)
                Require(outcome.Status == OperationStatus.Unknown && reported.Contains(WorkflowRunStage.PendingVerification) &&
                    verifyClicks == 0 && dismissCount == (loseDismissResponse ? 1 : 0),
                    "关闭弹窗或工作流动作结果不明都必须进入待核实，不可重发。");
            else
                Require(outcome.Status == OperationStatus.Succeeded &&
                    (navigation ? totalTransitionReads == 8 && verifyClicks == 0 && dismissCount == 0 &&
                        !reported.Contains(WorkflowRunStage.PopupPaused) :
                        popupTarget ? dismissCount == 0 && verifyClicks == 0 : known && !disabled && !recognitionOnly ? dismissCount == 1 && verifyClicks == 0 :
                        dismissCount == 0 && verifyClicks == 3 && reported.Contains(WorkflowRunStage.ReadyToResume)),
                    "弹窗必须按规则关闭一次，或在人工处理后核对页面和目标再恢复。" + outcome.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(portVariable, oldPort);
        }

        async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                    while (await reader.ReadLineAsync(token) is { } line)
                    {
                        using var document = JsonDocument.Parse(line);
                        var request = document.RootElement;
                        string? operation = request.GetProperty("operation").GetString();
                        bool overlay = Volatile.Read(ref popup) != 0;
                        int currentWindow = Volatile.Read(ref windowId);
                        object result;
                        string? responseError = null;
                        switch (operation)
                        {
                            case "ping":
                                result = new { protocolVersion = 2, supportsWorkflowPopups = true, supportsTargetReadiness = true,
                                    supportsWorkflowPopupRecognition = true };
                                break;
                            case "listWindows":
                                result = new { windows = new[] { new { packageName = app, windowId = 7, displayId = 0, type = 1, active = true } } };
                                break;
                            case "observeWorkflowPopup":
                                bool wrong = Volatile.Read(ref wrongPage) != 0;
                                var page = new { packageName = app, windowId = currentWindow, displayId = 0,
                                    key = recognitionOnly ? $"window-{currentWindow}" : wrong ? "other" : "page", hasStructure = true,
                                    structureKey = wrong ? "wrong-structure" : "page-structure" };
                                if (recognitionOnly || navigation)
                                {
                                    int transient = navigation && transitionReads < 4 ? ++transitionReads : 0;
                                    if (transient != 0)
                                        totalTransitionReads++;
                                    result = new
                                    {
                                        activePackage = transient == 1 ? null : transient == 2 ? "com.example.launcher" : app,
                                        page = transient is 1 or 2 ? null : page,
                                        activeWindowId = transient == 3 ? currentWindow + 1 : overlay || transient == 4 ? 9 : currentWindow,
                                        activeDisplayId = 0,
                                        popup = overlay || transient == 4 ? new { key = "popup-key", packageName = app,
                                            title = overlay ? "资金费率" : "测试应用", windowId = 9, displayId = 0,
                                            ruleId = overlay ? rule.Id : null, manualOnly = overlay, scopePath = overlay ? new[] { 2 } : null } : null
                                    };
                                    break;
                                }
                                result = new WorkflowPopupObservation(app, overlay && hiddenOriginalPage ? null : new(app, 7, 0,
                                    wrong ? "other" : "page", HasStructure: true), overlay ? new("popup-key", app, "版本更新", 7, 0,
                                    known ? rule.Id : null, known ? [popupTarget ? 0 : 2] : null) : null);
                                break;
                            case "dismissWorkflowPopup":
                                Require(known && !recognitionOnly && !disabled && request.GetProperty("popupKey").GetString() == "popup-key" &&
                                    request.GetProperty("ruleId").GetString() == rule.Id, "关闭动作须核对当前弹窗和授权规则。");
                                Interlocked.Increment(ref dismissCount);
                                Volatile.Write(ref popup, 0);
                                if (loseDismissResponse)
                                    client.Close();
                                result = new { performed = true };
                                break;
                            case "resolveClick":
                                if (navigation || recognitionOnly)
                                    Require(request.TryGetProperty("windowId", out var expected) && expected.GetInt32() == currentWindow,
                                        "前景就绪或恢复后必须绑定当前窗口进行目标定位。");
                                bool targetVisible = Volatile.Read(ref missingTarget) == 0 && (!overlay || disabled);
                                result = new ElementTree(app, currentWindow, false, targetVisible ? [target] : [])
                                {
                                    DisplayId = 0, Rotation = 0, ScreenWidth = 100, ScreenHeight = 200,
                                    SupportsClickResolution = true, MatchedCount = targetVisible ? 1 : 0, ClickableCount = targetVisible ? 1 : 0,
                                    ReadyTargetKey = targetVisible ? "target" : null
                                };
                                break;
                            case "resolveElement":
                                Require(waitWithChecks && request.GetProperty("windowId").GetInt32() == currentWindow,
                                    "等待步骤复核须在重新确认的页面上只读验证关联目标。");
                                string id = request.GetProperty("selector").GetProperty("resourceId").GetString()
                                    ?? throw new InvalidOperationException("只读核验缺少目标资源 ID。");
                                bool readable = !overlay && (id == "symbol" || Volatile.Read(ref missingTarget) == 0);
                                result = new ElementTree(app, currentWindow, false, readable ? [target with { ResourceId = id }] : [])
                                {
                                    DisplayId = 0, SupportsElementResolution = true,
                                    MatchedCount = readable ? 1 : 0, EligibleCount = readable ? 1 : 0
                                };
                                break;
                            case "performElementAction":
                                Require((!overlay || popupTarget) && Volatile.Read(ref wrongPage) == 0,
                                    "原页面或弹窗未通过复核时不能执行。");
                                if (Interlocked.Increment(ref actionCount) == 1 && navigation)
                                {
                                    Volatile.Write(ref windowId, 8);
                                    transitionReads = 0;
                                }
                                if (uncertainAction == "disconnect")
                                    client.Close();
                                if (uncertainAction == "internalError")
                                    responseError = "[INTERNAL_ERROR] 处理元素请求失败";
                                result = uncertainAction == "missingResult" ? new { } : new { performed = true };
                                break;
                            default:
                                throw new InvalidOperationException($"未预期的弹窗测试请求 {operation}");
                        }
                        if (operation == "performElementAction" && uncertainAction == "disconnect" ||
                            operation == "dismissWorkflowPopup" && loseDismissResponse)
                            break;
                        string response = JsonSerializer.Serialize(new
                        {
                            requestId = request.GetProperty("requestId"), ok = responseError == null, result, error = responseError
                        }, json);
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}

static async Task CheckWorkflowRelatedResolutionAsync(string directory, string portVariable)
{
    const string packageName = "com.example.inventory";
    const int windowId = 17;
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "workflow-related"), fakeAdb);
        var device = new DeviceEntry("related", "测试设备", "", "usb:WorkflowClickTestDevice", null);
        var link = new DeviceLink(device.WiredEndpoint!, ConnectionKind.Wired);
        var scope = new ElementSelector(ResourceId: "inventory-list");
        WorkflowRelation[] relations =
        [
            new("sameContainer", new ElementSelector(Text: "商品甲"), 2, new ElementSelector(ResourceId: "item-row")),
            new("ancestor", new ElementSelector(ClassName: "android.widget.LinearLayout"), 4)
        ];
        var step = new WorkflowStep("clickElement", TimeoutSeconds: 12, ResourceId: "buy", ClassName: "android.widget.Button",
            Scope: scope, Relations: relations);
        services.Database.SaveWorkflow(new WorkflowDefinition("related", "点击商品行按钮", [step]));
        var workflow = services.Database.LoadWorkflows().Single();
        var saved = workflow.Steps.Single();
        Require(saved.Scope == scope && saved.Relations is { } savedRelations && savedRelations.SequenceEqual(relations),
            "关系条件的锚点、层级、容器和限定范围应完整保存到工作流。");

        var bounds = new ElementBounds(40, 100, 120, 160);
        var target = new ElementNode("buy", "购买", "", "android.widget.Button", bounds, true, false, false, false, true)
        {
            VisibleToUser = true
        };
        await CheckAsync(1, OperationStatus.Succeeded, "手机已确认");
        await CheckAsync(2, OperationStatus.Failed, "多个", eligibleCount: 1);
        await CheckAsync(1, OperationStatus.Failed, "未完成", truncated: true);
        await CheckAsync(0, OperationStatus.Failed, "更新手机端元素服务", unsupported: true);
        await CheckAsync(1, OperationStatus.Failed, "不支持所选动作", eligibleCount: 0);
        await CheckAsync(1, OperationStatus.Failed, "范围条件匹配了 2 个节点", scopeMatchCount: 2);
        await CheckAsync(1, OperationStatus.Failed, "目标已变化", stale: true);
        await CheckAsync(1, OperationStatus.Succeeded, "唯一目标", action: "assertElement");
        const string geometryError = "[SCREEN_GEOMETRY_UNAVAILABLE] 暂时没有活动窗口坐标";
        await CheckAsync(1, OperationStatus.Succeeded, "唯一目标", action: "waitElement", resolveError: geometryError);
        await CheckAsync(1, OperationStatus.Succeeded, "唯一目标", action: "waitElement", incompleteFirst: true);
        await CheckAsync(1, OperationStatus.Failed, geometryError, action: "assertElement", resolveError: geometryError);
        await CheckAsync(1, OperationStatus.Failed, geometryError, resolveError: geometryError);
        const string serviceError = "[SERVICE_UNAVAILABLE] 元素服务已停止";
        await CheckAsync(1, OperationStatus.Failed, serviceError, action: "waitElement", resolveError: serviceError);
        await CheckAsync(2, OperationStatus.Failed, "多个", action: "waitElement");
        await CheckPlainWaitAsync("waitElement", "[WINDOW_UNAVAILABLE] 暂无活动窗口", retries: true);
        await CheckPlainWaitAsync("waitElement", null, retries: true);
        await CheckPlainWaitAsync("assertElement", "[STALE_WINDOW] 活动窗口已变化", retries: false);
        await CheckKeyboardInputAsync(related: false, dismissal: "system", pending: true);
        await CheckKeyboardInputAsync(related: true, dismissal: "app");
        await CheckKeyboardInputAsync(related: true, dismissal: "app",
            completionError: "[KEYBOARD_ACTION_REJECTED] 已写入输入框，但应用拒绝收起键盘。");
        await CheckKeyboardInputAsync(related: false, dismissal: "system", supported: false);
        await CheckKeyboardInputAsync(related: true, dismissal: "app",
            completionError: "[TIMEOUT] 收起键盘请求结果须核实。");

        async Task CheckAsync(int count, OperationStatus status, string feedback, bool truncated = false, bool unsupported = false,
            bool stale = false, int eligibleCount = 1, int scopeMatchCount = 1, string action = "clickElement",
            string? resolveError = null, bool incompleteFirst = false)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var scenario = action == saved.Action ? workflow : workflow with { Steps = [saved with { Action = action }] };
            var outcome = services.Workflows.RunAsync(device, link, scenario, deadline.Token);
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            using (var ping = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!))
                await ReplyElementPingAsync(stream, ping.RootElement, 2, deadline.Token, supportsRelatedLocators: !unsupported);
            bool hasPreview = count > 0 && eligibleCount == 1 && !truncated;
            if (!unsupported)
            {
                var result = new
                {
                    packageName, windowId, displayId = 0, truncated, supportsRelatedLocators = true, matchedCount = count,
                    eligibleCount = Math.Min(count, eligibleCount), scopeMatchCount,
                    nodes = hasPreview ? new[] { target } : Array.Empty<ElementNode>()
                };
                using var resolve = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                Require(resolve.RootElement.GetProperty("expectedTarget").ValueKind == JsonValueKind.Null,
                    "执行工作流时应先重新定位，旧坐标不能代替当前目标核验。");
                await ReplyAsync(resolve.RootElement, "resolveRelated", incompleteFirst
                    ? result with { truncated = true, nodes = [] } : result, resolveError);
                if ((resolveError != null || incompleteFirst) && action == "waitElement" && status == OperationStatus.Succeeded)
                {
                    using var retried = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                    await ReplyAsync(retried.RootElement, "resolveRelated", result, null);
                }
            }

            if (count == 1 && eligibleCount == 1 && scopeMatchCount == 1 && !truncated && !unsupported &&
                action == "clickElement" && resolveError == null)
            {
                using var perform = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                var body = perform.RootElement;
                var expected = body.GetProperty("expectedTarget");
                Require(body.GetProperty("packageName").GetString() == packageName && body.GetProperty("windowId").GetInt32() == windowId &&
                    body.GetProperty("displayId").GetInt32() == 0 &&
                    expected.GetProperty("resourceId").GetString() == target.ResourceId &&
                    expected.GetProperty("bounds").Deserialize<ElementBounds>(json) == bounds,
                    "关系动作必须在执行时重新核对应用、窗口和已唯一确认的目标。");
                await ReplyAsync(body, "performRelated", new { performed = true }, stale ? "[STALE_ELEMENT] 目标已变化" : null);
            }

            Require(await reader.ReadLineAsync(deadline.Token) == null, "完成关系核验或已发送唯一动作后不应再发送请求。");
            var finished = await outcome.WaitAsync(deadline.Token);
            Require(finished.Status == status && finished.Output.Contains(feedback, StringComparison.Ordinal) && !listener.Pending(),
                "关系定位只能对完整且唯一的结果执行一次。" + finished.Output);

            async Task ReplyAsync(JsonElement body, string operation, object response, string? error)
            {
                var selector = body.GetProperty("selector").Deserialize<ElementSelector>(json);
                var sentScope = body.GetProperty("scope").Deserialize<ElementSelector>(json);
                var sentRelations = body.GetProperty("relations").Deserialize<WorkflowRelation[]>(json);
                Require(body.GetProperty("operation").GetString() == operation &&
                    body.GetProperty("action").GetString() == (action == "assertElement" ? "waitElement" : action) &&
                    selector is { ResourceId: "buy", ClassName: "android.widget.Button" } && sentScope == scope &&
                    sentRelations?.SequenceEqual(relations) == true, "关系核验和动作执行应使用同一组定位条件。");
                string payload = JsonSerializer.Serialize(new { requestId = body.GetProperty("requestId").GetString(), ok = error == null, result = response, error }, json);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(payload + "\n"), deadline.Token);
            }
        }

        async Task CheckPlainWaitAsync(string action, string? windowError, bool retries)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var plain = workflow with { Steps = [saved with { Action = action, Scope = null, Relations = null }] };
            var outcome = services.Workflows.RunAsync(device, link, plain, deadline.Token);
            var result = new ElementTree(packageName, windowId, false, [target]) { SupportsElementResolution = true, MatchedCount = 1 };
            for (int attempt = 0; attempt < (retries ? 2 : 1); attempt++)
            {
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                using var request = await ReadElementRequestAsync(stream, reader, deadline.Token, requirePing: true);
                var body = request.RootElement;
                Require(body.GetProperty("operation").GetString() == "resolveElement" &&
                    body.GetProperty("action").GetString() == "waitElement" &&
                    body.GetProperty("selector").GetProperty("resourceId").GetString() == target.ResourceId,
                    "普通元素等待重试时只应读取原定位条件。");
                string? error = attempt == 0 ? windowError : null;
                var responseTree = attempt == 0 && windowError == null
                    ? result with { Truncated = true, MatchedCount = 0, Nodes = [] } : result;
                string response = JsonSerializer.Serialize(new { requestId = body.GetProperty("requestId").GetString(),
                    ok = error == null, result = responseTree, error }, json);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
                Require(await reader.ReadLineAsync(deadline.Token) == null, "普通元素等待和断言不得下发手机操作。");
            }
            var finished = await outcome.WaitAsync(deadline.Token);
            Require(finished.Status == (retries ? OperationStatus.Succeeded : OperationStatus.Failed) && !listener.Pending() &&
                finished.Output.Contains(retries ? "已找到目标元素" : windowError!, StringComparison.Ordinal),
                "普通元素等待应在窗口恢复后通过，断言应立即报告窗口错误。" + finished.Output);
        }

        async Task CheckKeyboardInputAsync(bool related, string dismissal, bool pending = false, bool supported = true,
            string? completionError = null)
        {
            const string inputId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string inputText = "42";
            var field = target with
            {
                ResourceId = "item-quantity", Text = "7", ClassName = "android.widget.EditText", Editable = true,
                Actions = [new(0x200000, null)]
            };
            ElementSelector? dismissSelector = dismissal == "app"
                ? new(ResourceId: $"{packageName}:id/hide_keypad", ContentDescription: "收起键盘") : null;
            var input = saved with
            {
                Action = "setText", ResourceId = field.ResourceId, ClassName = field.ClassName, InputText = inputText,
                Scope = related ? scope : null, Relations = related ? relations : null,
                DismissKeyboardAfterInput = true, KeyboardDismissSelector = dismissSelector
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var outcome = services.Workflows.RunAsync(device, link, workflow with { Steps = [input] }, deadline.Token);
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            using (var ping = await ReadRequestAsync("ping"))
                await ReplyElementPingAsync(stream, ping.RootElement, 2, deadline.Token,
                    supportsRelatedLocators: true, supportsKeyboardDismissal: supported);
            using (var resolve = await ReadRequestAsync(related ? "resolveRelated" : "resolveElement"))
            {
                Require(resolve.RootElement.GetProperty("selector").GetProperty("resourceId").GetString() == field.ResourceId &&
                    !resolve.RootElement.TryGetProperty("text", out _), "定位请求应只读取原输入框。");
                await ReplyAsync(resolve.RootElement, new ElementTree(packageName, windowId, false, [field])
                {
                    DisplayId = 0, SupportsElementResolution = true, MatchedCount = 1, EligibleCount = 1, ScopeMatchCount = 1
                });
            }

            if (supported)
            {
                using var perform = await ReadRequestAsync(related ? "performRelated" : "performElementAction");
                var request = perform.RootElement;
                Require(request.GetProperty("action").GetString() == "setText" &&
                    request.GetProperty("text").GetString() == inputText &&
                    request.GetProperty("packageName").GetString() == packageName &&
                    request.GetProperty("windowId").GetInt32() == windowId &&
                    request.GetProperty("expectedTarget").GetProperty("bounds").Deserialize<ElementBounds>(json) == field.Bounds &&
                    request.GetProperty("dismissKeyboardAfterInput").GetBoolean() &&
                    (request.TryGetProperty("keyboardDismissSelector", out var sentSelector)
                        ? sentSelector.Deserialize<ElementSelector>(json) == dismissSelector : dismissSelector == null),
                    "收起配置必须和已核验的输入写请求一起发送，并限定到原窗口和输入框。");
                await ReplyAsync(request, new { performed = true, keyboardInputId = inputId });

                for (int attempt = 0; attempt < (pending ? 2 : 1); attempt++)
                {
                    using var completion = await ReadRequestAsync("completeInputKeyboard");
                    var complete = completion.RootElement;
                    Require(complete.GetProperty("keyboardInputId").GetString() == inputId &&
                        !complete.TryGetProperty("text", out _) && !complete.TryGetProperty("selector", out _),
                        "等待或收起键盘必须使用原输入令牌，不应重发输入或改选其他输入框。");
                    await ReplyAsync(complete, pending && attempt == 0
                        ? new { state = "pending" }
                        : new { state = "complete", dismissal }, completionError);
                }
            }

            Require(await reader.ReadLineAsync(deadline.Token) == null && !listener.Pending(),
                "版本拦截、收起失败或结果待核实后不得补发输入，也不得另开连接执行键盘操作。");
            var result = await outcome.WaitAsync(deadline.Token);
            var expected = completionError?.StartsWith("[TIMEOUT]", StringComparison.Ordinal) == true
                ? OperationStatus.Unknown : supported && completionError == null ? OperationStatus.Succeeded : OperationStatus.Failed;
            Require(result.Status == expected &&
                (supported || result.Output.Contains("更新手机端元素服务", StringComparison.Ordinal)) &&
                (completionError == null || result.Output.Contains(expected == OperationStatus.Unknown
                    ? "尚未核实" : completionError, StringComparison.Ordinal)),
                "收起完成、版本过旧、明确失败和结果待核实须返回不同状态。" + result.Output);

            async Task<JsonDocument> ReadRequestAsync(string operation)
            {
                var document = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                if (document.RootElement.GetProperty("operation").GetString() == operation)
                    return document;
                document.Dispose();
                throw new InvalidOperationException($"本次输入链路应收到 {operation} 请求。");
            }

            async Task ReplyAsync(JsonElement message, object result, string? error = null)
            {
                string line = JsonSerializer.Serialize(new
                {
                    requestId = message.GetProperty("requestId").GetString(), ok = error == null, result, error
                }, json);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), deadline.Token);
            }
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }
}

static async Task CheckWorkflowTargetReadinessAsync(string directory, string portVariable, string swipeLogVariable)
{
    const string packageName = "com.example.ready";
    const int windowId = 21;
    var readyKey = new string('a', 64);
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    string? previousSwipeLog = Environment.GetEnvironmentVariable(swipeLogVariable);
    string swipeLog = Path.Combine(directory, "ready-swipe.log");
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    Environment.SetEnvironmentVariable(swipeLogVariable, swipeLog);
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "workflow-ready"), fakeAdb);
        var device = new DeviceEntry("ready", "测试设备", "", "usb:WorkflowClickTestDevice", null);
        var link = new DeviceLink(device.WiredEndpoint!, ConnectionKind.Wired);
        var original = new ElementBounds(10, 20, 80, 70);
        var moved = new ElementBounds(16, 20, 86, 70);
        int[] firstPath = [0, 1];
        int[] secondPath = [0, 2];

        await CheckAsync("clickElement", OperationStatus.Succeeded, related: true);
        await CheckAsync("clickElement", OperationStatus.Succeeded);
        await CheckAsync("setText", OperationStatus.Unknown);
        await CheckAsync("swipe", OperationStatus.Succeeded);
        await CheckAsync("clickElement", OperationStatus.Failed, supported: false);
        Require(File.Exists(swipeLog) && File.ReadAllLines(swipeLog) is ["44 57 44 32 300"],
            "容器滑动仅能在最后一次轨迹核验后下发一次。");

        async Task CheckAsync(string action, OperationStatus expectedStatus, bool related = false, bool supported = true)
        {
            bool swipe = action == "swipe";
            bool input = action == "setText";
            bool plainClick = action == "clickElement" && !related;
            string resolveOperation = related ? "resolveRelated" : plainClick ? "resolveClick" : "resolveElement";
            var node = new ElementNode("target", input ? "原值" : "", "", "android.view.View", original,
                !swipe && !input, input, false, swipe, true)
            {
                VisibleToUser = true, Actions = [new(input ? 0x200000 : swipe ? 4096 : 16, null)]
            };
            var scope = related ? new ElementSelector(ResourceId: "panel") : null;
            WorkflowRelation[]? relations = related ? [new("child", new ElementSelector(Text: "目标标签"), 1)] : null;
            var step = new WorkflowStep(action, TimeoutSeconds: 12, ResourceId: node.ResourceId,
                InputText: input ? "新值" : "", Scope: scope, Relations: relations, SwipeDirection: swipe ? "up" : "",
                ClickAnchorText: plainClick ? "行标题" : "", AllowClickableAncestor: plainClick,
                WaitForTargetReady: true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var workflow = new WorkflowDefinition("ready", "等待目标就绪", [step]);
            var outcome = services.Workflows.RunAsync(device, link, workflow, deadline.Token);
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            using (var ping = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!))
                await ReplyElementPingAsync(stream, ping.RootElement, 2, deadline.Token, supportsRelatedLocators: true,
                    supportsTargetReadiness: supported);
            long revision = 0;
            if (supported)
            {
                await ProbeAsync(original, firstPath);
                if (related)
                {
                    await ProbeAsync(original, firstPath, count: 2);
                    await ProbeAsync(original, firstPath);
                    await ProbeAsync(moved, firstPath);
                    await ProbeAsync(moved, secondPath, identity: new string('b', 64));
                    await ProbeAsync(moved, secondPath);
                    await ProbeAsync(moved, secondPath);
                    await PerformAsync(moved, secondPath, "[TARGET_NOT_READY] 写入前目标发生了变化。");
                    await ProbeAsync(moved, secondPath);
                    await ProbeAsync(moved, secondPath);
                    await PerformAsync(moved, secondPath);
                }
                else
                {
                    await ProbeAsync(original, firstPath);
                    if (swipe)
                        await ProbeAsync(original, firstPath, verifySwipe: true);
                    else
                        await PerformAsync(original, firstPath, disconnect: input);
                }
            }
            if (!input || !supported)
                Require(await reader.ReadLineAsync(deadline.Token) == null, "动作完成或协议不支持时应关闭本次就绪连接。");
            var result = await outcome.WaitAsync(deadline.Token);
            Require(result.Status == expectedStatus && !listener.Pending() &&
                (supported || result.Output.Contains("更新手机端元素服务", StringComparison.Ordinal)),
                "就绪动作的结果与预期不一致，尤其不能补发结果未知的操作。" + result.Output);

            async Task ProbeAsync(ElementBounds bounds, int[] path, int count = 1, bool verifySwipe = false, string? identity = null)
            {
                using var request = await ReadAsync(resolveOperation);
                var body = request.RootElement;
                Require(!body.TryGetProperty("text", out _), "等待阶段应只读，不能发送输入值。");
                bool hasTrack = body.TryGetProperty("swipeTrack", out var track) && track.ValueKind == JsonValueKind.Object;
                Require(hasTrack == verifySwipe, "容器轨迹只应交给执行前的最后一轮核验。");
                if (verifySwipe)
                    Require(!File.Exists(swipeLog) && track.GetProperty("x").GetInt32() == 44 && track.GetProperty("y").GetInt32() == 57 &&
                        track.GetProperty("toX").GetInt32() == 44 && track.GetProperty("toY").GetInt32() == 32,
                        "必须先验证本次实际下发的滑动轨迹，再执行 ADB。");
                await ReplyAsync(body, new
                {
                    packageName, windowId, displayId = 0, rotation = 0, screenWidth = 1080, screenHeight = 2400,
                    revision = ++revision, truncated = false, supportsElementResolution = true, supportsInputLabel = true,
                    matchedCount = count, eligibleCount = count, scopeMatchCount = related ? (int?)1 : null,
                    supportsClickResolution = plainClick, clickableCount = plainClick ? (int?)count : null,
                    anchorMatchCount = plainClick ? (int?)1 : null,
                    readyTargetKey = count == 1 ? identity ?? readyKey : null,
                    nodes = count == 1 ? new[] { node with { Bounds = bounds, Path = path } } : []
                });
            }

            async Task PerformAsync(ElementBounds bounds, int[] path, string? error = null, bool disconnect = false)
            {
                using var request = await ReadAsync(related ? "performRelated" : "performElementAction");
                var body = request.RootElement;
                Require(body.GetProperty("packageName").GetString() == packageName && body.GetProperty("windowId").GetInt32() == windowId &&
                    body.GetProperty("expectedPath").Deserialize<int[]>(json)?.SequenceEqual(path) == true &&
                    body.GetProperty("expectedReadyTargetKey").GetString() == readyKey &&
                    body.GetProperty("expectedTarget").GetProperty("bounds").Deserialize<ElementBounds>(json) == bounds &&
                    (!input || body.GetProperty("text").GetString() == step.InputText),
                    "动作前应再次对同一窗口、目标路径、标识和边界加以核验。");
                if (disconnect)
                    client.Dispose();
                else
                    await ReplyAsync(body, new { performed = true }, error);
            }

            async Task<JsonDocument> ReadAsync(string operation)
            {
                var request = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                var body = request.RootElement;
                Require(body.GetProperty("operation").GetString() == operation &&
                    (operation == "resolveClick" || body.GetProperty("action").GetString() == (plainClick ? "click" : action)) &&
                    body.GetProperty("checkTargetReady").GetBoolean() &&
                    body.GetProperty("selector").GetProperty("resourceId").GetString() == node.ResourceId &&
                    (!plainClick || body.GetProperty("anchorText").GetString() == step.ClickAnchorText &&
                        body.GetProperty("allowClickableAncestor").GetBoolean()) &&
                    (!related || body.GetProperty("scope").Deserialize<ElementSelector>(json) == scope &&
                        body.GetProperty("relations").Deserialize<WorkflowRelation[]>(json)?.SequenceEqual(relations!) == true),
                    "就绪查询和动作应使用原步骤定位，候选变化时不得提前发动作。");
                return request;
            }

            async Task ReplyAsync(JsonElement request, object result, string? error = null)
            {
                string reply = JsonSerializer.Serialize(new { requestId = request.GetProperty("requestId").GetString(), ok = error == null, result, error }, json);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), deadline.Token);
            }
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
        Environment.SetEnvironmentVariable(swipeLogVariable, previousSwipeLog);
    }
}

static async Task CheckWorkflowPointCaptureAsync(string directory, string portVariable)
{
    const string packageName = "com.example.test";
    const int windowId = 17;
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "workflow-point"), fakeAdb);
        var device = new DeviceEntry("capture", "采集设备", "", "usb:WorkflowClickTestDevice", null);
        services.Devices.Save(device);
        var workflow = new WorkflowDefinition("point", "按点采集", [new WorkflowStep("clickElement", ResourceId: "previous")]);
        services.Database.SaveWorkflow(workflow);
        var viewModel = new MainWindowViewModel(services, (_, _, _, stop) => Task.Delay(Timeout.Infinite, stop));
        try
        {
            var tile = viewModel.Tiles.Single(item => item.Device?.Id == device.Id);
            var link = new DeviceLink(device.WiredEndpoint!, ConnectionKind.Wired);
            tile.SetLink(link);
            tile.SetStatus(new MirroringStatus(MirroringState.Connected));
            tile.SetFrame(new DeviceFrame(100, 200, 400, new byte[80_000], false) { StreamEpoch = 1 });
            viewModel.ActiveWorkflow = viewModel.WorkflowCatalog.Single(item => item.Id == workflow.Id);
            viewModel.BeginWorkflowEditing();
            viewModel.SetWorkflowDevicePageVisible(true);
            await viewModel.SelectWorkflowDeviceAsync(tile);

            var row = new ElementNode("", "商品乙", "", "android.view.View", new(0, 110, 100, 170),
                false, false, false, false, true, Index: 1, ParentIndex: 0);
            var target = new ElementNode("button", "详情", "", "android.widget.Button", new(45, 120, 95, 155),
                true, false, false, false, true, Index: 2, ParentIndex: 1)
                { VisibleToUser = true, Actions = [new(16, null)] };
            var textChild = new ElementNode("", "详情", "", "android.widget.TextView", new(60, 128, 84, 146),
                false, false, false, false, true, Index: 3, ParentIndex: 2);
            var otherRow = target with { Bounds = new(45, 25, 95, 60), Index = 4, ParentIndex = 0 };
            var point = new System.Windows.Point(.7, .68);
            var window = new ElementTree(packageName, windowId, false, [])
            {
                DisplayId = 0, Rotation = 0, ScreenWidth = 100, ScreenHeight = 200, SupportsClickResolution = true
            };

            using (var lease = services.Operations.TryAcquire(device.Id) ?? throw new InvalidOperationException("无法占用测试设备。"))
            {
                viewModel.SetWorkflowCaptureMode("control");
                var queuedNavigation = viewModel.SendWorkflowNavigationKeyAsync(4);
                Require(!queuedNavigation.IsCompleted, "设备占用时，工作流反控应等待设备。");
                await viewModel.PickWorkflowElementAsync(point).WaitAsync(deadline.Token);
                Require(!listener.Pending(), "操作手机模式中的点按不能发起元素请求。");
                viewModel.SetWorkflowCaptureMode("element");
                await queuedNavigation.WaitAsync(TimeSpan.FromSeconds(2), deadline.Token);
                Require(viewModel.WorkflowCaptureMode == "element" && !services.Operations.HasPending(device.Id),
                    "切回点选后，尚未下发的旧反控应在原设备锁仍被占用时取消，且不产生待核实记录。");
            }

            var pick = viewModel.PickWorkflowElementAsync(point);
            using (var client = await listener.AcceptTcpClientAsync(deadline.Token))
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                var behind = target with { Index = 5, ResourceId = "background-button" };
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint", PointResult([]) with
                {
                    Nodes = [row, target, textChild, otherRow, behind], HitNodeIndices = [behind.Index, textChild.Index, target.Index, row.Index],
                    WorkflowFrontHitIndices = [textChild.Index, target.Index, row.Index]
                }, CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveWorkflowCandidates",
                    window with { CandidateIndex = -1, ClickableCount = 2, MatchedCount = 2 }, body =>
                    {
                        CheckBatchRequest(body);
                        Require(body.GetProperty("candidates").EnumerateArray().All(candidate =>
                            candidate.GetProperty("anchorText").ValueKind == JsonValueKind.Null), "重复的按钮文字不能作为同行标题。");
                    });
                await pick.WaitAsync(deadline.Token);
                Require(await reader.ReadLineAsync(deadline.Token) == null, "批量核验未唯一确认目标时应释放连接。");
            }
            Require(viewModel.StepResourceId == "previous" && viewModel.WorkflowLocatorHasConflict &&
                !viewModel.WorkflowClickLocatorIsVerified && viewModel.WorkflowClickCandidates.Count == 0 &&
                viewModel.WorkflowPointElement?.Bounds == textChild.Bounds && !viewModel.WorkflowPointHighlight.IsEmpty &&
                viewModel.WorkflowPickedElement?.Bounds == target.Bounds && !viewModel.WorkflowElementHighlight.IsEmpty && !listener.Pending(),
                "重复或被遮挡时应分别保留前景点中节点和推荐控件的高亮，不得选中后层元素或执行点击。");

            pick = viewModel.PickWorkflowElementAsync(point);
            using (var client = await listener.AcceptTcpClientAsync(deadline.Token))
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint",
                    PointResult(["重复标题", "商品乙"]), CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveWorkflowCandidates",
                    window with { CandidateIndex = 1, ClickableCount = 1, MatchedCount = 2, AnchorMatchCount = 1, Nodes = [target] }, body =>
                    {
                        CheckBatchRequest(body);
                        var candidates = body.GetProperty("candidates");
                        Require(candidates.GetArrayLength() >= 2 &&
                            candidates[0].GetProperty("anchorText").GetString() == "重复标题" &&
                            candidates[1].GetProperty("anchorText").GetString() == "商品乙",
                            "同行标题的多个候选应在同一个核验请求中按优先级传递。");
                    });
                await pick.WaitAsync(deadline.Token);
                Require(await reader.ReadLineAsync(deadline.Token) == null, "一次工作流点选应在唯一一次批量核验后释放连接。");
            }
            Require(viewModel.StepResourceId == "button" && viewModel.StepClickAnchorText == "商品乙" &&
                viewModel.WorkflowClickLocatorIsVerified && !viewModel.WorkflowLocatorHasConflict &&
                viewModel.WorkflowPickedElement?.Bounds == target.Bounds && !viewModel.WorkflowElementHighlight.IsEmpty && !listener.Pending(),
                "点击行内文字后应采用其同一分支的可点击父节点，并保留该行高亮与核验结果。");
            var clickStep = viewModel.ActiveStep;
            viewModel.ConfirmStep();
            viewModel.ConfirmStep();
            Require(viewModel.WorkflowSteps.Count == 1 && viewModel.ActiveStep == clickStep && clickStep?.IsConfirmed == true &&
                !viewModel.WorkflowElementHighlight.IsEmpty && !listener.Pending(),
                "重复确认定位应只确认当前步骤，保留高亮且不向手机发送操作。");
            viewModel.SaveStep();
            Require(services.Database.LoadWorkflows().Single().Steps.Single() is
                { ResourceId: "button", ClickAnchorText: "商品乙" }, "唯一验证成功的定位条件和同行标题应可保存。");

            var timedOutPick = viewModel.PickWorkflowElementAsync(point);
            using (var client = await listener.AcceptTcpClientAsync(deadline.Token))
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint", PointResult(["商品乙"]), CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveWorkflowCandidates", null, CheckBatchRequest,
                    error: "[TIMEOUT] 等待元素服务超时，请先核实动作结果");
                await timedOutPick.WaitAsync(deadline.Token);
                Require(await reader.ReadLineAsync(deadline.Token) == null && !listener.Pending(),
                    "手机端返回只读核验超时后，应释放连接且不重复发送请求。");
            }
            Require(viewModel.StepResourceId == "button" && viewModel.StepClickAnchorText == "商品乙" &&
                !viewModel.WorkflowClickLocatorIsVerified && !viewModel.CanInstallWorkflowElementAgent &&
                viewModel.WorkflowCaptureFeedback.Contains("手机元素服务处理超时", StringComparison.Ordinal),
                "手机处理超时应保留定位条件、提示具体超时阶段，并要求重新点选。");
            viewModel.SetWorkflowCaptureMode("control");
            viewModel.SetWorkflowCaptureMode("element");
            Require(viewModel.WorkflowPickedElement == null && !viewModel.WorkflowClickLocatorIsVerified,
                "手机处理超时后切回点选，应清除上一次采集的高亮和核验结果。");

            Task? resumedPick = null;
            string? abandonedRequestId = null;
            var abandonedPick = viewModel.PickWorkflowElementAsync(point);
            await ReplyAsync("getElementsAtPoint", PointResult([]), body =>
            {
                CheckPointRequest(body);
                abandonedRequestId = body.GetProperty("requestId").GetString();
                viewModel.SetWorkflowCaptureMode("control");
                viewModel.SetWorkflowCaptureMode("element");
                resumedPick = viewModel.PickWorkflowElementAsync(point);
            }, allowClosedClient: true);
            await abandonedPick.WaitAsync(deadline.Token);
            Require(resumedPick != null && viewModel.WorkflowPickedElement == null && !viewModel.WorkflowClickLocatorIsVerified,
                "切换模式后，已取消采集的回包不得恢复旧高亮或核验状态。");

            // 手机端尚未释放旧采集时，可能接收新连接后直接结束响应。
            await ReplyAsync("getElementsAtPoint", null, body =>
            {
                CheckPointRequest(body);
                Require(body.GetProperty("requestId").GetString() != abandonedRequestId, "返回点选模式应发起新的点位查询。");
            });
            using (var client = await listener.AcceptTcpClientAsync(deadline.Token))
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint", PointResult(["商品乙"]), CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveWorkflowCandidates",
                    window with { CandidateIndex = 0, ClickableCount = 1, MatchedCount = 2, AnchorMatchCount = 1, Nodes = [target] }, CheckBatchRequest);
                await resumedPick!.WaitAsync(deadline.Token);
            }
            Require(viewModel.WorkflowClickLocatorIsVerified && viewModel.WorkflowPickedElement?.Bounds == target.Bounds &&
                !viewModel.WorkflowCaptureFeedback.Contains("元素服务不可达", StringComparison.Ordinal) && !listener.Pending(),
                "切回点选后应从短暂断开恢复，成功核验本次目标，且只发送只读请求。");

            viewModel.StepAction = "setText";
            viewModel.StepResourceId = "previous-input";
            viewModel.StepInputText = "12";
            Require(!viewModel.StepDismissKeyboardAfterInput, "新输入步骤默认保留键盘。");
            var inputRow = row with { Text = "", Clickable = true, Actions = [new(16, null)] };
            var inputLabel = textChild with { Text = "数量", ParentIndex = inputRow.Index };
            var quantity = target with
            {
                ResourceId = "shared-editor", Text = "7", ClassName = "android.widget.EditText", Editable = true,
                Focused = true, InputLabel = "数量", Actions = [new(0x200000, null)]
            };
            var price = quantity with { Text = "20", InputLabel = "价格", Bounds = otherRow.Bounds, Index = 4, ParentIndex = 0 };
            var inactivePick = viewModel.PickWorkflowElementAsync(point);
            await ReplyAsync("getElementsAtPoint", PointResult([]) with
            {
                Nodes = [inputRow, inputLabel, price], HitNodeIndices = [inputLabel.Index, inputRow.Index]
            }, CheckPointRequest);
            await inactivePick.WaitAsync(deadline.Token);
            Require(viewModel.WorkflowCaptureFeedback.Contains("操作手机", StringComparison.Ordinal) &&
                viewModel.StepResourceId == "previous-input" && !listener.Pending(),
                "数量字段未激活时应提示先打开输入框，不应把静态标签、容器或焦点在其他位置的价格框用作输入目标。");

            var titlePick = viewModel.PickWorkflowElementAsync(point);
            using (var client = await listener.AcceptTcpClientAsync(deadline.Token))
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint", PointResult([]) with
                {
                    Nodes = [inputRow, inputLabel], HitNodeIndices = [inputLabel.Index, inputRow.Index], SupportsInputLabel = true
                }, CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveElement", window with
                {
                    SupportsElementResolution = true, SupportsInputLabel = true, MatchedCount = 1, Nodes = [quantity]
                }, body =>
                {
                    CheckWindow(body);
                    Require(body.GetProperty("selector").GetProperty("inputLabel").GetString() == "数量", "应按点中的字段标题查询。");
                });
                await titlePick.WaitAsync(deadline.Token);
                Require(await reader.ReadLineAsync(deadline.Token) == null && !listener.Pending() &&
                    viewModel.WorkflowPickedElement?.InputLabel == "数量" && viewModel.StepInputLabel == "数量",
                    "点已激活输入框的标题应只读定位并高亮同一容器中的编辑控件。");
            }

            var input = quantity with { Text = "8" };
            var inputPick = viewModel.PickWorkflowElementAsync(point);
            using (var client = await listener.AcceptTcpClientAsync(deadline.Token))
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint", PointResult([]) with
                {
                    Nodes = [inputRow, quantity, price], HitNodeIndices = [quantity.Index, inputRow.Index], SupportsInputLabel = true
                }, CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveWorkflowCandidates", window with
                {
                    CandidateIndex = 0, MatchedCount = 1, Nodes = [input]
                }, body =>
                {
                    CheckWindow(body);
                    var candidates = body.GetProperty("candidates");
                    var expected = body.GetProperty("expectedTarget");
                    Require(body.GetProperty("action").GetString() == "setText" &&
                        candidates[0].GetProperty("selector").GetProperty("inputLabel").GetString() == "数量" &&
                        candidates.EnumerateArray().All(item => item.GetProperty("selector").GetProperty("text").ValueKind == JsonValueKind.Null) &&
                        expected.GetProperty("text").ValueKind == JsonValueKind.Null,
                        "同资源 ID 的数量和价格输入框，应以静态字段标签区分，不得使用变化的输入值作为定位或核验条件。");
                });
                await inputPick.WaitAsync(deadline.Token);
                Require(await reader.ReadLineAsync(deadline.Token) == null && !listener.Pending(), "采集输入框是只读流程。");
            }
            viewModel.SaveStep();
            var savedInput = services.Database.LoadWorkflows().Single().Steps.Single();
            var selector = WorkflowRunner.SelectorFor(savedInput);
            Require(savedInput is { Action: "setText", InputLabel: "数量", ResourceId: "shared-editor", Value.Length: 0,
                        InputText: "12", DismissKeyboardAfterInput: false, KeyboardDismissSelector: null } &&
                selector is { ResourceId: "shared-editor", InputLabel: "数量", Text: null },
                "输入框当前值变化时仍应保存数量标签，执行时继续按此标签定位。");
            var legacyInput = JsonSerializer.Deserialize<WorkflowStep>("""
                {"action":"setText","resourceId":"shared-editor","inputText":"12"}
                """, json);
            Require(legacyInput is { Action: "setText", DismissKeyboardAfterInput: false, KeyboardDismissSelector: null } &&
                string.IsNullOrEmpty(legacyInput.InputLabel) &&
                WorkflowRunner.SelectorFor(legacyInput) is { ResourceId: "shared-editor", InputLabel: null, Text: null },
                "缺少字段标签和收起键盘配置的旧工作流仍应按原定位条件输入并保留键盘。");

            viewModel.StepDismissKeyboardAfterInput = true;
            viewModel.StepKeyboardDismissResourceId = "  com.example.test:id/hide_keypad  ";
            viewModel.StepKeyboardDismissDescription = "收起键盘";
            viewModel.SaveStep();
            Require(viewModel.StepDismissKeyboardAfterInput &&
                viewModel.StepKeyboardDismissResourceId == "com.example.test:id/hide_keypad" &&
                services.Database.LoadWorkflows().Single().Steps.Single() is
                { DismissKeyboardAfterInput: true, KeyboardDismissSelector:
                    { ResourceId: "com.example.test:id/hide_keypad", ContentDescription: "收起键盘", Text: null } },
                "输入步骤应持久化收起键盘开关和精确匹配的应用键盘按钮配置。");

            var resolving = services.Elements.ResolveElementAsync(link, selector, "setText", deadline.Token, (packageName, windowId));
            await ReplyAsync("resolveElement", window with
            {
                SupportsElementResolution = true, SupportsInputLabel = true, MatchedCount = 1, Nodes = [input]
            }, body =>
            {
                CheckWindow(body);
                Require(body.GetProperty("action").GetString() == "setText" &&
                    body.GetProperty("selector").GetProperty("inputLabel").GetString() == "数量", "文本输入的只读核验应使用对应的动作和字段标签。");
            });
            var resolved = await resolving.WaitAsync(deadline.Token);
            var writing = services.Elements.PerformResolvedSetTextAsync(link, resolved, selector, savedInput.InputText, deadline.Token);
            await ReplyAsync("performElementAction", new { performed = true }, body =>
            {
                CheckWindow(body);
                var expected = body.GetProperty("expectedTarget");
                Require(body.GetProperty("action").GetString() == "setText" && body.GetProperty("text").GetString() == "12" &&
                    (!body.TryGetProperty("dismissKeyboardAfterInput", out var dismissKeyboard) ||
                        dismissKeyboard.ValueKind is JsonValueKind.Null or JsonValueKind.False) &&
                    expected.GetProperty("resourceId").GetString() == input.ResourceId &&
                    expected.GetProperty("bounds").Deserialize<ElementBounds>(json) == input.Bounds &&
                    expected.GetProperty("inputLabel").GetString() == "数量" && expected.GetProperty("text").ValueKind == JsonValueKind.Null &&
                    body.GetProperty("selector").GetProperty("inputLabel").GetString() == "数量" &&
                    body.GetProperty("selector").GetProperty("bounds").ValueKind == JsonValueKind.Null,
                    "输入执行应核对同一个目标的边界，并使用原定位条件重新检查重复项。");
            });
            await writing.WaitAsync(deadline.Token);

            var interruptedWrite = services.Elements.PerformResolvedSetTextAsync(link, resolved, selector, savedInput.InputText, deadline.Token);
            await ReplyAsync("performElementAction", null, CheckWindow);
            try
            {
                await interruptedWrite.WaitAsync(TimeSpan.FromSeconds(2), deadline.Token);
                throw new InvalidOperationException("输入发送后断开时应返回待核实状态。");
            }
            catch (DeviceCommandInterruptedException)
            {
                Require(!listener.Pending(), "结果未知的输入操作不能自动重新发送。");
            }

            viewModel.StepAction = "clickElement";
            var relatedTarget = target with { Path = [3, 1] };
            var navigation = row with { Path = [3], Text = "", ResourceId = $"{packageName}:id/navigation", VisibleToUser = true };
            foreach (bool samePath in new[] { true, false })
            {
                var relatedLabel = textChild with
                {
                    Path = samePath ? [3, 1, 0, 0, 0] : [3, 1, 0], Text = "商品乙",
                    ResourceId = samePath ? $"{packageName}:id/item_label" : "",
                    ContentDescription = samePath ? "商品乙名称" : ""
                };
                var relatedPick = viewModel.PickWorkflowElementAsync(point);
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                using (var ping = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!))
                    await ReplyElementPingAsync(stream, ping.RootElement, 2, deadline.Token, supportsRelatedLocators: true);
                await ReplyOnConnectionAsync(stream, reader, "getElementsAtPoint", PointResult([]) with
                {
                    Revision = 10, Nodes = [samePath ? row : navigation, relatedTarget, relatedLabel, otherRow]
                }, CheckPointRequest);
                await ReplyOnConnectionAsync(stream, reader, "resolveRelated", window with
                {
                    Revision = samePath ? 11 : 10, MatchedCount = 1, EligibleCount = 1, ScopeMatchCount = 1,
                    Nodes = [samePath ? relatedTarget : relatedTarget with { Path = [3, 2] }]
                }, body =>
                {
                    CheckWindow(body);
                    Require(body.GetProperty("relations").Deserialize<WorkflowRelation[]>(json) is [var relation] &&
                        relation.Kind == (samePath ? "descendant" : "child") && relation.Depth == (samePath ? 3 : 1) &&
                        relation.Selector == new ElementSelector(samePath ? relatedLabel.ResourceId : null, relatedLabel.Text,
                            samePath ? relatedLabel.ContentDescription : null, relatedLabel.ClassName),
                        "关系锚点应发出点中标签的真实属性和树层数，无资源 ID 或内容说明时应留空。");
                    Require(samePath ? body.GetProperty("scope").ValueKind == JsonValueKind.Null :
                        body.GetProperty("scope").Deserialize<ElementSelector>(json) ==
                        new ElementSelector(ResourceId: navigation.ResourceId, ClassName: navigation.ClassName),
                        "应使用带资源 ID 和类名的真实上级容器限定底部导航范围。");
                });
                await relatedPick.WaitAsync(deadline.Token);
                var anchor = viewModel.WorkflowRelationRows.Single();
                Require(anchor.Text == relatedLabel.Text && anchor.ResourceId == relatedLabel.ResourceId &&
                    anchor.ClassName == relatedLabel.ClassName && anchor.Description == relatedLabel.ContentDescription,
                    "点中标签的文本、资源 ID、类名和内容说明应回填到锚点编辑器。");
                Require(viewModel.CanApplyVerifiedWorkflowLocator == samePath &&
                    viewModel.WorkflowLocatorOutcome == (samePath ? "唯一匹配" : "目标不一致"),
                    "窗口其他内容刷新后同路径目标仍可应用，属性及边界相同但路径不同的目标必须拒绝。");
                viewModel.ApplyVerifiedWorkflowLocator();
                Require(viewModel.IsAdvancedWorkflowLocatorApplied == samePath &&
                    await reader.ReadLineAsync(deadline.Token) == null && !listener.Pending(),
                    "应用关系定位不应向手机发送操作，路径核验失败时也不能应用。");
                if (samePath)
                {
                    anchor.ResourceId = "";
                    anchor.ClassName = "";
                    anchor.Description = "";
                    viewModel.StepScopeText = relatedLabel.Text;
                    viewModel.AddWorkflowRelation(fromPoint: true);
                    Require(viewModel.WorkflowRelationRows is [var supplemented] &&
                        supplemented.Text == relatedLabel.Text && supplemented.ResourceId == relatedLabel.ResourceId &&
                        supplemented.ClassName == relatedLabel.ClassName && supplemented.Description == relatedLabel.ContentDescription &&
                        viewModel.StepScopeText == relatedLabel.Text,
                        "用点选节点作锚点应补齐同文本已有规则的属性，保留手填范围且不重复添加规则。");

                    var manualAnchor = viewModel.WorkflowRelationRows.Single();
                    manualAnchor.ResourceId = "";
                    manualAnchor.ClassName = "";
                    manualAnchor.Description = "";
                    manualAnchor.Depth = "5";
                    var repeatedPick = viewModel.PickWorkflowElementAsync(point);
                    using var repeatedClient = await listener.AcceptTcpClientAsync(deadline.Token);
                    using var repeatedStream = repeatedClient.GetStream();
                    using var repeatedReader = new StreamReader(repeatedStream, Encoding.UTF8, leaveOpen: true);
                    using (var ping = JsonDocument.Parse((await repeatedReader.ReadLineAsync(deadline.Token))!))
                        await ReplyElementPingAsync(repeatedStream, ping.RootElement, 2, deadline.Token, supportsRelatedLocators: true);
                    await ReplyOnConnectionAsync(repeatedStream, repeatedReader, "getElementsAtPoint", PointResult([]) with
                    {
                        Nodes = [navigation, relatedTarget, relatedLabel, otherRow]
                    }, CheckPointRequest);
                    await ReplyOnConnectionAsync(repeatedStream, repeatedReader, "resolveRelated", window with
                    {
                        MatchedCount = 0, EligibleCount = 0, ScopeMatchCount = 2
                    }, body =>
                    {
                        CheckWindow(body);
                        Require(body.GetProperty("scope").Deserialize<ElementSelector>(json) == new ElementSelector(Text: relatedLabel.Text) &&
                            body.GetProperty("relations").Deserialize<WorkflowRelation[]>(json) is
                                [{ Kind: "descendant", Depth: 5 } retained] &&
                            retained.Selector == new ElementSelector(relatedLabel.ResourceId, relatedLabel.Text,
                                relatedLabel.ContentDescription, relatedLabel.ClassName),
                            "重新点同名标签应补齐旧锚点并保留手填范围以及查找层数。");
                    });
                    await repeatedPick.WaitAsync(deadline.Token);
                    Require(!viewModel.CanApplyVerifiedWorkflowLocator && viewModel.CanUsePickedWorkflowScope &&
                        viewModel.WorkflowLocatorOutcome == "范围多匹配" &&
                        viewModel.WorkflowMatchFeedback.Contains("范围条件匹配了 2 个节点", StringComparison.Ordinal) &&
                        await repeatedReader.ReadLineAsync(deadline.Token) == null && !listener.Pending(),
                        "范围容器重名时应该显示范围冲突并阻止应用。");

                    var usePickedScope = viewModel.UsePickedWorkflowScopeAsync();
                    using var scopeClient = await listener.AcceptTcpClientAsync(deadline.Token);
                    using var scopeStream = scopeClient.GetStream();
                    using var scopeReader = new StreamReader(scopeStream, Encoding.UTF8, leaveOpen: true);
                    using (var ping = JsonDocument.Parse((await scopeReader.ReadLineAsync(deadline.Token))!))
                        await ReplyElementPingAsync(scopeStream, ping.RootElement, 2, deadline.Token, supportsRelatedLocators: true);
                    await ReplyOnConnectionAsync(scopeStream, scopeReader, "resolveRelated", window with
                    {
                        MatchedCount = 1, EligibleCount = 1, ScopeMatchCount = 1, Nodes = [relatedTarget]
                    }, body =>
                    {
                        CheckWindow(body);
                        Require(body.GetProperty("scope").Deserialize<ElementSelector>(json) ==
                                new ElementSelector(ResourceId: navigation.ResourceId, ClassName: navigation.ClassName) &&
                            body.GetProperty("relations").Deserialize<WorkflowRelation[]>(json) is [{ Depth: 5 }],
                            "采用点位上级后应使用真实容器重新核验，并保留手填的锚点查找层数。");
                    });
                    await usePickedScope.WaitAsync(deadline.Token);
                    Require(viewModel.CanApplyVerifiedWorkflowLocator && !viewModel.CanUsePickedWorkflowScope &&
                        viewModel.StepScopeText == "" && viewModel.StepScopeResourceId == navigation.ResourceId &&
                        await scopeReader.ReadLineAsync(deadline.Token) == null && !listener.Pending(),
                        "修复范围冲突后应允许应用唯一目标，整个过程保持只读。");
                }
                viewModel.RemoveWorkflowRelation(viewModel.WorkflowRelationRows.Single());
                viewModel.StepScopeResourceId = "";
                viewModel.StepScopeClassName = "";
            }

            ElementTree PointResult(IReadOnlyList<string> anchors) => window with
            {
                Nodes = [row, target, textChild, otherRow], HitNodeIndices = [3, 2, 1], HitSearchComplete = true,
                SupportsPointQuery = true, WorkflowAnchorTexts = anchors, SupportsWorkflowCandidateResolution = true
            };

            void CheckPointRequest(JsonElement body) => Require(body.GetProperty("workflow").GetBoolean() && body.GetProperty("x").GetDouble() == point.X &&
                body.GetProperty("y").GetDouble() == point.Y, "编辑器应使用前景分支点位请求。");

            static void CheckWindow(JsonElement body) =>
                Require(body.GetProperty("packageName").GetString() == packageName && body.GetProperty("windowId").GetInt32() == windowId,
                    "点位之后的核验和执行应限定为实际采集窗口。");

            void CheckBatchRequest(JsonElement body)
            {
                CheckWindow(body);
                var candidates = body.GetProperty("candidates");
                var expected = body.GetProperty("expectedTarget");
                Require(body.GetProperty("action").GetString() == "clickElement" && candidates.GetArrayLength() is >= 1 and <= 5 &&
                    candidates[0].GetProperty("selector").GetProperty("resourceId").GetString() == target.ResourceId &&
                    expected.GetProperty("resourceId").GetString() == target.ResourceId &&
                    expected.GetProperty("bounds").Deserialize<ElementBounds>(json) == target.Bounds,
                    "工作流批量核验应限定候选上限，并核对原点位控件及其边界。");
            }
        }
        finally
        {
            viewModel.Close();
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }

    async Task ReplyAsync(string operation, object? result, Action<JsonElement> check, bool allowClosedClient = false)
    {
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        await ReplyOnConnectionAsync(stream, reader, operation, result, check, allowClosedClient);
    }

    async Task ReplyOnConnectionAsync(NetworkStream stream, StreamReader reader, string operation, object? result,
        Action<JsonElement> check, bool allowClosedClient = false, string? error = null)
    {
        using var request = await ReadElementRequestAsync(stream, reader, deadline.Token);
        var body = request.RootElement;
        Require(body.GetProperty("operation").GetString() == operation, $"工作流预期发送 {operation}。");
        check(body);
        if (result == null && error == null)
            return;
        var response = JsonSerializer.Serialize(new { requestId = body.GetProperty("requestId").GetString(), ok = error == null, result, error }, json);
        try { await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), deadline.Token); }
        catch (IOException) when (allowClosedClient) { }
    }
}

static async Task CheckWorkflowLocatorCandidateEditorAsync(string directory, string portVariable)
{
    const string snapshotId = "1234567890abcdef1234567890abcdef";
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = deadline.Token;
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "workflow-locator-editor"), fakeAdb);
        services.Devices.Save(new DeviceEntry("candidate-device", "采集设备", "", "usb:WorkflowClickTestDevice", null));
        var step = new WorkflowStep("setText", ResourceId: "shared-editor", InputText: "12");
        services.Database.SaveWorkflow(new WorkflowDefinition("candidate-step", "区分输入框", [step]));
        var viewModel = new MainWindowViewModel(services, (_, _, _, stop) => Task.Delay(Timeout.Infinite, stop));
        try
        {
            var tile = viewModel.Tiles.Single(item => item.Device?.Id == "candidate-device");
            tile.SetLink(new DeviceLink("usb:WorkflowClickTestDevice", ConnectionKind.Wired));
            tile.SetStatus(new MirroringStatus(MirroringState.Connected));
            tile.SetFrame(new DeviceFrame(100, 200, 400, new byte[80_000], false) { StreamEpoch = 1 });
            viewModel.ActiveWorkflow = viewModel.WorkflowCatalog.Single(item => item.Id == "candidate-step");
            viewModel.BeginWorkflowEditing();
            viewModel.SetWorkflowDevicePageVisible(true);
            await viewModel.SelectWorkflowDeviceAsync(tile);

            var quantity = new ElementNode("shared-editor", "7", "", "android.widget.EditText", new(20, 120, 80, 155),
                true, true, false, false, true, Index: 1, ParentIndex: 0)
            { Path = [3, 0], ChildSlot = 0, ChildCount = 0, InputLabel = "数量", VisibleToUser = true };
            var price = quantity with { Index = 3, Path = [4, 0], Bounds = new(20, 40, 80, 75), Text = "38", InputLabel = "价格" };
            var container = new ElementNode("quantity-row", "", "", "android.view.ViewGroup", new(0, 100, 100, 160),
                false, false, false, false, true, Index: 0) { Path = [3], ChildCount = 2, VisibleToUser = true };
            var label = new ElementNode("quantity-label", "数量", "商品数量", "android.widget.TextView", new(20, 100, 80, 120),
                false, false, false, false, true, Index: 2, ParentIndex: 0)
            { Path = [3, 1], ChildSlot = 1, ChildCount = 0, VisibleToUser = true };
            var window = new ElementTree("com.example.test", 17, false, [])
            { DisplayId = 0, Rotation = 0, ScreenWidth = 100, ScreenHeight = 200, SupportsElementResolution = true };

            var verify = viewModel.ValidateWorkflowLocatorAsync();
            await ReplyAsync(verify, "resolveElement", window with
            { MatchedCount = 2, CandidateCount = 2, Nodes = [price, quantity] }, body =>
                Require(body.GetProperty("previewCandidates").GetBoolean() &&
                    body.GetProperty("selector").Deserialize<ElementSelector>(json) == new ElementSelector(ResourceId: "shared-editor"),
                    "手动核验应通过原条件读取候选详情。"));
            Require(viewModel.WorkflowClickCandidates.Count == 2 && !viewModel.CanApplyVerifiedWorkflowLocator &&
                viewModel.WorkflowLocatorComparisonRows.Contains(new("输入框标题", "价格", "数量")),
                "多匹配应展示数量、价格两个候选的区别并停止确认。");
            viewModel.SelectedWorkflowClickCandidate = viewModel.WorkflowClickCandidates[1];
            Require(viewModel.StepInputLabel == "" && viewModel.WorkflowLocatorDetailGroups.SelectMany(group => group.Properties)
                .Any(property => property is { Label: "输入框标题", Value: "数量" }), "预览数量候选应展示详情并保留原条件。");

            var openSibling = viewModel.OpenWorkflowRelationCandidatesAsync("sibling");
            await ReplyAsync(openSibling, "beginCapture", window with
            { SnapshotId = snapshotId, Revision = 2, ScopeRootPath = [3], Nodes = [container, quantity, label] }, body =>
                Require(body.GetProperty("windowId").GetInt32() == 17 &&
                    body.GetProperty("rootPath").Deserialize<int[]>(json) is [3], "同级候选应读取所选数量框的父级分支。"),
                cleanCapture: true);
            Require(viewModel.WorkflowRelationCandidates is [{ Node.Text: "数量" }] && viewModel.CanUseWorkflowRelationCandidate &&
                viewModel.WorkflowRelationRows.Count == 0, "同级预览应单列数量标签，确认前不改关系条件。");

            var applySibling = viewModel.UseWorkflowRelationCandidateAsync();
            await ReplyAsync(applySibling, "resolveRelated", window with { MatchedCount = 1, EligibleCount = 1, Nodes = [quantity] }, body =>
            {
                Require(body.GetProperty("windowId").GetInt32() == 17 &&
                    body.GetProperty("selector").Deserialize<ElementSelector>(json) == new ElementSelector(ResourceId: "shared-editor") &&
                    body.GetProperty("relations").Deserialize<WorkflowRelation[]>(json) is [{ Kind: "sibling", Depth: 1 } relation] &&
                    relation.Selector == new ElementSelector(label.ResourceId, label.Text, label.ContentDescription, label.ClassName),
                    "添加同级锚点应保留原输入框条件，并使用标签的真实属性重新核验。");
            });
            Require(viewModel.CanApplyVerifiedWorkflowLocator && viewModel.WorkflowLocatorOutcome == "唯一匹配" &&
                viewModel.WorkflowPickedElement?.InputLabel == "数量", "重新核验应确认所选数量输入框的身份。");
            viewModel.ApplyVerifiedWorkflowLocator();
            Require(viewModel.IsAdvancedWorkflowLocatorApplied && !listener.Pending(), "确认唯一结果后不应向手机发送动作。");
        }
        finally
        {
            viewModel.Close();
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }

    async Task ReplyAsync(Task pending, string operation, ElementTree result, Action<JsonElement> check, bool cleanCapture = false)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var ping = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
        await ReplyElementPingAsync(stream, ping.RootElement, 2, token,
            supportsRelatedLocators: true, supportsLocatorCandidatePreview: true);
        using var request = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
        var body = request.RootElement;
        Require(body.GetProperty("operation").GetString() == operation, $"编辑核验预期发送 {operation}。");
        check(body);
        await WriteResultAsync(body, result);
        if (cleanCapture)
        {
            using var cleanup = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
            Require(cleanup.RootElement.GetProperty("operation").GetString() == "cancelCapture" &&
                cleanup.RootElement.GetProperty("snapshotId").GetString() == snapshotId, "完成关系采集后应释放原快照。");
            await WriteResultAsync(cleanup.RootElement, new { cancelled = true });
        }
        await pending.WaitAsync(token);
        Require(await reader.ReadLineAsync(token) == null && !listener.Pending(), "候选预览、关系采集和核验都应保持只读。");

        async Task WriteResultAsync(JsonElement request, object data)
        {
            string response = JsonSerializer.Serialize(new { requestId = request.GetProperty("requestId").GetString(), ok = true, result = data }, json);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), token);
        }
    }
}

static async Task CheckLocatorCandidatePreviewAsync(string directory, string portVariable)
{
    const string packageName = "com.example.test";
    const int windowId = 7;
    const int displayId = 1;
    const string snapshotId = "1234567890abcdef1234567890abcdef";
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string? previousPort = Environment.GetEnvironmentVariable(portVariable);
    Environment.SetEnvironmentVariable(portVariable, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = deadline.Token;
    try
    {
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        await using var services = new ApplicationServices(Path.Combine(directory, "locator-candidate-preview"), fakeAdb);
        var link = new DeviceLink("usb:WorkflowClickTestDevice", ConnectionKind.Wired);
        var selector = new ElementSelector(ResourceId: "editText");
        var step = new WorkflowStep("setText", ResourceId: "editText", Relations:
            [new WorkflowRelation("sibling", new ElementSelector(Text: "数量"))]);
        var nodes = Enumerable.Range(0, 25).Select(index => new ElementNode("editText", "", "", "android.widget.EditText",
            new ElementBounds(10, 10 + index * 20, 110, 28 + index * 20), true, true, false, false, true, Index: index)
        {
            Path = [index], InputLabel = $"字段 {index}", HintText = $"提示 {index}", VisibleToUser = true
        }).ToArray();
        var firstPage = new ElementTree(packageName, windowId, false, nodes[..12].ToList())
        {
            DisplayId = displayId, ScreenWidth = 1080, ScreenHeight = 2400, Rotation = 0,
            SupportsElementResolution = true, SupportsClickResolution = true, SupportsInputLabel = true,
            MatchedCount = nodes.Length, ClickableCount = nodes.Length, EligibleCount = nodes.Length,
            CandidateCount = nodes.Length, CandidateSnapshotId = snapshotId, NextCandidateCursor = 1
        };
        (string Operation, Func<bool, Task<ElementTree>> Resolve)[] resolutions =
        [
            ("resolveElement", preview => services.Elements.ResolveElementAsync(link, selector, "setText", token,
                (packageName, windowId), previewCandidates: preview)),
            ("resolveClick", preview => services.Elements.ResolveClickAsync(link, selector, null, false, token,
                (packageName, windowId), previewCandidates: preview)),
            ("resolveRelated", preview => services.Elements.ResolveRelatedAsync(link, step, token,
                (packageName, windowId), previewCandidates: preview))
        ];
        var initial = firstPage;
        foreach (var (operation, resolve) in resolutions)
        {
            var execution = resolve(false);
            await ReplyAsync(operation, firstPage with
            {
                Nodes = [], CandidateCount = null, CandidateSnapshotId = null, NextCandidateCursor = null
            }, body => Require(!body.TryGetProperty("previewCandidates", out var preview) ||
                preview.ValueKind is JsonValueKind.Null or JsonValueKind.False, "常规执行定位不应请求预览候选。"));
            Require(await execution.WaitAsync(token) is { CandidateCount: null, Nodes.Count: 0 },
                "未启用预览时应按既有精简结果处理多匹配。");

            var previewTask = resolve(true);
            await ReplyAsync(operation, firstPage, CheckPreview);
            initial = await previewTask.WaitAsync(token);
            Require(initial is { CandidateCount: 25, CandidateSnapshotId: snapshotId, NextCandidateCursor: 1, Nodes.Count: 12 } &&
                initial.Nodes[11] is { InputLabel: "字段 11", HintText: "提示 11", Editable: true },
                "候选第一页应保留分页元数据和完整节点属性。");
        }

        var middle = firstPage with { Nodes = nodes[12..24].ToList(), NextCandidateCursor = 2 };
        var tail = firstPage with { Nodes = [nodes[24]], NextCandidateCursor = null };
        foreach (var (cursor, page) in new[] { (1, middle), (2, tail) })
        {
            var reading = services.Elements.ReadLocatorCandidatesAsync(link, initial, cursor, token);
            await ReplyAsync("readLocatorCandidates", page, body => CheckPageRequest(body, cursor));
            var received = await reading.WaitAsync(token);
            Require(received.NextCandidateCursor == page.NextCandidateCursor &&
                received.Nodes.Select(node => node.Index).SequenceEqual(page.Nodes.Select(node => node.Index)),
                "候选页应保留对应节点的顺序，仅尾页结束分页。");
        }

        foreach (var invalid in new[] { middle with { WindowId = windowId + 1 }, middle with { DisplayId = displayId + 1 },
            middle with { CandidateSnapshotId = "abcdef1234567890abcdef1234567890" }, middle with { CandidateCount = 26 },
            middle with { NextCandidateCursor = null } })
        {
            var reading = services.Elements.ReadLocatorCandidatesAsync(link, initial, 1, token);
            await ReplyAsync("readLocatorCandidates", invalid, body => CheckPageRequest(body, 1));
            try { await reading.WaitAsync(token); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("候选分页应拒绝窗口、屏幕、快照编号、总数或游标不一致的结果。");
        }

        var two = services.Elements.ResolveElementAsync(link, selector, "setText", token,
            (packageName, windowId), previewCandidates: true);
        await ReplyAsync("resolveElement", firstPage with
        {
            MatchedCount = 2, ClickableCount = 2, EligibleCount = 2, CandidateCount = 2,
            CandidateSnapshotId = null, NextCandidateCursor = null, Nodes = nodes[..2].ToList()
        }, CheckPreview);
        Require(await two.WaitAsync(token) is { CandidateCount: 2, Nodes.Count: 2, NextCandidateCursor: null } && !listener.Pending(),
            "两项候选应一次性返回详情，并且无需继续读取或发送动作。");

        var partial = services.Elements.ResolveElementAsync(link, selector, "setText", token,
            (packageName, windowId), previewCandidates: true);
        await ReplyAsync("resolveElement", firstPage with
        {
            Truncated = true, CandidateCount = 0, CandidateSnapshotId = null, NextCandidateCursor = null, Nodes = []
        }, CheckPreview);
        Require(await partial.WaitAsync(token) is { Truncated: true, Nodes.Count: 0, NextCandidateCursor: null },
            "部分采集应保留截断状态，不能当作完整的零匹配结果。");
    }
    finally
    {
        Environment.SetEnvironmentVariable(portVariable, previousPort);
    }

    static void CheckPreview(JsonElement body) => Require(body.GetProperty("previewCandidates").GetBoolean() &&
        body.GetProperty("windowId").GetInt32() == windowId, "编辑核验应显式请求对应窗口的预览候选。");

    static void CheckPageRequest(JsonElement body, int cursor) => Require(
        body.GetProperty("snapshotId").GetString() == snapshotId && body.GetProperty("cursor").GetInt32() == cursor,
        "读取候选页应使用原快照编号和分页游标。");

    async Task ReplyAsync(string operation, ElementTree result, Action<JsonElement> check)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var ping = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
        await ReplyElementPingAsync(stream, ping.RootElement, 2, token,
            supportsRelatedLocators: true, supportsLocatorCandidatePreview: true);
        using var request = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
        var body = request.RootElement;
        Require(body.GetProperty("operation").GetString() == operation, $"候选预览预期发送 {operation}。");
        check(body);
        string response = JsonSerializer.Serialize(new { requestId = body.GetProperty("requestId").GetString(), ok = true, result }, json);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), token);
    }
}

static async Task<JsonDocument> ReadElementRequestAsync(NetworkStream stream, StreamReader reader, CancellationToken cancellationToken,
    bool requirePing = false)
{
    var request = JsonDocument.Parse((await reader.ReadLineAsync(cancellationToken))!);
    if (request.RootElement.GetProperty("operation").GetString() != "ping")
    {
        if (requirePing)
        {
            request.Dispose();
            throw new InvalidOperationException("首个元素请求应为版本协商。");
        }
        return request;
    }
    using (request)
        await ReplyElementPingAsync(stream, request.RootElement, 2, cancellationToken);
    return JsonDocument.Parse((await reader.ReadLineAsync(cancellationToken))!);
}

static async Task ReplyElementPingAsync(NetworkStream stream, JsonElement request, int protocolVersion, CancellationToken cancellationToken,
    bool supportsRelatedLocators = false, bool supportsKeyboardDismissal = false, bool supportsTargetReadiness = false,
    bool supportsLocatorCandidatePreview = false)
{
    Require(request.GetProperty("operation").GetString() == "ping", "连接元素服务时应先协商协议版本。");
    object result = supportsLocatorCandidatePreview
        ? new { protocolVersion, supportsRelatedLocators, supportsLocatorCandidatePreview }
        : supportsTargetReadiness
        ? new { protocolVersion, supportsRelatedLocators, supportsKeyboardDismissal, supportsTargetReadiness }
        : supportsKeyboardDismissal
        ? new { protocolVersion, supportsRelatedLocators, supportsKeyboardDismissal }
        : supportsRelatedLocators ? new { protocolVersion, supportsRelatedLocators } : new { protocolVersion };
    string response = JsonSerializer.Serialize(new
    {
        requestId = request.GetProperty("requestId").GetString(), ok = true, result
    });
    await stream.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), cancellationToken);
}

static async Task CheckWireGuardProcessCancellationAsync()
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var cancellation = new CancellationTokenSource();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var waitingForAuthorization = WireGuardService.WaitForElevatedProcessAsync(() =>
    {
        entered.SetResult();
        try
        {
            release.Task.GetAwaiter().GetResult();
            throw new System.ComponentModel.Win32Exception(1223);
        }
        finally { returned.SetResult(); }
    }, cancellation.Token);
    try
    {
        await entered.Task.WaitAsync(deadline.Token);
        cancellation.Cancel();
        await RequireCancelledAsync(waitingForAuthorization, cancellation.Token);
        Require(!returned.Task.IsCompleted, "取消向导不能等待尚未返回的 Windows 授权调用。");
    }
    finally { release.TrySetResult(); }
    await returned.Task.WaitAsync(deadline.Token);

    using var processWait = new CancellationTokenSource();
    var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var waitingForExit = WireGuardService.WaitForElevatedProcessAsync(() =>
    {
        var process = System.Diagnostics.Process.GetCurrentProcess();
        launched.SetResult();
        return process;
    }, processWait.Token);
    await launched.Task.WaitAsync(deadline.Token);
    processWait.Cancel();
    await RequireCancelledAsync(waitingForExit, processWait.Token);

    try
    {
        await WireGuardService.WaitForElevatedProcessAsync(
            () => throw new System.ComponentModel.Win32Exception(1223), deadline.Token);
        throw new Exception("应明确报告 Windows 管理员授权取消。");
    }
    catch (InvalidOperationException error)
    {
        Require(error.Message == "管理员授权已取消。", "管理员授权取消应显示可理解的提示。");
    }

    async Task RequireCancelledAsync(Task<int> operation, CancellationToken expectedToken)
    {
        try
        {
            await operation.WaitAsync(deadline.Token);
            throw new Exception("未能取消等待中的 WireGuard 操作。");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == expectedToken) { }
    }
}

static async Task CheckApiRuntimeSettingsAsync(string directory)
{
    var defaults = JsonSerializer.Deserialize<ApiServerSettings>("""{"listenAddress":"127.0.0.1","httpPort":8765}""",
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    Require(defaults is { RequestConcurrency: 32, UploadConcurrency: 2, InstantStreamConcurrency: 8,
        MaxJsonBodyKiB: 64, RequestHeadersTimeoutSeconds: 15, KeepAliveTimeoutSeconds: 60,
        CallbackConnectTimeoutSeconds: 5, CallbackTimeoutSeconds: 12, CallbackConcurrency: 4,
        CallbackResponseKiB: 16, CallbackQueueLimit: 4000, RequestLogLimit: 2000, CallbackLogLimit: 4000, LogContentKiB: 16 },
        "旧 API 配置应使用原有运行参数作为默认值。");
    try
    {
        ApiHost.ValidateSettings(defaults with { CallbackConnectTimeoutSeconds = 20, CallbackTimeoutSeconds = 3 });
        throw new Exception("回调总超时不得小于连接超时。");
    }
    catch (ArgumentException) { }
    Require(!ApiHost.ListenerSettingsChanged(defaults, defaults with { RequestConcurrency = 2, MaxJsonBodyKiB = 1 }) &&
        ApiHost.ListenerSettingsChanged(defaults, defaults with { RequestHeadersTimeoutSeconds = 20 }),
        "只有监听相关设置应要求重新启动监听。");

    var binding = WireGuardApiBinding.Capture(defaults, "10.77.0.2", DateTimeOffset.UtcNow);
    var applied = defaults with
    {
        Enabled = true, ListenAddress = "10.77.0.2", HttpPort = null,
        HttpsPort = 8766, RequestConcurrency = 7, WireGuardBinding = binding
    };
    var rebound = WireGuardApiBinding.Capture(applied, "10.77.0.6", DateTimeOffset.UtcNow);
    Require(rebound.Restore(applied) is { ListenAddress: "127.0.0.1", HttpPort: 8765, HttpsPort: null,
        Enabled: false, RequestConcurrency: 7, WireGuardBinding: null },
        "恢复 WireGuard 监听应使用原配置，并保留后续修改的基础配置。");
    var profile = new WireGuardProfile("vpn.example.com:51820", "10.77.0.2", "10.77.0.1",
        Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray()))
    {
        LocalPublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())
    };
    Require(WireGuardService.ValidateProfile(profile, true) == profile &&
        WireGuardService.BuildCloudPeer(profile).Contains("AllowedIPs = 10.77.0.2/32", StringComparison.Ordinal) &&
        WireGuardService.BuildCloudSetup(profile).Contains("Address = 10.77.0.1/30", StringComparison.Ordinal),
        "云端模板应只路由桌面隧道地址，并将云端私钥留在服务器。");
    WireGuardService.ValidateRemoteEndpoint(profile);
    Require(WireGuardService.ValidateProfile(profile with { Endpoint = "VPN.Example.com:51820" }, true) == profile,
        "域名大小写变化不应触发隧道配置冲突。");
    var draft = profile with { CloudPublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)3, 32).ToArray()) };
    string conflict = WireGuardService.DescribeProfileConflict(profile, draft);
    Require(conflict.Contains("Windows 端配置冲突", StringComparison.Ordinal) &&
        conflict.Contains("云服务器公钥", StringComparison.Ordinal) &&
        conflict.Contains("尚未用于握手", StringComparison.Ordinal) &&
        !conflict.Contains("Windows 公钥", StringComparison.Ordinal) &&
        !conflict.Contains(draft.CloudPublicKey, StringComparison.Ordinal),
        "本机配置冲突应显示实际差异字段，并说明新配置尚未用于握手。");
    foreach (string endpoint in new[] { "10.77.0.2:51820", "10.77.0.1:51820", "127.0.0.1:51820", "localhost:51820" })
    {
        var previousProfile = WireGuardService.ValidateProfile(profile with { Endpoint = endpoint }, true);
        try
        {
            WireGuardService.ValidateRemoteEndpoint(previousProfile);
            throw new Exception("本机和隧道地址不能作为新的云服务器端点。");
        }
        catch (InvalidOperationException error)
        {
            Require(error.Message.Contains("公网 IP 或域名", StringComparison.Ordinal), "应提示云服务器端点的正确填法。");
        }
    }
    try
    {
        WireGuardService.BuildCloudSetup(profile with { Endpoint = "vpn.example.com:51820\nPostUp = script" });
        throw new Exception("云端地址中不得包含额外配置行。");
    }
    catch (InvalidOperationException) { }

    string isolated = Path.Combine(directory, "api-runtime-settings");
    await using var services = new ApplicationServices(isolated, Path.Combine(isolated, "missing-adb.exe"));
    var api = services.Api;
    var key = api.Store.CreateKey("运行参数验收");
    api.Store.SaveKey(key.Key.Id, key.Key.Policy with
    {
        Enabled = true, Permissions = ApiPermission.GetHealth | ApiPermission.CreateInstallTask
    });
    using var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();
    var settings = defaults with
    {
        Enabled = true, HttpPort = port, RequestConcurrency = 1,
        JavaPath = Path.Combine(isolated, "missing-java.exe"),
        AndroidBuildToolsPath = Path.Combine(isolated, "missing-build-tools")
    };
    await api.ApplySettingsAsync(settings);
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
    {
        BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10)
    };
    client.DefaultRequestHeaders.Authorization = new("Bearer", key.Secret);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using (var socket = new TcpClient())
    {
        await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        using var stream = socket.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        string headers = $"POST /api/v3/apk-install-tasks HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n" +
            $"Authorization: Bearer {key.Secret}\r\nIdempotency-Key: held-runtime-test\r\n" +
            "Content-Type: application/json\r\nContent-Length: 2\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), deadline.Token);
        Require((await reader.ReadLineAsync(deadline.Token))?.StartsWith("HTTP/1.1 100", StringComparison.Ordinal) == true,
            "测试请求必须先占用名额并等待读取请求体。");
        await reader.ReadLineAsync(deadline.Token);
        Require(await HealthAsync() == HttpStatusCode.TooManyRequests, "实际服务应遵守保存的请求并发额度。");
        await api.ApplySettingsAsync(settings with { RequestConcurrency = 2 });
        Require(await HealthAsync() == HttpStatusCode.OK, "提高请求额度应对当前监听即时生效。");
        await api.ApplySettingsAsync(settings with { MaxJsonBodyKiB = 1 });
        Require(await HealthAsync() == HttpStatusCode.TooManyRequests, "降低额度后，新请求应等待已有请求释放名额。");
        await stream.WriteAsync("{}"u8.ToArray(), deadline.Token);
        Require((await reader.ReadLineAsync(deadline.Token))?.StartsWith("HTTP/1.1 400", StringComparison.Ordinal) == true,
            "热更新应保留正在处理的连接。");
        await reader.ReadToEndAsync(deadline.Token);
    }
    HttpStatusCode idleStatus;
    while ((idleStatus = await HealthAsync()) == HttpStatusCode.TooManyRequests)
        await Task.Delay(20, deadline.Token);
    Require(idleStatus == HttpStatusCode.OK && api.Store.LoadSettings().MaxJsonBodyKiB == 1,
        "请求结束后应释放额度，运行配置应已持久化。");
    await api.ApplySettingsAsync(settings with { RequestConcurrency = 2, MaxJsonBodyKiB = 1 });
    using (var oversized = new HttpRequestMessage(HttpMethod.Post, "/api/v3/apk-install-tasks")
    {
        Content = new StringContent("{}" + new string(' ', 2048), Encoding.UTF8, "application/json")
    })
    {
        oversized.Headers.Add("Idempotency-Key", "runtime-size-test");
        using var response = await client.SendAsync(oversized, deadline.Token);
        Require(response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"新 JSON 上限应在同一 API 监听上拦截超限请求，实际返回 {(int)response.StatusCode}。");
    }

    var store = new ApiStore(new LocalDatabase(Path.Combine(directory, "runtime-log-limits.db")));
    var logSettings = defaults with { RequestLogLimit = 4, CallbackLogLimit = 3, CallbackQueueLimit = 3 };
    store.SaveSettings(logSettings);
    var now = DateTimeOffset.UtcNow;
    for (int index = 0; index < 4; index++)
        store.AddRequestLog(new($"request-{index}", now, null, null, null, "127.0.0.1", "GET", "/api/v3/health", 200, 0, null, null));
    for (int index = 0; index < 3; index++)
        store.AddCallbackLog(Callback($"completed-{index}", "delivered"));
    Require(Queue("pending-1") && Queue("pending-2"), "队列中应有两个等待投递的回调。");
    var lower = logSettings with { RequestLogLimit = 2, CallbackLogLimit = 1, CallbackQueueLimit = 1 };
    Require(store.GetLogTrimCounts(lower) == (2, 2), "清理预览应排除待投递的回调。");
    store.SaveSettings(lower);
    Require(store.ListRequestLogs().Select(log => log.Id).SequenceEqual(["request-3", "request-2"]) &&
        store.ListCallbackLogs("completed-2").Count == 1 && store.ListCallbackLogs("completed-0").Count == 0,
        "容量调整应只裁剪最早超过保留上限的历史。");
    Require(!Queue("pending-3") && store.ListCallbackLogs("pending-1").Single().Status == "queued" &&
        store.ListCallbackLogs("pending-2").Single().Status == "queued" &&
        store.ListCallbackLogs("pending-3").Single().Status == "skipped",
        "降低队列上限应停止新增投递并保留已排队的回调。");

    async Task<HttpStatusCode> HealthAsync()
    {
        using var response = await client.GetAsync("/api/v3/health", deadline.Token);
        return response.StatusCode;
    }

    ApiCallbackLog Callback(string id, string status) =>
        new(id, now, "https://callback.example.com/result", 1, status, null, "{}", null, id);

    bool Queue(string id)
    {
        using var connection = new LocalDatabase(Path.Combine(directory, "runtime-log-limits.db")).Open();
        using var transaction = connection.BeginTransaction();
        bool queued = store.QueueCallback(connection, transaction, Callback(id, "queued"));
        transaction.Commit();
        return queued;
    }
}

static async Task CheckApiAccessAndAuditAsync(string directory)
{
    string isolated = Path.Combine(directory, "api");
    await using var services = new ApplicationServices(isolated, Path.Combine(isolated, "missing-adb.exe"));
    var api = services.Api;
    Require(!api.Store.LoadSettings().Enabled && !api.IsRunning, "API 服务应默认停用。");
    var issued = api.Store.CreateKey("隔离验收");
    Require(!issued.Key.IsActive && !issued.Key.Policy.HttpsOnly &&
        api.Store.Authenticate(issued.Secret)?.Id == issued.Key.Id, "新密钥应鉴别身份但保持停用。");

    using var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();
    var settings = api.Store.LoadSettings() with
    {
        Enabled = true,
        HttpPort = port,
        EnabledAdbCommands = ["install"],
        JavaPath = Path.Combine(isolated, "missing-java.exe"),
        AndroidBuildToolsPath = Path.Combine(isolated, "missing-build-tools")
    };
    await api.ApplySettingsAsync(settings);
    using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri($"http://127.0.0.1:{port}"),
        Timeout = TimeSpan.FromSeconds(10)
    };

    var denied = await SendAsync("/api/v3/health");
    Require(denied.Status == HttpStatusCode.Unauthorized, "未启用密钥不应通过鉴权。");
    var enabled = issued.Key.Policy with { Enabled = true };
    api.Store.SaveKey(issued.Key.Id, enabled);
    Require((await SendAsync("/api/v3/health")).Status == HttpStatusCode.Forbidden,
        "服务状态端点应有独立权限。");
    (HttpMethod Method, string Path)[] retiredEndpoints =
    [
        (HttpMethod.Get, "/api/v1/health"),
        (HttpMethod.Get, "/api/v2/health"), (HttpMethod.Get, "/api/v2/devices"),
        (HttpMethod.Get, "/api/v2/apks"), (HttpMethod.Post, "/api/v2/apks"),
        (HttpMethod.Get, "/api/v2/apks/sample"),
        (HttpMethod.Get, "/api/v2/apk-install-tasks"), (HttpMethod.Post, "/api/v2/apk-install-tasks"),
        (HttpMethod.Get, "/api/v2/apk-install-tasks/sample"), (HttpMethod.Get, "/api/v2/apk-install-tasks/sample/results"),
        (HttpMethod.Post, "/api/v2/apk-install-tasks/sample/cancel"),
        (HttpMethod.Post, "/api/v2/apk-install-tasks/sample/devices/device/verify"),
        (HttpMethod.Get, "/api/v2/adb/actions"), (HttpMethod.Get, "/api/v2/adb/tasks/sample"),
        (HttpMethod.Post, "/api/v2/adb/tasks"), (HttpMethod.Post, "/api/v2/adb/instant")
    ];
    foreach (var (method, path) in retiredEndpoints)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Authorization", $"Bearer {issued.Secret}");
        using var response = await client.SendAsync(request);
        Require(response.StatusCode == HttpStatusCode.NotFound && !response.Headers.Contains("X-Request-Id"),
            $"移除的 {method} {path} 应直接返回 404。");
    }
    var readDenied = await SendAsync("/api/v3/devices");
    Require(readDenied.Status == HttpStatusCode.Forbidden, "缺少查询权限的密钥不应列出设备。");

    services.Devices.Save(new DeviceEntry("api-device", "授权设备", "测试分组", "usb:isolated-alpha", null));
    services.Devices.Save(new DeviceEntry("other-device", "隔离设备", "另一个分组", "usb:isolated-beta", null));
    var limited = enabled with
    {
        Permissions = ApiPermission.GetHealth | ApiPermission.ListDevices | ApiPermission.CreateInstallTask,
        DeviceGroups = ["测试分组"]
    };
    api.Store.SaveKey(issued.Key.Id, limited with { HttpsOnly = true });
    var spoofed = await SendAsync("/api/v3/health", forwarded: true);
    Require(spoofed.Status == HttpStatusCode.Forbidden && spoofed.Body.Contains("HTTPS_REQUIRED", StringComparison.Ordinal),
        "未经配置的代理头不能绕过 HTTPS 限制。");

    await api.ApplySettingsAsync(settings with { TrustedProxyAddress = "127.0.0.1" });
    var allowed = await SendAsync("/api/v3/devices?group=" + Uri.EscapeDataString("测试分组"), forwarded: true);
    using (var json = JsonDocument.Parse(allowed.Body))
        Require(allowed.Status == HttpStatusCode.OK &&
            json.RootElement.GetProperty("devices").EnumerateArray().Select(device => device.GetProperty("deviceId").GetString())
                .SequenceEqual(["api-device"]), "受信网关请求应该通过 HTTPS 检查，且仅可见授权设备。");

    var noApk = await SendAsync("/api/v3/apk-install-tasks", forwarded: true, body: """
        {"deviceIds":["api-device"],"apkId":"missing-apk","mode":"install-only"}
        """);
    Require(noApk.Status == HttpStatusCode.NotFound, "批次只能引用实际通过审核的 APK。");
    await CheckApiKeyScopesAsync(services, client);

    await WaitForAuditAsync(allowed.RequestId);
    await WaitForAuditAsync(noApk.RequestId);
    var logs = api.Store.ListRequestLogs(keyId: issued.Key.Id, clientIp: "203.0.113.42");
    var getLog = logs.Single(log => log.Id == allowed.RequestId);
    using var getParameters = JsonDocument.Parse(getLog.RequestJson!);
    Require(getParameters.RootElement.GetProperty("group").GetString() == "测试分组" &&
        getLog.ResponseJson?.Contains("api-device", StringComparison.Ordinal) == true,
        "访问日志应保存受信来源 IP、请求参数和响应。");
    Require(logs.Any(log => log.Id == noApk.RequestId && log.RequestJson?.Contains("missing-apk", StringComparison.Ordinal) == true),
        "业务拒绝也应留下请求审计。");
    Require(!JsonSerializer.Serialize(api.Store.ListRequestLogs()).Contains(issued.Secret, StringComparison.Ordinal),
        "日志中不能包含 API Key 明文。");

    api.Store.SaveKey(issued.Key.Id, limited with
    {
        CallbackUrl = "https://callback.example.com/install",
        HttpsOnly = true
    });
    var callbackDatabase = new LocalDatabase(Path.Combine(directory, "callback-test.db"));
    var callbackStore = new ApiStore(callbackDatabase);
    callbackStore.SaveSettings(new() { Enabled = true });
    var callbackKey = callbackStore.CreateKey("回调重启测试");
    callbackStore.SaveKey(callbackKey.Key.Id, callbackKey.Key.Policy with
    {
        Enabled = true,
        CallbackUrl = "https://callback.example.com/install"
    });
    const string callbackBatch = "callback-batch";
    const string interruptedBatch = "interrupted-batch";
    var callbackHandler = new TestCallbackHandler(callbackKey.CallbackSecret);
    await using (var fakeCallback = new ApiCallbackDispatcher(callbackStore, callbackHandler))
    {
        using (var connection = callbackDatabase.Open())
        using (var transaction = connection.BeginTransaction())
        {
            var counts = new ApiBatchCounts(1, 0, 0, 1, 0, 0, 0, 0);
            Require(fakeCallback.Queue(connection, transaction, callbackKey.Key.Id, allowed.RequestId, callbackBatch,
                ApiCallbackDispatcher.InstallEvent, "succeeded", counts), "安装批次应登记回调。");
            Require(!fakeCallback.Queue(connection, transaction, callbackKey.Key.Id, allowed.RequestId, callbackBatch,
                ApiCallbackDispatcher.InstallEvent, "succeeded", counts), "相同批次不能重复登记回调。");
            transaction.Commit();
        }
        callbackStore.AddCallbackLog(new("interrupted-request", DateTimeOffset.UtcNow, "https://callback.example.com/install",
            1, "sending", null, null, null, interruptedBatch));
        fakeCallback.Start();
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (callbackStore.ListCallbackLogs(allowed.RequestId, callbackBatch).Single().Status != "delivered")
            await Task.Delay(20, wait.Token);
    }
    var callback = callbackStore.ListCallbackLogs(allowed.RequestId, callbackBatch).Single();
    using var callbackResponse = JsonDocument.Parse(callback.ResponseJson!);
    Require(callback.Status == "delivered" && callback.ResponseStatus == 200 &&
        callback.RequestJson!.Contains("installation.batch.completed", StringComparison.Ordinal) &&
        callbackResponse.RootElement.GetProperty("authorization").GetString() == "已脱敏" &&
        !callback.ResponseJson!.Contains("hidden-test", StringComparison.Ordinal),
        "签名回调应只登记一次，并保存脱敏后的参数和回执。");
    Require(callbackHandler.Deliveries.GetValueOrDefault(callbackBatch) == 1 &&
        callbackStore.ListCallbackLogs("interrupted-request", interruptedBatch).Single().Status == "unconfirmed" &&
        !callbackHandler.Deliveries.ContainsKey(interruptedBatch), "启动后应发送待投递回调，未取得回执的回调不应重发。");
    var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int started = 0;
    var slowHandler = new TestCallbackHandler(callbackKey.CallbackSecret)
    {
        BeforeResponse = token =>
        {
            if (Interlocked.Increment(ref started) == 4)
                blocked.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    };
    // 只用一个正在运行的调度器领用同一数据库的待投递记录。
    await using (var slowDispatcher = new ApiCallbackDispatcher(callbackStore, slowHandler))
    {
        using (var connection = callbackDatabase.Open())
        using (var transaction = connection.BeginTransaction())
        {
            for (int index = 0; index < 6; index++)
                Require(slowDispatcher.Queue(connection, transaction, callbackKey.Key.Id, $"slow-request-{index}", $"slow-task-{index}",
                    "adb.task.completed", "succeeded", new(1, 0, 0, 1, 0, 0, 0, 0)), "慢回调应能持久排队。");
            transaction.Commit();
        }
        slowDispatcher.Start();
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
    Require(started == 4 && callbackStore.ListCallbackLogs("slow-request-0").Single().Status == "unconfirmed" &&
        callbackStore.ListCallbackLogs("slow-request-5").Single().Status == "queued",
        "回调并发应有界，关闭时应取消未取得回执的发送并保留尚未领用的记录。");
    Require(!ApiCallbackDispatcher.IsPublicAddress(IPAddress.Parse("::ffff:127.0.0.1")) &&
        !ApiCallbackDispatcher.IsPublicAddress(IPAddress.Parse("169.254.169.254")), "回调禁止访问本机和链路本地地址。");

    api.Store.SaveKey(issued.Key.Id, enabled with { Permissions = ApiPermission.GetHealth | ApiPermission.UploadApk });
    using (var retired = new HttpRequestMessage(HttpMethod.Post, "/api/v3/apk-components")
        { Headers = { Authorization = new("Bearer", issued.Secret) } })
    using (var removed = await client.SendAsync(retired))
        Require(removed.StatusCode == HttpStatusCode.NotFound, "旧组件上传路由应已移除。");
    var uploadSettings = api.Store.LoadSettings();
    Require(uploadSettings.MaxApkSizeMiB == 256, "旧配置应默认允许上传 256 MiB。");
    await api.ApplySettingsAsync(uploadSettings with { MaxApkSizeMiB = 1 });
    var oversizedRequest = await UploadAsync(2 * 1024 * 1024);
    Require(oversizedRequest.Status == HttpStatusCode.RequestEntityTooLarge && oversizedRequest.Code == "APK_TOO_LARGE",
        "已声明大小的超限上传应返回结构化 413。");
    using (var connection = new TcpClient())
    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
    {
        await connection.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        var stream = connection.GetStream();
        var headers = Encoding.ASCII.GetBytes($"POST /api/v3/apks HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n" +
            $"Authorization: Bearer {issued.Secret}\r\nContent-Type: multipart/form-data; boundary=apk\r\n" +
            "Content-Length: 65536\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, deadline.Token);
        using var response = new StreamReader(stream, Encoding.ASCII);
        Require((await response.ReadLineAsync(deadline.Token))?.StartsWith("HTTP/1.1 503", StringComparison.Ordinal) == true,
            "工具未就绪时应在读取上传内容前返回 503。");
    }
    await api.ApplySettingsAsync(uploadSettings with { MaxApkSizeMiB = 2 });
    var withinLimit = await UploadAsync(2 * 1024 * 1024);
    Require(withinLimit.Status == HttpStatusCode.ServiceUnavailable && withinLimit.Code == "APK_TOOLS_UNAVAILABLE",
        "提高上限后，同一大小的 APK 应返回环境未就绪。");
    Require(!api.HasAcceptedApkSdkLicense, "新数据目录不应自动接受 Android SDK 许可。");
    api.AcceptApkSdkLicense();
    Require(api.HasAcceptedApkSdkLicense &&
        new LocalDatabase(Path.Combine(isolated, "console.db")).LoadApkSdkLicenseVersion() == ApkToolchain.SdkLicenseVersion,
        "SDK 许可确认应持久化且独立于 API 监听配置。");
    using (var certificate = ApiCertificates.CreateServerCertificate("mirror.qa.example"))
    {
        Require(certificate.HasPrivateKey &&
            certificate.MatchesHostname("localhost", allowCommonName: false) &&
            certificate.MatchesHostname("127.0.0.1", allowCommonName: false) &&
            certificate.MatchesHostname("mirror.qa.example", allowCommonName: false) &&
            !certificate.MatchesHostname("elsewhere.qa.example", allowCommonName: false),
            "生成证书应包含本机与指定访问名，并拒绝未登记的主机。");
    }
    try
    {
        await api.ApplySettingsAsync(api.Store.LoadSettings() with { HttpsPort = checked(port == 65_535 ? port - 1 : port + 1),
            CertificateThumbprint = new string('0', 40), CertificateHost = "mirror.qa.example" });
        throw new Exception("不存在的证书不应应用到 HTTPS。");
    }
    catch (InvalidOperationException)
    {
        Require(api.IsRunning && api.Store.LoadSettings().HttpsPort == null &&
            (await SendAsync("/api/v3/health")).Status == HttpStatusCode.OK,
            "证书配置失败时应保持原监听和已保存设置。");
    }
    using var exported = new MemoryStream();
    ApiOpenApi.Export(exported, api.Store.LoadSettings());
    exported.Position = 0;
    using var specification = JsonDocument.Parse(exported);
    var uploadPaths = specification.RootElement.GetProperty("paths");
    Require(uploadPaths.EnumerateObject().All(path => path.Name.StartsWith("/api/v3/", StringComparison.Ordinal)),
        "OpenAPI 应只公布 v3 路径。");
    var scopeIds = uploadPaths.EnumerateObject().SelectMany(path => path.Value.EnumerateObject())
        .Select(method => method.Value.GetProperty("operationId").GetString()).ToArray();
    Require(scopeIds.Length == scopeIds.Distinct(StringComparer.Ordinal).Count() &&
        scopeIds.Length == Enum.GetValues<ApiPermission>().Length - 1 &&
        scopeIds.All(id => Enum.TryParse(id, ignoreCase: true, out ApiPermission scope) && scope != ApiPermission.None && Enum.IsDefined(scope)),
        "OpenAPI 操作应与 API 的独立授权项一一对应。");
    Require(!uploadPaths.TryGetProperty("/api/v3/apk-components", out _) &&
        uploadPaths.GetProperty("/api/v3/app-uninstall-tasks/{taskId}").GetProperty("get").GetProperty("operationId")
            .GetString()?.Equals(nameof(ApiPermission.GetUninstallTask), StringComparison.OrdinalIgnoreCase) == true,
        "OpenAPI 应只保留统一上传并提供专用卸载结果接口。");
    var uploadSpec = uploadPaths.GetProperty("/api/v3/apks").GetProperty("post");
    var uploadFileSpec = uploadSpec.GetProperty("requestBody").GetProperty("content").GetProperty("multipart/form-data")
        .GetProperty("schema").GetProperty("properties").GetProperty("file");
    Require(uploadFileSpec.GetProperty("x-max-file-size-bytes").GetInt64() == 2L * 1024 * 1024,
        "OpenAPI 应导出已保存的实际上传上限。");
    var reuseResponse = uploadSpec.GetProperty("responses").GetProperty("200");
    var reuseContent = reuseResponse.GetProperty("content").GetProperty("application/json");
    Require(reuseResponse.GetProperty("headers").TryGetProperty("Location", out _) &&
        reuseContent.GetProperty("example").GetProperty("alreadyUploaded").GetBoolean() &&
        !reuseContent.GetProperty("schema").GetProperty("allOf")[1].GetProperty("properties").TryGetProperty("sizeBytes", out _),
        "重复上传的 OpenAPI 响应应指向原 APK，并允许返回超过当前上传上限的历史文件。");

    api.Store.SaveKey(issued.Key.Id, limited with { Enabled = false });
    Require((await SendAsync("/api/v3/health", forwarded: true)).Status == HttpStatusCode.Unauthorized,
        "停用密钥应立即拒绝后续访问。");
    await api.ApplySettingsAsync(api.Store.LoadSettings() with { Enabled = false });
    Require(!api.IsRunning, "停用 API 服务应关闭监听。");

    async Task<(HttpStatusCode Status, string? Code)> UploadAsync(int size)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v3/apks");
        request.Headers.Add("Authorization", $"Bearer {issued.Secret}");
        request.Headers.ExpectContinue = true;
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(new byte[size]), "file", "upload-limit-test.apk");
        request.Content = form;
        using var response = await client.SendAsync(request);
        var requestId = response.Headers.GetValues("X-Request-Id").Single();
        await WaitForAuditAsync(requestId);
        using var audit = JsonDocument.Parse(api.Store.FindRequestLog(requestId)!.RequestJson!);
        Require(audit.RootElement.GetProperty("maxApkSizeMiB").GetInt32() == api.Store.LoadSettings().MaxApkSizeMiB,
            "上传审计应记录当前请求所用的上限。");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, body.RootElement.GetProperty("code").GetString());
    }

    async Task<(HttpStatusCode Status, string RequestId, string Body)> SendAsync(string path, bool forwarded = false, string? body = null)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Add("Authorization", $"Bearer {issued.Secret}");
        if (forwarded)
        {
            request.Headers.Add("X-Forwarded-For", "203.0.113.42");
            request.Headers.Add("X-Forwarded-Proto", "https");
        }
        if (body != null)
        {
            request.Headers.Add("Idempotency-Key", "inspect-1");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, response.Headers.GetValues("X-Request-Id").Single(), text);
    }

    async Task WaitForAuditAsync(string requestId)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (api.Store.FindRequestLog(requestId) != null)
                return;
            await Task.Delay(20);
        }
        throw new Exception("请求未写入审计日志。");
    }
}

static async Task CheckApkVersionDeduplicationAsync(string directory)
{
    string isolated = Path.Combine(directory, "apk-version");
    await using var services = new ApplicationServices(isolated, Path.Combine(isolated, "missing-adb.exe"));
    var store = services.Api.Store;
    var first = store.CreateKey("历史上传密钥").Key;
    var second = store.CreateKey("重复上传密钥").Key;
    store.SaveKey(first.Id, first.Policy with { Enabled = true, Permissions = ApiPermission.UploadApk });
    store.SaveKey(second.Id, second.Policy with { Enabled = true, Permissions = ApiPermission.UploadApk });

    var artifacts = new ApkArtifactService(services.Database, store.LoadSettings);
    const string packageName = "org.example.version";
    string signerA = new('A', 64);
    string signerB = new('B', 64);
    using var historical = Stage("历史 APK", 17, [signerA, signerB]);
    var original = historical.Summary;
    await artifacts.StoreAsync(historical, CancellationToken.None);
    using (var connection = services.Database.Open())
    using (var command = connection.CreateCommand())
    {
        command.CommandText = "INSERT INTO api_install_apks (id,caller_id,sha256,value) VALUES($id,$caller,$sha,$value)";
        command.Parameters.AddWithValue("$id", original.ApkId);
        command.Parameters.AddWithValue("$caller", first.Id);
        command.Parameters.AddWithValue("$sha", original.Sha256);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(original, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        command.ExecuteNonQuery();
    }

    using var repacked = Stage("重新打包的字节", 17, [signerB, signerA], "替代显示版本");
    var reused = await CommitAsync(second, repacked);
    Require(reused.AlreadyUploaded && reused.Apk.ApkId == original.ApkId && reused.Apk.Sha256 == original.Sha256 &&
        reused.Apk.VersionName == original.VersionName && !File.Exists(FinalPath(repacked.Summary)),
        "相同包名、版本代码及完整签名集合应跨密钥复用历史记录，版本显示名、签名顺序及文件字节不得影响判断。");

    using var nextA = Stage("下一个版本 A", 18, [signerA, signerB]);
    using var nextB = Stage("下一个版本 B", 18, [signerA, signerB]);
    var concurrent = await Task.WhenAll(Task.Run(() => CommitAsync(first, nextA)), Task.Run(() => CommitAsync(second, nextB)));
    var created = concurrent.Single(item => !item.AlreadyUploaded);
    Require(created.Apk.ApkId != original.ApkId && concurrent.All(item => item.Apk.ApkId == created.Apk.ApkId) &&
        File.Exists(FinalPath(nextA.Summary)) != File.Exists(FinalPath(nextB.Summary)),
        "新版本的并发上传应只登记和保存一个 APK，重复请求返回同一编号。");

    using var oneSigner = Stage("单签名的字节", 17, [signerA]);
    Require(!(await CommitAsync(first, oneSigner)).AlreadyUploaded, "完整签名集合不同的 APK 应分开登记。");
    using var otherApp = Stage("不同包名的字节", 17, [signerA, signerB], package: "org.example.other");
    Require(!(await CommitAsync(first, otherApp)).AlreadyUploaded, "不同包名的 APK 应分开登记。");

    using var split = Stage("拆分组件的字节", 17, [signerA, signerB], splitName: "config.qa");
    try
    {
        await CommitAsync(first, split);
        throw new InvalidOperationException("普通上传权限不能上传拆分组件。");
    }
    catch (ApiRequestException error) when (error.StatusCode == 422) { }
    store.SaveKey(first.Id, store.FindKey(first.Id)!.Policy with { AllowSplitApkUpload = true });
    var uploadedSplit = await CommitAsync(first, split);
    Require(!uploadedSplit.AlreadyUploaded && uploadedSplit.Apk.SplitName == "config.qa",
        "统一上传应按密钥范围保留拆分 APK，且不能与同版本独立 APK 合并。");
    using var splitRetry = Stage("重复组件的字节", 17, [signerB, signerA], splitName: "config.qa");
    var reusedSplit = await CommitAsync(first, splitRetry);
    Require(reusedSplit.AlreadyUploaded && reusedSplit.Apk.ApkId == uploadedSplit.Apk.ApkId, "同一拆分组件应复用原 APK ID。");
    try
    {
        await CommitAsync(second, splitRetry);
        throw new InvalidOperationException("已有拆分组件不能绕过上传范围限制。");
    }
    catch (ApiRequestException error) when (error.StatusCode == 422) { }

    store.SaveKey(second.Id, store.FindKey(second.Id)!.Policy with { Permissions = ApiPermission.ListApks });
    using var forbidden = Stage("缺少上传授权的 APK", 17, [signerA, signerB]);
    try
    {
        await CommitAsync(second, forbidden);
        throw new InvalidOperationException("重复上传不能绕过独立的上传权限。");
    }
    catch (ApiRequestException error) when (error.StatusCode == 403) { }

    using var queryConnection = services.Database.Open();
    using var query = queryConnection.CreateCommand();
    query.CommandText = "SELECT COUNT(*) FROM api_install_apks";
    Require((long)query.ExecuteScalar()! == 5, "同版本、同类型上传不应增加 APK 记录。");

    Task<(ApiApkSummary Apk, bool AlreadyUploaded)> CommitAsync(ApiKeyInfo key, ApkArtifactService.StagedApk staged) =>
        services.Api.Batches.CommitUploadAsync(key, staged, CancellationToken.None);

    ApkArtifactService.StagedApk Stage(string contents, long versionCode, string[] signers,
        string versionName = "1.0", string package = packageName, string? splitName = null)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(contents);
        string path = artifacts.CreateTemporaryPath();
        File.WriteAllBytes(path, bytes);
        return new(path, new ApiApkSummary(Guid.NewGuid().ToString("N"), "release.apk", package, versionCode, versionName,
            Convert.ToHexString(SHA256.HashData(bytes)), signers, bytes.LongLength, DateTimeOffset.UtcNow) { SplitName = splitName });
    }

    string FinalPath(ApiApkSummary apk) => Path.Combine(isolated, "api-apks", apk.Sha256.ToLowerInvariant() + ".apk");
}

static async Task CheckLocalDataMaintenanceAsync(string directory)
{
    string isolated = Path.Combine(directory, "local-data");
    string adb = Path.Combine(directory, "missing-adb.exe");
    string apkDirectory = Path.Combine(isolated, "api-apks");
    string externalFile = Path.Combine(directory, "exported-file.png");
    string unrelated = Path.Combine(apkDirectory, "temp-foreign.apk");
    string fresh = Path.Combine(apkDirectory, $"temp-{Guid.NewGuid():N}.apk");
    const string requestId = "local-request";
    File.WriteAllText(externalFile, "桌面数据目录之外的文件");
    string uploadedApk;
    string apiKey;
    await using (var services = new ApplicationServices(isolated, adb))
    {
        var database = services.Database;
        var store = services.Api.Store;
        var device = new DeviceEntry("local-device", "测试设备", "测试分组", "usb:isolated-local", null);
        services.Devices.Save(device);
        database.SaveDeviceWallOrder([device.Id]);
        database.SaveSettings(new AppSettings { PreviewMaxFps = 12 });
        database.SaveWorkflow(new WorkflowDefinition("local-workflow", "测试流程", []));
        database.SaveCommandTemplate(new CommandTemplate("local-command", "测试命令", "shell getprop ro.product.model"));
        database.SaveDeviceProperties(device.Id, new DevicePropertySnapshot("测试", "型号", "15", "35", "缓存序列号",
            "1080x2400", DateTimeOffset.UtcNow));
        Require(database.BeginOperation(device.Id), "待核实记录未创建。");
        database.SaveResult("local-batch", new OperationResult(device.Id, device.Name, OperationStatus.Unknown, "待核实", null, TimeSpan.Zero));

        store.SaveSettings(store.LoadSettings() with { Enabled = true, HttpPort = 18765 });
        var issued = store.CreateKey("测试密钥");
        apiKey = issued.Secret;
        store.SaveKey(issued.Key.Id, issued.Key.Policy with
        {
            Enabled = true, Permissions = ApiPermission.GetApk | ApiPermission.UploadApk
        });
        store.AddRequestLog(new ApiRequestLog(requestId, DateTimeOffset.UtcNow, issued.Key.Id, issued.Key.Policy.Name, issued.Key.Suffix,
            "127.0.0.1", "POST", "/api/v3/apks", 200, 1, "{}", "{}"));
        store.AddCallbackLog(new ApiCallbackLog(requestId, DateTimeOffset.UtcNow, "https://example.com/callback", 1,
            "success", 200, "{}", "{}"));

        var artifacts = new ApkArtifactService(database, store.LoadSettings);
        var bytes = "已上传 APK"u8.ToArray();
        string sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        string stagingPath = artifacts.CreateTemporaryPath();
        File.WriteAllBytes(stagingPath, bytes);
        using (var staged = new ApkArtifactService.StagedApk(stagingPath,
            new("local-apk", "release.apk", "org.example.local", 1, "1.0", sha256, [new string('A', 64)],
                bytes.LongLength, DateTimeOffset.UtcNow)))
        {
            var caller = store.Authenticate(apiKey) ?? throw new InvalidOperationException("测试密钥无法认证。");
            Require(!(await services.Api.Batches.CommitUploadAsync(caller, staged, CancellationToken.None)).AlreadyUploaded,
                "测试 APK 未登记。");
        }
        uploadedApk = Path.Combine(apkDirectory, sha256.ToLowerInvariant() + ".apk");
        using (var connection = database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO api_install_batches(id,caller_id,request_id,idempotency_key,request_hash,apk_id,
                    package_name,replace_app,status,created_at)
                VALUES('local-install',$caller,'local-request','test','test','local-apk','org.example.local',0,'completed',$time)
                """;
            command.Parameters.AddWithValue("$caller", issued.Key.Id);
            command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        var expired = Path.Combine(apkDirectory, $"temp-{Guid.NewGuid():N}.apk");
        var locked = Path.Combine(apkDirectory, $"temp-{Guid.NewGuid():N}.apk");
        var active = artifacts.CreateTemporaryPath();
        try
        {
            foreach (var path in new[] { expired, fresh, unrelated, active, locked })
                File.WriteAllText(path, "缓存文件");
            var oldTime = DateTime.UtcNow.AddHours(-2);
            File.SetLastWriteTimeUtc(expired, oldTime);
            File.SetLastWriteTimeUtc(unrelated, oldTime);
            File.SetLastWriteTimeUtc(active, oldTime);
            File.SetLastWriteTimeUtc(locked, oldTime);

            using var held = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Require(database.ClearDeviceProperties() == 1 && database.LoadDeviceProperties(device.Id) is null,
                "清理缓存后应移除可重新采集的设备属性。");
            var cleanup = services.Api.Batches.ClearTemporaryApks();
            Require(cleanup.Removed == 1 && !File.Exists(expired) && File.Exists(fresh) &&
                File.Exists(unrelated) && File.Exists(active) && File.Exists(locked),
                "缓存清理应只移除已过期且未占用的应用临时文件。");
        }
        finally
        {
            ApkArtifactService.ReleaseTemporaryPath(active);
        }
        Require(services.Devices.List().Single() == device && database.LoadDeviceWallOrder().SequenceEqual([device.Id]) &&
            database.LoadSettings().PreviewMaxFps == 12 && database.LoadWorkflows().Count == 1 &&
            database.LoadCommandTemplates().Any(item => item.Id == "local-command") && database.HasPendingOperation(device.Id) &&
            database.LoadRecentResults().Count == 1, "清理缓存影响了桌面业务数据。");
        Require(store.LoadSettings().Enabled && store.Authenticate(apiKey)?.Id == issued.Key.Id &&
            store.ListRequestLogs().Count == 1 && store.ListCallbackLogs(requestId).Count == 1 &&
            services.Api.Batches.GetApk("local-apk", issued.Key).Sha256 == sha256 && File.Exists(uploadedApk),
            "清理缓存影响了 API 业务数据或已上传的 APK。");
    }

    SqliteConnection.ClearAllPools();
    ApplicationServices.ResetLocalData(isolated);
    Require(!File.Exists(uploadedApk) && !File.Exists(fresh) && File.Exists(unrelated) && File.Exists(externalFile),
        "初始化应清除桌面 APK 文件，并保留其他文件。");
    await using var reset = new ApplicationServices(isolated, adb);
    Require(reset.Devices.List().Count == 0 && reset.Database.LoadDeviceWallOrder().Length == 0 &&
        reset.Database.LoadSettings() == new AppSettings() && reset.Database.LoadWorkflows().Count == 0 &&
        reset.Database.LoadCommandTemplates().Select(item => item.Id).Order().SequenceEqual(
            ["android-version", "device-model", "installed-apps"]) && !reset.Database.HasPendingOperation("local-device") &&
        reset.Database.LoadRecentResults().Count == 0, "初始化后桌面数据应该恢复到首次启动状态。");
    var resetStore = reset.Api.Store;
    Require(!resetStore.LoadSettings().Enabled && resetStore.LoadSettings().HttpPort == new ApiServerSettings().HttpPort &&
        resetStore.ListKeys().Count == 0 && resetStore.Authenticate(apiKey) is null &&
        resetStore.ListRequestLogs().Count == 0 && resetStore.ListCallbackLogs(requestId).Count == 0,
        "初始化后应停用 API 服务并清空密钥、配置和日志。");
    using var resetConnection = reset.Database.Open();
    using var resetCommand = resetConnection.CreateCommand();
    resetCommand.CommandText = "SELECT (SELECT COUNT(*) FROM api_install_apks) + (SELECT COUNT(*) FROM api_install_batches)";
    Require((long)resetCommand.ExecuteScalar()! == 0, "初始化后不应保留 APK 索引和安装批次。");
}

static async Task CheckApiPolicyMigrationAsync(string directory)
{
    string isolated = Path.Combine(directory, "api-policy-migration");
    await using var services = new ApplicationServices(isolated, Path.Combine(isolated, "missing-adb.exe"));
    var before = services.Api.Store;
    var ordinary = before.CreateKey("旧版安装密钥");
    var restricted = before.CreateKey("旧版受限密钥");
    var timestamp = DateTimeOffset.UtcNow;
    before.AddRequestLog(new("old-request", timestamp, ordinary.Key.Id, ordinary.Key.Policy.Name, ordinary.Key.Suffix,
        "127.0.0.1", "POST", "/api/v2/apks", 201, 5, "{}", "{}", "old-task"));
    before.AddCallbackLog(new("old-request", timestamp, "https://callback.example.com/install", 1, "delivered", 200,
        "{}", "{}", "old-task"));
    byte[] file = "已审核的升级测试 APK"u8.ToArray();
    string sha = Convert.ToHexString(SHA256.HashData(file));
    string artifactDirectory = Path.Combine(isolated, "api-apks");
    Directory.CreateDirectory(artifactDirectory);
    var artifactPath = Path.Combine(artifactDirectory, sha.ToLowerInvariant() + ".apk");
    await File.WriteAllBytesAsync(artifactPath, file);
    using (var connection = services.Database.Open())
    using (var command = connection.CreateCommand())
    {
        // 模拟旧数据库的授权存储格式，密钥摘要、回调密文、APK 索引和审计记录都来自真实服务。
        command.CommandText = """
            DELETE FROM store WHERE category='meta' AND id IN ('api-permissions-version','api-apk-permissions-version');
            UPDATE api_keys SET policy=json_set(policy,'$.enabled',json('true'),'$.permissions',255,
                '$.apkRules',json_array(),'$.instantAdbActions',json_array('device.info.read'),
                '$.deferredAdbActions',json_array('app.list'),'$.deviceIds',json_array('migration-device'))
                WHERE id=$ordinary;
            UPDATE api_keys SET policy=json_set(policy,'$.enabled',json('true'),'$.permissions',255,
                '$.apkRules',json_array($rule)) WHERE id=$restricted;
            UPDATE api_settings SET value='{"httpPort":9876,"enabledAdbActions":["device.info.read"]}' WHERE id=1;
            INSERT INTO api_install_apks(id,caller_id,sha256,value) VALUES('old-apk',$ordinary,$sha,$apk);
            """;
        command.Parameters.AddWithValue("$ordinary", ordinary.Key.Id);
        command.Parameters.AddWithValue("$restricted", restricted.Key.Id);
        command.Parameters.AddWithValue("$rule", "org.example.migration@" + new string('A', 64));
        command.Parameters.AddWithValue("$sha", sha);
        var apk = new ApiApkSummary("old-apk", "upgrade.apk", "org.example.migration", 2, "2.0", sha,
            [new string('A', 64)], file.Length, timestamp);
        command.Parameters.AddWithValue("$apk", JsonSerializer.Serialize(apk, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        command.ExecuteNonQuery();
    }

    var after = new ApiStore(services.Database);
    var migrated = after.Authenticate(ordinary.Secret) ?? throw new Exception("升级后原密钥无法鉴权。");
    Require(migrated.IsActive && migrated.Policy.DeviceIds.SequenceEqual(["migration-device"]) &&
        after.LoadCallbackSecret(migrated.Id) == ordinary.CallbackSecret, "升级应保留原密钥、设备范围和回调凭据。");
    Require(migrated.HasPermission(ApiPermission.GetHealth | ApiPermission.ListApks | ApiPermission.GetApk |
        ApiPermission.ListInstallTasks | ApiPermission.GetInstallTask | ApiPermission.ListInstallTaskResults) &&
        !migrated.HasPermission(ApiPermission.CreateAdbTask) &&
        migrated.Policy.InstantAdbCommands.Length == 0 && migrated.Policy.DeferredAdbCommands.Length == 0 &&
        migrated.Policy.ApkInstallCommands.SequenceEqual(["install"]) && !migrated.Policy.AllowSplitApkUpload,
        "升级应拆分原接口权限并保留专用安装能力，不能扩大原动作权限。");
    var limited = after.Authenticate(restricted.Secret) ?? throw new Exception("升级后受限密钥无法鉴权。");
    var oldRestricted = ApiPermission.UploadApk | ApiPermission.ListApks | ApiPermission.GetApk |
        ApiPermission.CreateInstallTask | ApiPermission.VerifyInstallDevice;
    Require(limited.IsActive && (limited.Policy.Permissions & oldRestricted) == 0 &&
        limited.HasPermission(ApiPermission.CancelInstallTask | ApiPermission.GetInstallTask),
        "原来限制 APK 包的密钥需重新获得受影响的接口权限，已有任务的管理权限应保留。");
    Require(after.LoadSettings().HttpPort == 9876 && after.LoadSettings().EnabledAdbCommands.SequenceEqual(["install"]) &&
        after.FindRequestLog("old-request")?.BatchId == "old-task" &&
        after.ListCallbackLogs("old-request", "old-task").Single().Status == "delivered" &&
        services.Api.Batches.GetApk("old-apk", migrated).Sha256 == sha && File.ReadAllBytes(artifactPath).SequenceEqual(file),
        "升级应保留原监听配置、APK 索引及文件、请求和回调日志。");
    after.SaveKey(migrated.Id, migrated.Policy with { Permissions = ApiPermission.ListApks });
    Require(new ApiStore(services.Database).Authenticate(ordinary.Secret)?.Policy.Permissions == ApiPermission.ListApks,
        "重复启动不能再次扩大管理员重新保存的权限。");

    var component = after.CreateKey("旧版组件密钥");
    var standalone = after.CreateKey("旧版独立 APK 密钥");
    using (var connection = services.Database.Open())
    using (var command = connection.CreateCommand())
    {
        const int retiredComponentPermission = 1 << 15;
        command.CommandText = """
            DELETE FROM store WHERE category='meta' AND id='api-apk-permissions-version';
            UPDATE api_keys SET policy=json_set(json_remove(policy,'$.apkInstallCommands','$.allowSplitApkUpload'),
                '$.enabled',json('true'),'$.permissions',$componentPermissions,
                '$.deferredAdbCommands',json_array('install-multiple','uninstall','shell')) WHERE id=$component;
            UPDATE api_keys SET policy=json_set(json_remove(policy,'$.apkInstallCommands','$.allowSplitApkUpload'),
                '$.enabled',json('true'),'$.permissions',$standalonePermissions,
                '$.deferredAdbCommands',json_array('install','get-state')) WHERE id=$standalone;
            """;
        command.Parameters.AddWithValue("$component", component.Key.Id);
        command.Parameters.AddWithValue("$standalone", standalone.Key.Id);
        command.Parameters.AddWithValue("$componentPermissions", retiredComponentPermission | (int)(ApiPermission.CreateInstallTask |
            ApiPermission.CreateUninstallTask | ApiPermission.GetAdbTask));
        command.Parameters.AddWithValue("$standalonePermissions", (int)(ApiPermission.UploadApk | ApiPermission.CreateInstallTask |
            ApiPermission.CreateUninstallTask));
        command.ExecuteNonQuery();
    }
    var migratedStore = new ApiStore(services.Database);
    var componentKey = migratedStore.Authenticate(component.Secret)!;
    var standaloneKey = migratedStore.Authenticate(standalone.Secret)!;
    Require(componentKey.HasPermission(ApiPermission.UploadApk | ApiPermission.CreateUninstallTask | ApiPermission.GetUninstallTask |
        ApiPermission.GetAdbTask) && componentKey.Policy.AllowSplitApkUpload && ((int)componentKey.Policy.Permissions & (1 << 15)) == 0 &&
        componentKey.Policy.ApkInstallCommands.SequenceEqual(["install-multiple"]) && componentKey.Policy.DeferredAdbCommands.SequenceEqual(["shell"]),
        "旧组件、安装方式和卸载权限应迁移到专用范围，通用延时权限应保留其他命令。");
    Require(standaloneKey.HasPermission(ApiPermission.UploadApk) && !standaloneKey.Policy.AllowSplitApkUpload &&
        !standaloneKey.HasPermission(ApiPermission.CreateUninstallTask) && !standaloneKey.HasPermission(ApiPermission.GetUninstallTask) &&
        standaloneKey.Policy.ApkInstallCommands.SequenceEqual(["install"]) && standaloneKey.Policy.DeferredAdbCommands.SequenceEqual(["get-state"]),
        "旧普通上传密钥应继续限制拆分，未获得卸载准备和查询能力的密钥不能扩大授权。");
}

static async Task CheckApiV3Async(string directory)
{
    const string fakeAdbFlag = "ANDROID_MIRRORING_TEST_API_ADB";
    const string taskRoute = "/api/v3/adb/tasks";
    const string instantRoute = "/api/v3/adb/instant";
    const string uninstallRoute = "/api/v3/app-uninstall-tasks";
    const string modelRequest = """
        {"deviceIds":["api-v3-device"],"adbArgs":["shell","getprop","ro.product.model"]}
        """;
    var previousFlag = Environment.GetEnvironmentVariable(fakeAdbFlag);
    Environment.SetEnvironmentVariable(fakeAdbFlag, "1");
    try
    {
        string isolated = Path.Combine(directory, "api-v3");
        string fakeAdb = Path.Combine(AppContext.BaseDirectory, "AndroidMirroring.Desktop.Tests.exe");
        Require(File.Exists(fakeAdb), "缺少用于模拟 ADB 的测试程序。");
        var callbackHandler = new TestCallbackHandler();
        await using var services = new ApplicationServices(isolated, fakeAdb, callbackHandler);
        var registered = new DeviceEntry("api-v3-device", "可查询设备", "允许组", "usb:ApiV3TestDevice", null);
        services.Devices.Save(registered);
        services.Devices.Save(new DeviceEntry("api-v3-outside", "范围外设备", "其他组", "usb:ApiV3Outside", null));
        string fingerprint = Convert.ToHexString(SHA256.HashData("ApiV3TestDevice\n0123456789abcdef"u8));
        Require(services.Devices.MatchFingerprint("api-v3-device", fingerprint), "模拟设备身份未登记。");
        var api = services.Api;
        var issued = api.Store.CreateKey("v3 隔离测试");
        callbackHandler.Secret = issued.CallbackSecret;
        var policy = issued.Key.Policy with
        {
            Enabled = true,
            CallbackUrl = "https://callback.example.com/tasks",
            DeviceGroups = ["允许组"],
            Permissions = ApiPermission.ListDevices | ApiPermission.ListApks | ApiPermission.CreateInstallTask |
                ApiPermission.ListInstallTasks | ApiPermission.GetInstallTask | ApiPermission.ListInstallTaskResults |
                ApiPermission.GetAdbTask | ApiPermission.ListAdbCommands | ApiPermission.CreateAdbTask | ApiPermission.CreateInstantAdbTask
        };
        api.Store.SaveKey(issued.Key.Id, policy);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var settings = api.Store.LoadSettings() with { Enabled = true, HttpPort = port, EnabledAdbCommands = ["shell", "install"] };
        await api.ApplySettingsAsync(settings);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        var headers = client.DefaultRequestHeaders;
        headers.Add("Authorization", "Bearer " + issued.Secret);

        using (var devices = await client.GetAsync("/api/v3/devices", timeout.Token))
        using (var json = JsonDocument.Parse(await devices.Content.ReadAsStringAsync(timeout.Token)))
            Require(devices.StatusCode == HttpStatusCode.OK &&
                json.RootElement.GetProperty("devices").EnumerateArray().Select(item => item.GetProperty("deviceId").GetString())
                    .SequenceEqual(["api-v3-device"]), "v3 查询设备未重用已有范围权限。");
        using (var apks = await client.GetAsync("/api/v3/apks", timeout.Token))
            Require(apks.StatusCode == HttpStatusCode.OK, "v3 APK 列表无法调用。");
        using (var missingApk = await SubmitAsync("/api/v3/apk-install-tasks", "missing-apk-v3", """
            {"apkId":"missing-apk","mode":"install-only","deviceIds":["api-v3-device"]}
            """))
            Require(missingApk.StatusCode == HttpStatusCode.NotFound, "v3 安装任务应继续要求实际已审核的 APK。");
        using (var denied = await SubmitAsync(taskRoute, "no-command-grant", modelRequest))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "启用一级命令不能自动给密钥增加权限。");

        var deferred = policy with { DeferredAdbCommands = ["shell"] };
        api.Store.SaveKey(issued.Key.Id, deferred);
        using (var commands = await client.GetAsync("/api/v3/adb/command-rules", timeout.Token))
        using (var json = JsonDocument.Parse(await commands.Content.ReadAsStringAsync(timeout.Token)))
        {
            var item = json.RootElement.GetProperty("items").EnumerateArray().Single();
            Require(commands.StatusCode == HttpStatusCode.OK && !item.GetProperty("instant").GetBoolean() &&
                item.GetProperty("deferred").GetBoolean() && item.GetProperty("command").GetString() == "shell",
                "命令目录应显示即时或延时授权，排除 APK 专用命令。");
        }
        using (var denied = await SubmitAsync(instantRoute, "wrong-mode", modelRequest))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "延时权限不可直接用于即时提交。");
        using (var denied = await SubmitAsync(taskRoute, "outside-scope",
            modelRequest.Replace("api-v3-device", "api-v3-outside", StringComparison.Ordinal)))
            Require(denied.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, "范围外设备不可加入批次。");
        using (var invalid = await SubmitAsync(taskRoute, "invalid-field",
            modelRequest.Replace("ro.product.model", "ro.serialno", StringComparison.Ordinal)))
            Require(invalid.StatusCode == HttpStatusCode.BadRequest, "Shell 参数校验没有生效。");

        services.Devices.Save(new DeviceEntry("api-v3-peer", "第二台测试设备", "允许组", "usb:ApiV3TestPeer", null));
        string peerFingerprint = Convert.ToHexString(SHA256.HashData("ApiV3TestPeer\nfedcba9876543210"u8));
        Require(services.Devices.MatchFingerprint("api-v3-peer", peerFingerprint), "第二台模拟设备身份未登记。");
        const string multiDeviceRequest = """
            {"deviceIds":["api-v3-device","api-v3-peer"],"adbArgs":["shell","getprop","ro.product.model"]}
            """;
        string taskId;
        string deferredRequestId;
        using (var accepted = await SubmitAsync(taskRoute, "same-command", multiDeviceRequest))
        using (var json = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(timeout.Token)))
        {
            taskId = json.RootElement.GetProperty("taskId").GetString()!;
            deferredRequestId = accepted.Headers.GetValues("X-Request-Id").Single();
            Require(accepted.StatusCode == HttpStatusCode.Accepted && accepted.Headers.Location?.OriginalString == $"{taskRoute}/{taskId}" &&
                json.RootElement.GetProperty("command").GetString() == "shell",
                "延时任务应返回 202 与可查询地址。");
        }
        using (var completed = await ReadCompletedAsync(taskId))
        {
            var results = completed.RootElement.GetProperty("devices").EnumerateArray().ToArray();
            Require(results.Length == 2 && results.All(result => result.GetProperty("status").GetString() == "succeeded"),
                "延时任务应取得两台模拟设备的执行结果。");
            var result = results.Single(device => device.GetProperty("deviceId").GetString() == "api-v3-device");
            using var output = JsonDocument.Parse(result.GetProperty("output").GetString()!);
            Require(output.RootElement.GetProperty("property").GetString() == "ro.product.model" &&
                output.RootElement.GetProperty("value").GetString() == "Test-ADB-Model", "一级 Shell 命令结果结构有误。");
        }
        await RequireTaskCallbackAsync(deferredRequestId, taskId, "adb.task.completed", 2);
        using (var replay = await SubmitAsync(taskRoute, "same-command", multiDeviceRequest))
        using (var json = JsonDocument.Parse(await replay.Content.ReadAsStringAsync(timeout.Token)))
            Require(replay.StatusCode == HttpStatusCode.Accepted && json.RootElement.GetProperty("taskId").GetString() == taskId,
                "相同幂等请求应返回原延时任务。");
        using (var conflict = await SubmitAsync(taskRoute, "same-command",
            multiDeviceRequest.Replace("ro.product.model", "ro.build.version.release", StringComparison.Ordinal)))
            Require(conflict.StatusCode == HttpStatusCode.Conflict, "幂等键异参必须返回冲突。");
        var both = deferred with { InstantAdbCommands = ["shell"] };
        api.Store.SaveKey(issued.Key.Id, both with { Permissions = both.Permissions & ~ApiPermission.CreateInstantAdbTask });
        using (var denied = await SubmitAsync(instantRoute, "no-interface-grant", modelRequest))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "具备即时命令授权也须独立开放即时接口。");
        api.Store.SaveKey(issued.Key.Id, both);
        using (var live = await SubmitAsync(instantRoute, "same-command", multiDeviceRequest))
        {
            var events = await live.Content.ReadAsStringAsync(timeout.Token);
            Require(live.StatusCode == HttpStatusCode.OK && live.Content.Headers.ContentType?.MediaType == "text/event-stream" &&
                events.Contains("event: task.accepted", StringComparison.Ordinal) &&
                events.Contains("event: device.completed", StringComparison.Ordinal) &&
                events.Contains("event: task.completed", StringComparison.Ordinal) &&
                events.Contains(taskId, StringComparison.Ordinal) && !events.Contains("Test-ADB-Model", StringComparison.Ordinal),
                "即时与延时应共用任务，流式回执不应附带完整输出。");
        }
        string detachedTaskId;
        string instantRequestId;
        using (var ownership = services.Operations.TryAcquire("api-v3-device") ??
            throw new InvalidOperationException("无法为断流测试临时取得设备操作权。"))
        using (var live = await SubmitAsync(instantRoute, "drop-stream", modelRequest))
        {
            Require(live.StatusCode == HttpStatusCode.OK, "即时任务未建流。");
            instantRequestId = live.Headers.GetValues("X-Request-Id").Single();
            using var reader = new StreamReader(await live.Content.ReadAsStreamAsync(timeout.Token));
            Require(await reader.ReadLineAsync(timeout.Token) == "event: task.accepted", "首个事件应确认已持久化的任务。");
            string? data = await reader.ReadLineAsync(timeout.Token);
            Require(data?.StartsWith("data: ", StringComparison.Ordinal) == true, "即时任务确认缺少数据。");
            using var ticket = JsonDocument.Parse(data![6..]);
            detachedTaskId = ticket.RootElement.GetProperty("taskId").GetString()!;
        }
        using (var completed = await ReadCompletedAsync(detachedTaskId))
            Require(completed.RootElement.GetProperty("devices").EnumerateArray().Single().GetProperty("status").GetString() == "succeeded",
                "客户端断流后后台任务应继续执行。");

        api.Store.SaveKey(issued.Key.Id, both with { Permissions = both.Permissions & ~ApiPermission.GetAdbTask });
        using (var denied = await client.GetAsync($"{taskRoute}/{taskId}", timeout.Token))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "即时和延时执行权限不能替代结果查询权限。");
        await api.SaveAdbCommandSettingsAsync(["install"]);
        var savedCommandSettings = api.Store.LoadSettings();
        Require(api.IsRunning && savedCommandSettings.Enabled == settings.Enabled && savedCommandSettings.HttpPort == settings.HttpPort &&
                savedCommandSettings.ListenAddress == settings.ListenAddress && savedCommandSettings.EnabledAdbCommands.SequenceEqual(["install"]),
            "独立保存命令开关应保留原监听配置和服务状态。");
        using (var denied = await SubmitAsync(taskRoute, "after-disabled", modelRequest))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "全局停用 Shell 后应拒绝 API 提交。");
        var local = await services.Batches.RunAsync([registered], (_, token) =>
            services.AdbCommands.ExecuteAsync(new DeviceLink("usb:ApiV3TestDevice", ConnectionKind.Wired),
                "shell getprop ro.product.model", token), 1, timeout.Token);
        Require(local.Single().Status == OperationStatus.Succeeded && services.Database.LoadRecentResults().Count == 1,
            "API 全局命令权限不得影响桌面批量执行和历史记录。");
        Require(!JsonSerializer.Serialize(api.Store.ListRequestLogs()).Contains(issued.Secret, StringComparison.Ordinal),
            "v3 的请求审计中出现密钥明文。");

        byte[] fixture = "isolated APK artifact fixture"u8.ToArray();
        string sha256 = Convert.ToHexString(SHA256.HashData(fixture));
        string apkDirectory = Path.Combine(isolated, "api-apks");
        Directory.CreateDirectory(apkDirectory);
        await File.WriteAllBytesAsync(Path.Combine(apkDirectory, sha256.ToLowerInvariant() + ".apk"), fixture, timeout.Token);
        // 模拟已审核的制品，用隔离 ADB 只验证安装接口，不依赖真实 APK。
        using (var connection = services.Database.Open())
        using (var insert = connection.CreateCommand())
        {
            var apk = new ApiApkSummary("isolated-apk", "isolated.apk", "org.example.v3test", 1, "1.0", sha256,
                [new string('A', 64)], fixture.Length, DateTimeOffset.UtcNow);
            insert.CommandText = "INSERT INTO api_install_apks(id,caller_id,sha256,value) VALUES($id,$owner,$sha,$value)";
            insert.Parameters.AddWithValue("$id", apk.ApkId);
            insert.Parameters.AddWithValue("$owner", issued.Key.Id);
            insert.Parameters.AddWithValue("$sha", sha256);
            insert.Parameters.AddWithValue("$value", JsonSerializer.Serialize(apk, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            insert.ExecuteNonQuery();
        }
        const string installRoute = "/api/v3/apk-install-tasks";
        const string installRequest = """
            {"apkId":"isolated-apk","mode":"install-only","deviceIds":["api-v3-device"]}
            """;
        api.Store.SaveKey(issued.Key.Id, both);
        await api.SaveAdbCommandSettingsAsync(["shell"]);
        using (var denied = await SubmitAsync(installRoute, "install-globally-disabled", installRequest))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "专用安装接口也应检查 install 全局开关。");
        await api.SaveAdbCommandSettingsAsync(["install"]);
        api.Store.SaveKey(issued.Key.Id, both with { ApkInstallCommands = [] });
        using (var denied = await SubmitAsync(installRoute, "no-install-variant-grant", installRequest))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "专用安装权限不能替代 APK 安装方式授权。");
        api.Store.SaveKey(issued.Key.Id, both with
        {
            Permissions = both.Permissions & ~ApiPermission.CreateAdbTask,
            DeferredAdbCommands = []
        });
        string installTaskId;
        using (var firstInstall = await SubmitAsync(installRoute, "same-command", installRequest))
        using (var data = JsonDocument.Parse(await firstInstall.Content.ReadAsStringAsync(timeout.Token)))
        {
            Require(firstInstall.StatusCode == HttpStatusCode.Accepted, "专用安装应独立于延时 ADB 权限与幂等键。");
            installTaskId = data.RootElement.GetProperty("taskId").GetString()!;
        }
        using (var retry = await SubmitAsync(installRoute, "same-command", installRequest))
        using (var data = JsonDocument.Parse(await retry.Content.ReadAsStringAsync(timeout.Token)))
            Require(retry.StatusCode == HttpStatusCode.Accepted && retry.Headers.Location?.OriginalString == $"{installRoute}/{installTaskId}" &&
                data.RootElement.GetProperty("taskId").GetString() == installTaskId &&
                data.RootElement.GetProperty("deviceIds")[0].GetString() == "api-v3-device",
                "相同幂等键重试安装应返回同一任务。");
        using (var list = await client.GetAsync(installRoute + "?limit=1", timeout.Token))
        using (var data = JsonDocument.Parse(await list.Content.ReadAsStringAsync(timeout.Token)))
            Require(list.StatusCode == HttpStatusCode.OK && data.RootElement.GetProperty("items")[0].GetProperty("taskId").GetString() == installTaskId,
                "v3 安装任务列表无法查询原任务。");
        string detailPath = $"{installRoute}/{installTaskId}";
        string resultPath = detailPath + "/results?limit=1";
        using (var outside = await client.GetAsync($"{taskRoute}/{installTaskId}", timeout.Token))
            Require(outside.StatusCode == HttpStatusCode.NotFound, "通用 ADB 查询不能读取专用安装任务。");
        using (var outside = await client.GetAsync($"{installRoute}/{taskId}", timeout.Token))
            Require(outside.StatusCode == HttpStatusCode.NotFound, "专用安装查询不能读取通用 ADB 任务。");
        api.Store.SaveKey(issued.Key.Id, both with
        {
            Permissions = both.Permissions & ~(ApiPermission.GetInstallTask | ApiPermission.ListInstallTaskResults)
        });
        using (var denied = await client.GetAsync(detailPath, timeout.Token))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "查询安装列表权限不能替代安装详情权限。");
        using (var denied = await client.GetAsync(resultPath, timeout.Token))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "查询安装列表权限不能替代安装结果权限。");
        using (var denied = await client.PostAsync(detailPath + "/cancel", null, timeout.Token))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "取消安装应具有专用权限。");
        api.Store.SaveKey(issued.Key.Id, both with { Permissions = both.Permissions & ~ApiPermission.GetInstallTask });
        await RequireInstalledAsync(resultPath);
        api.Store.SaveKey(issued.Key.Id, both with
        {
            Permissions = (both.Permissions & ~(ApiPermission.ListInstallTasks | ApiPermission.GetInstallTask |
                ApiPermission.ListInstallTaskResults)) | ApiPermission.CancelInstallTask
        });
        using (var cancelled = await client.PostAsync(detailPath + "/cancel", null, timeout.Token))
            Require(cancelled.StatusCode == HttpStatusCode.OK, "独立取消权限应能查询取消结果。");
        string verifyPath = $"{installRoute}/{installTaskId}/devices/api-v3-device/verify";
        using (var denied = await client.PostAsync(verifyPath, null, timeout.Token))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "核实安装任务需要独立权限。");
        var verifyPolicy = api.Store.FindKey(issued.Key.Id)!.Policy;
        api.Store.SaveKey(issued.Key.Id, verifyPolicy with { Permissions = verifyPolicy.Permissions | ApiPermission.VerifyInstallDevice });
        using (var verified = await client.PostAsync(verifyPath, null, timeout.Token))
        using (var data = JsonDocument.Parse(await verified.Content.ReadAsStringAsync(timeout.Token)))
            Require(verified.StatusCode == HttpStatusCode.OK && data.RootElement.GetProperty("taskId").GetString() == installTaskId &&
                !data.RootElement.GetProperty("installed").GetBoolean(), "v3 核实应返回任务 ID 和模拟设备的安装状态。");

        var extended = both with
        {
            InstantAdbCommands = ["shell", "get-serialno", "features"],
            DeferredAdbCommands = ["shell", "get-serialno", "features", "wait-for", "connect", "logcat"],
            Permissions = both.Permissions | ApiPermission.CreateApkSet | ApiPermission.CreateUninstallTask | ApiPermission.GetUninstallTask |
                ApiPermission.CreateDeviceNavigationTask | ApiPermission.CreateDeviceConnectionTask |
                ApiPermission.UploadTransferFile | ApiPermission.DownloadAdbFile | ApiPermission.CollectAdbDiagnostics
        };
        api.Store.SaveKey(issued.Key.Id, extended);
        await api.ApplySettingsAsync(settings with
        {
            EnabledAdbCommands = [.. extended.InstantAdbCommands, .. extended.DeferredAdbCommands, .. extended.ApkInstallCommands, "uninstall"]
        });
        using (var database = services.Database.Open())
        using (var count = database.CreateCommand())
        {
            count.CommandText = "SELECT (SELECT COUNT(*) FROM api_adb_tasks) + (SELECT COUNT(*) FROM api_install_batches)";
            long before = (long)count.ExecuteScalar()!;
            foreach (string route in new[] { taskRoute, instantRoute })
            foreach (string[] args in new string[][]
                { ["install", "isolated-apk"], ["install-multiple", "isolated-set"], ["install-multi-package", "isolated-set"], ["uninstall", "org.example.qa"] })
            {
                using var rejected = await SubmitAsync(route, "wrong-" + args[0],
                    JsonSerializer.Serialize(new { deviceIds = new[] { "api-v3-device" }, adbArgs = args }));
                using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(timeout.Token));
                Require(rejected.StatusCode == HttpStatusCode.Forbidden &&
                    error.RootElement.GetProperty("code").GetString() == "DEDICATED_ENDPOINT_REQUIRED",
                    $"{route} 应拒绝 APK 专用命令 {args[0]}。");
            }
            Require((long)count.ExecuteScalar()! == before, "通用 ADB 拒绝 APK 命令时不应创建安装或卸载任务。");
        }
        using (var serial = await ExtendedResultAsync(taskRoute, "inventory-serial", "adb.task.completed", "get-serialno"))
            Require(serial.RootElement.GetProperty("serial").GetString() == "ApiV3TestDevice", "登记设备序列号读取失败。");
        using (var features = await ExtendedResultAsync(taskRoute, "inventory-features", "adb.task.completed", "features"))
            Require(features.RootElement.GetProperty("features").GetArrayLength() == 2, "ADB 能力查询返回不完整。");
        using (var battery = await ExtendedResultAsync(taskRoute, "inventory-battery", "adb.task.completed", "shell", "dumpsys", "battery"))
            Require(battery.RootElement.GetProperty("level").GetInt32() == 67, "电量结果格式不正确。");
        using (var navigation = await ExtendedResultAsync("/api/v3/adb/navigation-tasks", "navigation",
            "device.navigation.completed", "shell", "input", "keyevent", "KEYCODE_HOME"))
            Require(navigation.RootElement.GetProperty("dispatched").GetBoolean(), "专用导航任务未发送。");
        using (var rejected = await SubmitAsync(taskRoute, "navigation-wrong-route", """
            {"deviceIds":["api-v3-device"],"adbArgs":["shell","input","keyevent","KEYCODE_HOME"]}
            """))
            Require(!rejected.IsSuccessStatusCode, "通用 Shell 授权不得扩大到导航。");
        using (var owned = services.Operations.TryAcquire("api-v3-device") ?? throw new InvalidOperationException("无法取得模拟设备锁。"))
        using (var waited = await ExtendedResultAsync(taskRoute, "wait-without-lease", "adb.task.completed", "wait-for", "device"))
            Require(waited.RootElement.GetProperty("connected").GetBoolean(), "等待在线应独立于设备执行锁。");
        using (var connected = await ExtendedResultAsync("/api/v3/devices/connection-tasks", "verified-connect", "device.connection.completed", "connect"))
            Require(connected.RootElement.GetProperty("connected").GetBoolean(), "专用连接任务未核实登记设备。");
        using (var diagnostic = await ExtendedResultAsync("/api/v3/adb/diagnostic-tasks", "diagnostics", "adb.diagnostic.completed", "logcat", "5"))
            Require(diagnostic.RootElement.TryGetProperty("fileId", out _), "专用诊断任务未生成结果制品。");

        var splitApk = await AddComponentFixtureAsync("isolated-split", "org.example.v3test", "config.test");
        var secondApk = await AddComponentFixtureAsync("isolated-second", "org.example.v3second", null);
        string splitSet = await CreateSetAsync("split", "isolated-apk", splitApk);
        string multiSet = await CreateSetAsync("multi-package", "isolated-apk", secondApk);
        foreach (var (apkSetId, command) in new[] { (splitSet, "install-multiple"), (multiSet, "install-multi-package") })
        {
            using var response = await SubmitAsync(installRoute, "set-" + command,
                JsonSerializer.Serialize(new { deviceIds = new[] { "api-v3-device" }, mode = "install-or-update", command, apkSetId }));
            string payload = await response.Content.ReadAsStringAsync(timeout.Token);
            Require(response.StatusCode == HttpStatusCode.Accepted, $"安装集合没有入队：{payload}");
            using var ticket = JsonDocument.Parse(payload);
            string setTaskId = ticket.RootElement.GetProperty("taskId").GetString()!;
            Require(response.Headers.Location?.OriginalString == $"{installRoute}/{setTaskId}" &&
                ticket.RootElement.GetProperty("command").GetString() == command &&
                ticket.RootElement.GetProperty("apkSetId").GetString() == apkSetId, "APK 集合未走对应的专用安装方式。");
            await RequireInstalledAsync($"{installRoute}/{setTaskId}/results?limit=1");
        }

        var uninstallPolicy = extended with
        {
            Permissions = extended.Permissions & ~(ApiPermission.CreateAdbTask | ApiPermission.GetUninstallTask),
            DeferredAdbCommands = []
        };
        api.Store.SaveKey(issued.Key.Id, uninstallPolicy);
        const string uninstallRequest = """
            {"deviceIds":["api-v3-device"],"adbArgs":["uninstall","-k","org.example.qa"]}
            """;
        string uninstallTaskId;
        string uninstallRequestId;
        using (var accepted = await SubmitAsync(uninstallRoute, "same-command", uninstallRequest))
        {
            string payload = await accepted.Content.ReadAsStringAsync(timeout.Token);
            Require(accepted.StatusCode == HttpStatusCode.Accepted, $"专用卸载应独立于延时 ADB 权限与幂等键：{payload}");
            using var receipt = JsonDocument.Parse(payload);
            uninstallTaskId = receipt.RootElement.GetProperty("taskId").GetString()!;
            uninstallRequestId = accepted.Headers.GetValues("X-Request-Id").Single();
            Require(accepted.Headers.Location?.OriginalString == $"{uninstallRoute}/{uninstallTaskId}", "卸载应返回专用查询地址。");
        }
        using (var denied = await client.GetAsync($"{uninstallRoute}/{uninstallTaskId}", timeout.Token))
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "通用查询权限不能替代卸载结果权限。");
        using (var outside = await client.GetAsync($"{taskRoute}/{uninstallTaskId}", timeout.Token))
            Require(outside.StatusCode == HttpStatusCode.NotFound, "通用任务查询不能读取卸载结果。");
        api.Store.SaveKey(issued.Key.Id, uninstallPolicy with
        {
            Permissions = (uninstallPolicy.Permissions | ApiPermission.GetUninstallTask) & ~ApiPermission.GetAdbTask
        });
        using (var outside = await client.GetAsync($"{uninstallRoute}/{taskId}", timeout.Token))
            Require(outside.StatusCode == HttpStatusCode.NotFound, "卸载结果接口不能读取通用任务。");
        using (var completed = await ReadCompletedAsync(uninstallTaskId, uninstallRoute))
        {
            var result = completed.RootElement.GetProperty("devices").EnumerateArray().Single();
            Require(result.GetProperty("status").GetString() == "succeeded", $"卸载未成功：{result.GetRawText()}");
            using var output = JsonDocument.Parse(result.GetProperty("output").GetString()!);
            Require(output.RootElement.GetProperty("keepData").GetBoolean(), "卸载保留数据选项未传递。");
        }
        await RequireTaskCallbackAsync(uninstallRequestId, uninstallTaskId, "application.uninstall.completed", 1);
        Require(callbackHandler.Deliveries.GetValueOrDefault(taskId) == 1 && api.Store.ListCallbackLogs(deferredRequestId, taskId).Count == 1,
            "多设备延时任务及其幂等重试应只投递一次任务级回调。");
        Require(!callbackHandler.Deliveries.ContainsKey(detachedTaskId) && api.Store.ListCallbackLogs(instantRequestId, detachedTaskId).Count == 0,
            "即时 ADB 使用流式事件，断流后完成的任务也不应发送回调。");
        using (var protectedApp = await SubmitAsync(uninstallRoute, "protected-uninstall", """
            {"deviceIds":["api-v3-device"],"adbArgs":["uninstall","com.blockchain.mobile"]}
            """))
            Require(!protectedApp.IsSuccessStatusCode, "受保护应用不得被 API 卸载。");
        api.Store.SaveKey(issued.Key.Id, extended);

        const string uploadPath = "/api/v3/adb/files";
        var fileText = "name,value\nexample,1";
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new StringContent(fileText, Encoding.UTF8), "file", "example.csv");
            using var uploaded = await client.PostAsync(uploadPath, form, timeout.Token);
            Require(uploaded.StatusCode == HttpStatusCode.Created && uploaded.Headers.Location is { } fileLocation &&
                fileLocation.OriginalString.StartsWith(uploadPath + "/", StringComparison.Ordinal), "文件上传没有返回制品地址。");
            string location = uploaded.Headers.Location!.OriginalString;
            using (var file = await client.GetAsync(location, timeout.Token))
                Require(file.StatusCode == HttpStatusCode.OK &&
                    await file.Content.ReadAsStringAsync(timeout.Token) == fileText, "文件下载内容与上传不一致。");
            var outsider = api.Store.CreateKey("相同接口不同密钥");
            api.Store.SaveKey(outsider.Key.Id, outsider.Key.Policy with { Enabled = true, Permissions = ApiPermission.DownloadAdbFile });
            using var request = new HttpRequestMessage(HttpMethod.Get, location);
            request.Headers.Authorization = new("Bearer", outsider.Secret);
            using var crossOwner = await client.SendAsync(request, timeout.Token);
            Require(crossOwner.StatusCode == HttpStatusCode.NotFound, "不同密钥不应下载对方的制品。");
        }
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new StringContent("<html>bad</html>"), "file", "bad.html");
            using var invalidType = await client.PostAsync(uploadPath, form, timeout.Token);
            Require(!invalidType.IsSuccessStatusCode, "文件资源必须限定类型。");
        }

        async Task<JsonDocument> ExtendedResultAsync(string route, string idempotencyKey, string callbackEvent, params string[] adbArgs)
        {
            using var response = await SubmitAsync(route, idempotencyKey,
                JsonSerializer.Serialize(new { deviceIds = new[] { "api-v3-device" }, adbArgs }));
            string body = await response.Content.ReadAsStringAsync(timeout.Token);
            Require(response.StatusCode == HttpStatusCode.Accepted, $"扩展命令提交失败：{route} {body}");
            using var receipt = JsonDocument.Parse(body);
            string id = receipt.RootElement.GetProperty("taskId").GetString()!;
            using var completed = await ReadCompletedAsync(id);
            var result = completed.RootElement.GetProperty("devices").EnumerateArray().Single();
            Require(result.GetProperty("status").GetString() == "succeeded", $"扩展命令执行失败：{adbArgs[0]} {result.GetRawText()}");
            await RequireTaskCallbackAsync(response.Headers.GetValues("X-Request-Id").Single(), id, callbackEvent, 1);
            return JsonDocument.Parse(result.GetProperty("output").GetString()!);
        }

        async Task RequireTaskCallbackAsync(string requestId, string id, string expectedEvent, int expectedCount)
        {
            IReadOnlyList<ApiCallbackLog> logs;
            while ((logs = api.Store.ListCallbackLogs(requestId, id)).Count == 0 || logs[0].Status is "queued" or "sending")
                await Task.Delay(40, timeout.Token);
            var delivery = logs.Single();
            Require(delivery.Status == "delivered" && delivery.ResponseStatus == 200 && delivery.RequestId == requestId &&
                delivery.BatchId == id && callbackHandler.Deliveries.GetValueOrDefault(id) == 1,
                $"任务 {id} 未正确投递签名回调：{delivery.Status}。");
            using var document = JsonDocument.Parse(delivery.RequestJson!);
            var payload = document.RootElement;
            var counts = payload.GetProperty("counts");
            Require(payload.GetProperty("event").GetString() == expectedEvent && payload.GetProperty("taskId").GetString() == id &&
                payload.GetProperty("status").GetString() == "succeeded" && counts.GetProperty("total").GetInt32() == expectedCount &&
                counts.GetProperty("succeeded").GetInt32() == expectedCount && !payload.TryGetProperty("devices", out _),
                $"任务回调 {expectedEvent} 应包含分类和结果计数，不包含设备明细。");
        }

        async Task<string> AddComponentFixtureAsync(string id, string packageName, string? splitName)
        {
            byte[] content = Encoding.UTF8.GetBytes(id);
            string digest = Convert.ToHexString(SHA256.HashData(content));
            await File.WriteAllBytesAsync(Path.Combine(apkDirectory, digest.ToLowerInvariant() + ".apk"), content, timeout.Token);
            var apk = new ApiApkSummary(id, id + ".apk", packageName, 1, "1.0", digest,
                [new string('A', 64)], content.Length, DateTimeOffset.UtcNow) { SplitName = splitName };
            using var connection = services.Database.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO api_install_apks(id,caller_id,sha256,value) VALUES($id,$owner,$sha,$value)";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$owner", issued.Key.Id);
            insert.Parameters.AddWithValue("$sha", digest);
            insert.Parameters.AddWithValue("$value", JsonSerializer.Serialize(apk, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            insert.ExecuteNonQuery();
            return id;
        }

        async Task<string> CreateSetAsync(string kind, params string[] apkIds)
        {
            using var response = await SubmitAsync("/api/v3/apk-sets", "apk-set-" + kind, JsonSerializer.Serialize(new { kind, apkIds }));
            string json = await response.Content.ReadAsStringAsync(timeout.Token);
            Require(response.StatusCode == HttpStatusCode.Created, $"无法创建 APK 集合：{json}");
            using var created = JsonDocument.Parse(json);
            return created.RootElement.GetProperty("apkSetId").GetString()!;
        }

        async Task<HttpResponseMessage> SubmitAsync(string path, string idempotencyKey, string body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }

        async Task RequireInstalledAsync(string path)
        {
            while (true)
            {
                using var results = await client.GetAsync(path, timeout.Token);
                using var data = JsonDocument.Parse(await results.Content.ReadAsStringAsync(timeout.Token));
                Require(results.StatusCode == HttpStatusCode.OK && data.RootElement.GetProperty("total").GetInt32() == 1,
                    "安装任务结果应按设备分页。");
                string? phase = data.RootElement.GetProperty("items")[0].GetProperty("status").GetString();
                if (phase is "succeeded" or "failed" or "skipped" or "unknown" or "cancelled")
                {
                    Require(phase == "succeeded", $"模拟设备未收到专用安装命令：{data.RootElement.GetRawText()}");
                    return;
                }
                await Task.Delay(40, timeout.Token);
            }
        }

        async Task<JsonDocument> ReadCompletedAsync(string id, string route = taskRoute)
        {
            while (true)
            {
                using var response = await client.GetAsync($"{route}/{id}", timeout.Token);
                Require(response.IsSuccessStatusCode, "任务结果查询失败。");
                var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                if (result.RootElement.GetProperty("status").GetString() == "completed")
                    return result;
                result.Dispose();
                await Task.Delay(40, timeout.Token);
            }
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(fakeAdbFlag, previousFlag);
    }
}

static async Task CheckApiKeyScopesAsync(ApplicationServices services, HttpClient client)
{
    var store = services.Api.Store;
    var issued = store.CreateKey("授权范围回归测试");
    var policy = issued.Key.Policy with
    {
        Enabled = true,
        Permissions = ApiPermission.ListDevices | ApiPermission.ListApks | ApiPermission.ListInstallTasks | ApiPermission.GetInstallTask
    };
    Require(policy.UseExpandedScopes, "新密钥应直接使用新版范围规则。");
    store.SaveKey(issued.Key.Id, policy);
    services.Devices.Save(new DeviceEntry("group-peer", "同组设备", "测试分组", "usb:isolated-peer", null));
    services.Devices.Save(new DeviceEntry("ungrouped", "未分组设备", "", "usb:isolated-ungrouped", null));
    string secret = issued.Secret;
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", ["api-device", "other-device", "group-peer", "ungrouped"]);

    const string packageName = "org.example.scope";
    string signerA = new('A', 64);
    string signerB = new('B', 64);
    string createdAt = DateTimeOffset.UtcNow.ToString("O");
    using (var connection = services.Database.Open())
    {
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE api_keys SET policy=json_remove(policy,'$.useExpandedScopes') WHERE id=$id";
        command.Parameters.AddWithValue("$id", issued.Key.Id);
        command.ExecuteNonQuery();
        command.Parameters.Clear();

        command.CommandText = "INSERT INTO api_install_apks (id,caller_id,sha256,value) VALUES($id,$owner,$sha,$value)";
        command.Parameters.AddWithValue("$owner", issued.Key.Id);
        var apkId = command.Parameters.AddWithValue("$id", "");
        var sha = command.Parameters.AddWithValue("$sha", "");
        var value = command.Parameters.AddWithValue("$value", "");
        (string Id, string Package, string[] Signers)[] apks =
        [
            ("apk-one", packageName, [signerA]), ("apk-two", packageName, [signerA, signerB]),
            ("apk-unsigned", packageName, []), ("apk-protected", "org.example.androidmirroring.agent", [signerA])
        ];
        foreach (var apk in apks)
        {
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apk.Id)));
            apkId.Value = apk.Id;
            sha.Value = digest;
            value.Value = JsonSerializer.Serialize(new ApiApkSummary(apk.Id, "scope.apk", apk.Package, 1, "1.0", digest,
                apk.Signers, 1, DateTimeOffset.UtcNow), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            command.ExecuteNonQuery();
        }

        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO api_install_batches(id,caller_id,request_id,idempotency_key,request_hash,apk_id,package_name,replace_app,status,created_at,finished_at)
            VALUES($batch,$owner,'scope-test-request',$batch,'scope-test-hash','apk-one',$package,0,'succeeded',$at,$at);
            INSERT INTO api_install_devices(batch_id,device_id,device_name,position,status)
            VALUES($batch,$device,$device,0,'succeeded');
            """;
        command.Parameters.AddWithValue("$owner", issued.Key.Id);
        command.Parameters.AddWithValue("$package", packageName);
        command.Parameters.AddWithValue("$at", createdAt);
        var batch = command.Parameters.AddWithValue("$batch", "");
        var batchDevice = command.Parameters.AddWithValue("$device", "");
        foreach (string device in new[] { "api-device", "group-peer", "other-device", "ungrouped" })
        {
            batch.Value = $"batch-{device}";
            batchDevice.Value = device;
            command.ExecuteNonQuery();
        }
    }

    var legacy = store.FindKey(issued.Key.Id)!.Policy;
    Require(!legacy.UseExpandedScopes, "旧记录缺少范围版本时应按旧规则读取。");
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", []);
    await RequireIdsAsync("/api/v3/apks", "items", "apkId", ["apk-one", "apk-two"]);
    await RequireStatusAsync("/api/v3/apks/apk-one", HttpStatusCode.Forbidden);

    legacy = legacy with { DeviceGroups = ["测试分组"], DeviceIds = ["api-device", "other-device"] };
    store.SaveKey(issued.Key.Id, legacy with { Enabled = false });
    await RequireStatusAsync("/api/v3/devices", HttpStatusCode.Unauthorized);
    secret = store.RotateKey(issued.Key.Id).Secret;
    store.SaveKey(issued.Key.Id, store.FindKey(issued.Key.Id)!.Policy with { Enabled = true });
    Require(!store.FindKey(issued.Key.Id)!.Policy.UseExpandedScopes, "轮换或启停不能迁移旧权限。");
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", ["api-device", "group-peer", "other-device"]);
    await RequireIdsAsync("/api/v3/apk-install-tasks", "items", "taskId", ["batch-api-device", "batch-group-peer", "batch-other-device"]);

    var expanded = legacy with { UseExpandedScopes = true, Permissions = legacy.Permissions | ApiPermission.GetApk };
    Expect<ArgumentException>(() => store.SaveKey(issued.Key.Id, expanded with { Permissions = (ApiPermission)(1 << 30) }));
    Require(!store.FindKey(issued.Key.Id)!.Policy.UseExpandedScopes, "拒绝保存时不能迁移旧权限。");
    store.SaveKey(issued.Key.Id, expanded);
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", ["api-device"]);
    await RequireIdsAsync("/api/v3/apk-install-tasks?limit=1", "items", "taskId", ["batch-api-device"]);
    await RequireStatusAsync("/api/v3/apk-install-tasks/batch-api-device", HttpStatusCode.OK);
    await RequireStatusAsync("/api/v3/apk-install-tasks/batch-other-device", HttpStatusCode.Forbidden);
    await RequireIdsAsync("/api/v3/apks?limit=2", "items", "apkId", ["apk-one", "apk-two"]);
    await RequireStatusAsync("/api/v3/apks/apk-two", HttpStatusCode.OK);
    await RequireStatusAsync("/api/v3/apks/apk-unsigned", HttpStatusCode.Forbidden);
    await RequireStatusAsync("/api/v3/apks/apk-protected", HttpStatusCode.Forbidden);

    store.SaveKey(issued.Key.Id, expanded with { DeviceIds = [], Permissions = expanded.Permissions & ~ApiPermission.ListApks });
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", ["api-device", "group-peer"]);
    await RequireStatusAsync("/api/v3/apks", HttpStatusCode.Forbidden);
    await RequireStatusAsync("/api/v3/apks/apk-two", HttpStatusCode.OK);

    store.SaveKey(issued.Key.Id, expanded with { DeviceGroups = [], DeviceIds = ["other-device"] });
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", ["other-device"]);
    store.SaveKey(issued.Key.Id, expanded with { DeviceGroups = [""], DeviceIds = [] });
    await RequireIdsAsync("/api/v3/devices", "devices", "deviceId", ["ungrouped"]);
    await RequireIdsAsync("/api/v3/apk-install-tasks", "items", "taskId", ["batch-ungrouped"]);

    async Task RequireIdsAsync(string path, string items, string field, string[] expected)
    {
        using var response = await GetAsync(path);
        Require(response.IsSuccessStatusCode, $"读取 {path} 失败，状态码 {(int)response.StatusCode}。");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = document.RootElement.GetProperty(items).EnumerateArray().Select(item => item.GetProperty(field).GetString());
        Require(ids.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
            $"{path} 返回范围应为 [{string.Join(", ", expected)}]。");
    }

    async Task RequireStatusAsync(string path, HttpStatusCode expected)
    {
        using var response = await GetAsync(path);
        Require(response.StatusCode == expected, $"{path} 应返回 {(int)expected}，实际返回 {(int)response.StatusCode}。");
    }

    async Task<HttpResponseMessage> GetAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Authorization", $"Bearer {secret}");
        return await client.SendAsync(request);
    }
}

static void Expect<TException>(Action action) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }
    throw new Exception($"预期发生 {typeof(TException).Name}。");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

sealed class TestCallbackHandler(string secret = "") : HttpMessageHandler
{
    public string Secret { private get; set; } = secret;
    public ConcurrentDictionary<string, int> Deliveries { get; } = new(StringComparer.Ordinal);
    public Func<CancellationToken, Task>? BeforeResponse { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var eventId = request.Headers.GetValues("X-Mirror-Event-Id").Single();
        Deliveries.AddOrUpdate(eventId, 1, static (_, count) => count + 1);
        var timestamp = request.Headers.GetValues("X-Mirror-Timestamp").Single();
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Base64Url.DecodeFromChars(Secret),
            Encoding.UTF8.GetBytes($"{timestamp}.{body}")));
        if (request.Headers.GetValues("X-Mirror-Signature").Single() != $"sha256={expected}")
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (BeforeResponse is not null)
            await BeforeResponse(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"received":true,"authorization":"hidden-test"}""", Encoding.UTF8, "application/json")
        };
    }
}
