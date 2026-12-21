using System;
using System.Numerics;
using System.Threading.Tasks;

namespace VRMirrorTools
{
    /// <summary>
    /// Depth-aware reprojection (DIBR) CPU reference: warps real eye colour + depth into any
    /// virtual camera using per-pixel depth instead of a single focus plane. The primary
    /// (right) eye supplies each pixel so overlapping geometry and head-locked UI stay one
    /// consistent image; the other eye fills pixels the primary cannot see; anything still
    /// missing is filled horizontally from valid neighbours. This is the offline proof for the
    /// Tier 2 synthetic test; the live path ports the same math to a GPU shader once validated.
    /// </summary>
    internal static class DepthWarp
    {
        internal sealed class EyeSource
        {
            public byte[] Color;       // RGBA8, W*H*4
            public float[] DepthNdc;   // W*H D3D NDC depth (see EncodeDepth)
            public int W, H;
            public EyeIntrinsics Intr; // raw OpenVR tangents
            public Pose ToTracking;    // eye-local -> tracking (head * eyeToHead)
            public bool Enabled = true;
        }

        internal sealed class WarpOutput
        {
            public byte[] Rgba;        // outW*outH*4
            public int Width, Height;
            public int Holes;          // pixels with no valid source sample before the fill
            public double HoleRate => Width * Height == 0 ? 0 : (double)Holes / (Width * Height);
        }

        /// <summary>Linear view depth (metres) -> D3D NDC depth in [0,1].</summary>
        internal static float EncodeDepth(float linearDepth, float near, float far, bool reversedZ)
        {
            linearDepth = Math.Clamp(linearDepth, near, far);
            if (reversedZ) return near / (far - near) * (far / linearDepth - 1f);
            return far / (far - near) * (1f - near / linearDepth);
        }

        /// <summary>D3D NDC depth [0,1] -> linear view depth (metres).</summary>
        internal static float LinearizeDepth(float ndc, float near, float far, bool reversedZ)
        {
            ndc = Math.Clamp(ndc, 0f, 1f);
            if (reversedZ) return far / (1f + ndc * (far - near) / near);
            return near / MathF.Max(1f - ndc * (far - near) / far, 1e-6f);
        }

