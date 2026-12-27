using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace VRMirrorTools
{
    static class Program
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativeMessage { public IntPtr hWnd; public uint msg; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("user32.dll")] static extern bool PeekMessage(out NativeMessage m, IntPtr hWnd, uint min, uint max, uint remove);
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int processId);

        static Settings _s;
        static OutputForm _out;
        static ControlForm _ctl;
        static Renderer _r;
        static readonly ReconstructionLab lab=new();
        static long sampleUntil;
        static string sampleStatus="";
        static readonly UnrealShotSource unreal=new();
        static UnrealLive live;
        static string unrealError;
        static WindowCapture _window;
        static float? _roll;
        static int _captureGeneration;
        static bool _usingRenderTime;
        static readonly VrSource _vr = new VrSource();
        static readonly GameEyeSource _game = new GameEyeSource();
        static readonly CspControl _cameraControl = new CspControl();
        static readonly LegacyDemand _demand = new();
        static int slowDraws;
        static bool wasMinimized;
        static readonly OpenXrSource _xr = new();
        static readonly CspShotSource _cspShot = new CspShotSource();
        static readonly PoseSmoother _smooth = new PoseSmoother();
        static readonly Stopwatch _clock = Stopwatch.StartNew();
        static double _nextUi, _lastFrame, _fpsT; static int _fpsN; static double _fps;
        static string _lastStatus;
        static double _nextGameHookTry;
        static string _gameHookStatus = "";
        static bool _debugRawEye, _debugWarpRightPose, _debugRawLeft, _debugDepth, _debugWarpMask, _debugCompositorOnly;
        static int _debugEyeMask = 3;
        static string _shotPath, _shotLast; static bool _perf; static double _perfT; static double _shotAt = -1; static bool _shotRequest;
        static bool _cspShotWasConnected;
        static string _compareDir;
        static bool _compareDone;
        static string _cspShotLastError = "";
        static string _logPath = Path.Combine(Path.GetTempPath(), "VRMirrorTools.log");

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest") return SelfTest();

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if(args.Length>0 && args[0]=="--unreal-visuals"){UnrealVisualsForm.Open();return 0;}
            if(args.Length>0 && args[0]=="--unreal-check") return UnrealFrameCheck.Run(args);
            if(args.Length>0 && args[0]=="--lab") {
                bool interactive=args.Length==1;
                try {
                    using var picker=new OpenFileDialog {Filter="Reconstruction sample|sample.json",InitialDirectory=LabDirectory};
                    if(interactive && picker.ShowDialog()!=DialogResult.OK)return 0;
                    string path=ReconstructionLab.Replay(interactive?picker.FileName:args[1]);
                    if(interactive)Process.Start(new ProcessStartInfo(path){UseShellExecute=true});
                    Console.WriteLine(path);
                    return 0;
                } catch(Exception ex) {
                    if(interactive)MessageBox.Show(ex.Message,"Reconstruction lab");
                    Console.Error.WriteLine(ex);
                    return 1;
                }
            }
            if (args.Length == 3 && args[0] == "--xr-test") return OpenXrTests.Run(args[1],args[2]);
            if (args.Length > 0 && args[0] is "--launch-openxr" or "--steam-openxr" or "--steam-openxr-hmd") return OpenXrLauncher.Run(args);
            Application.SetUnhandledExceptionMode(args.Length > 0 && args[0] == "--ui-test"
                ? UnhandledExceptionMode.ThrowException : UnhandledExceptionMode.CatchException);
            Application.ThreadException += (a, b) =>
            {
                Log("UI exception: " + b.Exception);
                MessageBox.Show("VR Mirror Tools hit an unexpected error:\r\n" + b.Exception.Message +
                    "\r\n\r\nDetails were written to " + _logPath, "VR Mirror Tools",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (a, b) =>
                Log("Fatal exception: " + b.ExceptionObject);
            if (args.Length > 1 && args[0] == "--ui-test") return ControlTests.Run(args[1]);
            if (args.Length > 1 && args[0] == "--synthetic") return SyntheticTest.Run(args[1]);
            if (args.Length > 1 && args[0] == "--inject-game") return InjectGameCli(args);
            try { File.WriteAllText(_logPath, ""); } catch { }
            HookInjector.Log = msg => Log(msg);

            timeBeginPeriod(1);              // accurate Sleep() for frame pacing
            _s = Settings.Load();
            if(Array.IndexOf(args,"--unreal")>=0)_s.SwitchCamera(CaptureSource.Unreal);
            // test hook: --shot <file.png> [--mode N]  => save a frame after a few seconds and exit
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--shot" && i + 1 < args.Length) { _shotPath = args[i + 1]; _shotAt = 5; }
                if (args[i] == "--mode" && i + 1 < args.Length) _s.EyeMixMode = int.Parse(args[i + 1]);
                if (args[i] == "--near" && i + 1 < args.Length) _s.GameNearZ = float.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
                if (args[i] == "--far" && i + 1 < args.Length) _s.GameFarZ = float.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
                if (args[i] == "--game" && i + 1 < args.Length) _s.GameProcessName = args[i + 1].Trim();
                if (args[i] == "--no-autogame") _s.GameAutoAttach = false;
                if (args[i] == "--compare-sources" && i + 1 < args.Length) _compareDir = args[i + 1];
                if (args[i] == "--raw-eye") _debugRawEye = true;
                if (args[i] == "--warp-right") _debugWarpRightPose = true;
                if (args[i] == "--raw-left") _debugRawLeft = true;
                if (args[i] == "--debug-depth") _debugDepth = true;
                if (args[i] == "--debug-mask") _debugWarpMask = true;
                if (args[i] == "--compositor-only") _debugCompositorOnly = true;
                if (args[i] == "--eye-mask" && i + 1 < args.Length) _debugEyeMask = int.Parse(args[i + 1]);
                if (args[i] == "--nosmooth") _s.SmoothingEnabled = false;
                if (args[i] == "--perf") { _perf = true; _s.VSync = false; }
            }
            if (_compareDir != null)
            {
                _s.GameAutoAttach = false;
                _s.RawEyeHookMode = false;
                _s.Source = CaptureSource.Auto;
            }
            _out = new OutputForm();
            _out.ClientSize = new System.Drawing.Size(_s.OutputWidth, _s.OutputHeight);
            if (_s.Borderless) _out.Borderless = true;
            _ctl = new ControlForm(_s, _out);
            _ctl.OnLab=()=>{
                if(lab.Busy || sampleUntil!=0)return;
                sampleUntil=Environment.TickCount64+3000;
                _ctl.LabStatus.Text="Waiting for fresh centered Color…";
            };
            _ctl.OnResetSmoothing = () => _smooth.Reset();
            _ctl.OnReacquireMirror = () =>
            {
                _cspShotWasConnected = false;
                try { _xr.Dispose(); _vr.ReleaseMirror(); _game.Dispose(); _cspShot.Dispose(); _r?.ReleaseSourceCopies(); _smooth.Reset(); _nextGameHookTry = 0; }
                catch (Exception ex) { Log("Mirror release failed: " + ex); }
            };
            _ctl.OnAttachGameHook = () =>
            {
                _nextGameHookTry = 0;
                try { TryAttachGameHook(_clock.Elapsed.TotalSeconds, true); }
                catch (Exception ex) { Log("Game hook attach failed: " + ex); SetGameHookStatus("attach failed: " + ex.Message); }
            };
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
                MessageBox.Show("Could not start Direct3D 11:\r\n" + ex, "VR Mirror Tools", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            Application.Idle += OnIdle;
            bool closing = false;
            _ctl.FormClosed += (a, b) => { if (!closing) { closing = true; _out.Close(); } };
            _out.FormClosed += (a, b) => { if (!closing) { closing = true; _ctl.Close(); Application.Exit(); } };
            Application.Run(_ctl);

            Application.Idle -= OnIdle;
            unreal.Dispose();
            live?.Dispose();
            _demand.Dispose();
            _cameraControl.Dispose();
            if (_shotPath == null && _compareDir == null) _s.Save();
            _window?.Dispose();
            _game.Dispose();
            _xr.Dispose();
            _vr.Shutdown();
            lab.Dispose();
            _r?.Dispose();
            lab.FinishWriting();
            return 0;
        }

        static void SetGameHookStatus(string message)
        {
            if (_gameHookStatus == message) return;
            _gameHookStatus = message;
            Log("Game hook: " + message);
        }

        static void TryAttachGameHook(double now, bool force)
        {
            if (_s.Source != CaptureSource.Auto || _debugCompositorOnly) return;
            if (!force && !_s.GameAutoAttach) return;
            if (_game.HasTextures)
            {
                if (_gameHookStatus.Length != 0) SetGameHookStatus("");
                return;
            }
            if (!force && now < _nextGameHookTry) return;
            _nextGameHookTry = now + 2.0;

            int pid = 0;
            string where = "";
            string wanted = (_s.GameProcessName ?? "").Trim();
            if (wanted.Length > 0)
            {
                if (!int.TryParse(wanted, out pid) && !HookInjector.TryGetPidByName(wanted, out pid))
                {
                    SetGameHookStatus("waiting for process '" + wanted + "'");
                    return;
                }
                if (!HookInjector.IsProcessAlive(pid))
                {
                    SetGameHookStatus("waiting for process '" + wanted + "'");
                    return;
                }
                where = wanted;
            }
            if (pid == 0 && _vr.SceneProcessId > 0 && HookInjector.IsProcessAlive(_vr.SceneProcessId))
            {
                pid = _vr.SceneProcessId;
                where = "OpenVR scene PID " + pid;
            }
            if (pid == 0 && _game.ProcessId > 0 && HookInjector.IsProcessAlive(_game.ProcessId))
            {
                pid = _game.ProcessId;
                where = "PID " + pid;
            }
            if (pid == 0)
            {
                if (!_vr.Connected)
                {
                    SetGameHookStatus("waiting for OpenVR runtime/game");
                    return;
                }
                if (_vr.SceneProcessId <= 0)
                {
                    SetGameHookStatus("waiting for OpenVR scene application");
                    return;
                }
            }
            if (pid == 0 && HookInjector.TryFindGameProcess(0, out int found, out string foundDesc))
            {
                pid = found;
                where = foundDesc;
            }
            if (pid == 0)
            {
                SetGameHookStatus("waiting for a D3D11 VR game");
                return;
            }
            if (HookInjector.IsModuleLoaded(pid, HookInjector.GameHookDllName))
            {
                SetGameHookStatus("attached to " + where + "; waiting for game eye textures");
                return;
            }
            SetGameHookStatus("attaching to " + where + "...");
            if (HookInjector.EnsureGameInjected(pid, out string error))
            {
                _nextGameHookTry = now + 3.0;
                SetGameHookStatus("attached to " + where + "; waiting for game eye textures");
            }
            else SetGameHookStatus("attach failed for " + where + ": " + error);
        }

        static int InjectGameCli(string[] args)
        {
            AttachConsole(-1);
            HookInjector.Log = msg => { try { Console.WriteLine(msg); } catch { } Log(msg); };
            string target = args[1];
            if (!int.TryParse(target, out int pid) && !HookInjector.TryGetPidByName(target, out pid))
            {
                HookInjector.Log("No running process matches '" + target + "'.");
                return 1;
            }
            if (!HookInjector.EnsureGameInjected(pid, out string error))
            {
                HookInjector.Log(error);
                return 1;
            }
            return 0;
        }

        static void Log(string msg)
        {
            try { File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff ") + msg + Environment.NewLine); } catch { }
        }

        static void CreateRenderer(int adapter)
        {
            _xr.Dispose();
            _vr.ReleaseMirror();
            _game.Dispose();
            lab.Dispose();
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
            live?.Dispose();live=null;
            previous?.Dispose();
            unreal.Dispose();
            _r?.ReleaseSourceCopies();
            _xr.Dispose();
            _vr.Shutdown();
            _game.Dispose();
            _cspShot.Dispose();
            _cspShotWasConnected = false;
            _gameHookStatus = "";
        }

        static void ChangeCapture(WindowTarget target)
        {
            StopCapture();
            if (_out.IsDisposed) return;
            // Save the source immediately so an interrupted window session reopens black.
            if (!_s.Save())
            {
                MessageBox.Show(_ctl, "Could not save the source. Check the selected source before streaming next time.",
                    "VR Mirror Tools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if ((!_s.WindowMode && _s.Source!=CaptureSource.Unreal) || target == null) return;
            try
            {
                if(_s.Source!=CaptureSource.Unreal || !_ctl.UnrealDirectMode)
                    _window = new WindowCapture(_r.Device, target);
                if(_s.Source==CaptureSource.Unreal)
                {
                    unrealError=null;
                    live=new UnrealLive(_ctl.UnrealHud,_s,target,_ctl.UnrealDirectMode);
                }
            }
            catch (Exception ex) { WindowFailed(ex); }
        }

        static void WindowFailed(Exception ex)
        {
            Log("Window capture stopped: " + ex.Message);
            if (_s.Source==CaptureSource.Unreal) unrealError=ex.Message;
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

        static double _nextAcCheck;
        static string _acStatus;
        static string AcWaitingStatus(double now)
        {
            if (_acStatus == null || now >= _nextAcCheck)
            {
                _nextAcCheck = now + 1;
                _acStatus = HookInjector.TryGetPidByName("acs", out int pid)
                    ? $"Assetto Corsa detected (PID {pid}). Waiting for VRMirrorCenterShot. Check that the Lua app is active."
                    : "Looking for Assetto Corsa (acs.exe)… Start a driving session.";
            }
            return _acStatus;
        }

        static bool ReadMirror(double now, DrawParams dp, out Pose smoothHead)
        {
            smoothHead = default;
            _roll = null;
            if (_s.IsOpenXr && !_debugCompositorOnly)
            {
                bool center = _s.Source == CaptureSource.OpenXrCenter;
                if (!_xr.Read(_r.Device, dp, center, out var submitted))
                {
                    if (_xr.Adapter >= 0 && _xr.Adapter != _r.AdapterIndex) CreateRenderer(_xr.Adapter);
                    _smooth.Reset();
                    return false;
                }
                dp.Frame = submitted;
                smoothHead = _smooth.Process(submitted.Head, submitted.RenderTime, _s);
                _roll = PoseSmoother.MeasureRollDeg(submitted.Head.Q);
                dp.OutputCamera = dp.GameWarp ? CameraMath.GameOutputCamera(submitted, smoothHead, _s)
                    : CameraMath.OutputCamera(submitted, smoothHead, _s);
                if (!dp.GameWarp && dp.XrDirect==0)
                {
                    if (_s.SourceEye == 0) { dp.HaveR = false; dp.SrvR = null; }
                    else { dp.HaveL = false; dp.SrvL = null; }
                }
                return true;
            }
            _vr.Update(now);
            if (_vr.Connected && _vr.PreferredAdapter >= 0 && _vr.PreferredAdapter != _r.AdapterIndex)
                CreateRenderer(_vr.PreferredAdapter);

            bool auto = !_debugCompositorOnly && _s.Source == CaptureSource.Auto;
            bool acOnly = !_debugCompositorOnly && _s.Source == CaptureSource.AssettoCorsa;
            if (_compareDir != null && _vr.Connected) _vr.TryAcquireMirror(now, _r.Device, false);
            bool haveCsp = (auto || acOnly) && _cspShot.TryAcquire(_r.Device);
            if (_compareDir != null && !_compareDone && now > 10 && haveCsp && _vr.MirrorL != null)
            {
                _compareDone = true;
                try
                {
                    Directory.CreateDirectory(_compareDir);
                    string cspInfo = _r.SaveRawSource(_cspShot.Color, Path.Combine(_compareDir, "csp-raw.png"));
                    string eyeInfo = _r.SaveRawSource(_vr.MirrorL, Path.Combine(_compareDir, "steamvr-left-raw.png"));
                    File.WriteAllText(Path.Combine(_compareDir, "metadata.txt"),
                        $"UTC={DateTime.UtcNow:O}\nCSP frame={_cspShot.FrameIndex} {cspInfo}\nSteamVR mirror left: {eyeInfo}\n" +
                        "Copies are sequential, not synchronized. Mirror can include SteamVR overlays and is not necessarily the game's submitted eye image.\n");
                    Log("Source comparison saved to " + _compareDir);
                }
                catch (Exception ex) { Log("Source comparison failed: " + ex); }
                Application.Exit();
            }
            if (haveCsp && !_cspShotWasConnected)
            {
                if (_compareDir == null)
                {
                    _vr.ReleaseMirror();
                    _game.Dispose();
                    _r.ReleaseSourceCopies();
                    _smooth.Reset();
                }
                Log($"CSP GeometryShot connected: {_cspShot.Width}x{_cspShot.Height}, frame {_cspShot.FrameIndex}");
            }
            else if (!haveCsp && _cspShotWasConnected)
                Log("CSP GeometryShot stopped or became stale.");
            if (!string.IsNullOrEmpty(_cspShot.LastError) && _cspShot.LastError != _cspShotLastError)
            {
                _cspShotLastError = _cspShot.LastError;
                Log("CSP GeometryShot: " + _cspShotLastError);
            }
            _cspShotWasConnected = haveCsp;
            if (acOnly && !haveCsp) return false;
            if (haveCsp)
            {
                // CSP already rendered a mono tracked-head view. Present it
                // directly; do not reproject or sample either HMD eye texture.
                dp.CspShot = true;
                dp.SrvL = _cspShot.Color;
                dp.HaveL = dp.SrvL != null;
                dp.SrcSrgb = _cspShot.ColorIsSrgb;
                dp.SrcWidth = _cspShot.Width;
                dp.SrcHeight = _cspShot.Height;
                dp.CspGamma = _cspShot.Gamma;
                dp.CspWhitePoint = _cspShot.WhitePoint;
                dp.CspLcsAware = _cspShot.LcsAware;
                return dp.HaveL;
            }

            bool haveGame = auto && _game.TryAcquire(_r.Device);
            if (auto) TryAttachGameHook(now, false);
            if (haveGame && _vr.HasMirror && _compareDir == null) _vr.ReleaseMirror();
            if (!haveGame && _compareDir == null && _vr.Connected)
                _vr.TryAcquireMirror(now, _r.Device, _s.Source == CaptureSource.RawEyes ||
                    (_s.Source == CaptureSource.Auto && _s.RawEyeHookMode));
            if (!haveGame && !_vr.HasMirror)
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

            if (haveGame)
            {
                // Tier 2: the injected game hook owns the real eye color + scene depth.
                dp.SrvL = _game.ColorLeft;
                dp.SrvR = _game.ColorRight;
                dp.HaveL = dp.SrvL != null;
                dp.HaveR = dp.SrvR != null;
                dp.SrcSrgb = _game.ColorIsSrgb;
                if (_debugRawEye || _debugRawLeft)
                {
                    dp.SrvL = _debugRawLeft ? _game.ColorLeft : null;
                    dp.SrvR = _debugRawLeft ? null : _game.ColorRight;
                    dp.HaveL = dp.SrvL != null;
                    dp.HaveR = dp.SrvR != null;
                    dp.OutputCamera = Pose.Mul(frame.Head, _debugRawLeft ? frame.EyeToHeadL : frame.EyeToHeadR);
                    return dp.HaveL || dp.HaveR;
                }
                if (_game.DepthEnabled)
                {
                    dp.GameWarp = true;
                    // One centered mono view built from both eyes through real
                    // depth: no stereo eye offset and no parallax for spectators.
                    dp.OutputCamera = CameraMath.GameOutputCamera(frame, smoothHead, _s);
                    if (_debugWarpRightPose)
                        dp.OutputCamera = Pose.Mul(frame.Head, frame.EyeToHeadR);
                    if (_debugDepth)
                        dp.OutputCamera = Pose.Mul(frame.Head, frame.EyeToHeadR);
                    dp.EyeMask = _debugEyeMask;
                    dp.DebugDepth = _debugDepth;
                    dp.DebugWarpMask = _debugWarpMask;
                    dp.DepthL = _game.DepthLeft;
                    dp.DepthR = _game.DepthRight;
                    dp.DepthDoubleWide = _game.DepthDoubleWide;
                    dp.DepthReversedZ = _game.DepthReversedZ;
                    dp.NearZ = _s.GameNearZ > 0 ? _s.GameNearZ : _game.Near;
                    dp.FarZ = _s.GameFarZ > 0 ? _s.GameFarZ : _game.Far;
                    if (!(dp.FarZ > dp.NearZ) || !(dp.NearZ > 0))
                    {
                        dp.NearZ = _game.Near > 0 ? _game.Near : 0.1f;
                        dp.FarZ = _game.Far > dp.NearZ ? _game.Far : 1000f;
                    }
                    dp.SrcWidth = _game.Width;
                    dp.SrcHeight = _game.Height;
                }
                return dp.HaveL && dp.HaveR;
            }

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

        static string LabDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"VRMirrorTools","Lab");
        static void Tick()
        {
            if(lab.Busy)lab.Poll(_r?.Device);
            if(sampleStatus!=lab.Status) _ctl.LabStatus.Text=sampleStatus=lab.Status;
            if(sampleUntil!=0 && Environment.TickCount64>sampleUntil) {
                sampleUntil=0;
                _ctl.LabStatus.Text="No fresh stereo depth. Select OpenXR centered view and Color.";
            }
            double now = _clock.Elapsed.TotalSeconds;
            var outputSize=_out.ClientSize;
            bool minimized=_out.WindowState==FormWindowState.Minimized || _out.ClientSize.Width<4;
            bool pause=minimized && _s.PauseMinimized;
            _cameraControl.Update(now,_s,_debugCompositorOnly || pause);
            bool auto=_s.Source==CaptureSource.Auto && !_debugCompositorOnly;
            _demand.Update(!pause && !_debugCompositorOnly && (_s.Source==CaptureSource.RawEyes ||
                (auto && _s.RawEyeHookMode && !_cspShotWasConnected && !_game.HasTextures)),
                !pause && auto && !_cspShotWasConnected);
            if(pause && !wasMinimized && _s.IsOpenXr) {
                if(!_xr.Blocked)_xr.Dispose();
                _r?.ReleaseSourceCopies();
                _smooth.Reset();
            }
            wasMinimized=pause;
            if(minimized && live!=null){StopCapture();_ctl.ClearSelection();unrealError=null;}
            if (pause || (minimized && !_s.WindowMode && !_s.IsOpenXr))
            {
                _ctl.SetState(_s.Source==CaptureSource.Unreal?"Idle":"Paused");
                _ctl.StatusLabel.Text=_s.Source==CaptureSource.Unreal?"OUTPUT minimized. Restore and connect again.":"OUTPUT minimized";
                _ctl.Metrics="";
                Thread.Sleep(50);
                return;
            }

            var dp = new DrawParams { S = _s };
            Pose smoothHead = default;
            bool have;
            try
            {
                if(live?.Direct!=null)
                    have=live.Direct.Poll(_r.Device,dp,live.Ready(outputSize.Width,outputSize.Height));
                else if(live!=null){
                    dp.Window=_window.Poll(out dp.WindowWidth,out dp.WindowHeight);
                    have=live.Ready(outputSize.Width,outputSize.Height) && dp.Window!=null;
                    if(!have)dp.Window=null;
                }
                else if (_s.Source==CaptureSource.Unreal) have=unreal.Poll(_r.Device,dp);
                else if (_s.WindowMode)
                {
                    if (_window != null) dp.Window = _window.Poll(out dp.WindowWidth, out dp.WindowHeight);
                    have = dp.Window != null;
                }
                else have = ReadMirror(now, dp, out smoothHead);
            }
            catch (Exception ex)
            {
                if (_s.WindowMode || live!=null) WindowFailed(ex);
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
                _shotLast = _shotPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "VRMirrorTools", "frame_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
                _shotRequest = false; _shotAt = -1;
                _r.ShotPath = _shotLast;
            }

            try
            {
                bool xrMode=_s.IsOpenXr && !_debugCompositorOnly;
                bool duplicate=xrMode && have && !_xr.Changed && _s.SkipDuplicates && _r.ShotPath==null;
                if(!duplicate) {
                    long start=Stopwatch.GetTimestamp();
                    if(sampleUntil!=0 && xrMode && have && _xr.Changed && dp.OpenXrDepth && _s.XrView==XrPreview.Color) {
                        sampleUntil=0;
                        sampleStatus="";
                        string path=Path.Combine(LabDirectory,DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
                        _r.SampleFrame=output=>lab.Begin(_r.Device,dp,_xr,output,path);
                    }
                    try {
                        if (!_r.Draw(dp, have)) throw new InvalidOperationException("The graphics device was lost.");
                    } finally { _r.SampleFrame=null; }
                    if(xrMode && have && _s.PauseOnStalls && _xr.Changed) {
                        slowDraws=Stopwatch.GetElapsedTime(start).TotalMilliseconds>65 ? slowDraws+1:0;
                        if(slowDraws>=3) {
                            _xr.Block("Capture paused · slow output · Reconnect to retry");
                            _r.ReleaseSourceCopies();
                            slowDraws=0;
                        }
                    } else slowDraws=0;
                    _fpsN++;
                }
            }
            catch (Exception ex)
            {
                if (_s.WindowMode && _window != null) WindowFailed(ex);
                else { Log("Draw failed (" + _r.LastErrorStage + "): " + ex.Message); StopCapture(); Thread.Sleep(100); }
                return;
            }

            // frame pacing: never render faster than the cap (saves GPU for the VR game; also stops spinning when occluded)
            double interval = live!=null ? 1.0/Math.Max(10,live.Cap) : _s.Source==CaptureSource.Unreal ? 0.1 : 1.0 / Math.Max(10, _s.OutputFpsCap);
            while (_clock.Elapsed.TotalSeconds - _lastFrame < interval - 0.0008) Thread.Sleep(1);
            _lastFrame = _clock.Elapsed.TotalSeconds;

            if (_r.ShotResult != null)
            {
                Log("Screenshot: " + _r.ShotResult + " -> " + _shotLast);
                _r.ShotResult = null;
                if (_shotPath != null) { Application.Exit(); return; }
            }

            if (now - _fpsT >= 1.0) { _fps = _fpsN / (now - _fpsT); _fpsN = 0; _fpsT = now; }

            if (_perf && now - _perfT > 2) { _perfT = now; Log($"perf mode={_s.EyeMixMode} vsync={_s.VSync}: {_fps:0.0} fps ({1000.0 / Math.Max(_fps, 1):0.00} ms/frame)"); }

            if (now >= _nextUi)
            {
                _nextUi = now + 0.1;
                var size = CspControl.Sizes[_s.CspResolution];
                _ctl.SyncCamera(dp.CspShot, _cameraControl.Error, _cspShot.ControlEcho == CspControl.Payload(_s)
                    && _cspShot.Width == size.W && _cspShot.Height == size.H, dp.GameWarp);
                string gpu = _r.GpuMs > 0 ? $"VMT GPU {_r.GpuMs:0.00} ms" : "VMT GPU —";
                string camera = dp.CspShot && _cspShot.CameraFps > 0 ? $"Camera {_cspShot.CameraFps:0.#} fps   ·   " : "";
                string metrics = $"{camera}Output {_fps:0.#} fps   ·   {gpu}";
                bool paused=_s.IsOpenXr && (_s.CapturePaused || _xr.Blocked);
                bool unrealMode=_s.Source==CaptureSource.Unreal;
                bool idle=unrealMode && live==null;
                _ctl.SetState(paused ? "Paused" :
                    idle && (_ctl.ConnectionMessage!=null || unrealError!=null) ? "Error" :
                    idle && have ? "Still" :
                    idle || (_s.WindowMode && _window==null) ? "Idle" :
                    have ? "Live" : live!=null ? "Connecting" : "Waiting");
                _ctl.Metrics = have && !idle && !paused ? metrics : "";
                _r.OverlayText=null;
                if (_ctl.ShowOverlay && have)
                {
                    string sizes=$"OUTPUT {outputSize.Width}×{outputSize.Height}";
                    if(live!=null && outputSize.Width>0)
                    {
                        int w=live.Direct!=null ? dp.WindowWidth : live.CameraWidth;
                        int h=live.Direct!=null ? dp.WindowHeight : live.CameraHeight;
                        double percent=100.0*w/outputSize.Width;
                        sizes+=$"   ·   Camera {w}×{h} ({percent:0.#}%)";
                    }
                    _r.OverlayText=sizes+"\n"+metrics;
                }
                _ctl.Details = _r.AdapterName + ((_s.Source==CaptureSource.AssettoCorsa || auto) && _cameraControl.Error != null ? "\r\n" + _cameraControl.Error : "");
                if (_s.Source==CaptureSource.Unreal) {
                    if(live!=null){
                        _ctl.StatusLabel.Text=live.Status;
                        _ctl.ReadoutLabel.Text=live.Direct!=null ? $"Shared GPU texture · frame {live.Direct.Published}" : "GPU window capture · Disconnect to stop";
                        return;
                    }
                    _ctl.StatusLabel.Text=_ctl.ConnectionMessage ?? unrealError ?? (have ? "Saved snapshot · connect for live video" : "Ready to connect to a running game.");
                    _ctl.ReadoutLabel.Text=unreal.Status;
                    return;
                }
                if (_s.WindowMode)
                {
                    _ctl.StatusLabel.Text = have ? $"Windows Graphics Capture   {dp.WindowWidth} × {dp.WindowHeight}"
                        : _window == null ? "Select a window to start capture." : "Waiting for frames...";
                    _ctl.ReadoutLabel.Text = "";
                    return;
                }
                if (dp.CspShot || (_s.Source == CaptureSource.AssettoCorsa && !_debugCompositorOnly))
                {
                    _ctl.StatusLabel.Text = have
                        ? $"Assetto Corsa connected · CSP center camera   {_cspShot.Width} × {_cspShot.Height}"
                        : AcWaitingStatus(now);
                    _ctl.ReadoutLabel.Text = "";
                    return;
                }
                if (_s.IsOpenXr && !_debugCompositorOnly)
                {
                    _ctl.StatusLabel.Text = _s.CapturePaused ? "OpenXR capture paused" : _xr.Status;
                    if(_s.XrForward && _r.ForwardError!=null)
                        _ctl.StatusLabel.Text="Using inverse · "+_r.ForwardError;
                    _ctl.XrInfo = _xr.Diagnostics()+"\n"+_xr.Performance()+$"\nPresent {_r.PresentMs:F2} ms"+"\n"+OpenXrLauncher.LastLaunch(_xr.LaunchId);
                    _ctl.ReadoutLabel.Text = have ? $"Pose lag {_smooth.DeviationDeg:0.0} degrees" : "";
                    return;
                }
                string status = _vr.HasMirror && !have
                    ? "Waiting for tracking or the selected eye. Click Reconnect above."
                    : _vr.Status;
                if (status != _lastStatus) { _lastStatus = status; Log(status); }
                float nearZ = _s.GameNearZ > 0 ? _s.GameNearZ : _game.Near;
                float farZ = _s.GameFarZ > 0 ? _s.GameFarZ : _game.Far;
                string gameInfo = _game.HasTextures
                    ? $"\r\nGame capture: PID {_game.ProcessId} {_game.Width}×{_game.Height} " +
                      (_game.DepthEnabled
                          ? $"{(_game.DepthDoubleWide ? "stereo depth" : "per-eye depth")} {nearZ:0.###}–{farZ:0.#}" +
                            (_game.DepthReversedZ ? " revZ" : "")
                          : "color only") +
                      (_s.GameNearZ > 0 || _s.GameFarZ > 0 ? " (override)" : "")
                    : (!string.IsNullOrEmpty(_gameHookStatus) ? "\r\nGame hook: " + _gameHookStatus : "");
                _ctl.StatusLabel.Text = !have ? status : dp.GameWarp ? "Game capture · centered using depth"
                    : _game.HasTextures ? "Game capture · eye color" : _vr.MirrorInfo;
                _ctl.Details = _r.AdapterName + "\r\n" + status + gameInfo +
                    (_cameraControl.Error == null ? "" : "\r\n" + _cameraControl.Error);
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
            ok &= RigMaskTests.Run(sb);
            if (!GameEyeSource.VerifyLayout(out string layoutErr)) { ok = false; sb.AppendLine("game header layout: " + layoutErr); }
            if (!CspShotSource.VerifyLayout(out string cspLayoutErr)) { ok = false; sb.AppendLine("CSP shot header layout: " + cspLayoutErr); }
            if (!Renderer.VerifyShaders(out string shaderErr)) { ok = false; sb.AppendLine("shader compile: " + shaderErr); }
            if (HookInjector.ResolveLoadLibrary() == IntPtr.Zero) { ok = false; sb.AppendLine("Hook injector could not resolve LoadLibraryW"); }
            sb.AppendLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
            Console.Write(sb.ToString());
            return ok ? 0 : 1;
        }
    }
}
