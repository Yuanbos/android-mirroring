using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AndroidMirroring.Desktop;

public sealed record ApiApkSummary(string ApkId, string FileName, string PackageName, long VersionCode, string VersionName,
    string Sha256, IReadOnlyList<string> SignerSha256Digests, long SizeBytes, DateTimeOffset CreatedAt, string? UploadedBy = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SplitName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresSplits { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AlreadyUploaded { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}

internal sealed partial class ApkArtifactService
{
    private const int ToolOutputLimit = 256 * 1024;
    private const string TemporaryPrefix = "temp-";
    private static readonly ConcurrentDictionary<string, byte> ActiveTemporaryPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _directory;
    private readonly Func<ApiServerSettings> _settings;
    private readonly ApkToolchain _toolchain;
    private readonly bool _detectToolsOnDemand;

    internal ApkArtifactService(LocalDatabase database, Func<ApiServerSettings> settings, ApkToolchain? toolchain = null)
    {
        _directory = Path.Combine(database.DataDirectory, "api-apks");
        _settings = settings;
        _toolchain = toolchain ?? new ApkToolchain(database);
        _detectToolsOnDemand = toolchain == null;
    }

    internal async Task<StagedApk> StageAsync(Stream input, string fileName, int maxApkSizeMiB,
        CancellationToken cancellationToken, ApkTools? verifiedTools = null, bool allowComponent = false)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 || fileName.Any(char.IsControl) ||
            fileName.Contains('/') || fileName.Contains('\\') || !fileName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            throw new ApiRequestException(400, "invalid_apk_name", "请上传单个 .apk 文件。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var tempPath = CreateTemporaryPath();
        try
        {
            string sha256;
            long length;
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                (sha256, length) = await CopyAndHashAsync(input, output, maxApkSizeMiB, deadline.Token).ConfigureAwait(false);
                if (length == 0)
                    throw new ApiRequestException(400, "empty_apk", "APK 内容为空。");
                await output.FlushAsync(deadline.Token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            using var reviewGuard = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var metadata = await InspectAsync(tempPath, deadline.Token, requireStandalone: !allowComponent,
                verifiedTools: verifiedTools).ConfigureAwait(false);
            RequireAllowedPackage(metadata.PackageName);
            return new StagedApk(tempPath, new ApiApkSummary(Guid.NewGuid().ToString("N"), fileName, metadata.PackageName,
                metadata.VersionCode, metadata.VersionName, sha256, metadata.Signers, length, DateTimeOffset.UtcNow)
                { SplitName = metadata.SplitName, RequiresSplits = metadata.RequiresSplits });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ReleaseTemporaryPath(tempPath);
            throw new ApiRequestException(408, "apk_upload_timeout", "APK 上传或审核超时。");
        }
        catch
        {
            ReleaseTemporaryPath(tempPath);
            throw;
        }
    }

    internal async Task StoreAsync(StagedApk apk, CancellationToken cancellationToken)
    {
        var finalPath = ArtifactPath(apk.Summary.Sha256);
        try
        {
            File.Move(apk.Path, finalPath, overwrite: false);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            // 内容路径已存在时核对磁盘内容，避免复用已改变的历史文件。
            using var existing = await OpenVerifiedAsync(apk.Summary, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<FileStream> OpenVerifiedAsync(ApiApkSummary apk, CancellationToken cancellationToken)
    {
        var path = ArtifactPath(apk.Sha256);
        // 上传限额只约束新上传，已审核的文件继续按记录中的大小和哈希核对。
        if (apk.SizeBytes <= 0 || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new ApiRequestException(409, "apk_artifact_unavailable", "已审核 APK 文件不可用。");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (file.Length != apk.SizeBytes ||
                !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false)),
                    apk.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ApiRequestException(409, "apk_integrity_mismatch", "已审核 APK 文件的大小或哈希发生变化。");
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<ApkMetadata> InspectAsync(string path, CancellationToken cancellationToken, bool requireStandalone = true,
        ApkTools? verifiedTools = null)
    {
        if (verifiedTools == null)
        {
            var settings = _settings();
            if (_detectToolsOnDemand && !_toolchain.GetStatus(settings).IsReady)
                await _toolchain.CheckAsync(settings, installMissing: false, sdkLicenseAccepted: false, cancellationToken)
                    .ConfigureAwait(false);
            verifiedTools = _toolchain.RequireReady(settings);
        }
        return await InspectWithToolsAsync(path, verifiedTools, cancellationToken, requireStandalone).ConfigureAwait(false);
    }

    internal static async Task<ApkMetadata> InspectWithToolsAsync(string path, ApkTools tools, CancellationToken cancellationToken,
        bool requireStandalone = true)
    {
        try
        {
            var checkedSignature = await RunToolAsync(tools.Java,
                ["-Xmx512m", "-jar", tools.Signer, "verify", "--verbose", "--print-certs", path], cancellationToken).ConfigureAwait(false);
            if (checkedSignature.ExitCode != 0)
                throw InvalidApk("APK 签名验签失败。");
            var signerRows = SignerPattern().Matches(checkedSignature.Output);
            var count = SignerCountPattern().Match(checkedSignature.Output);
            if (!count.Success || !int.TryParse(count.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var signerCount) ||
                signerCount is < 1 or > 32 || signerRows.Count != signerCount ||
                signerRows.Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Count() != signerCount)
                throw InvalidApk("无法确定 APK 的完整签名证书集合。");
            var signers = signerRows.Select(match => match.Groups[2].Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            if (signers.Length != signerCount)
                throw InvalidApk("APK 签名证书集合无法核对。");

            var badging = await RunToolAsync(tools.Aapt, ["dump", "badging", path], cancellationToken).ConfigureAwait(false);
            var package = PackagePattern().Match(badging.Output);
            // 大型清单可以包含数千个组件，只保留用于判断拆分包和长版本号的行。
            var manifest = await RunToolAsync(tools.Aapt, ["dump", "xmltree", path, "AndroidManifest.xml"], cancellationToken,
                line => SplitPattern().IsMatch(line) || SplitAttributePattern().IsMatch(line) ||
                    MajorVersionPattern().IsMatch(line)).ConfigureAwait(false);
            if (badging.ExitCode != 0 || manifest.ExitCode != 0 || !package.Success ||
                !uint.TryParse(package.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint version) || version == 0)
                throw InvalidApk("无法读取 APK 的包名和版本。");
            string? splitName = ReadSplitName(badging.Output.AsSpan(package.Index), manifest.Output);
            bool requiresSplits = splitName != null || SplitPattern().IsMatch(manifest.Output);
            if (requireStandalone && requiresSplits)
                throw InvalidApk("仅支持可单独安装的 APK，无法处理拆分 APK。");
            var majorMatch = MajorVersionPattern().Match(manifest.Output);
            uint major = 0;
            if (majorMatch.Success && (!uint.TryParse(majorMatch.Groups[1].Value, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out major) || major > int.MaxValue))
                throw InvalidApk("APK 的主版本号无效。");
            return new ApkMetadata(package.Groups[1].Value, ((long)major << 32) | version,
                package.Groups[3].Value, signers, splitName, requiresSplits);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw MissingTools();
        }
    }

    private static string? ReadSplitName(ReadOnlySpan<char> packageLine, string manifest)
    {
        int firstLineEnd = packageLine.IndexOf('\n');
        if (firstLineEnd >= 0)
            packageLine = packageLine[..firstLineEnd];
        var badgingName = SplitBadgingPattern().Match(packageLine.ToString());
        var manifestName = SplitNamePattern().Match(manifest);
        if (manifestName.Success && badgingName.Success &&
            !string.Equals(manifestName.Groups[1].Value, badgingName.Groups[1].Value, StringComparison.Ordinal))
            throw InvalidApk("APK 拆分名称不一致。");
        var name = manifestName.Success ? manifestName : badgingName;
        if (!name.Success && (SplitAttributePattern().IsMatch(manifest) || packageLine.Contains(" split='", StringComparison.Ordinal)))
            throw InvalidApk("APK 拆分名称无效。");
        return name.Success ? name.Groups[1].Value : null;
    }

    internal string CreateTemporaryPath()
    {
        ValidateDirectory();
        var path = Path.Combine(_directory, $"{TemporaryPrefix}{Guid.NewGuid():N}.apk");
        ActiveTemporaryPaths.TryAdd(path, 0);
        return path;
    }

    internal (int Removed, int Skipped) ClearTemporaryApks()
    {
        var directory = new DirectoryInfo(_directory);
        if ((directory.Parent!.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("本地数据目录是链接，无法清理 APK 缓存。");
        if (!directory.Exists)
            return (0, 0);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("APK 缓存目录是链接，无法清理。");

        // 给其他进程及旧版本生成的中转文件留出充足的任务完成时间。
        var cutoff = DateTime.UtcNow.AddHours(-1);
        int removed = 0;
        int skipped = 0;
        foreach (var file in directory.EnumerateFiles(TemporaryPrefix + "*.apk", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(file.Name);
            if (name.Length != TemporaryPrefix.Length + 32 ||
                !name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(name.AsSpan(TemporaryPrefix.Length), "N", out _))
                continue;

            try
            {
                if (ActiveTemporaryPaths.ContainsKey(file.FullName) ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc > cutoff)
                {
                    skipped++;
                    continue;
                }

                // 删除前确认没有其他读取或写入，并阻止新读取或写入。
                using var guard = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete);
                File.Delete(file.FullName);
                removed++;
            }
            catch (FileNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return (removed, skipped);
    }

    private string ArtifactPath(string sha256)
    {
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("APK 记录的 SHA-256 无效。");
        ValidateDirectory();
        return Path.Combine(_directory, sha256.ToLowerInvariant() + ".apk");
    }

    private void ValidateDirectory()
    {
        Directory.CreateDirectory(_directory);
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
            throw new ApiRequestException(503, "apk_storage_unavailable", "APK 私有目录不可用。");
    }

    internal static void RequireAllowedPackage(string packageName)
    {
        if (string.Equals(packageName, "org.example.androidmirroring.agent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(packageName, "com.blockchain.mobile", StringComparison.OrdinalIgnoreCase))
            throw new ApiRequestException(403, "protected_package", "此 API 禁止安装或覆盖同屏元素服务和手机执行器。");
    }

    internal static async Task<(string Sha256, long Length)> CopyAndHashAsync(Stream input, Stream output,
        int maxApkSizeMiB, CancellationToken cancellationToken)
    {
        long maximumBytes = maxApkSizeMiB * ApiServerSettings.BytesPerMiB;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65_536);
        long length = 0;
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length > maximumBytes)
                    throw ApkTooLarge(maxApkSizeMiB);
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return (Convert.ToHexString(hash.GetHashAndReset()), length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static ApiRequestException ApkTooLarge(int maxApkSizeMiB) =>
        new(413, "apk_too_large", $"APK 不得超过 {maxApkSizeMiB} MiB。");

    internal static async Task<(int ExitCode, string Output)> RunToolAsync(string executable, string[] arguments,
        CancellationToken cancellationToken, Func<string, bool>? includeOutputLine = null, bool includeError = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        deadline.Token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw MissingTools();
        var output = ReadToolOutputAsync(process.StandardOutput, deadline.Token, includeOutputLine);
        var error = ReadToolOutputAsync(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            if (output.Result is null || error.Result is null)
                throw InvalidApk("APK 审核工具输出超过限制。");
            return (process.ExitCode, includeError ? output.Result + "\n" + error.Result : output.Result);
        }
        catch (OperationCanceledException)
        {
            AdbClient.StopProcess(process);
            cancellationToken.ThrowIfCancellationRequested();
            throw InvalidApk("APK 验签或清单读取超时。");
        }
    }

    private static async Task<string?> ReadToolOutputAsync(StreamReader reader, CancellationToken cancellationToken,
        Func<string, bool>? includeLine = null)
    {
        var text = new StringBuilder();
        var line = includeLine == null ? null : new StringBuilder();
        var buffer = new char[4096];
        int read;
        bool overflow = false;
        while ((read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (overflow)
                continue;
            if (line == null)
            {
                overflow = text.Length + read > ToolOutputLimit;
                if (!overflow)
                    text.Append(buffer, 0, read);
                continue;
            }

            int start = 0;
            while (start < read && !overflow)
            {
                int end = Array.IndexOf(buffer, '\n', start, read - start);
                int length = (end < 0 ? read : end) - start;
                overflow = line.Length + length > ToolOutputLimit;
                if (overflow)
                    break;
                line.Append(buffer, start, length);
                if (end < 0)
                    break;
                AppendSelectedLine(line, includeLine!);
                start = end + 1;
            }
        }
        if (!overflow && line is { Length: > 0 })
            AppendSelectedLine(line, includeLine!);
        return overflow ? null : text.ToString();

        void AppendSelectedLine(StringBuilder buffered, Func<string, bool> include)
        {
            var value = buffered.ToString();
            buffered.Clear();
            if (!include(value))
                return;
            overflow = text.Length + value.Length + 1 > ToolOutputLimit;
            if (!overflow)
                text.Append(value).Append('\n');
        }
    }

    internal static void ReleaseTemporaryPath(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { ActiveTemporaryPaths.TryRemove(file, out _); }
    }

    private static ApiRequestException MissingTools() =>
        new(503, "apk_tools_unavailable", "APK 审核工具不可用，请配置 Java 和 Android Build Tools。");

    private static ApiRequestException InvalidApk(string message) => new(422, "invalid_apk", message);

    [GeneratedRegex(@"^Signer #(\d+) certificate SHA-256 digest: ([0-9a-fA-F]{64})\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SignerPattern();

    [GeneratedRegex(@"^Number of signers: (\d+)\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SignerCountPattern();

    [GeneratedRegex(@"^package: name='([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)*)' versionCode='([0-9]+)' versionName='([^\r\n]*?)'(?= (?:split|platformBuildVersionName|platformBuildVersionCode|compileSdkVersion|compileSdkVersionCodename)=|\r?$)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PackagePattern();

    [GeneratedRegex(@"^\s*(?:E: uses-split\b|A: split=|A: android:(?:isFeatureSplit|isSplitRequired)\([^\r\n]+\)=((?!\(type 0x12\)0x0(?:\r?$))[^\r\n]+))",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SplitPattern();

    [GeneratedRegex(@"^\s*A: split(?:\([^\r\n=]+\))?=", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SplitAttributePattern();

    [GeneratedRegex("^\\s*A: split(?:\\([^\\r\\n=]+\\))?=\"([A-Za-z0-9_.]{1,128})\"", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SplitNamePattern();

    [GeneratedRegex(@" split='([A-Za-z0-9_.]{1,128})'", RegexOptions.CultureInvariant)]
    private static partial Regex SplitBadgingPattern();

    [GeneratedRegex(@"^\s*A: android:versionCodeMajor\(0x[0-9a-f]+\)=\(type 0x10\)0x([0-9a-f]+)\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MajorVersionPattern();

    internal sealed record ApkMetadata(string PackageName, long VersionCode, string VersionName, IReadOnlyList<string> Signers,
        string? SplitName = null, bool RequiresSplits = false);

    internal sealed record StagedApk(string Path, ApiApkSummary Summary) : IDisposable
    {
        public void Dispose() => ReleaseTemporaryPath(Path);
    }
}
