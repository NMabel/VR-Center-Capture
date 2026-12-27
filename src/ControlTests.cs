using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal static class ControlTests
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint="SendMessageW")]
        static extern nint SendMessage(nint window, int message, nint buttons, nint point);

        static void CheckDrag(Control page, Settings settings)
        {
            var bar = (StudioSlider)page.Controls.Find("Output FPS cap", true)[0];
            var table = (TableLayoutPanel)bar.Parent;
            var label = table.GetControlFromPosition(2, table.GetRow(bar));
            void Mouse(int msg, int x) =>
                SendMessage(bar.Handle, msg, msg == 0x202 ? 0 : 1, (bar.Height/2 << 16) | (x & 65535));
            void Verify(int expected)
            {
                if (bar.Value != expected || settings.OutputFpsCap != expected || label.Text != expected.ToString())
                    throw new Exception($"Drag expected {expected}, got {bar.Value}, {settings.OutputFpsCap}, {label.Text}");
            }
            Mouse(0x201, 0);
            Verify(bar.Minimum);
            Mouse(0x200, bar.ClientSize.Width/2);
            // 79.5 FPS falls between pixels on an odd-width rail.
            Verify(bar.ClientSize.Width % 2 == 0 ? 80 : 79);
            Mouse(0x200, bar.Width+10);
            Verify(bar.Maximum);
            Mouse(0x200, -10);
            Verify(bar.Minimum);
            Mouse(0x202, bar.Width);
            Verify(bar.Maximum);
            Mouse(0x200, 0);
            Verify(bar.Maximum);
            SendMessage(bar.Handle, 0x100, (int)Keys.Left, 0);
            SendMessage(bar.Handle, 0x101, (int)Keys.Left, 0);
            Verify(bar.Maximum - bar.SmallChange);
            SendMessage(bar.Handle, 0x20A, 120 << 16, 0);
            Verify(bar.Maximum);
            Console.WriteLine("Slider drag, live label, keyboard and wheel PASS");
        }

        // Render real controls offscreen without opening VR or modifying user settings.
        public static int Run(string folder)
        {
            Directory.CreateDirectory(folder);
            try
            {
                var profile=Path.GetFullPath(Path.Combine(folder,"UnrealCamera.ini"));
                using(var visuals=new UnrealVisualsForm(profile){Opacity=0,ShowInTaskbar=false}) {
                    visuals.Show();
                    Application.DoEvents();
                    using var bmp=new Bitmap(visuals.Width,visuals.Height);
                    visuals.DrawToBitmap(bmp,new Rectangle(Point.Empty,visuals.Size));
                    bmp.Save(Path.Combine(folder,"camera-visuals.png"));
                    ((CheckBox)visuals.Controls.Find("Bloom",true)[0]).Checked=false;
                    visuals.SaveOptions();
                }
                using(var verify=new UnrealVisualsForm(profile))
                    if(((CheckBox)verify.Controls.Find("Bloom",true)[0]).Checked)throw new Exception("Unreal camera options");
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
                form.SetState("Live");
                Snap("auto");
                form.SyncCamera(false, null, false, true);
                Snap("depth");
                form.SyncCamera(true, null, true);
                Snap("ac");
                form.SetSource(CaptureSource.RawEyes);
                Snap("advanced", 2);
                Snap("output", 1);
                CheckDrag(tabs.SelectedTab, s);
                Snap("diagnostics", 3);
                form.SetSource(CaptureSource.Window);
                void CheckPages(int count,bool scaling,string command)
                {
                    if(tabs.TabCount!=count || tabs.TabPages[count-1].Text!="Diagnostics")
                        throw new Exception("Wrong pages for "+s.Source);
                    if((tabs.TabPages[1].Controls.Find("Capture scale",true).Length>0)!=scaling)
                        throw new Exception("Wrong capture settings for "+s.Source);
                    if(form.Controls.Find("SourceAction",true)[0].Text!=command)
                        throw new Exception("Wrong source action for "+s.Source);
                }
                CheckPages(3,false,"Choose window");
                Snap("window");
                form.SetSource(CaptureSource.Compositor);
                CheckPages(4,false,"Reconnect");
                Snap("compositor");
                form.SetSource(CaptureSource.OpenXrEyes);
                CheckPages(4,true,"Reconnect");
                Snap("openxr-eye");
                form.SetSource(CaptureSource.OpenXrCenter);
                Snap("openxr-fallback");
                form.SyncCamera(false, null, false, true);
                Snap("openxr-depth");
                var preset=(ComboBox)form.Controls.Find("ReconstructionPreset",true)[0];
                preset.SelectedIndex=2;
                if(s.FastWarp || !s.XrCompareDepth) throw new Exception("Quality preset");
                preset.SelectedIndex=1;
                if(!s.FastWarp || !s.XrCompareDepth) throw new Exception("Balanced preset");
                preset.SelectedIndex=0;
                if(!s.FastWarp || s.XrCompareDepth) throw new Exception("Performance preset");
                var method=(ComboBox)form.Controls.Find("XrMethod",true)[0];
                var hud=(CheckBox)form.Controls.Find("AutoHud",true)[0];
                method.SelectedIndex=1;
                if(!s.XrForward || !hud.Visible || preset.Visible)throw new Exception("Forward controls");
                Snap("forward");
                method.SelectedIndex=0;
                if(s.XrForward || !preset.Visible || hud.Visible)throw new Exception("Inverse controls");
                form.XrInfo = "Test game · Synthetic XR\nLayer connected · D3D11 · IPD 64 mm";
                Snap("openxr-diagnostics",3);
                form.SetSource(CaptureSource.Unreal);
                CheckPages(3,true,"Connect to Unreal Game");
                Snap("unreal");
                Snap("unreal-output",1);
                var angle=(TrackBar)tabs.TabPages[1].Controls.Find("Horizontal FOV",true)[0];
                float eyes=s.OutputFovDeg;
                angle.Value=115;
                if(s.UnrealFov!=115 || s.OutputFovDeg!=eyes || form.Controls.Find("Horizontal FOV",true).Length!=1)
                    throw new Exception("Unreal FOV isolation");
                form.SetSource(CaptureSource.OpenXrEyes);
                if(((TrackBar)tabs.TabPages[1].Controls.Find("Horizontal FOV",true)[0]).Value!=(int)s.OutputFovDeg)
                    throw new Exception("Eye FOV restore");
                form.SetSource(CaptureSource.AssettoCorsa);
                form.SyncCamera(false, null, false);
                CheckPages(3,false,"Reconnect");
                Snap("waiting");
                Snap("ac-output",1);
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
