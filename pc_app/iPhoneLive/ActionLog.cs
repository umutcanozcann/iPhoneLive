using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IPhoneLive;

/// <summary>Per-session action log: every input sent to the phone (clicks, keys, scrolls,
/// gestures from the UI or the API), screenshots with SHA-256, notes and session events.
/// Writes log.md (readable) and log.jsonl (machine readable) in the session folder.</summary>
internal sealed class ActionLog
{
    private readonly object _lock = new();
    private int _seq;

    public string Folder { get; }
    public string ScreenFolder => Path.Combine(Folder, "screens");
    public event Action<string>? Entry;

    public ActionLog(string root)
    {
        Folder = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(ScreenFolder);
        File.WriteAllText(Path.Combine(Folder, "log.md"),
            "# iPhoneLive session log\n\n| # | Local time | UTC | Source | Action | Parameters | Screenshot | SHA-256 |\n" +
            "|---:|---|---|---|---|---|---|---|\n");
    }

    public int Write(string source, string action, string parameters, string? screenshot = null, string? sha = null)
    {
        lock (_lock)
        {
            int seq = ++_seq;
            var now = DateTimeOffset.Now;
            var rel = screenshot != null ? Path.GetRelativePath(Folder, screenshot) : null;
            string Cell(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ");
            File.AppendAllText(Path.Combine(Folder, "log.md"),
                $"| {seq} | {now:yyyy-MM-dd HH:mm:ss.fff} | {now.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ} | {source} | " +
                $"{Cell(action)} | {Cell(parameters)} | {Cell(rel)} | {sha} |\n");
            File.AppendAllText(Path.Combine(Folder, "log.jsonl"), JsonSerializer.Serialize(new
            {
                seq,
                local = now.ToString("o"),
                utc = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                source,
                action,
                parameters,
                screenshot = rel,
                sha256 = sha,
            }) + "\n");
            Entry?.Invoke($"{now:HH:mm:ss} {source,-4} {action} {parameters}");
            return seq;
        }
    }

    /// <summary>Saves a PNG of the frame, logs it, returns (path, sha256).</summary>
    public (string path, string sha) SaveScreen(Bitmap frame, string source, string label = "")
    {
        var (path, sha) = SaveFrame(frame, label);
        Write(source, "screenshot", label ?? "", path, sha);
        return (path, sha);
    }

    /// <summary>Saves a PNG of the frame without a log entry (the caller logs it with its action).</summary>
    public (string path, string sha) SaveFrame(Bitmap frame, string? label)
    {
        int next;
        lock (_lock) next = _seq + 1;
        var safe = new string((label ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(40).ToArray());
        var path = Path.Combine(ScreenFolder,
            $"{next:D5}_{DateTime.Now:yyyyMMdd-HHmmss-fff}{(safe.Length > 0 ? "_" + safe : "")}.png");
        frame.Save(path, ImageFormat.Png);
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return (path, sha);
    }
}
