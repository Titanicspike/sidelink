using Sidelink.Core;

namespace Sidelink.App;

internal sealed class MainWindow : Form
{
    private static readonly Color MainColor = Color.FromArgb(59, 130, 246), PhoneColor = Color.FromArgb(34, 197, 94);

    private static readonly (BalanceMode Mode, string Name, string Help)[] Modes =
    [
        (BalanceMode.PerSite, "Balance by site", "Each site stays on one connection, so sites that check your address are happy. Download sites still use both."),
        (BalanceMode.PerConnection, "Balance every connection", "Connections take turns, which suits downloads. Account sites stay on the main connection."),
        (BalanceMode.MainOnly, "Main connection only", "The phone is not used."),
        (BalanceMode.PhoneOnly, "Phone only", "Everything uses the phone except your local network."),
    ];

    private readonly Engine _engine;
    private readonly string _settingsPath;
    private Settings _settings;
    private bool _loading = true, _busy, _exiting, _exited;
    private EngineStatus _status;
    private string? _lastError, _vpn;

    private readonly Label _state = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Button _toggle = new() { AutoSize = true, Anchor = AnchorStyles.Right, Padding = new Padding(14, 4, 14, 4) };
    private readonly LinkPanel _main = new("Main", MainColor), _phone = new("iPhone", PhoneColor);
    private readonly Label _warning = new() { AutoSize = true, ForeColor = Color.FromArgb(217, 119, 6), Margin = new Padding(3, 0, 3, 10), Visible = false };
    private readonly ComboBox _mode = Combo(), _adapter = Combo(), _source = Combo();
    private readonly Label _modeHelp = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 10) };
    private readonly NumericUpDown _mainShare = Number(1, 8), _phoneShare = Number(1, 8), _phonePort = Number(1024, 65535);
    private readonly Button _sites = new() { Text = "Edit…", AutoSize = true, Margin = new Padding(0, 3, 6, 3) };
    private readonly Label _sitesSummary = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText };
    private readonly CheckBox _startWithWindows = new() { Text = "Start with Windows and turn on", AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
    private readonly bool _startHidden;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _trayToggle = new(), _trayMode = new("Mode");
    private readonly Icon _onIcon = DrawIcon(MainColor, PhoneColor), _offIcon = DrawIcon(Color.Gray, Color.Gray);

    public MainWindow(Engine engine, Settings settings, string settingsPath, bool startHidden, bool canStartWithWindows)
    {
        (_engine, _settings, _settingsPath, _status, _startHidden) = (engine, settings, settingsPath, engine.Status, startHidden);
        Text = "Sidelink";
        Icon = _onIcon;
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleDimensions = new SizeF(DeviceDpi, DeviceDpi); // Sizes are scaled by Px below, so only later changes of monitor need this.
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        SuspendLayout();
        BuildLayout();
        LoadSettings();
        ResumeLayout(true);

        _tray = new NotifyIcon { Icon = _offIcon, Text = "Sidelink", Visible = true, ContextMenuStrip = new ContextMenuStrip() };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        _tray.BalloonTipClicked += (_, _) => ShowWindow();
        foreach (var m in Modes)
            _trayMode.DropDownItems.Add(new ToolStripMenuItem(m.Name, null, (_, _) => _mode.SelectedIndex = Array.IndexOf(Modes, m)));
        _trayToggle.Click += (_, _) => Toggle();
        _tray.ContextMenuStrip.Items.AddRange(
        [
            _trayToggle, _trayMode, new ToolStripSeparator(),
            new ToolStripMenuItem("Open", null, (_, _) => ShowWindow()),
            new ToolStripMenuItem("Exit", null, (_, _) => Close(exit: true)),
        ]);

        _toggle.Click += (_, _) => Toggle();
        _sites.Click += (_, _) => EditSites();
        _main.TestRequested += () => TestSpeed(_main, phone: false);
        _phone.TestRequested += () => TestSpeed(_phone, phone: true);
        _adapter.DropDown += (_, _) => FillAdapters();
        foreach (var c in new[] { _mode, _adapter, _source }) c.SelectedIndexChanged += (_, _) => SettingsChanged();
        foreach (var n in new[] { _mainShare, _phoneShare, _phonePort }) n.ValueChanged += (_, _) => SettingsChanged();
        _engine.StatusChanged += OnStatusChanged;
        ShowStatus(_status);

        _startWithWindows.Enabled = canStartWithWindows; // Not in the development mode, which has no tunnel.
        _startWithWindows.Checked = canStartWithWindows && StartupTask.IsEnabled();
        if (_startWithWindows.Checked)
        {
            try { StartupTask.Enable(); } // Keeps the task pointing at this copy of the program.
            catch (InvalidOperationException) { }
        }
        _startWithWindows.CheckedChanged += (_, _) => StartWithWindowsChanged();

        if (startHidden)
        {
            _ = Handle; // Lets status updates arrive before the window is ever shown.
            BeginInvoke(Toggle);
        }
    }

    private bool _shownOnce;

    protected override void SetVisibleCore(bool value)
    {
        // Application.Run shows the window; at sign-in it should stay in the tray instead.
        if (_startHidden && !_shownOnce && value)
        {
            _shownOnce = true;
            base.SetVisibleCore(false);
            return;
        }
        _shownOnce = true;
        base.SetVisibleCore(value);
    }

    private bool _settingStartup;

    private void StartWithWindowsChanged()
    {
        if (_settingStartup) return;
        try
        {
            if (_startWithWindows.Checked) StartupTask.Enable();
            else StartupTask.Disable();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            ShowError(e.Message);
            // Shows what is really set up.
            _settingStartup = true;
            _startWithWindows.Checked = StartupTask.IsEnabled();
            _settingStartup = false;
        }
    }

    private void BuildLayout()
    {
        var width = Px(420);
        var header = Table(2);
        _state.Font = new Font(Font.FontFamily, 14f, FontStyle.Bold);
        header.Controls.Add(_state, 0, 0);
        header.Controls.Add(_toggle, 1, 0);
        header.Margin = new Padding(0, 0, 0, 12);

        var share = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        share.Controls.AddRange([_mainShare, Caption("main to"), _phoneShare, Caption("iPhone")]);

        var fields = Table(2);
        fields.ColumnStyles[0] = new ColumnStyle(SizeType.AutoSize);
        fields.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100);
        void Row(string label, Control control)
        {
            fields.Controls.Add(Caption(label));
            fields.Controls.Add(control);
            control.AccessibleName = label;
        }
        Row("Mode", _mode);
        fields.Controls.Add(new Label { AutoSize = true });
        fields.Controls.Add(_modeHelp);
        Row("Share", share);
        Row("Main connection", _adapter);
        Row("iPhone through", _source);
        Row("iPhone port", _phonePort);
        var sites = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        sites.Controls.AddRange([_sites, _sitesSummary]);
        Row("Sites, programs", sites);
        fields.Controls.Add(_startWithWindows);
        fields.SetColumnSpan(_startWithWindows, 2);
        _sites.AccessibleName = "Edit sites and programs";

        _modeHelp.MaximumSize = new Size(width - Px(140), 0);
        _warning.MaximumSize = new Size(width, 0);
        var all = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(Px(16)), Dock = DockStyle.Fill };
        all.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));
        all.Controls.AddRange([header, _main, _phone, _warning, fields]);
        Controls.Add(all);
        foreach (var n in new[] { _mainShare, _phoneShare, _phonePort }) n.Width = Px(n.Width);

        static TableLayoutPanel Table(int columns)
        {
            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = columns, Dock = DockStyle.Fill, Margin = Padding.Empty };
            for (var i = 0; i < columns; i++) t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
            return t;
        }
    }

    private int Px(int logical) => LogicalToDeviceUnits(logical);
    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 6) };
    private static ComboBox Combo() => new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private static NumericUpDown Number(int min, int max) => new() { Minimum = min, Maximum = max, Width = max > 99 ? 70 : 45 };

    private void LoadSettings()
    {
        _mode.Items.AddRange([.. Modes.Select(m => m.Name)]);
        _source.Items.AddRange(["Sidelink app", "Personal Hotspot over USB"]);
        _mode.SelectedIndex = Array.FindIndex(Modes, m => m.Mode == _settings.Mode);
        _source.SelectedIndex = (int)_settings.PhoneSource;
        (_mainShare.Value, _phoneShare.Value, _phonePort.Value) = (_settings.MainShare, _settings.PhoneShare, _settings.PhonePort);
        FillAdapters();
        _loading = false;
        ShowSettings();
    }

    private void FillAdapters()
    {
        FreezeWatchdog.Step = "listing network adapters";
        var wasLoading = _loading;
        _loading = true;
        var names = NetworkAdapters.Candidates().Select(a => a.Name).ToList();
        // Keeps a chosen adapter in the list while it is unplugged.
        if (_settings.MainAdapter is { } chosen && !names.Contains(chosen)) names.Add(chosen);
        _adapter.Items.Clear();
        _adapter.Items.AddRange(["Automatic", .. names]);
        _adapter.SelectedIndex = _settings.MainAdapter is null ? 0 : names.IndexOf(_settings.MainAdapter) + 1;
        _loading = wasLoading;
        FreezeWatchdog.Step = "idle";
    }

    private void EditSites()
    {
        using var dialog = new SitesDialog(_settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _settings = _settings with { DownloadSites = dialog.DownloadSites, AccountSites = dialog.AccountSites, DownloadApps = dialog.DownloadApps };
        SettingsChanged();
    }

    private async void SettingsChanged()
    {
        if (_loading) return;
        _settings = _settings with
        {
            Mode = Modes[_mode.SelectedIndex].Mode,
            MainShare = (int)_mainShare.Value,
            PhoneShare = (int)_phoneShare.Value,
            MainAdapter = _adapter.SelectedIndex <= 0 ? null : (string)_adapter.SelectedItem!,
            PhoneSource = (PhoneSource)_source.SelectedIndex,
            PhonePort = (int)_phonePort.Value,
        };
        ShowSettings();
        var settings = _settings;
        try
        {
            FreezeWatchdog.Step = "saving settings";
            settings.Save(_settingsPath);
            FreezeWatchdog.Step = "idle";
            await Task.Run(() => _engine.ApplyAsync(settings));
        }
        catch (Exception e) { ShowError($"The change was not applied. Turn Sidelink off and on again.\n{e.Message}"); }
    }

    private void ShowSettings()
    {
        var balancing = _settings.Mode is BalanceMode.PerSite or BalanceMode.PerConnection;
        _modeHelp.Text = Modes[_mode.SelectedIndex].Help;
        _mainShare.Enabled = _phoneShare.Enabled = balancing;
        _phonePort.Enabled = _settings.PhoneSource == PhoneSource.App;
        var downloads = (_settings.DownloadSites ?? SiteLists.DefaultDownloads).Count;
        var accounts = (_settings.AccountSites ?? SiteLists.DefaultAccounts).Count;
        var apps = (_settings.DownloadApps ?? SiteLists.DefaultDownloadApps).Count;
        _sitesSummary.Text = $"{downloads} download, {accounts} account, {apps} programs" + (balancing ? "" : " (not used now)");
        ShowTrayMode();
    }

    private void ShowTrayMode()
    {
        for (var i = 0; i < _trayMode.DropDownItems.Count; i++)
            ((ToolStripMenuItem)_trayMode.DropDownItems[i]).Checked = i == _mode.SelectedIndex;
    }

    private async void Toggle()
    {
        if (_busy || _exiting) return;
        _busy = true;
        ShowStatus(_status);
        try
        {
            if (_status.State == EngineState.On) await Task.Run(_engine.StopAsync);
            else await Task.Run(_engine.StartAsync);
        }
        catch (Exception) { } // The status carries the reason.
        _busy = false;
        ShowStatus(_engine.Status);
    }

    private async void TestSpeed(LinkPanel panel, bool phone)
    {
        panel.ShowTest(testing: true);
        try
        {
            var bps = await Task.Run(() => _engine.TestSpeedAsync(phone, TimeSpan.FromSeconds(10)));
            panel.ShowTest(testing: false, bps);
        }
        catch (Exception e)
        {
            panel.ShowTest(testing: false, error: e.Message);
            if (!_exiting) ShowError($"The speed test failed.\n{e.Message}");
        }
        ShowStatus(_status);
    }

    private void OnStatusChanged(EngineStatus status)
    {
        if (!IsHandleCreated || IsDisposed) return;
        _vpn = NetworkAdapters.ActiveVpn();
        try { BeginInvoke(() => ShowStatus(status)); }
        catch (InvalidOperationException) { } // The window closed in between.
    }

    private void ShowStatus(EngineStatus status)
    {
        FreezeWatchdog.Step = "showing the status";
        _status = status;
        var on = status.State == EngineState.On;
        _state.Text = status.State switch
        {
            EngineState.On => "On", EngineState.Starting => "Starting…", EngineState.Stopping => "Stopping…", _ => "Off",
        };
        _toggle.Text = _trayToggle.Text = on ? "Turn off" : "Turn on";
        _toggle.Enabled = _trayToggle.Enabled = !_busy && !_exiting && status.State is EngineState.On or EngineState.Off;
        _main.Show(status.Main, on);
        _phone.Show(status.Phone, on);
        UpdateTray(on ? _onIcon : _offIcon, !on ? "Sidelink is off" : status.Phone.Ready ? "Sidelink is on" : "Sidelink is on, without the iPhone");

        _warning.Text = _vpn is null ? "" : $"A VPN ({_vpn}) is on. Turn it off first, because Sidelink and a VPN cannot both control routing.";
        _warning.Visible = _vpn is not null;

        // Remembered first, because a message box lets the next update in while it is open.
        var isNew = status.Error != _lastError;
        _lastError = status.Error;
        if (isNew && status.Error is { } error) ShowError(error);
        FreezeWatchdog.Step = "idle";
    }

    private void UpdateTray(Icon icon, string text)
    {
        // Each change waits on Explorer, which owns the tray, so it only happens when something changed.
        if (icon == _tray.Icon && text == _tray.Text) return;
        FreezeWatchdog.Step = "updating the tray icon";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _tray.Icon = icon;
        _tray.Text = text;
        if (watch.ElapsedMilliseconds >= 500) FreezeWatchdog.Log($"Updating the tray icon took {watch.ElapsedMilliseconds} ms.");
        FreezeWatchdog.Step = "showing the status";
    }

    private void ShowError(string message)
    {
        FreezeWatchdog.Step = "showing an error";
        // The log that follows the first line can be long.
        if (message.Length > 1500) message = message[..message.IndexOf('\n')] + "\n…" + message[^1400..];
        if (Visible) MessageBox.Show(this, message, "Sidelink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else _tray.ShowBalloonTip(5000, "Sidelink", message.Split('\n')[0], ToolTipIcon.Warning);
    }

    private void ShowWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    public void ShowFromAnyThread()
    {
        try { BeginInvoke(ShowWindow); }
        catch (InvalidOperationException) { }
    }

    private void Close(bool exit)
    {
        _exiting = exit;
        Close();
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        // On sign-out and shutdown there is no time to wait. Windows ends mihomo along with this program.
        if (_exited || e.CloseReason == CloseReason.WindowsShutDown) return;
        e.Cancel = true;
        if (!_exiting)
        {
            Hide();
            return;
        }
        Hide();
        _tray.Visible = false;
        _engine.StatusChanged -= OnStatusChanged;
        try { await Task.Run(async () => await _engine.DisposeAsync()); }
        catch (Exception) { } // Ending this program ends mihomo either way.
        _exited = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tray.Dispose();
        base.Dispose(disposing);
    }

    private static Icon DrawIcon(Color left, Color right)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var a = new SolidBrush(left);
            using var b = new SolidBrush(right);
            g.FillRoundedRectangle(a, new Rectangle(3, 2, 11, 28), new Size(8, 8));
            g.FillRoundedRectangle(b, new Rectangle(18, 2, 11, 28), new Size(8, 8));
        }
        return Icon.FromHandle(bitmap.GetHicon()); // Lives as long as the program, so the handle is never freed.
    }
}
