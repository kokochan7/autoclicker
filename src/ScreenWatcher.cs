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
        private bool _captureFailing;

        // Live readout for the editor, by macro index. Written here, read on the UI thread.
        private volatile string[] _status = new string[0];

        /// <summary>The app's own window, blanked out of every capture so its preview never counts as a match.</summary>
        public Rectangle OwnWindow { get { lock (_windowGate) return _ownWindow; } set { lock (_windowGate) _ownWindow = value; } }
        private Rectangle _ownWindow;
        private readonly object _windowGate = new object();

        /// <summary>Set while the user is picking an area or capturing an image.</summary>
        public volatile bool Paused;

        /// <summary>How many times the watchdog had to restart the loop (shown in the log).</summary>
        public int Restarts { get; private set; }

        private sealed class Entry
        {
            public readonly ImagePresence Presence = new ImagePresence();
            public long DueMs;
            public bool NeedFire;      // appeared (or still there for the re-press time) and not pressed yet
            public long LastFireMs = -1;
            public long SeenSinceMs;
            public int Presses;
            // Match statistics for the log, reset every minute.
            public double MinScore = 2, MaxScore = -2, SumScore;
            public int Checks, Found;
            public long StatsSinceMs;
        }

        private sealed class CachedTemplate
        {
            public DateTime Stamp;
            public MatchTemplate Template;
            public string Error;
        }

        /// <summary>A bitmap and pixel array kept per search area, so checks don't allocate megabytes each time.</summary>
        private sealed class CaptureBuffer
        {
            public Bitmap Bitmap;
            public int[] Pixels;
        }

        public ScreenWatcher(MacroEngine engine)
        {
            _engine = engine;
        }

        public void Start()
        {
            ImageLog.Write("Screen watcher started.");
            StartThread();
        }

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
        /// Called from the UI every quarter second. Restarts the loop if its thread died, and logs if it has
        /// gone quiet (a stuck thread isn't replaced, so two loops never touch the same state).
        /// </summary>
        public void CheckHealth()
        {
            lock (_threadGate)
            {
                if (_disposed || _thread == null) return;
                long quiet = _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastBeatMs);
                if (_thread.IsAlive)
                {
                    if (quiet > 10000 && !_quietLogged) { _quietLogged = true; ImageLog.Write("Watcher hasn't gone round for " + quiet / 1000 + " s."); }
                    else if (quiet < 10000) _quietLogged = false;
                    return;
                }
                Restarts++;
                ImageLog.Write("Watcher stopped unexpectedly. Restarting it (restart #" + Restarts + ").");
            }
            StartThread();
        }

        private bool _quietLogged;

        /// <summary>A short line for the editor about macro number <paramref name="index"/>, or null.</summary>
        public string StatusFor(int index)
        {
            var s = _status;
            return index >= 0 && index < s.Length ? s[index] : null;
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
                catch (Exception ex)
                {
                    // One bad frame must never stop the watcher. Log it, and back off a little if it keeps happening.
                    errorsInARow++;
                    if (errorsInARow <= 3 || errorsInARow % 100 == 0)
                        ImageLog.Write("Error while checking the screen (" + errorsInARow + " in a row): " + ex.GetType().Name + ": " + ex.Message);
                    sleep = Math.Min(2000, 100 * errorsInARow);
                }
                _stop.WaitOne(Math.Max(5, sleep));
            }
            if (gen != Volatile.Read(ref _generation)) return; // replaced by a newer loop; leave cleanup to it
            ReleaseAll();
            foreach (var b in _buffers.Values) b.Bitmap.Dispose();
            _buffers.Clear();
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
                if (!_entries.TryGetValue(r, out e)) { e = new Entry { StatsSinceMs = now }; _entries[r] = e; }

                // Limited to one app: don't spend time looking while another app is in front.
                if (!_engine.InTargetApp(m))
                {
                    status[i] = "Waiting for " + m.AppName + " to be the active window.";
                    nextDue = Math.Min(nextDue, now + 250);
                    continue;
                }

                // A press that couldn't start yet (the previous one was still finishing) is retried right away,
                // not dropped.
                if (e.NeedFire) TryFire(r, e, now);

                string previous = StatusFor(i);
                if (now < e.DueMs)
                {
                    status[i] = previous;
                    nextDue = Math.Min(nextDue, e.NeedFire ? now + 20 : e.DueMs);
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
                if (frame == null) { status[i] = "Can't read the screen right now (locked screen or a Windows prompt?)."; continue; }

                double min = m.MatchPercent / 100.0;
                var result = ImageMatcher.Find(frame, t.Template, e.Presence.Threshold(min));
                int change = e.Presence.Update(result.Found);
                Track(m, e, result, now);

                bool once = m.Mode == PlaybackMode.PlayOnce || m.Mode == PlaybackMode.PlayMultipleTimes;
                if (change > 0)
                {
                    e.SeenSinceMs = now;
                    ImageLog.Write(m.Name + ": icon appeared (match " + Pct(result.Score) + ").");
                    if (once) { e.NeedFire = true; TryFire(r, e, now); }
                    else _engine.SetImageVisible(r, true);
                }
                else if (change < 0)
                {
                    ImageLog.Write(m.Name + ": icon went away after " + Secs(now - e.SeenSinceMs) + ".");
                    e.NeedFire = false;
                    _engine.SetImageVisible(r, false);
                }
                else if (once && e.Presence.Visible && !e.NeedFire && m.RepressMs > 0 && e.LastFireMs >= 0 && now - e.LastFireMs >= m.RepressMs)
                {
                    // Still showing well after the press: the game probably missed it. Press again.
                    ImageLog.Write(m.Name + ": icon still showing " + Secs(now - e.LastFireMs) + " after the press. Pressing again.");
                    e.NeedFire = true;
                    TryFire(r, e, now);
                }

                if (e.NeedFire) nextDue = Math.Min(nextDue, now + 20);

                string best = result.Score < 0 ? "under " + Math.Max(50, m.MatchPercent - 12) + "%" : Pct(result.Score);
                string pressed = e.LastFireMs >= 0 ? " Last press " + Secs(now - e.LastFireMs) + " ago." : "";
                if (e.Presence.Visible)
                    status[i] = "Seen for " + Secs(now - e.SeenSinceMs) + " (match " + best + ")." + pressed +
                        (m.RepressMs > 0 && once ? " Presses again if it stays." : " Waiting for it to go away.");
                else
                    status[i] = "Watching. Best match right now: " + best + " (needs " + m.MatchPercent + "%)." + pressed;
            }

            _status = status;
            return (int)Math.Max(5, nextDue - _clock.ElapsedMilliseconds);
        }

        private void TryFire(MacroRunner r, Entry e, long now)
        {
            if (!_engine.FireImage(r)) return; // still finishing the last press, or macros just went off: retry next round
            e.NeedFire = false;
            e.LastFireMs = now;
            e.Presses++;
            ImageLog.Write(r.Macro.Name + ": pressed " + KeyNames.Name(r.Macro.OutputKey) + " (press #" + e.Presses + ").");
        }

        /// <summary>Collects match scores and writes a one-line summary to the log every minute.</summary>
        private static void Track(Macro m, Entry e, MatchResult result, long now)
        {
            double s = Math.Max(0, result.Score);
            e.Checks++;
            if (result.Found) e.Found++;
            e.SumScore += s;
            e.MinScore = Math.Min(e.MinScore, s);
            e.MaxScore = Math.Max(e.MaxScore, s);
            if (now - e.StatsSinceMs < 60000) return;
            ImageLog.Write(m.Name + ": last minute " + e.Checks + " checks, matched " + e.Found + ", best match low " +
                Pct(e.MinScore) + " / avg " + Pct(e.SumScore / e.Checks) + " / high " + Pct(e.MaxScore) +
                ", needs " + m.MatchPercent + "%. " + (e.Presence.Visible ? "Currently seen." : "Currently not seen."));
            e.Checks = e.Found = 0;
            e.SumScore = 0;
            e.MinScore = 2;
            e.MaxScore = -2;
            e.StatsSinceMs = now;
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

        private PixelImage Capture(Rectangle area, Rectangle own)
        {
            CaptureBuffer buf;
            if (!_buffers.TryGetValue(area, out buf))
            {
                if (_buffers.Count >= 8)
                {
                    // Areas changed a lot (resolution switches, edits): start over rather than keep old buffers.
                    foreach (var b in _buffers.Values) b.Bitmap.Dispose();
                    _buffers.Clear();
                }
                buf = new CaptureBuffer { Bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb) };
                _buffers[area] = buf;
            }
            try
            {
                using (var g = Graphics.FromImage(buf.Bitmap))
                    g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
                if (_captureFailing) { _captureFailing = false; ImageLog.Write("Screen capture works again."); }
            }
            catch (Exception ex)
            {
                // e.g. the lock screen or a UAC prompt is up
                if (!_captureFailing) { _captureFailing = true; ImageLog.Write("Can't capture the screen: " + ex.Message); }
                return null;
            }
            var frame = ToPixels(buf.Bitmap, buf.Pixels);
            buf.Pixels = frame.Px;
            if (!own.IsEmpty)
            {
                var hit = Rectangle.Intersect(own, area);
                if (!hit.IsEmpty) frame.Fill(hit.X - area.X, hit.Y - area.Y, hit.Width, hit.Height, unchecked((int)0xFF000000));
            }
            return frame;
        }

        public void Dispose()
        {
            Thread t;
            lock (_threadGate) { _disposed = true; t = _thread; }
            _stop.Set();
            if (t != null && t.IsAlive) t.Join(2000);
            ImageLog.Write("Screen watcher stopped.");
        }
    }
}
