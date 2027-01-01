using System.Text.Json;
using Microsoft.Maui.Controls.Shapes;
#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace NanoSky.Maui;

/// <summary>
/// Lightweight native MAUI flyout window host for Confirm, Input, Annotation, Message, and Inspect dialogs on Windows and Mac Catalyst.
/// Uses pure native controls (zero extra WebView2 process) with darker theme-matched borders, rounded corners,
/// always-on-top positioning beside the main capsule, and 98.5% window opacity.
/// </summary>
internal static class FlyoutWindowHost
{
    private static readonly object Sync = new();
    private static readonly List<Window> OpenWindows = new();
#if WINDOWS
    private static readonly List<Microsoft.UI.Xaml.Window> OpenWinUiWindows = new();
#endif
    private static readonly Dictionary<string, Action> ActiveConfirms = new(StringComparer.Ordinal);
    // Modal content-box bounds (outer window wraps compact card padding + action footer around content box).
    internal const int MinContentWidth = 200;
    internal const int MinContentHeight = 150;
    internal const int MaxContentWidth = 820;
    internal const int MaxContentHeight = 605;
    internal const int MinFlyoutWidth = MinContentWidth;
    internal const int MinFlyoutHeight = MinContentHeight;
    internal const int MaxFlyoutWidth = MaxContentWidth;
    internal const int MaxFlyoutHeight = MaxContentHeight;

    public static void DismissConfirm(string? requestId)
    {
        Action? dismiss = null;
        lock (Sync)
        {
            if (!string.IsNullOrEmpty(requestId) && ActiveConfirms.TryGetValue(requestId, out var fn))
            {
                dismiss = fn;
                ActiveConfirms.Remove(requestId);
            }
            else if (ActiveConfirms.Count > 0)
            {
                var last = ActiveConfirms.Last();
                dismiss = last.Value;
                ActiveConfirms.Remove(last.Key);
            }
        }
        dismiss?.Invoke();
    }

    internal readonly record struct ThemePalette(
        string Id,
        string WinBorderHex,
        string BgHex, string SurfaceHex, string InputBgHex,
        string BevelHiHex, string BevelLoHex, string BorderHex,
        string TextHex, string MutedHex, string AccentHex,
        string AccentBgHex, string AccentSoftHex, string OkHex, string OkBgHex,
        string DangerHex, string DangerBgHex, string DangerSoftHex)
    {
        public bool IsLight => string.Equals(Id, "light", StringComparison.OrdinalIgnoreCase);
    }

    internal static ThemePalette GetPalette(string? themeId) => (themeId ?? "midnight").Trim().ToLowerInvariant() switch
    {
        "emerald" => new("emerald", "#030605", "#0B110F", "#121C18", "#0C1411", "#1B2E27", "#030605", "#22352E", "#ECFDF5", "#8FB3A5", "#10B981", "#047857", "#0F2C22", "#34D399", "#0D2B22", "#F43F5E", "#881337", "#2B111A"),
        "nord" => new("nord", "#0D1017", "#1B202B", "#242A38", "#1C222E", "#2F384A", "#0D1017", "#364054", "#ECEFF4", "#A0AEC0", "#88C0D0", "#4C6F94", "#29384A", "#A3BE8C", "#243025", "#BF616A", "#7C353D", "#352126"),
        "light" => new("light", "#94A3B8", "#E2E8F0", "#F8FAFC", "#FFFFFF", "#CBD5E1", "#64748B", "#CBD5E1", "#0F172A", "#64748B", "#0284C7", "#0284C7", "#E0F2FE", "#16A34A", "#DCFCE7", "#DC2626", "#DC2626", "#FEE2E2"),
        _ => new("midnight", "#04060A", "#0B0E17", "#131927", "#0C111E", "#1F2B42", "#04060A", "#25324A", "#F1F5F9", "#8FA2BF", "#38BDF8", "#0369A1", "#112A45", "#22C55E", "#102A20", "#EF4444", "#881337", "#2B111A")
    };

