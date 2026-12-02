using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace AutoClicker
{
    internal sealed class MainForm : Form
    {
        private enum CaptureTarget { None, Trigger, Output }

        private readonly AppSettings _settings;
        private readonly string _settingsPath;
        private readonly MacroEngine _engine;
        private readonly InputHook _hook;

        // Header and list
        private FlatButton _masterButton;
        private ListBox _list;
        private FlatButton _newButton, _duplicateButton, _deleteButton;

        // Editor
        private Panel _editor;
        private Label _emptyLabel;
        private TextBox _name;
        private CheckBox _enabled;
        private FlatButton _triggerButton, _outputButton;
        private DarkCombo _mode;
        private NumericUpDown _repeat, _delay, _hold;
        private Label _repeatLabel, _modeHelp, _warning;
        private CheckBox _block;

        // Footer and tray
        private Label _status;
        private NotifyIcon _tray;
        private ToolStripMenuItem _trayToggle;

        private readonly Timer _saveTimer = new Timer { Interval = 400 };
        private readonly Timer _statusTimer = new Timer { Interval = 250 };
        private bool _loading;
        private bool _exiting;
        private bool _trayTipShown;
        private string _saveError;

        // Key capture: written on the UI thread, read on the hook thread.
        private volatile CaptureTarget _capture = CaptureTarget.None;
        private readonly HashSet<int> _captureSwallowUp = new HashSet<int>(); // hook thread only

        private static readonly string[] ModeNames =
        {
            "Play once",
            "Play multiple times",
            "Toggle continuous playback on/off",
            "Play while assigned key is pressed",
            "Queue",
        };

        public MainForm(AppSettings settings, string settingsPath, bool startHidden)
        {
            _settings = settings;
            _settingsPath = settingsPath;
            _engine = new MacroEngine(new InputSender());
            _engine.On = settings.MacrosOn;
            _engine.SetMacros(settings.Macros);

            BuildUi();
            BuildTray();
            LoadList(0);
            UpdateMaster();

            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); ApplyAndSave(); };
            _statusTimer.Tick += (s, e) => UpdateStatus();
            _statusTimer.Start();

            _hook = new InputHook(OnInput);
            _hook.Start();

            _startHidden = startHidden;
        }

        private bool _startHidden;

        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden)
            {
                // Started with --tray: create the window but keep it hidden until opened from the tray.
                _startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        // ───────────────────────────── Input from the hook thread ─────────────────────────────

        private bool OnInput(int vk, bool down)
        {
            var target = _capture;
            if (target != CaptureTarget.None)
            {
                if (!down) return _captureSwallowUp.Remove(vk);
                if (vk == 0x1B) // Esc cancels
                {
                    _capture = CaptureTarget.None;
                    _captureSwallowUp.Add(vk);
                    BeginInvoke((Action)(() => EndCapture(0)));
                    return true;
                }
                if (target == CaptureTarget.Trigger && vk == KeyNames.VK_LBUTTON) return false; // never a trigger
                _capture = CaptureTarget.None;
                _captureSwallowUp.Add(vk);
                BeginInvoke((Action)(() => EndCapture(vk, target)));
                return true;
            }
            _captureSwallowUp.Clear();
            return _engine.HandleInput(vk, down);
        }

        // ───────────────────────────── UI construction ─────────────────────────────

        private void BuildUi()
        {
            Text = AppInfo.Name;
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            // Sizes are scaled by hand with S() so the window looks the same at 100%, 150%, 200% (4K) and so on.
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(860), S(560));
            MinimumSize = new Size(S(760), S(520));
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // Header
            var header = new Panel { Dock = DockStyle.Top, Height = S(64), BackColor = Theme.Panel, Padding = new Padding(S(20), 0, S(20), 0) };
            var title = new Label { Text = "CLICK++", Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true, Location = new Point(S(20), S(10)) };
            var subtitle = new Label { Text = "Key repeat and macro playback", Font = Theme.Small, ForeColor = Theme.Dim, AutoSize = true, Location = new Point(S(22), S(38)) };
            _masterButton = new FlatButton { Width = S(150), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            _masterButton.Height = Math.Max(S(34), _masterButton.Font.Height + S(16));
            _masterButton.FitWidth("MACROS OFF", "MACROS ON");
            _masterButton.Location = new Point(header.Width - S(20) - _masterButton.Width, S(15));
            _masterButton.Click += (s, e) => SetMaster(!_engine.On);
            subtitle.Top = title.Top + title.PreferredHeight;
            header.Height = Math.Max(header.Height, subtitle.Top + subtitle.PreferredHeight + S(10));
            _masterButton.Top = Math.Max(S(8), (header.Height - _masterButton.Height) / 2);
            header.Controls.Add(title);
            header.Controls.Add(subtitle);
            header.Controls.Add(_masterButton);
            header.Resize += (s, e) => _masterButton.Left = header.ClientSize.Width - S(20) - _masterButton.Width;

            // Footer
            var footer = new Panel { Dock = DockStyle.Bottom, Height = S(30), BackColor = Theme.Panel, Padding = new Padding(S(20), 0, S(20), 0) };
            _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = Theme.Small, ForeColor = Theme.Dim };
            footer.Controls.Add(_status);

            // Left: macro list
            var left = new Panel { Dock = DockStyle.Left, Width = S(250), BackColor = Theme.Back, Padding = new Padding(S(20), S(16), S(12), S(16)) };
            var listHeader = Theme.MakeLabel("MACROS", Theme.Section, Theme.Accent);
            listHeader.Dock = DockStyle.Top;
            _list = new ListBox
            {
                Dock = DockStyle.Fill,
                BackColor = Theme.Panel,
                ForeColor = Theme.Text,
                BorderStyle = BorderStyle.None,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Math.Max(S(44), Theme.BodyBold.Height + Theme.Small.Height + S(10)),
                IntegralHeight = false,
            };
            _list.DrawItem += DrawListItem;
            _list.SelectedIndexChanged += (s, e) => LoadEditor();
            var listButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = S(42), Padding = new Padding(0, S(6), 0, 0), BackColor = Theme.Back, WrapContents = false };
            _newButton = Theme.MakeButton("+ New", true); _newButton.Width = S(70);
            _duplicateButton = Theme.MakeButton("Copy"); _duplicateButton.Width = S(68);
            _deleteButton = Theme.MakeButton("Delete"); _deleteButton.Width = S(68);
            _newButton.FitWidth("+ New"); _duplicateButton.FitWidth("Copy"); _deleteButton.FitWidth("Delete");
            listButtons.Height = _newButton.Height + S(12);
            left.Width = Math.Max(left.Width, _newButton.Width + _duplicateButton.Width + _deleteButton.Width + S(20 + 12 + 18));
            _newButton.Click += (s, e) => AddMacro(NewDefaultMacro());
            _duplicateButton.Click += (s, e) => { var m = Selected; if (m != null) { var c = m.Clone(); c.Name = m.Name + " (copy)"; AddMacro(c); } };
            _deleteButton.Click += (s, e) => DeleteSelected();
            listButtons.Controls.AddRange(new Control[] { _newButton, _duplicateButton, _deleteButton });
            var listSpacer = new Panel { Dock = DockStyle.Top, Height = S(6) };
            left.Controls.Add(_list);
            left.Controls.Add(listSpacer);
            left.Controls.Add(listHeader);
            left.Controls.Add(listButtons);

            // Right: editor
            var right = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Back, Padding = new Padding(S(12), S(16), S(20), S(16)) };
            _editor = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Padding = new Padding(S(20), S(14), S(20), S(14)), AutoScroll = true };
            _emptyLabel = Theme.MakeLabel("Click \"+ New\" to make your first macro.", Theme.Body, Theme.Dim);
            _emptyLabel.Location = new Point(S(20), S(20));
            right.Controls.Add(_editor);
            right.Controls.Add(_emptyLabel);

            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                BackColor = Theme.Panel,
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var section = Theme.MakeLabel("MACRO", Theme.Section, Theme.Accent);
            grid.Controls.Add(section, 0, 0);
            grid.SetColumnSpan(section, 2);

            _name = Theme.MakeText();
            _name.Width = S(300);
            _name.TextChanged += (s, e) => Changed();
            AddRow(grid, "Name", _name);

            _enabled = Theme.MakeCheck("This macro is active");
            _enabled.CheckedChanged += (s, e) => Changed();
            AddRow(grid, "", _enabled);

            _triggerButton = Theme.MakeButton("");
            _triggerButton.Width = S(300);
            _triggerButton.Click += (s, e) => BeginCapture(CaptureTarget.Trigger);
            AddRow(grid, "Trigger key", _triggerButton);

            _outputButton = Theme.MakeButton("");
            _outputButton.Width = S(300);
            _outputButton.Click += (s, e) => BeginCapture(CaptureTarget.Output);
            AddRow(grid, "Key to repeat", _outputButton);

            _mode = new DarkCombo { Width = S(300) };
            _mode.Items.AddRange(ModeNames);
            _mode.SelectedIndexChanged += (s, e) => Changed();
            AddRow(grid, "Playback option", _mode);

            _repeat = Theme.MakeNumber(1, Macro.MaxRepeatCount);
            _repeat.ValueChanged += (s, e) => Changed();
            _repeatLabel = AddRow(grid, "Number of times", _repeat);

            _delay = Theme.MakeNumber(Macro.MinDelayMs, Macro.MaxDelayMs);
            _delay.ValueChanged += (s, e) => Changed();
            AddRow(grid, "Delay between presses (ms)", _delay);

            _hold = Theme.MakeNumber(0, Macro.MaxHoldMs);
            _hold.ValueChanged += (s, e) => Changed();
            AddRow(grid, "Hold each press (ms)", _hold);

            _block = Theme.MakeCheck("Block the trigger key's normal action");
            _block.CheckedChanged += (s, e) => Changed();
            AddRow(grid, "", _block);

            _modeHelp = new Label { AutoSize = true, MaximumSize = new Size(S(480), 0), Font = Theme.Body, ForeColor = Theme.Dim, Margin = new Padding(0, S(14), 0, S(4)) };
            grid.Controls.Add(_modeHelp, 0, grid.RowCount);
            grid.SetColumnSpan(_modeHelp, 2);
            grid.RowCount++;

            _warning = new Label { AutoSize = true, MaximumSize = new Size(S(480), 0), Font = Theme.Body, ForeColor = Theme.Warn, Margin = new Padding(0, S(4), 0, S(4)) };
            grid.Controls.Add(_warning, 0, grid.RowCount);
            grid.SetColumnSpan(_warning, 2);
            grid.RowCount++;

            _editor.Controls.Add(grid);

            Controls.Add(right);
            Controls.Add(left);
            Controls.Add(footer);
            Controls.Add(header);
        }

        private static int S(int px) => Theme.S(px);

        private static Label AddRow(TableLayoutPanel grid, string label, Control control)
        {
            int row = grid.RowCount;
            if (row == 0) row = 1; // row 0 holds the section title
            var l = Theme.MakeLabel(label, Theme.Body, Theme.Dim);
            grid.Controls.Add(l, 0, row);
            grid.Controls.Add(control, 1, row);
            grid.RowCount = row + 1;
            return l;
        }

        private void BuildTray()
        {
            var menu = new ContextMenuStrip { BackColor = Theme.Panel, ForeColor = Theme.Text, ShowImageMargin = false };
            var open = new ToolStripMenuItem("Open " + AppInfo.Name, null, (s, e) => ShowFromTray());
            _trayToggle = new ToolStripMenuItem("Macros on", null, (s, e) => SetMaster(!_engine.On));
            var exit = new ToolStripMenuItem("Exit", null, (s, e) => ExitApp());
            menu.Items.AddRange(new ToolStripItem[] { open, _trayToggle, new ToolStripSeparator(), exit });

            _tray = new NotifyIcon
            {
                Icon = Icon ?? SystemIcons.Application,
                Text = AppInfo.Name,
                ContextMenuStrip = menu,
                Visible = true,
            };
            _tray.DoubleClick += (s, e) => ShowFromTray();
        }

        // ───────────────────────────── List ─────────────────────────────

        private Macro Selected => _list.SelectedIndex >= 0 && _list.SelectedIndex < _settings.Macros.Count ? _settings.Macros[_list.SelectedIndex] : null;

        private void LoadList(int select)
        {
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var m in _settings.Macros) _list.Items.Add(m);
            _list.EndUpdate();
            if (_settings.Macros.Count > 0) _list.SelectedIndex = Math.Max(0, Math.Min(select, _settings.Macros.Count - 1));
            LoadEditor();
        }

        private void DrawListItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _settings.Macros.Count) return;
            var m = _settings.Macros[e.Index];
            bool sel = (e.State & DrawItemState.Selected) != 0;
            using (var b = new SolidBrush(sel ? Theme.FieldHover : Theme.Panel)) e.Graphics.FillRectangle(b, e.Bounds);
            if (sel) using (var a = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(a, e.Bounds.X, e.Bounds.Y, S(3), e.Bounds.Height);

            int nameH = Theme.BodyBold.Height, subH = Theme.Small.Height;
            int top = e.Bounds.Y + Math.Max(0, (e.Bounds.Height - nameH - subH) / 2);
            var nameRect = new Rectangle(e.Bounds.X + S(12), top, e.Bounds.Width - S(16), nameH);
            var subRect = new Rectangle(e.Bounds.X + S(12), top + nameH, e.Bounds.Width - S(16), subH);
            string name = string.IsNullOrWhiteSpace(m.Name) ? "(no name)" : m.Name;
            TextRenderer.DrawText(e.Graphics, name, Theme.BodyBold, nameRect, m.Enabled ? Theme.Text : Theme.Dim, TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
            string sub = m.IsComplete
                ? KeyNames.Name(m.TriggerKey) + "  >  " + KeyNames.Name(m.OutputKey) + "  every " + m.DelayMs + " ms"
                : "Keys not set yet";
            if (!m.Enabled) sub = "Off  ·  " + sub;
            TextRenderer.DrawText(e.Graphics, sub, Theme.Small, subRect, Theme.Dim, TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
        }

        private static Macro NewDefaultMacro() => new Macro
        {
            Name = "Auto repeat",
            Mode = PlaybackMode.Toggle,
            DelayMs = 200,
            HoldMs = 20,
            RepeatCount = 5,
            BlockTrigger = true,
        };

        private void AddMacro(Macro m)
        {
            _settings.Macros.Add(m);
            LoadList(_settings.Macros.Count - 1);
            ScheduleSave();
            _name.Focus();
            _name.SelectAll();
        }

        private void DeleteSelected()
        {
            int i = _list.SelectedIndex;
            if (i < 0) return;
            var m = _settings.Macros[i];
            var answer = MessageBox.Show(this, "Delete \"" + m.Name + "\"?", AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            _settings.Macros.RemoveAt(i);
            LoadList(i);
            ScheduleSave();
        }

        // ───────────────────────────── Editor ─────────────────────────────

        private void LoadEditor()
        {
            CancelCapture();
            var m = Selected;
            _editor.Visible = m != null;
            _emptyLabel.Visible = m == null;
            _duplicateButton.Enabled = _deleteButton.Enabled = m != null;
            if (m == null) return;

            _loading = true;
            try
            {
                _name.Text = m.Name;
                _enabled.Checked = m.Enabled;
                _mode.SelectedIndex = (int)m.Mode;
                _repeat.Value = m.RepeatCount;
                _delay.Value = m.DelayMs;
                _hold.Value = m.HoldMs;
                _block.Checked = m.BlockTrigger;
            }
            finally { _loading = false; }
            RefreshEditorText();
        }

        private void Changed()
        {
            if (_loading) return;
            var m = Selected;
            if (m == null) return;
            m.Name = _name.Text;
            m.Enabled = _enabled.Checked;
            if (_mode.SelectedIndex >= 0) m.Mode = (PlaybackMode)_mode.SelectedIndex;
            m.RepeatCount = (int)_repeat.Value;
            m.DelayMs = (int)_delay.Value;
            m.HoldMs = (int)_hold.Value;
            m.BlockTrigger = _block.Checked;
            RefreshEditorText();
            _list.Invalidate();
            ScheduleSave();
        }

        private void RefreshEditorText()
        {
            var m = Selected;
            if (m == null) return;
            if (_capture == CaptureTarget.None)
            {
                _triggerButton.Text = m.TriggerKey == 0 ? "Click, then press a key or mouse button" : KeyNames.Name(m.TriggerKey);
                _outputButton.Text = m.OutputKey == 0 ? "Click, then press a key or mouse button" : KeyNames.Name(m.OutputKey);
            }
            bool usesCount = m.Mode == PlaybackMode.PlayMultipleTimes || m.Mode == PlaybackMode.Queue;
            _repeat.Enabled = usesCount;
            _repeatLabel.ForeColor = usesCount ? Theme.Dim : Theme.Border;

            string trig = m.TriggerKey == 0 ? "the trigger" : KeyNames.Name(m.TriggerKey);
            string outKey = m.OutputKey == 0 ? "the key" : KeyNames.Name(m.OutputKey);
            switch (m.Mode)
            {
                case PlaybackMode.PlayOnce:
                    _modeHelp.Text = "Each press of " + trig + " plays " + outKey + " once."; break;
                case PlaybackMode.PlayMultipleTimes:
                    _modeHelp.Text = "Each press of " + trig + " plays " + outKey + " " + m.RepeatCount + " times, " + m.DelayMs + " ms apart. Pressing it again while it plays does nothing."; break;
                case PlaybackMode.Toggle:
                    _modeHelp.Text = "Press " + trig + " to start repeating " + outKey + " every " + m.DelayMs + " ms. Press it again to stop."; break;
                case PlaybackMode.WhileHeld:
                    _modeHelp.Text = "Hold " + trig + " to repeat " + outKey + " every " + m.DelayMs + " ms. Let go to stop."; break;
                case PlaybackMode.Queue:
                    _modeHelp.Text = "Each press of " + trig + " adds " + m.RepeatCount + " presses of " + outKey + " to a queue. Queued presses play in order, " + m.DelayMs + " ms apart."; break;
            }

            var warnings = new List<string>();
            if (m.HoldMs >= m.DelayMs) warnings.Add("Hold time is as long as the delay, so each press is shortened to " + m.EffectiveHoldMs + " ms.");
            foreach (var other in _settings.Macros)
                if (other != m && other.Enabled && m.Enabled && other.TriggerKey != 0 && other.TriggerKey == m.TriggerKey)
                { warnings.Add("\"" + other.Name + "\" uses the same trigger key, so both will play."); break; }
            _warning.Text = string.Join("\n", warnings);
            _warning.Visible = warnings.Count > 0;
        }

        // ───────────────────────────── Key capture ─────────────────────────────

        private void BeginCapture(CaptureTarget target)
        {
            if (Selected == null) return;
            _engine.StopAll();
            _capture = target;
            var b = target == CaptureTarget.Trigger ? _triggerButton : _outputButton;
            b.Primary = true;
            b.Text = "Press a key or mouse button (Esc to cancel)";
            b.Invalidate();
        }

        private void EndCapture(int vk, CaptureTarget target = CaptureTarget.None)
        {
            _capture = CaptureTarget.None;
            var m = Selected;
            if (m != null && vk != 0)
            {
                if (target == CaptureTarget.Trigger) m.TriggerKey = vk;
                else if (target == CaptureTarget.Output) m.OutputKey = vk;
                ScheduleSave();
            }
            _triggerButton.Primary = _outputButton.Primary = false;
            _triggerButton.Invalidate();
            _outputButton.Invalidate();
            RefreshEditorText();
            _list.Invalidate();
        }

        private void CancelCapture()
        {
            if (_capture != CaptureTarget.None) EndCapture(0);
        }

        // ───────────────────────────── Saving and state ─────────────────────────────

        private void ScheduleSave()
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private void ApplyAndSave()
        {
            _engine.SetMacros(_settings.Macros);
            _settings.MacrosOn = _engine.On;
            try { _settings.Save(_settingsPath); _saveError = null; }
            catch (Exception ex) { _saveError = "Could not save settings: " + ex.Message; }
            UpdateStatus();
        }

        private void SetMaster(bool on)
        {
            _engine.On = on;
            UpdateMaster();
            ScheduleSave();
        }

        private void UpdateMaster()
        {
            bool on = _engine.On;
            _masterButton.Text = on ? "MACROS ON" : "MACROS OFF";
            _masterButton.Primary = on;
            _masterButton.Invalidate();
            _trayToggle.Checked = on;
            _tray.Text = on ? AppInfo.Name + " (on)" : AppInfo.Name + " (off)";
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (_saveError != null) { _status.Text = _saveError; _status.ForeColor = Theme.Warn; return; }
            int playing = _engine.PlayingCount;
            string s = _engine.On ? "Macros are on" : "Macros are off: trigger keys work normally";
            if (playing > 0) s += "   ·   " + playing + " playing";
            _status.Text = s;
            _status.ForeColor = playing > 0 ? Theme.Good : Theme.Dim;
        }

        // ───────────────────────────── Window and tray ─────────────────────────────

        private void ShowFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                // The X button hides to the tray so macros keep working.
                e.Cancel = true;
                CancelCapture();
                Hide();
                if (!_trayTipShown)
                {
                    _trayTipShown = true;
                    _tray.ShowBalloonTip(3000, AppInfo.Name + " is still running",
                        "Your macros keep working. Right-click the tray icon to turn them off or exit.", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        private void ExitApp()
        {
            _exiting = true;
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _saveTimer.Stop();
            _statusTimer.Stop();
            _hook.Dispose();
            _engine.StopAll();
            _engine.WaitAllIdle(1000);
            ApplyAndSaveQuietly();
            _tray.Visible = false;
            _tray.Dispose();
            base.OnFormClosed(e);
        }

        private void ApplyAndSaveQuietly()
        {
            _settings.MacrosOn = _engine.On;
            try { _settings.Save(_settingsPath); } catch { }
        }
    }
}
