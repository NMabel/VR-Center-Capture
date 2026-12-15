using System;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;
using D3D11Device = SharpDX.Direct3D11.Device;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;

namespace CenterCapture
{
    public class DrawParams
    {
        public Pose OutputCamera;               // virtual centre camera, tracking space (possibly smoothed)
        public HmdFrame Frame;                  // raw eye poses / intrinsics
        public Settings S;
        public bool HaveL, HaveR, SrcSrgb;
        public ShaderResourceView SrvL, SrvR;
        public ShaderResourceView Window;
        public int WindowWidth, WindowHeight;
    }

    /// <summary>
    /// Re-projects the compositor's eye images into one virtual camera centred on the head.
    /// Eye images are copied into mip-mapped textures (less shimmer when the output is smaller than the source).
    /// Because the virtual camera pose is separate from the real head pose, pose smoothing = warping the view.
    /// </summary>
    public class Renderer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct CB
        {
            public Vector4 TL0, TL1, TL2, TR0, TR1, TR2;
            public Vector4 IntrL, IntrR;
            public Vector4 View;    // tanHalfH, tanHalfV, focusDistance, 0
            public Vector4 Mix;     // mode, feather, srgbEncode, sourceMip
            public Vector4 Flags;   // haveL, haveR, 0, 0
        }

        const string Hlsl = @"
cbuffer CB : register(b0) {
  float4 TL0, TL1, TL2, TR0, TR1, TR2;
  float4 IntrL, IntrR;
  float4 View;
  float4 Mix;
  float4 Flags;
};
Texture2D texL : register(t0);
Texture2D texR : register(t1);
SamplerState samp : register(s0);

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID) {
  VSOut o;
  float2 uv = float2((id << 1) & 2, id & 2);
  o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
  o.uv = uv;
  return o;
}

// project a point in output-camera space into one eye image
void eyeUV(float4 r0, float4 r1, float4 r2, float4 intr, float3 P, out float2 uv, out float valid) {
  valid = 0; uv = float2(0, 0);
  float3 pe = float3(dot(r0.xyz, P) + r0.w, dot(r1.xyz, P) + r1.w, dot(r2.xyz, P) + r2.w);
  float d = -pe.z;
  if (d <= 0.0001) return;
  float tx = pe.x / d, ty = pe.y / d;
  float u = (tx - intr.x) / (intr.y - intr.x);
  float v = (intr.z - ty) / (intr.z + intr.w);
  uv = float2(u, v);
  float2 e = min(uv, 1.0 - uv);
  float m = min(e.x, e.y);
  valid = m >= 0 ? smoothstep(0.0, 0.02, m) : 0;
}

float3 encodeSrgb(float3 c) {
  c = saturate(c);
  return lerp(c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055, step(0.0031308, c));
}

float3 rayAt(float2 ndc) { return float3(ndc.x * View.x, ndc.y * View.y, -1); }

float4 WindowPS(VSOut i) : SV_Target {
  float2 uv = (i.uv - 0.5) * View.xy + View.zw + 0.5;
  if (any(uv < 0) || any(uv > 1)) return float4(0, 0, 0, 1);
  return float4(texL.SampleLevel(samp, uv, 0).rgb, 1);
}

