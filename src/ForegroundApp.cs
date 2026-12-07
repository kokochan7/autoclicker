using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AutoClicker
{
    /// <summary>
    /// Knows which app owns the active window. A background thread listens for Windows' "active window changed"
    /// event and looks the app up there, so the input hook only ever reads a cached answer and stays fast
    /// (Windows silently removes a keyboard hook that answers too slowly).
    /// </summary>
    internal static class ForegroundApp
    {
        private sealed class Info
        {
            public string Name;      // null = lookup failed
            public bool? Elevated;   // null = couldn't tell
            public long LookedUpMs;
        }

        private sealed class Snapshot
        {
            public IntPtr Hwnd;
            public uint Pid;
            public Info Info;
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<uint, Info> ByPid = new Dictionary<uint, Info>();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static volatile Snapshot _current = new Snapshot { Info = new Info() };
        private static Thread _thread;
        private static uint _threadId;
        private static WinEventProc _eventProc; // kept in a field so it isn't garbage collected
        private static long _lastRefreshPostMs = -1000;
        private const uint WM_APP_REFRESH = 0x8001;
        private const uint WM_QUIT = 0x0012;
        private const int ERROR_ACCESS_DENIED = 5;

        /// <summary>True if this app itself runs as administrator.</summary>
        public static readonly bool SelfElevated = CheckSelfElevated();

        private static bool CheckSelfElevated()
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)Process.GetCurrentProcess().Id);
            if (h == IntPtr.Zero) return false;
            try
            {
                IntPtr token;
                if (!OpenProcessToken(h, TOKEN_QUERY, out token)) return false;
                try
                {
                    int elevated, size;
                    return GetTokenInformation(token, TokenElevation, out elevated, 4, out size) && elevated != 0;
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(h); }
        }

        /// <summary>Starts listening for active-window changes. Safe to call more than once.</summary>
        public static void Start()
        {
            lock (Gate)
            {
                if (_thread != null) return;
                using (var ready = new ManualResetEventSlim())
                {
                    _thread = new Thread(() =>
                    {
                        _threadId = GetCurrentThreadId();
                        MSG msg;
                        PeekMessage(out msg, IntPtr.Zero, 0, 0, 0);
                        _eventProc = (hook, ev, hwnd, idObject, idChild, thread, time) => Refresh();
                        IntPtr h = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _eventProc, 0, 0, WINEVENT_OUTOFCONTEXT);
                        IntPtr timerId = SetTimer(IntPtr.Zero, IntPtr.Zero, 1000, IntPtr.Zero); // backup refresh once a second
                        Refresh();
                        try { ready.Set(); } catch (ObjectDisposedException) { }
                        while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                        {
                            if (msg.message == WM_TIMER || msg.message == WM_APP_REFRESH) Refresh();
                            else DispatchMessage(ref msg);
                        }
                        if (timerId != IntPtr.Zero) KillTimer(IntPtr.Zero, timerId);
                        if (h != IntPtr.Zero) UnhookWinEvent(h);
                    })
                    { IsBackground = true, Name = "Active app watcher" };
                    _thread.Start();
                    ready.Wait(2000);
                }
            }
        }

        public static void Stop()
        {
            Thread t;
            uint tid;
            lock (Gate) { t = _thread; tid = _threadId; _thread = null; _threadId = 0; }
            if (t == null) return;
            if (tid != 0) PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            t.Join(1000);
        }

        /// <summary>
        /// File name of the app in front, like "game.exe", or null if it isn't known yet. Never does slow work:
        /// if the app is new, it asks the background thread to look it up and answers null for that moment.
        /// </summary>
        public static string Current()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            var snap = _current;
            if (hwnd == snap.Hwnd) return snap.Info.Name;
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return null;
            if (pid == snap.Pid) return snap.Info.Name;
            Info info;
            long now = Clock.ElapsedMilliseconds;
            lock (Gate) ByPid.TryGetValue(pid, out info);
            if (info != null && info.Name != null && now - info.LookedUpMs < 15000) return info.Name;
            uint tid = _threadId;
            if (tid != 0)
            {
                // Throttle refresh posts so an unresolved PID never floods the watcher thread's message queue.
                long prev = Interlocked.Read(ref _lastRefreshPostMs);
                if (now - prev >= 200 && Interlocked.CompareExchange(ref _lastRefreshPostMs, now, prev) == prev)
                    PostThreadMessage(tid, WM_APP_REFRESH, IntPtr.Zero, IntPtr.Zero);
            }
            else return NameOf(pid); // watcher not started (shouldn't happen): do it the slow way
            return info?.Name;
        }

        /// <summary>True when the app in front runs as administrator and this app doesn't: Windows then drops our key presses.</summary>
        public static bool ForegroundBlocksInput()
        {
            if (SelfElevated) return false;
            var snap = _current;
            return snap.Info.Elevated == true && snap.Hwnd == GetForegroundWindow();
        }

        private static volatile string _blockedApp;
        private static long _blockedAtMs = -1;

        /// <summary>Called on every key press we send: remembers if Windows will have dropped it.</summary>
        public static void NotePress()
        {
            if (SelfElevated) return;
            var snap = _current;
            if (snap.Info.Elevated != true || snap.Hwnd != GetForegroundWindow()) return;
            _blockedApp = snap.Info.Name ?? "an app";
            Interlocked.Exchange(ref _blockedAtMs, Clock.ElapsedMilliseconds);
        }

        /// <summary>The app that blocked a press in the last <paramref name="withinMs"/>, or null.</summary>
        public static string RecentlyBlocked(long withinMs)
        {
            long at = Interlocked.Read(ref _blockedAtMs);
            return at >= 0 && Clock.ElapsedMilliseconds - at < withinMs ? _blockedApp : null;
        }

        private static void Refresh()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                var prev = _current;
                long now = Clock.ElapsedMilliseconds;
                // Skip redundant allocations on the 1-second backup timer when the window hasn't changed.
                if (hwnd == prev.Hwnd && prev.Info.Name != null && now - prev.Info.LookedUpMs < 15000) return;

                uint pid = 0;
                if (hwnd != IntPtr.Zero) GetWindowThreadProcessId(hwnd, out pid);
                var info = pid == 0 ? new Info { LookedUpMs = now } : Resolve(pid);
                _current = new Snapshot { Hwnd = hwnd, Pid = pid, Info = info };
            }
            catch { }
        }

        public static string NameOf(uint pid) => Resolve(pid).Name;

        private static Info Resolve(uint pid)
        {
            long now = Clock.ElapsedMilliseconds;
            Info info;
            lock (Gate)
            {
                // Expire cached entries after 15 s (2 s on failure) so reused Windows PIDs don't stay stale.
                if (ByPid.TryGetValue(pid, out info))
                {
                    long ttl = info.Name != null ? 15000 : 2000;
                    if (now - info.LookedUpMs < ttl) return info;
                }
            }
            info = LookupAndElevation(pid, now);
            lock (Gate)
            {
                if (ByPid.Count > 256) ByPid.Clear();
                ByPid[pid] = info;
            }
            return info;
        }

        /// <summary>
        /// Reads process exe name and elevation with a single OpenProcess handle.
        /// Note: from a non-elevated (Medium IL) process, OpenProcessToken(TOKEN_QUERY) on an elevated (High IL)
        /// process fails with ERROR_ACCESS_DENIED (5), which reliably indicates UIPI will block SendInput.
        /// </summary>
        private static Info LookupAndElevation(uint pid, long now)
        {
            string name = null;
            bool? elevated = null;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (QueryFullProcessImageName(h, 0, sb, ref size))
                        name = Path.GetFileName(sb.ToString());

                    IntPtr token;
                    if (OpenProcessToken(h, TOKEN_QUERY, out token))
                    {
                        try
                        {
                            int val, ret;
                            if (GetTokenInformation(token, TokenElevation, out val, 4, out ret))
                                elevated = val != 0;
                        }
                        finally { CloseHandle(token); }
                    }
                    else if (!SelfElevated && Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                    {
                        elevated = true;
                    }
                }
                finally { CloseHandle(h); }
            }
            else if (!SelfElevated && Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
            {
                elevated = true;
            }

            if (name == null)
            {
                try
                {
                    using (var p = Process.GetProcessById((int)pid)) name = p.ProcessName + ".exe";
                }
                catch { }
            }
            return new Info { Name = name, Elevated = elevated, LookedUpMs = now };
        }

        /// <summary>Apps that have a visible, titled window right now, for the picker. Name and window title.</summary>
        public static List<KeyValuePair<string, string>> WindowedApps()
        {
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            uint self = (uint)Process.GetCurrentProcess().Id;
            EnumWindows((hwnd, l) =>
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
                int len = GetWindowTextLength(hwnd);
                if (len == 0) return true;
                var title = new StringBuilder(len + 1);
                GetWindowText(hwnd, title, title.Capacity);
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == self) return true;
                string name = NameOf(pid);
                if (string.IsNullOrEmpty(name) || seen.ContainsKey(name)) return true;
                if (string.Equals(name, "explorer.exe", StringComparison.OrdinalIgnoreCase) && title.ToString() == "Program Manager") return true;
                seen[name] = title.ToString();
                return true;
            }, IntPtr.Zero);
            var list = new List<KeyValuePair<string, string>>(seen);
            list.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <summary>Client area of the active foreground window in screen pixels, for window-relative search areas.</summary>
        public static bool TryGetCurrentWindowBounds(out Rectangle bounds)
        {
            IntPtr hwnd = GetForegroundWindow();
            return TryGetClientBounds(hwnd, out bounds);
        }

        /// <summary>
        /// Client area of the frontmost visible window belonging to <paramref name="appName"/>.
        /// Prefers a window containing the center of <paramref name="pickedBox"/> when an app has several windows.
        /// </summary>
        public static bool TryFindAppWindowBounds(string appName, Rectangle pickedBox, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            if (string.IsNullOrEmpty(appName)) return false;
            Rectangle firstMatch = Rectangle.Empty;
            Rectangle hitMatch = Rectangle.Empty;
            var center = new Point(pickedBox.X + pickedBox.Width / 2, pickedBox.Y + pickedBox.Height / 2);

            EnumWindows((hwnd, l) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return true;
                string name = NameOf(pid);
                if (!Macro.SameApp(name, appName)) return true;
                Rectangle rect;
                if (!TryGetClientBounds(hwnd, out rect)) return true;
                if (firstMatch.IsEmpty) firstMatch = rect;
                if (rect.Contains(center)) { hitMatch = rect; return false; }
                return true;
            }, IntPtr.Zero);

            bounds = !hitMatch.IsEmpty ? hitMatch : firstMatch;
            return !bounds.IsEmpty;
        }

        private static bool TryGetClientBounds(IntPtr hwnd, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            if (hwnd == IntPtr.Zero || IsIconic(hwnd)) return false;
            RECT rc;
            if (!GetClientRect(hwnd, out rc) || rc.Right <= 0 || rc.Bottom <= 0) return false;
            POINT pt = new POINT { x = 0, y = 0 };
            if (!ClientToScreen(hwnd, ref pt)) return false;
            bounds = new Rectangle(pt.x, pt.y, rc.Right, rc.Bottom);
            return true;
        }

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenElevation = 20;
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0;
        private const uint WM_TIMER = 0x0113;

        private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x, y; }

        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool KillTimer(IntPtr hWnd, IntPtr id);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);
        private const uint GW_OWNER = 4;

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder name, ref int size);
    }
}
