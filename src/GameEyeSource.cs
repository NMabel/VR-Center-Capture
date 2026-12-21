#nullable enable
using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace VRMirrorTools
{
    /// <summary>
    /// Reads the per-eye color and scene depth shared textures published by
    /// GameCaptureHook.dll in the game process (MMF Local\VMT_GameCapture).
    /// The hook copies the game's final eye colors and its stereo scene depth
    /// into shared textures every frame; this class opens those handles on the
    /// renderer's device and exposes SRVs for the depth-warp shader.
    /// </summary>
    public sealed class GameEyeSource : IDisposable
    {
        const uint ExpectedMagic = 0x564D4731u; // 'VMG1'
        const string MmfName = @"Local\VMT_GameCapture";
        const int HeaderSize = 192;
        const long SequenceOffset = 48;

        // Mirrors SharedGameHeader (CompositorHook/src/SharedGameHeader.h), pack(1).
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct NativeHeader
        {
            public uint Magic;
            public uint Version;
            public ulong FrameIndex;
            public uint ProcessId;
            public uint Width;
            public uint Height;
            public uint ColorFormat;
            public uint DepthFormat;
            public uint DepthReversedZ;
            public float NearZ;
            public float FarZ;
            public uint Sequence;
            public uint SlotCount;
            public ulong LeftColor0, LeftColor1, LeftColor2, LeftColor3;
            public ulong LeftDepth0, LeftDepth1, LeftDepth2, LeftDepth3;
            public ulong RightColor0, RightColor1, RightColor2, RightColor3;
            public ulong RightDepth0, RightDepth1, RightDepth2, RightDepth3;
            public uint EyeState;
            public uint DepthDoubleWide;
        }

        MemoryMappedFile? _mmf;
        MemoryMappedViewAccessor? _accessor;

        IntPtr _devicePtr;
        Texture2D? _texColorL, _texColorR, _texDepthL, _texDepthR;
        ShaderResourceView? _srvColorL, _srvColorR, _srvDepthL, _srvDepthR;

        ulong _cLeft, _cRight, _dLeft, _dRight;
        uint _cWidth, _cHeight, _cFormat, _dFormat;
        bool _wide;
        bool _open;
        long _nextAliveCheck, _nextConnectTry;

        public bool IsConnected => _accessor != null;
        public bool HasTextures { get; private set; }
        public ulong FrameIndex { get; private set; }
        public int ProcessId { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public float Near { get; private set; }
        public float Far { get; private set; }
        public bool DepthReversedZ { get; private set; }
        public bool DepthDoubleWide { get; private set; }
        public bool DepthEnabled { get; private set; }
        public bool ColorIsSrgb { get; private set; }

        /// <summary>Validates the packed layout against SharedGameHeader.h (offset check for self-test).</summary>
        internal static bool VerifyLayout(out string error)
        {
            error = "";
            if (Marshal.SizeOf<NativeHeader>() != HeaderSize) { error = "header size " + Marshal.SizeOf<NativeHeader>(); return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.Sequence)) != SequenceOffset) { error = "sequence offset"; return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.LeftColor0)) != 56) { error = "left color offset"; return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.LeftDepth0)) != 88) { error = "left depth offset"; return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.RightColor0)) != 120) { error = "right color offset"; return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.RightDepth0)) != 152) { error = "right depth offset"; return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.EyeState)) != 184) { error = "eyeState offset"; return false; }
            if ((int)Marshal.OffsetOf<NativeHeader>(nameof(NativeHeader.DepthDoubleWide)) != 188) { error = "depthDoubleWide offset"; return false; }
            return true;
        }

        public ShaderResourceView? ColorLeft => _srvColorL;
        public ShaderResourceView? ColorRight => _srvColorR;
        public ShaderResourceView? DepthLeft => _srvDepthL;
        public ShaderResourceView? DepthRight => _srvDepthR;

        bool TryConnect()
        {
            if (_accessor != null)
                return true;
            long now = Environment.TickCount64;
            if (now < _nextConnectTry)
                return false;
            _nextConnectTry = now + 500;
            try
            {
                _mmf = MemoryMappedFile.OpenExisting(MmfName, MemoryMappedFileRights.Read);
                _accessor = _mmf.CreateViewAccessor(0, HeaderSize, MemoryMappedFileAccess.Read);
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
            if (_accessor == null)
                return false;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                uint seqStart = _accessor.ReadUInt32(SequenceOffset);
                if ((seqStart & 1u) != 0)
                {
                    System.Threading.Thread.SpinWait(1);
                    continue;
                }
                System.Threading.Thread.MemoryBarrier();
                _accessor.Read(0, out header);
                System.Threading.Thread.MemoryBarrier();
                uint seqEnd = _accessor.ReadUInt32(SequenceOffset);
                if (seqStart == seqEnd)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Reads the latest header and (re)opens the shared textures if their
        /// handles or layout changed. Returns true when color textures are available.
        /// </summary>
        public bool TryAcquire(Device device)
        {
            if (IsConnected && ProcessId != 0 && Environment.TickCount64 >= _nextAliveCheck)
            {
                _nextAliveCheck = Environment.TickCount64 + 250;
                bool alive;
                try
                {
                    using var proc = Process.GetProcessById(ProcessId);
                    alive = !proc.HasExited;
                }
                catch { alive = false; }
                if (!alive)
                {
                    // The game exited: drop the stale mapping so a restarted game's
                    // section is picked up, and release textures created by its process.
                    Disconnect();
                }
            }
            if (!TryConnect() || _accessor == null)
                return false;
            if (!TryReadHeader(out var h))
                return false;
            if (h.Magic != ExpectedMagic || h.Version != 1 ||
                h.Width < 64 || h.Height < 64 || h.ProcessId == 0 ||
                h.LeftColor0 == 0 || h.RightColor0 == 0 || h.SlotCount == 0)
            {
                return false;
            }

            ProcessId = (int)h.ProcessId;
            FrameIndex = h.FrameIndex;

            ulong cL = h.LeftColor0, cR = h.RightColor0;
            ulong dL = h.LeftDepth0, dR = h.RightDepth0;
            bool wide = h.DepthDoubleWide != 0;
            bool keyChanged = _devicePtr != device.NativePointer || !_open ||
                _cLeft != cL || _cRight != cR || _dLeft != dL || _dRight != dR ||
                _cWidth != h.Width || _cHeight != h.Height ||
                _cFormat != h.ColorFormat || _dFormat != h.DepthFormat || _wide != wide;
            if (keyChanged && !OpenTextures(device, h, wide))
            {
                ReleaseTextures();
                return false;
            }

            Width = (int)h.Width;
            Height = (int)h.Height;
            Near = h.NearZ;
            Far = h.FarZ;
            DepthReversedZ = h.DepthReversedZ != 0;
            DepthDoubleWide = wide;
            Format cf = _srvColorL != null ? _srvColorL.Description.Format : (Format)h.ColorFormat;
            ColorIsSrgb = cf.ToString().IndexOf("SRgb", StringComparison.OrdinalIgnoreCase) >= 0;
            HasTextures = _srvColorL != null && _srvColorR != null;
            return HasTextures;
        }

        static Format TypedFormat(uint declared, Format opened)
        {
            if (declared != 0 && !FormatHelper.IsTypeless((Format)declared))
                return (Format)declared;
            if (opened != Format.Unknown && !FormatHelper.IsTypeless(opened))
                return opened;
            return Format.R8G8B8A8_UNorm;
        }

        static ShaderResourceView MakeSrv(Device device, Texture2D tex, Format fmt)
        {
            var d = tex.Description;
            if (!FormatHelper.IsTypeless(d.Format) && d.Format == fmt)
                return new ShaderResourceView(device, tex);
            return new ShaderResourceView(device, tex, new ShaderResourceViewDescription
            {
                Format = fmt,
                Dimension = SharpDX.Direct3D.ShaderResourceViewDimension.Texture2D,
                Texture2D = new ShaderResourceViewDescription.Texture2DResource
                {
                    MostDetailedMip = 0,
                    MipLevels = Math.Max(1, d.MipLevels)
                }
            });
        }

        static Texture2D OpenCheck(Device device, ulong handle, int w, int h, int maxSlices, out Format descFormat)
        {
            descFormat = Format.Unknown;
            var tex = device.OpenSharedResource<Texture2D>((IntPtr)handle);
            var d = tex.Description;
            descFormat = d.Format;
            bool ok = d.SampleDescription.Count == 1 && d.ArraySize == 1 &&
                d.Width == w && d.Height == h;
            if (!ok)
            {
                tex.Dispose();
                throw new InvalidOperationException(
                    $"Shared game texture layout mismatch: {d.Width}x{d.Height} arr={d.ArraySize} (expect {w}x{h}).");
            }
            return tex;
        }

        bool OpenTextures(Device device, NativeHeader h, bool wide)
        {
            ReleaseTextures();
            int w = (int)h.Width, hgt = (int)h.Height;
            try
            {
                _texColorL = OpenCheck(device, h.LeftColor0, w, hgt, 1, out var cfL);
                _srvColorL = MakeSrv(device, _texColorL, TypedFormat(h.ColorFormat, cfL));
                _texColorR = OpenCheck(device, h.RightColor0, w, hgt, 1, out var cfR);
                _srvColorR = MakeSrv(device, _texColorR, TypedFormat(h.ColorFormat, cfR));

                bool hasDepth = h.DepthFormat != 0 && h.LeftDepth0 != 0;
                if (hasDepth)
                {
                    Format srvFmt = (Format)h.DepthFormat;
                    if (wide)
                    {
                        _texDepthL = OpenCheck(device, h.LeftDepth0, w * 2, hgt, 2, out _);
                        _srvDepthL = MakeSrv(device, _texDepthL, srvFmt);
                        // Right eye is the right half of the same texture.
                        _srvDepthR = _srvDepthL;
                    }
                    else
                    {
                        _texDepthL = OpenCheck(device, h.LeftDepth0, w, hgt, 1, out _);
                        _srvDepthL = MakeSrv(device, _texDepthL, srvFmt);
                        if (h.RightDepth0 != 0 && h.RightDepth0 != h.LeftDepth0)
                        {
                            _texDepthR = OpenCheck(device, h.RightDepth0, w, hgt, 1, out _);
                            _srvDepthR = MakeSrv(device, _texDepthR, srvFmt);
                        }
                        else
                        {
                            _srvDepthR = _srvDepthL;
                        }
                    }
                }
                DepthEnabled = _srvDepthL != null && _srvDepthR != null;

                _devicePtr = device.NativePointer;
                _cLeft = h.LeftColor0; _cRight = h.RightColor0;
                _dLeft = h.LeftDepth0; _dRight = h.RightDepth0;
                _cWidth = h.Width; _cHeight = h.Height;
                _cFormat = h.ColorFormat; _dFormat = h.DepthFormat; _wide = wide;
                _open = true;
                return true;
            }
            catch
            {
                ReleaseTextures();
                return false;
            }
        }

        void ReleaseTextures()
        {
            _srvColorL?.Dispose(); _srvColorR?.Dispose();
            _srvDepthL?.Dispose();
            if (!ReferenceEquals(_srvDepthR, _srvDepthL)) _srvDepthR?.Dispose();
            _texColorL?.Dispose(); _texColorR?.Dispose();
            _texDepthL?.Dispose(); _texDepthR?.Dispose();
            _srvColorL = _srvColorR = _srvDepthL = _srvDepthR = null;
            _texColorL = _texColorR = _texDepthL = _texDepthR = null;
            _devicePtr = IntPtr.Zero;
            _cLeft = _cRight = _dLeft = _dRight = 0;
            _cWidth = _cHeight = _cFormat = _dFormat = 0;
            _wide = false;
            _open = false;
            HasTextures = false;
            DepthEnabled = false;
        }

        void Disconnect()
        {
            ReleaseTextures();
            _accessor?.Dispose();
            _mmf?.Dispose();
            _accessor = null;
            _mmf = null;
            ProcessId = 0;
            FrameIndex = 0;
            _nextAliveCheck = 0;
        }

        public void Dispose() => Disconnect();
    }
}
