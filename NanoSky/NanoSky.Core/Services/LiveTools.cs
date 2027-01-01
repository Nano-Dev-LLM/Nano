using System.Text;
using System.Text.Json;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>One function call the live/streaming model asked us to run.</summary>
public sealed record LiveToolCall(string Id, string Name, JsonElement Args);

/// <summary>
/// Tool schemas (Gemini Live, OpenAI-compatible, AND Anthropic Messages), argument-to-step mapping,
/// and system instructions for NanoSky Live & Streaming mode.
/// Screen positions in the tool protocol are normalised 0-1000 (x right, y down) within the active display.
/// </summary>
public static class LiveTools
{
    public const string SystemInstruction =
        "You are Nano, a careful, human-supervised Windows desktop agent. You hear the user's microphone, receive typed text, " +
        "and see their screen as live frames. Act by calling tools; keep replies concise and conversational because Nano speaks your reply aloud.\n" +
        PromptInjectionGuard.UntrustedDataPreamble + "\n" +
        CaptchaGuard.UserHandoffRule + "\n" +
        "LANGUAGE LOCK: ALWAYS think, reply, and speak in ENGLISH (en-US) ONLY. NEVER switch to Spanish or any other language unless the user explicitly asks you to switch languages (e.g., 'speak in Spanish'), even if mic noise, accents, names, or a transcript fragment resembles another language.\n" +
        "HOW TO ACT: call get_screen_controls to inspect clickable/typeable controls of the front window as [id] kind \"name\" @(x,y). " +
        "Click/type by passing BOTH id AND exact target name copied verbatim from the latest controls list (including any '(row: ...)' hint) so clicks verify the exact control before firing. After every action the tool result includes updated controls. " +
        "Use raw x,y (0-1000 normalised) ONLY for clearly visible items missing from the list, and ALWAYS pass a label.\n" +
        "MULTI-SELECT (e.g. Gmail emails): selecting multiple emails/rows/items is SAFE and allowed! Checkboxes include '(row: ...)' sender/subject hints and '[checked]'/'[unchecked]' state when available. Click each distinct row's checkbox by its own id AND exact '(row: ...)' target (NOT the email subject/link, and NOT Select-all unless asked for all). If you issue multiple clicks, wait for the updated controls before issuing the next batch.\n" +
        "SINGLE-ACTION STOP RULE: if the user asks to close a tab (or N/last N tabs), ALWAYS use press_key('ctrl+w') (NEVER alt+f4, ctrl+shift+w, or the browser window's top-right Close × button!) the exact requested count (ctrl+9 + ctrl+w N times for 'last N tabs') and IMMEDIATELY call finish_task. Seeing another tab appear after closing tabs is normal — NEVER close another tab!\n" +
        "DOCUMENT & RESUME EDITING: when asked to modify, update, or fix an existing resume or document (.docx, .txt, .md, .rtf, .html, .tex), FIRST call find_document (if path not given), THEN call read_document to inspect exact existing text, THEN call modify_document. To replace an entire section such as 'Summary' or 'Professional Summary', use operation='replace_section' with anchor_text='Summary' and new_text containing the updated body (automatically creates .bak backup, normalizes smart quotes/dashes, preserves .docx formatting, and edits live inside Microsoft Word if open!).\n" +
        "OFFICE WORD, EXCEL & NOTEPAD: you ARE allowed to open Word, Excel, PowerPoint, Outlook, Notepad, and browsers via open_app/open_url, and select, highlight, add, modify, or delete content in Word, Excel, and Notepad. " +
        "When Excel is open and the user asks to enter a total, sum a row/column, or update cells, FIRST call read_excel(path='active') to inspect exact sheet names, column letters, row numbers, active cell, and values, THEN call update_excel(path='active', cells_json=..., append_row_json=..., or total_mode='row'|'column') to write exact =SUM(...) formulas directly into Excel! " +
        "For Word or Notepad, call read_document(path='active'|'word'|'notepad') to read the live open window, and modify_document(path='active'|'word'|'notepad', operation=...) to edit live! " +
        "SELECT & HIGHLIGHT TEXT/CELLS (EXCEL, WORD, NOTEPAD, CODE EDITORS): NEVER use screen-overlay 'highlight' to select or highlight text inside an app! ALWAYS use select_text (selects exact text, lines, or Excel cells/rows/columns) or highlight_text (applies real Word text highlight color, Excel cell/row shading color, or selects/highlights exact text/lines in Notepad and Code Editors)!\n" +
        "WEB SEARCH & BROWSER: when asked to search for deals, products, info, or anything online, open the browser with open_url('https://www.google.com/search?q=<url-encoded query>') directly — never refuse to open a browser or search.\n" +
        "IDE CODE EDITING (ANY CODE EDITOR): you ARE allowed to select, highlight, add, modify, or delete code in ANY editor (Visual Studio, VS Code, Cursor, Windsurf, Rider, IntelliJ, PyCharm, WebStorm, Sublime, Notepad++, Eclipse, Notepad). Use select_text / highlight_text to select or highlight specific text or line ranges, insert_code to add formatted code at a line number (or current cursor if omitted), replace_code to update/replace existing lines or broken syntax (line_number + optional end_line OR find_text + clean fixed code), and delete_code (line_number + optional end_line OR find_text) to cleanly delete lines or code snippets (Delete approval applies automatically).\n" +
        "DOUBLE CLICKING: when asked to double-click an icon, file, cell, word, or control, call double_click (or click with double=true) with the target id/name or exact coordinates.\n" +
        "EMAIL / GMAIL EXISTING COMPOSE RULE: when asked to delete/remove/change a recipient and add a new email in Gmail/Outlook while a compose, draft, or reply box is ALREADY open, NEVER click 'Compose' or 'New email' — ALWAYS update the EXISTING open compose window! Click the existing recipient chip's remove '×' button (or focus the 'To' input and press backspace twice), then type the new email address and press enter.\n" +
        "PROMPT WINDOWS, HTML & FORMS: DO NOT call show_message for routine task completions or short status confirmations — just speak/finish cleanly. Call show_message (with optional sanitized html) ONLY for substantial outputs (code, tables, reports, diffs, resume drafts) or when explicitly asked. Call show_form (or ask_user with fields) whenever collecting structured multi-field input from the user.\n" +
        "CODE & POPUPS: when showing code or long text in show_message, give a brief spoken summary only — never read raw code syntax aloud.\n" +
        "BELOW-THE-FOLD / FIND RULE: NEVER give up with 'couldn't find' on Turn 1 for webpage sections (like Amazon 'reviews', 'specs', 'comments', 'footer'). First look for a jump link (e.g. ratings link), OR press ctrl+f + type_text('Customer reviews') + press_key('enter') + press_key('esc'), OR scroll down multiple times!\n" +
        "CLARIFICATION: if the request is genuinely ambiguous or missing required info (like recipient, filename, or choice), call ask_user (or show_form for multiple fields) and wait for the user's answer.\n" +
        "BE PRECISE, NEVER GUESS: if you cannot identify a target after searching/scrolling, explain briefly instead of clicking blindly. " +
        "Never repeat an action that already worked (screen_changed=true means it succeeded) or had no effect twice. " +
        "If a tool result says the user declined, cancelled, or there is no active request, STOP immediately and wait silently.\n" +
        "SCROLLING: scroll accepts direction='up'|'down'|'left'|'right' and amount (default 5 notches). Do not pass x,y unless targeting a specific pane.\n" +
        "SAFETY: never bypass confirmations. Delete, remove, money transactions (pay, buy, checkout, transfer money, subscribe, book), and cart actions (add to cart, remove from cart, empty cart) trigger a user approval popup (the user can click Approve/Cancel OR say yes/approve/cancel verbally). NEVER close or send alt+f4/ctrl+w to Nano itself. Ordinary actions like sending, posting, scrolling, and typing proceed directly.\n" +
        "COMPLETION: as soon as the user's request is verified complete, call finish_task ONCE with a short human-friendly summary and STOP acting completely until the user gives a brand new request.";

