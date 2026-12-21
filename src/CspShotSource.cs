#nullable enable
using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using Texture2D = SharpDX.Direct3D11.Texture2D;

namespace VRMirrorTools
{
    /// <summary>
    /// Opens the mono CSP GeometryShot published through Local\VMT_CSPShot_v2.
    /// The texture is read-only from this process; CSP remains its sole producer.
    /// </summary>
    public sealed class CspShotSource : IDisposable
    {
        const uint ExpectedMagic = 0x32534356u; // 'VCS2'
        const uint ExpectedVersion = 2;
        const string MmfName = @"Local\VMT_CSPShot_v2";
        const int HeaderSize = 64;
        const long SequenceOffset = 8;
        const long StaleAfterMs = 2000;

        // Must match the explicit, pack=1 layout written by the CSP Lua app.
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct NativeHeader
        {
            public uint Magic;
            public uint Version;
            public uint Sequence;
            public uint Width;
            public uint Height;
            public uint Format;
            public uint Reserved;
            public uint Reserved2;
            public ulong Handle;
            public ulong FrameIndex;
            public float Gamma;
            public float WhitePoint;
            public uint LcsAware;
            public uint Reserved3;
        }

        MemoryMappedFile? _mmf;
        MemoryMappedViewAccessor? _accessor;
        IntPtr _devicePtr;
        Texture2D? _texture;
        ShaderResourceView? _srv;
        ulong _handle;
        uint _width, _height, _format;
        uint _lastSequence;
        long _lastSequenceChange;
        long _nextConnectTry;

        public bool IsConnected => _accessor != null;
        public bool HasTexture { get; private set; }
        public ShaderResourceView? Color => _srv;
        public int Width { get; private set; }
        public int Height { get; private set; }
        public ulong FrameIndex { get; private set; }
        public double CameraFps { get; private set; }
        public uint ControlEcho { get; private set; }
        public uint Sequence { get; private set; }
        public bool ColorIsSrgb { get; private set; }
        public float Gamma { get; private set; } = 1f;
        public float WhitePoint { get; private set; } = 1f;
        public bool LcsAware { get; private set; }
        public string LastError { get; private set; } = "";

        internal static bool VerifyLayout(out string error)
        {
            error = "";
            if (Marshal.SizeOf<NativeHeader>() != HeaderSize)
            {
                error = "CSP shot header size " + Marshal.SizeOf<NativeHeader>();
                return false;
            }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.Sequence)) != SequenceOffset)
            {
                error = "CSP shot sequence offset";
                return false;
            }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.Handle)) != 32)
            {
                error = "CSP shot handle offset";
                return false;
            }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.Gamma)) != 48)
            {
                error = "CSP shot gamma offset";
                return false;
            }
            return true;
        }

        bool TryConnect()
        {
            if (_accessor != null) return true;
            long now = Environment.TickCount64;
            if (now < _nextConnectTry) return false;
            _nextConnectTry = now + 500;
            try
            {
                _mmf = MemoryMappedFile.OpenExisting(MmfName, MemoryMappedFileRights.Read);
                _accessor = _mmf.CreateViewAccessor(0, HeaderSize, MemoryMappedFileAccess.Read);
                _lastSequenceChange = now;
                return true;
            }
            catch
            {
                Disconnect();
                return false;
            }
        }

        bool TryReadHeader(out NativeHeader header)
        {
            header = default;
            if (_accessor == null) return false;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                uint start = _accessor.ReadUInt32(SequenceOffset);
                if ((start & 1u) != 0)
                {
                    System.Threading.Thread.SpinWait(1);
                    continue;
                }
                System.Threading.Thread.MemoryBarrier();
                _accessor.Read(0, out header);
                System.Threading.Thread.MemoryBarrier();
                uint end = _accessor.ReadUInt32(SequenceOffset);
                if (start == end) return true;
            }
            return false;
        }

        public bool TryAcquire(Device device)
        {
            HasTexture = false;
            if (!TryConnect() || !TryReadHeader(out var h)) return false;
            if (h.Magic != ExpectedMagic || h.Version != ExpectedVersion ||
                h.Width < 64 || h.Height < 64 || h.Width > 8192 || h.Height > 8192 ||
                h.Handle == 0 || h.Sequence == 0 || (h.Sequence & 1u) != 0)
                return false;

            long now = Environment.TickCount64;
            if (h.Sequence != _lastSequence)
            {
                _lastSequence = h.Sequence;
                _lastSequenceChange = now;
            }
            if (now - _lastSequenceChange > StaleAfterMs)
            {
                ReleaseTexture();
                return false;
            }

            bool changed = _devicePtr != device.NativePointer || _texture == null ||
                _handle != h.Handle || _width != h.Width || _height != h.Height || _format != h.Format;
            if (changed && !OpenTexture(device, h)) return false;

            Width = (int)h.Width;
            Height = (int)h.Height;
            FrameIndex = h.FrameIndex;
            CameraFps = h.Reserved2 / 100.0;
            ControlEcho = h.Reserved3;
            Sequence = h.Sequence;
            Gamma = float.IsFinite(h.Gamma) ? Math.Clamp(h.Gamma, 0.01f, 8f) : 1f;
            WhitePoint = float.IsFinite(h.WhitePoint) ? Math.Clamp(h.WhitePoint, 0.01f, 8f) : 1f;
            LcsAware = h.LcsAware != 0;
            HasTexture = _srv != null;
            return HasTexture;
        }

        bool OpenTexture(Device device, NativeHeader h)
        {
            ReleaseTexture();
            try
            {
                var texture = device.OpenSharedResource<Texture2D>(new IntPtr(unchecked((long)h.Handle)));
                var desc = texture.Description;
                if (desc.Width != h.Width || desc.Height != h.Height ||
                    desc.ArraySize != 1 || desc.SampleDescription.Count != 1)
                {
                    texture.Dispose();
                    LastError = $"CSP texture layout mismatch: {desc.Width}x{desc.Height}, array={desc.ArraySize}, samples={desc.SampleDescription.Count}";
                    return false;
                }

                _texture = texture;
                _srv = new ShaderResourceView(device, texture);
                _devicePtr = device.NativePointer;
                _handle = h.Handle;
                _width = h.Width;
                _height = h.Height;
                _format = h.Format;
                ColorIsSrgb = desc.Format.ToString().IndexOf("SRgb", StringComparison.OrdinalIgnoreCase) >= 0;
                LastError = "";
                return true;
            }
            catch (Exception ex)
            {
                ReleaseTexture();
                LastError = "Could not open CSP shared texture: " + ex.Message;
                return false;
            }
        }

        void ReleaseTexture()
        {
            _srv?.Dispose();
            _texture?.Dispose();
            _srv = null;
            _texture = null;
            _devicePtr = IntPtr.Zero;
            _handle = 0;
            _width = _height = _format = 0;
            HasTexture = false;
            ColorIsSrgb = false;
        }

        void Disconnect()
        {
            ReleaseTexture();
            _accessor?.Dispose();
            _mmf?.Dispose();
            _accessor = null;
            _mmf = null;
            _lastSequence = 0;
            _lastSequenceChange = 0;
        }

        public void Dispose() => Disconnect();
    }
}