        internal static WarpOutput Warp(EyeSource left, EyeSource right, Pose outputCamera, float fovDeg,
            int outW, int outH, float near, float far, bool reversedZ)
        {
            var rgba = new byte[outW * outH * 4];
            var valid = new bool[outW * outH];
            float tanH = MathF.Tan(fovDeg * MathF.PI / 360f);
            float tanV = tanH * outH / outW;
            var outInv = outputCamera.Inverse();
            var eyes = new EyeSource[2];
            int n = 0;
            // Primary right eye first; the left eye is only a fallback for pixels
            // the primary eye cannot reach (same order as the GPU PSWarp shader).
            if (right != null && right.Enabled) eyes[n++] = right;
            if (left != null && left.Enabled) eyes[n++] = left;

            Parallel.For(0, outH, y =>
            {
                for (int x = 0; x < outW; x++)
                {
                    float targetFx = x + 0.5f, targetFy = y + 0.5f;
                    float ndcX = (targetFx / outW) * 2f - 1f;
                    float ndcY = 1f - (targetFy / outH) * 2f;
                    var ray = Vector3.Transform(new Vector3(ndcX * tanH, ndcY * tanV, -1f), outputCamera.Q);

                    bool have = false;
                    float br = 0f, bg = 0f, bb = 0f;
                    for (int k = 0; k < n; k++)
                    {
                        if (!Candidate(eyes[k], ray, outputCamera, outInv, tanH, tanV, outW, outH,
                                targetFx, targetFy, near, far, reversedZ,
                                out float d, out float r, out float g, out float b))
                            continue;
                        // Use the primary eye; fall back to the other eye only when
                        // the primary cannot resolve this output pixel.
                        have = true; br = r; bg = g; bb = b;
                        break;
                    }
                    if (!have) continue;
                    int idx = y * outW + x;
                    valid[idx] = true;
                    rgba[idx * 4] = (byte)Math.Clamp((int)(br + 0.5f), 0, 255);
                    rgba[idx * 4 + 1] = (byte)Math.Clamp((int)(bg + 0.5f), 0, 255);
                    rgba[idx * 4 + 2] = (byte)Math.Clamp((int)(bb + 0.5f), 0, 255);
                    rgba[idx * 4 + 3] = 255;
                }
            });

            // Disocclusions (seen by neither eye) are thin horizontal bands for a centre/eye camera:
            // fill each run along the scanline from its valid neighbours.
            int holes = 0;
            for (int y = 0; y < outH; y++)
            {
                int x = 0;
                while (x < outW)
                {
                    if (valid[y * outW + x]) { x++; continue; }
                    int start = x;
                    while (x < outW && !valid[y * outW + x]) x++;
                    int end = x; // exclusive
                    holes += end - start;
                    // Only inpaint narrow disocclusions. Extending a foreground
                    // edge across a wide hole creates a visible horizontal smear.
                    if (end - start > 24)
                        continue;
                    int li = start - 1, ri = end;
                    bool hl = li >= 0, hr = ri < outW;
                    if (!hl && !hr) continue;
                    int lbase = (y * outW + li) * 4, rbase = (y * outW + ri) * 4;
                    for (int hx = start; hx < end; hx++)
                    {
                        float t = hl && hr ? (float)(hx - li) / (ri - li) : (hl ? 0f : 1f);
                        int hb = (y * outW + hx) * 4;
                        for (int c = 0; c < 3; c++)
                        {
                            float a = hl ? rgba[lbase + c] : rgba[rbase + c];
                            float b = hr ? rgba[rbase + c] : rgba[lbase + c];
                            rgba[hb + c] = (byte)Math.Clamp((int)(a + (b - a) * t + 0.5f), 0, 255);
                        }
                        rgba[hb + 3] = 255;
                    }
                }
            }
            return new WarpOutput { Rgba = rgba, Width = outW, Height = outH, Holes = holes };
        }

        static bool Candidate(EyeSource e, Vector3 rayTracking, Pose outCam, Pose outInv, float tanH, float tanV,
            int outW, int outH, float targetFx, float targetFy, float near, float far, bool reversedZ,
            out float dOut, out float r, out float g, out float b)
        {
            dOut = r = g = b = 0f;
            if (!ProjectDirection(e, rayTracking, out float lx, out float ly)) return false;
            // Infinity is the worst-case parallax guess; iterate source pixel -> output pixel until
            // the surface point sampled in the eye lands on the target output pixel.
            float srcPxPerOutX = (e.W / (e.Intr.Right - e.Intr.Left)) / (outW / (2f * tanH));
            float srcPxPerOutY = (e.H / (e.Intr.Up + e.Intr.Down)) / (outH / (2f * tanV));
            for (int it = 0; it < 8; it++)
            {
                if (lx < -4f || lx > e.W + 4f || ly < -4f || ly > e.H + 4f) return false;
                if (!Evaluate(e, lx, ly, outInv, tanH, tanV, outW, outH, near, far, reversedZ,
                        out float ofx, out float ofy, out float d, out float cx, out float cy))
                    return false;
                float ex = targetFx - ofx, ey = targetFy - ofy;
                float err = MathF.Sqrt(ex * ex + ey * ey);
                if (err <= 0.75f)
                {
                    dOut = d;
                    // Colour at the sub-pixel source position that maps onto the target centre.
                    SampleBilinear(e.Color, e.W, e.H, cx + ex * srcPxPerOutX, cy + ey * srcPxPerOutY,
                        out r, out g, out b);
                    return true;
                }
                // Output-pixel error -> output tangent error -> tracking direction -> eye pixels.
                float dtx = ex * (2f * tanH / outW);
                float dty = -ey * (2f * tanV / outH);
                var dw = Vector3.Transform(new Vector3(dtx, dty, 0f), outCam.Q);
                var de = Vector3.Transform(dw, Quaternion.Conjugate(e.ToTracking.Q));
                lx += de.X / (e.Intr.Right - e.Intr.Left) * e.W;
                ly += -de.Y / (e.Intr.Up + e.Intr.Down) * e.H;
            }
            return false;
        }

