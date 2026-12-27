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

namespace VRMirrorTools
{
    public class DrawParams
    {
        internal int LabView;
        internal bool HudDiagnostic;
        public Pose OutputCamera;               // virtual centre camera, tracking space (possibly smoothed)
        public HmdFrame Frame;                  // raw eye poses / intrinsics
        public Settings S;
        public bool HaveL, HaveR, SrcSrgb;
        public ShaderResourceView SrvL, SrvR;
        public ShaderResourceView Window;
        public int WindowWidth, WindowHeight;
        // Mono image already rendered by CSP's GeometryShot.
        public bool CspShot;
        public float CspGamma = 1f;
        public float CspWhitePoint = 1f;
        public bool CspLcsAware;

        // ---- Tier 2 GPU depth warp (game eye color + real scene depth) ----
        public long XrRevision;
        public int XrDirect;
        public bool XrRight;
        public bool GameWarp, OpenXrDepth, XrWireframe;
        public ShaderResourceView DepthL, DepthR;
        public bool DepthDoubleWide, DepthReversedZ;
        public float NearZ, FarZ;
        public int SrcWidth, SrcHeight;
        // Debug: 1 = left only, 2 = right only (primary), 3 = both (default).
        public int EyeMask = 3;
        // Debug: show the source right-eye linear depth instead of colour.
        public bool DebugDepth;
        // Debug: red = right eye can supply, green = left eye can supply, yellow = both.
        public bool DebugWarpMask;
    }

    /// <summary>
    /// Re-projects the compositor's eye images into one virtual camera centred on the head.
    /// Eye images are copied into mip-mapped textures (less shimmer when the output is smaller than the source).
    /// Because the virtual camera pose is separate from the real head pose, pose smoothing = warping the view.
    /// </summary>
    public partial class Renderer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct CB
        {
            public Vector4 TL0, TL1, TL2, TR0, TR1, TR2;
            public Vector4 IntrL, IntrR;
            public Vector4 View;    // tanHalfH, tanHalfV, focusDistance, 0
            public Vector4 Mix;     // mode, feather, srgbEncode, sourceMip
            public Vector4 Flags;   // haveL, haveR, 0, 0
            public Vector4 MaskA;   // enabled, shape, 0, scale
            public Vector4 MaskB;   // extentX, extentY, windowAspect, 0
            public Vector4 Warp0;   // srcW, srcH, outW, outH
            public Vector4 Warp1;   // near, far, reversedZ, doubleWide
            public Vector4 Warp2;   // encodeSrgb, eyeMask, 0, 0
            public Vector4 WarpL0, WarpL1, WarpL2;  // eye->output affine rows (left)
            public Vector4 WarpR0, WarpR1, WarpR2;  // eye->output affine rows (right)
        }

        const string Hlsl = @"
cbuffer CB : register(b0) {
  float4 TL0, TL1, TL2, TR0, TR1, TR2;
  float4 IntrL, IntrR;
  float4 View;
  float4 Mix;
  float4 Flags;
  float4 MaskA;
  float4 MaskB;
  float4 Warp0, Warp1, Warp2;
  float4 WarpL0, WarpL1, WarpL2, WarpR0, WarpR1, WarpR2;
};
Texture2D texL : register(t0);
Texture2D texR : register(t1);
Texture2D texDL : register(t2);
Texture2D texDR : register(t3);
SamplerState samp : register(s0);

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

float cross2(float2 a, float2 b) { return a.x * b.y - a.y * b.x; }

float insideConvex5(float2 p, float2 v0, float2 v1, float2 v2, float2 v3, float2 v4) {
  float c0 = step(0.0, cross2(v1 - v0, p - v0));
  float c1 = step(0.0, cross2(v2 - v1, p - v1));
  float c2 = step(0.0, cross2(v3 - v2, p - v2));
  float c3 = step(0.0, cross2(v4 - v3, p - v3));
  float c4 = step(0.0, cross2(v0 - v4, p - v4));
  return c0 * c1 * c2 * c3 * c4;
}

float insideConvex6(float2 p, float2 v0, float2 v1, float2 v2, float2 v3, float2 v4, float2 v5) {
  float c0 = step(0.0, cross2(v1 - v0, p - v0));
  float c1 = step(0.0, cross2(v2 - v1, p - v1));
  float c2 = step(0.0, cross2(v3 - v2, p - v2));
  float c3 = step(0.0, cross2(v4 - v3, p - v3));
  float c4 = step(0.0, cross2(v5 - v4, p - v4));
  float c5 = step(0.0, cross2(v0 - v5, p - v5));
  return c0 * c1 * c2 * c3 * c4 * c5;
}

// Virtual culling mask in aspect-corrected screen space. Outside the chosen shape the
// pixel is never shaded (the CPU also scissors drawing to the shape's bounding box).
float insideMask(float2 ndc) {
  if (MaskA.x < 0.5) return 1.0;
  float2 p = float2(ndc.x * MaskB.z, ndc.y) / max(MaskA.w, 1e-6);
  int shape = (int)(MaskA.y + 0.5);
  if (shape == 0 || shape == 1 || shape >= 6)
    return (abs(p.x) <= MaskB.x && abs(p.y) <= MaskB.y) ? 1.0 : 0.0;
  if (shape == 3)
    return dot(p, p) <= 1.0 ? 1.0 : 0.0;
  if (shape == 2) {
    float ey = MaskB.y;
    if (p.y < -ey || p.y > ey) return 0.0;
    return abs(p.x) <= (ey - p.y) / (2.0 * ey) ? 1.0 : 0.0;
  }
  if (shape == 4)
    return insideConvex5(p,
      float2(0.0, 0.9045085), float2(-0.9510565, 0.2135255), float2(-0.5877853, -0.9045085),
      float2(0.5877853, -0.9045085), float2(0.9510565, 0.2135255));
  return insideConvex6(p,
    float2(0.0, 1.0), float2(-0.8660254, 0.5), float2(-0.8660254, -0.5),
    float2(0.0, -1.0), float2(0.8660254, -0.5), float2(0.8660254, 0.5));
}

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
  float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
  if (insideMask(ndc) < 0.5) return float4(0, 0, 0, 1);
  float2 uv = (i.uv - 0.5) * View.xy + View.zw + 0.5;
  if (any(uv < 0) || any(uv > 1)) return float4(0, 0, 0, 1);
  return float4(texL.SampleLevel(samp, uv, 0).rgb, 1);
}

