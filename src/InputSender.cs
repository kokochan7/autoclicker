using System;
using System.Runtime.InteropServices;

namespace AutoClicker
{
    /// <summary>Sends key and mouse button presses with SendInput, the standard Windows API for this.</summary>
    internal sealed class InputSender : IKeyOutput
    {
        /// <summary>Tag on every event we send ("ACLK"), so they are easy to tell apart.</summary>
        public static readonly UIntPtr Marker = new UIntPtr(0x41434C4B);

        private static readonly int InputSize = Marshal.SizeOf(typeof(Native.INPUT));

        private readonly object _gate = new object();
        private readonly System.Collections.Generic.Dictionary<int, int> _held = new System.Collections.Generic.Dictionary<int, int>();

        public void Down(int vk)
        {
            lock (_gate) { int n; _held.TryGetValue(vk, out n); _held[vk] = n + 1; }
            // Windows gives no error when it drops our input for an app running as administrator, so check it here.
            ForegroundApp.NotePress();
            Send(vk, true);
        }

        public void Up(int vk)
        {
            Send(vk, false);
            lock (_gate) { int n; if (_held.TryGetValue(vk, out n)) { if (n <= 1) _held.Remove(vk); else _held[vk] = n - 1; } }
        }

        /// <summary>Releases every key we pressed and haven't released yet (on exit, so nothing is left stuck down).</summary>
        public void ReleaseAll()
        {
            int[] keys;
            lock (_gate) { keys = new int[_held.Count]; _held.Keys.CopyTo(keys, 0); _held.Clear(); }
            foreach (int vk in keys) Send(vk, false);
        }

        private static void Send(int vk, bool down)
        {
            var input = KeyNames.IsMouse(vk) ? MouseInput(vk, down) : KeyboardInput(vk, down);
            Native.SendInput(1, ref input, InputSize);
        }

        private static Native.INPUT MouseInput(int vk, bool down)
        {
            uint flags = 0, data = 0;
            switch (vk)
            {
                case KeyNames.VK_LBUTTON: flags = down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP; break;
                case KeyNames.VK_RBUTTON: flags = down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP; break;
                case KeyNames.VK_MBUTTON: flags = down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP; break;
                case KeyNames.VK_XBUTTON1: flags = down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP; data = 1; break;
                case KeyNames.VK_XBUTTON2: flags = down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP; data = 2; break;
            }
            return new Native.INPUT
            {
                type = Native.INPUT_MOUSE,
                u = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = flags, mouseData = data, dwExtraInfo = Marker } },
            };
        }

        private static Native.INPUT KeyboardInput(int vk, bool down)
        {
            // Send the hardware scan code as well as the virtual key, because many games read scan codes.
            // VK_PAUSE (0x13) maps to 0xE11D which becomes Right Ctrl under KEYEVENTF_EXTENDEDKEY, so keep its VK.
            uint sc = vk == 0x13 ? 0 : Native.MapVirtualKey((uint)vk, Native.MAPVK_VK_TO_VSC_EX);
            uint flags = down ? 0 : Native.KEYEVENTF_KEYUP;
            ushort scan = (ushort)(sc & 0xFF);
            if (scan != 0)
            {
                flags |= Native.KEYEVENTF_SCANCODE;
                if ((sc & 0xFF00) == 0xE000) flags |= Native.KEYEVENTF_EXTENDEDKEY;
            }
            return new Native.INPUT
            {
                type = Native.INPUT_KEYBOARD,
                u = new Native.InputUnion
                {
                    ki = new Native.KEYBDINPUT
                    {
                        // With KEYEVENTF_SCANCODE Windows uses wScan; wVk stays set for keys without a scan code.
                        wVk = scan != 0 ? (ushort)0 : (ushort)vk,
                        wScan = scan,
                        dwFlags = flags,
                        dwExtraInfo = Marker,
                    },
                },
            };
        }
    }
}