float4 PS(VSOut i) : SV_Target {
  float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
  int mode = (int)(Mix.x + 0.5);
  float3 P = rayAt(ndc) * View.z;

  float2 uvL, uvR; float vL, vR;
  eyeUV(TL0, TL1, TL2, IntrL, P, uvL, vL);
  eyeUV(TR0, TR1, TR2, IntrR, P, uvR, vR);
  float3 cL = texL.SampleLevel(samp, saturate(uvL), Mix.w).rgb;
  float3 cR = texR.SampleLevel(samp, saturate(uvR), Mix.w).rgb;
  vL *= Flags.x; vR *= Flags.y;

  float f = max(Mix.y, 0.002);
  float wS = smoothstep(-f, f, ndc.x);
  float wR;
  if (mode == 0) wR = wS;
  else if (mode == 1) wR = 0.5;
  else if (mode == 2) wR = 0.0;
  else wR = 1.0;

  float wl = (1 - wR) * vL, wr = wR * vR;
  float s = wl + wr;
  float3 pref = (cL * wl + cR * wr) / max(s, 1e-4);
  float3 any  = (cL * vL + cR * vR) / max(vL + vR, 1e-4);
  float cov = saturate(vL + vR);
  float3 c = lerp(any, pref, saturate(s)) * cov;

  if (Mix.z > 0.5) c = encodeSrgb(c);
  return float4(c, 1);
}
";

        sealed class MipCopy
        {
            public IntPtr SrcPtr; public SharpDX.Direct3D11.Resource SrcRes;
            public Texture2D Tex; public ShaderResourceView Srv; public int W, H, Mips;
            public void Dispose() { Srv?.Dispose(); Tex?.Dispose(); SrcRes?.Dispose(); Srv = null; Tex = null; SrcRes = null; SrcPtr = IntPtr.Zero; }
        }

        D3D11Device _dev;
        DeviceContext _ctx;
        SwapChain1 _swap;
        RenderTargetView _rtv;
        VertexShader _vs;
        PixelShader _psFinal, _psWindow;
        D3D11Buffer _cb;
        SamplerState _samp;
        MipCopy _mipL = new MipCopy(), _mipR = new MipCopy();
        int _w, _h;

        public D3D11Device Device => _dev;
        public int AdapterIndex { get; private set; }
        public string AdapterName { get; private set; }

        public Renderer(IntPtr hwnd, int width, int height, int adapterIndex)
        {
            _w = Math.Max(2, width); _h = Math.Max(2, height);
            using (var factory = new Factory1())
            {
                if (adapterIndex < 0 || adapterIndex >= factory.GetAdapterCount1())
                    adapterIndex = PickBestAdapter(factory);
                AdapterIndex = adapterIndex;
                using (var adapter = factory.GetAdapter1(adapterIndex))
                {
                    AdapterName = adapter.Description1.Description;
                    _dev = new D3D11Device(adapter, DeviceCreationFlags.BgraSupport, FeatureLevel.Level_11_0);
                    _ctx = _dev.ImmediateContext;

                    var desc = new SwapChainDescription1
                    {
                        Width = _w, Height = _h,
                        Format = Format.B8G8R8A8_UNorm,
                        Stereo = false,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = Usage.RenderTargetOutput,
                        BufferCount = 2,
                        Scaling = Scaling.Stretch,
                        SwapEffect = SwapEffect.FlipDiscard,
                        AlphaMode = AlphaMode.Ignore,
                        Flags = SwapChainFlags.None
                    };
                    using (var f2 = factory.QueryInterface<Factory2>())
                    {
                        _swap = new SwapChain1(f2, _dev, hwnd, ref desc);
                        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
                    }
                }
            }
            CreateRtv();

            _vs = new VertexShader(_dev, Compile("VS", "vs_5_0"));
            _psFinal = new PixelShader(_dev, Compile("PS", "ps_5_0"));

            _cb = new D3D11Buffer(_dev, Marshal.SizeOf<CB>(), ResourceUsage.Default,
                BindFlags.ConstantBuffer, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
            _samp = MakeSampler(Filter.MinMagMipLinear);
        }

        byte[] Compile(string entry, string profile)
        {
            var r = ShaderBytecode.Compile(Hlsl, entry, profile);
            if (r.HasErrors) throw new Exception(entry + ": " + r.Message);
            return r.Bytecode.Data;
        }

        SamplerState MakeSampler(Filter f) => new SamplerState(_dev, new SamplerStateDescription
        {
            Filter = f,
            AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
            ComparisonFunction = Comparison.Never, MinimumLod = 0, MaximumLod = float.MaxValue
        });

        static int PickBestAdapter(Factory1 factory)
        {
            int best = 0; long bestMem = -1;
            for (int i = 0; i < factory.GetAdapterCount1(); i++)
            {
                using (var a = factory.GetAdapter1(i))
                {
                    if ((a.Description1.Flags & AdapterFlags.Software) != 0) continue;
                    long mem = (long)a.Description1.DedicatedVideoMemory;
                    if (mem > bestMem) { bestMem = mem; best = i; }
                }
            }
            return best;
        }

        void CreateRtv()
        {
            using (var bb = _swap.GetBackBuffer<Texture2D>(0))
                _rtv = new RenderTargetView(_dev, bb);
        }

        public void Resize(int w, int h)
        {
            w = Math.Max(2, w); h = Math.Max(2, h);
            if (w == _w && h == _h) return;
            _w = w; _h = h;
            _ctx.OutputMerger.SetRenderTargets((RenderTargetView)null);
            _rtv?.Dispose(); _rtv = null;
            _swap.ResizeBuffers(0, w, h, Format.Unknown, SwapChainFlags.None);
            CreateRtv();
        }

        // ---------------------------------------------------------------- helpers
        static Vector4 Row(Vector3 ex, Vector3 ey, Vector3 ez, Vector3 t, int r)
        {
            switch (r)
            {
                case 0: return new Vector4(ex.X, ey.X, ez.X, t.X);
                case 1: return new Vector4(ex.Y, ey.Y, ez.Y, t.Y);
                default: return new Vector4(ex.Z, ey.Z, ez.Z, t.Z);
            }
        }

        static void RowsOf(Pose p, out Vector4 r0, out Vector4 r1, out Vector4 r2)
        {
            var ex = Vector3.Transform(Vector3.UnitX, p.Q);
            var ey = Vector3.Transform(Vector3.UnitY, p.Q);
            var ez = Vector3.Transform(Vector3.UnitZ, p.Q);
            r0 = Row(ex, ey, ez, p.P, 0); r1 = Row(ex, ey, ez, p.P, 1); r2 = Row(ex, ey, ez, p.P, 2);
        }

        static Vector4 Intr(EyeIntrinsics i) => new Vector4(i.Left, i.Right, i.Up, i.Down);

        /// <summary>Copies the compositor's eye texture into our own mip-mapped texture and regenerates mips.</summary>
        ShaderResourceView UpdateMip(MipCopy m, ShaderResourceView src)
        {
            if (src == null) return null;
            if (m.Tex == null || m.SrcPtr != src.NativePointer)
            {
                m.Dispose();
                m.SrcPtr = src.NativePointer;
                m.SrcRes = src.Resource;
                SharpDX.DXGI.Format fmt = src.Description.Format;
                using (var t = m.SrcRes.QueryInterface<Texture2D>())
                {
                    var d = t.Description;
                    if (fmt == Format.Unknown) fmt = d.Format;
                    m.W = d.Width; m.H = d.Height;
                    m.Tex = new Texture2D(_dev, new Texture2DDescription
                    {
                        Width = d.Width, Height = d.Height, MipLevels = 0, ArraySize = 1, Format = fmt,
                        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                        CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.GenerateMipMaps
                    });
                }
                m.Srv = new ShaderResourceView(_dev, m.Tex);
                m.Mips = m.Tex.Description.MipLevels;
            }
            _ctx.CopySubresourceRegion(m.SrcRes, 0, null, m.Tex, 0, 0, 0, 0);
            _ctx.GenerateMips(m.Srv);
            return m.Srv;
        }

        void Fullscreen(PixelShader ps, RenderTargetView target, int w, int h)
        {
            _ctx.OutputMerger.SetRenderTargets(target);
            _ctx.Rasterizer.SetViewport(0, 0, w, h);
            _ctx.InputAssembler.InputLayout = null;
            _ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _ctx.VertexShader.Set(_vs);
            _ctx.PixelShader.Set(ps);
            _ctx.Draw(3, 0);
        }

        /// <returns>false if the device was lost and the caller should rebuild the renderer.</returns>
        public bool Draw(DrawParams d, bool haveSource)
        {
            try
            {
                _ctx.OutputMerger.SetRenderTargets(_rtv);
                _ctx.Rasterizer.SetViewport(0, 0, _w, _h);
                _ctx.ClearRenderTargetView(_rtv, new RawColor4(0, 0, 0, 1));

                // Even a stale eye texture must never appear in window mode.
                if (haveSource && d?.S.WindowMode == true)
                {
                    if (d.Window != null && d.WindowWidth > 0 && d.WindowHeight > 0)
                    {
                        _psWindow ??= new PixelShader(_dev, Compile("WindowPS", "ps_5_0"));
                        float scale = MathF.Min((float)_w / d.WindowWidth, (float)_h / d.WindowHeight) * d.S.WindowZoom / 100f;
                        float w = d.WindowWidth * scale, h = d.WindowHeight * scale;
                        var cb = new CB { View = new Vector4(_w / w, _h / h, d.S.WindowX / w, -d.S.WindowY / h) };
                        _ctx.UpdateSubresource(ref cb, _cb);
                        _ctx.PixelShader.SetConstantBuffer(0, _cb);
                        _ctx.PixelShader.SetSampler(0, _samp);
                        _ctx.PixelShader.SetShaderResource(0, d.Window);
                        try { Fullscreen(_psWindow, _rtv, _w, _h); }
                        finally { _ctx.PixelShader.SetShaderResource(0, null); }
                    }
                }
                else if (haveSource && d != null && (d.SrvL != null || d.SrvR != null))
                {
                    var s = d.S;
                    var srvL = UpdateMip(_mipL, d.SrvL);
                    var srvR = UpdateMip(_mipR, d.SrvR);
                    var mm = _mipL.Tex != null && d.SrvL != null ? _mipL : _mipR;

                    // eye camera (raw) <- output camera:  T_k = E_k^-1 * O
                    var eL = Pose.Mul(d.Frame.Head, d.Frame.EyeToHeadL);
                    var eR = Pose.Mul(d.Frame.Head, d.Frame.EyeToHeadR);
                    var tL = Pose.Mul(eL.Inverse(), d.OutputCamera);
                    var tR = Pose.Mul(eR.Inverse(), d.OutputCamera);

                    int shaderMode = s.EyeMixMode;
                    if (s.EyeMixMode == EyeMixMode.CenterCamera)
                        shaderMode = s.SourceEye == 1 ? EyeMixMode.RightOnly : EyeMixMode.LeftOnly;
                    float tanH = MathF.Tan(s.OutputFovDeg * 0.5f * MathF.PI / 180f);
                    // source texels per unit tangent vs output pixels per unit tangent -> mip level that matches the scale
                    float srcPerTan = mm.W / (0.5f * ((d.Frame.IntrL.Right - d.Frame.IntrL.Left) + (d.Frame.IntrR.Right - d.Frame.IntrR.Left)));
                    float outPerTan = _w / (2f * tanH);
                    float ratio = MathF.Max(1f, srcPerTan / outPerTan);
                    float maxMip = Math.Max(0, mm.Mips - 1);
                    float finalMip = Math.Clamp(MathF.Log2(ratio), 0f, maxMip);

                    var cb = new CB();
                    RowsOf(tL, out cb.TL0, out cb.TL1, out cb.TL2);
                    RowsOf(tR, out cb.TR0, out cb.TR1, out cb.TR2);
                    cb.IntrL = Intr(d.Frame.IntrL);
                    cb.IntrR = Intr(d.Frame.IntrR);
                    cb.View = new Vector4(tanH, tanH * _h / _w, s.FocusDistance, 0);
                    cb.Mix = new Vector4(shaderMode, s.SeamFeather / 100f, d.SrcSrgb ? 1f : 0f, finalMip);
                    cb.Flags = new Vector4(d.HaveL ? 1f : 0f, d.HaveR ? 1f : 0f, 0, 0);
                    _ctx.UpdateSubresource(ref cb, _cb);

                    _ctx.PixelShader.SetConstantBuffer(0, _cb);
                    _ctx.PixelShader.SetSampler(0, _samp);
                    _ctx.PixelShader.SetShaderResource(0, srvL ?? srvR);
                    _ctx.PixelShader.SetShaderResource(1, srvR ?? srvL);

                    Fullscreen(_psFinal, _rtv, _w, _h);
                    _ctx.PixelShader.SetShaderResource(0, null);
                    _ctx.PixelShader.SetShaderResource(1, null);
                }

                if (ShotPath != null)
                {
                    try { SaveBackBuffer(ShotPath); ShotResult = "ok"; } catch (Exception ex) { ShotResult = ex.Message; }
                    ShotPath = null;
                }
                var r = _swap.Present(d != null && d.S.VSync ? 1 : 0, PresentFlags.None);
                return !r.Failure;
            }
            catch (SharpDXException ex)
            {
                var code = ex.ResultCode;
                if (code == SharpDX.DXGI.ResultCode.DeviceRemoved || code == SharpDX.DXGI.ResultCode.DeviceReset ||
                    code == SharpDX.DXGI.ResultCode.DeviceHung)
                    return false;
                throw;
            }
        }

        public string ShotPath;            // set by caller; Draw() saves the frame to this path just before Present
        public string ShotResult;          // "ok" or error text after a shot was attempted

        void SaveBackBuffer(string path)
        {
            using (var bb = _swap.GetBackBuffer<Texture2D>(0))
            {
                var d = bb.Description;
                d.Usage = ResourceUsage.Staging; d.BindFlags = BindFlags.None; d.CpuAccessFlags = CpuAccessFlags.Read; d.OptionFlags = ResourceOptionFlags.None;
                using (var st = new Texture2D(_dev, d))
                {
                    _ctx.CopyResource(bb, st);
                    var box = _ctx.MapSubresource(st, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
                    using (var bmp = new System.Drawing.Bitmap(d.Width, d.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                    {
                        var bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, d.Width, d.Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                        for (int y = 0; y < d.Height; y++)
                            Utilities.CopyMemory(bd.Scan0 + y * bd.Stride, box.DataPointer + y * box.RowPitch, d.Width * 4);
                        bmp.UnlockBits(bd);
                        _ctx.UnmapSubresource(st, 0);
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
            }
        }

        /// <summary>Drop cached copies of compositor textures (call when the mirror is released/reacquired).</summary>
        public void ReleaseSourceCopies() { _mipL.Dispose(); _mipR.Dispose(); }

        public void Dispose()
        {
            _ctx?.ClearState();
            ReleaseSourceCopies();
            _samp?.Dispose(); _cb?.Dispose();
            _psWindow?.Dispose(); _psFinal?.Dispose(); _vs?.Dispose();
            _rtv?.Dispose(); _swap?.Dispose(); _ctx?.Dispose(); _dev?.Dispose();
        }
    }
}
