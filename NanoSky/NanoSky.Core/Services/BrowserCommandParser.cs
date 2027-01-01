using System.Text.RegularExpressions;

namespace NanoSky.Services;

public enum BrowserTabActionKind
{
    CloseCurrentTab,
    NewTab,
    ReopenTab,
    NextTab,
    PreviousTab,
    ReloadTab,
    Back,
    Forward
}

public sealed record BrowserTabAction(BrowserTabActionKind Kind, string? Browser = null);

public sealed record MultiTabCloseRequest(int Count, bool FromEnd, bool FromStart, string? Browser = null);

public sealed record PageFindRequest(string SearchPhrase, string? SiteHint, bool IsReviewsLookup, string[] FallbackPhrases);

/// <summary>
/// Pure parser for deterministic single-shot browser tab actions, counted multi-tab closes
/// ("close last 3 tabs in chrome"), and long-page section lookups (e.g. Amazon product reviews).
/// </summary>
public static class BrowserCommandParser
{
    private static readonly Regex MultiClauseRx = new(@"\b(?:and|then|after|also|while)\b|[,;]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiTabRx = new(
        @"\b(?:all|every|other|duplicate|[2-9]|\d{2,}|two|three|four|five|six|seven|eight|nine|ten|multiple|several|remaining)\s+(?:(?:last|first|rightmost|leftmost|open|google|microsoft|chrome|edge|firefox|brave|opera|vivaldi|safari|browser)\s+)*tabs?\b|\b(?:last|first|rightmost|leftmost)\s+(?:[2-9]|\d{2,}|two|three|four|five|six|seven|eight|nine|ten)\s+(?:(?:google|microsoft|chrome|edge|firefox|brave|opera|vivaldi|safari|browser)\s+)*tabs?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ExplicitCountRx = new(
        @"(?:\b(?:last|first|rightmost|leftmost)\s+)?\b(?<n>\d+|one|two|three|four|five|six|seven|eight|nine|ten)\s+(?:(?:last|first|rightmost|leftmost|open|google|microsoft|chrome|edge|firefox|brave|opera|vivaldi|safari|browser)\s+)*tabs?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BrowserRx = new(@"\b(google\s+chrome|microsoft\s+edge|brave\s+browser|chrome|chromium|edge|firefox|brave|opera|vivaldi|safari)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloseCurrentTabRx = new(
        @"^\s*(?:please\s+)?(?:(?:can|could|would)\s+you\s+)?(?:close|shut|exit|dismiss)\s+(?:(?:the|this|that|my|a|one|1|only)\s+)?(?:(?:current|active|open|front|focused|google|microsoft|chrome|chromium|edge|firefox|brave|opera|vivaldi|safari|browser|gmail|youtube|amazon|github|reddit|outlook|slack)\s+)*tab(?:\s+(?:in|on|from)\s+(?:the\s+|my\s+)?(?:google\s+chrome|microsoft\s+edge|brave\s+browser|chrome|chromium|edge|firefox|brave|opera|vivaldi|safari|browser))?(?:\s+(?:please|only|now))*\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloseMultiTabRx = new(
        @"^\s*(?:please\s+)?(?:(?:can|could|would)\s+you\s+)?(?:close|shut|exit|dismiss)\s+(?:(?:the|my)\s+)?(?:(?<end>last|rightmost|final|end)|(?<start>first|leftmost))?\s*(?<count>\d+|one|two|three|four|five|six|seven|eight|nine|ten)?\s*(?:(?:last|rightmost|first|leftmost|open)\s+)*(?:(?<b1>google\s+chrome|microsoft\s+edge|brave\s+browser|chrome|chromium|edge|firefox|brave|opera|vivaldi|safari|browser)\s+)?tabs?(?:\s+(?:in|on|of|from)\s+(?:the\s+|my\s+)?(?:(?<b2>google\s+chrome|microsoft\s+edge|brave\s+browser|chrome|chromium|edge|firefox|brave|opera|vivaldi|safari)\s*(?:browser|window)?|browser))?(?:\s+(?:please|only|now))*\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SingleTabCloseGoalRx = new(
        @"\b(?:close|shut|exit|dismiss)\s+(?:(?:the|this|that|my|a|one|1|only|current|active|open|front|focused|google|microsoft|chrome|chromium|edge|firefox|brave|opera|vivaldi|safari|browser|gmail|youtube|amazon|github|reddit|outlook|slack)\s+)*tab\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitWindowOrAppCloseRx = new(
        @"\b(?:window|browser|app|application|program|exit|quit)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string? NormalizeBrowserName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var b = Regex.Replace(raw.Trim().ToLowerInvariant(), @"\s+", " ");
        return b switch
        {
            "browser" => null,
            "google chrome" or "chrome" or "chromium" => "chrome",
            "microsoft edge" or "edge" => "edge",
            "brave browser" or "brave" => "brave",
            _ => b
        };
    }

    /// <summary>True ONLY when the user explicitly requests closing multiple/all tabs (e.g. "close all tabs", "close last 3 tabs").</summary>
    public static bool IsExplicitMultiTabGoal(string? goal)
    {
        var text = (goal ?? string.Empty).Trim();
        return text.Length > 0 && MultiTabRx.IsMatch(text);
    }

    /// <summary>Extracts an explicit numeric close-tab count (1..20) anywhere in a command or goal.</summary>
    public static bool TryGetExplicitCloseTabCount(string? goal, out int count)
    {
        count = 1;
        var text = (goal ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        if (TryParseMultiTabClose(text, out var multi) && multi is not null)
        {
            count = multi.Count;
            return true;
        }
        var m = ExplicitCountRx.Match(text);
        if (m.Success && TryParseCountWord(m.Groups["n"].Value, out var n) && n >= 1)
        {
            count = Math.Clamp(n, 1, 20);
            return true;
        }
        return false;
    }

    /// <summary>Returns the target tab-close count for explicit goals (e.g. "close last 3 tabs" -> 3; unbounded "all" -> 15; single -> 1).</summary>
    public static int GetRequestedCloseTabCount(string? goal)
    {
        if (TryGetExplicitCloseTabCount(goal, out var count)) return count;
        var text = (goal ?? string.Empty).Trim();
        return IsExplicitMultiTabGoal(text) ? 15 : 1;
    }

    /// <summary>Parses explicit multi-tab / last-N-tab closes (e.g. "close last 3 tabs in chrome", "close the last three chrome tabs").</summary>
    public static bool TryParseMultiTabClose(string? prompt, out MultiTabCloseRequest? request)
    {
        request = null;
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0 || MultiClauseRx.IsMatch(text)) return false;

        var m = CloseMultiTabRx.Match(text);
        if (!m.Success) return false;

        bool fromEnd = m.Groups["end"].Success;
        bool fromStart = !fromEnd && m.Groups["start"].Success;
        if (!fromEnd && !fromStart)
        {
            var lo = text.ToLowerInvariant();
            fromEnd = Regex.IsMatch(lo, @"\b(?:last|rightmost)\b");
            fromStart = !fromEnd && Regex.IsMatch(lo, @"\b(?:first|leftmost)\b");
        }
        bool hasCount = m.Groups["count"].Success && m.Groups["count"].Length > 0;
        if (!fromEnd && !fromStart && !hasCount) return false;

        int count = 1;
        if (hasCount)
        {
            if (!TryParseCountWord(m.Groups["count"].Value, out count) || count < 1 || count > 20)
                return false;
        }
        // Single unqualified current tab is handled by TryParseTabAction; only take Count >= 2 or positional last/first here
        if (!fromEnd && !fromStart && count < 2) return false;

        var browser = NormalizeBrowserName(m.Groups["b2"].Success ? m.Groups["b2"].Value : m.Groups["b1"].Value);
        if (browser is null)
        {
            var bm = BrowserRx.Match(text);
            if (bm.Success) browser = NormalizeBrowserName(bm.Value);
        }

        request = new MultiTabCloseRequest(count, fromEnd, fromStart, browser);
        return true;
    }

    private static bool TryParseCountWord(string raw, out int value)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        value = s switch
        {
            "one" => 1,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            "six" => 6,
            "seven" => 7,
            "eight" => 8,
            "nine" => 9,
            "ten" => 10,
            _ => 0
        };
        if (value > 0) return true;
        return int.TryParse(s, out value);
    }

