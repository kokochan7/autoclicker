using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>
    /// Freezes the screen and lets the user drag a box over it. Used to grab the icon to watch for straight
    /// from the game (so its size matches exactly), and to pick the part of the screen to search.
    /// </summary>
    internal sealed class ScreenPicker : Form
    {
        private readonly Bitmap _shot;
        private readonly string _hint;
        private Point _start;
        private Rectangle _box;
        private bool _dragging;

        /// <summary>The chosen box in screen pixels, or empty if cancelled.</summary>
        public Rectangle Selection { get; private set; }

        private ScreenPicker(Bitmap shot, string hint)
        {
            _shot = shot;
            _hint = hint;
            var vs = SystemInformation.VirtualScreen;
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
            Thread.Sleep(300); // give the window time to disappear (and its fade animation to end)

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
                MessageBox.Show(owner, "Couldn't take a screenshot: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return Rectangle.Empty;
            }

            Rectangle sel;
            using (shot)
            using (var picker = new ScreenPicker(shot, hint))
            {
                picker.ShowDialog();
                sel = picker.Selection;
                if (!sel.IsEmpty && wantCrop)
                {
                    var local = new Rectangle(sel.X - vs.X, sel.Y - vs.Y, sel.Width, sel.Height);
                    crop = shot.Clone(local, PixelFormat.Format32bppArgb);
                }
            }
            if (wasVisible) { owner.Show(); owner.Activate(); }
            return sel;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Selection = Rectangle.Empty; Close(); }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Selection = Rectangle.Empty; Close(); return; }
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            _start = e.Location;
            _box = new Rectangle(e.Location, Size.Empty);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!_dragging) return;
            _box = Rectangle.FromLTRB(Math.Min(_start.X, e.X), Math.Min(_start.Y, e.Y), Math.Max(_start.X, e.X), Math.Max(_start.Y, e.Y));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!_dragging || e.Button != MouseButtons.Left) return;
            _dragging = false;
            if (_box.Width >= 8 && _box.Height >= 8)
            {
                var vs = SystemInformation.VirtualScreen;
                Selection = new Rectangle(_box.X + vs.X, _box.Y + vs.Y, _box.Width, _box.Height);
                Close();
            }
            else
            {
                _box = Rectangle.Empty; // too small: probably a stray click, let them try again
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.DrawImageUnscaled(_shot, 0, 0);
            using (var dim = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
            using (var region = new Region(ClientRectangle))
            {
                if (!_box.IsEmpty) region.Exclude(_box);
                g.FillRegion(dim, region);
            }
            if (!_box.IsEmpty)
            {
                using (var pen = new Pen(Theme.Accent, Math.Max(1, Theme.S(2))))
                    g.DrawRectangle(pen, _box.X, _box.Y, _box.Width - 1, _box.Height - 1);
                string size = _box.Width + " × " + _box.Height;
                TextRenderer.DrawText(g, size, Theme.Small, new Point(_box.X, Math.Max(0, _box.Y - Theme.Small.Height - Theme.S(4))), Theme.Text);
            }

            // Hint box near the top of the primary screen.
            var primary = Screen.PrimaryScreen.Bounds;
            var vs = SystemInformation.VirtualScreen;
            string text = _hint + "    Esc or right-click to cancel.";
            var sz = TextRenderer.MeasureText(text, Theme.BodyBold);
            var hintRect = new Rectangle(primary.X - vs.X + (primary.Width - sz.Width) / 2 - Theme.S(14), primary.Y - vs.Y + Theme.S(24),
                sz.Width + Theme.S(28), sz.Height + Theme.S(16));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = FlatButton.Rounded(hintRect, Theme.S(6)))
            using (var b = new SolidBrush(Color.FromArgb(235, Theme.Panel)))
                g.FillPath(b, path);
            TextRenderer.DrawText(g, text, Theme.BodyBold, hintRect, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}
