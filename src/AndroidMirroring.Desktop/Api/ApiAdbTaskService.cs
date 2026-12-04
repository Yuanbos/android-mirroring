using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace AndroidMirroring.Desktop;

internal sealed record ApiAdbCommand(string Name, string Category, string Description,
    bool SupportsInstant = false, bool SupportsDeferred = false, bool UsesApkEndpoint = false)
{
    internal bool HasApiSwitch => SupportsInstant || SupportsDeferred || UsesApkEndpoint;
}

internal sealed record ApiAdbTask(string TaskId, string Command, string Status, string RequestId,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, IReadOnlyList<ApiAdbDeviceResult> Devices);

internal sealed record ApiAdbDeviceResult(string DeviceId, string DeviceName, string Status, int? ExitCode,
    long? DurationMs, string? Output, bool OutputTruncated, string? ErrorCode);

internal sealed class ApiAdbTaskService : IAsyncDisposable
{
    private const int MaximumTargets = 50;
    private const int MaximumPendingDevices = 500;
    private const int MaximumPendingDevicesPerKey = 100;
    private const int RetainedCompletedTasks = 500;
    private const int MaximumOutputCharacters = 8 * 1024;
    private static readonly TimeSpan MaximumQueueWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectionWait = TimeSpan.FromSeconds(60);
    private const string UninstallKeyPrefix = "apk-uninstall:";
    private const string AdbTruncationMarker = "\n[输出已截断]";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly LocalDatabase _database;
    private readonly AdbClient _adb;
    private readonly DeviceOperationQueue _operations;
    private readonly ApiStore _store;
    private readonly ApiAdbResources? _resources;
    private readonly ApiCallbackDispatcher? _callbacks;
    private readonly SemaphoreSlim _probeSlots = new(4, 4);
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifecycle = new();
    private Task? _worker;
    private bool _disposed;

    internal static IReadOnlyList<ApiAdbCommand> Commands { get; } = Array.AsReadOnly<ApiAdbCommand>(
    [
        new("devices", "通用", "列出连接的设备"),
        new("help", "通用", "显示 ADB 使用说明"),
        new("version", "通用", "显示 ADB 版本"),
        new("connect", "网络", "连接已登记设备", SupportsDeferred: true),
        new("disconnect", "网络", "断开已核实的无线设备", SupportsDeferred: true),
        new("pair", "网络", "配对无线调试设备"),
        new("forward", "网络", "配置正向端口转发"),
        new("reverse", "网络", "配置反向端口转发"),
        new("mdns", "网络", "查看 mDNS 状态和服务"),
        new("push", "文件传输", "发送已登记文件到设备工作目录", SupportsDeferred: true),
        new("pull", "文件传输", "从设备工作目录读取文件", SupportsDeferred: true),
        new("sync", "文件传输", "同步 Android 构建产物"),
        new("shell", "Shell", "执行经过参数校验的设备子命令", SupportsInstant: true, SupportsDeferred: true),
        new("emu", "Shell", "控制模拟器"),
        new("install", "应用安装", "安装已审核 APK", UsesApkEndpoint: true),
        new("install-multiple", "应用安装", "安装已审核的拆分 APK 集合", UsesApkEndpoint: true),
        new("install-multi-package", "应用安装", "安装已审核的多应用 APK 集合", UsesApkEndpoint: true),
        new("uninstall", "应用安装", "卸载当前 Android 用户的第三方应用", UsesApkEndpoint: true),
        new("bugreport", "调试", "导出错误报告", SupportsDeferred: true),
        new("jdwp", "调试", "查询可调试进程"),
        new("logcat", "调试", "读取有限行数的设备诊断日志", SupportsInstant: true, SupportsDeferred: true),
        new("server-status", "调试", "查看 ADB 服务状态"),
        new("disable-verity", "安全", "停用完整性校验"),
        new("enable-verity", "安全", "启用完整性校验"),
        new("keygen", "安全", "生成 ADB 密钥"),
        new("wait-for", "脚本", "等待已登记设备上线", SupportsDeferred: true),
        new("get-state", "脚本", "核实已登记设备的 ADB 连接", SupportsInstant: true, SupportsDeferred: true),
        new("get-serialno", "脚本", "读取已登记设备的 ADB 序列号", SupportsInstant: true, SupportsDeferred: true),
        new("get-devpath", "脚本", "查询设备路径"),
        new("remount", "脚本", "重新挂载系统分区"),
        new("reboot", "脚本", "普通重启并观察设备上线", SupportsDeferred: true),
        new("sideload", "脚本", "从恢复模式安装更新"),
        new("root", "脚本", "以 Root 身份重启设备端 ADB"),
        new("unroot", "脚本", "以普通身份重启设备端 ADB"),
        new("usb", "脚本", "切换设备端 ADB 至 USB"),
        new("tcpip", "脚本", "切换设备端 ADB 至 TCP"),
        new("start-server", "内部调试", "启动本机 ADB 服务"),
        new("kill-server", "内部调试", "停止本机 ADB 服务"),
        new("reconnect", "内部调试", "重连已核实的无线设备", SupportsDeferred: true),
        new("attach", "USB", "接管 USB 设备"),
        new("detach", "USB", "释放 USB 设备"),
        new("host-features", "功能查询", "列出主机可用功能"),
        new("features", "功能查询", "列出主机和设备共有功能", SupportsInstant: true, SupportsDeferred: true)
    ]);

    internal ApiAdbTaskService(LocalDatabase database, AdbClient adb, DeviceOperationQueue operations, ApiStore store,
        ApiAdbResources? resources = null, ApiCallbackDispatcher? callbacks = null)
    {
        _database = database;
        _adb = adb;
        _operations = operations;
        _store = store;
        _resources = resources;
        _callbacks = callbacks;
        using var connection = database.Open();
        Execute(connection, null, """
            CREATE TABLE IF NOT EXISTS api_adb_tasks (
                id TEXT PRIMARY KEY, owner_id TEXT NOT NULL, request_id TEXT NOT NULL,
                idempotency_key TEXT NOT NULL, request_hash TEXT NOT NULL, command_name TEXT NOT NULL,
                adb_args TEXT NOT NULL, instant INTEGER NOT NULL, activation_version INTEGER NOT NULL,
                submission_permission INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL, created_at TEXT NOT NULL, completed_at TEXT,
                UNIQUE(owner_id, idempotency_key)
            );
            CREATE TABLE IF NOT EXISTS api_adb_task_devices (
                task_id TEXT NOT NULL, device_id TEXT NOT NULL, device_name TEXT NOT NULL,
                fingerprint TEXT NOT NULL, position INTEGER NOT NULL, status TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0, exit_code INTEGER, duration_ms INTEGER, output TEXT,
                truncated INTEGER NOT NULL DEFAULT 0, error_code TEXT, mutation_started INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(task_id, device_id)
            );
            CREATE INDEX IF NOT EXISTS api_adb_task_devices_status ON api_adb_task_devices(status);
            CREATE INDEX IF NOT EXISTS api_adb_tasks_completed ON api_adb_tasks(status, completed_at);
            """);
        MigrateStoredTasks(connection);
    }

