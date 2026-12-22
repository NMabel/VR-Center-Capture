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
            "Assetto Corsa (CSP center camera)", "VR view (raw eyes)", "OpenVR compositor (with overlays)",
            "OpenXR headset view (D3D11)", "OpenXR centered view (D3D11)");
        readonly TabControl tabs = new StudioTabs() { Dock = DockStyle.Fill, Padding = new Point(18, 7) };
        readonly FlowLayoutPanel camera, output, advanced, diagnostics;
        readonly Label metrics = new() { AutoSize = true, ForeColor = Color.FromArgb(13, 99, 105) };
        readonly Label remote = Note("");
        readonly CheckBox overlay = new() { Text = "Show live statistics over OUTPUT", AutoSize = true };
        internal bool ShowOverlay => overlay.Checked;
        internal string Metrics { set { metrics.Text = value; } }
        internal string Details { set { details.Text = value; } }
        readonly Label details = Note("");
        readonly Label xrInfo = Note("");
        readonly TableLayoutPanel xrPanel;
        internal string XrInfo { set => xrInfo.Text = value; }
        bool acActive, depth, syncing;
        NumericUpDown width, height;
        double aspect;
        CheckBox borderless;
        ComboBox windows;
        Button capture;
        WindowTarget _selection;
        Action refreshNudges;
        static readonly Color Ink = StudioTheme.Surface;
        static readonly Color Sea = StudioTheme.Accent;

        static ComboBox Choices(params string[] items)
        {
            var c = new StudioCombo { DropDownStyle = ComboBoxStyle.DropDownList, Width = 312, DropDownWidth = 350 };
            c.Items.AddRange(items);
            return c;
        }
        static Button Btn(string text, Action click)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                Padding = new Padding(4, 2, 4, 2),
                Cursor = Cursors.Hand
            };
            b.Click += (_, _) => click();
            return b;
        }
        static CheckBox Toggle(string text, bool value, Action<bool> setter)
        {
            var c = new CheckBox { Text = text, AutoSize = true, Checked = value };
            c.CheckedChanged += (_, _) => setter(c.Checked);
            return c;
        }
        static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            row.Controls.AddRange(controls);
            return row;
        }
        static Label Note(string text) => new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(478, 0),
            UseMnemonic = false,
            ForeColor = StudioTheme.Muted
        };
        FlowLayoutPanel Page(string name)
        {
            var page = new TabPage(name) { AutoScroll = true, BackColor = StudioTheme.Canvas };
            var flow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.TopDown,
                Padding = new Padding(10)
            };
            page.Controls.Add(flow);
            tabs.TabPages.Add(page);
            return flow;
        }
        static TableLayoutPanel Section(FlowLayoutPanel flow, string title)
        {
            var t = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = StudioTheme.Surface,
                Padding = new Padding(12),
                Margin = new Padding(3, 3, 3, 9),
                ColumnCount = 3
            };
            foreach (var n in new[] { 152, 270, 74 }) t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, n));
            AddFull(t, new Label { Text = title, AutoSize = true, Font = new Font("Segoe UI Semibold", 11), ForeColor = Sea });
            flow.Controls.Add(t);
            return t;
        }

        public ControlForm(Settings s, OutputForm outputForm)
        {
            S = s; _out = outputForm;
            Text = "VR Mirror Tools   /   0.5.2";
            Font = new Font("Segoe UI", 9.5f);
            ForeColor = StudioTheme.Text;
            BackColor = StudioTheme.Canvas;
            HandleCreated += (_, _) => StudioTheme.Caption(Handle);
            AutoScaleMode = AutoScaleMode.Dpi;
            MinimumSize = new Size(590, 450);
            var area = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(594, Math.Min(850, area.Height - 90));
            StartPosition = FormStartPosition.Manual;
            Location = new Point(Math.Max(area.Left, area.Right - Width - 35), area.Top + 28);
            var header = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.TopDown,
                Padding = new Padding(16, 10, 12, 12),
                BackColor = Ink,
                ForeColor = Color.White
            };
            var title = new Label { Text = "VR Mirror Tools", Font = new Font("Segoe UI Semibold", 14), AutoSize = true, Width = 170 };
            _source.SelectedIndex = (int)S.Source;
            _source.Width = 318;
            _source.SelectionChangeCommitted += (_, _) =>
            {
                var selected = (CaptureSource)_source.SelectedIndex;
                if ((selected == CaptureSource.Compositor || selected == CaptureSource.Auto && !S.RawEyeHookMode)
                    && MessageBox.Show(this, "The compositor may show private dashboards and notifications. Continue?",
                        "Change capture", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                { _source.SelectedIndex = (int)S.Source; return; }
                SetSource(selected);
            };
            header.Controls.Add(Row(title, _source));
            header.Controls.Add(StatusLabel);
            metrics.ForeColor = Color.FromArgb(144, 226, 221);
            header.Controls.Add(metrics);
            Controls.Add(tabs); Controls.Add(header);
            camera = Page("Camera"); output = Page("Output"); advanced = Page("Advanced"); diagnostics = Page("Diagnostics");
            ReadoutLabel.Font = new Font("Consolas", 8.5f);
            xrPanel = Section(diagnostics, "OpenXR capture");
            AddFull(xrPanel, xrInfo);
            AddFull(xrPanel, Btn("Save capture report…", SaveXrReport));
            var info = Section(diagnostics, "Live statistics");
            AddFull(info, details); AddFull(info, ReadoutLabel); AddFull(info, overlay);
            AddFull(info, Note("The overlay can appear in recordings. GPU time measures VMT drawing only."));
            AddFull(info, Btn("Reconnect capture", () =>
            {
                if (S.WindowMode) { if (_selection != null) OnCaptureChange?.Invoke(_selection); else tabs.SelectedIndex = 0; }
                else OnReacquireMirror?.Invoke();
            }));
            _out.BorderlessChanged += v => { S.Borderless = v; if (borderless != null) borderless.Checked = v; };
            aspect = (double)S.OutputWidth / S.OutputHeight;
            _out.LockAspect = S.LockAspect;
            StudioTheme.Apply(diagnostics);
            BuildOutput();
            Rebuild();
            _out.TopMost = S.OutputTopMost;
        }

        internal void SetSource(CaptureSource selected)
        {
            if (S.Source == selected) return;
            S.SwitchCamera(selected);
            xrInfo.Text = "";
            S.ForceXrFallback = false;
            S.XrView = XrPreview.Color;
            _source.SelectedIndex = (int)selected;
            StopWindow();
            acActive = depth = false;
            StatusLabel.Text = "Connecting…";
            ReadoutLabel.Text = details.Text = metrics.Text = "";
            Rebuild();
        }

        internal void SyncCamera(bool active, string error, bool acknowledged, bool gameDepth = false)
        {
            if (acActive != active || depth != gameDepth)
            {
                acActive = active; depth = gameDepth;
                Rebuild();
            }
            remote.Text = error != null ? "Control unavailable · " + error :
                !active ? "Waiting for VMT_Camera. Check Python Apps in Content Manager." :
                acknowledged ? "Camera settings applied" : "Waiting for camera settings. Check the Lua app version and render size.";
        }

        static void Clear(FlowLayoutPanel panel)
        {
            while (panel.Controls.Count > 0) panel.Controls[0].Dispose();
        }
        void Rebuild()
        {
            xrPanel.Visible = S.IsOpenXr;
            if (S.IsOpenXr)
            {
                S.EyeMixMode = EyeMixMode.CenterCamera;
                S.CenterOffset = S.Source == CaptureSource.OpenXrCenter ? 100 : 0;
            }
            camera.SuspendLayout(); advanced.SuspendLayout();
            remote.Parent = null;
            Clear(camera); Clear(advanced);
            refreshNudges = null;
            bool ac = acActive || S.Source == CaptureSource.AssettoCorsa;
            if (S.WindowMode) BuildWindow();
            else
            {
                if (ac) BuildAc(); else BuildView();
                var t = Section(camera, "Camera profiles");
                AddFull(t, Row(Btn("Gameplay", () => Preset(1)), Btn("Streaming", () => Preset(0)), Btn("Cinematic", () => Preset(2))));
                AddFull(t, Row(Btn("Save profile…", () => Profile(true)), Btn("Load profile…", () => Profile(false)),
                    Btn("Reset camera", () => { S.ApplyCamera(new Settings().Snapshot()); Changed(); })));
                AddFull(t, Note("Changes are remembered for this source. Loading a profile replaces its camera settings."));
                if (ac) AddFull(Section(advanced, "Assetto Corsa"), Note("The game controls head tracking. Shadow and exposure options are in the VMT Center Camera sidebar."));
            }
            if (S.Source == CaptureSource.Auto) BuildGameDepth(advanced);
            StudioTheme.Apply(camera);
            StudioTheme.Apply(advanced);
            camera.ResumeLayout(true); advanced.ResumeLayout(true);
        }
        void Changed()
        {
            OnResetSmoothing?.Invoke();
            Rebuild();
        }
        void Preset(int index)
        {
            S.Preset(index, acActive || S.Source == CaptureSource.AssettoCorsa);
            Changed();
        }
        void Profile(bool save)
        {
            using FileDialog d = save ? new SaveFileDialog { FileName = "VMT-" + S.Source + ".json" } : new OpenFileDialog();
            d.Filter = "VMT camera profile (*.json)|*.json";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                if (save) System.IO.File.WriteAllText(d.FileName, S.ExportCamera());
                else { S.ImportCamera(System.IO.File.ReadAllText(d.FileName)); Changed(); }
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Camera profile"); }
        }
        void SaveXrReport()
        {
            using var dialog = new SaveFileDialog { Filter="Text report|*.txt", FileName=$"VMT-XR-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
            string report = string.Join(Environment.NewLine, new[] {
                $"VMT {typeof(ControlForm).Assembly.GetName().Version} · {DateTimeOffset.Now:O}",
                S.Source.ToString(), StatusLabel.Text, xrInfo.Text, details.Text, metrics.Text, ReadoutLabel.Text,
                $"Output {_out.ClientSize.Width}×{_out.ClientSize.Height} · cap {S.OutputFpsCap} · FOV {S.OutputFovDeg}°",
                $"Require depth {S.RequireXrDepth} · Force fallback {S.ForceXrFallback} · Preview {S.XrView}",
                "GPU timing covers VMT drawing only." });
            if (dialog.ShowDialog(this)!=DialogResult.OK) return;
            try { System.IO.File.WriteAllText(dialog.FileName,report); }
            catch (Exception ex) { MessageBox.Show(this,ex.Message,"Capture report"); }
        }

        void BuildXr(TableLayoutPanel t)
        {
            AddFull(t, Row(Btn("Launch OpenXR game…", () => OpenXrLauncher.Run(new[] { "--launch-openxr" })),
                Btn("Steam launcher…", () => SteamLauncher.ShowFor(this,S))));
            if (S.Source == CaptureSource.OpenXrEyes) return;
            var preview = Choices("Color", "Depth map", "Wireframe · 10 cm grid");
            preview.SelectedIndex = (int)S.XrView;
            AddField(t, "OUTPUT view", preview);
            var required = Toggle("Require depth", S.RequireXrDepth, value => S.RequireXrDepth=value);
            var force = Toggle("Force fallback", S.ForceXrFallback, value => S.ForceXrFallback=value);
            var hint = Note("");
            void Sync()
            {
                S.XrView=(XrPreview)preview.SelectedIndex;
                force.Enabled=!required.Checked && S.XrView==XrPreview.Color;
                if (!force.Enabled) force.Checked=false;
                hint.Text = S.XrView==XrPreview.Depth ? "White at 10 cm, black at 100 m. Magenta marks missing pixels." :
                    S.XrView==XrPreview.Wireframe ? "Projected depth grid. Magenta marks missing pixels." :
                    required.Checked ? "OUTPUT stays black until both eyes supply depth." :
                    force.Checked ? "Using the fallback eye even if depth is available." :
                    "Uses the fallback eye when either eye lacks depth.";
            }
            required.CheckedChanged += (_,_) => Sync();
            force.CheckedChanged += (_,_) => Sync();
            preview.SelectionChangeCommitted += (_,_) => Sync();
            AddFull(t, Row(required,force));
            AddFull(t,hint);
            Sync();
        }

        void BuildView()
        {
            var t = Section(camera, depth ? "Centered camera · game depth" : "Framing");
            bool stereo = S.EyeMixMode != EyeMixMode.CenterCamera;
            var view = depth ? null : Choices("Centered", "Left eye", "Right eye");
            var alignment = Note("");
            void Describe() => alignment.Text = $"Reprojecting the {(S.SourceEye == 0 ? "left" : "right")} eye · {S.CenterOffset}% toward center";
            if (S.IsOpenXr)
            {
                BuildXr(t);
                if (!depth)
                {
                    var preferred = Choices("Left eye","Right eye");
                    preferred.SelectedIndex = S.SourceEye;
                    preferred.SelectionChangeCommitted += (_,_) => { S.SourceEye = preferred.SelectedIndex; Changed(); };
                    AddField(t, S.CenterOffset == 0 ? "Eye" : "Fallback eye", preferred);
                }
            }
            else if (!depth)
            {
                view.SelectedIndex = stereo ? -1 : S.CenterOffset > 0 ? 0 : S.SourceEye + 1;
                if (stereo) AddFull(t, Note("Experimental stereo mode active. Select a view to return to one eye."));
                AddField(t, "View", view);
                view.SelectionChangeCommitted += (_, _) =>
                {
                    S.EyeMixMode = EyeMixMode.CenterCamera;
                    S.CenterOffset = view.SelectedIndex == 0 ? 100 : 0;
                    if (view.SelectedIndex > 0) S.SourceEye = view.SelectedIndex - 1;
                    Changed();
                };
                if (!stereo) { Describe(); AddFull(t, alignment); }
            }
            Slider(t, "Horizontal FOV", 50, 140, (int)S.OutputFovDeg, v => $"{v}°", v => { S.OutputFovDeg = v; refreshNudges?.Invoke(); });
            if (!depth && !stereo) AddFull(t, Toggle("Reduce black edges with adaptive crop", S.ProtectEdges, v => S.ProtectEdges = v));
            var motion = Section(camera, "Stabilization");
            var mode = Choices("Off", "Light", "Balanced", "Cinematic", "Custom");
            mode.SelectedIndex = S.Stabilization();
            AddField(motion, "Motion", mode);
            var custom = Section(camera, "Custom smoothing");
            custom.Visible = mode.SelectedIndex == 4;
            mode.SelectionChangeCommitted += (_, _) =>
            {
                S.Stabilize(mode.SelectedIndex);
                custom.Visible = mode.SelectedIndex == 4;
                OnResetSmoothing?.Invoke();
            };
            Slider(motion, "Horizon lock", 0, 100, S.HorizonLock, v => $"{v}%", v => S.HorizonLock = v);
            var trim = new Label { Text = $"{S.LevelTrimDeg:0.0}°", AutoSize = true, Anchor = AnchorStyles.Left };
            void SetTrim(float v) { S.LevelTrimDeg = v; trim.Text = $"{v:0.0}°"; }
            AddFull(motion, Row(Btn("Calibrate horizon", () =>
            {
                if (OnMeasureRoll?.Invoke() is float v) SetTrim(v);
                else MessageBox.Show(this, "Look forward with headset tracking active.");
            }), Btn("Clear tilt", () => SetTrim(0)), Btn("Reset motion", () =>
            {
                S.Stabilize(2); S.HorizonLock = 0; S.LevelTrimDeg = 0; Changed();
            }), trim));
            Slider(custom, "Rotation", 0, 100, S.RotationSmoothing, v => v.ToString(), v => S.RotationSmoothing = v);
            Slider(custom, "Position", 0, 100, S.PositionSmoothing, v => v.ToString(), v => S.PositionSmoothing = v);
            Slider(custom, "Responsiveness", 0, 100, S.Responsiveness, v => v.ToString(), v => S.Responsiveness = v);
            Slider(custom, "Max lag", 1, 30, (int)S.MaxDeviationDeg, v => $"{v}°", v => S.MaxDeviationDeg = v);
            AddFull(custom, Btn("Reset filter", () => OnResetSmoothing?.Invoke()));

            if (!depth)
            {
                var a = Section(advanced, "Eye alignment");
                if (!S.IsOpenXr)
                {
                    var mix = Choices("One eye", "Stitch · experimental", "Blend 50/50 · experimental");
                    mix.SelectedIndex = stereo ? S.EyeMixMode + 1 : 0;
                    AddField(a, "Projection", mix);
                    mix.SelectionChangeCommitted += (_, _) =>
                    {
                        S.EyeMixMode = mix.SelectedIndex == 0 ? EyeMixMode.CenterCamera : mix.SelectedIndex - 1;
                        Changed();
                    };
                    if (!stereo)
                    {
                        var eye = Choices("Left", "Right");
                        eye.SelectedIndex = S.SourceEye;
                        eye.SelectionChangeCommitted += (_, _) => { S.SourceEye = eye.SelectedIndex; Changed(); };
                        AddField(a, "Preferred eye", eye);
                        var shift = Slider(a, "Center offset", 0, 100, S.CenterOffset, v => $"{v}%", v => S.CenterOffset = v);
                        shift.ValueChanged += (_, _) =>
                        {
                            Describe();
                            view.SelectedIndex = S.CenterOffset == 0 ? S.SourceEye + 1 : 0;
                        };

                    }
                    if (S.EyeMixMode == EyeMixMode.Stitch)
                        Slider(a, "Seam feather", 0, 100, S.SeamFeather, v => $"{v}%", v => S.SeamFeather = v);
                }
                float Focus(int v) => 0.5f * MathF.Pow(200, v / 1000f);
                Slider(a, "Focus distance", 0, 1000, (int)Math.Round(1000 * Math.Log(S.FocusDistance / 0.5) / Math.Log(200)),
                    v => $"{Focus(v):0.0} m", v => { S.FocusDistance = Focus(v); refreshNudges?.Invoke(); });
            }
            var rig = Section(advanced, "Camera position and aim");
            NumericUpDown Number(float value, float limit, Action<float> set)
            {
                var n = new NumericUpDown
                {
                    Minimum = -(decimal)limit,
                    Maximum = (decimal)limit,
                    DecimalPlaces = 1,
                    Width = 99,
                    Value = (decimal)Math.Clamp(value, -limit, limit)
                };
                n.ValueChanged += (_, _) => set((float)n.Value);
                return n;
            }
            if (!depth)
            {
                bool updating = false;
                void SetPixel(float v, bool x)
                {
                    if (updating) return;
                    float mm = Math.Clamp(v / CameraMath.PixelsPerMm(S), -250, 250);
                    if (x) S.CenterNudgeXmm = mm; else S.CenterNudgeYmm = mm;
                    refreshNudges();
                }
                var x = Number(0, 100000, v => SetPixel(v, true));
                var y = Number(0, 100000, v => SetPixel(v, false));
                refreshNudges = () =>
                {
                    updating = true;
                    float f = CameraMath.PixelsPerMm(S);
                    x.Value = (decimal)(S.CenterNudgeXmm * f); y.Value = (decimal)(S.CenterNudgeYmm * f);
                    updating = false;
                };
                refreshNudges();
                AddField(rig, "Frame X / Y (px)", Row(x, y));
            }
            AddField(rig, "X / Y / Z (mm)", Row(
                Number(S.CameraOffsetXmm, S.CameraLimitXmm, v => S.CameraOffsetXmm = v),
                Number(S.CameraOffsetYmm, S.CameraLimitYmm, v => S.CameraOffsetYmm = v),
                Number(S.CameraOffsetZmm, S.CameraLimitZmm, v => S.CameraOffsetZmm = v)));
            AddField(rig, "Yaw / pitch / roll (°)", Row(
                Number(S.CameraOffsetYawDeg, S.CameraLimitYawDeg, v => S.CameraOffsetYawDeg = v),
                Number(S.CameraOffsetPitchDeg, S.CameraLimitPitchDeg, v => S.CameraOffsetPitchDeg = v),
                Number(S.CameraOffsetRollDeg, S.CameraLimitRollDeg, v => S.CameraOffsetRollDeg = v)));
            AddFull(rig, Btn("Reset framing", () =>
            {
                S.CameraOffsetXmm = S.CameraOffsetYmm = S.CameraOffsetZmm = 0;
                S.CameraOffsetYawDeg = S.CameraOffsetPitchDeg = S.CameraOffsetRollDeg = 0;
                S.LeftXmm = S.LeftYmm = S.RightXmm = S.RightYmm = S.BothXmm = S.BothYmm = 0;
                S.OutputFovDeg = 95; S.FocusDistance = 2.5f; S.CenterOffset = 100; Changed();
            }));
        }

        void BuildOutput()
        {
            var t = Section(output, "Output window");
            width = new NumericUpDown { Minimum = 320, Maximum = 7680, Value = S.OutputWidth, Width = 90 };
            height = new NumericUpDown { Minimum = 240, Maximum = 4320, Value = S.OutputHeight, Width = 90 };
            void Link(bool horizontal)
            {
                if (syncing || !S.LockAspect) return;
                syncing = true;
                var other = horizontal ? height : width;
                other.Value = Math.Clamp((decimal)Math.Round(horizontal ? (double)width.Value / aspect : (double)height.Value * aspect),
                    other.Minimum, other.Maximum);
                syncing = false;
            }
            width.ValueChanged += (_, _) => Link(true);
            height.ValueChanged += (_, _) => Link(false);
            void Apply(int w, int h)
            {
                _out.ClientSize = new Size(w, h);
                SyncOutputSizeBoxes(_out.ClientSize.Width, _out.ClientSize.Height);
            }
            AddField(t, "Width × height", Row(width, height, Btn("Apply", () => Apply((int)width.Value, (int)height.Value))));
            AddFull(t, Toggle("Lock aspect ratio", S.LockAspect, v =>
            {
                _out.LockAspect = S.LockAspect = v; aspect = (double)width.Value / (double)height.Value;
            }));
            AddFull(t, Row(Btn("720p", () => Apply(1280, 720)), Btn("1080p", () => Apply(1920, 1080)),
                Btn("1440p", () => Apply(2560, 1440)), Btn("4K", () => Apply(3840, 2160)), Btn("Square", () => Apply(1440, 1440)),
                Btn("21:9", () => Apply(2560, 1080))));
            Slider(t, "Output FPS cap", 15, 144, S.OutputFpsCap, v => v.ToString(), v => S.OutputFpsCap = v);
            borderless = Toggle("Borderless", S.Borderless, v => _out.Borderless = v);
            AddFull(t, Row(borderless, Toggle("Always on top", S.OutputTopMost, v => _out.TopMost = S.OutputTopMost = v),
                Toggle("VSync", S.VSync, v => S.VSync = v)));
            AddFull(t, Btn("Reset output", () =>
            {
                _out.LockAspect = S.LockAspect = S.OutputTopMost = S.Borderless = false; S.OutputFpsCap = 60; S.VSync = true;
                _out.TopMost = _out.Borderless = false; Apply(1920, 1080);
                Clear(output); BuildOutput();
            }));
            BuildCullingMask(output);
            StudioTheme.Apply(output);
        }
        public void SyncOutputSizeBoxes(int w, int h)
        {
            refreshNudges?.Invoke();
            if (width == null || h <= 0) return;
            syncing = true;
            width.Value = Math.Clamp(w, 320, 7680); height.Value = Math.Clamp(h, 240, 4320);
            aspect = (double)w / h;
            syncing = false;
        }

        void BuildAc()
        {
            var ac = Section(camera, "Assetto Corsa · spectator camera");
            AddFull(ac, remote);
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
        }
        void BuildWindow()
        {
            windows = Choices(); capture = new Button { AutoSize = true, Text = "Start" };
            var t = Section(camera, "Window capture");
            windows.Width = 380;
            windows.DropDownWidth = 510;
            windows.DropDown += (a, b) =>
            {
                if (_selection != null) StopWindow();
                windows.Items.Clear();
                windows.Items.AddRange(VRMirrorTools.WindowTarget.Enumerate().ToArray());
            };
            windows.SelectedIndexChanged += (a, b) =>
            {
                if (_selection != null && windows.SelectedItem != _selection)
                {
                    _selection = null;
                    OnCaptureChange?.Invoke(null);
                }
                capture.Text = _selection == null ? "Start" : "Stop";
                capture.Enabled = windows.SelectedItem != null;
            };
            capture.Click += (a, b) =>
            {
                if (_selection != null) { StopWindow(); return; }
                if (windows.SelectedItem is not WindowTarget target) return;
                _selection = target;
                capture.Text = "Stop";
                OnCaptureChange?.Invoke(_selection);
            };
            capture.Enabled = false;
            AddFull(t, Row(windows, capture));
            AddFull(t, Note("Opening the list stops capture. Select a window, then choose Start."));
            var zoom = Slider(t, "Zoom", 100, 400, S.WindowZoom, v => $"{v}%", v => S.WindowZoom = v);
            var x = new NumericUpDown { Minimum = -7680, Maximum = 7680, Value = S.WindowX, Width = 78 };
            var y = new NumericUpDown { Minimum = -4320, Maximum = 4320, Value = S.WindowY, Width = 78 };
            x.ValueChanged += (a, b) => S.WindowX = (int)x.Value;
            y.ValueChanged += (a, b) => S.WindowY = (int)y.Value;
            var reset = new Button { Text = "Reset", AutoSize = true };
            reset.Click += (a, b) => { zoom.Value = 100; x.Value = y.Value = 0; };
            AddField(t, "Frame X / Y (px)", Row(x, y, reset));
        }

        void StopWindow()
        {
            ClearSelection();
            OnCaptureChange?.Invoke(null);
        }

        internal void ClearSelection()
        {
            if (windows == null || windows.IsDisposed) return;
            _selection = null;
            windows.Items.Clear();
            capture.Text = "Start";
            capture.Enabled = false;
        }

        internal void ShowCaptureError(string message)
        {
            var stay = new TaskDialogButton("Stay black");
            var choose = new TaskDialogButton("Choose window");
            var mirror = new TaskDialogButton("Use OpenVR");
            var page = new TaskDialogPage
            {
                Caption = "VR Mirror Tools",
                Heading = "Window capture stopped",
                Text = message + "\n\nThe output is black. Switching to OpenVR may show dashboards and overlays.",
                Icon = TaskDialogIcon.Warning,
                AllowCancel = true,
                Buttons = { stay, choose, mirror },
                DefaultButton = stay
            };
            var result = TaskDialog.ShowDialog(this, page);
            if (result == mirror) SetSource(CaptureSource.Compositor);
            else if (result == choose) { windows.Focus(); windows.DroppedDown = true; }
        }


        void BuildGameDepth(FlowLayoutPanel flow)
        {
            var t = Section(flow, "Auto · fallback sources");
            AddFull(t, Toggle("Use raw eyes for VR fallback", S.RawEyeHookMode, v => { S.RawEyeHookMode = v; OnReacquireMirror?.Invoke(); }));
            AddFull(t, Note("Turning off raw eyes can expose SteamVR overlays. Game attachment uses a native hook."));
            var near = new NumericUpDown
            {
                Width = 110,
                DecimalPlaces = 3,
                Increment = 0.01m,
                Minimum = 0,
                Maximum = 1000,
                Value = Math.Clamp((decimal)S.GameNearZ, 0, 1000)
            };
            var far = new NumericUpDown
            {
                Width = 130,
                DecimalPlaces = 1,
                Increment = 10m,
                Minimum = 0,
                Maximum = 10000000,
                Value = Math.Clamp((decimal)S.GameFarZ, 0, 10000000)
            };
            near.ValueChanged += (a, b) => S.GameNearZ = near.Value == 0 ? 0f : (float)near.Value;
            far.ValueChanged += (a, b) => S.GameFarZ = far.Value == 0 ? 0f : (float)far.Value;
            var _chkGameAuto = new CheckBox
            {
                Text = "Auto-attach hook to the VR game (also after restarts)",
                AutoSize = true,
                Checked = S.GameAutoAttach
            };
            _chkGameAuto.CheckedChanged += (a, b) => S.GameAutoAttach = _chkGameAuto.Checked;
            var _txtGameProcess = new TextBox { Width = 150, Text = S.GameProcessName ?? "" };
            _txtGameProcess.TextChanged += (a, b) =>
            {
                S.GameProcessName = (_txtGameProcess.Text ?? "").Trim();
                if (S.GameProcessName.Length > 128) S.GameProcessName = S.GameProcessName.Substring(0, 128);
            };
            var _attachGame = new Button { Text = "Attach game hook", AutoSize = true };
            _attachGame.Click += (a, b) => OnAttachGameHook?.Invoke();
            if (depth)
            {
                AddField(t, "Near Z (0 = auto)", near);
                AddField(t, "Far Z (0 = auto)", far);
                AddFull(t, Btn("Reset depth", () => near.Value = far.Value = 0));
            }
            else { near.Dispose(); far.Dispose(); }
            AddFull(t, _chkGameAuto);
            _attachGame.Enabled = !acActive;
            AddField(t, "Game process", Row(_txtGameProcess, _attachGame));
        }
        void BuildCullingMask(FlowLayoutPanel flow)
        {
            var t = Section(flow, "Output mask");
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
            AddFull(t, Btn("Reset mask", () => { S.MaskEnabled = S.MaskFill = false; S.MaskShape = 0; S.MaskSizePercent = 100; Clear(output); BuildOutput(); }));
            Sync();
        }

        static void AddField(TableLayoutPanel table, string label, Control field)
        {
            int r = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, r);
            table.Controls.Add(field, 1, r);
            table.SetColumnSpan(field, 2);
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
            var tb = new StudioSlider { Minimum = min, Maximum = max, Value = value, TickStyle = TickStyle.None, Width = 260, AutoSize = false, Height = 30 };
            var val = new Label { Text = fmt(value), ForeColor = StudioTheme.Accent, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) };
            tb.ValueChanged += (a, b) => { val.Text = fmt(tb.Value); set(tb.Value); };
            t.Controls.Add(lab, 0, r); t.Controls.Add(tb, 1, r); t.Controls.Add(val, 2, r);
            return tb;
        }
    }
}