    internal static (byte R, byte G, byte B) ParseHexRgb(string hex)
    {
        var h = (hex ?? "").Trim().TrimStart('#');
        if (h.Length == 6 &&
            byte.TryParse(h[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(h[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(h[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
            return (r, g, b);
        return (4, 6, 10);
    }

#if WINDOWS
    internal static int ToColorRef(string hex)
    {
        var (r, g, b) = ParseHexRgb(hex);
        return r | (g << 8) | (b << 16); // Win32 COLORREF = 0x00BBGGRR
    }

    /// <summary>
    /// Removes ALL Win32 titlebar/caption/border flags (WS_CAPTION, WS_SYSMENU, WS_THICKFRAME, etc.),
    /// converts the window to headless WS_POPUP | WS_CLIPCHILDREN, and sets DWM dark mode, darker border color, and rounded corners.
    /// </summary>
    internal static bool StripOsFrameAndMatchBorder(IntPtr hwnd, ThemePalette p, bool applyFrameChange)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (applyFrameChange)
            {
                const int GWL_STYLE = -16;
                const int GWL_EXSTYLE = -20;
                const int WS_BORDER = 0x00800000;
                const int WS_DLGFRAME = 0x00400000;
                const int WS_CAPTION = 0x00C00000;
                const int WS_SYSMENU = 0x00080000;
                const int WS_THICKFRAME = 0x00040000;
                const int WS_MINIMIZEBOX = 0x00020000;
                const int WS_MAXIMIZEBOX = 0x00010000;
                const int WS_CLIPCHILDREN = 0x02000000;
                const int WS_POPUP = unchecked((int)0x80000000);
                const int WS_EX_DLGMODALFRAME = 0x00000001;
                const int WS_EX_WINDOWEDGE = 0x00000100;
                const int WS_EX_CLIENTEDGE = 0x00000200;
                const int WS_EX_STATICEDGE = 0x00020000;
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_APPWINDOW = 0x00040000;

                int style = GetWindowLongW(hwnd, GWL_STYLE);
                int cleanStyle = (style & ~(WS_BORDER | WS_DLGFRAME | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX)) | WS_POPUP | WS_CLIPCHILDREN;
                if (cleanStyle != style) SetWindowLongW(hwnd, GWL_STYLE, cleanStyle);

                int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
                int cleanEx = (exStyle & ~(WS_EX_DLGMODALFRAME | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE | WS_EX_STATICEDGE | WS_EX_APPWINDOW)) | WS_EX_TOOLWINDOW;
                if (cleanEx != exStyle) SetWindowLongW(hwnd, GWL_EXSTYLE, cleanEx);

                EnsureZeroNonClientArea(hwnd);

                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOMOVE = 0x0002;
                const uint SWP_NOZORDER = 0x0004;
                const uint SWP_NOACTIVATE = 0x0010;
                const uint SWP_FRAMECHANGED = 0x0020;
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }

            int darkMode = p.IsLight ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref darkMode, sizeof(int));

            int borderColor = ToColorRef(p.WinBorderHex);
            DwmSetWindowAttribute(hwnd, 34 /*DWMWA_BORDER_COLOR*/, ref borderColor, sizeof(int));
            DwmSetWindowAttribute(hwnd, 35 /*DWMWA_CAPTION_COLOR*/, ref borderColor, sizeof(int));

            int roundPref = 2; // DWMWCP_ROUND
            return DwmSetWindowAttribute(hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref roundPref, sizeof(int)) == 0;
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point { public int X; public int Y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Win32Point lpPoint);
    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);
    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, nuint dwRefData);
    private static readonly SubclassProc FramelessSubclass = HandleFramelessMessage;
    private static readonly HashSet<IntPtr> SubclassedWindows = new();
    private const nuint FramelessSubclassId = 0x4E414E4F; // 'NANO'

    private static IntPtr HandleFramelessMessage(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, nuint dwRefData)
    {
        const uint WM_NCDESTROY = 0x0082;
        const uint WM_NCCALCSIZE = 0x0083;
        const uint WM_NCPAINT = 0x0085;
        const uint WM_NCACTIVATE = 0x0086;
        // Return 0 on WM_NCCALCSIZE / WM_NCPAINT and 1 on WM_NCACTIVATE so zero OS title bar/caption pixels ever paint.
        if (uMsg == WM_NCCALCSIZE && wParam != IntPtr.Zero)
            return IntPtr.Zero;
        if (uMsg == WM_NCPAINT)
            return IntPtr.Zero;
        if (uMsg == WM_NCACTIVATE)
            return new IntPtr(1);
        if (uMsg == WM_NCDESTROY)
        {
            lock (Sync) SubclassedWindows.Remove(hWnd);
            try { RemoveWindowSubclass(hWnd, FramelessSubclass, uIdSubclass); } catch { }
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    internal static void EnsureZeroNonClientArea(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        lock (Sync)
        {
            if (SubclassedWindows.Contains(hwnd)) return;
            if (SetWindowSubclass(hwnd, FramelessSubclass, FramelessSubclassId, 0))
                SubclassedWindows.Add(hwnd);
        }
    }

    /// <summary>Collapses any internal MAUI/WinUI AppTitleBar/WindowHeader element injected above ContentPage.</summary>
    internal static void CollapseMauiTitleBarElements(Microsoft.UI.Xaml.UIElement? root, int depth = 0)
    {
        if (root is null || depth > 8) return;
        try
        {
            if (root is Microsoft.UI.Xaml.FrameworkElement fe)
            {
                var name = fe.Name ?? "";
                if (name is "AppTitleBar" or "MauiAppTitleBar" or "TitleBar" or "WindowHeader"
                    or "CustomTitleBar" or "TitleBarBorder" or "TopPadding" or "TitleBarMinHeight"
                    or "NavigationViewHeader" or "HeaderContent" ||
                    fe.GetType().Name.Contains("TitleBar", StringComparison.OrdinalIgnoreCase))
                {
                    fe.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    fe.Height = 0;
                    fe.MinHeight = 0;
                    fe.MaxHeight = 0;
                    fe.Margin = new Microsoft.UI.Xaml.Thickness(0);
                    if (fe.Parent is Microsoft.UI.Xaml.Controls.Grid pg)
                    {
                        int row = Microsoft.UI.Xaml.Controls.Grid.GetRow(fe);
                        if (row >= 0 && row < pg.RowDefinitions.Count)
                            pg.RowDefinitions[row].Height = new Microsoft.UI.Xaml.GridLength(0);
                    }
                    return;
                }
            }
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i) is Microsoft.UI.Xaml.UIElement child)
                    CollapseMauiTitleBarElements(child, depth + 1);
            }
        }
        catch { }
    }

    internal static void SetWindowOpacity(IntPtr hwnd, byte alpha)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            const int GWL_EXSTYLE = -20;
            const int WS_EX_LAYERED = 0x00080000;
            const uint LWA_ALPHA = 0x00000002;
            int ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
            if ((ex & WS_EX_LAYERED) == 0) SetWindowLongW(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
            SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA);
        }
        catch { }
    }

    private static global::Windows.UI.Color WinColor(string hex, byte alpha = 255)
    {
        var (r, g, b) = ParseHexRgb(hex);
        return global::Windows.UI.Color.FromArgb(alpha, r, g, b);
    }

    private static Microsoft.UI.Xaml.Media.SolidColorBrush WinBrush(string hex, byte alpha = 255)
        => new(WinColor(hex, alpha));

    private static Microsoft.UI.Xaml.Media.LinearGradientBrush WinGlossBrush(string topHex, string bottomHex)
    {
        var lg = new Microsoft.UI.Xaml.Media.LinearGradientBrush
        {
            StartPoint = new global::Windows.Foundation.Point(0.5, 0.0),
            EndPoint = new global::Windows.Foundation.Point(0.5, 1.0)
        };
        lg.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop { Color = WinColor(topHex), Offset = 0.0 });
        lg.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop { Color = WinColor(bottomHex), Offset = 1.0 });
        return lg;
    }

    private static Microsoft.UI.Xaml.Controls.Button MakeWinUiIconButton(
        Microsoft.UI.Xaml.Controls.Symbol symbol,
        string tooltip,
        string bgHex,
        string fgHex,
        Action onClick,
        double size = 28)
    {
        var btn = new Microsoft.UI.Xaml.Controls.Button
        {
            Content = new Microsoft.UI.Xaml.Controls.SymbolIcon(symbol) { Foreground = WinBrush(fgHex) },
            Width = size + 4,
            Height = size,
            Padding = new Microsoft.UI.Xaml.Thickness(0),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7),
            Background = WinBrush(bgHex),
            Foreground = WinBrush(fgHex),
            BorderBrush = WinBrush("#FFFFFF", 82),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1)
        };
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(btn, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Microsoft.UI.Xaml.Controls.Border MakeWinUiContentBox(ThemePalette p, Microsoft.UI.Xaml.UIElement content)
    {
        var scroll = new Microsoft.UI.Xaml.Controls.ScrollViewer
        {
            HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
            Content = content
        };
        return new Microsoft.UI.Xaml.Controls.Border
        {
            Background = WinBrush(p.InputBgHex),
            BorderBrush = WinBrush(p.BorderHex),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(9),
            Padding = new Microsoft.UI.Xaml.Thickness(10, 8, 10, 8),
            MinWidth = MinContentWidth,
            MinHeight = MinContentHeight,
            MaxWidth = MaxContentWidth,
            MaxHeight = MaxContentHeight,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
            Child = scroll
        };
    }

    private static Microsoft.UI.Xaml.Controls.StackPanel BuildWinUiRichHtml(string rawHtml, ThemePalette p)
    {
        var safe = NanoSky.Services.HtmlContentSanitizer.Sanitize(rawHtml);
        var stack = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 5 };
        double proseMaxW = MaxContentWidth - 28;
        var blocks = System.Text.RegularExpressions.Regex.Split(
            safe,
            @"(?=<\s*(?:h[1-6]|p|pre|ul|ol|li|table|hr|blockquote|div)\b)|(?<=</\s*pre\s*>)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var blk in blocks)
        {
            var chunk = blk.Trim();
            if (chunk.Length == 0) continue;
            if (chunk.StartsWith("<hr", StringComparison.OrdinalIgnoreCase))
            {
                stack.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 1, Fill = WinBrush(p.BorderHex), Margin = new Microsoft.UI.Xaml.Thickness(0, 3, 0, 3) });
                continue;
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(chunk, @"^<\s*h[1-6]\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var heading = StripHtmlTags(chunk).Trim();
                if (heading.Length == 0) continue;
                stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = heading,
                    Foreground = WinBrush(p.TextHex),
                    FontSize = 13.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    MaxWidth = proseMaxW,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
                continue;
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(chunk, @"^<\s*pre\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var codeText = StripHtmlTags(chunk);
                if (string.IsNullOrWhiteSpace(codeText)) continue;
                stack.Children.Add(new Microsoft.UI.Xaml.Controls.Border
                {
                    Background = WinBrush(p.BgHex),
                    BorderBrush = WinBrush(p.BorderHex),
                    BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                    CornerRadius = new Microsoft.UI.Xaml.CornerRadius(6),
                    Padding = new Microsoft.UI.Xaml.Thickness(9, 7, 9, 7),
                    Child = new Microsoft.UI.Xaml.Controls.TextBlock
                    {
                        Text = codeText,
                        Foreground = WinBrush(p.TextHex),
                        FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                        FontSize = 11.5,
                        LineHeight = 17,
                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.NoWrap,
                        IsTextSelectionEnabled = true
                    }
                });
                continue;
            }
            var text = StripHtmlTags(chunk).Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(chunk, @"^<\s*li\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                text = "• " + text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = text,
                    Foreground = WinBrush(p.TextHex),
                    FontSize = 12,
                    LineHeight = 17,
                    MaxWidth = proseMaxW,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
            }
        }
        if (stack.Children.Count == 0)
        {
            stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = StripHtmlTags(safe).Trim(),
                Foreground = WinBrush(p.TextHex),
                FontSize = 12,
                LineHeight = 17,
                MaxWidth = proseMaxW,
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }
        return stack;
    }

    private static Microsoft.UI.Xaml.Window? OpenRawWinUiModal(
        Microsoft.UI.Xaml.UIElement body,
        ThemePalette p,
        int width,
        int height,
        IntPtr ownerHwnd,
        Action? onClose,
        Action? onClosed)
    {
        try
        {
            var nativeWin = new Microsoft.UI.Xaml.Window();
            nativeWin.ExtendsContentIntoTitleBar = false;
            try { nativeWin.SetTitleBar(null); } catch { }

            var hostGrid = new Microsoft.UI.Xaml.Controls.Grid();
            hostGrid.Children.Add(body);

            if (onClose is not null)
            {
                var closeBtn = new Microsoft.UI.Xaml.Controls.Button
                {
                    Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "×", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = WinBrush(p.MutedHex) },
                    Width = 22,
                    Height = 22,
                    Padding = new Microsoft.UI.Xaml.Thickness(0),
                    CornerRadius = new Microsoft.UI.Xaml.CornerRadius(6),
                    Background = WinBrush(p.SurfaceHex),
                    BorderBrush = WinBrush(p.BorderHex),
                    BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                    HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right,
                    VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Top
                };
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(closeBtn, "Close");
                closeBtn.Click += (_, _) => onClose();
                hostGrid.Children.Add(closeBtn);
            }

            var innerBorder = new Microsoft.UI.Xaml.Controls.Border
            {
                Background = WinGlossBrush(p.SurfaceHex, p.BgHex),
                BorderBrush = WinBrush(p.BevelHiHex),
                BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(13),
                Padding = new Microsoft.UI.Xaml.Thickness(12, 10, 12, 11),
                Child = hostGrid
            };

            var outerBorder = new Microsoft.UI.Xaml.Controls.Border
            {
                Background = WinBrush(p.WinBorderHex),
                BorderBrush = WinBrush(p.WinBorderHex),
                BorderThickness = new Microsoft.UI.Xaml.Thickness(1.5),
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(14),
                Padding = new Microsoft.UI.Xaml.Thickness(1),
                Child = innerBorder
            };

            bool dragging = false;
            Win32Point dragStartPt = default;
            int winStartX = 0, winStartY = 0;

            outerBorder.PointerPressed += (_, e) =>
            {
                if (e.Handled) return;
                var h = WinRT.Interop.WindowNative.GetWindowHandle(nativeWin);
                if (h == IntPtr.Zero) return;
                var aw = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(h));
                if (aw is null || !GetCursorPos(out dragStartPt)) return;
                dragging = true;
                winStartX = aw.Position.X;
                winStartY = aw.Position.Y;
                outerBorder.CapturePointer(e.Pointer);
            };
            outerBorder.PointerMoved += (_, _) =>
            {
                if (!dragging || !GetCursorPos(out var cur)) return;
                var h = WinRT.Interop.WindowNative.GetWindowHandle(nativeWin);
                if (h == IntPtr.Zero) return;
                var aw = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(h));
                aw?.Move(new global::Windows.Graphics.PointInt32(winStartX + (cur.X - dragStartPt.X), winStartY + (cur.Y - dragStartPt.Y)));
            };
            outerBorder.PointerReleased += (_, e) => { dragging = false; outerBorder.ReleasePointerCapture(e.Pointer); };
            outerBorder.PointerCaptureLost += (_, _) => { dragging = false; };

            nativeWin.Content = outerBorder;
            nativeWin.Closed += (_, _) =>
            {
                lock (Sync) OpenWinUiWindows.Remove(nativeWin);
                onClosed?.Invoke();
            };

            // Outer bounds guarantee the inner content box always fits cleanly inside [200x150 .. 820x605].
            int minOuterW = MinContentWidth + 68;
            int maxOuterW = MaxContentWidth + 76;
            int minOuterH = MinContentHeight + 76;
            int maxOuterH = MaxContentHeight + 128;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWin);
            int appliedW = Math.Clamp(width, minOuterW, maxOuterW);
            int appliedH = Math.Clamp(height, minOuterH, maxOuterH);

            void ApplyBounds(int dipW, int dipH)
            {
                if (hwnd == IntPtr.Zero) return;
                var winId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(winId);
                uint dpi = GetDpiForWindow(hwnd);
                double scale = dpi > 0 ? dpi / 96.0 : 1.0;
                appliedW = Math.Clamp(dipW, minOuterW, maxOuterW);
                appliedH = Math.Clamp(dipH, minOuterH, maxOuterH);
                int pxW = (int)Math.Round(appliedW * scale);
                int pxH = (int)Math.Round(appliedH * scale);

                var disp = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(winId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
                if (appWin is not null && disp is not null)
                {
                    pxW = Math.Min(pxW, Math.Max(minOuterW, disp.WorkArea.Width - 12));
                    pxH = Math.Min(pxH, Math.Max(minOuterH, disp.WorkArea.Height - 12));
                    appWin.Resize(new global::Windows.Graphics.SizeInt32(pxW, pxH));
                    int x = disp.WorkArea.X + Math.Max(0, (disp.WorkArea.Width - pxW) / 2);
                    int y = disp.WorkArea.Y + (int)Math.Round(96 * scale);
                    if (ownerHwnd != IntPtr.Zero)
                    {
                        var ownerId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(ownerHwnd);
                        var ownerApp = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(ownerId);
                        if (ownerApp is not null)
                        {
                            x = ownerApp.Position.X + (ownerApp.Size.Width - pxW) / 2;
                            y = ownerApp.Position.Y + ownerApp.Size.Height + (int)Math.Round(8 * scale);
                        }
                    }
                    x = Math.Clamp(x, disp.WorkArea.X + 6, Math.Max(disp.WorkArea.X + 6, disp.WorkArea.X + disp.WorkArea.Width - pxW - 6));
                    y = Math.Clamp(y, disp.WorkArea.Y + 6, Math.Max(disp.WorkArea.Y + 6, disp.WorkArea.Y + disp.WorkArea.Height - pxH - 6));
                    appWin.Move(new global::Windows.Graphics.PointInt32(x, y));
                }

                bool dwmRound = StripOsFrameAndMatchBorder(hwnd, p, applyFrameChange: true);
                if (!dwmRound)
                {
                    int d = Math.Max(14, (int)Math.Round(26 * scale));
                    var rgn = CreateRoundRectRgn(0, 0, pxW + 1, pxH + 1, d, d);
                    if (rgn != IntPtr.Zero) SetWindowRgn(hwnd, rgn, true);
                }
                SetWindowOpacity(hwnd, 251); // 98.5% opacity
            }

            if (hwnd != IntPtr.Zero)
            {
                var winId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(winId);
                if (appWin is not null)
                {
                    appWin.Title = "";
                    try
                    {
                        if (appWin.TitleBar is { } tb)
                        {
                            tb.ExtendsContentIntoTitleBar = false;
                            tb.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Collapsed;
                        }
                    }
                    catch { }
                    if (appWin.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                    {
                        presenter.IsAlwaysOnTop = true;
                        presenter.IsMaximizable = false;
                        presenter.IsMinimizable = false;
                        presenter.IsResizable = false;
                        presenter.SetBorderAndTitleBar(false, false);
                    }
                }

                ApplyBounds(appliedW, appliedH);

                // Auto-size to real XAML DesiredSize once loaded so code blocks, HTML tables, and forms never clip.
                bool autoSized = false;
                innerBorder.Loaded += (_, _) =>
                {
                    if (autoSized) return;
                    autoSized = true;
                    try
                    {
                        outerBorder.Measure(new global::Windows.Foundation.Size(maxOuterW, maxOuterH));
                        var desired = outerBorder.DesiredSize;
                        outerBorder.InvalidateMeasure();
                        if (desired.Width > 0 && desired.Height > 0 &&
                            !double.IsInfinity(desired.Width) && !double.IsInfinity(desired.Height))
                        {
                            int fitW = Math.Clamp((int)Math.Ceiling(desired.Width) + 10, minOuterW, maxOuterW);
                            int fitH = Math.Clamp((int)Math.Ceiling(desired.Height) + 10, minOuterH, maxOuterH);
                            if (fitW > appliedW + 6 || fitH > appliedH + 6 ||
                                appliedW - fitW > 48 || appliedH - fitH > 48)
                            {
                                ApplyBounds(fitW, fitH);
                            }
                        }
                    }
                    catch { }
                };
            }

            lock (Sync) OpenWinUiWindows.Add(nativeWin);
            nativeWin.Activate();
            if (hwnd != IntPtr.Zero)
            {
                StripOsFrameAndMatchBorder(hwnd, p, applyFrameChange: true);
                SetWindowOpacity(hwnd, 251);
            }
            return nativeWin;
        }
        catch
        {
            return null;
        }
    }

    private static void CloseRawWinUiModal(Microsoft.UI.Xaml.Window win)
    {
        lock (Sync) OpenWinUiWindows.Remove(win);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try { win.Close(); } catch { }
        });
    }

    private static void ShowConfirmWinUi(JsonElement root, ThemePalette p, IntPtr ownerHwnd, Action<string> sendToController)
    {
        var requestId = GetStr(root, "requestId");
        var risk = GetStr(root, "risk", "HIGH").ToUpperInvariant();
        var action = GetStr(root, "actionDescription");
        var app = GetStr(root, "targetApplication");
        var target = GetStr(root, "targetControl");
        var reasons = GetStrArray(root, "reasons");
        var timeoutSec = root.TryGetProperty("timeoutSeconds", out var ts) && ts.TryGetInt32(out var tv) ? Math.Max(10, tv) : 60;

        int completed = 0;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
        Microsoft.UI.Xaml.Window? win = null;

        void Finish(bool approved, bool timedOut, string modified)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            lock (Sync) ActiveConfirms.Remove(requestId);
            try { timer?.Stop(); } catch { }
            sendToController(JsonSerializer.Serialize(new
            {
                type = "confirm_result",
                requestId,
                approved,
                timedOut,
                modifiedInstruction = modified
            }));
            if (win is not null) CloseRawWinUiModal(win);
        }

        lock (Sync) ActiveConfirms[requestId] = () =>
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            try { timer?.Stop(); } catch { }
            if (win is not null) CloseRawWinUiModal(win);
        };

        var detailGrid = new Microsoft.UI.Xaml.Controls.Grid { RowSpacing = 5, ColumnSpacing = 10, MaxWidth = MaxContentWidth - 28 };
        detailGrid.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(54) });
        detailGrid.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        void AddRow(int r, string k, string v)
        {
            detailGrid.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
            var kl = new Microsoft.UI.Xaml.Controls.TextBlock { Text = k, Foreground = WinBrush(p.MutedHex), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
            var vl = new Microsoft.UI.Xaml.Controls.TextBlock { Text = v, Foreground = WinBrush(p.TextHex), FontSize = 11.5, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Microsoft.UI.Xaml.Controls.Grid.SetRow(kl, r); Microsoft.UI.Xaml.Controls.Grid.SetColumn(kl, 0);
            Microsoft.UI.Xaml.Controls.Grid.SetRow(vl, r); Microsoft.UI.Xaml.Controls.Grid.SetColumn(vl, 1);
            detailGrid.Children.Add(kl); detailGrid.Children.Add(vl);
        }
        var reasonStr = string.Join("; ", reasons);
        AddRow(0, "Action", action);
        AddRow(1, "App", app);
        AddRow(2, "Target", target);
        AddRow(3, "Reason", reasonStr);

        var (fw, fh, _, _) = MeasureFlyoutBounds(null, $"Action: {action}\nApp: {app}\nTarget: {target}\nReason: {reasonStr}",
            minWidth: 360, minHeight: 274, chromeWidth: 72, chromeHeight: 118, avgCharWidth: 7.4, lineHeight: 22);

        var modifyBox = new Microsoft.UI.Xaml.Controls.TextBox
        {
            PlaceholderText = "Redirect Nano instead…",
            Foreground = WinBrush(p.TextHex),
            Background = WinBrush(p.InputBgHex),
            BorderBrush = WinBrush(p.BorderHex),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7),
            FontSize = 12,
            Height = 32
        };

        var riskBadge = new Microsoft.UI.Xaml.Controls.Border
        {
            Background = WinBrush(p.DangerSoftHex),
            BorderBrush = WinBrush(p.DangerHex),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(6),
            Padding = new Microsoft.UI.Xaml.Thickness(7, 2, 7, 2),
            Child = new Microsoft.UI.Xaml.Controls.TextBlock { Text = risk, Foreground = WinBrush(p.DangerHex), FontSize = 9.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold }
        };
        var countdownLbl = new Microsoft.UI.Xaml.Controls.TextBlock { Text = $"{timeoutSec}s · Say approve/cancel", Foreground = WinBrush(p.MutedHex), FontSize = 10.5, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        var statusRow = new Microsoft.UI.Xaml.Controls.StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 8, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        statusRow.Children.Add(riskBadge);
        statusRow.Children.Add(countdownLbl);

        var btns = new Microsoft.UI.Xaml.Controls.StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 7, HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right };
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Undo, "Redirect", p.BevelHiHex, p.TextHex, () => Finish(false, false, modifyBox.Text?.Trim() ?? "")));
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Cancel, "Cancel", p.BevelHiHex, p.TextHex, () => Finish(false, false, "")));
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Accept, "Approve", p.DangerBgHex, "#FFFFFF", () => Finish(true, false, "")));

        var footer = new Microsoft.UI.Xaml.Controls.Grid();
        footer.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(statusRow, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(btns, 1);
        footer.Children.Add(statusRow);
        footer.Children.Add(btns);

        var contentBox = MakeWinUiContentBox(p, detailGrid);
        contentBox.Margin = new Microsoft.UI.Xaml.Thickness(0, 6, 28, 0);

        var body = new Microsoft.UI.Xaml.Controls.Grid { RowSpacing = 9 };
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
        Microsoft.UI.Xaml.Controls.Grid.SetRow(contentBox, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(modifyBox, 1);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(footer, 2);
        body.Children.Add(contentBox);
        body.Children.Add(modifyBox);
        body.Children.Add(footer);

        win = OpenRawWinUiModal(body, p, fw, fh, ownerHwnd, () => Finish(false, false, ""), () => Finish(false, false, ""));
        if (win is not null)
        {
            int remaining = timeoutSec;
            timer = win.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (_, _) =>
            {
                remaining--;
                if (remaining <= 0) Finish(false, true, "");
                else countdownLbl.Text = $"{remaining}s · Say approve/cancel";
            };
            timer.Start();
        }
    }

    private static void ShowInputWinUi(JsonElement root, ThemePalette p, IntPtr ownerHwnd, Action<string> sendToController)
    {
        var requestId = GetStr(root, "requestId");
        var prompt = GetStr(root, "prompt");
        var html = GetStr(root, "html");
        var safeHtml = string.IsNullOrWhiteSpace(html) ? "" : NanoSky.Services.HtmlContentSanitizer.Sanitize(html);
        var placeholder = GetStr(root, "placeholder", "Type your response…");
        var defaultVal = GetStr(root, "defaultValue");
        var submitLabel = GetStr(root, "submitLabel", "Send");
        var sensitive = root.TryGetProperty("sensitive", out var senEl) && senEl.ValueKind == JsonValueKind.True;
        var choices = GetStrArray(root, "choices");
        var fields = root.TryGetProperty("fields", out var fEl)
            ? NanoSky.Models.JsBridgeCodec.ParseFormFields(fEl)
            : Array.Empty<NanoSky.Models.JsFormField>();

        int completed = 0;
        Microsoft.UI.Xaml.Window? win = null;

        void Finish(bool submitted, string value, Dictionary<string, string>? formValues = null)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            sendToController(JsonSerializer.Serialize(new
            {
                type = "input_result",
                requestId,
                submitted,
                value,
                formValues
            }));
            if (win is not null) CloseRawWinUiModal(win);
        }

        var stack = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(safeHtml))
            stack.Children.Add(BuildWinUiRichHtml(safeHtml, p));
        if (!string.IsNullOrWhiteSpace(prompt))
            stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = prompt,
                Foreground = WinBrush(p.TextHex),
                FontSize = 12,
                LineHeight = 17,
                MaxWidth = MaxContentWidth - 28,
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });

        if (choices.Length > 0)
        {
            var choiceRow = new Microsoft.UI.Xaml.Controls.StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 6 };
            foreach (var ch in choices)
            {
                var captured = ch;
                var cb = new Microsoft.UI.Xaml.Controls.Button
                {
                    Content = captured,
                    CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7),
                    Background = WinBrush(p.BevelHiHex),
                    Foreground = WinBrush(p.TextHex),
                    BorderBrush = WinBrush("#FFFFFF", 64),
                    BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                    Padding = new Microsoft.UI.Xaml.Thickness(10, 4, 10, 4),
                    FontSize = 11.5
                };
                cb.Click += (_, _) => Finish(true, captured);
                choiceRow.Children.Add(cb);
            }
            stack.Children.Add(new Microsoft.UI.Xaml.Controls.ScrollViewer { HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto, Content = choiceRow });
        }

        var errorLbl = new Microsoft.UI.Xaml.Controls.TextBlock { Foreground = WinBrush(p.DangerHex), FontSize = 10.5, Visibility = Microsoft.UI.Xaml.Visibility.Collapsed };
        var collectors = new List<(string Name, string Label, bool Required, Func<string> Get)>();
        Microsoft.UI.Xaml.Controls.TextBox? singleBox = null;
        Microsoft.UI.Xaml.Controls.PasswordBox? singlePwd = null;

        if (fields.Count > 0)
        {
            foreach (var f in fields)
            {
                var lblText = f.Label + (f.Required ? " *" : "");
                if (f.Type == "checkbox")
                {
                    var cb = new Microsoft.UI.Xaml.Controls.CheckBox
                    {
                        IsChecked = string.Equals(f.Value, "true", StringComparison.OrdinalIgnoreCase),
                        Content = lblText,
                        Foreground = WinBrush(p.TextHex),
                        FontSize = 12
                    };
                    stack.Children.Add(cb);
                    collectors.Add((f.Name, f.Label, f.Required, () => cb.IsChecked == true ? "true" : "false"));
                }
                else if (f.Type == "select" && f.Options is { Count: > 0 })
                {
                    stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = lblText, Foreground = WinBrush(p.MutedHex), FontSize = 10.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
                    var combo = new Microsoft.UI.Xaml.Controls.ComboBox
                    {
                        HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                        Background = WinBrush(p.InputBgHex),
                        Foreground = WinBrush(p.TextHex),
                        CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7),
                        FontSize = 12
                    };
                    foreach (var opt in f.Options) combo.Items.Add(opt);
                    if (!string.IsNullOrEmpty(f.Value)) combo.SelectedItem = f.Value;
                    stack.Children.Add(combo);
                    collectors.Add((f.Name, f.Label, f.Required, () => combo.SelectedItem?.ToString() ?? ""));
                }
                else if (f.Type == "password")
                {
                    stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = lblText, Foreground = WinBrush(p.MutedHex), FontSize = 10.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
                    var pb = new Microsoft.UI.Xaml.Controls.PasswordBox { Password = f.Value ?? "", PlaceholderText = f.Placeholder ?? "", Background = WinBrush(p.InputBgHex), Foreground = WinBrush(p.TextHex), CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7), FontSize = 12 };
                    stack.Children.Add(pb);
                    collectors.Add((f.Name, f.Label, f.Required, () => pb.Password?.Trim() ?? ""));
                }
                else
                {
                    stack.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = lblText, Foreground = WinBrush(p.MutedHex), FontSize = 10.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
                    var tb = new Microsoft.UI.Xaml.Controls.TextBox
                    {
                        Text = f.Value ?? "",
                        PlaceholderText = f.Placeholder ?? "",
                        AcceptsReturn = f.Type == "textarea",
                        Height = f.Type == "textarea" ? 68 : 32,
                        Background = WinBrush(p.InputBgHex),
                        Foreground = WinBrush(p.TextHex),
                        BorderBrush = WinBrush(p.BorderHex),
                        CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7),
                        FontSize = 12
                    };
                    stack.Children.Add(tb);
                    collectors.Add((f.Name, f.Label, f.Required, () => tb.Text?.Trim() ?? ""));
                }
            }
            stack.Children.Add(errorLbl);
        }
        else if (sensitive)
        {
            singlePwd = new Microsoft.UI.Xaml.Controls.PasswordBox { Password = defaultVal, PlaceholderText = placeholder, Background = WinBrush(p.InputBgHex), Foreground = WinBrush(p.TextHex), CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7), FontSize = 12, Height = 32 };
            singlePwd.KeyDown += (_, e) => { if (e.Key == global::Windows.System.VirtualKey.Enter) Finish(true, singlePwd.Password?.Trim() ?? ""); };
            stack.Children.Add(singlePwd);
        }
        else
        {
            singleBox = new Microsoft.UI.Xaml.Controls.TextBox { Text = defaultVal, PlaceholderText = placeholder, Background = WinBrush(p.InputBgHex), Foreground = WinBrush(p.TextHex), BorderBrush = WinBrush(p.BorderHex), CornerRadius = new Microsoft.UI.Xaml.CornerRadius(7), FontSize = 12, Height = 32 };
            singleBox.KeyDown += (_, e) => { if (e.Key == global::Windows.System.VirtualKey.Enter) Finish(true, singleBox.Text?.Trim() ?? ""); };
            stack.Children.Add(singleBox);
        }

        void Submit()
        {
            if (collectors.Count > 0)
            {
                var vals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in collectors)
                {
                    var v = c.Get();
                    if (c.Required && (string.IsNullOrWhiteSpace(v) || v == "false"))
                    {
                        errorLbl.Text = $"{c.Label} is required.";
                        errorLbl.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                        return;
                    }
                    vals[c.Name] = v;
                }
                Finish(true, string.Join("; ", vals.Select(kv => $"{kv.Key}={kv.Value}")), vals);
            }
            else
            {
                Finish(true, (singlePwd is not null ? singlePwd.Password : singleBox?.Text)?.Trim() ?? "");
            }
        }

        var plainTextSize = string.IsNullOrWhiteSpace(prompt) ? StripHtmlTags(safeHtml) : prompt;
        int extraFormH = fields.Count > 0 ? Math.Min(360, fields.Count * 60) : 44;
        int baseChrome = 76 + (choices.Length > 0 ? 40 : 0);
        var (width, height, _, _) = MeasureFlyoutBounds(null, plainTextSize,
            minWidth: fields.Count > 0 ? 360 : 290,
            minHeight: Math.Clamp(MinContentHeight + baseChrome + extraFormH, MinContentHeight + 76, MaxContentHeight + 120),
            chromeWidth: 68, chromeHeight: baseChrome);

        var contentBox = MakeWinUiContentBox(p, stack);
        contentBox.Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 28, 0);

        var btns = new Microsoft.UI.Xaml.Controls.StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 7, HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right };
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Cancel, "Cancel", p.BevelHiHex, p.TextHex, () => Finish(false, "")));
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Send, string.IsNullOrWhiteSpace(submitLabel) ? "Send" : submitLabel, p.AccentBgHex, "#FFFFFF", Submit));

        var body = new Microsoft.UI.Xaml.Controls.Grid { RowSpacing = 9 };
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
        Microsoft.UI.Xaml.Controls.Grid.SetRow(contentBox, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(btns, 1);
        body.Children.Add(contentBox);
        body.Children.Add(btns);

        win = OpenRawWinUiModal(body, p, width, height, ownerHwnd, () => Finish(false, ""), () => Finish(false, ""));
    }

    private static void ShowAnnotationWinUi(JsonElement root, ThemePalette p, IntPtr ownerHwnd, Action<string> sendToController)
    {
        var message = GetStr(root, "message", GetStr(root, "title", "Annotation"));
        var durationMs = root.TryGetProperty("durationMs", out var dm) && dm.TryGetInt32(out var dv) ? dv : 0;

        Microsoft.UI.Xaml.Window? win = null;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
        void Dismiss()
        {
            try { timer?.Stop(); } catch { }
            if (win is not null) CloseRawWinUiModal(win);
        }

        var (width, height, hScroll, _) = MeasureFlyoutBounds(null, message, MinContentWidth + 68, MinContentHeight + 76, 68, 76);
        var contentBox = MakeWinUiContentBox(p, new Microsoft.UI.Xaml.Controls.TextBlock
        {
            Text = message,
            Foreground = WinBrush(p.TextHex),
            FontSize = 12,
            LineHeight = 18,
            MaxWidth = hScroll ? double.PositiveInfinity : MaxContentWidth - 28,
            TextWrapping = hScroll ? Microsoft.UI.Xaml.TextWrapping.NoWrap : Microsoft.UI.Xaml.TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        contentBox.Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 28, 0);

        var btns = new Microsoft.UI.Xaml.Controls.StackPanel { Orientation = Microsoft.UI.Xaml.Controls.Orientation.Horizontal, Spacing = 7, HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right };
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Delete, "Clear All", p.BevelHiHex, p.TextHex, () => { sendToController("{\"type\":\"clear_annotations\"}"); Dismiss(); }));
        btns.Children.Add(MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Accept, "Done", p.AccentBgHex, "#FFFFFF", Dismiss));

        var body = new Microsoft.UI.Xaml.Controls.Grid { RowSpacing = 9 };
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
        Microsoft.UI.Xaml.Controls.Grid.SetRow(contentBox, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(btns, 1);
        body.Children.Add(contentBox);
        body.Children.Add(btns);

        win = OpenRawWinUiModal(body, p, width, height, ownerHwnd, Dismiss, () => { try { timer?.Stop(); } catch { } });
        if (win is not null && durationMs > 0)
        {
            timer = win.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(Math.Max(2000, durationMs));
            timer.Tick += (_, _) => Dismiss();
            timer.Start();
        }
    }

    private static void ShowMessageWinUi(JsonElement root, ThemePalette p, IntPtr ownerHwnd)
    {
        var message = GetStr(root, "message");
        var html = GetStr(root, "html");
        var kind = GetStr(root, "kind", "info").ToLowerInvariant();
        var durationMs = root.TryGetProperty("durationMs", out var dm) && dm.TryGetInt32(out var dv) ? dv : 0;

        Microsoft.UI.Xaml.Window? win = null;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
        void Dismiss()
        {
            try { timer?.Stop(); } catch { }
            if (win is not null) CloseRawWinUiModal(win);
        }

        bool useHtml = !string.IsNullOrWhiteSpace(html);
        var safeHtml = useHtml ? NanoSky.Services.HtmlContentSanitizer.Sanitize(html) : "";
        var displayMsg = useHtml ? StripHtmlTags(safeHtml) : (string.IsNullOrWhiteSpace(message) ? "No additional details." : message);
        bool isCode = (useHtml && safeHtml.Contains("<pre", StringComparison.OrdinalIgnoreCase)) || (!useHtml && LooksLikeCodeText(displayMsg));
        var (width, height, hScroll, _) = MeasureFlyoutBounds(
            null,
            displayMsg,
            minWidth: (useHtml || isCode) ? 340 : MinContentWidth + 68,
            minHeight: MinContentHeight + 76,
            chromeWidth: 68,
            chromeHeight: 76,
            avgCharWidth: isCode ? 7.8 : 7.3,
            lineHeight: isCode ? 19 : 20,
            preserveLongLines: isCode);

        Microsoft.UI.Xaml.UIElement inner;
        if (useHtml)
        {
            inner = BuildWinUiRichHtml(safeHtml, p);
        }
        else if (isCode)
        {
            inner = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = displayMsg,
                Foreground = WinBrush(p.TextHex),
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                FontSize = 11.5,
                LineHeight = 17,
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.NoWrap,
                IsTextSelectionEnabled = true
            };
        }
        else
        {
            inner = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = displayMsg,
                Foreground = WinBrush(string.IsNullOrWhiteSpace(message) ? p.MutedHex : p.TextHex),
                FontSize = 12,
                LineHeight = 18,
                MaxWidth = hScroll ? double.PositiveInfinity : MaxContentWidth - 28,
                TextWrapping = hScroll ? Microsoft.UI.Xaml.TextWrapping.NoWrap : Microsoft.UI.Xaml.TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
        }

        var contentBox = MakeWinUiContentBox(p, inner);
        contentBox.Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 28, 0);

        var okBtn = MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Accept, "OK", kind is "error" or "danger" ? p.DangerBgHex : p.AccentBgHex, "#FFFFFF", Dismiss);
        okBtn.HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right;

        var body = new Microsoft.UI.Xaml.Controls.Grid { RowSpacing = 9 };
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
        Microsoft.UI.Xaml.Controls.Grid.SetRow(contentBox, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(okBtn, 1);
        body.Children.Add(contentBox);
        body.Children.Add(okBtn);

        win = OpenRawWinUiModal(body, p, width, height, ownerHwnd, Dismiss, () => { try { timer?.Stop(); } catch { } });
        if (win is not null && durationMs > 0)
        {
            timer = win.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(Math.Max(2000, durationMs));
            timer.Tick += (_, _) => Dismiss();
            timer.Start();
        }
    }

    private static void ShowInspectWinUi(JsonElement root, ThemePalette p, IntPtr ownerHwnd)
    {
        var content = GetStr(root, "content");
        var copied = root.TryGetProperty("copied", out var cEl) && cEl.GetBoolean();
        Microsoft.UI.Xaml.Window? win = null;
        void Dismiss() { if (win is not null) CloseRawWinUiModal(win); }

        var (width, height, hScroll, _) = MeasureFlyoutBounds(null, content, 360, 260, 68, 76, 7.2, 17, preserveLongLines: true);
        var contentBox = MakeWinUiContentBox(p, new Microsoft.UI.Xaml.Controls.TextBlock
        {
            Text = content,
            Foreground = WinBrush(p.TextHex),
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 11,
            TextWrapping = hScroll ? Microsoft.UI.Xaml.TextWrapping.NoWrap : Microsoft.UI.Xaml.TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        contentBox.Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 28, 0);

        var footer = new Microsoft.UI.Xaml.Controls.Grid();
        footer.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
        var note = new Microsoft.UI.Xaml.Controls.TextBlock { Text = copied ? "Copied to clipboard." : "", Foreground = WinBrush(p.MutedHex), FontSize = 10.5, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        var okBtn = MakeWinUiIconButton(Microsoft.UI.Xaml.Controls.Symbol.Accept, "Done", p.AccentBgHex, "#FFFFFF", Dismiss);
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(note, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(okBtn, 1);
        footer.Children.Add(note);
        footer.Children.Add(okBtn);

        var body = new Microsoft.UI.Xaml.Controls.Grid { RowSpacing = 9 };
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
        body.RowDefinitions.Add(new Microsoft.UI.Xaml.Controls.RowDefinition { Height = Microsoft.UI.Xaml.GridLength.Auto });
        Microsoft.UI.Xaml.Controls.Grid.SetRow(contentBox, 0);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(footer, 1);
        body.Children.Add(contentBox);
        body.Children.Add(footer);

        win = OpenRawWinUiModal(body, p, width, height, ownerHwnd, Dismiss, null);
    }
#endif

    public static void CloseAll()
    {
        Window[] snapshot;
#if WINDOWS
        Microsoft.UI.Xaml.Window[] winUiSnapshot;
#endif
        lock (Sync)
        {
            snapshot = OpenWindows.ToArray();
            OpenWindows.Clear();
#if WINDOWS
            winUiSnapshot = OpenWinUiWindows.ToArray();
            OpenWinUiWindows.Clear();
#endif
        }
        foreach (var w in snapshot)
        {
            try { Application.Current?.CloseWindow(w); } catch { }
        }
#if WINDOWS
        foreach (var nw in winUiSnapshot)
        {
            try { nw.Close(); } catch { }
        }
#endif
    }

    private static bool LooksLikeCodeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('\n')) return false;
        int lines = 0, codeSignals = 0;
        foreach (var raw in text.Split('\n'))
        {
            lines++;
            var t = raw.TrimEnd('\r');
            if (t.StartsWith("    ") || t.StartsWith('\t') || t.Contains('{') || t.Contains('}') ||
                t.TrimEnd().EndsWith(';') || t.Contains("=>") || t.Contains("def ") || t.Contains("function ") ||
                t.Contains("class ") || t.Contains("public ") || t.Contains("return "))
                codeSignals++;
        }
        return lines >= 2 && codeSignals >= 2;
    }

    internal static (int Width, int Height, bool NeedHScroll, bool NeedVScroll) MeasureFlyoutBounds(
        string? title,
        string? text,
        int minWidth,
        int minHeight,
        int chromeWidth,
        int chromeHeight,
        double avgCharWidth = 7.3,
        int lineHeight = 19,
        bool preserveLongLines = false)
    {
        var rawLines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int longestLine = 0;
        int longestToken = 0;
        foreach (var t in rawLines)
        {
            if (t.Length > longestLine) longestLine = t.Length;
            foreach (var tok in t.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (tok.Length > longestToken) longestToken = tok.Length;
        }

        // Reserve inner content-box padding + optional <pre> border + scrollbar clearance inside the content box.
        const int innerPadW = 38;
        const int innerPadH = 32;

        int minContentW = Math.Clamp(Math.Max(MinContentWidth, minWidth - chromeWidth), MinContentWidth, MaxContentWidth);
        int titleContentW = string.IsNullOrWhiteSpace(title)
            ? minContentW
            : (int)Math.Ceiling(title.Length * 7.6) + 84;
        int naturalContentW = (int)Math.Ceiling(Math.Max(18, longestLine) * avgCharWidth) + innerPadW;
        int contentW = Math.Clamp(Math.Max(titleContentW, naturalContentW), minContentW, MaxContentWidth);

        int usableW = Math.Max(150, contentW - innerPadW);
        int charsPerLine = Math.Max(20, (int)Math.Floor(usableW / avgCharWidth));

        int wrappedLines = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            wrappedLines = 1;
        }
        else if (preserveLongLines)
        {
            wrappedLines = Math.Max(1, rawLines.Length);
        }
        else
        {
            foreach (var line in rawLines)
                wrappedLines += Math.Max(1, (int)Math.Ceiling(line.Length / (double)charsPerLine));
        }

        bool needH = preserveLongLines
            ? naturalContentW > MaxContentWidth
            : longestToken * avgCharWidth > usableW;
        int rawContentH = Math.Max(1, wrappedLines) * lineHeight + innerPadH + (needH ? 16 : 0);
        bool needV = rawContentH > MaxContentHeight;

        int minContentH = Math.Clamp(Math.Max(MinContentHeight, minHeight - chromeHeight), MinContentHeight, MaxContentHeight);
        int contentH = Math.Clamp(rawContentH, minContentH, MaxContentHeight);

        int width = contentW + Math.Max(0, chromeWidth);
        int height = contentH + Math.Max(0, chromeHeight);
        return (width, height, needH, needV);
    }

    internal static int EstimateFlyoutHeight(string? text, int charsPerLine, int chromeHeight, int minHeight, int maxHeight)
    {
        var (_, h, _, _) = MeasureFlyoutBounds(null, text, 360, minHeight, 68, chromeHeight, 7.3, 19);
        return Math.Clamp(h, minHeight, maxHeight);
    }

    public static void ShowConfirm(JsonElement root, string themeId, IntPtr ownerHwnd, Action<string> sendToController)
    {
        var p = GetPalette(themeId);
#if WINDOWS
        ShowConfirmWinUi(root, p, ownerHwnd, sendToController);
#else
        var requestId = GetStr(root, "requestId");
        var title = GetStr(root, "title", "Approval Required");
        var risk = GetStr(root, "risk", "HIGH").ToUpperInvariant();
        var action = GetStr(root, "actionDescription");
        var app = GetStr(root, "targetApplication");
        var target = GetStr(root, "targetControl");
        var reasons = GetStrArray(root, "reasons");
        var timeoutSec = root.TryGetProperty("timeoutSeconds", out var ts) && ts.TryGetInt32(out var tv) ? Math.Max(10, tv) : 60;

        int completed = 0;
        IDispatcherTimer? timer = null;
        Window? win = null;

        void Finish(bool approved, bool timedOut, string modified)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            lock (Sync) ActiveConfirms.Remove(requestId);
            try { timer?.Stop(); } catch { }
            var json = JsonSerializer.Serialize(new
            {
                type = "confirm_result",
                requestId,
                approved,
                timedOut,
                modifiedInstruction = modified
            });
            sendToController(json);
            if (win is not null) CloseFlyout(win);
        }

        lock (Sync) ActiveConfirms[requestId] = () =>
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            try { timer?.Stop(); } catch { }
            if (win is not null) CloseFlyout(win);
        };

        var modifyEntry = new Entry
        {
            Placeholder = "Redirect Nano instead…",
            PlaceholderColor = Color.FromArgb(p.MutedHex),
            TextColor = Color.FromArgb(p.TextHex),
            BackgroundColor = Color.FromArgb(p.InputBgHex),
            FontSize = 12
        };

        var countdownLbl = new Label
        {
            Text = $"{timeoutSec}s · Say approve/cancel",
            TextColor = Color.FromArgb(p.MutedHex),
            FontSize = 10.5,
            VerticalOptions = LayoutOptions.Center
        };

        var reasonStr = string.Join("; ", reasons);
        var detailGrid = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(new GridLength(54)), new ColumnDefinition(GridLength.Star) },
            RowSpacing = 5,
            ColumnSpacing = 10
        };
        AddDetailRow(detailGrid, 0, "Action", action, p);
        AddDetailRow(detailGrid, 1, "App", app, p);
        AddDetailRow(detailGrid, 2, "Target", target, p);
        AddDetailRow(detailGrid, 3, "Reason", reasonStr, p);

        var (fw, fh, hScroll, vScroll) = MeasureFlyoutBounds(
            null,
            $"Action: {action}\nApp: {app}\nTarget: {target}\nReason: {reasonStr}",
            minWidth: 360,
            minHeight: 274,
            chromeWidth: 72,
            chromeHeight: 118,
            avgCharWidth: 7.4,
            lineHeight: 22);

        var riskBadge = new Border
        {
            BackgroundColor = Color.FromArgb(p.DangerSoftHex),
            Stroke = new SolidColorBrush(Color.FromArgb(p.DangerHex)),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 9 },
            Padding = new Thickness(7, 2),
            HorizontalOptions = LayoutOptions.Start,
            VerticalOptions = LayoutOptions.Center,
            Content = new Label
            {
                Text = risk,
                TextColor = Color.FromArgb(p.DangerHex),
                FontAttributes = FontAttributes.Bold,
                FontSize = 9.5
            }
        };

        var statusRow = new HorizontalStackLayout { Spacing = 8, VerticalOptions = LayoutOptions.Center };
        statusRow.Add(riskBadge);
        statusRow.Add(countdownLbl);

        var buttons = new HorizontalStackLayout { Spacing = 7, HorizontalOptions = LayoutOptions.End };
        buttons.Add(MakeButton("Redirect", p.BevelHiHex, p.TextHex, () => Finish(false, false, modifyEntry.Text?.Trim() ?? "")));
        buttons.Add(MakeButton("Cancel", p.BevelHiHex, p.TextHex, () => Finish(false, false, "")));
        buttons.Add(MakeButton("Approve", p.DangerBgHex, "#FFFFFF", () => Finish(true, false, "")));

        var footer = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) }
        };
        footer.Add(statusRow, 0, 0);
        footer.Add(buttons, 1, 0);

        var bodyGrid = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) },
            RowSpacing = 9,
            Margin = new Thickness(0, 6, 0, 0)
        };
        bodyGrid.Add(new Border
        {
            BackgroundColor = Color.FromArgb(p.InputBgHex),
            Stroke = new SolidColorBrush(Color.FromArgb(p.BorderHex)),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 9 },
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 0, 26, 0),
            MinimumWidthRequest = MinContentWidth,
            MinimumHeightRequest = MinContentHeight,
            MaximumWidthRequest = MaxContentWidth,
            MaximumHeightRequest = MaxContentHeight,
            Content = new ScrollView
            {
                Orientation = hScroll ? ScrollOrientation.Both : ScrollOrientation.Vertical,
                VerticalScrollBarVisibility = vScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                HorizontalScrollBarVisibility = hScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                Content = detailGrid
            }
        }, 0, 0);
        bodyGrid.Add(WrapEntry(modifyEntry, p), 0, 1);
        bodyGrid.Add(footer, 0, 2);

        var card = BuildHeadlessCard(p, p.DangerHex, bodyGrid, () => Finish(false, false, ""), () => win);
        win = OpenFlyout(card, p, title, fw, fh, ownerHwnd, onDestroyed: () => Finish(false, false, ""));
        if (win is not null)
        {
            int remaining = timeoutSec;
            timer = win.Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (_, _) =>
            {
                remaining--;
                if (remaining <= 0) Finish(false, true, "");
                else countdownLbl.Text = $"{remaining}s · Say approve/cancel";
            };
            timer.Start();
        }
