#nullable enable
using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace VRMirrorTools
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SharedEyeHeader
    {
        public uint Magic;
        public uint Version;
        public ulong FrameIndex;
        public ulong LeftHandle;
        public ulong RightHandle;
        public uint Width;
        public uint Height;
        public uint DxgiFormat;
        public uint CompositorPid;
        public uint SlotCount;
        public uint Sequence;
        public ulong Left0, Left1, Left2, Left3, Left4, Left5, Left6, Left7;
        public ulong Right0, Right1, Right2, Right3, Right4, Right5, Right6, Right7;

        public ulong GetLeft(int i)
        {
            switch (i)
            {
                case 0: return Left0; case 1: return Left1; case 2: return Left2; case 3: return Left3;
                case 4: return Left4; case 5: return Left5; case 6: return Left6; default: return Left7;
            }
        }

        public ulong GetRight(int i)
        {
            switch (i)
            {
                case 0: return Right0; case 1: return Right1; case 2: return Right2; case 3: return Right3;
                case 4: return Right4; case 5: return Right5; case 6: return Right6; default: return Right7;
            }
        }
    }

    /// <summary>
    /// Reads pre-overlay left/right D3D11 eye textures published by VMTHook.dll
    /// via DXGI shared handles and a named Memory-Mapped File.
    ///
    /// The VR game triple-buffers its eye render targets, so each eye exposes
    /// several shared textures whose contents rotate. The hook publishes all of
    /// them; this class detects which buffer changed most recently per eye on the
    /// GPU (a tiny downsample readback) and returns that eye's newest texture.
    /// </summary>
    public sealed class RawEyeSource : IDisposable
    {
        private const uint ExpectedMagic = 0x564D5431u; // 'VMT1'
        private const int MaxSlots = 8;
        private const int ProbeSize = 128;
        private const string MmfName = @"Local\VMT_RawEyes";

        private sealed class SlotProbe : IDisposable
        {
            public Texture2D Rt = null!;
            public RenderTargetView Rtv = null!;
            public Texture2D Staging = null!;
            public byte[] Prev = null!;
            public byte[] Cur = null!;
            public bool HasPrev;
            public long Tick;

            public void Dispose()
            {
                Staging?.Dispose(); Staging = null!;
                Rtv?.Dispose(); Rtv = null!;
                Rt?.Dispose(); Rt = null!;
            }
        }

        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;

        private IntPtr _devicePtr;
        private DeviceContext? _probeCtx;
        private VertexShader? _probeVs;
        private PixelShader? _probePs;
        private SamplerState? _probeSamp;
        private SlotProbe[]? _probesL;
        private SlotProbe[]? _probesR;
        private long _probeClock;
        private int _selectedL;
        private int _selectedR;

        private readonly Texture2D?[] _leftTex = new Texture2D?[MaxSlots];
        private readonly Texture2D?[] _rightTex = new Texture2D?[MaxSlots];
        private readonly ShaderResourceView?[] _leftSrv = new ShaderResourceView?[MaxSlots];
        private readonly ShaderResourceView?[] _rightSrv = new ShaderResourceView?[MaxSlots];
        private readonly ulong[] _cachedLeft = new ulong[MaxSlots];
        private readonly ulong[] _cachedRight = new ulong[MaxSlots];
        private uint _cachedWidth;
        private uint _cachedHeight;
        private uint _cachedFormat;
        private uint _cachedSlotCount;
        private bool _slotsOpen;

        public ulong LastFrameIndex { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int CompositorPid { get; private set; }
        public int SlotCount { get; private set; }
        public int LeftSlotCount { get; private set; }
        public int RightSlotCount { get; private set; }

        public bool IsConnected => _accessor != null;

        public bool TryConnect()
        {
            if (_accessor != null)
                return true;

            try
            {
                _mmf = MemoryMappedFile.OpenExisting(MmfName, MemoryMappedFileRights.Read);
                _accessor = _mmf.CreateViewAccessor(0, Marshal.SizeOf<SharedEyeHeader>(), MemoryMappedFileAccess.Read);
                return true;
            }
            catch
            {
                DisconnectMmf();
                return false;
            }
        }

        public bool TryAcquireEyes(
            Device device,
            out ShaderResourceView? leftSrv,
            out ShaderResourceView? rightSrv,
            out int width,
            out int height)
        {
            leftSrv = null;
            rightSrv = null;
            width = 0;
            height = 0;

            if (!TryConnect() || _accessor == null)
                return false;

            EnsureProbeResources(device);

            if (!TryReadHeader(out var header))
                return false;

            CompositorPid = (int)header.CompositorPid;
            LastFrameIndex = header.FrameIndex;
            if (header.Magic != ExpectedMagic || header.Version != 1 ||
                header.Width == 0 || header.Height == 0)
            {
                return false;
            }

            int slotCount = (int)Math.Min(header.SlotCount, (uint)MaxSlots);
            if (slotCount <= 0)
                return false;

            if (!SlotsMatchCache(header, slotCount))
            {
                if (!TryOpenSlots(device, header, slotCount))
                    return false;
            }
            if (!_slotsOpen)
                return false;

            // Probe all published buffers and pick the one that changed most recently per eye.
            ProbeSlots();
            int selL = PickNewest(_probesL, _leftSrv, _leftTex, _selectedL);
            int selR = PickNewest(_probesR, _rightSrv, _rightTex, _selectedR);
            if (selL < 0 || selR < 0)
                return false;
            _selectedL = selL;
            _selectedR = selR;

            var srvL = _leftSrv[selL];
            var srvR = _rightSrv[selR];
            if (srvL == null || srvR == null)
                return false;

            Width = (int)header.Width;
            Height = (int)header.Height;
            leftSrv = srvL;
            rightSrv = srvR;
            width = Width;
            height = Height;
            return true;
        }

        private bool TryReadHeader(out SharedEyeHeader header)
        {
            header = default;
            if (_accessor == null) return false;

            const long sequenceOffset = 52;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                uint seqStart = _accessor.ReadUInt32(sequenceOffset);
                if ((seqStart & 1u) != 0)
                {
                    System.Threading.Thread.SpinWait(1);
                    continue;
                }
                System.Threading.Thread.MemoryBarrier();
                _accessor.Read(0, out SharedEyeHeader h);
                System.Threading.Thread.MemoryBarrier();
                uint seqEnd = _accessor.ReadUInt32(sequenceOffset);
                if (seqStart == seqEnd)
                {
                    header = h;
                    return true;
                }
            }
            return false;
        }

        private bool SlotsMatchCache(SharedEyeHeader header, int slotCount)
        {
            if (!_slotsOpen || slotCount != _cachedSlotCount || header.Width != _cachedWidth ||
                header.Height != _cachedHeight || header.DxgiFormat != _cachedFormat)
                return false;
            for (int i = 0; i < MaxSlots; i++)
            {
                ulong l = i < slotCount ? header.GetLeft(i) : 0;
                ulong r = i < slotCount ? header.GetRight(i) : 0;
                if (l != _cachedLeft[i] || r != _cachedRight[i])
                    return false;
            }
            return true;
        }

        private bool TryOpenSlots(Device device, SharedEyeHeader header, int slotCount)
        {
            var newL = new Texture2D?[MaxSlots];
            var newR = new Texture2D?[MaxSlots];
            var newSrvL = new ShaderResourceView?[MaxSlots];
            var newSrvR = new ShaderResourceView?[MaxSlots];
            int validL = 0, validR = 0;
            try
            {
                for (int i = 0; i < slotCount; i++)
                {
                    ulong hl = header.GetLeft(i);
                    ulong hr = header.GetRight(i);
                    if (hl != 0)
                    {
                        var tex = device.OpenSharedResource<Texture2D>((IntPtr)hl);
                        var d = tex.Description;
                        if (d.SampleDescription.Count != 1 || d.ArraySize != 1 ||
                            d.Width != header.Width || d.Height != header.Height ||
                            (header.DxgiFormat != 0 && (uint)d.Format != header.DxgiFormat))
                        {
                            tex.Dispose();
                            throw new InvalidOperationException("Shared eye texture description mismatch.");
                        }
                        newL[i] = tex;
                        newSrvL[i] = new ShaderResourceView(device, tex);
                        validL++;
                    }
                    if (hr != 0)
                    {
                        var tex = device.OpenSharedResource<Texture2D>((IntPtr)hr);
                        var d = tex.Description;
                        if (d.SampleDescription.Count != 1 || d.ArraySize != 1 ||
                            d.Width != header.Width || d.Height != header.Height ||
                            (header.DxgiFormat != 0 && (uint)d.Format != header.DxgiFormat))
                        {
                            tex.Dispose();
                            throw new InvalidOperationException("Shared eye texture description mismatch.");
                        }
                        newR[i] = tex;
                        newSrvR[i] = new ShaderResourceView(device, tex);
                        validR++;
                    }
                }

                if (validL == 0 || validR == 0)
                    throw new InvalidOperationException("Incomplete stereo slot table.");

                ReleaseTextures();
                for (int i = 0; i < MaxSlots; i++)
                {
                    _leftTex[i] = newL[i];
                    _rightTex[i] = newR[i];
                    _leftSrv[i] = newSrvL[i];
                    _rightSrv[i] = newSrvR[i];
                    _cachedLeft[i] = i < slotCount ? header.GetLeft(i) : 0;
                    _cachedRight[i] = i < slotCount ? header.GetRight(i) : 0;
                }
                _cachedWidth = header.Width;
                _cachedHeight = header.Height;
                _cachedFormat = header.DxgiFormat;
                _cachedSlotCount = (uint)slotCount;
                SlotCount = slotCount;
                LeftSlotCount = validL;
                RightSlotCount = validR;
                _slotsOpen = true;

                // Reset probe history for the new texture set.
                ResetProbeState();
                _selectedL = FirstValid(newL);
                _selectedR = FirstValid(newR);
                return true;
            }
            catch
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    newSrvL[i]?.Dispose();
                    newSrvR[i]?.Dispose();
                    newL[i]?.Dispose();
                    newR[i]?.Dispose();
                }
                return false;
            }
        }

        private static int FirstValid(Texture2D?[] texes)
        {
            for (int i = 0; i < texes.Length; i++)
                if (texes[i] != null) return i;
            return -1;
        }

        private void EnsureProbeResources(Device device)
        {
            IntPtr ptr = device.NativePointer;
            if (_probeCtx != null && _devicePtr == ptr)
                return;

            DisposeProbeResources();
            _devicePtr = ptr;
            _probeCtx = device.ImmediateContext;

            const string hlsl = @"
Texture2D tex : register(t0);
SamplerState samp : register(s0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VS(uint id : SV_VertexID) {
  VSOut o;
  float2 uv = float2((id << 1) & 2, id & 2);
  o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
  o.uv = uv;
  return o;
}
float4 PS(VSOut i) : SV_Target {
  return tex.SampleLevel(samp, i.uv, 0);
}
";
            var vsBytes = ShaderBytecode.Compile(hlsl, "VS", "vs_5_0");
            if (vsBytes.HasErrors) throw new Exception("Probe VS: " + vsBytes.Message);
            _probeVs = new VertexShader(device, vsBytes.Bytecode.Data);
            var psBytes = ShaderBytecode.Compile(hlsl, "PS", "ps_5_0");
            if (psBytes.HasErrors) throw new Exception("Probe PS: " + psBytes.Message);
            _probePs = new PixelShader(device, psBytes.Bytecode.Data);
            _probeSamp = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = Comparison.Never, MinimumLod = 0, MaximumLod = 0
            });

            _probesL = CreateProbes(device);
            _probesR = CreateProbes(device);
        }

        private static SlotProbe[] CreateProbes(Device device)
        {
            var probes = new SlotProbe[MaxSlots];
            for (int i = 0; i < MaxSlots; i++)
            {
                var probe = new SlotProbe();
                var rtDesc = new Texture2DDescription
                {
                    Width = ProbeSize, Height = ProbeSize, MipLevels = 1, ArraySize = 1, Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget, CpuAccessFlags = CpuAccessFlags.None,
                    OptionFlags = ResourceOptionFlags.None
                };
                var stDesc = new Texture2DDescription
                {
                    Width = ProbeSize, Height = ProbeSize, MipLevels = 1, ArraySize = 1, Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None, CpuAccessFlags = CpuAccessFlags.Read,
                    OptionFlags = ResourceOptionFlags.None
                };
                probe.Rt = new Texture2D(device, rtDesc);
                probe.Rtv = new RenderTargetView(device, probe.Rt);
                probe.Staging = new Texture2D(device, stDesc);
                probe.Cur = new byte[ProbeSize * ProbeSize * 4];
                probes[i] = probe;
            }
            return probes;
        }

        private void ResetProbeState()
        {
            _probeClock = 0;
            ResetProbeArray(_probesL);
            ResetProbeArray(_probesR);
        }

        private static void ResetProbeArray(SlotProbe[]? probes)
        {
            if (probes == null) return;
            foreach (var p in probes)
            {
                p.HasPrev = false;
                p.Tick = 0;
            }
        }

        private void ProbeSlots()
        {
            if (_probeCtx == null || _probesL == null || _probesR == null)
                return;

            var ctx = _probeCtx;
            // Queue all downsample draws/copies first, then read them back in one pass.
            ProbeEyeQueued(ctx, _probesL, _leftSrv);
            ProbeEyeQueued(ctx, _probesR, _rightSrv);
            long cycle = ++_probeClock;
            ReadAndUpdateProbes(ctx, _probesL, _leftSrv, cycle);
            ReadAndUpdateProbes(ctx, _probesR, _rightSrv, cycle);
        }

        private void ProbeEyeQueued(DeviceContext ctx, SlotProbe[] probes, ShaderResourceView?[] srvs)
        {
            ctx.InputAssembler.InputLayout = null;
            ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            ctx.VertexShader.Set(_probeVs);
            ctx.PixelShader.Set(_probePs);
            ctx.PixelShader.SetSampler(0, _probeSamp);
            ctx.Rasterizer.SetViewport(0, 0, ProbeSize, ProbeSize);

            for (int i = 0; i < MaxSlots; i++)
            {
                var srv = srvs[i];
                if (srv == null) continue;
                ctx.OutputMerger.SetRenderTargets(probes[i].Rtv);
                ctx.PixelShader.SetShaderResource(0, srv);
                ctx.Draw(3, 0);
                ctx.CopyResource(probes[i].Rt, probes[i].Staging);
            }
            ctx.PixelShader.SetShaderResource(0, null);
        }

        private void ReadAndUpdateProbes(DeviceContext ctx, SlotProbe[] probes, ShaderResourceView?[] srvs, long cycle)
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                if (srvs[i] == null) continue;
                var probe = probes[i];
                var map = ctx.MapSubresource(probe.Staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    int rowBytes = ProbeSize * 4;
                    for (int y = 0; y < ProbeSize; y++)
                        Marshal.Copy(map.DataPointer + y * map.RowPitch, probe.Cur, y * rowBytes, rowBytes);
                }
                finally
                {
                    ctx.UnmapSubresource(probe.Staging, 0);
                }

                if (!probe.HasPrev)
                {
                    probe.Prev = (byte[])probe.Cur.Clone();
                    probe.HasPrev = true;
                    probe.Tick = 0;
                }
                else if (!probe.Prev.AsSpan().SequenceEqual(probe.Cur))
                {
                    System.Buffer.BlockCopy(probe.Cur, 0, probe.Prev, 0, probe.Cur.Length);
                    probe.Tick = cycle;
                }
            }
        }

        // The game's triple-buffered eye textures update in slot order (0,1,2,0,...).
        // When several slots changed during one probe interval, pick the one furthest
        // forward from the previously displayed slot in that cycle.
        private static int PickNewest(SlotProbe[]? probes, ShaderResourceView?[] srvs, Texture2D?[] texes, int current)
        {
            if (probes == null) return current;
            var active = new int[MaxSlots];
            int activeCount = 0;
            long maxTick = long.MinValue;
            for (int i = 0; i < MaxSlots; i++)
            {
                if (srvs[i] == null || texes[i] == null) continue;
                active[activeCount++] = i;
                if (probes[i].Tick > maxTick) maxTick = probes[i].Tick;
            }
            if (activeCount == 0) return -1;
            if (maxTick <= 0)
            {
                for (int p = 0; p < activeCount; p++)
                    if (active[p] == current) return current;
                return active[0];
            }

            int curPos = -1;
            for (int p = 0; p < activeCount; p++)
                if (active[p] == current) { curPos = p; break; }

            if (curPos < 0)
            {
                for (int p = 0; p < activeCount; p++)
                    if (probes[active[p]].Tick == maxTick) return active[p];
                return active[0];
            }

            int best = -1;
            int bestDist = -1;
            for (int p = 0; p < activeCount; p++)
            {
                int idx = active[p];
                if (probes[idx].Tick != maxTick) continue;
                int dist = p == curPos ? activeCount : (p - curPos + activeCount) % activeCount;
                if (dist > bestDist)
                {
                    bestDist = dist;
                    best = idx;
                }
            }
            return best >= 0 ? best : current;
        }

        private void ReleaseTextures()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                _leftSrv[i]?.Dispose(); _leftSrv[i] = null;
                _rightSrv[i]?.Dispose(); _rightSrv[i] = null;
                _leftTex[i]?.Dispose(); _leftTex[i] = null;
                _rightTex[i]?.Dispose(); _rightTex[i] = null;
                _cachedLeft[i] = 0;
                _cachedRight[i] = 0;
            }
            _cachedWidth = 0;
            _cachedHeight = 0;
            _cachedFormat = 0;
            _cachedSlotCount = 0;
            _slotsOpen = false;
            SlotCount = 0;
            LeftSlotCount = 0;
            RightSlotCount = 0;
            _selectedL = 0;
            _selectedR = 0;
        }

        private void DisposeProbeResources()
        {
            DisposeProbes(_probesL); _probesL = null;
            DisposeProbes(_probesR); _probesR = null;
            _probeSamp?.Dispose(); _probeSamp = null;
            _probePs?.Dispose(); _probePs = null;
            _probeVs?.Dispose(); _probeVs = null;
            // The immediate context is owned by the Device (SharpDX returns the same cached
            // instance to every caller). Disposing it here would kill the renderer's context.
            _probeCtx = null;
            _devicePtr = IntPtr.Zero;
        }

        private static void DisposeProbes(SlotProbe[]? probes)
        {
            if (probes == null) return;
            foreach (var p in probes) p.Dispose();
        }

        private void DisconnectMmf()
        {
            _accessor?.Dispose();
            _mmf?.Dispose();
            _accessor = null;
            _mmf = null;
            CompositorPid = 0;
        }

        public void Dispose()
        {
            ReleaseTextures();
            DisposeProbeResources();
            DisconnectMmf();
        }
    }
}
