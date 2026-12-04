using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AndroidMirroring.Desktop;

public partial class MainWindow : Window
{
    private const string DeviceTileDragFormat = "AndroidMirroring.DeviceTile";
    private const double DeviceWallMinimumRowHeight = 72;
    private const double DeviceWallScrollEdge = 36;

    public static readonly DependencyProperty FullscreenButtonLabelProperty = DependencyProperty.Register(
        nameof(FullscreenButtonLabel), typeof(string), typeof(MainWindow), new PropertyMetadata("全屏"));

    private readonly ApplicationServices _services;
    private readonly MainWindowViewModel _viewModel;
    private DeviceTile? _previewTile;
    private (WindowStyle Style, WindowState State, GridLength SidebarWidth)? _fullscreenRestore;
    private bool _initialized;
    private bool _shutdownPrepared;
    private bool _adbImportMode;
    private bool _savingAdbImport;
    private string _page = "devices";
    private string _dialog = "";
    private string _adbImportBatchMode = "";
    private string _namePurpose = "";
    private string _selectionPurpose = "";
    private string _runPurpose = "";
    private Func<Task>? _confirmation;
    private IInputElement? _modalReturnFocus;
    private DeviceTile? _deviceDialogTile;
    private DevicePropertySnapshot? _deviceProperties;
    private CancellationTokenSource? _devicePropertiesRequest;
    private Button? _deviceDragOrigin;
    private DeviceTile? _draggedDeviceTile;
    private Point _deviceDragStart;
    private readonly DispatcherTimer _deviceWallScrollTimer;
    private (Point Start, Point PointerDown, string[] PreviousIds, bool Additive)? _deviceWallSelection;
    private bool _deviceWallSelectionActive;
    private DeviceTile? _pointerTile;
    private long _pointerEpoch;
    private long _pointerCancellation;
    private bool _pointerPinch;
    private (int X, int Y, int Width, int Height) _lastPoint;
    private long _lastMoveTick;
    private Task _pointerTail = Task.CompletedTask;
    private bool _elementSelectionQueued;
    private bool _syncingElementSelection;
    private (DeviceTile Tile, long WallEpoch, BitmapSource Preview, long PreviewEpoch, string Mode, Point Start, long BeganAt)? _workflowPointer;

    public MainWindow(ApplicationServices services) : this(services, new MainWindowViewModel(services))
    {
    }

    internal MainWindow(ApplicationServices services, MainWindowViewModel viewModel)
    {
        InitializeComponent();
        _services = services;
        _viewModel = viewModel;
        _viewModel.ElementRoots.CollectionChanged += ElementTreeChanged;
        DataContext = _viewModel;
        AdbSelectionHeaderCheck.DataContext = _viewModel;
        _viewModel.PropertyChanged += ViewModelChanged;
        _deviceWallScrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _deviceWallScrollTimer.Tick += (_, _) =>
        {
            if (DeviceTileSurface.IsMouseCaptured && Mouse.LeftButton == MouseButtonState.Pressed)
                ScrollDeviceWallSelection(Mouse.GetPosition(DeviceTileSurface));
        };
        UpdateDeviceWallContentHeight();
        DevicePage.SizeChanged += (_, _) => UpdatePreviewWidth();
        PhoneSurface.SizeChanged += (_, args) =>
        {
            if (_fullscreenRestore != null && args.HeightChanged)
            {
                UpdatePreviewWidth();
            }
        };
    }

    public string FullscreenButtonLabel => (string)GetValue(FullscreenButtonLabelProperty);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    private void WindowSourceInitialized(object? sender, EventArgs args)
    {
        int dark = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
    }

