using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace IPhoneLive;

/// <summary>TCP client for the board's HID pipe (firmware lib/HidPipe, port 5555).
/// Sends raw reports and device-side delays; keeps the live state of keys and buttons
/// so that live input (mouse/keyboard on the mirror) and gestures can share it.</summary>
internal sealed class HidClient : IDisposable
{
    public const int AbsMax = 32767;
    public const byte BtnLeft = 1, BtnRight = 2, BtnMiddle = 4;
    private const byte RidKeyboard = 1, RidMouse = 2, RidConsumer = 3, RidAbs = 4;

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private readonly object _sendLock = new();
    // Markers ("M") are matched to the board's "M <n>" replies by order, not by number: the board
    // numbers them from its own boot, so after a board restart the numbers no longer match ours
    // (17.12.2026: every synced command then waited 30 s and failed). A marker joins the queue
    // under the send lock, in the order its line goes out.
    private readonly Queue<TaskCompletionSource> _marks = new();
    private readonly object _markLock = new();
    private TaskCompletionSource<string>? _pending;  // reply to X / I / P
    private CancellationTokenSource? _cts;

    // live state (what the host currently sees)
    private byte _mods;
    private readonly List<byte> _keys = new();
    private byte _absButtons;
    private int _absX = AbsMax / 2, _absY = AbsMax / 2;

    // iOS AssistiveTouch virtual pointer glide + board queue backlog tracking
    private long _boardBusyUntil;
    private double _glideStartX = 0.5, _glideStartY = 0.5;
    private long _glideStartMs, _pointerReadyAt;
    private int _glideDurationMs;

    // live press / drag / swipe state machine (deferred-batch swipe + 320 ms live-hold)
    // 320 ms was too short: people rest ~0.3-0.5 s before they start a drag, the press then reached
    // the phone and a list row opened (13.12.2026). Long press still works, it just engages later.
    private const int HoldEngageMs = 650;
    private const int HoldStopMs = 500;
    private const int FlingPauseMs = 80;    // released within 80 ms of the last move = swipe (fling)
    private const int DragRestMs = 200;     // drag: pointer rests this long before the button is released
    private const int TapMinHoldMs = 55;
    private const double DragEngageDist = 0.012;
    private readonly object _liveLock = new();
    private byte _pendingButton;
    private bool _buttonPending, _liveHoldEngaged, _movedPastThreshold;
    private double _downFx, _downFy, _lastDragFx, _lastDragFy;
    private long _downMs, _lastDragMoveMs, _pressReadyAt;
    private int _pressSession;
    private System.Threading.Timer? _holdTimer;

    public event Action<string>? Log;
    public bool Connected => _tcp?.Connected == true;

