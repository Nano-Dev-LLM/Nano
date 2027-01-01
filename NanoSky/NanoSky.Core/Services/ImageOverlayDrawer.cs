using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>Theme-matched RGB palette for on-screen highlight rings, boxes, arrows, and annotation pills.</summary>
public sealed record OverlayThemeColors(
    byte AccentR, byte AccentG, byte AccentB,
    byte SurfaceR, byte SurfaceG, byte SurfaceB,
    byte BorderR, byte BorderG, byte BorderB,
    byte TextR, byte TextG, byte TextB)
{
    public static readonly OverlayThemeColors Midnight = new(56, 189, 248, 19, 25, 39, 4, 6, 10, 241, 245, 249);
    public static readonly OverlayThemeColors Emerald = new(16, 185, 129, 18, 28, 24, 3, 6, 5, 236, 253, 245);
    public static readonly OverlayThemeColors Nord = new(136, 192, 208, 36, 42, 56, 13, 16, 23, 236, 239, 244);
    public static readonly OverlayThemeColors Light = new(2, 132, 199, 248, 250, 252, 148, 163, 184, 15, 23, 42);

    public static OverlayThemeColors FromTheme(string? id) => Models.UiThemes.Normalize(id) switch
    {
        "emerald" => Emerald,
        "nord" => Nord,
        "light" => Light,
        _ => Midnight
    };
}

