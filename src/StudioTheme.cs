using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal static class StudioTheme
    {
        public static readonly Color Canvas = Color.FromArgb(15, 19, 26);
        public static readonly Color Surface = Color.FromArgb(26, 33, 44);
        public static readonly Color Field = Color.FromArgb(35, 45, 59);
        public static readonly Color Line = Color.FromArgb(71, 89, 109);
        public static readonly Color Text = Color.FromArgb(234, 240, 249);
        public static readonly Color Muted = Color.FromArgb(174, 188, 206);
        public static readonly Color Accent = Color.FromArgb(108, 222, 203);
        public static readonly Color Selected = Color.FromArgb(34, 79, 84);

        public static void Arrow(Graphics g, int x, int y, bool up, Color color)
        {
            int d = up ? -1 : 1;
            using var pen = new Pen(color, 1.5f);
            g.DrawLines(pen, new[] { new Point(x - 4, y - d * 2), new Point(x, y + d * 2), new Point(x + 4, y - d * 2) });
        }

        static void Stepper(object sender, PaintEventArgs e)
        {
            var c = (Control)sender;
            e.Graphics.Clear(Field);
            int x = c.Width / 2, y = c.Height / 4;
            Arrow(e.Graphics, x, y, true, c.Enabled ? Text : Line);
            Arrow(e.Graphics, x, c.Height - y, false, c.Enabled ? Text : Line);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        public static void Caption(IntPtr handle)
        {
            if (SystemInformation.HighContrast) return;
            int dark = 1;
            DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        }

        // Source switches and section resets create new controls.
        public static void Apply(Control root)
        {
            foreach (Control c in root.Controls)
            {
                switch (c)
                {
                    case Button b:
                        b.FlatStyle = FlatStyle.Flat;
                        b.UseVisualStyleBackColor = false;
                        b.BackColor = Field;
                        b.ForeColor = Text;
                        b.FlatAppearance.BorderColor = Line;
                        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(47, 64, 80);
                        b.FlatAppearance.MouseDownBackColor = Selected;
                        b.Cursor = Cursors.Hand;
                        break;
                    case CheckBox check:
                        check.FlatStyle = FlatStyle.Flat;
                        check.ForeColor = Text;
                        check.BackColor = Surface;
                        check.Cursor = Cursors.Hand;
                        break;
                    case NumericUpDown number:
                        number.BackColor = Field;
                        number.ForeColor = Text;
                        number.BorderStyle = BorderStyle.FixedSingle;
                        foreach (Control child in number.Controls)
                            if (child is not TextBoxBase)
                            {
                                child.Paint -= Stepper;
                                child.Paint += Stepper;
                            }
                        break;
                    case TextBox box:
                        box.BackColor = Field;
                        box.ForeColor = Text;
                        box.BorderStyle = BorderStyle.FixedSingle;
                        break;
                    case TrackBar slider:
                        slider.BackColor = Surface;
                        break;
                    case Panel:
                        Apply(c);
                        break;
                }
            }
        }
    }

    internal sealed class StudioSlider : TrackBar
    {
        public StudioSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            ValueChanged += (_, _) => Invalidate();
            GotFocus += (_, _) => Invalidate();
            LostFocus += (_, _) => Invalidate();
            EnabledChanged += (_, _) => Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int pad = Math.Max(8, LogicalToDeviceUnits(10));
            int radius = LogicalToDeviceUnits(6);
            int y = Height / 2;
            int x = pad + (Width - 2 * pad) * (Value - Minimum) / Math.Max(1, Maximum - Minimum);
            using var rail = new SolidBrush(Enabled ? StudioTheme.Line : StudioTheme.Field);
            using var active = new SolidBrush(Enabled ? StudioTheme.Accent : StudioTheme.Line);
            g.FillRectangle(rail, pad, y - 2, Width - 2 * pad, 4);
            g.FillRectangle(active, pad, y - 2, x - pad, 4);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(active, x - radius, y - radius, radius * 2, radius * 2);
            if (Focused && ShowFocusCues)
            {
                using var pen = new Pen(StudioTheme.Text);
                g.DrawEllipse(pen, x - radius - 3, y - radius - 3, radius * 2 + 6, radius * 2 + 6);
            }
        }
    }

    internal sealed class StudioTabs : TabControl
    {
        public StudioTabs()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnSelectedIndexChanged(EventArgs e)
        {
            base.OnSelectedIndexChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(StudioTheme.Canvas);
            using var marker = new SolidBrush(StudioTheme.Accent);
            for (int i = 0; i < TabCount; i++)
            {
                var bounds = GetTabRect(i);
                bool active = i == SelectedIndex;
                TextRenderer.DrawText(g, TabPages[i].Text, Font, bounds,
                    active ? StudioTheme.Accent : StudioTheme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                if (!active) continue;
                g.FillRectangle(marker, bounds.X + 8, bounds.Bottom - 3, bounds.Width - 16, 2);
                if (Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(bounds, -4, -4), StudioTheme.Text, StudioTheme.Canvas);
            }
        }
    }

    internal sealed class StudioCombo : ComboBox
    {
        public StudioCombo()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            SelectedIndexChanged += (_, _) => Invalidate();
            DropDown += (_, _) => Invalidate();
            DropDownClosed += (_, _) => Invalidate();
            GotFocus += (_, _) => Invalidate();
            LostFocus += (_, _) => Invalidate();
            FlatStyle = FlatStyle.Flat;
            BackColor = StudioTheme.Field;
            ForeColor = StudioTheme.Text;
            DrawMode = DrawMode.OwnerDrawFixed;
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            ItemHeight = Font.Height + 8;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int arrow = SystemInformation.VerticalScrollBarWidth + 6;
            Color text = Enabled ? ForeColor : StudioTheme.Muted;
            var bounds = new Rectangle(6, 0, Math.Max(1, Width - arrow - 8), Height);
            TextRenderer.DrawText(g, Text, Font, bounds, text, TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            StudioTheme.Arrow(g, Width - arrow / 2, Height / 2, DroppedDown, text);
            using var pen = new Pen(Focused ? StudioTheme.Accent : StudioTheme.Line);
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            bool selected = (e.State & DrawItemState.Selected) != 0;
            Color bg = selected ? StudioTheme.Selected : BackColor;
            using var brush = new SolidBrush(bg);
            e.Graphics.FillRectangle(brush, e.Bounds);
            if (e.Index >= 0 && e.Index < Items.Count)
                TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font,
                    Rectangle.Inflate(e.Bounds, -4, 0), Enabled ? ForeColor : StudioTheme.Muted,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                    TextFormatFlags.SingleLine);
            e.DrawFocusRectangle();
        }
    }
}
