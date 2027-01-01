using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>Parses "ctrl+s", "enter", "alt+tab", "F5" into virtual-key codes. Pure, unit-testable.</summary>
public static class KeyCombo
{
    public readonly record struct Combo(byte[] Modifiers, byte Key, bool KeyExtended);

    private static readonly Dictionary<string, byte> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["space"] = 0x20,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["win"] = 0x5B, ["windows"] = 0x5B, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22
    };

    private static readonly HashSet<byte> Extended = [0x2E, 0x26, 0x28, 0x25, 0x27, 0x24, 0x23, 0x21, 0x22, 0x5B];

    private static readonly Dictionary<string, byte> Mods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12,
        ["win"] = 0x5B, ["windows"] = 0x5B, ["cmd"] = 0x5B, ["meta"] = 0x5B
    };

    public static bool TryParse(string? text, out Combo combo)
    {
        combo = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        var mods = new List<byte>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!Mods.TryGetValue(parts[i], out var m)) return false;
            if (!mods.Contains(m)) mods.Add(m);
        }

        var last = parts[^1];
        byte key;
        if (Named.TryGetValue(last, out var nk)) key = nk;
        else if (last.Length == 1 && char.IsAsciiLetter(last[0])) key = (byte)char.ToUpperInvariant(last[0]);
        else if (last.Length == 1 && char.IsAsciiDigit(last[0])) key = (byte)last[0];
        else
        {
            var fm = Regex.Match(last, @"^f(\d{1,2})$", RegexOptions.IgnoreCase);
            if (!fm.Success || !int.TryParse(fm.Groups[1].Value, out var n) || n < 1 || n > 12) return false;
            key = (byte)(0x70 + n - 1);
        }

        combo = new Combo(mods.ToArray(), key, Extended.Contains(key));
        return true;
    }

    /// <summary>Parses single or comma-separated chords such as "ctrl+k, ctrl+d" or "ctrl+g".</summary>
    public static bool TryParseSequence(string? text, out Combo[] sequence)
    {
        sequence = Array.Empty<Combo>();
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 4) return false;
        var list = new Combo[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!TryParse(parts[i], out var c)) return false;
            list[i] = c;
        }
        sequence = list;
        return true;
    }
}
