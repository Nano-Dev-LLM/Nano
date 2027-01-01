#if WINDOWS
using System.Runtime.InteropServices;
using NanoSky.Abstractions;
using NanoSky.Models;
using NanoSky.Services;
using static NanoSky.Maui.Platforms.Windows.Win32WndImports;

namespace NanoSky.Maui.Platforms.Windows;

/// <summary>
/// Pure Win32 layered, click-through, capture-excluded highlight window (ring/box/arrow/label).
/// Exists ONLY while displaying a step — ZERO idle threads, ZERO idle HWNDs, ZERO idle CPU/RAM.
/// </summary>
internal sealed class WinOverlayHost : IOverlayHost
{
    private readonly IDisplayProvider _displays;
    private readonly object _lock = new();
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hwnd;
    private volatile ScreenStep? _pendingStep;
    private volatile string _themeId = "midnight";
    private bool _disposed;

    private const uint WM_USER_RENDER = 0x8001;
    private const uint WM_QUIT = 0x0012;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    public WinOverlayHost(IDisplayProvider displays) => _displays = displays;

    public void SetTheme(string themeId)
    {
        _themeId = UiThemes.Normalize(themeId);
        if (_hwnd != IntPtr.Zero && _pendingStep is not null)
            PostMessageW(_hwnd, WM_USER_RENDER, IntPtr.Zero, IntPtr.Zero);
    }