        static bool ProjectDirection(EyeSource e, Vector3 dirTracking, out float fx, out float fy)
        {
            fx = fy = 0f;
            var d = Vector3.Transform(dirTracking, Quaternion.Conjugate(e.ToTracking.Q));
            if (d.Z >= -1e-5f) return false;
            float tx = d.X / -d.Z, ty = d.Y / -d.Z;
            fx = (tx - e.Intr.Left) / (e.Intr.Right - e.Intr.Left) * e.W;
            fy = (e.Intr.Up - ty) / (e.Intr.Up + e.Intr.Down) * e.H;
            return true;
        }

        static bool Evaluate(EyeSource e, float fx, float fy, Pose outInv, float tanH, float tanV,
            int outW, int outH, float near, float far, bool reversedZ,
            out float outFx, out float outFy, out float dOut, out float sampleFx, out float sampleFy)
        {
            outFx = outFy = dOut = sampleFx = sampleFy = 0f;
            if (fx < 0f || fx > e.W || fy < 0f || fy > e.H) return false;
            int px = Math.Min(e.W - 1, (int)MathF.Floor(fx));
            int py = Math.Min(e.H - 1, (int)MathF.Floor(fy));
            float ndc = e.DepthNdc[py * e.W + px];
            if (float.IsNaN(ndc)) return false;
            float d = LinearizeDepth(ndc, near, far, reversedZ);
            if (!(d > 0f) || float.IsInfinity(d)) return false;

            float u = (px + 0.5f) / e.W, v = (py + 0.5f) / e.H;
            float tx = e.Intr.Left + u * (e.Intr.Right - e.Intr.Left);
            float ty = e.Intr.Up - v * (e.Intr.Up + e.Intr.Down);
            var pWorld = e.ToTracking.Apply(new Vector3(tx * d, ty * d, -d));
            var pl = outInv.Apply(pWorld);
            if (pl.Z >= -1e-4f) return false;
            float dd = -pl.Z;
            float otx = pl.X / dd, oty = pl.Y / dd;
            outFx = (otx / tanH * 0.5f + 0.5f) * outW;
            outFy = (0.5f - oty / tanV * 0.5f) * outH;
            dOut = dd;
            sampleFx = px + 0.5f;
            sampleFy = py + 0.5f;
            return true;
        }

        // fx, fy are continuous pixel coordinates in [0,W]x[0,H] with pixel centres at p+0.5.
        static void SampleBilinear(byte[] rgba, int w, int h, float fx, float fy,
            out float r, out float g, out float b)
        {
            float x = Math.Clamp(fx - 0.5f, 0f, w - 1f);
            float y = Math.Clamp(fy - 0.5f, 0f, h - 1f);
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
            float tx = x - x0, ty = y - y0;
            int i00 = (y0 * w + x0) * 4, i10 = (y0 * w + x1) * 4;
            int i01 = (y1 * w + x0) * 4, i11 = (y1 * w + x1) * 4;
            float w00 = (1 - tx) * (1 - ty), w10 = tx * (1 - ty);
            float w01 = (1 - tx) * ty, w11 = tx * ty;
            r = rgba[i00] * w00 + rgba[i10] * w10 + rgba[i01] * w01 + rgba[i11] * w11;
            g = rgba[i00 + 1] * w00 + rgba[i10 + 1] * w10 + rgba[i01 + 1] * w01 + rgba[i11 + 1] * w11;
            b = rgba[i00 + 2] * w00 + rgba[i10 + 2] * w10 + rgba[i01 + 2] * w01 + rgba[i11 + 2] * w11;
        }
    }
}
