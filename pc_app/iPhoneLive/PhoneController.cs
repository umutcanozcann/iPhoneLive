using System.Drawing.Imaging;
using System.Security.Cryptography;

namespace IPhoneLive;

/// <summary>The app core shared by the UI and the local API: board, HID, bridge, uxplay,
/// mirror frames and the action log. Every input sent to the phone goes through here and
/// is logged with its source ("user" from the UI, "api" from automation).</summary>
internal sealed class PhoneController : IDisposable
{
    public AppSettings Settings { get; }
    public BoardApi Board { get; } = new();
    public HidClient Hid { get; } = new();
    public TapBridge Bridge { get; } = new();
    public UxPlayHost UxPlay { get; } = new();
    public ActionLog Log { get; }
    public MirrorView? View { get; set; }

    public event Action<string>? Message;
    private readonly SemaphoreSlim _gesture = new(1, 1);  // one gesture at a time

    public PhoneController(AppSettings settings)
    {
        Settings = settings;
        Log = new ActionLog(settings.ResolvedSessionRoot);
        Hid.Log += m => Message?.Invoke(m);
        Bridge.Log += m => Message?.Invoke(m);
        UxPlay.Log += m => Message?.Invoke(m);
        // The device that connects to uxplay identifies itself; record it in the session log.
        UxPlay.ClientAddress += addr => Log.Write("app", "mirror-client", $"remote {addr}");
        UxPlay.DeviceConnected += (name, model, id) =>
        {
            Log.Write("app", "mirror-device", $"name=\"{name}\" model={model} deviceID={id}");
            WriteMirrorDevice(name, model, id);
        };
        ApplySettings();
    }

    /// <summary>The device currently mirroring (the one plugged into the board), for other tools:
    /// %LOCALAPPDATA%\iPhoneLive\mirror_device.json. The ios-ekran-hid-inceleme skill (ESP mode)
    /// checks it against its list of devices that must never receive input.</summary>
    public static string MirrorDeviceFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPhoneLive", "mirror_device.json");

    private static void WriteMirrorDevice(string name, string model, string id)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MirrorDeviceFile)!);
            File.WriteAllText(MirrorDeviceFile, System.Text.Json.JsonSerializer.Serialize(new
            {
                name,
                model,
                deviceID = id,
                utc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            }));
        }
        catch
        {
            // informational file only
        }
    }

    public void ApplySettings()
    {
        Board.Host = Settings.BoardHost;
        Board.Password = Settings.Password;
    }

    public async Task ConnectHidAsync()
    {
        await Hid.ConnectAsync(Settings.BoardHost, Settings.HidPort, Settings.Password);
        Log.Write("app", "hid-connect", $"{Settings.BoardHost}:{Settings.HidPort}");
    }

    private void RequireHid()
    {
        if (!Hid.Connected) throw new InvalidOperationException("HID is not connected");
    }

    // ---- live input from the mirror view (hover moves are not logged) ----
    public void LivePointer(double fx, double fy) { if (Hid.Connected) Hid.PointerTo(fx, fy); }

    public void LiveButton(byte button, bool down, double fx, double fy)
    {
        if (!Hid.Connected) return;
        Hid.PointerTo(fx, fy);
        if (down) Hid.ButtonDown(button); else Hid.ButtonUp(button);
        Log.Write("user", down ? "button-down" : "button-up", $"btn={button} x={fx:F4} y={fy:F4}");
    }

    public void LiveWheel(int notches, double fx, double fy)
    {
        if (!Hid.Connected) return;
        Hid.PointerTo(fx, fy);
        Hid.Wheel(notches);
        Log.Write("user", "wheel", $"n={notches} x={fx:F4} y={fy:F4}");
    }

    public void LiveKey(byte usage, bool down)
    {
        if (!Hid.Connected) return;
        if (down) Hid.KeyDown(usage); else Hid.KeyUp(usage);
        Log.Write("user", down ? "key-down" : "key-up", $"usage=0x{usage:X2}");
    }

    public void ReleaseAll(string source)
    {
        if (!Hid.Connected) return;
        Hid.ReleaseAll();
        Log.Write(source, "release-all", "");
    }

    // ---- gestures (UI buttons and the API) ----
    private async Task<int> Gesture(string source, string action, string parameters, Func<Task> run)
    {
        RequireHid();
        await _gesture.WaitAsync();
        try
        {
            int seq = Log.Write(source, action, parameters);
            await run();
            return seq;
        }
        finally
        {
            _gesture.Release();
        }
    }

    public Task<int> TapAsync(string src, double fx, double fy) =>
        Gesture(src, "tap", $"x={fx:F4} y={fy:F4}", () => Hid.TapAsync(fx, fy));

    public Task<int> LongPressAsync(string src, double fx, double fy, int ms) =>
        Gesture(src, "long-press", $"x={fx:F4} y={fy:F4} ms={ms}", () => Hid.TapAsync(fx, fy, holdMs: ms));

    public Task<int> ScrollAsync(string src, double fx, double fy, int notches) =>
        Gesture(src, "scroll", $"x={fx:F4} y={fy:F4} n={notches}", () => Hid.ScrollAsync(fx, fy, notches));

    public Task<int> DragAsync(string src, double x1, double y1, double x2, double y2, int ms) =>
        Gesture(src, "drag", $"({x1:F4},{y1:F4})->({x2:F4},{y2:F4}) ms={ms}", () => Hid.DragAsync(x1, y1, x2, y2, ms));

    public Task<int> KeyAsync(string src, string combo) =>
        Gesture(src, "key", combo, () => Hid.KeyComboAsync(combo));

    public async Task<(int seq, string skipped)> TypeAsync(string src, string text, string layout)
    {
        string skipped = "";
        int seq = await Gesture(src, "type", $"layout={layout} text={text}", async () => skipped = await Hid.TypeAsync(text, layout));
        if (skipped.Length > 0) Log.Write(src, "type-skipped", skipped);
        return (seq, skipped);
    }

    /// <summary>Home: consumer usage AC Home (0x0223). Not yet verified on an iPhone over USB.</summary>
    public Task<int> HomeAsync(string src) =>
        Gesture(src, "home", "consumer 0x0223", () => Hid.ConsumerPressAsync(0x0223));

    public int Note(string src, string text) => Log.Write(src, "note", text);

    // ---- screen ----
    public (string path, string sha)? Screenshot(string src, string label = "")
    {
        using var frame = View?.CopyFrame();
        return frame == null ? null : Log.SaveScreen(frame, src, label);
    }

    /// <summary>Current frame as PNG bytes (not saved), with its SHA-256.</summary>
    public (byte[] png, string sha, int w, int h)? ScreenPng()
    {
        using var frame = View?.CopyFrame();
        if (frame == null) return null;
        using var ms = new MemoryStream();
        frame.Save(ms, ImageFormat.Png);
        var png = ms.ToArray();
        return (png, Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant(), frame.Width, frame.Height);
    }

    public void Dispose()
    {
        try { ReleaseAll("app"); } catch { }
        Hid.Dispose();
        Bridge.Dispose();
        UxPlay.Dispose();
    }
}
