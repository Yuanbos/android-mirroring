using System.Globalization;
using System.Text.Json;

namespace AndroidMirroring.Desktop;

internal sealed record ApiApkSetSummary(string ApkSetId, string Kind, IReadOnlyList<string> ApkIds,
    IReadOnlyList<string> Packages, DateTimeOffset CreatedAt);

internal sealed record ApiInstalledPackageVerification(string PackageName, bool Installed, bool MatchesArtifact,
    int ExpectedComponents, int VerifiedComponents);

internal sealed partial class ApiBatchService
{
    private const int MaximumApkComponents = 32;
    private const long MaximumApkSetBytes = 2L * 1024 * ApiServerSettings.BytesPerMiB;

    internal ApiApkSetSummary CreateApkSet(ApiKeyInfo caller, string kind, string[]? apkIds)
    {
        RequireKey(caller.Id, ApiPermission.CreateApkSet);
        if (kind is not ("split" or "multi-package") ||
            apkIds is not { Length: >= 2 and <= MaximumApkComponents } ||
            apkIds.Any(id => id is not { Length: >= 1 and <= 80 } ||
                id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))) ||
            apkIds.Distinct(StringComparer.Ordinal).Count() != apkIds.Length)
            throw new ApiRequestException(400, "invalid_apk_set", "请选择集合类型和 2 至 32 个不同的已审核 APK。");

        var apks = ValidateApkSet(kind, apkIds);
        var summary = new ApiApkSetSummary(Guid.NewGuid().ToString("N"), kind, apks.Select(apk => apk.ApkId).ToArray(),
            apks.Select(apk => apk.PackageName).Distinct(StringComparer.Ordinal).ToArray(), DateTimeOffset.UtcNow);
        RequireKey(caller.Id, ApiPermission.CreateApkSet);
        using var connection = _database.Open();
        Execute(connection, null, "INSERT INTO api_install_apk_sets (id,caller_id,value) VALUES($id,$owner,$value)",
            ("$id", summary.ApkSetId), ("$owner", caller.Id), ("$value", JsonSerializer.Serialize(summary, JsonOptions)));
        return summary;
    }

    private ApiApkSummary[] ReadInstallApks(string callerId, string id, string command)
    {
        if (command == "install")
        {
            var apk = ReadApk(id);
            RequireApk(apk);
            RequireStandalone(apk);
            return [apk];
        }

        var kind = command switch
        {
            "install-multiple" => "split",
            "install-multi-package" => "multi-package",
            _ => throw new ApiRequestException(400, "invalid_install_command", "请选择有效的 APK 安装命令。")
        };
        using var connection = _database.Open();
        using var lookup = Command(connection, null, "SELECT value FROM api_install_apk_sets WHERE id=$id AND caller_id=$owner",
            ("$id", id), ("$owner", callerId));
        if (lookup.ExecuteScalar() is not string value)
            throw new ApiRequestException(404, "apk_set_not_found", "找不到当前密钥的 APK 集合。");
        var set = JsonSerializer.Deserialize<ApiApkSetSummary>(value, JsonOptions) ??
            throw new InvalidDataException("无法读取 APK 集合。");
        if (set.Kind != kind)
            throw new ApiRequestException(400, "invalid_apk_set", "所选 APK 集合与安装命令不匹配。");
        return ValidateApkSet(kind, set.ApkIds);
    }

    private ApiApkSummary[] ValidateApkSet(string kind, IReadOnlyList<string> apkIds)
    {
        if (apkIds.Count is < 2 or > MaximumApkComponents)
            throw new ApiRequestException(400, "invalid_apk_set", "APK 集合必须包含 2 至 32 个 APK。");

        var apks = apkIds.Select(ReadApk).ToArray();
        long remaining = MaximumApkSetBytes;
        foreach (var apk in apks)
        {
            RequireApk(apk);
            if (apk.SizeBytes <= 0 || apk.SizeBytes > remaining)
                throw new ApiRequestException(413, "apk_set_too_large", "APK 集合总大小不得超过 2 GiB。");
            remaining -= apk.SizeBytes;
        }

        if (kind == "split")
        {
            var bases = apks.Where(apk => apk.SplitName is null).ToArray();
            if (bases.Length != 1)
                throw new ApiRequestException(400, "invalid_apk_set", "拆分 APK 集合必须包含恰好一个基础 APK。");

            var main = bases[0];
            var signers = main.SignerSha256Digests.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (apks.Select(apk => apk.SplitName).Distinct(StringComparer.Ordinal).Count() != apks.Length ||
                apks.Any(apk => apk.PackageName != main.PackageName || apk.VersionCode != main.VersionCode ||
                    !signers.SetEquals(apk.SignerSha256Digests)))
                throw new ApiRequestException(400, "invalid_apk_set", "拆分 APK 必须拥有相同包名、版本代码及签名集合，拆分名称不得重复。");

            return apks.OrderBy(apk => apk.SplitName, StringComparer.Ordinal).ToArray();
        }

        foreach (var apk in apks)
            RequireStandalone(apk);
        if (apks.Select(apk => apk.PackageName).Distinct(StringComparer.Ordinal).Count() != apks.Length)
            throw new ApiRequestException(400, "invalid_apk_set", "多应用集合的应用包名不得重复。");
        return apks.OrderBy(apk => apk.PackageName, StringComparer.Ordinal).ToArray();
    }

    private static void RequireStandalone(ApiApkSummary apk)
    {
        if (apk.SplitName is not null || apk.RequiresSplits)
            throw new ApiRequestException(422, "invalid_apk", "该 APK 需通过拆分 APK 集合安装。");
    }

    private async Task<ApiInstallVerification> VerifyApkSetAsync(ApiBatchSummary batch, ApiApkSummary[] apks,
        DeviceEntry device, DeviceLink link, int user, CancellationToken token)
    {
        var primary = apks[0];
        string? primaryDigest = null;
        var statuses = new List<ApiInstalledPackageVerification>();
        foreach (var package in apks.GroupBy(apk => apk.PackageName, StringComparer.Ordinal))
        {
            var reference = package.First();
            RequireVerificationDevice(batch.CallerId, reference, device);
            await RequireSameAndroidUserAsync(link, user, token).ConfigureAwait(false);
            var paths = await ReadPackagePathsAsync(link, user, package.Key, token).ConfigureAwait(false);
            if (paths.Length > MaximumApkComponents || paths.Distinct(StringComparer.Ordinal).Count() != paths.Length)
                throw VerificationFailed("设备返回的 APK 组件过多或重复。");
            var expected = package.Select(apk => apk.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matching = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                // 路径由系统包管理器返回，并已核对为合法的 APK 绝对路径。
                var result = await _adb.RunForDeviceAsync(link, ["shell", "sha256sum", path], token).ConfigureAwait(false);
                var first = result.Output.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (result.ExitCode != 0 || !IsValidSigner(first))
                    throw VerificationFailed("无法读取设备上的 APK 组件摘要。");
                var digest = first!.ToUpperInvariant();
                if (expected.Contains(digest))
                    matching.Add(digest);
                if (package.Key == primary.PackageName && (paths.Length == 1 || path.EndsWith("/base.apk", StringComparison.Ordinal)))
                    primaryDigest = digest;
            }
            await RequireSameAndroidUserAsync(link, user, token).ConfigureAwait(false);
            var current = await ReadPackagePathsAsync(link, user, package.Key, token).ConfigureAwait(false);
            if (paths.Length != current.Length || !paths.ToHashSet(StringComparer.Ordinal).SetEquals(current))
                throw new ApiRequestException(409, "verification_changed", "核实时安装路径发生变化，请重新核实。");
            RequireVerificationDevice(batch.CallerId, reference, device);
            statuses.Add(new(package.Key, paths.Length > 0, paths.Length == expected.Count && matching.SetEquals(expected),
                expected.Count, matching.Count));
        }
        await RequireSameAndroidUserAsync(link, user, token).ConfigureAwait(false);
        bool primaryMatches = string.Equals(primary.Sha256, primaryDigest, StringComparison.OrdinalIgnoreCase);
        return new(batch.BatchId, device.Id, statuses.All(status => status.Installed), primary.PackageName,
            primaryMatches ? primary.VersionCode : null, primaryMatches ? primary.VersionName : null,
            primaryMatches ? primary.SignerSha256Digests : [], primaryDigest, statuses.All(status => status.MatchesArtifact),
            _operations.HasPending(device.Id)) { Packages = statuses };
    }
}
