using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace IPhoneLive;

/// <summary>The board's HTTP endpoints (firmware lib/OtaService): /info, /log, /update.</summary>
internal sealed class BoardApi
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public string Host { get; set; } = "s2hid.local";
    public string Password { get; set; } = "";

    private AuthenticationHeaderValue Auth =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{Password}")));

    public async Task<JsonElement?> InfoAsync(CancellationToken ct = default)
    {
        try
        {
            var s = await _http.GetStringAsync($"http://{Host}/info", ct);
            return JsonDocument.Parse(s).RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> LogAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{Host}/log");
        req.Headers.Authorization = Auth;
        using var res = await _http.SendAsync(req);
        return await res.Content.ReadAsStringAsync();
    }

    /// <summary>Uploads a firmware image (OTA). The board reboots on success.</summary>
    public async Task<string> UpdateFirmwareAsync(string binPath)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(await File.ReadAllBytesAsync(binPath));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "firmware", Path.GetFileName(binPath));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{Host}/update") { Content = form };
        req.Headers.Authorization = Auth;
        using var res = await http.SendAsync(req);
        var body = (await res.Content.ReadAsStringAsync()).Trim();
        if (!res.IsSuccessStatusCode || !body.StartsWith("OK"))
            throw new InvalidOperationException($"update failed: HTTP {(int)res.StatusCode} {body}");
        return body;
    }
}
