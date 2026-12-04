using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace AndroidMirroring.Desktop;

internal sealed partial class ApiHost
{
    internal const string V3 = "/api/v3";
    private const string InstallTasksPath = V3 + "/apk-install-tasks";
    private const string AdbTasksPath = V3 + "/adb/tasks";

    private void MapV3Routes(WebApplication app, IPAddress? trustedProxy)
    {
        Map("GET", "/health", ApiPermission.GetHealth, (_, _, _) => Reply(new { status = "ok", version = "v3" }));
        Map("GET", "/devices", ApiPermission.ListDevices, ListDevicesAsync);
        Map("POST", "/devices/connection-tasks", ApiPermission.CreateDeviceConnectionTask, (audit, key, context) =>
            SubmitAdbAsync(audit, key, context, instant: false, ApiPermission.CreateDeviceConnectionTask));
        Map("POST", "/apks", ApiPermission.UploadApk, UploadApkAsync);
        Map("POST", "/apk-sets", ApiPermission.CreateApkSet, async (audit, key, context) =>
        {
            var body = await ReadJsonAsync<ApkSetSubmission>(context, audit).ConfigureAwait(false);
            if (body.Kind is not ("split" or "multi-package") ||
                body.ApkIds is not { Length: >= 2 and <= 32 } || body.ApkIds.Any(id => !IsIdentifier(id)))
                throw new ApiRequestException(400, "INVALID_APK_SET", "请选择集合类型以及 2 至 32 个 APK 编号。");
            audit.Parameters = body;
            return new(Batches.CreateApkSet(key, body.Kind, body.ApkIds), 201);
        });
        Map("GET", "/apks", ApiPermission.ListApks, ListApksAsync);
        Map("GET", "/apks/{apkId}", ApiPermission.GetApk, GetApkAsync);
        Map("POST", "/apk-install-tasks", ApiPermission.CreateInstallTask, SubmitInstallAsync);
        Map("GET", "/apk-install-tasks", ApiPermission.ListInstallTasks, (audit, key, context) =>
        {
            var (limit, offset) = Page(context.Request);
            audit.Parameters = new { limit, offset };
            return Reply(new { items = Batches.ListBatchSummaries(key, limit, offset).Select(InstallTaskSummary).ToArray(), limit, offset });
        });
        Map("GET", "/apk-install-tasks/{taskId}", ApiPermission.GetInstallTask, (audit, key, context) =>
        {
            audit.BatchId = RouteId(context, "taskId");
            return Reply(InstallTaskDetails(Batches.GetBatch(audit.BatchId, key, includeOutput: false)));
        });
        Map("POST", "/apk-install-tasks/{taskId}/cancel", ApiPermission.CancelInstallTask, (audit, key, context) =>
        {
            audit.BatchId = RouteId(context, "taskId");
            return Reply(InstallTaskDetails(Batches.CancelBatch(audit.BatchId, key, includeOutput: false)));
        });
        Map("GET", "/apk-install-tasks/{taskId}/results", ApiPermission.ListInstallTaskResults, (audit, key, context) =>
        {
            audit.BatchId = RouteId(context, "taskId");
            var (limit, offset) = Page(context.Request);
            audit.Parameters = new { limit, offset };
            var items = Batches.GetBatchResults(audit.BatchId, key, limit, offset, out int total);
            audit.Response = new { taskId = audit.BatchId, total, returned = items.Count, limit, offset };
            return Reply(new { taskId = audit.BatchId, items, limit, offset, total });
        });
        Map("POST", "/apk-install-tasks/{taskId}/devices/{deviceId}/verify", ApiPermission.VerifyInstallDevice,
            async (audit, key, context) =>
            {
                audit.BatchId = RouteId(context, "taskId");
                var deviceId = RouteId(context, "deviceId");
                audit.Parameters = new { deviceId };
                var result = await Batches.VerifyAsync(audit.BatchId, deviceId, key, context.RequestAborted)
                    .ConfigureAwait(false);
                return new ApiReply(new
                {
                    taskId = result.BatchId, result.DeviceId, result.Installed, result.PackageName,
                    result.VersionCode, result.VersionName, result.SignerSha256Digests, result.Sha256,
                    result.MatchesArtifact, result.PendingConfirmation, result.Packages
                });
            });
        Map("POST", "/app-uninstall-tasks", ApiPermission.CreateUninstallTask, (audit, key, context) =>
            SubmitAdbAsync(audit, key, context, instant: false, ApiPermission.CreateUninstallTask));
        Map("GET", "/app-uninstall-tasks/{taskId}", ApiPermission.GetUninstallTask, (audit, key, context) =>
        {
            audit.BatchId = RouteId(context, "taskId");
            var task = AdbTasks.ReadUninstall(audit.BatchId, key);
            audit.Response = new { task.TaskId, task.Command, task.Status, counts = CountAdbResults(task) };
            return Reply(task);
        });
        Map("POST", "/adb/navigation-tasks", ApiPermission.CreateDeviceNavigationTask, (audit, key, context) =>
            SubmitAdbAsync(audit, key, context, instant: false, ApiPermission.CreateDeviceNavigationTask));
        Map("POST", "/adb/diagnostic-tasks", ApiPermission.CollectAdbDiagnostics, (audit, key, context) =>
            SubmitAdbAsync(audit, key, context, instant: false, ApiPermission.CollectAdbDiagnostics));
        Map("POST", "/adb/files", ApiPermission.UploadTransferFile, UploadTransferAsync);
        Map("GET", "/adb/files/{fileId}", ApiPermission.DownloadAdbFile, DownloadTransferAsync);

        Map("GET", "/adb/command-rules", ApiPermission.ListAdbCommands, (_, key, _) =>
        {
            var enabled = Store.LoadSettings().EnabledAdbCommands;
            var items = ApiAdbTaskService.Commands.Where(command => enabled.Contains(command.Name, StringComparer.Ordinal))
                .Select(command => new
                {
                    command = command.Name, command.Category, command.Description,
                    endpoint = PreferredCommandEndpoint(command.Name),
                    instant = command.SupportsInstant && key.HasPermission(ApiPermission.CreateInstantAdbTask) &&
                        (command.Name != "logcat" || key.HasPermission(ApiPermission.CollectAdbDiagnostics)) &&
                        key.Policy.InstantAdbCommands.Contains(command.Name, StringComparer.Ordinal),
                    deferred = command.SupportsDeferred && key.HasPermission(DeferredCommandPermission(command.Name)) &&
                        key.Policy.DeferredAdbCommands.Contains(command.Name, StringComparer.Ordinal)
                }).Where(command => command.instant || command.deferred).ToArray();
            return Reply(new { items });
        });
        Map("POST", "/adb/tasks", ApiPermission.CreateAdbTask, (audit, key, context) => SubmitAdbAsync(audit, key, context, instant: false));
        Map("GET", "/adb/tasks/{taskId}", ApiPermission.GetAdbTask, (audit, key, context) =>
        {
            audit.BatchId = RouteId(context, "taskId");
            var task = AdbTasks.Read(audit.BatchId, key);
            audit.Response = new { task.TaskId, task.Command, task.Status, counts = CountAdbResults(task) };
            return Reply(task);
        });
        Map("POST", "/adb/instant", ApiPermission.CreateInstantAdbTask, (audit, key, context) => SubmitAdbAsync(audit, key, context, instant: true),
            stream: true);

        Func<RequestAudit, ApiKeyInfo, HttpContext, Task<ApiReply>> missing =
            (_, _, _) => Reply(new { code = "NOT_FOUND", message = "接口不存在。" }, 404);
        RequestDelegate fallback = context => DispatchAsync(context, trustedProxy, ApiPermission.None, missing);
        app.MapFallback(V3 + "/{**unmatched}", fallback);

        void Map(string method, string path, ApiPermission permission,
            Func<RequestAudit, ApiKeyInfo, HttpContext, Task<ApiReply>> action, bool stream = false)
        {
            RequestDelegate handler = context => DispatchAsync(context, trustedProxy, permission, action, stream);
            app.MapMethods(V3 + path, [method], handler);
        }
    }

