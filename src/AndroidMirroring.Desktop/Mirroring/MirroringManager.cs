using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using AndroidMirroring.Desktop.Mirroring;

namespace AndroidMirroring.Desktop;

public sealed class MirroringManager(AdbClient adb) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Slot> _slots = new();
    private readonly SemaphoreSlim _detailGate = new(1, 1);
    private readonly CancellationTokenSource _detailStop = new();

    public bool IsDecoderAvailable => MediaDecoder.IsAvailable;
    public event Action<string, DeviceFrame>? FrameReceived;
    public event Action<string, MirroringStatus>? StateChanged;

    internal PreviewCounters? ReadPreviewCounters(string deviceId)
    {
        if (!_slots.TryGetValue(deviceId, out var slot) || Volatile.Read(ref slot.Session) is not { } session)
            return null;
        return new(session.SessionId, session.VideoPacketsReceived, session.DecodedHardwareFrames, session.DecodedSoftwareFrames);
    }

    public async Task StartAsync(DeviceEntry device, DeviceLink link, RecordingProfile profile, CancellationToken cancellationToken)
    {
        ValidateProfile(profile);

        var slot = _slots.GetOrAdd(device.Id, static _ => new Slot());
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slot.Session is { } previous)
            {
                slot.Session = null;
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            StateChanged?.Invoke(device.Id, new(MirroringState.Connecting, "正在建立投屏，等待手机画面。"));
            ScrcpySession? session = null;
            try
            {
                session = new ScrcpySession(adb, link, profile);
                await session.OpenAsync(cancellationToken).ConfigureAwait(false);
                slot.Session = session;
                var announced = false;
                session.StartReceiving(frame =>
                {
                    if (!announced)
                    {
                        announced = true;
                        StateChanged?.Invoke(device.Id, new(MirroringState.Connected));
                    }
                    FrameReceived?.Invoke(device.Id, frame);
                }, error => StateChanged?.Invoke(device.Id, new(MirroringState.Error, error.Message)));
            }
            catch (Exception error)
            {
                if (session is not null)
                    await session.DisposeAsync().ConfigureAwait(false);
                StateChanged?.Invoke(device.Id, new(error is OperationCanceledException
                    ? MirroringState.Disconnected : MirroringState.Error, error.Message));
                throw;
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public async Task StopAsync(string deviceId)
    {
        if (_slots.TryGetValue(deviceId, out var slot))
        {
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (slot.Session is { } session)
                {
                    slot.Session = null;
                    await session.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        StateChanged?.Invoke(deviceId, new(MirroringState.Disconnected));
    }

    public Task SendTouchAsync(string deviceId, MouseAction action, int x, int y, int width, int height,
        CancellationToken cancellationToken, long? expectedStreamEpoch = null) =>
        SendAsync(deviceId, ScrcpyProtocol.Touch(action, x, y, width, height), cancellationToken, expectedStreamEpoch);

    internal Task<bool> SendTapAsync(string deviceId, int x, int y, int width, int height, long streamEpoch,
        CancellationToken beforeWriteCancellation, CancellationToken cancellationToken) =>
        SendAsync(deviceId, [.. ScrcpyProtocol.Touch(MouseAction.Down, x, y, width, height),
            .. ScrcpyProtocol.Touch(MouseAction.Up, x, y, width, height)], cancellationToken, streamEpoch, beforeWriteCancellation);

    public Task SendPinchAsync(string deviceId, MouseAction action, int x, int y, int width, int height,
        CancellationToken cancellationToken, long? expectedStreamEpoch = null) =>
        SendAsync(deviceId, [.. ScrcpyProtocol.Touch(action, x, y, width, height),
            .. ScrcpyProtocol.Touch(action, width - 1 - x, height - 1 - y, width, height, -3)], cancellationToken, expectedStreamEpoch);

    public Task SendKeyAsync(string deviceId, int keyCode, CancellationToken cancellationToken) =>
        SendAsync(deviceId, ScrcpyProtocol.Key(keyCode), cancellationToken);

    public Task SendTextAsync(string deviceId, string text, CancellationToken cancellationToken) =>
        SendAsync(deviceId, ScrcpyProtocol.Paste(text), cancellationToken);

    /// <summary>设置实体屏幕电源。完成仅表示指令已写入，手机不会返回执行结果。</summary>
    public Task SetDisplayPowerAsync(string deviceId, bool on, CancellationToken cancellationToken) =>
        SendAsync(deviceId, ScrcpyProtocol.DisplayPower(on), cancellationToken);

    /// <summary>展开或收起通知栏。完成仅表示指令已写入，手机不会返回执行结果。</summary>
    public Task SetNotificationPanelAsync(string deviceId, bool expanded, CancellationToken cancellationToken) =>
        SendAsync(deviceId, ScrcpyProtocol.NotificationPanel(expanded), cancellationToken);

    public Task RotateAsync(string deviceId, CancellationToken cancellationToken) =>
        SendAsync(deviceId, [11], cancellationToken);

    private async Task<bool> SendAsync(string deviceId, byte[] message, CancellationToken cancellationToken,
        long? expectedStreamEpoch = null, CancellationToken? beforeWriteCancellation = null)
    {
        if (!_slots.TryGetValue(deviceId, out var slot))
            throw new InvalidOperationException("请先投屏该设备。");
        await slot.Gate.WaitAsync(beforeWriteCancellation ?? cancellationToken).ConfigureAwait(false);
        try
        {
            if (slot.Session is not { } session)
                throw new InvalidOperationException("请先投屏该设备。");
            return await session.SendAsync(message, cancellationToken, expectedStreamEpoch, beforeWriteCancellation).ConfigureAwait(false);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>接收单路只读高清画面，取消或失败时释放会话后结束。</summary>
    public async Task RunDetailAsync(DeviceLink link, RecordingProfile profile, Action<DeviceFrame> onFrame,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        ValidateProfile(profile);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _detailStop.Token);
        await _detailGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            await using var session = new ScrcpySession(adb, link, profile, controlEnabled: false);
            await session.OpenAsync(lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.StartReceiving(frame =>
            {
                if (!lifetime.IsCancellationRequested)
                    onFrame(frame);
            }, error => failed.TrySetResult(error));
            ExceptionDispatchInfo.Throw(await failed.Task.WaitAsync(lifetime.Token).ConfigureAwait(false));
        }
        catch (DeviceCommandInterruptedException) when (lifetime.IsCancellationRequested)
        {
            lifetime.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            _detailGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _detailStop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_slots.Keys.Select(StopAsync).Append(WaitForDetailStopAsync())).ConfigureAwait(false);
    }

    private async Task WaitForDetailStopAsync()
    {
        await _detailGate.WaitAsync().ConfigureAwait(false);
        _detailGate.Release();
    }

    private static void ValidateProfile(RecordingProfile profile)
    {
        if (profile.MaxSize is < 256 or > 4096 || profile.MaxFps is < 1 or > 120 ||
            profile.BitRate is < 50_000 or > 50_000_000)
            throw new ArgumentException("投屏画质参数超出支持范围。");
    }

    private sealed class Slot
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal ScrcpySession? Session;
    }
}

internal readonly record struct PreviewCounters(int SessionId, long Packets, long HardwareFrames, long SoftwareFrames);
