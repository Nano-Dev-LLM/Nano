#if WINDOWS
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NanoSky.Abstractions;
using NanoSky.Services;

namespace NanoSky.Maui.Platforms.Windows;

/// <summary>
/// Pure winmm.dll waveIn microphone capture (32x100ms ring, polled every 100ms ONLY while recording).
/// Restores real Windows voice input without relying on WebView2 SpeechRecognition.
/// </summary>
internal sealed class WinMicRecorder : IMicCapture
{
    private const int WAVE_MAPPER = -1;
    private const int CALLBACK_NULL = 0;
    private const uint WAVE_FORMAT_PCM = 1;
    private const int WHDR_DONE = 1;
    private const int BufCount = 32;
    private const int BufBytes = UtteranceDetector.NominalChunkBytes;

    private static readonly int HdrSize = Marshal.SizeOf<WAVEHDR>();
    private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwFlags));
    private static readonly int BytesRecOffset = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwBytesRecorded));

    private readonly object _lock = new();
    private readonly UtteranceDetector _detector = new(2.0);
    private readonly IntPtr[] _hdrs = new IntPtr[BufCount];
    private readonly IntPtr[] _data = new IntPtr[BufCount];
    private readonly byte[] _scratch = new byte[BufBytes];
    private Timer? _timer;
    private IntPtr _hWaveIn;
    private int _next;
    private volatile bool _isRecording;
    private bool _warned;
    private DateTime _startedUtc;

    public bool IsSupported => true;
    public bool IsRecording => _isRecording;
    public bool DetectorEnabled { get; set; } = true;
    public void SetPauseSeconds(double seconds) => _detector.SetPauseSeconds(seconds);
    public void SetSuppressed(bool suppressed) => _detector.SetSuppressed(suppressed);

    public event Action<int>? PauseCountdownTick;
    public event Action<byte[]>? UtteranceReady;
    public event Action<bool>? SpeechStateChanged;
    public event Action<byte[]>? ChunkCaptured;
    public event Action<string>? Warning;

    public WinMicRecorder()
    {
        _detector.CountdownTick += s => PauseCountdownTick?.Invoke(s);
        _detector.SpeechStateChanged += s => SpeechStateChanged?.Invoke(s);
        _detector.UtteranceReady += pcm => UtteranceReady?.Invoke(UtteranceDetector.ToWav(pcm));
    }

    public bool Start(out string? error)
    {
        error = null;
        lock (_lock)
        {
            if (_isRecording) return true;
            if (waveInGetNumDevs() <= 0)
            {
                error = "No microphone detected by Windows.";
                return false;
            }
            try
            {
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = (ushort)WAVE_FORMAT_PCM,
                    nChannels = 1,
                    nSamplesPerSec = UtteranceDetector.SampleRate,
                    nAvgBytesPerSec = UtteranceDetector.SampleRate * 2,
                    nBlockAlign = 2,
                    wBitsPerSample = 16
                };
                int hr = waveInOpen(out _hWaveIn, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
                if (hr != 0 || _hWaveIn == IntPtr.Zero)
                {
                    _hWaveIn = IntPtr.Zero;
                    error = $"Cannot open microphone (winmm error {hr}). Check Windows Settings > Privacy > Microphone.";
                    return false;
                }
                for (int i = 0; i < BufCount; i++)
                {
                    _data[i] = Marshal.AllocHGlobal(BufBytes);
                    _hdrs[i] = Marshal.AllocHGlobal(HdrSize);
                    Marshal.StructureToPtr(new WAVEHDR { lpData = _data[i], dwBufferLength = BufBytes }, _hdrs[i], false);
                    waveInPrepareHeader(_hWaveIn, _hdrs[i], HdrSize);
                    waveInAddBuffer(_hWaveIn, _hdrs[i], HdrSize);
                }
                hr = waveInStart(_hWaveIn);
                if (hr != 0)
                {
                    Cleanup();
                    error = $"Cannot start microphone (winmm error {hr}).";
                    return false;
                }
                _next = 0;
                _warned = false;
                _detector.Reset();
                _startedUtc = DateTime.UtcNow;
                _isRecording = true;
                _timer ??= new Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
                _timer.Change(100, 100);
                return true;
            }
            catch (Exception ex)
            {
                Cleanup();
                _isRecording = false;
                error = ex.Message;
                return false;
            }
        }
    }

    private void OnTick(object? state)
    {
        if (!_isRecording) return;
        lock (_lock)
        {
            if (!_isRecording || _hWaveIn == IntPtr.Zero) return;
            for (int guard = 0; guard < BufCount; guard++)
            {
                var h = _hdrs[_next];
                if (h == IntPtr.Zero || (Marshal.ReadInt32(h, FlagsOffset) & WHDR_DONE) == 0) break;
                int n = Math.Min(Marshal.ReadInt32(h, BytesRecOffset), BufBytes);
                if (n > 0)
                {
                    Marshal.Copy(_data[_next], _scratch, 0, n);
                    if (ChunkCaptured is not null)
                    {
                        var copy = new byte[n];
                        Buffer.BlockCopy(_scratch, 0, copy, 0, n);
                        ChunkCaptured.Invoke(copy);
                    }
                    if (DetectorEnabled) _detector.Feed(_scratch, n);
                    if (!_isRecording) return;
                }
                waveInUnprepareHeader(_hWaveIn, h, HdrSize);
                Marshal.WriteInt32(h, BytesRecOffset, 0);
                Marshal.WriteInt32(h, FlagsOffset, 0);
                waveInPrepareHeader(_hWaveIn, h, HdrSize);
                waveInAddBuffer(_hWaveIn, h, HdrSize);
                _next = (_next + 1) % BufCount;
            }
            if (!_warned && DetectorEnabled && (DateTime.UtcNow - _startedUtc).TotalSeconds > 4 && _detector.MaxRmsSeen < 3)
            {
                _warned = true;
                Warning?.Invoke("Mic is returning silence. Check Windows Settings > Privacy > Microphone.");
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _isRecording = false;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            Cleanup();
            _detector.Reset();
        }
    }

    private void Cleanup()
    {
        try
        {
            if (_hWaveIn != IntPtr.Zero)
            {
                waveInStop(_hWaveIn);
                waveInReset(_hWaveIn);
                for (int i = 0; i < BufCount; i++)
                    if (_hdrs[i] != IntPtr.Zero) waveInUnprepareHeader(_hWaveIn, _hdrs[i], HdrSize);
                waveInClose(_hWaveIn);
                _hWaveIn = IntPtr.Zero;
            }
        }
        catch { }
        finally
        {
            for (int i = 0; i < BufCount; i++)
            {
                if (_hdrs[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_hdrs[i]); _hdrs[i] = IntPtr.Zero; }
                if (_data[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_data[i]); _data[i] = IntPtr.Zero; }
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _timer?.Dispose();
        _timer = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR { public IntPtr lpData; public uint dwBufferLength, dwBytesRecorded; public IntPtr dwUser; public uint dwFlags, dwLoops; public IntPtr lpNext, reserved; }

    [DllImport("winmm.dll")] private static extern int waveInGetNumDevs();
    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr phwi, int uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInStop(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr hwi);
}

/// <summary>
/// Pure winmm.dll waveOut 24 kHz mono PCM16 audio player (ZERO System.Media / ZERO WinForms).
/// Worker thread spawns lazily on first Enqueue so Chat-only users pay zero thread overhead.
/// </summary>
internal sealed class WinLiveAudioPlayer : ILiveAudioPlayer
{
    private const int SampleRate = 24000;
    private const int SegmentBytes = SampleRate * 2; // 1 s chunks
    private const int WHDR_DONE = 1;
    private static readonly int HdrSize = Marshal.SizeOf<WAVEHDR>();
    private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwFlags));

    private readonly BlockingCollection<byte[]> _queue = new();
    private readonly List<byte> _pending = new();
    private readonly object _lock = new();
    private Timer? _idleFlush;
    private Thread? _thread;
    private IntPtr _hWaveOut;
    private volatile bool _disposed;
    private int _playing;
    private long _lastWriteTick;

    public bool IsSupported => true;
    public bool IsPlaying
    {
        get
        {
            if (Volatile.Read(ref _playing) != 0 || _queue.Count > 0) return true;
            lock (_lock) if (_pending.Count > 0) return true;
            long last = Interlocked.Read(ref _lastWriteTick);
            return last != 0 && (Environment.TickCount64 - last) < 400;
        }
    }

    public void Enqueue(byte[] pcm24k)
    {
        if (_disposed || pcm24k.Length == 0) return;
        lock (_lock)
        {
            EnsureStarted();
            _pending.AddRange(pcm24k);
            Interlocked.Exchange(ref _lastWriteTick, Environment.TickCount64);
            if (_pending.Count >= SegmentBytes) { FlushLocked(); return; }
            _idleFlush?.Change(350, Timeout.Infinite);
        }
    }

    public void Flush() { lock (_lock) FlushLocked(); }

    public void Clear()
    {
        lock (_lock) _pending.Clear();
        while (_queue.TryTake(out _)) { }
        Interlocked.Exchange(ref _lastWriteTick, 0);
        IntPtr hw;
        lock (_lock) hw = _hWaveOut;
        if (hw != IntPtr.Zero) { try { waveOutReset(hw); } catch { } }
    }

    private void EnsureStarted()
    {
        if (_thread is not null) return;
        _idleFlush = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _thread = new Thread(PlayLoop) { IsBackground = true, Name = "NanoSky Live Audio" };
        _thread.Start();
    }

    private void FlushLocked()
    {
        if (_pending.Count == 0 || _disposed) return;
        var chunk = _pending.ToArray();
        _pending.Clear();
        try { _queue.Add(chunk); } catch { }
    }

    private void PlayLoop()
    {
        var fmt = new WAVEFORMATEX
        {
            wFormatTag = 1,
            nChannels = 1,
            nSamplesPerSec = SampleRate,
            nAvgBytesPerSec = SampleRate * 2,
            nBlockAlign = 2,
            wBitsPerSample = 16
        };
        if (waveOutOpen(out var hw, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0 || hw == IntPtr.Zero)
            return;
        lock (_lock) _hWaveOut = hw;

        try
        {
            foreach (var pcm in _queue.GetConsumingEnumerable())
            {
                if (_disposed || pcm.Length == 0) break;
                Interlocked.Exchange(ref _playing, 1);
                var dataPtr = Marshal.AllocHGlobal(pcm.Length);
                var hdrPtr = Marshal.AllocHGlobal(HdrSize);
                try
                {
                    Marshal.Copy(pcm, 0, dataPtr, pcm.Length);
                    Marshal.StructureToPtr(new WAVEHDR { lpData = dataPtr, dwBufferLength = (uint)pcm.Length }, hdrPtr, false);
                    if (waveOutPrepareHeader(hw, hdrPtr, HdrSize) == 0 && waveOutWrite(hw, hdrPtr, HdrSize) == 0)
                    {
                        while (!_disposed && (Marshal.ReadInt32(hdrPtr, FlagsOffset) & WHDR_DONE) == 0)
                            Thread.Sleep(15);
                    }
                    waveOutUnprepareHeader(hw, hdrPtr, HdrSize);
                }
                finally
                {
                    Marshal.FreeHGlobal(hdrPtr);
                    Marshal.FreeHGlobal(dataPtr);
                    Interlocked.Exchange(ref _lastWriteTick, Environment.TickCount64);
                    Interlocked.Exchange(ref _playing, 0);
                }
            }
        }
        finally
        {
            lock (_lock) _hWaveOut = IntPtr.Zero;
            try { waveOutReset(hw); waveOutClose(hw); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleFlush?.Dispose();
        Clear();
        try { _queue.CompleteAdding(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR { public IntPtr lpData; public uint dwBufferLength, dwBytesRecorded; public IntPtr dwUser; public uint dwFlags, dwLoops; public IntPtr lpNext, reserved; }

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);
}

/// <summary>
/// Pure Win32 takeover guard: WH_MOUSE_LL + WH_KEYBOARD_LL installed on a dedicated message thread ONLY
/// between Activate() and Deactivate() (ZERO idle CPU/threads). Also registers Ctrl+Shift+Space on host HWND.
/// </summary>
internal sealed class WinInterruptGuard : IInterruptGuard
{
    private const int WH_MOUSE_LL = 14;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_QUIT = 0x0012;
    private const int GWLP_WNDPROC = -4;
    private const int HOTKEY_ID = 0x5A1D;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint VK_SPACE = 0x20;
    private const int VK_ESCAPE = 0x1B;

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly object _lock = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hwnd;
    private IntPtr _prevWndProc;
    private SubclassProc? _subclassProc;
    private volatile bool _armed;
    private int _expectedX, _expectedY;
    private DateTime _lastEsc = DateTime.MinValue;

    public Func<int, int, bool>? IgnoreMouseAt { get; set; }
    public event Action? UserTookControl;
    public event Action? EscapePressedTwice;
    public event Action? HotkeyPressed;

    public void AttachHostWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hwnd == hwnd) return;
        DetachHotkey();
        _hwnd = hwnd;
        try
        {
            RegisterHotKey(hwnd, HOTKEY_ID, MOD_CONTROL | MOD_SHIFT, VK_SPACE);
            _subclassProc = HostWndProc;
            var newProc = Marshal.GetFunctionPointerForDelegate(_subclassProc);
            _prevWndProc = SetWindowLongPtrW(hwnd, GWLP_WNDPROC, newProc);
        }
        catch { }
    }

    private IntPtr HostWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke();
            return IntPtr.Zero;
        }
        return _prevWndProc != IntPtr.Zero ? CallWindowProcW(_prevWndProc, hwnd, msg, wParam, lParam) : IntPtr.Zero;
    }

    public void Activate()
    {
        lock (_lock)
        {
            if (_hookThread is not null) return;
            var ready = new ManualResetEventSlim(false);
            _hookThread = new Thread(() => RunHookLoop(ready)) { IsBackground = true, Name = "NanoSky Hooks" };
            _hookThread.Start();
            ready.Wait(1000);
            ready.Dispose();
        }
    }

    public void Deactivate()
    {
        _armed = false;
        uint tid;
        lock (_lock)
        {
            tid = _hookThreadId;
            _hookThreadId = 0;
            _hookThread = null;
        }
        if (tid != 0) PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    public void Arm(int cursorX, int cursorY) { _expectedX = cursorX; _expectedY = cursorY; _armed = true; }
    public void Disarm() => _armed = false;

    private void RunHookLoop(ManualResetEventSlim ready)
    {
        LowLevelProc mouseProc = (nCode, wp, lp) =>
        {
            if (nCode >= 0 && _armed && wp.ToInt32() == WM_MOUSEMOVE)
            {
                int x = Marshal.ReadInt32(lp, 0);
                int y = Marshal.ReadInt32(lp, 4);
                if ((Math.Abs(x - _expectedX) > 28 || Math.Abs(y - _expectedY) > 28) && IgnoreMouseAt?.Invoke(x, y) != true)
                {
                    _armed = false;
                    UserTookControl?.Invoke();
                }
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wp, lp);
        };
        LowLevelProc keyProc = (nCode, wp, lp) =>
        {
            if (nCode >= 0 && wp.ToInt32() == WM_KEYDOWN)
            {
                int vk = Marshal.ReadInt32(lp);
                if (vk == VK_ESCAPE)
                {
                    var now = DateTime.UtcNow;
                    if ((now - _lastEsc).TotalMilliseconds <= 1000) { _armed = false; _lastEsc = DateTime.MinValue; EscapePressedTwice?.Invoke(); }
                    _lastEsc = now;
                }
                else if (_armed && GetForegroundWindow() != _hwnd)
                {
                    _armed = false;
                    UserTookControl?.Invoke();
                }
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wp, lp);
        };

        var mod = GetModuleHandleW(null);
        var mh = SetWindowsHookExW(WH_MOUSE_LL, mouseProc, mod, 0);
        var kh = SetWindowsHookExW(WH_KEYBOARD_LL, keyProc, mod, 0);
        lock (_lock) _hookThreadId = GetCurrentThreadId();
        ready.Set();

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (mh != IntPtr.Zero) UnhookWindowsHookEx(mh);
        if (kh != IntPtr.Zero) UnhookWindowsHookEx(kh);
        GC.KeepAlive(mouseProc);
        GC.KeepAlive(keyProc);
    }

    private void DetachHotkey()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            UnregisterHotKey(_hwnd, HOTKEY_ID);
            if (_prevWndProc != IntPtr.Zero)
                SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, _prevWndProc);
        }
        catch { }
        _prevWndProc = IntPtr.Zero;
        _hwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        Deactivate();
        DetachHotkey();
    }

    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
#endif
