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
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _marks = new();
    private int _nextMark;
    private TaskCompletionSource<string>? _pending;  // reply to X / I / P
    private CancellationTokenSource? _cts;

    // live state (what the host currently sees)
    private byte _mods;
    private readonly List<byte> _keys = new();
    private byte _absButtons;
    private int _absX = AbsMax / 2, _absY = AbsMax / 2;

    public event Action<string>? Log;
    public bool Connected => _tcp?.Connected == true;

    public async Task ConnectAsync(string host, int port, string password, CancellationToken ct = default)
    {
        Disconnect();
        var tcp = new TcpClient { NoDelay = true };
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
        SendLine($"AUTH {password}");
        var reply = await hello.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
        foreach (var m in _marks.Values) m.TrySetCanceled();
        _marks.Clear();
        _pending?.TrySetCanceled();
        _keys.Clear();
        _mods = 0;
        _absButtons = 0;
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
        foreach (var m in _marks.Values) m.TrySetCanceled();
    }

    private void HandleLine(string line)
    {
        if (line.StartsWith("M ") && int.TryParse(line.AsSpan(2), out int mark))
        {
            foreach (var key in _marks.Keys.Where(k => k <= mark).ToList())
                if (_marks.TryRemove(key, out var tcs)) tcs.TrySetResult();
            return;
        }
        if (line.StartsWith("ERR")) Log?.Invoke($"HID: {line}");
        if (line == "OK" || line == "PONG" || line.StartsWith("{") || line.StartsWith("ERR auth"))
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

    private void SendLine(string line)
    {
        var s = _stream ?? throw new InvalidOperationException("HID not connected");
        var data = Encoding.ASCII.GetBytes(line + "\n");
        lock (_sendLock) s.Write(data, 0, data.Length);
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
        int id = Interlocked.Increment(ref _nextMark);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _marks[id] = tcs;
        SendLine("M");
        return tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    public void ReleaseAll()
    {
        _keys.Clear();
        _mods = 0;
        _absButtons = 0;
        if (Connected) SendLine("X");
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
    public void PointerTo(double fx, double fy)
    {
        _absX = ToAbs(fx);
        _absY = ToAbs(fy);
        SendAbs();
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
    public Task TapAsync(double fx, double fy, int holdMs = 60, int settleMs = 150)
    {
        _absX = ToAbs(fx); _absY = ToAbs(fy);
        _absButtons = 0; SendAbs();
        Delay(settleMs);  // iOS glides the pointer; an early click lands on the way
        _absButtons = BtnLeft; SendAbs();
        Delay(holdMs);
        _absButtons = 0; SendAbs();
        return SyncAsync();
    }

    public Task ScrollAsync(double fx, double fy, int notches)
    {
        _absX = ToAbs(fx); _absY = ToAbs(fy);
        SendAbs();
        Delay(60);
        int step = notches > 0 ? 1 : -1;  // +1 scrolls content down on iOS (natural scrolling)
        for (int i = 0; i < Math.Abs(notches); i++) { Wheel(step); Delay(40); }
        return SyncAsync();
    }

    /// <summary>Pressed drag. Note: over BLE a drag did not scroll pages on the iPhone; use the wheel.</summary>
    public Task DragAsync(double fx1, double fy1, double fx2, double fy2, int durationMs = 400)
    {
        int steps = Math.Clamp(durationMs / 15, 8, 120);
        _absX = ToAbs(fx1); _absY = ToAbs(fy1);
        _absButtons = 0; SendAbs();
        Delay(150);
        _absButtons = BtnLeft; SendAbs();
        Delay(60);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            _absX = ToAbs(fx1 + (fx2 - fx1) * t);
            _absY = ToAbs(fy1 + (fy2 - fy1) * t);
            SendAbs();
            Delay(Math.Max(1, durationMs / steps));
        }
        Delay(60);
        _absButtons = 0; SendAbs();
        return SyncAsync();
    }

    public Task KeyComboAsync(string combo, int holdMs = 50)
    {
        var (mods, usage) = HidUsage.ParseCombo(combo);
        SendKeyboard(mods, new[] { usage });
        Delay(holdMs);
        SendKeyboard();  // back to the live state
        return SyncAsync();
    }

    public Task ConsumerPressAsync(ushort usage, int holdMs = 50)
    {
        Consumer(usage);
        Delay(holdMs);
        Consumer(0);
        return SyncAsync();
    }

    /// <summary>Types text; returns the characters that have no key in the layout.</summary>
    public async Task<string> TypeAsync(string text, string layout, int pressMs = 30, int gapMs = 30)
    {
        var skipped = new StringBuilder();
        foreach (char c in text.Replace("\r\n", "\n"))
        {
            if (HidUsage.FromChar(c, layout) is not { } k) { skipped.Append(c); continue; }
            SendKeyboard(k.mods, new[] { k.usage });
            Delay(pressMs);
            SendKeyboard(0, Array.Empty<byte>());
            Delay(gapMs);
        }
        await SyncAsync(120000);
        return skipped.ToString();
    }
}
