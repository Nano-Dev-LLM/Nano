using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Parses taskbar / multi-window restore commands such as:
/// "restore first from the right", "restore first visual studio from the right",
/// "restore 2nd from the left", "bring back the last chrome window".
/// Handles common typos such as "resotre" and "visual stutio".
/// </summary>
public static class TaskbarCommandParser
{
    private static readonly Regex VerbRx = new(
        @"\b(?:restore|resotre|reopen|bring\s+back|unminimize|unminimise|maximize|maximise|focus|activate|switch\s+to|show|open)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FromSideRx = new(
        @"\bfrom\s+(?:the\s+)?(?<side>right|left)(?:\s+(?:side|end))?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SideOrdinalRx = new(
        @"\b(?<ord>first|1st|one|second|2nd|two|third|3rd|three|fourth|4th|four|fifth|5th|five|sixth|6th|six|last|rightmost|leftmost)\b(?:\s+(?:solution|window|instance|item|thumbnail|preview|one|app))?(?:\s+from\s+(?:the\s+)?(?:right|left)(?:\s+(?:side|end))?)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitTabRx = new(@"\btabs?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly (string Pattern, string Canonical)[] AppAliases =
    [
        (@"\b(?:visual\s*stu[dt]io\s*code|vs\s*code|vscode)\b", "code"),
        (@"\b(?:visual\s*stu[dt]io|visul\s*studio|visual\s*stud[io]+|devenv)\b", "visual studio"),
        (@"\bcursor\b", "cursor"),
        (@"\bwindsurf\b", "windsurf"),
        (@"\brider\b", "rider"),
        (@"\bintellij(?:\s+idea)?\b", "intellij"),
        (@"\bpycharm\b", "pycharm"),
        (@"\bwebstorm\b", "webstorm"),
        (@"\bclion\b", "clion"),
        (@"\bsublime(?:\s+text)?\b", "sublime"),
        (@"\beclipse\b", "eclipse"),
        (@"\b(?:google\s+chrome|chrome|chromium)\b", "chrome"),
        (@"\b(?:microsoft\s+edge|msedge|edge)\b", "edge"),
        (@"\b(?:mozilla\s+firefox|firefox)\b", "firefox"),
        (@"\bbrave(?:\s+browser)?\b", "brave"),
        (@"\bnotepad\+\+\b", "notepad++"),
        (@"\bnotepad\b", "notepad"),
        (@"\bwordpad\b", "wordpad"),
        (@"\bexcel\b", "excel"),
        (@"\bpowerpoint\b", "powerpoint"),
        (@"\bword\b", "word"),
        (@"\boutlook\b", "outlook"),
        (@"\bterminal|powershell|wt\b", "terminal"),
        (@"\bexplorer|file\s+explorer\b", "explorer")
    ];

    public static bool TryParseRestoreFromTaskbar(string? prompt, out TaskbarRestoreRequest? request)
    {
        request = null;
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0 || ExplicitTabRx.IsMatch(text)) return false;
        if (!VerbRx.IsMatch(text)) return false;

        var sideMatch = FromSideRx.Match(text);
        bool hasFromSide = sideMatch.Success;
        bool isPositionalKeyword = Regex.IsMatch(text, @"\b(rightmost|leftmost)\b", RegexOptions.IgnoreCase);
        bool mentionsWindowOrTaskbar = Regex.IsMatch(text, @"\b(taskbar|solution|window|instance|thumbnail|preview|pinned)\b", RegexOptions.IgnoreCase);

        // Require explicit side ("from the right/left"), rightmost/leftmost, OR ordinal + window/taskbar/solution wording
        if (!hasFromSide && !isPositionalKeyword && !mentionsWindowOrTaskbar)
            return false;

        var ordMatch = SideOrdinalRx.Match(text);
        if (!ordMatch.Success && !hasFromSide && !isPositionalKeyword)
            return false;

        bool fromRight = false;
        if (hasFromSide)
            fromRight = sideMatch.Groups["side"].Value.Equals("right", StringComparison.OrdinalIgnoreCase);
        else if (Regex.IsMatch(text, @"\b(rightmost|last)\b", RegexOptions.IgnoreCase))
            fromRight = true;

        int ordinal = 1;
        if (ordMatch.Success)
        {
            var rawOrd = ordMatch.Groups["ord"].Value.ToLowerInvariant();
            ordinal = rawOrd switch
            {
                "first" or "1st" or "one" or "last" or "rightmost" or "leftmost" => 1,
                "second" or "2nd" or "two" => 2,
                "third" or "3rd" or "three" => 3,
                "fourth" or "4th" or "four" => 4,
                "fifth" or "5th" or "five" => 5,
                "sixth" or "6th" or "six" => 6,
                _ => 1
            };
        }

        var appQuery = DetectAppQuery(text);
        // Do not hijack plain "open chrome" or "focus notepad" when there is no side/ordinal/multi-window clue
        if (appQuery is not null && !hasFromSide && !isPositionalKeyword && !ordMatch.Success)
            return false;

        request = new TaskbarRestoreRequest(appQuery, Math.Clamp(ordinal, 1, 10), fromRight);
        return true;
    }

    public static string? DetectAppQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var (pattern, canonical) in AppAliases)
        {
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
                return canonical;
        }
        return null;
    }
}
