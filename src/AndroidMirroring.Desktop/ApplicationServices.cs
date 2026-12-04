using System.Net.Http;

namespace AndroidMirroring.Desktop;

public sealed class ApplicationServices : IAsyncDisposable
{
    internal static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AndroidMirroring");

    public LocalDatabase Database { get; }
    public DeviceRegistry Devices { get; }
    public AdbClient Adb { get; }
    public MirroringManager Mirroring { get; }
    public ElementClient Elements { get; }
    public DeviceOperationQueue Operations { get; }
    public BatchRunner Batches { get; }
    public AdbCommandRunner AdbCommands { get; }
    public WorkflowRunner Workflows { get; }
    internal ApiHost Api { get; }

    public ApplicationServices(string? dataDirectory = null, string? adbPath = null)
        : this(dataDirectory, adbPath, null)
    {
    }

    internal ApplicationServices(string? dataDirectory, string? adbPath, HttpMessageHandler? callbackHandler)
    {
        var directory = dataDirectory ?? DefaultDataDirectory;
        Database = new LocalDatabase(Path.Combine(directory, "console.db"));
        Devices = new DeviceRegistry(Database);
        Adb = new AdbClient(Devices, adbPath);
        Operations = new DeviceOperationQueue(Database);
        Mirroring = new MirroringManager(Adb);
        Elements = new ElementClient(Adb);
        Batches = new BatchRunner(Operations, Database);
        AdbCommands = new AdbCommandRunner(Adb);
        Workflows = new WorkflowRunner(Adb, Elements, AdbCommands);
        Api = new ApiHost(Database, Devices, Adb, Operations, callbackHandler);
    }

    internal static void RequireLocalDataDirectory(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("本地数据或制品目录是链接，无法初始化。");
    }

    internal static void ResetLocalData(string directory)
    {
        directory = Path.GetFullPath(directory);
        if (!Directory.Exists(directory))
            return;
        RequireLocalDataDirectory(directory);

        var files = new List<string>();
        foreach (var name in new[] { "console.db", "console.db-wal", "console.db-shm", "console.db-journal" })
            files.Add(Path.Combine(directory, name));
        var apkDirectory = Path.Combine(directory, "api-apks");
        if (Directory.Exists(apkDirectory))
        {
            RequireLocalDataDirectory(apkDirectory);
            foreach (var path in Directory.EnumerateFiles(apkDirectory, "*.apk"))
            {
                if (!string.Equals(Path.GetExtension(path), ".apk", StringComparison.OrdinalIgnoreCase))
                    continue;
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Length == 64 && name.All(char.IsAsciiHexDigit) ||
                    name.StartsWith("temp-", StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(name.AsSpan(5), "N", out _))
                    files.Add(path);
            }
        }
        var adbFileDirectory = Path.Combine(directory, ApiAdbResources.DirectoryName);
        if (Directory.Exists(adbFileDirectory))
        {
            RequireLocalDataDirectory(adbFileDirectory);
            foreach (var path in Directory.EnumerateFiles(adbFileDirectory))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                string extension = Path.GetExtension(path);
                if (extension == ".blob" && Guid.TryParseExact(name, "N", out _) ||
                    extension == ".part" && name.StartsWith("temp-", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name.AsSpan(5), "N", out _))
                    files.Add(path);
            }
        }

        // 仅清理应用管理的文件，保留同目录和子目录中的其他内容。
        foreach (var file in files)
        {
            if (!File.Exists(file))
                continue;
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
                throw new IOException("本地数据包含链接或只读文件，无法初始化。");
        }
        foreach (var file in files)
            File.Delete(file);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Api.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await Mirroring.DisposeAsync().ConfigureAwait(false);
        }
    }
}
