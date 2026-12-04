using System.Collections.Concurrent;

namespace AndroidMirroring.Desktop;

public sealed class DeviceOperationQueue(LocalDatabase database)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _devices = new();
    private readonly object _batchGate = new();
    private TaskCompletionSource _batchChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _batchActive;

    internal async Task<IDisposable> AcquireBatchSlotAsync(int maxConcurrency, CancellationToken cancellationToken)
    {
        int limit = Math.Clamp(maxConcurrency, 1, 50);
        while (true)
        {
            Task wait;
            lock (_batchGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_batchActive < limit)
                {
                    _batchActive++;
                    return new BatchSlot(this);
                }
                wait = _batchChanged.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ReleaseBatchSlot()
    {
        lock (_batchGate)
        {
            _batchActive--;
            var changed = _batchChanged;
            _batchChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.SetResult();
        }
    }

    public bool HasPending(string deviceId) => database.HasPendingOperation(deviceId);

    public void AcknowledgePending(string deviceId)
    {
        using var ownership = TryAcquire(deviceId, allowPending: true);
        if (ownership is null)
            throw new InvalidOperationException("该设备仍在操作中。");
        database.CompleteOperation(deviceId);
    }

    public IDisposable? TryAcquire(string deviceId) => TryAcquire(deviceId, allowPending: false);

    internal IDisposable? TryAcquire(string deviceId, bool allowPending)
    {
        var gate = _devices.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0))
            return null;
        try
        {
            if (allowPending || !HasPending(deviceId))
                return new Ownership(gate);
        }
        catch
        {
            gate.Release();
            throw;
        }
        gate.Release();
        return null;
    }

    public async Task<T> RunAsync<T>(string deviceId, Func<CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
    {
        var gate = _devices.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!database.BeginOperation(deviceId))
                throw new InvalidOperationException("此设备还有待核实操作，请先核对结果。");

            try
            {
                var result = await execute(cancellationToken).ConfigureAwait(false);
                if (result is not OperationOutcome { Status: OperationStatus.Unknown })
                    database.CompleteOperation(deviceId);
                return result;
            }
            catch (Exception error) when (error is not (DeviceCommandInterruptedException or OperationCanceledException))
            {
                database.CompleteOperation(deviceId);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed class Ownership(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private sealed class BatchSlot(DeviceOperationQueue queue) : IDisposable
    {
        private DeviceOperationQueue? _queue = queue;
        public void Dispose() => Interlocked.Exchange(ref _queue, null)?.ReleaseBatchSlot();
    }
}
