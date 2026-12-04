using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using AndroidMirroring.Desktop;
using AndroidMirroring.Desktop.Mirroring;

internal static class ReplayStress
{
    private const int PreviewWidth = 160;
    private const int PreviewHeight = 360;
    private const int PreviewFps = 5;
    private const int DetailWidth = 864;
    private const int DetailHeight = 1920;
    private const int DetailFps = 30;
    private const long MemoryGuard = 12L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions ReportOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task RunAsync(string[] arguments, string directory)
    {
        if (arguments.Length is < 2 or > 4)
            throw new ArgumentException("用法：--replay-stress <ffmpeg.exe> <结果.json> [每阶段秒数=30] [路数=50,100,200,300]");

        int seconds = arguments.Length >= 3 ? int.Parse(arguments[2], CultureInfo.InvariantCulture) : 30;
        int[] stages = arguments.Length == 4
            ? arguments[3].Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray()
            : [50, 100, 200, 300];
        if (seconds is < 1 or > 60 || stages.Any(count => count is < 1 or > 300))
            throw new ArgumentException("每阶段应在 1 到 60 秒之间，路数应在 1 到 300 之间。");
        using var exclusive = new Semaphore(1, 1, @"Local\AndroidMirroring.ReplayStress");
        if (!exclusive.WaitOne(0))
            throw new InvalidOperationException("已有本机重放压力测试正在运行。");

        try
        {
            await RunExclusiveAsync(arguments[0], arguments[1], directory, stages, seconds);
        }
        finally
        {
            exclusive.Release();
        }
    }

