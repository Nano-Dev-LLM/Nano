using System.Text;
using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Normalizes and formats single-line or escaped code snippets (especially C#, JS/TS, Java, Go, Rust)
/// into cleanly indented multi-line source code before clipboard pasting into editors such as Visual Studio.
/// </summary>
public static class CodeFormatter
{
    private static readonly Regex InsertAtLineRx = new(
        @"^\s*(?:please\s+)?(?:add|insert|put|write|paste)\s+(?:this\s+|the\s+|following\s+)?code\s+(?:at|on|to)\s+line\s+(?:number\s+|#)?(?<line>\d{1,6})(?:[^:\n]{0,80}?)(?:\s*:\s*|\s+)(?<code>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public static bool TryParseInsertCodeCommand(string? prompt, out InsertCodeRequest? request)
    {
        request = null;
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        var m = InsertAtLineRx.Match(text);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups["line"].Value, out var line) || line < 1) return false;

        var rawCode = m.Groups["code"].Value.Trim();
        // Strip surrounding markdown code fences if user pasted ```csharp ... ```
        rawCode = StripCodeFences(rawCode, out var fenceLang);
        if (string.IsNullOrWhiteSpace(rawCode)) return false;

        // Require actual code cue if there was no colon separator to avoid hijacking prose
        bool hadColon = m.Value.Contains(':') || m.Groups["code"].Value.Contains('\n') || m.Groups["code"].Value.Contains("```");
        if (!hadColon && !Regex.IsMatch(rawCode, @"[;{}()=]|Console\.|var\s+\w+|public\s+|private\s+|if\s*\(|for\s*\("))
            return false;

        var lang = !string.IsNullOrWhiteSpace(fenceLang) ? fenceLang : DetectLanguage(text, rawCode);
        var win = TaskbarCommandParser.DetectAppQuery(text);
        request = new InsertCodeRequest(line, NormalizeMultiLineCode(rawCode, lang), lang, win);
        return true;
    }

    public static string StripCodeFences(string raw, out string? lang)
    {
        lang = null;
        var s = (raw ?? string.Empty).Trim();
        var m = Regex.Match(s, @"^```(?<lang>[A-Za-z0-9#+\-]*)\s*\r?\n?(?<body>[\s\S]*?)\r?\n?```$");
        if (!m.Success) return s;
        var l = m.Groups["lang"].Value.Trim();
        if (l.Length > 0) lang = l;
        return m.Groups["body"].Value.Trim('\r', '\n');
    }

    public static string DetectLanguage(string? hint, string? code = null)
    {
        var h = (hint ?? string.Empty).ToLowerInvariant();
        if (Regex.IsMatch(h, @"\b(c#|csharp|cs|\.cs)\b")) return "csharp";
        if (Regex.IsMatch(h, @"\b(javascript|js|node|typescript|ts|tsx|jsx)\b")) return "javascript";
        if (Regex.IsMatch(h, @"\b(python|py)\b")) return "python";
        if (Regex.IsMatch(h, @"\b(json)\b")) return "json";
        if (Regex.IsMatch(h, @"\b(java|kotlin)\b")) return "java";

        var c = code ?? string.Empty;
        if (Regex.IsMatch(c, @"\b(Console\.Write|namespace\s+|public\s+class\s+|var\s+\w+\s*=|async\s+Task)\b"))
            return "csharp";
        if (Regex.IsMatch(c, @"\b(console\.log|function\s+\w+|const\s+\w+\s*=|let\s+\w+\s*=)\b"))
            return "javascript";
        return "csharp";
    }

    /// <summary>
    /// Converts escaped "\n"/"\t" and single-line brace/semicolon code into properly indented multi-line code.
    /// Uses LF ("\n") internally; desktop hosts convert to CRLF on Windows before clipboard paste.
    /// </summary>
    public static string NormalizeMultiLineCode(string raw, string? language = null)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var s = StripCodeFences(raw, out var fenceLang);
        var lang = string.IsNullOrWhiteSpace(language) ? (fenceLang ?? DetectLanguage(null, s)) : language.Trim().ToLowerInvariant();

        // Normalize CRLF/CR to LF
        s = s.Replace("\r\n", "\n").Replace("\r", "\n");

        // Unescape literal "\n" and "\t" if the model double-escaped a single-line snippet
        if (!s.Contains('\n') && (s.Contains("\\n") || s.Contains("\\t")))
        {
            s = UnescapeOutsideQuotes(s);
        }

        // If already multi-line with real indentation/line breaks, just clean trailing spaces and ensure proper indent if flat
        if (s.Contains('\n'))
        {
            var rawLines = s.Split('\n');
            if (IsBraceLanguage(lang) && rawLines.Length >= 2 && rawLines.All(l => !l.StartsWith(' ') && !l.StartsWith('\t')))
                return ReindentBraceLines(rawLines);
            return string.Join('\n', rawLines.Select(l => l.TrimEnd()));
        }

        // Single-line brace/semicolon code -> expand into formatted multi-line blocks
        if (IsBraceLanguage(lang) && ShouldExpandSingleLine(s))
        {
            return ExpandBraceCode(s);
        }

        return s.TrimEnd();
    }

    private static bool IsBraceLanguage(string lang) =>
        lang is "csharp" or "c#" or "cs" or "javascript" or "js" or "typescript" or "ts" or "java" or "cpp" or "c" or "go" or "rust" or "css" or "json";

    private static bool ShouldExpandSingleLine(string s)
    {
        int semis = 0;
        bool inStr = false, inChar = false, esc = false;
        foreach (var ch in s)
        {
            if (esc) { esc = false; continue; }
            if (ch == '\\' && (inStr || inChar)) { esc = true; continue; }
            if (!inChar && ch == '"') { inStr = !inStr; continue; }
            if (!inStr && ch == '\'') { inChar = !inChar; continue; }
            if (inStr || inChar) continue;
            if (ch == '{' || ch == '}') return true;
            if (ch == ';') semis++;
        }
        return semis >= 2;
    }

    private static string UnescapeOutsideQuotes(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool inStr = false, inChar = false;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch == '"' && !inChar && (i == 0 || s[i - 1] != '\\')) { inStr = !inStr; sb.Append(ch); continue; }
            if (ch == '\'' && !inStr && (i == 0 || s[i - 1] != '\\')) { inChar = !inChar; sb.Append(ch); continue; }
            if (!inStr && !inChar && ch == '\\' && i + 1 < s.Length)
            {
                char next = s[i + 1];
                if (next == 'n') { sb.Append('\n'); i++; continue; }
                if (next == 'r')
                {
                    if (i + 3 < s.Length && s[i + 2] == '\\' && s[i + 3] == 'n') { sb.Append('\n'); i += 3; }
                    else { sb.Append('\n'); i++; }
                    continue;
                }
                if (next == 't') { sb.Append("    "); i++; continue; }
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string ExpandBraceCode(string s)
    {
        var lines = new List<string>();
        var cur = new StringBuilder();
        int indent = 0;
        int parenDepth = 0;
        bool inStr = false, inChar = false, esc = false, verbatimStr = false;
        bool inLineComment = false, inBlockComment = false;

        void Flush(int useIndent)
        {
            var line = cur.ToString().Trim();
            cur.Clear();
            if (line.Length == 0) return;
            lines.Add(new string(' ', Math.Max(0, useIndent) * 4) + line);
        }

        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            char next = i + 1 < s.Length ? s[i + 1] : '\0';

            if (inLineComment)
            {
                cur.Append(ch);
                if (ch == '\n') { inLineComment = false; Flush(indent); }
                continue;
            }
            if (inBlockComment)
            {
                cur.Append(ch);
                if (ch == '*' && next == '/') { cur.Append('/'); i++; inBlockComment = false; }
                continue;
            }
            if (inStr)
            {
                cur.Append(ch);
                if (verbatimStr)
                {
                    if (ch == '"' && next == '"') { cur.Append('"'); i++; }
                    else if (ch == '"') { inStr = false; verbatimStr = false; }
                }
                else
                {
                    if (esc) esc = false;
                    else if (ch == '\\') esc = true;
                    else if (ch == '"') inStr = false;
                }
                continue;
            }
            if (inChar)
            {
                cur.Append(ch);
                if (esc) esc = false;
                else if (ch == '\\') esc = true;
                else if (ch == '\'') inChar = false;
                continue;
            }

            if (ch == '/' && next == '/') { cur.Append("//"); i++; inLineComment = true; continue; }
            if (ch == '/' && next == '*') { cur.Append("/*"); i++; inBlockComment = true; continue; }
            if (ch == '@' && next == '"') { cur.Append("@\""); i++; inStr = true; verbatimStr = true; continue; }
            if (ch == '"') { cur.Append(ch); inStr = true; continue; }
            if (ch == '\'') { cur.Append(ch); inChar = true; continue; }

            if (ch == '(') { parenDepth++; cur.Append(ch); continue; }
            if (ch == ')') { parenDepth = Math.Max(0, parenDepth - 1); cur.Append(ch); continue; }

            if (ch == '{')
            {
                if (cur.ToString().Trim().Length > 0)
                    Flush(indent);
                lines.Add(new string(' ', indent * 4) + "{");
                indent++;
                continue;
            }

            if (ch == '}')
            {
                if (cur.ToString().Trim().Length > 0)
                    Flush(indent);
                indent = Math.Max(0, indent - 1);
                // Keep trailing semicolon on object initializers / lambdas (e.g. `};`)
                int peek = i + 1;
                while (peek < s.Length && s[peek] == ' ') peek++;
                if (peek < s.Length && s[peek] == ';')
                {
                    lines.Add(new string(' ', indent * 4) + "};");
                    i = peek;
                }
                else
                {
                    lines.Add(new string(' ', indent * 4) + "}");
                }
                continue;
            }

            if (ch == ';' && parenDepth == 0)
            {
                cur.Append(';');
                Flush(indent);
                continue;
            }

            cur.Append(ch);
        }

        if (cur.ToString().Trim().Length > 0)
            Flush(indent);

        return string.Join('\n', lines);
    }

    private static string ReindentBraceLines(string[] rawLines)
    {
        var result = new List<string>(rawLines.Length);
        int indent = 0;
        foreach (var raw in rawLines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) { result.Add(string.Empty); continue; }
            if (trimmed.StartsWith('}')) indent = Math.Max(0, indent - 1);
            result.Add(new string(' ', indent * 4) + trimmed);
            // Adjust indent for next line ignoring quoted braces simply
            int opens = CountUnquoted(trimmed, '{');
            int closes = CountUnquoted(trimmed, '}');
            if (trimmed.StartsWith('}')) closes = Math.Max(0, closes - 1);
            indent = Math.Max(0, indent + opens - closes);
        }
        return string.Join('\n', result);
    }

    private static int CountUnquoted(string line, char target)
    {
        int count = 0;
        bool inStr = false, inChar = false, esc = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (esc) { esc = false; continue; }
            if (c == '\\' && (inStr || inChar)) { esc = true; continue; }
            if (!inStr && !inChar && c == '/' && i + 1 < line.Length && line[i + 1] == '/') break;
            if (!inChar && c == '"') { inStr = !inStr; continue; }
            if (!inStr && c == '\'') { inChar = !inChar; continue; }
            if (!inStr && !inChar && c == target) count++;
        }
        return count;
    }
}

