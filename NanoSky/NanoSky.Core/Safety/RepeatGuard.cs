using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Stops accidental repeat loops ("clicks Compose forever", "closes every tab one by one")
/// while ALLOWING legitimate multi-item selections like selecting multiple Gmail email checkboxes
/// that share the same label ("Select") at different screen positions.
/// </summary>
public sealed class RepeatGuard
{
    public const string Prefix = "You already ";

    private static readonly Regex AdvanceLabel = new(
        @"^(?:next|continue|ok|okay|yes|no|back|skip|more|show more|load more|forward|previous|down|up|add|plus|minus|\+|-|increase|decrease)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Repeating row/list controls that share an identical accessible name across different items
    /// (e.g., Gmail email row checkboxes all named "Select", or stars all named "Not starred").
    /// These MUST include fine-grained spatial coordinates in their deduplication key!
    /// </summary>
    private static readonly Regex RepeatingRowLabel = new(
        @"^(?:select(?:\s+.*)?|checkbox|\(checkbox\)|check|uncheck|star|not\s+starred|starred|mark|mark\s+as\s+read|mark\s+as\s+unread|option|toggle|\(radio\)|expand|collapse|snooze|archive|important|not\s+important|more\s+options|open)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloseTabLabel = new(
        @"^(?:close|close\s+tab|close\s+this\s+tab|close\s+current\s+tab|close\s+button)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> NavigationKeys = new(StringComparer.OrdinalIgnoreCase)
        { "tab", "shift+tab", "down", "up", "left", "right", "pagedown", "pageup", "backspace", "space", "home", "end", "ctrl+9", "control+9", "cmd+9", "command+9", "ctrl+1", "control+1", "cmd+1", "command+1", "ctrl+tab", "ctrl+shift+tab" };

    private static readonly HashSet<string> SingleShotCloseKeys = new(StringComparer.OrdinalIgnoreCase)
        { "ctrl+w", "control+w", "ctrl+f4", "control+f4", "ctrl+shift+w", "control+shift+w", "alt+f4", "cmd+w", "command+w", "cmd+shift+w", "ctrl+q", "cmd+q", "alt+q" };

    private readonly List<string> _log = new();
    private readonly HashSet<string> _opened = new(StringComparer.OrdinalIgnoreCase);
    private bool _singleShotCloseMode = true;
    private bool _allowMultiClose;
    private int _closeActionCount;
    private int _maxCloseCount = 1;

    /// <summary>When true (default unless user asks to close all/N tabs), permits only ONE close-tab action across the entire task.</summary>
    public void SetSingleShotClose(bool enabled)
    {
        _singleShotCloseMode = enabled;
        if (enabled)
        {
            _allowMultiClose = false;
            _maxCloseCount = 1;
        }
    }

    /// <summary>Explicitly unlocks multi-tab closing ONLY when user asked for multiple/all tabs, capped at maxCloseCount.</summary>
    public void SetAllowMultiClose(bool allow, int maxCloseCount = 15)
    {
        _allowMultiClose = allow;
        if (allow)
        {
            _singleShotCloseMode = false;
            _maxCloseCount = Math.Clamp(maxCloseCount, 1, 20);
        }
        else
        {
            _singleShotCloseMode = true;
            _maxCloseCount = 1;
        }
    }

    public bool HasExecutedCloseAction => _closeActionCount > 0;
    public int ExecutedCloseCount => _closeActionCount;
    public int MaxCloseCount => _maxCloseCount;

    public void Reset()
    {
        _log.Clear();
        _opened.Clear();
        _singleShotCloseMode = true;
        _allowMultiClose = false;
        _closeActionCount = 0;
        _maxCloseCount = 1;
    }

    public static bool IsCloseTabStep(ScreenStep s)
    {
        var a = ActionNames.Normalize(s.Action);
        if (a == "key" && BrowserCommandParser.IsCloseTabShortcut(s.Text)) return true;
        if (a is "click" or "doubleclick")
        {
            var name = NormName(s.Label ?? s.Target);
            if (name.Length > 0 && CloseTabLabel.IsMatch(name)) return true;
        }
        return false;
    }

    public static string KeyOf(ScreenStep s)
    {
        var a = ActionNames.Normalize(s.Action);
        switch (a)
        {
            case "click":
            case "doubleclick":
            case "rightclick":
            {
                var name = NormName(s.Label ?? s.Target);
                // Multi-row controls sharing a generic label (e.g. Gmail's "Select" checkboxes): distinguish by fine 8px row grid!
                if (name.Length > 0 && (RepeatingRowLabel.IsMatch(name) || name.Contains("— row:", StringComparison.Ordinal)) && (s.X > 0 || s.Y > 0))
                    return $"{a}:{name}@{s.X / 8},{s.Y / 8}";
                return name.Length > 0 ? $"{a}:{name}" : $"{a}@{s.X / 8},{s.Y / 8}";
            }
            case "type": return $"type:{NormName(s.Label ?? s.Target)}:{(s.Text ?? string.Empty).Trim()}";
            case "key": return "key:" + Regex.Replace(s.Text ?? string.Empty, @"\s+", "").ToLowerInvariant();
            case "openurl": return "openurl:" + NormName(s.Text);
            case "openapp": return "openapp:" + NormName(s.Text);
            default: return a + ":" + NormName(s.Label ?? s.Target ?? s.Text);
        }
    }

    private static string NormName(string? s)
    {
        var t = Regex.Replace(s ?? string.Empty, @"[\u200E\u200F\u202A-\u202E\u2066-\u2069]", "");
        t = Regex.Replace(t, @"\s*\([^)]*\)\s*$", "");
        return Regex.Replace(t.Trim().ToLowerInvariant(), @"\s+", " ");
    }

    /// <summary>Null = fine to execute. Otherwise a refusal message to give back to the model.</summary>
    public string? Check(ScreenStep step)
    {
        var a = ActionNames.Normalize(step.Action);
        if (a is "highlight" or "box" or "arrow" or "wait" or "scroll" or "movepointer" or "annotate" or "message" or "showmessage") return null;

        var key = KeyOf(step);
        var label = NormName(step.Label ?? step.Target);
        bool clickish = a is "click" or "doubleclick" or "rightclick";

        // Prevent closing extra tabs beyond requested count (including alternating ctrl+w / cmd+w and tab Close clicks!)
        bool isCloseKey = a == "key" && SingleShotCloseKeys.Contains(Regex.Replace(step.Text ?? "", @"\s+", ""));
        bool isCloseClick = clickish && CloseTabLabel.IsMatch(label);
        if (isCloseKey || isCloseClick)
        {
            if (!_allowMultiClose && _closeActionCount >= 1)
                return $"{Prefix}closed the current tab. STOP immediately and mark the task done — do NOT close another tab.";
            if (_allowMultiClose && _closeActionCount >= _maxCloseCount)
                return $"{Prefix}closed {_closeActionCount} tab{(_closeActionCount == 1 ? "" : "s")}. STOP immediately and mark the task done — do NOT close another tab.";
            if (_allowMultiClose)
                return null;
        }

        if (clickish && AdvanceLabel.IsMatch(label)) return null;
        if (a == "key" && NavigationKeys.Contains(Regex.Replace(step.Text ?? "", @"\s+", ""))) return null;

        if (a == "openurl" && _opened.Contains(NormName(step.Text)))
            return $"{Prefix}opened {step.Text}. Do not open it again; use the page that is already open.";
        if (a == "openapp" && _log.Contains(key))
            return $"{Prefix}started {step.Text}. Do not start it again; use the window that is already open.";

        bool immediate = _log.Count > 0 && _log[^1] == key;
        int times = _log.Count(k => k == key);

        if (immediate || (clickish && times >= 2))
        {
            return a switch
            {
                "type" => $"{Prefix}typed that text there. Do not type it again; continue with the NEXT step of the task, or finish.",
                "key" => $"{Prefix}pressed {step.Text} and it took effect. Do not press it again; check the screen and continue, or finish.",
                _ => $"{Prefix}did “{(string.IsNullOrWhiteSpace(step.Label) ? step.Target : step.Label)}” and it worked. Do not repeat it: look at the current screen and controls and do the NEXT step of the task (or finish if everything is done)."
            };
        }
        return null;
    }

    public void Record(ScreenStep step)
    {
        var a = ActionNames.Normalize(step.Action);
        if (a is "highlight" or "box" or "arrow" or "wait" or "scroll" or "movepointer" or "annotate" or "message" or "showmessage") return;

        var label = NormName(step.Label ?? step.Target);
        bool isCloseKey = a == "key" && SingleShotCloseKeys.Contains(Regex.Replace(step.Text ?? "", @"\s+", ""));
        bool isCloseClick = a is "click" or "doubleclick" && CloseTabLabel.IsMatch(label);
        if (isCloseKey || isCloseClick)
            _closeActionCount++;

        _log.Add(KeyOf(step));
        if (a == "openurl") _opened.Add(NormName(step.Text));
        if (_log.Count > 60) _log.RemoveAt(0);
    }
}
