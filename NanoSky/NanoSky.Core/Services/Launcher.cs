using System.Diagnostics;
using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>Opening websites and apps by name ("open gmail", "open notepad"). Pure lookups are unit-testable.</summary>
public static class Launcher
{
    private static readonly Dictionary<string, string> Sites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gmail"] = "https://mail.google.com", ["google mail"] = "https://mail.google.com", ["google"] = "https://www.google.com",
        ["youtube"] = "https://www.youtube.com", ["outlook"] = "https://outlook.live.com/mail", ["google calendar"] = "https://calendar.google.com",
        ["calendar"] = "https://calendar.google.com", ["google drive"] = "https://drive.google.com", ["drive"] = "https://drive.google.com",
        ["google docs"] = "https://docs.google.com", ["docs"] = "https://docs.google.com", ["google sheets"] = "https://sheets.google.com",
        ["github"] = "https://github.com", ["maps"] = "https://maps.google.com", ["google maps"] = "https://maps.google.com",
        ["linkedin"] = "https://www.linkedin.com", ["twitter"] = "https://x.com", ["x"] = "https://x.com", ["facebook"] = "https://www.facebook.com",
        ["amazon"] = "https://www.amazon.com", ["netflix"] = "https://www.netflix.com", ["whatsapp web"] = "https://web.whatsapp.com",
        ["whatsapp"] = "https://web.whatsapp.com", ["chatgpt"] = "https://chatgpt.com", ["claude"] = "https://claude.ai",
        ["wikipedia"] = "https://www.wikipedia.org", ["reddit"] = "https://www.reddit.com", ["slack"] = "https://app.slack.com",
        ["teams"] = "https://teams.microsoft.com", ["zoom"] = "https://zoom.us", ["bing"] = "https://www.bing.com"
    };

    private static readonly Dictionary<string, string> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = "notepad.exe", ["notepad++"] = "notepad++", ["calculator"] = "calc.exe", ["calc"] = "calc.exe", ["paint"] = "mspaint.exe",
        ["file explorer"] = "explorer.exe", ["explorer"] = "explorer.exe", ["chrome"] = "chrome", ["google chrome"] = "chrome",
        ["edge"] = "msedge", ["microsoft edge"] = "msedge", ["firefox"] = "firefox", ["brave"] = "brave", ["browser"] = "https://www.google.com",
        ["web browser"] = "https://www.google.com", ["word"] = "winword", ["microsoft word"] = "winword", ["ms word"] = "winword",
        ["excel"] = "excel", ["microsoft excel"] = "excel", ["ms excel"] = "excel", ["powerpoint"] = "powerpnt",
        ["outlook"] = "outlook", ["outlook app"] = "outlook", ["onenote"] = "onenote",
        ["visual studio"] = "devenv", ["vs"] = "devenv", ["vs code"] = "code", ["vscode"] = "code", ["visual studio code"] = "code", ["code"] = "code",
        ["rider"] = "rider64", ["intellij"] = "idea64", ["pycharm"] = "pycharm64", ["webstorm"] = "webstorm64",
        ["sublime"] = "subl", ["cursor"] = "cursor",
        ["terminal"] = "wt", ["command prompt"] = "cmd", ["cmd"] = "cmd",
        ["task manager"] = "taskmgr", ["settings"] = "ms-settings:", ["snipping tool"] = "snippingtool", ["wordpad"] = "write.exe"
    };

    public static string? KnownSite(string name) => Sites.TryGetValue(Tidy(name), out var u) ? u : null;
    public static string? KnownApp(string name) => Apps.TryGetValue(Tidy(name), out var a) ? a : null;

    private static string Tidy(string s) => Regex.Replace((s ?? "").Trim().ToLowerInvariant(), @"^(?:the|my|a)\s+|\s+(?:website|site|app|application|page|please)$", "").Trim();

    /// <summary>Accepts http(s) URLs and bare domains; rejects anything else (file:, javascript:, plain words).</summary>
    public static string? NormalizeUrl(string? text)
    {
        var t = (text ?? string.Empty).Trim();
        if (t.Length == 0 || t.Any(char.IsWhiteSpace)) return null;
        if (!t.Contains("://"))
        {
            if (!Regex.IsMatch(t, @"^[a-z0-9][a-z0-9.\-]*\.[a-z]{2,}(?::\d+)?(?:[/?#].*)?$", RegexOptions.IgnoreCase)) return null;
            t = "https://" + t;
        }
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? u.AbsoluteUri : null;
    }

    public static bool OpenUrl(string? text)
    {
        var url = NormalizeUrl(text) ?? KnownSite(text ?? "");
        if (url is null) return false;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return true; }
        catch { return false; }
    }

    public static bool OpenKnownApp(string? name)
    {
        var exe = KnownApp(name ?? "");
        if (exe is null) return false;
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); return true; }
        catch { return false; }
    }
}

/// <summary>Spoken/typed "stop" detection: short phrases built around stop/cancel/abort/halt/never mind.</summary>
public static class VoiceCommands
{
    private static readonly Regex StopRx = new(
        @"^\W*(?:(?:ok(?:ay)?|please|hey|wait|no)\W+)*(?:stop|cancel|abort|halt|enough|quit|never\s?mind)\b(?:\W+\w+){0,3}\W*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PauseRx = new(
        @"^\W*(?:(?:ok(?:ay)?|please|hey)\W+)*(?:pause|hold\s+on|wait\s+a\s+second)(?:\W+(?:nano|nanosky))?\W*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResumeRx = new(
        @"^\W*(?:(?:ok(?:ay)?|please|hey)\W+)*(?:resume|continue|go\s+ahead)(?:\W+(?:nano|nanosky))?\W*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool EndsWithStop(string? heard)
    {
        if (string.IsNullOrWhiteSpace(heard)) return false;
        var words = heard.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int k = 1; k <= Math.Min(3, words.Length); k++)
            if (IsStop(string.Join(' ', words[^k..]))) return true;
        return false;
    }

    public static bool IsStop(string? text) => !string.IsNullOrWhiteSpace(text) && StopRx.IsMatch(text.Trim());
    public static bool IsPause(string? text) => !string.IsNullOrWhiteSpace(text) && PauseRx.IsMatch(text.Trim());
    public static bool IsResume(string? text) => !string.IsNullOrWhiteSpace(text) && ResumeRx.IsMatch(text.Trim());
}

/// <summary>Drops junk/hallucinations speech-to-text produces for silence/noise ("thank you", "[silence]", "(music)", "thanks for watching").</summary>
public static class TranscriptFilter
{
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "thank you", "thanks", "thanks for watching", "thanks for listening", "thank you for watching",
        "you", "music", "silence", "bye", "goodbye", "see you", "um", "uh", "hmm", "hm", "ah", "oh",
        "no speech", "nospeech", "silent", "subtitles by the amaraorg community", "please subscribe",
        "like and subscribe", "applause", "laughter", "cough"
    };

    public static string Clean(string? raw)
    {
        var cleaned = (raw ?? string.Empty).Trim();
        if (cleaned.Length < 2) return string.Empty;
        if ((cleaned.StartsWith('[') && cleaned.EndsWith(']')) || (cleaned.StartsWith('(') && cleaned.EndsWith(')'))) return string.Empty;
        cleaned = cleaned.Trim('"', '\'', '.', ' ', '…');
        var core = Regex.Replace(cleaned, @"[^\p{L}\p{N} ]", "").Trim();
        return core.Length < 2 || Noise.Contains(core) ? string.Empty : cleaned;
    }
}
