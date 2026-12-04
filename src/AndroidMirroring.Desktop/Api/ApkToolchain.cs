using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AndroidMirroring.Desktop;

internal sealed record ApkTools(string Java, string Aapt, string Signer)
{
    internal bool IsAvailable => File.Exists(Java) && File.Exists(Aapt) && File.Exists(Signer);
}

internal sealed record ApkToolStatus(string Path, string Version, string Source, string Message, bool IsReady = false);

internal sealed record ApkToolchainStatus(ApkToolStatus Java, ApkToolStatus BuildTools, string Message,
    bool IsBusy = false, bool NeedsSdkLicense = false, ApkTools? VerifiedTools = null)
{
    internal bool IsReady => VerifiedTools?.IsAvailable == true;
}

internal sealed partial class ApkToolchain(LocalDatabase database)
{
    internal const string SdkLicenseUrl = "https://developer.android.com/studio/terms";
    internal const string SdkLicenseVersion = "android-sdk-license:1f8729233617b193fd619213792ae16a41b95d2bbbf525dfe66998252ba68b16";

    private const string SampleResource = "AndroidMirroring.Desktop.ApkVerificationSample.apk";
    private const string SampleSigner = "56FA88042B60DD6BB0D772D186DF7C8301C971E226109024EAAC77D691EDE993";
    private const string LocalSource = "本机发现";
    private const string ManagedSource = "应用托管";
    private const string ManualSource = "手动指定";

    // 仅安装经验证的发行包。Google Windows 包以仓库公布的 SHA-1 核对来源，并固定 SHA-256。
    private static readonly ToolArchive JavaArchive = new("java", "jre-21.0.13.1+2",
        "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jre_x64_windows_hotspot_21.0.13.1_2.zip",
        "E15EE1E54A5A3B38027A09CEDFA87BC3348D7DD3CE50866DD3D9671D7FFFC6C1", 49108427);
    private static readonly ToolArchive BuildToolsArchive = new("build-tools", "36.0.0",
        "https://dl.google.com/android/repository/build-tools_r36_windows.zip",
        "AA1095CB14D83E483818A748A2C06FAAEB8E601561B06A356A119A1B2CA280D3", 58699878);
    private static readonly HttpClient Downloads = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly ApkToolchainStatus Pending = new(
        new("", "", "", "待检测"), new("", "", "", "待检测"), "尚未检测验签环境。");

    private readonly string _directory = Path.Combine(database.DataDirectory, "tools");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<(string Java, string BuildTools), ApkToolchainStatus> _statuses = new();

    internal ApkToolchainStatus GetStatus(ApiServerSettings settings)
    {
        var status = _statuses.GetValueOrDefault(SettingsKey(settings)) ?? Pending;
        if (status.VerifiedTools is { IsAvailable: false } tools)
        {
            bool javaAvailable = File.Exists(tools.Java);
            bool buildToolsAvailable = File.Exists(tools.Aapt) && File.Exists(tools.Signer);
            return status with
            {
                Java = javaAvailable ? status.Java : status.Java with { Message = "工具已不可用", IsReady = false },
                BuildTools = buildToolsAvailable ? status.BuildTools : status.BuildTools with { Message = "工具已不可用", IsReady = false },
                Message = "验签工具已移动或删除，请重新检测。",
                VerifiedTools = null
            };
        }
        return status;
    }

    internal ApkTools RequireReady(ApiServerSettings settings)
    {
        var status = GetStatus(settings);
        return status.VerifiedTools ?? throw new ApiRequestException(503, "apk_tools_unavailable",
            $"APK 审核工具不可用。{status.Message}");
    }

    internal Task<ApkToolchainStatus> CheckAsync(ApiServerSettings settings, bool installMissing, bool sdkLicenseAccepted,
        CancellationToken cancellationToken = default, IProgress<ApkToolchainStatus>? progress = null) =>
        Task.Run(() => CheckCoreAsync(settings, installMissing, sdkLicenseAccepted, cancellationToken, progress), cancellationToken);

