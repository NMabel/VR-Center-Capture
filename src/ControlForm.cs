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

        public readonly Label StatusLabel = new Label { AutoSize = true, MaximumSize = new Size(422, 0), Margin=new Padding(0,6,0,3), UseMnemonic = false };
        public readonly Label ReadoutLabel = new Label { AutoSize = true, Font = new Font("Consolas", 9f) };
        readonly ComboBox _source = Choices("Auto · game or VR", "Window capture",
            "Assetto Corsa · CSP", "SteamVR · raw eyes", "SteamVR · compositor",
            "OpenXR · headset", "OpenXR · centered", "Unreal · third camera");
        readonly StudioTabs tabs = new() { Dock = DockStyle.Fill };
        readonly Label state = new() { AutoSize=true, Padding=new Padding(9,4,9,4),
            Font=new Font("Segoe UI Semibold",9), Margin=new Padding(0,3,8,3) };
        readonly Button action;
        readonly TabPage tuning;
        readonly Button labButton;
        readonly Label labHint;
        CheckBox directOption, hudOption;
        string lastState;
        readonly FlowLayoutPanel camera, output, advanced, diagnostics;
        readonly Label metrics = new() { AutoSize = true, ForeColor = Color.FromArgb(13, 99, 105) };
        readonly Label remote = Note("");
        readonly CheckBox overlay = new() { Text = "Show live statistics over OUTPUT", AutoSize = true };
        internal bool ShowOverlay => overlay.Checked;
        internal string Metrics { set { metrics.Text = value; } }
        internal string Details { set { details.Text = value; } }
        readonly Label details = Note("");
        internal Action OnLab;
        internal readonly Label LabStatus=Note("");
        readonly Label xrInfo = Note("");
        readonly TableLayoutPanel xrPanel;
        internal string XrInfo { set => xrInfo.Text = value; }
        bool acActive, depth, syncing;
        NumericUpDown width, height;
        double aspect;
        CheckBox borderless;
        ComboBox windows;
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
            Text = $"VR Mirror Tools   /   {typeof(ControlForm).Assembly.GetName().Version.ToString(3)}";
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
                Padding = new Padding(20, 14, 12, 12),
                BackColor = Ink,
                ForeColor = Color.White
            };
            _source.SelectedIndex = (int)S.Source;
            _source.Width = _source.DropDownWidth = 332;
            _source.AccessibleName="Capture source";
            _source.Font=new Font("Segoe UI Semibold",11);
            _source.Margin=new Padding(0,3,12,6);
            action=Btn("",SourceAction);
            action.Name="SourceAction";
            action.AutoSize=false;
            action.Size=new Size(182,35);
            action.Margin=new Padding(0,2,0,6);
            action.Font=new Font("Segoe UI Semibold",10);
            action.FlatAppearance.BorderSize=0;
            action.FlatAppearance.MouseOverBackColor=Color.FromArgb(145,239,221);
            action.FlatAppearance.MouseDownBackColor=Color.FromArgb(72,190,171);
            action.BackColor=Sea;
            action.ForeColor=StudioTheme.Canvas;
            _source.SelectionChangeCommitted += (_, _) =>
            {
                var selected = (CaptureSource)_source.SelectedIndex;
                if ((selected == CaptureSource.Compositor || selected == CaptureSource.Auto && !S.RawEyeHookMode)
                    && MessageBox.Show(this, "The compositor may show private dashboards and notifications. Continue?",
                        "Change capture", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                { _source.SelectedIndex = (int)S.Source; return; }
                SetSource(selected);
            };
            header.Controls.Add(new Label {Text="CAPTURE SOURCE", AutoSize=true, ForeColor=StudioTheme.Muted,
                Font=new Font("Segoe UI Semibold",8.5f),Margin=Padding.Empty});
            header.Controls.Add(Row(_source,action));
            header.Controls.Add(Row(state,StatusLabel));
            metrics.ForeColor=StudioTheme.Muted;
            metrics.Margin=new Padding(0,4,0,0);
            header.Controls.Add(metrics);
            Controls.Add(tabs); Controls.Add(header);
            camera = Page("Camera"); output = Page("Output"); advanced = Page("Advanced"); diagnostics = Page("Diagnostics");
            tuning=tabs.TabPages[2];
            Disposed+=(_,_)=>{ if(!tuning.IsDisposed)tuning.Dispose(); };
            ReadoutLabel.Font = new Font("Consolas", 8.5f);
            xrPanel = Section(diagnostics, "OpenXR capture");
            labButton=Btn("Save reconstruction sample",()=>OnLab?.Invoke());
            AddFull(xrPanel,labButton);
            AddFull(xrPanel,labHint=Note("Centered Color with stereo depth only. Saves one frame and pose in Pictures. A brief GPU or memory spike is possible."));
            AddFull(xrPanel,LabStatus);
            AddFull(xrPanel, xrInfo);
            AddFull(xrPanel, Btn("Save capture report…", SaveXrReport));
            var info = Section(diagnostics, "Live statistics");
            AddFull(info, details); AddFull(info, ReadoutLabel); AddFull(info, overlay);
            AddFull(info, Note("The overlay can appear in recordings. GPU time measures VMT drawing only."));
            _out.BorderlessChanged += v => { S.Borderless = v; if (borderless != null) borderless.Checked = v; };
            aspect = (double)S.OutputWidth / S.OutputHeight;
            _out.LockAspect = S.LockAspect;
            StudioTheme.Apply(diagnostics);
            BuildOutput();
            Rebuild();
            _out.TopMost = S.OutputTopMost;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if(keyData==(Keys.Alt|Keys.S))
            {
                _source.Focus();
                _source.DroppedDown=true;
                return true;
            }
            int page=(int)(keyData & Keys.KeyCode)-(int)Keys.D1;
            if((keyData & Keys.Modifiers)==Keys.Alt && page>=0 && page<tabs.TabCount)
            {
                tabs.SelectedIndex=page;
                return true;
            }
            return base.ProcessCmdKey(ref msg,keyData);
        }

        void SourceAction()
        {
            if(S.Source==CaptureSource.Unreal) ConnectUnreal();
            else if(S.WindowMode)
            {
                if(_selection!=null)StopWindow();
                else if(windows.SelectedItem is WindowTarget target)
                {
                    _selection=target;
                    UpdateAction();
                    OnCaptureChange?.Invoke(target);
                }
                else { tabs.SelectedIndex=0; windows.Focus(); windows.DroppedDown=true; }
            }
            else
            {
                if(S.IsOpenXr) S.CapturePaused=false;
                OnReacquireMirror?.Invoke();
                Rebuild();
                SetState("Connecting");
            }
        }

        internal void SetState(string value)
        {
            if(lastState==value)return;
            lastState=value;
            state.Text=value.ToUpperInvariant();
            state.BackColor=value switch {
                "Live"=>StudioTheme.Selected,
                "Error"=>Color.FromArgb(95,42,53),
                "Paused" or "Waiting"=>Color.FromArgb(80,61,32),
                _=>StudioTheme.Field
            };
            state.ForeColor=value switch {
                "Live"=>Sea,
                "Error"=>Color.FromArgb(255,173,180),
                "Paused" or "Waiting"=>Color.FromArgb(255,213,138),
                _=>StudioTheme.Text
            };
        }

        void UpdateAction()
        {
            bool connected=_selection!=null;
            action.Text=S.Source==CaptureSource.Unreal ? (connected?"Disconnect":"Connect to Unreal Game")
                : S.WindowMode ? (connected?"Stop capture":windows?.SelectedItem!=null?"Start capture":"Choose window")
                : S.IsOpenXr && S.CapturePaused ? "Resume capture" : "Reconnect";
            if(directOption!=null && !directOption.IsDisposed)
                directOption.Enabled=hudOption.Enabled=!connected;
        }

        internal void SetSource(CaptureSource selected)
        {
            if (S.Source == selected) return;
            S.SwitchCamera(selected);
            xrInfo.Text = "";
            S.XrManualDepth = false;
            S.ForceXrFallback = false;
            S.XrView = XrPreview.Color;
            _source.SelectedIndex = (int)selected;
            StopWindow();
            ConnectionMessage=null;
            acActive = depth = false;
            Clear(output); BuildOutput();
            tabs.SelectedIndex=0;
            StatusLabel.Text = "";
            ReadoutLabel.Text = details.Text = metrics.Text = "";
            Rebuild();
        }

        internal void SyncCamera(bool active, string error, bool acknowledged, bool gameDepth = false)
        {
            if (acActive != active || depth != gameDepth)
            {
                bool switchFov=acActive!=active && S.Source==CaptureSource.Auto;
                acActive = active; depth = gameDepth;
                if(switchFov) { Clear(output); BuildOutput(); }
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
            labButton.Visible=labHint.Visible=LabStatus.Visible=S.Source==CaptureSource.OpenXrCenter;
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
            if (S.Source==CaptureSource.Unreal) {
                var live=Section(camera,"Unreal camera");
                AddFull(live,Note("Start a game with the VMT probe, then click Connect to Unreal Game. Use Output to adjust FOV, scale and FPS while streaming."));
                var direct=directOption=new CheckBox {AutoSize=true,Checked=UnrealDirectMode,Text="Direct GPU sharing · D3D11 bridge"};
                direct.CheckedChanged+=(_,_)=>UnrealDirectMode=direct.Checked;
                AddFull(live,direct);
                var hud=hudOption=new CheckBox {AutoSize=true,Checked=UnrealHud,Text="Include owner-only HUD · offline only"};
                hud.CheckedChanged+=(_,_)=>UnrealHud=hud.Checked;
                AddFull(live,hud);
                AddFull(live,Note("Choose before connecting. Turning off direct sharing temporarily replaces the desktop mirror."));
                AddFull(live,Btn("Camera visuals…",()=>UnrealVisualsForm.Open(this)));
                var shots=Section(camera,"Snapshot shortcuts");
                AddFull(shots,Note("Ctrl+Shift+F8   •   Standard snapshot\nCtrl+Shift+F10   •   Include local HUD widgets"));
                AddFull(shots,Note("Disconnect first. PNG export can stall the game. HUD capture temporarily changes widget visibility in supported offline games."));
            }
            else if (S.WindowMode) BuildWindow();
            else
            {
                if (ac) BuildAc(); else BuildView();
                var t = Section(camera, "Camera profiles");
                if(!ac) AddFull(t, Row(Btn("Gameplay", () => Preset(1)), Btn("Streaming", () => Preset(0)), Btn("Cinematic", () => Preset(2))));
                AddFull(t, Row(Btn("Save profile…", () => Profile(true)), Btn("Load profile…", () => Profile(false)),
                    Btn("Reset camera", () => { S.ApplyCamera(new Settings().Snapshot()); Changed(); })));
                AddFull(t, Note("Loading a profile replaces the current camera settings."));

            }
            if (S.Source == CaptureSource.Auto) BuildGameDepth(advanced);
            bool hasTuning=advanced.Controls.Count>0;
            if(!hasTuning && tabs.TabPages.Contains(tuning))
            {
                if(tabs.SelectedTab==tuning)tabs.SelectedIndex=0;
                tabs.TabPages.Remove(tuning);
            }
            if(hasTuning && !tabs.TabPages.Contains(tuning))tabs.TabPages.Insert(2,tuning);
            tabs.FitTabs();
            UpdateAction();
            if(StatusLabel.Text.Length==0)
            {
                bool idle=S.WindowMode || S.Source==CaptureSource.Unreal;
                SetState(idle?"Idle":"Waiting");
                StatusLabel.Text=S.WindowMode?"Select a window to start capture."
                    : S.Source==CaptureSource.Unreal?"Ready to connect. OUTPUT may show a saved snapshot."
                    : "Waiting for source frames…";
            }
            StudioTheme.Apply(camera);
            StudioTheme.Apply(advanced);
            camera.ResumeLayout(true); advanced.ResumeLayout(true);
        }
        void Changed()
        {
            OnResetSmoothing?.Invoke();
            Rebuild();
            if(acActive || S.Source==CaptureSource.AssettoCorsa){Clear(output);BuildOutput();}
            else if(eyeFov!=null && !eyeFov.IsDisposed)eyeFov.Value=(int)S.OutputFovDeg;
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
                $"Detached depth {S.XrManualDepth} · Near plane {S.XrNearMm} mm",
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
            var preview = Choices("Color", "Reconstructed depth", "Wireframe · 10 cm grid",
                "Raw left color","Raw right color","Raw left depth","Raw right depth",
                "Linear left depth","Linear right depth","Reconstruction coverage");
            preview.SelectedIndex = (int)S.XrView;
            AddField(t, "OUTPUT view", preview);
            var method=Choices("Inverse · original","Forward · experimental");
            method.Name="XrMethod";
            method.SelectedIndex=S.XrForward?1:0;
            AddField(t,"Renderer",method);
            var autoHud=Toggle("Detect HUD disparity · experimental",S.XrAutoHud,v=>S.XrAutoHud=v);
            autoHud.Name="AutoHud";
            AddFull(t,autoHud);
            var quality=Choices("Performance","Balanced","Quality");
            quality.Name="ReconstructionPreset";
            quality.SelectedIndex=S.XrQuality;
            AddField(t,"Reconstruction",quality);
            var qualityLabel=t.GetControlFromPosition(0,t.GetRow(quality));
            var description=Note("");
            AddFull(t,description);
            void ApplyQuality() {
                S.XrQuality=quality.SelectedIndex;
                quality.Visible=!S.XrForward;
                qualityLabel.Visible=!S.XrForward;
                autoHud.Visible=S.XrForward;
                autoHud.Enabled=!S.XrHud;
                description.Text=S.XrForward ? "Forward uses two depth buffers. Manual HUD protection overrides detection. Wireframe uses inverse." : quality.SelectedIndex switch {
                    0=>"One sample. Prefer one eye and fill gaps from the other.",
                    1=>"One sample. Compare both eyes at depth boundaries.",
                    _=>"Four samples with stereo depth checks. Higher GPU cost."
                };
            }
            method.SelectedIndexChanged+=(_,_)=>{
                S.XrForward=method.SelectedIndex==1;
                ApplyQuality();
                OnReacquireMirror?.Invoke();
            };
            quality.SelectedIndexChanged+=(_,_)=>ApplyQuality();
            ApplyQuality();
            AddFull(t,Toggle("Use runtime visibility masks",S.XrVisibilityMask,v=>S.XrVisibilityMask=v));
            var required = Toggle("Require depth", S.RequireXrDepth, value => S.RequireXrDepth=value);
            var force = Toggle("Force fallback", S.ForceXrFallback, value => S.ForceXrFallback=value);
            var manual=Toggle("Try detached double-wide depth", S.XrManualDepth, value=>S.XrManualDepth=value);
            var near=new NumericUpDown { Minimum=2, Maximum=1000, Value=S.XrNearMm, Width=80 };
            near.ValueChanged+=(_,_)=>S.XrNearMm=(int)near.Value;
            var hint = Note("");
            void Sync()
            {
                S.XrView=(XrPreview)preview.SelectedIndex;
                force.Enabled=!required.Checked && S.XrView==XrPreview.Color;
                if (!force.Enabled) force.Checked=false;
                manual.Enabled=!required.Checked && !force.Checked;
                if(!manual.Enabled) manual.Checked=false;
                near.Enabled=manual.Checked;
                hint.Text = S.XrView switch {
                    XrPreview.LeftColor or XrPreview.RightColor => "Diagnostic eye color bypasses reconstruction and Require depth.",
                    XrPreview.LeftRaw or XrPreview.RightRaw => "Raw device Z before linearization. Reversed Z can appear very dark.",
                    XrPreview.LeftLinear or XrPreview.RightLinear => "Single-eye metric depth before reprojection. White at 10 cm, black at 100 m.",
                    XrPreview.Coverage => "Yellow = both eyes, red = right only, green = left only, black = neither.",
                    _ => S.XrView==XrPreview.Depth ? "White at 10 cm, black at 100 m. Magenta marks missing pixels." :
                    S.XrView==XrPreview.Wireframe ? "Projected depth grid. Magenta marks missing pixels." :
                    required.Checked ? "OUTPUT stays black until both eyes supply depth." :
                    force.Checked ? "Using the fallback eye even if depth is available." :
                    "Uses the fallback eye when either eye lacks depth."
                };
            }
            manual.CheckedChanged += (_,_) => Sync();
            required.CheckedChanged += (_,_) => Sync();
            force.CheckedChanged += (_,_) => Sync();
            preview.SelectionChangeCommitted += (_,_) => Sync();
            AddFull(t, Row(required,force));
            AddFull(t,hint);
            var hud=Section(advanced,"OpenXR · HUD protection");
            AddFull(hud,Toggle("Keep center HUD in the preferred eye",S.XrHud,v=>{S.XrHud=v;autoHud.Enabled=!v;}));
            AddFull(hud,Note("Experimental. Uses a soft single-eye region for overlays without depth. Nearby scenery inside it also shifts."));
            Slider(hud,"Region width",5,80,S.XrHudSize,v=>$"{v}%",v=>S.XrHudSize=v);
            Slider(hud,"Vertical center",0,100,S.XrHudY,v=>$"{v}%",v=>S.XrHudY=v);
            var recovery=Section(advanced,"OpenXR · experimental recovery");
            AddFull(recovery,manual);
            AddField(recovery,"Near plane (mm)",near);
            AddFull(recovery,Note("Only for a unique, fresh depth pair without view attachments. Assumes reversed Z and infinite far. Disable Require depth and Force fallback first."));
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
                AddFull(t,Toggle("Pause OpenXR capture",S.CapturePaused,value=>{
                    S.CapturePaused=value;
                    UpdateAction();
                    OnReacquireMirror?.Invoke();
                }));
                var preferred = Choices("Left eye","Right eye");
                preferred.SelectedIndex = S.SourceEye;
                preferred.SelectionChangeCommitted += (_,_) => { S.SourceEye = preferred.SelectedIndex; Changed(); };
                AddField(t, S.CenterOffset == 0 ? "Eye" : "Preferred eye", preferred);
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

        TrackBar eyeFov;
        void BuildFov(TableLayoutPanel t)
        {
            eyeFov=null;
            if(S.WindowMode)return;
            if(S.Source==CaptureSource.AssettoCorsa || acActive)
            {
                var custom = new CheckBox { Text = "Override game FOV", AutoSize = true, Checked = S.CspCustomFov };
                AddFull(t, custom);
                var fov = Slider(t, "Camera FOV", 40, 120, S.CspFov, v => $"{v}°", v => S.CspFov = v);
                fov.Enabled = custom.Checked;
                custom.CheckedChanged += (_, _) => fov.Enabled = S.CspCustomFov = custom.Checked;
            }
            else if(S.Source==CaptureSource.Unreal)
                Slider(t, "Horizontal FOV", 50, 140, S.UnrealFov, v => $"{v}°", v => S.UnrealFov=v);
            else
                eyeFov=Slider(t, "Horizontal FOV", 50, 140, (int)S.OutputFovDeg, v => $"{v}°", v => { S.OutputFovDeg = v; refreshNudges?.Invoke(); });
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
            BuildFov(t);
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
            if(S.Source==CaptureSource.Unreal || S.IsOpenXr)
            {
                var p=Section(output,S.IsOpenXr?"OpenXR capture":"Unreal capture");
                if(S.Source==CaptureSource.Unreal)
                {
                    Slider(p,"Capture scale",25,200,S.UnrealScale,v=>$"{v}%",v=>S.UnrealScale=v);

                }
                else
                    Slider(p,"Capture scale",25,100,S.CaptureScale,v=>$"{v}%",v=>S.CaptureScale=v);
                Slider(p,"Capture FPS cap",5,120,S.CaptureFps,v=>v.ToString(),v=>S.CaptureFps=v);
                if(!S.IsOpenXr)
                    AddFull(p,Note("100% matches OUTPUT. Scaling applies live. Minimizing OUTPUT disconnects the camera."));
                if(S.IsOpenXr)
                {
                    var budget=new NumericUpDown { Minimum=0,Maximum=4096,Increment=32,Value=S.CaptureBudgetMiB,Width=100 };
                    budget.ValueChanged+=(_,_)=>S.CaptureBudgetMiB=(int)budget.Value;
                    AddField(p,"Max texture MiB",Row(budget,Note("0 = automatic")));
                    AddFull(p,Toggle("Prioritize headset · reserve GPU memory",S.ProtectHeadset,v=>S.ProtectHeadset=v));
                    AddFull(p,Toggle("Skip capture when the GPU is busy",S.SkipBusy,v=>S.SkipBusy=v));
                    AddFull(p,Toggle("Pause on sustained stalls",S.PauseOnStalls,v=>S.PauseOnStalls=v));
                    AddFull(p,Toggle("Skip duplicate output frames",S.SkipDuplicates,v=>S.SkipDuplicates=v));
                    AddFull(p,Toggle("Sample OpenXR GPU timings this session",S.ProfileXrGpu,v=>S.ProfileXrGpu=v));
                    AddFull(p,Note("After an automatic pause, lower scale or FPS and click Reconnect above."));
                }
            }
            if(S.IsOpenXr || S.WindowMode || S.Source==CaptureSource.AssettoCorsa || S.Source==CaptureSource.Auto)
                AddFull(t,Toggle("Pause capture when OUTPUT is minimized",S.PauseMinimized,v=>S.PauseMinimized=v));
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
            Slider(ac, "Camera FPS cap", 0, 120, S.CspFrameCap, v => v == 0 ? "Off" : $"{v}", v => S.CspFrameCap = v);
            var lights = new CheckBox { Text = "Use original scene lighting", AutoSize = true, Checked = S.CspSceneLights };
            lights.CheckedChanged += (_, _) => S.CspSceneLights = lights.Checked;
            AddFull(ac, lights);
        }
        void BuildWindow()
        {
            windows = Choices();
            var t = Section(camera, "Window capture");
            windows.Width = 474;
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
                UpdateAction();
            };
            AddFull(t,windows);
            AddFull(t, Note("Select a window, then click Start capture above. Opening the list stops capture."));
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

        internal bool UnrealDirectMode { get; private set; } = true;
        internal string ConnectionMessage { get; private set; }
        void ConnectUnreal()
        {
            if (_selection!=null) { StopWindow(); return; }
            ConnectionMessage=null;
            try { _selection=UnrealLive.FindGame(); }
            catch(Exception ex) { SetState("Error");StatusLabel.Text=ConnectionMessage=ex.Message;return; }
            UpdateAction();
            SetState("Connecting");
            StatusLabel.Text="Connecting to "+_selection;
            OnCaptureChange?.Invoke(_selection);
        }
        internal bool UnrealHud { get; private set; } = true;
        internal void ClearSelection()
        {
            _selection = null;
            UpdateAction();
            if (windows == null || windows.IsDisposed) return;
            windows.Items.Clear();
            UpdateAction();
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
            Slider(t, "Mask size", CullingMaskMath.MinSizePercent, CullingMaskMath.MaxSizePercent,
                S.MaskSizePercent, v => $"{v}%", v => S.MaskSizePercent = v);
            void Sync()
            {
                foreach(Control child in t.Controls)
                    if(t.GetRow(child)>t.GetRow(chk))child.Visible=chk.Checked;
            }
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
            tb.Name = tb.AccessibleName = label;
            tb.ValueChanged += (a, b) => { val.Text = fmt(tb.Value); set(tb.Value); };
            t.Controls.Add(lab, 0, r); t.Controls.Add(tb, 1, r); t.Controls.Add(val, 2, r);
            return tb;
        }
    }
}
