using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Linq;

namespace AutoClicker
{
    /// <summary>
    /// Watches the screen for the macros that use an image trigger. Runs on its own background thread,
    /// only while macros are on and at least one image macro is set up, and only as often as each macro asks.
    /// </summary>
    internal sealed class ScreenWatcher : IDisposable
    {
        private readonly MacroEngine _engine;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private readonly object _threadGate = new object();
        private Thread _thread;
        private int _generation;      // bumped on restart, so an old loop knows to quit
        private long _lastBeatMs;     // when the loop last went round, for the watchdog
        private bool _disposed;

        private MacroRunner[] _runners;
        private readonly Dictionary<MacroRunner, Entry> _entries = new Dictionary<MacroRunner, Entry>();
        private readonly Dictionary<string, CachedTemplate> _templates = new Dictionary<string, CachedTemplate>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Rectangle, CaptureBuffer> _buffers = new Dictionary<Rectangle, CaptureBuffer>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // Live readout for the editor, by macro id. Replaced whole each round; read on the UI thread.
        private volatile Dictionary<string, string> _status = Empty;
        private static readonly Dictionary<string, string> Empty = new Dictionary<string, string>();
        private readonly DxgiCapture _dxgi = new DxgiCapture();

        /// <summary>Set while the editor shows an image macro. When false, no live readout text is built at all.</summary>
        public volatile bool WantStatus;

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
            public bool NeedFire;      // appeared (or still there for the re-press time) and not pressed yet
            public long LastFireMs = -1;
            public long SeenSinceMs;
            // Where the icon was last found (screen pixels), so the next check can look there first.
            public Rectangle LastHit;
            public long LastFullMs = -100000;
        }

        private sealed class CachedTemplate
        {
            public DateTime Stamp;
            public List<MatchTemplate> Templates; // the picture, then (if wanted) other sizes
            public int MaxWidth, MaxHeight, MinWidth, MinHeight;
            public string Error;
            public long CheckedMs;
        }

        /// <summary>Sizes tried when "find it at other sizes" is on, most likely first.</summary>
        private static readonly double[] OtherSizes = { 1.0, 0.9, 1.1, 0.8, 1.2 };

        /// <summary>A bitmap and pixel array kept per search area, so checks don't allocate megabytes each time.</summary>
        private sealed class CaptureBuffer
        {
            public Bitmap Bitmap;
        }

        public ScreenWatcher(MacroEngine engine)
        {
            _engine = engine;
        }

        public void Start() => StartThread();

        private void StartThread()
        {
            lock (_threadGate)
            {
                int gen = ++_generation;
                Interlocked.Exchange(ref _lastBeatMs, _clock.ElapsedMilliseconds);
                // Normal priority: below-normal threads can be starved for long stretches while a game keeps the CPU busy.
                _thread = new Thread(() => Loop(gen)) { IsBackground = true, Name = "Screen watcher", Priority = ThreadPriority.Normal };
                _thread.Start();
            }
        }

        /// <summary>
        /// Called from the UI every quarter second. Restarts the loop if its thread died (a stuck thread isn't
        /// replaced, so two loops never touch the same state).
        /// </summary>
        public void CheckHealth()
        {
            lock (_threadGate)
            {
                if (_disposed || _thread == null || _thread.IsAlive) return;
            }
            StartThread();
        }

        /// <summary>A short line for the editor about the macro with this id, or null.</summary>
        public string StatusFor(string macroId)
        {
            string s;
            return macroId != null && _status.TryGetValue(macroId, out s) ? s : null;
        }

