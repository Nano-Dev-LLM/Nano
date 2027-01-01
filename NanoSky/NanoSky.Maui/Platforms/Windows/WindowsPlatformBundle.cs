#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using NanoSky.Abstractions;
using NanoSky.Models;
using NanoSky.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using DisplayInfo = NanoSky.Abstractions.DisplayInfo;
using Launcher = NanoSky.Services.Launcher;

namespace NanoSky.Maui.Platforms.Windows;

/// <summary>
/// Full-parity pure Win32 + WinRT + COM UIA3 Windows platform bundle (ZERO WPF, ZERO WinForms, ZERO System.Drawing).
/// Restores ALL WPF/SkyDive desktop capabilities with low CPU & memory:
/// - UIA3 COM scanning + taskbar icons + unnamed Gmail checkboxes
/// - Red annotation burning + cyan labeled coordinate grids via ImageOverlayDrawer
/// - On-demand click-through highlight overlay & red drawing canvas (0 idle threads/CPU)
/// - winmm.dll waveIn mic capture + waveOut 24 kHz duplex audio player
/// - On-demand WH_MOUSE_LL / WH_KEYBOARD_LL takeover guard + Ctrl+Shift+Space hotkey
/// - Smooth cursor glide, browser-smart navigation (Ctrl+L/T/N), WDA_EXCLUDEFROMCAPTURE, DPAPI secrets
/// </summary>
public static class WindowsPlatformBundle
{
    public static NanoSky.Maui.Services.PlatformBundle Create()
    {
        var displays = new WinDisplayProvider();
        var capture = new WinScreenCapture(displays);
        var input = new WinDesktopInput(displays);
        var a11y = new WinAccessibilityProvider();
        var secrets = new WinDpapiSecretProtector();
        var mic = new WinMicRecorder();
        var player = new WinLiveAudioPlayer();
        var overlay = new WinOverlayHost(displays);
        var annotation = new WinAnnotationHost(displays);
        var guard = new WinInterruptGuard();
        var hooks = new WinDesktopHooks(displays, input, guard, annotation);
        return new NanoSky.Maui.Services.PlatformBundle(
            displays, capture, input, a11y, secrets, hooks, mic, player, overlay, annotation, guard);
    }

    internal sealed class WinDisplayProvider : IDisplayProvider
    {
        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        public IReadOnlyList<DisplayInfo> GetDisplays()
        {
            using var _ = WinDpiScope.Enter();
            var list = new List<DisplayInfo>();
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
                {
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfoW(hMon, ref mi))
                    {
                        bool primary = (mi.dwFlags & 1) != 0;
                        int w = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left);
                        int h = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                        int idx = list.Count;
                        list.Add(new DisplayInfo(idx,
                            primary ? $"Display {idx + 1} (Primary • {w}×{h})" : $"Display {idx + 1} ({w}×{h})",
                            mi.rcMonitor.Left, mi.rcMonitor.Top, w, h, primary));
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            if (list.Count == 0)
            {
                int w = Math.Max(1, GetSystemMetrics(0));
                int h = Math.Max(1, GetSystemMetrics(1));
                list.Add(new DisplayInfo(0, $"Display 1 (Primary • {w}×{h})", 0, 0, w, h, true));
            }
            return list;
        }

        public DisplayInfo GetSelectedDisplay(int index)
        {
            var all = GetDisplays();
            if (index >= 0 && index < all.Count) return all[index];
            return all.FirstOrDefault(d => d.IsPrimary) ?? all[0];
        }

        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    }

    internal readonly struct WinDpiScope : IDisposable
    {
        private readonly IntPtr _prev;
        private WinDpiScope(IntPtr prev) => _prev = prev;
        public static WinDpiScope Enter()
        {
            try { return new WinDpiScope(SetThreadDpiAwarenessContext(new IntPtr(-4))); }
            catch { return new WinDpiScope(IntPtr.Zero); }
        }
        public void Dispose()
        {
            if (_prev != IntPtr.Zero)
            {
                try { SetThreadDpiAwarenessContext(_prev); } catch { }
            }
        }
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    }

    internal sealed class WinScreenCapture : IScreenCapture
    {
        private readonly IDisplayProvider _displays;
        private static readonly object CaptureLock = new();
        private static byte[] _captureBgra = Array.Empty<byte>();
        public WinScreenCapture(IDisplayProvider displays) => _displays = displays;

        public CaptureResult Capture(SteeringSpeed speed, IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes = null, bool drawGrid = false, int? maxLongEdge = null, long? jpegQuality = null, int displayIndex = 0)
        {
            using var _ = WinDpiScope.Enter();
            var d = _displays.GetSelectedDisplay(displayIndex);
            double longEdge = Math.Max(d.Width, d.Height);
            double scale = maxLongEdge is int edge
                ? Math.Min(1.0, edge / longEdge)
                : speed == SteeringSpeed.Fastest
                    ? Math.Min(1.0, 960.0 / longEdge)
                    : Math.Min(1.0, 1280.0 / longEdge);
            int outW = Math.Max(1, (int)Math.Round(d.Width * scale));
            int outH = Math.Max(1, (int)Math.Round(d.Height * scale));
            double q = (jpegQuality ?? (speed == SteeringSpeed.Fastest ? 55L : 72L)) / 100.0;

            var bytes = CaptureRectJpeg(d.X, d.Y, d.Width, d.Height, outW, outH, q, strokes, drawGrid, gridStep: 100);
            return new CaptureResult(bytes, "image/jpeg", d.Width, d.Height, outW, outH, d.X, d.Y);
        }

        public (CaptureResult Shot, int OriginX, int OriginY) CaptureRegion(int x, int y, int w, int h, bool drawGrid, int displayIndex = 0)
        {
            using var _ = WinDpiScope.Enter();
            var d = _displays.GetSelectedDisplay(displayIndex);
            w = Math.Clamp(w, 64, d.Width);
            h = Math.Clamp(h, 64, d.Height);
            x = Math.Clamp(x, d.X, d.X + d.Width - w);
            y = Math.Clamp(y, d.Y, d.Y + d.Height - h);
            var bytes = CaptureRectJpeg(x, y, w, h, w, h, 0.90, strokes: null, drawGrid, gridStep: 50);
            return (new CaptureResult(bytes, "image/jpeg", w, h, w, h, x, y), x, y);
        }

