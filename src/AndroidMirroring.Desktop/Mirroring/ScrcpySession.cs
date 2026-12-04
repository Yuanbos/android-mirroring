using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AndroidMirroring.Desktop.Mirroring;

namespace AndroidMirroring.Desktop;

internal sealed class ScrcpySession : IAsyncDisposable
{
    private const int DetailSessionIdStart = 1 << 30;
    private static long _nextStreamEpoch;
    private readonly AdbClient _adb;
    private readonly DeviceLink _link;
    private readonly RecordingProfile _profile;
    private readonly bool _controlEnabled;
    private readonly int _sessionId;
    private long _streamEpoch;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _controlWriter = new(1, 1);
    private readonly MediaDecoder _decoder;
    private TcpClient? _video;
    private TcpClient? _control;
    private Process? _server;
    private int _forwardedPort;
    private bool _uploadAttempted;
    private Task? _videoLoop;
    private Task? _controlLoop;

    private string RemoteServer => $"/data/local/tmp/androidmirroring-{_sessionId:x8}.jar";
    internal DeviceLink Link => _link;
    internal int SessionId => _sessionId;
    internal long VideoPacketsReceived => _decoder.VideoPacketsReceived;
    internal long DecodedHardwareFrames => _decoder.DecodedHardwareFrames;
    internal long DecodedSoftwareFrames => _decoder.DecodedSoftwareFrames;

    internal ScrcpySession(AdbClient adb, DeviceLink link, RecordingProfile profile, bool controlEnabled = true)
    {
        _adb = adb;
        _link = link;
        _profile = profile;
        _controlEnabled = controlEnabled;
        // 两类会话可在同一台手机并存，使用不同的转发标识和临时文件。
        _sessionId = controlEnabled
            ? RandomNumberGenerator.GetInt32(1, DetailSessionIdStart)
            : RandomNumberGenerator.GetInt32(DetailSessionIdStart, int.MaxValue);
        _decoder = new MediaDecoder(profile.EnableHardwareDecoding);
    }

    internal async Task OpenAsync(CancellationToken cancellationToken)
    {
        var jar = FindServer();
        using (var source = File.OpenRead(jar))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            if (hash != ScrcpyProtocol.ServerHash)
                throw new InvalidDataException("scrcpy-server 校验不通过。请使用锁定版本的官方文件。");
        }

        // 换机时让已经发出的 ADB 写入先返回，才能取得转发端口并在释放时清理。
        using var adbSetupDeadline = _controlEnabled ? null : new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var adbSetupToken = adbSetupDeadline?.Token ?? cancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        _uploadAttempted = true;
        var push = await _adb.RunForDeviceAsync(_link, ["push", jar, RemoteServer], adbSetupToken).ConfigureAwait(false);
        if (push.ExitCode != 0)
            throw new InvalidOperationException(AdbClient.DescribeError(push, "无法上传投屏组件。"));
        cancellationToken.ThrowIfCancellationRequested();
        _forwardedPort = await _adb.ForwardAsync(_link, $"scrcpy_{_sessionId:x8}", adbSetupToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        _server = _adb.StartDeviceProcess(_link,
        [
            "shell", $"CLASSPATH={RemoteServer}", "app_process", "/", "com.genymobile.scrcpy.Server",
            ScrcpyProtocol.Version, $"scid={_sessionId:x8}", "tunnel_forward=true", "cleanup=false",
            "audio=false", _controlEnabled ? "control=true" : "control=false", "video_codec=h264", "power_on=false", "clipboard_autosync=false",
            "send_device_meta=false", "log_level=warn", $"max_size={_profile.MaxSize}",
            $"max_fps={_profile.MaxFps.ToString(CultureInfo.InvariantCulture)}", $"video_bit_rate={_profile.BitRate}"
        ]);
        _server.OutputDataReceived += static (_, _) => { };
        _server.ErrorDataReceived += static (_, _) => { };
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            _video = await ConnectVideoAsync(startup.Token).ConfigureAwait(false);
            if (_controlEnabled)
            {
                _control = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await _control.ConnectAsync(IPAddress.Loopback, _forwardedPort, startup.Token).ConfigureAwait(false);
            }
            var codec = new byte[4];
            await _video.GetStream().ReadExactlyAsync(codec, startup.Token).ConfigureAwait(false);
            if (!codec.AsSpan().SequenceEqual("h264"u8))
                throw new InvalidDataException("手机没有提供可用的 H.264 视频。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("投屏组件启动超时。请检查手机 ADB 和视频编码能力。");
        }
    }

    internal void StartReceiving(Action<DeviceFrame> onFrame, Action<Exception> onError)
    {
        _videoLoop = Task.Run(() => ReceiveVideoAsync(onFrame, onError));
        if (_control is not null)
            _controlLoop = Task.Run(DrainControlAsync);
    }

