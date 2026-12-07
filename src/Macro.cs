using System;
using System.Collections.Generic;

namespace AutoClicker
{
    /// <summary>The five playback options.</summary>
    public enum PlaybackMode
    {
        /// <summary>Each trigger press plays the key once.</summary>
        PlayOnce = 0,
        /// <summary>Each trigger press plays the key a set number of times.</summary>
        PlayMultipleTimes = 1,
        /// <summary>First press starts repeating, next press stops.</summary>
        Toggle = 2,
        /// <summary>Repeats only while the trigger key is held down.</summary>
        WhileHeld = 3,
        /// <summary>Every press adds one playback (of the set count) to a queue that plays in order.</summary>
        Queue = 4,
    }

    /// <summary>What starts a macro.</summary>
    public enum TriggerSource
    {
        /// <summary>A key or mouse button press.</summary>
        Key = 0,
        /// <summary>A reference image showing up on screen. "Pressed" while it is visible.</summary>
        Image = 1,
    }

    /// <summary>One macro: a trigger (key or on-screen image) that plays an output key with a delay.</summary>
    public sealed class Macro
    {
        public const int MinDelayMs = 1;
        public const int MaxDelayMs = 600000;
        public const int MaxHoldMs = 10000;
        public const int MaxRepeatCount = 100000;
        public const int MinMatchPercent = 50;
        public const int MaxMatchPercent = 100;
        public const int MinScanMs = 30;
        public const int MaxScanMs = 10000;
        public const int MaxRepressMs = 600000;

        public string Name = "New macro";
        public bool Enabled = true;

        /// <summary>
        /// Virtual-key code of the trigger. Mouse buttons use VK 2, 4, 5, 6. Comes from the profile's master key
        /// (see <see cref="Profile.Sync"/>); it isn't saved per macro.
        /// </summary>
        public int TriggerKey;

        /// <summary>Virtual-key code that gets played. Mouse buttons use VK 1, 2, 4, 5, 6.</summary>
        public int OutputKey;

        /// <summary>Time between the start of one key press and the next, in ms.</summary>
        public int DelayMs = 200;

        /// <summary>How long each key press is held down before release, in ms.</summary>
        public int HoldMs = 20;

        public PlaybackMode Mode = PlaybackMode.Toggle;

        /// <summary>Used by "Play multiple times" and "Queue".</summary>
        public int RepeatCount = 5;

        /// <summary>When true the trigger key's normal action is blocked while macros are on.</summary>
        public bool BlockTrigger = true;

        public TriggerSource Source = TriggerSource.Key;

        /// <summary>Image trigger: full path of the reference picture (a PNG in the settings folder).</summary>
        public string ImagePath = "";

        /// <summary>Image trigger: how close the screen has to match the picture, in percent.</summary>
        public int MatchPercent = 90;

        /// <summary>Image trigger: how often the screen is checked, in ms.</summary>
        public int ScanMs = 200;

        /// <summary>
        /// Image trigger: part of the screen to search, in pixels. Width 0 means every screen.
        /// When <see cref="AreaRelative"/> is true, (AreaX, AreaY) is relative to the target app window's
        /// client top-left corner and scales proportionally if the window size differs from AreaRefWidth/Height.
        /// </summary>
        public int AreaX, AreaY, AreaWidth, AreaHeight;
        public bool AreaRelative;
        public int AreaRefWidth, AreaRefHeight;

        public bool HasArea => AreaWidth > 0 && AreaHeight > 0;

        /// <summary>
        /// Stores a user-picked screen rectangle. When the profile targets an app and the picked box's center
        /// lies inside that app's window, saves the box relative to the window so it follows window moves/resizes.
        /// </summary>
        public void SetAreaFromScreen(int boxX, int boxY, int boxW, int boxH, bool hasWindow, int winX, int winY, int winW, int winH)
        {
            if (boxW <= 0 || boxH <= 0)
            {
                AreaX = AreaY = AreaWidth = AreaHeight = AreaRefWidth = AreaRefHeight = 0;
                AreaRelative = false;
                return;
            }
            int cx = boxX + boxW / 2, cy = boxY + boxH / 2;
            if (hasWindow && winW > 0 && winH > 0 &&
                cx >= winX && cx < winX + winW && cy >= winY && cy < winY + winH)
            {
                AreaRelative = true;
                AreaX = boxX - winX;
                AreaY = boxY - winY;
                AreaWidth = boxW;
                AreaHeight = boxH;
                AreaRefWidth = winW;
                AreaRefHeight = winH;
            }
            else
            {
                AreaRelative = false;
                AreaX = boxX;
                AreaY = boxY;
                AreaWidth = boxW;
                AreaHeight = boxH;
                AreaRefWidth = AreaRefHeight = 0;
            }
        }

