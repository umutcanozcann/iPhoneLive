using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IPhoneLive;

/// <summary>PC end of the board's USB drive (firmware lib/StoragePipe, TCP 5557): serves the
/// drive's blocks from a disk image in the session folder, and once writes have been quiet for
/// a few seconds extracts the files the phone saved into usb_drive\files (never overwriting an
/// extracted file; a changed file is saved under a new name), each logged with its SHA-256.</summary>
internal sealed class UsbDrive : IDisposable
{
    private const int QuietMsBeforeExtract = 3000;

    private TcpClient? _tcp;
    private NetworkStream? _net;
    private FileStream? _img;
    private CancellationTokenSource? _cts;
    private readonly object _imgLock = new();
    private long _lastWriteTicks, _writesSinceExtract;
    private Dictionary<string, Manifest> _manifest = new();

    /// <summary>Session folder part: where extracted files go.</summary>
    public string Folder { get; }
    /// <summary>The disk image is kept across sessions (%USERPROFILE%\iPhoneLive\usb_drive): the
    /// phone caches the drive's FAT and does not notice a new image of the same size, so it
    /// must keep seeing the same image unless the board re-enumerates USB (see New drive).</summary>
    public static string ImageFolder => Path.Combine(AppSettings.Folder, "usb_drive");
    public string ImagePath => Path.Combine(ImageFolder, "drive.img");
    public string FilesFolder => Path.Combine(Folder, "files");
    /// <summary>Files the phone's OS writes by itself (Spotlight index, AppleDouble "._" files, ...).</summary>
    public string SystemFolder => Path.Combine(Folder, "system");
    public string? LastUserFile { get; private set; }
    private string ManifestPath => Path.Combine(ImageFolder, "extracted.json");

    public bool Connected => _cts != null && _tcp?.Connected == true;
    public long Reads, Writes, ReadBytes, WriteBytes, Extracted;
    public long Capacity { get; private set; }
    /// <summary>Size of a newly created image (the image file is sparse: only what the phone writes takes space).</summary>
    public long DesiredBytes { get; set; } = 128L * 1024 * 1024 * 1024;
    public string Format { get; private set; } = "";
    public event Action<string>? Log;
    /// <summary>A file was extracted: relative path, size, SHA-256, destination, FAT modified time, OS file.</summary>
    public event Action<FatImage.Entry, string, string, bool>? FileExtracted;  // entry, sha256, destination, OS file

    private static readonly string[] SystemDirs =
        { ".Spotlight-V100", ".fseventsd", ".Trashes", ".TemporaryItems", ".DocumentRevisions-V100", "System Volume Information" };

    /// <summary>True for metadata the phone's OS writes on its own, not files the user saved.</summary>
    public static bool IsSystemFile(string fatPath)
    {
        var parts = fatPath.Split('/');
        return SystemDirs.Contains(parts[0], StringComparer.OrdinalIgnoreCase)
               || parts[^1].StartsWith("._") || parts[^1] == ".DS_Store";
    }

    private sealed record Manifest(long Size, string Sha256, string Dest, uint Cluster);

    public UsbDrive(string sessionFolder)
    {
        Folder = Path.Combine(sessionFolder, "usb_drive");
    }

