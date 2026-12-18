using System.Text;
using System.Text.Json;

namespace IPhoneLive;

/// <summary>User settings in %APPDATA%\iPhoneLive\settings.json. The board password is
/// stored DPAPI-protected (readable only by this Windows user).</summary>
internal sealed class AppSettings
{
    public string BoardHost { get; set; } = "p4hid.local";
    public int HidPort { get; set; } = 5555;
    public int NetPort { get; set; } = 5556;
    public int MscPort { get; set; } = 5557;
    public string PasswordProtected { get; set; } = "";
    public string TapAdapter { get; set; } = "S2HID TAP";
    public string UxPlayPath { get; set; } = "";
    /// <summary>Engine options written to uxplay-windows' arguments.txt before each start.</summary>
    /// "-reset 60": the AirPlay session survives 60 s without the phone's feedback (uxplay's
    /// default 15 s ended mirroring after a short Wi-Fi outage between the board and the router).
    /// "-vsync no": frames are shown as soon as they are decoded, not held back for audio sync.
    /// "-a": no audio stream; an examination needs only the screen.
    public string UxPlayArguments { get; set; } = DefaultUxPlayArguments;
    public const string DefaultUxPlayArguments = "-n uxplay-windows -nh -reset 60 -vsync no -a";
    private static readonly string[] OldDefaultUxPlayArguments = { "-n uxplay-windows -nh", "-n uxplay-windows -nh -reset 60" };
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

    /// <summary>%USERPROFILE%\iPhoneLive: settings, sessions and mirror_device.json. Not AppData:
    /// packaged (MSIX) apps that start this program redirect AppData writes to a private copy
    /// that Explorer and other tools cannot see and that is deleted with the package. Not
    /// Documents either, which is often synced to a cloud service.</summary>
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "iPhoneLive");

    private static string OldFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneLive", "settings.json");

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

    // Local by default (see Folder): session logs and screenshots of a phone must stay visible
    // on this PC and must not be synced to a cloud service.
    [System.Text.Json.Serialization.JsonIgnore]
    public string ResolvedSessionRoot =>
        !string.IsNullOrWhiteSpace(SessionRoot) ? SessionRoot : Path.Combine(Folder, "sessions");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath) && File.Exists(OldFilePath))
            {
                // one-time move from the old location (%APPDATA%\iPhoneLive)
                Directory.CreateDirectory(Folder);
                File.Copy(OldFilePath, FilePath);
            }
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                if (Array.IndexOf(OldDefaultUxPlayArguments, s.UxPlayArguments) >= 0) s.UxPlayArguments = DefaultUxPlayArguments;  // untouched old default
                return s;
            }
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