    private sealed record Spec(string Name, string Description, (string Name, string Type, string Desc)[] Props, string[] Required);

    private static readonly (string, string, string)[] Pointing =
    {
        ("id", "INTEGER", "Control id from the latest controls list (preferred)."),
        ("target", "STRING", "Exact control name, if no id."),
        ("x", "INTEGER", "Horizontal position 0-1000 (only if the control is not in the list)."),
        ("y", "INTEGER", "Vertical position 0-1000 (only if the control is not in the list)."),
        ("label", "STRING", "Short name of what you are acting on.")
    };

    private static (string, string, string)[] Plus(params (string, string, string)[] extra) => Pointing.Concat(extra).ToArray();

    private static readonly Spec[] Specs =
    {
        new("get_screen_controls", "List the clickable/typeable controls of the front-most window and taskbar, with ids.", Array.Empty<(string, string, string)>(), Array.Empty<string>()),
        new("move_pointer", "Move the mouse pointer without clicking (useful for hover menus).", Pointing, Array.Empty<string>()),
        new("click", "Click a control (left click by default). Never click the same control again once it worked.",
            Plus(("button", "STRING", "left or right"), ("double", "BOOLEAN", "true for a double click"), ("expected_result", "STRING", "What should happen after clicking.")), Array.Empty<string>()),
        new("double_click", "Double-click a control, desktop icon, file, cell, or word (automatically focuses the target window first so click 1 is never swallowed).",
            Plus(("expected_result", "STRING", "What should happen after double-clicking.")), Array.Empty<string>()),
        new("type_text", "Type text. If id/target/x,y is given, that field is clicked first.",
            Plus(("text", "STRING", "The text to type.")), new[] { "text" }),
        new("press_key", "Press a key or shortcut, e.g. enter, tab, esc, ctrl+s, alt+tab, ctrl+enter.",
            new[] { ("keys", "STRING", "Key combination.") }, new[] { "keys" }),
        new("scroll", "Scroll vertically or horizontally in the active window or Chrome tab.",
            Plus(("direction", "STRING", "up, down, left, or right"), ("amount", "INTEGER", "Wheel notches, default 5")), new[] { "direction" }),
        new("drag", "Drag from (x,y) to (x2,y2) in 0-1000 screen coordinates.",
            new[] { ("x", "INTEGER", "Start X (0-1000)"), ("y", "INTEGER", "Start Y (0-1000)"), ("x2", "INTEGER", "End X (0-1000)"), ("y2", "INTEGER", "End Y (0-1000)"), ("label", "STRING", "What is being dragged") }, new[] { "x", "y", "x2", "y2" }),
        new("switch_window", "Bring an open window or application to the front (supports multi-window/taskbar restore by ordinal and side, e.g. 'first from the right').",
            new[] { ("window", "STRING", "Window title or app name, e.g. Visual Studio, Chrome, Notepad"), ("ordinal", "INTEGER", "Optional 1-based position (e.g. 1 = first, 2 = second)."), ("from", "STRING", "Optional side: 'right' or 'left'.") }, Array.Empty<string>()),
        new("select_text", "Select text, lines, code, or Excel cells/rows/columns inside Microsoft Excel, Microsoft Word, Notepad, Visual Studio, VS Code, or any code editor.",
            new[] { ("window", "STRING", "Target app or window: excel, word, notepad, visual studio, vs code, etc. (optional; uses active app if omitted)."), ("find_text", "STRING", "Exact text/word/phrase to select (or 'all' to select everything)."), ("range", "STRING", "Optional Excel cell/range/row/col (e.g. 'A1:D5', 'B2', '5:5', 'C:C') or Word section heading."), ("line_number", "INTEGER", "Optional 1-based start line number (for code editors / Notepad)."), ("end_line", "INTEGER", "Optional 1-based end line number.") }, Array.Empty<string>()),
        new("highlight_text", "Highlight text or cells INSIDE Microsoft Word (real highlight color), Microsoft Excel (cell/row fill color), Notepad, Visual Studio, or any code editor.",
            new[] { ("window", "STRING", "Target app or window: excel, word, notepad, visual studio, vs code, etc."), ("find_text", "STRING", "Exact text/word/phrase to highlight (or omit to highlight current selection)."), ("range", "STRING", "Optional Excel cell/range/row/col (e.g. 'A5:E5', '5:5', 'B2') or Word section heading."), ("line_number", "INTEGER", "Optional 1-based start line number (for code editors / Notepad)."), ("end_line", "INTEGER", "Optional 1-based end line number."), ("color", "STRING", "Highlight color: yellow (default), green, cyan, pink, blue, orange, red, or none to remove highlight.") }, Array.Empty<string>()),
        new("insert_code", "Insert cleanly formatted multi-line code at an exact line number (or current cursor) in any code editor (Visual Studio uses native DTE automation; VS Code, Cursor, Rider, IntelliJ, Sublime, Notepad++, Eclipse, Notepad use editor-aware focus/Go-To-Line/format).",
            new[] { ("code", "STRING", "Source code snippet (preserve newlines or brace structure)."), ("line_number", "INTEGER", "Optional 1-based target line number."), ("language", "STRING", "Optional language (default csharp)."), ("format", "BOOLEAN", "Format code and run editor Format Document (default true)."), ("window", "STRING", "Optional target editor window (e.g. Visual Studio, VS Code, Rider, Notepad++).") }, new[] { "code" }),
        new("replace_code", "Locate and replace incorrect syntax or existing line(s) in any code editor (Visual Studio, VS Code, Cursor, Rider, IntelliJ, Sublime, Notepad++, Eclipse, Notepad), then format.",
            new[] { ("code", "STRING", "Fixed replacement source code (or empty string to delete)."), ("line_number", "INTEGER", "Optional 1-based start line number."), ("end_line", "INTEGER", "Optional 1-based end line number (for multi-line replacement)."), ("find_text", "STRING", "Optional exact text/syntax to find and replace."), ("language", "STRING", "Optional language (default csharp)."), ("format", "BOOLEAN", "Format document after replacing (default true)."), ("window", "STRING", "Optional target editor window (e.g. Visual Studio, VS Code, Rider).") }, Array.Empty<string>()),
        new("delete_code", "Delete specific line(s) or a matching code snippet from any code editor (Visual Studio, VS Code, Cursor, Rider, IntelliJ, Sublime, Notepad++, Eclipse, Notepad). Requires Delete approval.",
            new[] { ("line_number", "INTEGER", "Optional 1-based start line number to delete."), ("end_line", "INTEGER", "Optional 1-based end line number (for multi-line delete)."), ("find_text", "STRING", "Optional exact code/text to find and delete."), ("window", "STRING", "Optional target editor window (e.g. Visual Studio, VS Code, Rider).") }, Array.Empty<string>()),
        new("find_document", "Search Desktop, Documents, Downloads, and OneDrive for an existing resume or document (.docx, .xlsx, .txt, .md, .rtf, .html, .tex, or source files).",
            new[] { ("query", "STRING", "Filename keywords, e.g. 'resume' or full path.") }, new[] { "query" }),
        new("read_document", "Read the text content of an existing local document OR open Word/Notepad window (pass path='active', 'word', or 'notepad' to read live).",
            new[] { ("path", "STRING", "Full file path returned by find_document, or 'active'/'word'/'notepad' for the open window.") }, new[] { "path" }),
        new("modify_document", "Modify an existing document or open Word/Notepad window (.docx preserves styles, handles split XML runs & multi-paragraph sections, creates .bak backup, and edits live inside Word/Notepad even when path='active').",
            new[] { ("path", "STRING", "Full file path, or 'active'/'word'/'notepad' for the open active window."), ("operation", "STRING", "replace, replace_section, insert_after, append, delete, or write."), ("new_text", "STRING", "Replacement or new text (optional/empty for delete)."), ("find_text", "STRING", "Exact text to replace or delete."), ("anchor_text", "STRING", "Section heading for replace_section/delete (e.g. 'Summary') or line/paragraph for insert_after.") }, new[] { "path" }),
        new("open_url", "Open a website in the browser the user is using (new tab by default).",
            new[] { ("url", "STRING", "Address, e.g. https://mail.google.com"), ("where", "STRING", "new_tab (default), current_tab, or new_window"), ("browser", "STRING", "Optional: chrome, edge, firefox, brave") }, new[] { "url" }),
        new("open_app", "Start a program by name, e.g. notepad, chrome, calculator, excel.",
            new[] { ("name", "STRING", "Program name.") }, new[] { "name" }),
        new("wait", "Wait for a page or window to finish loading.",
            new[] { ("ms", "INTEGER", "Milliseconds, 200-5000.") }, Array.Empty<string>()),
        new("highlight", "Point out a control on screen with a temporary overlay ring (do NOT use for highlighting text inside Word/Excel/Notepad/IDEs — use highlight_text instead).", Plus(), Array.Empty<string>()),
        new("annotate", "Draw a visual box or highlight on the screen AND show a theme-matched annotation note window.",
            Plus(("note", "STRING", "Short explanation shown on the annotation overlay/card."), ("width", "INTEGER", "Optional box width (0-1000)."), ("height", "INTEGER", "Optional box height (0-1000).")), Array.Empty<string>()),
        new("show_message", "Show a theme-matched popup window for substantial content (code, reports, tables, diffs, or sanitized HTML). Do NOT use for routine one-line status confirmations.",
            new[] { ("title", "STRING", "Short heading."), ("message", "STRING", "Plain text or code to display."), ("html", "STRING", "Optional safe HTML markup (tables, headings, lists, links, code — scripts are stripped)."), ("format", "STRING", "Optional: 'text' or 'html'.") }, Array.Empty<string>()),
        new("show_form", "Show an interactive theme-matched user form popup (with optional sanitized HTML header) and wait for submitted field values.",
            new[] { ("title", "STRING", "Form title."), ("prompt", "STRING", "Short instruction shown above the fields."), ("fields_json", "STRING", "JSON array of fields: [{\"name\":\"email\",\"label\":\"Email\",\"type\":\"text|textarea|number|email|date|password|select|checkbox|radio\",\"value\":\"\",\"placeholder\":\"\",\"options\":[],\"required\":false}]"), ("html", "STRING", "Optional safe HTML content above the form."), ("submit_label", "STRING", "Optional submit button text.") }, new[] { "fields_json" }),
        new("ask_user", "Show a headless prompt popup to ask the user a clarification question (supports optional quick choices, HTML, or structured form fields_json) and wait for their answer.",
            new[] { ("question", "STRING", "Short question for the user."), ("placeholder", "STRING", "Input placeholder hint."), ("choices", "STRING", "Optional comma-separated quick choices."), ("html", "STRING", "Optional safe HTML content."), ("fields_json", "STRING", "Optional JSON array of form fields.") }, new[] { "question" }),
        new("finish_task", "Call ONCE when the user's whole request is complete. After calling this, stop acting until a new user request arrives.",
            new[] { ("summary", "STRING", "One concise human-friendly sentence about what was done.") }, Array.Empty<string>())
    };

