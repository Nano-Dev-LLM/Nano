using System.Runtime.InteropServices;

namespace NanoSky.Maui.WinUI;

public partial class App : MauiWinUIApplication
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    public App()
    {
        // Guarantee identical physical pixels across BitBlt, UI Automation BoundingRectangle, and SetCursorPos/SendInput.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); /* DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 */ }
        catch { }

        // Keep the single embedded WebView2 Chromium process lean (low RAM & background CPU).
        Environment.SetEnvironmentVariable(
            "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
            "--disable-extensions --disable-background-networking --disable-sync " +
            "--disable-default-apps --disable-component-update --disable-gpu-shader-disk-cache " +
            "--no-first-run --js-flags=--max-old-space-size=64");
        InitializeComponent();
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
