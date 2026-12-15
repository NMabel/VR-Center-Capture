using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CenterCapture
{
    static class Program
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativeMessage { public IntPtr hWnd; public uint msg; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("user32.dll")] static extern bool PeekMessage(out NativeMessage m, IntPtr hWnd, uint min, uint max, uint remove);

        static Settings _s;
        static OutputForm _out;
        static ControlForm _ctl;
        static Renderer _r;
        static WindowCapture _window;
        static float? _roll;
        static int _captureGeneration;
        static bool _usingRenderTime;
        static readonly VrSource _vr = new VrSource();
        static readonly PoseSmoother _smooth = new PoseSmoother();
        static readonly Stopwatch _clock = Stopwatch.StartNew();
        static double _nextUi, _lastFrame, _fpsT; static int _fpsN; static double _fps;
        static string _lastStatus;
        static string _shotPath, _shotLast; static bool _perf; static double _perfT; static double _shotAt = -1; static bool _shotRequest;
        static string _logPath = Path.Combine(Path.GetTempPath(), "VRCenterCapture.log");

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest") return SelfTest();

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length > 1 && args[0] == "--synthetic") return SyntheticTest.Run(args[1]);
            try { File.WriteAllText(_logPath, ""); } catch { }

            timeBeginPeriod(1);              // accurate Sleep() for frame pacing
            _s = Settings.Load();
            // test hook: --shot <file.png> [--mode N]  => save a frame after a few seconds and exit
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--shot" && i + 1 < args.Length) { _shotPath = args[i + 1]; _shotAt = 5; }
                if (args[i] == "--mode" && i + 1 < args.Length) _s.EyeMixMode = int.Parse(args[i + 1]);
                if (args[i] == "--nosmooth") _s.SmoothingEnabled = false;
                if (args[i] == "--perf") { _perf = true; _s.VSync = false; }
            }
            _out = new OutputForm();
            _out.ClientSize = new System.Drawing.Size(_s.OutputWidth, _s.OutputHeight);
            if (_s.Borderless) _out.Borderless = true;
            _ctl = new ControlForm(_s, _out);
            _ctl.OnResetSmoothing = () => _smooth.Reset();
            _ctl.OnReacquireMirror = () => { _vr.ReleaseMirror(); _r.ReleaseSourceCopies(); _smooth.Reset(); };
            _ctl.OnMeasureRoll = () => _roll;
            _ctl.OnCaptureChange = ChangeCapture;

            _out.ScreenshotRequested += () => _shotRequest = true;
            _out.Show();
            _ctl.Show(_out);
            _out.ClientSizeChanged += (a, b) =>
            {
                if (_out.WindowState == FormWindowState.Minimized) return;
                var cs = _out.ClientSize;
                _s.OutputWidth = cs.Width; _s.OutputHeight = cs.Height;
                try { _r?.Resize(cs.Width, cs.Height); }
                catch (Exception ex)
                {
                    if (_s.WindowMode && _window != null) WindowFailed(ex);
                    else { Log("Resize failed: " + ex.Message); StopCapture(); }
                }
                _ctl.SyncOutputSizeBoxes(cs.Width, cs.Height);
            };

            try { CreateRenderer(-1); }
            catch (Exception ex)
            {
                MessageBox.Show("Could not start Direct3D 11:\r\n" + ex, "VR Center Capture", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            Application.Idle += OnIdle;
            bool closing = false;
            _ctl.FormClosed += (a, b) => { if (!closing) { closing = true; _out.Close(); } };
            _out.FormClosed += (a, b) => { if (!closing) { closing = true; _ctl.Close(); Application.Exit(); } };
            Application.Run(_ctl);

            Application.Idle -= OnIdle;
            if (_shotPath == null) _s.Save();
            _window?.Dispose();
            _vr.Shutdown();
            _r?.Dispose();
            return 0;
        }

        static void Log(string msg)
        {
            try { File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff ") + msg + Environment.NewLine); } catch { }
        }

        static void CreateRenderer(int adapter)
        {
            _vr.ReleaseMirror();
            _r?.Dispose();
            _r = null;
            var cs = _out.ClientSize;
            _r = new Renderer(_out.Handle, cs.Width, cs.Height, adapter);
            Log("Renderer on adapter " + _r.AdapterIndex + ": " + _r.AdapterName);
        }

        static void PresentBlack()
        {
            try
            {
                if (_r != null && _r.Draw(new DrawParams { S = _s }, false)) return;
            }
            catch (Exception ex) { Log("Clear failed: " + ex.Message); }
            // Never leave the previous swap chain visible during device recovery.
            try
            {
                CreateRenderer(-1);
                if (!_r.Draw(new DrawParams { S = _s }, false)) _out.Close();
            }
            catch (Exception ex) { Log("Recovery failed: " + ex.Message); _out.Close(); }
        }

        static void StopCapture()
        {
            ++_captureGeneration;
            _roll = null;
            _nextUi = 0;
            _smooth.Reset();
            var previous = _window;
            _window = null;
            PresentBlack();
            previous?.Dispose();
            _r?.ReleaseSourceCopies();
            _vr.Shutdown();
        }

        static void ChangeCapture(WindowTarget target)
        {
            StopCapture();
            if (_out.IsDisposed) return;
            // Save the source immediately so an interrupted window session reopens black.
            if (!_s.Save())
            {
                MessageBox.Show(_ctl, "Could not save the source. Check the selected source before streaming next time.",
                    "VR Center Capture", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (!_s.WindowMode || target == null) return;
            try
            {
                _window = new WindowCapture(_r.Device, target, _s.LegacyCapture ? WindowMethod.Legacy : WindowMethod.Wgc);
            }
            catch (Exception ex) { WindowFailed(ex); }
        }

        static void WindowFailed(Exception ex)
        {
            Log("Window capture stopped: " + ex.Message);
            StopCapture();
            if (_ctl.IsDisposed) return;
            _ctl.ClearSelection();
            int generation = _captureGeneration;
            _ctl.BeginInvoke(new Action(() =>
            {
                if (!_ctl.IsDisposed && _s.WindowMode && generation == _captureGeneration)
                    _ctl.ShowCaptureError(ex.Message);
            }));
        }

        static bool ReadMirror(double now, DrawParams dp, out Pose smoothHead)
        {
            smoothHead = default;
            _roll = null;
            _vr.Update(now);
            if (_vr.Connected && _vr.PreferredAdapter >= 0 && _vr.PreferredAdapter != _r.AdapterIndex)
                CreateRenderer(_vr.PreferredAdapter);

            if (_vr.Connected) _vr.TryAcquireMirror(now, _r.Device);
            if (!_vr.HasMirror)
            {
                _r.ReleaseSourceCopies();
                _smooth.Reset();
                return false;
            }
            if (!_vr.TryGetFrame(out var frame)) return false;
            if (_usingRenderTime != (frame.RenderTime > 0)) _smooth.Reset();
            _usingRenderTime = frame.RenderTime > 0;
            smoothHead = _smooth.Process(frame.Head, _usingRenderTime ? frame.RenderTime : now, _s);
            if (MathF.Abs(Vector3.Transform(-Vector3.UnitZ, frame.Head.Q).Y) < 0.99f)
                _roll = PoseSmoother.MeasureRollDeg(frame.Head.Q);
            dp.Frame = frame;
            dp.OutputCamera = CameraMath.OutputCamera(frame, smoothHead, _s);
            // Pure eye views never borrow pixels from the opposite eye.
            bool single = _s.EyeMixMode == EyeMixMode.CenterCamera && _s.CenterOffset == 0;
            dp.SrvL = single && _s.SourceEye == 1 ? null : _vr.MirrorL;
            dp.SrvR = single && _s.SourceEye == 0 ? null : _vr.MirrorR;
            dp.HaveL = dp.SrvL != null;
            dp.HaveR = dp.SrvR != null;
            dp.SrcSrgb = _vr.MirrorIsSrgb;
            return dp.HaveL || dp.HaveR;
        }

        static void OnIdle(object sender, EventArgs e)
        {
            while (!_out.IsDisposed && !PeekMessage(out _, IntPtr.Zero, 0, 0, 0)) Tick();
        }

        static void Tick()
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (!_s.WindowMode && (_out.WindowState == FormWindowState.Minimized || _out.ClientSize.Width < 4))
            {
                Thread.Sleep(50);
                return;
            }

            var dp = new DrawParams { S = _s };
            Pose smoothHead = default;
            bool have;
            try
            {
                if (_s.WindowMode)
                {
                    if (_window != null) dp.Window = _window.Poll(out dp.WindowWidth, out dp.WindowHeight);
                    have = dp.Window != null;
                }
                else have = ReadMirror(now, dp, out smoothHead);
            }
            catch (Exception ex)
            {
                if (_s.WindowMode) WindowFailed(ex);
                else
                {
                    Log("Mirror failed: " + ex.Message);
                    StopCapture();
                    Thread.Sleep(500);
                }
                return;
            }

            if (_r.ShotPath == null && (_shotRequest || (_shotAt >= 0 && now > _shotAt && have)))
            {
                _shotLast = _shotPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "VRCenterCapture", "frame_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
                _shotRequest = false; _shotAt = -1;
                _r.ShotPath = _shotLast;
            }

            try
            {
                if (!_r.Draw(dp, have)) throw new InvalidOperationException("The graphics device was lost.");
            }
            catch (Exception ex)
            {
                if (_s.WindowMode && _window != null) WindowFailed(ex);
                else { Log("Draw failed: " + ex.Message); StopCapture(); Thread.Sleep(100); }
                return;
            }

            // frame pacing: never render faster than the cap (saves GPU for the VR game; also stops spinning when occluded)
            double interval = 1.0 / Math.Max(10, _s.OutputFpsCap);
            while (_clock.Elapsed.TotalSeconds - _lastFrame < interval - 0.0008) Thread.Sleep(1);
            _lastFrame = _clock.Elapsed.TotalSeconds;

            if (_r.ShotResult != null)
            {
                Log("Screenshot: " + _r.ShotResult + " -> " + _shotLast);
                _r.ShotResult = null;
                if (_shotPath != null) { Application.Exit(); return; }
            }

            _fpsN++;
            if (now - _fpsT >= 1.0) { _fps = _fpsN / (now - _fpsT); _fpsN = 0; _fpsT = now; }

            if (_perf && now - _perfT > 2) { _perfT = now; Log($"perf mode={_s.EyeMixMode} vsync={_s.VSync}: {_fps:0.0} fps ({1000.0 / Math.Max(_fps, 1):0.00} ms/frame)"); }

            if (now >= _nextUi)
            {
                _nextUi = now + 0.1;
                if (_s.WindowMode)
                {
                    string method = _s.LegacyCapture ? "Legacy" : "Modern";
                    _ctl.StatusLabel.Text = have ? $"{method}   {dp.WindowWidth} × {dp.WindowHeight}   {_fps:0} fps"
                        : _window == null ? "Output black. Select a window below." : "Waiting for frames...";
                    _ctl.ReadoutLabel.Text = "";
                    return;
                }
                string status = _vr.HasMirror && !have
                    ? "Waiting for tracking or the selected eye. Try Re-acquire mirror."
                    : _vr.Status;
                if (status != _lastStatus) { _lastStatus = status; Log(status); }
                _ctl.StatusLabel.Text = status + (_vr.HasMirror ? "\r\nMirror: " + _vr.MirrorInfo : "") +
                                        "\r\nGPU: " + _r.AdapterName;
                if (have)
                {
                    var rr = Pose.YawPitchRollDeg(dp.Frame.Head.Q);
                    var ss = Pose.YawPitchRollDeg(smoothHead.Q);
                    _ctl.ReadoutLabel.Text =
                        $"        yaw     pitch   roll\r\n" +
                        $"raw    {rr.X,7:0.0} {rr.Y,7:0.0} {rr.Z,7:0.0}  pos {dp.Frame.Head.P.X,5:0.00} {dp.Frame.Head.P.Y,5:0.00} {dp.Frame.Head.P.Z,5:0.00}\r\n" +
                        $"output {ss.X,7:0.0} {ss.Y,7:0.0} {ss.Z,7:0.0}  pos {smoothHead.P.X,5:0.00} {smoothHead.P.Y,5:0.00} {smoothHead.P.Z,5:0.00}\r\n" +
                        $"lag {_smooth.DeviationDeg:0.0}°   {_fps:0} fps   smoothing {(_s.SmoothingEnabled ? "ON" : "OFF")}";
                }
                else _ctl.ReadoutLabel.Text = "";
            }
        }

        // ------------------------------------------------------------------
        static int SelfTest()
        {
            var sb = new System.Text.StringBuilder();
            bool ok = true;
            var rnd = new Random(1);
            Vector3 RV() => new Vector3((float)rnd.NextDouble() * 4 - 2, (float)rnd.NextDouble() * 4 - 2, (float)rnd.NextDouble() * 4 - 2);
            Quaternion RQ() => Quaternion.Normalize(new Quaternion(RV().X, RV().Y, RV().Z, (float)rnd.NextDouble() + 0.1f));
            for (int i = 0; i < 1000; i++)
            {
                var a = new Pose { Q = RQ(), P = RV() };
                var b = new Pose { Q = RQ(), P = RV() };
                var v = RV();
                if (Vector3.Distance(Pose.Mul(a, b).Apply(v), a.Apply(b.Apply(v))) > 1e-4f) { ok = false; sb.AppendLine("Mul mismatch"); break; }
                if (Vector3.Distance(a.Inverse().Apply(a.Apply(v)), v) > 1e-4f) { ok = false; sb.AppendLine("Inverse mismatch"); break; }
            }
            // HmdMatrix round trip: 90deg yaw about +Y  => forward (-Z) maps to -X
            var m = new Valve.VR.HmdMatrix34_t { m0 = 0, m1 = 0, m2 = 1, m3 = 5, m4 = 0, m5 = 1, m6 = 0, m7 = 6, m8 = -1, m9 = 0, m10 = 0, m11 = 7 };
            var p = Pose.FromHmd(m);
            var fwd = p.Apply(new Vector3(0, 0, -1));       // R*(0,0,-1)+t = (-1,0,0)+(5,6,7)
            if (Vector3.Distance(fwd, new Vector3(4, 6, 7)) > 1e-4f) { ok = false; sb.AppendLine("FromHmd mismatch: " + fwd); }
            // smoother: constant pose passes through, jitter is reduced
            var sm = new PoseSmoother(); var st = new Settings { SmoothingEnabled = true, RotationSmoothing = 70, Responsiveness = 0 };
            Pose last = default; double sdRaw = 0, sdOut = 0; int n = 0;
            for (int i = 0; i < 600; i++)
            {
                float j = (float)(rnd.NextDouble() - 0.5) * 0.02f;
                var raw = new Pose { Q = Quaternion.CreateFromYawPitchRoll(j, j, 0), P = Vector3.Zero };
                last = sm.Process(raw, i / 90.0, st);
                if (i > 100) { sdRaw += j * j; sdOut += MathF.Pow(Pose.AngleBetween(last.Q, Quaternion.Identity), 2); n++; }
            }
            sb.AppendLine($"jitter rms raw={Math.Sqrt(sdRaw / n):0.00000} smoothed={Math.Sqrt(sdOut / n):0.00000}");
            if (Math.Sqrt(sdOut / n) > 0.5 * Math.Sqrt(sdRaw / n)) { ok = false; sb.AppendLine("smoother not reducing jitter"); }
            ok &= CameraTests.Run(sb);
            ok &= PoseTests.Run(sb);
            sb.AppendLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
            Console.Write(sb.ToString());
            return ok ? 0 : 1;
        }
    }
}