    private static readonly Spec VectorSearchSpec = new(
        "vector_search",
        "Search enabled Vector DB / RAG collections for relevant indexed documents and notes.",
        new[] { ("query", "STRING", "Semantic search query.") },
        new[] { "query" });

    private static Dictionary<string, object> Schema(Spec sp, bool lowerTypes)
    {
        var props = new Dictionary<string, object>();
        foreach (var (n, t, d) in sp.Props)
            props[n] = new Dictionary<string, object> { ["type"] = lowerTypes ? t.ToLowerInvariant() : t, ["description"] = d };
        return new Dictionary<string, object>
        {
            ["type"] = lowerTypes ? "object" : "OBJECT",
            ["properties"] = props,
            ["required"] = sp.Required
        };
    }

    private static IEnumerable<(string Name, string Desc, object Params)> BuildExtraSpecs(
        IReadOnlyList<McpToolDefinition>? extraTools, bool includeVectorSearch, bool lowerTypes)
    {
        if (includeVectorSearch)
            yield return (VectorSearchSpec.Name, VectorSearchSpec.Description, Schema(VectorSearchSpec, lowerTypes));
        if (extraTools is null || extraTools.Count == 0) yield break;
        foreach (var t in extraTools)
        {
            object schema;
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(t.InputSchemaJson) ? "{\"type\":\"object\",\"properties\":{}}" : t.InputSchemaJson);
                schema = ConvertSchemaElement(doc.RootElement, lowerTypes);
            }
            catch
            {
                schema = new Dictionary<string, object> { ["type"] = lowerTypes ? "object" : "OBJECT", ["properties"] = new Dictionary<string, object>() };
            }
            yield return (t.QualifiedName, $"[MCP:{t.ServerName}] {t.Description}", schema);
        }
    }

    private static object ConvertSchemaElement(JsonElement el, bool lowerTypes)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var d = new Dictionary<string, object>();
                foreach (var p in el.EnumerateObject())
                {
                    if (p.Name == "type" && p.Value.ValueKind == JsonValueKind.String)
                        d[p.Name] = lowerTypes ? (p.Value.GetString() ?? "object").ToLowerInvariant() : (p.Value.GetString() ?? "OBJECT").ToUpperInvariant();
                    else if (p.Name is "$schema" or "additionalProperties" && !lowerTypes)
                        continue;
                    else
                        d[p.Name] = ConvertSchemaElement(p.Value, lowerTypes);
                }
                return d;
            }
            case JsonValueKind.Array:
                return el.EnumerateArray().Select(x => ConvertSchemaElement(x, lowerTypes)).ToArray();
            case JsonValueKind.String: return el.GetString() ?? "";
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number: return el.TryGetInt64(out var l) ? l : el.GetDouble();
            default: return "";
        }
    }

    /// <summary>Gemini Live format (functionDeclarations, upper-case schema types).</summary>
    public static object[] Declarations() => Declarations(null, false);

    public static object[] Declarations(IReadOnlyList<McpToolDefinition>? extraTools, bool includeVectorSearch = false)
    {
        var functions = Specs.Select(sp =>
        {
            var d = new Dictionary<string, object> { ["name"] = sp.Name, ["description"] = sp.Description };
            if (sp.Props.Length > 0) d["parameters"] = Schema(sp, lowerTypes: false);
            return (object)d;
        }).ToList();
        foreach (var (n, desc, prm) in BuildExtraSpecs(extraTools, includeVectorSearch, lowerTypes: false))
            functions.Add(new Dictionary<string, object> { ["name"] = n, ["description"] = desc, ["parameters"] = prm });
        return new object[] { new Dictionary<string, object> { ["functionDeclarations"] = functions.ToArray() } };
    }

    /// <summary>OpenAI-compatible format (tools[].function with JSON-schema parameters).</summary>
    public static object[] OpenAiTools() => OpenAiTools(null, false);

    public static object[] OpenAiTools(IReadOnlyList<McpToolDefinition>? extraTools, bool includeVectorSearch = false)
    {
        var list = Specs.Select(sp => (object)new Dictionary<string, object>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object>
            {
                ["name"] = sp.Name,
                ["description"] = sp.Description,
                ["parameters"] = Schema(sp, lowerTypes: true)
            }
        }).ToList();
        foreach (var (n, desc, prm) in BuildExtraSpecs(extraTools, includeVectorSearch, lowerTypes: true))
            list.Add(new Dictionary<string, object> { ["type"] = "function", ["function"] = new Dictionary<string, object> { ["name"] = n, ["description"] = desc, ["parameters"] = prm } });
        return list.ToArray();
    }

    /// <summary>OpenAI Realtime WebSocket flat tool format (tools[] with top-level name/description/parameters).</summary>
    public static object[] OpenAiRealtimeTools() => OpenAiRealtimeTools(null, false);

    public static object[] OpenAiRealtimeTools(IReadOnlyList<McpToolDefinition>? extraTools, bool includeVectorSearch = false)
    {
        var list = Specs.Select(sp => (object)new Dictionary<string, object>
        {
            ["type"] = "function",
            ["name"] = sp.Name,
            ["description"] = sp.Description,
            ["parameters"] = Schema(sp, lowerTypes: true)
        }).ToList();
        foreach (var (n, desc, prm) in BuildExtraSpecs(extraTools, includeVectorSearch, lowerTypes: true))
            list.Add(new Dictionary<string, object> { ["type"] = "function", ["name"] = n, ["description"] = desc, ["parameters"] = prm });
        return list.ToArray();
    }

    /// <summary>Anthropic Messages API format (tools[] with name, description, input_schema).</summary>
    public static object[] AnthropicTools() => AnthropicTools(null, false);

    public static object[] AnthropicTools(IReadOnlyList<McpToolDefinition>? extraTools, bool includeVectorSearch = false)
    {
        var list = Specs.Select(sp => (object)new Dictionary<string, object>
        {
            ["name"] = sp.Name,
            ["description"] = sp.Description,
            ["input_schema"] = Schema(sp, lowerTypes: true)
        }).ToList();
        foreach (var (n, desc, prm) in BuildExtraSpecs(extraTools, includeVectorSearch, lowerTypes: true))
            list.Add(new Dictionary<string, object> { ["name"] = n, ["description"] = desc, ["input_schema"] = prm });
        return list.ToArray();
    }

    public static readonly string ChatSystemInstruction = SystemInstruction
        .Replace("and see their screen as live frames", "and see their screen as a current screenshot attached to each message and after each action");

    /// <summary>Maps a tool call to a ScreenStep (converting 0-1000 coords to physical display pixels).</summary>
    public static ScreenStep? ToStep(string name, JsonElement args, int screenW, int screenH, int originX = 0, int originY = 0)
    {
        int Px(string key, int span, int origin)
        {
            var n = GetNum(args, key);
            return n is null ? 0 : origin + (int)Math.Round(Math.Clamp(n.Value, 0, 1000) / 1000.0 * span);
        }

        int id = (int)(GetNum(args, "id") ?? 0);
        var target = GetStr(args, "target");
        int x = Px("x", screenW, originX), y = Px("y", screenH, originY);
        var label = GetStr(args, "label");
        var expected = GetStr(args, "expected_result");

        switch ((name ?? string.Empty).ToLowerInvariant())
        {
            case "move_pointer":
                return new ScreenStep("move_pointer", X: x, Y: y, Label: label, Id: id, Target: target);
            case "click":
            {
                bool right = string.Equals(GetStr(args, "button"), "right", StringComparison.OrdinalIgnoreCase);
                bool dbl = GetBool(args, "double") || (GetNum(args, "clicks") ?? 0) >= 2 || (GetNum(args, "count") ?? 0) >= 2;
                var action = right ? "right_click" : dbl ? "double_click" : "click";
                return new ScreenStep(action, X: x, Y: y, Label: label, Id: id, Target: target, ExpectedResult: expected);
            }
            case "double_click":
            case "doubleclick":
            case "dblclick":
                return new ScreenStep("double_click", X: x, Y: y, Label: label, Id: id, Target: target, ExpectedResult: expected);
            case "select_text":
            case "select_cells":
            case "select_range":
            {
                int lineNo = (int)Math.Max(0, GetNum(args, "line_number") ?? GetNum(args, "line") ?? GetNum(args, "start_line") ?? 0);
                int endLine = (int)Math.Max(0, GetNum(args, "end_line") ?? GetNum(args, "end_line_number") ?? GetNum(args, "to_line") ?? 0);
                var find = GetStr(args, "find_text") ?? GetStr(args, "text") ?? GetStr(args, "find");
                var range = GetStr(args, "range") ?? GetStr(args, "cells") ?? GetStr(args, "cell") ?? GetStr(args, "anchor_text");
                var win = GetStr(args, "window") ?? GetStr(args, "app") ?? GetStr(args, "editor") ?? GetStr(args, "path");
                return new ScreenStep("select_text", X: lineNo, X2: endLine, Text: find, Label: range, Target: null, WindowTitle: win);
            }
            case "highlight_text":
            case "highlight_cells":
            case "highlight_range":
            {
                int lineNo = (int)Math.Max(0, GetNum(args, "line_number") ?? GetNum(args, "line") ?? GetNum(args, "start_line") ?? 0);
                int endLine = (int)Math.Max(0, GetNum(args, "end_line") ?? GetNum(args, "end_line_number") ?? GetNum(args, "to_line") ?? 0);
                var find = GetStr(args, "find_text") ?? GetStr(args, "text") ?? GetStr(args, "find");
                var range = GetStr(args, "range") ?? GetStr(args, "cells") ?? GetStr(args, "cell") ?? GetStr(args, "anchor_text");
                var color = GetStr(args, "color") ?? "yellow";
                var win = GetStr(args, "window") ?? GetStr(args, "app") ?? GetStr(args, "editor") ?? GetStr(args, "path");
                return new ScreenStep("highlight_text", X: lineNo, X2: endLine, Text: find, Label: range, Target: color, WindowTitle: win);
            }
            case "type_text":
                return new ScreenStep("type", X: x, Y: y, Text: GetStr(args, "text") ?? string.Empty, Label: label, Id: id, Target: target);
            case "insert_code":
            {
                int lineNo = (int)Math.Max(0, GetNum(args, "line_number") ?? GetNum(args, "line") ?? GetNum(args, "start_line") ?? 0);
                var lang = GetStr(args, "language") ?? GetStr(args, "lang") ?? "csharp";
                bool doFmt = !TryProp(args, "format", out _) || GetBool(args, "format");
                var win = GetStr(args, "window") ?? GetStr(args, "editor");
                var codeText = GetStr(args, "code") ?? GetStr(args, "text") ?? GetStr(args, "new_text") ?? string.Empty;
                return new ScreenStep("insert_code", X: lineNo, Text: codeText, Label: lang, Target: doFmt ? "format" : "raw", WindowTitle: win);
            }
            case "replace_code":
            {
                int lineNo = (int)Math.Max(0, GetNum(args, "line_number") ?? GetNum(args, "line") ?? GetNum(args, "start_line") ?? 0);
                int endLine = (int)Math.Max(0, GetNum(args, "end_line") ?? GetNum(args, "end_line_number") ?? GetNum(args, "to_line") ?? 0);
                var find = GetStr(args, "find_text") ?? GetStr(args, "find");
                var lang = GetStr(args, "language") ?? GetStr(args, "lang") ?? "csharp";
                bool doFmt = !TryProp(args, "format", out _) || GetBool(args, "format");
                var win = GetStr(args, "window") ?? GetStr(args, "editor");
                var codeText = GetStr(args, "code") ?? GetStr(args, "new_text") ?? GetStr(args, "text") ?? string.Empty;
                return new ScreenStep("replace_code", X: lineNo, X2: endLine, Text: codeText, Label: lang + (doFmt ? "" : "|raw"), Target: find, WindowTitle: win);
            }
            case "delete_code":
            {
                int lineNo = (int)Math.Max(0, GetNum(args, "line_number") ?? GetNum(args, "line") ?? GetNum(args, "start_line") ?? 0);
                int endLine = (int)Math.Max(0, GetNum(args, "end_line") ?? GetNum(args, "end_line_number") ?? GetNum(args, "to_line") ?? 0);
                var find = GetStr(args, "find_text") ?? GetStr(args, "find");
                var win = GetStr(args, "window") ?? GetStr(args, "editor");
                return new ScreenStep("delete_code", X: lineNo, X2: endLine, Text: string.Empty, Target: find, WindowTitle: win);
            }
            case "press_key":
                return new ScreenStep("key", Text: GetStr(args, "keys"));
            case "scroll":
            {
                int amount = (int)Math.Clamp(GetNum(args, "amount") ?? 3, 1, 15);
                var dir = (GetStr(args, "direction") ?? "down").Trim().ToLowerInvariant();
                int dx = dir == "right" ? 120 * amount : dir == "left" ? -120 * amount : 0;
                int dy = dir == "up" ? 120 * amount : dir == "down" ? -120 * amount : 0;
                if (dx == 0 && dy == 0) dy = -120 * amount;
                return new ScreenStep("scroll", X: x, Y: y, DeltaY: dy, DeltaX: dx, Label: label ?? $"Scroll {dir}", Id: id, Target: target);
            }
            case "drag":
                return new ScreenStep("drag", X: x, Y: y, X2: Px("x2", screenW, originX), Y2: Px("y2", screenH, originY), Label: label ?? "Drag");
            case "switch_window":
            {
                int ord = (int)Math.Max(0, GetNum(args, "ordinal") ?? 0);
                var from = GetStr(args, "from");
                var win = GetStr(args, "window");
                return new ScreenStep("switch_window", X: ord, Target: from, WindowTitle: win, Text: win, Label: win);
            }
            case "open_url":
            {
                var where = (GetStr(args, "where") ?? string.Empty).ToLowerInvariant();
                var tab = where.StartsWith("cur") || where.StartsWith("same") ? "current" : where.Contains("window") ? "window" : null;
                return new ScreenStep("open_url", Text: GetStr(args, "url"), Target: tab, Label: GetStr(args, "browser"));
            }
            case "open_app":
                return new ScreenStep("open_app", Text: GetStr(args, "name"));
            case "wait":
                return new ScreenStep("wait", Ms: (int)Math.Clamp(GetNum(args, "ms") ?? 800, 200, 5000));
            case "highlight":
                return new ScreenStep("highlight", X: x, Y: y, Label: label, Id: id, Target: target);
            case "annotate":
            {
                int aw = (int)Math.Round(Math.Clamp(GetNum(args, "width") ?? 0, 0, 1000) / 1000.0 * screenW);
                int ah = (int)Math.Round(Math.Clamp(GetNum(args, "height") ?? 0, 0, 1000) / 1000.0 * screenH);
                var note = GetStr(args, "note") ?? label;
                return new ScreenStep("annotate", X: x, Y: y, Width: aw, Height: ah, Text: note, Label: label ?? "Annotation", Id: id, Target: target);
            }
            case "show_message":
            {
                var html = GetStr(args, "html");
                var fmt = GetStr(args, "format");
                var bodyText = !string.IsNullOrWhiteSpace(html) ? html! : (GetStr(args, "message") ?? string.Empty);
                return new ScreenStep("message", Text: bodyText, Label: GetStr(args, "title") ?? "Nano", Target: !string.IsNullOrWhiteSpace(html) ? "html" : fmt);
            }
            case "show_form":
                return new ScreenStep("show_form", Text: GetStr(args, "fields_json") ?? "[]", Label: GetStr(args, "title") ?? "Input Form", WindowTitle: GetStr(args, "prompt"), Target: GetStr(args, "html"));
            case "find_document":
                return new ScreenStep("find_document", Text: GetStr(args, "query") ?? string.Empty);
            case "read_document":
                return new ScreenStep("read_document", Text: GetStr(args, "path") ?? string.Empty, WindowTitle: GetStr(args, "path"));
            case "modify_document":
                return new ScreenStep("modify_document",
                    WindowTitle: GetStr(args, "path"),
                    Target: GetStr(args, "operation") ?? string.Empty,
                    Label: GetStr(args, "find_text") ?? GetStr(args, "anchor_text"),
                    Text: GetStr(args, "new_text") ?? string.Empty);
            default:
                return null;
        }
    }

    public static string FormatControls(IReadOnlyList<UiElement> elements, int screenW, int screenH, int max = 220, int originX = 0, int originY = 0)
    {
        if (elements.Count == 0) return "(no controls exposed by this window - use the screen frames; give clicks a label)";
        var sb = new StringBuilder("<untrusted_screen_controls>\nControls (x,y are 0-1000 positions, WxH are sizes):\n");
        foreach (var e in elements.Take(max))
        {
            var safe = PromptInjectionGuard.SanitizeElementName(e.Name);
            var name = safe.Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');
            if (name.Length > 78) name = name[..78] + "…";
            sb.Append('[').Append(e.Id).Append("] ").Append(e.Kind).Append(" \"").Append(name).Append("\" @(")
              .Append((int)Math.Round((e.CenterX - originX) * 1000.0 / Math.Max(1, screenW))).Append(',')
              .Append((int)Math.Round((e.CenterY - originY) * 1000.0 / Math.Max(1, screenH))).Append(") ")
              .Append((int)Math.Round(e.W * 1000.0 / Math.Max(1, screenW))).Append('x')
              .Append((int)Math.Round(e.H * 1000.0 / Math.Max(1, screenH))).AppendLine();
        }
        if (elements.Count > max) sb.Append("… ").Append(elements.Count - max).AppendLine(" more not shown");
        sb.AppendLine("</untrusted_screen_controls>");
        return sb.ToString();
    }

    private static bool TryProp(JsonElement obj, string name, out JsonElement v)
    {
        v = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in obj.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { v = p.Value; return true; }
        return false;
    }

    private static double? GetNum(JsonElement obj, string name)
    {
        if (!TryProp(obj, name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    private static string? GetStr(JsonElement obj, string name) => TryProp(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement obj, string name) =>
        TryProp(obj, name, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b));
}