    private static void MigrateStoredTasks(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var schema = Command(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM pragma_table_info('api_adb_tasks') WHERE name='action_id')");
        if ((long)schema.ExecuteScalar()! != 0)
        {
            // 保留历史任务和结果，退役旧参数格式中未完成的设备作业。
            Execute(connection, transaction, """
                ALTER TABLE api_adb_tasks RENAME COLUMN action_id TO command_name;
                ALTER TABLE api_adb_tasks RENAME COLUMN parameters TO adb_args;
                UPDATE api_adb_task_devices SET status='skipped',error_code='COMMAND_FORMAT_RETIRED'
                WHERE status IN ('queued','running');
                UPDATE api_adb_tasks SET
                    command_name=CASE WHEN command_name='device.connection.read' THEN 'get-state' ELSE 'shell' END,
                    adb_args='[]', idempotency_key='$retired$' || idempotency_key;
                UPDATE api_adb_tasks SET status='completed',completed_at=$finished WHERE status IN ('queued','running');
                """, ("$finished", FormatDate(DateTimeOffset.UtcNow)));
        }
        schema.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('api_adb_tasks') WHERE name='submission_permission')";
        if ((long)schema.ExecuteScalar()! == 0)
            Execute(connection, transaction, "ALTER TABLE api_adb_tasks ADD COLUMN submission_permission INTEGER NOT NULL DEFAULT 0");
        schema.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('api_adb_task_devices') WHERE name='mutation_started')";
        if ((long)schema.ExecuteScalar()! == 0)
            Execute(connection, transaction, "ALTER TABLE api_adb_task_devices ADD COLUMN mutation_started INTEGER NOT NULL DEFAULT 0");
        // 原通用卸载入口已退役。尚未发出的操作不再重试，已发出的操作由恢复逻辑标记待核实。
        Execute(connection, transaction, """
            UPDATE api_adb_tasks SET idempotency_key=
                CASE WHEN submission_permission=$uninstall THEN $prefix ELSE 'retired-adb-uninstall:' END || idempotency_key
            WHERE command_name='uninstall' AND instr(idempotency_key, ':')=0;
            UPDATE api_adb_task_devices SET status='skipped',error_code='APK_UNINSTALL_ROUTE_RETIRED'
            WHERE status IN ('queued','running') AND mutation_started=0 AND task_id IN (
                SELECT id FROM api_adb_tasks WHERE command_name='uninstall' AND submission_permission<>$uninstall
                    AND status IN ('queued','running'));
            UPDATE api_adb_tasks SET status='completed',completed_at=$finished
            WHERE command_name='uninstall' AND submission_permission<>$uninstall AND status IN ('queued','running')
                AND NOT EXISTS(SELECT 1 FROM api_adb_task_devices d WHERE d.task_id=api_adb_tasks.id AND d.status IN ('queued','running'));
            """, ("$uninstall", (int)ApiPermission.CreateUninstallTask), ("$prefix", UninstallKeyPrefix),
            ("$finished", FormatDate(DateTimeOffset.UtcNow)));
        transaction.Commit();
    }

    internal void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _worker ??= Task.Run(() => RunWorkerAsync(_stop.Token));
        }
    }

    internal bool HasActiveTasks()
    {
        lock (_lifecycle)
            if (_worker is not { IsCompleted: false })
                return false;
        using var connection = _database.Open();
        using var command = Command(connection, null,
            "SELECT EXISTS(SELECT 1 FROM api_adb_task_devices WHERE status IN ('queued', 'running'))");
        return (long)command.ExecuteScalar()! != 0;
    }

    internal Task<ApiAdbTask> SubmitAsync(ApiKeyInfo caller, string requestId, string idempotencyKey, string[] adbArgs,
        string[] deviceIds, bool instant, CancellationToken cancellationToken, ApiPermission? submissionPermission = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (idempotencyKey is not { Length: >= 1 and <= 128 } ||
            !idempotencyKey.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
            throw new ApiRequestException(400, "idempotency_key_required", "请提供有效的 Idempotency-Key。");
        if (deviceIds is not { Length: >= 1 and <= MaximumTargets } || deviceIds.Any(id => !IsIdentifier(id)))
            throw new ApiRequestException(400, "invalid_devices", "请选择 1 至 50 台已登记设备。");
        ApiPermission source = submissionPermission ?? ApiPermission.None;
        bool uninstall = source == ApiPermission.CreateUninstallTask;
        var arguments = ValidateArgs(adbArgs, uninstall);
        string commandName = arguments[0];
        string storedKey = uninstall ? UninstallKeyPrefix + idempotencyKey : idempotencyKey;
        var targets = deviceIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var argumentsJson = JsonSerializer.Serialize(arguments, JsonOptions);
        // 通用即时、延时共享原有幂等范围，专用接口的权限范围单独计入请求摘要。
        byte[] request = source == ApiPermission.None
            ? JsonSerializer.SerializeToUtf8Bytes(new { adbArgs = arguments, targets }, JsonOptions)
            : JsonSerializer.SerializeToUtf8Bytes(new { adbArgs = arguments, targets, source }, JsonOptions);
        var requestHash = Convert.ToHexString(SHA256.HashData(request));
        var taskId = Guid.NewGuid().ToString("N");

        using (var connection = _database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            var key = RequireSameCredential(caller);
            RequireTaskCommand(key, arguments, instant, source);
            var registered = LoadDevices(connection, transaction, targets);
            foreach (string id in targets)
            {
                var device = RequireDevice(key, registered.GetValueOrDefault(id), requireEnabled: true).Entry;
                if (commandName is "disconnect" or "reconnect")
                    _ = RequireWifiEndpoint(device);
            }

            using var existingCommand = Command(connection, transaction, """
                SELECT id, request_hash FROM api_adb_tasks WHERE owner_id=$owner AND idempotency_key=$key
                """, ("$owner", key.Id), ("$key", storedKey));
            using (var existing = existingCommand.ExecuteReader())
            {
                if (existing.Read())
                {
                    if (existing.GetString(1) != requestHash)
                        throw new ApiRequestException(409, "idempotency_conflict", "该幂等键已用于不同的 ADB 请求。");
                    taskId = existing.GetString(0);
                }
                else
                {
                    existing.Close();
                    RequireQueueCapacity(connection, transaction, key.Id, targets.Length, uninstall);
                    Execute(connection, transaction, """
                        INSERT INTO api_adb_tasks(id,owner_id,request_id,idempotency_key,request_hash,command_name,adb_args,
                            instant,activation_version,submission_permission,status,created_at)
                        VALUES($id,$owner,$request,$key,$hash,$command,$args,$instant,$activation,$permission,'queued',$created)
                        """, ("$id", taskId), ("$owner", key.Id), ("$request", requestId), ("$key", storedKey),
                        ("$hash", requestHash), ("$command", commandName), ("$args", argumentsJson), ("$instant", instant),
                        ("$activation", key.ActivationVersion), ("$permission", (int)source), ("$created", FormatDate(DateTimeOffset.UtcNow)));
                    for (int position = 0; position < targets.Length; position++)
                    {
                        var target = registered[targets[position]];
                        Execute(connection, transaction, """
                            INSERT INTO api_adb_task_devices(task_id,device_id,device_name,fingerprint,position,status)
                            VALUES($task,$device,$name,$fingerprint,$position,'queued')
                            """, ("$task", taskId), ("$device", target.Entry.Id), ("$name", target.Entry.Name),
                            ("$fingerprint", target.Fingerprint), ("$position", position));
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        _wake.Writer.TryWrite(0);
        return Task.FromResult(ReadSnapshot(taskId, RequireSameCredential(caller), instant, uninstall: uninstall));
    }

    internal ApiAdbTask Read(string taskId, ApiKeyInfo caller)
    {
        var key = RequireSameCredential(caller);
        if (!key.HasPermission(ApiPermission.GetAdbTask))
            throw new ApiRequestException(403, "permission_denied", "API 密钥没有查询 ADB 任务结果的权限。");
        return ReadSnapshot(taskId, key, instant: null, includeOutput: true);
    }

    internal ApiAdbTask ReadForStream(string taskId, ApiKeyInfo caller) =>
        ReadSnapshot(taskId, RequireSameCredential(caller), instant: true);

    internal ApiAdbTask ReadUninstall(string taskId, ApiKeyInfo caller)
    {
        var key = RequireSameCredential(caller);
        if (!key.HasPermission(ApiPermission.GetUninstallTask))
            throw new ApiRequestException(403, "permission_denied", "API 密钥没有查询卸载任务结果的权限。");
        return ReadSnapshot(taskId, key, instant: null, includeOutput: true, uninstall: true);
    }

    private ApiAdbTask ReadSnapshot(string taskId, ApiKeyInfo key, bool? instant, bool includeOutput = false, bool uninstall = false)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var taskCommand = Command(connection, transaction, """
            SELECT command_name,status,request_id,created_at,completed_at,adb_args,submission_permission
            FROM api_adb_tasks WHERE id=$id AND owner_id=$owner AND (command_name='uninstall')=$uninstall
            """, ("$id", taskId), ("$owner", key.Id), ("$uninstall", uninstall));
        ApiAdbTask task;
        using (var reader = taskCommand.ExecuteReader())
        {
            if (!reader.Read())
                throw new ApiRequestException(404, "task_not_found", uninstall ? "卸载任务不存在。" : "ADB 任务不存在。");
            task = new(taskId, reader.GetString(0), reader.GetString(1), reader.GetString(2),
                ParseDate(reader.GetString(3)), reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4)), []);
            if (instant is { } mode)
                RequireTaskCommand(key, ValidateArgs(JsonSerializer.Deserialize<string[]>(reader.GetString(5), JsonOptions), uninstall),
                    mode, (ApiPermission)reader.GetInt32(6));
        }
        var results = new List<ApiAdbDeviceResult>();
        var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var command = Command(connection, transaction, """
            SELECT device_id,device_name,status,exit_code,duration_ms,CASE WHEN $full THEN output END,truncated,error_code,fingerprint
            FROM api_adb_task_devices WHERE task_id=$task ORDER BY position
            """, ("$task", taskId), ("$full", includeOutput)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                results.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt64(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
                fingerprints.Add(reader.GetString(0), reader.GetString(8));
            }
        }
        var registered = LoadDevices(connection, transaction, fingerprints.Keys);
        foreach (var (id, fingerprint) in fingerprints)
            _ = RequireDevice(key, registered.GetValueOrDefault(id), requireEnabled: false, fingerprint);
        return task with { Devices = results };
    }

    private async Task RunWorkerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                RecoverInterruptedWork();
                await DispatchAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (SqliteException error)
            {
                Trace.TraceError("ADB 任务数据库暂不可用：{0}", error.SqliteErrorCode);
                try { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            }
        }
    }

    private async Task DispatchAsync(CancellationToken cancellationToken)
    {
        var workers = new List<Task>();
        int executing = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                for (int index = workers.Count - 1; index >= 0; index--)
                {
                    if (!workers[index].IsCompleted)
                        continue;
                    await workers[index].ConfigureAwait(false);
                    workers.RemoveAt(index);
                }
                int concurrency = Math.Clamp(_database.LoadSettings().MaxConcurrency, 1, MaximumTargets);
                bool hasBusyDevices = false;
                var expiresBefore = DateTimeOffset.UtcNow - MaximumQueueWait;
                foreach (var target in LoadQueue())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (target.CreatedAt <= expiresBefore)
                    {
                        SaveOutcome(target, new("skipped", ErrorCode: "ADB_QUEUE_TIMEOUT"), null, expectedStatus: "queued");
                        continue;
                    }
                    bool waitOnly = target.Command == "wait-for";
                    if (!waitOnly && Volatile.Read(ref executing) >= concurrency)
                        continue;
                    var lease = waitOnly ? null : _operations.TryAcquire(target.DeviceId, allowPending: true);
                    if (!waitOnly && lease is null)
                    {
                        hasBusyDevices = true;
                        continue;
                    }
                    try
                    {
                        Claim(target);
                    }
                    catch
                    {
                        lease?.Dispose();
                        throw;
                    }
                    if (!waitOnly)
                        Interlocked.Increment(ref executing);
                    workers.Add(RunTargetAsync(target, concurrency, lease, waitOnly ? null : ReleaseExecution, cancellationToken));
                }
                if (hasBusyDevices && Volatile.Read(ref executing) < concurrency)
                {
                    // 桌面操作结束时不会唤醒此通道，因此只在有忙设备时短暂等待重试。
                    using var retry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    retry.CancelAfter(TimeSpan.FromMilliseconds(250));
                    try { await _wake.Reader.ReadAsync(retry.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                }
                else
                {
                    await _wake.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        void ReleaseExecution()
        {
            Interlocked.Decrement(ref executing);
            _wake.Writer.TryWrite(0);
        }
    }

    private IReadOnlyList<WorkItem> LoadQueue()
    {
        using var connection = _database.Open();
        using var command = Command(connection, null, """
            SELECT d.task_id,d.device_id,d.fingerprint,t.owner_id,t.activation_version,t.command_name,t.adb_args,t.instant,
                t.created_at,t.submission_permission
            FROM api_adb_task_devices d JOIN api_adb_tasks t ON t.id=d.task_id
            WHERE d.status='queued' ORDER BY t.rowid,d.position LIMIT $limit
            """, ("$limit", MaximumPendingDevices));
        using var reader = command.ExecuteReader();
        var targets = new List<WorkItem>();
        while (reader.Read())
            targets.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetBoolean(7), ParseDate(reader.GetString(8)),
                (ApiPermission)reader.GetInt32(9)));
        return targets;
    }

    private void Claim(WorkItem target)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            UPDATE api_adb_task_devices SET status='running',attempts=attempts+1
            WHERE task_id=$task AND device_id=$device AND status='queued';
            UPDATE api_adb_tasks SET status='running' WHERE id=$task AND status='queued';
            """, ("$task", target.TaskId), ("$device", target.DeviceId));
        transaction.Commit();
    }

    private async Task RunTargetAsync(WorkItem target, int concurrency, IDisposable? lease, Action? releaseExecution,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        bool mutationStarted = false;
        try
        {
            TargetOutcome outcome;
            try
            {
                var arguments = ValidateArgs(JsonSerializer.Deserialize<string[]>(target.AdbArgs, JsonOptions),
                    uninstall: target.SubmissionPermission == ApiPermission.CreateUninstallTask);
                if (arguments[0] != target.Command)
                    throw InvalidArguments();
                if (_resources is null && arguments[0] is "push" or "pull" or "logcat" or "bugreport")
                    throw new ApiRequestException(503, "resource_service_unavailable", "文件与诊断服务不可用。");

                if (target.Command == "wait-for")
                {
                    outcome = await ObserveConnectionAsync(target, arguments, null, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    string? bootId = null;
                    DeviceEntry? observeAfterReboot = null;
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(target.Command switch
                        {
                            "bugreport" => 200,
                            "push" or "pull" => 70,
                            _ => 30
                        }));
                        using var slot = await _operations.AcquireBatchSlotAsync(concurrency, deadline.Token).ConfigureAwait(false);
                        var device = RequireCurrentTarget(target, arguments);
                        bool changesDevice = ChangesDevice(arguments);
                        if (changesDevice)
                            RequireDeviceAvailableForMutation(target.DeviceId);
                        var link = target.Command is "disconnect" or "reconnect"
                            ? await ProbeLinkAsync(RequireWifiEndpoint(device), target.Fingerprint, deadline.Token).ConfigureAwait(false)
                                ?? throw new ApiRequestException(409, "wifi_identity_unverified", "无线端点已断开或无法核实设备身份。")
                            : await _adb.ConnectAsync(device, _database.LoadSettings().PreferWired ? ConnectionKind.Wired : ConnectionKind.Wifi,
                                deadline.Token, rememberIdentity: false, requireRegisteredIdentity: true).ConfigureAwait(false);
                        RequireSameEndpoints(device, RequireCurrentTarget(target, arguments));

                        if (target.Command == "connect")
                        {
                            outcome = Connected(link);
                        }
                        else
                        {
                            string? uninstallUser = target.Command == "uninstall"
                                ? await RequireUninstallTargetAsync(link, arguments[^1], deadline.Token).ConfigureAwait(false)
                                : null;
                            if (target.Command == "reboot")
                                bootId = await ReadBootIdAsync(link, deadline.Token).ConfigureAwait(false);

                            if (target.Command is "uninstall" or "reboot")
                            {
                                var pinned = link.Kind == ConnectionKind.Wired
                                    ? device with { WifiEndpoint = null } : device with { WiredEndpoint = null };
                                await _adb.ConnectAsync(pinned, link.Kind, deadline.Token, rememberIdentity: false,
                                    requireRegisteredIdentity: true).ConfigureAwait(false);
                            }
                            if (uninstallUser is not null &&
                                await ReadCurrentUserAsync(link, deadline.Token).ConfigureAwait(false) != uninstallUser)
                                throw new ApiRequestException(409, "android_user_changed", "当前 Android 用户已切换。");
                            if (changesDevice && target.Command != "push")
                                RecordMutation();

                            if (target.Command == "reboot")
                            {
                                outcome = await SendRebootAsync(link, deadline.Token, cancellationToken).ConfigureAwait(false);
                                if (outcome.Status == "unknown")
                                    observeAfterReboot = device;
                            }
                            else if (uninstallUser is not null)
                            {
                                outcome = await RunUninstallAsync(link, arguments, uninstallUser, deadline.Token).ConfigureAwait(false);
                            }
                            else if (target.Command is "disconnect" or "reconnect")
                            {
                                outcome = await RunWifiChangeAsync(target, arguments, device, link, deadline.Token).ConfigureAwait(false);
                            }
                            else
                            {
                                outcome = await RunCommandAsync(target, link, arguments, deadline.Token,
                                    target.Command == "push" ? RecordMutation : null).ConfigureAwait(false);
                            }
                        }

                        void RecordMutation()
                        {
                            RequireSameEndpoints(device, RequireCurrentTarget(target, arguments));
                            RequireDeviceAvailableForMutation(target.DeviceId);
                            BeginMutation(target);
                            mutationStarted = true;
                        }
                    }
                    if (observeAfterReboot is not null)
                    {
                        // 重启发出后，等待上线不占用设备锁和任何执行名额。
                        ReleaseLease();
                        outcome = await ObserveConnectionAsync(target, arguments, observeAfterReboot, bootId, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (DeviceCommandInterruptedException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (ApiRequestException error)
            {
                outcome = new(mutationStarted ? "unknown" : "skipped", ErrorCode: error.Code.ToUpperInvariant());
            }
            catch (JsonException)
            {
                outcome = new("failed", ErrorCode: "INVALID_ADB_ARGS");
            }
            catch (Exception error) when (error is OperationCanceledException or DeviceCommandInterruptedException)
            {
                outcome = new(mutationStarted ? "unknown" : "failed", ErrorCode: "ADB_TIMEOUT");
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                outcome = new(mutationStarted ? "unknown" : "failed", ErrorCode: "ADB_CONNECTION_FAILED");
            }
            SaveOutcome(target, outcome, timer.ElapsedMilliseconds, mutationStarted: mutationStarted);
        }
        finally
        {
            ReleaseLease();
            _wake.Writer.TryWrite(0);
        }

        void ReleaseLease()
        {
            lease?.Dispose();
            lease = null;
            releaseExecution?.Invoke();
            releaseExecution = null;
        }
    }

    private async Task<TargetOutcome> RunCommandAsync(WorkItem target, DeviceLink link, string[] arguments,
        CancellationToken cancellationToken, Action? beginMutation)
    {
        if (arguments[0] == "get-state")
            return Connected(link);
        if (arguments[0] is "push" or "pull" or "logcat" or "bugreport")
        {
            var resources = _resources ?? throw new ApiRequestException(503, "resource_service_unavailable", "文件与诊断服务不可用。");
            var result = await resources.ExecuteAsync(target.OwnerId, target.DeviceId, link, arguments, cancellationToken, beginMutation)
                .ConfigureAwait(false);
            return new(result.Status, result.ExitCode, result.Output, result.OutputTruncated, result.ErrorCode);
        }

        var response = await _adb.RunForDeviceAsync(link, arguments, cancellationToken).ConfigureAwait(false);
        if (response.ExitCode != 0)
            return ChangesDevice(arguments) && AdbClient.IsUncertainDeviceResult(response)
                ? new("unknown", response.ExitCode, ErrorCode: "COMMAND_OUTCOME_UNKNOWN") : CommandFailed(response);

        if (arguments[0] == "get-serialno")
        {
            string serial = response.Output.Split('\n', 2)[0].Trim();
            return serial is "" or "unknown"
                ? new("failed", 0, ErrorCode: "SERIAL_UNAVAILABLE")
                : Success(new { serial = serial[..Math.Min(160, serial.Length)] }, serial.Length > 160);
        }
        if (arguments[0] == "features")
        {
            var features = response.Output.Split([',', '\r', '\n'], StringSplitOptions.TrimEntries |
                StringSplitOptions.RemoveEmptyEntries).Where(IsIdentifier).Take(65).ToArray();
            return Success(new { features = features.Take(64).ToArray() },
                features.Length > 64 || response.Output.EndsWith(AdbTruncationMarker, StringComparison.Ordinal));
        }
        if (arguments is ["shell", "input", "keyevent", var keyCode])
            return Success(new { keyCode, dispatched = true });
        if (arguments is ["shell", "pm", "list", "packages"])
            return ReadPackages(response.Output);
        if (arguments is ["shell", "dumpsys", "package", var packageName])
            return ReadPackageVersion(packageName, response.Output);
        if (arguments is ["shell", "dumpsys", "battery"])
            return ReadBattery(response.Output);
        string value = response.Output.Trim();
        if (arguments[1] == "getprop")
            value = value.Split('\n', 2)[0].Trim();
        return Success(new { property = arguments[2], value = value[..Math.Min(256, value.Length)] },
            value.Length > 256 || response.Output.EndsWith(AdbTruncationMarker, StringComparison.Ordinal));
    }

    private static TargetOutcome ReadBattery(string output)
    {
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            int separator = line.IndexOf(':');
            if (separator < 0)
                continue;
            string name = line[..separator].Trim();
            if (name is "level" or "scale" or "status" or "temperature" &&
                int.TryParse(line.AsSpan(separator + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                values[name] = value;
        }
        return values.Count > 0 ? Success(values) : new("failed", 0, ErrorCode: "BATTERY_UNAVAILABLE");
    }

    private async Task<DeviceLink?> ProbeLinkAsync(DeviceLink link, string fingerprint, CancellationToken cancellationToken)
    {
        await _probeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await _adb.RunAsync(["-s", link.AdbSerial, "get-state"], cancellationToken, TimeSpan.FromSeconds(4))
                .ConfigureAwait(false);
            if (!AdbClient.IsDeviceReady(state))
                return null;
            var reported = await _adb.ReadDiscoveredFingerprintAsync(new(link.Endpoint, "", link.Kind, true), cancellationToken)
                .ConfigureAwait(false);
            return reported == fingerprint ? link : null;
        }
        catch (DeviceCommandInterruptedException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _probeSlots.Release();
        }
    }

    private async Task<TargetOutcome> ObserveConnectionAsync(WorkItem target, string[] arguments, DeviceEntry? rebootedDevice,
        string? previousBootId, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ConnectionWait);
        bool observedOffline = false;
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var device = RequireCurrentTarget(target, arguments);
                if (rebootedDevice is not null)
                    RequireSameEndpoints(rebootedDevice, device);
                DeviceLink? connected = null;
                if (device.WiredEndpoint is { } wired)
                    connected = await ProbeLinkAsync(new(wired, ConnectionKind.Wired), target.Fingerprint, deadline.Token).ConfigureAwait(false);
                if (connected is null && device.WifiEndpoint is { } wifi)
                    connected = await ProbeLinkAsync(new(wifi, ConnectionKind.Wifi), target.Fingerprint, deadline.Token).ConfigureAwait(false);
                if (connected is null)
                {
                    observedOffline = true;
                }
                else if (rebootedDevice is null)
                {
                    return Connected(connected);
                }
                else
                {
                    await _probeSlots.WaitAsync(deadline.Token).ConfigureAwait(false);
                    try
                    {
                        var bootId = await ReadBootIdAsync(connected, deadline.Token).ConfigureAwait(false);
                        bool restarted = previousBootId is null ? observedOffline : bootId is not null && bootId != previousBootId;
                        if (restarted)
                        {
                            var boot = await _adb.RunAsync(["-s", connected.AdbSerial, "shell", "getprop", "sys.boot_completed"],
                                deadline.Token, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                            if (boot.ExitCode == 0 && boot.Output.Trim() == "1")
                                return Success(new { rebootSent = true, online = true });
                        }
                    }
                    catch (DeviceCommandInterruptedException) when (!deadline.IsCancellationRequested) { }
                    finally
                    {
                        _probeSlots.Release();
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or DeviceCommandInterruptedException &&
                                      deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return rebootedDevice is null
                ? new("failed", ErrorCode: "DEVICE_ONLINE_TIMEOUT")
                : new("unknown", Output: JsonSerializer.Serialize(new { rebootSent = true, online = false }, JsonOptions),
                    ErrorCode: "REBOOT_NOT_VERIFIED");
        }
    }

    private async Task<string?> ReadBootIdAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _adb.RunAsync(["-s", link.AdbSerial, "shell", "cat", "/proc/sys/kernel/random/boot_id"],
                cancellationToken, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            return result.ExitCode == 0 && Guid.TryParse(result.Output.Trim(), out var id) ? id.ToString("D") : null;
        }
        catch (DeviceCommandInterruptedException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<TargetOutcome> SendRebootAsync(DeviceLink link, CancellationToken deadline, CancellationToken lifetime)
    {
        try
        {
            var result = await _adb.RunAsync(["-s", link.AdbSerial, "reboot"], deadline, TimeSpan.FromSeconds(8))
                .ConfigureAwait(false);
            if (result.ExitCode != 0 && !AdbClient.IsUncertainDeviceResult(result))
                return CommandFailed(result);
        }
        catch (DeviceCommandInterruptedException) when (!lifetime.IsCancellationRequested)
        {
            // 重启可能已被设备接收，后续只核实状态。
        }
        return new("unknown", ErrorCode: "REBOOT_NOT_VERIFIED");
    }

    private async Task<string> RequireUninstallTargetAsync(DeviceLink link, string packageName, CancellationToken cancellationToken)
    {
        string userId = await ReadCurrentUserAsync(link, cancellationToken).ConfigureAwait(false);
        var installed = await _adb.RunForDeviceAsync(link, ["shell", "pm", "list", "packages", "-3", "--user", userId, packageName],
            cancellationToken).ConfigureAwait(false);
        if (installed.ExitCode != 0 || !installed.Output.Split('\n', StringSplitOptions.TrimEntries)
                .Contains($"package:{packageName}", StringComparer.Ordinal))
            throw new ApiRequestException(409, "app_not_user_installed", "当前用户没有安装此第三方应用。");
        return userId;
    }

    private async Task<string> ReadCurrentUserAsync(DeviceLink link, CancellationToken cancellationToken)
    {
        var user = await _adb.RunForDeviceAsync(link, ["shell", "am", "get-current-user"], cancellationToken).ConfigureAwait(false);
        return user.ExitCode == 0 && int.TryParse(user.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            ? id.ToString(CultureInfo.InvariantCulture)
            : throw new ApiRequestException(409, "android_user_unavailable", "无法确认当前 Android 用户。");
    }

    private async Task<TargetOutcome> RunUninstallAsync(DeviceLink link, string[] arguments, string userId,
        CancellationToken cancellationToken)
    {
        bool keepData = arguments.Length == 3;
        var result = await _adb.RunForDeviceAsync(link, keepData
            ? ["shell", "pm", "uninstall", "-k", "--user", userId, arguments[^1]]
            : ["shell", "pm", "uninstall", "--user", userId, arguments[^1]], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0 && result.Output.Split('\n', StringSplitOptions.TrimEntries).Contains("Success", StringComparer.Ordinal))
            return Success(new { packageName = arguments[^1], keepData });
        if ((result.Output + result.Error).Contains("Failure [", StringComparison.Ordinal))
            return CommandFailed(result);
        return new("unknown", result.ExitCode, ErrorCode: "UNINSTALL_OUTCOME_UNKNOWN");
    }

    private async Task<TargetOutcome> RunWifiChangeAsync(WorkItem target, string[] arguments, DeviceEntry device,
        DeviceLink link, CancellationToken cancellationToken)
    {
        var result = await _adb.RunAsync(["disconnect", link.AdbSerial], cancellationToken, TimeSpan.FromSeconds(6))
            .ConfigureAwait(false);
        if (result.ExitCode != 0 || !result.Output.Trim().Equals($"disconnected {link.AdbSerial}", StringComparison.OrdinalIgnoreCase))
            return new("unknown", result.ExitCode, ErrorCode: "DISCONNECT_NOT_VERIFIED");
        if (target.Command == "disconnect")
            return Success(new { connected = false, connectionType = "wifi" });

        var latest = RequireCurrentTarget(target, arguments);
        RequireSameEndpoints(device, latest);
        var connected = await _adb.ConnectAsync(latest with { WiredEndpoint = null }, ConnectionKind.Wifi, cancellationToken,
            rememberIdentity: false, requireRegisteredIdentity: true).ConfigureAwait(false);
        RequireSameEndpoints(device, RequireCurrentTarget(target, arguments));
        return Connected(connected);
    }

    private static DeviceLink RequireWifiEndpoint(DeviceEntry device) =>
        device.WifiEndpoint is { } endpoint && !endpoint.StartsWith("usb:", StringComparison.OrdinalIgnoreCase)
            ? new(endpoint, ConnectionKind.Wifi)
            : throw new ApiRequestException(409, "wifi_endpoint_required", "此命令仅支持已登记的无线端点。");

    private static void RequireSameEndpoints(DeviceEntry original, DeviceEntry current)
    {
        if (original.WiredEndpoint != current.WiredEndpoint || original.WifiEndpoint != current.WifiEndpoint)
            throw new ApiRequestException(409, "device_changed", "设备连接设置已变化。");
    }

    private static TargetOutcome Connected(DeviceLink link) =>
        Success(new { connected = true, connectionType = link.Kind == ConnectionKind.Wired ? "wired" : "wifi" });

    private static TargetOutcome ReadPackages(string output)
    {
        var packages = new HashSet<string>(StringComparer.Ordinal);
        int retained = 48;
        bool truncated = output.EndsWith(AdbTruncationMarker, StringComparison.Ordinal);
        using var lines = new StringReader(truncated ? RemoveIncompleteLastLine(output) : output);
        while (lines.ReadLine() is { } line)
        {
            if (!line.StartsWith("package:", StringComparison.Ordinal))
                continue;
            string name = line[8..].Trim();
            if (!IsPackageName(name) || packages.Contains(name))
                continue;
            retained += name.Length + 3;
            if (retained > MaximumOutputCharacters)
            {
                truncated = true;
                break;
            }
            packages.Add(name);
        }
        return Success(new { packages = packages.Order(StringComparer.Ordinal).ToArray() }, truncated);
    }

    private static TargetOutcome ReadPackageVersion(string packageName, string output)
    {
        long? versionCode = null;
        string? versionName = null;
        bool truncated = output.EndsWith(AdbTruncationMarker, StringComparison.Ordinal);
        using var lines = new StringReader(truncated ? RemoveIncompleteLastLine(output) : output);
        while (lines.ReadLine() is { } line)
        {
            var value = line.AsSpan().Trim();
            if (versionCode is null && value.StartsWith("versionCode=", StringComparison.Ordinal))
            {
                var code = value[12..];
                int end = code.IndexOf(' ');
                if (end >= 0)
                    code = code[..end];
                if (long.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed))
                    versionCode = parsed;
            }
            else if (versionName is null && value.StartsWith("versionName=", StringComparison.Ordinal))
            {
                var name = value[12..];
                truncated |= name.Length > 256;
                versionName = name[..Math.Min(256, name.Length)].ToString();
            }
            if (versionCode != null && versionName != null)
                break;
        }
        return versionCode == null ? new("failed", 0, OutputTruncated: truncated, ErrorCode: "PACKAGE_VERSION_UNAVAILABLE")
            : Success(new { packageName, versionCode, versionName }, truncated);
    }

    private static string RemoveIncompleteLastLine(string output)
    {
        int last = output.Length - AdbTruncationMarker.Length - 1;
        int end = last < 0 ? -1 : output.LastIndexOf('\n', last);
        return end < 0 ? "" : output[..end];
    }

    private DeviceEntry RequireCurrentTarget(WorkItem target, string[] arguments)
    {
        var key = RequireActiveKey(target.OwnerId);
        if (key.ActivationVersion != target.ActivationVersion)
            throw new ApiRequestException(403, "key_activation_changed", "API 密钥在任务提交后曾停用或撤销。");
        RequireTaskCommand(key, arguments, target.Instant, target.SubmissionPermission);
        using var connection = _database.Open();
        var registered = LoadDevices(connection, null, [target.DeviceId]);
        return RequireDevice(key, registered.GetValueOrDefault(target.DeviceId), requireEnabled: true, target.Fingerprint).Entry;
    }

    private ApiKeyInfo RequireActiveKey(string id) => _store.FindKey(id) is { IsActive: true } key ? key
        : throw new ApiRequestException(403, "permission_denied", "API 密钥已停用、已过期或已撤销。");

    private ApiKeyInfo RequireSameCredential(ApiKeyInfo caller)
    {
        var key = RequireActiveKey(caller.Id);
        if (key.ActivationVersion != caller.ActivationVersion || key.Suffix != caller.Suffix)
            throw new ApiRequestException(403, "key_activation_changed", "API 密钥状态已变化。");
        return key;
    }

    private void RequireTaskCommand(ApiKeyInfo key, string[] arguments, bool instant, ApiPermission source)
    {
        string commandName = arguments[0];
        bool navigation = arguments is ["shell", "input", ..];
        ApiPermission additional = navigation ? ApiPermission.CreateDeviceNavigationTask : commandName switch
        {
            "connect" or "disconnect" or "reconnect" => ApiPermission.CreateDeviceConnectionTask,
            "uninstall" => ApiPermission.CreateUninstallTask,
            "logcat" or "bugreport" => ApiPermission.CollectAdbDiagnostics,
            _ => ApiPermission.None
        };
        if ((navigation || additional is ApiPermission.CreateDeviceConnectionTask or ApiPermission.CreateUninstallTask) && source != additional ||
            source != ApiPermission.None && (source != additional || instant))
            throw new ApiRequestException(403, "dedicated_endpoint_required", "该命令须使用专用延时接口。");
        var endpoint = source != ApiPermission.None ? source :
            instant ? ApiPermission.CreateInstantAdbTask : ApiPermission.CreateAdbTask;
        if (!key.HasPermission(endpoint | additional))
            throw new ApiRequestException(403, "permission_denied", "API 密钥没有提交该类型 ADB 任务的权限。");
        var settings = _store.LoadSettings();
        if (source == ApiPermission.CreateUninstallTask)
            RequireApkCommand(settings, commandName);
        else
            RequireCommand(key, settings, commandName, instant);
    }

    internal static void RequireCommand(ApiKeyInfo key, ApiServerSettings settings, string commandName, bool instant)
    {
        var command = Commands.FirstOrDefault(item => item.Name == commandName);
        if (command == null || !(instant ? command.SupportsInstant : command.SupportsDeferred))
            throw new ApiRequestException(403, "command_mode_not_supported", "该 ADB 命令不支持所选调用方式。");
        RequireEnabledCommand(settings, commandName);
        if (!key.IsActive || (instant ? key.Policy.InstantAdbCommands : key.Policy.DeferredAdbCommands)
                ?.Contains(commandName, StringComparer.Ordinal) != true)
            throw new ApiRequestException(403, "command_not_allowed", "API 密钥无权以此方式运行该 ADB 命令。");
    }

    internal static void RequireApkCommand(ApiServerSettings settings, string commandName)
    {
        if (!Commands.Any(command => command.Name == commandName && command.UsesApkEndpoint))
            throw InvalidArguments();
        RequireEnabledCommand(settings, commandName);
    }

    private static void RequireEnabledCommand(ApiServerSettings settings, string commandName)
    {
        if (!settings.Enabled || settings.EnabledAdbCommands?.Contains(commandName, StringComparer.Ordinal) != true)
            throw new ApiRequestException(403, "command_disabled", "该 ADB 命令未全局启用。");
    }

    private static RegisteredDevice RequireDevice(ApiKeyInfo key, RegisteredDevice? device, bool requireEnabled,
        string? expectedFingerprint = null)
    {
        if (device == null || requireEnabled && !device.Entry.IsEnabled || !key.AllowsDevice(device.Entry))
            throw new ApiRequestException(403, "device_not_allowed", "设备未登记、已停用或不在调用方授权范围。");
        if (device.Fingerprint is not { Length: 64 } || expectedFingerprint != null && device.Fingerprint != expectedFingerprint)
            throw new ApiRequestException(409, "device_identity_unverified", "设备身份未登记或已发生变化。");
        return device;
    }

    private static Dictionary<string, RegisteredDevice> LoadDevices(SqliteConnection connection, SqliteTransaction? transaction,
        IEnumerable<string> ids)
    {
        using var command = Command(connection, transaction, """
            SELECT id,value,fingerprint FROM devices WHERE id IN (SELECT value FROM json_each($ids))
            """, ("$ids", JsonSerializer.Serialize(ids, JsonOptions)));
        using var reader = command.ExecuteReader();
        var registered = new Dictionary<string, RegisteredDevice>(StringComparer.Ordinal);
        while (reader.Read())
            if (JsonSerializer.Deserialize<DeviceEntry>(reader.GetString(1), JsonOptions) is { } entry)
                registered.Add(reader.GetString(0), new(entry, reader.IsDBNull(2) ? null : reader.GetString(2)));
        return registered;
    }

    private static void RequireQueueCapacity(SqliteConnection connection, SqliteTransaction transaction, string ownerId, int added, bool uninstall)
    {
        using var command = Command(connection, transaction, """
            SELECT COUNT(*), COALESCE(SUM(task.owner_id=$owner AND (task.command_name='uninstall')=$uninstall),0)
            FROM api_adb_task_devices device JOIN api_adb_tasks task ON task.id=device.task_id
            WHERE device.status IN ('queued','running');
            """, ("$owner", ownerId), ("$uninstall", uninstall));
        using var reader = command.ExecuteReader();
        _ = reader.Read();
        if (reader.GetInt64(1) + added > MaximumPendingDevicesPerKey)
            throw new ApiRequestException(429, "adb_key_queue_full", "该 API 密钥的 ADB 待处理设备已达上限。");
        if (reader.GetInt64(0) + added > MaximumPendingDevices)
            throw new ApiRequestException(503, "adb_queue_full", "ADB 任务队列已满，请稍后重试。");
    }

    private void BeginMutation(WorkItem target)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        using var pending = Command(connection, transaction, """
            INSERT OR IGNORE INTO pending_operations(device_id,reason) VALUES($device,$reason)
            """, ("$device", target.DeviceId), ("$reason", PendingReason(target)));
        if (pending.ExecuteNonQuery() != 1)
            throw new ApiRequestException(409, "operation_needs_verification", "设备已有待核实操作。");
        using var mark = Command(connection, transaction, """
            UPDATE api_adb_task_devices SET mutation_started=1
            WHERE task_id=$task AND device_id=$device AND status='running' AND mutation_started=0
            """, ("$task", target.TaskId), ("$device", target.DeviceId));
        if (mark.ExecuteNonQuery() != 1)
            throw new ApiRequestException(409, "task_not_running", "设备任务已停止。");
        transaction.Commit();
    }

    private static string PendingReason(WorkItem target) => "ADB API 任务 " + target.TaskId;

    private void SaveOutcome(WorkItem target, TargetOutcome outcome, long? elapsedMs, string expectedStatus = "running",
        bool mutationStarted = false)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            UPDATE api_adb_task_devices SET status=$status,exit_code=$exit,duration_ms=$duration,
                output=$output,truncated=$truncated,error_code=$error
            WHERE task_id=$task AND device_id=$device AND status=$expected;
            """, ("$status", outcome.Status), ("$exit", outcome.ExitCode), ("$duration", elapsedMs),
            ("$output", outcome.Output), ("$truncated", outcome.OutputTruncated), ("$error", outcome.ErrorCode),
            ("$task", target.TaskId), ("$device", target.DeviceId), ("$expected", expectedStatus));
        if (mutationStarted && outcome.Status != "unknown")
            Execute(connection, transaction, "DELETE FROM pending_operations WHERE device_id=$device AND reason=$reason",
                ("$device", target.DeviceId), ("$reason", PendingReason(target)));
        using var complete = Command(connection, transaction, """
            UPDATE api_adb_tasks SET status='completed',completed_at=$finished WHERE id=$task AND status IN ('queued','running')
                AND NOT EXISTS(SELECT 1 FROM api_adb_task_devices WHERE task_id=$task AND status IN ('queued','running'))
            RETURNING request_id;
            """, ("$task", target.TaskId), ("$finished", FormatDate(DateTimeOffset.UtcNow)));
        bool queued = false;
        if (complete.ExecuteScalar() is string requestId)
        {
            if (!target.Instant)
                queued = QueueCompletion(connection, transaction, target.TaskId, target.OwnerId, requestId, target.SubmissionPermission);
            TrimCompleted(connection, transaction);
        }
        transaction.Commit();
        if (queued)
            _callbacks!.Wake();
    }

    private bool QueueCompletion(SqliteConnection connection, SqliteTransaction transaction, string taskId, string ownerId,
        string requestId, ApiPermission permission)
    {
        if (_callbacks is null)
            return false;
        string eventName = permission switch
        {
            ApiPermission.CreateUninstallTask => "application.uninstall.completed",
            ApiPermission.CreateDeviceConnectionTask => "device.connection.completed",
            ApiPermission.CreateDeviceNavigationTask => "device.navigation.completed",
            ApiPermission.CollectAdbDiagnostics => "adb.diagnostic.completed",
            _ => "adb.task.completed"
        };
        ApiBatchCounts counts;
        using (var command = Command(connection, transaction, """
            SELECT COUNT(*),COUNT(CASE WHEN status='succeeded' THEN 1 END),COUNT(CASE WHEN status='failed' THEN 1 END),
                COUNT(CASE WHEN status='unknown' THEN 1 END),COUNT(CASE WHEN status='skipped' THEN 1 END),
                COUNT(CASE WHEN status='cancelled' THEN 1 END)
            FROM api_adb_task_devices WHERE task_id=$task
            """, ("$task", taskId)))
        using (var reader = command.ExecuteReader())
        {
            _ = reader.Read();
            counts = new(reader.GetInt32(0), 0, 0, reader.GetInt32(1), reader.GetInt32(2),
                reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5));
        }
        return _callbacks.Queue(connection, transaction, ownerId, requestId, taskId, eventName, counts.CompletionStatus, counts);
    }

    private void RecoverInterruptedWork()
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        // 写操作可能已经发出，只保留待核实状态。未进入写阶段的任务最多恢复一次。
        Execute(connection, transaction, """
            UPDATE api_adb_task_devices SET status='unknown',error_code='COMMAND_OUTCOME_UNKNOWN'
            WHERE status='running' AND mutation_started=1;
            UPDATE api_adb_task_devices SET status='failed',error_code='RESULT_UNAVAILABLE'
            WHERE status='running' AND attempts >= 2;
            UPDATE api_adb_task_devices SET status='queued' WHERE status='running';
            """);
        // 只给恢复过程中刚进入终态的任务登记回调。
        using var complete = Command(connection, transaction, """
            UPDATE api_adb_tasks SET status='completed',completed_at=$finished WHERE status='running'
                AND NOT EXISTS(SELECT 1 FROM api_adb_task_devices d WHERE d.task_id=api_adb_tasks.id AND d.status IN ('queued','running'))
            RETURNING id,owner_id,request_id,instant,submission_permission;
            """, ("$finished", FormatDate(DateTimeOffset.UtcNow)));
        var completed = new List<(string TaskId, string OwnerId, string RequestId, ApiPermission Permission)>();
        using (var reader = complete.ExecuteReader())
            while (reader.Read())
                if (!reader.GetBoolean(3))
                    completed.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), (ApiPermission)reader.GetInt32(4)));
        bool queued = false;
        foreach (var task in completed)
            queued |= QueueCompletion(connection, transaction, task.TaskId, task.OwnerId, task.RequestId, task.Permission);
        TrimCompleted(connection, transaction);
        transaction.Commit();
        if (queued)
            _callbacks!.Wake();
    }

    private static void TrimCompleted(SqliteConnection connection, SqliteTransaction transaction) =>
        Execute(connection, transaction, """
            DELETE FROM api_adb_task_devices WHERE task_id IN (
                SELECT id FROM api_adb_tasks WHERE status='completed' ORDER BY completed_at DESC,rowid DESC LIMIT -1 OFFSET $retain);
            DELETE FROM api_adb_tasks WHERE id IN (
                SELECT id FROM api_adb_tasks WHERE status='completed' ORDER BY completed_at DESC,rowid DESC LIMIT -1 OFFSET $retain);
            """, ("$retain", RetainedCompletedTasks));

    internal static string[] ValidateArgs(string[]? adbArgs, bool uninstall = false)
    {
        if (adbArgs is not { Length: >= 1 and <= 4 } ||
            adbArgs.Any(argument => argument is not { Length: >= 1 and <= 160 } || argument.Any(char.IsControl)))
            throw InvalidArguments();
        if (adbArgs is ["wait-for-device"])
            adbArgs = ["wait-for", "device"];
        var command = Commands.FirstOrDefault(item => item.Name == adbArgs[0])
            ?? throw new ApiRequestException(400, "command_not_found", "未知的 ADB 一级命令。");
        if (uninstall && command.Name != "uninstall")
            throw InvalidArguments();
        if (!uninstall && command.UsesApkEndpoint)
            throw new ApiRequestException(403, "dedicated_endpoint_required", "安装和卸载须使用 APK 管理下的专用接口。");
        if (!command.HasApiSwitch)
            throw new ApiRequestException(403, "command_not_supported", "此 ADB 命令当前不支持通过 API 执行。");

        // 设备端会解析 Shell 参数，因此必须完整匹配固定子命令和受限参数。
        bool valid = adbArgs switch
        {
            ["get-state" or "get-serialno" or "features" or "reboot" or "connect" or "disconnect" or "reconnect"] => true,
            ["wait-for", "device"] => true,
            ["shell", "getprop", "ro.product.model" or "ro.product.brand" or "ro.product.device" or
                "ro.build.version.release" or "ro.build.version.sdk" or "ro.product.cpu.abi"] => true,
            ["shell", "pm", "list", "packages"] => true,
            ["shell", "dumpsys", "package", var packageName] => IsPackageName(packageName),
            ["shell", "dumpsys", "battery"] => true,
            ["shell", "wm", "size" or "density"] => true,
            ["shell", "input", "keyevent", "KEYCODE_HOME" or "KEYCODE_BACK" or "KEYCODE_WAKEUP"] => true,
            ["uninstall", var packageName] => IsPackageName(packageName),
            ["uninstall", "-k", var packageName] => IsPackageName(packageName),
            ["push" or "pull" or "logcat" or "bugreport", ..] => ApiAdbResources.ValidateArgs(adbArgs),
            _ => false
        };
        if (!valid)
            throw InvalidArguments();
        if (adbArgs[0] == "uninstall")
        {
            try { ApkArtifactService.RequireAllowedPackage(adbArgs[^1]); }
            catch (ApiRequestException)
            {
                throw new ApiRequestException(403, "protected_package", "此 API 禁止卸载同屏元素服务和手机执行器。");
            }
        }
        return adbArgs;
    }

    private static bool ChangesDevice(string[] arguments) =>
        arguments[0] is "uninstall" or "reboot" or "push" or "disconnect" or "reconnect" ||
        arguments is ["shell", "input", ..];

    private void RequireDeviceAvailableForMutation(string deviceId)
    {
        if (_store.LoadSettings().ExecutorPriorityDeviceIds?.Contains(deviceId, StringComparer.Ordinal) == true)
            throw new ApiRequestException(409, "executor_priority", "设备优先供手机执行器使用。");
        if (_operations.HasPending(deviceId))
            throw new ApiRequestException(409, "operation_needs_verification", "设备已有待核实操作。");
    }

    private static ApiRequestException InvalidArguments() =>
        new(400, "invalid_adb_args", "adbArgs 不符合该 ADB 命令支持的参数格式。");

    private static bool IsIdentifier(string? id) => id is { Length: >= 1 and <= 80 } &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsPackageName(string? name) => name is { Length: >= 1 and <= 160 } &&
        name.Split('.').All(segment => segment.Length > 0 && char.IsAsciiLetter(segment[0]) &&
            segment.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'));

    private static TargetOutcome Success(object output, bool truncated = false) =>
        new("succeeded", 0, JsonSerializer.Serialize(output, JsonOptions), truncated);

    private static TargetOutcome CommandFailed(AdbResult result) => new("failed", result.ExitCode,
        OutputTruncated: result.Output.EndsWith(AdbTruncationMarker, StringComparison.Ordinal) ||
            result.Error.EndsWith(AdbTruncationMarker, StringComparison.Ordinal), ErrorCode: "ADB_COMMAND_FAILED");

    private static string FormatDate(DateTimeOffset date) => date.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string date) => DateTimeOffset.Parse(date, CultureInfo.InvariantCulture);

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        Task? worker;
        lock (_lifecycle)
        {
            if (_disposed)
                return;
            _disposed = true;
            worker = _worker;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            if (worker != null)
                await worker.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
            _probeSlots.Dispose();
        }
    }

    private sealed record RegisteredDevice(DeviceEntry Entry, string? Fingerprint);
    private sealed record WorkItem(string TaskId, string DeviceId, string Fingerprint, string OwnerId,
        long ActivationVersion, string Command, string AdbArgs, bool Instant, DateTimeOffset CreatedAt,
        ApiPermission SubmissionPermission);
    private sealed record TargetOutcome(string Status, int? ExitCode = null, string? Output = null,
        bool OutputTruncated = false, string? ErrorCode = null);
}
