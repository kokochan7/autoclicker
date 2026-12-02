using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>Colours, fonts and a few dark-styled controls.</summary>
    internal static class Theme
    {
        /// <summary>Screen scale: 1.0 at 100%, 1.5 at 150%, 2.0 at 200% (common on 4K screens).</summary>
        public static readonly float Scale = ReadScale();

        /// <summary>Scales a size in pixels (designed at 100%) to the current screen.</summary>
        public static int S(int px) => (int)Math.Round(px * Scale);

        private static float ReadScale()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); }
            catch { return 1f; }
        }

        public static readonly Color Back = Color.FromArgb(0x16, 0x17, 0x1A);
        public static readonly Color Panel = Color.FromArgb(0x1F, 0x20, 0x24);
        public static readonly Color Field = Color.FromArgb(0x2A, 0x2B, 0x30);
        public static readonly Color FieldHover = Color.FromArgb(0x34, 0x35, 0x3B);
        public static readonly Color Border = Color.FromArgb(0x3A, 0x3B, 0x42);
        public static readonly Color Text = Color.FromArgb(0xE8, 0xE8, 0xEA);
        public static readonly Color Dim = Color.FromArgb(0x9A, 0x9B, 0xA3);
        public static readonly Color Accent = Color.FromArgb(0xFF, 0x8A, 0x1F);
        public static readonly Color AccentDark = Color.FromArgb(0x5A, 0x34, 0x10);
        public static readonly Color Good = Color.FromArgb(0x4C, 0xD1, 0x7E);
        public static readonly Color Warn = Color.FromArgb(0xFF, 0x6B, 0x6B);

        public static readonly Font Body = new Font("Segoe UI", 9.5f);
        public static readonly Font BodyBold = new Font("Segoe UI Semibold", 9.5f);
        public static readonly Font Small = new Font("Segoe UI", 8.5f);
        public static readonly Font Section = new Font("Segoe UI Semibold", 10.5f);
        public static readonly Font Title = new Font("Segoe UI Semibold", 14f);

        public static Label MakeLabel(string text, Font font = null, Color? color = null)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = font ?? Body,
                ForeColor = color ?? Text,
                BackColor = Color.Transparent,
                Margin = new Padding(0, S(6), S(8), S(6)),
                Anchor = AnchorStyles.Left,
            };
        }

        public static FlatButton MakeButton(string text, bool primary = false)
        {
            return new FlatButton { Text = text, Primary = primary, Margin = new Padding(0, S(3), S(6), S(3)) };
        }

        public static NumericUpDown MakeNumber(int min, int max)
        {
            return new NumericUpDown
            {
                Minimum = min,
                Maximum = max,
                BackColor = Field,
                ForeColor = Text,
                BorderStyle = BorderStyle.FixedSingle,
                Font = Body,
                Width = S(110),
                ThousandsSeparator = false,
                Margin = new Padding(0, S(3), S(6), S(3)),
                Anchor = AnchorStyles.Left,
            };
        }

        public static CheckBox MakeCheck(string text)
        {
            var c = new CheckBox
            {
                Text = text,
                AutoSize = true,
                ForeColor = Text,
                Font = Body,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0, S(5), S(6), S(5)),
                Anchor = AnchorStyles.Left,
            };
            c.FlatAppearance.BorderColor = Border;
            c.FlatAppearance.CheckedBackColor = Accent;
            c.FlatAppearance.MouseOverBackColor = FieldHover;
            return c;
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
    }

    /// <summary>A flat button with rounded corners and hover colour.</summary>
    internal sealed class FlatButton : Button
    {
        private bool _hover;
        public bool Primary { get; set; }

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
            Width = Math.Max(Width, w + Theme.S(24));
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Theme.Back);
            Color fill = Primary ? (_hover ? ControlPaint.Light(Theme.Accent, 0.15f) : Theme.Accent)
                                 : (_hover ? Theme.FieldHover : Theme.Field);
            if (!Enabled) fill = Theme.Panel;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = Rounded(r, Theme.S(5)))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(Primary ? fill : Theme.Border))
            {
                g.FillPath(b, path);
                g.DrawPath(p, path);
            }
            Color fg = !Enabled ? Theme.Dim : (Primary ? Color.FromArgb(0x1A, 0x10, 0x05) : ForeColor);
            TextRenderer.DrawText(g, Text, Font, r, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        internal static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>A drop-down list drawn in the dark colours, with the selected item in the accent colour.</summary>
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
            Margin = new Padding(0, Theme.S(3), Theme.S(6), Theme.S(3));
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            bool inBox = (e.State & DrawItemState.ComboBoxEdit) != 0;
            Color back = selected && !inBox ? Theme.FieldHover : Theme.Field;
            Color fore = !inBox && e.Index == SelectedIndex ? Theme.Accent : Theme.Text;
            using (var b = new SolidBrush(back)) e.Graphics.FillRectangle(b, e.Bounds);
            var r = new Rectangle(e.Bounds.X + Theme.S(6), e.Bounds.Y, e.Bounds.Width - Theme.S(6), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, r, fore,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }
}
