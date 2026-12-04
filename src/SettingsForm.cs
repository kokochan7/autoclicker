using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AutoClicker
{
    /// <summary>Starting Curad with Windows, through the current user's Run key (no admin rights needed).</summary>
    internal static class StartWithWindows
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private static string Command(bool hidden) => "\"" + Application.ExecutablePath + "\"" + (hidden ? " --tray" : "");

        public static bool IsOn
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                        return k?.GetValue(AppInfo.Name) is string;
                }
                catch { return false; }
            }
        }

        /// <summary>Turns it on or off. On: Windows starts Curad hidden in the tray, since that's how it's normally wanted.</summary>
        public static void Set(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (k == null) return;
                if (on) k.SetValue(AppInfo.Name, Command(true));
                else if (k.GetValue(AppInfo.Name) != null) k.DeleteValue(AppInfo.Name, false);
            }
        }

        /// <summary>If Curad was moved since the entry was made, point the entry at where it is now.</summary>
        public static void FixPath()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    var v = k?.GetValue(AppInfo.Name) as string;
                    if (v != null && v != Command(true)) k.SetValue(AppInfo.Name, Command(true));
                }
            }
            catch { }
        }
    }

    /// <summary>App-wide options. Every change applies and saves straight away, like the rest of the app.</summary>
    internal sealed class SettingsForm : Form
    {
        private readonly AppSettings _s;
        private readonly Action _changed;
        private readonly string _folder;
        private DarkCombo _close;
        private CheckBox _startup, _startHidden, _beeps, _bars;
        private NumericUpDown _match, _scan;
        private Label _note;
        private bool _loading;

        /// <param name="changed">Called after every change, to apply and save it.</param>
        public SettingsForm(AppSettings settings, string settingsFolder, Action changed)
        {
            _s = settings;
            _changed = changed;
            _folder = settingsFolder;
            Build();
            LoadValues();
        }

        private static int S(int px) => Theme.S(px);

        private void Build()
        {
            Text = AppInfo.Name + " settings";
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(S(20), S(12), S(20), S(16));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var grid = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Dock = DockStyle.Fill, BackColor = Theme.Panel };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            Section(grid, "WINDOW");
            _close = new DarkCombo { Width = S(300) };
            _close.Items.AddRange(new object[] { "Keep Curad running in the tray", "Exit Curad completely" });
            _close.SelectedIndexChanged += (s, e) => Apply();
            Row(grid, "When I close the window", _close);
            _startup = Theme.MakeCheck("Start Curad when Windows starts (hidden in the tray)");
            _startup.CheckedChanged += (s, e) => ApplyStartup();
            Row(grid, "", _startup);
            _startHidden = Theme.MakeCheck("Start hidden in the tray when I open it myself too");
            _startHidden.CheckedChanged += (s, e) => Apply();
            Row(grid, "", _startHidden);

            Section(grid, "FEEDBACK");
            _beeps = Theme.MakeCheck("Beep when a master key switches a profile on or off");
            _beeps.CheckedChanged += (s, e) => Apply();
            Row(grid, "", _beeps);
            _bars = Theme.MakeCheck("Show the on-screen ON/OFF bars");
            _bars.CheckedChanged += (s, e) => Apply();
            Row(grid, "", _bars);

            Section(grid, "NEW IMAGE MACROS");
            _match = Theme.MakeNumber(Macro.MinMatchPercent, Macro.MaxMatchPercent);
            _match.ValueChanged += (s, e) => Apply();
            _match.KeyUp += (s, e) => Apply();
            Row(grid, "Match needed (%)", _match);
            _scan = Theme.MakeNumber(Macro.MinScanMs, Macro.MaxScanMs);
            _scan.ValueChanged += (s, e) => Apply();
            _scan.KeyUp += (s, e) => Apply();
            Row(grid, "Check screen every (ms)", _scan);

            _note = new Label { AutoSize = true, MaximumSize = new Size(S(520), 0), Font = Theme.Small, ForeColor = Theme.Dim, Margin = new Padding(0, S(12), 0, S(4)) };
            grid.Controls.Add(_note, 0, grid.RowCount);
            grid.SetColumnSpan(_note, 2);
            grid.RowCount++;

            var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Theme.Panel, Margin = new Padding(0, S(10), 0, 0) };
            var folder = Theme.MakeButton("Open settings folder"); folder.FitWidth("Open settings folder");
            folder.Click += (s, e) => OpenFolder();
            var reset = Theme.MakeButton("Reset these settings"); reset.FitWidth("Reset these settings");
            reset.Click += (s, e) => ResetAll();
            var done = Theme.MakeButton("Close", true); done.FitWidth("Close");
            done.Click += (s, e) => Close();
            buttons.Controls.AddRange(new Control[] { folder, reset, done });
            grid.Controls.Add(buttons, 0, grid.RowCount);
            grid.SetColumnSpan(buttons, 2);
            grid.RowCount++;

            Controls.Add(grid);
            CancelButton = null;
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        }

        private static void Section(TableLayoutPanel grid, string title)
        {
            var l = Theme.MakeLabel(title, Theme.Section, Theme.Accent);
            l.Margin = new Padding(0, grid.RowCount == 0 ? S(4) : S(14), 0, S(4));
            grid.Controls.Add(l, 0, grid.RowCount);
            grid.SetColumnSpan(l, 2);
            grid.RowCount++;
        }

        private static void Row(TableLayoutPanel grid, string label, Control c)
        {
            var l = Theme.MakeLabel(label, Theme.Body, Theme.Dim);
            grid.Controls.Add(l, 0, grid.RowCount);
            grid.Controls.Add(c, 1, grid.RowCount);
            grid.RowCount++;
        }

        private void LoadValues()
        {
            _loading = true;
            try
            {
                _close.SelectedIndex = _s.CloseToTray ? 0 : 1;
                _startup.Checked = StartWithWindows.IsOn;
                _startHidden.Checked = _s.StartInTray;
                _beeps.Checked = _s.Beeps;
                _bars.Checked = _s.ShowBars;
                _match.Value = _s.DefaultMatchPercent;
                _scan.Value = _s.DefaultScanMs;
            }
            finally { _loading = false; }
            UpdateNote();
        }

        private void Apply()
        {
            if (_loading) return;
            _s.CloseToTray = _close.SelectedIndex != 1;
            _s.StartInTray = _startHidden.Checked;
            _s.Beeps = _beeps.Checked;
            _s.ShowBars = _bars.Checked;
            _s.DefaultMatchPercent = (int)_match.Value;
            _s.DefaultScanMs = (int)_scan.Value;
            UpdateNote();
            _changed();
        }

        private void ApplyStartup()
        {
            if (_loading) return;
            try { StartWithWindows.Set(_startup.Checked); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't change the Windows startup setting: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _loading = true;
                try { _startup.Checked = StartWithWindows.IsOn; } finally { _loading = false; }
            }
            UpdateNote();
        }

        private void UpdateNote()
        {
            _note.Text = (_s.CloseToTray
                    ? "Closing the window keeps your macros working; exit from the tray icon."
                    : "Closing the window exits Curad and stops every macro.") +
                " The image defaults are used when a macro is switched to \"An image appears on screen\"; existing macros keep their own values." +
                " Beeps and bars can also be turned off for each profile.";
        }

        private void ResetAll()
        {
            _s.ResetOptions();
            try { StartWithWindows.Set(false); } catch { }
            LoadValues();
            _changed();
        }

        private void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(_folder);
                Process.Start("explorer.exe", "\"" + _folder + "\"");
            }
            catch (Exception ex) { MessageBox.Show(this, "Couldn't open the folder: " + ex.Message + "\n\n" + _folder, AppInfo.Name); }
        }
    }
}