    private async Task<ApkToolchainStatus> CheckCoreAsync(ApiServerSettings settings, bool installMissing,
        bool sdkLicenseAccepted, CancellationToken cancellationToken, IProgress<ApkToolchainStatus>? progress)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var key = SettingsKey(settings);
        var previous = GetStatus(settings);
        var status = previous;
        string? installDirectory = null;
        string? installationItem = null;
        var automaticJava = string.IsNullOrWhiteSpace(settings.JavaPath);
        var automaticBuildTools = string.IsNullOrWhiteSpace(settings.AndroidBuildToolsPath);
        try
        {
            Report(status with { IsBusy = true, Message = "正在检测验签环境…", NeedsSdkLicense = false });
            var java = await FindJavaAsync(JavaCandidates(settings.JavaPath), cancellationToken).ConfigureAwait(false);
            var buildTools = await FindBuildToolsAsync(BuildToolsCandidates(settings.AndroidBuildToolsPath), java,
                cancellationToken).ConfigureAwait(false);
            if (java == null && installMissing && automaticJava)
            {
                installationItem = "Java";
                Report(status with { Java = new("", "", ManagedSource, "正在下载安装"),
                    BuildTools = buildTools ?? MissingTool(automaticBuildTools, "Build Tools"),
                    Message = "正在下载安装 Java…" });
                var unpacked = await PrepareArchiveAsync(JavaArchive).ConfigureAwait(false);
                var staged = await FindJavaAsync([(Path.Combine(unpacked, "bin", "java.exe"), ManagedSource)],
                    cancellationToken).ConfigureAwait(false);
                if (staged == null)
                    throw new InvalidDataException("下载的 Java 无法运行。");
                var installed = PublishArchive(unpacked, JavaArchive);
                java = staged with { Path = Path.Combine(installed, "bin", "java.exe") };
                // Java 安装完成后重测现有 Build Tools，避免把缺少 Java 误判成需要覆盖工具。
                buildTools = await FindBuildToolsAsync(BuildToolsCandidates(settings.AndroidBuildToolsPath), java,
                    cancellationToken).ConfigureAwait(false);
            }

            if (buildTools == null && java != null && installMissing && automaticBuildTools && sdkLicenseAccepted)
            {
                installationItem = "Android Build Tools";
                Report(status with { Java = java, BuildTools = new("", "", ManagedSource, "正在下载安装"),
                    Message = "正在下载安装 Android Build Tools…" });
                var unpacked = await PrepareArchiveAsync(BuildToolsArchive).ConfigureAwait(false);
                var staged = await FindBuildToolsAsync([(unpacked, ManagedSource)], java, cancellationToken).ConfigureAwait(false);
                if (staged is not { IsReady: true })
                    throw new InvalidDataException("下载的 Android Build Tools 未通过验签自检。");
                buildTools = staged with { Path = PublishArchive(unpacked, BuildToolsArchive) };
            }

            var needsLicense = buildTools == null && automaticBuildTools && !sdkLicenseAccepted && (java != null || automaticJava);
            var verified = java is { IsReady: true } && buildTools is { IsReady: true } ? Tools(java.Path, buildTools.Path) : null;
            var javaStatus = java ?? MissingTool(automaticJava, "Java");
            var buildToolsStatus = buildTools ?? (needsLicense
                ? new ApkToolStatus("", "", ManagedSource, "等待 SDK 许可")
                : MissingTool(automaticBuildTools, "Build Tools"));
            string message = verified != null ? "验签环境已就绪。"
                : !automaticJava && java == null ? "手动指定的 Java 不可用，请检查路径或切换自动管理。"
                : !automaticBuildTools && buildTools == null ? "手动指定的 Build Tools 未通过检测，请检查路径或切换自动管理。"
                : needsLicense ? "安装 Android Build Tools 前请查看并接受 Android SDK 许可。"
                : "验签工具尚未就绪，请安装缺失的组件。";
            return Report(new(javaStatus, buildToolsStatus, message, NeedsSdkLicense: needsLicense, VerifiedTools: verified));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Report(previous with { IsBusy = false, Message = previous.IsReady ? previous.Message : "验签环境检测或安装已取消。" });
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidDataException or OperationCanceledException or Win32Exception)
        {
            string reason = error switch
            {
                HttpRequestException => "无法连接官方下载源，请检查网络或代理后重试。",
                OperationCanceledException => "下载超时，请检查网络后重试。",
                UnauthorizedAccessException => "无法写入应用工具目录，请检查目录权限。",
                InvalidDataException => "下载校验或工具自检未通过，请重试。",
                _ => "无法读取或写入验签工具，请检查可用磁盘空间与目录权限。"
            };
            string message = installationItem == null ? reason : $"{installationItem} 安装失败。{reason}";
            if (previous.IsReady)
                return Report(previous with { IsBusy = false, Message = message });
            var failed = new ApkToolStatus("", "", ManagedSource, "安装失败");
            return Report(status with
            {
                IsBusy = false,
                Message = message,
                Java = installationItem == "Java" ? failed : status.Java,
                BuildTools = installationItem == "Android Build Tools" ? failed : status.BuildTools
            });
        }
        finally
        {
            CleanupInstallDirectory();
            _gate.Release();
        }

