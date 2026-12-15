using System;
using System.Drawing;
using System.Windows.Forms;

namespace CenterCapture
{
    /// <summary>The clean mirror window. Double-click toggles borderless.</summary>
    public class OutputForm : Form
    {
        const int WM_NCHITTEST = 0x84;
        const int HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14,
                  HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

        bool _borderless;
        public event Action<bool> BorderlessChanged;
        public event Action ScreenshotRequested;

        public OutputForm()
        {
            Text = "VR Center Capture - OUTPUT";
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
