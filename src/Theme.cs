using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AutoClicker
{
    internal enum ButtonStyle { Default, Primary, Success, Danger, DangerSolid, Ghost }

    /// <summary>Modern dark zinc/slate palette, DPI scaling helpers, and custom-drawn controls.</summary>
    internal static class Theme
    {
        /// <summary>Screen scale: 1.0 at 100%, 1.5 at 150%, 2.0 at 200% (4K).</summary>
        public static readonly float Scale = ReadScale();

        /// <summary>Scales a size in pixels (designed at 100%) to the current screen.</summary>
        public static int S(int px) => (int)Math.Round(px * Scale);

        private static float ReadScale()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); }
            catch { return 1f; }
        }

        public static readonly Color Back = Color.FromArgb(0x0F, 0x11, 0x15);
        public static readonly Color Sidebar = Color.FromArgb(0x14, 0x17, 0x1D);
        public static readonly Color Panel = Color.FromArgb(0x1A, 0x1E, 0x26);
        public static readonly Color Field = Color.FromArgb(0x22, 0x27, 0x32);
        public static readonly Color FieldHover = Color.FromArgb(0x2B, 0x32, 0x40);
        public static readonly Color Border = Color.FromArgb(0x2B, 0x31, 0x3E);
        public static readonly Color BorderLight = Color.FromArgb(0x3A, 0x42, 0x54);
        public static readonly Color Text = Color.FromArgb(0xF1, 0xF5, 0xF9);
        public static readonly Color Dim = Color.FromArgb(0x8B, 0x95, 0xA7);
        public static readonly Color Muted = Color.FromArgb(0x5B, 0x64, 0x75);
        public static readonly Color Accent = Color.FromArgb(0xFF, 0x7A, 0x1A);
        public static readonly Color AccentHover = Color.FromArgb(0xFF, 0x94, 0x47);
        public static readonly Color AccentTint = Color.FromArgb(0x2B, 0x1E, 0x15);
        public static readonly Color Good = Color.FromArgb(0x22, 0xC5, 0x5E);
        public static readonly Color GoodHover = Color.FromArgb(0x34, 0xD3, 0x72);
        public static readonly Color GoodTint = Color.FromArgb(0x13, 0x28, 0x1B);
        public static readonly Color Warn = Color.FromArgb(0xEF, 0x44, 0x44);
        public static readonly Color WarnSolid = Color.FromArgb(0xDC, 0x26, 0x26);
        public static readonly Color WarnTint = Color.FromArgb(0x2C, 0x16, 0x18);

        public static readonly Font Body = new Font("Segoe UI", 9.25f);
        public static readonly Font BodyBold = new Font("Segoe UI Semibold", 9.25f);
        public static readonly Font Small = new Font("Segoe UI", 8.25f);
        public static readonly Font SmallBold = new Font("Segoe UI Semibold", 8.25f);
        public static readonly Font Section = new Font("Segoe UI Semibold", 8.5f);
        public static readonly Font Title = new Font("Segoe UI Semibold", 13f);

        public static Label MakeLabel(string text, Font font = null, Color? color = null)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = font ?? Body,
                ForeColor = color ?? Text,
                BackColor = Color.Transparent,
                Margin = new Padding(0, S(6), S(10), S(6)),
                Anchor = AnchorStyles.Left,
            };
        }

        public static FlatButton MakeButton(string text, ButtonStyle style = ButtonStyle.Default)
        {
            return new FlatButton { Text = text, Style = style, Margin = new Padding(0, S(3), S(6), S(3)) };
        }

        public static NumericUpDown MakeNumber(int min, int max, int widthPx = 86)
        {
            return new NumericUpDown
            {
                Minimum = min,
                Maximum = max,
                BackColor = Field,
                ForeColor = Text,
                BorderStyle = BorderStyle.FixedSingle,
                Font = Body,
                Width = S(widthPx),
                ThousandsSeparator = false,
                Margin = new Padding(0, S(3), S(8), S(3)),
                Anchor = AnchorStyles.Left,
            };
        }

        /// <summary>
        /// Reads the typed integer from a NumericUpDown without invoking .Value (which forces WinForms to
        /// clamp and overwrite the user's text mid-keystroke when Minimum > 9).
        /// </summary>
        public static bool TryReadInt(NumericUpDown n, out int value)
        {
            if (int.TryParse(n.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out value) &&
                value >= (int)n.Minimum && value <= (int)n.Maximum)
                return true;
            value = 0;
            return false;
        }

        public static ToggleSwitch MakeToggle(string text, Color? onColor = null)
        {
            return new ToggleSwitch
            {
                Text = text,
                OnColor = onColor ?? Accent,
                Margin = new Padding(0, S(4), S(12), S(4)),
                Anchor = AnchorStyles.Left,
            };
        }

        public static TextBox MakeText()
        {
            return new TextBox
            {
                BackColor = Field,
                ForeColor = Text,
                BorderStyle = BorderStyle.FixedSingle,
                Font = Body,
                Margin = new Padding(0, S(3), S(6), S(3)),
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
            };
        }

        /// <summary>Enables Windows 10/11 immersive dark title bar (best effort; ignored on older builds).</summary>
        public static void ApplyDarkTitleBar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int dark = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
            }
            catch { }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }

    /// <summary>A rounded card container with a subtle 1 px border.</summary>
    internal sealed class CardPanel : Panel
    {
        public int Radius { get; set; } = Theme.S(10);

        public CardPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            Padding = new Padding(Theme.S(18), Theme.S(14), Theme.S(18), Theme.S(14));
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Back);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width <= 0 || r.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = FlatButton.Rounded(r, Radius))
            using (var fill = new SolidBrush(BackColor))
            using (var pen = new Pen(Theme.Border))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
        }
    }

    /// <summary>A modern pill toggle switch with optional label text.</summary>
    internal sealed class ToggleSwitch : Control
    {
        private bool _checked;
        private bool _hover;

        public Color OnColor { get; set; } = Theme.Accent;

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler CheckedChanged;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
            Font = Theme.Body;
            ForeColor = Theme.Text;
            Cursor = Cursors.Hand;
            UpdateMetrics();
        }

        public override string Text
        {
            get { return base.Text; }
            set { base.Text = value; UpdateMetrics(); Invalidate(); }
        }

        private void UpdateMetrics()
        {
            int trackW = Theme.S(34), trackH = Theme.S(18);
            int textW = string.IsNullOrEmpty(Text) ? 0 : TextRenderer.MeasureText(Text, Font).Width + Theme.S(8);
            int h = Math.Max(trackH + Theme.S(4), Font.Height + Theme.S(4));
            Size = new Size(trackW + textW + Theme.S(2), h);
        }

        protected override void OnClick(EventArgs e)
        {
            if (Enabled) Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            {
                Checked = !Checked;
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Panel);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int trackW = Theme.S(34), trackH = Theme.S(18);
            int trackY = (Height - trackH) / 2;
            var track = new Rectangle(0, trackY, trackW - 1, trackH - 1);

            Color fill = !Enabled ? Theme.Field
                : _checked ? (_hover ? ControlPaint.Light(OnColor, 0.1f) : OnColor)
                : (_hover ? Theme.BorderLight : Theme.FieldHover);
            Color border = !Enabled ? Theme.Border : (_checked ? fill : Theme.BorderLight);

            using (var path = FlatButton.Rounded(track, trackH / 2))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(border))
            {
                g.FillPath(b, path);
                g.DrawPath(p, path);
            }

            int pad = Theme.S(3);
            int knob = trackH - pad * 2;
            int knobX = _checked ? trackW - pad - knob - 1 : pad;
            Color knobColor = !Enabled ? Theme.Muted : Color.White;
            using (var kb = new SolidBrush(knobColor))
                g.FillEllipse(kb, knobX, trackY + pad, knob - 1, knob - 1);

            if (!string.IsNullOrEmpty(Text))
            {
                var tr = new Rectangle(trackW + Theme.S(7), 0, Width - trackW - Theme.S(7), Height);
                TextRenderer.DrawText(g, Text, Font, tr, Enabled ? ForeColor : Theme.Muted,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
            }
        }
    }

    /// <summary>A modern flat button with rounded corners, styles, and hover/pressed states.</summary>
    internal sealed class FlatButton : Button
    {
        private bool _hover, _pressed;
        private ButtonStyle _style = ButtonStyle.Default;

        public ButtonStyle Style
        {
            get { return _style; }
            set { _style = value; Invalidate(); }
        }

        public bool Primary
        {
            get { return _style == ButtonStyle.Primary; }
            set { _style = value ? ButtonStyle.Primary : ButtonStyle.Default; Invalidate(); }
        }

        public int Radius { get; set; } = Theme.S(6);

        public FlatButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Font = Theme.BodyBold;
            ForeColor = Theme.Text;
            Height = Math.Max(Theme.S(30), Font.Height + Theme.S(12));
            AutoSize = false;
            Cursor = Cursors.Hand;
        }

        /// <summary>Makes the button wide enough for the longest of these labels.</summary>
        public void FitWidth(params string[] labels)
        {
            int w = 0;
            foreach (var l in labels) w = Math.Max(w, TextRenderer.MeasureText(l, Font).Width);
            Width = Math.Max(Width, w + Theme.S(22));
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Theme.Back);

            Color fill, border, fg;
            if (!Enabled)
            {
                fill = Theme.Panel;
                border = Theme.Border;
                fg = Theme.Muted;
            }
            else
            {
                switch (_style)
                {
                    case ButtonStyle.Primary:
                        fill = _pressed ? Theme.Accent : (_hover ? Theme.AccentHover : Theme.Accent);
                        border = fill;
                        fg = Color.FromArgb(0x16, 0x0C, 0x04);
                        break;
                    case ButtonStyle.Success:
                        fill = _pressed ? Theme.Good : (_hover ? Theme.GoodHover : Theme.Good);
                        border = fill;
                        fg = Color.FromArgb(0x07, 0x1B, 0x0E);
                        break;
                    case ButtonStyle.Danger:
                        fill = _hover ? Theme.WarnTint : Theme.Field;
                        border = _hover ? Theme.Warn : Theme.Border;
                        fg = _hover ? Theme.Warn : Theme.Text;
                        break;
                    case ButtonStyle.DangerSolid:
                        fill = _pressed ? Theme.WarnSolid : (_hover ? Theme.Warn : Theme.WarnSolid);
                        border = fill;
                        fg = Color.White;
                        break;
                    case ButtonStyle.Ghost:
                        fill = _hover ? Theme.Field : (Parent?.BackColor ?? Theme.Sidebar);
                        border = _hover ? Theme.Border : fill;
                        fg = _hover ? Theme.Text : Theme.Dim;
                        break;
                    default:
                        fill = _pressed ? Theme.Field : (_hover ? Theme.FieldHover : Theme.Field);
                        border = _hover ? Theme.BorderLight : Theme.Border;
                        fg = ForeColor;
                        break;
                }
            }

            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width > 0 && r.Height > 0)
            {
                using (var path = Rounded(r, Radius))
                using (var b = new SolidBrush(fill))
                using (var p = new Pen(border))
                {
                    g.FillPath(b, path);
                    g.DrawPath(p, path);
                }
            }
            TextRenderer.DrawText(g, Text, Font, r, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        internal static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int maxR = Math.Min(r.Width, r.Height) / 2;
            int rad = Math.Max(0, Math.Min(radius, maxR));
            if (rad <= 0)
            {
                p.AddRectangle(r);
                return p;
            }
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>A dark-styled drop-down list with the selected item highlighted in accent colour.</summary>
    internal sealed class DarkCombo : ComboBox
    {
        public DarkCombo()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            DropDownStyle = ComboBoxStyle.DropDownList;
            FlatStyle = FlatStyle.Flat;
            BackColor = Theme.Field;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            ItemHeight = Math.Max(Theme.S(22), Theme.Body.Height + Theme.S(6));
            Margin = new Padding(0, Theme.S(3), S(6), Theme.S(3));
        }

        private static int S(int px) => Theme.S(px);

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            bool inBox = (e.State & DrawItemState.ComboBoxEdit) != 0;
            Color back = selected && !inBox ? Theme.FieldHover : Theme.Field;
            Color fore = !inBox && e.Index == SelectedIndex ? Theme.Accent : (Enabled ? Theme.Text : Theme.Muted);
            using (var b = new SolidBrush(back)) e.Graphics.FillRectangle(b, e.Bounds);
            var r = new Rectangle(e.Bounds.X + S(8), e.Bounds.Y, e.Bounds.Width - S(10), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, r, fore,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }
}
