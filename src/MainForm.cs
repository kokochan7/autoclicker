using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace AutoClicker
{
    internal sealed class MainForm : Form
    {
        private enum CaptureTarget { None, Trigger, Output }

        private readonly AppSettings _settings;
        private readonly string _settingsPath;
        private readonly MacroEngine _engine;
        private InputHook _hook;
        private readonly InputSender _sender = new InputSender();
        private long _lastHookRestartMs = -100000;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private CheckBox _tolerant, _anySize, _fast;
        private bool _blockTipShown;
        private Label _optionsLabel;
        private FlowLayoutPanel _optionsRow;
        private readonly ScreenWatcher _watcher;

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
        private Label _triggerLabel, _outputLabel;

        // App filter
        private DarkCombo _app;
        private FlatButton _pickAppButton;
        private readonly Timer _pickAppTimer = new Timer { Interval = 150 };
        private DateTime _pickAppUntil;

        // Image trigger
        private DarkCombo _source;
        private PictureBox _preview;
        private FlowLayoutPanel _imageRow, _areaRow;
        private FlatButton _captureButton, _loadButton, _pickAreaButton, _clearAreaButton;
        private NumericUpDown _match, _scan, _repress;
        private Label _repressLabel;
        private FlatButton _logButton;
        private FlowLayoutPanel _liveRow;
        private Label _imageLabel, _matchLabel, _scanLabel, _areaLabel, _liveLabel, _areaText, _imageStatus;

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
            _engine = new MacroEngine(_sender, ForegroundApp.Current);
            _engine.On = settings.MacrosOn;
            _engine.SetMacros(settings.Macros);
            _watcher = new ScreenWatcher(_engine);

            BuildUi();
            BuildTray();
            LoadList(0);
            UpdateMaster();

            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); ApplyAndSave(); };
            _statusTimer.Tick += (s, e) => { UpdateStatus(); UpdateImageStatus(); _watcher.CheckHealth(); CheckHook(); };
            // Typed numbers count straight away, not only when the box loses focus.
            foreach (var n in new[] { _repeat, _delay, _hold, _match, _scan, _repress }) n.KeyUp += (s, e) => Changed();
            _statusTimer.Start();

            _hook = new InputHook(OnInput);
            _hook.Start();
            _watcher.Start();

            Move += (s, e) => TrackOwnWindow();
            Resize += (s, e) => TrackOwnWindow();
            VisibleChanged += (s, e) => TrackOwnWindow();
            Activated += (s, e) => TrackOwnWindow();
            Deactivate += (s, e) => TrackOwnWindow();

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
            var title = new Label { Text = "CURAD", Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true, Location = new Point(S(20), S(10)) };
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
            _duplicateButton.Click += (s, e) => { var m = Selected; if (m != null) { var c = m.Clone(); c.Id = Guid.NewGuid().ToString("N"); c.Name = m.Name + " (copy)"; AddMacro(c); } };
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

            BuildAppRow(grid);

            _source = new DarkCombo { Width = S(300) };
            _source.Items.AddRange(new object[] { "A key or mouse button is pressed", "An image appears on screen" });
            _source.SelectedIndexChanged += (s, e) => Changed();
            AddRow(grid, "Start when", _source);

            _triggerButton = Theme.MakeButton("");
            _triggerButton.Width = S(300);
            _triggerButton.Click += (s, e) => BeginCapture(CaptureTarget.Trigger);
            _triggerLabel = AddRow(grid, "Trigger key", _triggerButton);

            BuildImageRows(grid);

            _outputButton = Theme.MakeButton("");
            _outputButton.Width = S(300);
            _outputButton.Click += (s, e) => BeginCapture(CaptureTarget.Output);
            _outputLabel = AddRow(grid, "Key to repeat", _outputButton);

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

        /// <summary>An app in the "Only in app" list. Empty name = any app.</summary>
        private sealed class AppItem
        {
            public string Name, Title;
            public override string ToString() =>
                string.IsNullOrEmpty(Name) ? "Any app (whole PC)" : (string.IsNullOrEmpty(Title) ? Name : Name + "  (" + Title + ")");
        }

        private void BuildAppRow(TableLayoutPanel grid)
        {
            _app = new DarkCombo { Width = S(300), DropDownWidth = S(460), MaxDropDownItems = 16 };
            _app.DropDown += (s, e) => FillAppList(true);
            _app.SelectedIndexChanged += (s, e) => Changed();
            _pickAppButton = Theme.MakeButton("Pick by clicking its window");
            _pickAppButton.Width = S(300);
            _pickAppButton.Click += (s, e) => BeginPickApp();
            _pickAppTimer.Tick += (s, e) => PickAppTick();
            var box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            box.Controls.Add(_app);
            box.Controls.Add(_pickAppButton);
            AddRow(grid, "Only in app", box);
        }

        /// <summary>Fills the app list with running windowed apps, keeping the macro's app even if it isn't running.</summary>
        private void FillAppList(bool listRunning)
        {
            var m = Selected;
            string current = m?.AppName ?? "";
            var items = new List<AppItem> { new AppItem { Name = "" } };
            if (listRunning)
            {
                try
                {
                    foreach (var kv in ForegroundApp.WindowedApps())
                        if (!Macro.SameApp(kv.Key, Application.ExecutablePath))
                            items.Add(new AppItem { Name = kv.Key, Title = Shorten(kv.Value, 50) });
                }
                catch { }
            }
            int select = 0;
            if (current.Length > 0)
            {
                select = items.FindIndex(i => Macro.SameApp(i.Name, current));
                if (select < 0)
                {
                    items.Insert(1, new AppItem { Name = current, Title = listRunning ? "not running" : null });
                    select = 1;
                }
            }
            bool wasLoading = _loading;
            _loading = true;
            try
            {
                _app.BeginUpdate();
                _app.Items.Clear();
                _app.Items.AddRange(items.ToArray());
                _app.SelectedIndex = select;
                _app.EndUpdate();
            }
            finally { _loading = wasLoading; }
        }

        private static string Shorten(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        private void BeginPickApp()
        {
            if (Selected == null) return;
            if (_pickAppTimer.Enabled) { EndPickApp(null); return; }
            _pickAppUntil = DateTime.UtcNow.AddSeconds(15);
            _pickAppButton.Primary = true;
            _pickAppButton.Text = "Now click the app's window...";
            _pickAppButton.Invalidate();
            _pickAppTimer.Start();
        }

        private void PickAppTick()
        {
            if (DateTime.UtcNow > _pickAppUntil) { EndPickApp(null); return; }
            string name = ForegroundApp.Current();
            // Wait until some other app comes to the front.
            if (string.IsNullOrEmpty(name) || Macro.SameApp(name, Application.ExecutablePath)) return;
            EndPickApp(name);
            Activate(); // come back so they can see what was picked
        }

        private void EndPickApp(string name)
        {
            _pickAppTimer.Stop();
            _pickAppButton.Primary = false;
            _pickAppButton.Text = "Pick by clicking its window";
            _pickAppButton.Invalidate();
            var m = Selected;
            if (m == null || name == null) return;
            m.AppName = Macro.CleanApp(name);
            FillAppList(false);
            AfterImageEdit();
        }

        private void BuildImageRows(TableLayoutPanel grid)
        {
            _preview = new PictureBox
            {
                Width = S(64), Height = S(64),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Theme.Field,
                Margin = new Padding(0, S(3), S(10), S(3)),
            };
            _captureButton = Theme.MakeButton("Capture from screen", true);
            _captureButton.FitWidth("Capture from screen");
            _captureButton.Click += (s, e) => CaptureImage();
            _loadButton = Theme.MakeButton("Load image file...");
            _loadButton.FitWidth("Load image file...");
            _loadButton.Click += (s, e) => LoadImageFile();
            int bw = Math.Max(_captureButton.Width, _loadButton.Width);
            _captureButton.Width = _loadButton.Width = bw;
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            buttons.Controls.Add(_captureButton);
            buttons.Controls.Add(_loadButton);
            _imageRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            _imageRow.Controls.Add(_preview);
            _imageRow.Controls.Add(buttons);
            _imageLabel = AddRow(grid, "Image to watch for", _imageRow);

            _match = Theme.MakeNumber(Macro.MinMatchPercent, Macro.MaxMatchPercent);
            _match.ValueChanged += (s, e) => Changed();
            _matchLabel = AddRow(grid, "Match needed (%)", _match);

            _scan = Theme.MakeNumber(Macro.MinScanMs, Macro.MaxScanMs);
            _scan.ValueChanged += (s, e) => Changed();
            _scanLabel = AddRow(grid, "Check screen every (ms)", _scan);

            _repress = Theme.MakeNumber(0, Macro.MaxRepressMs);
            _repress.Increment = 100;
            _repress.ValueChanged += (s, e) => Changed();
            _repressLabel = AddRow(grid, "Press again if still there (ms)", _repress);

            _tolerant = Theme.MakeCheck("Ignore brightness changes (flashes, darker scenes)");
            _anySize = Theme.MakeCheck("Also find it 10–20% bigger or smaller");
            _fast = Theme.MakeCheck("Fast DirectX capture (experimental)");
            foreach (var c in new[] { _tolerant, _anySize, _fast }) c.CheckedChanged += (s, e) => Changed();
            _optionsRow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            _optionsRow.Controls.AddRange(new Control[] { _tolerant, _anySize, _fast });
            _optionsLabel = AddRow(grid, "Matching", _optionsRow);

            _areaText = new Label { AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, S(6), S(6), S(2)) };
            _pickAreaButton = Theme.MakeButton("Pick area");
            _pickAreaButton.FitWidth("Pick area");
            _pickAreaButton.Click += (s, e) => PickArea();
            _clearAreaButton = Theme.MakeButton("Whole screen");
            _clearAreaButton.FitWidth("Whole screen");
            _clearAreaButton.Click += (s, e) => { var m = Selected; if (m == null) return; m.AreaX = m.AreaY = m.AreaWidth = m.AreaHeight = 0; AfterImageEdit(); };
            var areaButtons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            areaButtons.Controls.Add(_pickAreaButton);
            areaButtons.Controls.Add(_clearAreaButton);
            _areaRow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            _areaRow.Controls.Add(_areaText);
            _areaRow.Controls.Add(areaButtons);
            _areaLabel = AddRow(grid, "Where to look", _areaRow);

            _imageStatus = new Label { AutoSize = true, MaximumSize = new Size(S(320), 0), Font = Theme.Body, ForeColor = Theme.Good, Margin = new Padding(0, S(6), S(6), S(6)) };
            _logButton = Theme.MakeButton("Open log");
            _logButton.FitWidth("Open log");
            _logButton.Click += (s, e) => OpenLog();
            _liveRow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            _liveRow.Controls.Add(_imageStatus);
            _liveRow.Controls.Add(_logButton);
            _liveLabel = AddRow(grid, "Live", _liveRow);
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
            string sub;
            if (m.Source == TriggerSource.Image)
                sub = !m.IsComplete ? "Image or key not set yet"
                    : "Image  >  " + KeyNames.Name(m.OutputKey) + (m.Mode == PlaybackMode.PlayOnce ? "  once" : "  every " + m.DelayMs + " ms");
            else
                sub = m.IsComplete
                    ? KeyNames.Name(m.TriggerKey) + "  >  " + KeyNames.Name(m.OutputKey) + "  every " + m.DelayMs + " ms"
                    : "Keys not set yet";
            if (m.HasApp) sub += "  ·  " + m.AppName;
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
            DeleteUnusedImage(m.ImagePath); // only if no other macro uses the same picture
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
                _source.SelectedIndex = (int)m.Source;
                _match.Value = m.MatchPercent;
                _scan.Value = m.ScanMs;
                _repress.Value = m.RepressMs;
                _tolerant.Checked = m.Tolerant;
                _anySize.Checked = m.AnySize;
                _fast.Checked = m.FastCapture;
            }
            finally { _loading = false; }
            if (_pickAppTimer.Enabled) EndPickApp(null);
            FillAppList(false);
            LoadPreview(m.ImagePath);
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
            var source = _source.SelectedIndex == 1 ? TriggerSource.Image : TriggerSource.Key;
            if (source != m.Source)
            {
                m.Source = source;
                // "Press once each time it shows up" is what an image trigger is usually for.
                if (source == TriggerSource.Image && m.Mode == PlaybackMode.Toggle)
                {
                    m.Mode = PlaybackMode.PlayOnce;
                    _loading = true;
                    try { _mode.SelectedIndex = (int)m.Mode; } finally { _loading = false; }
                }
            }
            var app = _app.SelectedItem as AppItem;
            if (app != null) m.AppName = app.Name ?? "";
            m.MatchPercent = (int)_match.Value;
            m.ScanMs = (int)_scan.Value;
            m.RepressMs = (int)_repress.Value;
            m.Tolerant = _tolerant.Checked;
            m.AnySize = _anySize.Checked;
            m.FastCapture = _fast.Checked;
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
            bool image = m.Source == TriggerSource.Image;
            SetRowVisible(_triggerLabel, _triggerButton, !image);
            SetRowVisible(_imageLabel, _imageRow, image);
            SetRowVisible(_matchLabel, _match, image);
            SetRowVisible(_scanLabel, _scan, image);
            SetRowVisible(_areaLabel, _areaRow, image);
            SetRowVisible(_liveLabel, _liveRow, image);
            bool once = m.Mode == PlaybackMode.PlayOnce || m.Mode == PlaybackMode.PlayMultipleTimes;
            SetRowVisible(_repressLabel, _repress, image && once);
            SetRowVisible(_optionsLabel, _optionsRow, image);
            _block.Visible = !image;
            _outputLabel.Text = image && m.Mode == PlaybackMode.PlayOnce ? "Key to press" : "Key to repeat";
            _areaText.Text = m.HasArea ? "Area " + m.AreaWidth + " × " + m.AreaHeight + " at (" + m.AreaX + ", " + m.AreaY + ")" : "Whole screen (all monitors)";
            _clearAreaButton.Enabled = m.HasArea;
            if (image) UpdateImageStatus();

            bool usesCount = m.Mode == PlaybackMode.PlayMultipleTimes || m.Mode == PlaybackMode.Queue;
            _repeat.Enabled = usesCount;
            _repeatLabel.ForeColor = usesCount ? Theme.Dim : Theme.Border;

            string trig = m.TriggerKey == 0 ? "the trigger" : KeyNames.Name(m.TriggerKey);
            string outKey = m.OutputKey == 0 ? "the key" : KeyNames.Name(m.OutputKey);
            if (image) _modeHelp.Text = ImageHelp(m, outKey);
            else switch (m.Mode)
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

            if (m.HasApp)
                _modeHelp.Text += "\n\nOnly works while " + m.AppName + " is the active window. " + (image
                    ? "The screen isn't checked while another app is in front, and anything playing pauses."
                    : "In other apps the trigger key does its normal job, and anything playing pauses.");
            var warnings = new List<string>();
            if (image && !string.IsNullOrEmpty(m.ImagePath) && !File.Exists(m.ImagePath)) warnings.Add("The image file is missing. Capture or load it again.");
            if (m.HoldMs >= m.DelayMs) warnings.Add("Hold time is as long as the delay, so each press is shortened to " + m.EffectiveHoldMs + " ms.");
            foreach (var other in _settings.Macros)
                if (!image && other != m && other.Source == TriggerSource.Key && other.Enabled && m.Enabled && other.TriggerKey != 0 && other.TriggerKey == m.TriggerKey)
                { warnings.Add("\"" + other.Name + "\" uses the same trigger key, so both will play."); break; }
            _warning.Text = string.Join("\n", warnings);
            _warning.Visible = warnings.Count > 0;
        }

        private static void SetRowVisible(Label label, Control control, bool visible)
        {
            label.Visible = visible;
            control.Visible = visible;
        }

        private static string ImageHelp(Macro m, string outKey)
        {
            string text;
            switch (m.Mode)
            {
                case PlaybackMode.PlayOnce:
                    text = "Each time the image appears on screen, " + outKey + " is pressed once. " + (m.RepressMs > 0
                        ? "If it's still showing " + m.RepressMs + " ms after the press (the game missed it), it's pressed again."
                        : "It won't press again until the image goes away and comes back. Set \"Press again if still there\" if the game sometimes misses the press."); break;
                case PlaybackMode.PlayMultipleTimes:
                    text = "Each time the image appears, " + outKey + " is pressed " + m.RepeatCount + " times, " + m.DelayMs + " ms apart."; break;
                case PlaybackMode.Toggle:
                    text = "Each time the image appears, repeating " + outKey + " every " + m.DelayMs + " ms starts, or stops if it was already running."; break;
                case PlaybackMode.WhileHeld:
                    text = outKey + " repeats every " + m.DelayMs + " ms for as long as the image stays on screen."; break;
                default:
                    text = "Each time the image appears, " + m.RepeatCount + " presses of " + outKey + " are added to a queue and played " + m.DelayMs + " ms apart."; break;
            }
            return text + "\n\nTip: \"Capture from screen\" grabs the icon at the exact size the game draws it, which matches best. " +
                   "If the game runs in exclusive fullscreen and nothing is found, switch it to borderless or windowed mode. " +
                   "Picking a smaller area to look in uses less CPU.";
        }

        private void UpdateImageStatus()
        {
            var m = Selected;
            if (m == null || m.Source != TriggerSource.Image) return;
            string s = _watcher.StatusFor(m.Id);
            if (s == null) s = _engine.On ? "Starting..." : "Not watching: macros are off.";
            if (_imageStatus.Text != s) _imageStatus.Text = s;
            _imageStatus.ForeColor = s.StartsWith("Seen") ? Theme.Good : (s.StartsWith("Watching") ? Theme.Text : Theme.Dim);
        }

        // ───────────────────────────── Image trigger ─────────────────────────────

        private void OpenLog()
        {
            string path = ImageLog.PathName;
            if (!File.Exists(path)) ImageLog.Write("Log opened. Nothing has been watched yet.");
            try { System.Diagnostics.Process.Start("notepad.exe", "\"" + path + "\""); }
            catch (Exception ex) { MessageBox.Show(this, "Couldn't open the log: " + ex.Message + "\n\n" + path, AppInfo.Name); }
        }

        private void TrackOwnWindow()
        {
            if (_watcher == null) return;
            // Only while this window is the active one: if it sits behind the game it isn't on screen, and
            // blanking its area would hide icons there.
            bool showing = Visible && WindowState != FormWindowState.Minimized && ActiveForm == this;
            _watcher.OwnWindow = showing ? Bounds : Rectangle.Empty;
        }

        private string ImagesFolder => Path.Combine(Path.GetDirectoryName(_settingsPath), "images");

        private void LoadPreview(string path)
        {
            var old = _preview.Image;
            _preview.Image = null;
            old?.Dispose();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var img = Image.FromStream(fs))
                    _preview.Image = new Bitmap(img);
            }
            catch { }
        }

        /// <summary>Saves the picture as a PNG in the settings folder and points the macro at it.</summary>
        private void UseImage(Macro m, Bitmap bmp)
        {
            // Check it is usable before saving anything.
            new MatchTemplate(ScreenWatcher.ToPixels(bmp));
            Directory.CreateDirectory(ImagesFolder);
            string path = Path.Combine(ImagesFolder, "image-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
            bmp.Save(path, ImageFormat.Png);
            string previous = m.ImagePath;
            m.ImagePath = path;
            DeleteUnusedImage(previous);
            LoadPreview(path);
            AfterImageEdit();
        }

        /// <summary>Removes an old picture from the images folder once no macro uses it.</summary>
        private void DeleteUnusedImage(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(ImagesFolder), StringComparison.OrdinalIgnoreCase)) return;
                foreach (var other in _settings.Macros)
                    if (string.Equals(other.ImagePath, path, StringComparison.OrdinalIgnoreCase)) return;
                File.Delete(full);
            }
            catch { }
        }

        private void AfterImageEdit()
        {
            ScheduleSave();
            RefreshEditorText();
            _list.Invalidate();
        }

        private void CaptureImage()
        {
            var m = Selected;
            if (m == null) return;
            _engine.StopAll();
            _watcher.Paused = true;
            try
            {
                Bitmap crop;
                ScreenPicker.Pick(this, "Drag a box tightly around the icon.", true, out crop);
                if (crop == null) return;
                using (crop) UseImage(m, crop);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't use that picture: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _watcher.Paused = false; }
        }

        private void LoadImageFile()
        {
            var m = Selected;
            if (m == null) return;
            using (var dlg = new OpenFileDialog
            {
                Title = "Pick the icon to watch for",
                Filter = "Images (*.png;*.bmp;*.jpg;*.jpeg;*.gif)|*.png;*.bmp;*.jpg;*.jpeg;*.gif|All files (*.*)|*.*",
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (var fs = new FileStream(dlg.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var img = Image.FromStream(fs))
                    using (var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb))
                    {
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.Transparent);
                            g.DrawImage(img, new Rectangle(0, 0, img.Width, img.Height));
                        }
                        UseImage(m, bmp);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Couldn't use that picture: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void PickArea()
        {
            var m = Selected;
            if (m == null) return;
            _engine.StopAll();
            _watcher.Paused = true;
            try
            {
                Bitmap unused;
                var r = ScreenPicker.Pick(this, "Drag a box over the part of the screen where the icon shows up.", false, out unused);
                if (r.IsEmpty) return;
                m.AreaX = r.X; m.AreaY = r.Y; m.AreaWidth = r.Width; m.AreaHeight = r.Height;
                AfterImageEdit();
            }
            finally { _watcher.Paused = false; }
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

        /// <summary>
        /// Windows silently removes a keyboard hook it thinks is too slow. If input reached Windows but not our
        /// hook, put the hook back (at most every 5 seconds).
        /// </summary>
        private void CheckHook()
        {
            if (_hook == null || !_hook.LooksDead() || _clock.ElapsedMilliseconds - _lastHookRestartMs < 5000) return;
            _lastHookRestartMs = _clock.ElapsedMilliseconds;
            ImageLog.Write("Keyboard/mouse hook stopped getting input (Windows removed it). Reinstalling it.");
            try
            {
                _hook.Dispose();
                _hook = new InputHook(OnInput);
                _hook.Start();
            }
            catch (Exception ex) { _saveError = "Keyboard hook failed: " + ex.Message; }
        }

        private void UpdateStatus()
        {
            if (_saveError != null) { _status.Text = _saveError; _status.ForeColor = Theme.Warn; return; }
            string blocked = ForegroundApp.RecentlyBlocked(10 * 60 * 1000);
            if (blocked != null)
            {
                if (!_blockTipShown)
                {
                    _blockTipShown = true;
                    ImageLog.Write("Windows blocked key presses in " + blocked + " because it runs as administrator.");
                    _tray.ShowBalloonTip(5000, "Key presses blocked in " + blocked,
                        blocked + " runs as administrator, so Windows ignores Curad's key presses. Right-click Curad and choose Run as administrator.", ToolTipIcon.Warning);
                }
                _status.Text = blocked + " runs as administrator, so Windows blocked Curad's key presses. Right-click Curad > Run as administrator.";
                _status.ForeColor = Theme.Warn;
                return;
            }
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
            Changed(); // keep a number that was typed but not confirmed yet
            _saveTimer.Stop();
            _statusTimer.Stop();
            _pickAppTimer.Stop();
            _hook.Dispose();
            _watcher.Dispose();
            _engine.StopAll();
            _engine.WaitAllIdle(1000);
            _sender.ReleaseAll(); // a long "hold" may still be down: never leave a key stuck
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
