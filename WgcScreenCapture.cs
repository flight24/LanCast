using System.Runtime.InteropServices;
using OpenCvSharp;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace LanCast;

/// <summary>WGC GPU capture, Windows readback, OpenCV resize; no OpenCV video codec APIs.</summary>
public sealed class WgcScreenCapture : IDisposable
{
    private readonly object _gate = new();
    private readonly SharpDX.Direct3D11.Device _nativeDevice;
    private readonly IDirect3DDevice _device;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _maximumWidth;
    private readonly int _maximumHeight;
    private byte[]? _latest;
    private Exception? _failure;
    private int _processing;
    private bool _disposed;

    private WgcScreenCapture(System.Windows.Forms.Screen screen, int maximumWidth, int maximumHeight)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("此 Windows 不支持 WGC 屏幕采集。");
        _maximumWidth = maximumWidth;
        _maximumHeight = maximumHeight;
        var bounds = screen.Bounds;
        var monitor = MonitorFromPoint(new NativePoint(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), 2);
        var className = MarshalString.FromManaged("Windows.Graphics.Capture.GraphicsCaptureItem");
        IntPtr factory = IntPtr.Zero;
        IntPtr item = IntPtr.Zero;
        try
        {
            var factoryId = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref factoryId, out factory));
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory);
            try
            {
                var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
                interop.CreateForMonitor(monitor, ref itemId, out item);
                _item = MarshalInterface<GraphicsCaptureItem>.FromAbi(item);
            }
            finally { Marshal.ReleaseComObject(interop); }
        }
        finally
        {
            if (item != IntPtr.Zero) Marshal.Release(item);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            MarshalString.DisposeAbi(className);
        }

        _nativeDevice = new SharpDX.Direct3D11.Device(SharpDX.Direct3D.DriverType.Hardware,
            SharpDX.Direct3D11.DeviceCreationFlags.BgraSupport);
        using var dxgi = _nativeDevice.QueryInterface<SharpDX.DXGI.Device>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var device));
        try { _device = MarshalInterface<IDirect3DDevice>.FromAbi(device); }
        finally { Marshal.Release(device); }
        // A single queued WGC surface prevents capture from accumulating stale
        // desktop frames when CPU readback or OpenCV resize is briefly behind.
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, _item.Size);
        _pool.FrameArrived += FrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = true;
        _item.Closed += ItemClosed;
        _session.StartCapture();
    }

    public int Width { get; private set; }
    public int Height { get; private set; }

    public static async Task<WgcScreenCapture> CreateAsync(System.Windows.Forms.Screen screen,
        int maximumWidth = 1920, CancellationToken cancellationToken = default, int maximumHeight = int.MaxValue)
    {
        var capture = new WgcScreenCapture(screen, maximumWidth, maximumHeight);
        try
        {
            await capture._firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return capture;
        }
        catch { capture.Dispose(); throw; }
    }

    private async void FrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (Interlocked.Exchange(ref _processing, 1) != 0)
        {
            using var skippedFrame = sender.TryGetNextFrame();
            return;
        }
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null || _disposed) return;
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore);
            var buffer = new Windows.Storage.Streams.Buffer(checked((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4)));
            bitmap.CopyToBuffer(buffer);
            var pixels = new byte[buffer.Length];
            using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
            using var source = Mat.FromPixelData(bitmap.PixelHeight, bitmap.PixelWidth, MatType.CV_8UC4, pixels);
            var scale = Math.Min(1.0, Math.Min((double)_maximumWidth / bitmap.PixelWidth, (double)_maximumHeight / bitmap.PixelHeight));
            var width = Math.Max(2, (int)(bitmap.PixelWidth * scale)) & ~1;
            var height = Math.Max(2, (int)(bitmap.PixelHeight * scale)) & ~1;
            var output = new byte[checked(width * height * 4)];
            if (width == bitmap.PixelWidth && height == bitmap.PixelHeight)
            {
                // Most displays already fit the encoder limit. Avoid needlessly
                // running a full-resolution OpenCV resize at 30 fps.
                System.Buffer.BlockCopy(pixels, 0, output, 0, output.Length);
            }
            else
            {
                using var resized = new Mat();
                Cv2.Resize(source, resized, new OpenCvSharp.Size(width, height), 0, 0,
                    width < bitmap.PixelWidth ? InterpolationFlags.Area : InterpolationFlags.Nearest);
                Marshal.Copy(resized.Data, output, 0, output.Length);
            }
            lock (_gate)
            {
                if (_disposed) return;
                // Keep output dimensions fixed while an encoder session is active.
                if (_latest is not null && (Width != width || Height != height))
                    throw new InvalidOperationException("显示器分辨率已变化，请重新开始投送。");
                Width = width;
                Height = height;
                _latest = output;
            }
            _firstFrame.TrySetResult();
        }
        catch (Exception exception)
        {
            lock (_gate) { if (!_disposed) _failure = exception; }
            _firstFrame.TrySetException(exception);
        }
        finally { Interlocked.Exchange(ref _processing, 0); }
    }

    private void ItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_gate) _failure = new InvalidOperationException("WGC 采集显示器已断开。");
    }

    public byte[] CaptureFrame()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failure is not null) throw new InvalidOperationException("WGC/OpenCV 采集失败。", _failure);
            return _latest ?? throw new InvalidOperationException("WGC 尚未提供画面。");
        }
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; _latest = null; }
        _item.Closed -= ItemClosed;
        _pool.FrameArrived -= FrameArrived;
        _session.Dispose();
        _pool.Dispose();
        // An asynchronous readback may still hold a surface when closing. Its
        // COM reference keeps the D3D device alive until the callback finishes.
        _device.Dispose();
        _nativeDevice.Dispose();
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        void CreateForWindow(IntPtr window, ref Guid iid, out IntPtr item);
        void CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr item);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out IntPtr factory);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgi, out IntPtr device);
}