    public async Task ConnectAsync(string host, int port, string password)
    {
        Disconnect();
        var tcp = new TcpClient { NoDelay = true };
        // Keepalive finds a link the board no longer knows (17.12.2026: after a board restart the
        // socket stayed "Established" on the PC, the app showed "Attached", the phone had no drive).
        // Probes after 5 s of silence, every 2 s, 3 tries: a dead link drops in about 11 s.
        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
        tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
        tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        using (var to = new CancellationTokenSource(5000)) await tcp.ConnectAsync(host, port, to.Token);
        var net = tcp.GetStream();
        // The image decides the drive: its volume id (a new id makes the board re-enumerate USB)
        // and its capacity (the board reports it to the phone). The capacity is read from the
        // image's boot sector, not the file length: the file grows as the phone writes.
        var (vol, size, format) = File.Exists(ImagePath) ? DriveImage.Info(ImagePath) : (0u, 0L, "");
        if (File.Exists(ImagePath) && vol == 0)
            throw new InvalidOperationException($"cannot read the drive image {ImagePath}");
        if (vol == 0) { vol = PendingVolumeId(); size = DesiredBytes; format = "exFAT"; }
        await net.WriteAsync(Encoding.ASCII.GetBytes($"AUTH {password} {vol:X8} {size / 512}\n"));
        string hello = await ReadLineAsync(net);
        var parts = hello.Split(' ');
        if (parts.Length != 3 || parts[0] != "OK")
        {
            tcp.Dispose();
            throw new InvalidOperationException($"board refused the drive connection: {hello}");
        }
        Capacity = long.Parse(parts[1]) * long.Parse(parts[2]);
        if (Capacity != size)
        {
            tcp.Dispose();
            throw new InvalidOperationException(
                $"the board reports {Capacity / 1048576} MiB, the image is {size / 1048576} MiB - board firmware 1.3.1 or newer is needed");
        }
        Directory.CreateDirectory(ImageFolder);
        Directory.CreateDirectory(FilesFolder);
        if (!File.Exists(ImagePath))
        {
            ExFatImage.Create(ImagePath, Capacity, vol);
            Log?.Invoke($"USB drive: new exFAT drive {Capacity / (1024 * 1024 * 1024)} GiB, volume {vol:X8}; " +
                        $"the image file grows as the phone writes ({ImagePath})");
        }
        Format = format;
        LoadManifest();
        _img = new FileStream(ImagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.RandomAccess);
        _tcp = tcp;
        _net = net;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => Serve(ct));
        _ = Task.Run(() => ExtractLoop(ct));
        Log?.Invoke($"USB drive attached ({Capacity / (1024 * 1024)} MiB)");
    }

    private static async Task<string> ReadLineAsync(NetworkStream s)
    {
        var sb = new StringBuilder();
        var b = new byte[1];
        using var to = new CancellationTokenSource(5000);
        while (await s.ReadAsync(b, to.Token) == 1 && b[0] != '\n')
            if (b[0] != '\r') sb.Append((char)b[0]);
        return sb.ToString();
    }

    private async Task Serve(CancellationToken ct)
    {
        var hdr = new byte[20];
        var reply = new byte[12];
        var buf = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _net!.ReadExactlyAsync(hdr, ct);
                char type = (char)hdr[0];
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
                long pos = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8)) * 512L
                           + BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12));
                int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16));
                if (len < 0 || len > buf.Length) throw new InvalidDataException($"request too large ({len})");
                bool inRange = pos >= 0 && pos + len <= Capacity;
                Array.Clear(reply);
                BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), seq);
                if (type == 'R')
                {
                    reply[0] = (byte)'r';
                    if (inRange)
                    {
                        // past the end of the growing image file the drive reads as zeros
                        buf.AsSpan(0, len).Clear();
                        lock (_imgLock) RandomAccess.Read(_img!.SafeFileHandle, buf.AsSpan(0, len), pos);
                        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8), (uint)len);
                        await _net.WriteAsync(reply, ct);
                        await _net.WriteAsync(buf.AsMemory(0, len), ct);
                        Interlocked.Increment(ref Reads);
                        Interlocked.Add(ref ReadBytes, len);
                    }
                    else
                    {
                        reply[1] = 1;
                        await _net.WriteAsync(reply, ct);
                    }
                }
                else if (type == 'W')
                {
                    await _net.ReadExactlyAsync(buf.AsMemory(0, len), ct);
                    reply[0] = (byte)'w';
                    if (inRange)
                    {
                        lock (_imgLock) RandomAccess.Write(_img!.SafeFileHandle, buf.AsSpan(0, len), pos);
                        Interlocked.Exchange(ref _lastWriteTicks, Environment.TickCount64);
                        Interlocked.Increment(ref _writesSinceExtract);
                        Interlocked.Increment(ref Writes);
                        Interlocked.Add(ref WriteBytes, len);
                    }
                    else
                    {
                        reply[1] = 1;
                    }
                    await _net.WriteAsync(reply, ct);
                }
                else
                {
                    throw new InvalidDataException($"unknown request type 0x{hdr[0]:X2}");
                }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log?.Invoke($"USB drive link lost: {e.Message}");
            _ = Task.Run(Disconnect);
        }
        catch
        {
            // stopping
        }
    }

    private async Task ExtractLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); } catch { break; }
            if (Interlocked.Read(ref _writesSinceExtract) == 0) continue;
            if (Environment.TickCount64 - Interlocked.Read(ref _lastWriteTicks) < QuietMsBeforeExtract) continue;
            try { ExtractNow(); }
            catch (Exception e) { Log?.Invoke($"USB drive extract: {e.Message}"); }
        }
    }

    /// <summary>Reads the image (without changing it) and copies new or changed files out.</summary>
    public int ExtractNow()
    {
        if (!File.Exists(ImagePath)) return 0;
        long writesAtStart = Interlocked.Exchange(ref _writesSinceExtract, 0);
        int count = 0;
        using var ro = new FileStream(ImagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var vol = FatImage.Volume.Open(ro);
        foreach (var e in vol.Walk().ToList())
        {
            if (e.IsDir || e.FirstCluster < 2 && e.Size > 0) continue;
            if (_manifest.TryGetValue(e.Path, out var known) && known.Size == e.Size && known.Cluster == e.FirstCluster)
                continue;  // unchanged since the last extraction
            // A write arriving during the scan means the volume may be mid-update: try again later.
            if (Interlocked.Read(ref _writesSinceExtract) > 0) break;
            string tmp = Path.Combine(Folder, ".extract.tmp");
            using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                vol.CopyFile(e, outFs);
            if (Interlocked.Read(ref _writesSinceExtract) > 0) { File.Delete(tmp); break; }
            string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(tmp))).ToLowerInvariant();
            if (known != null && known.Sha256 == sha)
            {
                File.Delete(tmp);
                _manifest[e.Path] = known with { Cluster = e.FirstCluster };
                continue;
            }
            bool system = IsSystemFile(e.Path);
            string dest = FreeName(Path.Combine(system ? SystemFolder : FilesFolder, SafeRelative(e.Path)));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Move(tmp, dest);  // never overwrites: FreeName picked an unused name
            // the writer's time: UTC when the volume recorded its offset (exFAT), else as stored
            if (e.ModifiedUtc is { } mu) File.SetLastWriteTimeUtc(dest, DateTime.SpecifyKind(mu, DateTimeKind.Utc));
            else if (e.Modified is { } m) File.SetLastWriteTime(dest, m);
            _manifest[e.Path] = new Manifest(e.Size, sha, dest, e.FirstCluster);
            Interlocked.Increment(ref Extracted);
            count++;
            if (!system) LastUserFile = dest;
            FileExtracted?.Invoke(e, sha, dest, system);
        }
        SaveManifest();
        if (writesAtStart > 0 && count == 0) Log?.Invoke("USB drive: scanned, no new files");
        return count;
    }

    private uint _pendingVolume;

    /// <summary>Volume id for an image that is about to be created (sent to the board first).</summary>
    private uint PendingVolumeId()
    {
        if (_pendingVolume == 0) _pendingVolume = (uint)Random.Shared.Next(1, int.MaxValue);
        return _pendingVolume;
    }

    /// <summary>Starts a fresh, empty drive: the current image and its extraction list are kept
    /// under a timestamped name. Must be detached. On the next attach the board re-enumerates
    /// USB (different volume id), so the phone reads the new drive instead of its cache.</summary>
    public string? NewDrive()
    {
        if (Connected) throw new InvalidOperationException("detach the drive first");
        if (!File.Exists(ImagePath)) return null;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string kept = Path.Combine(ImageFolder, $"drive-{stamp}.img");
        File.Move(ImagePath, kept);
        if (File.Exists(ManifestPath)) File.Move(ManifestPath, Path.Combine(ImageFolder, $"extracted-{stamp}.json"));
        _manifest = new();
        _pendingVolume = 0;
        return kept;
    }

    private static string SafeRelative(string fatPath)
    {
        var bad = Path.GetInvalidFileNameChars();
        return Path.Combine(fatPath.Split('/')
            .Select(p => new string(p.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).TrimEnd('.', ' '))
            .Select(p => p.Length == 0 ? "_" : p).ToArray());
    }

    private static string FreeName(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string p = Path.Combine(dir, $"{name} (v{i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }

    private void LoadManifest()
    {
        try
        {
            _manifest = File.Exists(ManifestPath)
                ? JsonSerializer.Deserialize<Dictionary<string, Manifest>>(File.ReadAllText(ManifestPath)) ?? new()
                : new();
        }
        catch
        {
            _manifest = new();
        }
    }

    private void SaveManifest() =>
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(_manifest, new JsonSerializerOptions { WriteIndented = true }));

    public void Disconnect()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts == null) return;
        cts.Cancel();
        try { _tcp?.Dispose(); } catch { }
        lock (_imgLock)
        {
            try { _img?.Flush(true); _img?.Dispose(); } catch { }
            _img = null;
        }
        _tcp = null;
        _net = null;
        // final extraction of anything written before the link went away
        try { if (Interlocked.Read(ref _writesSinceExtract) > 0) ExtractNow(); } catch (Exception e) { Log?.Invoke($"USB drive extract: {e.Message}"); }
        Log?.Invoke("USB drive detached");
    }

    public void Dispose() => Disconnect();
}