        ApkToolchainStatus Report(ApkToolchainStatus value)
        {
            status = value;
            _statuses[key] = value;
            progress?.Report(value);
            return value;
        }

        async Task<string> PrepareArchiveAsync(ToolArchive archive)
        {
            CleanupInstallDirectory();
            ApplicationServices.RequireLocalDataDirectory(database.DataDirectory);
            Directory.CreateDirectory(_directory);
            ApplicationServices.RequireLocalDataDirectory(_directory);
            installDirectory = Directory.CreateDirectory(Path.Combine(_directory, "install-" + Guid.NewGuid().ToString("N"))).FullName;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(12));
            string zipPath = Path.Combine(installDirectory, "package.zip");
            await DownloadAsync(archive, zipPath, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            string contents = Path.Combine(installDirectory, "contents");
            ZipFile.ExtractToDirectory(zipPath, contents);
            deadline.Token.ThrowIfCancellationRequested();
            var directories = Directory.GetDirectories(contents);
            return directories.Length == 1 ? directories[0] : throw new InvalidDataException("工具包目录结构异常。");
        }

        void CleanupInstallDirectory()
        {
            if (installDirectory == null)
                return;
            try { Directory.Delete(installDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            installDirectory = null;
        }
    }

    private string PublishArchive(string unpacked, ToolArchive archive)
    {
        string parent = Directory.CreateDirectory(Path.Combine(_directory, archive.Folder)).FullName;
        ApplicationServices.RequireLocalDataDirectory(parent);
        var destination = Path.Combine(parent, archive.Version);
        if (Directory.Exists(destination) || File.Exists(destination))
            destination += "-" + Guid.NewGuid().ToString("N");
        // 版本目录用原子移动发布，历史目录可能仍被正在执行的请求使用。
        Directory.Move(unpacked, destination);
        return destination;
    }

    private static async Task DownloadAsync(ToolArchive archive, string path, CancellationToken cancellationToken)
    {
        using var response = await Downloads.GetAsync(archive.Url, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
            response.Content.Headers.ContentLength is long size && size != archive.Size)
            throw new InvalidDataException("官方下载包的长度或地址异常。");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var (sha256, length) = await ApkArtifactService.CopyAndHashAsync(stream, file,
                (int)((archive.Size + ApiServerSettings.BytesPerMiB - 1) / ApiServerSettings.BytesPerMiB),
                cancellationToken).ConfigureAwait(false);
            if (length != archive.Size || !string.Equals(sha256, archive.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("官方下载包的 SHA-256 或长度不匹配。");
        }
        catch (ApiRequestException error) when (error.Code == "apk_too_large")
        {
            throw new InvalidDataException("官方下载包超过限定大小。", error);
        }
    }

    private IEnumerable<(string Path, string Source)> JavaCandidates(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return (JavaExecutable(configured), ManualSource);
            yield break;
        }
        foreach (var directory in VersionDirectories(Path.Combine(_directory, "java")))
            yield return (Path.Combine(directory, "bin", "java.exe"), ManagedSource);
        yield return (JavaExecutable(Environment.GetEnvironmentVariable("JAVA_HOME") ?? ""), LocalSource);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string vendor in new[] { "Eclipse Adoptium", "Java", "Microsoft", "Amazon Corretto" })
            foreach (var directory in VersionDirectories(Path.Combine(programs, vendor), "jdk*"))
                yield return (Path.Combine(directory, "bin", "java.exe"), LocalSource);
        yield return (Path.Combine(programs, "Android", "Android Studio", "jbr", "bin", "java.exe"), LocalSource);
    }

