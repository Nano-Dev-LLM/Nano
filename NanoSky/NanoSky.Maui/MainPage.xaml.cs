using System.Text.Json;
using NanoSky.Services;
#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace NanoSky.Maui;

public partial class MainPage : ContentPage
{
    private readonly NanoSkyShellController _controller;
    private bool _loaded;
    private string _activeTheme = "midnight";
    private int _lastW = 380;
    private int _lastH = 74;
#if WINDOWS
    private bool _wv2Attached;
    private bool _winConfigured;
    private bool _useWin10RgnFallback;
    private IntPtr _hwnd;
    private Microsoft.UI.Windowing.AppWindow? _appWindow;
    private Microsoft.UI.Windowing.OverlappedPresenter? _presenter;
    private Microsoft.UI.Xaml.Controls.WebView2? _wv2;
    private int _dragStartX;
    private int _dragStartY;
    private double _dragScale = 1.0;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
#elif MACCATALYST
    private bool _macConfigured;
    private double _dragStartX;
    private double _dragStartY;
#endif

    public MainPage(NanoSkyShellController controller)
    {
        InitializeComponent();
        _controller = controller;
        _controller.PostToJs += OnHostPostToJs;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private async void OnPageLoaded(object? sender, EventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        ConfigureDesktopWindow();
        ConfigurePlatformWebView();
        await LoadUnifiedWebUiAsync();
    }

    private void OnPageUnloaded(object? sender, EventArgs e)
    {
        _controller.PostToJs -= OnHostPostToJs;
#if WINDOWS || MACCATALYST
        FlyoutWindowHost.CloseAll();
#endif
        _controller.Dispose();
    }

    private void ConfigureDesktopWindow()
    {
#if WINDOWS
        if (_winConfigured) return;
        if (Window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window win)
        {
            _winConfigured = true;
            try
            {
                // Disable MAUI/WinUI extended titlebar reservation, then strip OS border & caption bar.
                win.ExtendsContentIntoTitleBar = false;
                _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
                if (_hwnd != IntPtr.Zero)
                {
                    _controller.AttachHostWindow(_hwnd);

                    var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
                    _appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
                    if (_appWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                    {
                        _presenter = presenter;
                        presenter.IsAlwaysOnTop = true;
                        presenter.IsMaximizable = false;
                        presenter.IsMinimizable = false;
                        presenter.IsResizable = false;
                        presenter.SetBorderAndTitleBar(false, false);
                    }

                    var scale = GetDpiScale();
                    int initW = (int)Math.Round(380 * scale);
                    int initH = (int)Math.Round(74 * scale);
                    _appWindow?.Resize(new global::Windows.Graphics.SizeInt32(initW, initH));

                    // Strip lingering Win32 frame edges and apply DWM dark mode + darker theme border color.
                    var palette = FlyoutWindowHost.GetPalette(_activeTheme);
                    _useWin10RgnFallback = !FlyoutWindowHost.StripOsFrameAndMatchBorder(_hwnd, palette, applyFrameChange: true);
                    if (_useWin10RgnFallback) ApplyRoundRegion(initW, initH, scale);
                    FlyoutWindowHost.SetWindowOpacity(_hwnd, 245); // 96% floating window opacity
                    if (Window is not null)
                    {
                        Window.Activated += (_, _) => ApplyThemeBorderColor(_activeTheme, reapplyFrame: true);
                        try { Window.Dispatcher.Dispatch(() => ApplyThemeBorderColor(_activeTheme, reapplyFrame: true)); } catch { }
                    }

                    ApplyThemeBorderColor(_activeTheme, reapplyFrame: true);

                    var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
                    if (_appWindow is not null && displayArea is not null)
                    {
                        int x = displayArea.WorkArea.X + Math.Max(0, (displayArea.WorkArea.Width - initW) / 2);
                        int y = displayArea.WorkArea.Y + 12;
                        _appWindow.Move(new global::Windows.Graphics.PointInt32(x, y));
                    }
                }
            }
            catch { }
        }
#elif MACCATALYST
        if (_macConfigured) return;
        _macConfigured = true;
        try
        {
            if (Window is not null)
                Window.Activated += (_, _) => HideMacTitlebar();
            HideMacTitlebar();
        }
        catch { }
#endif
    }

#if MACCATALYST
    private void HideMacTitlebar()
    {
        try
        {
            if (Window?.Handler?.PlatformView is UIKit.UIWindow mainUiWin)
                mainUiWin.Alpha = (System.Runtime.InteropServices.NFloat)0.96;
            foreach (var scene in UIKit.UIApplication.SharedApplication.ConnectedScenes.OfType<UIKit.UIWindowScene>())
            {
                if (scene.Titlebar is not null)
                {
                    scene.Titlebar.TitleVisibility = UIKit.UITitlebarTitleVisibility.Hidden;
                    scene.Titlebar.ToolbarStyle = UIKit.UITitlebarToolbarStyle.UnifiedCompact;
                    scene.Titlebar.AutoHidesToolbarInFullScreen = true;
                    scene.Titlebar.Toolbar = null;
                }
            }
            var nsAppCls = ObjCRuntime.Class.GetHandle("NSApplication");
            if (nsAppCls != IntPtr.Zero)
            {
                var shared = ObjcMsgSendIntPtr(nsAppCls, ObjCRuntime.Selector.GetHandle("sharedApplication"));
                if (shared != IntPtr.Zero)
                {
                    var keyWin = ObjcMsgSendIntPtr(shared, ObjCRuntime.Selector.GetHandle("keyWindow"));
                    HideStandardMacButtons(keyWin);
                }
            }
        }
        catch { }
    }

    internal static void HideStandardMacButtons(IntPtr nsWindow)
    {
        if (nsWindow == IntPtr.Zero) return;
        try
        {
            var btnSel = ObjCRuntime.Selector.GetHandle("standardWindowButton:");
            var hideSel = ObjCRuntime.Selector.GetHandle("setHidden:");
            for (long i = 0; i <= 2; i++)
            {
                var btn = ObjcMsgSendIntPtrLong(nsWindow, btnSel, i);
                if (btn != IntPtr.Zero) ObjcMsgSendVoidBool(btn, hideSel, true);
            }
        }
        catch { }
    }
#endif

    private void ApplyThemeBorderColor(string? themeId, bool reapplyFrame = false)
    {
        _activeTheme = string.IsNullOrWhiteSpace(themeId) ? "midnight" : themeId.Trim().ToLowerInvariant();
        var palette = FlyoutWindowHost.GetPalette(_activeTheme);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                if (Application.Current is not null)
                    Application.Current.UserAppTheme = palette.IsLight ? AppTheme.Light : AppTheme.Dark;
                var frameColor = Color.FromArgb(palette.WinBorderHex);
                BackgroundColor = frameColor;
                BridgeWebView.BackgroundColor = frameColor;
            }
            catch { }
#if WINDOWS
            try
            {
                if (reapplyFrame)
                {
                    if (Window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window win)
                    {
                        win.ExtendsContentIntoTitleBar = false;
                        try { win.SetTitleBar(null); } catch { }
                        FlyoutWindowHost.CollapseMauiTitleBarElements(win.Content);
                    }
                    if (_presenter is not null)
                    {
                        _presenter.IsResizable = false;
                        _presenter.SetBorderAndTitleBar(false, false);
                    }
                }
                if (_hwnd != IntPtr.Zero)
                {
                    FlyoutWindowHost.StripOsFrameAndMatchBorder(_hwnd, palette, applyFrameChange: reapplyFrame);
                    FlyoutWindowHost.SetWindowOpacity(_hwnd, 245); // 96% floating window opacity
                }
                if (_wv2 is not null)
                {
                    var (r, g, b) = FlyoutWindowHost.ParseHexRgb(palette.WinBorderHex);
                    _wv2.DefaultBackgroundColor = global::Windows.UI.Color.FromArgb(255, r, g, b);
                }
            }
            catch { }
#elif MACCATALYST
            try
            {
                if (Window?.Handler?.PlatformView is UIKit.UIWindow mainUiWin)
                    mainUiWin.Alpha = (System.Runtime.InteropServices.NFloat)0.96;
            }
            catch { }
#endif
        });
    }

