using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IPhoneLive;

/// <summary>Local HTTP API for automation (e.g. an AI model driving the phone): screenshots
/// and gestures. Listens on 127.0.0.1 only and needs "Authorization: Bearer &lt;token&gt;".
/// Coordinates are fractions of the screen (x, y in 0..1) or pixels of the current frame
/// (px, py). Every action is written to the session log with source "api".</summary>
internal sealed class ApiServer : IAsyncDisposable
{
    private WebApplication? _app;
    public int Port { get; private set; }
    public bool Running => _app != null;

    // Optional on every action: Wait = ms to wait for the screen to change (0 = no wait, no
    // screenshot timing), Stable = wait for a settled screen first, Save = save the settled
    // screen after the action (default true), Label = file name label.
    public record TapReq(double? X, double? Y, int? Px, int? Py, int? Ms, int? Wait, bool? Stable, bool? Save, string? Label);
    public record ScrollReq(double? X, double? Y, int? Px, int? Py, int N, int? Wait, bool? Save, string? Label);
    public record DragReq(double X1, double Y1, double X2, double Y2, int? Ms, int? Wait, bool? Save, string? Label, bool? Fling);
    public record KeyReq(string Combo, int? Wait, bool? Save, string? Label);
    public record TypeReq(string Text, string? Layout, int? Wait, bool? Save, string? Label);
    public record CekReq(double? X, double? Y, int? Px, int? Py, int? N, int? Max, string? Label, bool? Top);

    private static bool IsTrue(string? v) => v is "1" or "true" or "True" or "yes";
    public record NoteReq(string Text);

    private static PhoneController.Options Opt(int? wait, bool? stable, bool? save, string? label, bool defaultStable) =>
        new(WaitChangeMs: wait ?? 2500, PreStable: stable ?? defaultStable, Save: save ?? true, Label: label);
    public async Task StartAsync(PhoneController ctl, int port, string token)
    {
        await StopAsync();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));
        b.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNameCaseInsensitive = true);
        var app = b.Build();

        app.Use(async (http, next) =>
        {
            if (http.Request.Headers.Authorization != $"Bearer {token}")
            {
                http.Response.StatusCode = 401;
                await http.Response.WriteAsync("missing or wrong bearer token\n");
                return;
            }
            try { await next(http); }
            catch (Exception e)
            {
                http.Response.StatusCode = 409;
                await http.Response.WriteAsJsonAsync(new { ok = false, error = e.Message });
            }
        });

        (double fx, double fy) Pos(double? x, double? y, int? px, int? py)
        {
            if (x is { } fx && y is { } fy) return (fx, fy);
            var size = ctl.View?.FrameSize ?? Size.Empty;
            if (px is { } ix && py is { } iy && size.Width > 0)
                return ((double)ix / size.Width, (double)iy / size.Height);
            throw new ArgumentException("give x,y (0..1) or px,py (pixels of the current frame)");
        }

        app.MapGet("/api/status", () => Results.Json(new
        {
            hid = ctl.Hid.Connected,
            bridge = ctl.Bridge.Running,
            uxplay = ctl.UxPlay.Running,
            mirror = ctl.View?.HasFrame ?? false,
            frame = new { width = ctl.View?.FrameSize.Width ?? 0, height = ctl.View?.FrameSize.Height ?? 0 },
            session = ctl.Log.Folder,
        }));

        app.MapGet("/api/screen", async (HttpContext http, string? save, string? settled, string? label) =>
        {
            if (IsTrue(settled) || IsTrue(save))
            {
                // settled=1: wait until the picture has not moved for 0.4 s, then save it (logged)
                var r = await ctl.SettledScreenAsync("api", label);
                if (r.Screenshot == null) return Results.StatusCode(503);
                http.Response.Headers["X-Sha256"] = r.Sha256;
                http.Response.Headers["X-Path"] = r.Screenshot;
                http.Response.Headers["X-Width"] = r.Width.ToString();
                http.Response.Headers["X-Height"] = r.Height.ToString();
                return Results.File(File.ReadAllBytes(r.Screenshot), "image/png");
            }
            var s = ctl.ScreenPng();
            if (s == null) return Results.StatusCode(503);
            http.Response.Headers["X-Sha256"] = s.Value.sha;
            http.Response.Headers["X-Width"] = s.Value.w.ToString();
            http.Response.Headers["X-Height"] = s.Value.h.ToString();
            return Results.File(s.Value.png, "image/png");
        });

        app.MapPost("/api/tap", async (TapReq r) =>
        {
            var (fx, fy) = Pos(r.X, r.Y, r.Px, r.Py);
            return Results.Json(await ctl.TapAsync("api", fx, fy, Opt(r.Wait, r.Stable, r.Save, r.Label, true)));
        });
        app.MapPost("/api/long", async (TapReq r) =>
        {
            var (fx, fy) = Pos(r.X, r.Y, r.Px, r.Py);
            return Results.Json(await ctl.LongPressAsync("api", fx, fy, r.Ms ?? 800, Opt(r.Wait, r.Stable, r.Save, r.Label, true)));
        });
        app.MapPost("/api/scroll", async (ScrollReq r) =>
        {
            var (fx, fy) = Pos(r.X, r.Y, r.Px, r.Py);
            return Results.Json(await ctl.ScrollAsync("api", fx, fy, r.N, Opt(r.Wait, false, r.Save, r.Label, false)));
        });
        app.MapPost("/api/drag", async (DragReq r) =>
            Results.Json(await ctl.DragAsync("api", r.X1, r.Y1, r.X2, r.Y2, r.Ms ?? 400, Opt(r.Wait, true, r.Save, r.Label, true), r.Fling ?? false)));
        app.MapPost("/api/key", async (KeyReq r) =>
            Results.Json(await ctl.KeyAsync("api", r.Combo, Opt(r.Wait, false, r.Save, r.Label, false))));
        app.MapPost("/api/type", async (TypeReq r) =>
        {
            var (res, skipped) = await ctl.TypeAsync("api", r.Text, r.Layout ?? ctl.Settings.TypingLayout,
                Opt(r.Wait, false, r.Save, r.Label, false));
            return Results.Json(new { result = res, skipped });
        });
        app.MapPost("/api/home", async (int? wait, bool? save, string? label) =>   // options as query parameters
            Results.Json(await ctl.HomeAsync("api", Opt(wait, false, save, label, false))));
        app.MapPost("/api/cek", async (CekReq r) =>
        {
            var (fx, fy) = r.X is null && r.Px is null ? (0.5, 0.5) : Pos(r.X, r.Y, r.Px, r.Py);
            return Results.Json(await ctl.CekAsync("api", fx, fy, r.N ?? 13, Math.Clamp(r.Max ?? 30, 1, 500), r.Label ?? "cek", r.Top ?? false));
        });
        app.MapPost("/api/release", () => { ctl.ReleaseAll("api"); return Results.Json(new { ok = true }); });
        app.MapPost("/api/note", (NoteReq r) => Results.Json(new { ok = true, seq = ctl.Note("api", r.Text) }));
        await app.StartAsync();
        _app = app;
        Port = port;
    }

    public async Task StopAsync()
    {
        if (_app == null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
