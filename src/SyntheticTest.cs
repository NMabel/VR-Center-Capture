using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Vector3 = System.Numerics.Vector3;
using Device = SharpDX.Direct3D11.Device;
using Rectangle = System.Drawing.Rectangle;
using Quaternion = System.Numerics.Quaternion;

namespace CenterCapture
{
    /// <summary>
    /// Offline geometry test: ray-traces a known 3D scene as seen from the two eyes (with eye separation, cant and
    /// asymmetric FOV like a real HMD), runs the real renderer on those images, and compares against a ground-truth
    /// render from the true centre camera. Run: dotnet VRCenterCapture.dll --synthetic <outdir>
    /// </summary>
    static class SyntheticTest
    {
        // ---------------- scene ----------------
        static float Hash(int x, int y, int s)
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + s * 2147483647);
            h = (h ^ (h >> 13)) * 1274126177u; h ^= h >> 16;
            return (h & 0xFFFFFF) / (float)0x1000000;
        }
        static float VNoise(float x, float y, int s)
        {
            int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
            float fx = x - xi, fy = y - yi;
            fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
            float a = Hash(xi, yi, s), b = Hash(xi + 1, yi, s), c = Hash(xi, yi + 1, s), d = Hash(xi + 1, yi + 1, s);
            return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
        }
        static Vector3 Tex(float u, float v, int seed, Vector3 tint)
        {
            float n = 0.55f * VNoise(u / 0.15f, v / 0.15f, seed) + 0.45f * VNoise(u / 0.05f, v / 0.05f, seed + 7);
            float m = VNoise(u / 0.4f, v / 0.4f, seed + 3);
            return Vector3.Clamp(tint * (0.25f + 0.9f * n) + new Vector3(0.1f * m), Vector3.Zero, Vector3.One);
        }

        static readonly (float depth, int kind)[] Planes = { (-6f, 0), (-1.2f, 2), (-0.7f, 3) };

        // objects: kind 0 = wall z=-6, 1 = floor y=-1.5, 2 = slab z=-1.2 (|x|<0.45, |y|<0.5), 3 = slab z=-0.7 (x in .55...85, y in -.3..+.3), 4 = ceiling y=3
        static Vector3 Trace(Vector3 o, Vector3 d)
        {
            float best = float.MaxValue; Vector3 col = new Vector3(0, 0, 0.1f);
            void Try(float t, Vector3 p, int kind)
            {
                if (t <= 0.01f || t >= best) return;
                Vector3 c;
                switch (kind)
                {
                    case 0: if (MathF.Abs(p.X) > 40 || p.Y > 6 || p.Y < -1.5f) return; c = Tex(p.X, p.Y, 1, new Vector3(0.9f, 0.55f, 0.3f)); break;
                    case 1: c = Tex(p.X, p.Z, 2, new Vector3(0.35f, 0.7f, 0.5f)); break;
                    case 2: if (MathF.Abs(p.X) > 0.45f || MathF.Abs(p.Y) > 0.5f) return; c = Tex(p.X, p.Y, 3, new Vector3(0.4f, 0.55f, 1.0f)); break;
                    case 3: if (p.X < 0.55f || p.X > 0.85f || MathF.Abs(p.Y) > 0.3f) return; c = Tex(p.X, p.Y, 4, new Vector3(1.0f, 0.9f, 0.3f)); break;
                    default: c = Tex(p.X, p.Z, 5, new Vector3(0.7f, 0.4f, 0.8f)); break;
                }
                best = t; col = c;
            }
            if (d.Z < -1e-6f) { foreach (var (z, k) in Planes) { float t = (z - o.Z) / d.Z; Try(t, o + d * t, k); } }
            if (d.Y < -1e-6f) { float t = (-1.5f - o.Y) / d.Y; Try(t, o + d * t, 1); }
            if (d.Y > 1e-6f) { float t = (3f - o.Y) / d.Y; Try(t, o + d * t, 4); }
            return col;
        }

        // ---------------- render helpers ----------------
        static byte[] RenderEye(int w, int h, EyeIntrinsics K, Pose eyeToHead, int ss)
        {
            var px = new byte[w * h * 4];
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    Vector3 acc = Vector3.Zero;
                    for (int sy = 0; sy < ss; sy++) for (int sx = 0; sx < ss; sx++)
                    {
                        float u = (x + (sx + 0.5f) / ss) / w, v = (y + (sy + 0.5f) / ss) / h;
                        float tx = K.Left + u * (K.Right - K.Left), ty = K.Up - v * (K.Up + K.Down);
                        var dir = Vector3.Normalize(Vector3.Transform(new Vector3(tx, ty, -1), eyeToHead.Q));
                        acc += Trace(eyeToHead.P, dir);
                    }
                    acc /= ss * ss;
                    int i = (y * w + x) * 4;
                    px[i] = (byte)(acc.X * 255 + .5f); px[i + 1] = (byte)(acc.Y * 255 + .5f); px[i + 2] = (byte)(acc.Z * 255 + .5f); px[i + 3] = 255;
                }
            });
            return px;
        }

        static byte[] RenderCentre(int w, int h, float fovDeg, int ss)
        {
            float tanH = MathF.Tan(fovDeg * 0.5f * MathF.PI / 180f), tanV = tanH * h / w;
            var px = new byte[w * h * 4];
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    Vector3 acc = Vector3.Zero;
                    for (int sy = 0; sy < ss; sy++) for (int sx = 0; sx < ss; sx++)
                    {
                        float nx = ((x + (sx + 0.5f) / ss) / w) * 2 - 1, ny = 1 - ((y + (sy + 0.5f) / ss) / h) * 2;
                        acc += Trace(Vector3.Zero, Vector3.Normalize(new Vector3(nx * tanH, ny * tanV, -1)));
                    }
                    acc /= ss * ss;
                    int i = (y * w + x) * 4;
                    px[i] = (byte)(acc.X * 255 + .5f); px[i + 1] = (byte)(acc.Y * 255 + .5f); px[i + 2] = (byte)(acc.Z * 255 + .5f); px[i + 3] = 255;
                }
            });
            return px;
        }

        static ShaderResourceView Upload(Device dev, byte[] rgba, int w, int h, Format format = Format.R8G8B8A8_UNorm_SRgb)
        {
            using (var ds = DataStream.Create(rgba, true, false))
            using (var tex = new Texture2D(dev, new Texture2DDescription
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = format,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource
            }, new DataRectangle(ds.DataPointer, w * 4)))
                return new ShaderResourceView(dev, tex);
        }

        static byte[] LoadBgra(string path, int w, int h)
        {
            // returns RGBA
            using (var bmp = new Bitmap(path))
            {
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var raw = new byte[w * h * 4];
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, raw, 0, raw.Length);
                bmp.UnlockBits(bd);
                for (int i = 0; i < raw.Length; i += 4) { byte b = raw[i]; raw[i] = raw[i + 2]; raw[i + 2] = b; }
                return raw;
            }
        }

        static void SavePng(string path, byte[] rgba, int w, int h)
        {
            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                var raw = (byte[])rgba.Clone();
                for (int i = 0; i < raw.Length; i += 4) { byte r = raw[i]; raw[i] = raw[i + 2]; raw[i + 2] = r; }
                System.Runtime.InteropServices.Marshal.Copy(raw, 0, bd.Scan0, raw.Length);
                bmp.UnlockBits(bd);
                bmp.Save(path, ImageFormat.Png);
            }
        }

        static double Mae(byte[] a, byte[] b, int w, int h, Func<int, int, bool> region, out int count)
        {
            double sum = 0; count = 0;
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                if (!region(x, y)) continue;
                int i = (y * w + x) * 4;
                sum += (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2])) / 3.0;
                count++;
            }
            return count > 0 ? sum / count : 0;
        }

        public static int Run(string outDir)
        {
            Directory.CreateDirectory(outDir);
            const int OW = 1280, OH = 720, EW = 1512, EH = 1680;
            var rep = new StringBuilder();

            bool ok = true;
            // Canted eyes with different upper and lower projection angles.
            const float ipd = 0.063f;
            var cant = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 5f * MathF.PI / 180f);
            var eyeL = new Pose { Q = cant, P = new Vector3(-ipd / 2, 0, 0) };
            var eyeR = new Pose { Q = Quaternion.Conjugate(cant), P = new Vector3(ipd / 2, 0, 0) };
            var kL = new EyeIntrinsics { Left = -1.40f, Right = 1.20f, Up = 1.55f, Down = 1.35f };
            var kR = new EyeIntrinsics { Left = -1.20f, Right = 1.40f, Up = 1.30f, Down = 1.60f };

            var gt = RenderCentre(OW, OH, 95f, 3);
            SavePng(Path.Combine(outDir, "gt.png"), gt, OW, OH);

            using (var form = new Form { ClientSize = new Size(OW, OH) })
            {
                var hwnd = form.Handle;
                using var r = new Renderer(hwnd, OW, OH, -1);
                using var srvL = Upload(r.Device, RenderEye(EW, EH, kL, eyeL, 2), EW, EH);
                using var srvR = Upload(r.Device, RenderEye(EW, EH, kR, eyeR, 2), EW, EH);
                SavePng(Path.Combine(outDir, "eyeL_preview.png"), RenderEye(EW / 3, EH / 3, kL, eyeL, 1), EW / 3, EH / 3);

                var frame = new HmdFrame
                {
                    Head = Pose.Identity, EyeToHeadL = eyeL, EyeToHeadR = eyeR,
                    IntrL = CameraMath.FromRaw(-1.40f, 1.20f, -1.35f, 1.55f),
                    IntrR = CameraMath.FromRaw(-1.20f, 1.40f, -1.60f, 1.30f)
                };
                var dp = new DrawParams { Frame = frame, HaveL = true, HaveR = true, SrcSrgb = true, SrvL = srvL, SrvR = srvR };
                byte[] DrawFrame(string name, bool haveSource)
                {
                    string path = Path.Combine(outDir, name + ".png");
                    r.ShotPath = path;
                    r.ShotResult = null;
                    if (r.Draw(dp, haveSource) && r.ShotResult == "ok")
                        return LoadBgra(path, OW, OH);
                    rep.AppendLine(name + ": screenshot failed: " + r.ShotResult);
                    ok = false;
                    return null;
                }

                // regions (in output pixels) of interest
                Func<int, int, bool> all = (x, y) => true;
                // slab A (z=-1.2) edges: output x for X=+-0.45 at z=1.2: x_ndc = 0.45/1.2/tanH
                float tanH = MathF.Tan(95f * 0.5f * MathF.PI / 180f), tanV = tanH * OH / OW;
                int Px(float X, float Z) => (int)((X / Z / tanH * 0.5f + 0.5f) * OW);
                int Py(float Y, float Z) => (int)((0.5f - Y / Z / tanV * 0.5f) * OH);
                int aL = Px(-0.45f, 1.2f), aR = Px(0.45f, 1.2f), aT = Py(0.5f, 1.2f), aB = Py(-0.5f, 1.2f);
                Func<int, int, bool> edges = (x, y) => y > aT - 20 && y < aB + 20 && (Math.Abs(x - aL) < 20 || Math.Abs(x - aR) < 20);
                Func<int, int, bool> interior = (x, y) => x > aL + 30 && x < aR - 30 && y > aT + 30 && y < aB - 30;
                Func<int, int, bool> wall = (x, y) => y < Py(0.0f, 6f) - 100 && (x < aL - 60 || x > aR + 60);

                // Test actual pixel positions in the saved output. The slab is blue
                // and covers the centre pixel in each single-eye test.
                bool SlabAligned(byte[] img, float shiftX, float shiftY)
                {
                    bool Blue(int x, int y)
                    {
                        int p = (y * OW + x) * 4;
                        return img[p + 2] > 35 && img[p + 2] > img[p] && img[p + 2] > img[p + 1];
                    }
                    int l = OW / 2, r = OW / 2, t = OH / 2, b = OH / 2;
                    while (l > 0 && Blue(l - 1, OH / 2)) l--;
                    while (r < OW && Blue(r, OH / 2)) r++;
                    while (t > 0 && Blue(OW / 2, t - 1)) t--;
                    while (b < OH && Blue(OW / 2, b)) b++;
                    bool Near(float value, float target) => MathF.Abs(value - target) <= 2;
                    if (Near(l, aL + shiftX) && Near(r, aR + shiftX) &&
                        Near(t, aT + shiftY) && Near(b, aB + shiftY)) return true;
                    rep.AppendLine($"  Slab edges {l}, {r}, {t}, {b} expected {aL + shiftX:F1}, {aR + shiftX:F1}, {aT + shiftY:F1}, {aB + shiftY:F1}");
                    return false;
                }

                var configs = new (string name, int mode, float focus, int offset, int eye, float xMm, float yMm, float lagMm)[]
                {
                    ("stitch_focus2.5", EyeMixMode.Stitch, 2.5f, 0, 0, 0, 0, 0),
                    ("blend_focus2.5", EyeMixMode.Blend, 2.5f, 0, 0, 0, 0, 0),
                    ("center_L_offset0", EyeMixMode.CenterCamera, 2.5f, 0, 0, 0, 0, 0),
                    ("center_L_offset50", EyeMixMode.CenterCamera, 2.5f, 50, 0, 0, 0, 0),
                    ("center_L_offset100", EyeMixMode.CenterCamera, 2.5f, 100, 0, 0, 0, 0),
                    ("center_L_off100_f1.2", EyeMixMode.CenterCamera, 1.2f, 100, 0, 0, 0, 0),
                    ("center_R_offset100", EyeMixMode.CenterCamera, 2.5f, 100, 1, 0, 0, 0),
                    ("center_R_off100_f1.2", EyeMixMode.CenterCamera, 1.2f, 100, 1, 0, 0, 0),
                    ("center_R_motion", EyeMixMode.CenterCamera, 1.2f, 0, 1, 0, 0, 40),
                    ("center_R_nudge", EyeMixMode.CenterCamera, 1.2f, 100, 1, 250, -125, 0),
                    ("center_L_nudge", EyeMixMode.CenterCamera, 1.2f, 50, 0, -250, 125, 0),
                };
                rep.AppendLine("config                  | all     | slab edges | slab interior | far wall   (mean abs error, 0-255 sRGB; lower is better)");
                foreach (var c in configs)
                {
                    var s = new Settings
                    {
                        SmoothingEnabled = false, EyeMixMode = c.mode, FocusDistance = c.focus, OutputFovDeg = 95f, VSync = false,
                        OutputWidth = OW, OutputHeight = OH, SeamFeather = 15, CenterOffset = c.offset, SourceEye = c.eye,
                        CenterNudgeXmm = c.xMm, CenterNudgeYmm = c.yMm
                    };
                    dp.S = s;
                    var view = Pose.Identity;
                    view.P.X = c.lagMm / 1000f;
                    dp.OutputCamera = CameraMath.OutputCamera(frame, view, s);
                    var img = DrawFrame(c.name, true);
                    if (img == null) continue;
                    int n;
                    rep.AppendLine($"{c.name,-23} | {Mae(img, gt, OW, OH, all, out n),7:0.00} | {Mae(img, gt, OW, OH, edges, out n),10:0.00} | {Mae(img, gt, OW, OH, interior, out n),13:0.00} | {Mae(img, gt, OW, OH, wall, out n),8:0.00}");
                    if (c.mode == EyeMixMode.CenterCamera)
                    {
                        // Real eye parallax at 1.2 m, then the one-plane correction at focus.
                        float eyeX = (c.eye == 0 ? -ipd : ipd) * 0.5f;
                        float focalPx = OW / (2 * tanH);
                        float dx = -eyeX / 1.2f + (eyeX * c.offset / 100f - (c.xMm + c.lagMm) / 1000f) / c.focus;
                        float dy = c.yMm / (1000f * c.focus);
                        ok &= SlabAligned(img, focalPx * dx, focalPx * dy);
                    }
                }

                // Leave both valid eye textures attached throughout the window tests.
                // Any accidental mirror fallback or stale display must fail the pixel check.
                void CheckWindow(string name, bool haveSource, Rectangle white)
                {
                    var img = DrawFrame(name, haveSource);
                    if (img == null) return;
                    for (int y = 0; y < OH; y++) for (int x = 0; x < OW; x++)
                    {
                        int expected = white.Contains(x, y) ? 255 : 0;
                        int p = (y * OW + x) * 4;
                        if (img[p] == expected && img[p + 1] == expected && img[p + 2] == expected) continue;
                        rep.AppendLine($"{name} failed at {x}, {y}");
                        ok = false;
                        return;
                    }
                    rep.AppendLine(name + " PASS");
                }
                dp.S = new Settings { WindowMode = true, OutputWidth = OW, OutputHeight = OH, VSync = false };
                CheckWindow("window_unselected", true, Rectangle.Empty);
                var square = new byte[64 * 64 * 4];
                Array.Fill(square, (byte)255);
                using var window = Upload(r.Device, square, 64, 64, Format.B8G8R8A8_UNorm);
                dp.Window = window;
                dp.WindowWidth = dp.WindowHeight = 64;
                CheckWindow("window_fit", true, new Rectangle(280, 0, 720, 720));
                dp.S.WindowZoom = 150;
                dp.S.WindowX = 50;
                dp.S.WindowY = 240;
                CheckWindow("window_zoom_nudge", true, new Rectangle(50, 60, 1080, 1080));
                CheckWindow("window_lost", false, Rectangle.Empty);
                dp.WindowWidth = 0;
                CheckWindow("window_empty", true, Rectangle.Empty);
                dp.WindowWidth = 64;
                dp.Window = null;
                CheckWindow("window_no_frame", true, Rectangle.Empty);
            }
            rep.AppendLine(ok ? "SYNTHETIC PASS" : "SYNTHETIC FAIL");
            File.WriteAllText(Path.Combine(outDir, "report.txt"), rep.ToString());
            return ok ? 0 : 1;
        }
    }
}
