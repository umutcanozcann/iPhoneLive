using System.Text;
using System.Text.Json;

namespace IPhoneLive;

/// <summary>User settings in %APPDATA%\iPhoneLive\settings.json. The board password is
/// stored DPAPI-protected (readable only by this Windows user).</summary>
internal sealed class AppSettings
{
    public string BoardHost { get; set; } = "s2hid.local";
    public int HidPort { get; set; } = 5555;
    public int NetPort { get; set; } = 5556;
    public int MscPort { get; set; } = 5557;
    public string PasswordProtected { get; set; } = "";
    public string TapAdapter { get; set; } = "S2HID TAP";
    public string UxPlayPath { get; set; } = "";
    /// <summary>Engine options written to uxplay-windows' arguments.txt before each start.</summary>
    public string UxPlayArguments { get; set; } = "-n uxplay-windows -nh";
    public string SessionRoot { get; set; } = "";
    public string TypingLayout { get; set; } = "us";
    public int CaptureFps { get; set; } = 30;
    public bool ApiEnabled { get; set; } = false;
    public int ApiPort { get; set; } = 8765;
    public string ApiToken { get; set; } = "";

    public void EnsureApiToken()
    {
        if (string.IsNullOrEmpty(ApiToken))
            ApiToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneLive");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    [System.Text.Json.Serialization.JsonIgnore]  // only the protected form is written to disk
    public string Password
    {
        get
        {
            if (string.IsNullOrEmpty(PasswordProtected)) return "";
            try { return Encoding.UTF8.GetString(Native.Unprotect(Convert.FromBase64String(PasswordProtected))); }
            catch { return ""; }
        }
        set => PasswordProtected = string.IsNullOrEmpty(value)
            ? ""
            : Convert.ToBase64String(Native.Protect(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>uxplay-windows.exe next to the app (release layout) unless a path is set.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ResolvedUxPlayPath =>
        !string.IsNullOrWhiteSpace(UxPlayPath)
            ? UxPlayPath
            : Path.Combine(AppContext.BaseDirectory, "uxplay-windows", "uxplay-windows.exe");

    [System.Text.Json.Serialization.JsonIgnore]
    // Local by default: Documents is often redirected to OneDrive, and session logs and
    // screenshots of a phone must not be synced to a cloud service.
    public string ResolvedSessionRoot =>
        !string.IsNullOrWhiteSpace(SessionRoot)
            ? SessionRoot
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPhoneLive", "sessions");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // a broken settings file falls back to defaults
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
