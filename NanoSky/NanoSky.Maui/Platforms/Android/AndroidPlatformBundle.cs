#if ANDROID
using NanoSky.Abstractions;
using NanoSky.Services;
using DisplayInfo = NanoSky.Abstractions.DisplayInfo;

namespace NanoSky.Maui.Platforms.Android;

/// <summary>
/// Android platform bundle. Full Chat/Streaming AI, JS UI, themes, 85%-opacity modals, Male/Female voice across 6 accents,
/// Remove/Delete/Money approvals, Confusion/Approval notifications, clipboard copy, and URL launching run natively.
/// Cross-app screen capture &amp; tap injection require optional Android AccessibilityService / MediaProjection permissions.
/// </summary>
public static class AndroidPlatformBundle
{
    public static NanoSky.Maui.Services.PlatformBundle Create() => new(
        new AndroidDisplayProvider(),
        new NanoSky.Maui.Services.PlatformServiceFactory.NoOpScreenCapture(),
        new NanoSky.Maui.Services.PlatformServiceFactory.NoOpDesktopInput(),
        new NanoSky.Maui.Services.PlatformServiceFactory.NoOpAccessibilityProvider(),
        PassThroughSecretProtector.Instance,
        new AndroidHooks());

    private sealed class AndroidDisplayProvider : IDisplayProvider
    {
        public IReadOnlyList<DisplayInfo> GetDisplays()
        {
            try
            {
                var d = Microsoft.Maui.Devices.DeviceDisplay.Current.MainDisplayInfo;
                int w = d.Width > 0 ? (int)Math.Round(d.Width) : 1080;
                int h = d.Height > 0 ? (int)Math.Round(d.Height) : 2400;
                return [new DisplayInfo(0, $"Android Screen ({w}×{h})", 0, 0, w, h, true)];
            }
            catch
            {
                return [new DisplayInfo(0, "Android Screen", 0, 0, 1080, 2400, true)];
            }
        }

        public DisplayInfo GetSelectedDisplay(int index) => GetDisplays()[0];
    }

    private sealed class AndroidHooks : INativeDesktopHooks
    {
        public bool SupportsDesktopAutomation => false;
        public string PlatformName => "Android";
        public byte[]? CaptureScreenSignature(int displayIndex) => null;
        public void OnIdleMemoryTrim() => GC.Collect(2, GCCollectionMode.Optimized, blocking: false);

        public Task<bool> NavigateBrowserAsync(string? siteOrUrl, string? tabMode, string? browser, CancellationToken ct)
        {
            var url = (siteOrUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(url)) return Task.FromResult(false);
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url;
            return OpenUriAsync(url);
        }

        public bool OpenFileInShell(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            _ = OpenUriAsync(path);
            return true;
        }

        public bool SetClipboardText(string text)
        {
            try
            {
                Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(async () =>
                {
                    try { await Microsoft.Maui.ApplicationModel.Clipboard.Default.SetTextAsync(text ?? ""); }
                    catch { }
                });
                return true;
            }
            catch { return false; }
        }

        public async Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct)
        {
            var p = (prompt ?? "").Trim();
            if (p.StartsWith("open http", StringComparison.OrdinalIgnoreCase))
            {
                var url = p[5..].Trim();
                bool ok = await OpenUriAsync(url);
                return (true, ok, ok ? $"Opened {url}" : $"Could not open {url}");
            }
            return (false, false, string.Empty);
        }

        private static async Task<bool> OpenUriAsync(string url)
        {
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
                return await Microsoft.Maui.ApplicationModel.MainThread.InvokeOnMainThreadAsync(async () =>
                    await Microsoft.Maui.ApplicationModel.Launcher.Default.OpenAsync(uri));
            }
            catch { return false; }
        }
    }
}
#endif
