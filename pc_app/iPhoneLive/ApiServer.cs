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

    public record Point(double? X, double? Y, int? Px, int? Py);
    public record TapReq(double? X, double? Y, int? Px, int? Py, int? Ms);
    public record ScrollReq(double? X, double? Y, int? Px, int? Py, int N);
    public record DragReq(double X1, double Y1, double X2, double Y2, int? Ms);
    public record KeyReq(string Combo);
    public record TypeReq(string Text, string? Layout);
    public record NoteReq(string Text);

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

        app.MapGet("/api/screen", (HttpContext http, bool? save, string? label) =>
        {
            if (save == true)
            {
                var saved = ctl.Screenshot("api", label ?? "");
                if (saved == null) return Results.StatusCode(503);
                http.Response.Headers["X-Sha256"] = saved.Value.sha;
                http.Response.Headers["X-Path"] = saved.Value.path;
                return Results.File(File.ReadAllBytes(saved.Value.path), "image/png");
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
            return Results.Json(new { ok = true, seq = await ctl.TapAsync("api", fx, fy) });
        });
        app.MapPost("/api/long", async (TapReq r) =>
        {
            var (fx, fy) = Pos(r.X, r.Y, r.Px, r.Py);
            return Results.Json(new { ok = true, seq = await ctl.LongPressAsync("api", fx, fy, r.Ms ?? 800) });
        });
        app.MapPost("/api/scroll", async (ScrollReq r) =>
        {
            var (fx, fy) = Pos(r.X, r.Y, r.Px, r.Py);
            return Results.Json(new { ok = true, seq = await ctl.ScrollAsync("api", fx, fy, r.N) });
        });
        app.MapPost("/api/drag", async (DragReq r) =>
            Results.Json(new { ok = true, seq = await ctl.DragAsync("api", r.X1, r.Y1, r.X2, r.Y2, r.Ms ?? 400) }));
        app.MapPost("/api/key", async (KeyReq r) => Results.Json(new { ok = true, seq = await ctl.KeyAsync("api", r.Combo) }));
        app.MapPost("/api/type", async (TypeReq r) =>
        {
            var (seq, skipped) = await ctl.TypeAsync("api", r.Text, r.Layout ?? ctl.Settings.TypingLayout);
            return Results.Json(new { ok = true, seq, skipped });
        });
        app.MapPost("/api/home", async () => Results.Json(new { ok = true, seq = await ctl.HomeAsync("api") }));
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
