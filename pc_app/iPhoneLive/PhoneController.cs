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
    public UsbDrive Usb { get; }
    public MirrorView? View { get; set; }

    public event Action<string>? Message;
    private readonly SemaphoreSlim _gesture = new(1, 1);  // one gesture at a time
    // uxplay lines about the AirPlay session itself (connect, feedback gaps, lost connection)
    private static readonly System.Text.RegularExpressions.Regex UxPlayLinkLine = new(
        @"ERROR|feedback|lost connection|Removing connection|Connection closed|Accepted|connection request|mirror",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public PhoneController(AppSettings settings)
    {
        Settings = settings;
        Log = new ActionLog(settings.ResolvedSessionRoot);
        Usb = new UsbDrive(Log.Folder);
        Usb.Log += m => Message?.Invoke(m);
        Usb.FileExtracted += (e, sha, dest, system) =>
        {
            // Times as the phone recorded them: local time, its UTC offset (exFAT) and UTC.
            string when = e.Modified is not { } m ? ""
                : e.UtcOffset is { } o
                    ? $" modified_local={m:yyyy-MM-dd HH:mm:ss.ff} utc_offset={(o < TimeSpan.Zero ? "-" : "+")}{o:hh\\:mm} modified_utc={e.ModifiedUtc:yyyy-MM-ddTHH:mm:ss.ffZ}"
                    : $" modified={m:yyyy-MM-dd HH:mm:ss} (time zone not recorded)";
            // OS metadata (Spotlight index, "._" files) is kept and logged too, under its own action.
            Log.Write("app", system ? "usb-system-file" : "usb-file", $"\"{e.Path}\" size={e.Size}{when}", dest, sha);
            if (!system) Message?.Invoke($"Received from the phone: {Path.GetFileName(dest)} ({e.Size / 1048576.0:F1} MB) -> {dest}");
        };
        // Link problems also go to the session log: until now they were only on screen, and a
        // drop of mirroring or HID could not be reconstructed afterwards.
        Hid.Log += m => { Message?.Invoke(m); Log.Write("app", "hid-event", m); };
        Bridge.Log += m => { Message?.Invoke(m); Log.Write("app", "bridge-event", m); };
        UxPlay.Log += m =>
        {
            Message?.Invoke(m);
            if (UxPlayLinkLine.IsMatch(m)) Log.Write("app", "uxplay-event", m);
        };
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
    /// %USERPROFILE%\iPhoneLive\mirror_device.json. The ios-ekran-hid-inceleme skill (ESP mode)
    /// checks it against its list of devices that must never receive input.</summary>
    public static string MirrorDeviceFile =>
        Path.Combine(AppSettings.Folder, "mirror_device.json");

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

    public void LiveDrag(double fx, double fy, bool outside) { if (Hid.Connected) Hid.LiveDrag(fx, fy, outside); }

    public void LiveButtonDown(byte button, double fx, double fy)
    {
        if (!Hid.Connected) return;
        Hid.LivePress(button, fx, fy);
        Log.Write("user", "button-down", $"btn={button} x={fx:F4} y={fy:F4}");
    }

    public void LiveButtonUp(byte button, double fx, double fy, bool outside)
    {
        if (!Hid.Connected) return;
        if (button == HidClient.BtnLeft && Hid.TakeVerticalDrag(fx, fy, out double sx, out double sy))
        {
            int h = View?.FrameSize.Height is int fh and > 0 ? fh : 1061;
            int contentPx = (int)Math.Round((sy - fy) * h);   // finger up -> content up -> list scrolls down
            Log.Write("user", "button-up", $"btn={button} x={fx:F4} y={fy:F4} kind=drag-scroll target={contentPx}px");
            _ = Task.Run(async () =>
            {
                try { Log.Write("app", "drag-scroll", await ScrollByPixelsAsync(sx, sy, contentPx)); }
                catch (Exception e) { Log.Write("app", "drag-scroll", "failed: " + e.Message); }
            });
            return;
        }
        string kind = Hid.LiveRelease(button, fx, fy, outside);
        Log.Write("user", "button-up", $"btn={button} x={fx:F4} y={fy:F4} kind={kind}");
    }

    /// <summary>Moves the list under (fx, fy) by <paramref name="contentPx"/> frame pixels (&gt; 0:
    /// content up), measured on the mirror: wheel runs (one write each, board-timed) sized from the
    /// remaining distance, the real shift is measured after each run (ScrollMatch, as cek) and the
    /// rest is corrected, overshoot included. Stops within 30 px, at the end of the list, or after
    /// 8 runs. Run sizes measured 12-13.12.2026: 4x60 ms ~45 px, 5x60 ~93, 6x60 ~142, 7x60 ~190,
    /// 7x40 ~270, 9x40 ~427, 10x40 ~518, 11x40 ~613, 13x40 ~ one page.</summary>
    public async Task<string> ScrollByPixelsAsync(double fx, double fy, int contentPx)
    {
        var v = View;
        if (v == null || !v.Live) return "no live mirror";
        await _gesture.WaitAsync();
        try
        {
            int remaining = contentPx, moved = 0, runs = 0;
            string end = "reached";
            while (Math.Abs(remaining) >= 30)
            {
                if (runs++ >= 8) { end = "8 runs"; break; }
                using var f0 = v.CopyFrame();
                if (f0 == null) { end = "no frame"; break; }
                var p0 = ScrollMatch.Profiles(f0);
                int dir = remaining > 0 ? 1 : -1;
                int px = Math.Abs(remaining);
                var (n, gap) = px < 45 ? (4, 60) : px < 100 ? (5, 60) : px < 150 ? (6, 60) : px < 230 ? (7, 60)
                             : px < 310 ? (7, 40) : px < 390 ? (8, 40) : px < 470 ? (9, 40) : px < 565 ? (10, 40)
                             : px < 660 ? (11, 40) : (13, 40);
                var before = v.CopyThumb();
                await Hid.WheelRunAsync(fx, fy, dir, n, gap);
                await Hid.SyncAsync();
                await WaitChangeAsync(before, 1500, 700);
                using var f1 = v.CopyFrame();
                if (f1 == null) { end = "no frame"; break; }
                var p1 = ScrollMatch.Profiles(f1);
                var m = dir > 0 ? ScrollMatch.Compare(p0, p1) : ScrollMatch.Compare(p1, p0);
                if (m.NoMovement) { end = "end of list"; break; }
                if (!m.Overlaps) { end = "moved past one screen (not measurable)"; break; }
                moved += dir * m.Shift;
                remaining -= dir * m.Shift;
            }
            return $"target {contentPx}px, moved {moved}px, off {remaining}px, {runs} runs, {end}";
        }
        finally
        {
            _gesture.Release();
        }
    }

    public void LiveWheel(int notches, double fx, double fy)
    {
        if (!Hid.Connected) return;
        Hid.WheelPaced(fx, fy, notches);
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

    // ---- fast layer (ported from the ios-ekran-hid-inceleme skill): every action waits for the
    // screen to change and settle, then saves the settled screen with its SHA-256 ----

    /// <summary>Result of one action: the settled screen after it and how long the phone took.</summary>
    public sealed record ActResult(int Seq, string Action, bool Changed, int PreWaitMs, int WaitMs, int DurationMs,
        string? Screenshot, string? Sha256, int Width, int Height, string? Note = null);

    public sealed record Options(int WaitChangeMs = 2500, bool PreStable = false, bool Save = true, string? Label = null);

    private MirrorView MirrorOrThrow() => View ?? throw new InvalidOperationException("no mirror view");

    /// <summary>Waits until the picture has not moved for <paramref name="stableMs"/> (at most <paramref name="maxMs"/>).</summary>
    public async Task<int> WaitStableAsync(int stableMs, int maxMs)
    {
        var v = MirrorOrThrow();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxMs && v.StableForMs < stableMs) await Task.Delay(30);
        return (int)sw.ElapsedMilliseconds;
    }

    /// <summary>The mirror lags the phone (~1 s): wait for the picture to change, then to settle.
    /// After a scroll iOS keeps moving the list (inertia), hence a longer settle time.</summary>
    private async Task<(bool changed, int ms)> WaitChangeAsync(byte[]? before, int timeoutMs, int settleMs)
    {
        var v = MirrorOrThrow();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool changed = false;
        long seen = v.FrameSeq;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(50);
            if (v.FrameSeq == seen) continue;
            seen = v.FrameSeq;
            if (MirrorView.ThumbDiff(before, v.CopyThumb()) > 1.0) { changed = true; break; }
        }
        await WaitStableAsync(settleMs, 3000);
        return (changed, (int)sw.ElapsedMilliseconds);
    }

    private async Task<ActResult> ActAsync(string src, string action, string parameters, Func<Task> run, Options o,
        int settleMs = 300, bool needsHid = true)
    {
        var v = MirrorOrThrow();
        if (needsHid)
        {
            RequireHid();
            // No blind input: if the mirror is not live, nothing is sent to the phone.
            if (!v.Live) throw new InvalidOperationException("the mirror is not live - no blind input is sent");
        }
        await _gesture.WaitAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int pre = o.PreStable ? await WaitStableAsync(400, 2500) : 0;
            var before = v.CopyThumb();
            await run();
            bool changed = false;
            int wait = 0;
            if (o.WaitChangeMs > 0) (changed, wait) = await WaitChangeAsync(before, o.WaitChangeMs, settleMs);
            string? path = null, sha = null;
            int w = 0, h = 0;
            if (o.Save)
            {
                using var frame = v.CopyFrame();
                if (frame != null)
                {
                    (path, sha) = Log.SaveFrame(frame, o.Label ?? action);
                    (w, h) = (frame.Width, frame.Height);
                }
            }
            string extra = o.WaitChangeMs > 0 ? $"; changed={changed} wait={wait}ms" : "";
            int seq = Log.Write(src, action, parameters + extra, path, sha);
            return new ActResult(seq, action, changed, pre, wait, (int)sw.ElapsedMilliseconds, path, sha, w, h);
        }
        finally
        {
            _gesture.Release();
        }
    }

    public Task<ActResult> TapAsync(string src, double fx, double fy, Options? o = null) =>
        ActAsync(src, "tap", $"x={fx:F4} y={fy:F4}", () => Hid.TapAsync(fx, fy), o ?? new Options(PreStable: true));

    public Task<ActResult> LongPressAsync(string src, double fx, double fy, int ms, Options? o = null) =>
        ActAsync(src, "long-press", $"x={fx:F4} y={fy:F4} ms={ms}", () => Hid.TapAsync(fx, fy, holdMs: ms),
            o ?? new Options(PreStable: true));

    public Task<ActResult> ScrollAsync(string src, double fx, double fy, int notches, Options? o = null) =>
        ActAsync(src, "scroll", $"x={fx:F4} y={fy:F4} n={notches}", () => Hid.ScrollAsync(fx, fy, notches),
            o ?? new Options(), settleMs: 800);

    public Task<ActResult> DragAsync(string src, double x1, double y1, double x2, double y2, int ms, Options? o = null, bool fling = false) =>
        ActAsync(src, fling ? "swipe" : "drag", $"({x1:F4},{y1:F4})->({x2:F4},{y2:F4}) ms={ms}", () => Hid.DragAsync(x1, y1, x2, y2, ms, fling),
            o ?? new Options(PreStable: true), settleMs: 800);

    public Task<ActResult> KeyAsync(string src, string combo, Options? o = null) =>
        ActAsync(src, "key", combo, () => Hid.KeyComboAsync(combo), o ?? new Options());

    public async Task<(ActResult result, string skipped)> TypeAsync(string src, string text, string layout, Options? o = null)
    {
        string skipped = "";
        var r = await ActAsync(src, "type", $"layout={layout} text={text}",
            async () => skipped = await Hid.TypeAsync(text, layout), o ?? new Options());
        if (skipped.Length > 0) Log.Write(src, "type-skipped", skipped);
        return (r, skipped);
    }

    /// <summary>Home: consumer usage AC Home (0x0223); verified on an iPhone over USB (12.12.2026).</summary>
    public Task<ActResult> HomeAsync(string src, Options? o = null) =>
        ActAsync(src, "home", "consumer 0x0223", () => Hid.ConsumerPressAsync(0x0223), o ?? new Options());

    /// <summary>Waits for a settled screen and saves it (no input).</summary>
    public Task<ActResult> SettledScreenAsync(string src, string? label, int maxWaitMs = 3000) =>
        ActAsync(src, "screenshot", label ?? "", async () => await WaitStableAsync(400, maxWaitMs),
            new Options(WaitChangeMs: 0, Label: label ?? "screen"), needsHid: false);

    // ---- cek: scroll and capture a whole list without skipping rows ----

    public sealed record CekPage(int Seq, string? Screenshot, string? Sha256, int Shift, double Error, double OverlapRatio, string Note);
    public sealed record CekResult(bool Ok, string End, int Pages, int Repairs, int LastStep, double Seconds, List<CekPage> PageList);

    /// <summary>Scrolls at (fx, fy) and saves every page. n &gt; 0 scrolls down (next), n &lt; 0 up
    /// (e.g. chat history). Rules from the skill, with overlap measured on the pictures:
    /// consecutive pages must share content (else step back half a step and take an extra page,
    /// smaller steps); two scrolls in a row without movement = end of the list; the step grows
    /// when pages overlap a lot and shrinks when they barely overlap; wheel notches 60 ms apart
    /// (iOS accelerates rapid wheel events). Each scroll is one board-timed run; 13 notches move
    /// about one page with one row of overlap (measured 2026-12-13).</summary>
    public async Task<CekResult> CekAsync(string src, double fx, double fy, int n, int maxPages, string label, bool fromTop = false)
    {
        var v = MirrorOrThrow();
        RequireHid();
        if (!v.Live) throw new InvalidOperationException("the mirror is not live - no blind input is sent");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int dir = n >= 0 ? 1 : -1, step = Math.Max(1, Math.Abs(n)), repairs = 0, still = 0;
        var pages = new List<CekPage>();
        string end = "max pages reached";
        Log.Write(src, "cek-start", $"label={label} x={fx:F4} y={fy:F4} n={n} max={maxPages} fromTop={fromTop}");

        (float[,]? prof, CekPage page) Take(int no, ScrollMatch.Result? m, string note)
        {
            using var frame = v.CopyFrame();
            if (frame == null) return (null, new CekPage(0, null, null, 0, 0, 0, "no frame"));
            var (path, sha) = Log.SaveFrame(frame, $"{label}_p{no:D3}");
            var prof = ScrollMatch.Profiles(frame);
            string p = m == null ? note : $"{note}; shift={m.Shift}px overlap={m.OverlapRatio:P0} err={m.Error:F1} err0={m.ErrorAtZero:F1}";
            int seq = Log.Write(src, "cek-page", $"{label} page {no}: {p}", path, sha);
            return (prof, new CekPage(seq, path, sha, m?.Shift ?? 0, m?.Error ?? 0, m?.OverlapRatio ?? 0, note));
        }

        async Task Scroll(int notches, int direction)
        {
            // one write, timed by the board (line by line the notches stretched and scrolled less)
            await Hid.WheelRunAsync(fx, fy, direction, notches, 40);
            var before = v.CopyThumb();
            await Hid.SyncAsync();
            await WaitChangeAsync(before, 2500, 800);
        }

        ScrollMatch.Result Match(float[,] prev, float[,] next) =>
            dir > 0 ? ScrollMatch.Compare(prev, next) : ScrollMatch.Compare(next, prev);

        await _gesture.WaitAsync();
        try
        {
            if (fromTop)
            {
                // Go to the start of the list first: scroll the other way until nothing moves (twice).
                int quiet = 0;
                for (int i = 0; i < 25 && quiet < 2; i++)
                {
                    var a = v.CopyThumb();
                    await Scroll(40, -dir);
                    quiet = MirrorView.ThumbDiff(a, v.CopyThumb()) < 1.0 ? quiet + 1 : 0;
                }
                Log.Write(src, "cek-top", $"{label}: at the start of the list");
            }
            await WaitStableAsync(400, 2500);
            var (prev, first) = Take(1, null, "first page");
            pages.Add(first);
            int no = 1;
            while (no < maxPages && prev != null)
            {
                no++;
                await Scroll(step, dir);
                using (var probe = v.CopyFrame()) { if (probe == null) { end = "mirror lost"; break; } }
                var (cur, page) = Take(no, null, $"step {step}");
                if (cur == null) { end = "mirror lost"; break; }
                var m = Match(prev, cur);
                page = page with { Shift = m.Shift, Error = m.Error, OverlapRatio = m.OverlapRatio,
                    Note = $"step {step}; shift={m.Shift}px overlap={m.OverlapRatio:P0} err={m.Error:F1} err0={m.ErrorAtZero:F1}" };
                pages.Add(page);
                if (m.NoMovement)
                {
                    // One still page may be the rubber-band of the previous scroll; two mean the end.
                    if (++still >= 2) { end = "no movement twice (end of list)"; break; }
                    continue;
                }
                still = 0;
                if (!m.Overlaps)
                {
                    // Gap: no shared content. Back half a step, take an in-between page, smaller steps.
                    repairs++;
                    int back = Math.Max(1, step / 2);
                    step = Math.Max(2, step / 2);
                    await Scroll(back, -dir);
                    no++;
                    var (rep, repPage) = Take(no, null, $"GAP repair: {back} notches back");
                    if (rep == null) { end = "mirror lost"; break; }
                    var mr = Match(prev, rep);
                    pages.Add(repPage with { Note = $"GAP repair; shift={mr.Shift}px overlap={mr.OverlapRatio:P0} err={mr.Error:F1}" });
                    if (!mr.Overlaps && !mr.NoMovement) { end = "GAP could not be repaired - look at the pages (rows may be missing)"; break; }
                    prev = rep;
                    continue;
                }
                // Page by page: about one row (8-45 %) shared with the previous page is the target.
                if (m.OverlapRatio > 0.45) step = Math.Min(step + 3, 40);
                else if (m.OverlapRatio < 0.08) step = Math.Max(2, step - 2);
                prev = cur;
            }
        }
        finally
        {
            _gesture.Release();
        }
        double secs = sw.Elapsed.TotalSeconds;
        bool ok = !end.StartsWith("GAP") && !end.StartsWith("mirror");
        Log.Write(src, "cek-end", $"{label}: {pages.Count} pages, end: {end}, repairs: {repairs}, last step {step}, {secs:F1} s");
        return new CekResult(ok, end, pages.Count, repairs, step, Math.Round(secs, 1), pages);
    }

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
        Usb.Dispose();
        UxPlay.Dispose();
    }
}