#endif
    }

    public static void ShowInput(JsonElement root, string themeId, IntPtr ownerHwnd, Action<string> sendToController)
    {
        var p = GetPalette(themeId);
#if WINDOWS
        ShowInputWinUi(root, p, ownerHwnd, sendToController);
#else
        var requestId = GetStr(root, "requestId");
        var title = GetStr(root, "title", "Input Needed");
        var prompt = GetStr(root, "prompt");
        var html = GetStr(root, "html");
        var safeHtml = string.IsNullOrWhiteSpace(html) ? "" : NanoSky.Services.HtmlContentSanitizer.Sanitize(html);
        var placeholder = GetStr(root, "placeholder", "Type your response…");
        var defaultVal = GetStr(root, "defaultValue");
        var submitLabel = GetStr(root, "submitLabel", "Send");
        var sensitive = root.TryGetProperty("sensitive", out var senEl) && senEl.ValueKind == JsonValueKind.True;
        var choices = GetStrArray(root, "choices");
        var fields = root.TryGetProperty("fields", out var fEl)
            ? NanoSky.Models.JsBridgeCodec.ParseFormFields(fEl)
            : Array.Empty<NanoSky.Models.JsFormField>();

        int completed = 0;
        Window? win = null;

        void Finish(bool submitted, string value, Dictionary<string, string>? formValues = null)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            var json = JsonSerializer.Serialize(new
            {
                type = "input_result",
                requestId,
                submitted,
                value,
                formValues
            });
            sendToController(json);
            if (win is not null) CloseFlyout(win);
        }

        var stack = new VerticalStackLayout { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        if (!string.IsNullOrWhiteSpace(safeHtml))
        {
            stack.Add(new Border
            {
                BackgroundColor = Color.FromArgb(p.InputBgHex),
                Stroke = new SolidColorBrush(Color.FromArgb(p.BorderHex)),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 9 },
                Padding = new Thickness(10, 8),
                Margin = new Thickness(0, 0, 26, 0),
                Content = BuildRichHtmlView(safeHtml, p)
            });
        }

        var plainTextSize = string.IsNullOrWhiteSpace(prompt) ? StripHtmlTags(safeHtml) : prompt;
        int extraFormH = fields.Count > 0 ? Math.Min(360, fields.Count * 60) : 44;
        int baseChrome = 76 + (choices.Length > 0 ? 40 : 0);
        var (width, height, hScroll, vScroll) = MeasureFlyoutBounds(
            null, plainTextSize,
            minWidth: fields.Count > 0 ? 360 : 290,
            minHeight: Math.Clamp(MinContentHeight + baseChrome + extraFormH, MinContentHeight + 76, MaxContentHeight + 120),
            chromeWidth: 68,
            chromeHeight: baseChrome);

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            stack.Add(new Border
            {
                BackgroundColor = Color.FromArgb(p.InputBgHex),
                Stroke = new SolidColorBrush(Color.FromArgb(p.BorderHex)),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 9 },
                Padding = new Thickness(10, 8),
                Margin = new Thickness(0, 0, 26, 0),
                Content = new Label
                {
                    Text = prompt,
                    TextColor = Color.FromArgb(p.TextHex),
                    FontSize = 12,
                    LineHeight = 1.38,
                    LineBreakMode = hScroll ? LineBreakMode.NoWrap : LineBreakMode.WordWrap
                }
            });
        }

        if (choices.Length > 0)
        {
            var choiceRow = new HorizontalStackLayout { Spacing = 6 };
            foreach (var ch in choices)
            {
                var captured = ch;
                choiceRow.Add(MakeButton(captured, p.BevelHiHex, p.TextHex, () => Finish(true, captured)));
            }
            stack.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = choiceRow });
        }

        var errorLbl = new Label { TextColor = Color.FromArgb(p.DangerHex), FontSize = 10.5, IsVisible = false };
        var collectors = new List<(string Name, string Label, bool Required, Func<string> Get)>();
        Entry? singleEntry = null;

        if (fields.Count > 0)
        {
            foreach (var f in fields)
            {
                var labelText = f.Label + (f.Required ? " *" : "");
                if (f.Type == "checkbox")
                {
                    var cb = new CheckBox { IsChecked = string.Equals(f.Value, "true", StringComparison.OrdinalIgnoreCase), Color = Color.FromArgb(p.AccentHex) };
                    var row = new HorizontalStackLayout { Spacing = 6 };
                    row.Add(cb);
                    row.Add(new Label { Text = labelText, TextColor = Color.FromArgb(p.TextHex), FontSize = 12, VerticalOptions = LayoutOptions.Center });
                    stack.Add(row);
                    collectors.Add((f.Name, f.Label, f.Required, () => cb.IsChecked ? "true" : "false"));
                }
                else if (f.Type == "select" && f.Options is { Count: > 0 })
                {
                    stack.Add(new Label { Text = labelText, TextColor = Color.FromArgb(p.MutedHex), FontSize = 10.5, FontAttributes = FontAttributes.Bold });
                    var picker = new Picker { ItemsSource = f.Options.ToList(), TextColor = Color.FromArgb(p.TextHex), BackgroundColor = Color.FromArgb(p.InputBgHex), FontSize = 12 };
                    if (!string.IsNullOrEmpty(f.Value)) picker.SelectedItem = f.Value;
                    stack.Add(picker);
                    collectors.Add((f.Name, f.Label, f.Required, () => picker.SelectedItem?.ToString() ?? ""));
                }
                else if (f.Type == "textarea")
                {
                    stack.Add(new Label { Text = labelText, TextColor = Color.FromArgb(p.MutedHex), FontSize = 10.5, FontAttributes = FontAttributes.Bold });
                    var ed = new Editor { Text = f.Value, Placeholder = f.Placeholder, PlaceholderColor = Color.FromArgb(p.MutedHex), TextColor = Color.FromArgb(p.TextHex), BackgroundColor = Color.FromArgb(p.InputBgHex), HeightRequest = 68, FontSize = 12 };
                    stack.Add(ed);
                    collectors.Add((f.Name, f.Label, f.Required, () => ed.Text?.Trim() ?? ""));
                }
                else
                {
                    stack.Add(new Label { Text = labelText, TextColor = Color.FromArgb(p.MutedHex), FontSize = 10.5, FontAttributes = FontAttributes.Bold });
                    var e = new Entry
                    {
                        Text = f.Value,
                        Placeholder = f.Placeholder,
                        IsPassword = f.Type == "password",
                        Keyboard = f.Type == "email" ? Keyboard.Email : f.Type == "number" ? Keyboard.Numeric : Keyboard.Default,
                        PlaceholderColor = Color.FromArgb(p.MutedHex),
                        TextColor = Color.FromArgb(p.TextHex),
                        BackgroundColor = Color.FromArgb(p.InputBgHex),
                        FontSize = 12
                    };
                    stack.Add(WrapEntry(e, p));
                    collectors.Add((f.Name, f.Label, f.Required, () => e.Text?.Trim() ?? ""));
                }
            }
            stack.Add(errorLbl);
        }
        else
        {
            singleEntry = new Entry
            {
                Text = defaultVal,
                Placeholder = placeholder,
                IsPassword = sensitive,
                PlaceholderColor = Color.FromArgb(p.MutedHex),
                TextColor = Color.FromArgb(p.TextHex),
                BackgroundColor = Color.FromArgb(p.InputBgHex),
                FontSize = 12
            };
            singleEntry.Completed += (_, _) => Finish(true, singleEntry.Text?.Trim() ?? "");
            stack.Add(WrapEntry(singleEntry, p));
        }

        void Submit()
        {
            if (collectors.Count > 0)
            {
                var vals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in collectors)
                {
                    var v = c.Get();
                    if (c.Required && (string.IsNullOrWhiteSpace(v) || v == "false"))
                    {
                        errorLbl.Text = $"{c.Label} is required.";
                        errorLbl.IsVisible = true;
                        return;
                    }
                    vals[c.Name] = v;
                }
                var summary = string.Join("; ", vals.Select(kv => $"{kv.Key}={kv.Value}"));
                Finish(true, summary, vals);
            }
            else
            {
                Finish(true, singleEntry?.Text?.Trim() ?? "");
            }
        }

        var bodyGrid = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
            RowSpacing = 8
        };
        bodyGrid.Add(new ScrollView
        {
            Orientation = hScroll ? ScrollOrientation.Both : ScrollOrientation.Vertical,
            VerticalScrollBarVisibility = vScroll || fields.Count > 3 ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
            Content = stack
        }, 0, 0);

        var btns = new HorizontalStackLayout { Spacing = 7, HorizontalOptions = LayoutOptions.End };
        btns.Add(MakeButton("Cancel", p.BevelHiHex, p.TextHex, () => Finish(false, "")));
        btns.Add(MakeButton(string.IsNullOrWhiteSpace(submitLabel) ? "Send" : submitLabel, p.AccentBgHex, "#FFFFFF", Submit));
        bodyGrid.Add(btns, 0, 1);

        var card = BuildHeadlessCard(p, p.AccentHex, bodyGrid, () => Finish(false, ""), () => win);
        win = OpenFlyout(card, p, title, width, height, ownerHwnd, onDestroyed: () => Finish(false, ""));