        private void Loop(int gen)
        {
            int errorsInARow = 0;
            while (!_stop.WaitOne(0) && gen == Volatile.Read(ref _generation))
            {
                Interlocked.Exchange(ref _lastBeatMs, _clock.ElapsedMilliseconds);
                int sleep = 100;
                try
                {
                    sleep = Tick();
                    errorsInARow = 0;
                }
                catch (Exception)
                {
                    // One bad frame must never stop the watcher. Back off a little if it keeps happening.
                    errorsInARow++;
                    sleep = Math.Min(2000, 100 * errorsInARow);
                }
                _stop.WaitOne(Math.Max(5, sleep));
            }
            if (gen != Volatile.Read(ref _generation)) return; // replaced by a newer loop; leave cleanup to it
            ReleaseAll();
            foreach (var b in _buffers.Values) b.Bitmap.Dispose();
            _buffers.Clear();
            _dxgi.Dispose();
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

            // The live readout is only built while someone is looking at it.
            var status = WantStatus ? new Dictionary<string, string>() : null;
            if (!_engine.On || Paused)
            {
                ReleaseAll();
                if (status != null)
                    foreach (var r0 in runners)
                        if (r0.Macro.Source == TriggerSource.Image)
                            status[r0.Macro.Id] = Paused ? "Paused while you pick." : "Not watching: macros are off.";
                _status = status ?? Empty;
                return 150;
            }

            long now = _clock.ElapsedMilliseconds;
            long nextDue = now + 500;
            var frames = new Dictionary<string, LockedBitmap>();
            try
            {
                nextDue = CheckAll(runners, status, now, nextDue, frames);
            }
            finally
            {
                foreach (var f in frames.Values) f?.Dispose();
            }
            _status = status ?? Empty;
            return (int)Math.Max(5, nextDue - _clock.ElapsedMilliseconds);
        }