    private static readonly Regex NewTabRx = new(
        @"^\s*(?:please\s+)?(?:open\s+)?(?:a\s+)?new\s+tab(?:\s+(?:in|on)\s+(chrome|edge|firefox|brave|opera|vivaldi))?\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReopenTabRx = new(
        @"^\s*(?:please\s+)?(?:reopen|restore|undo\s+close)\s+(?:the\s+)?(?:last\s+|closed\s+)?tab\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NextTabRx = new(
        @"^\s*(?:please\s+)?(?:switch\s+to\s+|go\s+to\s+)?(?:the\s+)?next\s+tab\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PrevTabRx = new(
        @"^\s*(?:please\s+)?(?:switch\s+to\s+|go\s+to\s+)?(?:the\s+)?(?:previous|prev|last)\s+tab\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReloadRx = new(
        @"^\s*(?:please\s+)?(?:reload|refresh)\s+(?:the\s+|this\s+)?(?:page|tab|browser|chrome|edge|firefox)\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BackRx = new(
        @"^\s*(?:please\s+)?(?:go|navigate)\s+back(?:\s+(?:a\s+page|in\s+browser|in\s+chrome))?\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ForwardRx = new(
        @"^\s*(?:please\s+)?(?:go|navigate)\s+forward(?:\s+(?:a\s+page|in\s+browser|in\s+chrome))?\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReviewsFindRx = new(
        @"^\s*(?:please\s+)?(?:(?:can|could|would)\s+you\s+)?(?:find|show|locate|go\s+to|jump\s+to|scroll\s+to|take\s+me\s+to|read|see|check|where\s+(?:are|is))\s+(?:me\s+)?(?:the\s+)?(?:customer\s+)?reviews?(?:\s+(?:on|in|for|of)\s+(?<where>.+?))?\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitPageFindRx = new(
        @"^\s*(?:please\s+)?(?:find|search\s+(?:the\s+|this\s+)?(?:page|tab)\s+for|ctrl\+f)\s+(?:the\s+)?[""']?(?<phrase>.+?)[""']?(?:\s+(?:on|in)\s+(?:this|the|current|active)?\s*(?<where>(?:product\s+)?page|tab|website|site|chrome|edge|firefox|brave|browser|amazon(?:\.com)?))?\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitSiteHintRx = new(
        @"\b(amazon|youtube|reddit|github|wikipedia|walmart|ebay|bestbuy|target)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParseTabAction(string? prompt, out BrowserTabAction? action)
    {
        action = null;
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0 || MultiClauseRx.IsMatch(text) || MultiTabRx.IsMatch(text))
            return false;

        var bm = BrowserRx.Match(text);
        var browser = bm.Success ? NormalizeBrowserName(bm.Value) : null;

        if (CloseCurrentTabRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.CloseCurrentTab, browser); return true; }
        if (NewTabRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.NewTab, browser); return true; }
        if (ReopenTabRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.ReopenTab, browser); return true; }
        if (NextTabRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.NextTab, browser); return true; }
        if (PrevTabRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.PreviousTab, browser); return true; }
        if (ReloadRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.ReloadTab, browser); return true; }
        if (BackRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.Back, browser); return true; }
        if (ForwardRx.IsMatch(text)) { action = new BrowserTabAction(BrowserTabActionKind.Forward, browser); return true; }
        return false;
    }

    /// <summary>True when the overall goal asks to close only ONE/current tab (never "close all tabs").</summary>
    public static bool IsSingleTabCloseGoal(string? goal)
    {
        var text = (goal ?? string.Empty).Trim();
        if (text.Length == 0 || MultiTabRx.IsMatch(text)) return false;
        return SingleTabCloseGoalRx.IsMatch(text);
    }

    /// <summary>Parses browser find-in-page requests (including "find the reviews on amazon.com product page").</summary>
    public static bool TryParsePageFind(string? prompt, out PageFindRequest? request)
    {
        request = null;
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0 || MultiClauseRx.IsMatch(text)) return false;

        // Do not hijack taskbar / Start menu commands
        if (Regex.IsMatch(text, @"\b(taskbar|task\s+bar|start\s+button|start\s+menu|desktop|notepad|calculator)\b", RegexOptions.IgnoreCase))
            return false;

        var rm = ReviewsFindRx.Match(text);
        if (rm.Success)
        {
            var where = rm.Groups["where"].Value.Trim();
            var siteMatch = ExplicitSiteHintRx.Match(where);
            var siteHint = siteMatch.Success ? siteMatch.Value.ToLowerInvariant() : null;
            request = new PageFindRequest(
                SearchPhrase: "Customer reviews",
                SiteHint: siteHint,
                IsReviewsLookup: true,
                FallbackPhrases: ["Top reviews", "ratings", "Reviews"]);
            return true;
        }

        // Only match generic "find <phrase>" when it explicitly mentions page/tab/browser/ctrl+f/search page
        if (!Regex.IsMatch(text, @"\b(page|tab|website|site|chrome|edge|firefox|brave|browser|ctrl\+f|search\s+(?:the\s+|this\s+)?page)\b", RegexOptions.IgnoreCase))
            return false;

        var fm = ExplicitPageFindRx.Match(text);
        if (!fm.Success) return false;
        var phrase = fm.Groups["phrase"].Value.Trim();
        // Strip trailing "on amazon.com product page" if greedy capture caught it
        phrase = Regex.Replace(phrase, @"\s+(?:on|in)\s+(?:this|the|current|active)?\s*(?:[\w.-]+\s+)?(?:product\s+)?(?:page|tab|website|site|chrome|edge|firefox|brave|browser)\s*$", "", RegexOptions.IgnoreCase).Trim();
        if (phrase.Length < 2 || phrase.Length > 80) return false;

        var siteM = ExplicitSiteHintRx.Match(text);
        request = new PageFindRequest(
            SearchPhrase: phrase,
            SiteHint: siteM.Success ? siteM.Value.ToLowerInvariant() : null,
            IsReviewsLookup: Regex.IsMatch(phrase, @"\breviews?\b", RegexOptions.IgnoreCase),
            FallbackPhrases: Array.Empty<string>());
        return true;
    }

    public static bool IsCloseTabShortcut(string? keyCombo)
    {
        if (string.IsNullOrWhiteSpace(keyCombo)) return false;
        var norm = Regex.Replace(keyCombo, @"\s+", "").ToLowerInvariant();
        return norm is "ctrl+w" or "control+w" or "ctrl+f4" or "control+f4" or "cmd+w" or "command+w";
    }

    public static bool IsWholeWindowCloseShortcut(string? keyCombo)
    {
        if (string.IsNullOrWhiteSpace(keyCombo)) return false;
        var norm = Regex.Replace(keyCombo, @"\s+", "").ToLowerInvariant();
        return norm is "alt+f4" or "ctrl+shift+w" or "control+shift+w" or "cmd+shift+w" or "command+shift+w"
            or "ctrl+q" or "control+q" or "cmd+q" or "command+q" or "super+q" or "alt+q";
    }

    /// <summary>True when the user asked to close tab(s) and did NOT ask to close a window or exit the browser/app.</summary>
    public static bool IsTabOnlyCloseGoal(string? goal)
    {
        var text = (goal ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        bool mentionsTab = Regex.IsMatch(text, @"\btabs?\b", RegexOptions.IgnoreCase) &&
                           Regex.IsMatch(text, @"\b(?:close|shut|exit|dismiss)\b", RegexOptions.IgnoreCase);
        if (!mentionsTab) return false;
        if (Regex.IsMatch(text, @"\b(?:close|shut|exit|quit)\s+(?:the\s+|this\s+|all\s+)?(?:chrome|edge|firefox|brave|browser)?\s*window\b", RegexOptions.IgnoreCase))
            return false;
        if (ExplicitWindowOrAppCloseRx.IsMatch(text) && Regex.IsMatch(text, @"\b(window|quit|exit\s+(?:chrome|edge|firefox|brave|browser))\b", RegexOptions.IgnoreCase))
            return false;
        return true;
    }

    /// <summary>Blocks closing the whole browser window when the user only asked to close a tab.</summary>
    public static bool IsWindowCloseBlockedForTabGoal(string? goal, NanoSky.Models.ScreenStep step, int screenRightX = 1920, int screenTopY = 0)
    {
        if (!IsTabOnlyCloseGoal(goal)) return false;
        var act = ActionNames.Normalize(step.Action);
        if (act == "key" && IsWholeWindowCloseShortcut(step.Text)) return true;
        if (act is "click" or "doubleclick")
        {
            var label = (step.Label ?? step.Target ?? string.Empty).Trim().ToLowerInvariant();
            if (label is "close window" or "exit" or "quit") return true;
            // Chrome/Edge/Firefox window titlebar close button is named simply "Close" at the far top-right corner!
            bool isGenericClose = label is "close" or "close button";
            bool atTopRightCorner = step.X > 0 && screenRightX > 200 && step.X >= screenRightX - 95 && step.Y <= screenTopY + 70;
            if (isGenericClose && atTopRightCorner) return true;
        }
        return false;
    }

    private static readonly Regex WebSearchRx = new(
        @"^\s*(?:please\s+)?(?:(?:can|could|would)\s+you\s+)?(?:(?:open\s+(?:the\s+|a\s+)?(?:browser|chrome|edge|firefox|brave)\s+and\s+)?(?:search(?:\s+(?:the\s+web|online|google|bing))?\s+(?:for)?|google|look\s+up|browse\s+for|shop\s+for))\s+(?<q>.+?)(?:\s+(?:in|on)\s+(?:the\s+)?(?<b2>chrome|edge|firefox|brave|browser))?\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Parses web search requests such as "search for deals" or "open browser and search for deals".</summary>
    public static bool TryParseWebSearch(string? prompt, out string? query, out string? browser)
    {
        query = null;
        browser = null;
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        // Do not hijack in-page find requests ("search this page for reviews") or multi-clause commands.
        if (Regex.IsMatch(text, @"\b(?:this|the|current|active)\s+(?:page|tab|document|file|window)\b", RegexOptions.IgnoreCase))
            return false;
        var m = WebSearchRx.Match(text);
        if (!m.Success) return false;
        var q = m.Groups["q"].Value.Trim().Trim('"', '\'');
        if (q.Length < 2) return false;
        // Skip "google drive", "google docs", "google chrome", etc.
        if (Regex.IsMatch(text, @"^\s*(?:please\s+)?google\s+(?:drive|docs|sheets|maps|calendar|chrome|mail|meet)\b", RegexOptions.IgnoreCase))
            return false;
        query = q;
        browser = m.Groups["b2"].Success ? NormalizeBrowserName(m.Groups["b2"].Value) : null;
        return true;
    }

    public static string BuildSearchUrl(string query) =>
        "https://www.google.com/search?q=" + Uri.EscapeDataString((query ?? string.Empty).Trim());

    private static readonly Regex UpdateRecipientGoalRx = new(
        @"\b(?:delete|remove|replace|change|update|edit|swap|clear)\b.{0,40}\b(?:recipient|recipients|to\s+field|cc\s+field|bcc\s+field|email\s+address|existing\s+email|this\s+email|this\s+draft)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ExplicitNewComposeGoalRx = new(
        @"\b(?:compose\s+(?:a\s+)?new|start\s+(?:a\s+)?new\s+(?:email|mail|message|draft)|write\s+(?:a\s+)?new\s+(?:email|mail|message)|create\s+(?:a\s+)?new\s+(?:email|mail|message|draft)|open\s+(?:a\s+)?new\s+(?:email|mail|compose))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NewComposeBtnRx = new(
        @"^(?:compose|new\s+(?:email|mail|message)|write\s+email)(?:\b|\s*\()",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Blocks clicking 'Compose' / 'New email' when the user asked to delete/replace a recipient in an existing draft.</summary>
    public static bool IsNewComposeBlockedForUpdateGoal(string? goal, NanoSky.Models.ScreenStep step)
    {
        var text = (goal ?? string.Empty).Trim();
        if (text.Length == 0 || !UpdateRecipientGoalRx.IsMatch(text) || ExplicitNewComposeGoalRx.IsMatch(text))
            return false;
        var act = ActionNames.Normalize(step.Action);
        if (act is not ("click" or "doubleclick")) return false;
        var label = (step.Label ?? step.Target ?? string.Empty).Trim();
        return label.Length > 0 && NewComposeBtnRx.IsMatch(label);
    }
}

public sealed record AppCloseRequest(string Target, bool SingleWindow, bool IsSelfTarget);

/// <summary>
/// Parses "close chrome window", "close the notepad app", "exit firefox", etc. into normalized
/// process targets while strictly preventing NanoSky from ever targeting or closing itself.
/// </summary>
public static class AppCommandParser
{
    private static readonly Regex MultiClauseRx = new(@"\b(?:and|then|after|also|while)\b|[,;]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CloseVerbRx = new(
        @"^\s*(?:please\s+)?(?:(?:can|could|would)\s+you\s+)?(?:close|exit|quit|shut\s*down)\s+(?<rest>.+?)\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CloseShortcutRx = new(
        @"^(?:alt\+f4|ctrl\+f4|control\+f4|ctrl\+w|control\+w|ctrl\+shift\+w|control\+shift\+w|ctrl\+q|control\+q|cmd\+w|command\+w|cmd\+q|command\+q|cmd\+shift\+w|super\+q|alt\+q)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParseCloseApp(string? prompt, out AppCloseRequest? request)
    {
        request = null;
        var raw = (prompt ?? string.Empty).Trim();
        if (raw.Length == 0 || MultiClauseRx.IsMatch(raw)) return false;
        if (Regex.IsMatch(raw, @"\btabs?\b", RegexOptions.IgnoreCase)) return false;

        var m = CloseVerbRx.Match(raw);
        if (!m.Success) return false;

        var rest = m.Groups["rest"].Value.Trim();
        bool singleWindow = Regex.IsMatch(rest, @"\bwindow\b", RegexOptions.IgnoreCase) &&
                            !Regex.IsMatch(rest, @"\b(all|every|windows)\b", RegexOptions.IgnoreCase);

        // Strip filler words so "the chrome window" -> "chrome" and "google chrome app" -> "chrome"
        var clean = Regex.Replace(rest.ToLowerInvariant(),
            @"\b(?:the|this|that|my|current|active|front|focused|open|all|every|window|windows|app|application|program|browser|please)\b",
            " ");
        clean = Regex.Replace(clean, @"\s+", " ").Trim();

        if (clean == "nano" ||
            clean.Contains("nanosky", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("nano sky", StringComparison.OrdinalIgnoreCase) ||
            clean is "yourself" or "self" or "assistant")
        {
            request = new AppCloseRequest("nano", singleWindow, IsSelfTarget: true);
            return true;
        }

        // Canonical app aliases across Windows / macOS / Linux
        var canonical = clean switch
        {
            "" => "",
            "google chrome" or "chrome" or "chromium" => "chrome",
            "microsoft edge" or "edge" => "msedge",
            "mozilla firefox" or "firefox" => "firefox",
            "brave" or "brave browser" => "brave",
            "notepad" or "text editor" or "editor" => "notepad",
            "calculator" or "calc" => "CalculatorApp",
            "file explorer" or "explorer" => "explorer",
            "task manager" => "taskmgr",
            _ => clean
        };

        request = new AppCloseRequest(canonical, singleWindow, IsSelfTarget: false);
        return true;
    }

    public static bool IsSelfProcessOrTitle(string? processName, string? windowTitle, int pid, int selfPid)
    {
        if (pid > 0 && pid == selfPid) return true;
        if (!string.IsNullOrWhiteSpace(processName) && processName.Contains("nanosky", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(windowTitle) &&
            (windowTitle.Equals("NanoSky", StringComparison.OrdinalIgnoreCase) ||
             windowTitle.StartsWith("NanoSky ", StringComparison.OrdinalIgnoreCase) ||
             windowTitle.Contains("NanoSky —", StringComparison.OrdinalIgnoreCase) ||
             windowTitle.Equals("Nano", StringComparison.OrdinalIgnoreCase) ||
             windowTitle.StartsWith("Nano ", StringComparison.OrdinalIgnoreCase) ||
             windowTitle.Contains("Nano —", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public static bool IsWindowCloseShortcut(string? keyCombo)
    {
        if (string.IsNullOrWhiteSpace(keyCombo)) return false;
        var norm = Regex.Replace(keyCombo, @"\s+", "").ToLowerInvariant();
        return CloseShortcutRx.IsMatch(norm);
    }
}

