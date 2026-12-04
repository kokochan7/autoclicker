using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoClicker
{
    /// <summary>Finds which app owns the active window. Called from the input hook, so it has to be quick.</summary>
    internal static class ForegroundApp
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<uint, string> NameByPid = new Dictionary<uint, string>();

        /// <summary>File name of the app in front, like "game.exe", or null if it can't be told.</summary>
        public static string Current()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            return pid == 0 ? null : NameOf(pid);
        }

        public static string NameOf(uint pid)
        {
            lock (Gate)
            {
                string cached;
                if (NameByPid.TryGetValue(pid, out cached)) return cached;
            }
            string name = Lookup(pid);
            lock (Gate)
            {
                if (NameByPid.Count > 256) NameByPid.Clear(); // process ids get reused eventually
                NameByPid[pid] = name;
            }
            return name;
        }

        private static string Lookup(uint pid)
        {
            // Asking for "limited" info works even for most apps running as administrator.
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (QueryFullProcessImageName(h, 0, sb, ref size)) return Path.GetFileName(sb.ToString());
                }
                finally { CloseHandle(h); }
            }
            // Fallback that doesn't need to open the process at all.
            try
            {
                using (var p = Process.GetProcessById((int)pid)) return p.ProcessName + ".exe";
            }
            catch { return null; }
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

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint GW_OWNER = 4;

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hWnd);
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