/// <summary>
/// Pure managed BGRA32 pixel renderer (ZERO System.Drawing, ZERO WPF, ZERO WinForms).
/// Draws red user annotations and cyan numbered coordinate grids directly onto capture buffers,
/// and draws highlight rings/boxes/arrows/label pills onto premultiplied BGRA32 layered overlay windows.
/// </summary>
public static class ImageOverlayDrawer
{
    /// <summary>Burns thick red user-drawn strokes into a top-down BGRA32 capture buffer.</summary>
    public static void DrawStrokesBgra(
        byte[] bgra,
        int width,
        int height,
        IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes,
        int srcWidth,
        int srcHeight,
        int originX = 0,
        int originY = 0)
    {
        if (strokes is null || strokes.Count == 0 || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return;

        double sx = width / (double)Math.Max(1, srcWidth);
        double sy = height / (double)Math.Max(1, srcHeight);
        int radius = Math.Max(2, (int)Math.Round(Math.Max(4.0, srcWidth / 320.0) * sx * 0.5));

        foreach (var stroke in strokes)
        {
            if (stroke.Count == 0) continue;
            if (stroke.Count == 1)
            {
                int px = (int)Math.Round((stroke[0].X - originX) * sx);
                int py = (int)Math.Round((stroke[0].Y - originY) * sy);
                FillCircle(bgra, width, height, px, py, radius + 1, 255, 40, 40, 255, premultiply: false);
                continue;
            }
            for (int i = 1; i < stroke.Count; i++)
            {
                int x0 = (int)Math.Round((stroke[i - 1].X - originX) * sx);
                int y0 = (int)Math.Round((stroke[i - 1].Y - originY) * sy);
                int x1 = (int)Math.Round((stroke[i].X - originX) * sx);
                int y1 = (int)Math.Round((stroke[i].Y - originY) * sy);
                DrawThickLine(bgra, width, height, x0, y0, x1, y1, radius, 255, 40, 40, 255, premultiply: false);
            }
        }
    }

    /// <summary>Draws a light cyan pixel-labeled coordinate grid so vision models can read exact positions.</summary>
    public static void DrawGridBgra(byte[] bgra, int width, int height, int step = 100)
    {
        if (width <= 0 || height <= 0 || step < 20 || bgra.Length < width * height * 4)
            return;

        for (int x = step; x < width; x += step)
        {
            for (int y = 0; y < height; y++)
                BlendPixel(bgra, width, height, x, y, 0, 200, 255, 85, premultiply: false);

            var label = x.ToString();
            for (int y = 2; y < height - 12; y += 300)
                DrawBadge(bgra, width, height, x + 2, y, label, 0, 0, 0, 185, 255, 255, 255, premultiply: false);
        }

        for (int y = step; y < height; y += step)
        {
            for (int x = 0; x < width; x++)
                BlendPixel(bgra, width, height, x, y, 0, 200, 255, 85, premultiply: false);

            var label = y.ToString();
            for (int x = 2; x < width - 28; x += 400)
                DrawBadge(bgra, width, height, x, y + 2, label, 0, 0, 0, 185, 255, 255, 255, premultiply: false);
        }
    }

    /// <summary>Draws a highlight ring, box, arrow, and optional label pill into a premultiplied BGRA32 layered window buffer.</summary>
    public static void DrawOverlayStepBgra(byte[] bgra, int width, int height, ScreenStep step, int originX = 0, int originY = 0) =>
        DrawOverlayStepBgra(bgra, width, height, step, originX, originY, colors: null);

    /// <summary>Theme-aware overlay renderer matching rings, boxes, arrows, and annotation pills to the active UI theme.</summary>
    public static void DrawOverlayStepBgra(byte[] bgra, int width, int height, ScreenStep step, int originX, int originY, OverlayThemeColors? colors)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return;
        Array.Clear(bgra, 0, width * height * 4);
        var c = colors ?? OverlayThemeColors.Midnight;

        int sx = step.X - originX;
        int sy = step.Y - originY;
        int sx2 = step.X2 - originX;
        int sy2 = step.Y2 - originY;
        int sr = Math.Max(18, step.Radius);
        var act = ActionNames.Normalize(step.Action);

        switch (act)
        {
            case "box":
            case "annotate":
                if (step.Width > 0 && step.Height > 0)
                {
                    FillRect(bgra, width, height, sx, sy, step.Width, step.Height, c.AccentR, c.AccentG, c.AccentB, 40, premultiply: true);
                    DrawRectOutline(bgra, width, height, sx, sy, step.Width, step.Height, 3, c.AccentR, c.AccentG, c.AccentB, 255, premultiply: true);
                }
                else if (step.X > 0 || step.Y > 0)
                {
                    FillCircle(bgra, width, height, sx, sy, sr, c.AccentR, c.AccentG, c.AccentB, 38, premultiply: true);
                    DrawCircleOutline(bgra, width, height, sx, sy, sr, 3, c.AccentR, c.AccentG, c.AccentB, 255, premultiply: true);
                }
                break;

            case "arrow":
                DrawThickLine(bgra, width, height, sx, sy, sx2, sy2, 2, c.AccentR, c.AccentG, c.AccentB, 255, premultiply: true);
                FillCircle(bgra, width, height, sx2, sy2, 6, c.AccentR, c.AccentG, c.AccentB, 255, premultiply: true);
                break;

            default:
                if (step.X > 0 || step.Y > 0)
                {
                    FillCircle(bgra, width, height, sx, sy, sr, c.AccentR, c.AccentG, c.AccentB, 38, premultiply: true);
                    DrawCircleOutline(bgra, width, height, sx, sy, sr, 3, c.AccentR, c.AccentG, c.AccentB, 255, premultiply: true);
                }
                break;
        }

        var badgeText = !string.IsNullOrWhiteSpace(step.Label) ? step.Label : step.Text;
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            var text = badgeText.Length > 42 ? badgeText[..42] : badgeText;
            int bh = 15; // 7px font + 4px top/bottom pad
            int bx = Math.Clamp(step.Width > 0 ? sx : sx + sr + 10, 8, Math.Max(8, width - (text.Length * 6 + 20)));
            int by = sy >= bh + 6
                ? sy - bh - 4
                : Math.Clamp(sy + (step.Height > 0 ? step.Height + 4 : sr + 4), 8, Math.Max(8, height - bh - 4));
            DrawBadge(bgra, width, height, bx, by, text,
                c.SurfaceR, c.SurfaceG, c.SurfaceB, 235,
                c.TextR, c.TextG, c.TextB,
                premultiply: true, border: true, padX: 6, padY: 4,
                borderR: c.BorderR, borderG: c.BorderG, borderB: c.BorderB);
        }
    }

    public static void DrawThickLine(byte[] bgra, int w, int h, int x0, int y0, int x1, int y1, int radius, byte r, byte g, byte b, byte a, bool premultiply)
    {
        int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
        int steps = Math.Max(1, Math.Max(dx, dy));
        for (int i = 0; i <= steps; i++)
        {
            int px = x0 + (x1 - x0) * i / steps;
            int py = y0 + (y1 - y0) * i / steps;
            if (radius <= 0) BlendPixel(bgra, w, h, px, py, r, g, b, a, premultiply);
            else FillCircle(bgra, w, h, px, py, radius, r, g, b, a, premultiply);
        }
    }

    public static void FillCircle(byte[] bgra, int w, int h, int cx, int cy, int r, byte cr, byte cg, byte cb, byte ca, bool premultiply)
    {
        int r2 = r * r;
        int minY = Math.Max(0, cy - r), maxY = Math.Min(h - 1, cy + r);
        int minX = Math.Max(0, cx - r), maxX = Math.Min(w - 1, cx + r);
        for (int y = minY; y <= maxY; y++)
        {
            int dy = y - cy;
            for (int x = minX; x <= maxX; x++)
            {
                int dx = x - cx;
                if (dx * dx + dy * dy <= r2)
                    BlendPixel(bgra, w, h, x, y, cr, cg, cb, ca, premultiply);
            }
        }
    }

    private static void DrawCircleOutline(byte[] bgra, int w, int h, int cx, int cy, int r, int thickness, byte cr, byte cg, byte cb, byte ca, bool premultiply)
    {
        int outer = r + thickness / 2;
        int inner = Math.Max(0, r - (thickness - thickness / 2));
        int o2 = outer * outer, i2 = inner * inner;
        int minY = Math.Max(0, cy - outer), maxY = Math.Min(h - 1, cy + outer);
        int minX = Math.Max(0, cx - outer), maxX = Math.Min(w - 1, cx + outer);
        for (int y = minY; y <= maxY; y++)
        {
            int dy = y - cy;
            for (int x = minX; x <= maxX; x++)
            {
                int dx = x - cx;
                int d2 = dx * dx + dy * dy;
                if (d2 >= i2 && d2 <= o2)
                    BlendPixel(bgra, w, h, x, y, cr, cg, cb, ca, premultiply);
            }
        }
    }

    public static void FillRect(byte[] bgra, int w, int h, int x, int y, int rw, int rh, byte cr, byte cg, byte cb, byte ca, bool premultiply)
    {
        int minY = Math.Max(0, y), maxY = Math.Min(h - 1, y + rh - 1);
        int minX = Math.Max(0, x), maxX = Math.Min(w - 1, x + rw - 1);
        for (int py = minY; py <= maxY; py++)
            for (int px = minX; px <= maxX; px++)
                BlendPixel(bgra, w, h, px, py, cr, cg, cb, ca, premultiply);
    }

    private static void DrawRectOutline(byte[] bgra, int w, int h, int x, int y, int rw, int rh, int t, byte cr, byte cg, byte cb, byte ca, bool premultiply)
    {
        FillRect(bgra, w, h, x, y, rw, t, cr, cg, cb, ca, premultiply);
        FillRect(bgra, w, h, x, y + rh - t, rw, t, cr, cg, cb, ca, premultiply);
        FillRect(bgra, w, h, x, y, t, rh, cr, cg, cb, ca, premultiply);
        FillRect(bgra, w, h, x + rw - t, y, t, rh, cr, cg, cb, ca, premultiply);
    }

    private static void DrawBadge(byte[] bgra, int w, int h, int x, int y, string text,
        byte br, byte bg, byte bb, byte ba, byte fr, byte fg, byte fb, bool premultiply,
        bool border = false, int padX = 2, int padY = 2,
        byte borderR = 56, byte borderG = 189, byte borderB = 248)
    {
        int bw = text.Length * 6 - 1 + padX * 2;
        int bh = 7 + padY * 2;
        FillRect(bgra, w, h, x, y, bw, bh, br, bg, bb, ba, premultiply);
        if (border) DrawRectOutline(bgra, w, h, x, y, bw, bh, 1, borderR, borderG, borderB, 255, premultiply);

        int cx = x + padX;
        int cy = y + padY;
        foreach (char ch in text)
        {
            var rows = Glyph(char.ToUpperInvariant(ch));
            for (int ry = 0; ry < 7; ry++)
            {
                byte bits = rows[ry];
                for (int rx = 0; rx < 5; rx++)
                {
                    if ((bits & (1 << (4 - rx))) != 0)
                        BlendPixel(bgra, w, h, cx + rx, cy + ry, fr, fg, fb, 255, premultiply);
                }
            }
            cx += 6;
        }
    }

    private static void BlendPixel(byte[] bgra, int w, int h, int x, int y, byte r, byte g, byte b, byte a, bool premultiply)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h || a == 0) return;
        int idx = (y * w + x) * 4;
        if (premultiply)
        {
            if (a == 255)
            {
                bgra[idx] = b; bgra[idx + 1] = g; bgra[idx + 2] = r; bgra[idx + 3] = 255;
            }
            else
            {
                int inv = 255 - a;
                bgra[idx] = (byte)Math.Min(255, (b * a + bgra[idx] * inv) / 255);
                bgra[idx + 1] = (byte)Math.Min(255, (g * a + bgra[idx + 1] * inv) / 255);
                bgra[idx + 2] = (byte)Math.Min(255, (r * a + bgra[idx + 2] * inv) / 255);
                bgra[idx + 3] = (byte)Math.Min(255, a + (bgra[idx + 3] * inv) / 255);
            }
            return;
        }

        if (a == 255)
        {
            bgra[idx] = b; bgra[idx + 1] = g; bgra[idx + 2] = r; bgra[idx + 3] = 255;
        }
        else
        {
            int inv = 255 - a;
            bgra[idx] = (byte)((b * a + bgra[idx] * inv) / 255);
            bgra[idx + 1] = (byte)((g * a + bgra[idx + 1] * inv) / 255);
            bgra[idx + 2] = (byte)((r * a + bgra[idx + 2] * inv) / 255);
            bgra[idx + 3] = 255;
        }
    }

    // Compact 5x7 ASCII pixel font (digits, uppercase A-Z, basic punctuation)
    private static ReadOnlySpan<byte> Glyph(char c) => c switch
    {
        '0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
        '1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
        '2' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F],
        '3' => [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E],
        '4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
        '5' => [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
        '6' => [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
        '7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
        '8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
        '9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
        'A' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        'B' => [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
        'C' => [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
        'D' => [0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C],
        'E' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
        'F' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
        'G' => [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
        'H' => [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        'I' => [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
        'J' => [0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C],
        'K' => [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
        'L' => [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
        'M' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
        'N' => [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
        'O' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        'P' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
        'Q' => [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
        'R' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
        'S' => [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
        'T' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        'U' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        'V' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
        'W' => [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
        'X' => [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
        'Y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
        'Z' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
        '-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
        ':' => [0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00],
        '.' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
        ',' => [0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08],
        '(' => [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
        ')' => [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
        '/' => [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
        '+' => [0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00],
        _ => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]
    };
}