        /// <summary>
        /// Resolves the search area into screen pixels clamped to the virtual screen.
        /// When <see cref="AreaRelative"/> is true, translates (and proportionally scales if resized) relative
        /// to the target app window; if no window bounds are available, falls back to the full screen.
        /// </summary>
        public void ResolveArea(
            int screenX, int screenY, int screenW, int screenH,
            bool hasWindow, int winX, int winY, int winW, int winH,
            out int x, out int y, out int w, out int h)
        {
            if (!HasArea) { x = screenX; y = screenY; w = screenW; h = screenH; return; }

            int rx, ry, rw, rh;
            if (AreaRelative)
            {
                if (!hasWindow || winW <= 0 || winH <= 0)
                {
                    x = screenX; y = screenY; w = screenW; h = screenH;
                    return;
                }
                if (AreaRefWidth > 0 && AreaRefHeight > 0 && (winW != AreaRefWidth || winH != AreaRefHeight))
                {
                    rx = winX + (int)Math.Round((double)AreaX * winW / AreaRefWidth);
                    ry = winY + (int)Math.Round((double)AreaY * winH / AreaRefHeight);
                    rw = Math.Max(1, (int)Math.Round((double)AreaWidth * winW / AreaRefWidth));
                    rh = Math.Max(1, (int)Math.Round((double)AreaHeight * winH / AreaRefHeight));
                }
                else
                {
                    rx = winX + AreaX;
                    ry = winY + AreaY;
                    rw = AreaWidth;
                    rh = AreaHeight;
                }
            }
            else
            {
                rx = AreaX;
                ry = AreaY;
                rw = AreaWidth;
                rh = AreaHeight;
            }

            int x0 = Math.Max(screenX, rx);
            int y0 = Math.Max(screenY, ry);
            int x1 = Math.Min(screenX + screenW, rx + rw);
            int y1 = Math.Min(screenY + screenH, ry + rh);
            if (x1 > x0 && y1 > y0) { x = x0; y = y0; w = x1 - x0; h = y1 - y0; }
            else { x = screenX; y = screenY; w = screenW; h = screenH; }
        }

        /// <summary>
        /// Image trigger: if the icon is still showing this long after a press, press again (0 = never).
        /// Covers presses the game missed, which would otherwise leave it waiting for the icon to go away.
        /// </summary>
        public int RepressMs;

        /// <summary>
        /// Only work while this app is the active window, by file name like "game.exe". Empty = any app.
        /// Comes from the macro's profile (see <see cref="Profile.Sync"/>); it isn't saved per macro.
        /// </summary>
        public string AppName = "";

        /// <summary>The profile this macro belongs to, for the running session (not saved). Empty = always on.</summary>
        public string ProfileId = "";

        public bool HasApp => !string.IsNullOrEmpty(AppName);

        /// <summary>Compares app file names, ignoring case, folders and a missing ".exe".</summary>
        public static bool SameApp(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            // Fast path for already-normalized exe names (avoids allocations on every macro press).
            if (IsCleanApp(a) && IsCleanApp(b))
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            return string.Equals(CleanApp(a), CleanApp(b), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCleanApp(string name)
        {
            int len = name.Length;
            if (len < 5) return false;
            if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[len - 1])) return false;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = 0; i < len; i++)
                if (name[i] == '\\' || name[i] == '/') return false;
            return true;
        }

