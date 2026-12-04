using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows;

namespace AndroidMirroring.Desktop;

public partial class App : Application
{
    private const string RestartAfterReset = "--restart-after-data-reset";
    private const string ResetMarker = "data-reset.pending";
    private ApplicationServices? _services;
    private Mutex? _instance;
    private ProcessStartInfo? _resetRestart;
    private bool _closing;
    private bool _shutdownReady;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (WireGuardService.StartElevatedOperation(e.Args) is { } wireGuardOperation)
        {
            Shutdown(await wireGuardOperation);
            return;
        }
        if (e.Args is [RestartAfterReset, var previousId] &&
            int.TryParse(previousId, NumberStyles.None, CultureInfo.InvariantCulture, out int processId) &&
            processId > 0 && processId != Environment.ProcessId)
        {
            try
            {
                using var previous = Process.GetProcessById(processId);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await previous.WaitForExitAsync(deadline.Token);
            }
            catch (ArgumentException) { }
            catch (Exception error)
            {
                MessageBox.Show($"无法等待旧窗口退出。{error.Message}", "同屏控制台", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
        }

        var instance = new Mutex(false, @"Local\AndroidMirroring.Desktop");
        bool acquired;
        try
        {
            acquired = instance.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }
        if (!acquired)
        {
            instance.Dispose();
            MessageBox.Show("同屏控制台已在运行。", "同屏控制台", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _instance = instance;

        try
        {
            var directory = ApplicationServices.DefaultDataDirectory;
            var marker = Path.Combine(directory, ResetMarker);
            bool reset = File.Exists(marker);
            if (reset)
            {
                ApplicationServices.RequireLocalDataDirectory(directory);
                if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("初始化标记是链接，无法初始化。");
                await Task.Run(() => ApplicationServices.ResetLocalData(directory));
                File.Delete(marker);
            }
            _services = new ApplicationServices();
            var window = new MainWindow(_services);
            if (reset && window.DataContext is MainWindowViewModel model)
                model.StatusMessage = "本地数据已初始化。";
            MainWindow = window;
            window.Closing += MainWindowClosing;
            window.Show();
            _ = _services.Api.StartConfiguredAsync();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "同屏控制台启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            await FinishShutdownAsync(1, MainWindow as MainWindow);
        }
    }

    internal void RequestDataReset()
    {
        if (_closing || _services is not { } services || MainWindow is not MainWindow window)
            throw new InvalidOperationException("同屏控制台正在退出。");
        if (window.DataContext is MainWindowViewModel { IsRunning: true })
            throw new InvalidOperationException("桌面任务正在执行，请等待完成后重试。");

        ApplicationServices.RequireLocalDataDirectory(services.Database.DataDirectory);
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法找到同屏控制台程序。");
        var restart = new ProcessStartInfo { FileName = executable, UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            restart.ArgumentList.Add(typeof(App).Assembly.Location);
        restart.ArgumentList.Add(RestartAfterReset);
        restart.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        services.Api.PrepareDataReset();
        _resetRestart = restart;
        window.Close();
    }

    private async void MainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_shutdownReady)
            return;

        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        var window = (MainWindow)sender!;
        window.IsEnabled = false;
        window.Title = _resetRestart == null ? "同屏控制台 · 正在退出…" : "同屏控制台 · 正在初始化…";

        // 先退出 Closing 回调，清理期间保持 Dispatcher 可以处理异步续体。
        await Task.Yield();
        await FinishShutdownAsync(0, window);
    }

    private async Task FinishShutdownAsync(int exitCode, MainWindow? window)
    {
        try
        {
            try
            {
                window?.PrepareForShutdown();
            }
            finally
            {
                if (_services != null)
                    await _services.DisposeAsync();
            }
        }
        catch (Exception error)
        {
            Trace.TraceError("同屏控制台退出清理失败：{0}", error);
            if (_resetRestart != null)
                MessageBox.Show("同屏控制台未能安全停止，本地数据初始化未开始。", "初始化数据",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            exitCode = 1;
        }

        if (exitCode == 0 && _resetRestart != null && _services != null)
        {
            bool marked = false;
            try
            {
                // 初始化由重启后的进程执行，确保旧进程已释放数据库且后台任务已退出。
                var directory = _services.Database.DataDirectory;
                ApplicationServices.RequireLocalDataDirectory(directory);
                using (File.Open(Path.Combine(directory, ResetMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                marked = true;
                using var restart = Process.Start(_resetRestart) ?? throw new InvalidOperationException("重启进程未启动。");
            }
            catch (Exception error)
            {
                MessageBox.Show(marked ? $"初始化已确认，重新打开同屏控制台后会继续。{error.Message}"
                    : $"本地数据初始化未开始。{error.Message}", "初始化数据", MessageBoxButton.OK, MessageBoxImage.Error);
                exitCode = 1;
            }
        }

        _shutdownReady = true;
        Shutdown(exitCode);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_instance != null)
        {
            _instance.ReleaseMutex();
            _instance.Dispose();
        }
        base.OnExit(e);
    }
}
