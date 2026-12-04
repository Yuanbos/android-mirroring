using System.Diagnostics;

namespace AndroidMirroring.Desktop;

public sealed class BatchRunner(DeviceOperationQueue operations, LocalDatabase database)
{
    public Task<IReadOnlyList<OperationResult>> RunAsync(IEnumerable<DeviceEntry> devices,
        Func<DeviceEntry, CancellationToken, Task<OperationOutcome>> execute, int maxConcurrency,
        CancellationToken cancellationToken) => RunManagedAsync(devices, (device, _, token) => execute(device, token),
            maxConcurrency, cancellationToken);

    internal async Task<IReadOnlyList<OperationResult>> RunManagedAsync(IEnumerable<DeviceEntry> devices,
        Func<DeviceEntry, BatchExecutionSlot, CancellationToken, Task<OperationOutcome>> execute, int maxConcurrency,
        CancellationToken cancellationToken, Action<OperationResult>? report = null)
    {
        var targets = devices.DistinctBy(device => device.Id).ToArray();
        var batchId = Guid.NewGuid().ToString("N");
        return await Task.WhenAll(targets.Select(RunDeviceAsync)).ConfigureAwait(false);

        async Task<OperationResult> RunDeviceAsync(DeviceEntry device)
        {
            var timer = Stopwatch.StartNew();
            var started = false;
            OperationOutcome outcome;
            try
            {
                outcome = await operations.RunAsync(device.Id, async token =>
                {
                    using var slot = new BatchExecutionSlot(operations, maxConcurrency);
                    try
                    {
                        await slot.ResumeAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return new OperationOutcome(OperationStatus.Skipped, "命令尚未发送。");
                    }
                    started = true;
                    return await execute(device, slot, token).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (DeviceCommandInterruptedException error)
            {
                outcome = new(OperationStatus.Unknown, error.Message);
            }
            catch (OperationCanceledException)
            {
                outcome = started ? new(OperationStatus.Unknown, "运行动作时已取消，请核实设备状态。")
                    : new(OperationStatus.Skipped, "命令尚未发送。");
            }
            catch (Exception error)
            {
                outcome = new(OperationStatus.Failed, error.Message);
            }
            var result = new OperationResult(device.Id, device.Name, outcome.Status, outcome.Output, outcome.ExitCode, timer.Elapsed);
            database.SaveResult(batchId, result);
            report?.Invoke(result);
            return result;
        }
    }
}

internal sealed class BatchExecutionSlot(DeviceOperationQueue operations, int maxConcurrency) : IDisposable
{
    private IDisposable? _active;

    public void Suspend() => Interlocked.Exchange(ref _active, null)?.Dispose();

    public async Task ResumeAsync(CancellationToken cancellationToken)
    {
        if (_active == null)
            _active = await operations.AcquireBatchSlotAsync(maxConcurrency, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => Suspend();
}