#if WINDOWS
    private double GetDpiScale()
    {
        if (_hwnd == IntPtr.Zero) return 1.0;
        try
        {
            uint dpi = GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch { return 1.0; }
    }

    private void ApplyRoundRegion(int pxW, int pxH, double scale)
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            int d = Math.Max(14, (int)Math.Round(24 * scale)); // ~12px radius rounded corners
            var rgn = CreateRoundRectRgn(0, 0, pxW + 1, pxH + 1, d, d);
            if (rgn != IntPtr.Zero) SetWindowRgn(_hwnd, rgn, true);
        }
        catch { }
    }
#endif

    private void ConfigurePlatformWebView()
    {
#if WINDOWS
        if (BridgeWebView.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.WebView2 wv2)
        {
            _wv2 = wv2;
            var (r, g, b) = FlyoutWindowHost.ParseHexRgb(FlyoutWindowHost.GetPalette(_activeTheme).WinBorderHex);
            try { wv2.DefaultBackgroundColor = global::Windows.UI.Color.FromArgb(255, r, g, b); } catch { }
            if (wv2.CoreWebView2 is not null)
                AttachCoreWebView2(wv2.CoreWebView2);
            else
                wv2.CoreWebView2Initialized += (_, _) =>
                {
                    if (wv2.CoreWebView2 is not null)
                        AttachCoreWebView2(wv2.CoreWebView2);
                    ApplyThemeBorderColor(_activeTheme);
                };
        }
#elif ANDROID
        if (BridgeWebView.Handler?.PlatformView is Android.Webkit.WebView awv)
        {
            awv.Settings.JavaScriptEnabled = true;
            awv.Settings.DomStorageEnabled = true;
            awv.Settings.CacheMode = Android.Webkit.CacheModes.NoCache;
        }
#endif
    }

