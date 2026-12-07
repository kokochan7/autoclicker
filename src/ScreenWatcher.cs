using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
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
        private struct FrameKey : IEquatable<FrameKey>
        {
            public readonly Rectangle Area;
            public readonly bool Fast;

            public FrameKey(Rectangle area, bool fast) { Area = area; Fast = fast; }
            public bool Equals(FrameKey other) => Area == other.Area && Fast == other.Fast;
            public override bool Equals(object obj) => obj is FrameKey k && Equals(k);
            public override int GetHashCode() => (Area.GetHashCode() * 397) ^ (Fast ? 1 : 0);
        }

        private readonly MacroEngine _engine;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly WaitHandle[] _waits;
        private readonly object _threadGate = new object();
        private Thread _thread;
        private int _generation;      // bumped on restart, so an old loop knows to quit
        private long _lastBeatMs;     // when the loop last went round, for the watchdog
        private bool _disposed;

        private MacroRunner[] _runners;
        private readonly Dictionary<MacroRunner, Entry> _entries = new Dictionary<MacroRunner, Entry>();
        private readonly Dictionary<string, CachedTemplate> _templates = new Dictionary<string, CachedTemplate>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<FrameKey, CaptureBuffer> _buffers = new Dictionary<FrameKey, CaptureBuffer>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // Live readout for the editor, by macro id. Replaced whole each round; read on the UI thread.
        private volatile Dictionary<string, string> _status = Empty;
        private static readonly Dictionary<string, string> Empty = new Dictionary<string, string>();
        private readonly DxgiCapture _dxgi = new DxgiCapture();

        /// <summary>Set while the editor shows an image macro. When false, no live readout text is built at all.</summary>
        public volatile bool WantStatus;

        /// <summary>The app's own window, blanked out of captures only if WDA_EXCLUDEFROMCAPTURE isn't supported.</summary>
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

        /// <summary>
        /// Sizes tried when "find it at other sizes" is on. Ordered so 1.0 goes first and adjacent scales
        /// often share the same coarse downscale factor (reusing the shrunk screen and summed-area table).
        /// </summary>
        private static readonly double[] OtherSizes = { 1.0, 1.1, 0.9, 0.8, 1.2 };

        /// <summary>A bitmap kept per search area + capture mode, so checks don't allocate megabytes each time.</summary>
        private sealed class CaptureBuffer
        {
            public Bitmap Bitmap;
            public ulong DxgiSeq;
        }

        public ScreenWatcher(MacroEngine engine)
        {
            _engine = engine;
            _waits = new WaitHandle[] { _stop, _wake };
        }

        public void Start() => StartThread();

        /// <summary>Wakes the watcher loop immediately (called after settings/profile/master changes).</summary>
        public void Wake()
        {
            try { if (!_disposed) _wake.Set(); } catch (ObjectDisposedException) { }
        }

        private void StartThread()
        {
            lock (_threadGate)
            {
                if (_disposed) return;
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
                if (WaitHandle.WaitAny(_waits, Math.Max(5, sleep)) == 0) break;
            }
            if (gen != Volatile.Read(ref _generation)) return; // replaced by a newer loop; leave cleanup to it
            ReleaseAll();
            DisposeBuffers();
            _dxgi.Dispose();
        }

        private void DisposeBuffers()
        {
            foreach (var b in _buffers.Values) b.Bitmap.Dispose();
            _buffers.Clear();
        }

        /// <summary>Checks every image macro that is due. Returns how long to sleep before the next one.</summary>
        private int Tick()
        {
            var runners = _engine.Runners;
            if (!ReferenceEquals(runners, _runners))
            {
                // Carry "already seen" state by Macro.Id (not array index) so adding/deleting/moving
                // unrelated macros never resets or mixes up another image macro's state.
                var byId = new Dictionary<string, (Macro m, Entry e)>();
                foreach (var kv in _entries)
                    if (!string.IsNullOrEmpty(kv.Key.Macro.Id))
                        byId[kv.Key.Macro.Id] = (kv.Key.Macro, kv.Value);

                var carried = new Dictionary<MacroRunner, Entry>();
                for (int i = 0; i < runners.Length; i++)
                {
                    var r = runners[i];
                    (Macro m, Entry e) prev;
                    if (!string.IsNullOrEmpty(r.Macro.Id) && byId.TryGetValue(r.Macro.Id, out prev) &&
                        string.Equals(prev.m.ImagePath, r.Macro.ImagePath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (prev.m.AreaX != r.Macro.AreaX || prev.m.AreaY != r.Macro.AreaY ||
                            prev.m.AreaWidth != r.Macro.AreaWidth || prev.m.AreaHeight != r.Macro.AreaHeight ||
                            prev.m.AreaRelative != r.Macro.AreaRelative ||
                            prev.m.AreaRefWidth != r.Macro.AreaRefWidth || prev.m.AreaRefHeight != r.Macro.AreaRefHeight)
                            prev.e.LastHit = Rectangle.Empty;
                        prev.e.DueMs = 0;
                        carried[r] = prev.e;
                    }
                }
                _runners = runners;
                _entries.Clear();
                foreach (var kv in carried) _entries[kv.Key] = kv.Value;

                PruneTemplates(runners);
            }

            // Only prune capture buffers between ticks when no LockedBitmap holds a pointer into them.
            if (_buffers.Count >= 16) DisposeBuffers();

            bool anyImageMacro = false;
            for (int i = 0; i < runners.Length; i++)
                if (runners[i].Macro.Source == TriggerSource.Image) { anyImageMacro = true; break; }

            // The live readout is only built while someone is looking at it.
            var status = WantStatus ? new Dictionary<string, string>() : null;
            if (!anyImageMacro)
            {
                ReleaseAll();
                if (_buffers.Count > 0) DisposeBuffers();
                _status = status ?? Empty;
                return 5000; // dormant until Wake()
            }

            if (!_engine.On || Paused)
            {
                ReleaseAll();
                if (status != null)
                    foreach (var r0 in runners)
                        if (r0.Macro.Source == TriggerSource.Image)
                            status[r0.Macro.Id] = Paused ? "Paused" : "Macros off";
                _status = status ?? Empty;
                return 2000; // wakes immediately via Wake() when toggled back on
            }

            long now = _clock.ElapsedMilliseconds;
            long nextDue = now + 2000;
            var frames = new Dictionary<FrameKey, LockedBitmap>();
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

        private void PruneTemplates(MacroRunner[] runners)
        {
            if (_templates.Count <= 16) return;
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in runners)
                if (r.Macro.Source == TriggerSource.Image && !string.IsNullOrEmpty(r.Macro.ImagePath))
                    live.Add(r.Macro.ImagePath + "|" + r.Macro.AnySize);
            foreach (var k in _templates.Keys.ToList())
                if (!live.Contains(k)) _templates.Remove(k);
        }

        private long CheckAll(MacroRunner[] runners, Dictionary<string, string> status, long now, long nextDue, Dictionary<FrameKey, LockedBitmap> frames)
        {
            Rectangle own = OwnWindow;

            for (int i = 0; i < runners.Length; i++)
            {
                var r = runners[i];
                var m = r.Macro;
                if (m.Source != TriggerSource.Image) continue;
                if (!m.Enabled) { if (status != null) status[m.Id] = "Macro off"; continue; }
                if (!m.IsComplete) { if (status != null) status[m.Id] = "Set image and output key"; continue; }

                Entry e;
                if (!_entries.TryGetValue(r, out e)) { e = new Entry(); _entries[r] = e; }

                // Profile switched off with its master key: no checks at all. Forget what was seen, so switching
                // it back on presses for an icon that is already showing.
                if (!_engine.ProfileOn(m.ProfileId))
                {
                    Forget(r, e);
                    if (status != null) status[m.Id] = "Profile off";
                    nextDue = Math.Min(nextDue, now + 500);
                    continue;
                }

                // Limited to one app: don't spend time looking while another app is in front.
                if (!_engine.InTargetApp(m))
                {
                    if (status != null) status[m.Id] = "Waiting for " + m.AppName;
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
                    if (status != null) status[m.Id] = "Area smaller than image";
                    continue;
                }

                double min = e.Presence.Threshold(m.MatchPercent / 100.0);
                MatchResult result = new MatchResult { Score = -1 };
                bool read = false;

                // Look where it was last found first: a small box costs a fraction of a millisecond.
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
                // If the icon was currently visible and disappeared from LastHit, verify across the whole area
                // immediately so a moving icon doesn't falsely count as gone and double-fire.
                bool needFull = !result.Found && (!read || e.Presence.Visible || now - e.LastFullMs >= fullEvery);
                if (needFull)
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
                if (!read) { if (status != null) status[m.Id] = "Screen unavailable"; continue; }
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
                string best = result.Score < 0 ? "<" + Math.Max(50, m.MatchPercent - 12) + "%" : Pct(result.Score);
                string pressed = e.LastFireMs >= 0 ? " · pressed " + Secs(now - e.LastFireMs) + " ago" : "";
                if (e.Presence.Visible)
                    status[m.Id] = "Seen " + Secs(now - e.SeenSinceMs) + " · " + best + pressed;
                else
                    status[m.Id] = "Watching · " + best + " / " + m.MatchPercent + "%" + pressed;
            }

            return nextDue;
        }

        /// <summary>Moves a match found inside <paramref name="rect"/> to screen coordinates.</summary>
        private static MatchResult Offset(MatchResult r, Rectangle rect)
        {
            if (r.Score >= 0) { r.X += rect.X; r.Y += rect.Y; }
            return r;
        }

        /// <summary>One capture per rectangle + mode per round, shared by every macro that looks there.</summary>
        private LockedBitmap Frame(Dictionary<FrameKey, LockedBitmap> frames, Rectangle rect, Rectangle own, bool fast)
        {
            var key = new FrameKey(rect, fast);
            LockedBitmap src;
            if (!frames.TryGetValue(key, out src))
            {
                src = Capture(key, own);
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

        private static string Secs(long ms) => ms < 10000 ? (ms / 1000.0).ToString("0.0") + "s" : (ms / 1000) + "s";

        private void ReleaseAll()
        {
            foreach (var kv in _entries)
            {
                kv.Value.NeedFire = false;
                if (kv.Value.Presence.Visible)
                {
                    kv.Value.Presence.Reset();
                    _engine.SetImageVisible(kv.Key, false);
                }
            }
        }

        private static Rectangle SearchArea(Macro m)
        {
            var all = SystemInformation.VirtualScreen;
            if (!m.HasArea) return all;
            Rectangle win = Rectangle.Empty;
            bool hasWin = m.AreaRelative && m.HasApp && ForegroundApp.TryGetCurrentWindowBounds(out win);
            int x, y, w, h;
            m.ResolveArea(all.X, all.Y, all.Width, all.Height, hasWin, win.X, win.Y, win.Width, win.Height, out x, out y, out w, out h);
            return new Rectangle(x, y, w, h);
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
            if (stamp == DateTime.MinValue) c.Error = "Image file missing";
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
                catch (Exception ex) { c.Error = "Invalid image: " + ex.Message; }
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

        private LockedBitmap Capture(FrameKey key, Rectangle own)
        {
            Rectangle area = key.Area;
            CaptureBuffer buf;
            if (!_buffers.TryGetValue(key, out buf))
            {
                buf = new CaptureBuffer { Bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb) };
                _buffers[key] = buf;
            }
            bool done = false;
            if (key.Fast)
            {
                // If OwnWindow fallback blanking is needed, force fresh copy so black fill doesn't persist across frames.
                if (!own.IsEmpty && !Rectangle.Intersect(own, area).IsEmpty) buf.DxgiSeq = 0;
                done = _dxgi.TryCapture(area, buf.Bitmap, ref buf.DxgiSeq);
            }
            if (!done)
            {
                buf.DxgiSeq = 0;
                try
                {
                    using (var g = Graphics.FromImage(buf.Bitmap))
                    {
                        g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
                        if (!own.IsEmpty)
                        {
                            var hit = Rectangle.Intersect(own, area);
                            if (!hit.IsEmpty)
                                g.FillRectangle(Brushes.Black, hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height);
                        }
                    }
                }
                catch (Exception)
                {
                    // e.g. the lock screen or a UAC prompt is up
                    return null;
                }
            }
            else if (!own.IsEmpty)
            {
                var hit = Rectangle.Intersect(own, area);
                if (!hit.IsEmpty)
                {
                    buf.DxgiSeq = 0;
                    using (var g = Graphics.FromImage(buf.Bitmap))
                        g.FillRectangle(Brushes.Black, hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height);
                }
            }
            return new LockedBitmap(buf.Bitmap);
        }

        public void Dispose()
        {
            Thread t;
            lock (_threadGate) { _disposed = true; t = _thread; }
            _stop.Set();
            bool exited = t == null || !t.IsAlive || t.Join(2000);
            if (exited)
            {
                _stop.Dispose();
                _wake.Dispose();
            }
        }
    }
}
