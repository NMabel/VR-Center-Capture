using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal static class ControlTests
    {
        // Render real controls offscreen without opening VR or modifying user settings.
        public static int Run(string folder)
        {
            Directory.CreateDirectory(folder);
            try
            {
                var s = new Settings();
                using var output = new OutputForm();
                using var form = new ControlForm(s, output) { Opacity = 0, ShowInTaskbar = false };
                form.Show();
                var tabs = (TabControl)form.Controls[0];
                void Snap(string name, int page = 0)
                {
                    tabs.SelectedIndex = page;
                    Application.DoEvents();
                    using var bmp = new Bitmap(form.Width, form.Height);
                    form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));
                    bmp.Save(Path.Combine(folder, name + ".png"));
                }
                form.StatusLabel.Text = "Simulated headset";
                form.Metrics = "Output 60 fps   ·   VMT GPU —";
                Snap("auto");
                form.SyncCamera(false, null, false, true);
                Snap("depth");
                form.SyncCamera(true, null, true);
                Snap("ac");
                form.SetSource(CaptureSource.RawEyes);
                Snap("advanced", 2);
                Snap("output", 1);
                Snap("diagnostics", 3);
                form.SetSource(CaptureSource.Window);
                Snap("window");
                form.SetSource(CaptureSource.Compositor);
                Snap("compositor");
                form.SetSource(CaptureSource.OpenXrEyes);
                Snap("openxr-eye");
                form.SetSource(CaptureSource.OpenXrCenter);
                Snap("openxr-fallback");
                form.SyncCamera(false, null, false, true);
                Snap("openxr-depth");
                form.XrInfo = "Test game · Synthetic XR\nLayer connected · D3D11 · IPD 64 mm";
                Snap("openxr-diagnostics",3);
                form.SetSource(CaptureSource.AssettoCorsa);
                form.SyncCamera(false, null, false);
                Snap("waiting");
                using var renderer = new Renderer(output.Handle, 640, 360, -1);
                renderer.OverlayText = "Output 60 fps | GPU test";
                renderer.ShotPath = Path.Combine(folder, "stats.png");
                var draw = new DrawParams { S = new Settings { VSync = false } };
                for (int i = 0; i < 10; i++) renderer.Draw(draw, true);
                using var stats = new Bitmap(Path.Combine(folder, "stats.png"));
                if (stats.GetPixel(2, 2).R != 20 || stats.GetPixel(2, 50).R != 0) throw new Exception("Overlay bounds");
                Console.WriteLine($"UI smoke PASS. Sample GPU time {renderer.GpuMs:0.000} ms");
                return 0;
            }
            catch (Exception e) { Console.WriteLine(e); return 1; }
        }
    }
}
