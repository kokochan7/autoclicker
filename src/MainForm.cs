using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace AutoClicker
{
    internal sealed class MainForm : Form
    {
        private enum CaptureTarget { None, Output, Toggle }

        private readonly AppSettings _settings;
        private readonly string _settingsPath;
        private readonly MacroEngine _engine;
        private InputHook _hook;
        private readonly InputSender _sender = new InputSender();
        private long _lastHookRestartMs = -100000;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly ScreenWatcher _watcher;
        private bool _started;
        private Icon _ownIcon;

        // Header and list
        private Panel _header;
        private FlatButton _masterButton, _settingsButton;
        private ListBox _list;
        private FlatButton _newButton, _duplicateButton, _deleteButton;

        // Profiles
        private int _profileIndex;
        private DarkCombo _profileCombo;
        private FlatButton _newProfileButton, _deleteProfileButton;
        private CardPanel _profileCard, _macroCard, _emptyCard;
        private TableLayoutPanel _profileGrid, _macroGrid;
        private TextBox _profileName;
        private ToggleSwitch _profileOn, _beep, _showBar, _barLocked;
        private NumericUpDown _clickPause;
        private Label _barLabel;
        private FlowLayoutPanel _barRow;
        private readonly Dictionary<string, StatusBar> _bars = new Dictionary<string, StatusBar>();
        private readonly HashSet<string> _barKeep = new HashSet<string>();
        private readonly List<string> _barRemove = new List<string>();
        private int _barTicks;
        private FlatButton _toggleButton, _toggleClearButton;
        private Label _profileWarning;
        private DarkCombo _moveProfile;
        private readonly List<Label> _rowLabels = new List<Label>();

        // Editor
        private Panel _editor;
        private TextBox _name;
        private ToggleSwitch _enabled;
        private FlatButton _outputButton;
        private DarkCombo _mode;
        private NumericUpDown _repeat, _delay, _hold;
        private Label _repeatUnit, _warning, _outputLabel;

        // App filter
        private DarkCombo _app;
        private FlatButton _pickAppButton;
        private readonly Timer _pickAppTimer = new Timer { Interval = 150 };
        private DateTime _pickAppUntil;

        // Image trigger
        private DarkCombo _source;
        private PictureBox _preview;
        private FlowLayoutPanel _imageRow, _detectRow, _areaRow, _optionsRow;
        private FlatButton _captureButton, _loadButton, _pickAreaButton, _clearAreaButton;
        private NumericUpDown _match, _scan, _repress;
        private ToggleSwitch _tolerant, _anySize, _fast;
        private Label _repressLabel, _imageLabel, _detectLabel, _areaLabel, _optionsLabel, _liveLabel, _areaText, _imageStatus;

        // Footer and tray
        private Label _status;
        private NotifyIcon _tray;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayToggle;

        private readonly Timer _saveTimer = new Timer { Interval = 400 };
        private readonly Timer _statusTimer = new Timer { Interval = 250 };
        private bool _loading;
        private bool _exiting;
        private bool _trayTipShown;
        private bool _blockTipShown;
        private string _saveError;
        private bool _startHidden;

        // Key capture: written on the UI thread, read on the hook thread.
        private volatile CaptureTarget _capture = CaptureTarget.None;
        private readonly HashSet<int> _captureSwallowUp = new HashSet<int>(); // hook thread only

        private static readonly string[] ModeNames =
        {
            "Once",
            "Multiple",
            "Toggle",
            "While held",
            "Queue",
        };

        public MainForm(AppSettings settings, string settingsPath, bool startHidden)
        {
            _settings = settings;
            _settingsPath = settingsPath;
            _settings.EnsureProfile();
            _engine = new MacroEngine(_sender, ForegroundApp.Current);
            _engine.On = settings.MacrosOn;
            _engine.SetProfiles(settings.Profiles);
            _engine.ProfileToggled += (id, on) => PostUi(() => OnProfileToggled(id, on));
            _watcher = new ScreenWatcher(_engine);

            BuildUi();
            BuildTray();
            LoadProfile(0);
            UpdateMaster();

            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); ApplyAndSave(); };
            _statusTimer.Tick += (s, e) =>
            {
                bool open = Visible && WindowState != FormWindowState.Minimized;
                _watcher.WantStatus = open && Selected?.Source == TriggerSource.Image;
                if (open) TrackOwnWindow();
                UpdateStatus(open);
                if (open) UpdateImageStatus();
                _watcher.CheckHealth();
                CheckHook();
                RefreshBars();
            };

            // Safe typing handler: reads valid typed integers without forcing NumericUpDown to clamp mid-keystroke.
            foreach (var n in new[] { _repeat, _delay, _hold, _match, _scan, _repress })
                n.KeyUp += (s, e) => Changed(fromTyping: true);

            Move += (s, e) => TrackOwnWindow();
            Resize += (s, e) => TrackOwnWindow();
            VisibleChanged += (s, e) => TrackOwnWindow();
            Activated += (s, e) => TrackOwnWindow();
            Deactivate += (s, e) => TrackOwnWindow();

            _startHidden = startHidden;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyDarkTitleBar(Handle);
            TrackOwnWindow();

            if (!_started)
            {
                _started = true;
                _statusTimer.Start();
                _hook = new InputHook(OnInput);
                _hook.Start();
                _watcher.Start();
            }
        }

        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden)
            {
                _startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        private void PostUi(Action action)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(action); } catch { }
        }

        // ───────────────────────────── Input from the hook thread ─────────────────────────────

        private bool OnInput(int vk, bool down)
        {
            // Always swallow the matching key-up for a key that was just captured, even after _capture resets to None.
            if (!down && _captureSwallowUp.Remove(vk)) return true;

            var target = _capture;
            if (target != CaptureTarget.None)
            {
                if (!down) return false;
                if (vk == 0x1B) // Esc cancels
                {
                    _capture = CaptureTarget.None;
                    _captureSwallowUp.Add(vk);
                    PostUi(() => EndCapture(0));
                    return true;
                }
                if (target != CaptureTarget.Output && vk == KeyNames.VK_LBUTTON) return false; // never a trigger
                _capture = CaptureTarget.None;
                _captureSwallowUp.Add(vk);
                PostUi(() => EndCapture(vk, target));
                return true;
            }
            return _engine.HandleInput(vk, down);
        }

        // ───────────────────────────── UI construction ─────────────────────────────

        private void BuildUi()
        {
            Text = AppInfo.Name;
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(880), S(580));
            MinimumSize = new Size(S(780), S(500));
            StartPosition = FormStartPosition.CenterScreen;
            try { _ownIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = _ownIcon; } catch { }

            // Header
            _header = new Panel { Dock = DockStyle.Top, Height = S(56), BackColor = Theme.Sidebar };
            _header.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int dot = S(9);
                using (var b = new SolidBrush(_engine.On ? Theme.Good : Theme.Warn))
                    g.FillEllipse(b, S(20), (_header.Height - dot) / 2, dot, dot);
                using (var pen = new Pen(Theme.Border))
                    g.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
            };
            var title = new Label
            {
                Text = "CURAD",
                Font = Theme.Title,
                ForeColor = Theme.Text,
                BackColor = Color.Transparent,
                AutoSize = true,
            };
            title.Location = new Point(S(36), (_header.Height - title.PreferredHeight) / 2);

            _masterButton = new FlatButton { Anchor = AnchorStyles.Top | AnchorStyles.Right, Radius = S(15) };
            _masterButton.Height = Math.Max(S(30), _masterButton.Font.Height + S(12));
            _masterButton.FitWidth("MACROS OFF", "MACROS ON");
            _masterButton.Top = (_header.Height - _masterButton.Height) / 2;
            _masterButton.Click += (s, e) => SetMaster(!_engine.On);

            _settingsButton = Theme.MakeButton("Settings", ButtonStyle.Ghost);
            _settingsButton.FitWidth("Settings");
            _settingsButton.Height = _masterButton.Height;
            _settingsButton.Top = _masterButton.Top;
            _settingsButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _settingsButton.Click += (s, e) => OpenSettings();

            _header.Controls.Add(title);
            _header.Controls.Add(_masterButton);
            _header.Controls.Add(_settingsButton);
            _header.Resize += (s, e) =>
            {
                _masterButton.Left = _header.ClientSize.Width - S(18) - _masterButton.Width;
                _settingsButton.Left = _masterButton.Left - S(8) - _settingsButton.Width;
            };

            // Footer
            var footer = new Panel { Dock = DockStyle.Bottom, Height = S(28), BackColor = Theme.Sidebar, Padding = new Padding(S(18), 1, S(18), 0) };
            footer.Paint += (s, e) => { using (var pen = new Pen(Theme.Border)) e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0); };
            _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = Theme.Small, ForeColor = Theme.Dim };
            footer.Controls.Add(_status);

            // Left sidebar
            var left = new Panel { Dock = DockStyle.Left, Width = S(258), BackColor = Theme.Sidebar, Padding = new Padding(S(16), S(14), S(16), S(14)) };
            left.Paint += (s, e) => { using (var pen = new Pen(Theme.Border)) e.Graphics.DrawLine(pen, left.Width - 1, 0, left.Width - 1, left.Height); };

            // Profile section header with compact inline + / × buttons
            var profileTop = new Panel { Dock = DockStyle.Top, Height = S(26), BackColor = Theme.Sidebar };
            var profileHeader = Theme.MakeLabel("PROFILE", Theme.Section, Theme.Dim);
            profileHeader.Margin = Padding.Empty;
            profileHeader.Location = new Point(0, (profileTop.Height - profileHeader.PreferredHeight) / 2);
            _deleteProfileButton = Theme.MakeButton("×", ButtonStyle.Ghost);
            _deleteProfileButton.Size = new Size(S(26), S(24));
            _deleteProfileButton.Margin = Padding.Empty;
            _deleteProfileButton.Dock = DockStyle.Right;
            _deleteProfileButton.Click += (s, e) => DeleteProfile();
            _newProfileButton = Theme.MakeButton("+", ButtonStyle.Ghost);
            _newProfileButton.Size = new Size(S(26), S(24));
            _newProfileButton.Margin = Padding.Empty;
            _newProfileButton.Dock = DockStyle.Right;
            _newProfileButton.Click += (s, e) => AddProfile();
            profileTop.Controls.Add(profileHeader);
            profileTop.Controls.Add(_newProfileButton);
            profileTop.Controls.Add(_deleteProfileButton);

            _profileCombo = new DarkCombo { Dock = DockStyle.Top, MaxDropDownItems = 16 };
            _profileCombo.SelectedIndexChanged += (s, e) => { if (!_loading && _profileCombo.SelectedIndex >= 0) LoadProfile(_profileCombo.SelectedIndex); };

            var profileGap = new Panel { Dock = DockStyle.Top, Height = S(16), BackColor = Theme.Sidebar };
            var listHeader = Theme.MakeLabel("MACROS", Theme.Section, Theme.Dim);
            listHeader.Dock = DockStyle.Top;
            listHeader.Margin = Padding.Empty;
            var listSpacer = new Panel { Dock = DockStyle.Top, Height = S(6), BackColor = Theme.Sidebar };

            _list = new ListBox
            {
                Dock = DockStyle.Fill,
                BackColor = Theme.Sidebar,
                ForeColor = Theme.Text,
                BorderStyle = BorderStyle.None,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Math.Max(S(48), Theme.BodyBold.Height + Theme.Small.Height + S(16)),
                IntegralHeight = false,
            };
            _list.DrawItem += DrawListItem;
            _list.SelectedIndexChanged += (s, e) => LoadEditor();

            var listButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Padding = new Padding(0, S(10), 0, 0),
                BackColor = Theme.Sidebar,
                WrapContents = false,
            };
            _newButton = Theme.MakeButton("+ New", ButtonStyle.Primary); _newButton.FitWidth("+ New");
            _duplicateButton = Theme.MakeButton("Copy"); _duplicateButton.FitWidth("Copy");
            _deleteButton = Theme.MakeButton("Delete", ButtonStyle.Danger); _deleteButton.FitWidth("Delete");
            listButtons.Height = _newButton.Height + S(14);
            left.Width = Math.Max(left.Width, _newButton.Width + _duplicateButton.Width + _deleteButton.Width + S(52));
            _newButton.Click += (s, e) => AddMacro(NewDefaultMacro());
            _duplicateButton.Click += (s, e) => { var m = Selected; if (m != null) { var c = m.Clone(); c.Id = Guid.NewGuid().ToString("N"); c.Name = m.Name + " (copy)"; AddMacro(c); } };
            _deleteButton.Click += (s, e) => DeleteSelected();
            listButtons.Controls.AddRange(new Control[] { _newButton, _duplicateButton, _deleteButton });

            left.Controls.Add(_list);
            left.Controls.Add(listSpacer);
            left.Controls.Add(listHeader);
            left.Controls.Add(profileGap);
            left.Controls.Add(_profileCombo);
            left.Controls.Add(new Panel { Dock = DockStyle.Top, Height = S(4), BackColor = Theme.Sidebar });
            left.Controls.Add(profileTop);
            left.Controls.Add(listButtons);

            // Right workspace canvas
            _editor = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Theme.Back,
                Padding = new Padding(S(20), S(16), S(20), S(16)),
                AutoScroll = true,
            };

            // Profile card
            _profileCard = new CardPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            _profileOn = Theme.MakeToggle("Active", Theme.Good);
            _profileOn.CheckedChanged += (s, e) => ProfileChanged();
            _profileGrid = MakeGrid("PROFILE", _profileOn);
            BuildProfileRows(_profileGrid);
            _profileCard.Controls.Add(_profileGrid);

            // Macro card
            _macroCard = new CardPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            _enabled = Theme.MakeToggle("Active", Theme.Good);
            _enabled.CheckedChanged += (s, e) => Changed();
            var grid = _macroGrid = MakeGrid("MACRO", _enabled);
            BuildMacroRows(grid);
            _macroCard.Controls.Add(_macroGrid);

            // Empty macro placeholder card
            _emptyCard = new CardPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            var emptyLbl = Theme.MakeLabel("No macros yet — click + New to create one.", Theme.Body, Theme.Dim);
            emptyLbl.Dock = DockStyle.Top;
            _emptyCard.Controls.Add(emptyLbl);

            // Align label columns identically across both cards
            int labelWidth = 0;
            foreach (var l in _rowLabels) labelWidth = Math.Max(labelWidth, l.PreferredWidth + l.Margin.Horizontal);
            foreach (var g in new[] { _profileGrid, _macroGrid })
                g.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, labelWidth + S(8));

            _editor.Controls.Add(_emptyCard);
            _editor.Controls.Add(_macroCard);
            _editor.Controls.Add(new Panel { Dock = DockStyle.Top, Height = S(14), BackColor = Theme.Back });
            _editor.Controls.Add(_profileCard);

            Controls.Add(_editor);
            Controls.Add(left);
            Controls.Add(footer);
            Controls.Add(_header);
        }

        /// <summary>An app in the App filter dropdown. Empty name = any app.</summary>
        private sealed class AppItem
        {
            public string Name, Title;
            public override string ToString() =>
                string.IsNullOrEmpty(Name) ? "Any app" : (string.IsNullOrEmpty(Title) ? Name : Name + "  (" + Title + ")");
        }

        private static TableLayoutPanel MakeGrid(string title, ToggleSwitch headerToggle)
        {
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

            var headerBar = new Panel { Dock = DockStyle.Fill, Height = S(26), Margin = new Padding(0, 0, 0, S(8)), BackColor = Theme.Panel };
            var section = Theme.MakeLabel(title, Theme.Section, Theme.Accent);
            section.Margin = Padding.Empty;
            section.Location = new Point(0, (headerBar.Height - section.PreferredHeight) / 2);
            headerToggle.Margin = Padding.Empty;
            headerToggle.Dock = DockStyle.Right;
            headerBar.Controls.Add(section);
            headerBar.Controls.Add(headerToggle);

            grid.Controls.Add(headerBar, 0, 0);
            grid.SetColumnSpan(headerBar, 2);
            grid.RowCount = 1;
            return grid;
        }

        private void BuildProfileRows(TableLayoutPanel grid)
        {
            _profileName = Theme.MakeText();
            _profileName.Width = S(280);
            _profileName.TextChanged += (s, e) => ProfileChanged();
            AddRow(grid, "Name", _profileName);

            _app = new DarkCombo { Width = S(220), DropDownWidth = S(420), MaxDropDownItems = 16 };
            _app.DropDown += (s, e) => FillAppList(true);
            _app.SelectedIndexChanged += (s, e) => ProfileChanged();
            _pickAppButton = Theme.MakeButton("Pick");
            _pickAppButton.FitWidth("Pick", "Click app...");
            _pickAppButton.Click += (s, e) => BeginPickApp();
            _pickAppTimer.Tick += (s, e) => PickAppTick();
            var appRow = InlineRow(_app, _pickAppButton);
            AddRow(grid, "App", appRow);

            _toggleButton = Theme.MakeButton("");
            _toggleButton.Width = S(220);
            _toggleButton.Click += (s, e) => BeginCapture(CaptureTarget.Toggle);
            _toggleClearButton = Theme.MakeButton("Clear", ButtonStyle.Ghost);
            _toggleClearButton.FitWidth("Clear");
            _toggleClearButton.Click += (s, e) => { var p = CurrentProfile; if (p == null) return; CancelCapture(); p.ToggleKey = 0; AfterProfileEdit(); };
            AddRow(grid, "Master key", InlineRow(_toggleButton, _toggleClearButton));

            _clickPause = Theme.MakeNumber(0, Profile.MaxClickPauseMs, 78);
            _clickPause.Increment = 50;
            _clickPause.ValueChanged += (s, e) => ProfileChanged();
            _clickPause.KeyUp += (s, e) => ProfileChanged(fromTyping: true);
            AddRow(grid, "Click pause", InlineRow(_clickPause, MiniLabel("ms (0 = off)")));

            _beep = Theme.MakeToggle("Beep");
            _showBar = Theme.MakeToggle("Overlay");
            _barLocked = Theme.MakeToggle("Click-through");
            _beep.CheckedChanged += (s, e) => ProfileChanged();
            _showBar.CheckedChanged += (s, e) => ProfileChanged();
            _barLocked.CheckedChanged += (s, e) => ProfileChanged();
            _barRow = InlineRow(_beep, _showBar, _barLocked);
            _barLabel = AddRow(grid, "Options", _barRow);

            _profileWarning = new Label { AutoSize = true, MaximumSize = new Size(S(480), 0), Font = Theme.Small, ForeColor = Theme.Warn, Margin = new Padding(0, S(6), 0, 0) };
            grid.Controls.Add(_profileWarning, 0, grid.RowCount);
            grid.SetColumnSpan(_profileWarning, 2);
            grid.RowCount++;
        }

        private void BuildMacroRows(TableLayoutPanel grid)
        {
            _name = Theme.MakeText();
            _name.Width = S(280);
            _name.TextChanged += (s, e) => Changed();
            AddRow(grid, "Name", _name);

            _moveProfile = new DarkCombo { Width = S(280), MaxDropDownItems = 16 };
            _moveProfile.SelectedIndexChanged += (s, e) => MoveSelectedToProfile();
            AddRow(grid, "Profile", _moveProfile);

            _source = new DarkCombo { Width = S(280) };
            _source.Items.AddRange(new object[] { "Master key", "Screen image" });
            _source.SelectedIndexChanged += (s, e) => Changed();
            AddRow(grid, "Trigger", _source);

            BuildImageRows(grid);

            _outputButton = Theme.MakeButton("");
            _outputButton.Width = S(280);
            _outputButton.Click += (s, e) => BeginCapture(CaptureTarget.Output);
            _outputLabel = AddRow(grid, "Output key", _outputButton);

            _mode = new DarkCombo { Width = S(280) };
            _mode.Items.AddRange(ModeNames);
            _mode.SelectedIndexChanged += (s, e) => Changed();
            AddRow(grid, "Playback", _mode);

            _delay = Theme.MakeNumber(Macro.MinDelayMs, Macro.MaxDelayMs, 78);
            _delay.ValueChanged += (s, e) => Changed();
            _hold = Theme.MakeNumber(0, Macro.MaxHoldMs, 68);
            _hold.ValueChanged += (s, e) => Changed();
            _repeat = Theme.MakeNumber(1, Macro.MaxRepeatCount, 68);
            _repeat.ValueChanged += (s, e) => Changed();
            _repeatUnit = MiniLabel("Count");

            var timingRow = InlineRow(
                MiniLabel("Delay ms"), _delay,
                MiniLabel("Hold ms"), _hold,
                _repeatUnit, _repeat);
            AddRow(grid, "Timing", timingRow);

            _warning = new Label { AutoSize = true, MaximumSize = new Size(S(480), 0), Font = Theme.Small, ForeColor = Theme.Warn, Margin = new Padding(0, S(6), 0, 0) };
            grid.Controls.Add(_warning, 0, grid.RowCount);
            grid.SetColumnSpan(_warning, 2);
            grid.RowCount++;
        }

        private void BuildImageRows(TableLayoutPanel grid)
        {
            _preview = new PictureBox
            {
                Width = S(56), Height = S(56),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Theme.Field,
                Margin = new Padding(0, S(2), S(10), S(2)),
            };
            _captureButton = Theme.MakeButton("Capture", ButtonStyle.Primary);
            _captureButton.FitWidth("Capture");
            _captureButton.Click += (s, e) => CaptureImage();
            _loadButton = Theme.MakeButton("Browse...");
            _loadButton.FitWidth("Browse...");
            _loadButton.Click += (s, e) => LoadImageFile();
            int bw = Math.Max(_captureButton.Width, _loadButton.Width);
            _captureButton.Width = _loadButton.Width = bw;
            var imgButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Panel };
            imgButtons.Controls.Add(_captureButton);
            imgButtons.Controls.Add(_loadButton);
            _imageRow = InlineRow(_preview, imgButtons);
            _imageLabel = AddRow(grid, "Image", _imageRow);

            _match = Theme.MakeNumber(Macro.MinMatchPercent, Macro.MaxMatchPercent, 64);
            _match.ValueChanged += (s, e) => Changed();
            _scan = Theme.MakeNumber(Macro.MinScanMs, Macro.MaxScanMs, 76);
            _scan.ValueChanged += (s, e) => Changed();
            _detectRow = InlineRow(MiniLabel("Match %"), _match, MiniLabel("Scan ms"), _scan);
            _detectLabel = AddRow(grid, "Detection", _detectRow);

            _repress = Theme.MakeNumber(0, Macro.MaxRepressMs, 86);
            _repress.Increment = 100;
            _repress.ValueChanged += (s, e) => Changed();
            _repressLabel = AddRow(grid, "Retry (ms)", _repress);

            _areaText = new Label { AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, S(6), S(10), S(2)) };
            _pickAreaButton = Theme.MakeButton("Pick");
            _pickAreaButton.FitWidth("Pick");
            _pickAreaButton.Click += (s, e) => PickArea();
            _clearAreaButton = Theme.MakeButton("Reset", ButtonStyle.Ghost);
            _clearAreaButton.FitWidth("Reset");
            _clearAreaButton.Click += (s, e) => { var m = Selected; if (m == null) return; m.SetAreaFromScreen(0, 0, 0, 0, false, 0, 0, 0, 0); AfterImageEdit(); };
            _areaRow = InlineRow(_areaText, _pickAreaButton, _clearAreaButton);
            _areaLabel = AddRow(grid, "Area", _areaRow);

            _tolerant = Theme.MakeToggle("Brightness");
            _anySize = Theme.MakeToggle("Multi-size");
            _fast = Theme.MakeToggle("DXGI");
            foreach (var c in new[] { _tolerant, _anySize, _fast }) c.CheckedChanged += (s, e) => Changed();
            _optionsRow = InlineRow(_tolerant, _anySize, _fast);
            _optionsLabel = AddRow(grid, "Matching", _optionsRow);

            _imageStatus = new Label { AutoSize = true, MaximumSize = new Size(S(380), 0), Font = Theme.SmallBold, ForeColor = Theme.Good, Margin = new Padding(0, S(6), S(6), S(6)) };
            _liveLabel = AddRow(grid, "Status", _imageStatus);
        }

        private static FlowLayoutPanel InlineRow(params Control[] controls)
        {
            var row = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Margin = Padding.Empty,
                BackColor = Theme.Panel,
            };
            row.Controls.AddRange(controls);
            return row;
        }

        private static Label MiniLabel(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = Theme.Small,
                ForeColor = Theme.Dim,
                BackColor = Color.Transparent,
                Margin = new Padding(0, S(7), S(4), S(4)),
            };
        }

        private static int S(int px) => Theme.S(px);

        private Label AddRow(TableLayoutPanel grid, string label, Control control)
        {
            int row = grid.RowCount;
            var l = Theme.MakeLabel(label, Theme.Body, Theme.Dim);
            _rowLabels.Add(l);
            grid.Controls.Add(l, 0, row);
            grid.Controls.Add(control, 1, row);
            grid.RowCount = row + 1;
            return l;
        }

        private void BuildTray()
        {
            _trayMenu = new ContextMenuStrip { BackColor = Theme.Sidebar, ForeColor = Theme.Text, ShowImageMargin = false };
            var open = new ToolStripMenuItem("Open " + AppInfo.Name, null, (s, e) => ShowFromTray());
            _trayToggle = new ToolStripMenuItem("Macros on", null, (s, e) => SetMaster(!_engine.On));
            var settings = new ToolStripMenuItem("Settings...", null, (s, e) => OpenSettings());
            var exit = new ToolStripMenuItem("Exit", null, (s, e) => ExitApp());
            _trayMenu.Items.AddRange(new ToolStripItem[] { open, _trayToggle, settings, new ToolStripSeparator(), exit });

            _tray = new NotifyIcon
            {
                Icon = Icon ?? SystemIcons.Application,
                Text = AppInfo.Name,
                ContextMenuStrip = _trayMenu,
                Visible = true,
            };
            _tray.DoubleClick += (s, e) => ShowFromTray();
        }

        // ───────────────────────────── App filter ─────────────────────────────

        private void FillAppList(bool listRunning)
        {
            string current = CurrentProfile?.AppName ?? "";
            var items = new List<AppItem> { new AppItem { Name = "" } };
            if (listRunning)
            {
                try
                {
                    foreach (var kv in ForegroundApp.WindowedApps())
                        if (!Macro.SameApp(kv.Key, Application.ExecutablePath))
                            items.Add(new AppItem { Name = kv.Key, Title = Shorten(kv.Value, 42) });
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
            if (CurrentProfile == null) return;
            if (_pickAppTimer.Enabled) { EndPickApp(null); return; }
            _pickAppUntil = DateTime.UtcNow.AddSeconds(15);
            _pickAppButton.Style = ButtonStyle.Primary;
            _pickAppButton.Text = "Click app...";
            _pickAppTimer.Start();
        }

        private void PickAppTick()
        {
            if (DateTime.UtcNow > _pickAppUntil) { EndPickApp(null); return; }
            string name = ForegroundApp.Current();
            if (string.IsNullOrEmpty(name) || Macro.SameApp(name, Application.ExecutablePath)) return;
            EndPickApp(name);
            Activate();
        }

        private void EndPickApp(string name)
        {
            _pickAppTimer.Stop();
            _pickAppButton.Style = ButtonStyle.Default;
            _pickAppButton.Text = "Pick";
            var p = CurrentProfile;
            if (p == null || name == null) return;
            p.AppName = Macro.CleanApp(name);
            FillAppList(false);
            AfterProfileEdit();
        }

        // ───────────────────────────── List ─────────────────────────────

        private Profile CurrentProfile => _profileIndex >= 0 && _profileIndex < _settings.Profiles.Count ? _settings.Profiles[_profileIndex] : null;

        private List<Macro> CurrentMacros => CurrentProfile?.Macros ?? new List<Macro>();

        private Macro Selected
        {
            get
            {
                var list = CurrentMacros;
                return _list.SelectedIndex >= 0 && _list.SelectedIndex < list.Count ? list[_list.SelectedIndex] : null;
            }
        }

        private void LoadList(int select)
        {
            var macros = CurrentMacros;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var m in macros) _list.Items.Add(m);
            _list.EndUpdate();
            if (macros.Count > 0) _list.SelectedIndex = Math.Max(0, Math.Min(select, macros.Count - 1));
            LoadEditor();
        }

        private void DrawListItem(object sender, DrawItemEventArgs e)
        {
            var macros = CurrentMacros;
            if (e.Index < 0 || e.Index >= macros.Count) return;
            var m = macros[e.Index];
            bool sel = (e.State & DrawItemState.Selected) != 0;

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Theme.Sidebar)) g.FillRectangle(bg, e.Bounds);

            var card = new Rectangle(e.Bounds.X, e.Bounds.Y + S(2), e.Bounds.Width - 1, e.Bounds.Height - S(5));
            using (var path = FlatButton.Rounded(card, S(7)))
            using (var fill = new SolidBrush(sel ? Theme.Field : Theme.Panel))
            using (var pen = new Pen(sel ? Theme.BorderLight : Theme.Border))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
            if (sel)
            {
                var bar = new Rectangle(card.X + 1, card.Y + S(7), S(3), card.Height - S(14));
                using (var bp = FlatButton.Rounded(bar, S(2)))
                using (var ab = new SolidBrush(Theme.Accent))
                    g.FillPath(ab, bp);
            }

            int dot = S(7);
            using (var db = new SolidBrush(m.Enabled ? (m.IsComplete ? Theme.Good : Theme.Accent) : Theme.Muted))
                g.FillEllipse(db, card.X + S(10), card.Y + S(12), dot, dot);

            int nameH = Theme.BodyBold.Height, subH = Theme.Small.Height;
            int top = card.Y + Math.Max(S(4), (card.Height - nameH - subH) / 2);
            var nameRect = new Rectangle(card.X + S(23), top, card.Width - S(30), nameH);
            var subRect = new Rectangle(card.X + S(23), top + nameH, card.Width - S(30), subH);

            string name = string.IsNullOrWhiteSpace(m.Name) ? "Untitled" : m.Name;
            TextRenderer.DrawText(g, name, Theme.BodyBold, nameRect, m.Enabled ? Theme.Text : Theme.Dim, TextFormatFlags.EndEllipsis | TextFormatFlags.Left);

            string sub;
            if (m.Source == TriggerSource.Image)
                sub = !m.IsComplete ? "Incomplete" : "Image → " + KeyNames.Name(m.OutputKey) + PlaybackSummary(m);
            else
                sub = m.TriggerKey == 0 ? "No master key"
                    : m.OutputKey == 0 ? "No output key"
                    : "Key → " + KeyNames.Name(m.OutputKey) + PlaybackSummary(m);
            if (!m.Enabled) sub = "Off · " + sub;
            TextRenderer.DrawText(g, sub, Theme.Small, subRect, Theme.Dim, TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
        }

        private static string PlaybackSummary(Macro m)
        {
            switch (m.Mode)
            {
                case PlaybackMode.PlayOnce: return " · Once";
                case PlaybackMode.PlayMultipleTimes:
                case PlaybackMode.Queue: return " · ×" + m.RepeatCount;
                default: return " · " + m.DelayMs + " ms";
            }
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
            var p = CurrentProfile;
            if (p == null) return;
            p.Macros.Add(m);
            p.Sync();
            LoadList(p.Macros.Count - 1);
            ScheduleSave();
            _name.Focus();
            _name.SelectAll();
        }

        private void DeleteSelected()
        {
            int i = _list.SelectedIndex;
            var macros = CurrentMacros;
            if (i < 0 || i >= macros.Count) return;
            var m = macros[i];
            var answer = MessageBox.Show(this, "Delete \"" + m.Name + "\"?", AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            macros.RemoveAt(i);
            DeleteUnusedImage(m.ImagePath);
            LoadList(i);
            ScheduleSave();
        }

        // ───────────────────────────── Editor ─────────────────────────────

        private void LoadEditor()
        {
            CancelCapture();
            var m = Selected;
            _macroCard.Visible = m != null;
            _emptyCard.Visible = m == null;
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
                _source.SelectedIndex = (int)m.Source;
                _match.Value = m.MatchPercent;
                _scan.Value = m.ScanMs;
                _repress.Value = m.RepressMs;
                _tolerant.Checked = m.Tolerant;
                _anySize.Checked = m.AnySize;
                _fast.Checked = m.FastCapture;
            }
            finally { _loading = false; }
            FillMoveList();
            LoadPreview(m.ImagePath);
            RefreshEditorText();
        }

        private void Changed(bool fromTyping = false)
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
                if (source == TriggerSource.Image && m.Mode == PlaybackMode.Toggle)
                    m.Mode = PlaybackMode.PlayOnce;
                if (source == TriggerSource.Image && string.IsNullOrEmpty(m.ImagePath))
                {
                    m.MatchPercent = _settings.DefaultMatchPercent;
                    m.ScanMs = _settings.DefaultScanMs;
                }
                _loading = true;
                try
                {
                    _mode.SelectedIndex = (int)m.Mode;
                    _match.Value = m.MatchPercent;
                    _scan.Value = m.ScanMs;
                }
                finally { _loading = false; }
            }
            if (fromTyping)
            {
                int v;
                if (Theme.TryReadInt(_match, out v)) m.MatchPercent = v;
                if (Theme.TryReadInt(_scan, out v)) m.ScanMs = v;
                if (Theme.TryReadInt(_repress, out v)) m.RepressMs = v;
                if (Theme.TryReadInt(_repeat, out v)) m.RepeatCount = v;
                if (Theme.TryReadInt(_delay, out v)) m.DelayMs = v;
                if (Theme.TryReadInt(_hold, out v)) m.HoldMs = v;
            }
            else
            {
                m.MatchPercent = (int)_match.Value;
                m.ScanMs = (int)_scan.Value;
                m.RepressMs = (int)_repress.Value;
                m.RepeatCount = (int)_repeat.Value;
                m.DelayMs = (int)_delay.Value;
                m.HoldMs = (int)_hold.Value;
            }
            m.Tolerant = _tolerant.Checked;
            m.AnySize = _anySize.Checked;
            m.FastCapture = _fast.Checked;

            RefreshProfileText();
            RefreshEditorText();
            _list.Invalidate();
            ScheduleSave();
        }

        private void RefreshEditorText()
        {
            var m = Selected;
            if (m == null) return;
            if (_capture == CaptureTarget.None)
                _outputButton.Text = m.OutputKey == 0 ? "Click to bind" : KeyNames.Name(m.OutputKey);

            bool image = m.Source == TriggerSource.Image;
            SetRowVisible(_imageLabel, _imageRow, image);
            SetRowVisible(_detectLabel, _detectRow, image);
            SetRowVisible(_areaLabel, _areaRow, image);
            SetRowVisible(_optionsLabel, _optionsRow, image);
            SetRowVisible(_liveLabel, _imageStatus, image);
            bool once = m.Mode == PlaybackMode.PlayOnce || m.Mode == PlaybackMode.PlayMultipleTimes;
            SetRowVisible(_repressLabel, _repress, image && once);
            _outputLabel.Text = m.Mode == PlaybackMode.PlayOnce ? "Output key" : "Repeat key";
            _areaText.Text = !m.HasArea ? "Whole screen"
                : m.AreaRelative ? m.AreaWidth + " × " + m.AreaHeight + " (follows window)"
                : m.AreaWidth + " × " + m.AreaHeight + " @ (" + m.AreaX + ", " + m.AreaY + ")";
            _clearAreaButton.Enabled = m.HasArea;
            if (image) UpdateImageStatus();

            bool usesCount = m.Mode == PlaybackMode.PlayMultipleTimes || m.Mode == PlaybackMode.Queue;
            _repeat.Visible = _repeatUnit.Visible = usesCount;

            var warnings = new List<string>();
            if (image && !string.IsNullOrEmpty(m.ImagePath) && !File.Exists(m.ImagePath)) warnings.Add("Image file missing.");
            if (m.HoldMs >= m.DelayMs) warnings.Add("Hold shortened to " + m.EffectiveHoldMs + " ms (must be < delay).");
            if (!image && m.TriggerKey == 0) warnings.Add("Set a master key on the profile above.");
            _warning.Text = string.Join("  ", warnings);
            _warning.Visible = warnings.Count > 0;
        }

        private static void SetRowVisible(Label label, Control control, bool visible)
        {
            label.Visible = visible;
            control.Visible = visible;
        }

        private void UpdateImageStatus()
        {
            var m = Selected;
            if (m == null || m.Source != TriggerSource.Image) return;
            string s = _watcher.StatusFor(m.Id) ?? (_engine.On ? "Starting..." : "Macros off");
            if (_imageStatus.Text != s) _imageStatus.Text = s;
            _imageStatus.ForeColor = s.StartsWith("Seen") ? Theme.Good : (s.StartsWith("Watching") ? Theme.Text : Theme.Dim);
        }

        // ───────────────────────────── Image trigger ─────────────────────────────

        private void TrackOwnWindow()
        {
            if (_watcher == null) return;
            if (!Visible || WindowState == FormWindowState.Minimized) { _watcher.OwnWindow = Rectangle.Empty; return; }
            if (ActiveForm == this) { _watcher.OwnWindow = Bounds; return; }
            // When unfocused (e.g. open on a second monitor), only blank the preview box if it is actually uncovered,
            // so Print Screen works normally and game icons behind Curad are never hidden.
            if (_preview != null && _preview.Visible && _preview.IsHandleCreated)
            {
                var r = _preview.RectangleToScreen(_preview.ClientRectangle);
                var hit = Native.WindowFromPoint(new Native.POINT { x = r.X + r.Width / 2, y = r.Y + r.Height / 2 });
                if (hit == _preview.Handle || hit == Handle) { _watcher.OwnWindow = r; return; }
            }
            _watcher.OwnWindow = Rectangle.Empty;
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

        private void UseImage(Macro m, Bitmap bmp)
        {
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

        private void DeleteUnusedImage(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(ImagesFolder), StringComparison.OrdinalIgnoreCase)) return;
                foreach (var other in _settings.AllMacros)
                    if (!string.IsNullOrEmpty(other.ImagePath) &&
                        string.Equals(Path.GetFullPath(other.ImagePath), full, StringComparison.OrdinalIgnoreCase))
                        return;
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
                ScreenPicker.Pick(this, "Drag around the icon", true, out crop);
                if (crop == null) return;
                using (crop) UseImage(m, crop);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't use image: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _watcher.Paused = false; _watcher.Wake(); }
        }

        private void LoadImageFile()
        {
            var m = Selected;
            if (m == null) return;
            using (var dlg = new OpenFileDialog
            {
                Title = "Select icon image",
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
                    MessageBox.Show(this, "Couldn't use image: " + ex.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
                var r = ScreenPicker.Pick(this, "Drag over search area", false, out unused);
                if (r.IsEmpty) return;
                Rectangle win = Rectangle.Empty;
                bool hasWin = m.HasApp && ForegroundApp.TryFindAppWindowBounds(m.AppName, r, out win);
                m.SetAreaFromScreen(r.X, r.Y, r.Width, r.Height, hasWin, win.X, win.Y, win.Width, win.Height);
                AfterImageEdit();
            }
            finally { _watcher.Paused = false; _watcher.Wake(); }
        }

        // ───────────────────────────── Key capture ─────────────────────────────

        private void BeginCapture(CaptureTarget target)
        {
            if (target == CaptureTarget.Toggle ? CurrentProfile == null : Selected == null) return;
            CancelCapture();
            _engine.StopAll();
            _capture = target;
            var b = target == CaptureTarget.Toggle ? _toggleButton : _outputButton;
            b.Style = ButtonStyle.Primary;
            b.Text = "Press any key (Esc cancels)";
        }

        private void EndCapture(int vk, CaptureTarget target = CaptureTarget.None)
        {
            _capture = CaptureTarget.None;
            var m = Selected;
            if (target == CaptureTarget.Toggle && vk != 0 && CurrentProfile != null)
            {
                CurrentProfile.ToggleKey = vk;
                CurrentProfile.Sync();
                FillProfileCombo();
                RefreshBars();
                ScheduleSave();
            }
            else if (m != null && vk != 0)
            {
                if (target == CaptureTarget.Output) m.OutputKey = vk;
                ScheduleSave();
            }
            _outputButton.Style = _toggleButton.Style = ButtonStyle.Default;
            RefreshProfileText();
            RefreshEditorText();
            _list.Invalidate();
        }

        private void CancelCapture()
        {
            if (_capture != CaptureTarget.None) EndCapture(0);
        }

        // ───────────────────────────── Profiles ─────────────────────────────

        private static string ProfileLabel(Profile p) => string.IsNullOrWhiteSpace(p.Name) ? "Untitled" : p.Name;

        private static bool AppsOverlap(string a, string b) => string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || Macro.SameApp(a, b);

        private sealed class ProfileItem
        {
            public string Text;
            public override string ToString() => Text;
        }

        private string ProfileItemText(Profile p)
        {
            string t = ProfileLabel(p);
            if (!_engine.ProfileOn(p.Id)) t += " (off)";
            if (p.ToggleKey != 0) t += " · " + KeyNames.Name(p.ToggleKey);
            return t;
        }

        private void FillProfileCombo()
        {
            bool wasLoading = _loading;
            _loading = true;
            try
            {
                _profileCombo.BeginUpdate();
                _profileCombo.Items.Clear();
                foreach (var p in _settings.Profiles) _profileCombo.Items.Add(new ProfileItem { Text = ProfileItemText(p) });
                _profileCombo.SelectedIndex = Math.Max(0, Math.Min(_profileIndex, _settings.Profiles.Count - 1));
                _profileCombo.EndUpdate();
            }
            finally { _loading = wasLoading; }
            _deleteProfileButton.Enabled = _settings.Profiles.Count > 1;
        }

        private void FillMoveList()
        {
            bool wasLoading = _loading;
            _loading = true;
            try
            {
                _moveProfile.BeginUpdate();
                _moveProfile.Items.Clear();
                foreach (var p in _settings.Profiles) _moveProfile.Items.Add(new ProfileItem { Text = ProfileLabel(p) });
                _moveProfile.SelectedIndex = _profileIndex;
                _moveProfile.EndUpdate();
            }
            finally { _loading = wasLoading; }
        }

        private void LoadProfile(int index)
        {
            CancelCapture();
            if (_pickAppTimer.Enabled) EndPickApp(null);
            _profileIndex = Math.Max(0, Math.Min(index, _settings.Profiles.Count - 1));
            FillProfileCombo();
            var p = CurrentProfile;
            _loading = true;
            try
            {
                _profileName.Text = p.Name;
                _profileOn.Checked = _engine.ProfileOn(p.Id);
                _beep.Checked = p.Beep;
                _showBar.Checked = p.ShowBar;
                _barLocked.Checked = p.BarLocked;
                _clickPause.Value = p.ClickPauseMs;
            }
            finally { _loading = false; }
            FillAppList(false);
            RefreshProfileText();
            LoadList(0);
        }

        private void ProfileChanged(bool fromTyping = false)
        {
            if (_loading) return;
            var p = CurrentProfile;
            if (p == null) return;
            p.Name = _profileName.Text;
            p.Beep = _beep.Checked;
            p.ShowBar = _showBar.Checked;
            p.BarLocked = _barLocked.Checked;
            if (fromTyping)
            {
                int v;
                if (Theme.TryReadInt(_clickPause, out v)) p.ClickPauseMs = v;
            }
            else
            {
                p.ClickPauseMs = (int)_clickPause.Value;
            }
            var app = _app.SelectedItem as AppItem;
            if (app != null) p.AppName = app.Name ?? "";
            if (_profileOn.Checked != _engine.ProfileOn(p.Id))
            {
                _engine.SetProfileOn(p.Id, _profileOn.Checked);
                _watcher.Wake();
            }
            p.Enabled = _profileOn.Checked;
            AfterProfileEdit();
        }

        private void AfterProfileEdit()
        {
            var p = CurrentProfile;
            if (p == null) return;
            p.Sync();
            FillProfileCombo();
            RefreshProfileText();
            RefreshEditorText();
            _list.Invalidate();
            RefreshBars();
            ScheduleSave();
        }

        private void RefreshProfileText()
        {
            var p = CurrentProfile;
            if (p == null) return;
            if (_capture != CaptureTarget.Toggle)
                _toggleButton.Text = p.ToggleKey == 0 ? "Click to bind" : KeyNames.Name(p.ToggleKey);
            _toggleClearButton.Enabled = p.ToggleKey != 0;
            SetRowVisible(_barLabel, _barRow, p.ToggleKey != 0);
            _beep.Enabled = _settings.Beeps;
            _showBar.Enabled = _settings.ShowBars;
            _barLocked.Enabled = p.ShowBar && _settings.ShowBars;

            string warn = null;
            if (p.ToggleKey != 0)
            {
                foreach (var other in _settings.Profiles)
                    if (other != p && other.ToggleKey == p.ToggleKey && AppsOverlap(other.AppName, p.AppName))
                    { warn = "Shared master key with \"" + ProfileLabel(other) + "\"."; break; }
            }
            _profileWarning.Text = warn ?? "";
            _profileWarning.Visible = warn != null;
        }

        private void OnProfileToggled(string id, bool on)
        {
            var p = _settings.Profiles.Find(x => x.Id == id);
            if (p == null) return;
            p.Enabled = on;
            _watcher.Wake();
            if (p.Beep && _settings.Beeps)
                System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { Console.Beep(on ? 1320 : 660, 90); } catch { } });
            if (p == CurrentProfile)
            {
                _loading = true;
                try { _profileOn.Checked = on; } finally { _loading = false; }
            }
            FillProfileCombo();
            RefreshBars();
            ScheduleSave();
            UpdateStatus(Visible && WindowState != FormWindowState.Minimized);
        }

        private void KeepProfileStates()
        {
            foreach (var p in _settings.Profiles) p.Enabled = _engine.ProfileOn(p.Id);
        }

        private void AddProfile()
        {
            int n = _settings.Profiles.Count + 1;
            string name = "Profile " + n;
            while (_settings.Profiles.Exists(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) name = "Profile " + (++n);
            _settings.Profiles.Add(new Profile { Name = name });
            _engine.SetProfiles(_settings.Profiles);
            LoadProfile(_settings.Profiles.Count - 1);
            ScheduleSave();
            _profileName.Focus();
            _profileName.SelectAll();
        }

        private void DeleteProfile()
        {
            var p = CurrentProfile;
            if (p == null || _settings.Profiles.Count <= 1) return;
            string what = p.Macros.Count == 0 ? "" : (p.Macros.Count == 1 ? " and its macro" : " and its " + p.Macros.Count + " macros");
            var answer = MessageBox.Show(this, "Delete profile \"" + ProfileLabel(p) + "\"" + what + "?", AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            int i = _profileIndex;
            _settings.Profiles.RemoveAt(i);
            foreach (var m in p.Macros) DeleteUnusedImage(m.ImagePath);
            _engine.SetProfiles(_settings.Profiles);
            _watcher.Wake();
            LoadProfile(Math.Max(0, i - 1));
            ScheduleSave();
        }

        private void MoveSelectedToProfile()
        {
            if (_loading) return;
            var m = Selected;
            int target = _moveProfile.SelectedIndex;
            if (m == null || target < 0 || target == _profileIndex || target >= _settings.Profiles.Count) return;
            CurrentProfile.Macros.Remove(m);
            var to = _settings.Profiles[target];
            to.Macros.Add(m);
            to.Sync();
            LoadProfile(target);
            _list.SelectedIndex = to.Macros.Count - 1;
            ScheduleSave();
        }

        // ───────────────────────────── Saving and state ─────────────────────────────

        private void ScheduleSave()
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private void ApplyAndSave()
        {
            KeepProfileStates();
            _engine.SetProfiles(_settings.Profiles);
            _watcher.Wake();
            _settings.MacrosOn = _engine.On;
            try { _settings.Save(_settingsPath); _saveError = null; }
            catch (Exception ex) { _saveError = "Save failed: " + ex.Message; }
            UpdateStatus(Visible && WindowState != FormWindowState.Minimized);
        }

        private void SetMaster(bool on)
        {
            _engine.On = on;
            _watcher.Wake();
            UpdateMaster();
            ScheduleSave();
        }

        private void UpdateMaster()
        {
            bool on = _engine.On;
            _masterButton.Text = on ? "MACROS ON" : "MACROS OFF";
            _masterButton.Style = on ? ButtonStyle.Success : ButtonStyle.DangerSolid;
            _header.Invalidate();
            _trayToggle.Checked = on;
            _tray.Text = on ? AppInfo.Name + " (on)" : AppInfo.Name + " (off)";
            UpdateStatus(Visible && WindowState != FormWindowState.Minimized);
            RefreshBars();
        }

        // ───────────────────────────── On-screen ON/OFF overlays ─────────────────────────────

        private void RefreshBars()
        {
            if (_bars == null || _engine == null) return;
            bool editorOpen = Visible && WindowState != FormWindowState.Minimized;
            string front = null;
            bool frontRead = false;
            _barKeep.Clear();
            for (int i = 0; i < _settings.Profiles.Count; i++)
            {
                var p = _settings.Profiles[i];
                if (!_settings.ShowBars || !p.ShowBar || p.ToggleKey == 0) continue;
                _barKeep.Add(p.Id);
                StatusBar bar;
                if (!_bars.TryGetValue(p.Id, out bar))
                {
                    bar = new StatusBar();
                    string id = p.Id;
                    bar.Moved += pt => BarMoved(id, pt);
                    _bars[p.Id] = bar;
                    bar.SetState(ProfileLabel(p), false, p.BarLocked);
                    bar.Location = StatusBar.PlaceOnScreen(p.BarX, p.BarY, i, bar.Size);
                }
                bar.SetState(ProfileLabel(p), _engine.On && _engine.ProfileOn(p.Id), p.BarLocked);
                bool show = editorOpen || !p.HasApp;
                if (!show)
                {
                    if (!frontRead) { front = ForegroundApp.Current(); frontRead = true; }
                    show = Macro.SameApp(front, p.AppName);
                }
                if (show && !bar.Visible) bar.Show();
                else if (!show && bar.Visible) bar.Hide();
            }
            if (_bars.Count > _barKeep.Count)
            {
                _barRemove.Clear();
                foreach (var id in _bars.Keys)
                    if (!_barKeep.Contains(id)) _barRemove.Add(id);
                foreach (var id in _barRemove)
                {
                    _bars[id].Close();
                    _bars[id].Dispose();
                    _bars.Remove(id);
                }
            }
            if (_bars.Count > 0 && ++_barTicks % 4 == 0)
                foreach (var b in _bars.Values) b.KeepOnTop();
        }

        private void BarMoved(string id, Point pt)
        {
            var p = _settings.Profiles.Find(x => x.Id == id);
            if (p == null) return;
            p.BarX = pt.X;
            p.BarY = pt.Y;
            ScheduleSave();
        }

        private void CheckHook()
        {
            if (_hook == null || !_hook.LooksDead() || _clock.ElapsedMilliseconds - _lastHookRestartMs < 5000) return;
            _lastHookRestartMs = _clock.ElapsedMilliseconds;
            try
            {
                _hook.Dispose();
                _hook = new InputHook(OnInput);
                _hook.Start();
                if (_saveError != null && _saveError.StartsWith("Keyboard hook failed:")) _saveError = null;
            }
            catch (Exception ex) { _saveError = "Keyboard hook failed: " + ex.Message; }
        }

        private void UpdateStatus(bool windowOpen)
        {
            string blocked = ForegroundApp.RecentlyBlocked(10 * 60 * 1000);
            if (blocked != null && !_blockTipShown)
            {
                _blockTipShown = true;
                _tray.ShowBalloonTip(5000, "Blocked by " + blocked,
                    blocked + " runs as administrator. Restart Curad as administrator to send keys to it.", ToolTipIcon.Warning);
            }
            if (!windowOpen) return;

            if (_saveError != null) { SetStatusText(_saveError, Theme.Warn); return; }
            if (blocked != null)
            {
                SetStatusText(blocked + " is elevated — run Curad as administrator.", Theme.Warn);
                return;
            }
            int playing = _engine.PlayingCount;
            string s = _engine.On ? "Ready" : "Macros off";
            if (_engine.On)
            {
                var off = new List<string>();
                foreach (var p in _settings.Profiles) if (!_engine.ProfileOn(p.Id)) off.Add(ProfileLabel(p));
                if (off.Count > 0) s += " · Off: " + string.Join(", ", off);
            }
            if (playing > 0) s += " · " + playing + " playing";
            SetStatusText(s, playing > 0 ? Theme.Good : Theme.Dim);
        }

        private void SetStatusText(string text, Color color)
        {
            if (_status.Text != text) _status.Text = text;
            if (_status.ForeColor != color) _status.ForeColor = color;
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
            if (!_exiting && e.CloseReason == CloseReason.UserClosing && !_settings.CloseToTray)
                _exiting = true;
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                CancelCapture();
                Hide();
                if (!_trayTipShown)
                {
                    _trayTipShown = true;
                    _tray.ShowBalloonTip(2500, AppInfo.Name + " minimized to tray",
                        "Right-click the tray icon to toggle or exit.", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        private SettingsForm _settingsForm;

        private void OpenSettings()
        {
            if (_settingsForm != null && !_settingsForm.IsDisposed) { _settingsForm.Activate(); return; }
            ShowFromTray();
            _settingsForm = new SettingsForm(_settings, Path.GetDirectoryName(_settingsPath), () =>
            {
                RefreshBars();
                RefreshProfileText();
                ScheduleSave();
            });
            _settingsForm.ShowDialog(this);
            _settingsForm.Dispose();
            _settingsForm = null;
        }

        private void ExitApp()
        {
            _exiting = true;
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            ProfileChanged();
            Changed(); // commit any typed NumericUpDown value before saving
            _saveTimer.Stop(); _saveTimer.Dispose();
            _statusTimer.Stop(); _statusTimer.Dispose();
            _pickAppTimer.Stop(); _pickAppTimer.Dispose();
            foreach (var b in _bars.Values) { b.Close(); b.Dispose(); }
            _bars.Clear();
            _hook?.Dispose();
            _watcher.Dispose();
            _engine.StopAll();
            _engine.WaitAllIdle(1000);
            _sender.ReleaseAll();
            ApplyAndSaveQuietly();
            if (_preview.Image != null) { _preview.Image.Dispose(); _preview.Image = null; }
            _tray.Visible = false;
            _tray.Dispose();
            _trayMenu?.Dispose();
            _ownIcon?.Dispose();
            _ownIcon = null;
            base.OnFormClosed(e);
        }

        private void ApplyAndSaveQuietly()
        {
            KeepProfileStates();
            _settings.MacrosOn = _engine.On;
            try { _settings.Save(_settingsPath); } catch { }
        }
    }
}