#endif
    }

    public static void ShowAnnotation(JsonElement root, string themeId, IntPtr ownerHwnd, Action<string> sendToController)
    {
        var p = GetPalette(themeId);
#if WINDOWS
        ShowAnnotationWinUi(root, p, ownerHwnd, sendToController);
#else
        var title = GetStr(root, "title", "Annotation");
        var message = GetStr(root, "message", title);
        var durationMs = root.TryGetProperty("durationMs", out var dm) && dm.TryGetInt32(out var dv) ? dv : 0;

        Window? win = null;
        IDispatcherTimer? timer = null;

        void Dismiss()
        {
            try { timer?.Stop(); } catch { }
            if (win is not null) CloseFlyout(win);
        }

        var (width, height, hScroll, vScroll) = MeasureFlyoutBounds(
            null, message,
            minWidth: MinContentWidth + 68,
            minHeight: MinContentHeight + 76,
            chromeWidth: 68,
            chromeHeight: 76);

        // Div-equivalent content container (ContentView inside ScrollView) so text is never squished into a thin line box.
        var body = new ContentView
        {
            BackgroundColor = Color.FromArgb(p.InputBgHex),
            Padding = new Thickness(11, 9),
            Margin = new Thickness(0, 4, 28, 0),
            MinimumWidthRequest = MinContentWidth,
            MinimumHeightRequest = MinContentHeight,
            MaximumWidthRequest = MaxContentWidth,
            MaximumHeightRequest = MaxContentHeight,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            Content = new ScrollView
            {
                Orientation = hScroll ? ScrollOrientation.Both : ScrollOrientation.Vertical,
                VerticalScrollBarVisibility = vScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                HorizontalScrollBarVisibility = hScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                HorizontalOptions = LayoutOptions.Fill,
                VerticalOptions = LayoutOptions.Fill,
                Content = new Label
                {
                    Text = message,
                    TextColor = Color.FromArgb(p.TextHex),
                    FontSize = 12,
                    LineHeight = 1.38,
                    VerticalOptions = LayoutOptions.Start,
                    LineBreakMode = hScroll ? LineBreakMode.NoWrap : LineBreakMode.WordWrap
                }
            }
        };

        var btns = new HorizontalStackLayout { Spacing = 7, HorizontalOptions = LayoutOptions.End };
        btns.Add(MakeButton("Clear All", p.BevelHiHex, p.TextHex, () =>
        {
            sendToController("{\"type\":\"clear_annotations\"}");
            Dismiss();
        }));
        btns.Add(MakeButton("Done", p.AccentBgHex, "#FFFFFF", Dismiss));

        var layout = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
            RowSpacing = 9
        };
        layout.Add(body, 0, 0);
        layout.Add(btns, 0, 1);

        var card = BuildHeadlessCard(p, p.AccentHex, layout, Dismiss, () => win);
        win = OpenFlyout(card, p, title, width, height, ownerHwnd, onDestroyed: () => { try { timer?.Stop(); } catch { } });
        if (win is not null && durationMs > 0)
        {
            timer = win.Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(Math.Max(2000, durationMs));
            timer.Tick += (_, _) => Dismiss();
            timer.Start();
        }
