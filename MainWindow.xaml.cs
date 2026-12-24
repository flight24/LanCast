using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using FormsScreen = System.Windows.Forms.Screen;

namespace LanCast;

public partial class MainWindow : Window
{
    private readonly DlnaController _controller = new();
    private CancellationTokenSource? _discoveryCancellation;
    private ScreenStreamServer? _streamServer;
    private IReadOnlyList<DlnaRenderer> _renderers = [];
    private bool _busy;
    private bool _previewUpdating;
    private WgcScreenCapture? _previewCapture;
    private readonly DispatcherTimer _previewTimer;
    private readonly DispatcherTimer _discoveryTimer;
    private bool _discovering;
    private bool _closed;
    private DlnaRenderer? _activeRenderer;

    public MainWindow()
    {
        InitializeComponent();
        QualitySelector.ItemsSource = StreamQuality.Presets;
        QualitySelector.SelectedItem = StreamQuality.FullHd30;
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _previewTimer.Tick += async (_, _) => await UpdateScreenPreviewAsync();
        _discoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _discoveryTimer.Tick += async (_, _) => await DiscoverDevicesAsync(true);
        ScreenSelector.ItemsSource = FormsScreen.AllScreens
            .Select(screen => new ScreenChoice(screen, screen.Primary ? $"主显示器 · {screen.DeviceName}" : screen.DeviceName))
            .ToArray();
        if (ScreenSelector.Items.Count > 0) ScreenSelector.SelectedIndex = 0;
        Loaded += async (_, _) =>
        {
            _ = CaptureWindowPrivacy.TryExcludeFromScreenCapture(new WindowInteropHelper(this).Handle);
            _previewTimer.Start();
            _discoveryTimer.Start();
            await UpdateScreenPreviewAsync();
            await DiscoverDevicesAsync();
        };
        Closed += async (_, _) =>
        {
            _previewTimer.Stop();
            _closed = true;
            _discoveryTimer.Stop();
            _previewCapture?.Dispose();
            _discoveryCancellation?.Cancel();
            if (_streamServer is not null) await _streamServer.DisposeAsync();
            _controller.Dispose();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        const int useImmersiveDarkMode = 20;
        const int useImmersiveDarkModeBefore20H1 = 19;
        const int borderColor = 34;
        const int captionColor = 35;
        const int textColor = 36;
        const int noColor = unchecked((int)0xFFFFFFFE);
        var handle = new WindowInteropHelper(this).Handle;

        if (DwmSetWindowAttribute(handle, useImmersiveDarkMode, 1, sizeof(int)) < 0)
            _ = DwmSetWindowAttribute(handle, useImmersiveDarkModeBefore20H1, 1, sizeof(int));

        _ = DwmSetWindowAttribute(handle, borderColor, noColor, sizeof(int));
        _ = DwmSetWindowAttribute(handle, captionColor, noColor, sizeof(int));
        _ = DwmSetWindowAttribute(handle, textColor, 0x00FFF3F4, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, in int value, int valueSize);

    private void ScreenSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ScreenSelector.SelectedItem is not ScreenChoice choice) return;
        ResolutionText.Text = $"{choice.Screen.Bounds.Width} × {choice.Screen.Bounds.Height}";
        _previewCapture?.Dispose();
        _previewCapture = null;
        if (IsLoaded) _ = UpdateScreenPreviewAsync();
    }