    internal async Task<bool> SendAsync(byte[] message, CancellationToken cancellationToken,
        long? expectedStreamEpoch = null, CancellationToken? beforeWriteCancellation = null)
    {
        await _controlWriter.WaitAsync(beforeWriteCancellation ?? cancellationToken).ConfigureAwait(false);
        try
        {
            if (expectedStreamEpoch is { } epoch && Volatile.Read(ref _streamEpoch) != epoch)
                return false;
            var client = _control ?? throw new InvalidOperationException("设备没有活动的控制连接。");
            var stream = client.GetStream();
            beforeWriteCancellation?.ThrowIfCancellationRequested();
            try
            {
                // 模式只在写入前取消。写入开始后，按下和抬起使用同一次发送。
                await stream.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception error) when (beforeWriteCancellation.HasValue &&
                error is (IOException or SocketException or OperationCanceledException or ObjectDisposedException))
            {
                throw new DeviceCommandInterruptedException("触控发送已开始，手机端结果须核实。", error);
            }
        }
        finally
        {
            _controlWriter.Release();
        }
    }

    private async Task<TcpClient> ConnectVideoAsync(CancellationToken cancellationToken)
    {
        var dummy = new byte[1];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_server?.HasExited == true)
                throw new InvalidOperationException("手机投屏组件提前退出。请确认机型与 ADB 授权。");
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, _forwardedPort, cancellationToken).ConfigureAwait(false);
                await client.GetStream().ReadExactlyAsync(dummy, cancellationToken).ConfigureAwait(false);
                if (dummy[0] != 0)
                    throw new InvalidDataException("ADB 视频通道握手无效。");
                return client;
            }
            catch (Exception failure) when (failure is SocketException or IOException)
            {
                client.Dispose();
                await Task.Delay(120, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    private async Task ReceiveVideoAsync(Action<DeviceFrame> onFrame, Action<Exception> onError)
    {
        using var firstFrameDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        firstFrameDeadline.CancelAfter(TimeSpan.FromSeconds(12));
        var readToken = firstFrameDeadline.Token;
        bool hasVideoPacket = false;
        bool hasFrame = false;
        try
        {
            var stream = _video!.GetStream();
            var header = new byte[12];
            long streamEpoch = 0;
            while (!_lifetime.IsCancellationRequested)
            {
                readToken.ThrowIfCancellationRequested();
                await stream.ReadExactlyAsync(header, readToken).ConfigureAwait(false);
                var info = ScrcpyProtocol.ParseHeader(header);
                if (info.IsSession)
                {
                    streamEpoch = Interlocked.Increment(ref _nextStreamEpoch);
                    Interlocked.Exchange(ref _streamEpoch, streamEpoch);
                    continue;
                }
                if (streamEpoch == 0)
                    throw new InvalidDataException("视频流缺少会话信息。");
                var packet = ArrayPool<byte>.Shared.Rent(info.Length);
                try
                {
                    await stream.ReadExactlyAsync(packet.AsMemory(0, info.Length), readToken).ConfigureAwait(false);
                    hasVideoPacket = true;
                    foreach (var frame in _decoder.Decode(packet.AsSpan(0, info.Length), info.PtsUs, info.Flags))
                    {
                        if (!hasFrame)
                        {
                            readToken.ThrowIfCancellationRequested();
                            // 首帧后静止画面可能长时间没有新帧，只保留会话停止信号。
                            firstFrameDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                            readToken = _lifetime.Token;
                            hasFrame = true;
                        }
                        frame.StreamEpoch = streamEpoch;
                        onFrame(frame);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(packet);
                }
            }
        }
        catch (OperationCanceledException error) when (!hasFrame && firstFrameDeadline.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            onError(new TimeoutException(hasVideoPacket
                ? "收到视频数据，但解码首帧超时。请唤醒手机，或关闭硬件解码后重连。"
                : "等待视频首帧超时。请检查 ADB 连接、唤醒手机后重连。", error));
        }
        catch (Exception error)
        {
            if (!_lifetime.IsCancellationRequested)
                onError(error is EndOfStreamException ? new IOException("投屏连接已断开。", error) : error);
        }
    }

    private async Task DrainControlAsync()
    {
        try
        {
            var buffer = new byte[4096];
            var stream = _control!.GetStream();
            while (await stream.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false) > 0)
            {
                // 当前版本不自动同步手机剪贴板。
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // 视频和控制通道分别关闭。
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _video?.Dispose();
        _control?.Dispose();
        if (_server is not null)
            AdbClient.StopProcess(_server);
        if (_videoLoop is not null)
            await _videoLoop.ConfigureAwait(false);
        if (_controlLoop is not null)
            await _controlLoop.ConfigureAwait(false);
        _server?.Dispose();
        _decoder.Dispose();
        _lifetime.Dispose();

        if (_forwardedPort != 0)
            await _adb.RemoveForwardAsync(_link, _forwardedPort).ConfigureAwait(false);
        if (_uploadAttempted)
        {
            try
            {
                await _adb.RunAsync(["-s", _link.AdbSerial, "shell", "rm", "-f", RemoteServer],
                    CancellationToken.None, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is DeviceCommandInterruptedException or InvalidOperationException)
            {
                // 断线时手机端临时文件将在下次连接时与新的会话分开。
            }
        }
    }

    private static string FindServer()
    {
        var jar = Environment.GetEnvironmentVariable("ANDROID_MIRRORING_SCRCPY_SERVER");
        if (string.IsNullOrWhiteSpace(jar))
            jar = Path.Combine(AppContext.BaseDirectory, $"scrcpy-server-v{ScrcpyProtocol.Version}.jar");
        return File.Exists(jar) ? Path.GetFullPath(jar) :
            throw new FileNotFoundException($"缺少官方 scrcpy-server v{ScrcpyProtocol.Version}。请使用发布包或配置组件路径。");
    }
}