#endif
    }

    public static void ShowMessage(JsonElement root, string themeId, IntPtr ownerHwnd)
    {
        var p = GetPalette(themeId);
#if WINDOWS
        ShowMessageWinUi(root, p, ownerHwnd);
#else
        var title = GetStr(root, "title", "Nano");
        var message = GetStr(root, "message");
        var kind = GetStr(root, "kind", "info").ToLowerInvariant();
        var durationMs = root.TryGetProperty("durationMs", out var dm) && dm.TryGetInt32(out var dv) ? dv : 0;

        var accentHex = kind switch
        {
            "error" or "danger" or "warning" => p.DangerHex,
            "success" => p.OkHex,
            _ => p.AccentHex
        };

        Window? win = null;
        IDispatcherTimer? timer = null;

        void Dismiss()
        {
            try { timer?.Stop(); } catch { }
            if (win is not null) CloseFlyout(win);
        }

        var html = GetStr(root, "html");
        bool useHtml = !string.IsNullOrWhiteSpace(html);
        var safeHtml = useHtml ? NanoSky.Services.HtmlContentSanitizer.Sanitize(html) : "";
        var displayMsg = useHtml ? StripHtmlTags(safeHtml) : (string.IsNullOrWhiteSpace(message) ? "No additional details." : message);
        bool isCode = (useHtml && safeHtml.Contains("<pre", StringComparison.OrdinalIgnoreCase)) || (!useHtml && LooksLikeCodeText(displayMsg));
        var (width, height, hScroll, vScroll) = MeasureFlyoutBounds(
            null, displayMsg,
            minWidth: (useHtml || isCode) ? 340 : MinContentWidth + 68,
            minHeight: MinContentHeight + 76,
            chromeWidth: 68,
            chromeHeight: 76,
            avgCharWidth: isCode ? 7.8 : 7.3,
            lineHeight: isCode ? 19 : 20,
            preserveLongLines: isCode);

        View innerContent = useHtml
            ? BuildRichHtmlView(safeHtml, p)
            : new Label
            {
                Text = displayMsg,
                TextColor = Color.FromArgb(string.IsNullOrWhiteSpace(message) ? p.MutedHex : p.TextHex),
                FontFamily = isCode ? "Consolas" : null,
                FontSize = isCode ? 11.5 : 12,
                LineHeight = 1.4,
                VerticalOptions = LayoutOptions.Start,
                LineBreakMode = (isCode || hScroll) ? LineBreakMode.NoWrap : LineBreakMode.WordWrap
            };

        // Div-equivalent ContentView container guarantees content renders at full visible height (content box 200x150..820x605).
        var body = new ContentView
        {
            BackgroundColor = Color.FromArgb(p.InputBgHex),
            Padding = new Thickness(11, 9),
            Margin = new Thickness(0, 4, 28, 0),
            MinimumWidthRequest = MinContentWidth,
            MinimumHeightRequest = MinContentHeight,
            MaximumWidthRequest = MaxContentWidth,
            MaximumHeightRequest = MaxContentHeight,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            Content = new ScrollView
            {
                Orientation = (isCode || hScroll) ? ScrollOrientation.Both : ScrollOrientation.Vertical,
                VerticalScrollBarVisibility = vScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                HorizontalScrollBarVisibility = (isCode || hScroll) ? ScrollBarVisibility.Default : ScrollBarVisibility.Never,
                HorizontalOptions = LayoutOptions.Fill,
                VerticalOptions = LayoutOptions.Fill,
                Content = innerContent
            }
        };

        var btns = new HorizontalStackLayout { Spacing = 7, HorizontalOptions = LayoutOptions.End };
        btns.Add(MakeButton("OK", kind is "error" or "danger" ? p.DangerBgHex : p.AccentBgHex, "#FFFFFF", Dismiss));

        var layout = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
            RowSpacing = 9
        };
        layout.Add(body, 0, 0);
        layout.Add(btns, 0, 1);

        var card = BuildHeadlessCard(p, accentHex, layout, Dismiss, () => win);
        win = OpenFlyout(card, p, title, width, height, ownerHwnd, onDestroyed: () => { try { timer?.Stop(); } catch { } });
        if (win is not null && durationMs > 0)
        {
            timer = win.Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(Math.Max(2000, durationMs));
            timer.Tick += (_, _) => Dismiss();
            timer.Start();
        }