    private async Task UpdateScreenPreviewAsync()
    {
        if (_previewUpdating || ScreenSelector.SelectedItem is not ScreenChoice choice) return;
        _previewUpdating = true;
        try
        {
            _previewCapture ??= await WgcScreenCapture.CreateAsync(choice.Screen, maximumWidth: 1280);
            var pixels = _previewCapture.CaptureFrame();
            var width = _previewCapture.Width;
            var height = _previewCapture.Height;
            var preview = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            preview.Freeze();
            if (ScreenSelector.SelectedItem is ScreenChoice current && current.Screen.DeviceName == choice.Screen.DeviceName)
            {
                ScreenPreview.Source = preview;
                ScreenPreview.Visibility = Visibility.Visible;
                // The badge describes the selected monitor, not the downscaled preview buffer.
                ResolutionText.Text = $"{choice.Screen.Bounds.Width} × {choice.Screen.Bounds.Height}";
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception exception)
        {
            ScreenPreview.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewMessage.Text = "预览采集失败";
            ActionStatus.Text = exception.Message;
        }
        finally
        {
            _previewUpdating = false;
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await DiscoverDevicesAsync();

    private async Task DiscoverDevicesAsync(bool automatic = false)
    {
        if (_busy || _discovering || _closed) return;
        _discovering = true;
        var selectedId = (DeviceList.SelectedItem as DlnaRenderer)?.Id;
        _discoveryCancellation?.Cancel();
        _discoveryCancellation?.Dispose();
        _discoveryCancellation = new CancellationTokenSource();
        var token = _discoveryCancellation.Token;
        RefreshButton.IsEnabled = false;
        if (!automatic && _streamServer is null)
        {
            DeviceCount.Text = "正在搜索局域网设备…";
            SetNetworkStatus("正在搜索设备", "#F1C66A");
        }
        try
        {
            var found = await DlnaDiscovery.FindRenderersAsync(queryCapabilities: false, cancellationToken: token);
            if (_closed) return;
            // Do not change the device being controlled during an active cast.
            var next = _activeRenderer is not null && !found.Any(item => item.Id == _activeRenderer.Id)
                ? found.Append(_activeRenderer).ToArray() : found;
            if (!_renderers.Select(item => (item.Id, item.Name, item.ControlUrl)).SequenceEqual(
                    next.Select(item => (item.Id, item.Name, item.ControlUrl))))
            {
                _renderers = next;
                DeviceList.ItemsSource = _renderers;
                DeviceList.SelectedItem = _renderers.FirstOrDefault(item => item.Id == (_activeRenderer?.Id ?? selectedId))
                    ?? _renderers.FirstOrDefault();
            }
            DeviceCount.Text = $"已发现 {found.Count} 台设备 · 每 5 秒自动刷新";
            if (automatic || _streamServer is not null) return;
            if (_renderers.Count == 0)
            {
                DeviceCount.Text = "暂未发现 DLNA 播放设备";
                ActionStatus.Text = "确认电视已开机、开启 DLNA，并位于同一局域网（网线或 Wi-Fi）。检查以太网网络配置为专用网络。";
                SetNetworkStatus("未找到设备", "#F1C66A");
            }
            else
            {
                DeviceCount.Text = $"已发现 {_renderers.Count} 台投放设备";
                ActionStatus.Text = "选择一台电视，开始共享屏幕。";
                SetNetworkStatus("设备已就绪", "#B7F36B");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (automatic) return;
            DeviceCount.Text = "搜索失败，请检查网络连接";
            ActionStatus.Text = exception.Message;
            SetNetworkStatus("网络异常", "#F18080");
        }
        finally
        {
            _discovering = false;
            RefreshButton.IsEnabled = !_busy;
        }
    }

    private async void CastButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || ScreenSelector.SelectedItem is not ScreenChoice screen || DeviceList.SelectedItem is not DlnaRenderer renderer)
        {
            if (DeviceList.SelectedItem is not DlnaRenderer) ActionStatus.Text = "请先搜索并选择一台 DLNA 接收设备。";
            return;
        }

        SetBusy(true);
        _activeRenderer = renderer;
        _previewTimer.Stop();
        PreviewMessage.Text = "正在启动屏幕采集…";
        PreviewPlaceholder.Visibility = Visibility.Visible;
        ScreenPreview.Visibility = Visibility.Collapsed;
        ActionStatus.Text = "正在启动高清屏幕采集…";
        SetNetworkStatus("准备投送", "#F1C66A");
        try
        {
            ActionStatus.Text = $"正在查询「{renderer.Name}」支持的 DLNA 视频格式…";
            var mediaProtocolInfo = await _controller.SelectVideoProtocolInfoAsync(renderer);
            _streamServer = await ScreenStreamServer.StartAsync(screen.Screen, receiverUrl: renderer.ControlUrl,
                mediaProtocolInfo: mediaProtocolInfo, quality: QualitySelector.SelectedItem as StreamQuality);
            _streamServer.FrameCaptured += ShowCapturedFrame;
            _streamServer.CaptureFailed += exception => Dispatcher.BeginInvoke(() =>
            {
                ActionStatus.Text = $"屏幕采集已停止：{exception.Message}";
                SetNetworkStatus("屏幕采集或编码异常", "#F18080");
                CastButton.Visibility = Visibility.Visible;
                StopButton.Visibility = Visibility.Collapsed;
                var failedStream = _streamServer;
                _streamServer = null;
                _activeRenderer = null;
                QualitySelector.IsEnabled = !_busy;
                DeviceList.IsEnabled = !_busy;
                _previewTimer.Start();
                if (failedStream is not null) _ = failedStream.DisposeAsync();
                _ = UpdateScreenPreviewAsync();
            });
            ActionStatus.Text = $"正在连接“{renderer.Name}”… 如电视弹出确认提示，请使用遥控器同意。";
            await _controller.PlayAsync(renderer, _streamServer.MediaUrl, _streamServer.MediaProtocolInfo);
            CastButton.Visibility = Visibility.Collapsed;
            StopButton.Visibility = Visibility.Visible;
            var encoderDescription = $"FFmpeg {_streamServer.EncoderName} · {_streamServer.Quality.DisplayName}";
            ActionStatus.Text = $"正在投送到「{renderer.Name}」· {encoderDescription}。电脑与电视请保持连接同一局域网。";
            SetNetworkStatus("正在投送", "#B7F36B");
        }
        catch (Exception exception)
        {
            if (_streamServer is not null)
            {
                await _streamServer.DisposeAsync();
                _streamServer = null;
            }
            _previewTimer.Start();
            await UpdateScreenPreviewAsync();
            ActionStatus.Text = ToUserMessage(exception);
            SetNetworkStatus("投送未能开始", "#F18080");
        }
        finally
        {
            SetBusy(false);
            if (_streamServer is null) _activeRenderer = null;
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        if (_activeRenderer is DlnaRenderer renderer)
        {
            try { await _controller.StopAsync(renderer); }
            catch (Exception exception) { ActionStatus.Text = $"已关闭电脑串流；电视：{ToUserMessage(exception)}"; }
        }
        if (_streamServer is not null) await _streamServer.DisposeAsync();
        _streamServer = null;
        _activeRenderer = null;
        CastButton.Visibility = Visibility.Visible;
        StopButton.Visibility = Visibility.Collapsed;
        _previewTimer.Start();
        await UpdateScreenPreviewAsync();
        if (DeviceList.SelectedItem is not DlnaRenderer) ActionStatus.Text = "投送已停止。";
        SetNetworkStatus("准备就绪", "#828094");
        SetBusy(false);
    }

    private void ShowCapturedFrame(byte[] pixels, int width, int height)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded || _streamServer is null) return;
            ScreenPreview.Source = CreatePreview(pixels, width, height);
            ScreenPreview.Visibility = Visibility.Visible;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
        });
    }

    private void LicensesButton_Click(object sender, RoutedEventArgs e) => new LicensesWindow { Owner = this }.ShowDialog();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static BitmapSource CreatePreview(byte[] pixels, int width, int height)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CastButton.IsEnabled = !busy;
        StopButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        ScreenSelector.IsEnabled = !busy;
        QualitySelector.IsEnabled = !busy && _streamServer is null;
        DeviceList.IsEnabled = !busy && _streamServer is null;
    }

    private void SetNetworkStatus(string message, string color)
    {
        NetworkStatus.Text = message;
        NetworkDot.Fill = new BrushConverter().ConvertFromString(color) as System.Windows.Media.Brush;
    }

    private static string ToUserMessage(Exception exception)
    {
        if (exception is System.Net.Http.HttpRequestException)
            return "电视暂时无法连接。请检查网络，或在电视上打开 DLNA / 媒体投放。";
        return exception.Message;
    }

    private sealed record ScreenChoice(FormsScreen Screen, string DeviceName);
}