#if WINDOWS
    private void AttachCoreWebView2(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        if (_wv2Attached) return;
        _wv2Attached = true;
        core.MemoryUsageTargetLevel = Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Low;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.WebMessageReceived += (_, args) =>
        {
            var raw = args.TryGetWebMessageAsString();
            HandleBridgeMessage(raw);
        };
    }
#endif

    private async Task LoadUnifiedWebUiAsync()
    {
        try
        {
            var html = await ReadAssetTextAsync("WebUI/index.html");
            var css = await ReadAssetTextAsync("WebUI/nanosky-ui.css");
            var voiceJs = await ReadAssetTextAsync("WebUI/nanosky-voice.js");
            var appJs = await ReadAssetTextAsync("WebUI/nanosky-app.js");

            html = html
                .Replace("<link rel=\"stylesheet\" href=\"nanosky-ui.css\" />", $"<style>{css}</style>", StringComparison.OrdinalIgnoreCase)
                .Replace("<script src=\"nanosky-voice.js\"></script>", $"<script>{voiceJs}</script>", StringComparison.OrdinalIgnoreCase)
                .Replace("<script src=\"nanosky-app.js\"></script>", $"<script>{appJs}</script>", StringComparison.OrdinalIgnoreCase);

            BridgeWebView.Source = new HtmlWebViewSource { Html = html };
        }
        catch (Exception ex)
        {
            BridgeWebView.Source = new HtmlWebViewSource
            {
                Html = $"<html><body style='background:#0b0e17;color:#f8fafc;font-family:sans-serif;padding:16px;'>NanoSky UI failed to load: {System.Net.WebUtility.HtmlEncode(ex.Message)}</body></html>"
            };
        }
    }

    private static async Task<string> ReadAssetTextAsync(string logicalPath)
    {
        using var stream = await FileSystem.OpenAppPackageFileAsync(logicalPath);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private void OnWebViewNavigating(object? sender, WebNavigatingEventArgs e)
    {
        const string prefix = "nanosky://bridge?m=";
        if (e.Url is not null && e.Url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            var encoded = e.Url[prefix.Length..];
            var json = Uri.UnescapeDataString(encoded);
            HandleBridgeMessage(json);
        }
    }

    private void HandleBridgeMessage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var tEl))
            {
                var type = (tEl.GetString() ?? "").ToLowerInvariant();
                switch (type)
                {
                    case "resize_window":
                    {
                        bool expand = root.TryGetProperty("expanded", out var ex) && ex.GetBoolean();
                        int w = root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv) ? wv : (expand ? 560 : 380);
                        int h = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : (expand ? 495 : 74);
                        SetDesktopSize(Math.Max(340, w), Math.Max(70, h));
                        return;
                    }
                    case "set_theme":
                    {
                        var th = root.TryGetProperty("theme", out var thEl) ? thEl.GetString() : null;
                        ApplyThemeBorderColor(th);
                        break; // also forward to controller to persist
                    }
                    case "drag_start":
                        BeginWindowDrag();
                        return;
                    case "drag_move":
                    {
                        int dx = root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetInt32(out var xVal) ? xVal : 0;
                        int dy = root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetInt32(out var yVal) ? yVal : 0;
                        MoveWindowByDelta(dx, dy);
                        return;
                    }
                    case "minimize_window":
                        MinimizeDesktopWindow();
                        return;
                    case "restore_window":
                        RestoreDesktopWindow();
                        return;
                    case "close_window":
                        MainThread.BeginInvokeOnMainThread(() => Application.Current?.Quit());
                        return;
                }
            }
        }
        catch { }
        _ = _controller.HandleJsMessageAsync(json);
    }

    private void BeginWindowDrag()
    {
#if WINDOWS
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_appWindow is null) return;
            _dragStartX = _appWindow.Position.X;
            _dragStartY = _appWindow.Position.Y;
            _dragScale = GetDpiScale();
        });
