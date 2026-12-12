using System.Buffers.Binary;
using System.Text;

namespace IPhoneLive;

/// <summary>exFAT disk image for the board's USB drive: an MBR with one exFAT partition.
/// exFAT keeps free space in a small allocation bitmap (128 KiB for 128 GiB with 128 KiB
/// clusters), so the phone mounts a large drive without reading a huge FAT over the slow
/// link, and files are not limited to 4 GiB. The image file starts small and grows as the
/// phone writes (sparse; reads past its end are zeros).</summary>
internal static class ExFatImage
{
    private const int Sector = 512;
    private const long PartStart = 2048;
    private const int ClusterShift = 8;               // 2^8 sectors = 128 KiB clusters
    private const int ClusterBytes = Sector << ClusterShift;
    private const uint FatOffset = 2048;              // sectors from the partition start (1 MiB)

    public static void Create(string path, long totalBytes, uint volumeId, string label = "IPHONELIVE")
    {
        long partSectors = totalBytes / Sector - PartStart;
        // cluster count and FAT length depend on each other; one refinement pass is enough
        uint clusterCount = (uint)((partSectors - FatOffset) >> ClusterShift);
        uint fatLength = AlignUp((uint)(((long)clusterCount + 2) * 4 + Sector - 1) / Sector, 1u << ClusterShift);
        uint heapOffset = FatOffset + fatLength;
        clusterCount = (uint)((partSectors - heapOffset) >> ClusterShift);

        uint bitmapBytes = (clusterCount + 7) / 8;
        uint bitmapClusters = (uint)((bitmapBytes + ClusterBytes - 1) / ClusterBytes);
        byte[] upcase = UpcaseTable();
        uint upcaseClusters = (uint)((upcase.Length + ClusterBytes - 1) / ClusterBytes);
        uint bitmapFirst = 2, upcaseFirst = bitmapFirst + bitmapClusters, rootFirst = upcaseFirst + upcaseClusters;
        uint usedClusters = rootFirst - 2 + 1;

        long part = PartStart * Sector;
        long heap = part + (long)heapOffset * Sector;
        long Cluster(uint c) => heap + (long)(c - 2) * ClusterBytes;

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        FatImage.MakeSparse(fs);

        // MBR, one partition of type 0x07 (exFAT/NTFS)
        var mbr = new byte[Sector];
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(440), volumeId ^ 0x5A5A5A5A);
        var pe = mbr.AsSpan(446);
        pe[1] = 0xFE; pe[2] = 0xFF; pe[3] = 0xFF; pe[4] = 0x07; pe[5] = 0xFE; pe[6] = 0xFF; pe[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(pe.Slice(8), (uint)PartStart);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.Slice(12), (uint)Math.Min(partSectors, uint.MaxValue));
        mbr[510] = 0x55; mbr[511] = 0xAA;
        WriteAt(fs, 0, mbr);