        public static string CleanApp(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            name = name.Trim();
            int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
            if (slash >= 0) name = name.Substring(slash + 1);
            if (name.Length > 0 && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";
            return name;
        }

        public bool IsComplete => OutputKey != 0 &&
            (Source == TriggerSource.Image ? !string.IsNullOrEmpty(ImagePath) : TriggerKey != 0);

        /// <summary>
        /// Identifies this macro for the running session (not saved). Copies made for playback keep it, so the
        /// editor can find the live state of the macro it shows. "Copy" in the editor gives the new one its own.
        /// </summary>
        public string Id = Guid.NewGuid().ToString("N");

        /// <summary>Image trigger: ignore an overall brightness change (flashes, darker scenes).</summary>
        public bool Tolerant;

        /// <summary>Image trigger: also look for the icon about 10% and 20% bigger or smaller.</summary>
        public bool AnySize;

        /// <summary>Image trigger: capture the screen with DirectX desktop duplication instead of GDI.</summary>
        public bool FastCapture;

        public Macro Clone() => (Macro)MemberwiseClone();

        /// <summary>Everything that affects playback, in one string. Same string = same behaviour (the name doesn't count).</summary>
        public string PlaybackKey() => string.Join("|", new object[]
        {
            Enabled, TriggerKey, OutputKey, DelayMs, HoldMs, Mode, RepeatCount, BlockTrigger, Source, ImagePath,
            MatchPercent, ScanMs, AreaX, AreaY, AreaWidth, AreaHeight, AreaRelative, AreaRefWidth, AreaRefHeight,
            AppName, ProfileId, RepressMs, Tolerant, AnySize, FastCapture,
        });

        /// <summary>Clamps every number into a safe range.</summary>
        public void Normalize()
        {
            if (Name == null) Name = "";
            DelayMs = Clamp(DelayMs, MinDelayMs, MaxDelayMs);
            HoldMs = Clamp(HoldMs, 0, MaxHoldMs);
            RepeatCount = Clamp(RepeatCount, 1, MaxRepeatCount);
            if (!Enum.IsDefined(typeof(PlaybackMode), Mode)) Mode = PlaybackMode.Toggle;
            if (!Enum.IsDefined(typeof(TriggerSource), Source)) Source = TriggerSource.Key;
            if (ImagePath == null) ImagePath = "";
            AppName = CleanApp(AppName);
            MatchPercent = Clamp(MatchPercent, MinMatchPercent, MaxMatchPercent);
            ScanMs = Clamp(ScanMs, MinScanMs, MaxScanMs);
            RepressMs = RepressMs <= 0 ? 0 : Clamp(RepressMs, 100, MaxRepressMs);
            if (AreaWidth <= 0 || AreaHeight <= 0)
            {
                AreaX = AreaY = AreaWidth = AreaHeight = AreaRefWidth = AreaRefHeight = 0;
                AreaRelative = false;
            }
            if (!AreaRelative || AreaRefWidth <= 0 || AreaRefHeight <= 0) AreaRefWidth = AreaRefHeight = 0;
            // Left mouse is never a trigger: it would make the app's own window unclickable.
            if (TriggerKey == KeyNames.VK_LBUTTON) TriggerKey = 0;
        }

        /// <summary>Hold time actually used: always shorter than the delay so presses don't overlap.</summary>
        public int EffectiveHoldMs => Math.Max(0, Math.Min(HoldMs, DelayMs - 1));

        /// <summary>How many presses one trigger press plays, or -1 for "until stopped".</summary>
        public int PressesPerRun
        {
            get
            {
                switch (Mode)
                {
                    case PlaybackMode.PlayOnce: return 1;
                    case PlaybackMode.PlayMultipleTimes:
                    case PlaybackMode.Queue: return RepeatCount;
                    default: return -1;
                }
            }
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
    }

    /// <summary>
    /// A group of macros that share one app and one master key. The master key is the only trigger: a press
    /// that switches the profile on starts all of its key macros (and image checks), and the next press
    /// switches the profile off and stops everything.
    /// </summary>
    public sealed class Profile
    {
        public const int MaxClickPauseMs = 5000;

        public string Name = "Default";

        /// <summary>Whether the profile's macros work right now. The master key flips it; it is saved.</summary>
        public bool Enabled = true;

        /// <summary>Every macro in the profile only works while this app is in front. Empty = any app.</summary>
        public string AppName = "";

        /// <summary>
        /// The master key: switches the whole profile on or off, and is the trigger of every key macro in it. 0 = none.
        /// </summary>
        public int ToggleKey;

        /// <summary>Beep when the master key switches the profile, so you can tell without looking.</summary>
        public bool Beep = true;

        /// <summary>Show a small ON/OFF bar on screen for this profile.</summary>
        public bool ShowBar = true;

        /// <summary>Where the bar sits (top-left corner, screen pixels). int.MinValue = not placed yet.</summary>
        public int BarX = int.MinValue, BarY = int.MinValue;

        /// <summary>Bar locked in place: clicks go through it to the game.</summary>
        public bool BarLocked;

        /// <summary>
        /// Brief pulse pause (ms) triggered on each fresh physical Left Click down so in-game interacts/looting
        /// register cleanly without stopping skills while holding Left Click to move. 0 = off.
        /// </summary>
        public int ClickPauseMs;

        /// <summary>Identifies the profile for the running session (not saved).</summary>
        public string Id = Guid.NewGuid().ToString("N");

        public List<Macro> Macros = new List<Macro>();

        public bool HasApp => !string.IsNullOrEmpty(AppName);

        /// <summary>Copies the profile's app, id and master key onto its macros.</summary>
        public void Sync()
        {
            foreach (var m in Macros)
            {
                m.AppName = AppName;
                m.ProfileId = Id;
                m.TriggerKey = ToggleKey;
                m.BlockTrigger = true; // the master key never reaches the app
            }
        }

        public void Normalize()
        {
            if (Name == null) Name = "";
            AppName = Macro.CleanApp(AppName);
            if (ToggleKey == KeyNames.VK_LBUTTON) ToggleKey = 0; // would make the app's own window unclickable
            ClickPauseMs = ClickPauseMs <= 0 ? 0 : Math.Min(ClickPauseMs, MaxClickPauseMs);
            if (Macros == null) Macros = new List<Macro>();
            foreach (var m in Macros) m.Normalize();
            Sync();
        }

        /// <summary>A profile name for an app: "game.exe" becomes "game".</summary>
        public static string NameForApp(string app)
        {
            string n = Macro.CleanApp(app);
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            return n.Length > 0 ? n : "Default";
        }
    }

    /// <summary>Readable names for virtual-key codes.</summary>
    public static class KeyNames
    {
        public const int VK_LBUTTON = 0x01;
        public const int VK_RBUTTON = 0x02;
        public const int VK_MBUTTON = 0x04;
        public const int VK_XBUTTON1 = 0x05;
        public const int VK_XBUTTON2 = 0x06;

        public static bool IsMouse(int vk) => vk == VK_LBUTTON || vk == VK_RBUTTON || vk == VK_MBUTTON || vk == VK_XBUTTON1 || vk == VK_XBUTTON2;

        private static readonly Dictionary<int, string> Names = BuildNames();

        public static string Name(int vk)
        {
            if (vk == 0) return "(not set)";
            string n;
            return Names.TryGetValue(vk, out n) ? n : "Key 0x" + vk.ToString("X2");
        }

        private static Dictionary<int, string> BuildNames()
        {
            var d = new Dictionary<int, string>
            {
                { VK_LBUTTON, "Left click" }, { VK_RBUTTON, "Right click" }, { VK_MBUTTON, "Middle click" },
                { VK_XBUTTON1, "Mouse 4 (back)" }, { VK_XBUTTON2, "Mouse 5 (forward)" },
                { 0x08, "Backspace" }, { 0x09, "Tab" }, { 0x0D, "Enter" }, { 0x13, "Pause" }, { 0x14, "Caps Lock" },
                { 0x1B, "Esc" }, { 0x20, "Space" }, { 0x21, "Page Up" }, { 0x22, "Page Down" }, { 0x23, "End" },
                { 0x24, "Home" }, { 0x25, "Left arrow" }, { 0x26, "Up arrow" }, { 0x27, "Right arrow" },
                { 0x28, "Down arrow" }, { 0x2C, "Print Screen" }, { 0x2D, "Insert" }, { 0x2E, "Delete" },
                { 0x5B, "Left Win" }, { 0x5C, "Right Win" }, { 0x5D, "Menu" },
                { 0x6A, "Num *" }, { 0x6B, "Num +" }, { 0x6D, "Num -" }, { 0x6E, "Num ." }, { 0x6F, "Num /" },
                { 0x90, "Num Lock" }, { 0x91, "Scroll Lock" },
                { 0xA0, "Left Shift" }, { 0xA1, "Right Shift" }, { 0xA2, "Left Ctrl" }, { 0xA3, "Right Ctrl" },
                { 0xA4, "Left Alt" }, { 0xA5, "Right Alt" },
                { 0x10, "Shift" }, { 0x11, "Ctrl" }, { 0x12, "Alt" },
                { 0xAD, "Mute" }, { 0xAE, "Volume down" }, { 0xAF, "Volume up" },
                { 0xB0, "Next track" }, { 0xB1, "Previous track" }, { 0xB2, "Stop media" }, { 0xB3, "Play/Pause" },
                { 0xBA, ";" }, { 0xBB, "=" }, { 0xBC, "," }, { 0xBD, "-" }, { 0xBE, "." }, { 0xBF, "/" },
                { 0xC0, "`" }, { 0xDB, "[" }, { 0xDC, "\\" }, { 0xDD, "]" }, { 0xDE, "'" },
            };
            for (int i = 0; i <= 9; i++) d[0x30 + i] = i.ToString();
            for (int i = 0; i < 26; i++) d[0x41 + i] = ((char)('A' + i)).ToString();
            for (int i = 0; i <= 9; i++) d[0x60 + i] = "Num " + i;
            for (int i = 1; i <= 24; i++) d[0x70 + i - 1] = "F" + i;
            return d;
        }
    }
}
