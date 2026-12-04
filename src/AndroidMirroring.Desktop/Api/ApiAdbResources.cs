using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AndroidMirroring.Desktop;

internal sealed record ApiAdbFile(string FileId, string FileName, string ContentType, long SizeBytes,
    string Sha256, string? DeviceId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

internal sealed record ApiAdbResourceResult(string Status, int? ExitCode = null, string? Output = null,
    bool OutputTruncated = false, string? ErrorCode = null);

internal sealed partial class ApiAdbResources
{
    internal const string DirectoryName = "api-adb-files";
    internal const long MaxUploadBytes = 16L * 1024 * 1024;
    private const long MaxRawReportBytes = 64L * 1024 * 1024;
    private const long MaxTotalBytes = 512L * 1024 * 1024;
    private const long MaxOwnerBytes = 128L * 1024 * 1024;
    private const string TransferInput = "transfer-input";
    private const string TransferOutput = "transfer-output";
    private const string Diagnostic = "diagnostic";
    private const string JsonContentType = "application/json";
    private const string DeviceWorkRoot = "/storage/emulated/0/Download/AndroidMirroring";
    private const string BugreportDirectory = "/data/user_de/0/com.android.shell/files/bugreports";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly LocalDatabase _database;
    private readonly AdbClient _adb;
    private readonly ApiStore _store;
    private readonly string _directory;
    private readonly SemaphoreSlim _diagnostics = new(2, 2);
    private long _lastSweep;

    internal ApiAdbResources(LocalDatabase database, AdbClient adb, ApiStore store)
    {
        _database = database;
        _adb = adb;
        _store = store;
        _directory = Path.Combine(database.DataDirectory, DirectoryName);
        using var connection = database.Open();
        using var command = Prepare(connection, null, """
            CREATE TABLE IF NOT EXISTS api_adb_files(
                id TEXT PRIMARY KEY, owner_id TEXT NOT NULL, kind TEXT NOT NULL,
                file_name TEXT NOT NULL, content_type TEXT NOT NULL, size_bytes INTEGER NOT NULL,
                sha256 TEXT NOT NULL, device_id TEXT, created_at TEXT NOT NULL, expires_at TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS api_adb_files_expiration ON api_adb_files(expires_at);
            CREATE INDEX IF NOT EXISTS api_adb_files_owner ON api_adb_files(owner_id);
            """);
        command.ExecuteNonQuery();
    }

    internal static bool ValidateArgs(string[] args) => args switch
    {
        ["push", var fileId] => IsFileId(fileId),
        ["pull", var fileName] => IsSafeFileName(fileName),
        ["logcat"] or ["bugreport"] => true,
        ["logcat", var count] => int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int lines) &&
            lines is >= 1 and <= 200,
        _ => false
    };

    internal async Task<ApiAdbFile> UploadAsync(ApiKeyInfo caller, Stream input, string fileName,
        CancellationToken cancellationToken)
    {
        RequireKey(caller.Id, ApiPermission.UploadTransferFile, caller.ActivationVersion);
        if (!IsSafeFileName(fileName))
            throw new ApiRequestException(400, "invalid_transfer_filename", "文件名须为不带路径的 .txt、.csv 或 .json。");

        string? temporary = null;
        try
        {
            temporary = TemporaryPath();
            await using (var output = NewOutput(temporary))
                await CopyAsync(input, output, MaxUploadBytes, cancellationToken).ConfigureAwait(false);
            await ValidateTextAsync(temporary, fileName, cancellationToken).ConfigureAwait(false);
            return await PublishAsync(caller, temporary, fileName, ContentType(fileName), TransferInput, null,
                ApiPermission.UploadTransferFile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    internal Stream OpenDownload(ApiKeyInfo caller, string fileId, out ApiAdbFile file)
    {
        var current = RequireKey(caller.Id, ApiPermission.DownloadAdbFile, caller.ActivationVersion);
        var row = ReadFile(current.Id, fileId);
        if (row.File.DeviceId is { } deviceId)
            RequireDevice(current, deviceId);
        if (row.Kind == Diagnostic)
            RequireKey(caller.Id, ApiPermission.CollectAdbDiagnostics, caller.ActivationVersion);

        file = row.File;
        var stream = OpenVerifiedFile(file);
        try
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), file.Sha256, StringComparison.Ordinal))
                throw FileMissing();
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal async Task<ApiAdbResourceResult> ExecuteAsync(string ownerId, string deviceId, DeviceLink link,
        string[] args, CancellationToken cancellationToken, Action? beginMutation = null)
    {
        if (!ValidateArgs(args))
            throw new ApiRequestException(400, "invalid_adb_args", "文件或诊断命令参数不符合要求。");

        bool diagnostics = args[0] is "logcat" or "bugreport";
        var key = RequireKey(ownerId, diagnostics ? ApiPermission.CollectAdbDiagnostics : ApiPermission.None);
        RequireDevice(key, deviceId);
        if (!diagnostics)
        {
            return args[0] == "push"
                ? await PushAsync(key, deviceId, link, args[1], cancellationToken, beginMutation).ConfigureAwait(false)
                : await PullAsync(key, deviceId, link, args[1], cancellationToken).ConfigureAwait(false);
        }

        if (!await _diagnostics.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return Failed("ADB_DIAGNOSTIC_LIMIT");
        try
        {
            return args[0] == "logcat"
                ? await LogcatAsync(key, deviceId, link, args.Length == 2 ? args[1] : "100", cancellationToken).ConfigureAwait(false)
                : await BugreportAsync(key, deviceId, link, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _diagnostics.Release();
        }
    }

    private async Task<ApiAdbResourceResult> PushAsync(ApiKeyInfo key, string deviceId, DeviceLink link, string fileId,
        CancellationToken cancellationToken, Action? beginMutation)
    {
        var row = ReadFile(key.Id, fileId);
        if (row.Kind != TransferInput || !IsSafeFileName(row.File.FileName))
            throw FileMissing();
        await using var source = OpenVerifiedFile(row.File);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
        if (digest != row.File.Sha256)
            throw FileMissing();

        string root = DeviceDirectory(key.Id);
        string pending = root + "/temp-" + Guid.NewGuid().ToString("N") + ".part";
        string destination = root + "/" + row.File.FileName;
        beginMutation?.Invoke();
        var mkdir = await _adb.RunForDeviceAsync(link, ["shell", "mkdir", "-p", root], cancellationToken).ConfigureAwait(false);
        if (mkdir.ExitCode != 0 || !await IsCanonicalDevicePathAsync(link, root, cancellationToken).ConfigureAwait(false))
            return Failed("ADB_WORK_DIRECTORY_UNAVAILABLE", mkdir.ExitCode);

        bool moved = false;
        try
        {
            var pushed = await _adb.RunForDeviceAsync(link, ["push", LocalPath(fileId), pending], cancellationToken).ConfigureAwait(false);
            if (pushed.ExitCode != 0)
                return Failed("ADB_PUSH_FAILED", pushed.ExitCode);

            var remoteDigest = await _adb.RunForDeviceAsync(link, ["shell", "sha256sum", pending], cancellationToken).ConfigureAwait(false);
            if (remoteDigest.ExitCode != 0 || remoteDigest.Output.Length < 65 ||
                !char.IsWhiteSpace(remoteDigest.Output[64]) ||
                !string.Equals(remoteDigest.Output[..64], digest, StringComparison.OrdinalIgnoreCase))
                return Failed("ADB_PUSH_INTEGRITY_FAILED", remoteDigest.ExitCode);

            var latest = RequireKey(key.Id, ApiPermission.None, key.ActivationVersion);
            RequireDevice(latest, deviceId);
            ApiAdbTaskService.RequireCommand(latest, _store.LoadSettings(), "push", instant: false);
            var rename = await _adb.RunForDeviceAsync(link, ["shell", "mv", "-fT", pending, destination], cancellationToken).ConfigureAwait(false);
            moved = rename.ExitCode == 0;
            if (moved)
                return Success(new { fileId, row.File.FileName, row.File.SizeBytes, row.File.Sha256, devicePath = destination });
            return AdbClient.IsUncertainDeviceResult(rename)
                ? new("unknown", rename.ExitCode, ErrorCode: "ADB_PUSH_OUTCOME_UNKNOWN")
                : Failed("ADB_PUSH_PUBLISH_FAILED", rename.ExitCode);
        }
        finally
        {
            if (!moved)
                await RemoveRemoteTemporaryAsync(link, pending).ConfigureAwait(false);
        }
    }

    private async Task<ApiAdbResourceResult> PullAsync(ApiKeyInfo key, string deviceId, DeviceLink link, string fileName,
        CancellationToken cancellationToken)
    {
        string remote = DeviceDirectory(key.Id) + "/" + fileName;
        if (!await IsCanonicalDevicePathAsync(link, remote, cancellationToken).ConfigureAwait(false))
            return Failed("ADB_WORK_FILE_UNAVAILABLE");
        var regular = await _adb.RunForDeviceAsync(link, ["shell", "test", "-f", remote], cancellationToken).ConfigureAwait(false);
        if (regular.ExitCode != 0)
            return Failed("ADB_WORK_FILE_UNAVAILABLE", regular.ExitCode);

        string temporary = TemporaryPath();
        try
        {
            int exitCode;
            await using (var output = NewOutput(temporary))
                exitCode = await ReadDeviceFileAsync(link, remote, output, MaxUploadBytes, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
                return Failed("ADB_PULL_FAILED", exitCode);
            await ValidateTextAsync(temporary, fileName, cancellationToken).ConfigureAwait(false);
            var file = await PublishAsync(key, temporary, fileName, ContentType(fileName), TransferOutput, deviceId,
                ApiPermission.None, cancellationToken).ConfigureAwait(false);
            return Success(file);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private async Task<ApiAdbResourceResult> LogcatAsync(ApiKeyInfo key, string deviceId, DeviceLink link, string lines,
        CancellationToken cancellationToken)
    {
        var result = await _adb.RunForDeviceAsync(link,
            ["logcat", "-d", "-t", lines, "-b", "main", "-v", "brief",
                "ElementService:W", "ElementSocketServer:W", "scrcpy:W", "*:S"], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return Failed("ADB_LOGCAT_FAILED", result.ExitCode);
        var entries = new List<object>();
        using var input = new StringReader(result.Output);
        int limit = int.Parse(lines, CultureInfo.InvariantCulture);
        while (entries.Count < limit && input.ReadLine() is { } line)
        {
            if (LogEntryPattern().Match(line) is { Success: true } match)
                // 只保留固定标签和级别，日志正文和异常详情可能含业务或个人数据。
                entries.Add(new { severity = match.Groups[1].Value, tag = match.Groups[2].Value });
        }

        return await SaveDiagnosticAsync(key, deviceId, "logcat.json",
            new { command = "logcat", entries, redacted = true }, entries.Count,
            result.Output.EndsWith("[输出已截断]", StringComparison.Ordinal), cancellationToken).ConfigureAwait(false);
    }

    private async Task<ApiAdbResourceResult> BugreportAsync(ApiKeyInfo key, string deviceId, DeviceLink link,
        CancellationToken cancellationToken)
    {
        var result = await _adb.RunAsync(["-s", link.AdbSerial, "shell", "bugreportz", "-p"],
            cancellationToken, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return Failed("ADB_BUGREPORT_GENERATION_FAILED", result.ExitCode);

        var reported = BugreportPathPattern().Matches(result.Output);
        if (reported.Count != 1)
            return Failed("ADB_BUGREPORT_UNAVAILABLE");

        string remote = BugreportDirectory + "/" + reported[0].Groups[1].Value;
        if (!await IsCanonicalDevicePathAsync(link, remote, cancellationToken).ConfigureAwait(false))
            return Failed("ADB_BUGREPORT_UNAVAILABLE");
        var regular = await _adb.RunForDeviceAsync(link, ["shell", "test", "-f", remote], cancellationToken).ConfigureAwait(false);
        if (regular.ExitCode != 0)
            return Failed("ADB_BUGREPORT_UNAVAILABLE", regular.ExitCode);

        string temporary = TemporaryPath();
        try
        {
            long reportSize;
            bool hasSystemReport;
            // 系统包可能含业务数据，临时文件随句柄关闭清理，只发布诊断摘要。
            await using (var archiveFile = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 65_536, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
            {
                int exitCode = await ReadDeviceFileAsync(link, remote, archiveFile, MaxRawReportBytes, cancellationToken).ConfigureAwait(false);
                if (exitCode != 0)
                    return Failed("ADB_BUGREPORT_READ_FAILED", exitCode);

                await archiveFile.FlushAsync(cancellationToken).ConfigureAwait(false);
                reportSize = archiveFile.Length;
                archiveFile.Position = 0;
                using var archive = new ZipArchive(archiveFile, ZipArchiveMode.Read, leaveOpen: true);
                hasSystemReport = archive.Entries.Any(entry =>
                    entry.FullName.StartsWith("bugreport-", StringComparison.Ordinal) &&
                    entry.FullName.EndsWith(".txt", StringComparison.Ordinal) && !entry.FullName.Contains('/'));
            }
            if (!hasSystemReport)
                return Failed("ADB_BUGREPORT_UNAVAILABLE");

            var battery = await _adb.RunForDeviceAsync(link, ["shell", "dumpsys", "battery"], cancellationToken).ConfigureAwait(false);
            var measures = new Dictionary<string, int>(StringComparer.Ordinal);
            if (battery.ExitCode == 0)
                foreach (Match match in BatteryPattern().Matches(battery.Output))
                    if (int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
                        measures[match.Groups[1].Value] = number;

            return await SaveDiagnosticAsync(key, deviceId, "bugreport-summary.json",
                new { command = "bugreport", archiveBytes = reportSize, hasSystemReport, battery = measures, redacted = true },
                null, false, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return Failed("ADB_BUGREPORT_INVALID");
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private async Task<ApiAdbResourceResult> SaveDiagnosticAsync(ApiKeyInfo key, string deviceId, string fileName,
        object summary, int? entryCount, bool truncated, CancellationToken cancellationToken)
    {
        string temporary = TemporaryPath();
        try
        {
            await using (var output = NewOutput(temporary))
                await JsonSerializer.SerializeAsync(output, summary, JsonOptions, cancellationToken).ConfigureAwait(false);
            var file = await PublishAsync(key, temporary, fileName, JsonContentType, Diagnostic, deviceId,
                ApiPermission.CollectAdbDiagnostics, cancellationToken).ConfigureAwait(false);
            return Success(new { file.FileId, file.FileName, file.SizeBytes, file.Sha256, file.ExpiresAt,
                redacted = true, entryCount }, truncated);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private async Task<int> ReadDeviceFileAsync(DeviceLink link, string remote, Stream output, long maxBytes,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var process = _adb.StartDeviceProcess(link, ["exec-out", "cat", remote]);
        var errorDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        try
        {
            await CopyAsync(process.StandardOutput.BaseStream, output, maxBytes, deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        finally
        {
            AdbClient.StopProcess(process);
            await deadline.CancelAsync().ConfigureAwait(false);
            try { await errorDrain.ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or IOException) { }
        }
    }

    private async Task<bool> IsCanonicalDevicePathAsync(DeviceLink link, string path, CancellationToken cancellationToken)
    {
        var result = await _adb.RunForDeviceAsync(link, ["shell", "realpath", path], cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && string.Equals(result.Output.Trim(), path, StringComparison.Ordinal);
    }

    private async Task RemoveRemoteTemporaryAsync(DeviceLink link, string path)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (await IsCanonicalDevicePathAsync(link, path, timeout.Token).ConfigureAwait(false))
                await _adb.RunForDeviceAsync(link, ["shell", "rm", "-f", path], timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or DeviceCommandInterruptedException or
            IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 设备已经断开时，仍清理本机制品临时文件。
        }
    }

    private ApiKeyInfo RequireKey(string ownerId, ApiPermission permission, long? activationVersion = null)
    {
        var key = _store.FindKey(ownerId);
        if (key?.IsActive != true || (activationVersion.HasValue && key.ActivationVersion != activationVersion) ||
            !key.HasPermission(permission))
            throw new ApiRequestException(403, "permission_denied", "文件或诊断授权不可用。");
        return key;
    }

    private void RequireDevice(ApiKeyInfo key, string deviceId)
    {
        using var connection = _database.Open();
        using var command = Prepare(connection, null,
            "SELECT value FROM devices WHERE id=$id AND fingerprint IS NOT NULL", ("$id", deviceId));
        if (command.ExecuteScalar() is not string json ||
            JsonSerializer.Deserialize<DeviceEntry>(json, JsonOptions) is not { IsEnabled: true } device ||
            !key.AllowsDevice(device))
            throw new ApiRequestException(403, "device_not_allowed", "设备不在当前文件或诊断授权范围。");
    }

    private async Task<ApiAdbFile> PublishAsync(ApiKeyInfo owner, string temporary, string fileName, string contentType,
        string kind, string? deviceId, ApiPermission permission, CancellationToken cancellationToken)
    {
        long length;
        string digest;
        await using (var source = File.OpenRead(temporary))
        {
            length = source.Length;
            if (length is <= 0 or > MaxUploadBytes)
                throw new ApiRequestException(400, "invalid_adb_file", "文件为空或超出制品大小限制。");
            digest = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
        }

        var key = RequireKey(owner.Id, permission, owner.ActivationVersion);
        if (deviceId is not null)
            RequireDevice(key, deviceId);
        cancellationToken.ThrowIfCancellationRequested();

        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _lastSweep);
        if ((previous == 0 || now - previous > 300_000) && Interlocked.CompareExchange(ref _lastSweep, now, previous) == previous)
            ClearExpired();

        var created = DateTimeOffset.UtcNow;
        var file = new ApiAdbFile(Guid.NewGuid().ToString("N"), fileName, contentType, length, digest, deviceId,
            created, created.AddDays(1));
        string target = LocalPath(file.FileId);
        bool moved = false;
        try
        {
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var totals = Prepare(connection, transaction, """
                SELECT count(*), coalesce(sum(size_bytes),0),
                    count(CASE WHEN owner_id=$owner THEN 1 END),
                    coalesce(sum(CASE WHEN owner_id=$owner THEN size_bytes ELSE 0 END),0)
                FROM api_adb_files
                """, ("$owner", owner.Id)))
            using (var reader = totals.ExecuteReader())
            {
                reader.Read();
                if (reader.GetInt64(0) >= 1024 || reader.GetInt64(1) + length > MaxTotalBytes ||
                    reader.GetInt64(2) >= 128 || reader.GetInt64(3) + length > MaxOwnerBytes)
                    throw new ApiRequestException(429, "adb_file_limit", "已达到传输制品数量或容量限制。");
            }

            using var insert = Prepare(connection, transaction, """
                INSERT INTO api_adb_files(id,owner_id,kind,file_name,content_type,size_bytes,sha256,
                    device_id,created_at,expires_at)
                VALUES($id,$owner,$kind,$name,$contentType,$length,$sha,$device,$created,$expires)
                """, ("$id", file.FileId), ("$owner", owner.Id), ("$kind", kind), ("$name", fileName),
                ("$contentType", contentType), ("$length", length), ("$sha", digest), ("$device", deviceId),
                ("$created", TimeText(file.CreatedAt)), ("$expires", TimeText(file.ExpiresAt)));
            insert.ExecuteNonQuery();
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            moved = true;
            transaction.Commit();
            return file;
        }
        catch
        {
            if (moved)
                TryDelete(target);
            throw;
        }
    }

    private (ApiAdbFile File, string Kind) ReadFile(string ownerId, string fileId)
    {
        if (!IsFileId(fileId))
            throw FileMissing();
        using var connection = _database.Open();
        using var command = Prepare(connection, null, """
            SELECT file_name,content_type,size_bytes,sha256,device_id,created_at,expires_at,kind
            FROM api_adb_files WHERE id=$id AND owner_id=$owner AND expires_at>$now
            """, ("$id", fileId), ("$owner", ownerId), ("$now", TimeText(DateTimeOffset.UtcNow)));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw FileMissing();
        return (new(fileId, reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), ParseTime(reader.GetString(5)), ParseTime(reader.GetString(6))),
            reader.GetString(7));
    }

    private FileStream OpenVerifiedFile(ApiAdbFile file)
    {
        RequireDirectory();
        string path = LocalPath(file.FileId);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw FileMissing();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.Asynchronous);
        if (stream.Length == file.SizeBytes)
            return stream;
        stream.Dispose();
        throw FileMissing();
    }

    internal (int Removed, int Skipped) ClearExpired()
    {
        if (!Directory.Exists(_directory))
            return (0, 0);
        RequireDirectory();
        var removed = 0;
        var skipped = 0;
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var read = Prepare(connection, transaction, "SELECT id FROM api_adb_files WHERE expires_at<=$now",
            ("$now", TimeText(DateTimeOffset.UtcNow)));
        var expired = new List<string>();
        using (var reader = read.ExecuteReader())
            while (reader.Read())
                expired.Add(reader.GetString(0));
        foreach (string id in expired)
        {
            if (!IsFileId(id) || !TryDelete(LocalPath(id)))
            {
                skipped++;
                continue;
            }
            using var delete = Prepare(connection, transaction, "DELETE FROM api_adb_files WHERE id=$id", ("$id", id));
            removed += delete.ExecuteNonQuery();
        }

        // 写事务保护已移动但尚未提交索引的制品。只清理过期残留。
        DateTime old = DateTime.UtcNow.AddDays(-1);
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("temp-*.part"))
        {
            if (file.Name.Length == 42 && IsFileId(file.Name[5..37]) && file.LastWriteTimeUtc <= old)
            {
                if (TryDelete(file.FullName)) removed++;
                else skipped++;
            }
        }
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.blob"))
        {
            string id = Path.GetFileNameWithoutExtension(file.Name);
            if (!IsFileId(id) || file.LastWriteTimeUtc > old)
                continue;
            using var exists = Prepare(connection, transaction, "SELECT 1 FROM api_adb_files WHERE id=$id", ("$id", id));
            if (exists.ExecuteScalar() is not null)
                continue;
            if (TryDelete(file.FullName)) removed++;
            else skipped++;
        }
        transaction.Commit();
        return (removed, skipped);
    }

    private void RequireDirectory()
    {
        Directory.CreateDirectory(_directory);
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
            throw new ApiRequestException(503, "adb_file_storage_unavailable", "传输制品目录不可用。");
    }

    private string TemporaryPath()
    {
        RequireDirectory();
        return Path.Combine(_directory, "temp-" + Guid.NewGuid().ToString("N") + ".part");
    }

    private string LocalPath(string fileId) => Path.Combine(_directory, fileId + ".blob");

    private static FileStream NewOutput(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, FileOptions.Asynchronous);

    private static async Task CopyAsync(Stream input, Stream output, long maxBytes, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65_536);
        long total = 0;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(0, 65_536), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += count;
                if (total > maxBytes)
                    throw new ApiRequestException(413, "adb_file_too_large", "文件超出传输大小限制。");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task ValidateTextAsync(string path, string fileName, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length <= 0)
            throw new ApiRequestException(400, "invalid_adb_file", "文件内容为空。");
        try
        {
            using (var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
            {
                var buffer = new char[4096];
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                    for (int i = 0; i < count; i++)
                        if (char.IsControl(buffer[i]) && buffer[i] is not ('\r' or '\n' or '\t'))
                            throw new ApiRequestException(400, "invalid_adb_file", "只接受 UTF-8 文本文件。");
            }

            if (string.Equals(Path.GetExtension(fileName), ".json", StringComparison.OrdinalIgnoreCase))
            {
                stream.Position = 0;
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is DecoderFallbackException or JsonException)
        {
            throw new ApiRequestException(400, "invalid_adb_file", "文件内容与声明的 UTF-8 文本格式不符。");
        }
    }

    private static bool TryDelete(string? path)
    {
        if (path is null || !File.Exists(path))
            return true;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string DeviceDirectory(string ownerId) => IsFileId(ownerId)
        ? DeviceWorkRoot + "/" + ownerId
        : throw new ApiRequestException(403, "permission_denied", "无法确定设备文件工作区。");

    private static bool IsFileId(string? value) =>
        value is { Length: 32 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsSafeFileName(string? value) =>
        value is { Length: > 0 and <= 81 } && value.All(char.IsAscii) && TransferFilePattern().IsMatch(value);

    private static string ContentType(string fileName) =>
        string.Equals(Path.GetExtension(fileName), ".json", StringComparison.OrdinalIgnoreCase)
            ? JsonContentType : "text/plain; charset=utf-8";

    private static string TimeText(DateTimeOffset time) =>
        time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string time) =>
        DateTimeOffset.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static ApiRequestException FileMissing() =>
        new(404, "adb_file_not_found", "制品不存在、已过期或已不可用。");

    private static ApiAdbResourceResult Success(object result, bool truncated = false) =>
        new("succeeded", 0, JsonSerializer.Serialize(result, JsonOptions), truncated);

    private static ApiAdbResourceResult Failed(string errorCode, int? exitCode = null) =>
        new("failed", exitCode, ErrorCode: errorCode);

    private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    [GeneratedRegex(@"\A[A-Z0-9][A-Z0-9_.-]{0,75}\.(?:txt|csv|json)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransferFilePattern();

    [GeneratedRegex(@"^([VDIWEFA])/(ElementService|ElementSocketServer|scrcpy) *(?:\(|:)", RegexOptions.CultureInvariant)]
    private static partial Regex LogEntryPattern();

    [GeneratedRegex(@"^OK:(?:/data/user_de/0/com\.android\.shell/files/bugreports|/data/bugreports|/bugreports)/(bugreport-[A-Za-z0-9_.-]{1,125}\.zip)\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BugreportPathPattern();

    [GeneratedRegex(@"^\s*(level|scale|status|temperature|health):\s*(-?[0-9]{1,8})\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex BatteryPattern();
}