        private long CheckAll(MacroRunner[] runners, Dictionary<string, string> status, long now, long nextDue, Dictionary<string, LockedBitmap> frames)
        {
            Rectangle own = OwnWindow;

            for (int i = 0; i < runners.Length; i++)
            {
                var r = runners[i];
                var m = r.Macro;
                if (m.Source != TriggerSource.Image) continue;
                if (!m.Enabled) { if (status != null) status[m.Id] = "Not watching: this macro is off."; continue; }
                if (!m.IsComplete) { if (status != null) status[m.Id] = "Not watching: pick an image and a key to press."; continue; }

                Entry e;
                if (!_entries.TryGetValue(r, out e)) { e = new Entry(); _entries[r] = e; }

                // Profile switched off with its master key: no checks at all. Forget what was seen, so switching
                // it back on presses for an icon that is already showing.
                if (!_engine.ProfileOn(m.ProfileId))
                {
                    Forget(r, e);
                    if (status != null) status[m.Id] = "Not watching: this macro's profile is off.";
                    nextDue = Math.Min(nextDue, now + 250);
                    continue;
                }

                // Limited to one app: don't spend time looking while another app is in front.
                if (!_engine.InTargetApp(m))
                {
                    if (status != null) status[m.Id] = "Waiting for " + m.AppName + " to be the active window.";
                    nextDue = Math.Min(nextDue, now + 250);
                    continue;
                }

                // A press that couldn't start yet (the previous one was still finishing) is retried right away,
                // not dropped.
                if (e.NeedFire) TryFire(r, e, now);

                if (now < e.DueMs)
                {
                    if (status != null) status[m.Id] = StatusFor(m.Id);
                    nextDue = Math.Min(nextDue, e.NeedFire ? now + 20 : e.DueMs);
                    continue;
                }
                e.DueMs = now + m.ScanMs;
                nextDue = Math.Min(nextDue, e.DueMs);

                var t = GetTemplates(m.ImagePath, m.AnySize, now);
                if (t.Templates == null) { if (status != null) status[m.Id] = t.Error; continue; }

                Rectangle area = SearchArea(m);
                if (area.Width < t.MinWidth || area.Height < t.MinHeight)
                {
                    if (status != null) status[m.Id] = "The search area is smaller than the image.";
                    continue;
                }

                double min = e.Presence.Threshold(m.MatchPercent / 100.0);
                MatchResult result = new MatchResult { Score = -1 };
                bool read = false;

                // Look where it was last found first: a small box costs a fraction of a millisecond.
                // The whole area is still searched regularly, so an icon that shows up somewhere else is found too.
                if (!e.LastHit.IsEmpty)
                {
                    int margin = Math.Max(24, Math.Max(t.MaxWidth, t.MaxHeight) / 2);
                    var roi = Rectangle.Intersect(area, Rectangle.Inflate(e.LastHit, margin, margin));
                    if (roi.Width >= t.MaxWidth && roi.Height >= t.MaxHeight)
                    {
                        var src = Frame(frames, roi, own, m.FastCapture);
                        if (src != null)
                        {
                            read = true;
                            result = Offset(ImageMatcher.FindAny(src, t.Templates, min, m.Tolerant), roi);
                        }
                    }
                }
                long fullEvery = Math.Max(m.ScanMs, 600);
                if (!result.Found && (!read || now - e.LastFullMs >= fullEvery))
                {
                    var src = Frame(frames, area, own, m.FastCapture);
                    if (src != null)
                    {
                        read = true;
                        e.LastFullMs = now;
                        var full = Offset(ImageMatcher.FindAny(src, t.Templates, min, m.Tolerant), area);
                        if (full.Found || full.Score > result.Score) result = full;
                    }
                }
                if (!read) { if (status != null) status[m.Id] = "Can't read the screen right now (locked screen or a Windows prompt?)."; continue; }
                if (result.Found) e.LastHit = new Rectangle(result.X, result.Y, result.Width, result.Height);
                int change = e.Presence.Update(result.Found);

                bool once = m.Mode == PlaybackMode.PlayOnce || m.Mode == PlaybackMode.PlayMultipleTimes;
                if (change > 0)
                {
                    e.SeenSinceMs = now;
                    if (once) { e.NeedFire = true; TryFire(r, e, now); }
                    else _engine.SetImageVisible(r, true);
                }
                else if (change < 0)
                {
                    e.NeedFire = false;
                    _engine.SetImageVisible(r, false);
                }
                else if (once && e.Presence.Visible && !e.NeedFire && m.RepressMs > 0 && e.LastFireMs >= 0 && now - e.LastFireMs >= m.RepressMs)
                {
                    // Still showing well after the press: the game probably missed it. Press again.
                    e.NeedFire = true;
                    TryFire(r, e, now);
                }

                if (e.NeedFire) nextDue = Math.Min(nextDue, now + 20);

                if (status == null) continue;
                string best = result.Score < 0 ? "under " + Math.Max(50, m.MatchPercent - 12) + "%" : Pct(result.Score);
                string pressed = e.LastFireMs >= 0 ? " Last press " + Secs(now - e.LastFireMs) + " ago." : "";
                if (e.Presence.Visible)
                    status[m.Id] = "Seen for " + Secs(now - e.SeenSinceMs) + " (match " + best + ")." + pressed +
                        (m.RepressMs > 0 && once ? " Presses again if it stays." : " Waiting for it to go away.");
                else
                    status[m.Id] = "Watching. Best match right now: " + best + " (needs " + m.MatchPercent + "%)." + pressed;
            }

            return nextDue;
        }

        /// <summary>Moves a match found inside <paramref name="rect"/> to screen coordinates.</summary>
        private static MatchResult Offset(MatchResult r, Rectangle rect)
        {
            if (r.Score >= 0) { r.X += rect.X; r.Y += rect.Y; }
            return r;
        }

        /// <summary>One capture per rectangle per round, shared by every macro that looks there.</summary>
        private LockedBitmap Frame(Dictionary<string, LockedBitmap> frames, Rectangle rect, Rectangle own, bool fast)
        {
            string key = rect.ToString() + (fast ? "f" : "");
            LockedBitmap src;
            if (!frames.TryGetValue(key, out src))
            {
                src = Capture(rect, own, fast);
                frames[key] = src;
            }
            return src;
        }

        private void TryFire(MacroRunner r, Entry e, long now)
        {
            if (!_engine.FireImage(r)) return; // still finishing the last press, or macros just went off: retry next round
            e.NeedFire = false;
            e.LastFireMs = now;
        }

