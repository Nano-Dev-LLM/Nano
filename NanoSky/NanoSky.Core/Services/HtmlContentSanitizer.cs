using System.Text;
using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>
/// Strict allowlist HTML sanitizer for LLM-supplied rich prompt content (tables, summaries, formatted code, reports).
/// Strips executable tags (&lt;script&gt;, &lt;iframe&gt;, &lt;object&gt;, &lt;embed&gt;, &lt;style&gt;, &lt;svg&gt;, etc.),
/// inline event handlers (on*), javascript:/vbscript:/data: URLs, and unsafe CSS expressions.
/// Zero external dependencies; defense-in-depth paired with JS DOM allowlist sanitizing on the client.
/// </summary>
public static class HtmlContentSanitizer
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "span", "p", "br", "hr",
        "h1", "h2", "h3", "h4", "h5", "h6",
        "b", "strong", "i", "em", "u", "s", "small", "sub", "sup", "mark", "kbd",
        "ul", "ol", "li", "dl", "dt", "dd",
        "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption",
        "code", "pre", "blockquote", "a", "img", "details", "summary", "label", "progress", "meter"
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "hr", "img"
    };

    private static readonly HashSet<string> AllowedAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "alt", "title", "colspan", "rowspan", "align", "class", "open", "value", "max", "min"
    };

    private static readonly Regex StripBlockTagsRx = new(
        @"<\s*(script|style|iframe|object|embed|applet|svg|math|form|input|button|select|textarea|noscript|template)\b[^>]*>.*?<\s*/\s*\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex StripCommentsRx = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex PreBlockRx = new(@"<\s*pre\b[^>]*>(?<body>.*?)<\s*/\s*pre\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex OuterCodeWrapRx = new(@"^\s*<\s*code\b[^>]*>(?<inner>.*?)<\s*/\s*code\s*>\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex TagRx = new(@"<\s*(/?)\s*([a-zA-Z][a-zA-Z0-9:-]*)([^>]*)>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AttrRx = new(
        @"([a-zA-Z_:][a-zA-Z0-9_.:-]*)\s*(?:=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+)))?",
        RegexOptions.Compiled);

    public static string Sanitize(string? rawHtml)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return string.Empty;
        var s = StripCommentsRx.Replace(rawHtml, "");
        s = StripBlockTagsRx.Replace(s, "");
        // Remove unclosed dangerous tags too (e.g. <script src=...> or <iframe ...>).
        s = Regex.Replace(s, @"<\s*/?\s*(script|style|iframe|object|embed|applet|svg|math|form|input|button|select|textarea|link|meta|base)\b[^>]*>", "", RegexOptions.IgnoreCase);

        // Escape raw '<' and '>' inside <pre> blocks (e.g. "if (n <= 1)" or "List<int>") so neither TagRx nor browsers swallow code!
        s = PreBlockRx.Replace(s, m =>
        {
            var body = m.Groups["body"].Value;
            var cm = OuterCodeWrapRx.Match(body);
            bool hasCode = cm.Success;
            var codeBody = hasCode ? cm.Groups["inner"].Value : body;
            var decoded = System.Net.WebUtility.HtmlDecode(codeBody);
            var escaped = decoded.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            return hasCode ? $"<pre><code>{escaped}</code></pre>" : $"<pre>{escaped}</pre>";
        });

        var cleaned = TagRx.Replace(s, m =>
        {
            bool isClose = m.Groups[1].Value == "/";
            var tag = m.Groups[2].Value.ToLowerInvariant();
            if (!AllowedTags.Contains(tag)) return string.Empty;

            if (isClose)
                return VoidTags.Contains(tag) ? string.Empty : $"</{tag}>";

            var attrsRaw = m.Groups[3].Value;
            var sb = new StringBuilder();
            sb.Append('<').Append(tag);
            bool hasHref = false;

            foreach (Match am in AttrRx.Matches(attrsRaw))
            {
                var name = am.Groups[1].Value.ToLowerInvariant();
                if (name.StartsWith("on", StringComparison.Ordinal)) continue;
                if (!AllowedAttrs.Contains(name)) continue;

                var val = am.Groups[2].Success ? am.Groups[2].Value
                        : am.Groups[3].Success ? am.Groups[3].Value
                        : am.Groups[4].Success ? am.Groups[4].Value
                        : string.Empty;

                if (name == "href")
                {
                    if (!IsSafeUrl(val, allowMailto: true)) continue;
                    hasHref = true;
                }
                else if (name == "src")
                {
                    if (tag != "img" || !IsSafeUrl(val, allowMailto: false)) continue;
                }
                else if (name == "class")
                {
                    // Allow simple alphanumeric/dash/space classes only (prevents CSS selector spoofing).
                    val = Regex.Replace(val, @"[^a-zA-Z0-9 _\-]", "").Trim();
                    if (val.Length == 0) continue;
                }
                else if (name == "align")
                {
                    val = val.Trim().ToLowerInvariant();
                    if (val is not ("left" or "right" or "center")) continue;
                }
                else if (name is "colspan" or "rowspan")
                {
                    if (!int.TryParse(val, out int span) || span < 1 || span > 20) continue;
                    val = span.ToString();
                }

                sb.Append(' ').Append(name).Append("=\"").Append(EncodeAttr(val)).Append('"');
            }

            if (tag == "a" && hasHref)
                sb.Append(" target=\"_blank\" rel=\"noopener noreferrer\"");

            sb.Append(VoidTags.Contains(tag) ? " />" : ">");
            return sb.ToString();
        });

        return cleaned.Trim();
    }

    public static bool LooksLikeHtml(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Regex.IsMatch(text, @"<\s*(?:p|div|table|ul|ol|h[1-6]|pre|code|strong|b|em|i|br|hr|a|blockquote|details)\b[^>]*>", RegexOptions.IgnoreCase);
    }

    private static bool IsSafeUrl(string? raw, bool allowMailto)
    {
        var t = (raw ?? "").Trim();
        if (t.Length == 0) return false;
        var decoded = System.Net.WebUtility.HtmlDecode(t);
        var compact = Regex.Replace(decoded, @"[\s\x00-\x1F]+", "").ToLowerInvariant();
        if (compact.StartsWith("http://", StringComparison.Ordinal) || compact.StartsWith("https://", StringComparison.Ordinal))
            return true;
        if (allowMailto && compact.StartsWith("mailto:", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static string EncodeAttr(string v) =>
        v.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}
