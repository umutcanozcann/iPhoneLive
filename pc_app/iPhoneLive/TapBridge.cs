using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace IPhoneLive;

/// <summary>PC end of the USB Ethernet bridge: joins the board's UDP tunnel (firmware
/// lib/NetPipe, port 5556) to a TAP-Windows6 adapter, so the board's USB host (the
/// iPhone) and this PC share one Ethernet segment.</summary>
internal sealed class TapBridge : IDisposable
{
    // The board cannot reassemble IP fragments: 'F' + frame must fit one 1500-byte packet.
    private const int MaxFrameToBoard = 1471;

    private static uint TapCtl(uint fn) => (0x22u << 16) | (fn << 2);
    private static readonly uint TapIoctlSetMediaStatus = TapCtl(6);

    private Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;
    private FileStream? _tap;
    private UdpClient? _udp;
    private IPEndPoint? _board;
    private CancellationTokenSource? _cts;
    private byte[] _hello = Array.Empty<byte>();

    public long FramesToUsb, BytesToUsb, FramesFromUsb, BytesFromUsb, TooBig;
    public bool Running => _cts != null;
    public event Action<string>? Log;

    public static NetworkInterface? FindAdapter(string name) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                                 && n.Description.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase));

    public async Task StartAsync(string adapterName, string host, int port, string password)
    {
        Stop();
        var nic = FindAdapter(adapterName)
                  ?? throw new InvalidOperationException($"TAP adapter '{adapterName}' not found (run Setup)");
        var addr = (await Dns.GetHostAddressesAsync(host)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                   ?? throw new InvalidOperationException($"cannot resolve {host}");
        _board = new IPEndPoint(addr, port);

        _handle = Native.CreateFile($@"\\.\Global\{nic.Id}.tap", Native.GENERIC_READ | Native.GENERIC_WRITE, 0,
            IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_ATTRIBUTE_SYSTEM | Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (_handle.IsInvalid)
            throw new InvalidOperationException($"cannot open the TAP device (error {Marshal.GetLastWin32Error()})");
        SetMedia(true);
        _tap = new FileStream(_handle, FileAccess.ReadWrite, 1, isAsync: true);

        _udp = new UdpClient(0);
        _udp.Client.ReceiveBufferSize = 4 << 20;
        _hello = Encoding.ASCII.GetBytes("H" + password);
        await _udp.SendAsync(_hello, _board);
        var helloTask = _udp.ReceiveAsync();
        if (await Task.WhenAny(helloTask, Task.Delay(2000)) != helloTask || helloTask.Result.Buffer is not [(byte)'A'])
        {
            Stop();
            throw new InvalidOperationException($"no tunnel answer from {host}:{port} (wrong password?)");
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => TapToBoard(ct));
        _ = Task.Run(() => BoardToTap(ct));
        _ = Task.Run(() => KeepAlive(ct));
        Log?.Invoke($"bridge: TAP '{nic.Name}' <-> {addr}:{port}");
    }

    private async Task TapToBoard(CancellationToken ct)
    {
        var buf = new byte[2048];
        var dgram = new byte[1 + MaxFrameToBoard];
        dgram[0] = (byte)'F';
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _tap!.ReadAsync(buf, ct);  // one Ethernet frame per read
                if (n <= 0) continue;
                if (n > MaxFrameToBoard) { Interlocked.Increment(ref TooBig); continue; }
                Buffer.BlockCopy(buf, 0, dgram, 1, n);
                await _udp!.SendAsync(dgram.AsMemory(0, n + 1), _board!, ct);
                Interlocked.Increment(ref FramesToUsb);
                Interlocked.Add(ref BytesToUsb, n);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { Log?.Invoke($"bridge TAP read: {e.Message}"); }
        catch { }
    }

    private async Task BoardToTap(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await _udp!.ReceiveAsync(ct);
                if (!r.RemoteEndPoint.Address.Equals(_board!.Address) || r.Buffer.Length < 15 || r.Buffer[0] != 'F')
                    continue;
                await _tap!.WriteAsync(r.Buffer.AsMemory(1), ct);
                Interlocked.Increment(ref FramesFromUsb);
                Interlocked.Add(ref BytesFromUsb, r.Buffer.Length - 1);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { Log?.Invoke($"bridge UDP read: {e.Message}"); }
        catch { }
    }

    private async Task KeepAlive(CancellationToken ct)
    {
        // A repeated hello (not just 'K') also restores the peer if the board dropped it.
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, ct);
                await _udp!.SendAsync(_hello, _board!, ct);
            }
            catch { }
        }
    }

    private unsafe void SetMedia(bool connected)
    {
        if (_handle == null || _handle.IsInvalid) return;
        // Overlapped handle: wait on an event; the low bit keeps the completion off any IOCP.
        IntPtr ev = Native.CreateEvent(IntPtr.Zero, true, false, null);
        try
        {
            var ov = new NativeOverlapped { EventHandle = ev | 1 };
            int status = connected ? 1 : 0;
            int outBuf = 0;
            bool ok = Native.DeviceIoControl(_handle, TapIoctlSetMediaStatus, &status, 4, &outBuf, 4, out _, &ov);
            if (!ok && Marshal.GetLastWin32Error() != Native.ERROR_IO_PENDING)
                throw new InvalidOperationException($"TAP media status failed (error {Marshal.GetLastWin32Error()})");
            Native.GetOverlappedResult(_handle, &ov, out _, true);
        }
        finally
        {
            Native.CloseHandle(ev);
        }
    }

    public void Stop()
    {
        if (_cts == null && _handle == null) return;
        _cts?.Cancel();
        try { SetMedia(false); } catch { }
        try { _udp?.Dispose(); } catch { }
        try { _tap?.Dispose(); } catch { }
        try { _handle?.Dispose(); } catch { }
        _udp = null; _tap = null; _handle = null; _cts = null;
        Log?.Invoke("bridge stopped");
    }

    public void Dispose() => Stop();
}
