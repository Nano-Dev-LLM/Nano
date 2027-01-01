using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>"open gmail in the current chrome tab" -> target gmail, tab mode current, browser chrome.</summary>
public sealed record OpenRequest(string Target, string? TabMode, string? Browser);

public static class OpenRequestParser
{
    private static readonly Regex OpenRx = new(@"^\s*(?:please\s+)?(?:open|go\s+to|goto|launch|visit|navigate\s+to|load)\s+(?<what>.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SplitRx = new(@"\s+(?:in|on|using|with|via|inside)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CurrentRx = new(@"\b(?:current|this|same|existing|active)\b[\w\s]*\btab\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NewTabRx = new(@"\b(?:new|another|separate)\b[\w\s]*\btab\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NewWindowRx = new(@"\b(?:new|another)\b[\w\s]*\bwindow\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BrowserRx = new(@"\b(chrome|edge|firefox|brave|opera|vivaldi)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static OpenRequest? Parse(string? text)
    {
        var m = OpenRx.Match(text ?? string.Empty);
        if (!m.Success) return null;
        var what = m.Groups["what"].Value.Trim().TrimEnd('.', '!', '?');

        // look for "... in/on <something about tabs/windows/browsers>" at the first place the remainder talks about those
        foreach (Match sp in SplitRx.Matches(what))
        {
            var rest = what[(sp.Index + sp.Length)..];
            string? tab = CurrentRx.IsMatch(rest) ? "current" : NewWindowRx.IsMatch(rest) ? "window" : NewTabRx.IsMatch(rest) ? "new" : null;
            var b = BrowserRx.Match(rest);
            if (tab is null && !b.Success && !Regex.IsMatch(rest, @"\b(?:tab|window|browser)\b", RegexOptions.IgnoreCase)) continue;
            var target = what[..sp.Index].Trim();
            return target.Length == 0 ? null : new OpenRequest(target, tab, b.Success ? b.Value.ToLowerInvariant() : null);
        }
        return what.Length == 0 ? null : new OpenRequest(what, null, null);
    }
}

/// <summary>Maps Windows process names to a browser family. Other Chromium-based apps (VS Code, Teams, Slack...) are NOT browsers.</summary>
public static class BrowserNames
{
    public static string? FromProcess(string? processName) => (processName ?? string.Empty).ToLowerInvariant() switch
    {
        "chrome" => "chrome",
        "msedge" => "edge",
        "firefox" => "firefox",
        "brave" => "brave",
        "opera" or "opera_gx" => "opera",
        "vivaldi" => "vivaldi",
        _ => null
    };

    public static string? ExeFor(string? browser) => (browser ?? string.Empty).ToLowerInvariant() switch
    {
        "chrome" => "chrome", "edge" => "msedge", "firefox" => "firefox", "brave" => "brave", "opera" => "opera", "vivaldi" => "vivaldi",
        _ => null
    };
}
