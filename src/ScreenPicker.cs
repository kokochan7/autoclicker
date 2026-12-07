using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>
    /// Freezes the screen and lets the user drag a box over it to capture an icon or pick a search area.
    /// </summary>
    internal sealed class ScreenPicker : Form
    {
        private readonly Bitmap _shot;
        private readonly Rectangle _vs;
        private readonly string _hint;
        private Point _start;
        private Rectangle _box;
        private bool _dragging;

        /// <summary>The chosen box in screen pixels, or empty if cancelled.</summary>
        public Rectangle Selection { get; private set; }

        private ScreenPicker(Bitmap shot, Rectangle vs, string hint)
        {
            _shot = shot;
            _vs = vs;
            _hint = hint;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = vs;
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            BackColor = Color.Black;
        }

        /// <summary>
        /// Hides <paramref name="owner"/>, takes a screenshot, and lets the user drag a box.
        /// Returns the box in screen pixels and, if wanted, the pixels inside it. Empty box = cancelled.
        /// </summary>
        public static Rectangle Pick(Form owner, string hint, bool wantCrop, out Bitmap crop)
        {
            crop = null;
            bool wasVisible = owner.Visible;
            if (wasVisible) owner.Hide();
            Application.DoEvents();
            Thread.Sleep(250); // give the window time to disappear (and its fade animation to end)

            var vs = SystemInformation.VirtualScreen;
            Bitmap shot;
            try
            {
                shot = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(shot))
                    g.CopyFromScreen(vs.Location, Point.Empty, vs.Size, CopyPixelOperation.SourceCopy);
            }
            catch (Exception ex)
            {
                if (wasVisible) { owner.Show(); owner.Activate(); }
                MessageBox.Show(owner, "Screenshot failed: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return Rectangle.Empty;
            }

            Rectangle sel;
            using (shot)
            using (var picker = new ScreenPicker(shot, vs, hint))
            {
                picker.ShowDialog();
                sel = picker.Selection;
                if (!sel.IsEmpty && wantCrop)
                {
                    var local = Rectangle.Intersect(
                        new Rectangle(0, 0, shot.Width, shot.Height),
                        new Rectangle(sel.X - vs.X, sel.Y - vs.Y, sel.Width, sel.Height));
                    if (local.Width > 0 && local.Height > 0)
                        crop = shot.Clone(local, PixelFormat.Format32bppArgb);
                }
            }
            if (wasVisible) { owner.Show(); owner.Activate(); }
            return sel;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // Re-apply full virtual screen bounds after showing so negative multi-monitor coordinates aren't clipped.
            Bounds = _vs;
            Activate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Selection = Rectangle.Empty; Close(); }
            base.OnKeyDown(e);
        }

        private Point ClampPoint(Point p) =>
            new Point(Math.Max(0, Math.Min(_shot.Width, p.X)), Math.Max(0, Math.Min(_shot.Height, p.Y)));

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Selection = Rectangle.Empty; Close(); return; }
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _start = ClampPoint(e.Location);
            _box = new Rectangle(_start, Size.Empty);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!_dragging) return;
            var cur = ClampPoint(e.Location);
            _box = Rectangle.FromLTRB(Math.Min(_start.X, cur.X), Math.Min(_start.Y, cur.Y), Math.Max(_start.X, cur.X), Math.Max(_start.Y, cur.Y));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!_dragging || e.Button != MouseButtons.Left) return;
            _dragging = false;
            if (_box.Width >= 8 && _box.Height >= 8)
            {
                Selection = new Rectangle(_box.X + _vs.X, _box.Y + _vs.Y, _box.Width, _box.Height);
                Close();
            }
            else
            {
                _box = Rectangle.Empty; // too small: probably a stray click
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.DrawImageUnscaled(_shot, 0, 0);
            using (var dim = new SolidBrush(Color.FromArgb(135, 0, 0, 0)))
            using (var region = new Region(ClientRectangle))
            {
                if (!_box.IsEmpty) region.Exclude(_box);
                g.FillRegion(dim, region);
            }
            if (!_box.IsEmpty)
            {
                using (var pen = new Pen(Theme.Accent, Math.Max(1, Theme.S(2))))
                    g.DrawRectangle(pen, _box.X, _box.Y, Math.Max(1, _box.Width - 1), Math.Max(1, _box.Height - 1));
                string size = _box.Width + " × " + _box.Height;
                var szBox = TextRenderer.MeasureText(size, Theme.SmallBold);
                int by = _box.Y - szBox.Height - Theme.S(8);
                if (by < 4) by = _box.Bottom + Theme.S(6);
                var badge = new Rectangle(_box.X, by, szBox.Width + Theme.S(10), szBox.Height + Theme.S(4));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bp = FlatButton.Rounded(badge, Theme.S(4)))
                using (var bb = new SolidBrush(Color.FromArgb(230, Theme.Sidebar)))
                    g.FillPath(bb, bp);
                TextRenderer.DrawText(g, size, Theme.SmallBold, badge, Theme.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // Minimal pill hint near top of primary screen.
            var primary = Screen.PrimaryScreen.Bounds;
            string text = _hint + "  ·  Esc / Right-click to cancel";
            var sz = TextRenderer.MeasureText(text, Theme.BodyBold);
            var hintRect = new Rectangle(primary.X - _vs.X + (primary.Width - sz.Width) / 2 - Theme.S(16), primary.Y - _vs.Y + Theme.S(20),
                sz.Width + Theme.S(32), sz.Height + Theme.S(14));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = FlatButton.Rounded(hintRect, hintRect.Height / 2))
            using (var b = new SolidBrush(Color.FromArgb(235, Theme.Sidebar)))
            using (var p = new Pen(Theme.BorderLight))
            {
                g.FillPath(b, path);
                g.DrawPath(p, path);
            }
            TextRenderer.DrawText(g, text, Theme.BodyBold, hintRect, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}
