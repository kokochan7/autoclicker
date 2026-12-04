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
    /// Plays one macro. Trigger presses come in on the hook thread; playback runs on its own thread
    /// so the hook never waits.
    /// </summary>
    public sealed class MacroRunner
    {
        private readonly Macro _m;
        private readonly IKeyOutput _out;
        private readonly object _gate = new object();

        private CancellationTokenSource _cts;
        private Thread _thread;      // the playback thread that is currently "live", or null
        private Thread _lastThread;  // the most recent thread, so a new one can wait for it to finish
        private int _pendingRuns;
        private bool _triggerDown;

        private readonly Func<bool> _inTargetApp;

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

        public bool IsPlaying { get { lock (_gate) return _thread != null; } }

        public void TriggerDown()
        {
            lock (_gate)
            {
                if (_triggerDown) return; // Windows repeats key-down while a key is held; ignore that.
                _triggerDown = true;

                switch (_m.Mode)
                {
                    case PlaybackMode.PlayOnce:
                    case PlaybackMode.PlayMultipleTimes:
                    case PlaybackMode.WhileHeld:
                        if (_thread == null) { _pendingRuns = 1; StartLocked(); }
                        break;
                    case PlaybackMode.Toggle:
                        if (_thread != null) StopLocked();
                        else { _pendingRuns = 1; StartLocked(); }
                        break;
                    case PlaybackMode.Queue:
                        _pendingRuns++;
                        if (_thread == null) StartLocked();
                        break;
                }
            }
        }

        /// <summary>
        /// Starts one playback if nothing is playing. Returns false if it is still busy with the last one,
        /// so the caller can try again shortly instead of losing the press.
        /// </summary>
        public bool TryStartOnce()
        {
            lock (_gate)
            {
                if (_thread != null) return false;
                _pendingRuns = 1;
                StartLocked();
                return true;
            }
        }

        public void TriggerUp()
        {
            lock (_gate)
            {
                _triggerDown = false;
                if (_m.Mode == PlaybackMode.WhileHeld) StopLocked();
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _triggerDown = false;
                StopLocked();
            }
        }

        /// <summary>Waits for the playback thread to finish (used by tests and on exit).</summary>
        public bool WaitIdle(int timeoutMs)
        {
            Thread t;
            lock (_gate) t = _lastThread;
            return t == null || t.Join(timeoutMs);
        }

        private void StartLocked()
        {
            var cts = new CancellationTokenSource();
            var prev = _lastThread;
            var t = new Thread(() => Run(cts, prev))
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "Macro: " + _m.Name,
            };
            _cts = cts;
            _thread = t;
            _lastThread = t;
            t.Start();
        }

        private void StopLocked()
        {
            _pendingRuns = 0;
            if (_cts != null) _cts.Cancel();
            _cts = null;
            _thread = null;
        }

        private void Run(CancellationTokenSource cts, Thread prev)
        {
            // Never let two playbacks of the same macro overlap.
            if (prev != null) prev.Join();
            var token = cts.Token;
            try
            {
                while (true)
                {
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested || _pendingRuns <= 0)
                        {
                            // Checked and cleared under one lock, so a Queue press can't slip in between.
                            ClearIfCurrentLocked(cts);
                            return;
                        }
                        _pendingRuns--;
                    }
                    PlayOneRun(token);
                }
            }
            finally
            {
                lock (_gate) ClearIfCurrentLocked(cts);
                cts.Dispose();
            }
        }

        private void ClearIfCurrentLocked(CancellationTokenSource cts)
        {
            if (_cts != cts) return;
            _cts = null;
            _thread = null;
            _pendingRuns = 0;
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

    /// <summary>Matches trigger keys to macros and decides whether to block the trigger.</summary>
    public sealed class MacroEngine
    {
        private readonly IKeyOutput _out;
        private volatile MacroRunner[] _runners = new MacroRunner[0];
        private volatile bool _on = true;
        // Keys whose key-down we blocked, so we block the matching key-up too. Hook thread only.
        private readonly HashSet<int> _blockedDown = new HashSet<int>();

        private readonly Func<string> _foregroundApp;

        /// <param name="foregroundApp">Returns the file name (like "game.exe") of the app in front, or null if unknown.</param>
        public MacroEngine(IKeyOutput output, Func<string> foregroundApp = null)
        {
            _out = output;
            _foregroundApp = foregroundApp ?? (() => null);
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

        /// <summary>Replaces all macros. Anything playing is stopped first.</summary>
        public void SetMacros(IEnumerable<Macro> macros)
        {
            StopAll();
            var list = new List<MacroRunner>();
            foreach (var m in macros)
            {
                var copy = m.Clone();
                copy.Normalize();
                list.Add(new MacroRunner(copy, _out, () => InTargetApp(copy)));
            }
            _runners = list.ToArray();
        }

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
                if (!_on || !r.Macro.Enabled || !r.Macro.IsComplete || !InTargetApp(r.Macro)) return;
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
            if (!_on || !r.Macro.Enabled || !r.Macro.IsComplete || !InTargetApp(r.Macro)) return false;
            bool started = r.TryStartOnce();
            if (started) PlayingChanged?.Invoke();
            return started;
        }

        public void StopAll()
        {
            foreach (var r in _runners) r.Stop();
        }

        public void WaitAllIdle(int timeoutMs)
        {
            foreach (var r in _runners) r.WaitIdle(timeoutMs);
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
                // A key-up is blocked only when we blocked its key-down; otherwise Windows would think the key is stuck.
                bool wasBlocked = _blockedDown.Remove(vk);
                Dispatch(vk, false);
                return wasBlocked;
            }
            if (!_on) return false;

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
                if (down && !InTargetApp(m)) continue;
                any = true;
                if (down) r.TriggerDown(); else r.TriggerUp();
                if (m.BlockTrigger) block = true;
            }
            if (any) PlayingChanged?.Invoke();
            return block;
        }
    }
}
