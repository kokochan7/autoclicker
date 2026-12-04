using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AutoClicker
{
    /// <summary>
    /// Watches the screen for the macros that use an image trigger. Runs on its own background thread,
    /// only while macros are on and at least one image macro is set up, and only as often as each macro asks.
    /// </summary>
    internal sealed class ScreenWatcher : IDisposable
    {
        private readonly MacroEngine _engine;
        private readonly Thread _thread;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);

        private MacroRunner[] _runners;
        private readonly Dictionary<MacroRunner, Entry> _entries = new Dictionary<MacroRunner, Entry>();
        private readonly Dictionary<string, CachedTemplate> _templates = new Dictionary<string, CachedTemplate>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Size, Bitmap> _bitmaps = new Dictionary<Size, Bitmap>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // Live readout for the editor, by macro index. Written here, read on the UI thread.
        private volatile string[] _status = new string[0];

        /// <summary>The app's own window, blanked out of every capture so its preview never counts as a match.</summary>
        public Rectangle OwnWindow { get { lock (_windowGate) return _ownWindow; } set { lock (_windowGate) _ownWindow = value; } }
        private Rectangle _ownWindow;
        private readonly object _windowGate = new object();

        /// <summary>Set while the user is picking an area or capturing an image.</summary>
        public volatile bool Paused;

        private sealed class Entry
        {
            public readonly ImagePresence Presence = new ImagePresence();
            public long DueMs;
        }

        private sealed class CachedTemplate
        {
            public DateTime Stamp;
            public MatchTemplate Template;
            public string Error;
        }

        public ScreenWatcher(MacroEngine engine)
        {
            _engine = engine;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Screen watcher", Priority = ThreadPriority.BelowNormal };
        }

        public void Start() => _thread.Start();

        /// <summary>A short line for the editor about macro number <paramref name="index"/>, or null.</summary>
        public string StatusFor(int index)
        {
            var s = _status;
            return index >= 0 && index < s.Length ? s[index] : null;
        }

        private void Loop()
        {
            while (!_stop.WaitOne(0))
            {
                int sleep = 100;
                try { sleep = Tick(); }
                catch (Exception) { /* One bad frame must never stop the watcher. */ }
                _stop.WaitOne(Math.Max(5, sleep));
            }
            ReleaseAll();
            foreach (var b in _bitmaps.Values) b.Dispose();
        }

        /// <summary>Checks every image macro that is due. Returns how long to sleep before the next one.</summary>
        private int Tick()
        {
            var runners = _engine.Runners;
            if (!ReferenceEquals(runners, _runners))
            {
                // The macro list was changed (the engine already stopped every runner). Keep "already seen"
                // for macros watching the same image, so editing a setting doesn't fire again for an icon
                // that is still on screen.
                var old = _runners ?? new MacroRunner[0];
                var carried = new Dictionary<MacroRunner, Entry>();
                for (int i = 0; i < runners.Length && i < old.Length; i++)
                {
                    Entry prev;
                    if (_entries.TryGetValue(old[i], out prev) &&
                        string.Equals(old[i].Macro.ImagePath, runners[i].Macro.ImagePath, StringComparison.OrdinalIgnoreCase))
                        carried[runners[i]] = prev;
                }
                _runners = runners;
                _entries.Clear();
                foreach (var kv in carried) { kv.Value.DueMs = 0; _entries[kv.Key] = kv.Value; }
            }

            var status = new string[runners.Length];
            if (!_engine.On || Paused)
            {
                ReleaseAll();
                for (int i = 0; i < runners.Length; i++)
                    if (runners[i].Macro.Source == TriggerSource.Image)
                        status[i] = Paused ? "Paused while you pick." : "Not watching: macros are off.";
                _status = status;
                return 150;
            }

            long now = _clock.ElapsedMilliseconds;
            long nextDue = now + 500;
            var frames = new Dictionary<Rectangle, PixelImage>();
            Rectangle own = OwnWindow;

            for (int i = 0; i < runners.Length; i++)
            {
                var r = runners[i];
                var m = r.Macro;
                if (m.Source != TriggerSource.Image) continue;
                if (!m.Enabled) { status[i] = "Not watching: this macro is off."; continue; }
                if (!m.IsComplete) { status[i] = "Not watching: pick an image and a key to press."; continue; }

                Entry e;
                if (!_entries.TryGetValue(r, out e)) { e = new Entry(); _entries[r] = e; }

                // Limited to one app: don't spend time looking while another app is in front.
                if (!_engine.InTargetApp(m))
                {
                    status[i] = "Waiting for " + m.AppName + " to be the active window.";
                    nextDue = Math.Min(nextDue, now + 250);
                    continue;
                }

                string previous = StatusFor(i);
                if (now < e.DueMs)
                {
                    status[i] = previous;
                    nextDue = Math.Min(nextDue, e.DueMs);
                    continue;
                }
                e.DueMs = now + m.ScanMs;
                nextDue = Math.Min(nextDue, e.DueMs);

                var t = GetTemplate(m.ImagePath);
                if (t.Template == null) { status[i] = t.Error; continue; }

                Rectangle area = SearchArea(m);
                if (area.Width < t.Template.Width || area.Height < t.Template.Height)
                {
                    status[i] = "The search area is smaller than the image.";
                    continue;
                }

                PixelImage frame;
                if (!frames.TryGetValue(area, out frame))
                {
                    frame = Capture(area, own);
                    frames[area] = frame;
                }
                if (frame == null) { status[i] = "Can't read the screen right now."; continue; }

                double min = m.MatchPercent / 100.0;
                var result = ImageMatcher.Find(frame, t.Template, e.Presence.Threshold(min));
                int change = e.Presence.Update(result.Found);
                if (change > 0) _engine.SetImageVisible(r, true);
                else if (change < 0) _engine.SetImageVisible(r, false);

                string best = result.Score < 0 ? "under " + Math.Max(50, m.MatchPercent - 12) + "%" : Math.Round(result.Score * 100) + "%";
                status[i] = e.Presence.Visible
                    ? "Seen on screen (best match " + best + "). Waiting for it to go away."
                    : "Watching. Best match right now: " + best + " (needs " + m.MatchPercent + "%).";
            }

            _status = status;
            return (int)Math.Max(5, nextDue - _clock.ElapsedMilliseconds);
        }

        private void ReleaseAll()
        {
            foreach (var kv in _entries)
                if (kv.Value.Presence.Visible)
                {
                    kv.Value.Presence.Reset();
                    _engine.SetImageVisible(kv.Key, false);
                }
        }

        private static Rectangle SearchArea(Macro m)
        {
            var all = SystemInformation.VirtualScreen;
            if (!m.HasArea) return all;
            var r = Rectangle.Intersect(all, new Rectangle(m.AreaX, m.AreaY, m.AreaWidth, m.AreaHeight));
            return r.Width > 0 && r.Height > 0 ? r : all;
        }

        private CachedTemplate GetTemplate(string path)
        {
            CachedTemplate c;
            DateTime stamp;
            try { stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
            catch { stamp = DateTime.MinValue; }

            if (_templates.TryGetValue(path, out c) && c.Stamp == stamp) return c;
            c = new CachedTemplate { Stamp = stamp };
            if (stamp == DateTime.MinValue) c.Error = "Image file not found. Pick the image again.";
            else
            {
                try { c.Template = new MatchTemplate(LoadPixels(path)); }
                catch (Exception ex) { c.Error = "Can't use this image: " + ex.Message; }
            }
            _templates[path] = c;
            return c;
        }

        /// <summary>Reads an image file into pixels without keeping the file locked.</summary>
        public static PixelImage LoadPixels(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var src = Image.FromStream(fs))
            using (var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
                }
                return ToPixels(bmp);
            }
        }

        public static PixelImage ToPixels(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var px = new int[bmp.Width * bmp.Height];
                if (data.Stride == bmp.Width * 4) Marshal.Copy(data.Scan0, px, 0, px.Length);
                else
                    for (int y = 0; y < bmp.Height; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), px, y * bmp.Width, bmp.Width);
                return new PixelImage(bmp.Width, bmp.Height, px);
            }
            finally { bmp.UnlockBits(data); }
        }

        private PixelImage Capture(Rectangle area, Rectangle own)
        {
            Bitmap bmp;
            if (!_bitmaps.TryGetValue(area.Size, out bmp))
            {
                bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
                _bitmaps[area.Size] = bmp;
            }
            try
            {
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
            }
            catch (Exception)
            {
                return null; // e.g. the lock screen or a UAC prompt is up
            }
            var frame = ToPixels(bmp);
            if (!own.IsEmpty)
            {
                var hit = Rectangle.Intersect(own, area);
                if (!hit.IsEmpty) frame.Fill(hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height, unchecked((int)0xFF000000));
            }
            return frame;
        }

        public void Dispose()
        {
            _stop.Set();
            if (_thread.IsAlive) _thread.Join(2000);
        }
    }
}