    private static async Task RunExclusiveAsync(string ffmpegPath, string reportPath, string directory, int[] stages, int seconds)
    {
        Directory.CreateDirectory(directory);
        ffmpegPath = Path.GetFullPath(ffmpegPath);
        reportPath = Path.GetFullPath(reportPath);
        if (!MediaDecoder.IsAvailable)
            throw new InvalidOperationException("媒体库不可用，请先设置 ANDROID_MIRRORING_MEDIA 为包含 FFmpeg 依赖的原生模块目录。");
        Console.WriteLine($"重放 PID {Environment.ProcessId}，结果文件 {reportPath}");
        bool previewHardware = Environment.GetEnvironmentVariable("ANDROID_MIRRORING_REPLAY_PREVIEW_SOFTWARE") switch
        {
            "0" => true,
            "1" => false,
            _ => RecordingProfile.DensePreview.EnableHardwareDecoding
        };
        ThreadPool.GetMinThreads(out int minimumWorkers, out _);
        var preview = await GenerateClipAsync(ffmpegPath, Path.Combine(directory, "preview.h264"), PreviewWidth, PreviewHeight, PreviewFps, "250k");
        var detail = await GenerateClipAsync(ffmpegPath, Path.Combine(directory, "detail.h264"), DetailWidth, DetailHeight, DetailFps, "4M");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                try
                {
                    LoadUiResources(app);
                    var reports = new List<StageReport>();
                    foreach (int count in stages)
                    {
                        var report = await RunStageAsync(directory, count, seconds, preview, detail, previewHardware);
                        reports.Add(report);
                        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
                        {
                            LogicalProcessors = Environment.ProcessorCount,
                            MinimumWorkerThreads = minimumWorkers,
                            Preview = $"{PreviewWidth}x{PreviewHeight}@{PreviewFps}",
                            PreviewHardware = previewHardware,
                            Detail = $"{DetailWidth}x{DetailHeight}@{DetailFps}",
                            Source = "本机 H.264 重放，真实 WPF 界面与 WriteableBitmap，未使用手机、网络或 ADB",
                            Stages = reports
                        }, ReportOptions));
                        Console.WriteLine($"{count} 路，{report.Seconds:F2}s，{report.Previewed}/{count} 路显示，" +
                            $"P05 {report.P05DisplayedFps:F2} FPS，高清 {report.SuccessfulDetailSwitches}/{report.DetailSelections}。");
                        if (report.ProtectionTriggered)
                            break;
                        await Task.Delay(750);
                    }
                    completion.SetResult();
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
                finally
                {
                    app.Shutdown();
                    dispatcher.InvokeShutdown();
                }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task;
    }

    private static void LoadUiResources(Application app)
    {
        const string relativeProjectPath = "src/AndroidMirroring.Desktop/App.xaml";
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null && !File.Exists(Path.Combine(current.FullName, relativeProjectPath)))
            current = current.Parent;
        if (current == null)
            throw new FileNotFoundException("请从源码目录构建并运行重放测试。");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var resources = XDocument.Load(Path.Combine(current.FullName, relativeProjectPath)).Root!.Element(presentation + "Application.Resources")!;
        var dictionary = new XElement(presentation + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", xaml.NamespaceName), resources.Elements());
        app.Resources.MergedDictionaries.Add((ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString()));
    }

    private static async Task<StageReport> RunStageAsync(string directory, int count, int seconds, Clip preview, Clip detail, bool previewHardware)
    {
        Console.WriteLine($"开始 {count} 路重放，目标 {seconds} 秒");
        await using var services = new ApplicationServices(Path.Combine(directory, $"stage-{count}"),
            adbPath: Path.Combine(directory, "test-does-not-start-adb.exe"));
        services.Database.SaveSettings(new AppSettings
        {
            AutoReconnect = false, PreviewMaxSize = PreviewHeight, PreviewMaxFps = PreviewFps, PreviewBitRate = 250_000,
            HighDefinitionMaxSize = DetailHeight, HighDefinitionMaxFps = DetailFps, HighDefinitionBitRate = 4_000_000
        });
        for (int index = 1; index <= count; index++)
            services.Database.SaveDevice(new DeviceEntry($"replay-{index:D3}", $"测试 {index:D3}", "本机重放", $"usb:replay-{index:D3}", null));
        using var detailGate = new SemaphoreSlim(1);
        var detailCounters = new StreamCounters();
        long detailEpoch = 9_000;
        var viewModel = new MainWindowViewModel(services, async (_, profile, frame, cancellationToken) =>
        {
            await detailGate.WaitAsync(cancellationToken);
            try
            {
                await PlayAsync(detail, profile.MaxFps, Interlocked.Increment(ref detailEpoch), frame, detailCounters,
                    profile.EnableHardwareDecoding, cancellationToken);
            }
            finally
            {
                detailGate.Release();
            }
        });
        viewModel.ApplyDensePreviewPreset();
        await viewModel.SaveSettingsAsync();
        var savedSettings = services.Database.LoadSettings();
        if (savedSettings.GetPreviewProfile() != RecordingProfile.DensePreview || !savedSettings.EnableHardwareDecoding)
        {
            viewModel.Close();
            throw new InvalidOperationException("密集预览的已保存配置与生产预设不一致。");
        }
        var tiles = viewModel.Tiles.Where(tile => tile.HasDevice).ToArray();
        if (tiles.Length != count)
            throw new InvalidOperationException($"设备墙仅产生 {tiles.Length} 个实际卡片，期望 {count} 个。");
        foreach (var tile in tiles)
        {
            tile.SetLink(new DeviceLink(tile.Device!.WiredEndpoint!, ConnectionKind.Wired));
            tile.SetStatus(new MirroringStatus(MirroringState.Connected));
        }
        var window = new MainWindow(services, viewModel)
        {
            Width = 1920, Height = 1080, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -12000, Top = -12000, ShowActivated = false, ShowInTaskbar = false
        };
        // 此处只布置生产界面，不进入真实设备连接的 Loaded 阶段。
        typeof(MainWindow).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        using var stop = new CancellationTokenSource();
        using var process = Process.GetCurrentProcess();
        using var gpu = new GpuCounters();
        var gateClock = Stopwatch.StartNew();
        var counters = Enumerable.Range(0, count).Select(_ => new StreamCounters()).ToArray();
        var streams = new Task[count];
        var samples = new List<StageSample>();
        var switches = new List<double>();
        int missedSwitches = 0;
        bool protectedStop = false;
        try
        {
            window.Show();
            window.UpdateLayout();
            for (int index = 0; index < count; index++)
            {
                int stream = index;
                string id = tiles[stream].Device!.Id;
                streams[stream] = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(stream * 7 % 500, stop.Token);
                        await PlayAsync(preview, PreviewFps, stream + 1, frame => viewModel.ReceiveFrame(id, frame),
                            counters[stream], previewHardware, stop.Token);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                    }
                });
            }

            viewModel.SetDetailPreviewVisible(true);
            while (tiles.Any(tile => tile.Preview == null) && gateClock.Elapsed < TimeSpan.FromSeconds(8))
                await Task.Delay(100);
            await viewModel.SelectTileAsync(tiles[0], false);
            await Task.Delay(2_000);
            var startDisplayed = tiles.Select(tile => tile.DisplayedFrames).ToArray();
            var observedDisplayed = (long[])startDisplayed.Clone();
            var lastDisplay = new double[count];
            var displayGaps = new double[count];
            long startPackets = counters.Sum(counter => counter.Packets);
            long startHardware = counters.Sum(counter => counter.HardwareFrames);
            long startSoftware = counters.Sum(counter => counter.SoftwareFrames);
            var initialTimings = counters.Select(counter => counter.ReadTiming()).ToArray();
            var startCpu = process.TotalProcessorTime;
            var startBytes = GC.GetTotalAllocatedBytes();
            var timer = Stopwatch.StartNew();
            var sampleAt = TimeSpan.Zero;
            var switchAfter = TimeSpan.FromSeconds(1);
            var switchAt = TimeSpan.Zero;
            var duration = TimeSpan.FromSeconds(seconds);
            var detailDeadline = TimeSpan.FromSeconds(3);
            DeviceTile? switching = null;
            int selections = 0;
            while (timer.Elapsed < duration)
            {
                await Task.Delay(35);
                var elapsed = timer.Elapsed;
                for (int index = 0; index < count; index++)
                {
                    displayGaps[index] = Math.Max(displayGaps[index], elapsed.TotalSeconds - lastDisplay[index]);
                    if (tiles[index].DisplayedFrames == observedDisplayed[index])
                        continue;
                    observedDisplayed[index] = tiles[index].DisplayedFrames;
                    lastDisplay[index] = elapsed.TotalSeconds;
                }
                if (elapsed >= sampleAt)
                {
                    process.Refresh();
                    var osGpu = gpu.Read();
                    samples.Add(new(elapsed.TotalSeconds,
                        (process.TotalProcessorTime - startCpu).TotalSeconds / elapsed.TotalSeconds / Environment.ProcessorCount * 100,
                        process.WorkingSet64, process.PrivateMemorySize64, osGpu.Decode, osGpu.Copy, osGpu.ThreeD, osGpu.Memory,
                        ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, ThreadPool.CompletedWorkItemCount));
                    if (process.PrivateMemorySize64 > MemoryGuard)
                    {
                        protectedStop = true;
                        break;
                    }
                    sampleAt = elapsed.Add(TimeSpan.FromSeconds(1));
                }
                if (switching != null)
                {
                    if (viewModel.ActiveTile == switching && viewModel.ActiveDisplayPreview is BitmapSource { PixelHeight: DetailHeight })
                    {
                        switches.Add((elapsed - switchAt).TotalMilliseconds);
                        switching = null;
                    }
                    else if (elapsed - switchAt >= detailDeadline)
                    {
                        missedSwitches++;
                        switching = null;
                    }
                }
                if (elapsed >= switchAfter && elapsed + detailDeadline <= duration)
                {
                    switching = tiles[(++selections * 17) % count];
                    switchAt = elapsed;
                    await viewModel.SelectTileAsync(switching, false);
                    switchAfter = switchAt.Add(TimeSpan.FromSeconds(3.2));
                }
            }
            int lostSmallViews = tiles.Where((tile, index) => !tile.IsOnline || tile.StreamEpoch != index + 1 || tile.DisplayedFrames == startDisplayed[index]).Count();
            double measuredSeconds = timer.Elapsed.TotalSeconds;
            var rates = tiles.Select((tile, index) => (tile.DisplayedFrames - startDisplayed[index]) / measuredSeconds).Order().ToArray();
            int visible = tiles.Count(tile => tile.Preview != null);
            return new StageReport(count, Math.Round(measuredSeconds, 2), visible,
                rates[0], Percentile(rates, 0.05), Percentile(rates, 0.5), rates[^1],
                counters.Sum(counter => counter.Packets) - startPackets, counters.Sum(counter => counter.HardwareFrames) - startHardware,
                counters.Sum(counter => counter.SoftwareFrames) - startSoftware, detailCounters.HardwareFrames, detailCounters.SoftwareFrames,
                counters.Count(counter => counter.Error != null), counters.FirstOrDefault(counter => counter.Error != null)?.Error ?? detailCounters.Error,
                selections, switches.Count, missedSwitches + (switching == null ? 0 : 1), switches.Count == 0 ? null : Percentile(switches.Order().ToArray(), 0.95),
                lostSmallViews, displayGaps.Max() * 1_000, (GC.GetTotalAllocatedBytes() - startBytes) / measuredSeconds, protectedStop,
                counters.Select((counter, index) => counter.ReadTiming().Measure(index + 1, initialTimings[index])).ToArray(), samples);
        }
        finally
        {
            stop.Cancel();
            window.Close();
            await Task.WhenAll(streams.Where(task => task != null));
            await detailGate.WaitAsync();
            detailGate.Release();
        }
    }

    private static double Percentile(IReadOnlyList<double> sorted, double percentile) =>
        sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * percentile) - 1, 0, sorted.Count - 1)];

    private static async Task PlayAsync(Clip clip, int fps, long epoch, Action<DeviceFrame> publish, StreamCounters counters,
        bool preferHardware, CancellationToken token)
    {
        try
        {
            using var decoder = new MediaDecoder(preferHardware);
            long period = Stopwatch.Frequency / fps;
            long next = Stopwatch.GetTimestamp();
            for (long index = 0; !token.IsCancellationRequested; index++)
            {
                var packet = clip.Packets[index % clip.Packets.Length];
                long enter = Stopwatch.GetTimestamp();
                var frames = decoder.Decode(clip.Bytes.AsSpan(packet.Position, packet.Length), index * 1_000_000 / fps, packet.Flags);
                counters.TrackDecode(enter, next, Stopwatch.GetTimestamp());
                Interlocked.Increment(ref counters.Packets);
                foreach (var frame in frames)
                {
                    if (frame.IsHardware)
                        Interlocked.Increment(ref counters.HardwareFrames);
                    else
                        Interlocked.Increment(ref counters.SoftwareFrames);
                    frame.StreamEpoch = epoch;
                    if (!token.IsCancellationRequested)
                        publish(frame);
                }
                long now = Stopwatch.GetTimestamp();
                // 过载时降低实际投入量，保留解码顺序，避免积累无界的待解码包。
                long then = next + period;
                next = Math.Max(then, now - period);
                if (next > then)
                    Interlocked.Add(ref counters.PaceCorrectionTicks, next - then);
                if (next > now)
                {
                    await Task.Delay(Stopwatch.GetElapsedTime(now, next), token).ConfigureAwait(false);
                    Interlocked.Increment(ref counters.WaitSamples);
                    Interlocked.Add(ref counters.WaitLateTicks, Math.Max(0, Stopwatch.GetTimestamp() - next));
                }
                else
                    await Task.Yield();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            counters.Error ??= error.Message;
        }
    }

    private static async Task<Clip> GenerateClipAsync(string ffmpeg, string outputPath, int width, int height, int fps, string bitrate)
    {
        await RunProcessAsync(ffmpeg,
            ["-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size={width}x{height}:rate={fps}",
             "-t", "3", "-pix_fmt", "yuv420p", "-c:v", "libx264", "-threads", "2", "-preset", "ultrafast",
             "-tune", "zerolatency", "-bf", "0", "-g", fps.ToString(CultureInfo.InvariantCulture),
             "-x264-params", "repeat-headers=1:scenecut=0", "-b:v", bitrate, "-f", "h264", outputPath]);
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        using var document = JsonDocument.Parse(await RunProcessAsync(ffprobe,
            ["-v", "error", "-show_packets", "-show_entries", "packet=pos,size,flags", "-of", "json", outputPath]));
        var packets = document.RootElement.GetProperty("packets").EnumerateArray().Select(packet => new Packet(
            int.Parse(packet.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture),
            int.Parse(packet.GetProperty("size").GetString()!, CultureInfo.InvariantCulture),
            packet.GetProperty("flags").GetString()!.Contains('K') ? 2u : 0u)).ToArray();
        if (packets.Length < fps || packets[0].Flags == 0)
            throw new InvalidDataException("重放流缺少完整的一秒样本或起始关键帧。");
        return new(await File.ReadAllBytesAsync(outputPath), packets);
    }

    private static async Task<string> RunProcessAsync(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {executable}。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"测试素材工具失败（{process.ExitCode}）：{await error}");
        return await output;
    }

    private sealed class StreamCounters
    {
        public long Packets;
        public long HardwareFrames;
        public long SoftwareFrames;
        public long DecodeTicks;
        public long LateTicks;
        public long WaitSamples;
        public long WaitLateTicks;
        public long PaceCorrectionTicks;
        public string? Error;

        public void TrackDecode(long enter, long due, long exit)
        {
            Interlocked.Add(ref DecodeTicks, exit - enter);
            Interlocked.Add(ref LateTicks, Math.Max(0, enter - due));
        }

        public Timing ReadTiming() => new(Volatile.Read(ref Packets), Volatile.Read(ref DecodeTicks), Volatile.Read(ref LateTicks),
            Volatile.Read(ref WaitSamples), Volatile.Read(ref WaitLateTicks), Volatile.Read(ref PaceCorrectionTicks));
    }

    private readonly record struct Timing(long Packets, long DecodeTicks, long LateTicks, long WaitSamples, long WaitLateTicks, long PaceCorrectionTicks)
    {
        public StreamTiming Measure(int stream, Timing before)
        {
            long packets = Packets - before.Packets;
            long samples = WaitSamples - before.WaitSamples;
            double toMilliseconds = 1_000d / Stopwatch.Frequency;
            return new(stream, packets, samples, packets == 0 ? null : (DecodeTicks - before.DecodeTicks) * toMilliseconds / packets,
                packets == 0 ? null : (LateTicks - before.LateTicks) * toMilliseconds / packets,
                samples == 0 ? null : (WaitLateTicks - before.WaitLateTicks) * toMilliseconds / samples,
                (PaceCorrectionTicks - before.PaceCorrectionTicks) * toMilliseconds);
        }
    }

    private sealed record Clip(byte[] Bytes, Packet[] Packets);
    private readonly record struct Packet(int Position, int Length, uint Flags);
    private sealed record StreamTiming(int Stream, long Packets, long WaitSamples, double? MeanDecodeMilliseconds,
        double? MeanStartLatenessMilliseconds, double? MeanDelayOvershootMilliseconds, double PaceCorrectionMilliseconds);
    private sealed record StageSample(double Seconds, double CpuPercent, long WorkingSetBytes, long PrivateBytes,
        double? GpuDecodePercent, double? GpuCopyPercent, double? Gpu3DPercent, double? GpuDedicatedBytes,
        int WorkerThreads, long PendingWorkItems, long CompletedWorkItems);
    private sealed record StageReport(int Streams, double Seconds, int Previewed, double MinimumDisplayedFps, double P05DisplayedFps,
        double MedianDisplayedFps, double MaximumDisplayedFps, long SubmittedPackets, long HardwareFrames, long SoftwareFrames,
        long DetailHardwareFrames, long DetailSoftwareFrames, int FailedStreams, string? FirstError, int DetailSelections,
        int SuccessfulDetailSwitches, int MissedDetailSwitches, double? P95DetailSwitchMilliseconds, int LostSmallViews, double MaxPreviewGapMilliseconds,
        double AllocatedBytesPerSecond, bool ProtectionTriggered, IReadOnlyList<StreamTiming> Timings, IReadOnlyList<StageSample> Samples);

    private sealed class GpuCounters : IDisposable
    {
        private readonly nint query;
        private readonly nint engines;
        private readonly nint memory;
        private readonly string processPrefix = $"pid_{Environment.ProcessId}_";

        public GpuCounters()
        {
            if (PdhOpenQuery(null, 0, out query) != 0)
                return;
            PdhAddCounter(query, @"\GPU Engine(*)\Utilization Percentage", 0, out engines);
            PdhAddCounter(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out memory);
            PdhCollectQueryData(query);
        }

        public (double? Decode, double? Copy, double? ThreeD, double? Memory) Read()
        {
            if (query == 0 || PdhCollectQueryData(query) != 0)
                return default;
            var usage = ReadCounter(engines);
            var dedicated = ReadCounter(memory);
            return (Max("engtype_VideoDecode"), Max("engtype_Copy"), Max("engtype_3D"),
                dedicated == null ? null : dedicated.Sum(item => item.Value));

            double? Max(string type) => usage == null || usage.Count == 0 ? null :
                usage.Where(item => item.Name.Contains(type, StringComparison.OrdinalIgnoreCase)).Select(item => item.Value).DefaultIfEmpty(0).Max();
        }

        private List<(string Name, double Value)>? ReadCounter(nint counter)
        {
            if (counter == 0)
                return null;
            const uint format = 0x00000200;
            uint bytes = 0;
            if (PdhGetFormattedCounterArray(counter, format, ref bytes, out _, 0) != unchecked((int)0x800007D2) || bytes == 0)
                return null;
            nint buffer = Marshal.AllocHGlobal(checked((int)bytes));
            try
            {
                if (PdhGetFormattedCounterArray(counter, format, ref bytes, out uint count, buffer) != 0)
                    return null;
                var result = new List<(string Name, double Value)>();
                int itemSize = Marshal.SizeOf<CounterItem>();
                for (int index = 0; index < count; index++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(buffer + index * itemSize);
                    string? name = Marshal.PtrToStringUni(item.Name);
                    if (item.Status <= 1 && name?.StartsWith(processPrefix, StringComparison.OrdinalIgnoreCase) == true)
                        result.Add((name, item.Value));
                }
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public void Dispose()
        {
            if (query != 0)
                PdhCloseQuery(query);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CounterItem
        {
            public nint Name;
            public uint Status;
            public double Value;
        }

        [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
        private static extern int PdhOpenQuery(string? dataSource, nuint userData, out nint query);

        [DllImport("pdh.dll", EntryPoint = "PdhAddCounterW", CharSet = CharSet.Unicode)]
        private static extern int PdhAddCounter(nint query, string path, nuint userData, out nint counter);

        [DllImport("pdh.dll")]
        private static extern int PdhCollectQueryData(nint query);

        [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
        private static extern int PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize, out uint itemCount, nint buffer);

        [DllImport("pdh.dll")]
        private static extern int PdhCloseQuery(nint query);
    }
}