#endif
    }

    public static void ShowInspect(JsonElement root, string themeId, IntPtr ownerHwnd)
    {
        var p = GetPalette(themeId);
#if WINDOWS
        ShowInspectWinUi(root, p, ownerHwnd);
#else
        var title = GetStr(root, "title", "Window Elements");
        var content = GetStr(root, "content");
        var copied = root.TryGetProperty("copied", out var cEl) && cEl.GetBoolean();

        Window? win = null;
        void Dismiss() { if (win is not null) CloseFlyout(win); }
        var closeBtn = MakeButton("Done", p.AccentBgHex, "#FFFFFF", Dismiss);

        var (width, height, hScroll, vScroll) = MeasureFlyoutBounds(
            null, content,
            minWidth: 360,
            minHeight: 260,
            chromeWidth: 68,
            chromeHeight: 76,
            avgCharWidth: 7.2,
            lineHeight: 17,
            preserveLongLines: true);

        var preBorder = new Border
        {
            BackgroundColor = Color.FromArgb(p.InputBgHex),
            Stroke = new SolidColorBrush(Color.FromArgb(p.BorderHex)),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 9 },
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 6, 26, 0),
            MinimumWidthRequest = MinContentWidth,
            MinimumHeightRequest = MinContentHeight,
            MaximumWidthRequest = MaxContentWidth,
            MaximumHeightRequest = MaxContentHeight,
            Content = new ScrollView
            {
                Orientation = hScroll ? ScrollOrientation.Both : ScrollOrientation.Vertical,
                VerticalScrollBarVisibility = vScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                HorizontalScrollBarVisibility = hScroll ? ScrollBarVisibility.Always : ScrollBarVisibility.Default,
                Content = new Label
                {
                    Text = content,
                    TextColor = Color.FromArgb(p.TextHex),
                    FontSize = 11,
                    LineHeight = 1.32,
                    LineBreakMode = hScroll ? LineBreakMode.NoWrap : LineBreakMode.WordWrap
                }
            }
        };

        var footer = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) }
        };
        footer.Add(new Label
        {
            Text = copied ? "Copied to clipboard." : "",
            TextColor = Color.FromArgb(p.MutedHex),
            FontSize = 10.5,
            VerticalOptions = LayoutOptions.Center
        }, 0, 0);
        footer.Add(closeBtn, 1, 0);

        var layout = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
            RowSpacing = 9
        };
        layout.Add(preBorder, 0, 0);
        layout.Add(footer, 0, 1);

        var card = BuildHeadlessCard(p, p.AccentHex, layout, Dismiss, () => win);
        win = OpenFlyout(card, p, title, width, height, ownerHwnd, onDestroyed: null);