        // boot region: boot sector, 8 extended boot sectors, OEM parameters, reserved, checksum
        var region = new byte[12 * Sector];
        var bs = region.AsSpan(0, Sector);
        bs[0] = 0xEB; bs[1] = 0x76; bs[2] = 0x90;
        Encoding.ASCII.GetBytes("EXFAT   ").CopyTo(bs.Slice(3));
        BinaryPrimitives.WriteUInt64LittleEndian(bs.Slice(64), (ulong)PartStart);
        BinaryPrimitives.WriteUInt64LittleEndian(bs.Slice(72), (ulong)partSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.Slice(80), FatOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.Slice(84), fatLength);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.Slice(88), heapOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.Slice(92), clusterCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.Slice(96), rootFirst);
        BinaryPrimitives.WriteUInt32LittleEndian(bs.Slice(100), volumeId);
        BinaryPrimitives.WriteUInt16LittleEndian(bs.Slice(104), 0x0100);   // revision 1.00
        bs[108] = 9;                                                        // 512-byte sectors
        bs[109] = ClusterShift;
        bs[110] = 1;                                                        // one FAT
        bs[111] = 0x80;
        bs[112] = 0;                                                        // percent in use
        bs[510] = 0x55; bs[511] = 0xAA;
        for (int s = 1; s <= 8; s++)
            BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan(s * Sector + 508), 0xAA550000);
        uint sum = 0;
        for (int i = 0; i < 11 * Sector; i++)
        {
            if (i is 106 or 107 or 112) continue;                          // VolumeFlags, PercentInUse
            sum = ((sum & 1) != 0 ? 0x80000000u : 0) + (sum >> 1) + region[i];
        }
        for (int i = 0; i < Sector; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan(11 * Sector + i), sum);
        WriteAt(fs, part, region);
        WriteAt(fs, part + 12 * Sector, region);                           // backup boot region

        // FAT: media + reserved, then the chains of the bitmap, up-case table and root directory
        var fat = new byte[(rootFirst + 1) * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(0), 0xFFFFFFF8);
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(4), 0xFFFFFFFF);
        void Chain(uint first, uint count)
        {
            for (uint c = first; c < first + count; c++)
                BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan((int)c * 4), c == first + count - 1 ? 0xFFFFFFFF : c + 1);
        }
        Chain(bitmapFirst, bitmapClusters);
        Chain(upcaseFirst, upcaseClusters);
        Chain(rootFirst, 1);
        WriteAt(fs, part + (long)FatOffset * Sector, fat);

        // allocation bitmap: the clusters used above
        var bitmap = new byte[(usedClusters + 7) / 8];
        for (uint i = 0; i < usedClusters; i++) bitmap[i / 8] |= (byte)(1 << (int)(i % 8));
        WriteAt(fs, Cluster(bitmapFirst), bitmap);
        WriteAt(fs, Cluster(upcaseFirst), upcase);

        // root directory: volume label, allocation bitmap, up-case table
        var root = new byte[ClusterBytes];
        var lab = label.Length > 11 ? label[..11] : label;
        root[0] = 0x83;
        root[1] = (byte)lab.Length;
        Encoding.Unicode.GetBytes(lab).CopyTo(root, 2);
        root[32] = 0x81;
        BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(32 + 20), bitmapFirst);
        BinaryPrimitives.WriteUInt64LittleEndian(root.AsSpan(32 + 24), bitmapBytes);
        root[64] = 0x82;
        BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(64 + 4), TableChecksum(upcase));
        BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(64 + 20), upcaseFirst);
        BinaryPrimitives.WriteUInt64LittleEndian(root.AsSpan(64 + 24), (ulong)upcase.Length);
        WriteAt(fs, Cluster(rootFirst), root);
        // The file ends after the root directory; it grows (sparse) as the phone writes.
        fs.Flush(true);
    }

    private static uint AlignUp(uint v, uint a) => (v + a - 1) / a * a;

    private static void WriteAt(FileStream fs, long pos, byte[] data)
    {
        fs.Position = pos;
        fs.Write(data, 0, data.Length);
    }

    /// <summary>Uncompressed up-case table for all 65536 UTF-16 code units.</summary>
    private static byte[] UpcaseTable()
    {
        var t = new byte[65536 * 2];
        for (int c = 0; c < 65536; c++)
        {
            char u = c is >= 0xD800 and <= 0xDFFF ? (char)c : char.ToUpperInvariant((char)c);
            BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(c * 2), u);
        }
        return t;
    }

    private static uint TableChecksum(byte[] data)
    {
        uint sum = 0;
        foreach (byte b in data) sum = ((sum & 1) != 0 ? 0x80000000u : 0) + (sum >> 1) + b;
        return sum;
    }

    // ---------------------------------------------------------------- read

    public sealed class Volume : IDriveVolume
    {
        private readonly FileStream _fs;
        private readonly long _heap, _fatOffset;
        private readonly int _clusterBytes;
        private readonly uint _root, _clusterCount;
        public long Capacity { get; }

        public Volume(FileStream fs, long partOffset, byte[] bs)
        {
            _fs = fs;
            int sectorShift = bs[108], clusterShift = bs[109];
            if (sectorShift != 9) throw new InvalidDataException($"unsupported exFAT sector size 2^{sectorShift}");
            _clusterBytes = Sector << clusterShift;
            _fatOffset = partOffset + (long)BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(80)) * Sector;
            _heap = partOffset + (long)BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(88)) * Sector;
            _clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(92));
            _root = BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(96));
            Capacity = partOffset + (long)BinaryPrimitives.ReadUInt64LittleEndian(bs.AsSpan(72)) * Sector;
        }

        private void ReadAt(long pos, Span<byte> buf)
        {
            // past the end of the (growing) image file: zeros
            buf.Clear();
            if (pos >= _fs.Length) return;
            int n = (int)Math.Min(buf.Length, _fs.Length - pos);
            _fs.Position = pos;
            _fs.ReadExactly(buf[..n]);
        }

        private uint Fat(uint c)
        {
            Span<byte> b = stackalloc byte[4];
            ReadAt(_fatOffset + (long)c * 4, b);
            return BinaryPrimitives.ReadUInt32LittleEndian(b);
        }

        private List<uint> Clusters(uint first, ulong length, bool noFatChain)
        {
            var list = new List<uint>();
            if (first < 2) return list;
            ulong count = length == 0 ? 1 : (length + (ulong)_clusterBytes - 1) / (ulong)_clusterBytes;
            if (noFatChain)
            {
                for (ulong i = 0; i < count; i++) list.Add(first + (uint)i);
                return list;
            }
            var seen = new HashSet<uint>();
            uint c = first;
            while (c >= 2 && c <= _clusterCount + 1 && (length == 0 || (ulong)list.Count < count))
            {
                if (!seen.Add(c)) throw new InvalidDataException($"cluster loop at {c}");
                list.Add(c);
                c = Fat(c);
            }
            return list;
        }

        private long ClusterPos(uint c) => _heap + (long)(c - 2) * _clusterBytes;

        public IEnumerable<FatImage.Entry> Walk() => WalkDir(_root, 0, false, "", 0);

        private IEnumerable<FatImage.Entry> WalkDir(uint first, ulong length, bool noFatChain, string prefix, int depth)
        {
            if (depth > 32) yield break;
            var data = new List<byte>();
            var buf = new byte[_clusterBytes];
            foreach (var c in Clusters(first, length, noFatChain))
            {
                ReadAt(ClusterPos(c), buf);
                data.AddRange(buf);
            }
            var d = data.ToArray();
            for (int o = 0; o + 32 <= d.Length; o += 32)
            {
                byte type = d[o];
                if (type == 0x00) yield break;                    // end of directory
                if (type != 0x85) continue;                       // only in-use File entries start a set
                int secondary = d[o + 1];
                ushort attr = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 4));
                uint modified = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 12));
                byte modified10ms = d[o + 21], modifiedUtcOffset = d[o + 23];
                int s = o + 32;
                if (s + 32 > d.Length || d[s] != 0xC0) continue;  // stream extension must follow
                byte flags = d[s + 1];
                int nameLen = d[s + 3];
                uint fc = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(s + 20));
                ulong dataLen = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(s + 24));
                var name = new StringBuilder();
                for (int k = 2; k <= secondary && name.Length < nameLen; k++)
                {
                    int ne = o + 32 * k;
                    if (ne + 32 > d.Length || d[ne] != 0xC1) break;
                    for (int ch = 0; ch < 15 && name.Length < nameLen; ch++)
                        name.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(ne + 2 + 2 * ch)));
                }
                o += 32 * secondary;
                string path = prefix.Length == 0 ? name.ToString() : prefix + "/" + name;
                bool dir = (attr & 0x10) != 0;
                bool noChain = (flags & 0x02) != 0;
                var local = DosTime(modified)?.AddMilliseconds(Math.Min((int)modified10ms, 199) * 10);
                // UtcOffset: bit 7 = valid, bits 0-6 = signed offset in 15-minute steps
                TimeSpan? offset = (modifiedUtcOffset & 0x80) != 0
                    ? TimeSpan.FromMinutes(15 * (((modifiedUtcOffset & 0x7F) ^ 0x40) - 0x40))
                    : null;
                yield return new FatImage.Entry(path, dir ? 0 : (long)dataLen, fc, local, dir)
                    { NoFatChain = noChain, UtcOffset = offset };
                if (dir && fc >= 2)
                    foreach (var e in WalkDir(fc, dataLen, noChain, path, depth + 1)) yield return e;
            }
        }

        private static DateTime? DosTime(uint t)
        {
            if (t == 0) return null;
            try
            {
                return new DateTime(1980 + (int)(t >> 25), (int)(t >> 21) & 0xF, (int)(t >> 16) & 0x1F,
                    (int)(t >> 11) & 0x1F, (int)(t >> 5) & 0x3F, (int)(t & 0x1F) * 2);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        public void CopyFile(FatImage.Entry e, Stream dest)
        {
            long left = e.Size;
            if (left == 0) return;
            var buf = new byte[_clusterBytes];
            foreach (var c in Clusters(e.FirstCluster, (ulong)e.Size, e.NoFatChain))
            {
                ReadAt(ClusterPos(c), buf);
                int n = (int)Math.Min(left, buf.Length);
                dest.Write(buf, 0, n);
                left -= n;
                if (left == 0) break;
            }
            if (left != 0) throw new InvalidDataException($"cluster chain shorter than the file size ({e.Path})");
        }
    }
}