        private void Forget(MacroRunner r, Entry e)
        {
            e.NeedFire = false;
            e.LastFireMs = -1;
            if (!e.Presence.Visible) return;
            e.Presence.Reset();
            _engine.SetImageVisible(r, false);
        }

        private static string Pct(double score) => score < 0 ? "none" : Math.Round(score * 100) + "%";

        private static string Secs(long ms) => ms < 10000 ? (ms / 1000.0).ToString("0.0") + " s" : (ms / 1000) + " s";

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

        private CachedTemplate GetTemplates(string path, bool anySize, long now)
        {
            string key = path + "|" + anySize;
            CachedTemplate c;
            // The file's date is checked every few seconds, not on every check.
            if (_templates.TryGetValue(key, out c) && now - c.CheckedMs < 3000) return c;

            DateTime stamp;
            try { stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
            catch { stamp = DateTime.MinValue; }
            if (c != null && c.Stamp == stamp) { c.CheckedMs = now; return c; }

            c = new CachedTemplate { Stamp = stamp, CheckedMs = now };
            if (stamp == DateTime.MinValue) c.Error = "Image file not found. Pick the image again.";
            else
            {
                try
                {
                    var img = LoadPixels(path);
                    var list = new List<MatchTemplate> { new MatchTemplate(img) };
                    if (anySize)
                        foreach (double scale in OtherSizes)
                        {
                            if (scale == 1.0) continue;
                            int w = (int)Math.Round(img.Width * scale), h = (int)Math.Round(img.Height * scale);
                            try { list.Add(new MatchTemplate(img.Resize(w, h))); } catch { /* too small at this size */ }
                        }
                    c.Templates = list;
                    c.MaxWidth = list.Max(x => x.Width); c.MaxHeight = list.Max(x => x.Height);
                    c.MinWidth = list.Min(x => x.Width); c.MinHeight = list.Min(x => x.Height);
                }
                catch (Exception ex) { c.Error = "Can't use this image: " + ex.Message; }
            }
            _templates[key] = c;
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

        public static PixelImage ToPixels(Bitmap bmp, int[] reuse = null)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var px = reuse != null && reuse.Length >= bmp.Width * bmp.Height ? reuse : new int[bmp.Width * bmp.Height];
                if (data.Stride == bmp.Width * 4) Marshal.Copy(data.Scan0, px, 0, bmp.Width * bmp.Height);
                else
                    for (int y = 0; y < bmp.Height; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), px, y * bmp.Width, bmp.Width);
                return new PixelImage(bmp.Width, bmp.Height, px);
            }
            finally { bmp.UnlockBits(data); }
        }

        private LockedBitmap Capture(Rectangle area, Rectangle own, bool fast)
        {
            CaptureBuffer buf;
            if (!_buffers.TryGetValue(area, out buf))
            {
                if (_buffers.Count >= 12)
                {
                    // Areas changed a lot (resolution switches, edits): start over rather than keep old buffers.
                    foreach (var b in _buffers.Values) b.Bitmap.Dispose();
                    _buffers.Clear();
                }
                buf = new CaptureBuffer { Bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb) };
                _buffers[area] = buf;
            }
            bool done = false;
            if (fast)
            {
                done = _dxgi.TryCapture(area, buf.Bitmap);
            }
            if (!done)
            {
                try
                {
                    using (var g = Graphics.FromImage(buf.Bitmap))
                        g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
                }
                catch (Exception)
                {
                    // e.g. the lock screen or a UAC prompt is up
                    return null;
                }
            }
            if (!own.IsEmpty)
            {
                var hit = Rectangle.Intersect(own, area);
                if (!hit.IsEmpty)
                    using (var g = Graphics.FromImage(buf.Bitmap))
                        g.FillRectangle(Brushes.Black, hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height);
            }
            return new LockedBitmap(buf.Bitmap);
        }

        public void Dispose()
        {
            Thread t;
            lock (_threadGate) { _disposed = true; t = _thread; }
            _stop.Set();
            if (t != null && t.IsAlive) t.Join(2000);
        }
    }
}