        private static byte[] CaptureRectJpeg(
            int sx, int sy, int sw, int sh, int dw, int dh, double quality,
            IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes, bool drawGrid, int gridStep)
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
                        biWidth = dw,
                        biHeight = -dh, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0 // BI_RGB
                    }
                };
                IntPtr hBmp = CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return Array.Empty<byte>();
                IntPtr old = SelectObject(memDc, hBmp);
                try
                {
                    if (sw == dw && sh == dh)
                    {
                        BitBlt(memDc, 0, 0, dw, dh, screenDc, sx, sy, 0x00CC0020 /*SRCCOPY*/);
                    }
                    else
                    {
                        // COLORONCOLOR is 5-10x faster on CPU than HALFTONE.
                        SetStretchBltMode(memDc, 3);
                        StretchBlt(memDc, 0, 0, dw, dh, screenDc, sx, sy, sw, sh, 0x00CC0020);
                    }

                    int byteCount = dw * dh * 4;
                    lock (CaptureLock)
                    {
                        if (_captureBgra.Length != byteCount)
                            _captureBgra = new byte[byteCount];
                        Marshal.Copy(bits, _captureBgra, 0, byteCount);

                        // Burn red user drawings and/or cyan coordinate grid directly onto BGRA buffer (zero System.Drawing).
                        if (strokes is { Count: > 0 })
                            ImageOverlayDrawer.DrawStrokesBgra(_captureBgra, dw, dh, strokes, sw, sh, sx, sy);
                        if (drawGrid)
                            ImageOverlayDrawer.DrawGridBgra(_captureBgra, dw, dh, gridStep);

                        return EncodeJpegWinRt(_captureBgra, dw, dh, quality);
                    }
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

        private static byte[] EncodeJpegWinRt(byte[] bgra, int w, int h, double quality)
        {
            using var stream = new InMemoryRandomAccessStream();
            var props = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue((float)Math.Clamp(quality, 0.2, 1.0), global::Windows.Foundation.PropertyType.Single) }
            };
            var enc = BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, props).AsTask().GetAwaiter().GetResult();
            enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bgra);
            enc.FlushAsync().AsTask().GetAwaiter().GetResult();

            var size = (int)stream.Size;
            var outBytes = new byte[size];
            stream.Seek(0);
            using var reader = new DataReader(stream);
            reader.LoadAsync((uint)size).AsTask().GetAwaiter().GetResult();
            reader.ReadBytes(outBytes);
            return outBytes;
        }

        internal static void TrimIdleBuffer()
        {
            lock (CaptureLock)
            {
                if (_captureBgra.Length > 0)
                    _captureBgra = Array.Empty<byte>();
            }
        }
    }

    internal sealed class WinDesktopInput : IDesktopInput
    {
        private readonly IDisplayProvider _displays;
        public MouseSpeed Speed { get; set; } = MouseSpeed.Normal;
        public IntPtr OwnWindowHandle { get; set; }

        public WinDesktopInput(IDisplayProvider displays) => _displays = displays;

        private static void MoveCursorExact(int x, int y)
        {
            using var _ = WinDpiScope.Enter();
            SetCursorPos(x, y);
            if (!GetCursorPos(out var pt) || Math.Abs(pt.X - x) > 2 || Math.Abs(pt.Y - y) > 2)
            {
                int vx = GetSystemMetrics(76 /*SM_XVIRTUALSCREEN*/);
                int vy = GetSystemMetrics(77 /*SM_YVIRTUALSCREEN*/);
                int vw = Math.Max(2, GetSystemMetrics(78 /*SM_CXVIRTUALSCREEN*/));
                int vh = Math.Max(2, GetSystemMetrics(79 /*SM_CYVIRTUALSCREEN*/));
                int dx = (int)Math.Round(((x - vx) * 65535.0) / (vw - 1));
                int dy = (int)Math.Round(((y - vy) * 65535.0) / (vh - 1));
                var move = new[]
                {
                    new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = 0x0001u | 0x4000u | 0x8000u /*MOVE|VIRTUALDESK|ABSOLUTE*/ } } }
                };
                SendInput(1, move, Marshal.SizeOf<INPUT>());
            }
        }

        public void MovePointer(int x, int y) => MoveCursorExact(x, y);

        public async Task MoveSmoothAsync(int x, int y, CancellationToken token)
        {
            using var _ = WinDpiScope.Enter();
            int ms = Speed switch { MouseSpeed.Slow => 700, MouseSpeed.Normal => 300, MouseSpeed.Fast => 120, _ => 0 };
            if (ms == 0 || !GetCursorPos(out var from)) { MoveCursorExact(x, y); return; }

            int steps = Math.Max(6, ms / 15);
            for (int i = 1; i <= steps; i++)
            {
                token.ThrowIfCancellationRequested();
                double t = i / (double)steps;
                double e = t * t * (3 - 2 * t);
                SetCursorPos((int)Math.Round(from.X + (x - from.X) * e), (int)Math.Round(from.Y + (y - from.Y) * e));
                await Task.Delay(Math.Max(1, ms / steps), token);
            }
            MoveCursorExact(x, y);
        }

        public void MoveAndClick(int x, int y)
        {
            MoveCursorExact(x, y);
            Thread.Sleep(24);
            Click(false, 1);
        }

        public void Click(bool right, int count)
        {
            using var _ = WinDpiScope.Enter();
            uint down = right ? 0x0008u : 0x0002u;
            uint up = right ? 0x0010u : 0x0004u;
            int sz = Marshal.SizeOf<INPUT>();
            var dnArr = new[] { new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = down } } } };
            var upArr = new[] { new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = up } } } };
            int clicks = Math.Max(1, count);
            bool hasPin = GetCursorPos(out var pin);
            int holdMs = clicks >= 2 ? 15 : 22;
            int gapMs = 30; // well within Windows GetDoubleClickTime() (default 500ms) with zero pixel drift
            for (int i = 0; i < clicks; i++)
            {
                if (hasPin && i > 0) SetCursorPos(pin.X, pin.Y);
                SendInput(1, dnArr, sz);
                Thread.Sleep(holdMs);
                SendInput(1, upArr, sz);
                if (i < clicks - 1) Thread.Sleep(gapMs);
            }
        }

        public void Drag(int x1, int y1, int x2, int y2)
        {
            using var _ = WinDpiScope.Enter();
            int sz = Marshal.SizeOf<INPUT>();
            var dn = new[] { new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = 0x0002u /*LEFTDOWN*/ } } } };
            var up = new[] { new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = 0x0004u /*LEFTUP*/ } } } };
            MoveCursorExact(x1, y1);
            Thread.Sleep(25);
            SendInput(1, dn, sz);
            Thread.Sleep(35);
            const int steps = 14;
            for (int i = 1; i <= steps; i++)
            {
                double t = i / (double)steps;
                int ix = (int)Math.Round(x1 + (x2 - x1) * t);
                int iy = (int)Math.Round(y1 + (y2 - y1) * t);
                MoveCursorExact(ix, iy);
                Thread.Sleep(12);
            }
            MoveCursorExact(x2, y2);
            Thread.Sleep(25);
            SendInput(1, up, sz);
            Thread.Sleep(20);
        }

        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);

        public async Task ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken token)
        {
            using var _ = WinDpiScope.Enter();
            var d = _displays.GetSelectedDisplay(0);
            var fg = GetForegroundWindow();
            if (fg == OwnWindowHandle)
            {
                var cands = WinUiAutomationScanner.CandidateWindows(1);
                if (cands.Count > 0) fg = cands[0];
            }
            var targetRect = GetWindowRect(fg, out var r)
                ? new ScreenRect(r.Left, r.Top, r.Right, r.Bottom)
                : default;
            var barRect = OwnWindowHandle != IntPtr.Zero && GetWindowRect(OwnWindowHandle, out var br)
                ? new ScreenRect(br.Left, br.Top, br.Right, br.Bottom)
                : default;
            var plan = ScrollPlanner.Plan(
                x, y, deltaX, deltaY,
                targetRect,
                isBrowser: WinUiAutomationScanner.IsBrowser(fg),
                overlayBar: barRect,
                displayBounds: new ScreenRect(d.X, d.Y, d.X + d.Width, d.Y + d.Height));

            await MoveSmoothAsync(plan.TargetX, plan.TargetY, token);
            await Task.Delay(30, token);
            foreach (var notch in plan.VerticalNotches)
            {
                token.ThrowIfCancellationRequested();
                mouse_event(0x0800u /*MOUSEEVENTF_WHEEL*/, 0, 0, (uint)notch, UIntPtr.Zero);
                await Task.Delay(28, token);
            }
            foreach (var notch in plan.HorizontalNotches)
            {
                token.ThrowIfCancellationRequested();
                mouse_event(0x1000u /*MOUSEEVENTF_HWHEEL*/, 0, 0, (uint)notch, UIntPtr.Zero);
                await Task.Delay(28, token);
            }
        }

        public bool PressKeys(string? combo)
        {
            if (!KeyCombo.TryParseSequence(combo, out var chords) || chords.Length == 0) return false;
            const uint ExtendedKey = 0x0001u;
            const uint KeyUp = 0x0002u;

            for (int c = 0; c < chords.Length; c++)
            {
                var parsed = chords[c];
                foreach (var mod in parsed.Modifiers)
                {
                    byte mScan = (byte)MapVirtualKeyW(mod, 0);
                    keybd_event(mod, mScan, mod == 0x5B ? ExtendedKey : 0u, UIntPtr.Zero);
                }
                if (parsed.Modifiers.Length > 0) Thread.Sleep(14);

                byte kScan = (byte)MapVirtualKeyW(parsed.Key, 0);
                uint keyFlags = parsed.KeyExtended ? ExtendedKey : 0u;
                keybd_event(parsed.Key, kScan, keyFlags, UIntPtr.Zero);
                Thread.Sleep(14);
                keybd_event(parsed.Key, kScan, keyFlags | KeyUp, UIntPtr.Zero);
                if (parsed.Modifiers.Length > 0) Thread.Sleep(12);

                for (int i = parsed.Modifiers.Length - 1; i >= 0; i--)
                {
                    var mod = parsed.Modifiers[i];
                    byte mScan = (byte)MapVirtualKeyW(mod, 0);
                    keybd_event(mod, mScan, (mod == 0x5B ? ExtendedKey : 0u) | KeyUp, UIntPtr.Zero);
                }
                if (c < chords.Length - 1) Thread.Sleep(110);
            }
            return true;
        }

        public void TypeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var inputs = new List<INPUT>(text.Length * 2);
            foreach (char ch in text)
            {
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    inputs.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x0D /*VK_RETURN*/ } } });
                    inputs.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x0D, dwFlags = 0x0002 /*KEYUP*/ } } });
                }
                else if (ch == '\t')
                {
                    inputs.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x09 /*VK_TAB*/ } } });
                    inputs.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x09, dwFlags = 0x0002 /*KEYUP*/ } } });
                }
                else
                {
                    inputs.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = 0x0004 /*KEYEVENTF_UNICODE*/ } } });
                    inputs.Add(new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = 0x0006 /*UNICODE|KEYUP*/ } } });
                }
            }
            if (inputs.Count > 0)
                SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
    }

    internal sealed class WinAccessibilityProvider : IAccessibilityProvider
    {
        public Task<UiSnapshot> GetSnapshotAsync(int displayIndex, CancellationToken token)
        {
            return Task.Run(() =>
            {
                var wins = WinUiAutomationScanner.CandidateWindows(1);
                var hwnd = wins.Count > 0 ? wins[0] : GetForegroundWindow();
                var title = WinWindowUtil.GetTitle(hwnd);
                var procName = WinWindowUtil.GetProcessName(hwnd);
                var list = WinUiAutomationScanner.ScanWithRetry(hwnd, WinUiAutomationScanner.IsBrowser(hwnd) ? 220 : 120).ToList();

                // Append taskbar buttons so "click the Start icon" / "click Chrome" are real targets.
                int id = list.Count;
                foreach (var t in WinUiAutomationScanner.GetTaskbarIcons())
                {
                    var name = string.IsNullOrWhiteSpace(t.Name) ? t.AutomationId : t.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                        list.Add(new UiElement(++id, "taskbar", name, t.X, t.Y, t.Width, t.Height));
                }

                return new UiSnapshot(title, procName, hwnd, list);
            }, token);
        }
    }

    internal sealed class WinDpapiSecretProtector : ISecretProtector
    {
        private const string Prefix = "dpapi:";
        public string Protect(string? plain)
        {
            if (string.IsNullOrEmpty(plain) || plain.StartsWith(Prefix, StringComparison.Ordinal)) return plain ?? "";
            try
            {
                var bytes = Encoding.UTF8.GetBytes(plain);
                var inB = ToBlob(bytes);
                try
                {
                    if (!CryptProtectData(ref inB, "NanoSkyKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var outB)) return plain;
                    try { return Prefix + Convert.ToBase64String(FromBlob(outB)); }
                    finally { LocalFree(outB.pbData); }
                }
                finally { Marshal.FreeHGlobal(inB.pbData); }
            }
            catch { return plain; }
        }

        public string Unprotect(string? stored)
        {
            if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored ?? "";
            try
            {
                var enc = Convert.FromBase64String(stored[Prefix.Length..]);
                var inB = ToBlob(enc);
                try
                {
                    if (!CryptUnprotectData(ref inB, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var outB)) return "";
                    try { return Encoding.UTF8.GetString(FromBlob(outB)); }
                    finally { LocalFree(outB.pbData); }
                }
                finally { Marshal.FreeHGlobal(inB.pbData); }
            }
            catch { return ""; }
        }

        private static DATA_BLOB ToBlob(byte[] d) { var p = Marshal.AllocHGlobal(d.Length); Marshal.Copy(d, 0, p, d.Length); return new DATA_BLOB { cbData = d.Length, pbData = p }; }
        private static byte[] FromBlob(DATA_BLOB b) { var a = new byte[b.cbData]; Marshal.Copy(b.pbData, a, 0, b.cbData); return a; }

        [StructLayout(LayoutKind.Sequential)] private struct DATA_BLOB { public int cbData; public IntPtr pbData; }
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? descr, IntPtr entropy, IntPtr res, IntPtr prompt, uint flags, out DATA_BLOB pDataOut);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr descr, IntPtr entropy, IntPtr res, IntPtr prompt, uint flags, out DATA_BLOB pDataOut);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr hMem);
    }

    internal sealed class WinDesktopHooks : INativeDesktopHooks
    {
        private readonly IDisplayProvider _displays;
        private readonly WinDesktopInput _input;
        private readonly IInterruptGuard _guard;
        private readonly IAnnotationHost _annotation;
        private IntPtr _ownHwnd;
        private static long _lastTrimTick;
        private static readonly object SigLock = new();
        private static IntPtr _sigDc, _sigBmp, _sigOld, _sigBits;
        private static byte[]? _sigBgra;

        public WinDesktopHooks(IDisplayProvider displays, WinDesktopInput input, IInterruptGuard guard, IAnnotationHost annotation)
        {
            _displays = displays;
            _input = input;
            _guard = guard;
            _annotation = annotation;
            _guard.IgnoreMouseAt = (x, y) => IsPointOverBar(x, y) || _annotation.IsDrawing;
        }

        public bool SupportsDesktopAutomation => true;
        public string PlatformName => "Windows";

        public void AttachHostWindow(IntPtr hwnd)
        {
            _ownHwnd = hwnd;
            _input.OwnWindowHandle = hwnd;
            WinUiAutomationScanner.SetOwnWindowHandle(hwnd);
            _guard.AttachHostWindow(hwnd);
        }

        public void ExcludeFromCapture(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try { SetWindowDisplayAffinity(hwnd, 0x11 /*WDA_EXCLUDEFROMCAPTURE*/); } catch { }
        }

        public IReadOnlyList<TaskbarIconInfo> GetTaskbarIcons() => WinUiAutomationScanner.GetTaskbarIcons();
        public IReadOnlyList<IntPtr> CandidateWindows(int max = 5) => WinUiAutomationScanner.CandidateWindows(max);
        public IReadOnlyList<UiElement> ScanWindow(IntPtr hwnd, int max = 120) => WinUiAutomationScanner.ScanWithRetry(hwnd, max);
        public string DescribeWindow(IntPtr hwnd) => WinUiAutomationScanner.Describe(hwnd);

        public void SetMouseSpeed(MouseSpeed speed) => _input.Speed = speed;
        public Task MoveSmoothAsync(int x, int y, CancellationToken ct) => _input.MoveSmoothAsync(x, y, ct);
        public void SetCursorPosition(int x, int y) => SetCursorPos(x, y);
        public (int X, int Y) GetCursorPosition()
        {
            using var _ = WinDpiScope.Enter();
            return GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
        }

        public bool IsPointOverBar(int x, int y)
        {
            using var _ = WinDpiScope.Enter();
            if (_ownHwnd == IntPtr.Zero || !GetWindowRect(_ownHwnd, out var r)) return false;
            return x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;
        }

        public void SetBarClickThrough(bool on)
        {
            if (_ownHwnd == IntPtr.Zero) return;
            int ex = GetWindowLongW(_ownHwnd, -20);
            SetWindowLongW(_ownHwnd, -20, on ? ex | 0x20 : ex & ~0x20);
        }

        public void FocusTargetWindow()
        {
            if (!IsOwnWindowFocused()) return;
            var targets = WinUiAutomationScanner.CandidateWindows(1);
            if (targets.Count > 0) WinUiAutomationScanner.BringToFront(targets[0]);
        }

        public bool FocusWindowAtPoint(int x, int y)
        {
            try
            {
                using var _ = WinDpiScope.Enter();
                var h = WindowFromPoint(new POINT { X = x, Y = y });
                if (h == IntPtr.Zero) return false;
                var root = GetAncestor(h, 2 /*GA_ROOT*/);
                if (root == IntPtr.Zero) root = h;
                if (root == _ownHwnd) return false;
                GetWindowThreadProcessId(root, out uint pid);
                if (pid == (uint)Environment.ProcessId) return false;
                if (GetForegroundWindow() == root) return false;
                return WinUiAutomationScanner.BringToFront(root);
            }
            catch { return false; }
        }

        public bool IsOwnWindowFocused()
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            if (_ownHwnd != IntPtr.Zero && fg == _ownHwnd) return true;
            GetWindowThreadProcessId(fg, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }

        public bool SwitchToWindow(string query) => SwitchToWindow(query, ordinal: 1, fromRight: false);

        public bool SwitchToWindow(string query, int ordinal, bool fromRight)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;
            var matches = WinUiAutomationScanner.FindWindows(query.Trim(), includeMinimized: true);
            if (matches.Count == 0) return false;
            var ordered = matches.Count > 1
                ? matches.OrderBy(w => w.IsMinimized ? 1 : 0).ThenBy(w => w.Left).ToList()
                : matches.ToList();
            if (fromRight) ordered.Reverse();
            int idx = Math.Clamp(Math.Max(1, ordinal) - 1, 0, ordered.Count - 1);
            return WinUiAutomationScanner.BringToFront(ordered[idx].Hwnd);
        }

        public async Task<(bool Success, string Message)> RestoreTaskbarWindowAsync(
            string? appQuery, int ordinal, bool fromRight, CancellationToken ct)
        {
            int ord = Math.Max(1, ordinal);
            string label = string.IsNullOrWhiteSpace(appQuery) ? "window" : appQuery.Trim();
            _guard.Disarm();

            try
            {
                // 1) If a taskbar thumbnail strip is already visible (e.g., user hovered Visual Studio), pick from it directly.
                var thumbs = WinUiAutomationScanner.GetTaskbarThumbnailItems(appQuery);
                if (thumbs.Count == 0 && !string.IsNullOrWhiteSpace(appQuery))
                {
                    // 2) Try clicking/hovering the matching pinned taskbar icon to reveal grouped multi-solution previews.
                    var icons = WinUiAutomationScanner.GetTaskbarIcons();
                    var norm = appQuery.Trim().ToLowerInvariant();
                    var icon = icons.FirstOrDefault(i =>
                        i.Name.Contains(norm, StringComparison.OrdinalIgnoreCase) ||
                        i.AutomationId.Contains(norm, StringComparison.OrdinalIgnoreCase) ||
                        (norm.Contains("visual studio") && (i.Name.Contains("Visual Studio", StringComparison.OrdinalIgnoreCase) || i.AutomationId.Contains("devenv", StringComparison.OrdinalIgnoreCase))));
                    if (icon is not null && icon.Width > 0)
                    {
                        int ix = icon.X + icon.Width / 2;
                        int iy = icon.Y + icon.Height / 2;
                        await _input.MoveSmoothAsync(ix, iy, ct);
                        await Task.Delay(520, ct);
                        thumbs = WinUiAutomationScanner.GetTaskbarThumbnailItems(appQuery);
                        if (thumbs.Count == 0)
                        {
                            _input.MoveAndClick(ix, iy);
                            await Task.Delay(420, ct);
                            thumbs = WinUiAutomationScanner.GetTaskbarThumbnailItems(appQuery);
                        }
                    }
                }

                if (thumbs.Count > 0)
                {
                    var orderedThumbs = fromRight ? thumbs.Reverse().ToList() : thumbs.ToList();
                    int ti = Math.Clamp(ord - 1, 0, orderedThumbs.Count - 1);
                    var pick = orderedThumbs[ti];
                    _input.MoveAndClick(pick.X + pick.Width / 2, pick.Y + pick.Height / 2);
                    await Task.Delay(260, ct);
                    return (true, $"Restored {label} (#{ord} from {(fromRight ? "right" : "left")}: “{pick.Name}”).");
                }

                // 3) Fallback: enumerate matching open/minimized OS windows directly and restore the requested ordinal.
                var wins = WinUiAutomationScanner.FindWindows(appQuery, includeMinimized: true);
                if (wins.Count == 0)
                    return (false, $"No open taskbar windows matched “{label}”.");

                // Order left-to-right across screen (minimized windows keep deterministic order by handle/title).
                var ordered = wins
                    .OrderBy(w => w.IsMinimized ? 1 : 0)
                    .ThenBy(w => w.Left)
                    .ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (fromRight) ordered.Reverse();
                int idx = Math.Clamp(ord - 1, 0, ordered.Count - 1);
                var target = ordered[idx];
                bool ok = WinUiAutomationScanner.BringToFront(target.Hwnd);
                return (ok, ok
                    ? $"Restored {label} (#{ord} from {(fromRight ? "right" : "left")}: “{target.Title}”)."
                    : $"Could not bring “{target.Title}” to the front.");
            }
            finally
            {
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
            }
        }

        private async Task<(bool Ok, IntPtr Hwnd, string ProcName, string Title, EditorShortcutProfile Profile, string Error)> FocusEditorTargetAsync(
            string? windowQuery, CancellationToken ct)
        {
            string activeProc = "";
            string activeTitle = "";
            IntPtr targetHwnd = IntPtr.Zero;

            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                var wins = WinUiAutomationScanner.FindWindows(windowQuery, includeMinimized: true);
                if (wins.Count > 0)
                {
                    targetHwnd = wins[0].Hwnd;
                    activeProc = wins[0].ProcessName;
                    activeTitle = wins[0].Title;
                    WinUiAutomationScanner.BringToFront(targetHwnd);
                    await Task.Delay(240, ct);
                }
                else
                {
                    FocusTargetWindow();
                    await Task.Delay(150, ct);
                }
            }
            else
            {
                FocusTargetWindow();
                await Task.Delay(150, ct);
                if (IsOwnWindowFocused())
                {
                    var editors = WinUiAutomationScanner.FindWindows("editor", includeMinimized: false);
                    if (editors.Count > 0)
                    {
                        targetHwnd = editors[0].Hwnd;
                        activeProc = editors[0].ProcessName;
                        activeTitle = editors[0].Title;
                        WinUiAutomationScanner.BringToFront(targetHwnd);
                        await Task.Delay(240, ct);
                    }
                }
            }

            if (IsOwnWindowFocused())
                return (false, IntPtr.Zero, "", "", EditorShortcutProfile.Resolve(null, null, false), "Refused to modify code inside Nano itself.");

            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero) targetHwnd = fg;
            if (string.IsNullOrEmpty(activeProc) && targetHwnd != IntPtr.Zero)
                activeProc = WinWindowUtil.GetProcessName(targetHwnd);
            if (string.IsNullOrEmpty(activeTitle) && targetHwnd != IntPtr.Zero)
                activeTitle = WinWindowUtil.GetTitle(targetHwnd);

            var profile = EditorShortcutProfile.Resolve(activeProc, activeTitle, isMac: false);

            // Ensure keyboard focus lands on the actual code/text surface (not Solution Explorer, Output, or Error List).
            if (targetHwnd != IntPtr.Zero)
            {
                var (focused, cx, cy) = WinUiAutomationScanner.FocusEditorSurface(targetHwnd, activeProc);
                if (!focused && cx > 0 && cy > 0 && !IsPointOverBar(cx, cy))
                {
                    _input.MoveAndClick(cx, cy);
                    await Task.Delay(110, ct);
                }
                else if (focused)
                {
                    await Task.Delay(80, ct);
                }
            }

            return (true, targetHwnd, activeProc, activeTitle, profile, string.Empty);
        }

        private async Task GoToLineAsync(EditorShortcutProfile profile, int lineNumber, CancellationToken ct)
        {
            _input.PressKeys(profile.GoToLine);
            await Task.Delay(profile.EditorId is "vscode" or "sublime" ? 280 : 250, ct);
            _input.PressKeys("ctrl+a");
            await Task.Delay(40, ct);
            _input.TypeText(profile.LineNumberPrefix + lineNumber.ToString());
            await Task.Delay(85, ct);
            _input.PressKeys("enter");
            await Task.Delay(220, ct);
        }

        private async Task<bool> PasteTextWithRetriesAsync(string text, CancellationToken ct)
        {
            var crlf = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (SetClipboardText(crlf))
                {
                    await Task.Delay(75, ct);
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(170, ct);
                    return true;
                }
                await Task.Delay(60, ct);
            }
            return false;
        }

        private static string? InferLanguageFromFileName(string? fileName, string? explicitLanguage)
        {
            if (!string.IsNullOrWhiteSpace(explicitLanguage)) return explicitLanguage;
            var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            return ext switch
            {
                ".cs" or ".csx" => "csharp",
                ".ts" or ".tsx" => "typescript",
                ".js" or ".jsx" or ".mjs" => "javascript",
                ".py" => "python",
                ".java" => "java",
                ".cpp" or ".cc" or ".cxx" or ".h" or ".hpp" => "cpp",
                ".c" => "c",
                ".go" => "go",
                ".rs" => "rust",
                ".html" or ".htm" => "html",
                ".css" or ".scss" => "css",
                ".json" => "json",
                ".xml" or ".xaml" or ".csproj" => "xml",
                ".sql" => "sql",
                _ => null
            };
        }

        private static (int Line, int Col) OffsetToLineCol(string normalizedText, int index)
        {
            int clamped = Math.Clamp(index, 0, normalizedText.Length);
            int line = 1, col = 1;
            for (int i = 0; i < clamped; i++)
            {
                if (normalizedText[i] == '\n') { line++; col = 1; }
                else col++;
            }
            return (line, col);
        }

        private static int FindLineStartOffset(string normalizedText, int lineNumber)
        {
            if (lineNumber <= 1) return 0;
            int line = 1;
            for (int i = 0; i < normalizedText.Length; i++)
            {
                if (normalizedText[i] == '\n')
                {
                    line++;
                    if (line == lineNumber) return i + 1;
                }
            }
            return normalizedText.Length;
        }

        /// <summary>
        /// Native Visual Studio automation via Windows Running Object Table (!VisualStudio.DTE.*).
        /// Edits the active Visual Studio TextDocument directly (insert / replace / delete) inside a single UndoContext
        /// and invokes Edit.FormatDocument — immune to focus, Smart Home, and menu-bar timing issues across VS 2019/2022/2026+.
        /// </summary>
        private static (bool Handled, bool Success, string Message) TryEditVisualStudioViaDte(
            string mode,
            string code,
            int? lineNumber,
            int? endLineNumber,
            string? findText,
            string? language,
            bool format,
            IntPtr targetHwnd,
            string? windowQuery)
        {
            uint targetPid = 0;
            if (targetHwnd != IntPtr.Zero)
                GetWindowThreadProcessId(targetHwnd, out targetPid);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                IRunningObjectTable? rot = null;
                IBindCtx? bindCtx = null;
                IEnumMoniker? enumMon = null;
                try
                {
                    if (GetRunningObjectTable(0, out rot) != 0 || rot is null)
                        return (false, false, string.Empty);
                    if (CreateBindCtx(0, out bindCtx) != 0 || bindCtx is null)
                        return (false, false, string.Empty);
                    rot.EnumRunning(out enumMon);
                    if (enumMon is null)
                        return (false, false, string.Empty);

                    dynamic? exactDte = null;
                    dynamic? queryDte = null;
                    dynamic? fallbackDte = null;
                    var monikers = new IMoniker[1];
                    while (enumMon.Next(1, monikers, IntPtr.Zero) == 0)
                    {
                        var mon = monikers[0];
                        if (mon is null) continue;
                        try
                        {
                            mon.GetDisplayName(bindCtx, null, out string displayName);
                            if (string.IsNullOrEmpty(displayName) ||
                                !displayName.StartsWith("!VisualStudio.DTE.", StringComparison.OrdinalIgnoreCase))
                                continue;

                            uint monPid = 0;
                            int colon = displayName.LastIndexOf(':');
                            if (colon >= 0) uint.TryParse(displayName[(colon + 1)..], out monPid);

                            rot.GetObject(mon, out object comObj);
                            if (comObj is null) continue;
                            dynamic cand = comObj;

                            if (targetPid != 0 && monPid == targetPid)
                            {
                                exactDte = cand;
                                break;
                            }

                            if (!string.IsNullOrWhiteSpace(windowQuery) && queryDte is null)
                            {
                                string caption = "";
                                string docTitle = "";
                                try { caption = (string)cand.MainWindow.Caption; } catch { }
                                try { if (cand.ActiveDocument is not null) docTitle = (string)cand.ActiveDocument.Name; } catch { }
                                if (caption.Contains(windowQuery, StringComparison.OrdinalIgnoreCase) ||
                                    docTitle.Contains(windowQuery, StringComparison.OrdinalIgnoreCase))
                                    queryDte = cand;
                            }

                            if (fallbackDte is null)
                            {
                                try { if (cand.ActiveDocument is not null) fallbackDte = cand; } catch { }
                            }
                        }
                        catch { }
                        finally
                        {
                            try { Marshal.ReleaseComObject(mon); } catch { }
                        }
                    }

                    dynamic? dte = exactDte ?? queryDte ?? fallbackDte;
                    if (dte is null) return (false, false, string.Empty);

                    dynamic? activeDoc = dte.ActiveDocument;
                    if (activeDoc is null)
                        return (true, false, "Visual Studio has no active open code document.");

                    bool isReadOnly = false;
                    try { isReadOnly = (bool)activeDoc.ReadOnly; } catch { }
                    if (isReadOnly)
                        return (true, false, "The active Visual Studio document is read-only.");

                    dynamic? textDoc = activeDoc.Object("TextDocument");
                    if (textDoc is null)
                        return (false, false, string.Empty);

                    string docName = "";
                    try { docName = (string)activeDoc.Name; } catch { docName = "document"; }
                    var effectiveLang = InferLanguageFromFileName(docName, language);
                    string normalized = string.IsNullOrEmpty(code)
                        ? string.Empty
                        : CodeFormatter.NormalizeMultiLineCode(code, effectiveLang);
                    string crlf = normalized.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");

                    int totalLines = Math.Max(1, (int)textDoc.EndPoint.Line);
                    bool openedUndo = false;
                    try
                    {
                        if (!(bool)dte.UndoContext.IsOpen)
                        {
                            dte.UndoContext.Open("Nano Code Edit", false);
                            openedUndo = true;
                        }
                    }
                    catch { }

                    string summary;
                    try
                    {
                        if (mode == "insert")
                        {
                            if (lineNumber is int ln && ln > 0)
                            {
                                int targetLine = Math.Clamp(ln, 1, totalLines + 1);
                                if (targetLine <= totalLines)
                                {
                                    dynamic ep = textDoc.CreateEditPoint();
                                    ep.MoveToLineAndOffset(targetLine, 1);
                                    ep.Insert(crlf + "\r\n");
                                }
                                else
                                {
                                    dynamic ep = textDoc.EndPoint.CreateEditPoint();
                                    if ((int)ep.LineCharOffset > 1) ep.Insert("\r\n");
                                    ep.Insert(crlf + "\r\n");
                                }
                                summary = $"Inserted formatted {(effectiveLang ?? "code")} at line {targetLine} in Visual Studio ({docName}).";
                            }
                            else
                            {
                                dynamic sel = textDoc.Selection;
                                dynamic ep = sel.ActivePoint.CreateEditPoint();
                                if ((int)ep.LineCharOffset > 1 && normalized.Contains('\n'))
                                {
                                    ep.EndOfLine();
                                    ep.Insert("\r\n" + crlf);
                                }
                                else
                                {
                                    ep.Insert(crlf);
                                }
                                summary = $"Inserted formatted {(effectiveLang ?? "code")} in Visual Studio ({docName}).";
                            }
                        }
                        else if (mode == "replace")
                        {
                            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
                            {
                                dynamic fullStart = textDoc.StartPoint.CreateEditPoint();
                                string rawDoc = (string)fullStart.GetText(textDoc.EndPoint);
                                string normDoc = rawDoc.Replace("\r\n", "\n").Replace("\r", "\n");
                                string normFind = findText.Replace("\r\n", "\n").Replace("\r", "\n");
                                int searchFrom = lineNumber is int sln && sln > 1 ? FindLineStartOffset(normDoc, sln) : 0;
                                int idx = normDoc.IndexOf(normFind, searchFrom, StringComparison.Ordinal);
                                if (idx < 0) idx = normDoc.IndexOf(normFind, searchFrom, StringComparison.OrdinalIgnoreCase);
                                if (idx < 0 && searchFrom > 0) idx = normDoc.IndexOf(normFind, StringComparison.Ordinal);
                                if (idx < 0 && searchFrom > 0) idx = normDoc.IndexOf(normFind, StringComparison.OrdinalIgnoreCase);
                                if (idx < 0)
                                    return (true, false, $"Could not find '{findText}' in Visual Studio ({docName}).");

                                var (sLine, sCol) = OffsetToLineCol(normDoc, idx);
                                var (eLine, eCol) = OffsetToLineCol(normDoc, idx + normFind.Length);
                                dynamic epStart = textDoc.CreateEditPoint();
                                dynamic epEnd = textDoc.CreateEditPoint();
                                epStart.MoveToLineAndOffset(sLine, sCol);
                                epEnd.MoveToLineAndOffset(eLine, eCol);
                                epStart.ReplaceText(epEnd, crlf, 0);
                                summary = $"Replaced matched code in Visual Studio ({docName}).";
                            }
                            else if (lineNumber is int ln && ln > 0)
                            {
                                int sLine = Math.Clamp(ln, 1, totalLines);
                                int eLine = endLineNumber is int eln && eln >= sLine ? Math.Clamp(eln, sLine, totalLines) : sLine;
                                dynamic epStart = textDoc.CreateEditPoint();
                                dynamic epEnd = textDoc.CreateEditPoint();
                                epStart.MoveToLineAndOffset(sLine, 1);
                                epEnd.MoveToLineAndOffset(eLine, 1);
                                epEnd.EndOfLine();
                                epStart.ReplaceText(epEnd, crlf, 0);
                                summary = eLine > sLine
                                    ? $"Replaced lines {sLine}-{eLine} in Visual Studio ({docName})."
                                    : $"Replaced line {sLine} in Visual Studio ({docName}).";
                            }
                            else
                            {
                                dynamic sel = textDoc.Selection;
                                if (!(bool)sel.IsEmpty)
                                {
                                    dynamic epStart = sel.TopPoint.CreateEditPoint();
                                    dynamic epEnd = sel.BottomPoint.CreateEditPoint();
                                    epStart.ReplaceText(epEnd, crlf, 0);
                                    summary = $"Replaced selected code in Visual Studio ({docName}).";
                                }
                                else
                                {
                                    return (false, false, string.Empty);
                                }
                            }
                        }
                        else // delete
                        {
                            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
                            {
                                dynamic fullStart = textDoc.StartPoint.CreateEditPoint();
                                string rawDoc = (string)fullStart.GetText(textDoc.EndPoint);
                                string normDoc = rawDoc.Replace("\r\n", "\n").Replace("\r", "\n");
                                string normFind = findText.Replace("\r\n", "\n").Replace("\r", "\n");
                                int searchFrom = lineNumber is int sln && sln > 1 ? FindLineStartOffset(normDoc, sln) : 0;
                                int idx = normDoc.IndexOf(normFind, searchFrom, StringComparison.Ordinal);
                                if (idx < 0) idx = normDoc.IndexOf(normFind, searchFrom, StringComparison.OrdinalIgnoreCase);
                                if (idx < 0 && searchFrom > 0) idx = normDoc.IndexOf(normFind, StringComparison.Ordinal);
                                if (idx < 0 && searchFrom > 0) idx = normDoc.IndexOf(normFind, StringComparison.OrdinalIgnoreCase);
                                if (idx < 0)
                                    return (true, false, $"Could not find '{findText}' to delete in Visual Studio ({docName}).");

                                int delStart = idx;
                                int delEnd = idx + normFind.Length;
                                // If the match covers complete line(s) (only spaces/tabs before on line & newline right after), drop the line break too.
                                int lineStartIdx = delStart;
                                while (lineStartIdx > 0 && normDoc[lineStartIdx - 1] != '\n') lineStartIdx--;
                                bool onlyIndentBefore = normDoc[lineStartIdx..delStart].All(c => c == ' ' || c == '\t');
                                if (onlyIndentBefore && delEnd < normDoc.Length && normDoc[delEnd] == '\n')
                                {
                                    delStart = lineStartIdx;
                                    delEnd++;
                                }

                                var (sLine, sCol) = OffsetToLineCol(normDoc, delStart);
                                var (eLine, eCol) = OffsetToLineCol(normDoc, delEnd);
                                dynamic epStart = textDoc.CreateEditPoint();
                                dynamic epEnd = textDoc.CreateEditPoint();
                                epStart.MoveToLineAndOffset(sLine, sCol);
                                epEnd.MoveToLineAndOffset(eLine, eCol);
                                epStart.Delete(epEnd);
                                summary = $"Deleted matched code in Visual Studio ({docName}).";
                            }
                            else if (lineNumber is int ln && ln > 0)
                            {
                                int sLine = Math.Clamp(ln, 1, totalLines);
                                int eLine = endLineNumber is int eln && eln >= sLine ? Math.Clamp(eln, sLine, totalLines) : sLine;
                                dynamic epStart = textDoc.CreateEditPoint();
                                dynamic epEnd = textDoc.CreateEditPoint();
                                if (eLine < totalLines)
                                {
                                    epStart.MoveToLineAndOffset(sLine, 1);
                                    epEnd.MoveToLineAndOffset(eLine + 1, 1);
                                }
                                else if (sLine > 1)
                                {
                                    epStart.MoveToLineAndOffset(sLine - 1, 1);
                                    epStart.EndOfLine();
                                    epEnd = textDoc.EndPoint.CreateEditPoint();
                                }
                                else
                                {
                                    epStart.MoveToLineAndOffset(1, 1);
                                    epEnd = textDoc.EndPoint.CreateEditPoint();
                                }
                                epStart.Delete(epEnd);
                                summary = eLine > sLine
                                    ? $"Deleted lines {sLine}-{eLine} in Visual Studio ({docName})."
                                    : $"Deleted line {sLine} in Visual Studio ({docName}).";
                            }
                            else
                            {
                                dynamic sel = textDoc.Selection;
                                if (!(bool)sel.IsEmpty)
                                {
                                    dynamic epStart = sel.TopPoint.CreateEditPoint();
                                    dynamic epEnd = sel.BottomPoint.CreateEditPoint();
                                    epStart.Delete(epEnd);
                                    summary = $"Deleted selected code in Visual Studio ({docName}).";
                                }
                                else
                                {
                                    int curLine = Math.Clamp((int)sel.ActivePoint.Line, 1, totalLines);
                                    dynamic epStart = textDoc.CreateEditPoint();
                                    dynamic epEnd = textDoc.CreateEditPoint();
                                    if (curLine < totalLines)
                                    {
                                        epStart.MoveToLineAndOffset(curLine, 1);
                                        epEnd.MoveToLineAndOffset(curLine + 1, 1);
                                    }
                                    else
                                    {
                                        epStart.MoveToLineAndOffset(curLine, 1);
                                        epEnd = textDoc.EndPoint.CreateEditPoint();
                                    }
                                    epStart.Delete(epEnd);
                                    summary = $"Deleted line {curLine} in Visual Studio ({docName}).";
                                }
                            }
                        }

                        if (format)
                        {
                            try { dte.ExecuteCommand("Edit.FormatDocument"); } catch { }
                        }
                    }
                    finally
                    {
                        if (openedUndo)
                        {
                            try { if ((bool)dte.UndoContext.IsOpen) dte.UndoContext.Close(); } catch { }
                        }
                    }

                    return (true, true, summary);
                }
                catch (COMException cex) when (attempt < 2 &&
                    (cex.HResult == unchecked((int)0x80010001) || cex.HResult == unchecked((int)0x8001010A)))
                {
                    Thread.Sleep(160);
                }
                catch
                {
                    return (false, false, string.Empty);
                }
                finally
                {
                    if (enumMon is not null) try { Marshal.ReleaseComObject(enumMon); } catch { }
                    if (bindCtx is not null) try { Marshal.ReleaseComObject(bindCtx); } catch { }
                    if (rot is not null) try { Marshal.ReleaseComObject(rot); } catch { }
                }
            }
            return (false, false, string.Empty);
        }

        public async Task<(bool Success, string Message)> InsertCodeAtLineAsync(
            string code, int? lineNumber, string? language, bool format, string? windowQuery, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(code))
                return (false, "No code provided to insert.");

            _guard.Disarm();
            try
            {
                var target = await FocusEditorTargetAsync(windowQuery, ct);
                if (!target.Ok)
                    return (false, target.Error);

                // Prefer native Visual Studio DTE/ROT automation when editing in Visual Studio.
                if (target.Profile.IsVisualStudio ||
                    (!string.IsNullOrWhiteSpace(windowQuery) && windowQuery.Contains("visual studio", StringComparison.OrdinalIgnoreCase) && !windowQuery.Contains("code", StringComparison.OrdinalIgnoreCase)))
                {
                    var dte = TryEditVisualStudioViaDte("insert", code, lineNumber, null, null, language, format, target.Hwnd, windowQuery);
                    if (dte.Handled)
                        return (dte.Success, dte.Message);
                }

                // Universal editor path: Visual Studio fallback, VS Code, Cursor, Windsurf, JetBrains, Sublime, Notepad++, Eclipse, Notepad.
                if (lineNumber is int ln && ln > 0)
                {
                    await GoToLineAsync(target.Profile, ln, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    _input.PressKeys("home");
                    await Task.Delay(45, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(50, ct);
                    _input.PressKeys("up");
                    await Task.Delay(60, ct);
                }

                var normalized = CodeFormatter.NormalizeMultiLineCode(code, language);
                if (!await PasteTextWithRetriesAsync(normalized, ct))
                    _input.TypeText(normalized);

                if (format && !string.IsNullOrWhiteSpace(target.Profile.FormatDocument))
                {
                    await Task.Delay(140, ct);
                    _input.PressKeys(target.Profile.FormatDocument);
                    await Task.Delay(180, ct);
                }

                var where = lineNumber is int targetLn && targetLn > 0 ? $" at line {targetLn}" : "";
                return (true, $"Inserted formatted {(language ?? "code")}{where} in {target.Profile.EditorId}.");
            }
            finally
            {
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
            }
        }

        public async Task<(bool Success, string Message)> ReplaceCodeAtLineAsync(
            string code, int? lineNumber, int? endLineNumber, string? findText, string? language, bool format, string? windowQuery, CancellationToken ct)
        {
            // Empty replacement text means delete the targeted code/line(s).
            if (string.IsNullOrEmpty(code))
                return await DeleteCodeAtLineAsync(lineNumber, endLineNumber, findText, windowQuery, ct);

            _guard.Disarm();
            try
            {
                var target = await FocusEditorTargetAsync(windowQuery, ct);
                if (!target.Ok)
                    return (false, target.Error);

                if (target.Profile.IsVisualStudio ||
                    (!string.IsNullOrWhiteSpace(windowQuery) && windowQuery.Contains("visual studio", StringComparison.OrdinalIgnoreCase) && !windowQuery.Contains("code", StringComparison.OrdinalIgnoreCase)))
                {
                    var dte = TryEditVisualStudioViaDte("replace", code, lineNumber, endLineNumber, findText, language, format, target.Hwnd, windowQuery);
                    if (dte.Handled)
                        return (dte.Success, dte.Message);
                }

                if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
                {
                    if (lineNumber is int startLn && startLn > 0)
                    {
                        await GoToLineAsync(target.Profile, startLn, ct);
                        _input.PressKeys("home");
                        await Task.Delay(45, ct);
                    }
                    if (SetClipboardText(findText))
                    {
                        _input.PressKeys(target.Profile.Find);
                        await Task.Delay(220, ct);
                        _input.PressKeys("ctrl+a");
                        _input.PressKeys("ctrl+v");
                        await Task.Delay(95, ct);
                        _input.PressKeys("enter");
                        await Task.Delay(160, ct);
                        _input.PressKeys("esc");
                        await Task.Delay(90, ct);
                    }
                }
                else if (lineNumber is int ln && ln > 0)
                {
                    await GoToLineAsync(target.Profile, ln, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    _input.PressKeys("home");
                    await Task.Delay(45, ct);
                    int extraLines = endLineNumber is int eln && eln > ln ? Math.Min(eln - ln, 200) : 0;
                    for (int i = 0; i < extraLines; i++)
                    {
                        _input.PressKeys("shift+down");
                        await Task.Delay(18, ct);
                    }
                    _input.PressKeys("shift+end");
                    await Task.Delay(60, ct);
                }
                else
                {
                    // No line or findText specified: jump to next IDE error (F8 in VS / VS Code) and select line.
                    _input.PressKeys("f8");
                    await Task.Delay(220, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    _input.PressKeys("home");
                    _input.PressKeys("shift+end");
                    await Task.Delay(60, ct);
                }

                var normalized = CodeFormatter.NormalizeMultiLineCode(code, language);
                if (!await PasteTextWithRetriesAsync(normalized, ct))
                    _input.TypeText(normalized);

                if (format && !string.IsNullOrWhiteSpace(target.Profile.FormatDocument))
                {
                    await Task.Delay(140, ct);
                    _input.PressKeys(target.Profile.FormatDocument);
                    await Task.Delay(180, ct);
                }

                var where = lineNumber is int targetLn && targetLn > 0
                    ? (endLineNumber is int te && te > targetLn ? $" lines {targetLn}-{te}" : $" line {targetLn}")
                    : !string.IsNullOrWhiteSpace(findText) ? " matched syntax" : " current error line";
                return (true, $"Replaced code on{where} in {target.Profile.EditorId}.");
            }
            finally
            {
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
            }
        }

        public async Task<(bool Success, string Message)> DeleteCodeAtLineAsync(
            int? lineNumber, int? endLineNumber, string? findText, string? windowQuery, CancellationToken ct)
        {
            _guard.Disarm();
            try
            {
                var target = await FocusEditorTargetAsync(windowQuery, ct);
                if (!target.Ok)
                    return (false, target.Error);

                if (target.Profile.IsVisualStudio ||
                    (!string.IsNullOrWhiteSpace(windowQuery) && windowQuery.Contains("visual studio", StringComparison.OrdinalIgnoreCase) && !windowQuery.Contains("code", StringComparison.OrdinalIgnoreCase)))
                {
                    var dte = TryEditVisualStudioViaDte("delete", string.Empty, lineNumber, endLineNumber, findText, null, format: true, target.Hwnd, windowQuery);
                    if (dte.Handled)
                        return (dte.Success, dte.Message);
                }

                if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
                {
                    if (lineNumber is int startLn && startLn > 0)
                    {
                        await GoToLineAsync(target.Profile, startLn, ct);
                        _input.PressKeys("home");
                        await Task.Delay(45, ct);
                    }
                    if (!SetClipboardText(findText))
                        return (false, "Could not access clipboard to locate code to delete.");
                    _input.PressKeys(target.Profile.Find);
                    await Task.Delay(220, ct);
                    _input.PressKeys("ctrl+a");
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(95, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(160, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(90, ct);
                    _input.PressKeys("delete");
                    await Task.Delay(80, ct);
                }
                else if (lineNumber is int ln && ln > 0)
                {
                    await GoToLineAsync(target.Profile, ln, ct);
                    int lineCount = endLineNumber is int eln && eln >= ln ? Math.Min(eln - ln + 1, 200) : 1;
                    if (!string.IsNullOrWhiteSpace(target.Profile.DeleteLine) && lineCount <= 15)
                    {
                        for (int i = 0; i < lineCount; i++)
                        {
                            _input.PressKeys(target.Profile.DeleteLine);
                            await Task.Delay(60, ct);
                        }
                    }
                    else
                    {
                        _input.PressKeys("home");
                        await Task.Delay(40, ct);
                        _input.PressKeys("home");
                        await Task.Delay(45, ct);
                        for (int i = 0; i < lineCount - 1; i++)
                        {
                            _input.PressKeys("shift+down");
                            await Task.Delay(18, ct);
                        }
                        _input.PressKeys("shift+end");
                        await Task.Delay(50, ct);
                        _input.PressKeys("delete");
                        await Task.Delay(45, ct);
                        _input.PressKeys("delete");
                        await Task.Delay(60, ct);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(target.Profile.DeleteLine))
                {
                    _input.PressKeys(target.Profile.DeleteLine);
                    await Task.Delay(80, ct);
                }
                else
                {
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    _input.PressKeys("home");
                    _input.PressKeys("shift+end");
                    await Task.Delay(50, ct);
                    _input.PressKeys("delete");
                    await Task.Delay(60, ct);
                }

                if (!string.IsNullOrWhiteSpace(target.Profile.FormatDocument))
                {
                    await Task.Delay(120, ct);
                    _input.PressKeys(target.Profile.FormatDocument);
                    await Task.Delay(160, ct);
                }

                var where = lineNumber is int targetLn && targetLn > 0
                    ? (endLineNumber is int te && te > targetLn ? $" lines {targetLn}-{te}" : $" line {targetLn}")
                    : !string.IsNullOrWhiteSpace(findText) ? " matched code" : " current line";
                return (true, $"Deleted{where} in {target.Profile.EditorId}.");
            }
            finally
            {
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
            }
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
        private static extern int CLSIDFromProgID(string lpszProgID, out Guid pclsid);
        [DllImport("oleaut32.dll", PreserveSig = false)]
        private static extern void GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

        private static bool IsActiveDocumentToken(string? path)
        {
            var p = (path ?? string.Empty).Trim().ToLowerInvariant();
            return p.Length == 0 || p is "active" or "current" or "open" or "word" or "winword" or "document" or "doc" or "excel" or "workbook" or "spreadsheet" or "notepad";
        }

        private static bool TrySaveWordDocument(dynamic targetDoc)
        {
            try
            {
                string docPath = "";
                try { docPath = (string)targetDoc.Path; } catch { }
                if (!string.IsNullOrWhiteSpace(docPath))
                {
                    targetDoc.Save();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static int MapWordHighlightColorIndex(string? color) => (color ?? "yellow").Trim().ToLowerInvariant() switch
        {
            "none" or "clear" or "remove" or "off" => 0, // wdNoHighlight
            "blue" => 2, // wdBlue
            "cyan" or "turquoise" or "aqua" => 3, // wdTurquoise
            "green" or "lime" => 4, // wdBrightGreen
            "pink" or "magenta" => 5, // wdPink
            "red" => 6, // wdRed
            "orange" or "darkyellow" or "amber" => 14, // wdDarkYellow
            _ => 7 // wdYellow
        };

        private static bool TryGetOpenWordDocument(string path, out dynamic? wordApp, out dynamic? targetDoc)
        {
            wordApp = null;
            targetDoc = null;
            try
            {
                if (CLSIDFromProgID("Word.Application", out var clsid) != 0)
                    return false;
                GetActiveObject(ref clsid, IntPtr.Zero, out object wordObj);
                if (wordObj is null) return false;
                wordApp = wordObj;

                bool wantActive = IsActiveDocumentToken(path);
                if (wantActive)
                {
                    try { if ((int)wordApp.Documents.Count > 0) targetDoc = wordApp.ActiveDocument; } catch { }
                }
                else
                {
                    string wantFull = "";
                    try { wantFull = Path.GetFullPath(path); } catch { }
                    string wantName = Path.GetFileName(path);
                    string wantBase = Path.GetFileNameWithoutExtension(path);
                    foreach (dynamic d in wordApp.Documents)
                    {
                        string docFull = "";
                        string docName = "";
                        try { docFull = Path.GetFullPath((string)d.FullName); } catch { }
                        try { docName = (string)d.Name; } catch { }
                        if ((!string.IsNullOrEmpty(wantFull) && string.Equals(docFull, wantFull, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(wantName) && string.Equals(docName, wantName, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(wantBase) && string.Equals(Path.GetFileNameWithoutExtension(docName), wantBase, StringComparison.OrdinalIgnoreCase)))
                        {
                            targetDoc = d;
                            break;
                        }
                    }
                    if (targetDoc is null && !File.Exists(path))
                    {
                        try { if ((int)wordApp.Documents.Count == 1) targetDoc = wordApp.ActiveDocument; } catch { }
                    }
                }
                return targetDoc is not null;
            }
            catch { return false; }
        }

        public (bool Handled, bool Success, string Message, string Content) TryReadOpenWordDocument(string path)
        {
            try
            {
                if (!TryGetOpenWordDocument(path, out dynamic? wordApp, out dynamic? targetDoc) || targetDoc is null || wordApp is null)
                    return (false, false, string.Empty, string.Empty);

                string docName = "Word document";
                try { docName = (string)targetDoc.Name; } catch { }
                string text = ((string)targetDoc.Content.Text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
                string selected = "";
                try { selected = (((string)wordApp.Selection.Text) ?? string.Empty).Trim('\r', '\n', ' ', '\t'); } catch { }
                if (text.Length > 12000) text = text[..12000] + "\n…[truncated]";
                if (!string.IsNullOrEmpty(selected))
                    text = $"[Currently selected in {docName}: \"{selected}\"]\n\n" + text;
                return (true, true, $"Read open Word document '{docName}'.", text);
            }
            catch (Exception ex)
            {
                return (true, false, $"Word live read failed: {ex.Message}", string.Empty);
            }
        }

        private (bool Handled, bool Success, string Message) TrySelectOrHighlightWord(
            string mode, string? findText, string? rangeOrHeading, string? color)
        {
            try
            {
                if (!TryGetOpenWordDocument("active", out dynamic? wordApp, out dynamic? targetDoc) || targetDoc is null || wordApp is null)
                    return (false, false, string.Empty);

                bool isHighlight = mode.Equals("highlight", StringComparison.OrdinalIgnoreCase);
                int hlColor = MapWordHighlightColorIndex(color);

                var wins = WinUiAutomationScanner.FindWindows("word", includeMinimized: true);
                if (wins.Count > 0) WinUiAutomationScanner.BringToFront(wins[0].Hwnd);
                try { targetDoc.Activate(); } catch { }

                dynamic? targetRange = null;
                string what = "selection";

                if (!string.IsNullOrWhiteSpace(findText) && findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    targetRange = targetDoc.Content;
                    what = "all text";
                }
                else if (!string.IsNullOrWhiteSpace(findText))
                {
                    string wordFind = findText.Replace("\r\n", "\r").Replace("\n", "\r");
                    int pCount = (int)targetDoc.Paragraphs.Count;
                    for (int i = 1; i <= pCount; i++)
                    {
                        dynamic p = targetDoc.Paragraphs[i];
                        string pText = ((string)p.Range.Text ?? string.Empty).Replace("\r\n", "\r").Replace("\n", "\r");
                        int idx = pText.IndexOf(wordFind, StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            int pStart = (int)p.Range.Start;
                            targetRange = targetDoc.Range(pStart + idx, pStart + idx + wordFind.Length);
                            what = $"'{findText}'";
                            break;
                        }
                    }
                    if (targetRange is null)
                    {
                        string allText = ((string)targetDoc.Content.Text ?? string.Empty).Replace("\r\n", "\r").Replace("\n", "\r");
                        int fullIdx = allText.IndexOf(wordFind, StringComparison.OrdinalIgnoreCase);
                        if (fullIdx >= 0)
                        {
                            targetRange = targetDoc.Range(fullIdx, fullIdx + wordFind.Length);
                            what = $"'{findText}'";
                        }
                    }
                    if (targetRange is null)
                        return (true, false, $"Could not find '{findText}' inside open Microsoft Word document.");
                }
                else if (!string.IsNullOrWhiteSpace(rangeOrHeading))
                {
                    var heading = rangeOrHeading.Trim();
                    int count = (int)targetDoc.Paragraphs.Count;
                    int headIdx = -1;
                    for (int i = 1; i <= count; i++)
                    {
                        string pt = ((string)targetDoc.Paragraphs[i].Range.Text).Trim('\r', '\n', '\a', ' ', '\t', ':');
                        if (pt.Equals(heading, StringComparison.OrdinalIgnoreCase) ||
                            (pt.Length <= heading.Length + 20 && pt.Contains(heading, StringComparison.OrdinalIgnoreCase)))
                        {
                            headIdx = i;
                            break;
                        }
                    }
                    if (headIdx < 0)
                        return (true, false, $"Section or heading '{heading}' not found inside open Microsoft Word document.");
                    int endIdx = headIdx + 1;
                    while (endIdx <= count)
                    {
                        dynamic p = targetDoc.Paragraphs[endIdx];
                        string raw = ((string)p.Range.Text).Trim('\r', '\n', '\a', ' ', '\t', ':');
                        string stName = "";
                        try { stName = (string)p.Style.NameLocal; } catch { }
                        bool isHeading = stName.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                                         (raw.Length >= 4 && raw.Length <= 42 && raw.Where(char.IsLetter).All(char.IsUpper) && raw.Any(char.IsLetter));
                        if (isHeading) break;
                        endIdx++;
                    }
                    int startPos = (int)targetDoc.Paragraphs[headIdx].Range.Start;
                    int endPos = endIdx <= count ? (int)targetDoc.Paragraphs[endIdx].Range.Start : Math.Max(startPos, (int)targetDoc.Content.End - 1);
                    targetRange = targetDoc.Range(startPos, Math.Max(startPos, endPos));
                    what = $"'{heading}' section";
                }
                else
                {
                    dynamic selRange = wordApp.Selection.Range;
                    if ((int)selRange.Start == (int)selRange.End)
                    {
                        targetRange = targetDoc.Content;
                        what = "all text";
                    }
                    else
                    {
                        targetRange = selRange;
                        what = "current selection";
                    }
                }

                targetRange.Select();
                try { wordApp.ActiveWindow.ScrollIntoView(targetRange, true); } catch { }
                if (isHighlight)
                {
                    targetRange.HighlightColorIndex = hlColor;
                    bool saved = TrySaveWordDocument(targetDoc);
                    string actionVerb = hlColor == 0 ? "Removed highlight from" : $"Highlighted";
                    return (true, true, $"{actionVerb} {what} in open Microsoft Word document{(saved ? " and saved." : ".")}");
                }
                return (true, true, $"Selected {what} in open Microsoft Word document.");
            }
            catch (Exception ex)
            {
                return (true, false, $"Word {mode} failed: {ex.Message}");
            }
        }

        public (bool Handled, bool Success, string Message) TryEditOpenWordDocument(
            string path, string operation, string newText, string? findText, string? anchorText)
        {
            try
            {
                if (!TryGetOpenWordDocument(path, out dynamic? wordApp, out dynamic? targetDoc) || targetDoc is null || wordApp is null)
                    return (false, false, string.Empty);

                var op = (operation ?? "append").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
                if (op is "section" or "update_section" or "replace_summary" or "update_summary") op = "replace_section";
                if (op is "add") op = "append";
                string wordNew = (newText ?? "").Replace("\r\n", "\r").Replace("\n", "\r");

                string SaveSuffix(bool saved) => saved ? " and saved." : " (unsaved document — press Ctrl+S to save).";

                if (op == "replace" && string.IsNullOrEmpty(findText))
                {
                    try
                    {
                        dynamic selRange = wordApp.Selection.Range;
                        if ((int)selRange.End > (int)selRange.Start)
                        {
                            selRange.Text = wordNew;
                            bool savedSel = TrySaveWordDocument(targetDoc);
                            return (true, true, $"Replaced selected text directly inside open Microsoft Word document{SaveSuffix(savedSel)}");
                        }
                    }
                    catch { }
                }

                if (op == "replace_section")
                {
                    var heading = (!string.IsNullOrWhiteSpace(anchorText) ? anchorText! : findText ?? "").Trim();
                    if (heading.Length == 0)
                        return (true, false, "replace_section requires a section heading (e.g. 'Summary').");
                    int count = (int)targetDoc.Paragraphs.Count;
                    int headIdx = -1;
                    for (int i = 1; i <= count; i++)
                    {
                        string pt = ((string)targetDoc.Paragraphs[i].Range.Text).Trim('\r', '\n', '\a', ' ', '\t', ':');
                        if (pt.Equals(heading, StringComparison.OrdinalIgnoreCase) ||
                            (pt.Length <= heading.Length + 20 && pt.Contains(heading, StringComparison.OrdinalIgnoreCase)))
                        {
                            headIdx = i;
                            break;
                        }
                    }
                    if (headIdx < 0)
                        return (true, false, $"Section heading '{heading}' not found inside open Word document.");

                    int endIdx = headIdx + 1;
                    while (endIdx <= count)
                    {
                        dynamic p = targetDoc.Paragraphs[endIdx];
                        string raw = ((string)p.Range.Text).Trim('\r', '\n', '\a', ' ', '\t', ':');
                        string stName = "";
                        try { stName = (string)p.Style.NameLocal; } catch { }
                        bool isHeading = stName.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                                         (raw.Length >= 4 && raw.Length <= 42 && raw.Where(char.IsLetter).All(char.IsUpper) && raw.Any(char.IsLetter));
                        if (isHeading) break;
                        endIdx++;
                    }
                    int startPos = (int)targetDoc.Paragraphs[headIdx].Range.End;
                    int endPos = endIdx <= count ? (int)targetDoc.Paragraphs[endIdx].Range.Start : Math.Max(startPos, (int)targetDoc.Content.End - 1);
                    dynamic range = targetDoc.Range(startPos, Math.Max(startPos, endPos));
                    range.Text = wordNew + "\r";
                    bool saved = TrySaveWordDocument(targetDoc);
                    return (true, true, $"Updated '{heading}' section directly inside open Microsoft Word document{SaveSuffix(saved)}");
                }

                if (op == "replace" && !string.IsNullOrEmpty(findText))
                {
                    string wordFind = findText.Replace("\r\n", "\r").Replace("\n", "\r");
                    if (wordFind.Length <= 250 && wordNew.Length <= 250)
                    {
                        dynamic find = targetDoc.Content.Find;
                        find.ClearFormatting();
                        find.Replacement.ClearFormatting();
                        find.Text = wordFind;
                        find.Replacement.Text = wordNew;
                        if ((bool)find.Execute(Replace: 1 /*wdReplaceOne*/))
                        {
                            bool saved = TrySaveWordDocument(targetDoc);
                            return (true, true, $"Replaced text directly inside open Microsoft Word document{SaveSuffix(saved)}");
                        }
                    }

                    // Fallback for >250-character replacements or paragraph-level edits
                    int pCount = (int)targetDoc.Paragraphs.Count;
                    for (int i = 1; i <= pCount; i++)
                    {
                        dynamic p = targetDoc.Paragraphs[i];
                        string pText = ((string)p.Range.Text ?? string.Empty).Replace("\r\n", "\r").Replace("\n", "\r");
                        int idx = pText.IndexOf(wordFind, StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            int pStart = (int)p.Range.Start;
                            dynamic sub = targetDoc.Range(pStart + idx, pStart + idx + wordFind.Length);
                            sub.Text = wordNew;
                            bool saved = TrySaveWordDocument(targetDoc);
                            return (true, true, $"Replaced text directly inside open Microsoft Word document{SaveSuffix(saved)}");
                        }
                    }

                    string allText = ((string)targetDoc.Content.Text ?? string.Empty).Replace("\r\n", "\r").Replace("\n", "\r");
                    int fullIdx = allText.IndexOf(wordFind, StringComparison.OrdinalIgnoreCase);
                    if (fullIdx >= 0)
                    {
                        dynamic sub = targetDoc.Range(fullIdx, fullIdx + wordFind.Length);
                        sub.Text = wordNew;
                        bool saved = TrySaveWordDocument(targetDoc);
                        return (true, true, $"Replaced text directly inside open Microsoft Word document{SaveSuffix(saved)}");
                    }

                    return (true, false, $"Could not find '{findText}' inside open Microsoft Word document.");
                }

                if (op == "insert_after")
                {
                    var anchor = (!string.IsNullOrWhiteSpace(anchorText) ? anchorText! : findText ?? "").Trim();
                    if (anchor.Length == 0)
                        return (true, false, "insert_after requires anchor_text or find_text.");
                    int pCount = (int)targetDoc.Paragraphs.Count;
                    for (int i = 1; i <= pCount; i++)
                    {
                        dynamic p = targetDoc.Paragraphs[i];
                        string pText = ((string)p.Range.Text ?? string.Empty);
                        if (pText.Contains(anchor, StringComparison.OrdinalIgnoreCase))
                        {
                            dynamic r = p.Range;
                            r.Collapse(0 /*wdCollapseEnd*/);
                            r.InsertAfter(wordNew + "\r");
                            bool saved = TrySaveWordDocument(targetDoc);
                            return (true, true, $"Inserted content after '{anchor}' inside open Microsoft Word document{SaveSuffix(saved)}");
                        }
                    }
                    return (true, false, $"Could not find '{anchor}' inside open Microsoft Word document.");
                }

                if (op == "append")
                {
                    int endPos = Math.Max(0, (int)targetDoc.Content.End - 1);
                    dynamic endRange = targetDoc.Range(endPos, endPos);
                    string existing = ((string)targetDoc.Content.Text ?? string.Empty).Trim('\r', '\n', ' ', '\t');
                    endRange.InsertAfter(existing.Length == 0 ? wordNew : "\r" + wordNew);
                    bool saved = TrySaveWordDocument(targetDoc);
                    return (true, true, $"Appended content directly inside open Microsoft Word document{SaveSuffix(saved)}");
                }

                if (op is "write" or "overwrite")
                {
                    targetDoc.Content.Text = wordNew;
                    bool saved = TrySaveWordDocument(targetDoc);
                    return (true, true, $"Updated content directly inside open Microsoft Word document{SaveSuffix(saved)}");
                }

                if (op == "clear")
                {
                    targetDoc.Content.Text = string.Empty;
                    bool saved = TrySaveWordDocument(targetDoc);
                    return (true, true, $"Cleared content inside open Microsoft Word document{SaveSuffix(saved)}");
                }

                if (op is "delete" or "remove")
                {
                    if (!string.IsNullOrWhiteSpace(anchorText) && string.IsNullOrWhiteSpace(findText))
                    {
                        var heading = anchorText!.Trim();
                        int count = (int)targetDoc.Paragraphs.Count;
                        int headIdx = -1;
                        for (int i = 1; i <= count; i++)
                        {
                            string pt = ((string)targetDoc.Paragraphs[i].Range.Text).Trim('\r', '\n', '\a', ' ', '\t', ':');
                            if (pt.Equals(heading, StringComparison.OrdinalIgnoreCase) ||
                                (pt.Length <= heading.Length + 20 && pt.Contains(heading, StringComparison.OrdinalIgnoreCase)))
                            {
                                headIdx = i;
                                break;
                            }
                        }
                        if (headIdx < 0)
                            return (true, false, $"Section heading '{heading}' not found inside open Word document.");
                        int endIdx = headIdx + 1;
                        while (endIdx <= count)
                        {
                            dynamic p = targetDoc.Paragraphs[endIdx];
                            string raw = ((string)p.Range.Text).Trim('\r', '\n', '\a', ' ', '\t', ':');
                            string stName = "";
                            try { stName = (string)p.Style.NameLocal; } catch { }
                            bool isHeading = stName.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                                             (raw.Length >= 4 && raw.Length <= 42 && raw.Where(char.IsLetter).All(char.IsUpper) && raw.Any(char.IsLetter));
                            if (isHeading) break;
                            endIdx++;
                        }
                        int startPos = (int)targetDoc.Paragraphs[headIdx].Range.Start;
                        int endPos = endIdx <= count ? (int)targetDoc.Paragraphs[endIdx].Range.Start : Math.Max(startPos, (int)targetDoc.Content.End - 1);
                        dynamic range = targetDoc.Range(startPos, Math.Max(startPos, endPos));
                        range.Text = string.Empty;
                        bool saved = TrySaveWordDocument(targetDoc);
                        return (true, true, $"Deleted '{heading}' section from open Microsoft Word document{SaveSuffix(saved)}");
                    }

                    string target = !string.IsNullOrWhiteSpace(findText) ? findText! : (newText ?? string.Empty);
                    if (string.IsNullOrWhiteSpace(target))
                        return (true, false, "Specify find_text or anchor_text to delete from the open Word document.");

                    string wordFind = target.Replace("\r\n", "\r").Replace("\n", "\r");
                    int pCount = (int)targetDoc.Paragraphs.Count;
                    for (int i = 1; i <= pCount; i++)
                    {
                        dynamic p = targetDoc.Paragraphs[i];
                        string pText = ((string)p.Range.Text ?? string.Empty);
                        string trimmed = pText.Trim('\r', '\n', '\a', ' ', '\t');
                        if (trimmed.Equals(wordFind.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            p.Range.Delete();
                            bool saved = TrySaveWordDocument(targetDoc);
                            return (true, true, $"Deleted paragraph directly inside open Microsoft Word document{SaveSuffix(saved)}");
                        }
                        int idx = pText.Replace("\r\n", "\r").Replace("\n", "\r").IndexOf(wordFind, StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            int pStart = (int)p.Range.Start;
                            dynamic sub = targetDoc.Range(pStart + idx, pStart + idx + wordFind.Length);
                            sub.Text = string.Empty;
                            bool saved = TrySaveWordDocument(targetDoc);
                            return (true, true, $"Deleted text directly inside open Microsoft Word document{SaveSuffix(saved)}");
                        }
                    }

                    return (true, false, $"Could not find '{target}' to delete in open Microsoft Word document.");
                }

                return (false, false, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, false, ex.Message);
            }
        }

        private static int MapExcelColorBgr(string? color) => (color ?? "yellow").Trim().ToLowerInvariant() switch
        {
            "none" or "clear" or "remove" or "off" => -1,
            "green" or "lime" => 0x90EE90,
            "cyan" or "turquoise" or "aqua" => 0xFFFF00,
            "pink" or "magenta" => 0xCBC0FF,
            "blue" => 0xFFCC99,
            "orange" or "amber" => 0x66B2FF,
            "red" => 0x8080FF,
            _ => 0x00FFFF // standard Excel highlight yellow (RGB 255,255,0 -> BGR 0x00FFFF)
        };

        private static string ExcelColLetters(int col)
        {
            var sb = new StringBuilder();
            int n = col;
            while (n > 0)
            {
                n--;
                sb.Insert(0, (char)('A' + (n % 26)));
                n /= 26;
            }
            return sb.ToString();
        }

        private void ExitExcelCellEditMode(int attempt)
        {
            try
            {
                var wins = WinUiAutomationScanner.FindWindows("excel", includeMinimized: true);
                if (wins.Count > 0) WinUiAutomationScanner.BringToFront(wins[0].Hwnd);
                Thread.Sleep(90);
                _input.PressKeys(attempt == 0 ? "enter" : "esc");
                Thread.Sleep(160);
            }
            catch { }
        }

        private static bool IsExcelBusyComError(COMException cex) =>
            cex.HResult == unchecked((int)0x800AC472) || // VBA_E_IGNORE (Excel cell edit mode)
            cex.HResult == unchecked((int)0x80010001) || // RPC_E_CALL_REJECTED
            cex.HResult == unchecked((int)0x8001010A);   // RPC_E_SERVERCALL_RETRYLATER

        private static bool TryGetOpenExcelWorkbook(string path, string? sheetName, out dynamic? xlApp, out dynamic? targetWb, out dynamic? ws)
        {
            xlApp = null;
            targetWb = null;
            ws = null;
            if (CLSIDFromProgID("Excel.Application", out var clsid) != 0)
                return false;
            try
            {
                GetActiveObject(ref clsid, IntPtr.Zero, out object xlObj);
                if (xlObj is null) return false;
                xlApp = xlObj;
            }
            catch { return false; }

            bool wantActive = IsActiveDocumentToken(path);
            if (wantActive)
            {
                try { if ((int)xlApp.Workbooks.Count > 0) targetWb = xlApp.ActiveWorkbook; } catch { }
            }
            else
            {
                string wantFull = "";
                try { wantFull = Path.GetFullPath(path); } catch { }
                string wantName = Path.GetFileName(path);
                string wantBase = Path.GetFileNameWithoutExtension(path);
                foreach (dynamic wb in xlApp.Workbooks)
                {
                    string wbFull = "";
                    string wbName = "";
                    try { wbFull = Path.GetFullPath((string)wb.FullName); } catch { }
                    try { wbName = (string)wb.Name; } catch { }
                    if ((!string.IsNullOrEmpty(wantFull) && string.Equals(wbFull, wantFull, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(wantName) && string.Equals(wbName, wantName, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(wantBase) && string.Equals(Path.GetFileNameWithoutExtension(wbName), wantBase, StringComparison.OrdinalIgnoreCase)))
                    {
                        targetWb = wb;
                        break;
                    }
                }
                if (targetWb is null && !File.Exists(path))
                {
                    try { if ((int)xlApp.Workbooks.Count == 1) targetWb = xlApp.ActiveWorkbook; } catch { }
                }
            }
            if (targetWb is null) return false;

            ws = targetWb.ActiveSheet ?? targetWb.Worksheets[1];
            if (!string.IsNullOrWhiteSpace(sheetName))
            {
                foreach (dynamic s in targetWb.Worksheets)
                {
                    if (string.Equals((string)s.Name, sheetName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        ws = s;
                        break;
                    }
                }
            }
            return ws is not null;
        }

        private static (Dictionary<(int Row, int Col), (string Display, bool IsNumber)> Cells, int MinR, int MaxR, int MinC, int MaxC) ReadExcelSheetGrid(
            object wsObj, int maxRows, int maxCols)
        {
            dynamic ws = wsObj;
            var cells = new Dictionary<(int Row, int Col), (string Display, bool IsNumber)>();
            int minR = int.MaxValue, maxR = 0, minC = int.MaxValue, maxC = 0;

            dynamic used = ws.UsedRange;
            int startRow = Math.Max(1, (int)used.Row);
            int startCol = Math.Max(1, (int)used.Column);
            int rowCount = Math.Min(Math.Max(1, (int)used.Rows.Count), Math.Max(1, maxRows));
            int colCount = Math.Min(Math.Max(1, (int)used.Columns.Count), Math.Max(1, maxCols));

            dynamic subRange = ws.Range[ws.Cells[startRow, startCol], ws.Cells[startRow + rowCount - 1, startCol + colCount - 1]];
            object? rawVals = subRange.Value2;
            object? rawForms = null;
            try { rawForms = subRange.Formula; } catch { }

            void RecordCell(int r, int c, object? valObj, object? formObj)
            {
                string valStr = valObj is null ? "" : Convert.ToString(valObj, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                string formStr = formObj is null ? "" : Convert.ToString(formObj, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                bool isFormula = formStr.StartsWith('=');
                if (string.IsNullOrWhiteSpace(valStr) && !isFormula) return;

                bool isNum = valObj is double or float or decimal or int or long or short
                    || double.TryParse(valStr.Trim('$', '€', '£', ' ', ','), System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture, out _);
                string disp = isFormula ? (string.IsNullOrWhiteSpace(valStr) ? formStr : $"{valStr} ({formStr})") : valStr;
                cells[(r, c)] = (disp, isNum);
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                if (c < minC) minC = c;
                if (c > maxC) maxC = c;
            }

            if (rawVals is object[,] valArr)
            {
                var formArr = rawForms as object[,];
                int rLo = valArr.GetLowerBound(0), rHi = valArr.GetUpperBound(0);
                int cLo = valArr.GetLowerBound(1), cHi = valArr.GetUpperBound(1);
                for (int ri = rLo; ri <= rHi; ri++)
                {
                    int absR = startRow + (ri - rLo);
                    for (int ci = cLo; ci <= cHi; ci++)
                    {
                        int absC = startCol + (ci - cLo);
                        object? fv = formArr is not null && ri <= formArr.GetUpperBound(0) && ci <= formArr.GetUpperBound(1) ? formArr[ri, ci] : null;
                        RecordCell(absR, absC, valArr[ri, ci], fv);
                    }
                }
            }
            else
            {
                RecordCell(startRow, startCol, rawVals, rawForms);
            }

            return (cells, minR, maxR, minC, maxC);
        }

        public (bool Handled, bool Success, string Message, string MarkdownPreview, string ActiveSheet, string ActiveCell, string Selection, string UsedRange) TryReadOpenExcelWorkbook(
            string path, string? sheetName, int maxRows = 80, int maxCols = 26)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!TryGetOpenExcelWorkbook(path, sheetName, out dynamic? xlApp, out dynamic? targetWb, out dynamic? ws) ||
                        xlApp is null || targetWb is null || ws is null)
                        return (false, false, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

                    string wbName = "Workbook";
                    try { wbName = (string)targetWb.Name; } catch { }
                    string activeSheet = (string)ws.Name;
                    var sheetNames = new List<string>();
                    try { foreach (dynamic s in targetWb.Worksheets) sheetNames.Add((string)s.Name); } catch { }

                    string activeCell = "";
                    try { activeCell = (string)xlApp.ActiveCell.Address[false, false]; } catch { }
                    string selAddr = "";
                    try { selAddr = (string)xlApp.Selection.Address[false, false]; } catch { }

                    var (cells, minR, maxR, minC, maxC) = ReadExcelSheetGrid((object)ws, Math.Clamp(maxRows, 1, 200), Math.Clamp(maxCols, 1, 26));
                    string usedRef = maxR > 0 ? $"{ExcelColLetters(minC)}{minR}:{ExcelColLetters(maxC)}{maxR}" : "(empty)";

                    var sb = new StringBuilder();
                    sb.AppendLine($"Workbook: {wbName} | ActiveSheet: {activeSheet} (all: {string.Join(", ", sheetNames)}) | ActiveCell: {activeCell} | Selection: {selAddr} | DataRange: {usedRef}");
                    if (maxR == 0)
                    {
                        sb.AppendLine("(empty sheet)");
                    }
                    else
                    {
                        var cols = Enumerable.Range(minC, maxC - minC + 1).Select(ExcelColLetters).ToArray();
                        sb.Append("| Row | ").Append(string.Join(" | ", cols)).AppendLine(" |");
                        sb.Append("| --- | ").Append(string.Join(" | ", cols.Select(_ => "---"))).AppendLine(" |");
                        for (int r = minR; r <= maxR; r++)
                        {
                            sb.Append("| ").Append(r).Append(" | ");
                            for (int c = minC; c <= maxC; c++)
                            {
                                if (c > minC) sb.Append(" | ");
                                if (cells.TryGetValue((r, c), out var cv))
                                    sb.Append(cv.Display.Replace("|", "\\|").Replace("\r", "").Replace("\n", " "));
                            }
                            sb.AppendLine(" |");
                        }
                    }

                    return (true, true, $"Read open Excel sheet '{activeSheet}' ({usedRef}, active cell {activeCell}).", sb.ToString().TrimEnd(), activeSheet, activeCell, selAddr, usedRef);
                }
                catch (COMException cex) when (attempt < 2 && IsExcelBusyComError(cex))
                {
                    ExitExcelCellEditMode(attempt);
                }
                catch (Exception ex)
                {
                    return (true, false, $"Excel live read failed: {ex.Message}", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
                }
            }
            return (true, false, "Excel is busy in cell edit mode; press Enter or Esc in Excel and try again.", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        public (bool Handled, bool Success, string Message) TryEditOpenExcelWorkbook(
            string path, string? sheetName, IReadOnlyDictionary<string, string> cellUpdates, IReadOnlyList<string> appendRowValues)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!TryGetOpenExcelWorkbook(path, sheetName, out dynamic? xlApp, out dynamic? targetWb, out dynamic? ws) ||
                        xlApp is null || targetWb is null || ws is null)
                        return (false, false, string.Empty);

                    bool wantAutoRowTotal = cellUpdates.TryGetValue("__AUTO_TOTAL_ROW__", out var autoRowArg);
                    bool wantAutoColTotal = cellUpdates.TryGetValue("__AUTO_TOTAL_COL__", out var autoColArg);

                    int updated = 0;
                    string lastCellAddr = "";

                    foreach (var (cellRef, val) in cellUpdates)
                    {
                        if (cellRef.StartsWith("__AUTO_", StringComparison.Ordinal)) continue;
                        if (!OfficeDocumentService.TryParseCellRef(cellRef, out _, out _)) continue;
                        var refClean = cellRef.Trim().ToUpperInvariant();
                        dynamic rng = ws.Range[refClean];
                        if (string.IsNullOrEmpty(val))
                            rng.ClearContents();
                        else if (val.StartsWith('='))
                            rng.Formula = val;
                        else
                            rng.Value2 = double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? (object)d : val;
                        lastCellAddr = refClean;
                        updated++;
                    }

                    if (wantAutoRowTotal || wantAutoColTotal)
                    {
                        var (grid, minR, maxR, minC, maxC) = ReadExcelSheetGrid((object)ws, 200, 26);
                        if (maxR > 0 && maxC > 0)
                        {
                            if (wantAutoRowTotal)
                            {
                                int targetRow = int.TryParse(autoRowArg, out var explicitRow) && explicitRow > 0 ? explicitRow : maxR + 1;
                                int sumEndRow = Math.Max(minR, targetRow - 1);
                                bool wroteAny = false;
                                for (int c = minC; c <= maxC; c++)
                                {
                                    int firstNumRow = 0;
                                    for (int r = minR; r <= sumEndRow; r++)
                                    {
                                        if (grid.TryGetValue((r, c), out var cv) && cv.IsNumber) { firstNumRow = r; break; }
                                    }
                                    if (firstNumRow > 0)
                                    {
                                        var colLet = ExcelColLetters(c);
                                        var addr = $"{colLet}{targetRow}";
                                        ws.Range[addr].Formula = $"=SUM({colLet}{firstNumRow}:{colLet}{sumEndRow})";
                                        lastCellAddr = addr;
                                        updated++;
                                        wroteAny = true;
                                    }
                                }
                                if (wroteAny && !grid.ContainsKey((targetRow, minC)) &&
                                    !Enumerable.Range(minR, Math.Max(1, sumEndRow - minR + 1)).Any(r => grid.TryGetValue((r, minC), out var cv) && cv.IsNumber))
                                {
                                    ws.Cells[targetRow, minC].Value2 = "Total";
                                    updated++;
                                }
                                if (wroteAny) maxR = Math.Max(maxR, targetRow);
                            }

                            if (wantAutoColTotal)
                            {
                                int targetCol = maxC + 1;
                                int onlyRow = int.TryParse(autoColArg, out var er) && er > 0 ? er : 0;
                                bool headerCandidate = minR < maxR && Enumerable.Range(minC, maxC - minC + 1)
                                    .All(c => !grid.TryGetValue((minR, c), out var cv) || !cv.IsNumber);
                                if (headerCandidate && onlyRow == 0)
                                {
                                    ws.Cells[minR, targetCol].Value2 = "Total";
                                    updated++;
                                }
                                int rStart = onlyRow > 0 ? onlyRow : (headerCandidate ? minR + 1 : minR);
                                int rEnd = onlyRow > 0 ? onlyRow : maxR;
                                for (int r = rStart; r <= rEnd; r++)
                                {
                                    int firstNumC = 0, lastNumC = 0;
                                    for (int c = minC; c <= maxC; c++)
                                    {
                                        if (grid.TryGetValue((r, c), out var cv) && cv.IsNumber)
                                        {
                                            if (firstNumC == 0) firstNumC = c;
                                            lastNumC = c;
                                        }
                                    }
                                    if (firstNumC > 0)
                                    {
                                        var addr = $"{ExcelColLetters(targetCol)}{r}";
                                        ws.Range[addr].Formula = $"=SUM({ExcelColLetters(firstNumC)}{r}:{ExcelColLetters(lastNumC)}{r})";
                                        lastCellAddr = addr;
                                        updated++;
                                    }
                                }
                            }
                        }
                    }

                    if (appendRowValues.Count > 0)
                    {
                        var (_, _, maxR, minC, _) = ReadExcelSheetGrid((object)ws, 200, 26);
                        int nextRow = maxR > 0 ? maxR + 1 : 1;
                        int startCol = maxR > 0 && minC < int.MaxValue ? minC : 1;
                        for (int i = 0; i < appendRowValues.Count; i++)
                        {
                            string val = appendRowValues[i];
                            dynamic cell = ws.Cells[nextRow, startCol + i];
                            if (string.IsNullOrEmpty(val)) cell.ClearContents();
                            else if (val.StartsWith('=')) cell.Formula = val;
                            else cell.Value2 = double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? (object)d : val;
                            lastCellAddr = $"{ExcelColLetters(startCol + i)}{nextRow}";
                            updated++;
                        }
                    }

                    if (!string.IsNullOrEmpty(lastCellAddr))
                    {
                        try { ws.Activate(); ws.Range[lastCellAddr].Select(); } catch { }
                    }

                    bool saved = false;
                    try
                    {
                        string wbPath = "";
                        try { wbPath = (string)targetWb.Path; } catch { }
                        if (!string.IsNullOrWhiteSpace(wbPath))
                        {
                            targetWb.Save();
                            saved = true;
                        }
                    }
                    catch { }

                    if (updated == 0)
                        return (true, false, "No valid cells or numeric rows/columns found to update in the open Excel sheet.");

                    return (true, true, $"Updated {updated} cell(s) directly inside open Microsoft Excel workbook{(saved ? " and saved." : " (unsaved workbook — press Ctrl+S to save).")}");
                }
                catch (COMException cex) when (attempt < 2 && IsExcelBusyComError(cex))
                {
                    ExitExcelCellEditMode(attempt);
                }
                catch (Exception ex)
                {
                    return (true, false, $"Excel live edit failed: {ex.Message}");
                }
            }
            return (true, false, "Excel is currently in cell edit mode; press Enter or Esc in Excel and try again.");
        }

        private (bool Handled, bool Success, string Message) TrySelectOrHighlightExcel(
            string mode, string? findText, string? rangeOrRef, int? lineNumber, int? endLineNumber, string? color)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!TryGetOpenExcelWorkbook("active", null, out dynamic? xlApp, out dynamic? targetWb, out dynamic? ws) ||
                        xlApp is null || targetWb is null || ws is null)
                        return (false, false, string.Empty);

                    bool isHighlight = mode.Equals("highlight", StringComparison.OrdinalIgnoreCase);
                    int bgrColor = MapExcelColorBgr(color);

                    var wins = WinUiAutomationScanner.FindWindows("excel", includeMinimized: true);
                    if (wins.Count > 0) WinUiAutomationScanner.BringToFront(wins[0].Hwnd);
                    try { ws.Activate(); } catch { }

                    dynamic? targetRange = null;
                    string what = "selection";

                    string cleanRef = (rangeOrRef ?? string.Empty).Trim();
                    if (cleanRef.Length > 0)
                    {
                        var mRow = Regex.Match(cleanRef, @"^row\s+(\d+)(?:\s*(?:-|to)\s*(\d+))?$", RegexOptions.IgnoreCase);
                        var mCol = Regex.Match(cleanRef, @"^(?:col|column)\s+([A-Za-z]{1,3})(?:\s*(?:-|to)\s*([A-Za-z]{1,3}))?$", RegexOptions.IgnoreCase);
                        if (mRow.Success)
                        {
                            string r1 = mRow.Groups[1].Value;
                            string r2 = mRow.Groups[2].Success ? mRow.Groups[2].Value : r1;
                            cleanRef = $"{r1}:{r2}";
                        }
                        else if (mCol.Success)
                        {
                            string c1 = mCol.Groups[1].Value.ToUpperInvariant();
                            string c2 = mCol.Groups[2].Success ? mCol.Groups[2].Value.ToUpperInvariant() : c1;
                            cleanRef = $"{c1}:{c2}";
                        }
                        targetRange = ws.Range[cleanRef];
                        what = cleanRef;
                    }
                    else if (lineNumber is int ln && ln > 0)
                    {
                        int endLn = endLineNumber is int el && el >= ln ? el : ln;
                        var (_, _, _, minC, maxC) = ReadExcelSheetGrid((object)ws, 200, 26);
                        string addr = maxC > 0 && minC < int.MaxValue
                            ? $"{ExcelColLetters(minC)}{ln}:{ExcelColLetters(maxC)}{endLn}"
                            : $"{ln}:{endLn}";
                        targetRange = ws.Range[addr];
                        what = endLn > ln ? $"rows {ln}-{endLn}" : $"row {ln}";
                    }
                    else if (!string.IsNullOrWhiteSpace(findText))
                    {
                        if (findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                        {
                            targetRange = ws.UsedRange;
                            what = "all used cells";
                        }
                        else
                        {
                            var (grid, _, _, _, _) = ReadExcelSheetGrid((object)ws, 200, 26);
                            var hits = new List<string>();
                            foreach (var (pos, cv) in grid)
                            {
                                if (cv.Display.Contains(findText, StringComparison.OrdinalIgnoreCase))
                                    hits.Add($"{ExcelColLetters(pos.Col)}{pos.Row}");
                            }
                            if (hits.Count == 0)
                                return (true, false, $"Could not find '{findText}' in open Excel sheet.");
                            dynamic combined = ws.Range[hits[0]];
                            for (int i = 1; i < Math.Min(hits.Count, 40); i++)
                                combined = xlApp.Union(combined, ws.Range[hits[i]]);
                            targetRange = combined;
                            what = hits.Count == 1 ? $"cell {hits[0]} ('{findText}')" : $"{hits.Count} cells matching '{findText}'";
                        }
                    }
                    else
                    {
                        targetRange = xlApp.Selection;
                        try { what = (string)targetRange.Address[false, false]; } catch { what = "current selection"; }
                    }

                    targetRange.Select();
                    if (isHighlight)
                    {
                        if (bgrColor < 0)
                            targetRange.Interior.ColorIndex = -4142; // xlColorIndexNone
                        else
                            targetRange.Interior.Color = bgrColor;
                        string verb = bgrColor < 0 ? "Cleared highlight on" : "Highlighted";
                        return (true, true, $"{verb} {what} in open Microsoft Excel workbook.");
                    }
                    return (true, true, $"Selected {what} in open Microsoft Excel workbook.");
                }
                catch (COMException cex) when (attempt < 2 && IsExcelBusyComError(cex))
                {
                    ExitExcelCellEditMode(attempt);
                }
                catch (Exception ex)
                {
                    return (true, false, $"Excel {mode} failed: {ex.Message}");
                }
            }
            return (true, false, "Excel is currently in cell edit mode; press Enter or Esc in Excel and try again.");
        }

        public async Task<(bool Handled, bool Success, string Message, string Content)> TryReadOpenNotepadAsync(
            string? windowQuery, CancellationToken ct)
        {
            var wins = WinUiAutomationScanner.FindWindows(string.IsNullOrWhiteSpace(windowQuery) ? "notepad" : windowQuery, includeMinimized: true);
            if (wins.Count == 0 && !string.IsNullOrWhiteSpace(windowQuery))
                wins = WinUiAutomationScanner.FindWindows("notepad", includeMinimized: true);
            if (wins.Count == 0)
                return (false, false, string.Empty, string.Empty);

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var res = WinUiAutomationScanner.TryReadNotepadViaUia(wins[0].Hwnd);
            if (res.Handled)
            {
                var content = res.Content.Length > 12000 ? res.Content[..12000] + "\n…[truncated]" : res.Content;
                return (true, true, $"Read open Notepad window '{wins[0].Title}'.", content);
            }
            return (true, false, "Could not read text from the open Notepad window.", string.Empty);
        }

        private static (bool Handled, bool Success, string Message) TrySelectOrHighlightVisualStudioViaDte(
            string mode, string? findText, int? lineNumber, int? endLineNumber, IntPtr targetHwnd, string? windowQuery)
        {
            uint targetPid = 0;
            if (targetHwnd != IntPtr.Zero)
                GetWindowThreadProcessId(targetHwnd, out targetPid);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                IRunningObjectTable? rot = null;
                IBindCtx? bindCtx = null;
                IEnumMoniker? enumMon = null;
                try
                {
                    if (GetRunningObjectTable(0, out rot) != 0 || rot is null) return (false, false, string.Empty);
                    if (CreateBindCtx(0, out bindCtx) != 0 || bindCtx is null) return (false, false, string.Empty);
                    rot.EnumRunning(out enumMon);
                    if (enumMon is null) return (false, false, string.Empty);

                    dynamic? exactDte = null;
                    dynamic? fallbackDte = null;
                    var monikers = new IMoniker[1];
                    while (enumMon.Next(1, monikers, IntPtr.Zero) == 0)
                    {
                        var mon = monikers[0];
                        if (mon is null) continue;
                        try
                        {
                            mon.GetDisplayName(bindCtx, null, out string displayName);
                            if (string.IsNullOrEmpty(displayName) || !displayName.StartsWith("!VisualStudio.DTE.", StringComparison.OrdinalIgnoreCase))
                                continue;
                            uint monPid = 0;
                            int colon = displayName.LastIndexOf(':');
                            if (colon >= 0) uint.TryParse(displayName[(colon + 1)..], out monPid);
                            rot.GetObject(mon, out object comObj);
                            if (comObj is null) continue;
                            dynamic cand = comObj;
                            if (targetPid != 0 && monPid == targetPid) { exactDte = cand; break; }
                            if (fallbackDte is null)
                            {
                                try { if (cand.ActiveDocument is not null) fallbackDte = cand; } catch { }
                            }
                        }
                        catch { }
                        finally { try { Marshal.ReleaseComObject(mon); } catch { } }
                    }

                    dynamic? dte = exactDte ?? fallbackDte;
                    if (dte is null) return (false, false, string.Empty);
                    dynamic? activeDoc = dte.ActiveDocument;
                    if (activeDoc is null) return (true, false, "Visual Studio has no active open code document.");
                    dynamic? textDoc = activeDoc.Object("TextDocument");
                    if (textDoc is null) return (false, false, string.Empty);

                    string docName = "";
                    try { docName = (string)activeDoc.Name; } catch { docName = "document"; }
                    dynamic sel = textDoc.Selection;
                    int totalLines = Math.Max(1, (int)textDoc.EndPoint.Line);
                    string verb = mode.Equals("highlight", StringComparison.OrdinalIgnoreCase) ? "Highlighted" : "Selected";

                    if (!string.IsNullOrWhiteSpace(findText) && findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        sel.SelectAll();
                        return (true, true, $"{verb} all code in Visual Studio ({docName}).");
                    }
                    if (!string.IsNullOrWhiteSpace(findText))
                    {
                        dynamic fullStart = textDoc.StartPoint.CreateEditPoint();
                        string rawDoc = (string)fullStart.GetText(textDoc.EndPoint);
                        string normDoc = rawDoc.Replace("\r\n", "\n").Replace("\r", "\n");
                        string normFind = findText.Replace("\r\n", "\n").Replace("\r", "\n");
                        int searchFrom = lineNumber is int sln && sln > 1 ? FindLineStartOffset(normDoc, sln) : 0;
                        int idx = normDoc.IndexOf(normFind, searchFrom, StringComparison.Ordinal);
                        if (idx < 0) idx = normDoc.IndexOf(normFind, searchFrom, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0 && searchFrom > 0) idx = normDoc.IndexOf(normFind, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0)
                            return (true, false, $"Could not find '{findText}' in Visual Studio ({docName}).");
                        var (sLine, sCol) = OffsetToLineCol(normDoc, idx);
                        var (eLine, eCol) = OffsetToLineCol(normDoc, idx + normFind.Length);
                        sel.MoveToLineAndOffset(sLine, sCol, false);
                        sel.MoveToLineAndOffset(eLine, eCol, true);
                        return (true, true, $"{verb} '{findText}' in Visual Studio ({docName}).");
                    }
                    if (lineNumber is int ln && ln > 0)
                    {
                        int sLine = Math.Clamp(ln, 1, totalLines);
                        int eLine = endLineNumber is int el && el >= sLine ? Math.Clamp(el, sLine, totalLines) : sLine;
                        sel.MoveToLineAndOffset(sLine, 1, false);
                        sel.MoveToLineAndOffset(eLine, 1, true);
                        sel.EndOfLine(true);
                        return (true, true, eLine > sLine
                            ? $"{verb} lines {sLine}-{eLine} in Visual Studio ({docName})."
                            : $"{verb} line {sLine} in Visual Studio ({docName}).");
                    }

                    sel.SelectAll();
                    return (true, true, $"{verb} all code in Visual Studio ({docName}).");
                }
                catch (COMException cex) when (attempt < 2 &&
                    (cex.HResult == unchecked((int)0x80010001) || cex.HResult == unchecked((int)0x8001010A)))
                {
                    Thread.Sleep(150);
                }
                catch { return (false, false, string.Empty); }
                finally
                {
                    if (enumMon is not null) try { Marshal.ReleaseComObject(enumMon); } catch { }
                    if (bindCtx is not null) try { Marshal.ReleaseComObject(bindCtx); } catch { }
                    if (rot is not null) try { Marshal.ReleaseComObject(rot); } catch { }
                }
            }
            return (false, false, string.Empty);
        }

        public async Task<(bool Handled, bool Success, string Message)> SelectOrHighlightTextAsync(
            string mode, string? targetApp, string? findText, string? rangeOrRef, int? lineNumber, int? endLineNumber, string? color, CancellationToken ct)
        {
            _guard.Disarm();
            try
            {
                var q = (targetApp ?? string.Empty).Trim().ToLowerInvariant();
                bool explicitExcel = q.Contains("excel") || q.Contains("sheet") || q.Contains("workbook") || q.EndsWith(".xlsx");
                bool explicitWord = q.Contains("word") || q.Contains("winword") || q.Contains("resume") || q.EndsWith(".docx");
                bool explicitNotepad = q.Contains("notepad") && !q.Contains("++");

                // 1) Explicit Excel or Excel-style range/cell ref when Excel is open
                if (explicitExcel || (!explicitWord && !explicitNotepad && !string.IsNullOrWhiteSpace(rangeOrRef) &&
                    (OfficeDocumentService.TryParseCellRef(rangeOrRef.Split(':')[0].Trim(), out _, out _) ||
                     Regex.IsMatch(rangeOrRef.Trim(), @"^(?:row|col|column)\s+|^\d+:\d+$|^[A-Za-z]{1,3}:[A-Za-z]{1,3}$", RegexOptions.IgnoreCase))))
                {
                    var xl = TrySelectOrHighlightExcel(mode, findText, rangeOrRef, lineNumber, endLineNumber, color);
                    if (xl.Handled) return xl;
                }

                // 2) Explicit Word
                if (explicitWord)
                {
                    var wd = TrySelectOrHighlightWord(mode, findText, rangeOrRef, color);
                    if (wd.Handled) return wd;
                }

                // 3) Focus the target window (or active window behind Nano) and detect the live process
                var target = await FocusEditorTargetAsync(string.IsNullOrWhiteSpace(targetApp) ? null : targetApp, ct);
                if (!target.Ok)
                    return (true, false, target.Error);

                var proc = target.ProcName.ToLowerInvariant();

                // 4) Auto-route based on the focused foreground application!
                if (proc.Contains("excel"))
                {
                    var xl = TrySelectOrHighlightExcel(mode, findText, rangeOrRef, lineNumber, endLineNumber, color);
                    if (xl.Handled) return xl;
                }
                if (proc.Contains("winword") || target.Title.Contains("word", StringComparison.OrdinalIgnoreCase))
                {
                    var wd = TrySelectOrHighlightWord(mode, findText, rangeOrRef, color);
                    if (wd.Handled) return wd;
                }
                if (target.Profile.IsVisualStudio || (q.Contains("visual studio") && !q.Contains("code")))
                {
                    var vs = TrySelectOrHighlightVisualStudioViaDte(mode, findText, lineNumber, endLineNumber, target.Hwnd, targetApp);
                    if (vs.Handled) return vs;
                }

                // 5) Notepad / UIA TextPattern direct selection
                if ((target.Profile.IsNotepad || explicitNotepad) && !(lineNumber is > 0))
                {
                    var uiaSel = WinUiAutomationScanner.TrySelectTextViaUia(target.Hwnd, findText);
                    if (uiaSel.Handled) return uiaSel;
                }

                // 6) Universal keyboard selection/highlighting across ANY Code Editor or Notepad
                string verb = mode.Equals("highlight", StringComparison.OrdinalIgnoreCase) ? "Highlighted" : "Selected";
                if (!string.IsNullOrWhiteSpace(findText) && findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    _input.PressKeys("ctrl+a");
                    await Task.Delay(70, ct);
                    return (true, true, $"{verb} all text in {target.Profile.EditorId}.");
                }
                if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
                {
                    if (lineNumber is int startLn && startLn > 0)
                    {
                        await GoToLineAsync(target.Profile, startLn, ct);
                        _input.PressKeys("home");
                        await Task.Delay(40, ct);
                    }
                    if (!SetClipboardText(findText))
                        return (true, false, "Could not access clipboard to select matching text.");
                    _input.PressKeys(target.Profile.Find);
                    await Task.Delay(220, ct);
                    _input.PressKeys("ctrl+a");
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(95, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(160, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(80, ct);
                    return (true, true, $"{verb} '{findText}' in {target.Profile.EditorId}.");
                }
                if (lineNumber is int ln && ln > 0)
                {
                    await GoToLineAsync(target.Profile, ln, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    int extraLines = endLineNumber is int el && el > ln ? Math.Min(el - ln, 200) : 0;
                    for (int i = 0; i < extraLines; i++)
                    {
                        _input.PressKeys("shift+down");
                        await Task.Delay(18, ct);
                    }
                    _input.PressKeys("shift+end");
                    await Task.Delay(60, ct);
                    return (true, true, extraLines > 0
                        ? $"{verb} lines {ln}-{ln + extraLines} in {target.Profile.EditorId}."
                        : $"{verb} line {ln} in {target.Profile.EditorId}.");
                }

                _input.PressKeys("ctrl+a");
                await Task.Delay(70, ct);
                return (true, true, $"{verb} all text in {target.Profile.EditorId}.");
            }
            finally
            {
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
            }
        }

        public async Task<(bool Handled, bool Success, string Message)> TryEditOpenNotepadAsync(
            string operation, string newText, string? findText, string? windowQuery, CancellationToken ct)
        {
            var wins = WinUiAutomationScanner.FindWindows(string.IsNullOrWhiteSpace(windowQuery) ? "notepad" : windowQuery, includeMinimized: true);
            if (wins.Count == 0 && !string.IsNullOrWhiteSpace(windowQuery))
                wins = WinUiAutomationScanner.FindWindows("notepad", includeMinimized: true);
            if (wins.Count == 0)
                return (false, false, string.Empty);

            var hwnd = wins[0].Hwnd;
            _guard.Disarm();
            try
            {
                WinUiAutomationScanner.BringToFront(hwnd);
                await Task.Delay(200, ct);
                if (IsOwnWindowFocused())
                    return (true, false, "Refused to edit text inside Nano itself.");

                // 1) Direct UIA ValuePattern (instant, works on classic & Windows 11 Notepad without clipboard races)
                var uiaRes = WinUiAutomationScanner.TryEditNotepadViaUia(hwnd, operation, newText, findText);
                if (uiaRes.Handled)
                    return uiaRes;

                // 2) Keyboard/clipboard fallback for Windows 11 RichEditD2DPT when ValuePattern is unavailable
                var (focused, cx, cy) = WinUiAutomationScanner.FocusEditorSurface(hwnd, "notepad");
                if (!focused && cx > 0 && cy > 0 && !IsPointOverBar(cx, cy))
                {
                    _input.MoveAndClick(cx, cy);
                    await Task.Delay(100, ct);
                }

                var op = (operation ?? "append").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
                if (op is "write" or "overwrite")
                {
                    _input.PressKeys("ctrl+a");
                    await Task.Delay(70, ct);
                    if (!await PasteTextWithRetriesAsync(newText ?? string.Empty, ct))
                        _input.TypeText(newText ?? string.Empty);
                    return (true, true, "Updated content in open Notepad window.");
                }
                if (op == "clear")
                {
                    ClearActiveText();
                    return (true, true, "Cleared content in open Notepad window.");
                }
                if (op is "append" or "add")
                {
                    _input.PressKeys("ctrl+end");
                    await Task.Delay(60, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(50, ct);
                    if (!await PasteTextWithRetriesAsync(newText ?? string.Empty, ct))
                        _input.TypeText(newText ?? string.Empty);
                    return (true, true, "Appended content in open Notepad window.");
                }
                if (op == "replace" && !string.IsNullOrEmpty(findText))
                {
                    if (!SetClipboardText(findText))
                        return (true, false, "Could not set clipboard to find text in Notepad.");
                    _input.PressKeys("ctrl+f");
                    await Task.Delay(220, ct);
                    _input.PressKeys("ctrl+a");
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(90, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(160, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(90, ct);
                    if (!await PasteTextWithRetriesAsync(newText ?? string.Empty, ct))
                        _input.TypeText(newText ?? string.Empty);
                    return (true, true, "Replaced text in open Notepad window.");
                }
                if (op == "insert_after" && !string.IsNullOrEmpty(findText))
                {
                    if (!SetClipboardText(findText))
                        return (true, false, "Could not set clipboard to locate anchor in Notepad.");
                    _input.PressKeys("ctrl+f");
                    await Task.Delay(220, ct);
                    _input.PressKeys("ctrl+a");
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(90, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(160, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(90, ct);
                    _input.PressKeys("end");
                    await Task.Delay(50, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(50, ct);
                    if (!await PasteTextWithRetriesAsync(newText ?? string.Empty, ct))
                        _input.TypeText(newText ?? string.Empty);
                    return (true, true, "Inserted text in open Notepad window.");
                }
                if (op is "delete" or "remove")
                {
                    var target = !string.IsNullOrEmpty(findText) ? findText : newText;
                    if (string.IsNullOrEmpty(target))
                    {
                        ClearActiveText();
                        return (true, true, "Cleared content in open Notepad window.");
                    }
                    if (!SetClipboardText(target))
                        return (true, false, "Could not set clipboard to locate text to delete in Notepad.");
                    _input.PressKeys("ctrl+f");
                    await Task.Delay(220, ct);
                    _input.PressKeys("ctrl+a");
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(90, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(160, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(90, ct);
                    _input.PressKeys("delete");
                    await Task.Delay(70, ct);
                    return (true, true, "Deleted text in open Notepad window.");
                }

                return (false, false, string.Empty);
            }
            finally
            {
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
            }
        }

        public async Task<string?> TryOfflineTranscribeWavAsync(byte[] wavBytes, CancellationToken ct)
        {
            if (wavBytes is null || wavBytes.Length <= 44) return null;
            var tmpWav = Path.Combine(Path.GetTempPath(), $"nanosky-stt-{Guid.NewGuid():N}.wav");
            try
            {
                await File.WriteAllBytesAsync(tmpWav, wavBytes, ct);
                var safePath = tmpWav.Replace("'", "''");
                var script =
                    $"Add-Type -AssemblyName System.Speech; " +
                    $"$rec = New-Object System.Speech.Recognition.SpeechRecognitionEngine([System.Globalization.CultureInfo]::GetCultureInfo('en-US')); " +
                    $"$rec.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar)); " +
                    $"$rec.SetInputToWaveFile('{safePath}'); " +
                    $"$sb = New-Object System.Text.StringBuilder; " +
                    $"while ($true) {{ $res = $rec.Recognize(); if ($null -eq $res) {{ break }}; [void]$sb.Append($res.Text).Append(' ') }}; " +
                    $"$rec.Dispose(); Write-Output $sb.ToString().Trim()";
                var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is null) return null;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(TimeSpan.FromSeconds(15));
                var output = await proc.StandardOutput.ReadToEndAsync(linked.Token);
                await proc.WaitForExitAsync(linked.Token);
                var text = (output ?? string.Empty).Trim();
                return proc.ExitCode == 0 && text.Length > 0 ? text : null;
            }
            catch { return null; }
            finally
            {
                try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
            }
        }

        public async Task<bool> NavigateBrowserAsync(string? siteOrUrl, string? tabMode, string? browser, CancellationToken ct)
        {
            var url = Launcher.NormalizeUrl(siteOrUrl) ?? Launcher.KnownSite(siteOrUrl ?? string.Empty);
            if (url is null) return false;

            var wanted = BrowserNames.ExeFor(browser) is null ? null : browser!.ToLowerInvariant();
            var wins = WinUiAutomationScanner.BrowserWindows(wanted);
            if (wins.Count == 0)
            {
                try
                {
                    var exe = BrowserNames.ExeFor(wanted);
                    var psi = exe is null
                        ? new ProcessStartInfo(url) { UseShellExecute = true }
                        : new ProcessStartInfo(exe, (tabMode == "window" ? (exe == "firefox" ? "-new-window " : "--new-window ") : "") + url) { UseShellExecute = true };
                    Process.Start(psi);
                    return true;
                }
                catch { return Launcher.OpenUrl(url); }
            }

            var target = wins[0].Hwnd;
            _guard.Disarm();
            WinUiAutomationScanner.BringToFront(target);
            await Task.Delay(200, ct);

            _input.PressKeys(tabMode switch { "current" => "ctrl+l", "window" => "ctrl+n", _ => "ctrl+t" });
            await Task.Delay(tabMode == "window" ? 700 : 350, ct);
            if (tabMode == "current") _input.PressKeys("ctrl+a");
            _input.TypeText(url);
            await Task.Delay(200, ct);
            _input.PressKeys("enter");

            var (cx, cy) = GetCursorPosition();
            _guard.Arm(cx, cy);
            return true;
        }

        public async Task<bool> LaunchAppOrStartMenuAsync(string name, CancellationToken ct)
        {
            if (Launcher.OpenKnownApp(name)) return true;
            try
            {
                _guard.Disarm();
                _input.PressKeys("win");
                await Task.Delay(500, ct);
                _input.TypeText(name);
                await Task.Delay(450, ct);
                _input.PressKeys("enter");
                var (cx, cy) = GetCursorPosition();
                _guard.Arm(cx, cy);
                return true;
            }
            catch { return false; }
        }

        public int MinimizeWindows(string targetApp)
        {
            if (string.IsNullOrWhiteSpace(targetApp))
            {
                var cands = WinUiAutomationScanner.CandidateWindows(1);
                if (cands.Count == 0) return 0;
                ShowWindow(cands[0], 6 /*SW_MINIMIZE*/);
                return 1;
            }
            int count = 0;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == Environment.ProcessId || p.MainWindowHandle == IntPtr.Zero || p.MainWindowHandle == _ownHwnd) continue;
                    if (AppCommandParser.IsSelfProcessOrTitle(p.ProcessName, p.MainWindowTitle, p.Id, Environment.ProcessId)) continue;
                    if (p.ProcessName.Contains(targetApp, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(p.MainWindowTitle) && p.MainWindowTitle.Contains(targetApp, StringComparison.OrdinalIgnoreCase)))
                    {
                        ShowWindow(p.MainWindowHandle, 6 /*SW_MINIMIZE*/);
                        count++;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return count;
        }

        public bool ClearActiveText()
        {
            try
            {
                var cands = WinUiAutomationScanner.CandidateWindows(1);
                var fg = cands.Count > 0 ? cands[0] : GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    SetForegroundWindow(fg);
                    // Classic Notepad Edit control
                    var edit = FindWindowExW(fg, IntPtr.Zero, "Edit", null);
                    if (edit != IntPtr.Zero)
                    {
                        var empty = Marshal.StringToHGlobalUni(string.Empty);
                        try { SendMessageW(edit, 0x000C /*WM_SETTEXT*/, IntPtr.Zero, empty); }
                        finally { Marshal.FreeHGlobal(empty); }
                        return true;
                    }
                    // Windows 11 tabbed Notepad / UIA ValuePattern
                    if (WinUiAutomationScanner.ClearActiveTextViaUia(fg))
                        return true;
                }
                // Fallback: Ctrl+A then Backspace
                _input.PressKeys("ctrl+a");
                Thread.Sleep(80);
                PressBackspace();
                return true;
            }
            catch { return false; }
        }

        public void PressBackspace()
        {
            keybd_event(0x08, 0, 0, UIntPtr.Zero);
            keybd_event(0x08, 0, 2, UIntPtr.Zero);
        }

        public bool SetClipboardText(string text)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    IntPtr owner = attempt < 3 && _ownHwnd != IntPtr.Zero ? _ownHwnd : IntPtr.Zero;
                    if (!OpenClipboard(owner) && (owner == IntPtr.Zero || !OpenClipboard(IntPtr.Zero)))
                    {
                        Thread.Sleep(35);
                        continue;
                    }
                    try
                    {
                        EmptyClipboard();
                        var bytes = Encoding.Unicode.GetBytes((text ?? "") + "\0");
                        var hGlobal = GlobalAlloc(0x0042 /*GMEM_MOVEABLE | GMEM_ZEROINIT*/, (UIntPtr)bytes.Length);
                        if (hGlobal == IntPtr.Zero) return false;
                        var ptr = GlobalLock(hGlobal);
                        if (ptr == IntPtr.Zero) return false;
                        try { Marshal.Copy(bytes, 0, ptr, bytes.Length); }
                        finally { GlobalUnlock(hGlobal); }
                        return SetClipboardData(13 /*CF_UNICODETEXT*/, hGlobal) != IntPtr.Zero;
                    }
                    finally { CloseClipboard(); }
                }
                catch { Thread.Sleep(35); }
            }
            return false;
        }

        public bool OpenFileInShell(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return true;
            }
            catch { return false; }
        }

        public async Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct)
        {
            var lower = prompt.ToLowerInvariant().Trim();

            // 1a. Deterministic counted / last-N browser tab closing ("close last 3 tabs in chrome")
            if (BrowserCommandParser.TryParseMultiTabClose(prompt, out var multiClose) && multiClose is not null)
            {
                var wanted = multiClose.Browser;
                if (wanted is not null && BrowserNames.ExeFor(wanted) is null)
                    return (true, false, $"Unsupported browser '{wanted}'.");

                var wins = WinUiAutomationScanner.BrowserWindows(wanted);
                if (wins.Count == 0)
                    return (true, false, $"No open {wanted ?? "browser"} window found.");

                var targetHwnd = wins[0].Hwnd;
                var browserLabel = wins[0].Browser;
                if (targetHwnd == _ownHwnd)
                    return (true, false, "Refused to close NanoSky itself.");

                _guard.Disarm();
                WinUiAutomationScanner.BringToFront(targetHwnd);
                await Task.Delay(180, ct);
                if (IsOwnWindowFocused())
                    return (true, false, "Refused to send close shortcut to NanoSky itself.");

                int closed = 0;
                for (int i = 0; i < multiClose.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!IsWindowVisible(targetHwnd)) break;
                    if (GetForegroundWindow() != targetHwnd)
                    {
                        WinUiAutomationScanner.BringToFront(targetHwnd);
                        await Task.Delay(120, ct);
                    }
                    if (!IsWindowVisible(targetHwnd) || IsOwnWindowFocused()) break;

                    if (multiClose.FromEnd)
                    {
                        _input.PressKeys("ctrl+9");
                        await Task.Delay(95, ct);
                    }
                    else if (multiClose.FromStart)
                    {
                        _input.PressKeys("ctrl+1");
                        await Task.Delay(95, ct);
                    }

                    if (!IsWindowVisible(targetHwnd) || IsOwnWindowFocused()) break;
                    _input.PressKeys("ctrl+w");
                    closed++;
                    await Task.Delay(130, ct);
                }

                return (true, closed > 0, closed > 0
                    ? $"Closed {(multiClose.FromEnd ? "last " : multiClose.FromStart ? "first " : "")}{closed} tab{(closed == 1 ? "" : "s")} in {browserLabel}."
                    : $"Could not close tabs in {browserLabel}.");
            }

            // 1b. Deterministic single-shot browser tab actions (prevents "close current tab" from looping!)
            if (BrowserCommandParser.TryParseTabAction(prompt, out var tabAction) && tabAction is not null)
            {
                var combo = tabAction.Kind switch
                {
                    BrowserTabActionKind.CloseCurrentTab => "ctrl+w",
                    BrowserTabActionKind.NewTab => "ctrl+t",
                    BrowserTabActionKind.ReopenTab => "ctrl+shift+t",
                    BrowserTabActionKind.NextTab => "ctrl+tab",
                    BrowserTabActionKind.PreviousTab => "ctrl+shift+tab",
                    BrowserTabActionKind.ReloadTab => "ctrl+r",
                    BrowserTabActionKind.Back => "alt+left",
                    BrowserTabActionKind.Forward => "alt+right",
                    _ => ""
                };
                if (combo.Length > 0)
                {
                    if (!string.IsNullOrWhiteSpace(tabAction.Browser) || tabAction.Kind == BrowserTabActionKind.CloseCurrentTab)
                    {
                        var bw = WinUiAutomationScanner.BrowserWindows(tabAction.Browser);
                        if (bw.Count == 0)
                        {
                            if (!string.IsNullOrWhiteSpace(tabAction.Browser))
                                return (true, false, $"No open {tabAction.Browser} window found.");
                            FocusTargetWindow();
                            await Task.Delay(120, ct);
                        }
                        else
                        {
                            WinUiAutomationScanner.BringToFront(bw[0].Hwnd);
                            await Task.Delay(160, ct);
                        }
                    }
                    else
                    {
                        FocusTargetWindow();
                        await Task.Delay(80, ct);
                    }
                    if (tabAction.Kind == BrowserTabActionKind.CloseCurrentTab && IsOwnWindowFocused())
                        return (true, false, "Refused to send close shortcut to NanoSky itself.");
                    _input.PressKeys(combo);
                    await Task.Delay(120, ct);
                    return (true, true, tabAction.Kind == BrowserTabActionKind.CloseCurrentTab ? "Closed the current tab." : $"Sent {combo}.");
                }
            }

            // 2. Below-the-fold page lookup (e.g. Amazon product reviews -> Ctrl+F -> Enter -> Esc)
            if (BrowserCommandParser.TryParsePageFind(prompt, out var findReq) && findReq is not null)
            {
                var wins = WinUiAutomationScanner.CandidateWindows(1);
                var fg = wins.Count > 0 ? wins[0] : GetForegroundWindow();
                var title = WinWindowUtil.GetTitle(fg);
                if (WinUiAutomationScanner.IsBrowser(fg) &&
                    (string.IsNullOrWhiteSpace(findReq.SiteHint) || title.Contains(findReq.SiteHint, StringComparison.OrdinalIgnoreCase)))
                {
                    FocusTargetWindow();
                    await Task.Delay(80, ct);
                    _input.PressKeys("ctrl+f");
                    await Task.Delay(200, ct);
                    _input.PressKeys("ctrl+a");
                    _input.TypeText(findReq.SearchPhrase);
                    await Task.Delay(200, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(350, ct);
                    _input.PressKeys("esc");
                    return (true, true, $"Searched the page for “{findReq.SearchPhrase}”.");
                }
            }

            // 3. Minimize window(s)
            if (Regex.IsMatch(lower, @"\bminimi[sz]e\b") && !Regex.IsMatch(lower, @"\b(and|then|after|also)\b"))
            {
                var targetApp = Regex.Replace(lower, @"\b(minimize|minimise|window|the|please)\b", " ").Trim();
                targetApp = Regex.Replace(targetApp, @"\s+", " ");
                int minimized = MinimizeWindows(targetApp);
                var label = string.IsNullOrEmpty(targetApp) ? "window" : targetApp;
                return (true, minimized > 0, minimized > 0 ? $"Minimized {label}." : $"No matching window to minimize: {label}.");
            }

            // 4. Open site (browser-smart: current tab Ctrl+L, new tab Ctrl+T, new window Ctrl+N) or known app
            var open = OpenRequestParser.Parse(prompt);
            if (open is not null && !Regex.IsMatch(lower, @"\b(and|then|after|also)\b"))
            {
                if (Launcher.NormalizeUrl(open.Target) is not null || Launcher.KnownSite(open.Target) is not null)
                {
                    bool ok = await NavigateBrowserAsync(open.Target, open.TabMode, open.Browser, ct);
                    return (true, ok, ok ? $"Opened {open.Target}." : $"Could not open {open.Target}.");
                }
                if (Launcher.KnownApp(open.Target) is { } appExe && open.TabMode is null && open.Browser is null)
                {
                    bool ok = appExe.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? await NavigateBrowserAsync(appExe, "new_tab", null, ct)
                        : Launcher.OpenKnownApp(open.Target);
                    return (true, ok, ok ? $"Opened {open.Target}." : $"Could not open {open.Target}.");
                }
            }

            // 4b. Deterministic web search ("search for deals", "open browser and search for deals")
            if (BrowserCommandParser.TryParseWebSearch(prompt, out var searchQuery, out var searchBrowser) && !string.IsNullOrWhiteSpace(searchQuery))
            {
                var url = BrowserCommandParser.BuildSearchUrl(searchQuery);
                bool ok = await NavigateBrowserAsync(url, "new_tab", searchBrowser, ct);
                return (true, ok, ok ? $"Opened browser search for “{searchQuery}”." : $"Could not search for “{searchQuery}”.");
            }

            // 5. Backspace & literal "type ..."
            if (lower is "backspace" or "press backspace" or "hit backspace")
            {
                FocusTargetWindow();
                await Task.Delay(80, ct);
                PressBackspace();
                return (true, true, "Pressed Backspace.");
            }
            if (lower.StartsWith("type ") && !Regex.IsMatch(lower, @"\b(and|then|after)\b"))
            {
                var text = prompt[5..].Trim();
                FocusTargetWindow();
                await Task.Delay(80, ct);
                if (text.Equals("backspace", StringComparison.OrdinalIgnoreCase))
                {
                    PressBackspace();
                    return (true, true, "Pressed Backspace.");
                }
                if (text.Length > 0)
                {
                    _input.TypeText(text);
                    return (true, true, $"Typed “{text}”.");
                }
            }

            // 6. Close app/window via AppCommandParser (normalizes "close chrome window" -> "chrome",
            //    strictly refuses/excludes NanoSky itself, and sends WM_CLOSE only to matching target window(s)!)
            if (AppCommandParser.TryParseCloseApp(prompt, out var closeReq) && closeReq is not null)
            {
                if (closeReq.IsSelfTarget)
                    return (true, false, "Refusing to close NanoSky itself.");

                var target = closeReq.Target;
                if (string.IsNullOrEmpty(target))
                {
                    var top = WinUiAutomationScanner.CandidateWindows(1);
                    if (top.Count == 0) return (true, false, "No open window found to close.");
                    PostMessageW(top[0], 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
                    return (true, true, "Closed the active window.");
                }

                var matched = new List<IntPtr>();
                int selfPid = Environment.ProcessId;
                EnumWindows((h, _) =>
                {
                    if (h == IntPtr.Zero || h == _ownHwnd || !IsWindowVisible(h)) return true;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == (uint)selfPid) return true;
                    var title = WinWindowUtil.GetTitle(h);
                    if (string.IsNullOrWhiteSpace(title)) return true;
                    var proc = WinWindowUtil.GetProcessName(h);
                    if (AppCommandParser.IsSelfProcessOrTitle(proc, title, (int)pid, selfPid)) return true;

                    bool hit = proc.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                               proc.Contains(target, StringComparison.OrdinalIgnoreCase) ||
                               title.Contains(target, StringComparison.OrdinalIgnoreCase);
                    if (hit)
                    {
                        matched.Add(h);
                        if (closeReq.SingleWindow) return false; // topmost Z-order matching window only
                    }
                    return true;
                }, IntPtr.Zero);

                int closed = 0;
                foreach (var h in matched)
                {
                    if (PostMessageW(h, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero)) closed++;
                }
                return (true, closed > 0, closed > 0
                    ? (closeReq.SingleWindow ? $"Closed {target} window." : $"Closed {target}.")
                    : $"No open window matched {target}.");
            }

            return (false, false, string.Empty);
        }

        public byte[]? CaptureScreenSignature(int displayIndex)
        {
            const int W = ScreenWatcher.SigW, H = ScreenWatcher.SigH;
            var d = _displays.GetSelectedDisplay(displayIndex);
            var lum = new byte[W * H];
            IntPtr screen = GetDC(IntPtr.Zero);
            try
            {
                lock (SigLock)
                {
                    if (_sigDc == IntPtr.Zero)
                    {
                        _sigDc = CreateCompatibleDC(screen);
                        var bmi = new BITMAPINFO
                        {
                            bmiHeader = new BITMAPINFOHEADER
                            {
                                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                                biWidth = W,
                                biHeight = -H,
                                biPlanes = 1,
                                biBitCount = 32,
                                biCompression = 0
                            }
                        };
                        _sigBmp = CreateDIBSection(screen, ref bmi, 0, out _sigBits, IntPtr.Zero, 0);
                        _sigOld = SelectObject(_sigDc, _sigBmp);
                        _sigBgra = new byte[W * H * 4];
                    }
                    // COLORONCOLOR mode 3: much lower CPU cost than HALFTONE mode 4!
                    SetStretchBltMode(_sigDc, 3);
                    StretchBlt(_sigDc, 0, 0, W, H, screen, d.X, d.Y, Math.Max(1, d.Width), Math.Max(1, d.Height), 0x00CC0020);
                    Marshal.Copy(_sigBits, _sigBgra!, 0, _sigBgra!.Length);
                    var b = _sigBgra;
                    for (int i = 0, p = 0; i < lum.Length; i++, p += 4)
                        lum[i] = (byte)((b[p + 2] * 299 + b[p + 1] * 587 + b[p] * 114) / 1000);
                }
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
            return lum;
        }

        public void OnIdleMemoryTrim()
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastTrimTick) < 30_000) return;
            Interlocked.Exchange(ref _lastTrimTick, now);
            _ = Task.Run(() =>
            {
                try
                {
                    WinScreenCapture.TrimIdleBuffer();
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
                    using var p = Process.GetCurrentProcess();
                    SetProcessWorkingSetSize(p.Handle, new IntPtr(-1), new IntPtr(-1));
                }
                catch { }
            });
        }
    }

    internal static class WinWindowUtil
    {
        public static string GetTitle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new StringBuilder(256);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString().Trim();
        }
        public static string GetProcessName(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            GetWindowThreadProcessId(hwnd, out uint pid);
            try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; } catch { return ""; }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int dx, int dy, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int dx, int dy, int dw, int dh, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string? lpszClass, string? lpszWindow);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable pprot);
    [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);
}
#endif
