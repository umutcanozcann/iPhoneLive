using System.Buffers.Binary;
using System.Text;

namespace IPhoneLive;

/// <summary>A FAT32 or exFAT volume inside a drive image, read only.</summary>
internal interface IDriveVolume
{
    /// <summary>Size of the drive the phone sees (MBR + partition), in bytes.</summary>
    long Capacity { get; }
    IEnumerable<FatImage.Entry> Walk();
    void CopyFile(FatImage.Entry e, Stream dest);
}

internal static class DriveImage
{
    /// <summary>(volume serial, drive capacity in bytes, "exFAT"/"FAT32") of an image; (0, 0, "") if unreadable.</summary>
    public static (uint volumeId, long capacity, string format) Info(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var s = new byte[512];
            fs.ReadExactly(s);
            long start = 0;
            if (!IsBoot(s))
            {
                start = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(446 + 8)) * 512L;
                fs.Position = start;
                fs.ReadExactly(s);
            }
            if (Encoding.ASCII.GetString(s, 3, 8) == "EXFAT   ")
                return (BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(100)),
                        start + (long)BinaryPrimitives.ReadUInt64LittleEndian(s.AsSpan(72)) * 512, "exFAT");
            if (Encoding.ASCII.GetString(s, 82, 5) == "FAT32")
                return (BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(67)),
                        start + (long)BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(32)) * 512, "FAT32");
        }
        catch
        {
            // unreadable image
        }
        return (0, 0, "");
    }

    private static bool IsBoot(byte[] s) =>
        Encoding.ASCII.GetString(s, 3, 8) == "EXFAT   " || Encoding.ASCII.GetString(s, 82, 5) == "FAT32";
}