/// <summary>
/// Per-editor keyboard shortcut profile so adding, updating, formatting, and deleting code
/// works accurately across Visual Studio, VS Code, Cursor, Windsurf, JetBrains IDEs, Sublime Text,
/// Notepad++, Eclipse, Xcode, Notepad, and generic editors on Windows, macOS, and Linux.
/// </summary>
public sealed record EditorShortcutProfile(
    string EditorId,
    string GoToLine,
    string LineNumberPrefix,
    string Find,
    string? FormatDocument,
    string? DeleteLine,
    bool IsVisualStudio = false,
    bool IsNotepad = false)
{
    public static EditorShortcutProfile Resolve(string? processName, string? windowTitle, bool isMac = false)
    {
        var proc = (processName ?? string.Empty).Trim().ToLowerInvariant();
        var title = (windowTitle ?? string.Empty).Trim().ToLowerInvariant();
        string mod = isMac ? "cmd" : "ctrl";

        // 1. Visual Studio (devenv) — check before VS Code because title contains "Visual Studio"
        bool isVsCode = proc is "code" or "code - insiders" or "visual studio code" or "cursor" or "windsurf" or "vscodium" or "codium"
            || proc.Contains("visual studio code")
            || title.Contains("visual studio code") || title.Contains(" - cursor") || title.Contains(" - windsurf");
        if (!isVsCode && (proc == "devenv" || title.Contains("microsoft visual studio") || title.EndsWith("- visual studio")))
        {
            return new EditorShortcutProfile(
                EditorId: "visual_studio",
                GoToLine: "ctrl+g",
                LineNumberPrefix: "",
                Find: "ctrl+f",
                FormatDocument: "ctrl+k, ctrl+d",
                DeleteLine: "ctrl+shift+l",
                IsVisualStudio: true);
        }

        // 2. VS Code / Cursor / Windsurf / VSCodium (Ctrl+G opens Quick Open with ':' prefix!)
        if (isVsCode)
        {
            return new EditorShortcutProfile(
                EditorId: proc is "cursor" or "windsurf" ? proc : "vscode",
                GoToLine: "ctrl+g",
                LineNumberPrefix: ":",
                Find: $"{mod}+f",
                FormatDocument: "shift+alt+f",
                DeleteLine: $"{mod}+shift+k");
        }

        // 3. JetBrains IDEs (Rider, IntelliJ IDEA, PyCharm, WebStorm, CLion, GoLand, PhpStorm, Android Studio)
        if (proc is "rider64" or "rider" or "idea64" or "idea" or "pycharm64" or "pycharm" or "webstorm64" or "webstorm"
                or "clion64" or "clion" or "goland64" or "goland" or "phpstorm64" or "phpstorm" or "studio64"
            || proc.Contains("jetbrains") || proc.Contains("rider") || proc.Contains("intellij")
            || proc.Contains("pycharm") || proc.Contains("webstorm") || proc.Contains("clion") || proc.Contains("android studio")
            || title.Contains("jetbrains") || title.Contains("rider") || title.Contains("intellij")
            || title.Contains("pycharm") || title.Contains("webstorm") || title.Contains("clion")
            || title.Contains("android studio"))
        {
            return new EditorShortcutProfile(
                EditorId: "jetbrains",
                GoToLine: isMac ? "cmd+l" : "ctrl+g",
                LineNumberPrefix: "",
                Find: $"{mod}+f",
                FormatDocument: isMac ? "cmd+alt+l" : "ctrl+alt+l",
                DeleteLine: isMac ? "cmd+backspace" : "ctrl+y");
        }

        // 4. Sublime Text (Ctrl+G opens Goto Anything with ':' prefix)
        if (proc is "sublime_text" or "subl" || proc.Contains("sublime") || title.Contains("sublime text"))
        {
            return new EditorShortcutProfile(
                EditorId: "sublime",
                GoToLine: "ctrl+g",
                LineNumberPrefix: ":",
                Find: $"{mod}+f",
                FormatDocument: null,
                DeleteLine: $"{mod}+shift+k");
        }

        // 5. Notepad++
        if (proc == "notepad++" || title.Contains("notepad++"))
        {
            return new EditorShortcutProfile(
                EditorId: "notepad++",
                GoToLine: "ctrl+g",
                LineNumberPrefix: "",
                Find: "ctrl+f",
                FormatDocument: null,
                DeleteLine: "ctrl+l");
        }

        // 6. Eclipse
        if (proc == "eclipse" || title.Contains("eclipse"))
        {
            return new EditorShortcutProfile(
                EditorId: "eclipse",
                GoToLine: $"{mod}+l",
                LineNumberPrefix: "",
                Find: $"{mod}+f",
                FormatDocument: $"{mod}+shift+f",
                DeleteLine: $"{mod}+d");
        }

        // 7. Xcode (macOS)
        if (isMac && (proc == "xcode" || title.Contains("xcode")))
        {
            return new EditorShortcutProfile(
                EditorId: "xcode",
                GoToLine: "cmd+l",
                LineNumberPrefix: "",
                Find: "cmd+f",
                FormatDocument: "ctrl+i",
                DeleteLine: null);
        }

        // 8. Windows Notepad / WordPad / TextEdit (plain text editors — never send IDE format chords!)
        if (proc is "notepad" or "wordpad" or "textedit" || title.EndsWith("- notepad") || title == "notepad")
        {
            return new EditorShortcutProfile(
                EditorId: "notepad",
                GoToLine: "ctrl+g",
                LineNumberPrefix: "",
                Find: $"{mod}+f",
                FormatDocument: null,
                DeleteLine: null,
                IsNotepad: true);
        }

        // 9. Generic code/text editor fallback (safe defaults: Go To Line Ctrl+G, no risky IDE-specific format chord)
        return new EditorShortcutProfile(
            EditorId: "generic",
            GoToLine: "ctrl+g",
            LineNumberPrefix: "",
            Find: $"{mod}+f",
            FormatDocument: null,
            DeleteLine: null);
    }
}

