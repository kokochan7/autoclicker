using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>
    /// A sleek always-on-top pill overlay that shows whether a profile is ON or OFF. Never steals focus,
    /// can be dragged anywhere, toggles click-through in place without handle flicker, and is excluded from
    /// screen captures so it never obscures icons.
    /// </summary>
    internal sealed class StatusBar : Form
    {
        private static readonly Color OnBg = Color.FromArgb(0x16, 0xA3, 0x4A);
        private static readonly Color OffBg = Color.FromArgb(0xDC, 0x26, 0x26);
        private static readonly Color OnBorder = Color.FromArgb(0x4A, 0xDE, 0x80);
        private static readonly Color OffBorder = Color.FromArgb(0xF8, 0x71, 0x71);
        private static readonly Color BadgeBg = Color.FromArgb(65, 0, 0, 0);
        private static readonly Font NameFont = new Font("Segoe UI Semibold", 9.5f);
        private static readonly Font BadgeFont = new Font("Segoe UI Semibold", 8.25f);

        private const int WS_EX_TOPMOST = 0x8;
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_TOOLWINDOW = 0x80;
        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private string _name = "";
        private bool _on;
        private bool _locked;
        private bool _dragging;
        private Point _grab;
        private int _badgeWidth;

        /// <summary>Dragging finished: the new top-left corner, to save.</summary>
        public event Action<Point> Moved;

        public StatusBar()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = OffBg;
            Opacity = 0.94; // also makes it a layered window, which click-through needs
            Cursor = Cursors.SizeAll;
            UpdateSize();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
                if (_locked) cp.ExStyle |= WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Leave the bar out of screen captures (Windows 10 2004+), so image detection sees what's under it.
            try { Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE); } catch { }
            ApplyRoundRegion();
        }

        /// <summary>Updates what the bar shows. Only repaints when something changed.</summary>
        public void SetState(string name, bool on, bool locked)
        {
            if (locked != _locked)
            {
                _locked = locked;
                Cursor = locked ? Cursors.Default : Cursors.SizeAll;
                // Toggle WS_EX_TRANSPARENT in place: avoids RecreateHandle flicker and preserves capture affinity.
                if (IsHandleCreated)
                {
                    long ex = Native.GetWindowLongPtr(Handle, Native.GWL_EXSTYLE);
                    ex = locked ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
                    Native.SetWindowLongPtr(Handle, Native.GWL_EXSTYLE, ex);
                }
            }
            string clean = name ?? "";
            bool nameChanged = clean != _name;
            if (!nameChanged && on == _on) return;
            _name = clean;
            _on = on;
            BackColor = on ? OnBg : OffBg;
            if (nameChanged) UpdateSize();
            Invalidate();
        }

        private void UpdateSize()
        {
            int badgeOn = TextRenderer.MeasureText("ON", BadgeFont).Width;
            int badgeOff = TextRenderer.MeasureText("OFF", BadgeFont).Width;
            // Fixed badge width so toggling ON/OFF never shifts the pill width horizontally.
            _badgeWidth = Math.Max(badgeOn, badgeOff) + Theme.S(12);
            int nameW = string.IsNullOrWhiteSpace(_name) ? 0 : TextRenderer.MeasureText(_name, NameFont).Width + Theme.S(10);
            int w = Theme.S(24) + nameW + _badgeWidth + Theme.S(10);
            int h = Math.Max(Theme.S(28), Math.Max(NameFont.Height, BadgeFont.Height) + Theme.S(10));
            Size = new Size(Math.Max(Theme.S(92), w), h);
            ApplyRoundRegion();
        }

        private void ApplyRoundRegion()
        {
            if (Width <= 0 || Height <= 0) return;
            using (var path = FlatButton.Rounded(new Rectangle(0, 0, Width, Height), Height / 2))
            {
                var old = Region;
                Region = new Region(path);
                old?.Dispose();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_on ? OnBg : OffBg);

            var outer = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = FlatButton.Rounded(outer, Height / 2))
            using (var pen = new Pen(_on ? OnBorder : OffBorder, 1.5f))
                g.DrawPath(pen, path);

            int d = Theme.S(8);
            using (var dot = new SolidBrush(Color.FromArgb(240, 255, 255, 255)))
                g.FillEllipse(dot, Theme.S(10), (Height - d) / 2, d, d);

            int badgeH = Height - Theme.S(8);
            var badgeRect = new Rectangle(Width - _badgeWidth - Theme.S(6), (Height - badgeH) / 2, _badgeWidth, badgeH);
            using (var bp = FlatButton.Rounded(badgeRect, badgeH / 2))
            using (var bb = new SolidBrush(BadgeBg))
                g.FillPath(bb, bp);
            TextRenderer.DrawText(g, _on ? "ON" : "OFF", BadgeFont, badgeRect, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            if (!string.IsNullOrWhiteSpace(_name))
            {
                var textRect = new Rectangle(Theme.S(23), 0, badgeRect.Left - Theme.S(28), Height);
                TextRenderer.DrawText(g, _name, NameFont, textRect, Color.White,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _locked) return;
            _dragging = true;
            _grab = e.Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            var p = Cursor.Position;
            Location = new Point(p.X - _grab.X, p.Y - _grab.Y);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_dragging) return;
            _dragging = false;
            Capture = false;
            Moved?.Invoke(Location);
        }

        /// <summary>Puts the bar back on top without activating it (some games push themselves above topmost windows).</summary>
        public void KeepOnTop()
        {
            if (!IsHandleCreated || !Visible) return;
            const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
        }

        /// <summary>A spot on screen for the bar: the saved one if it's still on a monitor, else top centre.</summary>
        public static Point PlaceOnScreen(int x, int y, int index, Size size)
        {
            var saved = new Rectangle(x, y, size.Width, size.Height);
            if (x != int.MinValue)
                foreach (var s in Screen.AllScreens)
                    if (s.Bounds.IntersectsWith(saved)) return saved.Location;
            var wa = Screen.PrimaryScreen.WorkingArea;
            return new Point(wa.Left + (wa.Width - size.Width) / 2, wa.Top + Theme.S(8) + index * (size.Height + Theme.S(6)));
        }
    }
}
