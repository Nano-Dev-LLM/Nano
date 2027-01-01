using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>Pure text logic for "click save", "click on the OK button in the dialog", etc. (unit-testable).</summary>
public static class ClickTarget
{
    private static readonly Regex VerbRx = new(
        @"^\s*(?:please\s+)?(?:(?:can|could|would)\s+you\s+)?(?<verb>double[\s-]?click|right[\s-]?click|click|press|hit|tap|push|choose)\s+(?:on\s+)?(.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingPlaceRx = new(
        @"\s+(?:on|in|at|from|of|inside)\s+(?:the\s+)?(?:modal|dialog|dialogue|window|popup|pop-up|prompt|box|screen)\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingNoiseRx = new(
        @"^(?:the\s+)?(?:(?:modal|dialog|dialogue|popup|pop-up)\s+)?(?:the\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NegativeRx = new(@"^(?:don'?t|do not|dont|no)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"task bar" -> "taskbar"; "windows icon/logo/key/button" -> "start" (the Start button).</summary>
    public static string NormalizeTaskbarWords(string text)
    {
        var t = Regex.Replace(text ?? string.Empty, @"\btask\s+bar\b", "taskbar", RegexOptions.IgnoreCase);
        return Regex.Replace(t, @"\bwindows\s+(?:icon|logo|key|button|start\s*button)\b", "start", RegexOptions.IgnoreCase);
    }

    public static bool TryParse(string prompt, out string target) => TryParseClickAction(prompt, out target, out _);

    public static bool TryParseClickAction(string prompt, out string target, out string action)
    {
        target = string.Empty;
        action = "click";
        var m = VerbRx.Match(prompt ?? string.Empty);
        if (!m.Success) return false;
        var verb = m.Groups["verb"].Value.ToLowerInvariant().Replace("-", "").Replace(" ", "");
        action = verb == "doubleclick" ? "double_click" : verb == "rightclick" ? "right_click" : "click";
        target = Clean(m.Groups[1].Value);
        // "click compose and write an email to bob" is a task for the agent, not a control name
        if (target.Length == 0 || target.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 7 ||
            Regex.IsMatch(target, @"\b(?:and|then|after|before|while|because)\b|[,;]", RegexOptions.IgnoreCase))
        { target = string.Empty; action = "click"; return false; }
        return true;
    }

    public static string Clean(string raw)
    {
        var s = (raw ?? string.Empty).Trim().Trim('.', '!', '?', '"', '\'', ' ').ToLowerInvariant();
        s = TrailingPlaceRx.Replace(s, "");
        s = LeadingNoiseRx.Replace(s, "");
        s = Regex.Replace(s, @"\s+(?:button|btn)$", "");
        s = Regex.Replace(s, @"^(?:button\s+)", "");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static readonly Regex BidiMarksRx = new(@"[\u200E\u200F\u202A-\u202E\u2066-\u2069]", RegexOptions.Compiled);
    private static readonly Regex RowHintRx = new(@"\s*\(row:\s*(?<row>[^)]*)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ToggleStateRx = new(@"\s*\[(?:checked|unchecked)\]\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrailingParenRx = new(@"\s*\([^)]*\)\s*$", RegexOptions.Compiled);
    private static readonly Regex TokenSplitRx = new(@"[^\p{L}\p{N}']+", RegexOptions.Compiled);

    /// <summary>Splits an element or query name into normalized base label and optional "(row: ...)" hint while stripping bidi marks, toggle state, and shortcut parens.</summary>
    public static (string BaseName, string RowHint) ExtractParts(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (string.Empty, string.Empty);
        var s = BidiMarksRx.Replace(raw, "");
        string rowHint = string.Empty;

        var rm = RowHintRx.Match(s);
        if (rm.Success)
        {
            rowHint = rm.Groups["row"].Value.ToLowerInvariant().Replace('\u2019', '\'').Trim();
            if (rowHint.EndsWith("...")) rowHint = rowHint[..^3].TrimEnd();
            if (rowHint.EndsWith("\u2026")) rowHint = rowHint[..^1].TrimEnd();
            s = s[..rm.Index];
        }

        s = ToggleStateRx.Replace(s, "");
        s = TrailingParenRx.Replace(s, "");
        s = ToggleStateRx.Replace(s, "");
        var name = s.ToLowerInvariant().Replace("&", "").Replace('\u2019', '\'').Trim();
        if (name.EndsWith("...")) name = name[..^3].TrimEnd();
        if (name.EndsWith("\u2026")) name = name[..^1].TrimEnd();
        name = Regex.Replace(name, @"\s+", " ").Trim();
        return (name, rowHint);
    }

    public static string GetRowHint(string? elementName) => ExtractParts(elementName ?? string.Empty).RowHint;

    /// <summary>Normalized identity for rematching controls across UI shifts: strips [checked]/[unchecked] toggle state while preserving (row: ...) hints.</summary>
    public static string NormalizeForRematch(string? elementName)
    {
        var (baseName, rowHint) = ExtractParts(elementName ?? string.Empty);
        return rowHint.Length > 0 ? $"{baseName} (row: {rowHint})" : baseName;
    }

    private static string[] Tokenize(string s) =>
        TokenSplitRx.Split(s).Where(t => t.Length > 0).ToArray();

    private static int ScoreText(string name, string q)
    {
        if (name.Length == 0 || q.Length == 0) return -1;
        if (name == q) return 0;
        if (name.StartsWith(q + " ") || name.StartsWith(q + ":") || name.StartsWith(q + "-") || name.StartsWith(q + "/")) return 1;
        var nameTokens = Tokenize(name);
        var qTokens = Tokenize(q);
        if (qTokens.Length > 0 && qTokens.All(t => nameTokens.Contains(t))) return 2;
        return Regex.IsMatch(name, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(q)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase) ? 3 : -1;
    }

    /// <summary>0 = best (exact) … 3 = weak; -1 = not a match.</summary>
    public static int Score(string elementName, string query)
    {
        if (string.IsNullOrWhiteSpace(elementName) || string.IsNullOrWhiteSpace(query)) return -1;
        var (name, rowHint) = ExtractParts(elementName);
        var (q, qRow) = ExtractParts(query);
        if (q.Length == 0 && qRow.Length == 0) return -1;

        // "Don't save" must never satisfy "save"
        if (NegativeRx.IsMatch(name) && !NegativeRx.IsMatch(q)) return -1;

        // Explicit row constraint (e.g. "Select (row: Invoice)"): NEVER match an unrelated or unenriched row.
        if (qRow.Length > 0)
        {
            if (rowHint.Length == 0) return -1;
            int rowScore = ScoreText(rowHint, qRow);
            if (rowScore < 0) return -1;
            if (q.Length == 0) return rowScore;
            int baseScore = ScoreText(name, q);
            return baseScore < 0 ? -1 : Math.Max(baseScore, rowScore);
        }

        int bs = ScoreText(name, q);
        if (bs >= 0) return bs;

        if (rowHint.Length > 0)
        {
            int combined = ScoreText($"{name} {rowHint}".Trim(), q);
            if (combined >= 0) return Math.Max(1, combined);
            int rowOnly = ScoreText(rowHint, q);
            if (rowOnly is >= 0 and <= 2) return Math.Max(2, rowOnly);
        }
        return -1;
    }
}