    private IEnumerable<(string Path, string Source)> BuildToolsCandidates(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return (configured.Trim(), ManualSource);
            yield break;
        }
        foreach (var directory in VersionDirectories(Path.Combine(_directory, "build-tools")))
            yield return (directory, ManagedSource);
        foreach (var root in new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk")
        }.Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)))
            foreach (var directory in VersionDirectories(Path.Combine(root!, "build-tools")))
                yield return (directory, LocalSource);
    }

    private static IEnumerable<string> VersionDirectories(string root, string pattern = "*")
    {
        try
        {
            if (!Directory.Exists(root))
                return [];
            return Directory.EnumerateDirectories(root, pattern)
                .OrderByDescending(path => DirectoryVersion(Path.GetFileName(path)))
                .ThenByDescending(path => path, StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static Version DirectoryVersion(string name)
    {
        var match = VersionPattern().Match(name);
        return match.Success && Version.TryParse(match.Value, out var version) ? version : new Version(0, 0);
    }

    private static string JavaExecutable(string path)
    {
        var candidate = path.Trim();
        if (!Path.IsPathFullyQualified(candidate))
            return "";
        return string.Equals(Path.GetFileName(candidate), "java.exe", StringComparison.OrdinalIgnoreCase)
            ? candidate : Path.Combine(candidate, "bin", "java.exe");
    }

    private static async Task<ApkToolStatus?> FindJavaAsync(IEnumerable<(string Path, string Source)> candidates,
        CancellationToken cancellationToken)
    {
        foreach (var (path, source) in candidates.DistinctBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                continue;
            try
            {
                var output = await ApkArtifactService.RunToolAsync(path, ["-version"], cancellationToken,
                    includeError: true).ConfigureAwait(false);
                var version = JavaVersionPattern().Match(output.Output);
                if (output.ExitCode == 0 && version.Success)
                    return new(path, version.Groups[1].Value, source, "已就绪", true);
            }
            catch (Exception error) when (IsProbeError(error)) { }
        }
        return null;
    }

    private static async Task<ApkToolStatus?> FindBuildToolsAsync(IEnumerable<(string Path, string Source)> candidates,
        ApkToolStatus? java, CancellationToken cancellationToken)
    {
        foreach (var (path, source) in candidates.DistinctBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(path))
                continue;
            var tools = Tools(java?.Path ?? "", path);
            if (!File.Exists(tools.Aapt) || !File.Exists(tools.Signer))
                continue;
            try
            {
                var aapt = await ApkArtifactService.RunToolAsync(tools.Aapt, ["version"], cancellationToken).ConfigureAwait(false);
                if (aapt.ExitCode != 0 || !aapt.Output.Contains("Android Asset Packaging Tool", StringComparison.Ordinal))
                    continue;
                string version = ReadBuildToolsVersion(path);
                if (java == null)
                    return new(path, version, source, "待验证");
                var signer = await ApkArtifactService.RunToolAsync(tools.Java, ["-jar", tools.Signer, "version"],
                    cancellationToken).ConfigureAwait(false);
                if (signer.ExitCode == 0 && !string.IsNullOrWhiteSpace(signer.Output) &&
                    await VerifySampleAsync(tools, cancellationToken).ConfigureAwait(false))
                    return new(path, version, source, "已就绪", true);
            }
            catch (Exception error) when (IsProbeError(error)) { }
        }
        return null;
    }

    private static string ReadBuildToolsVersion(string folder)
    {
        string properties = Path.Combine(folder, "source.properties");
        if (File.Exists(properties) && new FileInfo(properties).Length <= 16 * 1024)
            foreach (string line in File.ReadLines(properties))
                if (line.StartsWith("Pkg.Revision=", StringComparison.Ordinal))
                    return line["Pkg.Revision=".Length..].Trim();
        var match = VersionPattern().Match(Path.GetFileName(folder));
        return match.Success ? match.Value : "";
    }

    private static async Task<bool> VerifySampleAsync(ApkTools tools, CancellationToken cancellationToken)
    {
        using var fixture = typeof(ApkToolchain).Assembly.GetManifestResourceStream(SampleResource)
            ?? throw new InvalidDataException("缺少验签自检 APK。");
        string path = Path.Combine(Path.GetTempPath(), $"android-mirroring-verification-{Guid.NewGuid():N}.apk");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await fixture.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var apk = await ApkArtifactService.InspectWithToolsAsync(path, tools, cancellationToken).ConfigureAwait(false);
            return apk.PackageName == "org.example.androidmirroring.verification" && apk.VersionCode == 1 &&
                apk.VersionName == "1.0" && apk.Signers.Count == 1 && apk.Signers[0] == SampleSigner;
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static ApkTools Tools(string java, string buildTools) =>
        new(java, Path.Combine(buildTools, "aapt.exe"), Path.Combine(buildTools, "lib", "apksigner.jar"));

    private static ApkToolStatus MissingTool(bool automatic, string name) =>
        new("", "", automatic ? ManagedSource : ManualSource, automatic ? "待安装" : $"{name} 路径不可用");

    private static bool IsProbeError(Exception error) =>
        error is ApiRequestException or Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException;

    private static (string Java, string BuildTools) SettingsKey(ApiServerSettings settings) =>
        (settings.JavaPath.Trim().ToUpperInvariant(), settings.AndroidBuildToolsPath.Trim().ToUpperInvariant());

    [GeneratedRegex(@"\bversion\s+""([^""\r\n]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JavaVersionPattern();

    [GeneratedRegex(@"[0-9]+\.[0-9]+(?:\.[0-9]+){0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    private sealed record ToolArchive(string Folder, string Version, string Url, string Sha256, long Size);
}
