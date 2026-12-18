using System.Diagnostics;
using System.Text.Json;

namespace IPhoneLive;

/// <summary>Main window: the iPhone screen on the left, controls on the right.</summary>
internal sealed class MainForm : Form
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly PhoneController _ctl;
    private readonly ApiServer _api = new();
    private readonly MirrorView _view = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private int _tick;
    private bool _wantHid;      // user asked for HID: reconnect if the link drops (e.g. board reboot)
    private bool _hidRetrying;
    private bool _wantUsb;      // user asked for the drive: re-attach it if the link drops (e.g. board reboot)
    private bool _usbRetrying;
    private bool _infoBusy;
    private JsonElement? _info;
    private long _lastFromUsb, _lastToUsb;
    private DateTime _lastRateAt = DateTime.Now;
    private double _rateIn, _rateOut, _usbRate;
    private long _lastUsbIo;

    // controls
    private readonly TextBox _host = new() { Width = 165 };
    private readonly TextBox _password = new() { Width = 165, UseSystemPasswordChar = true };
    private readonly Label _boardStatus = new() { AutoSize = true, MaximumSize = new Size(300, 0) };
    private readonly Button _startAll = new() { Text = "Start all", Width = 145, Height = 32 };
    private readonly Button _stopAll = new() { Text = "Stop all", Width = 145, Height = 32 };
    private readonly Button _bridgeBtn = new() { Text = "Start bridge", Width = 145 };
    private readonly Button _uxplayBtn = new() { Text = "Start uxplay", Width = 145 };
    private readonly Button _hidBtn = new() { Text = "Connect HID", Width = 145 };
    private readonly Label _linkStatus = new() { AutoSize = true, MaximumSize = new Size(300, 0) };
    private readonly TextBox _typeText = new() { Width = 215 };
    private readonly ComboBox _layout = new() { Width = 70, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _noteText = new() { Width = 215 };
    private readonly CheckBox _apiEnabled = new() { Text = "Enable local API", AutoSize = true };
    private readonly Button _usbBtn = new() { Text = "Attach drive", Width = 96 };
    private readonly Label _usbStatus = new() { AutoSize = true, MaximumSize = new Size(300, 0) };
    private readonly Label _apiInfo = new() { AutoSize = true, MaximumSize = new Size(300, 0) };
    private readonly ListBox _logBox = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };

    public MainForm()
    {
        Text = "iPhoneLive";
        using (var ico = typeof(MainForm).Assembly.GetManifestResourceStream("IPhoneLive.app.ico"))
            if (ico != null) Icon = new Icon(ico);
        Width = 1300;
        Height = 950;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = false;
        _settings.EnsureApiToken();
        _settings.Save();
        _ctl = new PhoneController(_settings) { View = _view };
        _ctl.Message += m => AddLog(m);
        _ctl.Log.Entry += e => AddLog(e);
        _ctl.UxPlay.ParkMirrorOffscreen = true;

        BuildUi();
        WireMirror();
        _timer.Tick += async (_, _) => await OnTick();
        _timer.Start();
        _view.Fps = _settings.CaptureFps;
        _view.Source = () => _ctl.UxPlay.MirrorWindow;
        _view.StartCapture();
        _ctl.Log.Write("app", "session-start", $"iPhoneLive {Application.ProductVersion}");
        if (_settings.ApiEnabled) Shown += async (_, _) => await Try(ApplyApi);
        AddLog($"session folder: {_ctl.Log.Folder}");
    }

    // ---------------------------------------------------------------- UI

    private void BuildUi()
    {
        var right = new TableLayoutPanel { Dock = DockStyle.Right, Width = 370, ColumnCount = 1, RowCount = 2, Padding = new Padding(6) };
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };

        // board
        _host.Text = _settings.BoardHost;
        _password.Text = _settings.Password;
        var save = new Button { Text = "Save", Width = 55 };
        save.Click += (_, _) => SaveBoardSettings();
        flow.Controls.Add(Group("Board",
            Row(new Label { Text = "Host", Width = 70, TextAlign = ContentAlignment.MiddleLeft }, _host),
            Row(new Label { Text = "Password", Width = 70, TextAlign = ContentAlignment.MiddleLeft }, _password, save),
            _boardStatus));

        // connection
        _startAll.Click += async (_, _) => await StartAll();
        _stopAll.Click += (_, _) => StopAll();
        _bridgeBtn.Click += async (_, _) => await Try(ToggleBridge);
        _uxplayBtn.Click += (_, _) => Try(ToggleUxPlay);
        _hidBtn.Click += async (_, _) => await Try(ToggleHid);
        flow.Controls.Add(Group("Connection", Row(_startAll, _stopAll), Row(_bridgeBtn, _uxplayBtn), Row(_hidBtn), _linkStatus));

        // phone
        Button Btn(string text, Func<Task> act) { var b = new Button { Text = text, Width = 96 }; b.Click += async (_, _) => await Try(act); return b; }
        _layout.Items.AddRange(new object[] { "us", "trq" });
        _layout.SelectedItem = _settings.TypingLayout == "trq" ? "trq" : "us";
        _layout.SelectedIndexChanged += (_, _) => { _settings.TypingLayout = (string)_layout.SelectedItem!; _settings.Save(); };
        var send = Btn("Type", async () =>
        {
            var (_, skipped) = await _ctl.TypeAsync("user", _typeText.Text, (string)_layout.SelectedItem!);
            if (skipped.Length > 0) AddLog($"skipped (no key in layout): {skipped}");
        });
        send.Width = 60;
        var note = Btn("Note", () => { _ctl.Note("user", _noteText.Text); _noteText.Clear(); return Task.CompletedTask; });
        note.Width = 60;
        flow.Controls.Add(Group("iPhone",
            Row(Btn("Home", () => _ctl.HomeAsync("user")), Btn("Spotlight", () => _ctl.KeyAsync("user", "cmd+space")),
                Btn("Esc", () => _ctl.KeyAsync("user", "esc"))),
            Row(Btn("Scroll-capture", async () =>
                {
                    var r = await _ctl.CekAsync("user", 0.5, 0.5, 13, 30, "list");
                    AddLog($"scroll-capture: {r.Pages} pages, end: {r.End}, repairs {r.Repairs}, {r.Seconds} s");
                }),
                Btn("Settled shot", async () => { var r = await _ctl.SettledScreenAsync("user", "screen"); AddLog($"saved {Path.GetFileName(r.Screenshot)}"); })),
            Row(Btn("Screenshot", () => { Screenshot(); return Task.CompletedTask; }),
                Btn("Release all", () => { _ctl.ReleaseAll("user"); return Task.CompletedTask; }),
                Btn("Show uxplay", () => { _ctl.UxPlay.RestoreMirror(); return Task.CompletedTask; })),
            Row(_typeText, _layout), Row(send),
            Row(_noteText, note),
            new Label { AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = Color.DimGray,
                Text = "Click the screen to focus it. Mouse = pointer and taps, wheel = scroll, keyboard and the " +
                       "Windows key (= Cmd) go to the phone. Needs AssistiveTouch on the iPhone." }));

        // USB drive
        _usbBtn.Click += async (_, _) => await Try(ToggleUsb);
        var extract = new Button { Text = "Extract now", Width = 96 };
        extract.Click += (_, _) => Try(() => AddLog($"USB drive: {_ctl.Usb.ExtractNow()} new file(s)"));
        var openFiles = new Button { Text = "Open files", Width = 96 };
        openFiles.Click += (_, _) => { Directory.CreateDirectory(_ctl.Usb.FilesFolder); Process.Start("explorer.exe", _ctl.Usb.FilesFolder); };
        var newDrive = new Button { Text = "New drive", Width = 96 };
        newDrive.Click += (_, _) => Try(() =>
        {
            if (_ctl.Usb.Connected) { AddLog("USB drive: detach it first"); return; }
            if (MessageBox.Show(this, "Start a new, empty USB drive? The current drive image is kept (renamed with the date and time).",
                    "New drive", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            var kept = _ctl.Usb.NewDrive();
            _ctl.Log.Write("user", "usb-new-drive", kept == null ? "no previous image" : $"previous image kept as {kept}");
            AddLog(kept == null ? "USB drive: a new image is created on the next attach" : $"USB drive: previous image kept as {kept}");
        });
        flow.Controls.Add(Group("USB drive", Row(_usbBtn, extract, openFiles), Row(newDrive), _usbStatus,
            new Label { AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = Color.DimGray,
                Text = "The phone sees a USB drive (Files app). What it saves there is copied to usb_drive\\files in the session folder, logged with SHA-256." }));

        // API
        _apiEnabled.Checked = _settings.ApiEnabled;
        _apiEnabled.CheckedChanged += async (_, _) => await Try(ApplyApi);
        var copy = new Button { Text = "Copy token", Width = 100 };
        copy.Click += (_, _) => Clipboard.SetText(_settings.ApiToken);
        flow.Controls.Add(Group("Automation API", _apiEnabled, _apiInfo, copy));

        // setup
        var openSession = new Button { Text = "Open session folder", Width = 145 };
        var sessionRoot = new Button { Text = "Session location...", Width = 145 };
        sessionRoot.Click += (_, _) => PickSessionRoot();
        openSession.Click += (_, _) => Process.Start("explorer.exe", _ctl.Log.Folder);
        var uxPath = new Button { Text = "uxplay location...", Width = 145 };
        uxPath.Click += (_, _) => PickUxPlay();
        var fw = new Button { Text = "Update firmware...", Width = 145 };
        fw.Click += async (_, _) => await Try(UpdateFirmware);
        var boardLog = new Button { Text = "Board log", Width = 145 };
        boardLog.Click += async (_, _) => await Try(async () => AddLog(await _ctl.Board.LogAsync()));
        flow.Controls.Add(Group("Setup", Row(openSession, sessionRoot), Row(uxPath, fw), Row(boardLog)));

        right.Controls.Add(flow, 0, 0);
        right.Controls.Add(_logBox, 0, 1);
        Controls.Add(_view);
        Controls.Add(right);
        UpdateApiInfo();
    }

    private static GroupBox Group(string title, params Control[] children)
    {
        var g = new GroupBox { Text = title, AutoSize = true, Width = 325, Padding = new Padding(6) };
        var f = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        f.Controls.AddRange(children);
        g.Controls.Add(f);
        return g;
    }

    private static FlowLayoutPanel Row(params Control[] children)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        f.Controls.AddRange(children);
        return f;
    }

    private void AddLog(string line)
    {
        if (InvokeRequired) { BeginInvoke(() => AddLog(line)); return; }
        foreach (var l in line.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(l)) continue;
            _logBox.Items.Add(l.TrimEnd());
        }
        while (_logBox.Items.Count > 2000) _logBox.Items.RemoveAt(0);
        _logBox.TopIndex = _logBox.Items.Count - 1;
    }

    private async Task Try(Func<Task> act)
    {
        try { await act(); }
        catch (Exception e) { AddLog($"error: {e.Message}"); }
    }

    private void Try(Action act)
    {
        try { act(); }
        catch (Exception e) { AddLog($"error: {e.Message}"); }
    }

    // ---------------------------------------------------------------- mirror input

    private void WireMirror()
    {
        _view.PointerMoved += (fx, fy) => Safe(() => _ctl.LivePointer(fx, fy));
        _view.PointerDragged += (fx, fy, outside) => Safe(() => _ctl.LiveDrag(fx, fy, outside));
        _view.ButtonPressed += (b, fx, fy) => Safe(() => _ctl.LiveButtonDown(b, fx, fy));
        _view.ButtonReleased += (b, fx, fy, outside) => Safe(() => _ctl.LiveButtonUp(b, fx, fy, outside));
        _view.Wheeled += (n, fx, fy) => Safe(() => _ctl.LiveWheel(n, fx, fy));
        _view.KeyChanged += (u, down) => Safe(() => _ctl.LiveKey(u, down));
        _view.InputLost += () => Safe(() => _ctl.ReleaseAll("app"));
    }

    private void Safe(Action a)
    {
        try { a(); }
        catch (Exception e) { AddLog($"input error: {e.Message}"); }
    }

    // ---------------------------------------------------------------- actions

    private void SaveBoardSettings()
    {
        _settings.BoardHost = _host.Text.Trim();
        _settings.Password = _password.Text;
        _settings.Save();
        _ctl.ApplySettings();
        AddLog("board settings saved");
    }

    private async Task StartAll()
    {
        SaveBoardSettings();
        if (!_ctl.Bridge.Running) await Try(ToggleBridge);
        if (!_ctl.UxPlay.Running) Try(ToggleUxPlay);
        if (!_ctl.Hid.Connected) await Try(ToggleHid);
        if (!_ctl.Usb.Connected) await Try(ToggleUsb);
    }

    private void StopAll()
    {
        _wantHid = false;
        Try(() => { if (_ctl.Hid.Connected) { _ctl.ReleaseAll("app"); _ctl.Hid.Disconnect(); _ctl.Log.Write("app", "hid-disconnect", ""); } });
        Try(() => { if (_ctl.UxPlay.Running) { _ctl.UxPlay.Stop(); _ctl.Log.Write("app", "uxplay-stop", ""); } });
        _wantUsb = false;
        Try(() => { if (_ctl.Usb.Connected) { _ctl.Usb.Disconnect(); _ctl.Log.Write("app", "usb-detach", ""); } });
        Try(() => { if (_ctl.Bridge.Running) { _ctl.Bridge.Stop(); _ctl.Log.Write("app", "bridge-stop", ""); } });
    }

    private async Task ToggleBridge()
    {
        if (_ctl.Bridge.Running)
        {
            _ctl.Bridge.Stop();
            _ctl.Log.Write("app", "bridge-stop", "");
            return;
        }
        await _ctl.Bridge.StartAsync(_settings.TapAdapter, _settings.BoardHost, _settings.NetPort, _settings.Password);
        _ctl.Log.Write("app", "bridge-start", $"{_settings.TapAdapter} <-> {_settings.BoardHost}:{_settings.NetPort}");
    }

    private void ToggleUxPlay()
    {
        if (_ctl.UxPlay.Running)
        {
            _ctl.UxPlay.Stop();
            _ctl.Log.Write("app", "uxplay-stop", "");
            return;
        }
        _ctl.UxPlay.WriteArguments(_settings.UxPlayArguments);
        _ctl.UxPlay.Start(_settings.ResolvedUxPlayPath);
        _ctl.Log.Write("app", "uxplay-start", $"{_settings.ResolvedUxPlayPath} [{_settings.UxPlayArguments}]");
    }

    private async Task ToggleHid()
    {
        if (_ctl.Hid.Connected)
        {
            _wantHid = false;
            _ctl.ReleaseAll("app");
            _ctl.Hid.Disconnect();
            _ctl.Log.Write("app", "hid-disconnect", "");
            return;
        }
        await _ctl.ConnectHidAsync();
        _wantHid = true;
    }

    private async Task ToggleUsb()
    {
        if (_ctl.Usb.Connected)
        {
            _wantUsb = false;
            _ctl.Usb.Disconnect();
            _ctl.Log.Write("app", "usb-detach", "");
            return;
        }
        await AttachUsbAsync("usb-attach");
        _wantUsb = true;
    }

    private async Task AttachUsbAsync(string action)
    {
        await _ctl.Usb.ConnectAsync(_settings.BoardHost, _settings.MscPort, _settings.Password);
        _ctl.Log.Write("app", action, $"{_ctl.Usb.ImagePath} ({_ctl.Usb.Capacity / (1024 * 1024)} MiB)");
    }

    private void Screenshot()
    {
        var s = _ctl.Screenshot("user");
        AddLog(s == null ? "no mirror frame" : $"saved {Path.GetFileName(s.Value.path)} sha256 {s.Value.sha}");
    }

    private void PickSessionRoot()
    {
        using var dlg = new FolderBrowserDialog { Description = "Folder for session logs and screenshots (use a local disk, not a cloud-synced folder)", SelectedPath = _settings.ResolvedSessionRoot };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _settings.SessionRoot = dlg.SelectedPath;
        _settings.Save();
        AddLog($"session location: {dlg.SelectedPath} (used from the next start)");
    }

    private void PickUxPlay()
    {
        using var dlg = new OpenFileDialog { Filter = "uxplay-windows.exe|uxplay-windows.exe", Title = "Locate uxplay-windows.exe" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _settings.UxPlayPath = dlg.FileName;
        _settings.Save();
        AddLog($"uxplay: {dlg.FileName}");
    }

    private async Task UpdateFirmware()
    {
        using var dlg = new OpenFileDialog { Filter = "Firmware (*.bin)|*.bin", Title = "Firmware image for the board" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (MessageBox.Show(this, $"Upload {Path.GetFileName(dlg.FileName)} to {_settings.BoardHost}? The board reboots.",
                "Update firmware", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _ctl.Log.Write("user", "firmware-update", dlg.FileName);
        AddLog(await _ctl.Board.UpdateFirmwareAsync(dlg.FileName));
    }

    private async Task ApplyApi()
    {
        _settings.ApiEnabled = _apiEnabled.Checked;
        _settings.Save();
        if (_apiEnabled.Checked)
        {
            await _api.StartAsync(_ctl, _settings.ApiPort, _settings.ApiToken);
            _ctl.Log.Write("app", "api-start", $"127.0.0.1:{_settings.ApiPort}");
        }
        else
        {
            await _api.StopAsync();
            _ctl.Log.Write("app", "api-stop", "");
        }
        UpdateApiInfo();
    }

    private void UpdateApiInfo() =>
        _apiInfo.Text = _api.Running
            ? $"Listening on http://127.0.0.1:{_api.Port}/api/  (Bearer token: Copy token)"
            : "Off. Local only (127.0.0.1); endpoints: /api/status, /api/screen, /api/tap, /api/long, " +
              "/api/scroll, /api/drag, /api/key, /api/type, /api/home, /api/release, /api/note";

    // ---------------------------------------------------------------- status

    private async Task OnTick()
    {
        _tick++;
        _ctl.UxPlay.PollMirrorWindow();
        if (_wantHid && !_ctl.Hid.Connected && !_hidRetrying && _tick % 10 == 0)
        {
            _hidRetrying = true;
            try { await _ctl.ConnectHidAsync(); AddLog("HID reconnected"); }
            catch (Exception e) { AddLog($"HID reconnect failed: {e.Message}"); }
            _hidRetrying = false;
        }
        // The drive link drops when the board restarts (update, reset). Before 17.12.2026 it then
        // stayed detached until "Attach drive" was pressed again, and the phone lost the drive.
        if (_wantUsb && !_ctl.Usb.Connected && !_usbRetrying && _tick % 10 == 5)
        {
            _usbRetrying = true;
            try { await AttachUsbAsync("usb-reattach"); AddLog("USB drive re-attached"); }
            catch (Exception e) { AddLog($"USB drive re-attach failed: {e.Message}"); }
            _usbRetrying = false;
        }
        if (_tick % 4 == 0 && !_infoBusy)
        {
            _infoBusy = true;
            _info = await _ctl.Board.InfoAsync();
            _infoBusy = false;
        }
        var now = DateTime.Now;
        double dt = (now - _lastRateAt).TotalSeconds;
        if (dt >= 2)
        {
            long fin = Interlocked.Read(ref _ctl.Bridge.BytesFromUsb), fout = Interlocked.Read(ref _ctl.Bridge.BytesToUsb);
            _rateIn = (fin - _lastFromUsb) * 8 / dt / 1e6;
            _rateOut = (fout - _lastToUsb) * 8 / dt / 1e6;
            long usbIo = Interlocked.Read(ref _ctl.Usb.ReadBytes) + Interlocked.Read(ref _ctl.Usb.WriteBytes);
            _usbRate = (usbIo - _lastUsbIo) / dt / 1048576.0;
            _lastUsbIo = usbIo;
            _lastFromUsb = fin; _lastToUsb = fout; _lastRateAt = now;
        }
        _bridgeBtn.Text = _ctl.Bridge.Running ? "Stop bridge" : "Start bridge";
        _uxplayBtn.Text = _ctl.UxPlay.Running ? "Stop uxplay" : "Start uxplay";
        _hidBtn.Text = _ctl.Hid.Connected ? "Disconnect HID" : "Connect HID";
        _linkStatus.Text =
            $"Bridge: {(_ctl.Bridge.Running ? $"on  phone->PC {_rateIn:F2} Mbit/s, PC->phone {_rateOut:F2} Mbit/s" : "off")}\n" +
            $"uxplay: {(_ctl.UxPlay.Running ? (_view.HasFrame ? $"mirroring {_view.FrameSize.Width}x{_view.FrameSize.Height}" : "waiting for the iPhone") : "off")}\n" +
            $"HID: {(_ctl.Hid.Connected ? "connected" : "off")}";
        _boardStatus.Text = _info is { } i ? BoardText(i) : "Board: not reachable";
        var usb = _ctl.Usb;
        _usbBtn.Text = usb.Connected ? "Detach drive" : "Attach drive";
        _usbStatus.Text = usb.Connected
            ? $"Attached {usb.Capacity / (1024 * 1024)} MiB  now {_usbRate:F2} MB/s\n" +
              $"read {Interlocked.Read(ref usb.ReadBytes) / 1048576.0:F1} MB, written {Interlocked.Read(ref usb.WriteBytes) / 1048576.0:F1} MB, " +
              $"files extracted {Interlocked.Read(ref usb.Extracted)}" +
              (usb.LastUserFile != null ? $"\nLast file: {Path.GetFileName(usb.LastUserFile)}" : "")
            : "Not attached (the phone sees no medium)";
    }

    private static string BoardText(JsonElement i)
    {
        string S(string k) => i.TryGetProperty(k, out var v) ? v.ToString() : "?";
        return $"Board {S("version")} ({S("partition")}, {S("ota_state")})  uptime {S("uptime_s")} s\n" +
               $"USB mounted {S("usb_mounted")}, HID ready {S("hid_ready")}, NCM frames {S("net_usb_rx_frames")}/{S("net_usb_tx_frames")}\n" +
               $"Wi-Fi {S("sta_ip")}  AP {S("ap_ssid")}";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _timer.Stop();
        _view.StopCapture();
        _ctl.Log.Write("app", "session-end", "");
        Task.Run(() => _api.StopAsync()).Wait(3000);
        _ctl.UxPlay.RestoreMirror();
        _ctl.Dispose();
        base.OnFormClosing(e);
    }
}
