using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AndroidMirroring.Desktop;

[Flags]
internal enum ApiPermission
{
    None = 0,
    ListDevices = 1 << 0,
    ListApks = 1 << 1,
    UploadApk = 1 << 2,
    CreateInstallTask = 1 << 3,
    ListInstallTasks = 1 << 4,
    CancelInstallTask = 1 << 5,
    VerifyInstallDevice = 1 << 6,
    GetAdbTask = 1 << 7,
    GetHealth = 1 << 8,
    GetApk = 1 << 9,
    GetInstallTask = 1 << 10,
    ListInstallTaskResults = 1 << 11,
    ListAdbCommands = 1 << 12,
    CreateInstantAdbTask = 1 << 13,
    CreateAdbTask = 1 << 14,
    CreateApkSet = 1 << 16,
    CreateUninstallTask = 1 << 17,
    UploadTransferFile = 1 << 18,
    DownloadAdbFile = 1 << 19,
    CreateDeviceConnectionTask = 1 << 20,
    CollectAdbDiagnostics = 1 << 21,
    CreateDeviceNavigationTask = 1 << 22,
    GetUninstallTask = 1 << 23
}

internal sealed record ApiServerSettings
{
    public const int DefaultMaxApkSizeMiB = 256;
    internal const long BytesPerMiB = 1024L * 1024;

    public bool Enabled { get; init; }
    public string ListenAddress { get; init; } = "127.0.0.1";
    public int? HttpPort { get; init; } = 8765;
    public int? HttpsPort { get; init; }
    public string CertificateThumbprint { get; init; } = "";
    public string CertificateHost { get; init; } = "";
    public string TrustedProxyAddress { get; init; } = "";
    public string PublicUrl { get; init; } = "";
    public WireGuardApiBinding? WireGuardBinding { get; init; }
    public string AndroidBuildToolsPath { get; init; } = "";
    public string JavaPath { get; init; } = "";
    public int MaxApkSizeMiB { get; init; } = DefaultMaxApkSizeMiB;
    [JsonIgnore]
    public long MaxApkBytes => MaxApkSizeMiB * BytesPerMiB;
    public string[] ExecutorPriorityDeviceIds { get; init; } = [];
    public string[] EnabledAdbCommands { get; init; } = [];
    public int RequestConcurrency { get; init; } = 32;
    public int UploadConcurrency { get; init; } = 2;
    public int InstantStreamConcurrency { get; init; } = 8;
    public int MaxJsonBodyKiB { get; init; } = 64;
    public int RequestHeadersTimeoutSeconds { get; init; } = 15;
    public int KeepAliveTimeoutSeconds { get; init; } = 60;
    public int CallbackConnectTimeoutSeconds { get; init; } = 5;
    public int CallbackTimeoutSeconds { get; init; } = 12;
    public int CallbackConcurrency { get; init; } = 4;
    public int CallbackResponseKiB { get; init; } = 16;
    public int CallbackQueueLimit { get; init; } = 4_000;
    public int RequestLogLimit { get; init; } = 2_000;
    public int CallbackLogLimit { get; init; } = 4_000;
    public int LogContentKiB { get; init; } = 16;
}

internal sealed record ApiKeyPolicy
{
    public const string UngroupedDeviceGroup = "";

    public string Name { get; init; } = "";
    public DateTimeOffset? ExpiresAt { get; init; }
    public bool Enabled { get; init; }
    public bool HttpsOnly { get; init; }
    public ApiPermission Permissions { get; init; }
    public bool UseExpandedScopes { get; init; }
    public string[] DeviceIds { get; init; } = [];
    public string[] DeviceGroups { get; init; } = [];
    public string[] InstantAdbCommands { get; init; } = [];
    public string[] DeferredAdbCommands { get; init; } = [];
    public bool AllowSplitApkUpload { get; init; }
    public string[] ApkInstallCommands { get; init; } = ["install", "install-multiple", "install-multi-package"];
    public string CallbackUrl { get; init; } = "";
}

internal sealed record ApiKeyInfo(string Id, string Suffix, ApiKeyPolicy Policy)
{
    public bool IsRevoked { get; init; }
    public long ActivationVersion { get; init; }
    public bool IsActive => !IsRevoked && Policy.Enabled && (Policy.ExpiresAt is not { } expiresAt || expiresAt > DateTimeOffset.UtcNow);

    public bool HasPermission(ApiPermission permission) => (Policy.Permissions & permission) == permission;

    public bool AllowsDevice(DeviceEntry device) => AllowsDevice(device.Id, device.Group);

