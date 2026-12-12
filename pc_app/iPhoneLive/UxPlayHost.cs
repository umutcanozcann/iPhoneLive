using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace IPhoneLive;

/// <summary>Runs uxplay-windows as a black box: starts it inside a job object (so it and
/// its children die with this app), finds its "AirPlay Video Stream" window when the
/// iPhone starts mirroring, and parks that window off-screen; the app captures it.</summary>
internal sealed class UxPlayHost : IDisposable
{
    public const string MirrorWindowTitle = "AirPlay Video Stream";

    private readonly IntPtr _job;
    private Process? _proc;
    private IntPtr _hpc;  // pseudo console
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _ptyIn, _ptyOut;
    private IntPtr _mirror;
    private Native.RECT _mirrorOriginal;

    private static readonly System.Text.RegularExpressions.Regex Ansi =
        new(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)|\x1B[=>()][0-9A-Za-z]?", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex DeviceLine =
        new(@"connection request from (.+?) \((.+?)\) with deviceID = ([0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5})", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>uxplay-windows reads its engine options from this file (not from its command line).</summary>
    public static string ArgumentsFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "leapbtw", "uxplay-windows", "arguments.txt");

    /// <summary>Writes the engine options uxplay-windows will use; keeps one backup of the user's own file.
    /// Example of a bad value: "-s 1284x2778" makes the iPhone send H.265, which uxplay rejects
    /// without "-h265" (session closes right after "raop_rtp_mirror starting mirroring").</summary>
    public void WriteArguments(string arguments)
    {
        var file = ArgumentsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var backup = file + ".iphonelive-yedek";
        if (File.Exists(file) && !File.Exists(backup)) File.Copy(file, backup);
        if (!File.Exists(file) || File.ReadAllText(file).Trim() != arguments.Trim())
        {
            File.WriteAllText(file, arguments.Trim());
            Log?.Invoke($"uxplay options set: {arguments.Trim()}");
        }
    }

    public event Action<string>? Log;
    /// <summary>uxplay accepted a client: device name, model code, device id.</summary>
    public event Action<string, string, string>? DeviceConnected;
    /// <summary>uxplay printed "Remote: &lt;address&gt;" for an accepted client.</summary>
    public event Action<string>? ClientAddress;
    public bool Running => _proc is { HasExited: false };
    public IntPtr MirrorWindow => _mirror != IntPtr.Zero && Native.IsWindow(_mirror) ? _mirror : IntPtr.Zero;
    public bool ParkMirrorOffscreen { get; set; } = true;

