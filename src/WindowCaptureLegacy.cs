using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace CenterCapture
{
    // Never BitBlt a screen or a window DC. Ask the selected app to paint its
    // client to private memory, then copy only those pixels to the upload buffer.
    internal sealed class WindowCaptureLegacy : IDisposable
    {
        readonly WindowTarget _target;
        (int width, int height) _size;
        Surface _paint, _upload;
        Task _pending;
        bool _disposed;

        public WindowCaptureLegacy(WindowTarget target) => _target = target;

        public bool TryRead((int width, int height) size, out IntPtr pixels)
        {
            pixels = IntPtr.Zero;
            if (_pending != null)
            {
                if (!_pending.IsCompleted) return false;
                _pending.GetAwaiter().GetResult();
                _pending = null;
                if (_size == size)
                {
                    pixels = _upload.Pixels;
                    return true;
                }
            }

            Release();
            _size = size;
            _paint = new Surface(size.width, size.height);
            _upload = new Surface(size.width, size.height);
            RequestNext();
            return false;
        }

        // PrintWindow is synchronous and can stall in another application's message
        // handler. Only one call is ever outstanding. It never accesses the D3D device.
        public void RequestNext() => _pending = Task.Run(() =>
        {
            const int ClientOnly = 1, RenderFullContent = 2, SrcCopy = 0x00CC0020, Blackness = 0x00000042;
            var (w, h) = _size;
            _target.Check();
            if (!PatBlt(_paint.Dc, 0, 0, w, h, Blackness) || !GdiFlush() ||
                !PrintWindow(_target.Handle, _paint.Dc, ClientOnly | RenderFullContent) ||
                !BitBlt(_upload.Dc, 0, 0, w, h, _paint.Dc, 0, 0, SrcCopy) || !GdiFlush())
                throw new InvalidOperationException("The selected window did not respond to legacy capture.");
        });

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var task = _pending;
            if (task == null) Release();
            else task.ContinueWith(t => { _ = t.Exception; Release(); }, TaskScheduler.Default);
        }

        void Release()
        {
            _paint?.Dispose(); _paint = null;
            _upload?.Dispose(); _upload = null;
        }

        // A top-down 32-bit DIB has the same pixel layout and pitch as BGRA8.
        sealed class Surface : IDisposable
        {
            public readonly IntPtr Dc, Pixels;
            readonly IntPtr _bitmap, _previous;
            public Surface(int width, int height)
            {
                var header = new BitmapInfoHeader
                {
                    Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height,
                    Planes = 1, BitCount = 32
                };
                Dc = CreateCompatibleDC(IntPtr.Zero);
                if (Dc != IntPtr.Zero) _bitmap = CreateDIBSection(Dc, ref header, 0, out Pixels, IntPtr.Zero, 0);
                if (_bitmap != IntPtr.Zero) _previous = SelectObject(Dc, _bitmap);
                if (_previous == IntPtr.Zero)
                {
                    Dispose();
                    throw new InvalidOperationException("Cannot allocate a legacy capture buffer for this window.");
                }
            }

            public void Dispose()
            {
                if (_previous != IntPtr.Zero) SelectObject(Dc, _previous);
                if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
                if (Dc != IntPtr.Zero) DeleteDC(Dc);
            }
        }

        struct BitmapInfoHeader
        {
            public int Size, Width, Height;
            public ushort Planes, BitCount;
            public int Compression, ImageSize, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, int flags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern bool PatBlt(IntPtr dc, int x, int y, int w, int h, int rop);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dc, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    }
}
