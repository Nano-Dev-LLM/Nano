using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public bool Contains(int x, int y) => !IsEmpty && x >= Left && x <= Right && y >= Top && y <= Bottom;
}

public sealed record ScrollPlan(int TargetX, int TargetY, int[] VerticalNotches, int[] HorizontalNotches, bool UsedViewportFallback);

/// <summary>
/// Pure Chrome & desktop scroll planner (fixes Chrome tab scrolling).
/// Ensures wheel events ALWAYS land inside the target window's actual scrollable viewport (below Chrome's
/// tab/address/bookmark bars and away from NanoSky's own overlay bar) and splits scroll deltas into discrete
/// 120-unit notches that Chromium's compositor handles reliably.
/// </summary>
public static class ScrollPlanner
{
    public const int WheelDelta = 120;
    public const int BrowserHeaderGuardPx = 155;
    public const int EdgePaddingPx = 48;

    private static readonly Regex ScrollDownRx = new(@"\bscroll\s+(?:me\s+)?down\b|\bpage\s+down\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScrollUpRx = new(@"\bscroll\s+(?:me\s+)?up\b|\bpage\s+up\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScrollLeftRx = new(@"\bscroll\s+(?:me\s+)?left\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScrollRightRx = new(@"\bscroll\s+(?:me\s+)?right\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScrollTopRx = new(@"\bscroll\s+to\s+(?:the\s+)?top\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScrollBottomRx = new(@"\bscroll\s+to\s+(?:the\s+)?bottom\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AmountRx = new(@"\b(\d{1,2})\b", RegexOptions.Compiled);

    /// <summary>Parses local natural-language scroll requests (vertical, horizontal, top/bottom, amount).</summary>
    public static bool TryParseLocalScroll(string? prompt, out ScreenStep? step)
    {
        step = null;
        var p = (prompt ?? string.Empty).Trim();
        if (p.Length == 0) return false;

        if (ScrollTopRx.IsMatch(p))
        {
            step = new ScreenStep("key", Text: "ctrl+home", Label: "Scroll to top");
            return true;
        }
        if (ScrollBottomRx.IsMatch(p))
        {
            step = new ScreenStep("key", Text: "ctrl+end", Label: "Scroll to bottom");
            return true;
        }

        int notches = 5; // comfortable half-screen scroll in Chrome
        var am = AmountRx.Match(p);
        if (am.Success && int.TryParse(am.Groups[1].Value, out var parsed))
            notches = Math.Clamp(parsed, 1, 15);
        else if (p.Contains("a lot", StringComparison.OrdinalIgnoreCase) || p.Contains("far", StringComparison.OrdinalIgnoreCase) || p.Contains("more", StringComparison.OrdinalIgnoreCase))
            notches = 9;
        else if (p.Contains("a little", StringComparison.OrdinalIgnoreCase) || p.Contains("slightly", StringComparison.OrdinalIgnoreCase) || p.Contains("bit", StringComparison.OrdinalIgnoreCase))
            notches = 2;

        // Leave X=0, Y=0 intentionally so ScrollPlanner resolves the active target/Chrome viewport instead of NanoSky's bar!
        if (ScrollDownRx.IsMatch(p))
        {
            step = new ScreenStep("scroll", X: 0, Y: 0, DeltaY: -WheelDelta * notches, DeltaX: 0, Label: "Scroll down");
            return true;
        }
        if (ScrollUpRx.IsMatch(p))
        {
            step = new ScreenStep("scroll", X: 0, Y: 0, DeltaY: WheelDelta * notches, DeltaX: 0, Label: "Scroll up");
            return true;
        }
        if (ScrollRightRx.IsMatch(p))
        {
            step = new ScreenStep("scroll", X: 0, Y: 0, DeltaY: 0, DeltaX: WheelDelta * notches, Label: "Scroll right");
            return true;
        }
        if (ScrollLeftRx.IsMatch(p))
        {
            step = new ScreenStep("scroll", X: 0, Y: 0, DeltaY: 0, DeltaX: -WheelDelta * notches, Label: "Scroll left");
            return true;
        }
        return false;
    }

    public static ScrollPlan Plan(
        int requestedX,
        int requestedY,
        int deltaX,
        int deltaY,
        ScreenRect targetWindow,
        bool isBrowser,
        ScreenRect overlayBar,
        ScreenRect displayBounds)
    {
        bool explicitValid = requestedX > 0 || requestedY > 0;
        if (explicitValid && overlayBar.Contains(requestedX, requestedY))
            explicitValid = false;

        // Never send wheel events into a browser's tab strip / address bar if the requested point is too high.
        if (explicitValid && isBrowser && !targetWindow.IsEmpty &&
            requestedY < targetWindow.Top + Math.Min(BrowserHeaderGuardPx, targetWindow.Height / 3))
            explicitValid = false;

        int tx, ty;
        bool fallback = false;
        if (explicitValid)
        {
            tx = requestedX;
            ty = requestedY;
        }
        else
        {
            fallback = true;
            var box = !targetWindow.IsEmpty ? targetWindow : displayBounds;
            // Clamp target window to the visible display so off-screen margins aren't chosen.
            int visL = Math.Max(box.Left, displayBounds.Left);
            int visT = Math.Max(box.Top, displayBounds.Top);
            int visR = Math.Min(box.Right, displayBounds.Right);
            int visB = Math.Min(box.Bottom, displayBounds.Bottom);
            if (visR - visL < 80 || visB - visT < 80)
            {
                visL = displayBounds.Left; visT = displayBounds.Top;
                visR = displayBounds.Right; visB = displayBounds.Bottom;
            }

            int topSafe = visT + (isBrowser ? Math.Min(BrowserHeaderGuardPx, (visB - visT) / 3) : EdgePaddingPx);
            int botSafe = Math.Max(topSafe + 10, visB - EdgePaddingPx);

            tx = visL + (visR - visL) / 2;
            ty = topSafe + (botSafe - topSafe) / 2;

            // If NanoSky's floating bar sits right on top of (tx, ty), shift down (or up) clear of the bar.
            if (overlayBar.Contains(tx, ty))
            {
                int below = overlayBar.Bottom + 40;
                int above = overlayBar.Top - 40;
                if (below <= botSafe) ty = below;
                else if (above >= topSafe) ty = above;
            }
        }

        return new ScrollPlan(tx, ty, SplitNotches(deltaY), SplitNotches(deltaX), fallback);
    }

    public static int[] SplitNotches(int totalDelta)
    {
        if (totalDelta == 0) return Array.Empty<int>();
        int sign = totalDelta > 0 ? 1 : -1;
        int abs = Math.Abs(totalDelta);
        int count = Math.Clamp((int)Math.Round(abs / (double)WheelDelta), 1, 20);
        var arr = new int[count];
        for (int i = 0; i < count; i++) arr[i] = sign * WheelDelta;
        return arr;
    }
}