    public async Task ConnectAsync(string host, int port, string password, CancellationToken ct = default)
    {
        Disconnect();
        // SendTimeout: when the board stops reading (Wi-Fi outage) a blocking Write must fail
        // instead of holding the send lock for ever, so keepalive and reconnect can run.
        var tcp = new TcpClient { NoDelay = true, SendTimeout = 3000 };
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(5000);
            await tcp.ConnectAsync(host, port, cts.Token);
        }
        _tcp = tcp;
        _stream = tcp.GetStream();
        _cts = new CancellationTokenSource();
        var hello = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = hello;
        _ = Task.Run(() => ReadLoop(_cts.Token));
        string reply;
        try
        {
            SendLine($"AUTH {password}");
            reply = await hello.Task.WaitAsync(TimeSpan.FromSeconds(8));  // board may wait up to 5 s to replace a stale client
        }
        catch
        {
            Disconnect();  // never leave an open but unauthenticated socket that looks "connected"
            throw;
        }
        if (reply != "OK")
        {
            Disconnect();
            throw new InvalidOperationException($"HID auth failed: {reply}");
        }
        _ = Task.Run(() => KeepAlive(_cts.Token));
    }

    public void Disconnect()
    {
        _cts?.Cancel();
        try { _tcp?.Close(); } catch { }
        _tcp = null;
        _stream = null;
        CancelMarks();
        _pending?.TrySetCanceled();
        _keys.Clear();
        _mods = 0;
        _absButtons = 0;
        ResetLiveMotion();
    }

    public void Dispose() => Disconnect();

    private async Task ReadLoop(CancellationToken ct)
    {
        var buf = new byte[1024];
        var line = new StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested && _stream != null)
            {
                int n = await _stream.ReadAsync(buf, ct);
                if (n <= 0) break;
                foreach (char c in Encoding.UTF8.GetString(buf, 0, n))
                {
                    if (c == '\r') continue;
                    if (c != '\n') { line.Append(c); continue; }
                    HandleLine(line.ToString());
                    line.Clear();
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Log?.Invoke($"HID connection lost: {e.Message}"); }
        if (!ct.IsCancellationRequested) Log?.Invoke("HID connection closed by the board");
        CancelMarks();
    }

    private void CancelMarks()
    {
        List<TaskCompletionSource> all;
        lock (_markLock) { all = _marks.ToList(); _marks.Clear(); }
        foreach (var m in all) m.TrySetCanceled();
    }

    private void HandleLine(string line)
    {
        if (line.StartsWith("M "))
        {
            TaskCompletionSource? done = null;
            lock (_markLock) if (_marks.Count > 0) done = _marks.Dequeue();
            done?.TrySetResult();
            return;
        }
        if (line.StartsWith("ERR")) Log?.Invoke($"HID: {line}");
        if (line == "OK" || line == "PONG" || line.StartsWith("{") || line.StartsWith("ERR auth") || line.StartsWith("ERR busy"))
            Interlocked.Exchange(ref _pending, null)?.TrySetResult(line);
    }

    private async Task KeepAlive(CancellationToken ct)
    {
        // Any line counts as activity: keeps a long press alive past the board's 15 s
        // hold timeout, and detects a dead link.
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(5000, ct).ContinueWith(_ => { });
            if (ct.IsCancellationRequested) break;
            try { SendLine("P"); } catch { break; }
        }
    }

    // A gesture is sent in ONE write. Line by line, the board read each line in its main loop,
    // which is busy with the mirroring traffic: lines arrived late, the delays between reports
    // stretched, and iOS saw a different gesture. Measured on the iPhone, the same 7 x 40 ms
    // wheel run scrolled 82-104 px sent line by line and 235-277 px sent in one batch (the
    // board then times every report itself).
    [ThreadStatic] private static StringBuilder? t_batch;
    [ThreadStatic] private static List<TaskCompletionSource>? t_batchMarks;

    private Task Batch(Action build, bool sync = true)
    {
        var outer = t_batch;
        var outerMarks = t_batchMarks;
        var mine = new StringBuilder();
        var mineMarks = new List<TaskCompletionSource>();
        t_batch = mine;
        t_batchMarks = mineMarks;
        Task done = Task.CompletedTask;
        try
        {
            build();
            if (sync) done = SyncAsync();
        }
        finally
        {
            t_batch = outer;
            t_batchMarks = outerMarks;
            if (outer != null) { outer.Append(mine); outerMarks!.AddRange(mineMarks); }  // nested: the outer batch sends it
            else if (mine.Length > 0) WriteRaw(mine.ToString(), mineMarks);
        }
        return done;
    }

    private void SendLine(string line)
    {
        if (t_batch is { } b) { b.Append(line).Append('\n'); return; }
        WriteRaw(line + "\n");
    }

    private void WriteRaw(string text, List<TaskCompletionSource>? marks = null)
    {
        var s = _stream ?? throw new InvalidOperationException("HID not connected");
        var data = Encoding.ASCII.GetBytes(text);
        try
        {
            lock (_sendLock)
            {
                if (marks is { Count: > 0 })
                    lock (_markLock) foreach (var m in marks) _marks.Enqueue(m);
                s.Write(data, 0, data.Length);
            }
        }
        catch (IOException e)
        {
            Log?.Invoke($"HID send failed, dropping the connection: {e.Message}");
            Disconnect();
            throw;
        }
    }

    // ---- primitives ----
    public void Report(byte id, ReadOnlySpan<byte> data) => SendLine($"R {id} {Convert.ToHexString(data)}");

    public void Delay(int ms)
    {
        while (ms > 0)
        {
            int step = Math.Min(ms, 10000);
            SendLine($"D {step}");
            ms -= step;
        }
    }

    /// <summary>Completes when the board has executed everything sent so far.</summary>
    public Task SyncAsync(int timeoutMs = 30000)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (t_batch is { } b) { b.Append("M\n"); t_batchMarks!.Add(tcs); }
        else WriteRaw("M\n", new List<TaskCompletionSource> { tcs });
        return tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    public void ReleaseAll()
    {
        _keys.Clear();
        _mods = 0;
        _absButtons = 0;
        ResetLiveMotion();
        if (Connected) SendLine("X");
    }

    private void ResetLiveMotion()
    {
        lock (_liveLock)
        {
            _pressSession++;
            _buttonPending = false;
            _pendingButton = 0;
            _liveHoldEngaged = false;
            _movedPastThreshold = false;
            _holdTimer?.Dispose();
            _holdTimer = null;
            _boardBusyUntil = 0;
            _wheelBusyUntil = 0;
            _pointerReadyAt = 0;
            _glideDurationMs = 0;
        }
    }

    // ---- reports ----
    private void SendKeyboard() => SendKeyboard(_mods, _keys);

    private void SendKeyboard(byte mods, IReadOnlyList<byte> keys)
    {
        Span<byte> r = stackalloc byte[8];
        r[0] = mods;
        for (int i = 0; i < Math.Min(6, keys.Count); i++) r[2 + i] = keys[i];
        Report(RidKeyboard, r);
    }

    private void SendAbs()
    {
        Span<byte> r = stackalloc byte[5];
        r[0] = _absButtons;
        r[1] = (byte)_absX; r[2] = (byte)(_absX >> 8);
        r[3] = (byte)_absY; r[4] = (byte)(_absY >> 8);
        Report(RidAbs, r);
    }

    // Measured on the iPhone over USB with board-timed runs (2026-12-12): iOS ignores a lone wheel
    // report of any value (+1, +3, +8: 0 px); scrolling starts from the 3rd report of a run.
    // Runs of 5 reports 60 ms apart scrolled 92-95 px in both directions (about 1.6 rows), the
    // same with or without a pointer report first. 7 x 40 ms scrolls ~235-277 px (iOS speeds up
    // closer notches). 60 ms is also the skill's spacing for "cek". Runs in quick succession are
    // accelerated by iOS itself, like a mouse on the phone.
    public const int NotchesPerClick = 5;
    public const int WheelNotchMs = 60;
    private const int MaxWheelBacklogMs = 480;   // queued wheel work on the board at most (8 notches)
    private long _wheelBusyUntil;                // Environment.TickCount64 when the queued run ends

    /// <summary>Live wheel from the mirror view: every mouse click becomes a run of
    /// <see cref="NotchesPerClick"/> notches timed by the board (as the skill's "kaydir"); the
    /// pointer goes first, only if it moved, with 60 ms for iOS to glide it there. Fast spins
    /// make one continuous run, capped so scrolling stops soon after the wheel stops.</summary>
    public void WheelPaced(double fx, double fy, int clicks)
    {
        if (clicks == 0) return;
        long now = Environment.TickCount64;
        long busy = Math.Max(_wheelBusyUntil, _boardBusyUntil);
        long backlog = Math.Max(0, busy - now);
        int x = ToAbs(fx), y = ToAbs(fy);
        bool moved = x != _absX || y != _absY;
        int extraMs = moved ? 60 : 0;
        int want = Math.Abs(clicks) * NotchesPerClick;
        int room = (int)((MaxWheelBacklogMs - backlog) / WheelNotchMs);
        int n = Math.Clamp(want, 0, Math.Max(0, room));
        int step = clicks > 0 ? 1 : -1;            // +1 scrolls content down on iOS (natural scrolling)
        Batch(() =>
        {
            if (moved)
            {
                _absX = x; _absY = y;
                SendAbs();
                Delay(60);                          // iOS glides the pointer there first
            }
            for (int i = 0; i < n; i++) { Wheel(step); Delay(WheelNotchMs); }
        }, sync: false);
        _wheelBusyUntil = Math.Max(now, busy) + extraMs + n * WheelNotchMs;
        _boardBusyUntil = _wheelBusyUntil;
        if (moved) SetPointerSettled(fx, fy, _boardBusyUntil);
    }

    /// <summary>Pointer to (fx, fy), a short settle, then a run of wheel notches, all in one
    /// write so the board times it (scroll capture). Measured on two iPhones: 13 notches
    /// 40 ms apart move one page of a list with about one row of overlap, both ways.</summary>
    public Task WheelRunAsync(double fx, double fy, int direction, int notches, int gapMs = 40) => Batch(() =>
    {
        _absX = ToAbs(fx); _absY = ToAbs(fy);
        SendAbs();
        Delay(50);
        int step = direction > 0 ? 1 : -1;
        for (int i = 0; i < notches; i++) { Wheel(step); Delay(gapMs); }
    }, sync: false);

    public void Wheel(int notches)
    {
        Span<byte> r = stackalloc byte[6];
        r[5] = (byte)(sbyte)Math.Clamp(notches, -127, 127);
        Report(RidMouse, r);
    }

    public void Consumer(ushort usage)
    {
        Span<byte> r = stackalloc byte[2];
        r[0] = (byte)usage; r[1] = (byte)(usage >> 8);
        Report(RidConsumer, r);
    }

    public static int ToAbs(double fraction) => (int)Math.Round(Math.Clamp(fraction, 0, 1) * AbsMax);

    // ---- live input (from the mirror view) ----
    private (double x, double y) EstimatedIosPointer(long atMs)
    {
        double tx = (double)_absX / AbsMax, ty = (double)_absY / AbsMax;
        if (atMs >= _pointerReadyAt || _glideDurationMs <= 0) return (tx, ty);
        double done = Math.Clamp((double)(atMs - _glideStartMs) / _glideDurationMs, 0.0, 1.0);
        return (_glideStartX + (tx - _glideStartX) * done, _glideStartY + (ty - _glideStartY) * done);
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    private int UpdateGlideTarget(double fx, double fy, long startMs)
    {
        var (ex, ey) = EstimatedIosPointer(startMs);
        double dist = Hypot(fx - ex, fy - ey);
        int dur = dist < 0.02 ? 0 : Math.Clamp((int)Math.Round(30 + dist * 110), 25, 135);
        _glideStartX = ex;
        _glideStartY = ey;
        _glideStartMs = startMs;
        _glideDurationMs = dur;
        _pointerReadyAt = startMs + dur;
        return dur;
    }

    private void SetPointerSettled(double fx, double fy, long atMs)
    {
        _glideStartX = fx;
        _glideStartY = fy;
        _glideDurationMs = 0;
        _pointerReadyAt = atMs;
    }

    public void PointerTo(double fx, double fy)
    {
        lock (_liveLock)
        {
            if (_buttonPending || _absButtons != 0) return;
            long now = Environment.TickCount64;
            UpdateGlideTarget(fx, fy, Math.Max(now, _boardBusyUntil));
            _absX = ToAbs(fx);
            _absY = ToAbs(fy);
            SendAbs();
        }
    }

    public void LivePress(byte button, double fx, double fy)
    {
        lock (_liveLock)
        {
            long now = Environment.TickCount64;
            long boardNow = Math.Max(now, _boardBusyUntil);
            int settleMs = _absButtons == 0 ? UpdateGlideTarget(fx, fy, boardNow) : 0;
            int x = ToAbs(fx), y = ToAbs(fy);
            if (x != _absX || y != _absY)
            {
                _absX = x;
                _absY = y;
                SendAbs();
            }

            _pressSession++;
            int session = _pressSession;
            _pendingButton = button;
            _buttonPending = true;
            _liveHoldEngaged = false;
            _movedPastThreshold = false;
            _downFx = _lastDragFx = fx;
            _downFy = _lastDragFy = fy;
            _downMs = _lastDragMoveMs = now;
            _pressReadyAt = Math.Max(boardNow + settleMs, _pointerReadyAt);

            _holdTimer?.Dispose();
            _holdTimer = new System.Threading.Timer(OnHoldTimer, session, HoldEngageMs, System.Threading.Timeout.Infinite);
        }
    }

    private void OnHoldTimer(object? state)
    {
        int session = (int)state!;
        lock (_liveLock)
        {
            if (session != _pressSession || !_buttonPending || _liveHoldEngaged || _movedPastThreshold)
                return;
            _liveHoldEngaged = true;
            _holdTimer?.Dispose();
            _holdTimer = null;
            if (!Connected || _stream == null) return;

            long now = Environment.TickCount64;
            long boardNow = Math.Max(now, _boardBusyUntil);
            int remSettle = (int)Math.Clamp(_pressReadyAt - boardNow, 0, 150);
            _absX = ToAbs(_downFx);
            _absY = ToAbs(_downFy);
            _absButtons |= _pendingButton;
            Batch(() =>
            {
                if (remSettle > 0) Delay(remSettle);
                SendAbs();
            }, sync: false);
            _boardBusyUntil = boardNow + remSettle;
            SetPointerSettled(_downFx, _downFy, _boardBusyUntil);
        }
    }

    public void LiveDrag(double fx, double fy, bool outside)
    {
        lock (_liveLock)
        {
            if (!_buttonPending) return;
            long now = Environment.TickCount64;

            if (_liveHoldEngaged)
            {
                if (!_movedPastThreshold && Hypot(fx - _downFx, fy - _downFy) >= DragEngageDist)
                    _movedPastThreshold = true;
                double step = Hypot(fx - _lastDragFx, fy - _lastDragFy);
                if (step < (outside ? 0.008 : 0.002)) return;
                _lastDragFx = fx;
                _lastDragFy = fy;
                _lastDragMoveMs = now;
                _absX = ToAbs(fx);
                _absY = ToAbs(fy);
                SendAbs();
                SetPointerSettled(fx, fy, Math.Max(now, _boardBusyUntil));
                return;
            }

            if (!_movedPastThreshold)
            {
                if (Hypot(fx - _downFx, fy - _downFy) < DragEngageDist) return;
                _movedPastThreshold = true;
                _holdTimer?.Dispose();
                _holdTimer = null;
            }

            if (Hypot(fx - _lastDragFx, fy - _lastDragFy) >= 0.004)
            {
                _lastDragFx = fx;
                _lastDragFy = fy;
                _lastDragMoveMs = now;
            }
        }
    }

    /// <summary>A vertical drag that was stopped before release and did not start at a screen edge
    /// is handed back as a scroll request instead of being replayed: iOS scrolls a pointer drag
    /// by its speed, not 1:1 (measured 13.12.2026: content moved 2.4-3.2x the drag and kept going
    /// ~2.5 s after release), so the caller scrolls by the drag distance with measured wheel runs.
    /// Nothing has been sent to the board for such a press (presses are deferred).</summary>
    public bool TakeVerticalDrag(double fx, double fy, out double startFx, out double startFy)
    {
        lock (_liveLock)
        {
            startFx = _downFx; startFy = _downFy;
            if (!_buttonPending || _liveHoldEngaged || !_movedPastThreshold) return false;
            long pauseMs = Environment.TickCount64 - _lastDragMoveMs;
            double dx = fx - _downFx, dy = fy - _downFy;
            bool vertical = Math.Abs(dy) >= 0.04 && Math.Abs(dy) > 1.5 * Math.Abs(dx);
            bool fromEdge = _downFy < 0.08 || _downFy > 0.92;      // system gestures stay real drags
            if (pauseMs <= FlingPauseMs || !vertical || fromEdge) return false;
            _pressSession++;
            _holdTimer?.Dispose();
            _holdTimer = null;
            _buttonPending = false;
            _pendingButton = 0;
            _liveHoldEngaged = false;
            _movedPastThreshold = false;
            return true;
        }
    }

    public string LiveRelease(byte button, double fx, double fy, bool outside)
    {
        lock (_liveLock)
        {
            long now = Environment.TickCount64;
            long boardNow = Math.Max(now, _boardBusyUntil);
            _pressSession++;
            _holdTimer?.Dispose();
            _holdTimer = null;

            byte pending = _pendingButton;
            bool wasPending = _buttonPending;
            bool wasHold = _liveHoldEngaged;
            bool wasMoved = _movedPastThreshold;
            _buttonPending = false;
            _pendingButton = 0;
            _liveHoldEngaged = false;
            _movedPastThreshold = false;

            if (!wasPending) return "idle";

            if (wasHold)
            {
                _absButtons &= (byte)~button;
                double settleX = wasMoved ? fx : _downFx;
                double settleY = wasMoved ? fy : _downFy;
                _absX = ToAbs(settleX);
                _absY = ToAbs(settleY);
                SendAbs();
                SetPointerSettled(settleX, settleY, boardNow);
                return wasMoved ? "hold-drag" : "long-press";
            }

            int remSettle = (int)Math.Clamp(_pressReadyAt - boardNow, 0, 150);
            byte downButtons = (byte)(_absButtons | pending);
            byte upButtons = (byte)(downButtons & ~button);

            if (!wasMoved)
            {
                Batch(() =>
                {
                    if (remSettle > 0) Delay(remSettle);
                    _absX = ToAbs(_downFx);
                    _absY = ToAbs(_downFy);
                    _absButtons = downButtons;
                    SendAbs();
                    Delay(TapMinHoldMs);
                    _absButtons = upButtons;
                    SendAbs();
                }, sync: false);
                _boardBusyUntil = boardNow + remSettle + TapMinHoldMs;
                SetPointerSettled(_downFx, _downFy, _boardBusyUntil);
                return "tap";
            }

            double endFx = Math.Clamp(fx, 0.012, 0.988);
            double endFy = Math.Clamp(fy, 0.012, 0.988);
            double dx = endFx - _downFx, dy = endFy - _downFy;
            double dist = Hypot(dx, dy);
            long pauseMs = now - _lastDragMoveMs;
            // Swipe only when the button was released while the mouse was still moving: then the
            // phone gets the velocity and scrolls on (fling). Stopped first, then released = drag:
            // the content must stop where the pointer stopped (user, 13.12.2026: "okun bittiği yere
            // gelmiyor, ileri gidiyor" - with the old 500 ms rule almost every drag was a fling).
            bool isSwipe = pauseMs <= FlingPauseMs;

            int steps = isSwipe ? 12 : 18;
            int stepDelayMs = isSwipe ? 14 : 16;
            int tailDelayMs = isSwipe ? 7 : DragRestMs;   // drag: rest before lifting, no momentum
            int addedMs = remSettle + 20 + (steps - 1) * stepDelayMs + tailDelayMs;

            Batch(() =>
            {
                if (remSettle > 0) Delay(remSettle);
                _absX = ToAbs(_downFx);
                _absY = ToAbs(_downFy);
                _absButtons = downButtons;
                SendAbs();
                Delay(20);
                for (int i = 1; i <= steps; i++)
                {
                    double u = (double)i / steps;
                    // swipe: speeds up towards the release; drag: slows down to a stop (ease-out)
                    double ease = isSwipe ? 0.35 * u + 0.65 * u * u : 1 - (1 - u) * (1 - u);
                    _absX = ToAbs(_downFx + dx * ease);
                    _absY = ToAbs(_downFy + dy * ease);
                    SendAbs();
                    Delay(i < steps ? stepDelayMs : tailDelayMs);
                }
                _absButtons = upButtons;
                SendAbs();
            }, sync: false);

            _boardBusyUntil = boardNow + addedMs;
            SetPointerSettled(endFx, endFy, _boardBusyUntil);
            _ = outside;
            return isSwipe ? $"swipe d={dist:F2}" : $"drag d={dist:F2}";
        }
    }

    public void ButtonDown(byte button) { _absButtons |= button; SendAbs(); }
    public void ButtonUp(byte button) { _absButtons &= (byte)~button; SendAbs(); }

    public void KeyDown(byte usage)
    {
        if (HidUsage.IsModifier(usage)) _mods |= HidUsage.ModifierBit(usage);
        else if (usage <= HidUsage.MaxKeyUsage && !_keys.Contains(usage) && _keys.Count < 6) _keys.Add(usage);
        else return;
        SendKeyboard();
    }

    public void KeyUp(byte usage)
    {
        if (HidUsage.IsModifier(usage)) _mods &= (byte)~HidUsage.ModifierBit(usage);
        else if (!_keys.Remove(usage)) return;
        SendKeyboard();
    }

    // ---- gestures (timings measured on an iPhone over BLE; all end with a sync) ----
    public async Task TapAsync(double fx, double fy, int holdMs = 60, int settleMs = 150)
    {
        await Batch(() =>
        {
            _absX = ToAbs(fx); _absY = ToAbs(fy);
            _absButtons = 0; SendAbs();
            Delay(settleMs);  // iOS glides the pointer; an early click lands on the way
            _absButtons = BtnLeft; SendAbs();
            Delay(holdMs);
            _absButtons = 0; SendAbs();
        });
        SetPointerSettled(fx, fy, Environment.TickCount64);
    }

    public async Task ScrollAsync(double fx, double fy, int notches)
    {
        await Batch(() =>
        {
            _absX = ToAbs(fx); _absY = ToAbs(fy);
            SendAbs();
            Delay(60);
            int step = notches > 0 ? 1 : -1;  // +1 scrolls content down on iOS (natural scrolling)
            for (int i = 0; i < Math.Abs(notches); i++) { Wheel(step); Delay(40); }
        });
        SetPointerSettled(fx, fy, Environment.TickCount64);
    }

    /// <summary>Pressed drag. Note: over BLE a drag did not scroll pages on the iPhone; use the wheel.</summary>
    /// <param name="fling">Swipe instead of drag: the pointer speeds up towards the end and the
    /// button is released while it is still moving, so the phone sees the gesture's velocity
    /// (page swipes, momentum scrolling). Without it the pointer rests 60 ms before release.</param>
    public async Task DragAsync(double fx1, double fy1, double fx2, double fy2, int durationMs = 400, bool fling = false)
    {
        await Batch(() =>
        {
            int steps = Math.Clamp(durationMs / 15, 8, 120);
            int stepMs = Math.Max(1, durationMs / steps);
            _absX = ToAbs(fx1); _absY = ToAbs(fy1);
            _absButtons = 0; SendAbs();
            Delay(150);
            _absButtons = BtnLeft; SendAbs();
            Delay(fling ? 20 : 60);
            for (int i = 1; i <= steps; i++)
            {
                double u = (double)i / steps;
                double t = fling ? (0.35 * u + 0.65 * u * u) : u;  // fast pan engagement, faster at release
                _absX = ToAbs(fx1 + (fx2 - fx1) * t);
                _absY = ToAbs(fy1 + (fy2 - fy1) * t);
                SendAbs();
                Delay(fling && i == steps ? Math.Min(8, stepMs) : stepMs);
            }
            if (!fling) Delay(60);
            _absButtons = 0; SendAbs();
        });
        SetPointerSettled(fx2, fy2, Environment.TickCount64);
    }

    public Task KeyComboAsync(string combo, int holdMs = 50)
    {
        var (mods, usage) = HidUsage.ParseCombo(combo);   // parse errors are thrown before anything is sent
        return Batch(() =>
        {
            SendKeyboard(mods, new[] { usage });
            Delay(holdMs);
            SendKeyboard();  // back to the live state
        });
    }

    public Task ConsumerPressAsync(ushort usage, int holdMs = 50) => Batch(() =>
    {
        Consumer(usage);
        Delay(holdMs);
        Consumer(0);
    });

    /// <summary>Types text; returns the characters that have no key in the layout.</summary>
    public async Task<string> TypeAsync(string text, string layout, int pressMs = 30, int gapMs = 30)
    {
        var skipped = new StringBuilder();
        // one write per 20 characters: the board's queue holds them all, keystroke timing is its own
        var chars = text.Replace("\r\n", "\n").ToCharArray();
        for (int i = 0; i < chars.Length; i += 20)
        {
            int start = i;
            await Batch(() =>
            {
                for (int j = start; j < Math.Min(chars.Length, start + 20); j++)
                {
                    if (HidUsage.FromChar(chars[j], layout) is not { } k) { skipped.Append(chars[j]); continue; }
                    SendKeyboard(k.mods, new[] { k.usage });
                    Delay(pressMs);
                    SendKeyboard(0, Array.Empty<byte>());
                    Delay(gapMs);
                }
            }, sync: false);
        }
        await SyncAsync(120000);
        return skipped.ToString();
    }
}
