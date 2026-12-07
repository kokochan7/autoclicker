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

        /// <summary>Turns it on or off. On: Windows starts Curad hidden in the tray.</summary>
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

    /// <summary>App-wide options. Every change applies and saves immediately.</summary>
    internal sealed class SettingsForm : Form
    {
        private readonly AppSettings _s;
        private readonly Action _changed;
        private readonly string _folder;
        private Icon _ownIcon;
        private DarkCombo _close;
        private ToggleSwitch _startup, _startHidden, _beeps, _bars;
        private NumericUpDown _match, _scan;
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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyDarkTitleBar(Handle);
        }

        private void Build()
        {
            Text = AppInfo.Name + " Settings";
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(S(16));
            try { _ownIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = _ownIcon; } catch { }

            var card = new CardPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
            var grid = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                Dock = DockStyle.Fill,
                BackColor = Theme.Panel,
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            Section(grid, "WINDOW");
            _close = new DarkCombo { Width = S(220) };
            _close.Items.AddRange(new object[] { "Minimize to tray", "Exit completely" });
            _close.SelectedIndexChanged += (s, e) => Apply(false);
            Row(grid, "On close", _close);

            _startup = Theme.MakeToggle("Start with Windows");
            _startup.CheckedChanged += (s, e) => ApplyStartup();
            Row(grid, "", _startup);

            _startHidden = Theme.MakeToggle("Start minimized to tray");
            _startHidden.CheckedChanged += (s, e) => Apply(false);
            Row(grid, "", _startHidden);

            Section(grid, "FEEDBACK");
            _beeps = Theme.MakeToggle("Master key beeps");
            _beeps.CheckedChanged += (s, e) => Apply(false);
            Row(grid, "", _beeps);

            _bars = Theme.MakeToggle("Status overlays");
            _bars.CheckedChanged += (s, e) => Apply(false);
            Row(grid, "", _bars);

            Section(grid, "IMAGE DEFAULTS");
            _match = Theme.MakeNumber(Macro.MinMatchPercent, Macro.MaxMatchPercent);
            _match.ValueChanged += (s, e) => Apply(false);
            _match.KeyUp += (s, e) => Apply(true);
            Row(grid, "Match (%)", _match);

            _scan = Theme.MakeNumber(Macro.MinScanMs, Macro.MaxScanMs);
            _scan.ValueChanged += (s, e) => Apply(false);
            _scan.KeyUp += (s, e) => Apply(true);
            Row(grid, "Scan (ms)", _scan);

            var buttons = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                BackColor = Theme.Panel,
                Margin = new Padding(0, S(16), 0, 0),
            };
            var folder = Theme.MakeButton("Config folder"); folder.FitWidth("Config folder");
            folder.Click += (s, e) => OpenFolder();
            var reset = Theme.MakeButton("Reset", ButtonStyle.Danger); reset.FitWidth("Reset");
            reset.Click += (s, e) => ResetAll();
            var done = Theme.MakeButton("Done", ButtonStyle.Primary); done.FitWidth("Done");
            done.Click += (s, e) => Close();
            buttons.Controls.AddRange(new Control[] { folder, reset, done });
            grid.Controls.Add(buttons, 0, grid.RowCount);
            grid.SetColumnSpan(buttons, 2);
            grid.RowCount++;

            card.Controls.Add(grid);
            Controls.Add(card);
            CancelButton = null;
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        }

        private static void Section(TableLayoutPanel grid, string title)
        {
            var l = Theme.MakeLabel(title, Theme.Section, Theme.Accent);
            l.Margin = new Padding(0, grid.RowCount == 0 ? S(2) : S(14), 0, S(6));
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
        }

        private void Apply(bool fromTyping)
        {
            if (_loading) return;
            _s.CloseToTray = _close.SelectedIndex != 1;
            _s.StartInTray = _startHidden.Checked;
            _s.Beeps = _beeps.Checked;
            _s.ShowBars = _bars.Checked;
            if (fromTyping)
            {
                int v;
                if (Theme.TryReadInt(_match, out v)) _s.DefaultMatchPercent = v;
                if (Theme.TryReadInt(_scan, out v)) _s.DefaultScanMs = v;
            }
            else
            {
                _s.DefaultMatchPercent = (int)_match.Value;
                _s.DefaultScanMs = (int)_scan.Value;
            }
            _changed();
        }

        private void ApplyStartup()
        {
            if (_loading) return;
            try { StartWithWindows.Set(_startup.Checked); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Startup setting failed: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _loading = true;
                try { _startup.Checked = StartWithWindows.IsOn; } finally { _loading = false; }
            }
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
            catch (Exception ex) { MessageBox.Show(this, "Couldn't open folder: " + ex.Message + "\n\n" + _folder, AppInfo.Name); }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Apply(false);
            _ownIcon?.Dispose();
            _ownIcon = null;
            base.OnFormClosed(e);
        }
    }
}