    internal bool AllowsDevice(string deviceId, string? group)
    {
        bool deviceMatches = Policy.DeviceIds?.Contains(deviceId, StringComparer.Ordinal) == true;
        if (!Policy.UseExpandedScopes)
            return deviceMatches || !string.IsNullOrWhiteSpace(group) &&
                Policy.DeviceGroups?.Contains(group, StringComparer.Ordinal) == true;

        var deviceGroup = string.IsNullOrWhiteSpace(group) ? ApiKeyPolicy.UngroupedDeviceGroup : group;
        return (Policy.DeviceIds is not { Length: > 0 } || deviceMatches) &&
            (Policy.DeviceGroups is not { Length: > 0 } || Policy.DeviceGroups.Contains(deviceGroup, StringComparer.Ordinal));
    }
}

internal sealed record ApiKeyCreation(ApiKeyInfo Key, string Secret, string CallbackSecret);

internal sealed record ApiRequestLog(string Id, DateTimeOffset Timestamp, string? KeyId, string? KeyName, string? KeySuffix,
    string ClientIp, string Method, string Path, int HttpStatus, long DurationMs, string? RequestJson, string? ResponseJson,
    string? BatchId = null);

internal sealed record ApiCallbackLog(string RequestId, DateTimeOffset Timestamp, string Url, int Attempt, string Status,
    int? ResponseStatus, string? RequestJson, string? ResponseJson, string? BatchId = null,
    string? CallerId = null, long? ActivationVersion = null);

