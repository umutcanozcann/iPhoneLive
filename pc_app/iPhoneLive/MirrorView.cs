using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace IPhoneLive;

/// <summary>Shows the iPhone screen captured from uxplay's (hidden) mirror window and turns
/// mouse, wheel and keyboard input on it into events in screen fractions (0..1).</summary>
internal sealed class MirrorView : Control
{
    private readonly object _frameLock = new();
    private Bitmap? _front, _back;
    private Thread? _thread;
    private volatile bool _running;
    private RectangleF _imageRect;
    private long _lastMoveTicks;
    private byte _pressedButtons;
    private Point _downPx, _dragPx;
    private double _downFx, _downFy;
    private long _downTicks;
    private bool _showSwipeTrail, _holdMode;
    private int _wheelRemainder;
    private IntPtr _hook;
    private Native.LowLevelKeyboardProc? _hookProc;  // kept alive while hooked

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<IntPtr> Source { get; set; } = () => IntPtr.Zero;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Fps { get; set; } = 30;
    public bool HasFrame { get { lock (_frameLock) return _front != null; } }
    public Size FrameSize { get { lock (_frameLock) return _front?.Size ?? Size.Empty; } }

    // ---- screen watch (for "wait until the screen changed / settled") ----
    public const int ThumbW = 32, ThumbH = 64;
    private byte[]? _thumb;
    private long _frameSeq;
    private long _lastChangeMs = Environment.TickCount64;
    private long _lastFrameMs;

    /// <summary>Increments with every captured frame.</summary>
    public long FrameSeq => Interlocked.Read(ref _frameSeq);
    /// <summary>Milliseconds since the picture last changed noticeably.</summary>
    public long StableForMs => Environment.TickCount64 - Interlocked.Read(ref _lastChangeMs);
    /// <summary>True while frames keep arriving (the mirror is live, not just a stale last frame).</summary>
    public bool Live => HasFrame && Environment.TickCount64 - Interlocked.Read(ref _lastFrameMs) < 1500;

    public byte[]? CopyThumb() { lock (_frameLock) return (byte[]?)_thumb?.Clone(); }

    /// <summary>Mean absolute difference of two thumbnails (0..255); infinity if one is missing.</summary>
    public static double ThumbDiff(byte[]? a, byte[]? b)
    {
        if (a == null || b == null || a.Length != b.Length) return double.PositiveInfinity;
        long s = 0;
        for (int i = 0; i < a.Length; i++) s += Math.Abs(a[i] - b[i]);
        return (double)s / a.Length;
    }

    private static unsafe byte[] MakeThumb(Bitmap bmp)
    {
        var t = new byte[ThumbW * ThumbH];
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int ty = 0; ty < ThumbH; ty++)
            {
                byte* row = (byte*)data.Scan0 + (long)(ty * bmp.Height / ThumbH + bmp.Height / (2 * ThumbH)) * data.Stride;
                for (int tx = 0; tx < ThumbW; tx++)
                {
                    byte* p = row + (tx * bmp.Width / ThumbW + bmp.Width / (2 * ThumbW)) * 4;
                    t[ty * ThumbW + tx] = (byte)((p[0] + 2 * p[1] + p[2]) >> 2);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return t;
    }

    public event Action<double, double>? PointerMoved;
    public event Action<double, double, bool>? PointerDragged;
    public event Action<byte, double, double>? ButtonPressed;
    public event Action<byte, double, double, bool>? ButtonReleased;
    public event Action<int, double, double>? Wheeled;
    public event Action<byte, bool>? KeyChanged;  // HID usage, down
    public event Action? InputLost;

    public MirrorView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Black;
        Cursor = Cursors.Cross;
        TabStop = true;
    }

