using System;
using System.Drawing;
using System.Windows.Forms;

namespace CenterCapture
{
    public class ControlForm : Form
    {
        readonly Settings S;
        readonly OutputForm _out;
        public Action OnReacquireMirror;
        public Action OnResetSmoothing;
        internal Action<WindowTarget> OnCaptureChange;
        internal Func<float?> OnMeasureRoll;

        public readonly Label StatusLabel = new Label { AutoSize = true, MaximumSize = new Size(475, 0), UseMnemonic = false };
        public readonly Label ReadoutLabel = new Label { AutoSize = true, Font = new Font("Consolas", 9f) };
        readonly ComboBox _source = Choices("OpenVR compositor", "Application / game window");
        readonly ComboBox _windows = Choices();
        readonly Button _capture = new Button { Text = "Start", AutoSize = true };
        GroupBox _windowOptions, _view, _motion;
        Button _reacquire;
        CheckBox _chkBorderless, _chkVsync, _chkTop;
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
            Text = "VR Center Capture - Controls";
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
            BuildView(flow);
            BuildMotion(flow);
            SyncSource();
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
            AddFull(t, _reacquire);
            _source.SelectedIndex = S.WindowMode ? 1 : 0;
            _source.SelectionChangeCommitted += (a, b) =>
            {
                if (_source.SelectedIndex == 0 && S.WindowMode)
                {
                    if (MessageBox.Show(this, "The OpenVR mirror may show dashboards and overlays. Switch to the compositor?",
                        "Change source", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    { _source.SelectedIndex = 1; return; }
                }
                SetSource(_source.SelectedIndex == 1);
            };

            _windowOptions = Group(flow, "Window capture");
            t = (TableLayoutPanel)_windowOptions.Controls[0];
            var method = Choices("Modern (Windows Graphics Capture)", "Legacy (PrintWindow / BitBlt)");
            method.SelectedIndex = S.LegacyCapture ? 1 : 0;
            method.SelectionChangeCommitted += (a, b) =>
            {
                S.LegacyCapture = method.SelectedIndex == 1;
                if (_selection != null) OnCaptureChange?.Invoke(_selection);
            };
            AddField(t, "Method", method);
            _windows.Width = 380;
            _windows.DropDownWidth = 510;
            _windows.DropDown += (a, b) =>
            {
                if (_selection != null) StopWindow();
                _windows.Items.Clear();
                _windows.Items.AddRange(CenterCapture.WindowTarget.Enumerate().ToArray());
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
            AddFull(t, Note("Choose a window and click Start. Opening the list stops capture. Some applications can return black frames."));
            var zoom = Slider(t, "Zoom", 100, 400, S.WindowZoom, v => $"{v}%", v => S.WindowZoom = v);
            var x = new NumericUpDown { Minimum = -7680, Maximum = 7680, Value = S.WindowX, Width = 78 };
            var y = new NumericUpDown { Minimum = -4320, Maximum = 4320, Value = S.WindowY, Width = 78 };
            x.ValueChanged += (a, b) => S.WindowX = (int)x.Value;
            y.ValueChanged += (a, b) => S.WindowY = (int)y.Value;
            var reset = new Button { Text = "Reset", AutoSize = true };
            reset.Click += (a, b) => { zoom.Value = 100; x.Value = y.Value = 0; };
            AddField(t, "Frame X / Y (px)", Row(x, y, reset));
        }

        internal void SetSource(bool window)
        {
            S.WindowMode = window;
            _source.SelectedIndex = window ? 1 : 0;
            StopWindow();
            SyncSource();
        }

        void SyncSource()
        {
            _windowOptions.Visible = S.WindowMode;
            _view.Visible = _motion.Visible = _reacquire.Visible = !S.WindowMode;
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
                Caption = "VR Center Capture", Heading = "Window capture stopped",
                Text = message + "\n\nThe output is black. Switching to OpenVR may show dashboards and overlays.",
                Icon = TaskDialogIcon.Warning, AllowCancel = true,
                Buttons = { stay, choose, mirror }, DefaultButton = stay
            };
            var result = TaskDialog.ShowDialog(this, page);
            if (result == mirror) SetSource(false);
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
                if (S.EyeMixMode == EyeMixMode.CenterCamera) view.SelectedIndex = v == 100 ? 0 : S.SourceEye + 1;
            });
            int focusTick = (int)Math.Round(1000 * Math.Log(S.FocusDistance / 0.5) / Math.Log(200));
            float Focus(int v) => 0.5f * MathF.Pow(200f, v / 1000f);
            Slider(t, "Focus distance", 0, 1000, focusTick, v => $"{Focus(v):0.00} m",
                v => { S.FocusDistance = Focus(v); _refreshNudges(); });
            Slider(t, "Horizontal FOV", 50, 140, (int)Math.Round(S.OutputFovDeg), v => $"{v}°",
                v => { S.OutputFovDeg = v; _refreshNudges(); });
            var feather = Slider(t, "Seam feather", 0, 100, S.SeamFeather, v => $"{v}%", v => S.SeamFeather = v);
            AddFull(t, Note("100% centers the camera at the focus distance. 0% starts at the chosen eye. Narrow the FOV if black edges appear."));
            BuildNudges(t);
            void Sync()
            {
                bool single = S.EyeMixMode == EyeMixMode.CenterCamera;
                eye.Enabled = offset.Enabled = single;
                feather.Enabled = S.EyeMixMode == EyeMixMode.Stitch;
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

        void BuildNudges(TableLayoutPanel t)
        {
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
