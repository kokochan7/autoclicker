using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>
    /// A small always-on-top bar that shows whether a profile is ON (green) or OFF (red). It never takes the
    /// keyboard focus away from the game, can be dragged anywhere, and can be locked so clicks go straight
    /// through it. It is also left out of screen captures, so it never hides an icon from image detection.
    /// </summary>
    internal sealed class StatusBar : Form
    {
        private static readonly Color OnColor = Color.FromArgb(0x1F, 0x9D, 0x4B);
        private static readonly Color OffColor = Color.FromArgb(0xC6, 0x28, 0x28);
        private static readonly Font BarFont = new Font("Segoe UI Semibold", 10f);

        private string _name = "";
        private bool _on;
        private bool _locked;
        private bool _dragging;
        private Point _grab;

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
            BackColor = OffColor;
            Opacity = 0.9; // also makes it a layered window, which click-through needs
            Cursor = Cursors.SizeAll;
            UpdateSize();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
                var cp = base.CreateParams;
                // Tool window: no taskbar or Alt+Tab entry. No-activate: clicking it never takes focus from the game.
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
                if (_locked) cp.ExStyle |= WS_EX_TRANSPARENT; // clicks go through to whatever is underneath
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Leave the bar out of screen captures (Windows 10 2004 and later), so image detection sees what's under it.
            try { SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE); } catch { }
        }

        /// <summary>Updates what the bar shows. Only repaints when something changed.</summary>
        public void SetState(string name, bool on, bool locked)
        {
            if (locked != _locked)
            {
                _locked = locked;
                Cursor = locked ? Cursors.Default : Cursors.SizeAll;
                if (IsHandleCreated) RecreateHandle();
            }
            if (name == _name && on == _on) return;
            _name = name ?? "";
            _on = on;
            BackColor = on ? OnColor : OffColor;
            UpdateSize();
            Invalidate();
        }

        private string BarText => (string.IsNullOrWhiteSpace(_name) ? "" : _name + "   ") + (_on ? "ON" : "OFF");

        private void UpdateSize()
        {
            var text = TextRenderer.MeasureText(BarText, BarFont);
            Size = new Size(Math.Max(Theme.S(90), text.Width + Theme.S(28)), Math.Max(Theme.S(26), text.Height + Theme.S(8)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var r = ClientRectangle;
            using (var dot = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
            {
                int d = Theme.S(8);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.FillEllipse(dot, Theme.S(9), (r.Height - d) / 2, d, d);
            }
            var textRect = new Rectangle(Theme.S(22), 0, r.Width - Theme.S(26), r.Height);
            TextRenderer.DrawText(e.Graphics, BarText, BarFont, textRect, Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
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
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
        }

        /// <summary>A spot on screen for the bar: the saved one if it's still on a monitor, else top centre.</summary>
        public static Point PlaceOnScreen(int x, int y, int index, Size size)
        {
            var saved = new Rectangle(x, y, size.Width, size.Height);
            if (x != int.MinValue)
                foreach (var s in Screen.AllScreens)
                    if (s.WorkingArea.IntersectsWith(saved)) return saved.Location;
            var wa = Screen.PrimaryScreen.WorkingArea;
            return new Point(wa.Left + (wa.Width - size.Width) / 2, wa.Top + Theme.S(8) + index * (size.Height + Theme.S(6)));
        }

        private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    }
}