#endif
    }

    private static View BuildHeadlessCard(ThemePalette p, string topAccentHex, View body, Action? onClose, Func<Window?> getWin)
    {
        var glassBg = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(p.SurfaceHex), 0.0f),
                new GradientStop(Color.FromArgb(p.BgHex), 1.0f)
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));

        var host = new Grid();
        host.Add(body);

        if (onClose is not null)
        {
            var closeBtn = new Button
            {
                Text = "×",
                WidthRequest = 20,
                HeightRequest = 20,
                MinimumWidthRequest = 20,
                MinimumHeightRequest = 20,
                CornerRadius = 6,
                Padding = new Thickness(0),
                FontSize = 11.5,
                FontAttributes = FontAttributes.Bold,
                BackgroundColor = Color.FromArgb(p.SurfaceHex),
                BorderColor = Color.FromArgb(p.BorderHex),
                BorderWidth = 1,
                TextColor = Color.FromArgb(p.MutedHex),
                VerticalOptions = LayoutOptions.Start,
                HorizontalOptions = LayoutOptions.End
            };
            closeBtn.Clicked += (_, _) => onClose();
            host.Add(closeBtn);
        }

        var innerBorder = new Border
        {
            Background = glassBg,
            Stroke = new SolidColorBrush(Color.FromArgb(p.BevelHiHex)),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 13 },
            Padding = new Thickness(12, 10, 12, 11),
            Content = host
        };

#if WINDOWS || MACCATALYST
        double startX = 0, startY = 0;
#endif
        var pan = new PanGestureRecognizer();
        pan.PanUpdated += (_, e) =>
        {
            var w = getWin();
            if (w is null) return;
#if WINDOWS
            try
            {
                if (w.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nw) return;
                var h = WinRT.Interop.WindowNative.GetWindowHandle(nw);
                if (h == IntPtr.Zero) return;
                var aw = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(h));
                if (aw is null) return;
                uint dpi = GetDpiForWindow(h);
                double sc = dpi > 0 ? dpi / 96.0 : 1.0;
                if (e.StatusType == GestureStatus.Started) { startX = aw.Position.X; startY = aw.Position.Y; }
                else if (e.StatusType == GestureStatus.Running)
                    aw.Move(new global::Windows.Graphics.PointInt32((int)Math.Round(startX + e.TotalX * sc), (int)Math.Round(startY + e.TotalY * sc)));
            }
            catch { }
#elif MACCATALYST
            if (e.StatusType == GestureStatus.Started) { startX = w.X; startY = w.Y; }
            else if (e.StatusType == GestureStatus.Running) { w.X = startX + e.TotalX; w.Y = startY + e.TotalY; }
