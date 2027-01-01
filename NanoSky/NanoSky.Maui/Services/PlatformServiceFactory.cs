using NanoSky.Abstractions;
using NanoSky.Models;
using NanoSky.Services;
using DisplayInfo = NanoSky.Abstractions.DisplayInfo;

namespace NanoSky.Maui.Services;

public sealed record PlatformBundle(
    IDisplayProvider Displays,
    IScreenCapture Capture,
    IDesktopInput Input,
    IAccessibilityProvider Accessibility,
    ISecretProtector SecretProtector,
    INativeDesktopHooks Hooks,
    IMicCapture? Mic = null,
    ILiveAudioPlayer? AudioPlayer = null,
    IOverlayHost? Overlay = null,
    IAnnotationHost? Annotation = null,
    IInterruptGuard? InterruptGuard = null);

/// <summary>Selects the native OS adapter bundle for Windows, macOS (Mac Catalyst), Android, or iOS.</summary>
public static class PlatformServiceFactory
{
    public static PlatformBundle Create()
    {
#if WINDOWS
        return Platforms.Windows.WindowsPlatformBundle.Create();
#elif MACCATALYST
        return Platforms.MacCatalyst.MacPlatformBundle.Create();
#elif ANDROID
        return Platforms.Android.AndroidPlatformBundle.Create();
#elif IOS
        return Platforms.iOS.IosPlatformBundle.Create();
#else
        return new PlatformBundle(
            new FallbackDisplayProvider(),
            new NoOpScreenCapture(),
            new NoOpDesktopInput(),
            new NoOpAccessibilityProvider(),
            PassThroughSecretProtector.Instance,
            NoOpDesktopHooks.Instance);
#endif
    }

    internal sealed class FallbackDisplayProvider : IDisplayProvider
    {
        private static readonly DisplayInfo Primary = new(0, "Primary Display", 0, 0, 1280, 720, true);
        public IReadOnlyList<DisplayInfo> GetDisplays() => [Primary];
        public DisplayInfo GetSelectedDisplay(int index) => Primary;
    }

    internal sealed class NoOpScreenCapture : IScreenCapture
    {
        public CaptureResult Capture(SteeringSpeed speed, IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes = null, bool drawGrid = false, int? maxLongEdge = null, long? jpegQuality = null, int displayIndex = 0)
            => new(Array.Empty<byte>(), "image/jpeg", 1, 1, 1, 1, 0, 0);
        public (CaptureResult Shot, int OriginX, int OriginY) CaptureRegion(int x, int y, int w, int h, bool drawGrid, int displayIndex = 0)
            => (Capture(SteeringSpeed.Default), 0, 0);
    }

    internal sealed class NoOpDesktopInput : IDesktopInput
    {
        public void MovePointer(int x, int y) { }
        public void MoveAndClick(int x, int y) { }
        public void Click(bool right, int count) { }
        public void Drag(int x1, int y1, int x2, int y2) { }
        public bool PressKeys(string? combo) => false;
        public Task ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken token) => Task.CompletedTask;
        public void TypeText(string text) { }
    }

    internal sealed class NoOpAccessibilityProvider : IAccessibilityProvider
    {
        public Task<UiSnapshot> GetSnapshotAsync(int displayIndex, CancellationToken token)
            => Task.FromResult(new UiSnapshot("Device", "NanoSky", IntPtr.Zero, Array.Empty<UiElement>()));
    }
}
