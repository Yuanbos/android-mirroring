using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace AndroidMirroring.Desktop;

internal sealed record ApiBatchCounts(int Total, int Queued, int Running, int Succeeded, int Failed, int Unknown,
    int Skipped, int Cancelled)
{
    internal string CompletionStatus => Unknown > 0 ? "unknown" :
        Succeeded == Total ? "succeeded" :
        Succeeded > 0 ? "partial" :
        Failed > 0 ? "failed" :
        Cancelled > 0 ? "cancelled" : "skipped";
}

internal sealed record ApiBatchDeviceResult(string DeviceId, string DeviceName, string Status, string Output,
    int? ExitCode, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

internal sealed record ApiBatchSummary(string BatchId, string Status, ApiBatchCounts Counts, string CallerId, string RequestId,
    string ApkId, string PackageName, bool Replace, bool CancelRequested, IReadOnlyList<ApiBatchDeviceResult> Devices,
    DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt)
{
    internal long ActivationVersion { get; init; }
    internal string Command { get; init; } = "install";
    internal string? ApkSetId { get; init; }
}

internal sealed record ApiInstallVerification(string BatchId, string DeviceId, bool Installed, string PackageName,
    long? VersionCode, string? VersionName, IReadOnlyList<string> SignerSha256Digests, string? Sha256,
    bool MatchesArtifact, bool PendingConfirmation)
{
    internal IReadOnlyList<ApiInstalledPackageVerification>? Packages { get; init; }
}

internal sealed partial class ApiBatchService : IAsyncDisposable
{
    private const int MaximumTargets = 50;
    private const string KeyActivationChanged = "key_activation_changed";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly LocalDatabase _database;
    private readonly DeviceRegistry _devices;
    private readonly AdbClient _adb;
    private readonly DeviceOperationQueue _operations;
    private readonly ApiStore _store;
    private readonly Func<ApiServerSettings> _settings;
    private readonly ApkArtifactService _artifacts;
    private readonly ApkToolchain _toolchain;
    private readonly ApiCallbackDispatcher? _callbacks;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _preparing = new();
    private Task? _worker;
    private int _disposed;

    internal ApiBatchService(LocalDatabase database, DeviceRegistry devices, AdbClient adb, DeviceOperationQueue operations,
        ApiStore store, Func<ApiServerSettings> settings, ApkToolchain toolchain, ApiCallbackDispatcher? callbacks = null)
    {
        _database = database;
        _devices = devices;
        _adb = adb;
        _operations = operations;
        _store = store;
        _settings = settings;
        _toolchain = toolchain;
        _artifacts = new ApkArtifactService(database, settings, toolchain);
        _callbacks = callbacks;
        using var connection = database.Open();
        Execute(connection, null, """
            CREATE TABLE IF NOT EXISTS api_install_apks (
                id TEXT PRIMARY KEY, caller_id TEXT NOT NULL, sha256 TEXT NOT NULL, value TEXT NOT NULL,
                UNIQUE(caller_id, sha256));
            CREATE INDEX IF NOT EXISTS api_install_apks_version
                ON api_install_apks(json_extract(value,'$.packageName'),json_extract(value,'$.versionCode'))
                WHERE json_valid(value);
            CREATE TABLE IF NOT EXISTS api_install_apk_sets (
                id TEXT PRIMARY KEY, caller_id TEXT NOT NULL, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS api_install_batches (
                id TEXT PRIMARY KEY, caller_id TEXT NOT NULL, request_id TEXT NOT NULL, idempotency_key TEXT NOT NULL,
                request_hash TEXT NOT NULL, apk_id TEXT NOT NULL, package_name TEXT NOT NULL, replace_app INTEGER NOT NULL,
                status TEXT NOT NULL, cancel_requested INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, finished_at TEXT,
                activation_version INTEGER NOT NULL DEFAULT -1, adb_request INTEGER NOT NULL DEFAULT 0,
                install_command TEXT NOT NULL DEFAULT 'install', apk_set_id TEXT,
                UNIQUE(caller_id, idempotency_key));
            CREATE INDEX IF NOT EXISTS api_install_queued ON api_install_batches(status);
            CREATE INDEX IF NOT EXISTS api_install_batches_owner_time ON api_install_batches(caller_id,created_at DESC);
            CREATE TABLE IF NOT EXISTS api_install_devices (
                batch_id TEXT NOT NULL, device_id TEXT NOT NULL, device_name TEXT NOT NULL, position INTEGER NOT NULL,
                status TEXT NOT NULL, output TEXT NOT NULL DEFAULT '', exit_code INTEGER, started_at TEXT, finished_at TEXT,
                android_user INTEGER,
                PRIMARY KEY(batch_id, device_id));
            """);
        using var columns = Command(connection, null, "SELECT COUNT(*) FROM pragma_table_info('api_install_devices') WHERE name='android_user'");
        if ((long)columns.ExecuteScalar()! == 0)
            Execute(connection, null, "ALTER TABLE api_install_devices ADD COLUMN android_user INTEGER");
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('api_install_batches') WHERE name='activation_version'";
        if ((long)columns.ExecuteScalar()! == 0)
            Execute(connection, null, "ALTER TABLE api_install_batches ADD COLUMN activation_version INTEGER NOT NULL DEFAULT -1");
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('api_install_batches') WHERE name='adb_request'";
        if ((long)columns.ExecuteScalar()! == 0)
            Execute(connection, null, "ALTER TABLE api_install_batches ADD COLUMN adb_request INTEGER NOT NULL DEFAULT 0");
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('api_install_batches') WHERE name='install_command'";
        if ((long)columns.ExecuteScalar()! == 0)
            Execute(connection, null, "ALTER TABLE api_install_batches ADD COLUMN install_command TEXT NOT NULL DEFAULT 'install'");
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('api_install_batches') WHERE name='apk_set_id'";
        if ((long)columns.ExecuteScalar()! == 0)
            Execute(connection, null, "ALTER TABLE api_install_batches ADD COLUMN apk_set_id TEXT");
    }

    internal void Start() => _worker ??= Task.Run(() => RunWorkerAsync(_stop.Token));

    internal (int Removed, int Skipped) ClearTemporaryApks() => _artifacts.ClearTemporaryApks();

    internal bool HasActiveInstallBatches()
    {
        if (Volatile.Read(ref _worker) is not { IsCompleted: false })
            return false;

        using var connection = _database.Open();
        using var command = Command(connection, null,
            "SELECT EXISTS(SELECT 1 FROM api_install_batches WHERE status IN ('queued','running'))");
        return command.ExecuteScalar() is 1L;
    }

    internal async Task<(ApiApkSummary Apk, bool AlreadyUploaded)> UploadApkAsync(ApiKeyInfo caller, Stream apk, string fileName,
        int maxApkSizeMiB, CancellationToken cancellationToken, ApkTools tools)
    {
        var key = RequireKey(caller.Id, ApiPermission.UploadApk);
        using var staged = await _artifacts.StageAsync(apk, fileName, maxApkSizeMiB, cancellationToken, tools,
            allowComponent: key.Policy.AllowSplitApkUpload).ConfigureAwait(false);
        return await CommitUploadAsync(caller, staged, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<(ApiApkSummary Apk, bool AlreadyUploaded)> CommitUploadAsync(ApiKeyInfo caller,
        ApkArtifactService.StagedApk staged, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var incoming = staged.Summary;
        RequireUploadScope(incoming);
        RequireApk(incoming);
        ApiApkSummary? existing;
        using (var connection = _database.Open())
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            // 同一写事务内查重并登记，防止并发的同版本 APK 各自入库。
            existing = FindUploadedVersion(connection, transaction, incoming);
            if (existing is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireUploadScope(incoming);
                var created = incoming with { UploadedBy = caller.Id };
                Execute(connection, transaction, """
                    INSERT INTO api_install_apks(id,caller_id,sha256,value) VALUES($id,$owner,$sha,$value)
                    """, ("$id", created.ApkId), ("$owner", caller.Id), ("$sha", created.Sha256),
                    ("$value", JsonSerializer.Serialize(created, JsonOptions)));
                await _artifacts.StoreAsync(staged, cancellationToken).ConfigureAwait(false);
                transaction.Commit();
                return (created, false);
            }
            transaction.Commit();
        }

        // 只允许相同字节补回缺失文件，已有批次引用的 APK 内容必须保持一致。
        if (existing.SizeBytes == incoming.SizeBytes && string.Equals(existing.Sha256, incoming.Sha256, StringComparison.OrdinalIgnoreCase))
            await _artifacts.StoreAsync(staged, cancellationToken).ConfigureAwait(false);
        else
        {
            using var verified = await _artifacts.OpenVerifiedAsync(existing, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        RequireUploadScope(existing);
        RequireApk(existing);
        return (existing, true);

        void RequireUploadScope(ApiApkSummary summary)
        {
            if (!RequireKey(caller.Id, ApiPermission.UploadApk).Policy.AllowSplitApkUpload)
                RequireStandalone(summary);
        }
    }

    private static ApiApkSummary? FindUploadedVersion(SqliteConnection connection, SqliteTransaction transaction, ApiApkSummary incoming)
    {
        using var command = Command(connection, transaction, """
            SELECT value,caller_id FROM api_install_apks
            WHERE json_valid(value) AND json_extract(value,'$.packageName')=$package AND json_extract(value,'$.versionCode')=$version
                AND COALESCE(json_extract(value,'$.splitName'),'')=$split
                AND COALESCE(json_extract(value,'$.requiresSplits'),0)=$requires
            ORDER BY rowid
            """, ("$package", incoming.PackageName), ("$version", incoming.VersionCode), ("$split", incoming.SplitName ?? ""),
            ("$requires", incoming.RequiresSplits));
        var signers = incoming.SignerSha256Digests.ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var entry = ParseApk(reader.GetString(0), reader.GetString(1));
            if (entry.SignerSha256Digests is { } storedSigners && signers.SetEquals(storedSigners))
                return entry;
        }
        return null;
    }

    internal IReadOnlyList<ApiApkSummary> ListApks(ApiKeyInfo caller, int limit, int offset)
    {
        RequireKey(caller.Id, ApiPermission.ListApks);
        using var connection = _database.Open();
        connection.CreateFunction<string?, bool>("api_apk_signer_valid", IsValidSigner, isDeterministic: true);
        using var command = Command(connection, null, """
            SELECT a.value,a.caller_id FROM api_install_apks AS a
            WHERE json_array_length(a.value,'$.signerSha256Digests') > 0
              AND json_extract(a.value,'$.packageName') COLLATE NOCASE NOT IN ('org.example.androidmirroring.agent','com.blockchain.mobile')
              AND NOT EXISTS (
                  SELECT 1 FROM json_each(a.value,'$.signerSha256Digests') AS signer
                  WHERE NOT api_apk_signer_valid(signer.value)
              )
            ORDER BY a.rowid DESC LIMIT $limit OFFSET $offset
            """, ("$limit", Math.Clamp(limit, 1, 100)), ("$offset", Math.Max(0, offset)));
        using var reader = command.ExecuteReader();
        var result = new List<ApiApkSummary>();
        while (reader.Read())
            result.Add(ParseApk(reader.GetString(0), reader.GetString(1)));
        return result;
    }

    internal ApiApkSummary GetApk(string apkId, ApiKeyInfo caller)
    {
        RequireKey(caller.Id, ApiPermission.GetApk);
        var apk = ReadApk(apkId);
        RequireApk(apk);
        return apk;
    }

    internal async Task<ApiBatchSummary> SubmitInstallAsync(ApiKeyInfo caller, string requestId, string idempotencyKey,
        string apkId, IReadOnlyList<string> deviceIds, bool replace, CancellationToken cancellationToken, string commandName = "install")
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128 ||
            idempotencyKey.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')) ||
            string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
            throw new ApiRequestException(400, "invalid_idempotency_key", "请求编号或幂等键为空或超出长度。");
        if (deviceIds.Count is < 1 or > MaximumTargets || deviceIds.Any(id =>
            string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl)))
            throw new ApiRequestException(400, "invalid_device_ids", "请提供 1 至 50 个有效的设备 ID。");

        var ids = deviceIds.Distinct(StringComparer.Ordinal).ToArray();
        var sorted = ids.Order(StringComparer.Ordinal).ToArray();
        // 单包继续使用原幂等摘要，升级前已经受理的请求可安全重试。
        var request = commandName == "install" ? (object)new { apkId, replace, ids = sorted }
            : new { apkId, replace, ids = sorted, command = commandName };
        var requestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions)));
        var key = RequireCurrentInstallKey(caller.Id, caller.ActivationVersion, commandName);
        var apks = ReadInstallApks(key.Id, apkId, commandName);
        var apk = apks[0];
        string? apkSetId = commandName == "install" ? null : apkId;
        using (var existing = _database.Open())
        {
            if (FindIdempotent(existing, null, key.Id, idempotencyKey, requestHash) is { } replay)
                return RequireBatchDeviceScope(key, ReadBatch(replay, key.Id, includeOutput: false));
        }
        if (!_adb.IsAvailable)
            throw new ApiRequestException(503, "adb_unavailable", "本机 ADB 不可用。");

        var registered = _devices.List().ToDictionary(device => device.Id, StringComparer.Ordinal);
        var targets = ids.Select(id => RequireDevice(key, id, registered)).ToArray();
        foreach (var item in apks)
        {
            using var file = await _artifacts.OpenVerifiedAsync(item, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        key = RequireCurrentInstallKey(caller.Id, caller.ActivationVersion, commandName);
        registered = _devices.List().ToDictionary(device => device.Id, StringComparer.Ordinal);
        targets = ids.Select(id => RequireDevice(key, id, registered)).ToArray();

        string batchId;
        using (var connection = _database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            if (FindIdempotent(connection, transaction, key.Id, idempotencyKey, requestHash) is { } replay)
                return RequireBatchDeviceScope(key, ReadBatch(replay, key.Id, includeOutput: false));
            batchId = Guid.NewGuid().ToString("N");
            if (Execute(connection, transaction, """
                INSERT INTO api_install_batches (id,caller_id,request_id,idempotency_key,request_hash,apk_id,package_name,
                    replace_app,status,created_at,activation_version,install_command,apk_set_id)
                SELECT $id,$owner,$request,$key,$hash,$apk,$package,$replace,'queued',$created,$activation,$command,$set
                FROM api_keys WHERE id=$owner AND activation_version=$activation AND revoked=0
                    AND json_extract(policy,'$.enabled')=1
                """, ("$id", batchId), ("$owner", key.Id), ("$request", requestId), ("$key", idempotencyKey),
                ("$hash", requestHash), ("$apk", apk.ApkId), ("$package", apk.PackageName),
                ("$replace", replace ? 1 : 0), ("$created", Now()), ("$activation", caller.ActivationVersion),
                ("$command", commandName), ("$set", apkSetId)) == 0)
                throw KeyActivationChangedError();
            for (int index = 0; index < targets.Length; index++)
            {
                var device = targets[index];
                Execute(connection, transaction, """
                    INSERT INTO api_install_devices(batch_id,device_id,device_name,position,status)
                    VALUES($batch,$device,$name,$position,'queued')
                    """, ("$batch", batchId), ("$device", device.Id), ("$name", device.Name), ("$position", index));
            }
            transaction.Commit();
        }
        _wake.Writer.TryWrite(0);
        return ReadBatch(batchId, key.Id, includeOutput: false);
    }

    internal IReadOnlyList<ApiBatchSummary> ListBatchSummaries(ApiKeyInfo caller, int limit, int offset)
    {
        var key = RequireKey(caller.Id, ApiPermission.ListInstallTasks);
        using var connection = _database.Open();
        connection.CreateFunction<string, string?, bool>("api_key_allows_device", key.AllowsDevice, isDeterministic: true);
        using var command = Command(connection, null, """
            WITH visible AS (
                SELECT b.rowid AS position,b.* FROM api_install_batches AS b
                WHERE b.caller_id=$owner AND NOT EXISTS (
                    SELECT 1 FROM api_install_devices AS target LEFT JOIN devices AS registered ON registered.id=target.device_id
                    WHERE target.batch_id=b.id AND (registered.id IS NULL
                        OR NOT api_key_allows_device(target.device_id,json_extract(registered.value,'$.group')))
                )
                ORDER BY b.created_at DESC,b.rowid DESC LIMIT $limit OFFSET $offset
            )
            SELECT b.id,b.status,b.request_id,b.apk_id,b.package_name,b.replace_app,b.cancel_requested,b.created_at,b.finished_at,
                COUNT(target.device_id),COUNT(CASE WHEN target.status='queued' THEN 1 END),
                COUNT(CASE WHEN target.status IN ('preparing','sending','running') THEN 1 END),
                COUNT(CASE WHEN target.status='succeeded' THEN 1 END),COUNT(CASE WHEN target.status='failed' THEN 1 END),
                COUNT(CASE WHEN target.status='unknown' THEN 1 END),COUNT(CASE WHEN target.status='skipped' THEN 1 END),
                COUNT(CASE WHEN target.status='cancelled' THEN 1 END),b.install_command,b.apk_set_id
            FROM visible AS b LEFT JOIN api_install_devices AS target ON target.batch_id=b.id
            GROUP BY b.id ORDER BY b.created_at DESC,b.position DESC
            """, ("$owner", key.Id), ("$limit", Math.Clamp(limit, 1, 100)), ("$offset", Math.Max(0, offset)));
        using var reader = command.ExecuteReader();
        var batches = new List<ApiBatchSummary>();
        while (reader.Read())
        {
            var counts = new ApiBatchCounts(reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12),
                reader.GetInt32(13), reader.GetInt32(14), reader.GetInt32(15), reader.GetInt32(16));
            batches.Add(new(reader.GetString(0), reader.GetString(1), counts, key.Id,
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetBoolean(5), reader.GetBoolean(6), [],
                ParseDate(reader.GetString(7)), reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8)))
                { Command = reader.GetString(17), ApkSetId = reader.IsDBNull(18) ? null : reader.GetString(18) });
        }
        return batches;
    }

    internal ApiBatchSummary GetBatch(string batchId, ApiKeyInfo caller, bool includeOutput = true)
    {
        var key = RequireKey(caller.Id, ApiPermission.GetInstallTask);
        return RequireBatchDeviceScope(key, ReadBatch(batchId, caller.Id, includeOutput));
    }

    internal IReadOnlyList<ApiBatchDeviceResult> GetBatchResults(string batchId, ApiKeyInfo caller, int limit, int offset,
        out int total)
    {
        // 完整核对任务设备范围后才读取本页输出，不为分页加载其他设备的长文本。
        var key = RequireKey(caller.Id, ApiPermission.ListInstallTaskResults);
        total = RequireBatchDeviceScope(key, ReadBatch(batchId, key.Id, includeOutput: false)).Counts.Total;
        using var connection = _database.Open();
        return ReadBatchDevices(connection, null, batchId, true, Math.Clamp(limit, 1, 100), Math.Max(0, offset));
    }

    internal ApiBatchSummary? GetBatchForAdmin(string batchId) => ReadBatchOrNull(batchId, null);

    internal ApiBatchSummary CancelBatch(string batchId, ApiKeyInfo caller, bool includeOutput = true)
    {
        var key = RequireKey(caller.Id, ApiPermission.CancelInstallTask);
        _ = RequireBatchDeviceScope(key, ReadBatch(batchId, caller.Id, includeOutput: false));
        using (var connection = _database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            if (Execute(connection, transaction, """
                UPDATE api_install_batches SET cancel_requested=1
                WHERE id=$id AND caller_id=$owner AND status IN ('queued','running')
                """, ("$id", batchId), ("$owner", caller.Id)) > 0)
            {
                Execute(connection, transaction, """
                    UPDATE api_install_devices SET status='cancelled',output='批次已取消，未发送安装命令。',finished_at=$at
                    WHERE batch_id=$id AND status IN ('queued','preparing')
                    """, ("$id", batchId), ("$at", Now()));
            }
            transaction.Commit();
        }
        if (_preparing.TryGetValue(batchId, out var preparing))
        {
            try { preparing.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _wake.Writer.TryWrite(0);
        return ReadBatch(batchId, caller.Id, includeOutput);
    }

    internal async Task<ApiInstallVerification> VerifyAsync(string batchId, string deviceId, ApiKeyInfo caller,
        CancellationToken cancellationToken)
    {
        var key = RequireKey(caller.Id, ApiPermission.VerifyInstallDevice);
        var batch = ReadBatch(batchId, key.Id);
        if (!batch.Devices.Any(device => device.DeviceId == deviceId))
            throw new ApiRequestException(404, "batch_device_not_found", "批次中没有该设备。");
        var apks = ReadInstallApks(batch.CallerId, batch.ApkSetId ?? batch.ApkId, batch.Command);
        var apk = apks[0];
        var device = RequireDevice(key, deviceId);
        var user = ReadInstallUser(batchId, deviceId);
        using var lease = _operations.TryAcquire(deviceId, allowPending: true)
            ?? throw new ApiRequestException(409, "device_busy", "设备正在执行其他操作。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        string? tempPath = null;
        try
        {
            var link = await ConnectAsync(device, deadline.Token).ConfigureAwait(false);
            await RequireSameAndroidUserAsync(link, user, deadline.Token).ConfigureAwait(false);
            if (batch.ApkSetId is not null)
                return await VerifyApkSetAsync(batch, apks, device, link, user, deadline.Token).ConfigureAwait(false);
            RequireVerificationDevice(caller.Id, apk, device);
            var paths = await ReadPackagePathsAsync(link, user, apk.PackageName, deadline.Token).ConfigureAwait(false);
            if (paths.Length == 0)
            {
                await RequireSameVerificationContextAsync(link, user, paths, deadline.Token).ConfigureAwait(false);
                return new(batchId, deviceId, false, apk.PackageName, null, null, [], null, false, _operations.HasPending(deviceId));
            }

            var basePath = paths.FirstOrDefault(path => path.EndsWith("/base.apk", StringComparison.Ordinal))
                ?? (paths.Length == 1 ? paths[0] : throw VerificationFailed("无法确定当前应用的主 APK。"));
            var tools = _toolchain.RequireReady(_settings());
            tempPath = _artifacts.CreateTemporaryPath();
            RequireVerificationDevice(caller.Id, apk, device);
            int maxApkSizeMiB = (int)Math.Max(_settings().MaxApkSizeMiB,
                (apk.SizeBytes - 1) / ApiServerSettings.BytesPerMiB + 1);
            var digest = await CopyInstalledApkAsync(link, basePath, tempPath, maxApkSizeMiB, deadline.Token)
                .ConfigureAwait(false);
            var installed = await _artifacts.InspectAsync(tempPath, deadline.Token, requireStandalone: false, verifiedTools: tools)
                .ConfigureAwait(false);
            if (!string.Equals(installed.PackageName, apk.PackageName, StringComparison.Ordinal))
                throw VerificationFailed("读取的 APK 与目标包名不一致。");
            await RequireSameVerificationContextAsync(link, user, paths, deadline.Token).ConfigureAwait(false);
            return new(batchId, deviceId, true, installed.PackageName, installed.VersionCode, installed.VersionName,
                installed.Signers, digest, string.Equals(digest, apk.Sha256, StringComparison.OrdinalIgnoreCase),
                _operations.HasPending(deviceId));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ApiRequestException(503, "verification_timeout", "读取设备上的 APK 超时，请稍后核实。");
        }
        catch (Exception error) when (error is DeviceCommandInterruptedException or InvalidOperationException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw VerificationFailed("无法读取已安装应用，请检查设备连接后重新核实。");
        }
        finally
        {
            if (tempPath is not null) ApkArtifactService.ReleaseTemporaryPath(tempPath);
        }

        async Task RequireSameVerificationContextAsync(DeviceLink link, int expectedUser, string[] paths, CancellationToken token)
        {
            await RequireSameAndroidUserAsync(link, expectedUser, token).ConfigureAwait(false);
            var currentPaths = await ReadPackagePathsAsync(link, expectedUser, apk.PackageName, token).ConfigureAwait(false);
            await RequireSameAndroidUserAsync(link, expectedUser, token).ConfigureAwait(false);
            if (!paths.SequenceEqual(currentPaths))
                throw new ApiRequestException(409, "verification_changed", "核实时安装路径发生变化，请重新核实。");
            RequireVerificationDevice(caller.Id, apk, device);
        }
    }

    private async Task RunWorkerAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    RecoverInterruptedWork();
                    await DrainBatchesAsync(token).ConfigureAwait(false);
                }
                catch (SqliteException error)
                {
                    Trace.TraceError("安装批次数据库暂时不可用：{0}", error.SqliteErrorCode);
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task DrainBatchesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var batchId = ClaimBatch();
            if (batchId is null)
            {
                await _wake.Reader.ReadAsync(token).ConfigureAwait(false);
                continue;
            }
            await ExecuteBatchAsync(batchId, token).ConfigureAwait(false);
            FinalizeBatch(batchId);
        }
    }

    private void RecoverInterruptedWork()
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            -- 旧通用 ADB 安装保留历史回执，尚未发送的目标升级后不再下发。
            UPDATE api_install_batches SET cancel_requested=1
                WHERE adb_request=1 AND cancel_requested=0 AND status IN ('queued','running');
            INSERT OR IGNORE INTO pending_operations(device_id,reason)
                SELECT device_id,'API 安装中断，待核实' FROM api_install_devices WHERE status='sending';
            UPDATE api_install_devices SET status='unknown',output='应用重启前已开始发送安装，请核实设备。',finished_at=$at
                WHERE status='sending';
            UPDATE api_install_devices SET status='skipped',output='应用重启前尚未发送，设备上的未核实锁仍保留。',finished_at=$at
                WHERE status='preparing' AND device_id IN (SELECT device_id FROM pending_operations);
            UPDATE api_install_devices SET status='queued',started_at=NULL WHERE status='preparing';
            UPDATE api_install_devices SET status='cancelled',output='批次已取消，未发送安装命令。',finished_at=$at
                WHERE status='queued' AND batch_id IN (SELECT id FROM api_install_batches WHERE cancel_requested=1);
            UPDATE api_install_batches SET status='queued' WHERE status='running';
            """, ("$at", Now()));
        transaction.Commit();
    }

    private string? ClaimBatch()
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction,
            "SELECT id FROM api_install_batches WHERE status='queued' ORDER BY rowid LIMIT 1");
        var batch = command.ExecuteScalar() as string;
        if (batch is not null)
            Execute(connection, transaction, "UPDATE api_install_batches SET status='running' WHERE id=$id AND status='queued'",
                ("$id", batch));
        transaction.Commit();
        return batch;
    }

    private async Task ExecuteBatchAsync(string batchId, CancellationToken token)
    {
        var batch = ReadBatch(batchId, null);
        var targets = batch.Devices.Where(device => device.Status == "queued").ToArray();
        if (targets.Length == 0) return;
        using var preparing = CancellationTokenSource.CreateLinkedTokenSource(token);
        _preparing[batchId] = preparing;
        var guards = new List<FileStream>();
        try
        {
            if (IsCancelled(batchId)) return;
            RequireCurrentInstallKey(batch.CallerId, batch.ActivationVersion, batch.Command);
            var apks = ReadInstallApks(batch.CallerId, batch.ApkSetId ?? batch.ApkId, batch.Command);
            foreach (var apk in apks)
                guards.Add(await _artifacts.OpenVerifiedAsync(apk, preparing.Token).ConfigureAwait(false));
            var paths = guards.Select(guard => guard.Name).ToArray();
            if (batch.Command == "install-multi-package" && paths.Any(path => path.Contains(Path.PathSeparator)))
                throw new ApiRequestException(409, "invalid_apk_storage_path", "APK 存储路径包含多应用安装的保留分隔符。");
            var concurrency = Math.Clamp(_database.LoadSettings().MaxConcurrency, 1, MaximumTargets);
            await Task.WhenAll(targets.Select(target => InstallDeviceAsync(batch, target.DeviceId, paths,
                concurrency, preparing.Token, token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (preparing.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (Exception error) when (error is ApiRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var permissionChanged = error is ApiRequestException exception &&
                (exception.Code == KeyActivationChanged || exception.StatusCode == 403);
            foreach (var target in targets)
                FinishDevice(batchId, target.DeviceId, permissionChanged ? "skipped" : "failed",
                    permissionChanged ? error.Message : "该批次的 APK 或权限已不可用。");
            return;
        }
        finally
        {
            foreach (var guard in guards)
                guard.Dispose();
            _preparing.TryRemove(batchId, out _);
        }
    }

    private async Task InstallDeviceAsync(ApiBatchSummary batch, string deviceId, string[] paths,
        int concurrency, CancellationToken cancellationToken, CancellationToken executionToken)
    {
        using (var connection = _database.Open())
            if (Execute(connection, null, """
                UPDATE api_install_devices SET status='preparing',started_at=$at
                WHERE batch_id=$batch AND device_id=$device AND status='queued'
                """, ("$batch", batch.BatchId), ("$device", deviceId), ("$at", Now())) == 0)
                return;

        bool sent = false;
        try
        {
            await _operations.RunAsync(deviceId, async token =>
            {
                string phase;
                OperationOutcome outcome;
                try
                {
                    if (IsCancelled(batch.BatchId))
                        return Save("cancelled", new(OperationStatus.Skipped, "批次已取消，未发送安装命令。"));
                    if (SkipInstallReason(deviceId) is { } skipped)
                        return Save("skipped", new(OperationStatus.Skipped, skipped));
                    using var slot = await _operations.AcquireBatchSlotAsync(concurrency, token).ConfigureAwait(false);
                    if (SkipInstallReason(deviceId) is { } currentSkip)
                        return Save("skipped", new(OperationStatus.Skipped, currentSkip));
                    var device = RequireInstallDevice(batch, deviceId);
                    var link = await ConnectAsync(device, token).ConfigureAwait(false);
                    var user = await ReadAndroidNumberAsync(link, ["shell", "am", "get-current-user"], token).ConfigureAwait(false);
                    var sdk = await ReadAndroidNumberAsync(link, ["shell", "getprop", "ro.build.version.sdk"], token).ConfigureAwait(false);
                    if ((batch.Command == "install-multi-package" && sdk < 29) ||
                        (batch.Command == "install-multiple" && sdk < 21))
                        return Save("failed", new(OperationStatus.Failed, "当前 Android 版本不支持所选安装方式。"));

                    // 安装前用已登记指纹再次核对序列号。连接和检测期间权限可被撤销。
                    var verifiedLink = await ConnectAsync(device, token).ConfigureAwait(false);
                    if (verifiedLink != link)
                        return Save("failed", new(OperationStatus.Failed, "安装前设备连接发生变化，已停止。"));
                    await RequireSameAndroidUserAsync(link, user, token).ConfigureAwait(false);
                    RequireSameDevice(device, RequireInstallDevice(batch, deviceId));
                    if (SkipInstallReason(deviceId) is { } refreshedSkip)
                        return Save("skipped", new(OperationStatus.Skipped, refreshedSkip));
                    token.ThrowIfCancellationRequested();
                    if (!TryMarkSending(batch.BatchId, deviceId, user))
                    {
                        if (IsCancelled(batch.BatchId))
                            return Save("cancelled", new(OperationStatus.Skipped, "批次已取消，未发送安装命令。"));
                        if (SkipInstallReason(deviceId) is { } reason)
                            return Save("skipped", new(OperationStatus.Skipped, reason));
                        RequireCurrentInstallKey(batch.CallerId, batch.ActivationVersion, batch.Command);
                        return Save("failed", new(OperationStatus.Failed, "无法保存安装发送状态，未发送安装命令。"));
                    }
                    sent = true;
                    var arguments = new List<string> { batch.Command };
                    if (batch.Replace) arguments.Add("-r");
                    else if (sdk >= 28) arguments.Add("-R");
                    arguments.AddRange(["--user", user.ToString(CultureInfo.InvariantCulture), .. paths]);
                    var result = await _adb.RunAsync(["-s", link.AdbSerial, .. arguments], executionToken,
                        batch.ApkSetId is null ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(5)).ConfigureAwait(false);
                    outcome = InstallOutcome(result);
                    phase = Phase(outcome.Status);
                }
                catch (Exception error) when (error is DeviceCommandInterruptedException or OperationCanceledException)
                {
                    phase = sent ? "unknown" : "skipped";
                    outcome = sent ? new(OperationStatus.Unknown, "安装发出后通信中断，请先核实设备。")
                        : new(OperationStatus.Skipped, "连接或程序停止，未发送安装命令。");
                }
                catch (ApiRequestException error) when (!sent && (error.Code == KeyActivationChanged || error.StatusCode == 403))
                {
                    phase = "skipped";
                    outcome = new(OperationStatus.Skipped, error.Message);
                }
                catch (Exception error) when (error is ApiRequestException or InvalidOperationException or IOException
                    or System.ComponentModel.Win32Exception)
                {
                    phase = sent ? "unknown" : "failed";
                    outcome = new(sent ? OperationStatus.Unknown : OperationStatus.Failed,
                        sent ? "安装结果待核实。" : error is ApiRequestException ? error.Message : "设备连接或安装准备失败。");
                }
                return Save(phase, outcome);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or DeviceCommandInterruptedException or OperationCanceledException)
        {
            var phase = sent ? "unknown" : cancellationToken.IsCancellationRequested ? "skipped" : "failed";
            var message = sent ? "安装回执尚未保存，请核实设备。" : IsCancelled(batch.BatchId) ? "批次已取消，未发送安装命令。"
                : "设备当前不可用或有待核实操作，未发送安装命令。";
            FinishDevice(batch.BatchId, deviceId, !sent && IsCancelled(batch.BatchId) ? "cancelled" : phase, message);
        }

        OperationOutcome Save(string phase, OperationOutcome outcome)
        {
            try
            {
                FinishDevice(batch.BatchId, deviceId, phase, outcome.Output, outcome.ExitCode);
            }
            catch (SqliteException error) when (sent)
            {
                // 已发出的操作必须保留设备锁，直到能够持久保存回执或人工核实。
                throw new DeviceCommandInterruptedException("无法保存安装回执，请核实设备。", error);
            }
            return outcome;
        }
    }

    private string? SkipInstallReason(string deviceId)
    {
        var settings = _settings();
        if (!settings.Enabled) return "API 已停用，未发送安装命令。";
        return settings.ExecutorPriorityDeviceIds?.Contains(deviceId, StringComparer.Ordinal) == true
            ? "设备设置为手机执行器优先，未发送安装命令。" : null;
    }

    private static OperationOutcome InstallOutcome(AdbResult result)
    {
        if (result.ExitCode == 0 && result.Output.Split('\n', StringSplitOptions.TrimEntries)
            .Contains("Success", StringComparer.Ordinal))
            return new(OperationStatus.Succeeded, "APK 安装成功。", result.ExitCode);
        var reason = string.Join('\n', result.Output, result.Error);
        var failure = InstallFailurePattern().Match(reason);
        if (result.ExitCode != 0 && !AdbClient.IsUncertainDeviceResult(result) && failure.Success)
        {
            var code = failure.Value;
            return code == "INSTALL_FAILED_ALREADY_EXISTS"
                ? new(OperationStatus.Failed, "当前设备已有该应用，首装模式未覆盖。", result.ExitCode)
                : new(OperationStatus.Failed, $"Android 拒绝安装（{code}）。", result.ExitCode);
        }
        return new(OperationStatus.Unknown, "未收到明确安装回执，请先核实设备。", result.ExitCode);
    }

    private async Task<DeviceLink> ConnectAsync(DeviceEntry device, CancellationToken cancellationToken) =>
        await _adb.ConnectAsync(device, _database.LoadSettings().PreferWired ? ConnectionKind.Wired : ConnectionKind.Wifi,
            cancellationToken, rememberIdentity: false, requireRegisteredIdentity: true).ConfigureAwait(false);

    private async Task<int> ReadAndroidNumberAsync(DeviceLink link, string[] command, CancellationToken token)
    {
        var result = await _adb.RunForDeviceAsync(link, command, token).ConfigureAwait(false);
        if (result.ExitCode != 0 || !int.TryParse(result.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw VerificationFailed("无法确认当前 Android 用户或系统版本。");
        return value;
    }

    private async Task RequireSameAndroidUserAsync(DeviceLink link, int expectedUser, CancellationToken token)
    {
        if (await ReadAndroidNumberAsync(link, ["shell", "am", "get-current-user"], token).ConfigureAwait(false) != expectedUser)
            throw new ApiRequestException(409, "android_user_changed", "当前 Android 用户与发送安装命令时的用户不一致，已停止操作。");
    }

    private async Task<string[]> ReadPackagePathsAsync(DeviceLink link, int user, string packageName, CancellationToken token)
    {
        var result = await _adb.RunForDeviceAsync(link, ["shell", "pm", "path", "--user",
            user.ToString(CultureInfo.InvariantCulture), packageName], token).ConfigureAwait(false);
        if (result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.Output) && string.IsNullOrWhiteSpace(result.Error))
            return [];
        var output = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (result.ExitCode != 0 || output.Length == 0 || output.Any(line => !RemoteApkPattern().IsMatch(line) ||
            line.Split('/').Any(segment => segment is "." or "..")))
            throw VerificationFailed("无法确认目标包的安装路径。");
        return output.Select(line => line[8..]).ToArray();
    }

    private async Task<string> CopyInstalledApkAsync(DeviceLink link, string remote, string local, int maxApkSizeMiB,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = _adb.StartDeviceProcess(link, ["exec-out", "cat", remote]);
        var error = process.StandardError.ReadToEndAsync(token);
        try
        {
            await using var file = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var (sha, length) = await ApkArtifactService.CopyAndHashAsync(process.StandardOutput.BaseStream, file, maxApkSizeMiB, token)
                .ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (process.ExitCode != 0 || length == 0 || !string.IsNullOrWhiteSpace(await error.ConfigureAwait(false)))
                throw VerificationFailed("无法读取当前已安装的 APK。");
            return sha;
        }
        catch
        {
            AdbClient.StopProcess(process);
            throw;
        }
    }

    private ApiKeyInfo RequireKey(string callerId, ApiPermission permission)
    {
        if (_store.FindKey(callerId) is not { IsActive: true } key || !key.HasPermission(permission))
            throw new ApiRequestException(403, "permission_denied", "API 密钥未启用或缺少所需权限。");
        return key;
    }

    private static void RequireApk(ApiApkSummary apk)
    {
        ApkArtifactService.RequireAllowedPackage(apk.PackageName);
        if (apk.SignerSha256Digests is not { Count: > 0 } || !apk.SignerSha256Digests.All(IsValidSigner))
            throw new ApiRequestException(403, "apk_not_allowed", "APK 缺少已校验的签名证书。");
    }

    private static bool IsValidSigner(string? signer) => signer is { Length: 64 } && signer.All(char.IsAsciiHexDigit);

    private DeviceEntry RequireDevice(ApiKeyInfo caller, string id, Dictionary<string, DeviceEntry>? registered = null)
    {
        var device = registered is null ? _devices.List().FirstOrDefault(item => item.Id == id)
            : registered.GetValueOrDefault(id);
        if (device is null || !device.IsEnabled || !caller.AllowsDevice(device))
            throw new ApiRequestException(403, "device_not_allowed", "设备未登记、已停用或不在调用方授权范围。");
        using var connection = _database.Open();
        using var command = Command(connection, null, "SELECT fingerprint FROM devices WHERE id=$id", ("$id", id));
        if (command.ExecuteScalar() is not string { Length: 64 })
            throw new ApiRequestException(409, "device_identity_unverified", "设备尚未建立已登记身份，请从桌面确认连接。");
        return device;
    }

    private ApiKeyInfo RequireCurrentInstallKey(string callerId, long activationVersion, string command)
    {
        var key = _store.FindKey(callerId);
        if (key?.ActivationVersion != activationVersion)
            throw KeyActivationChangedError();
        if (!key.IsActive || !key.HasPermission(ApiPermission.CreateInstallTask))
            throw new ApiRequestException(403, "permission_denied", "API 密钥未启用或缺少所需权限。");
        ApiAdbTaskService.RequireApkCommand(_settings(), command);
        if (key.Policy.ApkInstallCommands?.Contains(command, StringComparer.Ordinal) != true)
            throw new ApiRequestException(403, "command_not_allowed", "该 API 密钥未获授权使用此 APK 安装方式。");
        return key;
    }

    private DeviceEntry RequireInstallDevice(ApiBatchSummary batch, string id)
    {
        var key = RequireCurrentInstallKey(batch.CallerId, batch.ActivationVersion, batch.Command);
        return RequireDevice(key, id);
    }

    private ApiBatchSummary RequireBatchDeviceScope(ApiKeyInfo key, ApiBatchSummary batch)
    {
        var registered = _devices.List().ToDictionary(device => device.Id, StringComparer.Ordinal);
        if (batch.Devices.Any(target => registered.GetValueOrDefault(target.DeviceId) is not { } device || !key.AllowsDevice(device)))
            throw new ApiRequestException(403, "device_not_allowed", "批次包含已不在当前授权范围的设备。");
        return batch;
    }

    private void RequireVerificationDevice(string callerId, ApiApkSummary apk, DeviceEntry device)
    {
        var key = RequireKey(callerId, ApiPermission.VerifyInstallDevice);
        RequireApk(apk);
        RequireSameDevice(device, RequireDevice(key, device.Id));
    }

    private static void RequireSameDevice(DeviceEntry initial, DeviceEntry current)
    {
        if (initial.WiredEndpoint != current.WiredEndpoint || initial.WifiEndpoint != current.WifiEndpoint)
            throw new ApiRequestException(409, "device_changed", "设备连接配置已变化，请重新发起操作。");
    }

    private bool IsCancelled(string batchId)
    {
        using var connection = _database.Open();
        using var command = Command(connection, null,
            "SELECT cancel_requested FROM api_install_batches WHERE id=$id", ("$id", batchId));
        return command.ExecuteScalar() is 1L;
    }

    private int ReadInstallUser(string batchId, string deviceId)
    {
        using var connection = _database.Open();
        using var command = Command(connection, null,
            "SELECT android_user FROM api_install_devices WHERE batch_id=$batch AND device_id=$device",
            ("$batch", batchId), ("$device", deviceId));
        if (command.ExecuteScalar() is not long user || user is < 0 or > int.MaxValue)
            throw new ApiRequestException(409, "verification_user_unknown", "该记录没有已发送安装命令的 Android 用户，无法核实。");
        return (int)user;
    }

    private bool TryMarkSending(string batchId, string deviceId, int user)
    {
        using var connection = _database.Open();
        // 原子核对密钥代次，停用后重新启用也不能发送旧批次的安装命令。
        return Execute(connection, null, """
            UPDATE api_install_devices SET status='sending',android_user=$user WHERE batch_id=$batch AND device_id=$device AND status='preparing'
                AND EXISTS(SELECT 1 FROM api_install_batches AS b JOIN api_keys AS k ON k.id=b.caller_id
                    WHERE b.id=$batch AND b.cancel_requested=0 AND k.activation_version=b.activation_version
                        AND k.revoked=0 AND json_extract(k.policy,'$.enabled')=1
                        AND (json_extract(k.policy,'$.permissions') & $install)=$install
                        AND EXISTS(SELECT 1 FROM json_each(k.policy,'$.apkInstallCommands') AS granted WHERE granted.value=b.install_command)
                        AND EXISTS(SELECT 1 FROM api_settings AS settings, json_each(settings.value,'$.enabledAdbCommands') AS allowed
                            WHERE settings.id=1 AND json_extract(settings.value,'$.enabled')=1 AND allowed.value=b.install_command
                                AND NOT EXISTS(SELECT 1 FROM json_each(settings.value,'$.executorPriorityDeviceIds') AS priority
                                    WHERE priority.value=$device)))
            """, ("$batch", batchId), ("$device", deviceId), ("$user", user),
            ("$install", (int)ApiPermission.CreateInstallTask)) == 1;
    }

    private void FinishDevice(string batchId, string deviceId, string status, string output, int? exitCode = null)
    {
        using var connection = _database.Open();
        Execute(connection, null, """
            UPDATE api_install_devices SET status=$status,output=$output,exit_code=$exit,finished_at=$at
            WHERE batch_id=$batch AND device_id=$device AND status IN ('queued','preparing','sending')
            """, ("$status", status), ("$output", output), ("$exit", exitCode), ("$at", Now()),
            ("$batch", batchId), ("$device", deviceId));
    }

    private void FinalizeBatch(string batchId)
    {
        var batch = ReadBatch(batchId, null, includeOutput: false);
        var counts = batch.Counts;
        if (counts.Queued + counts.Running > 0)
            return;
        string status = counts.CompletionStatus;
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        bool completed = Execute(connection, transaction, """
            UPDATE api_install_batches SET status=$status,finished_at=$at WHERE id=$id AND status='running'
            """, ("$status", status), ("$at", Now()), ("$id", batchId)) == 1;
        bool queued = completed && _callbacks?.Queue(connection, transaction, batch.CallerId, batch.RequestId,
            batchId, ApiCallbackDispatcher.InstallEvent, status, counts) == true;
        transaction.Commit();
        if (queued)
            _callbacks!.Wake();
    }

    private ApiBatchSummary ReadBatch(string id, string? owner, bool includeOutput = true) =>
        ReadBatchOrNull(id, owner, includeOutput) ?? throw new ApiRequestException(404, "batch_not_found", "找不到该批次。");

    private ApiBatchSummary? ReadBatchOrNull(string id, string? owner, bool includeOutput = true)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = Command(connection, transaction, """
            SELECT status,caller_id,request_id,apk_id,package_name,replace_app,cancel_requested,created_at,finished_at,
                activation_version,install_command,apk_set_id
            FROM api_install_batches WHERE id=$id AND ($owner IS NULL OR caller_id=$owner)
            """, ("$id", id), ("$owner", owner));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var batch = new ApiBatchSummary(id, reader.GetString(0), new(0, 0, 0, 0, 0, 0, 0, 0), reader.GetString(1),
            reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetBoolean(5), reader.GetBoolean(6), [],
            ParseDate(reader.GetString(7)), reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8)))
            {
                ActivationVersion = reader.GetInt64(9), Command = reader.GetString(10),
                ApkSetId = reader.IsDBNull(11) ? null : reader.GetString(11)
            };
        reader.Close();
        var devices = ReadBatchDevices(connection, transaction, id, includeOutput);
        return batch with { Devices = devices, Counts = new(devices.Count, Count("queued"), Count("running"), Count("succeeded"),
            Count("failed"), Count("unknown"), Count("skipped"), Count("cancelled")) };

        int Count(string status) => devices.Count(device => device.Status == status);
    }

    private static IReadOnlyList<ApiBatchDeviceResult> ReadBatchDevices(SqliteConnection connection, SqliteTransaction? transaction,
        string id, bool includeOutput, int limit = -1, int offset = 0)
    {
        using var devicesCommand = Command(connection, transaction, """
            SELECT device_id,device_name,status,CASE WHEN $includeOutput THEN output ELSE '' END,exit_code,started_at,finished_at
            FROM api_install_devices WHERE batch_id=$id ORDER BY position LIMIT $limit OFFSET $offset
            """, ("$id", id), ("$includeOutput", includeOutput), ("$limit", limit), ("$offset", offset));
        using var deviceReader = devicesCommand.ExecuteReader();
        var devices = new List<ApiBatchDeviceResult>();
        while (deviceReader.Read())
        {
            var status = deviceReader.GetString(2);
            devices.Add(new(deviceReader.GetString(0), deviceReader.GetString(1),
                status is "preparing" or "sending" ? "running" : status, deviceReader.GetString(3),
                deviceReader.IsDBNull(4) ? null : deviceReader.GetInt32(4),
                deviceReader.IsDBNull(5) ? null : ParseDate(deviceReader.GetString(5)),
                deviceReader.IsDBNull(6) ? null : ParseDate(deviceReader.GetString(6))));
        }
        return devices;
    }

    private ApiApkSummary ReadApk(string id)
    {
        using var connection = _database.Open();
        using var command = Command(connection, null, "SELECT value,caller_id FROM api_install_apks WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ParseApk(reader.GetString(0), reader.GetString(1))
            : throw new ApiRequestException(404, "apk_not_found", "找不到该上传 APK。");
    }

    private static ApiApkSummary ParseApk(string payload, string uploader) =>
        (JsonSerializer.Deserialize<ApiApkSummary>(payload, JsonOptions)
            ?? throw new InvalidDataException("无法读取 APK 审核记录。")) with { UploadedBy = uploader };

    private static string? FindIdempotent(SqliteConnection connection, SqliteTransaction? transaction, string owner,
        string key, string requestHash)
    {
        using var command = Command(connection, transaction, """
            SELECT id,request_hash FROM api_install_batches WHERE caller_id=$owner AND idempotency_key=$key
            """, ("$owner", owner), ("$key", key));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetString(1) != requestHash)
            throw new ApiRequestException(409, "idempotency_conflict", "该幂等键已用于其他安装参数。");
        return reader.GetString(0);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string query,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = query;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string query,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, query, parameters);
        return command.ExecuteNonQuery();
    }

    private static string Phase(OperationStatus status) => status switch
    {
        OperationStatus.Succeeded => "succeeded", OperationStatus.Failed => "failed",
        OperationStatus.Unknown => "unknown", _ => "skipped"
    };

    private static ApiRequestException KeyActivationChangedError() =>
        new(403, KeyActivationChanged, "API 密钥曾停用或撤销，未发送安装命令。");
    private static ApiRequestException VerificationFailed(string message) => new(503, "verification_failed", message);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\bINSTALL_(?:FAILED|PARSE_FAILED)_[A-Z_0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex InstallFailurePattern();

    [GeneratedRegex(@"\Apackage:/(?:data/app|mnt/expand/[A-Za-z0-9-]+/app|system|system_ext|product|vendor|odm|apex)(?:/[A-Za-z0-9_.=~+@,-]+)*/[A-Za-z0-9_.=~+@,-]+\.apk\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex RemoteApkPattern();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_worker is not null)
            await _worker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
