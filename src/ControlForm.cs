using System;
using System.Drawing;
using System.Windows.Forms;

namespace VRMirrorTools
{
    public class ControlForm : Form
    {
        readonly Settings S;
        readonly OutputForm _out;
        public Action OnReacquireMirror;
        public Action OnResetSmoothing;
        public Action OnAttachGameHook;
        internal Action<WindowTarget> OnCaptureChange;
        internal Func<float?> OnMeasureRoll;

        public readonly Label StatusLabel = new Label { AutoSize = true, MaximumSize = new Size(475, 0), UseMnemonic = false };
        public readonly Label ReadoutLabel = new Label { AutoSize = true, Font = new Font("Consolas", 9f) };
        readonly ComboBox _source = Choices("Auto (CSP, game, then VR)", "Game / app window (real render)",
            "Assetto Corsa (CSP center camera)", "VR view (raw eyes)", "OpenVR compositor (with overlays)");
        readonly ComboBox _windows = Choices();
        readonly Button _capture = new Button { Text = "Start", AutoSize = true };
        GroupBox _camera, _mask;
        readonly CheckBox _advanced = new CheckBox { Text = "Show advanced settings", AutoSize = true };
        readonly Label _remote = new Label { AutoSize = true, MaximumSize = new Size(450, 0) };
        bool _autoCamera;
        GroupBox _windowOptions, _view, _motion, _rig, _gameDepth;
        Button _reacquire, _attachGame;
        CheckBox _chkRawHook, _chkBorderless, _chkVsync, _chkTop, _chkGameAuto;
        TextBox _txtGameProcess;
        NumericUpDown _numW, _numH;
        Action _refreshNudges;
        bool _building = true;
        WindowTarget _selection;

