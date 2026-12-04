using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AndroidMirroring.Desktop;

public sealed class LocalDatabase
{
    private const string DevicePropertiesCategory = "device-properties";
    private const string PopupRuleSetCategory = "workflow-popup-rule-set";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    public string DataDirectory { get; }

    public LocalDatabase(string path)
    {
        var fullPath = Path.GetFullPath(path);
        DataDirectory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(DataDirectory);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = fullPath, DefaultTimeout = 5 }.ToString();

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS devices (id TEXT PRIMARY KEY, value TEXT NOT NULL, fingerprint TEXT);
            CREATE UNIQUE INDEX IF NOT EXISTS device_fingerprint ON devices(fingerprint) WHERE fingerprint IS NOT NULL;
            CREATE TABLE IF NOT EXISTS store (category TEXT NOT NULL, id TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(category, id));
            CREATE TABLE IF NOT EXISTS pending_operations (device_id TEXT PRIMARY KEY, reason TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS operations (
                batch_id TEXT NOT NULL, device_id TEXT NOT NULL, value TEXT NOT NULL, created_at TEXT NOT NULL,
                PRIMARY KEY(batch_id, device_id));
            """;
        command.ExecuteNonQuery();

        if (Scalar("SELECT value FROM store WHERE category='meta' AND id='initialized'") is null)
        {
            SaveCommandTemplate(new CommandTemplate("device-model", "读取设备型号", "shell getprop ro.product.model"));
            SaveCommandTemplate(new CommandTemplate("android-version", "读取 Android 版本", "shell getprop ro.build.version.release"));
            SaveCommandTemplate(new CommandTemplate("installed-apps", "列出已安装应用", "shell pm list packages"));
            Save("meta", "initialized", true);
        }
    }

    public AppSettings LoadSettings() => Read<AppSettings>("settings", "desktop") ?? new();
    public void SaveSettings(AppSettings settings) => Save("settings", "desktop", settings);

    internal string? LoadApkSdkLicenseVersion() => Read<string>("settings", "apk-sdk-license");
    internal void SaveApkSdkLicenseVersion(string version) => Save("settings", "apk-sdk-license", version);

    internal string[] LoadDeviceWallOrder()
    {
        try
        {
            return Read<string[]>("settings", "device-wall-order") ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal void SaveDeviceWallOrder(string[] deviceIds) => Save("settings", "device-wall-order", deviceIds);
    public IReadOnlyList<WorkflowDefinition> LoadWorkflows() => List<WorkflowDefinition>("workflow");
    public void SaveWorkflow(WorkflowDefinition workflow)
    {
        if (workflow.PopupBindings is not { Count: > 0 } bindings)
        {
            Save("workflow", workflow.Id, workflow);
            return;
        }

        var packages = new HashSet<string>(StringComparer.Ordinal);
        if (bindings.Any(binding => binding == null || !WorkflowRunner.IsAppPackageName(binding.PackageName) ||
            string.IsNullOrWhiteSpace(binding.RuleSetId) || !packages.Add(binding.PackageName)))
            throw new ArgumentException("每个应用只能绑定一个弹窗规则集，请检查应用包名和绑定。");

        // 将引用验证和写入合并，避免规则集在两次语句之间被删除。
        if (Execute("""
            INSERT INTO store(category,id,value)
            SELECT 'workflow',$id,$value
            WHERE NOT EXISTS (
                SELECT 1 FROM json_each($value,'$.popupBindings') AS b
                LEFT JOIN store AS rule_set ON rule_set.category=$ruleCategory
                    AND rule_set.id=json_extract(b.value,'$.ruleSetId')
                WHERE rule_set.id IS NULL
                    OR json_extract(rule_set.value,'$.packageName') IS NOT json_extract(b.value,'$.packageName')
            )
            ON CONFLICT(category,id) DO UPDATE SET value=excluded.value
            """, ("$id", workflow.Id), ("$value", Serialize(workflow)), ("$ruleCategory", PopupRuleSetCategory)) == 0)
            throw new InvalidOperationException("绑定的弹窗规则集不存在，或其应用与绑定包名不同。");
    }

    public void RemoveWorkflow(string id) => Delete("workflow", id);

    public IReadOnlyList<WorkflowPopupRuleSet> LoadPopupRuleSets() => List<WorkflowPopupRuleSet>(PopupRuleSetCategory);

    public void SavePopupRuleSet(WorkflowPopupRuleSet ruleSet)
    {
        if (string.IsNullOrWhiteSpace(ruleSet.Id) || string.IsNullOrWhiteSpace(ruleSet.Name) ||
            !WorkflowRunner.IsAppPackageName(ruleSet.PackageName) || ruleSet.Rules is not { Count: <= 12 } rules)
            throw new ArgumentException("请填写规则集名称和有效的应用包名，每个规则集最多包含 12 条规则。");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (rules.Any(rule => rule == null || string.IsNullOrWhiteSpace(rule.Id) || rule.Id.Length > 128 || !ids.Add(rule.Id) ||
            string.IsNullOrWhiteSpace(rule.Name) || !IsPopupSelectorValid(rule.Popup) ||
            !IsPopupSelectorValid(rule.Dismiss ?? rule.PopupAnchor) ||
            rule.Dismiss != null && rule.PopupAnchor != null))
            throw new ArgumentException("请填写规则名称和弹窗定位条件，并为仅识别规则填写确认元素，为自动关闭规则填写专用关闭控件。");
        // 元素服务限制单条请求为 64 KiB，此处为包名、弹窗标识等请求字段留出空间。
        if (JsonSerializer.SerializeToUtf8Bytes(rules.Select(rule => new { rule.Id, rule.Popup, rule.Dismiss, rule.PopupAnchor }), JsonOptions).Length > 60 * 1024)
            throw new ArgumentException("这组弹窗定位条件太长，请缩短条件或减少规则条数。");

        if (Execute("""
            INSERT INTO store(category,id,value)
            SELECT $category,$id,$value
            WHERE NOT EXISTS (
                SELECT 1 FROM store AS w, json_each(w.value,'$.popupBindings') AS b
                WHERE w.category='workflow' AND json_extract(b.value,'$.ruleSetId')=$id
                    AND json_extract(b.value,'$.packageName') IS NOT $package
            )
            ON CONFLICT(category,id) DO UPDATE SET value=excluded.value
            """, ("$category", PopupRuleSetCategory), ("$id", ruleSet.Id), ("$value", Serialize(ruleSet)),
            ("$package", ruleSet.PackageName)) == 0)
            throw new InvalidOperationException("规则集已绑定到工作流。请先解除绑定，再修改应用包名。");
    }

    public void RemovePopupRuleSet(string id)
    {
        if (Execute("""
            DELETE FROM store WHERE category=$category AND id=$id
                AND NOT EXISTS (
                    SELECT 1 FROM store AS w, json_each(w.value,'$.popupBindings') AS b
                    WHERE w.category='workflow' AND json_extract(b.value,'$.ruleSetId')=$id
                )
            """, ("$category", PopupRuleSetCategory), ("$id", id)) == 0 &&
            Scalar("SELECT 1 FROM store WHERE category=$category AND id=$id", ("$category", PopupRuleSetCategory), ("$id", id)) is not null)
            throw new InvalidOperationException("规则集已绑定到工作流。请先解除绑定，再删除规则集。");
    }

    private static bool IsPopupSelectorValid(ElementSelector? selector) =>
        selector is { Bounds: null, InputLabel: null } &&
        (!string.IsNullOrWhiteSpace(selector.ResourceId) || !string.IsNullOrWhiteSpace(selector.Text) ||
            !string.IsNullOrWhiteSpace(selector.ContentDescription)) &&
        ValidField(selector.ResourceId) && ValidField(selector.Text) &&
        ValidField(selector.ContentDescription) && ValidField(selector.ClassName);

    private static bool ValidField(string? value) => value is null ||
        value.Length <= 512 && !string.IsNullOrWhiteSpace(value);

    public IReadOnlyList<CommandTemplate> LoadCommandTemplates() => List<CommandTemplate>("command");
    public void SaveCommandTemplate(CommandTemplate template) => Save("command", template.Id, template);
    public void RemoveCommandTemplate(string id) => Delete("command", id);

    internal IReadOnlyList<DeviceEntry> LoadDevices() =>
        Query<DeviceEntry>("SELECT value FROM devices ORDER BY rowid");

    internal void SaveDevice(DeviceEntry entry) => Execute("""
        INSERT INTO devices(id,value) VALUES($id,$value)
        ON CONFLICT(id) DO UPDATE SET value=excluded.value
        """, ("$id", entry.Id), ("$value", Serialize(entry)));

    internal void RegisterDiscoveredDevice(DeviceEntry entry, string fingerprint)
    {
        try
        {
            Execute("INSERT INTO devices(id,value,fingerprint) VALUES($id,$value,$fingerprint)",
                ("$id", entry.Id), ("$value", Serialize(entry)), ("$fingerprint", fingerprint));
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException("此设备已登记，请刷新 ADB 设备列表。", error);
        }
    }

    internal DevicePropertySnapshot? LoadDeviceProperties(string id) => Read<DevicePropertySnapshot>(DevicePropertiesCategory, id);
    internal void SaveDeviceProperties(string id, DevicePropertySnapshot snapshot) => Save(DevicePropertiesCategory, id, snapshot);
    internal int ClearDeviceProperties() =>
        Execute("DELETE FROM store WHERE category=$category", ("$category", DevicePropertiesCategory));

    internal void RemoveDevice(string id)
    {
        if (HasPendingOperation(id))
            throw new InvalidOperationException("请先核实该设备的待确认操作。");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Prepare(connection, """
            DELETE FROM devices WHERE id=$id;
            DELETE FROM store WHERE category=$category AND id=$id;
            """, [("$id", id), ("$category", DevicePropertiesCategory)]);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal bool MatchFingerprint(string id, string fingerprint, bool remember = true)
    {
        if (remember)
        {
            try
            {
                Execute("UPDATE devices SET fingerprint=$fingerprint WHERE id=$id AND fingerprint IS NULL",
                    ("$id", id), ("$fingerprint", fingerprint));
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 19)
            {
                return false;
            }
        }
        if (Scalar("SELECT id FROM devices WHERE fingerprint=$fingerprint AND id<>$id",
            ("$fingerprint", fingerprint), ("$id", id)) is not null)
            return false;
        var registered = Scalar("SELECT fingerprint FROM devices WHERE id=$id", ("$id", id)) as string;
        return registered == fingerprint || !remember && registered is null;
    }

    internal bool MatchesRegisteredFingerprint(string id, string fingerprint) =>
        Scalar("SELECT fingerprint FROM devices WHERE id=$id", ("$id", id)) as string == fingerprint;

    internal string? FindDeviceIdByFingerprint(string fingerprint) =>
        Scalar("SELECT id FROM devices WHERE fingerprint=$fingerprint", ("$fingerprint", fingerprint)) as string;

    internal bool HasPendingOperation(string id) =>
        Scalar("SELECT reason FROM pending_operations WHERE device_id=$id", ("$id", id)) is not null;

    internal bool BeginOperation(string id) => Execute(
        "INSERT OR IGNORE INTO pending_operations(device_id,reason) VALUES($id,'操作已开始')", ("$id", id)) == 1;

    internal void CompleteOperation(string id) =>
        Execute("DELETE FROM pending_operations WHERE device_id=$id", ("$id", id));

    internal void SaveResult(string batchId, OperationResult result) => Execute("""
        INSERT INTO operations(batch_id,device_id,value,created_at) VALUES($batch,$device,$value,$date)
        ON CONFLICT(batch_id,device_id) DO UPDATE SET value=excluded.value
        """, ("$batch", batchId), ("$device", result.DeviceId), ("$value", Serialize(result)),
        ("$date", DateTimeOffset.UtcNow.ToString("O")));

    public IReadOnlyList<OperationResult> LoadRecentResults() =>
        Query<OperationResult>("SELECT value FROM operations ORDER BY created_at DESC LIMIT 500");

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private T? Read<T>(string category, string id) where T : class
    {
        var value = Scalar("SELECT value FROM store WHERE category=$category AND id=$id",
            ("$category", category), ("$id", id)) as string;
        return value is null ? null : JsonSerializer.Deserialize<T>(value, JsonOptions);
    }

    private IReadOnlyList<T> List<T>(string category) where T : class =>
        Query<T>("SELECT value FROM store WHERE category=$category ORDER BY rowid", ("$category", category));

    private void Save<T>(string category, string id, T item) => Execute("""
        INSERT INTO store(category,id,value) VALUES($category,$id,$value)
        ON CONFLICT(category,id) DO UPDATE SET value=excluded.value
        """, ("$category", category), ("$id", id), ("$value", Serialize(item)));

    private void Delete(string category, string id) =>
        Execute("DELETE FROM store WHERE category=$category AND id=$id", ("$category", category), ("$id", id));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private IReadOnlyList<T> Query<T>(string query, params (string Name, object Value)[] parameters) where T : class
    {
        using var connection = Open();
        using var command = Prepare(connection, query, parameters);
        using var reader = command.ExecuteReader();
        var values = new List<T>();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize<T>(reader.GetString(0), JsonOptions) is { } value)
                values.Add(value);
        }
        return values;
    }

    private object? Scalar(string query, params (string Name, object Value)[] parameters)
    {
        using var connection = Open();
        using var command = Prepare(connection, query, parameters);
        return command.ExecuteScalar();
    }

    private int Execute(string query, params (string Name, object Value)[] parameters)
    {
        using var connection = Open();
        using var command = Prepare(connection, query, parameters);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Prepare(SqliteConnection connection, string query,
        (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = query;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