#endif
        };
        innerBorder.GestureRecognizers.Add(pan);

        return new Border
        {
            BackgroundColor = Color.FromArgb(p.WinBorderHex),
            Stroke = new SolidColorBrush(Color.FromArgb(p.WinBorderHex)),
            StrokeThickness = 1.5,
            StrokeShape = new RoundRectangle { CornerRadius = 14 },
            Padding = new Thickness(1),
            Content = innerBorder
        };
    }

    private static View WrapEntry(Entry entry, ThemePalette p) => new Border
    {
        BackgroundColor = Color.FromArgb(p.InputBgHex),
        Stroke = new SolidColorBrush(Color.FromArgb(p.BorderHex)),
        StrokeThickness = 1,
        StrokeShape = new RoundRectangle { CornerRadius = 8 },
        Padding = new Thickness(9, 1),
        HeightRequest = 32,
        Content = entry
    };

    private static Window? OpenFlyout(View card, ThemePalette p, string title, int width, int height, IntPtr ownerHwnd, Action? onDestroyed)
    {
        int minOuterW = MinContentWidth + 68;
        int maxOuterW = MaxContentWidth + 76;
        int minOuterH = MinContentHeight + 76;
        int maxOuterH = MaxContentHeight + 128;
        int clampedW = Math.Clamp(width, minOuterW, maxOuterW);
        int clampedH = Math.Clamp(height, minOuterH, maxOuterH);
        var page = new ContentPage
        {
            BackgroundColor = Color.FromArgb(p.WinBorderHex),
            Padding = new Thickness(0),
            Content = card
        };
        NavigationPage.SetHasNavigationBar(page, false);
        Shell.SetNavBarIsVisible(page, false);
        var win = new Window(page)
        {
            Title = "",
            Width = clampedW,
            Height = clampedH,
            MinimumWidth = minOuterW,
            MinimumHeight = minOuterH,
            MaximumWidth = maxOuterW,
            MaximumHeight = maxOuterH
        };

        bool positioned = false;
        void ApplyFrameless(bool initialPosition)
        {
            ConfigureNativeFlyoutWindow(win, p, clampedW, clampedH, ownerHwnd, initialPosition);
        }

        win.HandlerChanged += (_, _) =>
        {
            ApplyFrameless(!positioned);
            positioned = true;
            try { win.Dispatcher.Dispatch(() => ApplyFrameless(false)); } catch { }
        };
        win.Activated += (_, _) => ApplyFrameless(false);
        win.SizeChanged += (_, _) => ApplyFrameless(false);
        win.Destroying += (_, _) =>
        {
            lock (Sync) OpenWindows.Remove(win);
            onDestroyed?.Invoke();
        };

        lock (Sync) OpenWindows.Add(win);
        try
        {
            Application.Current?.OpenWindow(win);
            return win;
        }
        catch
        {
            lock (Sync) OpenWindows.Remove(win);
            return null;
        }
    }

    private static void CloseFlyout(Window win)
    {
        lock (Sync) OpenWindows.Remove(win);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try { Application.Current?.CloseWindow(win); } catch { }
        });
    }

    private static void ConfigureNativeFlyoutWindow(Window win, ThemePalette p, int width, int height, IntPtr ownerHwnd, bool setPosition)
    {
#if WINDOWS
        try
        {
            if (win.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWin) return;
            // WPF WindowStyle="None" equivalent in WinUI 3: disable extended titlebar, clear custom titlebar, collapse internal MAUI header, and install WM_NCCALCSIZE=0 subclass.
            nativeWin.ExtendsContentIntoTitleBar = false;
            try { nativeWin.SetTitleBar(null); } catch { }
            CollapseMauiTitleBarElements(nativeWin.Content);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWin);
            if (hwnd == IntPtr.Zero) return;

            var winId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(winId);
            if (appWin is not null)
            {
                appWin.Title = "";
                try
                {
                    if (appWin.TitleBar is { } tb)
                    {
                        tb.ExtendsContentIntoTitleBar = false;
                        tb.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Collapsed;
                    }
                }
                catch { }
                if (appWin.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                {
                    presenter.IsAlwaysOnTop = true;
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsResizable = false;
                    presenter.SetBorderAndTitleBar(false, false);
                }
            }

            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int minOuterW = MinContentWidth + 68;
            int maxOuterW = MaxContentWidth + 76;
            int minOuterH = MinContentHeight + 76;
            int maxOuterH = MaxContentHeight + 128;
            int pxW = (int)Math.Round(Math.Clamp(width, minOuterW, maxOuterW) * scale);
            int pxH = (int)Math.Round(Math.Clamp(height, minOuterH, maxOuterH) * scale);
            if (setPosition) appWin?.Resize(new global::Windows.Graphics.SizeInt32(pxW, pxH));

            bool dmwRound = StripOsFrameAndMatchBorder(hwnd, p, applyFrameChange: true);
            if (!dmwRound)
            {
                int d = Math.Max(14, (int)Math.Round(26 * scale));
                var rgn = CreateRoundRectRgn(0, 0, pxW + 1, pxH + 1, d, d);
                if (rgn != IntPtr.Zero) SetWindowRgn(hwnd, rgn, true);
            }

            // Literal 98.5% modal/prompt window opacity via WS_EX_LAYERED + LWA_ALPHA (251 / 255 = 0.9843).
            SetWindowOpacity(hwnd, 251);

            if (setPosition)
            {
                // Position neatly below the main capsule (clamped to primary work area).
                var disp = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(winId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
                if (appWin is not null && disp is not null)
                {
                    int clampedPxW = Math.Min(pxW, Math.Max(minOuterW, disp.WorkArea.Width - 12));
                    int clampedPxH = Math.Min(pxH, Math.Max(minOuterH, disp.WorkArea.Height - 12));
                    if (clampedPxW != pxW || clampedPxH != pxH)
                        appWin.Resize(new global::Windows.Graphics.SizeInt32(clampedPxW, clampedPxH));
                    int x = disp.WorkArea.X + Math.Max(0, (disp.WorkArea.Width - clampedPxW) / 2);
                    int y = disp.WorkArea.Y + (int)Math.Round(96 * scale);
                    if (ownerHwnd != IntPtr.Zero)
                    {
                        var ownerId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(ownerHwnd);
                        var ownerApp = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(ownerId);
                        if (ownerApp is not null)
                        {
                            x = ownerApp.Position.X + (ownerApp.Size.Width - clampedPxW) / 2;
                            y = ownerApp.Position.Y + ownerApp.Size.Height + (int)Math.Round(8 * scale);
                        }
                    }
                    x = Math.Clamp(x, disp.WorkArea.X + 6, Math.Max(disp.WorkArea.X + 6, disp.WorkArea.X + disp.WorkArea.Width - clampedPxW - 6));
                    y = Math.Clamp(y, disp.WorkArea.Y + 6, Math.Max(disp.WorkArea.Y + 6, disp.WorkArea.Y + disp.WorkArea.Height - clampedPxH - 6));
                    appWin.Move(new global::Windows.Graphics.PointInt32(x, y));
                    // Re-assert frameless WS_POPUP + collapse MAUI header after Resize/Move so WinUI never re-adds a title bar.
                    CollapseMauiTitleBarElements(nativeWin.Content);
                    StripOsFrameAndMatchBorder(hwnd, p, applyFrameChange: true);
                }
            }
        }
        catch { }
#elif MACCATALYST
        try
        {
            if (win.Handler?.PlatformView is UIKit.UIWindow uiWin)
            {
                uiWin.Alpha = (System.Runtime.InteropServices.NFloat)0.985;
                if (uiWin.WindowScene is { } sc && sc.Titlebar is not null)
                {
                    sc.Titlebar.TitleVisibility = UIKit.UITitlebarTitleVisibility.Hidden;
                    sc.Titlebar.ToolbarStyle = UIKit.UITitlebarToolbarStyle.UnifiedCompact;
                    sc.Titlebar.AutoHidesToolbarInFullScreen = true;
                    sc.Titlebar.Toolbar = null;
                }
            }
            foreach (var scene in UIKit.UIApplication.SharedApplication.ConnectedScenes.OfType<UIKit.UIWindowScene>())
            {
                if (scene.Titlebar is not null)
                {
                    scene.Titlebar.TitleVisibility = UIKit.UITitlebarTitleVisibility.Hidden;
                    scene.Titlebar.Toolbar = null;
                }
            }
            var nsAppCls = ObjCRuntime.Class.GetHandle("NSApplication");
            if (nsAppCls != IntPtr.Zero)
            {
                var shared = ObjcMsgSendIntPtr(nsAppCls, ObjCRuntime.Selector.GetHandle("sharedApplication"));
                if (shared != IntPtr.Zero)
                {
                    var nsWins = ObjcMsgSendIntPtr(shared, ObjCRuntime.Selector.GetHandle("windows"));
                    if (nsWins != IntPtr.Zero)
                    {
                        var count = (int)ObjcMsgSendULong(nsWins, ObjCRuntime.Selector.GetHandle("count"));
                        var selObjAt = ObjCRuntime.Selector.GetHandle("objectAtIndex:");
                        var selVis = ObjCRuntime.Selector.GetHandle("setTitleVisibility:");
                        var selTrans = ObjCRuntime.Selector.GetHandle("setTitlebarAppearsTransparent:");
                        var selGetMask = ObjCRuntime.Selector.GetHandle("styleMask");
                        var selSetMask = ObjCRuntime.Selector.GetHandle("setStyleMask:");
                        for (int i = 0; i < count; i++)
                        {
                            var nsWin = ObjcMsgSendIntPtrIndex(nsWins, selObjAt, (nuint)i);
                            if (nsWin == IntPtr.Zero) continue;
                            ObjcMsgSendVoidLong(nsWin, selVis, 1);
                            ObjcMsgSendVoidBool(nsWin, selTrans, true);
                            var mask = (ulong)ObjcMsgSendULong(nsWin, selGetMask);
                            // Strip NSWindowStyleMaskTitled (1<<0) and ensure FullSizeContentView (1<<15) for a headless window.
                            ObjcMsgSendVoidULong(nsWin, selSetMask, (nuint)((mask & ~1UL) | (1UL << 15)));
                            MainPage.HideStandardMacButtons(nsWin);
                        }
                    }
                    else
                    {
                        var keyWin = ObjcMsgSendIntPtr(shared, ObjCRuntime.Selector.GetHandle("keyWindow"));
                        if (keyWin != IntPtr.Zero)
                        {
                            ObjcMsgSendVoidLong(keyWin, ObjCRuntime.Selector.GetHandle("setTitleVisibility:"), 1);
                            ObjcMsgSendVoidBool(keyWin, ObjCRuntime.Selector.GetHandle("setTitlebarAppearsTransparent:"), true);
                            var mask = (ulong)ObjcMsgSendULong(keyWin, ObjCRuntime.Selector.GetHandle("styleMask"));
                            ObjcMsgSendVoidULong(keyWin, ObjCRuntime.Selector.GetHandle("setStyleMask:"), (nuint)((mask & ~1UL) | (1UL << 15)));
                            MainPage.HideStandardMacButtons(keyWin);
                        }
                    }
                }
            }
        }
        catch { }
#endif
    }

#if MACCATALYST
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSendIntPtr(IntPtr receiver, IntPtr selector);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSendIntPtrIndex(IntPtr receiver, IntPtr selector, nuint index);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendVoidLong(IntPtr receiver, IntPtr selector, nint value);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendVoidBool(IntPtr receiver, IntPtr selector, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)] bool value);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nuint ObjcMsgSendULong(IntPtr receiver, IntPtr selector);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendVoidULong(IntPtr receiver, IntPtr selector, nuint value);
#endif

    private static string StripHtmlTags(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var s = System.Text.RegularExpressions.Regex.Replace(
            html,
            @"<\s*(?:br\s*/?|/?(?:p|div|tr|li|h[1-6]|pre|blockquote|hr))\b[^<>]*>",
            "\n",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // Strip only genuine HTML tags (<tag ...> / </tag>), never code operators like "if (n <= 1)" or "a < b".
        s = System.Text.RegularExpressions.Regex.Replace(s, @"</?[a-zA-Z][a-zA-Z0-9:-]*(?:\s[^<>]*)?/?>", "");
        s = System.Net.WebUtility.HtmlDecode(s).Replace("\r\n", "\n").Replace('\r', '\n');
        return s.Trim('\n');
    }

    private static View BuildRichHtmlView(string rawHtml, ThemePalette p)
    {
        var safe = NanoSky.Services.HtmlContentSanitizer.Sanitize(rawHtml);
        var stack = new VerticalStackLayout { Spacing = 5 };
        var blocks = System.Text.RegularExpressions.Regex.Split(
            safe,
            @"(?=<\s*(?:h[1-6]|p|pre|ul|ol|li|table|hr|blockquote|div)\b)|(?<=</\s*pre\s*>)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var blk in blocks)
        {
            var chunk = blk.Trim();
            if (chunk.Length == 0) continue;
            if (chunk.StartsWith("<hr", StringComparison.OrdinalIgnoreCase))
            {
                stack.Add(new BoxView { HeightRequest = 1, Color = Color.FromArgb(p.BorderHex), Margin = new Thickness(0, 3) });
                continue;
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(chunk, @"^<\s*h[1-6]\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var heading = StripHtmlTags(chunk).Trim();
                if (heading.Length == 0) continue;
                stack.Add(new Label { Text = heading, TextColor = Color.FromArgb(p.TextHex), FontSize = 13.5, FontAttributes = FontAttributes.Bold });
                continue;
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(chunk, @"^<\s*pre\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var codeText = StripHtmlTags(chunk);
                if (string.IsNullOrWhiteSpace(codeText)) continue;
                stack.Add(new Border
                {
                    BackgroundColor = Color.FromArgb(p.BgHex),
                    Stroke = new SolidColorBrush(Color.FromArgb(p.BorderHex)),
                    StrokeThickness = 1,
                    StrokeShape = new RoundRectangle { CornerRadius = 6 },
                    Padding = new Thickness(9, 7),
                    Content = new Label { Text = codeText, TextColor = Color.FromArgb(p.TextHex), FontFamily = "Consolas", FontSize = 11.5, LineBreakMode = LineBreakMode.NoWrap }
                });
                continue;
            }
            var text = StripHtmlTags(chunk).Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(chunk, @"^<\s*li\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                text = "• " + text;
            if (!string.IsNullOrWhiteSpace(text))
                stack.Add(new Label { Text = text, TextColor = Color.FromArgb(p.TextHex), FontSize = 12, LineHeight = 1.38, LineBreakMode = LineBreakMode.WordWrap });
        }
        if (stack.Children.Count == 0)
            stack.Add(new Label { Text = StripHtmlTags(safe).Trim(), TextColor = Color.FromArgb(p.TextHex), FontSize = 12 });
        return stack;
    }

    private static Button MakeButton(string text, string bgHex, string fgHex, Action onClick)
    {
        var btn = new Button
        {
            Text = text,
            BackgroundColor = Color.FromArgb(bgHex),
            TextColor = Color.FromArgb(fgHex),
            BorderColor = Color.FromArgb("#52FFFFFF"),
            BorderWidth = 1,
            FontSize = 11.5,
            FontAttributes = FontAttributes.Bold,
            CornerRadius = 7,
            Padding = new Thickness(12, 4),
            MinimumHeightRequest = 28,
            MinimumWidthRequest = 56
        };
        btn.Clicked += (_, _) => onClick();
        return btn;
    }

    private static void AddDetailRow(Grid grid, int row, string label, string value, ThemePalette p)
    {
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.Add(new Label
        {
            Text = label,
            TextColor = Color.FromArgb(p.MutedHex),
            FontAttributes = FontAttributes.Bold,
            FontSize = 11
        }, 0, row);
        grid.Add(new Label
        {
            Text = value,
            TextColor = Color.FromArgb(p.TextHex),
            FontSize = 11,
            LineBreakMode = LineBreakMode.WordWrap
        }, 1, row);
    }

    private static string GetStr(JsonElement root, string name, string fallback = "") =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? fallback
            : fallback;

    private static string[] GetStrArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
        }
        return list.ToArray();
    }
}