internal sealed class ApiStore
{
    private const string KeyPrefix = "amk_";
    private const int KeyIdLength = 32;
    private const int KeyLength = 4 + KeyIdLength + 1 + 43;
    private const string TrimRequestLogs = """
        DELETE FROM api_request_logs WHERE rowid IN (
            SELECT rowid FROM api_request_logs ORDER BY rowid DESC LIMIT -1 OFFSET $max);
        """;
    private const string TrimCallbackLogs = """
        DELETE FROM api_callback_logs WHERE id IN (
            SELECT id FROM api_callback_logs WHERE COALESCE(json_extract(value,'$.status'),'') NOT IN ('queued','sending')
            ORDER BY id DESC LIMIT -1 OFFSET $max);
        """;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] CallbackEntropy = "同屏控制台 API 回调密钥 v1"u8.ToArray();
    private const ApiPermission AllPermissions = ApiPermission.ListDevices | ApiPermission.ListApks | ApiPermission.UploadApk |
        ApiPermission.CreateInstallTask | ApiPermission.ListInstallTasks | ApiPermission.CancelInstallTask |
        ApiPermission.VerifyInstallDevice | ApiPermission.GetAdbTask | ApiPermission.GetHealth | ApiPermission.GetApk |
        ApiPermission.GetInstallTask | ApiPermission.ListInstallTaskResults | ApiPermission.ListAdbCommands |
        ApiPermission.CreateInstantAdbTask | ApiPermission.CreateAdbTask |
        ApiPermission.CreateApkSet | ApiPermission.CreateUninstallTask | ApiPermission.UploadTransferFile |
        ApiPermission.DownloadAdbFile | ApiPermission.CreateDeviceConnectionTask | ApiPermission.CollectAdbDiagnostics |
        ApiPermission.CreateDeviceNavigationTask | ApiPermission.GetUninstallTask;
    private readonly LocalDatabase _database;

    public ApiStore(LocalDatabase database)
    {
        _database = database;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var schema = Prepare(connection, """
            CREATE TABLE IF NOT EXISTS api_settings (id INTEGER PRIMARY KEY CHECK(id=1), value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS api_keys (
                id TEXT PRIMARY KEY, suffix TEXT NOT NULL, policy TEXT NOT NULL, digest BLOB NOT NULL,
                callback_secret BLOB, revoked INTEGER NOT NULL DEFAULT 0, activation_version INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS api_request_logs (
                id TEXT PRIMARY KEY, timestamp TEXT NOT NULL, key_id TEXT, client_ip TEXT NOT NULL,
                method TEXT NOT NULL, http_status INTEGER NOT NULL, value TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS api_request_time ON api_request_logs(timestamp DESC);
            CREATE TABLE IF NOT EXISTS api_callback_logs (
                id INTEGER PRIMARY KEY, request_id TEXT NOT NULL, batch_id TEXT NOT NULL, attempt INTEGER NOT NULL, value TEXT NOT NULL,
                UNIQUE(request_id,batch_id,attempt));
            CREATE INDEX IF NOT EXISTS api_callback_request ON api_callback_logs(request_id);
            CREATE INDEX IF NOT EXISTS api_callback_batch ON api_callback_logs(batch_id);
            CREATE INDEX IF NOT EXISTS api_callback_status ON api_callback_logs(json_extract(value,'$.status'),id);
            CREATE INDEX IF NOT EXISTS api_callback_terminal ON api_callback_logs(id)
                WHERE COALESCE(json_extract(value,'$.status'),'') NOT IN ('queued','sending');
            """);
        schema.Transaction = transaction;
        schema.ExecuteNonQuery();
        using var column = Prepare(connection, "SELECT 1 FROM pragma_table_info('api_keys') WHERE name='activation_version'");
        column.Transaction = transaction;
        if (column.ExecuteScalar() is null)
        {
            column.CommandText = "ALTER TABLE api_keys ADD COLUMN activation_version INTEGER NOT NULL DEFAULT 0";
            column.ExecuteNonQuery();
        }
        MigratePermissions(connection, transaction);
        MigrateApkPermissions(connection, transaction);
        transaction.Commit();
    }

    private static void MigratePermissions(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var migration = Prepare(connection, """
            INSERT OR IGNORE INTO store(category,id,value) VALUES('meta','api-permissions-version','3')
            """);
        migration.Transaction = transaction;
        if (migration.ExecuteNonQuery() == 0)
            return;

        // 拆分原有接口授权。受包规则约束的操作须重新授权，其他密钥保留已有的专用安装能力。
        const ApiPermission packagePermissions = ApiPermission.ListApks | ApiPermission.GetApk | ApiPermission.UploadApk |
            ApiPermission.CreateInstallTask | ApiPermission.VerifyInstallDevice;
        using var update = Prepare(connection, """
            WITH previous AS (
                SELECT id, COALESCE(CAST(json_extract(policy,'$.permissions') AS INTEGER),0) & 255 AS permissions,
                    COALESCE(json_array_length(policy,'$.apkRules'),0)>0
                    OR COALESCE(json_extract(policy,'$.useExpandedScopes'),0)=0 AS limited
                FROM api_keys
            )
            UPDATE api_keys
            SET policy=json_set(json_remove(api_keys.policy,'$.apkRules','$.instantAdbActions','$.deferredAdbActions'),
                '$.permissions', (previous.permissions | $health
                    | CASE WHEN (previous.permissions & $apkList)<>0 THEN $apkDetail ELSE 0 END
                    | CASE WHEN (previous.permissions & $installList)<>0 THEN $installDetailAndResults ELSE 0 END)
                & CASE WHEN previous.limited THEN $packageRestricted ELSE $all END,
                '$.deferredAdbCommands', json(CASE WHEN NOT previous.limited AND (previous.permissions & $install)<>0
                    THEN '["install"]' ELSE '[]' END))
            FROM previous WHERE api_keys.id=previous.id;
            INSERT OR IGNORE INTO api_settings(id,value) VALUES(1,'{}');
            UPDATE api_settings SET value=json_set(json_remove(value,'$.enabledAdbActions'), '$.enabledAdbCommands',
                json(CASE WHEN EXISTS(SELECT 1 FROM api_keys WHERE (json_extract(policy,'$.permissions') & $install)<>0)
                    THEN '["install"]' ELSE '[]' END)) WHERE id=1;
            """, ("$health", (int)ApiPermission.GetHealth), ("$apkList", (int)ApiPermission.ListApks),
            ("$apkDetail", (int)ApiPermission.GetApk), ("$installList", (int)ApiPermission.ListInstallTasks),
            ("$installDetailAndResults", (int)(ApiPermission.GetInstallTask | ApiPermission.ListInstallTaskResults)),
            ("$packageRestricted", (int)(AllPermissions & ~packagePermissions)), ("$all", (int)AllPermissions),
            ("$install", (int)ApiPermission.CreateInstallTask));
        update.Transaction = transaction;
        update.ExecuteNonQuery();
    }

    private static void MigrateApkPermissions(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var migration = Prepare(connection, """
            INSERT OR IGNORE INTO store(category,id,value) VALUES('meta','api-apk-permissions-version','1')
            """);
        migration.Transaction = transaction;
        if (migration.ExecuteNonQuery() == 0)
            return;

        // 迁移旧组件权限和安装方式，沿用旧授权范围，避免合并入口后扩大密钥能力。
        const int retiredComponentUploadPermission = 1 << 15;
        using var update = Prepare(connection, """
            WITH previous AS (
                SELECT id, COALESCE(CAST(json_extract(policy,'$.permissions') AS INTEGER),0) AS permissions,
                    EXISTS(SELECT 1 FROM json_each(policy,'$.deferredAdbCommands') WHERE value='uninstall') AS may_uninstall
                FROM api_keys
            )
            UPDATE api_keys SET policy=json_set(api_keys.policy,
                '$.permissions', (previous.permissions & ~$componentUpload
                    & CASE WHEN previous.may_uninstall THEN -1 ELSE ~$createUninstall END)
                    | CASE WHEN (previous.permissions & $componentUpload)<>0 THEN $upload ELSE 0 END
                    | CASE WHEN (previous.permissions & $getAdb)<>0 THEN $getUninstall ELSE 0 END,
                '$.allowSplitApkUpload', json(CASE WHEN (previous.permissions & $componentUpload)<>0 THEN 'true' ELSE 'false' END),
                '$.apkInstallCommands', json((SELECT json_group_array(value) FROM json_each(api_keys.policy,'$.deferredAdbCommands')
                    WHERE value IN ('install','install-multiple','install-multi-package'))),
                '$.deferredAdbCommands', json((SELECT json_group_array(value) FROM json_each(api_keys.policy,'$.deferredAdbCommands')
                    WHERE value NOT IN ('install','install-multiple','install-multi-package','uninstall'))))
            FROM previous WHERE api_keys.id=previous.id;
            """, ("$componentUpload", retiredComponentUploadPermission), ("$upload", (int)ApiPermission.UploadApk),
            ("$createUninstall", (int)ApiPermission.CreateUninstallTask), ("$getUninstall", (int)ApiPermission.GetUninstallTask),
            ("$getAdb", (int)ApiPermission.GetAdbTask));
        update.Transaction = transaction;
        update.ExecuteNonQuery();
    }

    public ApiServerSettings LoadSettings()
    {
        using var connection = _database.Open();
        return LoadSettings(connection, null);
    }

    private static ApiServerSettings LoadSettings(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Prepare(connection, "SELECT value FROM api_settings WHERE id=1");
        command.Transaction = transaction;
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<ApiServerSettings>(value, JsonOptions) ?? new() : new();
    }

    public void SaveSettings(ApiServerSettings settings)
    {
        ApiHost.ValidateSettings(settings);
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var previous = LoadSettings(connection, transaction);
        Execute(connection, transaction, """
            INSERT INTO api_settings(id,value) VALUES(1,$value) ON CONFLICT(id) DO UPDATE SET value=excluded.value
            """, ("$value", Serialize(settings with { EnabledAdbCommands = NormalizeAdbCommands(settings.EnabledAdbCommands) })));
        if (settings.RequestLogLimit < previous.RequestLogLimit)
            Execute(connection, transaction, TrimRequestLogs, ("$max", settings.RequestLogLimit));
        if (settings.CallbackLogLimit < previous.CallbackLogLimit)
            Execute(connection, transaction, TrimCallbackLogs, ("$max", settings.CallbackLogLimit));
        transaction.Commit();
    }

    internal (int Requests, int Callbacks) GetLogTrimCounts(ApiServerSettings candidate)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var previous = LoadSettings(connection, transaction);
        bool trimRequests = candidate.RequestLogLimit < previous.RequestLogLimit;
        bool trimCallbacks = candidate.CallbackLogLimit < previous.CallbackLogLimit;
        if (!trimRequests && !trimCallbacks)
            return (0, 0);
        using var command = Prepare(connection, """
            SELECT CASE WHEN $trimRequests THEN MAX(0, (SELECT count(*) FROM api_request_logs) - $requests) ELSE 0 END,
                   CASE WHEN $trimCallbacks THEN MAX(0, (SELECT count(*) FROM api_callback_logs
                           WHERE COALESCE(json_extract(value,'$.status'),'') NOT IN ('queued','sending')) - $callbacks) ELSE 0 END
            """, ("$trimRequests", trimRequests), ("$trimCallbacks", trimCallbacks),
            ("$requests", candidate.RequestLogLimit), ("$callbacks", candidate.CallbackLogLimit));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    public IReadOnlyList<ApiKeyInfo> ListKeys()
    {
        using var connection = _database.Open();
        using var command = Prepare(connection, "SELECT id,suffix,policy,revoked,activation_version FROM api_keys ORDER BY rowid DESC");
        using var reader = command.ExecuteReader();
        var keys = new List<ApiKeyInfo>();
        while (reader.Read())
            keys.Add(ReadKey(reader));
        return keys;
    }

    public ApiKeyInfo? FindKey(string id)
    {
        using var connection = _database.Open();
        using var command = Prepare(connection, "SELECT id,suffix,policy,revoked,activation_version FROM api_keys WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadKey(reader) : null;
    }

    internal ApiKeyInfo? FindCallbackKey(SqliteConnection connection, SqliteTransaction transaction, string callerId)
    {
        using var command = Prepare(connection, """
            SELECT id,suffix,policy,revoked,activation_version FROM api_keys WHERE id=$id
                AND EXISTS(SELECT 1 FROM api_settings WHERE id=1 AND json_extract(value,'$.enabled')=1)
            """, ("$id", callerId));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadKey(reader) : null;
    }

    public ApiKeyCreation CreateKey(string name, DateTimeOffset? expiresAt = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var policy = new ApiKeyPolicy { Name = ValidateName(name), ExpiresAt = expiresAt, UseExpandedScopes = true };
        var (secret, callback, protectedCallback) = GenerateSecrets(id);
        var suffix = secret[^4..];
        Execute("""
            INSERT INTO api_keys(id,suffix,policy,digest,callback_secret) VALUES($id,$suffix,$policy,$digest,$callback)
            """, ("$id", id), ("$suffix", suffix), ("$policy", Serialize(policy)), ("$digest", Digest(secret)),
            ("$callback", protectedCallback));
        return new(new ApiKeyInfo(id, suffix, policy), secret, callback);
    }

    public void SaveKey(string id, ApiKeyPolicy policy)
    {
        if ((policy.Permissions & ~AllPermissions) != 0)
            throw new ArgumentException("包含未支持的接口权限。", nameof(policy));
        var callbackUrl = policy.CallbackUrl?.Trim() ?? "";
        if (callbackUrl.Length != 0 && (!Uri.TryCreate(callbackUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != 443 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0))
            throw new ArgumentException("回调地址须使用 HTTPS 和 443 端口，且不能包含凭证、查询参数或片段。", nameof(policy));
        policy = policy with
        {
            Name = ValidateName(policy.Name), DeviceIds = NormalizeList(policy.DeviceIds),
            DeviceGroups = NormalizeList(policy.DeviceGroups, policy.UseExpandedScopes),
            CallbackUrl = callbackUrl,
            AllowSplitApkUpload = policy.AllowSplitApkUpload && (policy.Permissions & ApiPermission.UploadApk) != 0,
            ApkInstallCommands = (policy.ApkInstallCommands ?? []).Where(command =>
                command is "install" or "install-multiple" or "install-multi-package").Distinct(StringComparer.Ordinal).ToArray(),
            InstantAdbCommands = NormalizeAdbCommands(policy.InstantAdbCommands, instant: true),
            DeferredAdbCommands = NormalizeAdbCommands(policy.DeferredAdbCommands, instant: false)
        };
        // 防止旧策略快照在迁移后覆盖新名单，尤其是含义已变更的空名单。
        if (Execute("""
            UPDATE api_keys SET policy=$policy,
                activation_version=activation_version+CASE WHEN $enabled=0 AND json_extract(policy,'$.enabled')=1 THEN 1 ELSE 0 END
            WHERE id=$id AND (revoked=0 OR $enabled=0)
                AND ($expanded=1 OR COALESCE(json_extract(policy,'$.useExpandedScopes'),0)=0)
            """, ("$policy", Serialize(policy)), ("$id", id), ("$enabled", policy.Enabled), ("$expanded", policy.UseExpandedScopes)) == 0)
            throw new InvalidOperationException("密钥不存在、已撤销或权限策略已经更新。请重新打开密钥后再操作。");
    }

    public ApiKeyCreation RotateKey(string id)
    {
        var (secret, callback, protectedCallback) = GenerateSecrets(id);
        using var connection = _database.Open();
        using var command = Prepare(connection, """
            UPDATE api_keys SET suffix=$suffix,digest=$digest,callback_secret=$callback,revoked=0 WHERE id=$id
            RETURNING id,suffix,policy,revoked,activation_version
            """, ("$id", id), ("$suffix", secret[^4..]), ("$digest", Digest(secret)), ("$callback", protectedCallback));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("密钥不存在。");
        return new(ReadKey(reader), secret, callback);
    }

    public void RevokeKey(string id)
    {
        Execute("""
            UPDATE api_keys SET revoked=1,callback_secret=NULL,policy=json_set(policy,'$.enabled',json('false')),
                activation_version=activation_version+1 WHERE id=$id AND revoked=0
            """, ("$id", id));
    }

    public ApiKeyInfo? Authenticate(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != KeyLength || !token.StartsWith(KeyPrefix, StringComparison.Ordinal) ||
            token[KeyPrefix.Length + KeyIdLength] != '.' || !Guid.TryParseExact(token.AsSpan(KeyPrefix.Length, KeyIdLength), "N", out var id))
            return null;

        using var connection = _database.Open();
        using var command = Prepare(connection, "SELECT id,suffix,policy,revoked,activation_version,digest FROM api_keys WHERE id=$id", ("$id", id.ToString("N")));
        using var reader = command.ExecuteReader();
        if (!reader.Read() || !CryptographicOperations.FixedTimeEquals(Digest(token), reader.GetFieldValue<byte[]>(5)))
            return null;
        return ReadKey(reader);
    }

    public string? LoadCallbackSecret(string id, long? activationVersion = null)
    {
        using var connection = _database.Open();
        using var command = Prepare(connection, """
            SELECT callback_secret FROM api_keys WHERE id=$id AND revoked=0
                AND ($version IS NULL OR activation_version=$version)
            """, ("$id", id), ("$version", activationVersion));
        if (command.ExecuteScalar() is not byte[] protectedSecret)
            return null;
        var secret = ProtectedData.Unprotect(protectedSecret, CallbackEntropy, DataProtectionScope.CurrentUser);
        try { return Base64Url.EncodeToString(secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public void AddRequestLog(ApiRequestLog entry)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var settings = LoadSettings(connection, transaction);
        int maxBytes = settings.LogContentKiB * 1024;
        entry = entry with
        {
            Path = SafeText(entry.Path.Split('?', '#')[0]), Method = SafeText(entry.Method).ToUpperInvariant(),
            KeyName = entry.KeyName != null ? SafeText(entry.KeyName) : null,
            RequestJson = SanitizeJson(entry.RequestJson, maxBytes), ResponseJson = SanitizeJson(entry.ResponseJson, maxBytes)
        };
        Execute(connection, transaction, """
            INSERT OR IGNORE INTO api_request_logs(id,timestamp,key_id,client_ip,method,http_status,value)
            VALUES($id,$timestamp,$key,$ip,$method,$status,$value);
            """ + TrimRequestLogs, ("$id", entry.Id), ("$timestamp", UtcText(entry.Timestamp)), ("$key", entry.KeyId),
            ("$ip", entry.ClientIp), ("$method", entry.Method), ("$status", entry.HttpStatus), ("$value", Serialize(entry)),
            ("$max", settings.RequestLogLimit));
        transaction.Commit();
    }

    public IReadOnlyList<ApiRequestLog> ListRequestLogs(string? keyId = null, string? clientIp = null, int limit = 100,
        int offset = 0, DateTimeOffset? since = null, string? method = null, int? httpStatus = null, DateTimeOffset? until = null) =>
        QueryJson<ApiRequestLog>("""
            SELECT value FROM api_request_logs
            WHERE ($key IS NULL OR key_id=$key) AND ($ip IS NULL OR client_ip=$ip)
                AND ($since IS NULL OR timestamp >= $since) AND ($until IS NULL OR timestamp <= $until)
                AND ($method IS NULL OR method=$method) AND ($status IS NULL OR http_status=$status)
            ORDER BY timestamp DESC,rowid DESC LIMIT $limit OFFSET $offset
            """, ("$key", FilterValue(keyId)), ("$ip", FilterValue(clientIp)), ("$since", since.HasValue ? UtcText(since.Value) : null),
            ("$until", until.HasValue ? UtcText(until.Value) : null), ("$method", FilterValue(method)?.ToUpperInvariant()),
            ("$status", httpStatus), ("$limit", Math.Clamp(limit, 1, 200)), ("$offset", Math.Max(offset, 0)));

    public ApiRequestLog? FindRequestLog(string id) =>
        QueryJson<ApiRequestLog>("SELECT value FROM api_request_logs WHERE id=$id", ("$id", id)).FirstOrDefault();

    public void AddCallbackLog(ApiCallbackLog entry)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var settings = LoadSettings(connection, transaction);
        int maxBytes = settings.LogContentKiB * 1024;
        entry = entry with
        {
            Url = Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ? CallbackLogUrl(uri) : "",
            RequestJson = SanitizeJson(entry.RequestJson, maxBytes), ResponseJson = SanitizeJson(entry.ResponseJson, maxBytes)
        };
        Execute(connection, transaction, """
            INSERT INTO api_callback_logs(request_id,batch_id,attempt,value) VALUES($request,$batch,$attempt,$value)
            ON CONFLICT(request_id,batch_id,attempt) DO UPDATE SET value=excluded.value
                WHERE COALESCE(json_extract(api_callback_logs.value,'$.status'),'') NOT IN ('queued','sending');
            """ + TrimCallbackLogs, ("$request", entry.RequestId), ("$batch", entry.BatchId ?? ""), ("$attempt", entry.Attempt),
            ("$value", Serialize(entry)), ("$max", settings.CallbackLogLimit));
        transaction.Commit();
    }

    internal bool QueueCallback(SqliteConnection connection, SqliteTransaction transaction, ApiCallbackLog entry)
    {
        var settings = LoadSettings(connection, transaction);
        // 正文由回调调度器生成，保留字节表示供签名与投递共用。
        entry = entry with { Url = CallbackLogUrl(new Uri(entry.Url)) };
        var skipped = entry with
        {
            Status = "skipped",
            ResponseJson = ApiLogPayload.Format(new { message = "回调队列已满，已跳过本次投递。" })
        };
        using var command = Prepare(connection, """
            INSERT INTO api_callback_logs(request_id,batch_id,attempt,value)
            SELECT $request,$batch,$attempt,
                CASE WHEN (SELECT COUNT(*) FROM api_callback_logs WHERE json_extract(value,'$.status') IN ('queued','sending'))
                    < $max THEN $queued ELSE $skipped END
            WHERE NOT EXISTS (SELECT 1 FROM api_callback_logs
                WHERE batch_id=$batch AND ($batch<>'' OR request_id=$request))
            RETURNING json_extract(value,'$.status');
            """, ("$request", entry.RequestId), ("$batch", entry.BatchId ?? ""), ("$attempt", entry.Attempt),
            ("$queued", Serialize(entry)), ("$skipped", Serialize(skipped)), ("$max", settings.CallbackQueueLimit));
        command.Transaction = transaction;
        var status = command.ExecuteScalar() as string;
        if (status == "skipped")
            Execute(connection, transaction, TrimCallbackLogs, ("$max", settings.CallbackLogLimit));
        return status == "queued";
    }

    internal (ApiServerSettings Settings, List<ApiCallbackLog> Logs) ClaimCallbacks()
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        // 配置与领取在同一事务读取，避免调整并发后仍按过时额度领取。
        var settings = LoadSettings(connection, transaction);
        using var command = Prepare(connection, """
            UPDATE api_callback_logs SET value=json_set(value,'$.status','sending')
            WHERE id IN (SELECT id FROM api_callback_logs
                WHERE json_extract(value,'$.status')='queued' ORDER BY id LIMIT $limit)
            RETURNING value;
            """, ("$limit", settings.CallbackConcurrency));
        command.Transaction = transaction;
        var logs = new List<ApiCallbackLog>(settings.CallbackConcurrency);
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (JsonSerializer.Deserialize<ApiCallbackLog>(reader.GetString(0), JsonOptions) is { } log)
                    logs.Add(log);
        transaction.Commit();
        return (settings, logs);
    }

    internal void FinishCallback(ApiCallbackLog entry)
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var settings = LoadSettings(connection, transaction);
        Execute(connection, transaction, """
            UPDATE api_callback_logs
            SET value=json_set(value,'$.status',$status,'$.responseStatus',$httpStatus,'$.responseJson',$response)
            WHERE request_id=$request AND batch_id=$batch AND attempt=$attempt
                AND json_extract(value,'$.status')='sending';
            """ + TrimCallbackLogs, ("$request", entry.RequestId), ("$batch", entry.BatchId ?? ""), ("$attempt", entry.Attempt),
            ("$status", entry.Status), ("$httpStatus", entry.ResponseStatus),
            ("$response", SanitizeJson(entry.ResponseJson, settings.LogContentKiB * 1024)), ("$max", settings.CallbackLogLimit));
        transaction.Commit();
    }

    internal void RecoverCallbackLogs()
    {
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var settings = LoadSettings(connection, transaction);
        Execute(connection, transaction, """
            UPDATE api_callback_logs
            SET value=json_set(value,'$.status','unconfirmed','$.responseJson',$reason)
            WHERE json_extract(value,'$.status')='sending';
            """ + TrimCallbackLogs, ("$reason", ApiLogPayload.Format(new { message = "桌面端重启前未取得回执。请向接收方核实。" })),
            ("$max", settings.CallbackLogLimit));
        transaction.Commit();
    }

    internal static string CallbackLogUrl(Uri uri)
    {
        if (uri.Scheme is not ("https" or "http"))
            return "";
        var url = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.GetLeftPart(UriPartial.Path);
        return SafeText(url) == url ? url : $"已脱敏（{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))}）";
    }

    public IReadOnlyList<ApiCallbackLog> ListCallbackLogs(string requestId, string? batchId = null, int limit = 100, int offset = 0) =>
        QueryJson<ApiCallbackLog>("""
            SELECT value FROM api_callback_logs WHERE request_id=$request OR ($batch IS NOT NULL AND batch_id=$batch)
            ORDER BY id DESC LIMIT $limit OFFSET $offset
            """, ("$request", requestId), ("$batch", FilterValue(batchId)), ("$limit", Math.Clamp(limit, 1, 200)), ("$offset", Math.Max(offset, 0)));

    private static ApiKeyInfo ReadKey(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1),
        JsonSerializer.Deserialize<ApiKeyPolicy>(reader.GetString(2), JsonOptions) ?? throw new InvalidDataException("密钥策略无法读取。"))
        { IsRevoked = reader.GetBoolean(3), ActivationVersion = reader.GetInt64(4) };

    private static (string Secret, string CallbackSecret, byte[] ProtectedCallback) GenerateSecrets(string id)
    {
        Span<byte> secretBytes = stackalloc byte[32];
        var callbackBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            RandomNumberGenerator.Fill(secretBytes);
            var protectedCallback = ProtectedData.Protect(callbackBytes, CallbackEntropy, DataProtectionScope.CurrentUser);
            return ($"{KeyPrefix}{id}.{Base64Url.EncodeToString(secretBytes)}", Base64Url.EncodeToString(callbackBytes), protectedCallback);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
            CryptographicOperations.ZeroMemory(callbackBytes);
        }
    }

    private static byte[] Digest(string token)
    {
        Span<byte> buffer = stackalloc byte[KeyLength];
        Encoding.ASCII.GetBytes(token, buffer);
        try { return SHA256.HashData(buffer); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static string ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (name.Length > 100)
            throw new ArgumentException("密钥名称不能超过 100 个字符。", nameof(name));
        return name;
    }

    internal static string[] NormalizeAdbCommands(IEnumerable<string>? values, bool? instant = null) => (values ?? [])
        .Select(value => value?.Trim()).Select(value => ApiAdbTaskService.Commands.FirstOrDefault(command => command.Name == value &&
            (instant == null ? command.HasApiSwitch : instant == true ? command.SupportsInstant : command.SupportsDeferred))?.Name
            ?? throw new ArgumentException("包含未开放或不支持此执行模式的 ADB 命令。", nameof(values)))
        .Distinct(StringComparer.Ordinal).ToArray();

    private static string[] NormalizeList(IEnumerable<string>? values, bool allowUngrouped = false) => (values ?? [])
        .Where(value => !string.IsNullOrWhiteSpace(value) || allowUngrouped && value == ApiKeyPolicy.UngroupedDeviceGroup)
        .Select(value => value.Trim()).Distinct(StringComparer.Ordinal).ToArray();

    private static string? FilterValue(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string UtcText(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.Open();
        return Execute(connection, null, sql, parameters);
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Prepare(connection, sql, parameters);
        command.Transaction = transaction;
        return command.ExecuteNonQuery();
    }

    private IReadOnlyList<T> QueryJson<T>(string sql, params (string Name, object? Value)[] parameters) where T : class
    {
        using var connection = _database.Open();
        using var command = Prepare(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        var results = new List<T>();
        while (reader.Read())
            if (JsonSerializer.Deserialize<T>(reader.GetString(0), JsonOptions) is { } record)
                results.Add(record);
        return results;
    }

    private static SqliteCommand Prepare(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string SafeText(string value) => value.Contains(KeyPrefix, StringComparison.OrdinalIgnoreCase) ||
        value.Contains("Bearer ", StringComparison.OrdinalIgnoreCase) || value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("sha256=", StringComparison.OrdinalIgnoreCase)
        ? "已脱敏" : value;

    private static string? SanitizeJson(string? json, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        const string omitted = "{\"提示\":\"参数未记录\"}";
        if (json.Length > maxBytes * 4)
            return omitted;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
                WriteRedacted(writer, document.RootElement);
            return stream.Length <= maxBytes ? Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length) : omitted;
        }
        catch (JsonException)
        {
            return omitted;
        }
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                var name = new string(property.Name.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
                writer.WritePropertyName(SafeText(property.Name));
                if (name is "authorization" or "proxyauthorization" or "apikey" or "xapikey" or "cookie" or "setcookie" or "signature" or
                    "xsignature" or "xcallbacksignature" or "xmirrorsignature" or "privatekey" or "output" or "stderr" or "stdout" or
                    "path" or "localpath" or "filepath" or "file" or "bytes" or "apkbytes" || name.Contains("secret", StringComparison.Ordinal) ||
                    name.EndsWith("token", StringComparison.Ordinal) || name.EndsWith("password", StringComparison.Ordinal))
                    writer.WriteStringValue("已脱敏");
                else
                    WriteRedacted(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
                WriteRedacted(writer, item);
            writer.WriteEndArray();
        }
        else if (value.ValueKind == JsonValueKind.String)
            writer.WriteStringValue(SafeText(value.GetString()!));
        else
            value.WriteTo(writer);
    }
}