#elif MACCATALYST
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (Window is null) return;
            _dragStartX = Window.X;
            _dragStartY = Window.Y;
        });
#endif
    }

    private void MoveWindowByDelta(int dx, int dy)
    {
#if WINDOWS
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_appWindow is null) return;
            int nx = _dragStartX + (int)Math.Round(dx * _dragScale);
            int ny = _dragStartY + (int)Math.Round(dy * _dragScale);
            _appWindow.Move(new global::Windows.Graphics.PointInt32(nx, ny));
        });
#elif MACCATALYST
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (Window is null) return;
            Window.X = _dragStartX + dx;
            Window.Y = _dragStartY + dy;
        });
#endif
    }

    private void MinimizeDesktopWindow()
    {
#if WINDOWS
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try { _presenter?.Minimize(); } catch { }
        });
#elif MACCATALYST
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                var nsAppCls = ObjCRuntime.Class.GetHandle("NSApplication");
                if (nsAppCls != IntPtr.Zero)
                {
                    var shared = ObjcMsgSendIntPtr(nsAppCls, ObjCRuntime.Selector.GetHandle("sharedApplication"));
                    if (shared != IntPtr.Zero)
                    {
                        var keyWin = ObjcMsgSendIntPtr(shared, ObjCRuntime.Selector.GetHandle("keyWindow"));
                        if (keyWin != IntPtr.Zero)
                            ObjcMsgSendVoidIntPtr(keyWin, ObjCRuntime.Selector.GetHandle("performMiniaturize:"), IntPtr.Zero);
                    }
                }
            }
            catch { }
        });
#endif
    }

    private void RestoreDesktopWindow()
    {
        _lastW = 0;
        _lastH = 0;
#if WINDOWS
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                _presenter?.Restore();
                if (_appWindow is not null)
                {
                    var scale = GetDpiScale();
                    int pxW = (int)Math.Round(380 * scale);
                    int pxH = (int)Math.Round(74 * scale);
                    _appWindow.Resize(new global::Windows.Graphics.SizeInt32(pxW, pxH));
                    var winId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
                    var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(winId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
                    if (displayArea is not null)
                    {
                        int x = displayArea.WorkArea.X + Math.Max(0, (displayArea.WorkArea.Width - pxW) / 2);
                        int y = displayArea.WorkArea.Y + 12;
                        _appWindow.Move(new global::Windows.Graphics.PointInt32(x, y));
                    }
                    ApplyThemeBorderColor(_activeTheme, reapplyFrame: true);
                }
            }
            catch { }
        });
#elif MACCATALYST
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                var nsAppCls = ObjCRuntime.Class.GetHandle("NSApplication");
                if (nsAppCls != IntPtr.Zero)
                {
                    var shared = ObjcMsgSendIntPtr(nsAppCls, ObjCRuntime.Selector.GetHandle("sharedApplication"));
                    if (shared != IntPtr.Zero)
                    {
                        var keyWin = ObjcMsgSendIntPtr(shared, ObjCRuntime.Selector.GetHandle("keyWindow"));
                        if (keyWin != IntPtr.Zero)
                            ObjcMsgSendVoidIntPtr(keyWin, ObjCRuntime.Selector.GetHandle("deminiaturize:"), IntPtr.Zero);
                    }
                }
                if (Window is not null) { Window.Width = 380; Window.Height = 74; }
            }
            catch { }
        });
