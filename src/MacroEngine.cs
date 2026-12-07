using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace AutoClicker
{
    /// <summary>Somewhere to send key presses. The real one is <see cref="InputSender"/>; tests use a fake.</summary>
    public interface IKeyOutput
    {
        void Down(int vk);
        void Up(int vk);
    }

    /// <summary>
    /// Plays one macro. Trigger presses come in on the hook thread and only flip some state and wake the
    /// macro's own worker thread, so the hook never waits and never creates threads. One worker per macro
    /// also means two playbacks of the same macro can never overlap.
    /// </summary>
    public sealed class MacroRunner
    {
        /// <summary>
        /// Told true when this macro starts playing and false when it goes idle. The app uses it to switch the
        /// 1 ms Windows timer on only while something plays.
        /// </summary>
        public static Action<bool> PlayingHint;

        private readonly Macro _m;
        private readonly IKeyOutput _out;
        private readonly Func<bool> _inTargetApp;
        private readonly object _gate = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private Thread _worker;
        private CancellationTokenSource _cts;     // the current playback, or null when idle
        private CancellationTokenSource _busyCts; // the CTS currently in use by PlayOneRun
        private bool _active;                     // a playback is running or about to (what IsPlaying reports)
        private bool _busy;                       // the worker is inside a playback right now
        private bool _retired;                    // replaced by a newer copy of the macro: never start again
        private bool _wakeDisposed;
        private bool _hinted;
        private int _pendingRuns;
        private bool _triggerDown;

        /// <param name="inTargetApp">
        /// Asked before every press. False skips the press, so a macro limited to one app never types into another.
        /// </param>
        public MacroRunner(Macro macro, IKeyOutput output, Func<bool> inTargetApp = null)
        {
            _m = macro;
            _out = output;
            _inTargetApp = inTargetApp ?? (() => true);
        }

        public Macro Macro => _m;

        public bool IsPlaying { get { lock (_gate) return _active; } }

        public bool IsRetired { get { lock (_gate) return _retired; } }

        public void TriggerDown()
        {
            CancellationTokenSource toDispose = null;
            lock (_gate)
            {
                if (_retired || _triggerDown) return; // Windows repeats key-down while a key is held; ignore that.
                _triggerDown = true;

                switch (_m.Mode)
                {
                    case PlaybackMode.PlayOnce:
                    case PlaybackMode.PlayMultipleTimes:
                    case PlaybackMode.WhileHeld:
                        if (!_active) { _pendingRuns = 1; StartLocked(); }
                        break;
                    case PlaybackMode.Toggle:
                        if (_active) toDispose = StopLocked();
                        else { _pendingRuns = 1; StartLocked(); }
                        break;
                    case PlaybackMode.Queue:
                        _pendingRuns++;
                        if (!_active) StartLocked();
                        break;
                }
            }
            toDispose?.Dispose();
        }

        /// <summary>
        /// Starts one playback if nothing is playing. Returns false if it is still busy with the last one
        /// (or this copy was retired), so the caller can try again shortly instead of losing the press.
        /// </summary>
        public bool TryStartOnce()
        {
            lock (_gate)
            {
                if (_retired || _active) return false;
                _pendingRuns = 1;
                StartLocked();
                return true;
            }
        }

        public void TriggerUp()
        {
            CancellationTokenSource toDispose = null;
            lock (_gate)
            {
                _triggerDown = false;
                if (_m.Mode == PlaybackMode.WhileHeld) toDispose = StopLocked();
            }
            toDispose?.Dispose();
        }

        public void Stop()
        {
            CancellationTokenSource toDispose;
            lock (_gate)
            {
                _triggerDown = false;
                toDispose = StopLocked();
            }
            toDispose?.Dispose();
        }

        /// <summary>Stops for good: used when the macro list is replaced, so a stale copy can never start playing.</summary>
        public void Retire()
        {
            CancellationTokenSource toDispose;
            lock (_gate)
            {
                _retired = true;
                _triggerDown = false;
                toDispose = StopLocked();
                if (_worker == null || !_worker.IsAlive)
                {
                    if (!_wakeDisposed) { _wakeDisposed = true; _wake.Dispose(); }
                }
                else if (!_wakeDisposed) _wake.Set(); // let the worker see it and exit
            }
            toDispose?.Dispose();
        }

        /// <summary>Waits until nothing is playing and the last press has been released (used by tests and on exit).</summary>
        public bool WaitIdle(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            lock (_gate)
            {
                while (_active || _busy)
                {
                    long left = timeoutMs - sw.ElapsedMilliseconds;
                    if (left <= 0) return false;
                    Monitor.Wait(_gate, (int)left);
                }
                return true;
            }
        }

        private void StartLocked()
        {
            _cts = new CancellationTokenSource();
            _active = true;
            if (!_hinted) { _hinted = true; Hint(true); }
            if (_worker == null || !_worker.IsAlive)
            {
                _worker = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = "Macro: " + _m.Name,
                };
                _worker.Start();
            }
            if (!_wakeDisposed) _wake.Set();
        }

        private CancellationTokenSource StopLocked()
        {
            _pendingRuns = 0;
            var old = _cts;
            _cts = null;
            if (old != null) old.Cancel();
            SetIdleLocked();
            // Dispose immediately unless WorkerLoop is actively inside PlayOneRun on this exact CTS.
            return !ReferenceEquals(old, _busyCts) ? old : null;
        }

        private void SetIdleLocked()
        {
            _active = false;
            if (_hinted && !_busy) { _hinted = false; Hint(false); }
            Monitor.PulseAll(_gate);
        }

        private static void Hint(bool playing)
        {
            try { PlayingHint?.Invoke(playing); } catch { }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                _wake.WaitOne();
                while (true)
                {
                    CancellationTokenSource cts = null;
                    CancellationToken token = default(CancellationToken);
                    CancellationTokenSource idleCts = null;
                    bool exit = false;
                    lock (_gate)
                    {
                        if (_cts == null || _pendingRuns <= 0)
                        {
                            // Checked and cleared under one lock, so a Queue press can't slip in between.
                            if (_cts != null) { idleCts = _cts; _cts = null; SetIdleLocked(); }
                            if (_retired)
                            {
                                if (_hinted) { _hinted = false; Hint(false); }
                                if (!_wakeDisposed) { _wakeDisposed = true; _wake.Dispose(); }
                                Monitor.PulseAll(_gate);
                                exit = true;
                            }
                        }
                        else
                        {
                            _pendingRuns--;
                            cts = _cts;
                            token = cts.Token;
                            _busy = true;
                            _busyCts = cts;
                        }
                    }
                    if (idleCts != null) idleCts.Dispose();
                    if (exit) return;
                    if (cts == null) break;

                    try { PlayOneRun(token); }
                    finally
                    {
                        bool disposeCts;
                        lock (_gate)
                        {
                            _busy = false;
                            _busyCts = null;
                            disposeCts = !ReferenceEquals(cts, _cts);
                            if (!_active && _hinted) { _hinted = false; Hint(false); }
                            Monitor.PulseAll(_gate);
                        }
                        if (disposeCts) cts.Dispose();
                    }
                }
            }
        }

        private void PlayOneRun(CancellationToken token)
        {
            int presses = _m.PressesPerRun; // -1 means until stopped
            long delay = _m.DelayMs;
            int hold = _m.EffectiveHoldMs;
            var sw = Stopwatch.StartNew();
            long slot = 0;
            long done = 0;

            while (presses < 0 || done < presses)
            {
                if (!WaitUntil(sw, slot * delay, token)) return;

                long now = sw.ElapsedMilliseconds;
                if (now - slot * delay > delay) slot = now / delay; // fell far behind (PC slept): resync, don't burst

                // Switched to another app mid-playback: skip this press but keep the rhythm, so it carries on
                // when you switch back (and a "play N times" run never finishes inside the wrong window).
                if (_inTargetApp()) Press(hold);
                slot++;
                done++;
            }

            // Wait out the last gap so the next playback keeps the same rhythm.
            WaitUntil(sw, slot * delay, token);
        }

        /// <summary>Returns false if playback was stopped while waiting.</summary>
        private static bool WaitUntil(Stopwatch sw, long dueMs, CancellationToken token)
        {
            if (token.IsCancellationRequested) return false;
            long wait = dueMs - sw.ElapsedMilliseconds;
            if (wait <= 0) return true;
            return !token.WaitHandle.WaitOne((int)Math.Min(wait, int.MaxValue));
        }

        private void Press(int holdMs)
        {
            _out.Down(_m.OutputKey);
            try
            {
                // Not cancellable on purpose: a press always gets its release, so no key is left stuck down.
                if (holdMs > 0) Thread.Sleep(holdMs);
            }
            finally
            {
                _out.Up(_m.OutputKey);
            }
        }
    }

    /// <summary>The live on/off state of one profile. Flipped by its master key on the hook thread.</summary>
    public sealed class ProfileSwitch
    {
        public readonly string Id, AppName;
        public readonly int ToggleKey;
        public readonly int ClickPauseMs;
        public volatile bool On;
        private long _pauseUntilMs = long.MinValue;

        public ProfileSwitch(string id, string appName, int toggleKey, bool on, int clickPauseMs = 0)
        {
            Id = id;
            AppName = Macro.CleanApp(appName);
            ToggleKey = toggleKey;
            ClickPauseMs = clickPauseMs > 0 ? clickPauseMs : 0;
            On = on;
        }

        public void TriggerClickPause(long nowMs)
        {
            if (ClickPauseMs > 0) Interlocked.Exchange(ref _pauseUntilMs, nowMs + ClickPauseMs);
        }

        public bool IsClickPaused(long nowMs) => ClickPauseMs > 0 && nowMs < Interlocked.Read(ref _pauseUntilMs);
    }

    /// <summary>Matches trigger keys to macros and decides whether to block the trigger.</summary>
    public sealed class MacroEngine
    {
        private volatile Dictionary<string, ProfileSwitch> _profiles = new Dictionary<string, ProfileSwitch>();

        /// <summary>A profile was switched by its master key (raised on the hook thread): profile id, now on.</summary>
        public event Action<string, bool> ProfileToggled;

        /// <summary>
        /// Sets the profiles and all their macros. A profile that already existed keeps its live on/off state
        /// (the master key may have flipped it since the list was last saved); a new one starts as saved.
        /// </summary>
        public void SetProfiles(IEnumerable<Profile> profiles)
        {
            var old = _profiles;
            var map = new Dictionary<string, ProfileSwitch>();
            var macros = new List<Macro>();
            foreach (var p in profiles)
            {
                p.Sync();
                ProfileSwitch prev;
                bool on = old.TryGetValue(p.Id, out prev) ? prev.On : p.Enabled;
                map[p.Id] = new ProfileSwitch(p.Id, p.AppName, p.ToggleKey, on, p.ClickPauseMs);
                macros.AddRange(p.Macros);
            }
            _profiles = map;
            SetMacros(macros);
            foreach (var r in _runners) if (!ProfileOn(r.Macro.ProfileId)) r.Stop();
        }

        /// <summary>True when the profile is on. Macros outside any profile are always on.</summary>
        public bool ProfileOn(string profileId)
        {
            if (string.IsNullOrEmpty(profileId)) return true;
            ProfileSwitch p;
            return !_profiles.TryGetValue(profileId, out p) || p.On;
        }

        /// <summary>True during the brief Left Click pulse pause window for this profile.</summary>
        public bool ProfileClickPaused(string profileId)
        {
            if (string.IsNullOrEmpty(profileId)) return false;
            ProfileSwitch p;
            return _profiles.TryGetValue(profileId, out p) && p.IsClickPaused(_nowMs());
        }

        private void PauseProfilesOnClick()
        {
            long now = 0;
            bool nowRead = false;
            string front = null;
            bool frontRead = false;
            foreach (var p in _profiles.Values)
            {
                if (p.ClickPauseMs <= 0 || !p.On) continue;
                if (p.AppName.Length > 0)
                {
                    if (!frontRead) { front = _foregroundApp(); frontRead = true; }
                    if (!Macro.SameApp(front, p.AppName)) continue;
                }
                if (!nowRead) { now = _nowMs(); nowRead = true; }
                p.TriggerClickPause(now);
            }
        }

        /// <summary>Switches a profile on or off. Off stops everything it was playing.</summary>
        public void SetProfileOn(string profileId, bool on)
        {
            ProfileSwitch p;
            if (string.IsNullOrEmpty(profileId) || !_profiles.TryGetValue(profileId, out p)) return;
            p.On = on;
            if (!on)
                foreach (var r in _runners)
                    if (r.Macro.ProfileId == profileId) r.Stop();
            PlayingChanged?.Invoke();
        }

        /// <summary>The master keys: flips every profile using this key whose app is in front. True if any flipped.</summary>
        private bool ToggleProfiles(int vk)
        {
            bool any = false;
            string front = null;
            bool frontRead = false;
            foreach (var p in _profiles.Values)
            {
                if (p.ToggleKey == 0 || p.ToggleKey != vk) continue;
                if (p.AppName.Length > 0)
                {
                    if (!frontRead) { front = _foregroundApp(); frontRead = true; }
                    if (!Macro.SameApp(front, p.AppName)) continue;
                }
                bool on = !p.On;
                SetProfileOn(p.Id, on);
                ProfileToggled?.Invoke(p.Id, on);
                any = true;
            }
            return any;
        }

        /// <summary>Whether this macro may start right now: macros on, macro and its profile on, its app in front.</summary>
        public bool CanStart(Macro m) => _on && m.Enabled && m.IsComplete && ProfileOn(m.ProfileId) && InTargetApp(m);

        private readonly IKeyOutput _out;
        private volatile MacroRunner[] _runners = new MacroRunner[0];
        private volatile bool _on = true;
        // Keys currently physically held down (prevents OS key-repeat from re-toggling profiles),
        // and keys whose key-down we blocked so we block the matching key-up too. Hook thread only.
        private readonly HashSet<int> _keysDown = new HashSet<int>();
        private readonly HashSet<int> _blockedDown = new HashSet<int>();

        private readonly Func<string> _foregroundApp;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<long> _nowMs;

        /// <param name="foregroundApp">Returns the file name (like "game.exe") of the app in front, or null if unknown.</param>
        /// <param name="clockMs">Optional monotonic millisecond clock (used by tests).</param>
        public MacroEngine(IKeyOutput output, Func<string> foregroundApp = null, Func<long> clockMs = null)
        {
            _out = output;
            _foregroundApp = foregroundApp ?? (() => null);
            _nowMs = clockMs ?? (() => _clock.ElapsedMilliseconds);
        }

        /// <summary>True when the macro isn't limited to an app, or its app is the one in front right now.</summary>
        public bool InTargetApp(Macro m)
        {
            if (!m.HasApp) return true;
            return Macro.SameApp(_foregroundApp(), m.AppName);
        }

        public event Action PlayingChanged;

        public bool On
        {
            get { return _on; }
            set
            {
                _on = value;
                if (!value) StopAll();
            }
        }

        /// <summary>
        /// Replaces the macro list. A macro whose playback settings didn't change keeps its runner, so it keeps
        /// playing through unrelated edits. Every other old runner is retired: stopped, and unable to start
        /// again even if another thread still holds it.
        /// </summary>
        public void SetMacros(IEnumerable<Macro> macros)
        {
            var old = new List<MacroRunner>(_runners);
            var list = new List<MacroRunner>();
            foreach (var m in macros)
            {
                var copy = m.Clone();
                copy.Normalize();
                string key = copy.PlaybackKey();
                int reuse = old.FindIndex(r => r.Macro.Id == copy.Id && r.Macro.PlaybackKey() == key && !r.IsRetired);
                if (reuse >= 0)
                {
                    var keep = old[reuse];
                    old.RemoveAt(reuse);
                    keep.Macro.Name = copy.Name; // the name isn't part of playback
                    list.Add(keep);
                }
                else list.Add(new MacroRunner(copy, _out, () => InTargetApp(copy) && ProfileOn(copy.ProfileId) && !ProfileClickPaused(copy.ProfileId)));
            }
            _runners = list.ToArray();
            lock (_retiredGate)
            {
                // Retired runners may still be finishing a press; keep them until idle so exit can wait for them.
                _retiredRunners.RemoveAll(r => !r.IsPlaying && r.WaitIdle(0));
                foreach (var r in old) { r.Retire(); _retiredRunners.Add(r); }
            }
        }

        private readonly object _retiredGate = new object();
        private readonly List<MacroRunner> _retiredRunners = new List<MacroRunner>();

        /// <summary>The current macros, in the same order as the list they were set from.</summary>
        public MacroRunner[] Runners => _runners;

        /// <summary>
        /// Image triggers: the icon appearing counts as the trigger going down, and it going away as the
        /// trigger coming up. So "Play once" presses once per appearance, and "While held" repeats while it shows.
        /// </summary>
        public void SetImageVisible(MacroRunner r, bool visible)
        {
            if (visible)
            {
                if (!CanStart(r.Macro)) return;
                r.TriggerDown();
            }
            else r.TriggerUp();
            PlayingChanged?.Invoke();
        }

        /// <summary>
        /// Image triggers in "play once" / "play multiple times": plays one run now. Returns false if it
        /// couldn't start yet (macros off, wrong app in front, or the previous run is still finishing).
        /// </summary>
        public bool FireImage(MacroRunner r)
        {
            if (!CanStart(r.Macro) || ProfileClickPaused(r.Macro.ProfileId)) return false;
            bool started = r.TryStartOnce();
            if (started) PlayingChanged?.Invoke();
            return started;
        }

        public void StopAll()
        {
            foreach (var r in _runners) r.Stop();
        }

        /// <summary>Waits for every runner, including just-replaced ones still releasing a key.</summary>
        public void WaitAllIdle(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            foreach (var r in _runners)
            {
                int left = (int)Math.Max(0, timeoutMs - sw.ElapsedMilliseconds);
                r.WaitIdle(left);
            }
            MacroRunner[] retired;
            lock (_retiredGate) retired = _retiredRunners.ToArray();
            foreach (var r in retired)
            {
                int left = (int)Math.Max(0, timeoutMs - sw.ElapsedMilliseconds);
                r.WaitIdle(left);
            }
        }

        public int PlayingCount
        {
            get
            {
                int n = 0;
                foreach (var r in _runners) if (r.IsPlaying) n++;
                return n;
            }
        }

        /// <summary>Called for every real (not injected) key or mouse button event. Returns true to block it.</summary>
        public bool HandleInput(int vk, bool down)
        {
            if (!down)
            {
                _keysDown.Remove(vk);
                // A key-up is blocked only when we blocked its key-down; otherwise Windows would think the key is stuck.
                bool wasBlocked = _blockedDown.Remove(vk);
                Dispatch(vk, false);
                return wasBlocked;
            }
            // Ignore OS keyboard auto-repeat while a key is held down so master keys never flip ON/OFF repeatedly.
            if (!_keysDown.Add(vk)) return _blockedDown.Contains(vk);
            if (!_on) return false;

            // Fresh physical Left Click down: pulse-pause active profiles that configured ClickPauseMs,
            // while letting the click itself pass straight through to the game.
            if (vk == KeyNames.VK_LBUTTON) PauseProfilesOnClick();

            // A profile's master key is also the trigger of every key macro in it: the press that switches the
            // profile on starts them, and the press that switches it off stops everything. The profile is flipped
            // first, so the macros below see its new state.
            if (ToggleProfiles(vk))
            {
                Dispatch(vk, true);
                _blockedDown.Add(vk);
                return true;
            }

            bool block = Dispatch(vk, true);
            if (block) _blockedDown.Add(vk);
            return block;
        }

        private bool Dispatch(int vk, bool down)
        {
            bool block = false;
            bool any = false;
            foreach (var r in _runners)
            {
                var m = r.Macro;
                if (m.Source != TriggerSource.Key || !m.Enabled || !m.IsComplete || m.TriggerKey != vk) continue;
                // Limited to an app that isn't in front: the key does its normal job and nothing plays.
                // Key-ups always go through, so "while held" still stops if you switched apps while holding.
                if (down && (!ProfileOn(m.ProfileId) || !InTargetApp(m))) continue;
                any = true;
                if (down) r.TriggerDown(); else r.TriggerUp();
                if (m.BlockTrigger) block = true;
            }
            if (any) PlayingChanged?.Invoke();
            return block;
        }
    }
}
