using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace TxtAIEditor.Controls
{
    internal sealed partial class AgentBrowserCaptureService
    {
        private const int DwmExtendedFrameBounds = 9;
        private static readonly Guid CaptureItemId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly Guid DxgiDeviceId = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

        private static async Task<(Rect Bounds, int Width, int Height, byte[] Pixels)> CaptureBackgroundFrameAsync(
            IntPtr window, CancellationToken cancellationToken)
        {
            if (IsIconic(window))
            {
                throw new InvalidOperationException("A minimized window cannot provide a background screenshot. Use an accessibility snapshot instead.");
            }

            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) || !GraphicsCaptureSession.IsSupported())
            {
                throw new InvalidOperationException("Windows Graphics Capture is unavailable. Use an accessibility snapshot instead.");
            }

            var item = CreateCaptureItem(window);
            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                throw new InvalidOperationException("The selected window has no capturable area.");
            }

            using IDirect3DDevice device = CreateCaptureDevice();
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
            using var session = pool.CreateCaptureSession(item);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                session.IsCursorCaptureEnabled = false;
            }

            session.StartCapture();
            long started = Environment.TickCount64;
            while (Environment.TickCount64 - started < 2000)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var frame = pool.TryGetNextFrame();
                if (frame != null)
                {
                    if (frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height ||
                        !TryGetCaptureBounds(window, size.Width, size.Height, out Rect bounds))
                    {
                        throw new InvalidOperationException("The captured frame and window bounds differ. Capture the window again or use an accessibility snapshot.");
                    }

                    using SoftwareBitmap bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore)
                        .AsTask(cancellationToken);
                    if (bitmap.PixelWidth != size.Width || bitmap.PixelHeight != size.Height)
                    {
                        throw new InvalidOperationException("Windows returned an incomplete background frame.");
                    }

                    (int width, int height) = GetImageSize(size.Width, size.Height);
                    return (bounds, width, height, ReadScaledPixels(bitmap, width, height));
                }

                await Task.Delay(30, cancellationToken);
            }

            throw new InvalidOperationException("Windows did not produce a frame for the selected window. Use an accessibility snapshot instead.");
        }

        private static bool TryGetCaptureBounds(IntPtr window, int width, int height, out Rect bounds) =>
            (DwmGetWindowAttribute(window, DwmExtendedFrameBounds, out bounds, Marshal.SizeOf<Rect>()) >= 0 &&
                bounds.Right - bounds.Left == width && bounds.Bottom - bounds.Top == height) ||
            (GetWindowRect(window, out bounds) && bounds.Right - bounds.Left == width && bounds.Bottom - bounds.Top == height);

        private static byte[] ReadScaledPixels(SoftwareBitmap bitmap, int width, int height)
        {
            uint length = checked((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
            var buffer = new Windows.Storage.Streams.Buffer(length) { Length = length };
            bitmap.CopyToBuffer(buffer);
            byte[] pixels = buffer.ToArray();
            if (width == bitmap.PixelWidth && height == bitmap.PixelHeight)
            {
                return pixels;
            }

            byte[] scaled = new byte[width * height * 4];
            var source = MemoryMarshal.Cast<byte, int>(pixels);
            var destination = MemoryMarshal.Cast<byte, int>(scaled);
            for (int y = 0; y < height; y++)
            {
                int row = ScalePixelCenter(y, height, bitmap.PixelHeight) * bitmap.PixelWidth;
                for (int x = 0; x < width; x++)
                {
                    destination[y * width + x] = source[row + ScalePixelCenter(x, width, bitmap.PixelWidth)];
                }
            }

            return scaled;
        }

        internal static int ScalePixelCenter(int pixel, int sourceSize, int targetSize) =>
            (int)(((2L * pixel + 1) * targetSize) / (2L * sourceSize));

        private static GraphicsCaptureItem CreateCaptureItem(IntPtr window)
        {
            // HWND interop creates a window item without opening a capture picker.
            const string runtimeClass = "Windows.Graphics.Capture.GraphicsCaptureItem";
            Guid interopId = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(WindowsCreateString(runtimeClass, runtimeClass.Length, out IntPtr className));
            IntPtr factory = IntPtr.Zero;
            IntPtr item = IntPtr.Zero;
            IGraphicsCaptureItemInterop? interop = null;
            try
            {
                Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, in interopId, out factory));
                interop = (IGraphicsCaptureItemInterop)Marshal.GetTypedObjectForIUnknown(factory, typeof(IGraphicsCaptureItemInterop));
                Marshal.ThrowExceptionForHR(interop.CreateForWindow(window, in CaptureItemId, out item));
                return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item)
                    ?? throw new InvalidOperationException("Windows refused to capture the selected window.");
            }
            finally
            {
                if (interop != null) Marshal.ReleaseComObject(interop);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
                if (item != IntPtr.Zero) Marshal.Release(item);
                WindowsDeleteString(className);
            }
        }

        private static IDirect3DDevice CreateCaptureDevice()
        {
            IntPtr d3dDevice = IntPtr.Zero;
            IntPtr dxgiDevice = IntPtr.Zero;
            IntPtr winrtDevice = IntPtr.Zero;
            try
            {
                const uint bgraSupport = 0x20;
                const uint sdkVersion = 7;
                Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, bgraSupport,
                    IntPtr.Zero, 0, sdkVersion, out d3dDevice, IntPtr.Zero, IntPtr.Zero));
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3dDevice, in DxgiDeviceId, out dxgiDevice));
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out winrtDevice));
                return MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevice)
                    ?? throw new InvalidOperationException("Windows did not provide a Direct3D capture device.");
            }
            finally
            {
                if (winrtDevice != IntPtr.Zero) Marshal.Release(winrtDevice);
                if (dxgiDevice != IntPtr.Zero) Marshal.Release(dxgiDevice);
                if (d3dDevice != IntPtr.Zero) Marshal.Release(d3dDevice);
            }
        }

        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGraphicsCaptureItemInterop
        {
            [PreserveSig] int CreateForWindow(IntPtr window, in Guid iid, out IntPtr item);
        }

        [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int WindowsCreateString(string source, int length, out IntPtr value);

        [DllImport("combase.dll")]
        private static extern int WindowsDeleteString(IntPtr value);

        [DllImport("combase.dll")]
        private static extern int RoGetActivationFactory(IntPtr className, in Guid iid, out IntPtr factory);

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, IntPtr featureLevel, IntPtr context);

        [DllImport("d3d11.dll")]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr device);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
    }
}
