using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace AutoClicker
{
    /// <summary>
    /// Global keyboard and mouse hooks (WH_KEYBOARD_LL / WH_MOUSE_LL) on their own thread, so a busy
    /// settings window never delays your key presses.
    /// </summary>
    internal sealed unsafe class InputHook : IDisposable
    {
        /// <summary>Gets (virtual key, isDown) for each physical key or button event; return true to block it.</summary>
        private readonly Func<int, bool, bool> _handler;
        private readonly Native.HookProc _kbProc;
        private readonly Native.HookProc _mouseProc;
        private Thread _thread;
        private uint _threadId;
        private IntPtr _kbHook, _mouseHook;

        /// <summary>Environment.TickCount of the last event the hooks saw (any event, including injected ones).</summary>
        public int LastEventTick => Volatile.Read(ref _lastEventTick);
        private int _lastEventTick = Environment.TickCount;

        public InputHook(Func<int, bool, bool> handler)
        {
            _handler = handler;
            // Keep the delegates in fields so the garbage collector can't free them while Windows holds them.
            _kbProc = KeyboardProc;
            _mouseProc = MouseProc;
        }

        public void Start()
        {
            Exception error = null;
            using (var ready = new ManualResetEventSlim())
            {
                _thread = new Thread(() =>
                {
                    _threadId = Native.GetCurrentThreadId();
                    // Force the thread message queue to exist before ready.Set() so an immediate Dispose() never misses WM_QUIT.
                    Native.MSG msg;
                    Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, 0);

                    IntPtr mod = Native.GetModuleHandle(null);
                    _kbHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbProc, mod, 0);
                    _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, mod, 0);
                    if (_kbHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
                    {
                        error = new Win32Exception(Marshal.GetLastWin32Error(), "Could not install the keyboard/mouse hook.");
                        if (_kbHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_kbHook); _kbHook = IntPtr.Zero; }
                        if (_mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
                        ready.Set();
                        return;
                    }
                    Volatile.Write(ref _lastEventTick, Environment.TickCount);
                    ready.Set();

                    // Low-level hooks are called through this thread's message loop.
                    while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }

                    Native.UnhookWindowsHookEx(_kbHook);
                    Native.UnhookWindowsHookEx(_mouseHook);
                    _kbHook = _mouseHook = IntPtr.Zero;
                })
                {
                    IsBackground = true,
                    Priority = ThreadPriority.Highest,
                    Name = "Input hook",
                };
                _thread.Start();
                ready.Wait();
            }
            if (error != null) throw error;
        }

        private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            Volatile.Write(ref _lastEventTick, Environment.TickCount);
            if (nCode >= 0)
            {
                var info = (Native.KBDLLHOOKSTRUCT*)lParam;
                // Skip anything sent by software (including our own key presses), so a macro can't trigger itself.
                bool injected = (info->flags & (Native.LLKHF_INJECTED | Native.LLKHF_LOWER_IL_INJECTED)) != 0;
                if (!injected)
                {
                    int msg = wParam.ToInt32();
                    bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
                    bool up = msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP;
                    if ((down || up) && SafeHandle((int)info->vkCode, down)) return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            Volatile.Write(ref _lastEventTick, Environment.TickCount);
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                int vk = 0;
                bool down = false;
                Native.MSLLHOOKSTRUCT* info = null;
                switch (msg)
                {
                    case Native.WM_LBUTTONDOWN: vk = KeyNames.VK_LBUTTON; down = true; break;
                    case Native.WM_LBUTTONUP: vk = KeyNames.VK_LBUTTON; break;
                    case Native.WM_RBUTTONDOWN: vk = KeyNames.VK_RBUTTON; down = true; break;
                    case Native.WM_RBUTTONUP: vk = KeyNames.VK_RBUTTON; break;
                    case Native.WM_MBUTTONDOWN: vk = KeyNames.VK_MBUTTON; down = true; break;
                    case Native.WM_MBUTTONUP: vk = KeyNames.VK_MBUTTON; break;
                    case Native.WM_XBUTTONDOWN:
                    case Native.WM_XBUTTONUP:
                        down = msg == Native.WM_XBUTTONDOWN;
                        info = (Native.MSLLHOOKSTRUCT*)lParam;
                        int button = (int)(info->mouseData >> 16);
                        vk = button == 1 ? KeyNames.VK_XBUTTON1 : button == 2 ? KeyNames.VK_XBUTTON2 : 0;
                        break;
                }
                if (vk != 0)
                {
                    if (info == null) info = (Native.MSLLHOOKSTRUCT*)lParam;
                    bool injected = (info->flags & (Native.LLMHF_INJECTED | Native.LLMHF_LOWER_IL_INJECTED)) != 0;
                    if (!injected && SafeHandle(vk, down)) return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private bool SafeHandle(int vk, bool down)
        {
            try { return _handler(vk, down); }
            catch { return false; } // Never let an error swallow the user's input.
        }

        /// <summary>
        /// True when Windows has seen keyboard or mouse input that our hooks never got, which means Windows
        /// removed them (it does that silently to hooks it considers too slow). Ignores UAC / lock screens.
        /// </summary>
        public bool LooksDead()
        {
            // While locked or on a UAC secure desktop, low-level hooks receive no input; don't restart needlessly.
            IntPtr desktop = Native.OpenInputDesktop(0, false, 0);
            if (desktop == IntPtr.Zero) return false;
            Native.CloseDesktop(desktop);

            var lii = new Native.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(Native.LASTINPUTINFO)) };
            if (!Native.GetLastInputInfo(ref lii)) return false;
            int systemLast = unchecked((int)lii.dwTime);
            // Ticks wrap every 49 days, so compare the difference.
            return unchecked(systemLast - LastEventTick) > 3000;
        }

        public void Dispose()
        {
            if (_thread == null) return;
            Native.PostThreadMessage(_threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(1000);
            _thread = null;
        }
    }
}
