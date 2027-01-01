#if IOS
using NanoSky.Services;

namespace NanoSky.Maui.Platforms.iOS;

/// <summary>
/// iOS platform bundle. Full Chat/Streaming AI, JS UI, Male/Female voice across 6 accents,
/// Remove/Delete/Money approvals, and Confusion/Approval notifications run natively.
/// iOS sandboxing restricts cross-app desktop mouse/screen automation.
/// </summary>
public static class IosPlatformBundle
{
    public static NanoSky.Maui.Services.PlatformBundle Create() => new(
        new NanoSky.Maui.Services.PlatformServiceFactory.FallbackDisplayProvider(),
        new NanoSky.Maui.Services.PlatformServiceFactory.NoOpScreenCapture(),
        new NanoSky.Maui.Services.PlatformServiceFactory.NoOpDesktopInput(),
        new NanoSky.Maui.Services.PlatformServiceFactory.NoOpAccessibilityProvider(),
        PassThroughSecretProtector.Instance,
        new IosHooks());

    private sealed class IosHooks : INativeDesktopHooks
    {
        public bool SupportsDesktopAutomation => false;
        public string PlatformName => "iOS";
        public Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct)
            => Task.FromResult((false, false, string.Empty));
        public byte[]? CaptureScreenSignature(int displayIndex) => null;
        public void OnIdleMemoryTrim() => GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
    }
}
#endif
