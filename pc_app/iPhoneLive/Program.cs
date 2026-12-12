namespace IPhoneLive;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Maintenance modes (no window), results written to a text file next to the target:
        //   iPhoneLive.exe --make-drive <image> <GiB>      create an empty exFAT drive image
        //   iPhoneLive.exe --extract-drive <image> <dir>   copy the files of a drive image to <dir>
        if (args.Length == 3 && args[0] == "--make-drive")
        {
            ExFatImage.Create(args[1], long.Parse(args[2]) * 1024 * 1024 * 1024,
                (uint)Random.Shared.Next(1, int.MaxValue));
            return 0;
        }
        if (args.Length == 3 && args[0] == "--extract-drive")
            return ExtractDrive(args[1], args[2]);

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static int ExtractDrive(string image, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var report = new System.Text.StringBuilder();
        try
        {
            using var fs = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var vol = FatImage.Volume.Open(fs);
            report.AppendLine($"capacity {vol.Capacity}");
            foreach (var e in vol.Walk().ToList())
            {
                report.AppendLine($"{(e.IsDir ? "D" : "F")} {e.Path} size={e.Size} cluster={e.FirstCluster} nofat={e.NoFatChain}");
                if (e.IsDir) continue;
                string dest = Path.Combine(outDir, e.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using (var o = new FileStream(dest, FileMode.Create)) vol.CopyFile(e, o);
                report.AppendLine("  sha256 " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dest))));
            }
            File.WriteAllText(Path.Combine(outDir, "_extract_report.txt"), report.ToString());
            return 0;
        }
        catch (Exception e)
        {
            report.AppendLine("ERROR " + e);
            File.WriteAllText(Path.Combine(outDir, "_extract_report.txt"), report.ToString());
            return 1;
        }
    }
}