    public void StartCapture()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "mirror capture" };
        _thread.Start();
    }

    public void StopCapture()
    {
        _running = false;
        _thread?.Join(1000);
        _thread = null;
    }

    /// <summary>A copy of the latest frame (caller disposes), or null.</summary>
    public Bitmap? CopyFrame()
    {
        lock (_frameLock) return _front == null ? null : new Bitmap(_front);
    }

    private void CaptureLoop()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_running)
        {
            long start = sw.ElapsedMilliseconds;
            var hwnd = Source();
            if (hwnd == IntPtr.Zero)
            {
                bool had;
                lock (_frameLock) { had = _front != null; _front?.Dispose(); _front = null; }
                if (had) SafeInvalidate();
                Thread.Sleep(200);
                continue;
            }
            if (Native.GetClientRect(hwnd, out var rc) && rc.Right > 0 && rc.Bottom > 0)
            {
                if (_back == null || _back.Width != rc.Right || _back.Height != rc.Bottom)
                {
                    _back?.Dispose();
                    _back = new Bitmap(rc.Right, rc.Bottom, PixelFormat.Format32bppRgb);
                }
                using (var g = Graphics.FromImage(_back))
                {
                    IntPtr hdc = g.GetHdc();
                    Native.PrintWindow(hwnd, hdc, Native.PW_CLIENTONLY_RENDERFULLCONTENT);
                    g.ReleaseHdc(hdc);
                }
                var thumb = MakeThumb(_back);
                lock (_frameLock)
                {
                    // Same threshold as the skill: a change of >= 0.4 (mean, 0..255) counts as movement.
                    if (ThumbDiff(_thumb, thumb) >= 0.4) Interlocked.Exchange(ref _lastChangeMs, Environment.TickCount64);
                    _thumb = thumb;
                    (_front, _back) = (_back, _front);
                }
                Interlocked.Increment(ref _frameSeq);
                Interlocked.Exchange(ref _lastFrameMs, Environment.TickCount64);
                SafeInvalidate();
            }
            int wait = 1000 / Math.Max(1, Fps) - (int)(sw.ElapsedMilliseconds - start);
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    private void SafeInvalidate()
    {
        if (IsHandleCreated && !IsDisposed)
            try { BeginInvoke(Invalidate); } catch (InvalidOperationException) { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.Black);
        lock (_frameLock)
        {
            if (_front == null)
            {
                _imageRect = RectangleF.Empty;
                TextRenderer.DrawText(g, "Waiting for the iPhone\n\nControl Center → Screen Mirroring → uxplay-windows",
                    Font, ClientRectangle, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            float scale = Math.Min((float)Width / _front.Width, (float)Height / _front.Height);
            float w = _front.Width * scale, h = _front.Height * scale;
            _imageRect = new RectangleF((Width - w) / 2, (Height - h) / 2, w, h);
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(_front, _imageRect);
        }
        if (_showSwipeTrail && _dragPx != _downPx)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.FromArgb(200, 0, 190, 255), 3f)
            {
                StartCap = LineCap.Round,
                CustomEndCap = new AdjustableArrowCap(5f, 5f),
            };
            g.DrawLine(pen, _downPx, _dragPx);
        }
        if (Focused)
            using (var pen = new Pen(Color.FromArgb(0, 120, 215), 2))
                g.DrawRectangle(pen, 1, 1, Width - 2, Height - 2);
    }

    private bool ToFraction(Point p, out double fx, out double fy)
    {
        var r = _imageRect;
        fx = fy = 0;
        if (r.Width <= 0 || !r.Contains(p)) return false;
        fx = (p.X - r.X) / r.Width;
        fy = (p.Y - r.Y) / r.Height;
        return true;
    }

    private bool MapClamped(Point p, out double fx, out double fy, out bool outside)
    {
        var r = _imageRect;
        fx = fy = 0;
        outside = false;
        if (r.Width <= 0 || r.Height <= 0) return false;
        outside = !r.Contains(p);
        double rx = (p.X - r.X) / r.Width;
        double ry = (p.Y - r.Y) / r.Height;
        fx = rx < 0 ? 0.02 : rx > 1 ? 0.98 : Math.Clamp(rx, 0.003, 0.997);
        fy = ry < 0 ? 0.02 : ry > 1 ? 0.98 : Math.Clamp(ry, 0.003, 0.997);
        return true;
    }

    private static byte Button(MouseButtons b) => b switch
    {
        MouseButtons.Left => HidClient.BtnLeft,
        MouseButtons.Right => HidClient.BtnRight,
        MouseButtons.Middle => HidClient.BtnMiddle,
        _ => 0,
    };

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        long now = Environment.TickCount64;
        if (_pressedButtons != 0)
        {
            if (now - _lastMoveTicks < 16) return;  // ~60 Hz drag rate cap
            if (!MapClamped(e.Location, out var fx, out var fy, out bool outside)) return;
            _lastMoveTicks = now;
            if (!_holdMode && !_showSwipeTrail)
            {
                double dist = Math.Sqrt((fx - _downFx) * (fx - _downFx) + (fy - _downFy) * (fy - _downFy));
                if (now - _downTicks >= 320)
                    _holdMode = true;
                else if (dist >= 0.015)
                    _showSwipeTrail = true;
            }
            if (_showSwipeTrail)
            {
                _dragPx = new Point(
                    (int)Math.Clamp(e.X, _imageRect.Left, _imageRect.Right),
                    (int)Math.Clamp(e.Y, _imageRect.Top, _imageRect.Bottom));
                Invalidate();
            }
            PointerDragged?.Invoke(fx, fy, outside);
            return;
        }
        if (!ToFraction(e.Location, out var hfx, out var hfy)) return;
        if (now - _lastMoveTicks < 25) return;  // ~40 Hz when hovering
        _lastMoveTicks = now;
        PointerMoved?.Invoke(Math.Clamp(hfx, 0.003, 0.997), Math.Clamp(hfy, 0.003, 0.997));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (ToFraction(e.Location, out var fx, out var fy) && Button(e.Button) is var b and > 0)
        {
            fx = Math.Clamp(fx, 0.003, 0.997);
            fy = Math.Clamp(fy, 0.003, 0.997);
            _pressedButtons |= b;
            _downPx = _dragPx = e.Location;
            _downFx = fx;
            _downFy = fy;
            _downTicks = Environment.TickCount64;
            _showSwipeTrail = false;
            _holdMode = false;
            _lastMoveTicks = _downTicks;
            ButtonPressed?.Invoke(b, fx, fy);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var b = Button(e.Button);
        if (b == 0 || (_pressedButtons & b) == 0) return;
        _pressedButtons &= (byte)~b;
        if (_pressedButtons == 0)
        {
            bool hadTrail = _showSwipeTrail;
            _showSwipeTrail = false;
            _holdMode = false;
            if (hadTrail) Invalidate();
        }
        if (MapClamped(e.Location, out var fx, out var fy, out bool outside))
            ButtonReleased?.Invoke(b, fx, fy, outside);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!ToFraction(e.Location, out var fx, out var fy)) return;
        // Precision wheels and touchpads send less than 120 per event: add them up, one notch
        // per 120 (dividing each event alone dropped them all).
        _wheelRemainder += -e.Delta;   // wheel down -> content down (+1 on iOS)
        int notches = _wheelRemainder / 120;
        _wheelRemainder -= notches * 120;
        if (notches != 0) Wheeled?.Invoke(notches, fx, fy);
    }

    // ---- keyboard: raw scan codes so the iPhone's layout decides the letters ----
    protected override bool IsInputKey(Keys keyData) => true;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) => false;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN or Native.WM_KEYUP or Native.WM_SYSKEYUP)
        {
            long lp = m.LParam.ToInt64();
            int scan = (int)((lp >> 16) & 0xFF);
            bool extended = ((lp >> 24) & 1) != 0;
            bool down = m.Msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
            bool repeat = down && ((lp >> 30) & 1) != 0;  // the phone repeats held keys itself
            byte usage = HidUsage.FromScanCode(scan, extended);
            if (usage != 0 && !repeat) KeyChanged?.Invoke(usage, down);
            return;  // swallowed: Alt must not open the window menu
        }
        if (m.Msg == 0x0102 || m.Msg == 0x0106) return;  // WM_CHAR / WM_SYSCHAR
        base.WndProc(ref m);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        _hookProc ??= HookProc;
        if (_hook == IntPtr.Zero)
            _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _hookProc, Native.GetModuleHandle(null), 0);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Unhook();
        _pressedButtons = 0;
        _showSwipeTrail = false;
        _holdMode = false;
        InputLost?.Invoke();  // never leave a key or button held on the phone
        Invalidate();
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && Focused)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if (k.vkCode is 0x5B or 0x5C)  // Windows keys -> Cmd on the phone, not the Start menu
            {
                bool down = (int)wParam is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
                KeyChanged?.Invoke(k.vkCode == 0x5B ? HidUsage.LeftGui : HidUsage.RightGui, down);
                return 1;
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void Unhook()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    protected override void Dispose(bool disposing)
    {
        StopCapture();
        Unhook();
        lock (_frameLock) { _front?.Dispose(); _back?.Dispose(); _front = _back = null; }
        base.Dispose(disposing);
    }
}