// Present the CSP texture without an unverified second tonemapping pass.
float4 CspShotPS(VSOut i) : SV_Target {
  float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
  if (insideMask(ndc) < 0.5) return float4(0, 0, 0, 1);
  float2 uv = (i.uv - 0.5) * View.xy + View.zw + 0.5;
  if (any(uv < 0) || any(uv > 1)) return float4(0, 0, 0, 1);
  return float4(texL.SampleLevel(samp, uv, 0).rgb, 1);
}

float4 PS(VSOut i) : SV_Target {
  float2 ndc = float2(i.uv.x * 2 - 1, 1 - i.uv.y * 2);
  if (insideMask(ndc) < 0.5) return float4(0, 0, 0, 1);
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

// ---- Tier 2 depth-aware reprojection (mirrors DepthWarp.cs) ----
// Each output pixel traces a ray in the virtual camera and, for each source eye,
// iterates source pixel -> surface point -> output pixel until the sampled eye
// pixel lands on the target. The nearer eye wins; true disocclusions stay black.

float linearizeDepthG(float z, float nearZ, float farZ, float rev) {
  z = saturate(z);
  if (rev > 0.5) return farZ / (1.0 + z * (farZ - nearZ) / nearZ);
  return nearZ / max(1.0 - z * (farZ - nearZ) / farZ, 1e-6);
}

float3 mulAffine(float4 r0, float4 r1, float4 r2, float3 p) {
  return float3(dot(r0.xyz, p) + r0.w, dot(r1.xyz, p) + r1.w, dot(r2.xyz, p) + r2.w);
}

// Transpose of the affine linear part: maps output-camera direction/delta into eye space.
float3 mulAffineT(float4 r0, float4 r1, float4 r2, float3 v) {
  return float3(r0.x * v.x + r1.x * v.y + r2.x * v.z,
                r0.y * v.x + r1.y * v.y + r2.y * v.z,
                r0.z * v.x + r1.z * v.y + r2.z * v.z);
}

// Nearest depth sample at a continuous eye-image coordinate (u,v in 0..1).
float sampleDepthUV(int eye, float u, float v) {
  // Nearest depth keeps foreground/background depths from blending into fake
  // in-between surfaces along silhouettes. The iteration coordinates stay
  // continuous, so convergence does not stall on the source grid.
  float srcW = Warp0.x, srcH = Warp0.y;
  int ix = clamp((int)floor(u * srcW), 0, (int)srcW - 1);
  int iy = clamp((int)floor(v * srcH), 0, (int)srcH - 1);
#ifdef OPENXR_METRES
    return eye == 0 ? texDL.Load(int3(ix, iy, 0)).a : texDR.Load(int3(ix, iy, 0)).a;
#else
  if (Warp1.w > 0.5) {
    // double-wide: left eye is the left half, right eye the right half
    int ox = (eye == 1) ? (int)srcW : 0;
    return texDL.Load(int3(ix + ox, iy, 0)).r;
  }
  return eye == 0 ? texDL.Load(int3(ix, iy, 0)).r : texDR.Load(int3(ix, iy, 0)).r;
#endif
}

bool warpEye(int eye, float3 rayOut, float4 intr, float4 r0, float4 r1, float4 r2,
             float2 targetPx, out float dOut, out float3 colorOut) {
  dOut = 0.0; colorOut = float3(0, 0, 0);
  float srcW = Warp0.x, srcH = Warp0.y, outW = Warp0.z, outH = Warp0.w;
  float nearZ = Warp1.x, farZ = Warp1.y, rev = Warp1.z;
  float tanH = View.x, tanV = View.y;

  float3 de = mulAffineT(r0, r1, r2, rayOut);
  if (de.z >= -1e-5) return false;
  float tx = de.x / -de.z, ty = de.y / -de.z;
  float fx = (tx - intr.x) / (intr.y - intr.x) * srcW;
  float fy = (intr.z - ty) / (intr.z + intr.w) * srcH;
  float srcPxPerOutX = (srcW / (intr.y - intr.x)) / (outW / (2.0 * tanH));
  float srcPxPerOutY = (srcH / (intr.z + intr.w)) / (outH / (2.0 * tanV));

#ifdef OPENXR_METRES
  float2 previous = float2(-100,-100);
#endif
  for (int it = 0; it < 32; ++it) {
    if (fx < 0.0 || fx > srcW || fy < 0.0 || fy > srcH) return false;
    float u = clamp(fx / srcW, 0.0, 1.0);
    float v = clamp(fy / srcH, 0.0, 1.0);
    float ndc = sampleDepthUV(eye, u, v);
    if (ndc != ndc) return false;
#ifdef OPENXR_METRES
    float d = ndc;
#else
    float d = linearizeDepthG(ndc, nearZ, farZ, rev);
#endif
    if (!(d > 0.0) || isinf(d)) return false;

    float stx = intr.x + u * (intr.y - intr.x);
    float sty = intr.z - v * (intr.z + intr.w);
    float3 pEye = float3(stx * d, sty * d, -d);
    float3 pOut = mulAffine(r0, r1, r2, pEye);
    if (pOut.z >= -1e-4) return false;
    float dd = -pOut.z;
    float otx = pOut.x / dd, oty = pOut.y / dd;
    float ofx = (otx / tanH * 0.5 + 0.5) * outW;
    float ofy = (0.5 - oty / tanV * 0.5) * outH;
    float ex = targetPx.x - ofx, ey = targetPx.y - ofy;
    float err = sqrt(ex * ex + ey * ey);
    if (err <= 0.75) {
      dOut = dd;
      float2 sampUV = float2(u, v) +
        float2(ex * srcPxPerOutX, ey * srcPxPerOutY) / float2(srcW, srcH);
      sampUV = clamp(sampUV, float2(0.0, 0.0), float2(1.0, 1.0));
#ifdef OPENXR_METRES
      // Packed alpha carries metres. When the bilinear footprint straddles
      // a silhouette, use the exact texel that solved the depth projection.
      float4 filtered = eye == 0 ? texL.SampleLevel(samp, sampUV, 0)
                                 : texR.SampleLevel(samp, sampUV, 0);
      colorOut = filtered.rgb;
      if (abs(filtered.a - d) > 0.03 * d) {
        int3 at = int3(min(int2(fx,fy), int2(srcW,srcH)-1),0);
        colorOut = eye == 0 ? texL.Load(at).rgb : texR.Load(at).rgb;
      }
#else
      colorOut = (eye == 0 ? texL.SampleLevel(samp, sampUV, 0).rgb
                           : texR.SampleLevel(samp, sampUV, 0).rgb);
#endif
      return true;
    }
    // Output-pixel error -> output tangent error -> eye source pixels.
    float dtx = ex * (2.0 * tanH / outW);
    float dty = -ey * (2.0 * tanV / outH);
    float3 dE = mulAffineT(r0, r1, r2, float3(dtx, dty, 0.0));
#ifdef OPENXR_METRES
    float2 current = float2(fx,fy);
#endif
    fx += dE.x / (intr.y - intr.x) * srcW;
    fy += -dE.y / (intr.z + intr.w) * srcH;
#ifdef OPENXR_METRES
    // Stop bouncing between near and far surfaces at an occlusion.
    if (all(abs(float2(fx,fy)-previous)<0.001)) return false;
    previous = current;
#endif
  }
  return false;
}

bool warpPixel(float2 targetPx, out float3 col, out float depth) {
  col = float3(0, 0, 0);
  depth = 1e30;
  float2 uv = targetPx / float2(Warp0.z, Warp0.w);
  float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
  float3 rayOut = float3(ndc.x * View.x, ndc.y * View.y, -1.0);

  float d; float3 c;
  // De-stereo: both eyes are reprojected into the same centred mono camera.
  // Slot 1 is primary. The other eye fills gaps.
  if (Warp2.y > 1.5 && warpEye(1, rayOut, IntrR, WarpR0, WarpR1, WarpR2, targetPx, d, c)) {
    col = c; depth = d;
#ifdef OPENXR_METRES
    // Prefer the visible foreground on strong disagreements. Keep the
    // selected eye for near-equal surfaces, text and specular differences.
    [branch] if (Flags.x > 0.5 && Warp2.y > 0.5) {
      float other; float3 alternate;
      if (warpEye(0, rayOut, IntrL, WarpL0, WarpL1, WarpL2, targetPx, other, alternate)
          && other < d * 0.90 && d-other > 0.02) {
        col = alternate; depth = other;
      }
    }
#endif
    return true;
  }
  if (Warp2.y > 0.5 && warpEye(0, rayOut, IntrL, WarpL0, WarpL1, WarpL2, targetPx, d, c)) {
    col = c; depth = d; return true;
  }
  return false;
}

float4 XrImage(VSOut i) : SV_Target {
  float2 uv=(i.uv-0.5)*View.xy+0.5;
  if (any(uv<0) || any(uv>=1)) return float4(0,0,0,1);
  float4 pixel=texL.Load(int3(int2(uv*Warp0.xy),0));
  if (View.z<1.5) return float4(View.w>0 ? encodeSrgb(pixel.rgb) : pixel.rgb,1);
  float grey=View.z<2.5 ? saturate(pixel.a) : saturate(1-log10(max(pixel.a,0.1)*10)/3);
  return float4(grey,grey,grey,1);
}

// Offline-only entry point, compiled separately from live capture.
float4 PSLab(VSOut i) : SV_Target {
    float2 ndc=float2(i.uv.x*2-1,1-i.uv.y*2);
    if(insideMask(ndc)<0.5)return float4(0,0,0,1);
    float3 ray=float3(ndc*View.xy,-1);
    float dl,dr; float3 c;
    bool l=warpEye(0,ray,IntrL,WarpL0,WarpL1,WarpL2,i.uv*Warp0.zw,dl,c);
    bool r=warpEye(1,ray,IntrR,WarpR0,WarpR1,WarpR2,i.uv*Warp0.zw,dr,c);
    bool mismatch=l && r && abs(dl-dr)>max(0.02,0.1*max(dl,dr));
    if(Flags.w<1.5) {
      if(mismatch)return float4(1,0,0,1);
      if(l && r)return float4(0,1,0,1);
      return (l||r)?float4(1,1,0,1):float4(0,0,0,1);
    }
    bool useLeft=l && (!r || (Flags.x>0.5 && mismatch && dl<dr));
    if(Flags.w<2.5) {
      if(!l && !r)return float4(0,0,0,1);
      return (useLeft!=(Mix.x>0.5))?float4(0,1,0,1):float4(1,0,0,1);
    }
    float z=useLeft?dl:dr;
    float gradient=0;
    float adj; float3 unused;
    if(warpPixel(i.uv*Warp0.zw+float2(1,0),unused,adj))gradient=abs(z-adj);
    if(warpPixel(i.uv*Warp0.zw+float2(0,1),unused,adj))gradient=max(gradient,abs(z-adj));
    return (l||r) && gradient>max(0.02,0.1*z)?float4(1,1,1,1):float4(0,0,0,1);
}

float4 PSWarp(VSOut i) : SV_Target {
  float2 ndc = float2(i.uv.x * 2.0 - 1.0, 1.0 - i.uv.y * 2.0);
  if (insideMask(ndc) < 0.5) return float4(0, 0, 0, 1);
#ifdef OPENXR_METRES
  if (Warp2.z > 0.5) {
    float3 rgb;
    float metres;
    if (!warpPixel(i.uv * Warp0.zw, rgb, metres)) return float4(1,0,1,1);
    // Logarithmic range from 10 cm (white) to 100 m (black).
    float shade = saturate(1.0 - log10(max(metres, 0.1) * 10) / 3.0);
    if (Warp2.z > 1.5) {
      // Project a 10 cm world-space grid in the reconstructed camera frame.
      float3 p = float3(ndc.x * View.x, ndc.y * View.y, -1) * metres * 10;
      float3 width = max(fwidth(p), 0.0001);
      float3 gridDistance = abs(frac(p + 0.5) - 0.5) / width;
      float3 ink = (1 - smoothstep(0.35, 1.1, gridDistance)) * (1 - smoothstep(0.25, 0.6, width)) * step(0.0002, width);
      return float4(rgb * 0.18 + float3(0.1, 0.95, 0.8) * max(ink.x,max(ink.y,ink.z)), 1);
    }
    return float4(shade, shade, shade, 1);
  }
#else
  if (Warp2.z > 0.5) {
    float2 ndcD = float2(i.uv.x * 2.0 - 1.0, 1.0 - i.uv.y * 2.0);
    float tx = ndcD.x * View.x, ty = ndcD.y * View.y;
    float u = (tx - IntrR.x) / (IntrR.y - IntrR.x);
    float v = (IntrR.z - ty) / (IntrR.z + IntrR.w);
    if (u < 0.0 || u > 1.0 || v < 0.0 || v > 1.0) return float4(0, 0, 0, 1);
    float z = sampleDepthUV(1, u, v);
    if (z == 0.0) return float4(1, 0, 1, 1);
    float d = linearizeDepthG(z, Warp1.x, Warp1.y, Warp1.z);
    float t = saturate(log(max(d, Warp1.x) / Warp1.x) / max(log(Warp1.y / Warp1.x), 1e-4));
    return float4(t, t, t, 1);
  }
#endif
  float2 targetPx = float2(i.uv.x * Warp0.z, i.uv.y * Warp0.w);
  if (Warp2.w > 0.5) {
    float3 ray = float3(ndc.x * View.x, ndc.y * View.y, -1.0);
    float dd; float3 cc;
    bool r = warpEye(1, ray, IntrR, WarpR0, WarpR1, WarpR2, targetPx, dd, cc);
    bool l = warpEye(0, ray, IntrL, WarpL0, WarpL1, WarpL2, targetPx, dd, cc);
    return float4(r ? 1.0 : 0.0, l ? 1.0 : 0.0, 0.0, 1.0);
  }
#ifdef OPENXR_METRES
  float3 rgb=0;
  int count=View.w>0.5 ? 1 : 4;
  int hits=0;
  [loop] for(int j=0;j<count;j++) {
    float2 offset=count==1 ? float2(0,0) : float2((j&1)?0.25:-0.25,(j&2)?0.25:-0.25);
    float3 c; float z;
    if(warpPixel(targetPx+offset,c,z)) { rgb+=c; hits++; }
  }
  if(hits>0) rgb/=hits;
  else {
    // Bound search cost and require valid pixels on both sides of the gap.
    float2 radius=clamp(ceil(Warp0.zw/Warp0.xy),1,3);
    int attempts=Flags.x>0.5 ? 6 : 2;
    [loop] for(int k=0;k<attempts;k++) {
      float2 delta=(k&1) ? float2(0,radius.y) : float2(radius.x,0);
      if(k>=2) delta*=k<4 ? 2 : 3;
      if(any(targetPx-delta<0) || any(targetPx+delta>=Warp0.zw)) continue;
      float3 a,b; float da,db;
      if(!warpPixel(targetPx-delta,a,da)) continue;
      if(!warpPixel(targetPx+delta,b,db)) continue;
      rgb=da>db*1.1 ? a : db>da*1.1 ? b : (a+b)*0.5;
      break;
    }
  }
  // Rotation-only patch for baked-in overlays. Slot 1 is the preferred eye.
  [branch] if(Flags.y>0) {
    float2 p=abs(i.uv-float2(0.5,Flags.z))*2/Flags.y;
    float weight=1-smoothstep(0.8,1,max(p.x,p.y));
    float3 ray=mulAffineT(WarpR0,WarpR1,WarpR2,float3(ndc*View.xy,-1));
    if(weight>0 && ray.z<0) {
      float2 t=ray.xy/-ray.z;
      float2 uv=float2((t.x-IntrR.x)/(IntrR.y-IntrR.x),(IntrR.z-t.y)/(IntrR.z+IntrR.w));
      if(all(uv>=0) && all(uv<1) && sampleDepthUV(1,uv.x,uv.y)>0)
        rgb=lerp(rgb,texR.SampleLevel(samp,uv,0).rgb,weight);
    }
  }
  return float4(encodeSrgb(rgb),1);
#else
  // 2x2 supersampling removes shimmering and broken thin geometry (wipers,
  // pillars, text) that single-centre sampling produces when downscaling.
  float3 sum = float3(0, 0, 0);
  int valid = 0;
  for (int s = 0; s < 4; ++s) {
    float2 off = float2((s & 1) ? 0.25 : -0.25, (s & 2) ? 0.25 : -0.25);
    float3 c; float d;
    if (warpPixel(targetPx + off, c, d)) { sum += c; valid++; }
  }
  float3 col;
  if (valid == 4) col = sum * 0.25;
  else if (valid > 0) col = sum / valid;
  else {
    // Disocclusion: fill horizontally from the nearest valid output pixels.
    // When both sides have a sample, prefer the farther surface (background)
    // so foreground silhouettes do not smear across the hole.
    float3 lc = float3(0, 0, 0), rc = float3(0, 0, 0);
    float ld = 0.0, rd = 0.0;
    bool hl = false, hr = false;
    float lx = 0.0, rx = 0.0;
    // Keep inpainting local. Long one-dimensional pulls create conspicuous
    // streaks from the A-pillar/mirror into disocclusion gaps.
    for (int it = 1; it <= 12 && !(hl && hr); ++it) {
      float off = (float)it;
      if (!hl && targetPx.x - off >= 0.5) {
        float3 c; float d;
        if (warpPixel(float2(targetPx.x - off, targetPx.y), c, d)) { hl = true; lc = c; ld = d; lx = off; }
      }
      if (!hr && targetPx.x + off < Warp0.z) {
        float3 c; float d;
        if (warpPixel(float2(targetPx.x + off, targetPx.y), c, d)) { hr = true; rc = c; rd = d; rx = off; }
      }
    }
    if (hl && hr) {
      if (ld > rd * 1.15) col = lc;
      else if (rd > ld * 1.15) col = rc;
      else col = lerp(lc, rc, lx / (lx + rx));
    }
    else if (hl) col = lc;
    else if (hr) col = rc;
    else return float4(0, 0, 0, 1);
  }
  if (Warp2.x > 0.5) col = encodeSrgb(col);
  return float4(col, 1);
#endif
}

";

        sealed class MipCopy
        {
            public Texture2D Tex; public ShaderResourceView Srv; public int W, H, Mips; public Format Fmt;
            public void Dispose() { Srv?.Dispose(); Tex?.Dispose(); Srv = null; Tex = null; W = 0; H = 0; Mips = 0; Fmt = Format.Unknown; }
        }

        readonly StatsOverlay overlay = new();
        internal string OverlayText { get; set; }
        readonly GpuTimer timer = new();
        public double PresentMs {get;private set;}
        long cachedLeft,cachedRight;
        public double GpuMs => timer.Milliseconds;
        float crop = 1;
        long lastCrop;
        D3D11Device _dev;
        DeviceContext _ctx;
        SwapChain1 _swap;
        RenderTargetView _rtv;
        VertexShader _vs;
        PixelShader _psFinal, _psWindow, _psCspShot, _psWarp, _psOpenXr, _psXrImage, _psLab;
        D3D11Buffer _cb;
        SamplerState _samp;
        RasterizerState _rasterDefault, _rasterScissor;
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
            _psWarp = new PixelShader(_dev, Compile("PSWarp", "ps_5_0"));

            _cb = new D3D11Buffer(_dev, Marshal.SizeOf<CB>(), ResourceUsage.Default,
                BindFlags.ConstantBuffer, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
            _samp = MakeSampler(Filter.MinMagMipLinear);
            _rasterDefault = MakeRasterizer(false);
            _rasterScissor = MakeRasterizer(true);
        }

        RasterizerState MakeRasterizer(bool scissor) => new RasterizerState(_dev, new RasterizerStateDescription
        {
            FillMode = FillMode.Solid, CullMode = CullMode.None,
            IsDepthClipEnabled = true, IsScissorEnabled = scissor
        });

        void PrepareMask(MaskGeometry mask)
        {
            if (mask.Enabled)
            {
                _ctx.Rasterizer.State = _rasterScissor;
                _ctx.Rasterizer.SetScissorRectangle(mask.Left, mask.Top, mask.Right, mask.Bottom);
            }
            else _ctx.Rasterizer.State = _rasterDefault;
        }

        static void FillMask(ref CB cb, MaskGeometry mask)
        {
            cb.MaskA = mask.Enabled ? new Vector4(1f, (float)mask.Shape, 0f, mask.Scale) : default;
            cb.MaskB = mask.Enabled ? new Vector4(mask.ExtentX, mask.ExtentY, mask.Aspect, 0f) : default;
        }

        byte[] Compile(string entry, string profile, bool openXr = false)
        {
            using var r = ShaderBytecode.Compile(openXr ? "#define OPENXR_METRES 1\n" + Hlsl : Hlsl, entry, profile);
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

        /// <summary>Compiles every shader entry without a device (used by --selftest).</summary>
        internal static bool VerifyShaders(out string error)
        {
            error = "";
            foreach (var (entry, profile) in new[] { ("VS", "vs_5_0"), ("PS", "ps_5_0"), ("WindowPS", "ps_5_0"), ("CspShotPS", "ps_5_0"), ("PSWarp", "ps_5_0"), ("XrImage","ps_5_0") })
            {
                using var r = ShaderBytecode.Compile(Hlsl, entry, profile);
                if (r.HasErrors) { error = entry + ": " + r.Message; return false; }
            }
            using var xr=ShaderBytecode.Compile("#define OPENXR_METRES 1\n"+Hlsl,"PSWarp","ps_5_0");
            using var diag=ShaderBytecode.Compile("#define OPENXR_METRES 1\n"+Hlsl,"PSLab","ps_5_0");
            if(diag.HasErrors) { error=diag.Message;return false; }
            foreach(var entry in new[]{"Project","MatchHud","ResolveForward"}) {
                using var check=ShaderBytecode.Compile("#define OPENXR_METRES 1\n"+Hlsl+ForwardCode,entry,entry=="ResolveForward"?"ps_5_0":"cs_5_0");
                if(check.HasErrors){error=check.Message;return false;}
            }
            if(xr.HasErrors) { error="OpenXR PSWarp: "+xr.Message; return false; }
            return true;
        }

        /// <summary>Copies the current eye texture into our own mip-mapped texture and regenerates mips.</summary>
        ShaderResourceView UpdateMip(MipCopy m, ShaderResourceView src,long revision,ref long cached)
        {
            if (src == null) return null;
            if(revision!=0 && revision==cached && m.Srv!=null)return m.Srv;
            cached=0;
            string stage = "query";
            int sw = 0, sh = 0;
            Format resFmt = Format.Unknown, srvFmt = Format.Unknown;
            try
            {
                using (var res = src.Resource)
                using (var t = res.QueryInterface<Texture2D>())
                {
                    var d = t.Description;
                    sw = d.Width; sh = d.Height; resFmt = d.Format; srvFmt = src.Description.Format;
                    // SteamVR hands out typeless resource formats with a typed SRV. A typeless
                    // format cannot back an SRV/render target, so always use the SRV's typed one.
                    Format fmt = TypedFormat(srvFmt, resFmt);
                    if (m.Tex == null || m.W != d.Width || m.H != d.Height || m.Fmt != fmt)
                    {
                        stage = "target";
                        m.Dispose();
                        m.W = d.Width; m.H = d.Height; m.Fmt = fmt;
                        m.Tex = new Texture2D(_dev, new Texture2DDescription
                        {
                            Width = d.Width, Height = d.Height, MipLevels = 0, ArraySize = 1, Format = fmt,
                            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                            CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.GenerateMipMaps
                        });
                        m.Srv = new ShaderResourceView(_dev, m.Tex);
                        m.Mips = m.Tex.Description.MipLevels;
                    }
                    stage = "copy";
                    _ctx.CopySubresourceRegion(t, 0, null, m.Tex, 0, 0, 0, 0);
                }
                stage = "mips";
                _ctx.GenerateMips(m.Srv);
                cached=revision;
                return m.Srv;
            }
            catch (SharpDXException ex)
            {
                throw new InvalidOperationException(
                    $"UpdateMip {stage} {sw}x{sh} res={resFmt} srv={srvFmt}: {ex.Message}", ex);
            }
        }

        static Format TypedFormat(Format srvFormat, Format resourceFormat)
        {
            if (srvFormat != Format.Unknown && !FormatHelper.IsTypeless(srvFormat)) return srvFormat;
            if (resourceFormat != Format.Unknown && !FormatHelper.IsTypeless(resourceFormat)) return resourceFormat;
            return Format.B8G8R8A8_UNorm;
        }

        void PrepareTarget(RenderTargetView target, int w, int h)
        {
            _ctx.OutputMerger.SetRenderTargets(target);
            _ctx.Rasterizer.SetViewport(0, 0, w, h);
            _ctx.InputAssembler.InputLayout = null;
            _ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _ctx.VertexShader.Set(_vs);
        }

        void DrawQuad(PixelShader ps)
        {
            _ctx.PixelShader.Set(ps);
            _ctx.Draw(3, 0);
        }

        void Fullscreen(PixelShader ps, RenderTargetView target, int w, int h)
        {
            PrepareTarget(target, w, h);
            DrawQuad(ps);
        }

        /// <returns>false if the device was lost and the caller should rebuild the renderer.</returns>
        public bool Draw(DrawParams d, bool haveSource)
        {
            string stage = "setup";
            LastErrorStage = "";
            timer.Begin(_dev, _ctx);
            try
            {
                _ctx.OutputMerger.SetRenderTargets(_rtv);
                _ctx.Rasterizer.SetViewport(0, 0, _w, _h);
                stage = "clear";
                _ctx.ClearRenderTargetView(_rtv, new RawColor4(0, 0, 0, 1));

                var mask = d != null && haveSource ? CullingMaskMath.Compute(d.S, _w, _h) : default;
                bool canDraw = haveSource && d != null && (!mask.Enabled || !mask.IsEmpty);

                // Even a stale eye texture must never appear in window mode.
                if (canDraw && (d.S.WindowMode || d.S.Source==CaptureSource.Unreal))
                {
                    if (d.Window != null && d.WindowWidth > 0 && d.WindowHeight > 0)
                    {
                        _psWindow ??= new PixelShader(_dev, Compile("WindowPS", "ps_5_0"));
                        float scale = MathF.Min((float)_w / d.WindowWidth, (float)_h / d.WindowHeight) * (d.S.WindowMode ? d.S.WindowZoom / 100f : 1f);
                        float w = d.WindowWidth * scale, h = d.WindowHeight * scale;
                        var cb = new CB { View = new Vector4(_w / w, _h / h, d.S.WindowMode ? d.S.WindowX / w : 0, d.S.WindowMode ? -d.S.WindowY / h : 0) };
                        FillMask(ref cb, mask);
                        PrepareMask(mask);
                        _ctx.UpdateSubresource(ref cb, _cb);
                        _ctx.PixelShader.SetConstantBuffer(0, _cb);
                        _ctx.PixelShader.SetSampler(0, _samp);
                        _ctx.PixelShader.SetShaderResource(0, d.Window);
                        try { Fullscreen(_psWindow, _rtv, _w, _h); }
                        finally { _ctx.PixelShader.SetShaderResource(0, null); }
                    }
                }
                else if (canDraw && d.CspShot && d.SrvL != null &&
                         d.SrcWidth > 0 && d.SrcHeight > 0)
                {
                    stage = "csp-shot";
                    _psCspShot ??= new PixelShader(_dev, Compile("CspShotPS", "ps_5_0"));
                    float scale = MathF.Min((float)_w / d.SrcWidth, (float)_h / d.SrcHeight);
                    float w = d.SrcWidth * scale, h = d.SrcHeight * scale;
                    var cb = new CB
                    {
                        View = new Vector4(_w / w, _h / h, 0, 0),
                        Mix = new Vector4(d.CspGamma, d.CspWhitePoint, d.CspLcsAware ? 1f : 0f, 0)
                    };
                    FillMask(ref cb, mask);
                    PrepareMask(mask);
                    _ctx.UpdateSubresource(ref cb, _cb);
                    _ctx.PixelShader.SetConstantBuffer(0, _cb);
                    _ctx.PixelShader.SetSampler(0, _samp);
                    _ctx.PixelShader.SetShaderResource(0, d.SrvL);
                    try { Fullscreen(_psCspShot, _rtv, _w, _h); }
                    finally { _ctx.PixelShader.SetShaderResource(0, null); }
                }
                else if (canDraw && d.XrDirect!=0)
                {
                    _psXrImage ??= new PixelShader(_dev,Compile("XrImage","ps_5_0"));
                    float scale=MathF.Min((float)_w/d.SrcWidth,(float)_h/d.SrcHeight);
                    var cb=new CB { View=new Vector4(_w/(scale*d.SrcWidth),_h/(scale*d.SrcHeight),d.XrDirect,d.SrcSrgb?1:0),
                        Warp0=new Vector4(d.SrcWidth,d.SrcHeight,0,0) };
                    _ctx.UpdateSubresource(ref cb,_cb);
                    _ctx.PixelShader.SetConstantBuffer(0,_cb);
                    _ctx.PixelShader.SetShaderResource(0,d.XrRight ? d.SrvR : d.SrvL);
                    try { Fullscreen(_psXrImage,_rtv,_w,_h); }
                    finally { _ctx.PixelShader.SetShaderResource(0,null); }
                }
                else if (canDraw && d.GameWarp && d.SrvL != null && d.SrvR != null &&
                         d.DepthL != null && d.DepthR != null && d.SrcWidth > 0 && d.SrcHeight > 0)
                {
                    stage = "warp";
                    // eye-local -> output camera: M = O^-1 * E (E = Head * EyeToHead)
                    var oInv = d.OutputCamera.Inverse();
                    var eL = Pose.Mul(d.Frame.Head, d.Frame.EyeToHeadL);
                    var eR = Pose.Mul(d.Frame.Head, d.Frame.EyeToHeadR);
                    var mL = Pose.Mul(oInv, eL);
                    var mR = Pose.Mul(oInv, eR);

                    float tanH = MathF.Tan(d.S.OutputFovDeg * 0.5f * MathF.PI / 180f);
                    float tanV = tanH * _h / _w;

                    var cb = new CB();
                    // Keep the same physical eye primary in centered and fallback modes.
                    // Diagnostics retain the original left/right coverage labels.
                    bool leftFirst=d.OpenXrDepth && d.S.SourceEye==0 && !d.DebugWarpMask;
                    if(leftFirst) (mL,mR)=(mR,mL);
                    RowsOf(mL, out cb.WarpL0, out cb.WarpL1, out cb.WarpL2);
                    RowsOf(mR, out cb.WarpR0, out cb.WarpR1, out cb.WarpR2);
                    cb.IntrL = Intr(d.Frame.IntrL);
                    cb.IntrR = Intr(d.Frame.IntrR);
                    if(leftFirst) (cb.IntrL,cb.IntrR)=(cb.IntrR,cb.IntrL);
                    cb.View = new Vector4(tanH, tanV, 0, 0);
                    if(d.OpenXrDepth) {
                        cb.View.W=d.S.FastWarp?1:0;
                        cb.Flags=new Vector4(d.S.XrCompareDepth?1:0,d.S.XrHud?d.S.XrHudSize/100f:0,d.S.XrHudY/100f,d.LabView);
                        cb.Mix.X=leftFirst?1:0;
                        cb.Mix.Y=d.S.XrAutoHud && !d.S.XrHud ? 1:0;
                        cb.Mix.Z=d.HudDiagnostic?1:0;
                    }
                    cb.Warp0 = new Vector4(d.SrcWidth, d.SrcHeight, _w, _h);
                    cb.Warp1 = new Vector4(d.NearZ, d.FarZ, d.DepthReversedZ ? 1f : 0f, d.DepthDoubleWide ? 1f : 0f);
                    cb.Warp2 = new Vector4(d.SrcSrgb ? 1f : 0f, d.EyeMask, d.XrWireframe ? 2f : d.DebugDepth ? 1f : 0f, d.DebugWarpMask ? 1f : 0f);
                    FillMask(ref cb, mask);
                    _ctx.UpdateSubresource(ref cb, _cb);
                    _ctx.PixelShader.SetConstantBuffer(0, _cb);
                    _ctx.PixelShader.SetSampler(0, _samp);

                    PrepareMask(mask);
                    _ctx.PixelShader.SetShaderResource(0, leftFirst ? d.SrvR : d.SrvL);
                    _ctx.PixelShader.SetShaderResource(1, leftFirst ? d.SrvL : d.SrvR);
                    _ctx.PixelShader.SetShaderResource(2, leftFirst ? d.DepthR : d.DepthL);
                    _ctx.PixelShader.SetShaderResource(3, leftFirst ? d.DepthL : d.DepthR);
                    try
                    {
                        bool forward=d.OpenXrDepth && d.S.XrForward && !d.XrWireframe && d.LabView==0;
                        if(forward && ForwardError==null) {
                            try { DrawForward(d,leftFirst); }
                            catch(Exception e) { ForwardError=e.Message; DropForward(); }
                        }
                        if(!forward || ForwardError!=null) {
                            if(d.LabView>0) _psLab ??= new PixelShader(_dev,Compile("PSLab","ps_5_0",true));
                            else if (d.OpenXrDepth) _psOpenXr ??= new PixelShader(_dev, Compile("PSWarp", "ps_5_0", true));
                            Fullscreen(d.LabView>0 ? _psLab : d.OpenXrDepth ? _psOpenXr : _psWarp, _rtv, _w, _h);
                        }
                    }
                    finally
                    {
                        _ctx.PixelShader.SetShaderResource(0, null);
                        _ctx.PixelShader.SetShaderResource(1, null);
                        _ctx.PixelShader.SetShaderResource(2, null);
                        _ctx.PixelShader.SetShaderResource(3, null);
                    }
                }
                else if (canDraw && (d.SrvL != null || d.SrvR != null))
                {
                    var s = d.S;
                    stage = "copy-left";
                    var srvL = UpdateMip(_mipL, d.SrvL,d.XrRevision,ref cachedLeft);
                    stage = "copy-right";
                    var srvR = UpdateMip(_mipR, d.SrvR,d.XrRevision,ref cachedRight);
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
                    if (s.ProtectEdges && s.EyeMixMode == EyeMixMode.CenterCamera)
                    {
                        float safe = CameraMath.SafeScale(s.SourceEye == 0 ? tL : tR,
                            s.SourceEye == 0 ? d.Frame.IntrL : d.Frame.IntrR, tanH, (float)_w/_h, s.FocusDistance);
                        long now = Environment.TickCount64;
                        // Tighten immediately, ease out over time to avoid breathing on small movements.
                        crop = Math.Min(safe, crop + Math.Max(0,now-lastCrop) * 0.00022f);
                        lastCrop = now;
                        tanH *= crop;
                    }
                    else crop = 1;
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
                    FillMask(ref cb, mask);
                    _ctx.UpdateSubresource(ref cb, _cb);
                    _ctx.PixelShader.SetConstantBuffer(0, _cb);
                    _ctx.PixelShader.SetSampler(0, _samp);

                    PrepareMask(mask);
                    _ctx.PixelShader.SetShaderResource(0, srvL ?? srvR);
                    _ctx.PixelShader.SetShaderResource(1, srvR ?? srvL);
                    Fullscreen(_psFinal, _rtv, _w, _h);
                    _ctx.PixelShader.SetShaderResource(0, null);
                    _ctx.PixelShader.SetShaderResource(1, null);                }

                if (canDraw && !string.IsNullOrEmpty(OverlayText))
                {
                    _ctx.OutputMerger.SetRenderTargets((RenderTargetView)null);
                    using var target = _swap.GetBackBuffer<Texture2D>(0);
                    overlay.Draw(_ctx,target,OverlayText,_w,_h);
                }
                timer.End(_ctx);
                if(SampleFrame!=null) {
                    var action=SampleFrame; SampleFrame=null;
                    using var output=_swap.GetBackBuffer<Texture2D>(0);
                    action(output);
                }
                if (ShotPath != null)
                {
                    stage = "screenshot";
                    try { SaveBackBuffer(ShotPath); ShotResult = "ok"; } catch (Exception ex) { ShotResult = ex.Message; }
                    ShotPath = null;
                }
                stage = "present";
                long beforePresent=System.Diagnostics.Stopwatch.GetTimestamp();
                var r = _swap.Present(d != null && d.S.VSync ? 1 : 0, PresentFlags.None);
                PresentMs=System.Diagnostics.Stopwatch.GetElapsedTime(beforePresent).TotalMilliseconds;
                return !r.Failure;
            }
            catch (SharpDXException ex)
            {
                LastErrorStage = stage;
                var code = ex.ResultCode;
                if (code == SharpDX.DXGI.ResultCode.DeviceRemoved || code == SharpDX.DXGI.ResultCode.DeviceReset ||
                    code == SharpDX.DXGI.ResultCode.DeviceHung)
                    return false;
                throw;
            }
            finally { timer.End(_ctx); }
        }

        internal Action<Texture2D> SampleFrame;
        internal double? Benchmark(DrawParams dp)
        {
            // Offline only. Screenshot readback and Present are outside the timed section.
            var values=new System.Collections.Generic.List<double>();
            for(int i=0;i<5;i++) {
                timer.RequestSample();
                if(!Draw(dp,true))throw new InvalidOperationException("Lab draw failed");
                double ms=timer.Collect(_ctx);
                if(ms<=0)return null;
                values.Add(ms);
            }
            values.Sort();
            return values[2];
        }
        public string ShotPath;            // set by caller; Draw() saves the frame to this path just before Present
        public string ShotResult;          // "ok" or error text after a shot was attempted
        public string LastErrorStage { get; private set; } = "";

        // Diagnostic only: copy the source resource into a staging texture. No
        // shader, color conversion, or write to the producer's texture.
        public string SaveRawSource(ShaderResourceView srv, string path)
        {
            using var resource = srv.Resource;
            using var source = resource.QueryInterface<Texture2D>();
            var d = source.Description;
            if (d.ArraySize != 1 || d.SampleDescription.Count != 1)
                throw new InvalidOperationException($"Unsupported diagnostic texture layout: array={d.ArraySize}, samples={d.SampleDescription.Count}");
            bool rgba = d.Format == Format.R8G8B8A8_UNorm || d.Format == Format.R8G8B8A8_UNorm_SRgb || d.Format == Format.R8G8B8A8_Typeless;
            bool bgra = d.Format == Format.B8G8R8A8_UNorm || d.Format == Format.B8G8R8A8_UNorm_SRgb || d.Format == Format.B8G8R8A8_Typeless;
            if (!rgba && !bgra)
                throw new InvalidOperationException("Unsupported diagnostic texture format: " + d.Format);
            var sd = d;
            sd.MipLevels = 1;
            sd.Usage = ResourceUsage.Staging;
            sd.BindFlags = BindFlags.None;
            sd.CpuAccessFlags = CpuAccessFlags.Read;
            sd.OptionFlags = ResourceOptionFlags.None;
            using var staging = new Texture2D(_dev, sd);
            _ctx.CopySubresourceRegion(source, 0, null, staging, 0);
            var box = _ctx.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                using var bmp = new System.Drawing.Bitmap(d.Width, d.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var bits = bmp.LockBits(new System.Drawing.Rectangle(0, 0, d.Width, d.Height),
                    System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    var row = new byte[d.Width * 4];
                    for (int y = 0; y < d.Height; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(box.DataPointer + y * box.RowPitch, row, 0, row.Length);
                        for (int x = 0; x < row.Length; x += 4)
                        {
                            if (rgba) (row[x], row[x + 2]) = (row[x + 2], row[x]);
                            row[x + 3] = 255;
                        }
                        System.Runtime.InteropServices.Marshal.Copy(row, 0, bits.Scan0 + y * bits.Stride, row.Length);
                    }
                }
                finally { bmp.UnlockBits(bits); }
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            finally { _ctx.UnmapSubresource(staging, 0); }
            return $"{d.Width}x{d.Height} resource={d.Format} view={srv.Description.Format}; raw bytes, no color conversion";
        }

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
        public void ReleaseSourceCopies() { DropForward();ForwardError=null; _mipL.Dispose(); _mipR.Dispose(); }

        public void Dispose()
        {
            project?.Dispose();match?.Dispose();resolve?.Dispose();
            timer.Dispose();
            try { _ctx?.ClearState(); } catch { }
            ReleaseSourceCopies();
            _samp?.Dispose(); _cb?.Dispose();
            _rasterScissor?.Dispose(); _rasterDefault?.Dispose();
            _psWindow?.Dispose();
            _psCspShot?.Dispose();
            _psWarp?.Dispose();
            _psLab?.Dispose();
            _psOpenXr?.Dispose();
            _psXrImage?.Dispose();
            _psFinal?.Dispose(); _vs?.Dispose();
            _rtv?.Dispose(); _swap?.Dispose(); _ctx?.Dispose(); _dev?.Dispose();
        }
    }
}
