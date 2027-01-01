using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>
/// Splits "click the windows icon, type chrome, then click open" into ordered steps - but only when EVERY part starts with
/// a concrete command verb (so "type hello, world" or free-form goals like "compose an email and send it" stay whole).
/// Separators inside quotes are ignored. Pure and unit-testable.
/// </summary>
public static class CommandSplitter
{
    private const string Verbs = @"(?:click|double[ -]?click|right[ -]?click|press|tap|hit|type|open|launch|go\s+to|goto|scroll|close|minimi[sz]e|select|choose|wait)";

    private static readonly Regex SeparatorRx = new(
        @"(?:\s*[;,.]\s*(?:and\s+)?(?:then\s+)?|\s+(?:and\s+)?then\s+|\s+and\s+)(?=" + Verbs + @"\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StartsWithVerbRx = new(@"^\s*(?:please\s+|then\s+|and\s+|also\s+|first\s+|next\s+)*" + Verbs + @"\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadFillerRx = new(@"^\s*(?:please\s+|then\s+|and\s+|also\s+|first\s+|next\s+)+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<string> Split(string? text)
    {
        var whole = (text ?? string.Empty).Trim();
        if (whole.Length == 0) return Array.Empty<string>();

        var quoted = QuoteSpans(whole);
        var parts = new List<string>();
        int start = 0;
        foreach (Match m in SeparatorRx.Matches(whole))
        {
            if (m.Index < start || InsideQuotes(quoted, m.Index)) continue;
            parts.Add(whole[start..m.Index]);
            start = m.Index + m.Length;
        }
        parts.Add(whole[start..]);

        var cleaned = parts.Select(p => LeadFillerRx.Replace(p.Trim(), "").Trim().TrimEnd('.', ',', ';').Trim())
                           .Where(p => p.Length > 0).ToList();

        if (cleaned.Count < 2 || !cleaned.All(p => StartsWithVerbRx.IsMatch(p))) return new[] { whole };
        return cleaned;
    }

    private static List<(int From, int To)> QuoteSpans(string s)
    {
        var spans = new List<(int, int)>();
        int open = -1;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '"' or '\u201C' or '\u201D')
            {
                if (open < 0) open = i;
                else { spans.Add((open, i)); open = -1; }
            }
        }
        if (open >= 0) spans.Add((open, s.Length));
        return spans;
    }

    private static bool InsideQuotes(List<(int From, int To)> spans, int index) => spans.Any(sp => index > sp.From && index < sp.To);
}