    public UxPlayHost()
    {
        _job = Native.CreateJobObject(IntPtr.Zero, null);
        var info = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        Native.SetInformationJobObject(_job, Native.JobObjectExtendedLimitInformation, ref info,
            Marshal.SizeOf<Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    /// <summary>Starts uxplay inside a pseudo console. Started without a console (or with
    /// redirected output) it accepts the iPhone and drops the session after ~2 s; with a
    /// console it works, and the pseudo console still lets us read its log.</summary>
    public void Start(string exePath)
    {
        if (Running) return;
        if (!File.Exists(exePath)) throw new FileNotFoundException($"uxplay not found: {exePath}");

        if (!Native.CreatePipe(out var inRead, out _ptyIn, IntPtr.Zero, 0) ||
            !Native.CreatePipe(out _ptyOut, out var outWrite, IntPtr.Zero, 0))
            throw new InvalidOperationException("CreatePipe failed");
        int hr = Native.CreatePseudoConsole(new Native.COORD { X = 200, Y = 50 }, inRead, outWrite, 0, out _hpc);
        inRead.Dispose();   // the pseudo console holds its own references
        outWrite.Dispose();
        if (hr != 0) throw new InvalidOperationException($"CreatePseudoConsole failed (0x{hr:X8})");

        IntPtr size = IntPtr.Zero;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        IntPtr attrs = Marshal.AllocHGlobal(size);
        try
        {
            if (!Native.InitializeProcThreadAttributeList(attrs, 1, 0, ref size) ||
                !Native.UpdateProcThreadAttribute(attrs, 0, (IntPtr)Native.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _hpc,
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException($"proc thread attribute failed ({Marshal.GetLastWin32Error()})");
            var si = new Native.STARTUPINFOEX { lpAttributeList = attrs };
            si.StartupInfo.cb = Marshal.SizeOf<Native.STARTUPINFOEX>();
            // uxplay-windows is a GUI-subsystem program: Windows does not attach it to the pseudo
            // console. It writes to (and apparently needs) its parent's console, so a console
            // program - PowerShell, the way that worked from a terminal - starts it inside ours.
            string Q(string s) => s.Replace("'", "''");
            string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var cmd = new StringBuilder(
                $"\"{ps}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                $"\"Start-Process -FilePath '{Q(exePath)}' -WorkingDirectory '{Q(Path.GetDirectoryName(exePath)!)}' -NoNewWindow -Wait\"");
            if (!Native.CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    Native.EXTENDED_STARTUPINFO_PRESENT | Native.CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero,
                    Path.GetDirectoryName(exePath), ref si, out var pi))
                throw new InvalidOperationException($"CreateProcess failed ({Marshal.GetLastWin32Error()})");
            Native.AssignProcessToJobObject(_job, pi.hProcess);  // children (beacon) join the job too
            _proc = Process.GetProcessById(pi.dwProcessId);
            Native.CloseHandle(pi.hThread);
            Native.CloseHandle(pi.hProcess);
        }
        finally
        {
            Native.DeleteProcThreadAttributeList(attrs);
            Marshal.FreeHGlobal(attrs);
        }
        var reader = new Thread(() => ReadConsole(_ptyOut!)) { IsBackground = true, Name = "uxplay console" };
        reader.Start();
        Log?.Invoke($"uxplay started (pid {_proc.Id})");
    }

    private void ReadConsole(Microsoft.Win32.SafeHandles.SafeFileHandle pipe)
    {
        try
        {
            using var fs = new FileStream(pipe, FileAccess.Read, 1, false);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? raw;
            string? pendingRemote = null;
            while ((raw = sr.ReadLine()) != null)
            {
                var line = Ansi.Replace(raw, "").Trim();
                if (line.Length == 0) continue;
                Log?.Invoke($"uxplay: {line}");
                if (line.StartsWith("Accepted IPv4 client") || line.StartsWith("Accepted IPv6 client")) pendingRemote = "";
                if (pendingRemote != null && line.StartsWith("Remote:"))
                {
                    ClientAddress?.Invoke(line.Substring(7).Trim());
                    pendingRemote = null;
                }
                var m = DeviceLine.Match(line);
                if (m.Success) DeviceConnected?.Invoke(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
            }
        }
        catch
        {
            // pipe closed when the pseudo console is closed
        }
    }

    public void Stop()
    {
        RestoreMirror();
        if (_proc != null)
        {
            Native.TerminateJobObject(_job, 0);  // uxplay and its beacon children
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            _proc.Dispose();
            _proc = null;
            Log?.Invoke("uxplay stopped");
        }
        if (_hpc != IntPtr.Zero) { Native.ClosePseudoConsole(_hpc); _hpc = IntPtr.Zero; }
        _ptyIn?.Dispose(); _ptyIn = null;
        _ptyOut?.Dispose(); _ptyOut = null;
        _mirror = IntPtr.Zero;
    }

    /// <summary>Call periodically: finds the mirror window of our uxplay (any process in the job).</summary>
    public IntPtr PollMirrorWindow()
    {
        if (MirrorWindow != IntPtr.Zero) return _mirror;
        _mirror = IntPtr.Zero;
        if (!Running) return IntPtr.Zero;
        IntPtr found = IntPtr.Zero;
        var sb = new StringBuilder(256);
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            sb.Clear();
            Native.GetWindowText(h, sb, sb.Capacity);
            if (sb.ToString() != MirrorWindowTitle) return true;
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (!InJob(pid)) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        if (found == IntPtr.Zero) return IntPtr.Zero;
        _mirror = found;
        Native.GetWindowRect(found, out _mirrorOriginal);
        if (ParkMirrorOffscreen) Park(found);
        Log?.Invoke("mirror window found");
        return found;
    }

    private bool InJob(uint pid)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try { return Native.IsProcessInJob(h, _job, out bool inJob) && inJob; }
        finally { Native.CloseHandle(h); }
    }

    private static void Park(IntPtr hwnd)
    {
        // Off-screen and out of the taskbar; PrintWindow keeps delivering fresh frames there.
        int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW);
        Native.SetWindowPos(hwnd, IntPtr.Zero, -20000, 100, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
    }

    /// <summary>Shows uxplay's own window again (for checking, or when the app closes).</summary>
    public void RestoreMirror()
    {
        var h = MirrorWindow;
        if (h == IntPtr.Zero) return;
        int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
        Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex & ~Native.WS_EX_TOOLWINDOW);
        Native.SetWindowPos(h, IntPtr.Zero, _mirrorOriginal.Left, _mirrorOriginal.Top, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
    }

    public void Dispose()
    {
        Stop();
        Native.CloseHandle(_job);
    }
}