#endif
    }

#if MACCATALYST
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSendIntPtr(IntPtr receiver, IntPtr selector);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSendIntPtrLong(IntPtr receiver, IntPtr selector, long arg1);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendVoidIntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendVoidBool(IntPtr receiver, IntPtr selector, bool arg1);
#endif

    private void SetDesktopSize(int width, int height)
    {
        if (_lastW == width && _lastH == height) return;
        _lastW = width;
        _lastH = height;
#if WINDOWS
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                if (_appWindow is not null)
                {
                    var scale = GetDpiScale();
                    int pxW = (int)Math.Round(width * scale);
                    int pxH = (int)Math.Round(height * scale);
                    _appWindow.Resize(new global::Windows.Graphics.SizeInt32(pxW, pxH));
                    if (_hwnd != IntPtr.Zero)
                        FlyoutWindowHost.StripOsFrameAndMatchBorder(_hwnd, FlyoutWindowHost.GetPalette(_activeTheme), applyFrameChange: true);
                    if (_useWin10RgnFallback) ApplyRoundRegion(pxW, pxH, scale);
                    return;
                }
            }
            catch { }
            if (Window is not null) { Window.Width = width; Window.Height = height; }
        });
#elif MACCATALYST
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (Window is not null) { Window.Width = width; Window.Height = height; }
        });
#endif
    }

    private void OnHostPostToJs(string json)
    {
        if (json.Contains("\"theme\"", StringComparison.Ordinal) ||
            json.Contains("\"confirm\"", StringComparison.Ordinal) ||
            json.Contains("\"input\"", StringComparison.Ordinal) ||
            json.Contains("\"annotation\"", StringComparison.Ordinal) ||
            json.Contains("\"message\"", StringComparison.Ordinal) ||
            json.Contains("\"inspect_result\"", StringComparison.Ordinal) ||
            json.Contains("\"dismiss_confirm\"", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var tEl))
                {
                    var type = (tEl.GetString() ?? "").ToLowerInvariant();
                    if (type == "theme" && root.TryGetProperty("theme", out var thEl))
                    {
                        ApplyThemeBorderColor(thEl.GetString());
                    }
                    else if (type == "settings" && root.TryGetProperty("settings", out var sEl) &&
                             sEl.TryGetProperty("theme", out var sthEl))
                    {
                        ApplyThemeBorderColor(sthEl.GetString());
                    }
#if WINDOWS || MACCATALYST
                    else if (type == "dismiss_confirm")
                    {
                        var rid = root.TryGetProperty("requestId", out var rEl) ? rEl.GetString() : null;
                        MainThread.BeginInvokeOnMainThread(() => FlyoutWindowHost.DismissConfirm(rid));
                        return;
                    }
                    else if (type is "confirm" or "input" or "annotation" or "message" or "inspect_result")
                    {
                        var cloned = root.Clone();
                        var themeSnapshot = _activeTheme;
                        IntPtr owner =
#if WINDOWS
                            _hwnd;
#else
                            IntPtr.Zero;
#endif
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            if (type == "confirm")
                                FlyoutWindowHost.ShowConfirm(cloned, themeSnapshot, owner, reply => _ = _controller.HandleJsMessageAsync(reply));
                            else if (type == "input")
                                FlyoutWindowHost.ShowInput(cloned, themeSnapshot, owner, reply => _ = _controller.HandleJsMessageAsync(reply));
                            else if (type == "annotation")
                                FlyoutWindowHost.ShowAnnotation(cloned, themeSnapshot, owner, reply => _ = _controller.HandleJsMessageAsync(reply));
                            else if (type == "message")
                                FlyoutWindowHost.ShowMessage(cloned, themeSnapshot, owner);
                            else
                                FlyoutWindowHost.ShowInspect(cloned, themeSnapshot, owner);
                        });
                        return;
                    }
#endif
                }
            }
            catch { }
        }

        var jsArg = JsonSerializer.Serialize(json);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try { _ = BridgeWebView.EvaluateJavaScriptAsync($"window.nanoskyReceive && window.nanoskyReceive({jsArg});"); }
            catch { }
        });
    }
}
