using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using SharpDX.Direct3D11;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace CenterCapture
{
    internal enum WindowMethod { Wgc, Legacy }

    // A selection is a live window identity. Never resolve a previous selection by title.
    internal sealed class WindowTarget
    {
        internal readonly IntPtr Handle;
        readonly uint _process, _thread;
        readonly string _title, _class;
        [ThreadStatic] static StringBuilder _classBuffer;

        WindowTarget(IntPtr handle, uint process, uint thread, string title, string className)
        {
            Handle = handle;
            _process = process; _thread = thread;
            _title = title; _class = className;
        }

        public override string ToString() => $"[{_process}] {_title}";

        public static List<WindowTarget> Enumerate()
        {
            var windows = new List<WindowTarget>();
            var title = new StringBuilder(512);
            var name = new StringBuilder(256);
            EnumWindows((hwnd, _) =>
            {
                uint thread = GetWindowThreadProcessId(hwnd, out uint pid);
                if (thread == 0 || pid == Environment.ProcessId || hwnd == GetShellWindow() ||
                    !Visible(hwnd) || GetClassName(hwnd, name, name.Capacity) == 0 ||
                    GetWindowText(hwnd, title, title.Capacity) == 0) return true;
                string cls = name.ToString();
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                    return true;
                windows.Add(new WindowTarget(hwnd, pid, thread, title.ToString(), cls));
                return true;
            }, IntPtr.Zero);
            windows.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a._title, b._title));
            return windows;
        }

        static bool Visible(IntPtr hwnd) => IsWindowVisible(hwnd) && !IsIconic(hwnd) &&
            DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked == 0;

        internal (int width, int height) Check()
        {
            var name = _classBuffer ??= new StringBuilder(256);
            if (GetWindowThreadProcessId(Handle, out uint pid) != _thread || pid != _process ||
                GetClassName(Handle, name, name.Capacity) == 0 || !name.Equals(_class.AsSpan()) ||
                !Visible(Handle) || !GetClientRect(Handle, out var client) ||
                client.Right <= 0 || client.Bottom <= 0)
                throw new InvalidOperationException("The selected window closed, became hidden or was minimized.");
            if (IsHungAppWindow(Handle))
                throw new InvalidOperationException("The selected window stopped responding.");
            if (GetWindowDisplayAffinity(Handle, out uint affinity) && affinity != 0)
                throw new InvalidOperationException("The selected window blocks capture.");
            return (client.Right, client.Bottom);
        }

        // WGC includes the non-client frame. Match the client-only legacy source and
        // never sample the uninitialized padding in a frame pool during resize.
        internal ResourceRegion ClientBox(int width, int height)
        {
            var origin = new Point();
            if (DwmGetWindowAttribute(Handle, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out Rect bounds, 16) != 0 ||
                !ClientToScreen(Handle, ref origin))
                throw new InvalidOperationException("The selected window has no available client area.");
            var (w, h) = Check();
            int x = Math.Max(0, origin.X - bounds.Left), y = Math.Max(0, origin.Y - bounds.Top);
            if (x >= width || y >= height) throw new InvalidOperationException("Invalid capture size.");
            return new ResourceRegion(x, y, 0, Math.Min(width, x + w), Math.Min(height, y + h), 1);
        }

        struct Point { public int X, Y; }
        struct Rect { public int Left, Top, Right, Bottom; }
        delegate bool EnumCallback(IntPtr hwnd, IntPtr state);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumCallback callback, IntPtr state);
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
        [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect value, int size);
    }

    // Poll and dispose on the render thread. Only the captured window can supply pixels.
    internal sealed class WindowCapture : IDisposable
    {
        const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;
        const int StartupMs = 3000, TimeoutMs = 1000, RefreshLeadMs = 350, IdleTimeoutMs = 5000;
        readonly Device _device;
        readonly WindowTarget _target;
        readonly WindowCaptureLegacy _legacy;
        GraphicsCaptureItem _item;
        IDirect3DDevice _winrt;
        Direct3D11CaptureFramePool _pool;
        GraphicsCaptureSession _session;
        SizeInt32 _poolSize;
        volatile bool _closed;
        Texture2D _texture;
        ShaderResourceView _view;
        int _width, _height;
        long _deadline;
        bool _refreshRequested;

        public WindowCapture(Device device, WindowTarget target, WindowMethod method)
        {
            _device = device;
            _target = target ?? throw new ArgumentNullException(nameof(target));
            _target.Check();
            try
            {
                if (method == WindowMethod.Legacy) _legacy = new WindowCaptureLegacy(_target);
                else if (method == WindowMethod.Wgc) StartWgc();
                else throw new ArgumentOutOfRangeException(nameof(method));
                _deadline = Environment.TickCount64 + StartupMs;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        void StartWgc()
        {
            if (!GraphicsCaptureSession.IsSupported())
                throw new InvalidOperationException("Windows Graphics Capture is unavailable on this device.");
            Guid itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>().CreateForWindow(_target.Handle, ref itemId, out var item);
            try { _item = GraphicsCaptureItem.FromAbi(item); }
            finally { Marshal.Release(item); }
            _item.Closed += OnClosed;
            using var dxgi = _device.QueryInterface<SharpDX.DXGI.Device>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var native));
            try { _winrt = MarshalInterface<IDirect3DDevice>.FromAbi(native); }
            finally { Marshal.Release(native); }
            _poolSize = _item.Size;
            StartSession();
        }

        void StartSession()
        {
            var previous = _session;
            var oldPool = _pool;
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrt, Format, 2, _poolSize);
            try
            {
                _session = _pool.CreateCaptureSession(_item);
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _session.IsCursorCaptureEnabled = false;
                _session.StartCapture();
            }
            finally
            {
                try { previous?.Dispose(); }
                finally { oldPool?.Dispose(); }
            }
        }

        void OnClosed(GraphicsCaptureItem sender, object args) => _closed = true;

        // The returned view is borrowed and valid only until Poll or Dispose is called again.
        public ShaderResourceView Poll(out int width, out int height)
        {
            var size = _target.Check();
            if (_closed) throw new InvalidOperationException("The capture session closed.");
            if (_legacy != null)
            {
                if (_legacy.TryRead(size, out var pixels))
                {
                    var texture = Prepare(size.width, size.height);
                    _device.ImmediateContext.UpdateSubresource(new SharpDX.DataBox(pixels, size.width * 4, 0), texture, 0);
                    _legacy.RequestNext();
                }
                else if (size != (_width, _height)) DropTexture();
            }
            else PollWgc();

            if (_closed) throw new InvalidOperationException("The capture session closed.");
            if (Environment.TickCount64 > _deadline)
                throw new InvalidOperationException("The selected window stopped providing frames.");
            width = _width; height = _height;
            return _view;
        }

        void PollWgc()
        {
            // Keep at most the newest frame. Release every borrowed frame before Recreate.
            var frame = _pool.TryGetNextFrame();
            if (frame == null)
            {
                // WGC can stop emitting frames when nothing changes. Request a fresh
                // snapshot of the exact same capture item before declaring a timeout.
                if (_view != null && !_refreshRequested && Environment.TickCount64 >= _deadline - RefreshLeadMs)
                {
                    _refreshRequested = true;
                    StartSession();
                }
                return;
            }
            try
            {
                var newer = _pool.TryGetNextFrame();
                if (newer != null) { frame.Dispose(); frame = newer; }
                var size = frame.ContentSize;
                if (size.Width <= 0 || size.Height <= 0)
                    throw new InvalidOperationException("The selected window returned an empty frame.");
                if (size.Width != _poolSize.Width || size.Height != _poolSize.Height)
                {
                    frame.Dispose(); frame = null;
                    DropTexture();
                    _pool.Recreate(_winrt, Format, 2, size);
                    _poolSize = size;
                    _deadline = Environment.TickCount64 + StartupMs;
                    return;
                }

                Guid id = typeof(Texture2D).GUID;
                frame.Surface.As<IDirect3DDxgiInterfaceAccess>().GetInterface(ref id, out var ptr);
                using var src = new Texture2D(ptr);
                var desc = src.Description;
                var box = _target.ClientBox(Math.Min(desc.Width, size.Width), Math.Min(desc.Height, size.Height));
                var dst = Prepare(box.Right - box.Left, box.Bottom - box.Top);
                _device.ImmediateContext.CopySubresourceRegion(src, 0, box, dst, 0, 0, 0, 0);
            }
            finally { frame?.Dispose(); }
        }

        Texture2D Prepare(int width, int height)
        {
            // The first frame of a refresh confirms a live, idle window. Use a longer
            // interval there, returning to the short timeout as soon as it animates.
            _deadline = Environment.TickCount64 + (_refreshRequested ? IdleTimeoutMs : TimeoutMs);
            _refreshRequested = false;
            if (_view != null && width == _width && height == _height) return _texture;
            DropTexture();
            _texture = new Texture2D(_device, new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm, BindFlags = BindFlags.ShaderResource
            });
            _view = new ShaderResourceView(_device, _texture);
            _width = width; _height = height;
            return _texture;
        }

        void DropTexture()
        {
            _view?.Dispose(); _view = null;
            _texture?.Dispose(); _texture = null;
            _width = _height = 0;
        }

        public void Dispose()
        {
            _closed = true;
            // A disconnected capture session may already have closed its COM objects.
            try { if (_item != null) _item.Closed -= OnClosed; } catch { }
            try { _session?.Dispose(); } catch { }
            try { _pool?.Dispose(); } catch { }
            try { _winrt?.Dispose(); } catch { }
            _item = null; _session = null; _pool = null; _winrt = null;
            _legacy?.Dispose();
            DropTexture();
        }

        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IGraphicsCaptureItemInterop { void CreateForWindow(IntPtr hwnd, ref Guid iid, out IntPtr item); }
        [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDirect3DDxgiInterfaceAccess { void GetInterface(ref Guid iid, out IntPtr texture); }
        [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr device);
    }
}
