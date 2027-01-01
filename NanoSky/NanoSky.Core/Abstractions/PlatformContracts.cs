using NanoSky.Models;
using NanoSky.Services;

namespace NanoSky.Abstractions;

public sealed record DisplayInfo(int Index, string Name, int X, int Y, int Width, int Height, bool IsPrimary);

public sealed record CaptureTarget(int DisplayIndex = 0, bool IncludeGrid = false, int? MaxLongEdge = null, long? JpegQuality = null);

public sealed record UiSnapshot(
    string WindowTitle,
    string ProcessName,
    IntPtr WindowHandle,
    IReadOnlyList<UiElement> Elements,
    bool UnexpectedModalDetected = false,
    string? ModalDescription = null);

public interface IDisplayProvider
{
    IReadOnlyList<DisplayInfo> GetDisplays();
    DisplayInfo GetSelectedDisplay(int index);
}

public interface IScreenCapture
{
    CaptureResult Capture(SteeringSpeed speed, IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes = null, bool drawGrid = false, int? maxLongEdge = null, long? jpegQuality = null, int displayIndex = 0);
    (CaptureResult Shot, int OriginX, int OriginY) CaptureRegion(int x, int y, int w, int h, bool drawGrid, int displayIndex = 0);
}

public interface IDesktopInput
{
    void MovePointer(int x, int y);
    void MoveAndClick(int x, int y);
    void Click(bool right, int count);
    void Drag(int x1, int y1, int x2, int y2);
    bool PressKeys(string? combo);
    Task ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken token);
    void TypeText(string text);
}

public interface IAccessibilityProvider
{
    Task<UiSnapshot> GetSnapshotAsync(int displayIndex, CancellationToken token);
}

public interface IActionPolicy
{
    PolicyDecision Evaluate(ScreenStep step, string? targetWindow, bool confirmRisky, string? modelRiskReason = null);
}

public interface IActionVerifier
{
    VerificationResult Verify(VerificationInput input);
}

public interface IVoiceOutput : IDisposable
{
    bool IsSpeaking { get; }
    DateTime LastSpokeEndedUtc { get; }
    event Action<bool>? SpeakingStateChanged;
    Task SpeakAsync(string text, VoiceProfile profile, double rate = 1.0, double volume = 1.0, CancellationToken ct = default);
    void Stop();
    IReadOnlyList<string> GetAvailableVoices();
}

public interface IPopupHost : IDisposable
{
    void ShowToast(JsToastMessage message);
    Task<JsConfirmResult> ShowConfirmAsync(JsConfirmRequest request, CancellationToken ct = default);
    Task<JsInputResult> ShowInputAsync(JsInputRequest request, CancellationToken ct = default);
}

/// <summary>Native low-overhead microphone capture (Windows waveIn + UtteranceDetector; NoOp fallback on platforms using Web Speech).</summary>
public interface IMicCapture : IDisposable
{
    bool IsSupported { get; }
    bool IsRecording { get; }
    bool DetectorEnabled { get; set; }
    void SetPauseSeconds(double seconds);
    void SetSuppressed(bool suppressed) { }
    bool Start(out string? error);
    void Stop();
    event Action<int>? PauseCountdownTick;
    event Action<byte[]>? UtteranceReady;
    event Action<bool>? SpeechStateChanged;
    event Action<byte[]>? ChunkCaptured;
    event Action<string>? Warning;
}

/// <summary>Native 24 kHz mono PCM16 playback for duplex streaming voices (Gemini Live / OpenAI Realtime).</summary>
public interface ILiveAudioPlayer : IDisposable
{
    bool IsSupported { get; }
    bool IsPlaying { get; }
    void Enqueue(byte[] pcm24k);
    void Flush();
    void Clear();
}

/// <summary>Transient click-through, capture-excluded visual guide overlay (ring/box/arrow/label).</summary>
public interface IOverlayHost : IDisposable
{
    void Show(ScreenStep step);
    void Clear();
    void SetTheme(string themeId) { }
}

/// <summary>Transient on-screen red drawing layer ("click this") burned into frames sent to the model.</summary>
public interface IAnnotationHost : IDisposable
{
    bool IsSupported { get; }
    bool IsDrawing { get; }
    bool HasStrokes { get; }
    event Action<bool>? DrawingChanged;
    void StartDrawing();
    void StopDrawing();
    void Clear();
    IReadOnlyList<IReadOnlyList<(int X, int Y)>> SnapshotPhysical();
}

/// <summary>User-takeover mouse/keyboard guard (active ONLY while executing), double-Esc stop, and Ctrl+Shift+Space hotkey.</summary>
public interface IInterruptGuard : IDisposable
{
    Func<int, int, bool>? IgnoreMouseAt { get; set; }
    event Action? UserTookControl;
    event Action? EscapePressedTwice;
    event Action? HotkeyPressed;
    void AttachHostWindow(IntPtr hwnd);
    void Activate();
    void Deactivate();
    void Arm(int cursorX, int cursorY);
    void Disarm();
}

public sealed class NoOpMicCapture : IMicCapture
{
    public static readonly NoOpMicCapture Instance = new();
    public bool IsSupported => false;
    public bool IsRecording => false;
    public bool DetectorEnabled { get; set; } = true;
    public void SetPauseSeconds(double seconds) { }
    public bool Start(out string? error) { error = "Native microphone capture is unavailable on this platform."; return false; }
    public void Stop() { }
    public event Action<int>? PauseCountdownTick { add { } remove { } }
    public event Action<byte[]>? UtteranceReady { add { } remove { } }
    public event Action<bool>? SpeechStateChanged { add { } remove { } }
    public event Action<byte[]>? ChunkCaptured { add { } remove { } }
    public event Action<string>? Warning { add { } remove { } }
    public void Dispose() { }
}

public sealed class NoOpLiveAudioPlayer : ILiveAudioPlayer
{
    public static readonly NoOpLiveAudioPlayer Instance = new();
    public bool IsSupported => false;
    public bool IsPlaying => false;
    public void Enqueue(byte[] pcm24k) { }
    public void Flush() { }
    public void Clear() { }
    public void Dispose() { }
}

public sealed class NoOpOverlayHost : IOverlayHost
{
    public static readonly NoOpOverlayHost Instance = new();
    public void Show(ScreenStep step) { }
    public void Clear() { }
    public void Dispose() { }
}

public sealed class NoOpAnnotationHost : IAnnotationHost
{
    public static readonly NoOpAnnotationHost Instance = new();
    public bool IsSupported => false;
    public bool IsDrawing => false;
    public bool HasStrokes => false;
    public event Action<bool>? DrawingChanged { add { } remove { } }
    public void StartDrawing() { }
    public void StopDrawing() { }
    public void Clear() { }
    public IReadOnlyList<IReadOnlyList<(int X, int Y)>> SnapshotPhysical() => Array.Empty<IReadOnlyList<(int X, int Y)>>();
    public void Dispose() { }
}

public sealed class NoOpInterruptGuard : IInterruptGuard
{
    public static readonly NoOpInterruptGuard Instance = new();
    public Func<int, int, bool>? IgnoreMouseAt { get; set; }
    public event Action? UserTookControl { add { } remove { } }
    public event Action? EscapePressedTwice { add { } remove { } }
    public event Action? HotkeyPressed { add { } remove { } }
    public void AttachHostWindow(IntPtr hwnd) { }
    public void Activate() { }
    public void Deactivate() { }
    public void Arm(int cursorX, int cursorY) { }
    public void Disarm() { }
    public void Dispose() { }
}

