using System;
using System.Drawing;
using System.Windows.Forms;

namespace VRMirrorTools
{
    /// <summary>The clean mirror window. Double-click toggles borderless.</summary>
    public class OutputForm : Form
    {
        const int WM_NCHITTEST = 0x84;
        const int HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14,
                  HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct BoundsRect { public int Left, Top, Right, Bottom; }
        internal bool LockAspect { get; set; }
        double dragAspect;
        bool _borderless;
        public event Action<bool> BorderlessChanged;
        public event Action ScreenshotRequested;

        public OutputForm()
        {
            ResizeBegin += (_, _) => dragAspect = ClientSize.Width / (double)Math.Max(1, ClientSize.Height);
            Text = "VR Mirror Tools - OUTPUT";
            BackColor = Color.Black;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(80, 60);
            ClientSize = new Size(1280, 720);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.UserPaint, true);
            DoubleClick += (s, e) => Borderless = !Borderless;
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.F12) ScreenshotRequested?.Invoke(); };
        }

        public bool Borderless
        {
            get => _borderless;
            set
            {
                if (_borderless == value) return;
                _borderless = value;
                var cs = ClientSize;
                FormBorderStyle = value ? FormBorderStyle.None : FormBorderStyle.Sizable;
                ClientSize = cs;
                BorderlessChanged?.Invoke(value);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void WndProc(ref Message m)
        {
            const int WM_SIZING = 0x0214;
            if (m.Msg == WM_SIZING && LockAspect && dragAspect > 0)
            {
                // Windows supplies outer bounds. Preserve the ratio of the actual image.
                int edge = (int)m.WParam;
                var rect = System.Runtime.InteropServices.Marshal.PtrToStructure<BoundsRect>(m.LParam);
                int dx = Width - ClientSize.Width, dy = Height - ClientSize.Height;
                if (edge == 3 || edge == 6)
                    rect.Right = rect.Left + dx + (int)Math.Round(Math.Max(1, rect.Bottom - rect.Top - dy) * dragAspect);
                else
                {
                    int h = dy + (int)Math.Round(Math.Max(1, rect.Right - rect.Left - dx) / dragAspect);
                    if (edge == 4 || edge == 5) rect.Top = rect.Bottom - h;
                    else rect.Bottom = rect.Top + h;
                }
                System.Runtime.InteropServices.Marshal.StructureToPtr(rect, m.LParam, false);
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == WM_NCHITTEST && _borderless)
            {
                int x = (short)(m.LParam.ToInt64() & 0xFFFF);
                int y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                var p = PointToClient(new Point(x, y));
                const int g = 8;
                bool l = p.X < g, r = p.X >= ClientSize.Width - g, t = p.Y < g, b = p.Y >= ClientSize.Height - g;
                int hit = t && l ? HTTOPLEFT : t && r ? HTTOPRIGHT : b && l ? HTBOTTOMLEFT : b && r ? HTBOTTOMRIGHT
                        : l ? HTLEFT : r ? HTRIGHT : t ? HTTOP : b ? HTBOTTOM : HTCAPTION;
                m.Result = (IntPtr)hit;
                return;
            }
            base.WndProc(ref m);
        }
    }
}