    private async void WindowLoaded(object sender, RoutedEventArgs args)
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;
        DevicesNavigation.IsChecked = true;
        AllFilter.IsChecked = true;
        PreviewTab.IsChecked = true;
        _viewModel.SetDetailPreviewVisible(true);
        UpdatePreviewWidth();
        await PerformAsync(_viewModel.InitializeAsync);
    }

    private void WindowClosed(object? sender, EventArgs args) => PrepareForShutdown();

    private void WindowDeactivated(object? sender, EventArgs args) => FinishDeviceWallSelection(cancel: true);

    internal void PrepareForShutdown()
    {
        if (_shutdownPrepared)
            return;
        _shutdownPrepared = true;

        FinishDeviceWallSelection(cancel: true);
        _devicePropertiesRequest?.Cancel();
        ClearWorkflowPointer();
        _viewModel.SetWorkflowDevicePageVisible(false);
        if (_previewTile != null)
        {
            _previewTile.PropertyChanged -= PreviewTileChanged;
        }
        _viewModel.PropertyChanged -= ViewModelChanged;
        _viewModel.ElementRoots.CollectionChanged -= ElementTreeChanged;
        _viewModel.SetDetailPreviewVisible(false);
        _viewModel.Close();
    }

    private void WindowKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && _deviceWallSelection != null)
        {
            args.Handled = true;
            FinishDeviceWallSelection(cancel: true);
        }
        else if (args.Key == Key.Escape && Overlay.Visibility == Visibility.Visible)
        {
            args.Handled = true;
            if (_adbImportBatchMode.Length != 0)
            {
                HideAdbImportBatch();
            }
            else
            {
                TryCloseOverlay();
            }
        }
        else if (args.Key == Key.Escape && _fullscreenRestore != null)
        {
            args.Handled = true;
            ToggleFullscreen();
        }
    }

    private async void NavigationChanged(object sender, RoutedEventArgs args)
    {
        if (!_initialized || sender is not RadioButton { Tag: string page })
        {
            return;
        }
        if (page != "devices")
        {
            await StopPointerAndControlAsync();
        }
        _viewModel.StatusMessage = "";
        ShowPage(page);
    }

    private void ShowPage(string page)
    {
        if (_page == "inspector" && page != "inspector")
            _viewModel.CloseElementInspector();
        if (page != "devices")
            FinishDeviceWallSelection(cancel: true);
        if (page != "devices" && _fullscreenRestore != null)
        {
            ToggleFullscreen();
        }
        _page = page;
        DevicePage.Visibility = page == "devices" ? Visibility.Visible : Visibility.Collapsed;
        InspectorPage.Visibility = page == "inspector" ? Visibility.Visible : Visibility.Collapsed;
        WorkflowPage.Visibility = page == "workflow" ? Visibility.Visible : Visibility.Collapsed;
        AdbPage.Visibility = page == "adb" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "api" && ApiPage.Child == null)
        {
            var management = new ApiManagementWindow(_services);
            management.DialogVisibilityChanged += (_, _) => Sidebar.IsEnabled = !management.IsDialogOpen;
            ApiPage.Child = management;
        }
        ApiPage.Visibility = page == "api" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "workflow")
            UpdateWorkflowDeviceVisibility();
        _viewModel.SetDetailPreviewVisible(page is "devices" or "inspector");
        if (page != "workflow")
            UpdateWorkflowDeviceVisibility();
        if (page == "inspector")
        {
            QueueElementSelectionSync();
        }
    }

    private void DeviceFilterChanged(object sender, RoutedEventArgs args)
    {
        if (_initialized && sender is RadioButton { Tag: string filter })
        {
            FinishDeviceWallSelection(cancel: true);
            _viewModel.SetFilter(filter);
        }
    }

    private async void ActivateTile(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: DeviceTile { IsEnabled: true } tile })
        {
            bool multiSelect = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (tile != _viewModel.ActiveTile)
            {
                await StopPointerAndControlAsync();
            }
            await PerformAsync(() => _viewModel.SelectTileAsync(tile, multiSelect));
        }
    }

    private void DeviceTileSurfaceSizeChanged(object sender, SizeChangedEventArgs args) => UpdateDeviceWallContentHeight();

    private void UpdateDeviceWallContentHeight() =>
        DeviceTileList.Height = Math.Max(DeviceTileSurface.ActualHeight, _viewModel.WallRows * DeviceWallMinimumRowHeight);

    private Rect DeviceWallViewport => new(new Point(), new Size(DeviceTileScroller.ViewportWidth, DeviceTileScroller.ViewportHeight));

    private void DeviceWallMouseDown(object sender, MouseButtonEventArgs args)
    {
        var point = args.GetPosition(DeviceTileSurface);
        var viewport = DeviceWallViewport;
        if (_page != "devices" || _draggedDeviceTile != null || _deviceWallSelection != null || Mouse.Captured != null ||
            point.X < viewport.Left || point.X >= viewport.Right || point.Y < viewport.Top || point.Y >= viewport.Bottom)
            return;

        // 实际卡片内沿用按钮的点击和拖动，卡片边距及空位可作为框选起点。
        if (args.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(DeviceTileList, source) is ContentPresenter { Content: DeviceTile { HasDevice: true } } cell &&
            GetDeviceWallTileButton(cell) is { } button &&
            new Rect(new Point(), button.RenderSize).Contains(args.GetPosition(button)))
            return;

        if (!DeviceTileSurface.CaptureMouse())
            return;

        BeginDeviceWallSelection(point, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        DeviceTileSurface.Focus();
        args.Handled = true;
    }

    private void BeginDeviceWallSelection(Point viewportPoint, bool additive)
    {
        _deviceWallSelection = (DeviceTileSurface.TranslatePoint(viewportPoint, DeviceTileList),
            viewportPoint, _viewModel.GetDeviceWallSelection(), additive);
    }

    private void DeviceWallMouseMove(object sender, MouseEventArgs args)
    {
        if (_deviceWallSelection == null || !DeviceTileSurface.IsMouseCaptured || args.LeftButton != MouseButtonState.Pressed)
            return;

        UpdateDeviceWallSelection(args.GetPosition(DeviceTileSurface));
        args.Handled = true;
    }

    private void DeviceWallMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (_deviceWallSelection == null)
            return;

        UpdateDeviceWallSelection(args.GetPosition(DeviceTileSurface));
        FinishDeviceWallSelection(cancel: false);
        args.Handled = true;
    }

    private void DeviceWallLostMouseCapture(object sender, MouseEventArgs args)
    {
        if (!DeviceTileSurface.IsMouseCaptured)
            FinishDeviceWallSelection(cancel: true);
    }

    private void DeviceTileScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (_deviceWallSelectionActive && DeviceTileSurface.IsMouseCaptured)
            UpdateDeviceWallSelection(Mouse.GetPosition(DeviceTileSurface));
    }

    private void UpdateDeviceWallSelection(Point viewportPoint)
    {
        if (_deviceWallSelection is not { } gesture)
            return;

        if (!_deviceWallSelectionActive)
        {
            var distance = viewportPoint - gesture.PointerDown;
            if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            _deviceWallSelectionActive = true;
            _deviceWallScrollTimer.Start();
        }

        var viewport = DeviceWallViewport;
        var visibleEnd = new Point(Math.Clamp(viewportPoint.X, viewport.Left, viewport.Right),
            Math.Clamp(viewportPoint.Y, viewport.Top, viewport.Bottom));
        // 起点使用内容坐标，滚动时不会漂移到另一行。
        var selection = new Rect(gesture.Start, DeviceTileSurface.TranslatePoint(visibleEnd, DeviceTileList));
        var visibleSelection = DeviceTileList.TransformToVisual(DeviceTileSurface).TransformBounds(selection);
        visibleSelection.Intersect(viewport);
        DeviceWallSelectionRectangle.Visibility = visibleSelection.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (!visibleSelection.IsEmpty)
        {
            Canvas.SetLeft(DeviceWallSelectionRectangle, visibleSelection.X);
            Canvas.SetTop(DeviceWallSelectionRectangle, visibleSelection.Y);
            DeviceWallSelectionRectangle.Width = Math.Max(1, visibleSelection.Width);
            DeviceWallSelectionRectangle.Height = Math.Max(1, visibleSelection.Height);
        }

        var ids = gesture.Additive ? new HashSet<string>(gesture.PreviousIds, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < DeviceTileList.Items.Count; index++)
        {
            if (DeviceTileList.Items[index] is not DeviceTile { IsEnabled: true, Device: { } device } ||
                DeviceTileList.ItemContainerGenerator.ContainerFromIndex(index) is not ContentPresenter cell ||
                GetDeviceWallTileButton(cell) is not { } button)
                continue;

            var bounds = button.TransformToVisual(DeviceTileList).TransformBounds(new Rect(new Point(), button.RenderSize));
            if (bounds.Width > 0 && bounds.Height > 0 && selection.IntersectsWith(bounds))
                ids.Add(device.Id);
        }
        _viewModel.SetDeviceWallSelection(ids);
    }

    private void ScrollDeviceWallSelection(Point viewportPoint)
    {
        if (!_deviceWallSelectionActive || DeviceTileScroller.ScrollableHeight <= 0)
            return;

        double height = DeviceTileScroller.ViewportHeight;
        double edge = Math.Min(height / 2, DeviceWallScrollEdge);
        if (edge <= 0)
            return;

        double speed = viewportPoint.Y < edge ? (viewportPoint.Y - edge) / edge
            : viewportPoint.Y > height - edge ? (viewportPoint.Y - height + edge) / edge : 0;
        double offset = DeviceTileScroller.VerticalOffset;
        double target = Math.Clamp(offset + 30 * Math.Clamp(speed, -1, 1), 0, DeviceTileScroller.ScrollableHeight);
        if (target != offset)
            DeviceTileScroller.ScrollToVerticalOffset(target);
    }

    private void FinishDeviceWallSelection(bool cancel)
    {
        if (_deviceWallSelection is not { } gesture)
            return;

        _deviceWallSelection = null;
        _deviceWallScrollTimer.Stop();
        DeviceWallSelectionRectangle.Visibility = Visibility.Collapsed;
        if (DeviceTileSurface.IsMouseCaptured)
            DeviceTileSurface.ReleaseMouseCapture();
        if (cancel && _deviceWallSelectionActive)
            _viewModel.SetDeviceWallSelection(gesture.PreviousIds);
        _deviceWallSelectionActive = false;
    }

    private static Button? GetDeviceWallTileButton(ContentPresenter cell)
    {
        if (VisualTreeHelper.GetChildrenCount(cell) == 0 || VisualTreeHelper.GetChild(cell, 0) is not Grid root)
            return null;

        foreach (UIElement child in root.Children)
        {
            if (child is Button { Name: "WallTileButton" } button)
                return button;
        }
        return null;
    }

    private void DeviceTileMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (sender is Button { DataContext: DeviceTile { HasDevice: true } } button)
        {
            _deviceDragOrigin = button;
            _deviceDragStart = args.GetPosition(DeviceTileSurface);
        }
    }

    private void DeviceTileMouseUp(object sender, MouseButtonEventArgs args) => _deviceDragOrigin = null;

    private void DeviceTileMouseMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            _deviceDragOrigin = null;
            return;
        }
        if (sender is not Button { IsMouseCaptured: true, DataContext: DeviceTile { Device: { } device } tile } button ||
            _deviceDragOrigin != button || _draggedDeviceTile != null)
        {
            return;
        }

        var distance = args.GetPosition(DeviceTileSurface) - _deviceDragStart;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        args.Handled = true;
        _deviceDragOrigin = null;
        // 释放按钮的鼠标捕获，拖动结束时不会被当作一次左键选择。
        button.ReleaseMouseCapture();
        _draggedDeviceTile = tile;
        try
        {
            DragDrop.DoDragDrop(button, new DataObject(DeviceTileDragFormat, device.Id), DragDropEffects.Move);
        }
        catch (Exception error)
        {
            _viewModel.StatusMessage = error.Message;
        }
        finally
        {
            _draggedDeviceTile = null;
            DeviceDropMarker.Visibility = Visibility.Collapsed;
        }
    }

    private (DeviceTile Tile, FrameworkElement Cell, bool InsertAfter)? GetDeviceDropTarget(DragEventArgs args)
    {
        if (_draggedDeviceTile?.Device is not { } source ||
            !args.Data.GetDataPresent(DeviceTileDragFormat, autoConvert: false) ||
            args.Data.GetData(DeviceTileDragFormat, autoConvert: false) is not string id || id != source.Id ||
            args.OriginalSource is not DependencyObject hit ||
            ItemsControl.ContainerFromElement(DeviceTileList, hit) is not FrameworkElement { DataContext: DeviceTile tile } cell ||
            tile == _draggedDeviceTile)
        {
            return null;
        }

        if (!tile.HasDevice)
        {
            int firstEmpty = _viewModel.Tiles.IndexOf(tile);
            if (DeviceTileList.ItemContainerGenerator.ContainerFromIndex(firstEmpty) is FrameworkElement firstEmptyCell)
                cell = firstEmptyCell;
            return (tile, cell, false);
        }
        return (tile, cell, args.GetPosition(cell).X >= cell.ActualWidth / 2);
    }

    private void DeviceTileDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.Effects = DragDropEffects.None;
        if (GetDeviceDropTarget(args) is not { } target)
        {
            DeviceDropMarker.Visibility = Visibility.Collapsed;
            return;
        }

        args.Effects = DragDropEffects.Move;
        var origin = target.Cell.TranslatePoint(new Point(), DeviceTileSurface);
        double x = origin.X + (target.InsertAfter ? target.Cell.ActualWidth : 0);
        Canvas.SetLeft(DeviceDropMarker, Math.Clamp(x - DeviceDropMarker.Width / 2, 0,
            Math.Max(0, DeviceTileSurface.ActualWidth - DeviceDropMarker.Width)));
        Canvas.SetTop(DeviceDropMarker, origin.Y + 5);
        DeviceDropMarker.Height = Math.Max(0, target.Cell.ActualHeight - 10);
        DeviceDropMarker.Visibility = Visibility.Visible;
    }

    private void DeviceTileDragLeave(object sender, DragEventArgs args) => DeviceDropMarker.Visibility = Visibility.Collapsed;

    private void DeviceTileDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.Effects = DragDropEffects.None;
        DeviceDropMarker.Visibility = Visibility.Collapsed;
        if (_draggedDeviceTile is { } source && GetDeviceDropTarget(args) is { } target)
        {
            Perform(() =>
            {
                if (_viewModel.MoveTile(source, target.Tile, target.InsertAfter))
                    args.Effects = DragDropEffects.Move;
            });
        }
    }

    private async void OpenConnection(object sender, RoutedEventArgs args) => await ShowConnectionAsync(false);
    private async void EditActive(object sender, RoutedEventArgs args) => await ShowConnectionAsync(true);

    private void OpenActionMenu(object sender, RoutedEventArgs args)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void OpenDeviceMetadata(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuItem { DataContext: DeviceTile { Device: { } device } tile })
            return;

        _deviceDialogTile = tile;
        DeviceMetadataName.Text = device.Name;
        DeviceMetadataGroup.Text = device.Group;
        DeviceMetadataNote.Text = device.Note;
        DeviceMetadataFeedback.Text = "";
        ShowOverlay("device-metadata", DeviceMetadataName);
        DeviceMetadataName.SelectAll();
    }

    private void SaveDeviceMetadata(object sender, RoutedEventArgs args)
    {
        if (_deviceDialogTile is not { } tile)
            return;

        try
        {
            _viewModel.SaveDeviceMetadata(tile, DeviceMetadataName.Text, DeviceMetadataGroup.Text, DeviceMetadataNote.Text);
            HideOverlay();
        }
        catch (Exception error)
        {
            DeviceMetadataFeedback.Text = error.Message;
        }
    }

    private async void ToggleDeviceEnabled(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: DeviceTile tile })
            await PerformAsync(() => _viewModel.SetDeviceEnabledAsync(tile, !tile.IsEnabled));
    }

    private async void OpenDeviceProperties(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuItem { DataContext: DeviceTile { Device: not null } tile })
            return;

        _deviceDialogTile = tile;
        _deviceProperties = null;
        DevicePropertiesName.Text = tile.Name;
        DevicePropertiesFeedback.Text = tile.IsEnabled ? "" : "设备已停用。";
        RefreshDevicePropertiesButton.IsEnabled = tile.IsEnabled;
        try
        {
            _deviceProperties = _viewModel.LoadDeviceProperties(tile);
            if (!tile.IsOnline)
            {
                string state = tile.IsEnabled ? "未收到投屏画面。" : "设备已停用。";
                DevicePropertiesFeedback.Text = state + (_deviceProperties == null ? "尚无手机信息。" : "显示上次读取的手机信息。");
            }
        }
        catch (Exception error)
        {
            DevicePropertiesFeedback.Text = $"无法读取缓存。{error.Message}";
        }

        RenderDeviceProperties(tile, "未检测");
        ShowOverlay("device-properties");
        if (tile.IsEnabled && tile.IsOnline)
            await ReadDevicePropertiesAsync();
    }

    private async void RefreshDeviceProperties(object sender, RoutedEventArgs args) => await ReadDevicePropertiesAsync();

    private async Task ReadDevicePropertiesAsync()
    {
        if (_deviceDialogTile is not { IsEnabled: true } tile || _devicePropertiesRequest != null)
            return;

        using var request = new CancellationTokenSource();
        _devicePropertiesRequest = request;
        RefreshDevicePropertiesButton.IsEnabled = false;
        DevicePropertiesFeedback.Text = "正在读取设备信息…";
        try
        {
            var result = await _viewModel.RefreshDevicePropertiesAsync(tile, request.Token);
            if (request.IsCancellationRequested || _deviceDialogTile != tile)
                return;

            _deviceProperties = result.Snapshot ?? _deviceProperties;
            RenderDeviceProperties(tile, result.AdbStatus);
            DevicePropertiesFeedback.Text = result.Message ?? (result.Snapshot != null ? "已读取当前设备信息。" :
                "已查询 ADB 状态。" + (_deviceProperties == null ? "尚无手机信息。" : "显示上次读取的手机信息。"));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested && _deviceDialogTile == tile)
                DevicePropertiesFeedback.Text = $"读取失败。{error.Message}";
        }
        finally
        {
            if (_devicePropertiesRequest == request)
            {
                _devicePropertiesRequest = null;
                RefreshDevicePropertiesButton.IsEnabled = tile.IsEnabled;
            }
        }
    }

    private void RenderDeviceProperties(DeviceTile tile, string adbStatus)
    {
        if (tile.Device is not { } device)
            return;

        static KeyValuePair<string, string> Row(string label, string? value) =>
            KeyValuePair.Create(label, string.IsNullOrWhiteSpace(value) ? "—" : value);

        var link = tile.Link;
        var frame = tile == _viewModel.ActiveTile ? _viewModel.ActiveDisplayPreview : tile.Preview;
        var phone = _deviceProperties;
        DeviceRegistrationProperties.ItemsSource = new[]
        {
            Row("设备名称", device.Name), Row("分组", device.Group), Row("备注", device.Note), Row("设备 ID", device.Id)
        };
        DeviceConnectionProperties.ItemsSource = new[]
        {
            Row("管理状态", tile.IsEnabled ? "已启用" : "已停用"),
            Row("连接状态", tile.IsEnabled ? tile.StateLabel : "未连接"),
            Row("当前连接方式", tile.IsEnabled && link != null ? link.IsUsb ? "USB" :
                link.Kind == ConnectionKind.Wifi ? "Wi-Fi" : "有线网络" : null),
            Row("有线端点", device.WiredEndpoint), Row("Wi-Fi 端点", device.WifiEndpoint),
            Row("ADB 状态", adbStatus)
        };
        DevicePhoneProperties.ItemsSource = new[]
        {
            Row("品牌", phone?.Brand), Row("型号", phone?.Model), Row("Android 版本", phone?.AndroidVersion),
            Row("API 级别", phone?.ApiLevel), Row("设备序列号", phone?.Serial),
            Row("系统分辨率", phone?.ScreenResolution),
            Row("当前投屏分辨率", tile.IsEnabled && frame != null ? $"{frame.PixelWidth} × {frame.PixelHeight}" : null),
            Row("手机信息读取时间", phone?.ReadAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
        };
    }

    private void CopyDeviceProperties(object sender, RoutedEventArgs args)
    {
        try
        {
            var rows = DeviceRegistrationProperties.Items.Cast<KeyValuePair<string, string>>()
                .Concat(DeviceConnectionProperties.Items.Cast<KeyValuePair<string, string>>())
                .Concat(DevicePhoneProperties.Items.Cast<KeyValuePair<string, string>>());
            Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(row => $"{row.Key}：{row.Value}")));
            DevicePropertiesFeedback.Text = "设备信息已复制。";
        }
        catch (Exception error)
        {
            DevicePropertiesFeedback.Text = $"复制失败。{error.Message}";
        }
    }

    private async Task ShowConnectionAsync(bool edit)
    {
        SetAdbImportMode(false);
        AdbImportConnect.Visibility = edit ? Visibility.Collapsed : Visibility.Visible;
        _viewModel.BeginConnection(edit);
        UpdateConnectionTabs();
        ShowOverlay("connection", DeviceNameInput);
        await _viewModel.DiscoverConnectionDevicesAsync();
    }

    private void UpdateConnectionTabs()
    {
        if (_adbImportMode)
        {
            return;
        }
        if (_viewModel.ConnectionType == ConnectionKind.Wired)
        {
            WiredConnect.IsChecked = true;
        }
        else
        {
            WifiConnect.IsChecked = true;
        }
    }

    private async void RefreshDiscoveredDevices(object sender, RoutedEventArgs args) =>
        await _viewModel.DiscoverConnectionDevicesAsync();

    private void UseNetworkAddress(object sender, RoutedEventArgs args)
    {
        _viewModel.UseNetworkAddress();
        DeviceAddressInput.Focus();
    }

    private async void ConnectionTypeChanged(object sender, RoutedEventArgs args)
    {
        if (!_initialized || _savingAdbImport || sender is not RadioButton { Tag: string tag })
        {
            return;
        }
        if (tag == "adb")
        {
            SetAdbImportMode(true);
            _viewModel.EndConnectionDiscovery();
            UpdateAdbImportSelectionControls();
            AdbImportSearchInput.Focus();
            await PerformAsync(_viewModel.RefreshAdbImportAsync);
            return;
        }

        bool returningToManual = _adbImportMode;
        if (returningToManual)
        {
            SetAdbImportMode(false);
            _viewModel.EndAdbImport(clear: false);
        }
        _viewModel.ChangeConnectionType(tag == "wired" ? ConnectionKind.Wired : ConnectionKind.Wifi);
        if (returningToManual)
        {
            await PerformAsync(_viewModel.DiscoverConnectionDevicesAsync);
        }
    }

    private void SetAdbImportMode(bool enabled)
    {
        _adbImportMode = enabled;
        ManualConnectionPanel.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        AdbImportPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled)
        {
            HideAdbImportBatch();
        }
        ResizeConnectionOverlay();
    }

    private void OverlaySizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_adbImportMode)
        {
            ResizeConnectionOverlay();
        }
        if (_dialog == "adb-selection")
        {
            ResizeAdbSelectionOverlay();
        }
        if (_dialog == "wall-batch")
        {
            ResizeWallBatchOverlay();
        }
    }

    private void ResizeConnectionOverlay()
    {
        ConnectionOverlay.Width = _adbImportMode ? Math.Clamp(Overlay.ActualWidth - 48, 615, 1240) : 615;
        ConnectionOverlay.Height = _adbImportMode ? Math.Clamp(Overlay.ActualHeight - 48, 350, 660) : double.NaN;
    }

    private async void RefreshAdbImport(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.RefreshAdbImportAsync);

    private void SelectVisibleAdbImport(object sender, RoutedEventArgs args)
    {
        var visible = _viewModel.AdbImportRows.Where(row => row.CanSelect).ToArray();
        bool select = visible.Any(row => !row.IsSelected);
        foreach (var row in visible)
        {
            row.IsSelected = select;
        }
    }

    private void UpdateAdbImportSelectionControls()
    {
        var visible = _viewModel.AdbImportRows.Where(row => row.CanSelect).ToArray();
        int selected = visible.Count(row => row.IsSelected);
        AdbImportSelectAll.IsEnabled = visible.Length != 0;
        AdbImportSelectAll.IsChecked = selected == 0 ? false : selected == visible.Length ? true : null;
        UpdateAdbImportBatchPreview();
    }

    private void OpenAdbImportBatch(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string mode } || !_viewModel.CanApplyAdbImport)
        {
            return;
        }
        _adbImportBatchMode = mode;
        bool naming = mode == "name";
        AdbImportBatchLabel.Text = mode switch
        {
            "name" => "名称前缀",
            "group" => "分组名称",
            _ => "设备备注"
        };
        AdbImportBatchSequence.Visibility = naming ? Visibility.Visible : Visibility.Collapsed;
        AdbImportBatchClear.Visibility = naming ? Visibility.Collapsed : Visibility.Visible;
        AdbImportBatchValue.MaxLength = naming ? 70 : 0;
        AdbImportBatchValue.Text = "";
        AdbImportBatchStart.Text = "01";
        AdbImportBatchPanel.Visibility = Visibility.Visible;
        UpdateAdbImportBatchPreview();
        AdbImportBatchValue.Focus();
    }

    private void AdbImportBatchInputChanged(object sender, TextChangedEventArgs args) => UpdateAdbImportBatchPreview();

    private string[]? GetAdbImportBatchNames(int count)
    {
        string prefix = AdbImportBatchValue.Text.Trim();
        string start = AdbImportBatchStart.Text.Trim();
        if (prefix.Length == 0 || !int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return null;
        }
        string format = $"D{Math.Max(2, start.Length)}";
        if (prefix.Length + (number + count - 1).ToString(format, CultureInfo.InvariantCulture).Length > 70)
        {
            return null;
        }
        return Enumerable.Range(number, count).Select(value => prefix + value.ToString(format, CultureInfo.InvariantCulture)).ToArray();
    }

    private void UpdateAdbImportBatchPreview()
    {
        if (_adbImportBatchMode.Length == 0)
        {
            return;
        }
        int count = _viewModel.SelectedAdbImportRows.Count;
        if (count == 0)
        {
            AdbImportBatchPreview.Text = "请勾选要编辑的设备。";
        }
        else if (_adbImportBatchMode == "name")
        {
            var names = GetAdbImportBatchNames(count);
            AdbImportBatchPreview.Text = names == null
                ? "请输入名称前缀和非负起始编号。生成的名称最多 70 个字符。"
                : $"命名预览：{string.Join("、", names.Take(3))}{(count > 3 ? $" 等 {count} 台" : "")}";
        }
        else
        {
            AdbImportBatchPreview.Text = $"将修改已勾选的 {count} 台设备。用「清空」可移除现有内容。";
        }
    }

    private void ApplyAdbImportBatch(object sender, RoutedEventArgs args) => ApplyAdbImportBatchEdits(false);

    private void ClearAdbImportBatch(object sender, RoutedEventArgs args) => ApplyAdbImportBatchEdits(true);

    private void ApplyAdbImportBatchEdits(bool clear)
    {
        var rows = _viewModel.SelectedAdbImportRows;
        if (_viewModel.AdbImportBusy || rows.Count == 0)
        {
            return;
        }
        if (_adbImportBatchMode == "name")
        {
            var names = GetAdbImportBatchNames(rows.Count);
            if (names == null)
            {
                return;
            }
            for (int index = 0; index < rows.Count; index++)
            {
                rows[index].Name = names[index];
            }
        }
        else
        {
            string value = clear ? "" : AdbImportBatchValue.Text.Trim();
            if (!clear && value.Length == 0)
            {
                AdbImportBatchPreview.Text = "请输入内容，删除现有内容请使用「清空」。";
                return;
            }
            foreach (var row in rows)
            {
                if (_adbImportBatchMode == "group")
                {
                    row.Group = value;
                }
                else if (_adbImportBatchMode == "note")
                {
                    row.Note = value;
                }
            }
        }
        HideAdbImportBatch();
    }

    private void CloseAdbImportBatch(object sender, RoutedEventArgs args) => HideAdbImportBatch();

    private void HideAdbImportBatch()
    {
        _adbImportBatchMode = "";
        AdbImportBatchPanel.Visibility = Visibility.Collapsed;
    }

    private async void SaveAdbImport(object sender, RoutedEventArgs args)
    {
        if (_savingAdbImport || !_viewModel.CanApplyAdbImport)
        {
            return;
        }
        if (_adbImportBatchMode.Length != 0)
        {
            AdbImportBatchPreview.Text = "请先应用或取消当前批量编辑。";
            AdbImportBatchValue.Focus();
            return;
        }
        _savingAdbImport = true;
        ConnectionTabs.IsEnabled = ConnectionCloseButton.IsEnabled = AdbImportPanel.IsEnabled = false;
        try
        {
            await PerformAsync(async () =>
            {
                if (await _viewModel.SaveAdbImportAsync())
                {
                    HideOverlay();
                }
            });
        }
        finally
        {
            ConnectionTabs.IsEnabled = ConnectionCloseButton.IsEnabled = AdbImportPanel.IsEnabled = true;
            _savingAdbImport = false;
        }
    }

    private async void TestConnection(object sender, RoutedEventArgs args) =>
        await PerformAsync(() => _viewModel.SubmitConnectionAsync(false));

    private async void SaveConnection(object sender, RoutedEventArgs args)
    {
        await PerformAsync(async () =>
        {
            if (await _viewModel.SubmitConnectionAsync(true))
            {
                HideOverlay();
            }
        });
    }

    private void RemoveDevice(object sender, RoutedEventArgs args)
    {
        if (_viewModel.ActiveTile is { } tile)
        {
            AskForConfirmation("移除设备", $"从设备墙移除「{tile.Name}」？", _viewModel.RemoveActiveAsync);
        }
    }

    private async void ReconnectActive(object sender, RoutedEventArgs args)
    {
        await StopPointerAndControlAsync();
        await PerformAsync(_viewModel.ReconnectActiveAsync);
    }

    private async Task ToggleControlAsync()
    {
        if (_viewModel.IsControlling)
        {
            await StopPointerAndControlAsync();
        }
        else
        {
            _viewModel.StartControl();
            if (_viewModel.IsControlling)
            {
                PhoneSurface.Focus();
            }
        }
    }

    private void AcknowledgePending(object sender, RoutedEventArgs args)
    {
        AskForConfirmation("确认已核实", "请先在手机上核实原操作的最终结果。确认后可以继续操作这台设备。", () =>
        {
            _viewModel.AcknowledgeActivePending();
            return Task.CompletedTask;
        });
    }

    private void PhoneMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (_pointerTile != null || !_viewModel.IsControlling || _viewModel.ActiveTile is not { IsOnline: true } tile ||
            !ReadPhonePoint(args.GetPosition(PhoneImage), tile, false, out var point))
        {
            return;
        }
        PhoneSurface.Focus();
        if (!PhoneSurface.CaptureMouse())
        {
            return;
        }
        args.Handled = true;
        _pointerTile = tile;
        _pointerEpoch = tile.StreamEpoch;
        _pointerPinch = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        _lastPoint = point;
        QueueTouch(MouseAction.Down, point, tile);
    }

    private void PhoneMouseMove(object sender, MouseEventArgs args)
    {
        if (_pointerTile is not { } tile || args.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }
        if (!IsCurrentTouch(tile, _pointerEpoch, _lastPoint))
        {
            EndPointer(false);
            return;
        }
        if (!ReadPhonePoint(args.GetPosition(PhoneImage), tile, true, out var point) || point == _lastPoint)
        {
            return;
        }
        long now = Environment.TickCount64;
        if (now - _lastMoveTick < 32 || !_pointerTail.IsCompleted)
        {
            return;
        }
        _lastMoveTick = now;
        _lastPoint = point;
        QueueTouch(MouseAction.Move, point, tile);
        args.Handled = true;
    }

    private void PhoneMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (_pointerTile is not { } tile)
        {
            return;
        }
        if (IsCurrentTouch(tile, _pointerEpoch, _lastPoint) &&
            ReadPhonePoint(args.GetPosition(PhoneImage), tile, true, out var point))
        {
            _lastPoint = point;
        }
        EndPointer();
        args.Handled = true;
    }

    private void PhoneLostCapture(object sender, MouseEventArgs args) => EndPointer();

    private void EndPointer(bool releaseTouch = true)
    {
        if (!releaseTouch)
        {
            _pointerCancellation++;
        }
        if (_pointerTile is not { } tile)
        {
            return;
        }
        _pointerTile = null;
        if (releaseTouch)
        {
            QueueTouch(MouseAction.Up, _lastPoint, tile);
        }
        if (PhoneSurface.IsMouseCaptured)
        {
            PhoneSurface.ReleaseMouseCapture();
        }
    }

    private async Task StopPointerAndControlAsync()
    {
        EndPointer();
        await _pointerTail;
        _viewModel.StopControl();
    }

    private void QueueTouch(MouseAction action, (int X, int Y, int Width, int Height) point, DeviceTile tile)
    {
        _pointerTail = SendAfter(_pointerTail, action, point, tile, _pointerEpoch, _pointerPinch, _pointerCancellation);
    }

    private async Task SendAfter(Task previous, MouseAction action, (int X, int Y, int Width, int Height) point,
        DeviceTile tile, long epoch, bool pinch, long cancellation)
    {
        await previous;
        if (cancellation != _pointerCancellation || !IsCurrentTouch(tile, epoch, point))
        {
            return;
        }
        if (pinch)
        {
            await _viewModel.SendPinchAsync(action, point.X, point.Y, point.Width, point.Height, epoch);
        }
        else
        {
            await _viewModel.SendTouchAsync(action, point.X, point.Y, point.Width, point.Height, epoch);
        }
    }

    private bool IsCurrentTouch(DeviceTile tile, long epoch, (int X, int Y, int Width, int Height) point) =>
        _viewModel.IsControlling && _viewModel.ActiveTile == tile && tile.IsOnline && tile.StreamEpoch == epoch &&
        tile.Preview is { } preview && preview.PixelWidth == point.Width && preview.PixelHeight == point.Height &&
        _viewModel.ActiveDisplayPreview is { } display && HaveSameOrientation(display, preview);

    private static bool HaveSameOrientation(BitmapSource first, BitmapSource second) =>
        Math.Sign(first.PixelWidth - first.PixelHeight) == Math.Sign(second.PixelWidth - second.PixelHeight);

    private bool ReadPhonePoint(Point position, DeviceTile tile, bool clamp, out (int X, int Y, int Width, int Height) point)
    {
        point = default;
        if (PhoneImage.Source is not BitmapSource display || !ReferenceEquals(display, _viewModel.ActiveDisplayPreview) ||
            tile.Preview is not { } control || !HaveSameOrientation(display, control))
        {
            return false;
        }
        var image = ImageViewport(PhoneImage.ActualWidth, PhoneImage.ActualHeight, display.PixelWidth, display.PixelHeight);
        if (image.IsEmpty || !clamp && !image.Contains(position))
        {
            return false;
        }

        // 画面使用当前显示流，控制包尺寸跟随承载输入的普通流。
        int x = Math.Clamp((int)((position.X - image.X) / image.Width * control.PixelWidth), 0, control.PixelWidth - 1);
        int y = Math.Clamp((int)((position.Y - image.Y) / image.Height * control.PixelHeight), 0, control.PixelHeight - 1);
        point = (x, y, control.PixelWidth, control.PixelHeight);
        return true;
    }

    private static Rect ImageViewport(double width, double height, double pixelWidth, double pixelHeight)
    {
        if (width <= 0 || height <= 0 || pixelWidth <= 0 || pixelHeight <= 0)
        {
            return Rect.Empty;
        }
        double factor = Math.Min(width / pixelWidth, height / pixelHeight);
        double actualWidth = pixelWidth * factor;
        double actualHeight = pixelHeight * factor;
        return new Rect((width - actualWidth) / 2, (height - actualHeight) / 2, actualWidth, actualHeight);
    }

    private async void PhoneToolClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string action })
        {
            return;
        }
        await PerformAsync(async () =>
        {
            switch (action)
            {
                case "control":
                    await ToggleControlAsync();
                    break;
                case "display":
                    await _viewModel.ToggleDisplayPowerAsync();
                    break;
                case "wake":
                case "sleep":
                    await _viewModel.SendPowerKeyAsync(action == "wake");
                    break;
                case "notifications":
                    await _viewModel.ToggleNotificationsAsync();
                    break;
                case "screenshot":
                    SaveScreenshot();
                    break;
                case "rotate":
                    EndPointer();
                    await _pointerTail;
                    await _viewModel.RotateActiveAsync();
                    break;
                case "fullscreen":
                    ToggleFullscreen();
                    break;
                case "paste":
                    string text = Clipboard.GetText();
                    if (text.Length == 0)
                    {
                        _viewModel.StatusMessage = "剪贴板没有文本。";
                        break;
                    }
                    await _viewModel.SendTextAsync(text);
                    break;
                default:
                    int keyCode = action switch
                    {
                        "back" => 4,
                        "home" => 3,
                        "recent" => 187,
                        "volume-down" => 25,
                        "volume-up" => 24,
                        _ => 0
                    };
                    if (keyCode > 0)
                    {
                        await _viewModel.SendKeyAsync(keyCode);
                    }
                    break;
            }
        });
        if (_viewModel.IsControlling)
        {
            PhoneSurface.Focus();
        }
    }

    private void SaveScreenshot()
    {
        if (PhoneImage.Source is not BitmapSource frame)
        {
            return;
        }
        var screenshot = new WriteableBitmap(frame);
        var dialog = new SaveFileDialog
        {
            Title = "保存手机截图",
            Filter = "PNG 图像 (*.png)|*.png",
            FileName = $"Android-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(screenshot));
        using var output = File.Create(dialog.FileName);
        encoder.Save(output);
        _viewModel.StatusMessage = $"截图已保存：{dialog.FileName}";
    }

    private void ToggleFullscreen()
    {
        FinishDeviceWallSelection(cancel: true);
        EndPointer();
        if (_fullscreenRestore is { } restore)
        {
            _fullscreenRestore = null;
            WindowState = WindowState.Normal;
            WindowStyle = restore.Style;
            WindowState = restore.State;
            Sidebar.Visibility = Visibility.Visible;
            Workspace.ColumnDefinitions[0].Width = restore.SidebarWidth;
            DeviceWall.Visibility = Visibility.Visible;
            Grid.SetColumn(ActiveDevicePanel, 1);
            Grid.SetColumnSpan(ActiveDevicePanel, 1);
            ActiveDevicePanel.ClearValue(WidthProperty);
            ActiveDevicePanel.ClearValue(HorizontalAlignmentProperty);
            SetValue(FullscreenButtonLabelProperty, "全屏");
        }
        else
        {
            if (!_viewModel.HasActivePreview)
            {
                return;
            }
            _fullscreenRestore = (WindowStyle, WindowState, Workspace.ColumnDefinitions[0].Width);
            Sidebar.Visibility = Visibility.Collapsed;
            Workspace.ColumnDefinitions[0].Width = new GridLength(0);
            DeviceWall.Visibility = Visibility.Collapsed;
            Grid.SetColumn(ActiveDevicePanel, 0);
            Grid.SetColumnSpan(ActiveDevicePanel, 2);
            ActiveDevicePanel.HorizontalAlignment = HorizontalAlignment.Center;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            SetValue(FullscreenButtonLabelProperty, "退出全屏");
        }
        UpdatePreviewWidth();
    }

    private void UpdatePreviewWidth()
    {
        if (PhoneSurface.ActualHeight <= 0 || DevicePage.ActualWidth <= 0)
        {
            return;
        }
        // 设备墙可见时用固定竖屏比例分配列宽，切换设备或横竖屏时不挤压设备卡片。
        double ratio = _fullscreenRestore != null && _viewModel.ActiveDisplayPreview is { } preview
            ? (double)preview.PixelWidth / preview.PixelHeight
            : 9d / 20;
        double width = Math.Ceiling(PhoneSurface.ActualHeight * ratio + 70);
        if (_fullscreenRestore != null)
        {
            ActiveDevicePanel.Width = Math.Clamp(width, 250, Math.Max(250, DevicePage.ActualWidth));
        }
        else
        {
            ActiveDeviceColumn.Width = new GridLength(Math.Clamp(width, 250, Math.Max(250, DevicePage.ActualWidth * 0.54)));
        }
    }

    private async void PhoneKeyDown(object sender, KeyEventArgs args)
    {
        if (!_viewModel.IsControlling)
        {
            return;
        }
        int code = args.Key switch
        {
            Key.Back => 67,
            Key.Delete => 112,
            Key.Enter => 66,
            Key.Left => 21,
            Key.Right => 22,
            Key.Up => 19,
            Key.Down => 20,
            _ => 0
        };
        if (code > 0)
        {
            args.Handled = true;
            await _viewModel.SendKeyAsync(code);
        }
    }

    private async void PhoneTextInput(object sender, TextCompositionEventArgs args)
    {
        if (_viewModel.IsControlling && !string.IsNullOrEmpty(args.Text))
        {
            args.Handled = true;
            await _viewModel.SendTextAsync(args.Text);
        }
    }

    private void PreviewTabChanged(object sender, RoutedEventArgs args)
    {
        if (_initialized && _page == "inspector")
        {
            ShowPage("devices");
        }
    }

    private async void OpenInspector(object sender, RoutedEventArgs args)
    {
        if (!_initialized || !_viewModel.CanInspectActive)
        {
            return;
        }
        await StopPointerAndControlAsync();
        ShowPage("inspector");
        await PerformAsync(_viewModel.RefreshElementsAsync);
    }

    private void BackFromInspector(object sender, RoutedEventArgs args)
    {
        PreviewTab.IsChecked = true;
        ShowPage("devices");
    }

    private async void RefreshInspector(object sender, RoutedEventArgs args) => await PerformAsync(_viewModel.RefreshElementsAsync);

    private async void InspectorWindowChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_initialized || _page != "inspector" || _viewModel.IsElementCapturing ||
            args.AddedItems.Count != 1 || args.AddedItems[0] is not Choice<ElementWindow> window)
            return;
        _viewModel.SelectedElementWindow = window.Value;
        await PerformAsync(_viewModel.RefreshElementsAsync);
    }

    private async void InspectorLayoutChanged(object sender, RoutedEventArgs args)
    {
        if (_initialized && _page == "inspector" && sender is CheckBox option)
        {
            _viewModel.ShowElementLayoutNodes = option.IsChecked == true;
            await PerformAsync(_viewModel.RefreshElementsAsync);
        }
    }

    private async void ReadInspectorBranch(object sender, RoutedEventArgs args) => await PerformAsync(_viewModel.ReadElementBranchAsync);

    private void CancelInspectorCapture(object sender, RoutedEventArgs args) => _viewModel.CancelElementCapture();

    private void ToggleInspectorFreeze(object sender, RoutedEventArgs args) => Perform(_viewModel.ToggleInspectorFreeze);

    private async void VerifyInspectorLocator(object sender, RoutedEventArgs args) =>
        await PerformAsync(() => _viewModel.InspectElementLocatorAsync());

    private async void RefreshInspectorDetails(object sender, RoutedEventArgs args) => await PerformAsync(_viewModel.RefreshInspectorDetailsAsync);

    private async void TestInspectorAction(object sender, RoutedEventArgs args)
    {
        if (_viewModel.CanTestElementAction && MessageBox.Show(this, "将在当前手机上对已验证的元素执行选定操作。继续吗？",
                "执行元素操作", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            await PerformAsync(() => _viewModel.InspectElementLocatorAsync(performAction: true));
    }

    private async void ExportInspectorTree(object sender, RoutedEventArgs args) => await PerformAsync(async () =>
    {
        var dialog = new SaveFileDialog
        {
            Filter = "XML 元素树 (*.xml)|*.xml|JSON 元素树 (*.json)|*.json",
            FileName = $"elements-{DateTime.Now:yyyyMMdd-HHmmss}",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) == true && await _viewModel.ExportElementTreeAsync(xml: dialog.FilterIndex == 1) is { Length: > 0 } content)
        {
            await File.WriteAllTextAsync(dialog.FileName, content);
            _viewModel.StatusMessage = "元素树已导出。";
        }
    });

    private void ExportInspectorImage(object sender, RoutedEventArgs args) => Perform(() =>
    {
        if (_viewModel.ExportElementImage() is not { } image)
            return;
        var dialog = new SaveFileDialog
        {
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"element-{DateTime.Now:yyyyMMdd-HHmmss}.png",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(dialog.FileName);
            encoder.Save(stream);
            _viewModel.StatusMessage = "元素截图已导出。";
        }
    });

    private async void InstallElementAgent(object sender, RoutedEventArgs args) => await PerformAsync(_viewModel.InstallElementAgentAsync);

    private async void InspectorImageClicked(object sender, MouseButtonEventArgs args)
    {
        if (_page != "inspector" || InspectorImage.Source is not BitmapSource frame ||
            !ReferenceEquals(frame, _viewModel.InspectorPreview))
        {
            return;
        }

        var viewport = ImageViewport(InspectorDisplay.ActualWidth, InspectorDisplay.ActualHeight, frame.Width, frame.Height);
        var position = args.GetPosition(InspectorDisplay);
        if (viewport.IsEmpty || !viewport.Contains(position) || position.X >= viewport.Right || position.Y >= viewport.Bottom)
        {
            return;
        }

        args.Handled = true;
        await PerformAsync(() => _viewModel.PickElementAtAsync(
            (position.X - viewport.Left) / viewport.Width, (position.Y - viewport.Top) / viewport.Height));
        QueueElementSelectionSync();
    }

    private void InspectorImageUpdated(object sender, DataTransferEventArgs args)
    {
        if (_initialized && _page == "inspector")
        {
            UpdateElementHighlight();
        }
    }

    private void CycleElementCandidate(object sender, RoutedEventArgs args) => Perform(_viewModel.CycleElementCandidate);

    private void SelectElementParent(object sender, RoutedEventArgs args) => Perform(_viewModel.SelectElementParent);

    private void ElementSelected(object sender, RoutedPropertyChangedEventArgs<object> args)
    {
        if (_page == "inspector" && !_elementSelectionQueued && !_syncingElementSelection && args.NewValue is ElementRow row)
        {
            _viewModel.SelectedElement = row;
        }
    }

    private void ElementTreeChanged(object? sender, NotifyCollectionChangedEventArgs args) => QueueElementSelectionSync();

    private void QueueElementSelectionSync()
    {
        if (_page != "inspector" || _elementSelectionQueued)
        {
            return;
        }

        _elementSelectionQueued = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _elementSelectionQueued = false;
            if (_page != "inspector")
            {
                return;
            }

            _syncingElementSelection = true;
            try
            {
                if (_viewModel.SelectedElement is { } selected && FindElementContainer(selected, true) is { } target)
                {
                    target.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
                    target.ApplyTemplate();
                    (target.Template?.FindName("TreeHeader", target) as FrameworkElement ?? target).BringIntoView();
                }
                else if (ElementTreeView.SelectedItem is ElementRow old && FindElementContainer(old, false) is { } previous)
                {
                    previous.SetCurrentValue(TreeViewItem.IsSelectedProperty, false);
                }
            }
            finally
            {
                _syncingElementSelection = false;
            }
        }, DispatcherPriority.Loaded);
    }

    private TreeViewItem? FindElementContainer(ElementRow selected, bool reveal)
    {
        List<ElementRow> path = [];
        if (!FindElementPath(ElementTreeView.Items.OfType<ElementRow>(), selected, path))
        {
            return null;
        }

        ItemsControl parent = ElementTreeView;
        TreeViewItem? container = null;
        for (int index = 0; index < path.Count; index++)
        {
            var row = path[index];
            if (reveal && parent.ItemContainerGenerator.ContainerFromItem(row) == null)
            {
                // 刚展开的父节点需要完成布局，WPF 才会生成下一层容器。
                parent.ApplyTemplate();
                ElementTreeView.UpdateLayout();
            }
            if (parent.ItemContainerGenerator.ContainerFromItem(row) is not TreeViewItem item)
            {
                return null;
            }

            container = item;
            if (reveal && index + 1 < path.Count)
            {
                item.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            }
            parent = item;
        }
        return container;
    }

    private static bool FindElementPath(IEnumerable<ElementRow> rows, ElementRow selected, List<ElementRow> path)
    {
        foreach (var row in rows)
        {
            path.Add(row);
            if (ReferenceEquals(row, selected) || selected.Node != null && ReferenceEquals(row.Node, selected.Node) ||
                FindElementPath(row.Children, selected, path))
            {
                return true;
            }
            path.RemoveAt(path.Count - 1);
        }
        return false;
    }

    private void InspectorDisplaySizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_initialized)
        {
            UpdateElementHighlight();
        }
    }

    private void UpdateElementHighlight()
    {
        if (_viewModel.SelectedElement?.Node is not { } node || InspectorImage.Source is not BitmapSource frame)
        {
            ElementHighlight.Visibility = Visibility.Collapsed;
            return;
        }
        var bounds = node.Bounds;
        var viewport = ImageViewport(InspectorDisplay.ActualWidth, InspectorDisplay.ActualHeight, frame.Width, frame.Height);
        double width = _viewModel.ElementScreenWidth;
        double height = _viewModel.ElementScreenHeight;
        if (viewport.IsEmpty || width <= 0 || height <= 0 || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top ||
            Math.Abs(frame.Width / frame.Height / (width / height) - 1) > 0.08)
        {
            ElementHighlight.Visibility = Visibility.Collapsed;
            return;
        }
        double left = Math.Clamp(bounds.Left, 0, width);
        double top = Math.Clamp(bounds.Top, 0, height);
        double right = Math.Clamp(bounds.Right, left, width);
        double bottom = Math.Clamp(bounds.Bottom, top, height);
        if (right == left || bottom == top)
        {
            ElementHighlight.Visibility = Visibility.Collapsed;
            return;
        }
        Canvas.SetLeft(ElementHighlight, viewport.Left + left / width * viewport.Width);
        Canvas.SetTop(ElementHighlight, viewport.Top + top / height * viewport.Height);
        ElementHighlight.Width = (right - left) / width * viewport.Width;
        ElementHighlight.Height = (bottom - top) / height * viewport.Height;
        ElementHighlight.Visibility = Visibility.Visible;
    }

    private void CopyElement(object sender, RoutedEventArgs args)
    {
        Perform(() =>
        {
            string selector = _viewModel.ElementSelectorText();
            if (!string.IsNullOrEmpty(selector))
            {
                Clipboard.SetText(selector);
                _viewModel.StatusMessage = $"定位条件已复制。{_viewModel.ElementSelectorStatus}";
            }
        });
    }

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(MainWindowViewModel.WallRows):
                UpdateDeviceWallContentHeight();
                break;
            case nameof(MainWindowViewModel.IsWorkflowEditing):
                UpdateWorkflowDeviceVisibility();
                break;
            case nameof(MainWindowViewModel.WorkflowDevice):
            case nameof(MainWindowViewModel.WorkflowCaptureMode):
                ClearWorkflowPointer();
                UpdateWorkflowMarkers();
                break;
            case nameof(MainWindowViewModel.WorkflowElementHighlight):
            case nameof(MainWindowViewModel.WorkflowPointHighlight):
            case nameof(MainWindowViewModel.WorkflowGestureStart):
            case nameof(MainWindowViewModel.WorkflowGestureEnd):
                UpdateWorkflowMarkers();
                break;
            case nameof(MainWindowViewModel.ActiveStep) when _page == "workflow" && _viewModel.IsWorkflowEditing:
                ClearWorkflowPointer();
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (_viewModel.ActiveStep is { } row && WorkflowStepList.Items.Contains(row))
                        WorkflowStepList.ScrollIntoView(row);
                }, DispatcherPriority.Background);
                break;
        }

        if (args.PropertyName == nameof(MainWindowViewModel.ActiveTile))
        {
            EndPointer(false);
            if (_previewTile != null)
            {
                _previewTile.PropertyChanged -= PreviewTileChanged;
            }
            _previewTile = _viewModel.ActiveTile;
            if (_previewTile != null)
            {
                _previewTile.PropertyChanged += PreviewTileChanged;
            }
            if (_fullscreenRestore != null)
            {
                UpdatePreviewWidth();
            }
        }
        if (args.PropertyName == nameof(MainWindowViewModel.ActiveDisplayPreview))
        {
            if (_pointerTile is { } tile && !IsCurrentTouch(tile, _pointerEpoch, _lastPoint))
            {
                EndPointer(false);
            }
            if (_fullscreenRestore != null)
            {
                UpdatePreviewWidth();
            }
        }
        if (_dialog == "connection")
        {
            if (args.PropertyName == nameof(MainWindowViewModel.ConnectionType))
            {
                UpdateConnectionTabs();
            }
            else if (_adbImportMode && args.PropertyName is (nameof(MainWindowViewModel.AdbImportRows) or
                     nameof(MainWindowViewModel.AdbImportSelectedCount)))
            {
                UpdateAdbImportSelectionControls();
            }
        }
        if (_page == "inspector")
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedElement) &&
                !ReferenceEquals(ElementTreeView.SelectedItem, _viewModel.SelectedElement))
            {
                QueueElementSelectionSync();
            }
            if (args.PropertyName is nameof(MainWindowViewModel.ActiveTile) or nameof(MainWindowViewModel.PhoneHint) or
                nameof(MainWindowViewModel.SelectedElement) or nameof(MainWindowViewModel.ElementScreenWidth) or nameof(MainWindowViewModel.ElementScreenHeight))
            {
                UpdateElementHighlight();
            }
        }
        if (args.PropertyName == nameof(MainWindowViewModel.IsControlling) && !_viewModel.IsControlling)
        {
            EndPointer(false);
        }
    }

    private void PreviewTileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_pointerTile is { } tile && sender == tile &&
            (args.PropertyName is nameof(DeviceTile.StreamEpoch) or nameof(DeviceTile.Preview)) &&
            !IsCurrentTouch(tile, _pointerEpoch, _lastPoint))
        {
            EndPointer(false);
        }
    }

    private void OpenBatch(object sender, RoutedEventArgs args) => OpenRun("quick", "批量操作");

    private void SelectWorkflowDevices(object sender, RoutedEventArgs args) => OpenDeviceSelection("workflow");
    private void SelectAdbDevices(object sender, RoutedEventArgs args) => OpenDeviceSelection("adb");

    private void OpenDeviceSelection(string purpose)
    {
        _selectionPurpose = purpose;
        bool adb = purpose == "adb";
        _viewModel.BeginDeviceChoices(includeDisabled: adb);
        if (adb)
        {
            ResizeAdbSelectionOverlay();
            ShowOverlay("adb-selection", AdbSelectionSearchInput);
        }
        else
        {
            ShowOverlay("selection");
        }
    }

    private void ResizeAdbSelectionOverlay()
    {
        if (Overlay.ActualWidth > 0 && Overlay.ActualHeight > 0)
        {
            AdbSelectionOverlay.Width = Math.Clamp(Overlay.ActualWidth - 48, 640, 984);
            AdbSelectionOverlay.Height = Math.Clamp(Overlay.ActualHeight - 48, 340, 660);
        }
    }

    private void SelectAllAdbSelectionResults(object sender, RoutedEventArgs args) => _viewModel.SelectAllAdbChoices();

    private void ToggleAdbSelectionResults(object sender, RoutedEventArgs args) => _viewModel.ToggleAllAdbChoices();

    private void ClearAdbSelection(object sender, RoutedEventArgs args) => _viewModel.ClearAdbDeviceChoices();

    private void ConfirmSelection(object sender, RoutedEventArgs args)
    {
        if (!_viewModel.SaveDeviceChoices(allowEmpty: _dialog == "adb-selection"))
        {
            return;
        }
        if (_selectionPurpose == "workflow")
        {
            OpenRun("workflow", "运行工作流");
        }
        else if (_selectionPurpose == "workflow-trial")
        {
            OpenRun("workflow-trial", "单台试跑");
        }
        else if (_selectionPurpose == "adb-trial")
        {
            OpenRun("adb-trial", "单台试跑");
        }
        else
        {
            HideOverlay();
        }
    }

    private void TrialWorkflow(object sender, RoutedEventArgs args)
    {
        if (_viewModel.HasSelection)
        {
            OpenRun("workflow-trial", "单台试跑");
        }
        else
        {
            OpenDeviceSelection("workflow-trial");
        }
    }

    private void TrialAdb(object sender, RoutedEventArgs args) => OpenRun("adb-trial", "单台试跑");
    private void RunAdb(object sender, RoutedEventArgs args) => OpenRun("adb", "批量 ADB");

    private void OpenRun(string purpose, string title)
    {
        _runPurpose = purpose;
        bool wallBatch = purpose == "quick";
        _viewModel.PrepareRun(title, wallBatch, purpose.EndsWith("-trial", StringComparison.Ordinal));
        if (wallBatch)
        {
            ResizeWallBatchOverlay();
        }
        ShowOverlay(wallBatch ? "wall-batch" : "run");
    }

    private void ResizeWallBatchOverlay()
    {
        if (Overlay.ActualWidth > 0 && Overlay.ActualHeight > 0)
        {
            WallBatchOverlay.Width = Math.Clamp(Overlay.ActualWidth - 48, 620, 925);
            WallBatchOverlay.Height = Math.Clamp(Overlay.ActualHeight - 48, 380, 565);
        }
    }

    private async void ExecuteOverlayRun(object sender, RoutedEventArgs args)
    {
        await PerformAsync(_runPurpose switch
        {
            "quick" => _viewModel.RunQuickActionAsync,
            "workflow-trial" => () => _viewModel.RunNamedWorkflowAsync(true),
            "adb-trial" => () => _viewModel.RunAdbAsync(true),
            "adb" => () => _viewModel.RunAdbAsync(false),
            _ => () => _viewModel.RunNamedWorkflowAsync(false)
        });
        if (_runPurpose.StartsWith("adb", StringComparison.Ordinal) && _viewModel.AdbResults.Count > 0)
        {
            HideOverlay();
        }
    }

    private void CancelRun(object sender, RoutedEventArgs args) => _viewModel.CancelRun();

    private void AddWorkflow(object sender, RoutedEventArgs args) => OpenNameDialog("new-workflow", "新建工作流", "");

    private void ShowWorkflowList(object sender, RoutedEventArgs args) => Perform(() => _viewModel.ShowPopupRuleLibrary(false));
    private void ShowWorkflowPopupRules(object sender, RoutedEventArgs args) => Perform(() => _viewModel.ShowPopupRuleLibrary(true));

    private void NewPopupRuleSet(object sender, RoutedEventArgs args) => Perform(() =>
    {
        _viewModel.NewPopupRuleSet();
        ShowOverlay("popup-rule-set", PopupRuleSetNameInput);
    });

    private void EditPopupRuleSet(object sender, RoutedEventArgs args) => Perform(() =>
    {
        if (_viewModel.SelectedPopupRuleSet == null)
            return;
        _viewModel.EditPopupRuleSet();
        ShowOverlay("popup-rule-set", PopupRuleSetNameInput);
    });

    private void SavePopupRuleSet(object sender, RoutedEventArgs args) => Perform(() =>
    {
        if (_viewModel.SavePopupRuleSet())
            HideOverlay();
    });

    private void DeletePopupRuleSet(object sender, RoutedEventArgs args)
    {
        if (_viewModel.SelectedPopupRuleSet is not { } selected)
            return;
        AskForConfirmation("删除规则集", $"确定删除「{selected.Name}」及其中的规则吗？", () =>
        {
            _viewModel.RemovePopupRuleSet();
            return Task.CompletedTask;
        });
    }

    private void NewPopupRule(object sender, RoutedEventArgs args) => Perform(() =>
    {
        if (_viewModel.SelectedPopupRuleSet == null)
            return;
        _viewModel.NewPopupRule();
        ShowOverlay("popup-rule", PopupRuleNameInput);
    });

    private void EditPopupRule(object sender, RoutedEventArgs args) => Perform(() =>
    {
        if (sender is not Button { DataContext: WorkflowPopupRuleRow row })
            return;
        _viewModel.SelectedPopupRule = row;
        _viewModel.EditPopupRule();
        ShowOverlay("popup-rule", PopupRuleNameInput);
    });

    private void SavePopupRule(object sender, RoutedEventArgs args) => Perform(() =>
    {
        if (_viewModel.SavePopupRule())
            HideOverlay();
    });

    private void DeletePopupRule(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: WorkflowPopupRuleRow row })
            return;
        _viewModel.SelectedPopupRule = row;
        AskForConfirmation("删除弹窗规则", $"确定删除「{row.Name}」吗？", () =>
        {
            _viewModel.RemovePopupRule();
            return Task.CompletedTask;
        });
    }

    private void ShowWorkflowSteps(object sender, RoutedEventArgs args) => Perform(() => _viewModel.ShowWorkflowPopupBinding(false));
    private void ShowWorkflowPopupBindings(object sender, RoutedEventArgs args) => Perform(() => _viewModel.ShowWorkflowPopupBinding(true));
    private void AddWorkflowPopupBinding(object sender, RoutedEventArgs args) => Perform(() => _viewModel.AddWorkflowPopupBinding());
    private void SaveWorkflowPopupBindings(object sender, RoutedEventArgs args) => Perform(() => _viewModel.SaveWorkflowPopupBindings());

    private void RemoveWorkflowPopupBinding(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: WorkflowPopupBindingRow row })
            Perform(() => _viewModel.RemoveWorkflowPopupBinding(row));
    }

    private void InheritStepPopupRules(object sender, RoutedEventArgs args) => Perform(() => _viewModel.DisableStepPopupAutoClose = false);

    private async void RecheckWorkflowPopup(object sender, RoutedEventArgs args) => await PerformAsync(_viewModel.RecheckWorkflowPopupAsync);
    private void ContinueWorkflowPopup(object sender, RoutedEventArgs args) => Perform(() => _viewModel.ContinueWorkflowPopup());
    private void StopWorkflowPopupDevice(object sender, RoutedEventArgs args)
    {
        if (_viewModel.ActiveWorkflowPopupRunDevice is { CanStop: true } device &&
            MessageBox.Show(this, $"停止「{device.DeviceName}」当前工作流？", "停止此设备",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK &&
            _viewModel.ActiveWorkflowPopupRunDevice == device)
            Perform(_viewModel.StopWorkflowPopupDevice);
    }

    private void BeginWorkflowPopupRuleDraft(object sender, RoutedEventArgs args) => Perform(() => _viewModel.BeginWorkflowPopupRuleDraft());
    private void SaveWorkflowPopupRuleDraft(object sender, RoutedEventArgs args) => Perform(() => _viewModel.SaveWorkflowPopupRuleDraft());
    private void CancelWorkflowPopupRuleDraft(object sender, RoutedEventArgs args) => Perform(() => _viewModel.CancelWorkflowPopupRuleDraft());

    private void OpenWorkflowEditor(object sender, RoutedEventArgs args) => Perform(_viewModel.BeginWorkflowEditing);

    private void ClearWorkflowSearch(object sender, RoutedEventArgs args)
    {
        WorkflowSearchInput.Clear();
        WorkflowSearchInput.Focus();
    }

    private void WorkflowDirectoryKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || WorkflowDirectory.SelectedItem is null)
            return;

        args.Handled = true;
        Perform(_viewModel.BeginWorkflowEditing);
    }

    private void OpenWorkflowFromList(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(WorkflowDirectory, source) is ListBoxItem)
            Perform(_viewModel.BeginWorkflowEditing);
    }

    private void BackToWorkflowDirectory(object sender, RoutedEventArgs args)
    {
        if (_viewModel.HasUnsavedWorkflowChanges)
        {
            AskForConfirmation("放弃未保存的修改", "返回工作流列表会放弃本次未保存的修改。是否继续？", () =>
            {
                _viewModel.CancelWorkflowEditing();
                return Task.CompletedTask;
            });
            return;
        }
        _viewModel.CancelWorkflowEditing();
    }

    private void UpdateWorkflowDeviceVisibility()
    {
        bool visible = _page == "workflow" && _viewModel.IsWorkflowEditing;
        if (!visible)
            ClearWorkflowPointer();
        _viewModel.SetWorkflowDevicePageVisible(visible);
    }

    private async void WorkflowDeviceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_initialized && _page == "workflow" && _viewModel.IsWorkflowEditing &&
            sender is ComboBox { SelectedItem: DeviceTile tile } && !ReferenceEquals(tile, _viewModel.WorkflowDevice))
        {
            ClearWorkflowPointer();
            await PerformAsync(() => _viewModel.SelectWorkflowDeviceAsync(tile));
        }
    }

    private async void ReconnectWorkflowDevice(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.ReconnectWorkflowDeviceAsync);

    private void ChangeWorkflowCaptureMode(object sender, RoutedEventArgs args)
    {
        if (sender is RadioButton { Tag: string mode })
            Perform(() => _viewModel.SetWorkflowCaptureMode(mode));
    }

    private async void InstallWorkflowElementAgent(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.InstallWorkflowElementAgentAsync);

    private async void CycleWorkflowElement(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.CycleWorkflowElementAsync);

    private void ChooseWorkflowApp(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: InstalledLauncherApp app })
            Perform(() => _viewModel.ApplyWorkflowAppChoice(app));
    }

    private async void WorkflowPhoneNavigation(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string text } && int.TryParse(text, out int keyCode))
            await PerformAsync(() => _viewModel.SendWorkflowNavigationKeyAsync(keyCode));
    }

    private async void ValidateWorkflowLocator(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.ValidateWorkflowLocatorAsync);

    private async void LoadMoreWorkflowLocatorCandidates(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.LoadMoreWorkflowLocatorCandidatesAsync);

    private void ToggleWorkflowLocatorComparison(object sender, RoutedEventArgs args) => Perform(_viewModel.ToggleWorkflowLocatorComparison);

    private async void UseWorkflowLocatorCandidate(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.UseWorkflowLocatorCandidateAsync);

    private async void UsePickedWorkflowScope(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.UsePickedWorkflowScopeAsync);

    private async void OpenWorkflowRelationCandidates(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string kind })
            return;
        await PerformAsync(() => _viewModel.OpenWorkflowRelationCandidatesAsync(kind));
        if (_viewModel.IsWorkflowRelationPickerOpen && _viewModel.WorkflowRelationCandidateKind == kind)
            WorkflowRelationPicker.BringIntoView();
    }

    private async void UseWorkflowRelationCandidate(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.UseWorkflowRelationCandidateAsync);

    private void CloseWorkflowRelationCandidates(object sender, RoutedEventArgs args) => Perform(_viewModel.CloseWorkflowRelationCandidates);

    private void AddWorkflowRelation(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string kind })
            Perform(() => _viewModel.AddWorkflowRelation(kind: kind));
    }

    private void AddPickedWorkflowRelation(object sender, RoutedEventArgs args) => Perform(() => _viewModel.AddWorkflowRelation(fromPoint: true));

    private void RemoveWorkflowRelation(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: WorkflowRelationEditor editor })
            Perform(() => _viewModel.RemoveWorkflowRelation(editor));
    }

    private void MoveWorkflowRelation(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: WorkflowRelationEditor editor, Tag: string direction })
            Perform(() => _viewModel.MoveWorkflowRelation(editor, direction == "-1" ? -1 : 1));
    }

    private void ApplyVerifiedWorkflowLocator(object sender, RoutedEventArgs args) => Perform(_viewModel.ApplyVerifiedWorkflowLocator);

    private async void UseWorkflowClickableAncestor(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.UseWorkflowClickableAncestorAsync);

    private async void TryWorkflowSwipe(object sender, RoutedEventArgs args) =>
        await PerformAsync(_viewModel.TryWorkflowSwipeAsync);

    private async void WorkflowPhonePress(object sender, MouseButtonEventArgs args)
    {
        if (_page != "workflow" || !_viewModel.IsWorkflowEditing || _viewModel.WorkflowDevice is not { } tile ||
            _viewModel.WorkflowDisplayPreview is not { } preview ||
            !TryWorkflowPoint(args.GetPosition(WorkflowPhoneSurface), clamp: false, out var point))
            return;

        args.Handled = true;
        if (_viewModel.WorkflowCaptureMode == "element")
        {
            await PerformAsync(() => _viewModel.PickWorkflowElementAsync(point));
        }
        else if (WorkflowPhoneSurface.CaptureMouse())
        {
            _workflowPointer = (tile, tile.StreamEpoch, preview, _viewModel.WorkflowDisplayEpoch,
                _viewModel.WorkflowCaptureMode, point, Environment.TickCount64);
            UpdateWorkflowMarkers(point);
        }
    }

    private void WorkflowPhoneMove(object sender, MouseEventArgs args)
    {
        if (_workflowPointer is { Mode: "trajectory" } &&
            TryWorkflowPoint(args.GetPosition(WorkflowPhoneSurface), clamp: true, out var point))
            UpdateWorkflowMarkers(point);
    }

    private async void WorkflowPhoneRelease(object sender, MouseButtonEventArgs args)
    {
        if (_workflowPointer is not { } pointer)
            return;

        args.Handled = true;
        ClearWorkflowPointer();
        if (!ReferenceEquals(_viewModel.WorkflowDevice, pointer.Tile) || pointer.Tile.StreamEpoch != pointer.WallEpoch ||
            !ReferenceEquals(_viewModel.WorkflowDisplayPreview, pointer.Preview) || _viewModel.WorkflowDisplayEpoch != pointer.PreviewEpoch ||
            _viewModel.WorkflowCaptureMode != pointer.Mode ||
            !TryWorkflowPoint(args.GetPosition(WorkflowPhoneSurface), clamp: true, out var point))
            return;

        int duration = (int)Math.Clamp(Environment.TickCount64 - pointer.BeganAt, 1, 10_000);
        if (pointer.Mode == "trajectory")
            Perform(() => _viewModel.CaptureWorkflowTrajectory(pointer.Start, point, duration));
        else if (pointer.Mode == "control")
            await PerformAsync(() => _viewModel.OperateWorkflowPhoneAsync(pointer.Start, point, duration));
    }

    private void WorkflowPhoneCaptureLost(object sender, MouseEventArgs args)
    {
        _workflowPointer = null;
        UpdateWorkflowMarkers();
    }

    private void ClearWorkflowPointer()
    {
        _workflowPointer = null;
        if (WorkflowPhoneSurface.IsMouseCaptured)
            WorkflowPhoneSurface.ReleaseMouseCapture();
    }

    private Rect WorkflowViewport() =>
        WorkflowPhoneImage.Source is BitmapSource frame && ReferenceEquals(frame, _viewModel.WorkflowDisplayPreview)
            ? ImageViewport(WorkflowPhoneSurface.ActualWidth, WorkflowPhoneSurface.ActualHeight, frame.Width, frame.Height)
            : Rect.Empty;

    private bool TryWorkflowPoint(Point position, bool clamp, out Point point)
    {
        var viewport = WorkflowViewport();
        point = default;
        if (viewport.IsEmpty || (!clamp && (!viewport.Contains(position) || position.X >= viewport.Right || position.Y >= viewport.Bottom)))
            return false;
        point = new Point(Math.Clamp((position.X - viewport.Left) / viewport.Width, 0, 1),
            Math.Clamp((position.Y - viewport.Top) / viewport.Height, 0, 1));
        return true;
    }

    private void WorkflowPhoneSurfaceResized(object sender, SizeChangedEventArgs args) => UpdateWorkflowMarkers();

    private void WorkflowPhoneImageChanged(object sender, DataTransferEventArgs args)
    {
        if (_workflowPointer is { } pointer && !ReferenceEquals(pointer.Preview, WorkflowPhoneImage.Source))
            ClearWorkflowPointer();
        UpdateWorkflowMarkers();
    }

    private void UpdateWorkflowMarkers(Point? current = null)
    {
        if (WorkflowPointMarker == null || WorkflowHitMarker == null || !_initialized)
            return;
        var viewport = WorkflowViewport();
        WorkflowHitMarker.Visibility = Visibility.Collapsed;
        WorkflowPointMarker.Visibility = Visibility.Collapsed;
        WorkflowSwipeLine.Visibility = WorkflowSwipeStart.Visibility = WorkflowSwipeEnd.Visibility = Visibility.Collapsed;
        if (viewport.IsEmpty)
            return;

        if (_viewModel.WorkflowCaptureMode == "element")
        {
            var target = _viewModel.WorkflowElementHighlight;
            var point = _viewModel.WorkflowPointHighlight;
            ShowHighlight(WorkflowHitMarker, target);
            if (point != target)
                ShowHighlight(WorkflowPointMarker, point);
        }
        if (_viewModel.WorkflowCaptureMode != "trajectory")
            return;

        var start = current.HasValue ? _workflowPointer?.Start : _viewModel.WorkflowGestureStart;
        var end = current ?? _viewModel.WorkflowGestureEnd;
        if (start is not { } from || end is not { } to)
            return;
        var first = Position(from);
        var second = Position(to);
        WorkflowSwipeLine.X1 = first.X;
        WorkflowSwipeLine.Y1 = first.Y;
        WorkflowSwipeLine.X2 = second.X;
        WorkflowSwipeLine.Y2 = second.Y;
        Canvas.SetLeft(WorkflowSwipeStart, first.X - WorkflowSwipeStart.Width / 2);
        Canvas.SetTop(WorkflowSwipeStart, first.Y - WorkflowSwipeStart.Height / 2);
        Canvas.SetLeft(WorkflowSwipeEnd, second.X - WorkflowSwipeEnd.Width / 2);
        Canvas.SetTop(WorkflowSwipeEnd, second.Y - WorkflowSwipeEnd.Height / 2);
        WorkflowSwipeLine.Visibility = WorkflowSwipeStart.Visibility = WorkflowSwipeEnd.Visibility = Visibility.Visible;

        Point Position(Point relative) => new(viewport.Left + relative.X * viewport.Width,
            viewport.Top + relative.Y * viewport.Height);

        void ShowHighlight(FrameworkElement marker, Rect bounds)
        {
            if (bounds.IsEmpty)
                return;
            var origin = Position(bounds.TopLeft);
            Canvas.SetLeft(marker, origin.X);
            Canvas.SetTop(marker, origin.Y);
            marker.Width = bounds.Width * viewport.Width;
            marker.Height = bounds.Height * viewport.Height;
            marker.Visibility = Visibility.Visible;
        }
    }

    private void RenameWorkflow(object sender, RoutedEventArgs args)
    {
        if (_viewModel.ActiveWorkflow is { } workflow)
        {
            OpenNameDialog("rename-workflow", "重命名工作流", workflow.Name);
        }
    }

    private void DeleteWorkflow(object sender, RoutedEventArgs args)
    {
        if (_viewModel.ActiveWorkflow is { } workflow)
        {
            AskForConfirmation("删除工作流", $"确认删除「{workflow.Name}」？", () =>
            {
                _viewModel.RemoveWorkflow();
                return Task.CompletedTask;
            });
        }
    }

    private void AddWorkflowStep(object sender, RoutedEventArgs args) => Perform(_viewModel.AddStep);
    private void SaveWorkflowStep(object sender, RoutedEventArgs args) => Perform(_viewModel.SaveStep);
    private void ConfirmWorkflowStep(object sender, RoutedEventArgs args) => Perform(_viewModel.ConfirmStep);

    private void MoveWorkflowStep(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: WorkflowStepRow row, Tag: string tag } && int.TryParse(tag, out int offset))
        {
            Perform(() => _viewModel.MoveStep(row.Index, offset));
        }
    }

    private void DeleteWorkflowStep(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: WorkflowStepRow row })
        {
            Perform(() => _viewModel.RemoveStep(row.Index));
        }
    }

    private void AddAdbTemplate(object sender, RoutedEventArgs args) => OpenNameDialog("adb", "新建命令模板", "");
    private void SaveAdbTemplate(object sender, RoutedEventArgs args) => Perform(_viewModel.SaveCurrentAdbTemplate);

    private void OpenNameDialog(string purpose, string title, string initial)
    {
        _namePurpose = purpose;
        _viewModel.NameDialogTitle = title;
        _viewModel.DraftName = initial;
        _viewModel.NameFeedback = "";
        _viewModel.RefreshNameDialog();
        ShowOverlay("name", NameDialogInput);
        NameDialogInput.SelectAll();
    }

    private void ConfirmName(object sender, RoutedEventArgs args)
    {
        Perform(() =>
        {
            bool saved = _namePurpose == "adb" ? _viewModel.SaveNewAdbTemplate() : _viewModel.SaveWorkflowName(_namePurpose == "rename-workflow");
            if (saved)
            {
                HideOverlay();
            }
        });
    }

    private void ResetSettings(object sender, RoutedEventArgs args) => _viewModel.ResetSettingsDraft();
    private void ApplyDensePreviewPreset(object sender, RoutedEventArgs args) => _viewModel.ApplyDensePreviewPreset();
    private async void SaveSettings(object sender, RoutedEventArgs args) => await PerformAsync(_viewModel.SaveSettingsAsync);

    private void OpenDataFolder(object sender, RoutedEventArgs args)
    {
        Perform(() => Process.Start(new ProcessStartInfo { FileName = _viewModel.DataDirectory, UseShellExecute = true }));
    }

    private async void ClearLocalCache(object sender, RoutedEventArgs args)
    {
        ClearLocalCacheButton.IsEnabled = false;
        InitializeDataButton.IsEnabled = false;
        _viewModel.StatusMessage = "正在清理缓存…";
        try
        {
            await PerformAsync(async () => _viewModel.StatusMessage = await _viewModel.ClearLocalCacheAsync());
        }
        finally
        {
            ClearLocalCacheButton.IsEnabled = true;
            InitializeDataButton.IsEnabled = true;
        }
    }

    private void OpenDataReset(object sender, RoutedEventArgs args)
    {
        _viewModel.StatusMessage = "";
        DataResetTitle.Text = "初始化数据";
        DataResetFeedback.Text = "";
        DataResetVerification.Visibility = Visibility.Collapsed;
        DataResetInput.Clear();
        DataResetActions.IsEnabled = true;
        DataResetInput.IsEnabled = true;
        ContinueDataResetButton.Visibility = Visibility.Visible;
        ConfirmDataResetButton.Visibility = Visibility.Collapsed;
        ConfirmDataResetButton.IsEnabled = false;
        ShowOverlay("data-reset", CancelDataResetButton);
    }

    private void ContinueDataReset(object sender, RoutedEventArgs args)
    {
        DataResetTitle.Text = "确认初始化";
        DataResetVerification.Visibility = Visibility.Visible;
        ContinueDataResetButton.Visibility = Visibility.Collapsed;
        ConfirmDataResetButton.Visibility = Visibility.Visible;
        DataResetInput.Focus();
    }

    private void DataResetInputChanged(object sender, TextChangedEventArgs args) =>
        ConfirmDataResetButton.IsEnabled = string.Equals(DataResetInput.Text.Trim(), "初始化", StringComparison.Ordinal);

    private void ConfirmDataReset(object sender, RoutedEventArgs args)
    {
        if (!DataResetActions.IsEnabled || !ConfirmDataResetButton.IsVisible || !ConfirmDataResetButton.IsEnabled)
            return;

        DataResetActions.IsEnabled = false;
        DataResetInput.IsEnabled = false;
        DataResetFeedback.Text = "正在准备初始化…";
        try
        {
            ((App)Application.Current).RequestDataReset();
        }
        catch (Exception error)
        {
            DataResetActions.IsEnabled = true;
            DataResetInput.IsEnabled = true;
            DataResetFeedback.Text = $"无法启动初始化。{error.Message}";
            DataResetInput.Focus();
        }
    }

    private void AskForConfirmation(string title, string message, Func<Task> confirm)
    {
        _viewModel.ConfirmTitle = title;
        _viewModel.ConfirmMessage = message;
        _viewModel.RefreshConfirmation();
        _confirmation = confirm;
        ShowOverlay("confirmation");
    }

    private async void ConfirmDialogAction(object sender, RoutedEventArgs args)
    {
        var action = _confirmation;
        _confirmation = null;
        HideOverlay();
        if (action != null)
        {
            await PerformAsync(action);
        }
    }

    private void CloseOverlay(object sender, RoutedEventArgs args) => TryCloseOverlay();

    private void TryCloseOverlay()
    {
        if (_dialog is ("run" or "wall-batch") && !_viewModel.RunActionsEnabled ||
            _dialog == "connection" && (_savingAdbImport || !_viewModel.ConnectionActionsEnabled) ||
            _dialog == "data-reset" && !DataResetActions.IsEnabled)
        {
            return;
        }
        _confirmation = null;
        HideOverlay();
    }

    private void ShowOverlay(string dialog, Control? focus = null)
    {
        FinishDeviceWallSelection(cancel: true);
        if (_dialog == "connection" && dialog != "connection")
        {
            SetAdbImportMode(false);
            _viewModel.EndAdbImport();
            _viewModel.EndConnectionDiscovery();
        }
        if (Overlay.Visibility != Visibility.Visible)
        {
            _modalReturnFocus = Keyboard.FocusedElement;
        }
        _dialog = dialog;
        ConnectionOverlay.Visibility = dialog == "connection" ? Visibility.Visible : Visibility.Collapsed;
        RunOverlay.Visibility = dialog == "run" ? Visibility.Visible : Visibility.Collapsed;
        WallBatchOverlay.Visibility = dialog == "wall-batch" ? Visibility.Visible : Visibility.Collapsed;
        SelectionOverlay.Visibility = dialog == "selection" ? Visibility.Visible : Visibility.Collapsed;
        AdbSelectionOverlay.Visibility = dialog == "adb-selection" ? Visibility.Visible : Visibility.Collapsed;
        NameOverlay.Visibility = dialog == "name" ? Visibility.Visible : Visibility.Collapsed;
        PopupRuleSetOverlay.Visibility = dialog == "popup-rule-set" ? Visibility.Visible : Visibility.Collapsed;
        PopupRuleOverlay.Visibility = dialog == "popup-rule" ? Visibility.Visible : Visibility.Collapsed;
        ConfirmationOverlay.Visibility = dialog == "confirmation" ? Visibility.Visible : Visibility.Collapsed;
        DataResetOverlay.Visibility = dialog == "data-reset" ? Visibility.Visible : Visibility.Collapsed;
        DeviceMetadataOverlay.Visibility = dialog == "device-metadata" ? Visibility.Visible : Visibility.Collapsed;
        DevicePropertiesOverlay.Visibility = dialog == "device-properties" ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
        Workspace.IsEnabled = false;
        if (focus != null)
        {
            focus.Focus();
        }
        else
        {
            Overlay.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    private void HideOverlay()
    {
        if (_dialog == "connection")
        {
            SetAdbImportMode(false);
            _viewModel.EndAdbImport();
            _viewModel.EndConnectionDiscovery();
        }
        if (_dialog == "adb-selection")
        {
            _viewModel.EndAdbDeviceChoices();
        }
        _devicePropertiesRequest?.Cancel();
        _devicePropertiesRequest = null;
        _deviceDialogTile = null;
        _dialog = "";
        Overlay.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        if (_modalReturnFocus != null)
        {
            Keyboard.Focus(_modalReturnFocus);
            _modalReturnFocus = null;
        }
    }

    private void Perform(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            _viewModel.StatusMessage = error.Message;
        }
    }

    private async Task PerformAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error)
        {
            _viewModel.StatusMessage = error.Message;
        }
    }
}