    public void Show(ScreenStep step)
    {
        if (_disposed) return;
        _pendingStep = step;
        lock (_lock)
        {
            if (_hwnd != IntPtr.Zero)
            {
                PostMessageW(_hwnd, WM_USER_RENDER, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            var ready = new ManualResetEventSlim(false);
            _thread = new Thread(() => RunWindowLoop(ready)) { IsBackground = true, Name = "NanoSky Overlay" };
            if (OperatingSystem.IsWindows()) _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait(1500);
            ready.Dispose();
        }
    }

    public void Clear()
    {
        _pendingStep = null;
        uint tid;
        lock (_lock)
        {
            tid = _threadId;
            _threadId = 0;
            _hwnd = IntPtr.Zero;
            _thread = null;
        }
        if (tid != 0) PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private void RunWindowLoop(ManualResetEventSlim ready)
    {
        var d = _displays.GetSelectedDisplay(0);
        int w = Math.Max(1, d.Width), h = Math.Max(1, d.Height);
        var clsName = $"NanoSkyOverlay_{Environment.TickCount64}";
        WndProcDelegate proc = (hwnd, msg, wp, lp) =>
        {
            if (msg == WM_USER_RENDER && _pendingStep is { } st)
            {
                RenderLayered(hwnd, d.X, d.Y, w, h, st, _themeId);
                return IntPtr.Zero;
            }
            return DefWindowProcW(hwnd, msg, wp, lp);
        };

        var wc = new WNDCLASSEXW
        {
            cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = clsName
        };
        RegisterClassExW(ref wc);

        const uint exStyle = 0x00080000u /*LAYERED*/ | 0x00000020u /*TRANSPARENT*/ | 0x00000008u /*TOPMOST*/
                           | 0x00000080u /*TOOLWINDOW*/ | 0x08000000u /*NOACTIVATE*/;
        var hwnd = CreateWindowExW(exStyle, clsName, "NanoSkyOverlay", 0x80000000u /*WS_POPUP*/,
            d.X, d.Y, w, h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        lock (_lock)
        {
            _threadId = GetCurrentThreadId();
            _hwnd = hwnd;
        }
        ready.Set();

        if (hwnd != IntPtr.Zero)
        {
            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            ShowWindow(hwnd, 4 /*SW_SHOWNOACTIVATE*/);
            if (_pendingStep is { } initial)
                RenderLayered(hwnd, d.X, d.Y, w, h, initial, _themeId);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
            DestroyWindow(hwnd);
        }
        UnregisterClassW(clsName, wc.hInstance);
        GC.KeepAlive(proc);
    }

    private static void RenderLayered(IntPtr hwnd, int ox, int oy, int w, int h, ScreenStep step, string themeId)
    {
        var bgra = new byte[w * h * 4];
        ImageOverlayDrawer.DrawOverlayStepBgra(bgra, w, h, step, ox, oy, OverlayThemeColors.FromTheme(themeId));
        WinLayeredHelper.BlitBgraToLayered(hwnd, ox, oy, w, h, bgra);
    }

    public void Dispose() { _disposed = true; Clear(); }
}

/// <summary>
/// Pure Win32 on-screen red drawing layer ("click this"). Left-drag draws strokes, right-click undoes, Esc finishes.
/// Exists ONLY while drawing or while strokes remain — ZERO idle threads, ZERO idle CPU/RAM.
/// </summary>
internal sealed class WinAnnotationHost : IAnnotationHost
{
    private readonly IDisplayProvider _displays;
    private readonly object _lock = new();
    private readonly List<List<(int X, int Y)>> _strokes = new();
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hwnd;
    private volatile bool _drawing;
    private bool _mouseDown;
    private int _ox, _oy, _w, _h;

    private const uint WM_QUIT = 0x0012;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_USER_MODE = 0x8002;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    public WinAnnotationHost(IDisplayProvider displays) => _displays = displays;

    public bool IsSupported => true;
    public bool IsDrawing => _drawing;
    public bool HasStrokes { get { lock (_lock) return _strokes.Count > 0; } }
    public event Action<bool>? DrawingChanged;

    public void StartDrawing()
    {
        lock (_lock)
        {
            _drawing = true;
            if (_hwnd != IntPtr.Zero)
            {
                PostMessageW(_hwnd, WM_USER_MODE, new IntPtr(1), IntPtr.Zero);
                DrawingChanged?.Invoke(true);
                return;
            }
            var ready = new ManualResetEventSlim(false);
            _thread = new Thread(() => RunLoop(ready)) { IsBackground = true, Name = "NanoSky Annotation" };
            if (OperatingSystem.IsWindows()) _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait(1500);
            ready.Dispose();
        }
        DrawingChanged?.Invoke(true);
    }

    public void StopDrawing()
    {
        bool hadDrawing;
        bool hasStrokes;
        lock (_lock)
        {
            hadDrawing = _drawing;
            _drawing = false;
            _mouseDown = false;
            hasStrokes = _strokes.Count > 0;
            if (_hwnd != IntPtr.Zero && hasStrokes)
                PostMessageW(_hwnd, WM_USER_MODE, IntPtr.Zero, IntPtr.Zero);
        }
        if (hadDrawing) DrawingChanged?.Invoke(false);
        if (!hasStrokes) DestroyOverlayThread();
    }

    public void Clear()
    {
        bool wasDrawing;
        lock (_lock)
        {
            wasDrawing = _drawing;
            _drawing = false;
            _mouseDown = false;
            _strokes.Clear();
        }
        DestroyOverlayThread();
        if (wasDrawing) DrawingChanged?.Invoke(false);
    }

    public IReadOnlyList<IReadOnlyList<(int X, int Y)>> SnapshotPhysical()
    {
        lock (_lock)
            return _strokes.Select(s => (IReadOnlyList<(int X, int Y)>)s.ToArray()).ToList();
    }

    private void DestroyOverlayThread()
    {
        uint tid;
        lock (_lock)
        {
            tid = _threadId;
            _threadId = 0;
            _hwnd = IntPtr.Zero;
            _thread = null;
        }
        if (tid != 0) PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private void RunLoop(ManualResetEventSlim ready)
    {
        var d = _displays.GetSelectedDisplay(0);
        _ox = d.X; _oy = d.Y;
        _w = Math.Max(1, d.Width);
        _h = Math.Max(1, d.Height);
        var clsName = $"NanoSkyAnnot_{Environment.TickCount64}";
        var buffer = new byte[_w * _h * 4];

        WndProcDelegate proc = (hwnd, msg, wp, lp) =>
        {
            switch (msg)
            {
                case WM_USER_MODE:
                    SetClickThrough(hwnd, wp == IntPtr.Zero);
                    Redraw(hwnd, buffer, drawAlphaBg: wp != IntPtr.Zero);
                    if (wp != IntPtr.Zero) SetForegroundWindow(hwnd);
                    return IntPtr.Zero;

                case WM_LBUTTONDOWN when _drawing:
                {
                    _mouseDown = true;
                    SetCapture(hwnd);
                    var (px, py) = PointFromLParam(lp);
                    lock (_lock) _strokes.Add([( _ox + px, _oy + py)]);
                    Redraw(hwnd, buffer, drawAlphaBg: true);
                    return IntPtr.Zero;
                }
                case WM_MOUSEMOVE when _drawing && _mouseDown:
                {
                    var (px, py) = PointFromLParam(lp);
                    int gx = _ox + px, gy = _oy + py;
                    bool added = false;
                    lock (_lock)
                    {
                        if (_strokes.Count > 0)
                        {
                            var last = _strokes[^1][^1];
                            if (Math.Abs(gx - last.X) + Math.Abs(gy - last.Y) >= 4)
                            {
                                _strokes[^1].Add((gx, gy));
                                added = true;
                            }
                        }
                    }
                    if (added) Redraw(hwnd, buffer, drawAlphaBg: true);
                    return IntPtr.Zero;
                }
                case WM_LBUTTONUP:
                    _mouseDown = false;
                    ReleaseCapture();
                    return IntPtr.Zero;

                case WM_RBUTTONDOWN when _drawing:
                    lock (_lock) { if (_strokes.Count > 0) _strokes.RemoveAt(_strokes.Count - 1); }
                    Redraw(hwnd, buffer, drawAlphaBg: true);
                    return IntPtr.Zero;

                case WM_KEYDOWN when wp.ToInt32() == 0x1B /*VK_ESCAPE*/ && _drawing:
                    StopDrawing();
                    return IntPtr.Zero;
            }
            return DefWindowProcW(hwnd, msg, wp, lp);
        };

        var wc = new WNDCLASSEXW
        {
            cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32515) /*IDC_CROSS*/),
            lpszClassName = clsName
        };
        RegisterClassExW(ref wc);

        const uint exStyle = 0x00080000u /*LAYERED*/ | 0x00000008u /*TOPMOST*/ | 0x00000080u /*TOOLWINDOW*/;
        var hwnd = CreateWindowExW(exStyle, clsName, "NanoSkyAnnotation", 0x80000000u /*WS_POPUP*/,
            _ox, _oy, _w, _h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        lock (_lock)
        {
            _threadId = GetCurrentThreadId();
            _hwnd = hwnd;
        }
        ready.Set();

        if (hwnd != IntPtr.Zero)
        {
            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            ShowWindow(hwnd, 5 /*SW_SHOW*/);
            SetForegroundWindow(hwnd);
            Redraw(hwnd, buffer, drawAlphaBg: true);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
            DestroyWindow(hwnd);
        }
        UnregisterClassW(clsName, wc.hInstance);
        GC.KeepAlive(proc);
    }

    private void Redraw(IntPtr hwnd, byte[] bgra, bool drawAlphaBg)
    {
        Array.Clear(bgra, 0, bgra.Length);
        if (drawAlphaBg)
        {
            // Alpha=1 across surface so Win32 hit-tests mouse drags while drawing.
            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 1;
        }
        IReadOnlyList<IReadOnlyList<(int X, int Y)>> snap;
        lock (_lock) snap = _strokes.Select(s => (IReadOnlyList<(int X, int Y)>)s.ToArray()).ToList();
        ImageOverlayDrawer.DrawStrokesBgra(bgra, _w, _h, snap, _w, _h, _ox, _oy);
        WinLayeredHelper.BlitBgraToLayered(hwnd, _ox, _oy, _w, _h, bgra);
    }

    private static (int X, int Y) PointFromLParam(IntPtr lp)
    {
        long v = lp.ToInt64();
        return ((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
    }

    private static void SetClickThrough(IntPtr hwnd, bool on)
    {
        int ex = GetWindowLongW(hwnd, -20);
        SetWindowLongW(hwnd, -20, on ? ex | 0x20 : ex & ~0x20);
    }

    public void Dispose() => Clear();
}

internal static class WinLayeredHelper
{
    public static void BlitBgraToLayered(IntPtr hwnd, int x, int y, int w, int h, byte[] bgra)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        try
        {
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            IntPtr hBmp = CreateDIBSection(screenDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return;
            IntPtr old = SelectObject(memDc, hBmp);
            try
            {
                Marshal.Copy(bgra, 0, bits, w * h * 4);
                var ptDst = new POINT { X = x, Y = y };
                var sz = new SIZE { CX = w, CY = h };
                var ptSrc = new POINT { X = 0, Y = 0 };
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /*AC_SRC_ALPHA*/ };
                UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, 2 /*ULW_ALPHA*/);
            }
            finally
            {
                SelectObject(memDc, old);
                DeleteObject(hBmp);
            }
        }
        finally
        {
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
}

internal delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct WNDCLASSEXW
{
    public int cbSize;
    public uint style;
    public IntPtr lpfnWndProc;
    public int cbClsExtra, cbWndExtra;
    public IntPtr hInstance, hIcon, hCursor, hbrBackground;
    public string? lpszMenuName, lpszClassName;
    public IntPtr hIconSm;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MSG
{
    public IntPtr hwnd;
    public uint message;
    public IntPtr wParam, lParam;
    public uint time;
    public int ptX, ptY;
}

internal static class Win32WndImports
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] public static extern IntPtr DispatchMessageW(ref MSG lpMsg);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] public static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string? lpModuleName);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
}
#endif