        static ComboBox Choices(params string[] values)
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 310 };
            c.Items.AddRange(values);
            return c;
        }

        static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            row.Controls.AddRange(controls);
            return row;
        }

        static Label Note(string text) => new Label { Text = text, AutoSize = true, MaximumSize = new Size(470, 0), ForeColor = SystemColors.GrayText };

        public ControlForm(Settings s, OutputForm output)
        {
            S = s; _out = output;
            Text = "VR Mirror Tools - Controls";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(570, Math.Min(890, Screen.PrimaryScreen.WorkingArea.Height - 100));
            MinimumSize = new Size(520, 400);
            StartPosition = FormStartPosition.Manual;
            var area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(Math.Max(area.Left, area.Right - Width - 35), area.Top + 30);

            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            var flow = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8)
            };
            scroll.Controls.Add(flow);
            Controls.Add(scroll);
            BuildSource(flow);
            _camera = Group(flow, "Assetto Corsa · spectator camera");
            var ac = (TableLayoutPanel)_camera.Controls[0];
            AddFull(ac, _remote);
            var resolution = Choices();
            int[] ids = { 1, 2, 3, 0, 4, 5, 6 };
            foreach (int id in ids)
            {
                var (w, h) = CspControl.Sizes[id];
                resolution.Items.Add($"{w} × {h}   ({100.0 * w * h / (1280 * 720):0}% of 720p pixels)");
            }
            resolution.SelectedIndex = Array.IndexOf(ids, S.CspResolution);
            resolution.SelectionChangeCommitted += (_, _) => S.CspResolution = ids[resolution.SelectedIndex];
            AddField(ac, "Render size", resolution);
            var custom = new CheckBox { Text = "Override game FOV", AutoSize = true, Checked = S.CspCustomFov };
            AddFull(ac, custom);
            var fov = Slider(ac, "Camera FOV", 40, 120, S.CspFov, v => $"{v}°", v => S.CspFov = v);
            fov.Enabled = custom.Checked;
            custom.CheckedChanged += (_, _) => fov.Enabled = S.CspCustomFov = custom.Checked;
            Slider(ac, "Camera FPS cap", 0, 120, S.CspFrameCap, v => v == 0 ? "Off" : $"{v}", v => S.CspFrameCap = v);
            var lights = new CheckBox { Text = "Use original scene lighting", AutoSize = true, Checked = S.CspSceneLights };
            lights.CheckedChanged += (_, _) => S.CspSceneLights = lights.Checked;
            AddFull(ac, lights);
            BuildView(flow);
            BuildCameraRig(flow);
            BuildMotion(flow);
            BuildGameDepth(flow);
            var gOut = Group(flow, "Output window");
            var t = (TableLayoutPanel)gOut.Controls[0];
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            _numW = new NumericUpDown { Minimum = 320, Maximum = 7680, Width = 70, Value = Math.Clamp(S.OutputWidth, 320, 7680) };
            _numH = new NumericUpDown { Minimum = 240, Maximum = 4320, Width = 70, Value = Math.Clamp(S.OutputHeight, 240, 4320) };
            var bApply = new Button { Text = "Apply size", AutoSize = true };
            bApply.Click += (a, b) => _out.ClientSize = new Size((int)_numW.Value, (int)_numH.Value);
            row.Controls.AddRange(new Control[] { new Label { Text = "Size", AutoSize = true, Margin = new Padding(0, 6, 4, 0) }, _numW,
                new Label { Text = "×", AutoSize = true, Margin = new Padding(2, 6, 2, 0) }, _numH, bApply });
            AddFull(t, row);
            var presets = new FlowLayoutPanel { AutoSize = true };
            foreach (var (txt, w, h) in new[] { ("1080p", 1920, 1080), ("1440p", 2560, 1440), ("4K", 3840, 2160), ("1:1 1440", 1440, 1440), ("21:9", 2560, 1080) })
            {
                var pb = new Button { Text = txt, AutoSize = true };
                pb.Click += (a, b) => { _numW.Value = w; _numH.Value = h; _out.ClientSize = new Size(w, h); };
                presets.Controls.Add(pb);
            }
            AddFull(t, presets);
            _chkBorderless = new CheckBox { Text = "Borderless  (double-click output window also toggles)", AutoSize = true, Checked = S.Borderless };
            _chkBorderless.CheckedChanged += (a, b) => { if (!_building) _out.Borderless = _chkBorderless.Checked; };
            _out.BorderlessChanged += v => { S.Borderless = v; if (_chkBorderless.Checked != v) _chkBorderless.Checked = v; };
            Slider(t, "Output FPS cap", 15, 144, S.OutputFpsCap, v => $"{v}", v => S.OutputFpsCap = v);
            _chkVsync = new CheckBox { Text = "VSync", AutoSize = true, Checked = S.VSync };
            _chkVsync.CheckedChanged += (a, b) => S.VSync = _chkVsync.Checked;
            _chkTop = new CheckBox { Text = "Output always on top", AutoSize = true, Checked = S.OutputTopMost };
            _chkTop.CheckedChanged += (a, b) => { S.OutputTopMost = _chkTop.Checked; _out.TopMost = _chkTop.Checked; };
            AddFull(t, _chkBorderless); AddFull(t, _chkVsync); AddFull(t, _chkTop);
            BuildCullingMask(flow);
            _advanced.Checked = S.MaskEnabled;
            _advanced.CheckedChanged += (_, _) => UpdateGroups();
            SyncSource();

            _building = false;
            if (S.OutputTopMost) _out.TopMost = true;
        }

        void BuildSource(FlowLayoutPanel flow)
        {
            var t = (TableLayoutPanel)Group(flow, "Capture").Controls[0];
            AddField(t, "Source", _source);
            AddFull(t, StatusLabel);
            AddFull(t, ReadoutLabel);
            _reacquire = new Button { Text = "Re-acquire mirror", AutoSize = true };
            _reacquire.Click += (a, b) => OnReacquireMirror?.Invoke();
            _chkRawHook = new CheckBox
            {
                Text = "Filter out SteamVR overlays (Raw eye hook)",
                AutoSize = true,
                Checked = S.RawEyeHookMode
            };
            _chkRawHook.CheckedChanged += (a, b) =>
            {
                if (_building) return;
                S.RawEyeHookMode = _chkRawHook.Checked;
                OnReacquireMirror?.Invoke();
            };
            AddFull(t, _reacquire);
            AddFull(t, _chkRawHook);
            AddFull(t, _advanced);
            _source.SelectedIndex = (int)S.Source;
            _source.SelectionChangeCommitted += (a, b) =>
            {
                var selected = (CaptureSource)_source.SelectedIndex;
                if (selected == CaptureSource.Compositor ||
                    (selected == CaptureSource.Auto && S.Source != CaptureSource.Auto && !S.RawEyeHookMode))
                {
                    if (MessageBox.Show(this, "The OpenVR mirror may show dashboards and overlays. Switch to the compositor?",
                        "Change source", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    { _source.SelectedIndex = (int)S.Source; return; }
                }
                SetSource(selected);
            };

            _windowOptions = Group(flow, "Game camera window (real render)");
            t = (TableLayoutPanel)_windowOptions.Controls[0];
            _windows.Width = 380;
            _windows.DropDownWidth = 510;
            _windows.DropDown += (a, b) =>
            {
                if (_selection != null) StopWindow();
                _windows.Items.Clear();
                _windows.Items.AddRange(VRMirrorTools.WindowTarget.Enumerate().ToArray());
            };
            _windows.SelectedIndexChanged += (a, b) =>
            {
                if (_selection != null && _windows.SelectedItem != _selection)
                {
                    _selection = null;
                    OnCaptureChange?.Invoke(null);
                }
                _capture.Text = _selection == null ? "Start" : "Stop";
                _capture.Enabled = _windows.SelectedItem != null;
            };
            _capture.Click += (a, b) =>
            {
                if (_selection != null) { StopWindow(); return; }
                if (_windows.SelectedItem is not WindowTarget target) return;
                _selection = target;
                _capture.Text = "Stop";
                OnCaptureChange?.Invoke(_selection);
            };
            _capture.Enabled = false;
            AddFull(t, Row(_windows, _capture));
            AddFull(t, Note("This is the clean, artifact-free path: open the game's own camera view as a window (e.g. VRChat's stream or spectator camera), choose it below, then click Start. Frames are captured with Windows Graphics Capture from the real render; no OpenVR runtime is needed. Opening the list stops capture; some apps protect their output or return black frames."));
            var zoom = Slider(t, "Zoom", 100, 400, S.WindowZoom, v => $"{v}%", v => S.WindowZoom = v);
            var x = new NumericUpDown { Minimum = -7680, Maximum = 7680, Value = S.WindowX, Width = 78 };
            var y = new NumericUpDown { Minimum = -4320, Maximum = 4320, Value = S.WindowY, Width = 78 };
            x.ValueChanged += (a, b) => S.WindowX = (int)x.Value;
            y.ValueChanged += (a, b) => S.WindowY = (int)y.Value;
            var reset = new Button { Text = "Reset", AutoSize = true };
            reset.Click += (a, b) => { zoom.Value = 100; x.Value = y.Value = 0; };
            AddField(t, "Frame X / Y (px)", Row(x, y, reset));
        }

        internal void SetSource(CaptureSource selected)
        {
            S.Source = selected;
            _source.SelectedIndex = (int)selected;
            StopWindow();
            SyncSource();
        }

        internal void SyncCamera(bool active, string error, bool acknowledged)
        {
            bool autoCamera = active && S.Source == CaptureSource.Auto;
            if (_autoCamera != autoCamera) { _autoCamera = autoCamera; UpdateGroups(); }
            _remote.Text = error != null ? "Control unavailable: " + error :
                !active ? "Waiting for camera. Check VMT Camera in Content Manager → Python Apps." :
                acknowledged ? "Camera settings applied" : "Waiting for camera response. Check the Lua app version.";
        }

        void UpdateGroups()
        {
            bool camera = _autoCamera || S.Source == CaptureSource.AssettoCorsa;
            bool eyes = !S.WindowMode && !camera;
            _camera.Visible = camera;
            _windowOptions.Visible = S.WindowMode;
            _gameDepth.Visible = _chkRawHook.Visible = _advanced.Checked && eyes && S.Source == CaptureSource.Auto;
            _view.Visible = eyes;
            _rig.Visible = _motion.Visible = _reacquire.Visible = eyes && _advanced.Checked;
            _mask.Visible = _advanced.Checked;
        }

        void SyncSource()
        {
            _autoCamera = false;
            UpdateGroups();
            StatusLabel.Text = S.WindowMode ? "Output black. Select a window below." : "Waiting for OpenVR...";
            ReadoutLabel.Text = "";
        }

        void StopWindow()
        {
            ClearSelection();
            OnCaptureChange?.Invoke(null);
        }

        internal void ClearSelection()
        {
            _selection = null;
            _windows.Items.Clear();
            _capture.Text = "Start";
            _capture.Enabled = false;
        }

        internal void ShowCaptureError(string message)
        {
            var stay = new TaskDialogButton("Stay black");
            var choose = new TaskDialogButton("Choose window");
            var mirror = new TaskDialogButton("Use OpenVR");
            var page = new TaskDialogPage
            {
                Caption = "VR Mirror Tools", Heading = "Window capture stopped",
                Text = message + "\n\nThe output is black. Switching to OpenVR may show dashboards and overlays.",
                Icon = TaskDialogIcon.Warning, AllowCancel = true,
                Buttons = { stay, choose, mirror }, DefaultButton = stay
            };
            var result = TaskDialog.ShowDialog(this, page);
            if (result == mirror) SetSource(CaptureSource.Compositor);
            else if (result == choose) { _windows.Focus(); _windows.DroppedDown = true; }
        }

        void BuildView(FlowLayoutPanel flow)
        {
            _view = Group(flow, "VR camera");
            var t = (TableLayoutPanel)_view.Controls[0];
            var view = Choices("Center", "Left eye", "Right eye", "Stitch", "Blend 50/50");
            var eye = Choices("Left eye", "Right eye");
            eye.SelectedIndex = S.SourceEye;
            AddField(t, "View", view);
            AddField(t, "Source eye", eye);
            var offset = Slider(t, "Center offset", 0, 100, S.CenterOffset, v => $"{v}%", v =>
            {
                S.CenterOffset = v;
                if (S.EyeMixMode == EyeMixMode.CenterCamera)
                    view.SelectedIndex = v == 100 ? 0 : S.SourceEye + 1;
            });
            int focusTick = (int)Math.Round(1000 * Math.Log(S.FocusDistance / 0.5) / Math.Log(200));
            float Focus(int v) => 0.5f * MathF.Pow(200f, v / 1000f);
            Slider(t, "Focus distance", 0, 1000, focusTick, v => $"{Focus(v):0.00} m",
                v => { S.FocusDistance = Focus(v); _refreshNudges(); });
            Slider(t, "Horizontal FOV", 50, 140, (int)Math.Round(S.OutputFovDeg), v => $"{v}°",
                v => { S.OutputFovDeg = v; _refreshNudges(); });
            var feather = Slider(t, "Seam feather", 0, 100, S.SeamFeather, v => $"{v}%", v => S.SeamFeather = v);
            AddFull(t, Note("100% centers the camera at the focus distance. 0% starts at the chosen eye. Narrow the FOV if black edges appear. For a true centre view with no reprojection artifacts, capture the game's own camera window instead (above)."));
            var setNudges = BuildNudges(t);
            void Sync()
            {
                bool single = S.EyeMixMode == EyeMixMode.CenterCamera;
                eye.Enabled = offset.Enabled = single;
                feather.Enabled = S.EyeMixMode == EyeMixMode.Stitch;
                setNudges(true);
                eye.SelectedIndex = S.SourceEye;
                offset.Value = S.CenterOffset;
                view.SelectedIndex = single ? (S.CenterOffset == 100 ? 0 : S.SourceEye + 1) : S.EyeMixMode == EyeMixMode.Stitch ? 3 : 4;
                _refreshNudges();
            }
            view.SelectionChangeCommitted += (a, b) =>
            {
                int v = view.SelectedIndex;
                S.EyeMixMode = v == 3 ? EyeMixMode.Stitch : v == 4 ? EyeMixMode.Blend : EyeMixMode.CenterCamera;
                if (v == 0) S.CenterOffset = 100;
                if (v == 1 || v == 2) { S.SourceEye = v - 1; S.CenterOffset = 0; }
                Sync();
            };
            eye.SelectionChangeCommitted += (a, b) => { S.SourceEye = eye.SelectedIndex; Sync(); };
            Sync();
        }

        void BuildGameDepth(FlowLayoutPanel flow)
        {
            _gameDepth = Group(flow, "Game capture depth (Tier 2)");
            var t = (TableLayoutPanel)_gameDepth.Controls[0];
            var near = new NumericUpDown
            {
                Width = 110, DecimalPlaces = 3, Increment = 0.01m,
                Minimum = 0, Maximum = 1000,
                Value = Math.Clamp((decimal)S.GameNearZ, 0, 1000)
            };
            var far = new NumericUpDown
            {
                Width = 130, DecimalPlaces = 1, Increment = 10m,
                Minimum = 0, Maximum = 10000000,
                Value = Math.Clamp((decimal)S.GameFarZ, 0, 10000000)
            };
            near.ValueChanged += (a, b) => S.GameNearZ = near.Value == 0 ? 0f : (float)near.Value;
            far.ValueChanged += (a, b) => S.GameFarZ = far.Value == 0 ? 0f : (float)far.Value;
            _chkGameAuto = new CheckBox
            {
                Text = "Auto-attach hook to the VR game (also after restarts)",
                AutoSize = true,
                Checked = S.GameAutoAttach
            };
            _chkGameAuto.CheckedChanged += (a, b) => S.GameAutoAttach = _chkGameAuto.Checked;
            _txtGameProcess = new TextBox { Width = 150, Text = S.GameProcessName ?? "" };
            _txtGameProcess.TextChanged += (a, b) =>
            {
                S.GameProcessName = (_txtGameProcess.Text ?? "").Trim();
                if (S.GameProcessName.Length > 128) S.GameProcessName = S.GameProcessName.Substring(0, 128);
            };
            _attachGame = new Button { Text = "Attach game hook", AutoSize = true };
            _attachGame.Click += (a, b) => OnAttachGameHook?.Invoke();
            AddField(t, "Near Z (0 = auto)", near);
            AddField(t, "Far Z (0 = auto)", far);
            AddFull(t, _chkGameAuto);
            AddField(t, "Game process", Row(_txtGameProcess, _attachGame));
            AddFull(t, Note("When GameCaptureHook is active it derives near/far (and reversed-Z) from the game's own projection matrix. Tier 2 always builds one centered mono view from both eyes through real depth (no stereo separation; the VR camera View/Source eye/Center offset controls do not apply). Use the Camera rig to offset or aim the output camera, and override near/far here or with --near / --far if distant geometry parallax looks wrong. Auto-attach finds the running D3D11 VR game on its own (OpenVR scene or VR runtime module) and reattaches after a game restart; leave Game process blank for automatic detection or enter an exe name/PID."));
        }

        void BuildCameraRig(FlowLayoutPanel flow)
        {
            _rig = Group(flow, "Camera rig (HMD child)");
            var t = (TableLayoutPanel)_rig.Controls[0];

            NumericUpDown Box(float value, float min, float max, decimal increment)
            {
                var box = new NumericUpDown
                {
                    Width = 84, DecimalPlaces = 1, Increment = increment,
                    Minimum = (decimal)min, Maximum = (decimal)max,
                    Value = Math.Clamp((decimal)value, (decimal)min, (decimal)max)
                };
                return box;
            }
            NumericUpDown LimitBox(float value, float max) => new NumericUpDown
            {
                Width = 84, DecimalPlaces = 0, Increment = 25,
                Minimum = 0, Maximum = (decimal)max,
                Value = Math.Clamp((decimal)value, 0, (decimal)max)
            };

            var ox = Box(S.CameraOffsetXmm, -S.CameraLimitXmm, S.CameraLimitXmm, 1);
            var oy = Box(S.CameraOffsetYmm, -S.CameraLimitYmm, S.CameraLimitYmm, 1);
            var oz = Box(S.CameraOffsetZmm, -S.CameraLimitZmm, S.CameraLimitZmm, 1);
            var oyaw = Box(S.CameraOffsetYawDeg, -S.CameraLimitYawDeg, S.CameraLimitYawDeg, 1);
            var opitch = Box(S.CameraOffsetPitchDeg, -S.CameraLimitPitchDeg, S.CameraLimitPitchDeg, 1);
            var oroll = Box(S.CameraOffsetRollDeg, -S.CameraLimitRollDeg, S.CameraLimitRollDeg, 1);
            var lx = LimitBox(S.CameraLimitXmm, Settings.MaxCameraOffsetMm);
            var ly = LimitBox(S.CameraLimitYmm, Settings.MaxCameraOffsetMm);
            var lz = LimitBox(S.CameraLimitZmm, Settings.MaxCameraOffsetMm);
            var lyaw = LimitBox(S.CameraLimitYawDeg, Settings.MaxCameraYawRollDeg);
            var lpitch = LimitBox(S.CameraLimitPitchDeg, Settings.MaxCameraPitchDeg);
            var lroll = LimitBox(S.CameraLimitRollDeg, Settings.MaxCameraYawRollDeg);
            lyaw.Increment = lpitch.Increment = lroll.Increment = 5;

            AddField(t, "Offset mm X/Y/Z", Row(ox, oy, oz));
            AddField(t, "Aim ° Yaw/Pitch/Roll", Row(oyaw, opitch, oroll));
            AddField(t, "Limit mm X/Y/Z", Row(lx, ly, lz));
            AddField(t, "Limit ° Yaw/Pitch/Roll", Row(lyaw, lpitch, lroll));
            AddFull(t, Note("The camera is a child of the HMD: offsets and aim are local (+X right, +Y up, +Z forward). Limits clamp each axis."));

            bool sync = false;
            void Refresh()
            {
                sync = true;
                S.CameraLimitXmm = (float)lx.Value; S.CameraLimitYmm = (float)ly.Value; S.CameraLimitZmm = (float)lz.Value;
                S.CameraLimitYawDeg = (float)lyaw.Value; S.CameraLimitPitchDeg = (float)lpitch.Value; S.CameraLimitRollDeg = (float)lroll.Value;
                float ClampAxis(NumericUpDown box, float limit, float value)
                {
                    box.Minimum = -(decimal)limit; box.Maximum = (decimal)limit;
                    value = Math.Clamp(value, -limit, limit);
                    box.Value = (decimal)value;
                    return value;
                }
                S.CameraOffsetXmm = ClampAxis(ox, S.CameraLimitXmm, S.CameraOffsetXmm);
                S.CameraOffsetYmm = ClampAxis(oy, S.CameraLimitYmm, S.CameraOffsetYmm);
                S.CameraOffsetZmm = ClampAxis(oz, S.CameraLimitZmm, S.CameraOffsetZmm);
                S.CameraOffsetYawDeg = ClampAxis(oyaw, S.CameraLimitYawDeg, S.CameraOffsetYawDeg);
                S.CameraOffsetPitchDeg = ClampAxis(opitch, S.CameraLimitPitchDeg, S.CameraOffsetPitchDeg);
                S.CameraOffsetRollDeg = ClampAxis(oroll, S.CameraLimitRollDeg, S.CameraOffsetRollDeg);
                sync = false;
            }
            ox.ValueChanged += (a, b) => { if (!sync) S.CameraOffsetXmm = (float)ox.Value; };
            oy.ValueChanged += (a, b) => { if (!sync) S.CameraOffsetYmm = (float)oy.Value; };
            oz.ValueChanged += (a, b) => { if (!sync) S.CameraOffsetZmm = (float)oz.Value; };
            oyaw.ValueChanged += (a, b) => { if (!sync) S.CameraOffsetYawDeg = (float)oyaw.Value; };
            opitch.ValueChanged += (a, b) => { if (!sync) S.CameraOffsetPitchDeg = (float)opitch.Value; };
            oroll.ValueChanged += (a, b) => { if (!sync) S.CameraOffsetRollDeg = (float)oroll.Value; };
            foreach (var limit in new[] { lx, ly, lz, lyaw, lpitch, lroll })
                limit.ValueChanged += (a, b) => { if (!sync) Refresh(); };
            Refresh();
        }

        void BuildCullingMask(FlowLayoutPanel flow)
        {
            var g = _mask = Group(flow, "Virtual culling mask");
            var t = (TableLayoutPanel)g.Controls[0];
            var chk = new CheckBox { Text = "Enable virtual culling mask", AutoSize = true, Checked = S.MaskEnabled };
            var shape = Choices("Square", "Rectangle (3:2)", "Triangle", "Circle", "Pentagon", "Hexagon",
                "16:9 Frustum", "21:9 Frustum", "4:3 Frustum");
            shape.SelectedIndex = Math.Clamp(S.MaskShape, 0, CullingMaskMath.ShapeCount - 1);
            var sizing = Choices("Fit (show whole shape)", "Fill (cover window)");
            sizing.SelectedIndex = S.MaskFill ? 1 : 0;
            AddFull(t, chk);
            AddField(t, "Shape", shape);
            AddField(t, "Window sizing", sizing);
            var size = Slider(t, "Mask size", CullingMaskMath.MinSizePercent, CullingMaskMath.MaxSizePercent,
                S.MaskSizePercent, v => $"{v}%", v => S.MaskSizePercent = v);
            void Sync() { shape.Enabled = sizing.Enabled = size.Enabled = chk.Checked; }
            chk.CheckedChanged += (a, b) => { S.MaskEnabled = chk.Checked; Sync(); };
            shape.SelectionChangeCommitted += (a, b) => S.MaskShape = shape.SelectedIndex;
            sizing.SelectionChangeCommitted += (a, b) => S.MaskFill = sizing.SelectedIndex == 1;
            AddFull(t, Note("Outside the mask stays black and is not shaded. Fit keeps the whole shape visible; Fill scales it to cover the window. Size scales the shape around its centre."));
            Sync();
        }

        Action<bool> BuildNudges(TableLayoutPanel t)
        {
            int start = t.Controls.Count;
            var units = Choices("Pixels (px)", "Millimetres (mm)");
            units.Width = 155;
            units.SelectedIndex = S.DisplayMillimetres ? 1 : 0;
            var reset = new Button { Text = "Reset nudge", AutoSize = true };
            AddField(t, "Nudge units", Row(units, reset));
            bool updating = false;
            float UnitsPerMm() => S.DisplayMillimetres ? 1f : CameraMath.PixelsPerMm(S);
            Action MakeAxis(string label, Func<float> read, Action<float> write)
            {
                var bar = new TrackBar { Minimum = -500, Maximum = 500, Width = 210, AutoSize = false, Height = 27, TickStyle = TickStyle.None };
                var number = new NumericUpDown { Width = 95 };
                AddField(t, label, Row(bar, number));
                bar.ValueChanged += (a, b) =>
                {
                    if (updating) return;
                    write(bar.Value * 0.5f);
                    _refreshNudges();
                };
                number.ValueChanged += (a, b) =>
                {
                    if (updating) return;
                    write(Math.Clamp((float)number.Value / UnitsPerMm(), -Settings.MaxNudgeMm, Settings.MaxNudgeMm));
                    updating = true;
                    bar.Value = (int)Math.Round(read() * 2);
                    updating = false;
                };
                return () =>
                {
                    var scale = (decimal)UnitsPerMm();
                    number.DecimalPlaces = S.DisplayMillimetres ? 1 : scale < 0.1m ? 3 : 2;
                    number.Increment = S.DisplayMillimetres ? 0.5m : Math.Min(1m, Math.Max(0.001m, Math.Round(scale / 2, number.DecimalPlaces)));
                    number.Maximum = (decimal)Settings.MaxNudgeMm * scale;
                    number.Minimum = -number.Maximum;
                    number.Value = Math.Clamp((decimal)read() * scale, number.Minimum, number.Maximum);
                    bar.Value = (int)Math.Round(read() * 2);
                };
            }
            var refreshX = MakeAxis("Nudge X (right)", () => S.CenterNudgeXmm, v => S.CenterNudgeXmm = v);
            var refreshY = MakeAxis("Nudge Y (up)", () => S.CenterNudgeYmm, v => S.CenterNudgeYmm = v);
            _refreshNudges = () => { updating = true; refreshX(); refreshY(); updating = false; };
            units.SelectionChangeCommitted += (a, b) => { S.DisplayMillimetres = units.SelectedIndex == 1; _refreshNudges(); };
            reset.Click += (a, b) => { S.CenterNudgeXmm = S.CenterNudgeYmm = 0; _refreshNudges(); };
            AddFull(t, Note("Nudges are saved per eye. Pixel values follow focus, FOV and output size. The sliders move in 0.5 mm steps up to ±250 mm."));
            var created = new Control[Math.Max(0, t.Controls.Count - start)];
            for (int i = 0; i < created.Length; i++) created[i] = t.Controls[start + i];
            return enabled => { foreach (var c in created) c.Enabled = enabled; };
        }

        void BuildMotion(FlowLayoutPanel flow)
        {
            _motion = Group(flow, "Horizon and motion");
            var t = (TableLayoutPanel)_motion.Controls[0];
            Slider(t, "Horizon lock", 0, 100, S.HorizonLock, v => $"{v}%", v => S.HorizonLock = v);
            var level = new Button { Text = "Level now", AutoSize = true };
            var clear = new Button { Text = "Clear tilt", AutoSize = true };
            var trim = new Label { Text = $"{S.LevelTrimDeg:0.00}°", AutoSize = true, Anchor = AnchorStyles.Left };
            void SetTrim(float value) { S.LevelTrimDeg = value; trim.Text = $"{value:0.00}°"; }
            level.Click += (a, b) =>
            {
                if (OnMeasureRoll?.Invoke() is float degrees) SetTrim(degrees);
                else MessageBox.Show(this, "Look forward with tracking active to set the neutral tilt.", "Level now");
            };
            clear.Click += (a, b) => SetTrim(0);
            AddField(t, "Headset tilt", Row(level, clear, trim));
            AddFull(t, Note("Level now saves your comfortable angle. Use 0% lock for natural tilt or 100% for a level horizon."));
            var chk = new CheckBox { Text = "Smooth motion", Checked = S.SmoothingEnabled, AutoSize = true };
            var reset = new Button { Text = "Reset filter", AutoSize = true };
            reset.Click += (a, b) => OnResetSmoothing?.Invoke();
            AddFull(t, Row(chk, reset));
            var sliders = new[] {
                Slider(t, "Rotation smoothing", 0, 100, S.RotationSmoothing, v => $"{v}", v => S.RotationSmoothing = v),
                Slider(t, "Responsiveness", 0, 100, S.Responsiveness, v => $"{v}", v => S.Responsiveness = v),
                Slider(t, "Position smoothing", 0, 100, S.PositionSmoothing, v => $"{v}", v => S.PositionSmoothing = v),
                Slider(t, "Max lag", 1, 30, (int)Math.Round(S.MaxDeviationDeg), v => $"{v}°", v => S.MaxDeviationDeg = v)
            };
            chk.CheckedChanged += (a, b) => { S.SmoothingEnabled = chk.Checked; foreach (var tb in sliders) tb.Enabled = chk.Checked; OnResetSmoothing?.Invoke(); };
            foreach (var tb in sliders) tb.Enabled = chk.Checked;
        }

        static void AddField(TableLayoutPanel table, string label, Control field)
        {
            int r = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, r);
            table.Controls.Add(field, 1, r);
            table.SetColumnSpan(field, 2);
        }

        public void SyncOutputSizeBoxes(int w, int h)
        {
            _refreshNudges();
            if (w >= _numW.Minimum && w <= _numW.Maximum) _numW.Value = w;
            if (h >= _numH.Minimum && h <= _numH.Maximum) _numH.Value = h;
        }

        // ---------------- layout helpers ----------------
        static GroupBox Group(FlowLayoutPanel parent, string title)
        {
            var g = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(520, 0), Padding = new Padding(8) };
            var t = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, Dock = DockStyle.None, Location = new Point(8, 22) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 270));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
            g.Controls.Add(t);
            parent.Controls.Add(g);
            return g;
        }

        static void AddFull(TableLayoutPanel t, Control c)
        {
            int r = t.RowCount++;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.Controls.Add(c, 0, r);
            t.SetColumnSpan(c, 3);
            c.Margin = new Padding(3, 3, 3, 3);
        }

        static TrackBar Slider(TableLayoutPanel t, string label, int min, int max, int value,
                               Func<int, string> fmt, Action<int> set)
        {
            int r = t.RowCount++;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            value = Math.Clamp(value, min, max);
            var lab = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) };
            var tb = new TrackBar { Minimum = min, Maximum = max, Value = value, TickStyle = TickStyle.None, Width = 260, AutoSize = false, Height = 30 };
            var val = new Label { Text = fmt(value), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) };
            tb.ValueChanged += (a, b) => { val.Text = fmt(tb.Value); set(tb.Value); };
            t.Controls.Add(lab, 0, r); t.Controls.Add(tb, 1, r); t.Controls.Add(val, 2, r);
            return tb;
        }
    }
}