    private async Task<ApiReply> SubmitInstallAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context)
    {
        string idempotencyKey = ReadIdempotencyKey(context.Request);
        var body = await ReadJsonAsync<InstallSubmission>(context, audit).ConfigureAwait(false);
        string command = body.Command ?? "install";
        bool single = command == "install";
        string? artifactId = single ? body.ApkId : body.ApkSetId;
        if (!IsIdentifier(artifactId) || (single ? body.ApkSetId != null : body.ApkId != null) ||
            command is not ("install" or "install-multiple" or "install-multi-package") ||
            body.Mode is not ("install-only" or "install-or-update") ||
            body.DeviceIds is not { Length: >= 1 and <= 50 } || body.DeviceIds.Any(id => !IsIdentifier(id)))
            throw new ApiRequestException(400, "INVALID_BATCH", "请选择匹配的 APK 或 APK 集合、安装模式及 1 至 50 台已登记设备。");
        audit.Parameters = body;
        var batch = await Batches.SubmitInstallAsync(key, audit.Id, idempotencyKey, artifactId!, body.DeviceIds,
            body.Mode == "install-or-update", context.RequestAborted, commandName: command).ConfigureAwait(false);
        audit.BatchId = batch.BatchId;
        return new(InstallTaskDetails(batch), 202, InstallTasksPath + "/" + batch.BatchId);
    }

    private async Task<ApiReply> SubmitAdbAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context, bool instant,
        ApiPermission? submissionPermission = null)
    {
        string idempotencyKey = ReadIdempotencyKey(context.Request);
        var body = await ReadJsonAsync<AdbTaskSubmission>(context, audit).ConfigureAwait(false);
        if (body.DeviceIds is not { Length: >= 1 and <= 50 } || body.DeviceIds.Any(id => !IsIdentifier(id)))
            throw new ApiRequestException(400, "INVALID_ADB_TASK", "请选择 1 至 50 台已登记设备。");
        bool uninstall = submissionPermission == ApiPermission.CreateUninstallTask;
        var adbArgs = ApiAdbTaskService.ValidateArgs(body.AdbArgs, uninstall);
        string mode = instant ? "instant" : "deferred";
        audit.Parameters = new { command = adbArgs[0], adbArgs, body.DeviceIds, mode };
        var task = await AdbTasks.SubmitAsync(key, audit.Id, idempotencyKey, adbArgs, body.DeviceIds,
            instant, context.RequestAborted, submissionPermission).ConfigureAwait(false);
        audit.BatchId = task.TaskId;
        var accepted = new { task.TaskId, task.Command, task.Status, task.RequestId, task.CreatedAt };
        string resultPath = uninstall ? V3 + "/app-uninstall-tasks" : AdbTasksPath;
        return new(accepted, instant ? 200 : 202, resultPath + "/" + task.TaskId, instant ? task.TaskId : null);
    }

    private async Task<ApiReply> UploadTransferAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context)
    {
        if (!context.Request.HasFormContentType ||
            context.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
            throw new ApiRequestException(400, "INVALID_UPLOAD", "请通过 multipart/form-data 的 file 字段上传文件。");
        const long requestLimit = ApiAdbResources.MaxUploadBytes + MultipartOverheadBytes;
        if (context.Request.ContentLength > requestLimit)
            throw new ApiRequestException(413, "FILE_TOO_LARGE", "传输文件不得超过 16 MiB。");
        if (!TryReserve(ref _uploadCount, static settings => settings.UploadConcurrency, out _))
            throw new ApiRequestException(429, "UPLOAD_BUSY", "当前上传较多，请稍后重试。");
        try
        {
            var file = await ReadUploadFileAsync(context, requestLimit).ConfigureAwait(false);
            audit.Parameters = new { fileName = Path.GetFileName(file.FileName), sizeBytes = file.Length };
            if (file.Length > ApiAdbResources.MaxUploadBytes)
                throw new ApiRequestException(413, "FILE_TOO_LARGE", "传输文件不得超过 16 MiB。");
            await using var stream = file.OpenReadStream();
            var uploaded = await AdbResources.UploadAsync(key, stream, file.FileName, context.RequestAborted).ConfigureAwait(false);
            return new(uploaded, 201, V3 + "/adb/files/" + uploaded.FileId);
        }
        finally
        {
            Release(ref _uploadCount);
        }
    }

    private Task<ApiReply> DownloadTransferAsync(RequestAudit audit, ApiKeyInfo key, HttpContext context)
    {
        if (!_downloads.Wait(0))
            throw new ApiRequestException(429, "DOWNLOAD_BUSY", "当前下载较多，请稍后重试。");
        try
        {
            var fileId = RouteId(context, "fileId");
            audit.Parameters = new { fileId };
            var stream = AdbResources.OpenDownload(key, fileId, out var file);
            audit.Response = file;
            return Reply(new AdbFileDownload(stream, file));
        }
        catch
        {
            _downloads.Release();
            throw;
        }
    }

    private static ApiPermission DeferredCommandPermission(string command) => command switch
    {
        "connect" or "disconnect" or "reconnect" => ApiPermission.CreateDeviceConnectionTask,
        "logcat" or "bugreport" => ApiPermission.CollectAdbDiagnostics,
        _ => ApiPermission.CreateAdbTask
    };

    internal static string PreferredCommandEndpoint(string command) => command switch
    {
        "devices" => V3 + "/devices",
        "install" or "install-multiple" or "install-multi-package" => InstallTasksPath,
        "uninstall" => V3 + "/app-uninstall-tasks",
        "connect" or "disconnect" or "reconnect" => V3 + "/devices/connection-tasks",
        "logcat" or "bugreport" => V3 + "/adb/diagnostic-tasks",
        "push" or "pull" or "wait-for" or "reboot" => AdbTasksPath,
        "shell" or "get-state" or "get-serialno" or "features" => V3 + "/adb/instant",
        _ => ""
    };

    private async Task ObserveAdbTaskAsync(HttpContext context, RequestAudit audit, string token, long activationVersion, bool isHttps,
        string taskId, object accepted)
    {
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long started = Stopwatch.GetTimestamp();
        long heartbeat = started;
        bool first = true;
        string? errorCode = null;
        string? errorMessage = null;
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(5))
        {
            ApiAdbTask task;
            try
            {
                if (!_acceptingRequests || _preparingDataReset)
                    throw new ApiRequestException(503, "SERVICE_UNAVAILABLE", "API 服务已停止提供结果流。");
                // 重新校验原始凭据，密钥轮换后当前连接立即失去访问资格。
                var current = Store.Authenticate(token);
                if (current?.IsActive != true || current.ActivationVersion != activationVersion)
                    throw new ApiRequestException(401, "UNAUTHORIZED", "API Key 无效、已停用或已过期。");
                if (current.Policy.HttpsOnly && !isHttps)
                    throw new ApiRequestException(403, "HTTPS_REQUIRED", "此 API Key 仅允许 HTTPS。");
                if (!current.HasPermission(ApiPermission.CreateInstantAdbTask))
                    throw new ApiRequestException(403, "FORBIDDEN", "此 API Key 无权调用该接口。");
                task = AdbTasks.ReadForStream(taskId, current);
            }
            catch (ApiRequestException error)
            {
                errorCode = error.Code.ToUpperInvariant();
                errorMessage = error.Message;
                break;
            }

            if (first)
            {
                await WriteAdbStreamEventAsync(context, "task.accepted", accepted).ConfigureAwait(false);
                first = false;
            }
            foreach (var result in task.Devices.Where(device => device.Status is not ("queued" or "running")))
            {
                if (!seen.Add(result.DeviceId))
                    continue;
                await WriteAdbStreamEventAsync(context, "device.completed", new
                {
                    taskId, result.DeviceId, result.DeviceName, result.Status, result.ExitCode, result.DurationMs,
                    result.OutputTruncated, result.ErrorCode
                }).ConfigureAwait(false);
            }
            if (task.Status == "completed")
            {
                var completed = new { taskId, task.Status, counts = CountAdbResults(task) };
                await WriteAdbStreamEventAsync(context, "task.completed", completed).ConfigureAwait(false);
                audit.Response = completed;
                return;
            }

            if (Stopwatch.GetElapsedTime(heartbeat) >= TimeSpan.FromSeconds(15))
            {
                await FlushAdbStreamAsync(context, ": heartbeat\n\n").ConfigureAwait(false);
                heartbeat = Stopwatch.GetTimestamp();
            }
            await Task.Delay(TimeSpan.FromMilliseconds(300), context.RequestAborted).ConfigureAwait(false);
        }

        var interrupted = new
        {
            taskId, code = errorCode ?? "STREAM_TIMEOUT",
            message = errorMessage ?? "结果流已达到等待时限，请通过任务接口查询。"
        };
        await WriteAdbStreamEventAsync(context, "stream.error", interrupted).ConfigureAwait(false);
        audit.Response = interrupted;
    }

    private static Task WriteAdbStreamEventAsync(HttpContext context, string name, object value) =>
        FlushAdbStreamAsync(context, $"event: {name}\ndata: {JsonSerializer.Serialize(value, JsonOptions)}\n\n");

    private static async Task FlushAdbStreamAsync(HttpContext context, string frame)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await context.Response.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(timeout.Token).ConfigureAwait(false);
    }

    private static object CountAdbResults(ApiAdbTask task) => new
    {
        total = task.Devices.Count,
        succeeded = task.Devices.Count(result => result.Status == "succeeded"),
        failed = task.Devices.Count(result => result.Status == "failed"),
        skipped = task.Devices.Count(result => result.Status == "skipped"),
        unknown = task.Devices.Count(result => result.Status == "unknown"),
        cancelled = task.Devices.Count(result => result.Status == "cancelled")
    };

    private static InstallTask InstallTaskSummary(ApiBatchSummary batch) =>
        new(batch.BatchId, batch.Status, batch.Counts, batch.RequestId, batch.ApkId, batch.PackageName,
            batch.Replace ? "install-or-update" : "install-only", batch.CancelRequested, batch.CreatedAt, batch.FinishedAt)
        { Command = batch.Command, ApkSetId = batch.ApkSetId };

    private static InstallTask InstallTaskDetails(ApiBatchSummary batch) =>
        InstallTaskSummary(batch) with { DeviceIds = batch.Devices.Select(device => device.DeviceId).ToArray() };

    private sealed record InstallSubmission(string? ApkId, string Mode, string[] DeviceIds, string? Command = null, string? ApkSetId = null);
    private sealed record ApkSetSubmission(string Kind, string[] ApkIds);
    private sealed record AdbTaskSubmission(string[]? AdbArgs, string[] DeviceIds);
    private sealed record InstallTask(string TaskId, string Status, ApiBatchCounts Counts, string RequestId,
        string ApkId, string PackageName, string Mode, bool CancelRequested, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt)
    {
        public string Command { get; init; } = "install";
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ApkSetId { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string[]? DeviceIds { get; init; }
    }
}
