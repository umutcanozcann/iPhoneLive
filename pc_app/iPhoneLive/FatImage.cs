using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace IPhoneLive;

/// <summary>Disk image for the board's USB drive: creates a sparse file with an MBR and one
/// FAT32 partition (like a factory USB stick), and reads files back out of it (read-only;
/// long file names supported). Only the phone writes to the image while it is presented.</summary>
internal static class FatImage
{
    private const int Sector = 512;
    private const long PartStart = 2048;           // 1 MiB alignment
    private const int Reserved = 32, NumFats = 2;

    // ---------------------------------------------------------------- create

    /// <summary>Volume serial of the FAT32 partition in an image (0 if not found).</summary>
    public static uint VolumeId(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var s = new byte[Sector];
            fs.ReadExactly(s);
            long start = Encoding.ASCII.GetString(s, 82, 5) == "FAT32" ? 0
                : BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(446 + 8)) * (long)Sector;
            fs.Position = start;
            fs.ReadExactly(s);
            return Encoding.ASCII.GetString(s, 82, 5) == "FAT32" ? BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(67)) : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static void Create(string path, long totalBytes, string label = "IPHONELIVE", uint volumeId = 0)
    {
        long totalSectors = totalBytes / Sector;
        long partSectors = totalSectors - PartStart;
        // 16 KiB clusters: a 2 GiB volume has ~131k clusters (FAT32 needs >= 65525) and a
        // 512 KiB FAT, which the phone has to read over a slow link.
        int secPerClus = partSectors <= 16L * 1024 * 1024 * 2 ? 32 : 64;
        long tmp1 = partSectors - Reserved, tmp2 = (256L * secPerClus + NumFats) / 2;
        uint fatSz = (uint)((tmp1 + tmp2 - 1) / tmp2);
        long dataSectors = partSectors - Reserved - NumFats * fatSz;
        uint clusters = (uint)(dataSectors / secPerClus);
        if (clusters < 65525) throw new InvalidOperationException("volume too small for FAT32");

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        MakeSparse(fs);
        fs.SetLength(totalSectors * Sector);

        var mbr = new byte[Sector];
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(440), (uint)Random.Shared.Next());
        var pe = mbr.AsSpan(446);
        pe[0] = 0x00;                       // not bootable
        pe[1] = 0xFE; pe[2] = 0xFF; pe[3] = 0xFF;  // CHS: use LBA
        pe[4] = 0x0C;                       // FAT32 (LBA)
        pe[5] = 0xFE; pe[6] = 0xFF; pe[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(pe.Slice(8), (uint)PartStart);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.Slice(12), (uint)partSectors);
        mbr[510] = 0x55; mbr[511] = 0xAA;
        WriteAt(fs, 0, mbr);

        var bs = new byte[Sector];
        bs[0] = 0xEB; bs[1] = 0x58; bs[2] = 0x90;
        Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(bs, 3);
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(11), Sector);
        bs[13] = (byte)secPerClus;
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(14), Reserved);
        bs[16] = NumFats;
        bs[21] = 0xF8;                       // fixed media
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(24), 63);
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(26), 255);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.AsSpan(28), (uint)PartStart);   // hidden sectors
        BinaryPrimitives.WriteUInt32LittleEndian(bs.AsSpan(32), (uint)partSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.AsSpan(36), fatSz);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.AsSpan(44), 2);                 // root cluster
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(48), 1);                 // FSInfo
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(50), 6);                 // backup boot
        bs[64] = 0x80;
        bs[66] = 0x29;
        BinaryPrimitives.WriteUInt32LittleEndian(bs.AsSpan(67), volumeId != 0 ? volumeId : (uint)Random.Shared.Next(1, int.MaxValue));
        Encoding.ASCII.GetBytes(label.ToUpperInvariant().PadRight(11)[..11]).CopyTo(bs, 71);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(bs, 82);
        bs[510] = 0x55; bs[511] = 0xAA;

        var fsi = new byte[Sector];
        BinaryPrimitives.WriteUInt32LittleEndian(fsi.AsSpan(0), 0x41615252);
        BinaryPrimitives.WriteUInt32LittleEndian(fsi.AsSpan(484), 0x61417272);
        BinaryPrimitives.WriteUInt32LittleEndian(fsi.AsSpan(488), clusters - 1);   // free (root uses one)
        BinaryPrimitives.WriteUInt32LittleEndian(fsi.AsSpan(492), 3);              // next free hint
        BinaryPrimitives.WriteUInt32LittleEndian(fsi.AsSpan(508), 0xAA550000);

        long p = PartStart * Sector;
        WriteAt(fs, p, bs);
        WriteAt(fs, p + Sector, fsi);
        WriteAt(fs, p + 6 * Sector, bs);
        WriteAt(fs, p + 7 * Sector, fsi);

        var fat0 = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(fat0.AsSpan(0), 0x0FFFFFF8);
        BinaryPrimitives.WriteUInt32LittleEndian(fat0.AsSpan(4), 0x0FFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(fat0.AsSpan(8), 0x0FFFFFFF);      // root dir: end of chain
        for (int i = 0; i < NumFats; i++) WriteAt(fs, p + (Reserved + i * (long)fatSz) * Sector, fat0);

        // root directory (cluster 2): volume label entry, rest zero
        var vol = new byte[32];
        Encoding.ASCII.GetBytes(label.ToUpperInvariant().PadRight(11)[..11]).CopyTo(vol, 0);
        vol[11] = 0x08;
        long dataStart = p + (Reserved + NumFats * (long)fatSz) * Sector;
        WriteAt(fs, dataStart, vol);
        fs.Flush(true);
    }

    private static void WriteAt(FileStream fs, long pos, byte[] data)
    {
        fs.Position = pos;
        fs.Write(data, 0, data.Length);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr inBuf,
        int inLen, IntPtr outBuf, int outLen, out int returned, IntPtr ov);

    public static void MakeSparse(FileStream fs)
    {
        // FSCTL_SET_SPARSE: unwritten ranges take no disk space (a 2 GiB drive costs a few MB)
        DeviceIoControl(fs.SafeFileHandle, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    // ---------------------------------------------------------------- read

    public sealed record Entry(string Path, long Size, uint FirstCluster, DateTime? Modified, bool IsDir)
    {
        /// <summary>exFAT: the file's clusters are contiguous and not chained in the FAT.</summary>
        public bool NoFatChain { get; init; }
        /// <summary>exFAT: offset of <see cref="Modified"/> from UTC as recorded by the writer; null = unknown (FAT32).</summary>
        public TimeSpan? UtcOffset { get; init; }
        public DateTime? ModifiedUtc => Modified is { } m && UtcOffset is { } o ? m - o : null;
    }

    public sealed class Volume : IDriveVolume
    {
        private readonly FileStream _fs;
        private readonly long _partOffset;
        public int SectorsPerCluster { get; }
        public uint RootCluster { get; }
        private readonly long _fatOffset, _dataOffset;
        private readonly uint[] _fat;
        public int ClusterBytes => SectorsPerCluster * Sector;

        private Volume(FileStream fs, long partOffset, byte[] bs)
        {
            _fs = fs;
            _partOffset = partOffset;
            int bps = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(11));
            if (bps != Sector) throw new InvalidDataException($"unsupported sector size {bps}");
            SectorsPerCluster = bs[13];
            int reserved = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(14));
            int fats = bs[16];
            uint fatSz = BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(36));
            RootCluster = BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(44));
            Capacity = partOffset + (long)BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(32)) * Sector;
            _fatOffset = partOffset + (long)reserved * Sector;
            _dataOffset = _fatOffset + (long)fats * fatSz * Sector;
            var fatBytes = new byte[fatSz * Sector];
            ReadAt(_fatOffset, fatBytes);
            _fat = new uint[fatBytes.Length / 4];
            Buffer.BlockCopy(fatBytes, 0, _fat, 0, fatBytes.Length);
        }

        public long Capacity { get; private set; }

        /// <summary>Opens the FAT32 or exFAT volume in an image (MBR partition or a bare volume).</summary>
        public static IDriveVolume Open(FileStream fs)
        {
            var s0 = new byte[Sector];
            fs.Position = 0;
            fs.ReadExactly(s0);
            if (IsExFatBoot(s0)) return new ExFatImage.Volume(fs, 0, s0);
            if (IsFat32Boot(s0)) return new Volume(fs, 0, s0);
            for (int i = 0; i < 4; i++)
            {
                var pe = s0.AsSpan(446 + 16 * i);
                if (pe[4] is 0x0B or 0x0C or 0x07)
                {
                    long start = BinaryPrimitives.ReadUInt32LittleEndian(pe.Slice(8)) * (long)Sector;
                    var bs = new byte[Sector];
                    fs.Position = start;
                    fs.ReadExactly(bs);
                    if (IsExFatBoot(bs)) return new ExFatImage.Volume(fs, start, bs);
                    if (IsFat32Boot(bs)) return new Volume(fs, start, bs);
                }
            }
            throw new InvalidDataException("no FAT32 or exFAT volume in the image (was the drive reformatted?)");
        }

        internal static bool IsExFatBoot(byte[] s) => s[510] == 0x55 && s[511] == 0xAA && Encoding.ASCII.GetString(s, 3, 8) == "EXFAT   ";

        private static bool IsFat32Boot(byte[] s) =>
            s[510] == 0x55 && s[511] == 0xAA && Encoding.ASCII.GetString(s, 82, 5) == "FAT32";

        private void ReadAt(long pos, byte[] buf)
        {
            _fs.Position = pos;
            _fs.ReadExactly(buf);
        }

        private long ClusterOffset(uint c) => _dataOffset + (long)(c - 2) * ClusterBytes;

        /// <summary>The cluster chain from <paramref name="first"/>, checked for loops and bad links.</summary>
        public List<uint> Chain(uint first, long maxBytes = long.MaxValue)
        {
            var chain = new List<uint>();
            var seen = new HashSet<uint>();
            uint c = first;
            long maxClusters = maxBytes == long.MaxValue ? _fat.Length : (maxBytes + ClusterBytes - 1) / ClusterBytes;
            while (c >= 2 && c < 0x0FFFFFF8 && chain.Count < maxClusters)
            {
                if (c >= _fat.Length || !seen.Add(c)) throw new InvalidDataException($"broken cluster chain at {c}");
                chain.Add(c);
                c = _fat[c] & 0x0FFFFFFF;
            }
            return chain;
        }

        public IEnumerable<Entry> Walk() => WalkDir(RootCluster, "", 0);

        private IEnumerable<Entry> WalkDir(uint cluster, string prefix, int depth)
        {
            if (depth > 32) yield break;
            var buf = new byte[ClusterBytes];
            var lfn = new SortedDictionary<int, string>();
            foreach (var c in Chain(cluster))
            {
                ReadAt(ClusterOffset(c), buf);
                for (int o = 0; o < buf.Length; o += 32)
                {
                    byte first = buf[o];
                    if (first == 0x00) yield break;            // end of directory
                    byte attr = buf[o + 11];
                    if (first == 0xE5) { lfn.Clear(); continue; } // deleted
                    if (attr == 0x0F)
                    {
                        int seq = buf[o] & 0x1F;
                        var sb = new StringBuilder();
                        foreach (var (off, cnt) in new[] { (1, 5), (14, 6), (28, 2) })
                            for (int k = 0; k < cnt; k++)
                            {
                                char ch = (char)BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(o + off + 2 * k));
                                if (ch == '\0' || ch == '￿') goto done;
                                sb.Append(ch);
                            }
                        done:
                        lfn[seq] = sb.ToString();
                        continue;
                    }
                    if ((attr & 0x08) != 0) { lfn.Clear(); continue; } // volume label
                    string name = lfn.Count > 0 ? string.Concat(lfn.Values) : ShortName(buf.AsSpan(o, 11), buf[o + 12]);
                    lfn.Clear();
                    if (name is "." or "..") continue;
                    uint fc = ((uint)BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(o + 20)) << 16)
                              | BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(o + 26));
                    uint size = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(o + 28));
                    var mod = FatTime(BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(o + 24)),
                                      BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(o + 22)));
                    string path = prefix.Length == 0 ? name : prefix + "/" + name;
                    bool dir = (attr & 0x10) != 0;
                    yield return new Entry(path, dir ? 0 : size, fc, mod, dir);
                    if (dir && fc >= 2)
                        foreach (var e in WalkDir(fc, path, depth + 1)) yield return e;
                }
            }
        }

        private static string ShortName(ReadOnlySpan<byte> n, byte caseFlags)
        {
            string b = Encoding.Latin1.GetString(n[..8]).TrimEnd();
            string e = Encoding.Latin1.GetString(n[8..11]).TrimEnd();
            if ((caseFlags & 0x08) != 0) b = b.ToLowerInvariant();
            if ((caseFlags & 0x10) != 0) e = e.ToLowerInvariant();
            if (b.Length > 0 && b[0] == (char)0x05) b = (char)0xE5 + b[1..];
            return e.Length > 0 ? $"{b}.{e}" : b;
        }

        private static DateTime? FatTime(ushort date, ushort time)
        {
            if (date == 0) return null;
            try
            {
                return new DateTime(1980 + (date >> 9), (date >> 5) & 0xF, date & 0x1F,
                    time >> 11, (time >> 5) & 0x3F, (time & 0x1F) * 2);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        /// <summary>Copies a file's data to <paramref name="dest"/> following its cluster chain.</summary>
        public void CopyFile(Entry e, Stream dest)
        {
            long left = e.Size;
            if (left == 0) return;
            var buf = new byte[ClusterBytes];
            foreach (var c in Chain(e.FirstCluster, e.Size))
            {
                ReadAt(ClusterOffset(c), buf);
                int n = (int)Math.Min(left, buf.Length);
                dest.Write(buf, 0, n);
                left -= n;
                if (left == 0) break;
            }
            if (left != 0) throw new InvalidDataException($"cluster chain shorter than the file size ({e.Path})");
        }
    }
}
