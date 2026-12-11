using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AutoClicker
{
    public static class AppInfo
    {
        public const string Name = "Curad";
    }

    /// <summary>All saved state: the profiles (each with its macros) and the master on/off switch.</summary>
    public sealed class AppSettings
    {
        public bool MacrosOn = true;
        public int SelectedProfile;
        public List<Profile> Profiles = new List<Profile>();

        // App-wide options (the Settings window).

        /// <summary>The window's X button hides Curad to the tray (true) or exits it completely (false).</summary>
        public bool CloseToTray = true;

        /// <summary>Start hidden in the tray, even without --tray.</summary>
        public bool StartInTray;

        /// <summary>Master switch for the profiles' master-key beeps.</summary>
        public bool Beeps = true;

        /// <summary>Master switch for the profiles' on-screen ON/OFF bars.</summary>
        public bool ShowBars = true;

        /// <summary>What a macro gets when it is switched to an image trigger.</summary>
        public int DefaultMatchPercent = 90, DefaultScanMs = 200;

        /// <summary>Puts the app-wide options back to how a new install has them (profiles and macros are kept).</summary>
        public void ResetOptions()
        {
            var d = new AppSettings();
            CloseToTray = d.CloseToTray;
            StartInTray = d.StartInTray;
            Beeps = d.Beeps;
            ShowBars = d.ShowBars;
            DefaultMatchPercent = d.DefaultMatchPercent;
            DefaultScanMs = d.DefaultScanMs;
        }

        private void NormalizeOptions()
        {
            DefaultMatchPercent = Math.Max(Macro.MinMatchPercent, Math.Min(Macro.MaxMatchPercent, DefaultMatchPercent));
            DefaultScanMs = Math.Max(Macro.MinScanMs, Math.Min(Macro.MaxScanMs, DefaultScanMs));
            SelectedProfile = Profiles.Count == 0 ? 0 : Math.Max(0, Math.Min(SelectedProfile, Profiles.Count - 1));
        }

        /// <summary>Every macro of every profile, in order.</summary>
        public List<Macro> AllMacros => Profiles.SelectMany(p => p.Macros).ToList();

        /// <summary>There is always at least one profile to put macros in.</summary>
        public void EnsureProfile()
        {
            if (Profiles.Count == 0) Profiles.Add(new Profile { Name = "Default" });
        }

        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Name, "settings.ini");

        /// <summary>%APPDATA%\Curad\images: copies of the pictures image triggers watch for.</summary>
        public static string ImagesFolder =>
            Path.Combine(Path.GetDirectoryName(DefaultPath), "images");

        /// <summary>Folders earlier versions used, newest first, so saved macros carry over.</summary>
        private static readonly string[] OldFolders = { "Click++", "AutoClicker" };

        /// <summary>Loads settings, bringing over macros saved under an earlier app name the first time.</summary>
        public static AppSettings LoadDefault()
        {
            if (!File.Exists(DefaultPath))
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                foreach (var folder in OldFolders)
                {
                    string old = Path.Combine(appData, folder, "settings.ini");
                    if (File.Exists(old)) return Load(old);
                }
            }
            return Load(DefaultPath);
        }

        public static AppSettings Load(string path)
        {
            try
            {
                if (File.Exists(path)) return Parse(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception)
            {
                // A broken file should never stop the app from starting.
            }
            var empty = new AppSettings();
            empty.EnsureProfile();
            return empty;
        }

        /// <summary>Writes to a temp file first, then swaps it in, so a crash can't leave half a file.</summary>
        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, Serialize(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        public string Serialize()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# " + AppInfo.Name + " settings");
            sb.AppendLine("[app]");
            sb.AppendLine("macros_on=" + (MacrosOn ? "true" : "false"));
            sb.AppendLine("close_to_tray=" + (CloseToTray ? "true" : "false"));
            sb.AppendLine("start_in_tray=" + (StartInTray ? "true" : "false"));
            sb.AppendLine("beeps=" + (Beeps ? "true" : "false"));
            sb.AppendLine("status_bars=" + (ShowBars ? "true" : "false"));
            sb.AppendLine("default_match_percent=" + DefaultMatchPercent.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("default_scan_ms=" + DefaultScanMs.ToString(CultureInfo.InvariantCulture));
            if (SelectedProfile > 0)
                sb.AppendLine("selected_profile=" + SelectedProfile.ToString(CultureInfo.InvariantCulture));
            foreach (var p in Profiles)
            {
                sb.AppendLine();
                sb.AppendLine("[profile]");
                sb.AppendLine("name=" + Escape(p.Name));
                sb.AppendLine("enabled=" + (p.Enabled ? "true" : "false"));
                sb.AppendLine("app=" + Escape(p.AppName));
                sb.AppendLine("toggle_key=" + p.ToggleKey.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("beep=" + (p.Beep ? "true" : "false"));
                sb.AppendLine("status_bar=" + (p.ShowBar ? "true" : "false"));
                if (p.BarX != int.MinValue)
                    sb.AppendLine("status_bar_pos=" + p.BarX.ToString(CultureInfo.InvariantCulture) + "," + p.BarY.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("status_bar_locked=" + (p.BarLocked ? "true" : "false"));
                if (p.ClickPauseMs > 0)
                    sb.AppendLine("click_pause_ms=" + p.ClickPauseMs.ToString(CultureInfo.InvariantCulture));
                foreach (var m in p.Macros) SerializeMacro(sb, m);
            }
            return sb.ToString();
        }

        private static void SerializeMacro(StringBuilder sb, Macro m)
        {
            sb.AppendLine();
            sb.AppendLine("[macro]");
            sb.AppendLine("name=" + Escape(m.Name));
            sb.AppendLine("enabled=" + (m.Enabled ? "true" : "false"));
            sb.AppendLine("output=" + m.OutputKey.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("delay_ms=" + m.DelayMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("hold_ms=" + m.HoldMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("mode=" + m.Mode);
            sb.AppendLine("repeat_count=" + m.RepeatCount.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("source=" + m.Source);
            sb.AppendLine("image=" + Escape(ToStoredImagePath(m.ImagePath)));
            sb.AppendLine("match_percent=" + m.MatchPercent.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("scan_ms=" + m.ScanMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("repress_ms=" + m.RepressMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("tolerant=" + (m.Tolerant ? "true" : "false"));
            sb.AppendLine("any_size=" + (m.AnySize ? "true" : "false"));
            sb.AppendLine("fast_capture=" + (m.FastCapture ? "true" : "false"));
            sb.AppendLine("area=" + string.Join(",", new[] { m.AreaX, m.AreaY, m.AreaWidth, m.AreaHeight }.Select(v => v.ToString(CultureInfo.InvariantCulture))));
            if (m.AreaRelative)
            {
                sb.AppendLine("area_relative=true");
                if (m.AreaRefWidth > 0 && m.AreaRefHeight > 0)
                    sb.AppendLine("area_ref=" + m.AreaRefWidth.ToString(CultureInfo.InvariantCulture) + "," + m.AreaRefHeight.ToString(CultureInfo.InvariantCulture));
            }
        }

        public static AppSettings Parse(string text)
        {
            var s = new AppSettings();
            Macro cur = null;
            Profile prof = null;
            // Files from before profiles: macros with no [profile] above them, each with its own app.
            var loose = new List<Macro>();
            string section = "";
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    if (section == "macro")
                    {
                        cur = new Macro();
                        if (prof != null) prof.Macros.Add(cur); else loose.Add(cur);
                    }
                    else if (section == "profile")
                    {
                        prof = new Profile();
                        s.Profiles.Add(prof);
                        cur = null;
                    }
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();

                if (section == "app")
                {
                    switch (key)
                    {
                        case "macros_on": s.MacrosOn = ParseBool(val, true); break;
                        case "close_to_tray": s.CloseToTray = ParseBool(val, true); break;
                        case "start_in_tray": s.StartInTray = ParseBool(val, false); break;
                        case "beeps": s.Beeps = ParseBool(val, true); break;
                        case "status_bars": s.ShowBars = ParseBool(val, true); break;
                        case "default_match_percent": s.DefaultMatchPercent = ParseInt(val, 90); break;
                        case "default_scan_ms": s.DefaultScanMs = ParseInt(val, 200); break;
                        case "selected_profile": s.SelectedProfile = ParseInt(val, 0); break;
                    }
                }
                else if (section == "profile" && prof != null)
                {
                    switch (key)
                    {
                        case "name": prof.Name = Unescape(val); break;
                        case "enabled": prof.Enabled = ParseBool(val, true); break;
                        case "app": prof.AppName = Unescape(val); break;
                        case "toggle_key": prof.ToggleKey = ParseInt(val, 0); break;
                        case "beep": prof.Beep = ParseBool(val, true); break;
                        case "status_bar": prof.ShowBar = ParseBool(val, true); break;
                        case "status_bar_locked": prof.BarLocked = ParseBool(val, false); break;
                        case "click_pause_ms": prof.ClickPauseMs = ParseInt(val, 0); break;
                        case "status_bar_pos":
                            var xy = val.Split(',');
                            int bx, by;
                            if (xy.Length == 2 && int.TryParse(xy[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out bx)
                                && int.TryParse(xy[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out by))
                            { prof.BarX = bx; prof.BarY = by; }
                            break;
                    }
                }
                else if (section == "macro" && cur != null)
                {
                    switch (key)
                    {
                        case "name": cur.Name = Unescape(val); break;
                        case "enabled": cur.Enabled = ParseBool(val, true); break;
                        case "trigger": cur.TriggerKey = ParseInt(val, 0); break;
                        case "output": cur.OutputKey = ParseInt(val, 0); break;
                        case "delay_ms": cur.DelayMs = ParseInt(val, 200); break;
                        case "hold_ms": cur.HoldMs = ParseInt(val, 20); break;
                        case "repeat_count": cur.RepeatCount = ParseInt(val, 5); break;
                        case "block_trigger": cur.BlockTrigger = ParseBool(val, true); break;
                        case "source":
                            TriggerSource src;
                            if (Enum.TryParse(val, true, out src) && Enum.IsDefined(typeof(TriggerSource), src)) cur.Source = src;
                            break;
                        case "image": cur.ImagePath = FromStoredImagePath(Unescape(val)); break;
                        case "app": cur.AppName = Unescape(val); break;
                        case "match_percent": cur.MatchPercent = ParseInt(val, 90); break;
                        case "scan_ms": cur.ScanMs = ParseInt(val, 200); break;
                        case "repress_ms": cur.RepressMs = ParseInt(val, 0); break;
                        case "tolerant": cur.Tolerant = ParseBool(val, false); break;
                        case "any_size": cur.AnySize = ParseBool(val, false); break;
                        case "fast_capture": cur.FastCapture = ParseBool(val, false); break;
                        case "area":
                            var parts = val.Split(',');
                            if (parts.Length == 4)
                            {
                                cur.AreaX = ParseInt(parts[0].Trim(), 0);
                                cur.AreaY = ParseInt(parts[1].Trim(), 0);
                                cur.AreaWidth = ParseInt(parts[2].Trim(), 0);
                                cur.AreaHeight = ParseInt(parts[3].Trim(), 0);
                            }
                            break;
                        case "area_relative": cur.AreaRelative = ParseBool(val, false); break;
                        case "area_ref":
                            var rparts = val.Split(',');
                            if (rparts.Length == 2)
                            {
                                cur.AreaRefWidth = ParseInt(rparts[0].Trim(), 0);
                                cur.AreaRefHeight = ParseInt(rparts[1].Trim(), 0);
                            }
                            break;
                        case "mode":
                            PlaybackMode mode;
                            if (Enum.TryParse(val, true, out mode) && Enum.IsDefined(typeof(PlaybackMode), mode)) cur.Mode = mode;
                            break;
                    }
                }
            }
            // Old macros go into one profile per app they were limited to, so each keeps working the same way.
            var byApp = new List<Profile>();
            foreach (var m in loose)
            {
                string app = Macro.CleanApp(m.AppName);
                var p = byApp.FirstOrDefault(x => string.Equals(x.AppName, app, StringComparison.OrdinalIgnoreCase));
                if (p == null)
                {
                    p = new Profile { AppName = app, Name = app.Length == 0 ? "Default" : Profile.NameForApp(app) };
                    byApp.Add(p);
                }
                p.Macros.Add(m);
            }
            s.Profiles.InsertRange(0, byApp);
            MoveTriggersToMasterKeys(s.Profiles);
            s.EnsureProfile();
            foreach (var p in s.Profiles) p.Normalize();
            s.NormalizeOptions();
            return s;
        }

        /// <summary>
        /// Files from before master keys gave each key macro its own trigger key. The profile's master key is
        /// now the only trigger, so: a profile without one takes its first key macro's trigger, and key macros
        /// with a different trigger move to a new profile with that key as its master key, so every key still
        /// starts the same macros.
        /// </summary>
        private static void MoveTriggersToMasterKeys(List<Profile> profiles)
        {
            for (int i = 0; i < profiles.Count; i++)
            {
                var p = profiles[i];
                var keyed = p.Macros.Where(m => m.Source == TriggerSource.Key && m.TriggerKey != 0 && m.TriggerKey != KeyNames.VK_LBUTTON).ToList();
                if (keyed.Count == 0) continue;
                bool assigned = false;
                if (p.ToggleKey == 0) { p.ToggleKey = keyed[0].TriggerKey; assigned = true; }
                // Key macros used to wait for their key; now the key switches the profile, so a profile of only
                // key macros starts off and the first press starts them, as before.
                if (assigned && !p.Macros.Any(m => m.Source == TriggerSource.Image)) p.Enabled = false;
                foreach (var group in keyed.Where(m => m.TriggerKey != p.ToggleKey).GroupBy(m => m.TriggerKey).ToList())
                {
                    var np = new Profile
                    {
                        Name = p.Name + " (" + KeyNames.Name(group.Key) + ")",
                        AppName = p.AppName,
                        ToggleKey = group.Key,
                        Beep = p.Beep,
                        Enabled = false,
                    };
                    foreach (var m in group) { p.Macros.Remove(m); np.Macros.Add(m); }
                    profiles.Insert(++i, np);
                }
            }
        }

        private const string ImagesPrefix = "@images\\";

        /// <summary>Pictures in Curad's own images folder are saved by file name only, so settings survive a move to another PC.</summary>
        private static string ToStoredImagePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                string folder = ImagesFolder.TrimEnd('\\', '/');
                string dir = Path.GetDirectoryName(path);
                if (dir != null && string.Equals(dir.TrimEnd('\\', '/'), folder, StringComparison.OrdinalIgnoreCase))
                    return ImagesPrefix + Path.GetFileName(path);
            }
            catch { }
            return path;
        }

        private static string FromStoredImagePath(string stored)
        {
            if (stored.StartsWith(ImagesPrefix, StringComparison.OrdinalIgnoreCase) || stored.StartsWith("@images/", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(ImagesFolder, stored.Substring(ImagesPrefix.Length));
            return stored;
        }

        private static int ParseInt(string v, int fallback)
        {
            int r;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : fallback;
        }

        private static bool ParseBool(string v, bool fallback)
        {
            if (string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || v == "1") return true;
            if (string.Equals(v, "false", StringComparison.OrdinalIgnoreCase) || v == "0") return false;
            return fallback;
        }

        private static string Escape(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n");

        private static string Unescape(string s)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char c = s[++i];
                    sb.Append(c == 'n' ? '\n' : c);
                }
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }
    }
}
