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
    private IntPtr _mirror;
    private Native.RECT _mirrorOriginal;

    public event Action<string>? Log;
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

    public void Start(string exePath)
    {
        if (Running) return;
        if (!File.Exists(exePath)) throw new FileNotFoundException($"uxplay not found: {exePath}");
        var psi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("uxplay did not start");
        Native.AssignProcessToJobObject(_job, _proc.Handle);
        _proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke($"uxplay: {e.Data}"); };
        _proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke($"uxplay: {e.Data}"); };
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
        Log?.Invoke($"uxplay started (pid {_proc.Id})");
    }

    public void Stop()
    {
        RestoreMirror();
        if (_proc != null)
        {
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            _proc.Dispose();
            _proc = null;
            Log?.Invoke("uxplay stopped");
        }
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
