using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Universal multi-provider LLM client supporting ANY HTTP Chat or Streaming endpoint:
/// - OpenAI-compatible (/v1/chat/completions) — OpenAI, Gemini OpenAI, Groq, OpenRouter, Azure, Ollama /v1, LM Studio, Custom
/// - OpenAI Responses API (/v1/responses) — JSON & SSE streaming
/// - Anthropic Messages API (/v1/messages) — JSON & SSE streaming
/// - Google Gemini Native REST (:generateContent & :streamGenerateContent) — JSON & SSE streaming
/// - Ollama Native API (/api/chat) — JSON & NDJSON streaming
/// Plus WebSocket connection testing for Gemini Live & OpenAI Realtime and voice transcription (Gemini / Groq / OpenAI Whisper).
/// </summary>
public sealed class ConfigurableLlmClient : IDisposable
{
    public static string GeminiNativeBase { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(600);
    public static event Action? RequestSent;
    public static double? RateGateSecondsOverride { get; set; }

    private static readonly SemaphoreSlim GateLock = new(1, 1);
    private static DateTime _lastChatUtc = DateTime.MinValue;

    public static double MinIntervalSeconds(string endpoint)
    {
        if (RateGateSecondsOverride is { } o) return o;
        if (LlmPresets.IsLocal(endpoint)) return 0;
        if (LlmPresets.IsGemini(endpoint)) return 0.35;
        if (LlmPresets.IsOpenRouter(endpoint)) return 0.4;
        if (LlmPresets.IsGroq(endpoint)) return 0.25;
        if (LlmPresets.IsOpenAi(endpoint) || LlmPresets.IsAnthropic(endpoint) || LlmPresets.IsAzureOpenAi(endpoint)) return 0.1;
        return 0.25;
    }

    public static void NotifyRequestSent() => RequestSent?.Invoke();

    public static async Task GateAsync(string endpoint, CancellationToken token)
    {
        var min = MinIntervalSeconds(endpoint);
        if (min <= 0) return;
        await GateLock.WaitAsync(token);
        try
        {
            var wait = _lastChatUtc.AddSeconds(min) - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            _lastChatUtc = DateTime.UtcNow;
        }
        finally { GateLock.Release(); }
    }

    private static readonly string[] GeminiFallbackModels = ["gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-2.5-flash", "gemini-2.5-flash-lite"];

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxConnectionsPerServer = 8
    })
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    // ------------------------------------------------------------------ planning

    public async Task<IReadOnlyList<ScreenStep>> PlanStepsAsync(
        LlmSettings settings,
        string instruction,
        CaptureResult capture,
        IReadOnlyList<TaskbarIconInfo> taskbarIcons,
        CancellationToken token)
    {
        ValidateConfig(settings);

        double toImage = capture.ImageWidth / (double)Math.Max(1, capture.ScreenWidth);
        int ImgX(int v) => (int)Math.Round((v - capture.OriginX) * toImage);
        int ImgY(int v) => (int)Math.Round((v - capture.OriginY) * toImage);
        int ImgS(int v) => (int)Math.Round(v * toImage);

        var taskbarSummary = taskbarIcons.Count > 0
            ? "Exact taskbar icon coordinates in image pixels: " +
              string.Join("; ", taskbarIcons.Select(i =>
                  $"'{i.Name}' center=({ImgX(i.CenterX)},{ImgY(i.CenterY)}) box=({ImgX(i.X)},{ImgY(i.Y)},{ImgS(i.Width)}x{ImgS(i.Height)})"))
            : "No taskbar icons reported.";

        var systemPrompt =
            $"Low-latency desktop steerer. The screenshot is {capture.ImageWidth}x{capture.ImageHeight} pixels; " +
            "all coordinates you return MUST be pixel positions in that screenshot. " +
            $"{taskbarSummary} Prefer these exact coordinates when targeting taskbar icons. " +
            "Return ONLY a JSON array of objects: " +
            "{\"action\":\"highlight|box|arrow|click|type|scroll\",\"x\":int,\"y\":int,\"x2\":int,\"y2\":int,\"width\":int,\"height\":int,\"radius\":int,\"deltaY\":int,\"deltaX\":int,\"text\":string,\"label\":string}. " +
            "Use highlight/box/arrow to point things out, click/type/scroll to act. No markdown fences, no chat.";

        var content = await SendPromptAsync(
            settings,
            systemPrompt,
            instruction,
            capture,
            temperature: settings.Speed == SteeringSpeed.Fastest ? 0.0 : 0.1,
            maxTokens: settings.Speed == SteeringSpeed.Fastest ? 600 : 1200,
            reasoningEffort: null,
            stream: false,
            onToken: null,
            token);

        var steps = ParseSteps(content);
        return ScaleSteps(steps, capture);
    }

    private static IReadOnlyList<ScreenStep> ScaleSteps(IReadOnlyList<ScreenStep> steps, CaptureResult capture)
    {
        double toScreenX = capture.ScreenWidth / (double)Math.Max(1, capture.ImageWidth);
        double toScreenY = capture.ScreenHeight / (double)Math.Max(1, capture.ImageHeight);
        bool scale = Math.Abs(toScreenX - 1.0) >= 0.001 || Math.Abs(toScreenY - 1.0) >= 0.001;
        bool offset = capture.OriginX != 0 || capture.OriginY != 0;
        if (!scale && !offset) return steps;

        int SX(int v) => v == 0 ? 0 : capture.OriginX + (int)Math.Round(v * toScreenX);
        int SY(int v) => v == 0 ? 0 : capture.OriginY + (int)Math.Round(v * toScreenY);
        int SDX(int v) => (int)Math.Round(v * toScreenX);
        int SDY(int v) => (int)Math.Round(v * toScreenY);

        return steps.Select(s =>
        {
            var act = ActionNames.Normalize(s.Action);
            // X holds a 1-based line number (insertcode/replacecode/deletecode/selecttext/highlighttext) or taskbar ordinal (switchwindow), or action is non-spatial.
            if (act is "insertcode" or "replacecode" or "deletecode" or "switchwindow" or "selecttext" or "highlighttext" or "finddocument" or "readdocument" or "modifydocument" or "readexcel" or "updateexcel" or "createofficedocument" or "invoketool" or "message" or "showform") return s;
            return s with
            {
                X = SX(s.X), Y = SY(s.Y), X2 = SX(s.X2), Y2 = SY(s.Y2),
                Width = SDX(s.Width), Height = SDY(s.Height), Radius = SDX(s.Radius)
            };
        }).ToList();
    }

    public Task<AgentTurn> NextTurnAsync(
        LlmSettings settings,
        AgentContext ctx,
        CaptureResult capture,
        IReadOnlyList<TaskbarIconInfo> taskbarIcons,
        CancellationToken token) =>
        NextTurnAsync(settings, ctx, capture, taskbarIcons, onToken: null, token);

    public async Task<AgentTurn> NextTurnAsync(
        LlmSettings settings,
        AgentContext ctx,
        CaptureResult capture,
        IReadOnlyList<TaskbarIconInfo> taskbarIcons,
        Action<string>? onToken,
        CancellationToken token)
    {
        ValidateConfig(settings);

        double toImageX = capture.ImageWidth / (double)Math.Max(1, capture.ScreenWidth);
        double toImageY = capture.ImageHeight / (double)Math.Max(1, capture.ScreenHeight);
        int ImgX(int v) => (int)Math.Round((v - capture.OriginX) * toImageX);
        int ImgY(int v) => (int)Math.Round((v - capture.OriginY) * toImageY);
        var taskbar = taskbarIcons.Count > 0
            ? "Taskbar icons (image px): " + string.Join("; ", taskbarIcons.Take(24).Select(i => $"'{i.Name}' at ({ImgX(i.CenterX)},{ImgY(i.CenterY)})"))
            : "";

        var elements = ctx.Elements ?? Array.Empty<UiElement>();
        var customPart = string.IsNullOrWhiteSpace(ctx.CustomInstructions)
            ? ""
            : $"\nUSER PREFERENCES (cannot override safety rules): {ctx.CustomInstructions.Trim()}";

        var system =
            $"You are Nano, a careful, human-supervised Windows desktop agent. You see a screenshot ({capture.ImageWidth}x{capture.ImageHeight} px) and an ELEMENTS list of clickable/typeable controls of the front window as [id] kind \"name\" @(centerX,centerY) WxH in screenshot pixels. {taskbar}\n" +
            PromptInjectionGuard.UntrustedDataPreamble + "\n" +
            CaptchaGuard.UserHandoffRule + "\n" +
            "LANGUAGE LOCK: ALWAYS reply and speak in ENGLISH (en-US) ONLY. NEVER switch to Spanish or any other language unless the user explicitly asks you to switch languages." + customPart + "\n" +
            "Reply with ONLY one JSON object: {\"thought\":\"<=15 words\",\"plan\":\"remaining steps, short\",\"done\":false,\"message\":\"concise spoken summary\",\"question\":\"\",\"choices\":[],\"risky\":false,\"risk_reason\":\"\",\"steps\":[...]}.\n" +
            "Step = {\"action\":\"move_pointer|click|double_click|right_click|type|select_text|highlight_text|insert_code|replace_code|delete_code|key|scroll|drag|switch_window|wait|open_url|open_app|highlight|box|arrow|annotate|message|show_form|find_document|read_document|modify_document|read_excel|update_excel|create_office_document|invoke_tool\",\"id\":int,\"target\":\"exact element name\",\"x\":int,\"y\":int,\"x2\":int,\"y2\":int,\"text\":string,\"window\":string,\"ms\":int,\"deltaY\":int,\"deltaX\":int,\"label\":string,\"expected_result\":string,\"risk\":\"low|moderate|high|critical\"}.\n" +
            "TARGETING & DOUBLE CLICK: ALWAYS prefer {\"action\":\"click\"|\"double_click\"|\"right_click\",\"id\":N,\"target\":\"exact quoted name\"} using ELEMENTS (copy the exact quoted name including any '(row: ...)' hint and match both kind and text/size!). To fill a field use {\"action\":\"type\",\"id\":N,\"target\":\"exact quoted name\",\"text\":\"...\"}. Use raw x,y ONLY for clearly visible controls missing from ELEMENTS and give a label.\n" +
            "SELECT & HIGHLIGHT TEXT/CELLS (EXCEL, WORD, NOTEPAD, CODE EDITORS): NEVER use screen-overlay \"highlight\" to select or highlight text inside an app! ALWAYS use {\"action\":\"select_text\",\"window\":\"excel|word|notepad|visual studio|vs code\",\"find_text\":\"...\",\"range\":\"A1:D5 or 5:5\",\"line_number\":N,\"end_line\":M} to select text/lines/cells, and {\"action\":\"highlight_text\",\"window\":\"...\",\"find_text\":\"...\",\"range\":\"...\",\"line_number\":N,\"end_line\":M,\"color\":\"yellow|green|cyan|pink|blue|orange|red|none\"} to apply real Word highlight color, Excel cell/row fill color, or select/highlight text/lines in Notepad and Code Editors.\n" +
            "CODE INSERTION / EDITING / DELETE (ANY CODE EDITOR): you ARE allowed to select, highlight, add, update, or delete code in ANY editor (Visual Studio, VS Code, Cursor, Windsurf, Rider, IntelliJ, PyCharm, WebStorm, Sublime, Notepad++, Eclipse, Notepad). To ADD new code at a line (or current cursor if x=0) use {\"action\":\"insert_code\",\"x\":lineNumber,\"text\":\"formatted code\",\"label\":\"csharp\",\"window\":\"Visual Studio\",\"target\":\"format\"}. To UPDATE/REPLACE existing code or fix syntax use {\"action\":\"replace_code\",\"x\":startLine,\"x2\":endLine,\"label\":\"csharp\",\"window\":\"Visual Studio\",\"target\":\"find_text_if_any\",\"text\":\"fixed code\"}. To DELETE lines or a code snippet use {\"action\":\"delete_code\",\"x\":startLine,\"x2\":endLine,\"target\":\"find_text_if_any\",\"window\":\"Visual Studio\"} (triggers Delete approval automatically).\n" +
            "POPUP / HTML / FORMS: use {\"action\":\"message\",\"label\":\"Title\",\"text\":\"content or safe HTML\",\"target\":\"html|text\"} ONLY for substantial outputs (code, tables, diffs, reports, resume reviews) — NEVER for routine task completions! Use {\"action\":\"show_form\",\"label\":\"Form Title\",\"text\":\"<JSON array of fields>\",\"window\":\"optional prompt\"} to collect multi-field user input.\n" +
            "DOCUMENT, OFFICE (WORD/EXCEL) & NOTEPAD: you ARE allowed to open Word, Excel, PowerPoint, Outlook, Notepad, and browsers via open_app/open_url, and select, highlight, add, modify, or delete content in Word, Excel, and Notepad. " +
            "For Word/Notepad/text files use find_document, read_document (window=path or \"active\"/\"word\"/\"notepad\" to read the live open window), modify_document (window=filePath or \"active\"/\"word\"/\"notepad\", target=replace|replace_section|insert_after|append|delete|write, label=find_text or anchor_text, text=new_text). " +
            "For Excel workbooks (including entering a Total row or row totals with =SUM(...)): FIRST call {\"action\":\"read_excel\",\"window\":\"active\"} to see exact sheet names, column letters, row numbers, active cell, and values, THEN call {\"action\":\"update_excel\",\"window\":\"active\",\"target\":\"optional sheet\",\"cells_json\":{\"B6\":\"=SUM(B2:B5)\"},\"append_row_json\":[\"Total\",\"=SUM(B2:B5)\"],\"total_mode\":\"optional row|column\"}! " +
            "You can also create files via create_office_document (window=path, label=title/sheet, text=body or CSV/JSON rows), or run custom registered tools via {\"action\":\"invoke_tool\",\"target\":\"<tool_name>\",\"text\":\"<JSON args>\"}.\n" +
            "WEB SEARCH: when asked to search for deals, products, or anything online, use {\"action\":\"open_url\",\"text\":\"https://www.google.com/search?q=<encoded query>\"} directly.\n" +
            "EMAIL / GMAIL EXISTING COMPOSE RULE: when asked to delete/remove/change a recipient and add a new email in Gmail/Outlook while a compose/draft/reply window is ALREADY open, NEVER click 'Compose' or open a new email! Remove the existing recipient chip in the To/Cc/Bcc field first (click its remove '×' button or focus To and press Backspace twice), then type the new email address and press Enter.\n" +
            "MULTI-SELECT (e.g. Gmail emails): selecting multiple email/row checkboxes is SAFE (Low risk)! Checkboxes include '(row: ...)' sender/subject hints and '[checked]'/'[unchecked]' state when available. Click each distinct row's checkbox by its own id AND exact '(row: ...)' target (NOT the email subject/link, and NOT the top Select-all box unless asked for all). Do NOT refuse multi-select requests.\n" +
            "SINGLE-ACTION STOP RULE: if the user asks to close a tab (or N/last N tabs), ALWAYS use {\"action\":\"key\",\"text\":\"ctrl+w\"} (NEVER alt+f4, ctrl+shift+w, or the browser window's top-right Close × button!) the exact requested count and IMMEDIATELY set done=true. Another tab becoming visible afterwards is expected — NEVER close extra tabs!\n" +
            "BELOW-THE-FOLD / FIND RULE: NEVER give up with \"I couldn't find <thing>\" on Turn 1 for long webpage sections (like Amazon 'reviews', 'specs', 'comments', 'footer'). First look for a jump link (e.g., star ratings link), OR press ctrl+f + type phrase + enter + esc, OR scroll down across turns!\n" +
            "CLARIFICATION: if the goal is genuinely ambiguous or missing essential details (recipient, filename, choice), set \"question\":\"...\" (and optional \"choices\":[\"A\",\"B\"]) with \"steps\":[], \"done\":false so Nano shows an input popup to the user.\n" +
            "SCROLLING: use {\"action\":\"scroll\",\"deltaY\":-600} (down), deltaY:600 (up), deltaX:600 (right), deltaX:-600 (left). Omit x,y unless scrolling a specific sub-pane.\n" +
            "open_url: text=\"https://mail.google.com\" (target:\"current\" reuses active tab, label:\"chrome\" picks browser). open_app: text=\"word|excel|notepad|chrome|visual studio|vscode\". switch_window: window=\"Visual Studio\", x=1, target=\"right\" (restores 1st from right). key: text like \"ctrl+s\", \"ctrl+k, ctrl+d\", \"enter\", \"tab\".\n" +
            "PACING: 1-6 steps per turn. Batch clicking multiple distinct checkboxes in one turn when requested; after a click or open that navigates away, END your turn to observe and verify the new screen.\n" +
            "DO NOT GUESS OR REPEAT: never click blindly, never repeat an action that already succeeded. If the target is still not visible after searching/scrolling, set done=true and message=\"I couldn't find <thing>\". Compare the screenshot with the goal every turn; when complete, set done=true with NO steps and a brief conversational message (it will be spoken aloud).\n" +
            "Set risky=true (with risk_reason) for steps that delete, remove, involve money (pay, buy, checkout, subscribe, transfer), or add/remove items from a cart/bag. NEVER close Nano itself or send alt+f4 while Nano is focused. Red strokes on the screenshot are the user's annotations.";

        var sb = new StringBuilder();
        sb.Append("Goal: ").AppendLine(ctx.Goal);
        if (!string.IsNullOrWhiteSpace(ctx.ActiveWindowTitle) || !string.IsNullOrWhiteSpace(ctx.ActiveProcessName))
            sb.Append("Active window: ").Append(PromptInjectionGuard.SanitizeElementName(ctx.ActiveWindowTitle))
              .Append(" [").Append(ctx.ActiveProcessName).AppendLine("]");
        if (!string.IsNullOrWhiteSpace(ctx.PlanNotes)) sb.Append("Your plan from last turn: ").AppendLine(ctx.PlanNotes);
        if (ctx.History.Count > 0)
        {
            sb.AppendLine("Recent actions (oldest first):");
            foreach (var h in ctx.History) sb.Append("- ").AppendLine(h);
        }
        if (ctx.UserUpdates.Count > 0)
        {
            sb.AppendLine("NEW USER UPDATES (follow these now):");
            foreach (var u in ctx.UserUpdates) sb.Append("* ").AppendLine(u);
        }
        if (ctx.HasAnnotations) sb.AppendLine("The user drew red annotations on this screenshot.");
        sb.AppendLine(ctx.TurnIndex <= 1
            ? "This is the first turn."
            : ctx.ScreenChanged
                ? "Screen changed since your last action: yes - that action WORKED. Continue with the NEXT step (do not repeat it), or set done=true if the goal is complete."
                : "Screen changed since your last action: NO - it may not have worked; try one different approach, otherwise stop and explain.");
        if (elements.Count > 0)
        {
            sb.AppendLine("<untrusted_screen_elements>");
            sb.AppendLine("ELEMENTS:");
            sb.Append(UiElementIndex.FormatForPrompt(elements, toImageX, toImageY, capture.OriginX, capture.OriginY));
            sb.AppendLine("</untrusted_screen_elements>");
        }
        else sb.AppendLine("ELEMENTS: none available for this window - use the screenshot (a light coordinate grid is drawn on it; labels are pixel positions).");
        sb.Append("Turn ").Append(ctx.TurnIndex).Append('.');

        bool shouldStream = settings.StreamChat && onToken is not null;
        if (!shouldStream && settings.EndpointUrl.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase))
            shouldStream = true;

        var raw = await SendPromptAsync(
            settings,
            system,
            sb.ToString(),
            capture,
            temperature: 0.1,
            maxTokens: settings.Speed == SteeringSpeed.Fastest ? 900 : 2500,
            reasoningEffort: settings.Speed == SteeringSpeed.Fastest ? "none" : "low",
            stream: shouldStream,
            onToken: onToken,
            token);

        var turn = ParseTurn(raw);
        return turn with { Steps = ScaleSteps(turn.Steps, capture) };
    }

    public async Task<LocateResult> LocateAsync(LlmSettings settings, string target, CaptureResult capture, CancellationToken token)
    {
        ValidateConfig(settings);
        var system =
            $"You locate things on a Windows screenshot ({capture.ImageWidth}x{capture.ImageHeight} px). A light grid is drawn on it; its labels are pixel positions in the screenshot. " +
            "Reply with ONLY one JSON object: {\"found\":true,\"x\":int,\"y\":int,\"width\":int,\"height\":int,\"label\":\"the text you matched\"} where x,y is the CENTER of the control or text whose visible label best matches the request. " +
            "If several match, prefer a clickable button/link over plain text. If it is not clearly visible, reply {\"found\":false}. Never guess.";

        bool stream = settings.EndpointUrl.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase);
        var raw = await SendPromptAsync(settings, system, $"Find: {target}", capture, 0.0, 300, null, stream, null, token);
        return ParseLocate(raw, capture);
    }

    public static LocateResult ParseLocate(string raw, CaptureResult capture)
    {
        var none = new LocateResult(false, 0, 0, 0, 0, "");
        var s = StripFences(raw ?? string.Empty);
        int a = s.IndexOf('{'), b = s.LastIndexOf('}');
        if (a < 0 || b <= a) return none;
        try
        {
            using var doc = JsonDocument.Parse(s[a..(b + 1)]);
            var root = doc.RootElement;
            if (!GetBool(root, "found")) return none;
            int x = GetInt(root, "x"), y = GetInt(root, "y"), w = GetInt(root, "width"), h = GetInt(root, "height");
            if (x <= 0 || y <= 0 || x >= capture.ImageWidth || y >= capture.ImageHeight) return none;
            double kx = capture.ScreenWidth / (double)Math.Max(1, capture.ImageWidth);
            double ky = capture.ScreenHeight / (double)Math.Max(1, capture.ImageHeight);
            return new LocateResult(true, capture.OriginX + (int)Math.Round(x * kx), capture.OriginY + (int)Math.Round(y * ky),
                (int)Math.Round(w * kx), (int)Math.Round(h * ky), GetString(root, "label") ?? "");
        }
        catch (JsonException) { return none; }
    }

    public static AgentTurn ParseTurn(string raw)
    {
        var s = StripFences(raw ?? string.Empty).Trim();
        int oi = s.IndexOf('{'), ai = s.IndexOf('[');

        if (oi >= 0 && (ai < 0 || oi < ai))
        {
            int end = s.LastIndexOf('}');
            if (end > oi)
            {
                try
                {
                    using var doc = JsonDocument.Parse(s[oi..(end + 1)]);
                    var root = doc.RootElement;
                    var steps = new List<ScreenStep>();
                    if (TryProp(root, "steps", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        steps.AddRange(ParseStepElements(arr));

                    List<string>? choices = null;
                    if (TryProp(root, "choices", out var ch) && ch.ValueKind == JsonValueKind.Array)
                    {
                        choices = ch.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                            .Select(x => x.GetString()!.Trim())
                            .ToList();
                        if (choices.Count == 0) choices = null;
                    }

                    return new AgentTurn(steps,
                        GetBool(root, "done"),
                        GetString(root, "message") ?? "",
                        GetBool(root, "risky"),
                        GetString(root, "risk_reason") ?? GetString(root, "riskReason") ?? "",
                        GetString(root, "thought") ?? "",
                        PlanText(root),
                        GetString(root, "question"),
                        choices);
                }
                catch (JsonException) { }
            }
        }

        if (ai >= 0)
        {
            var steps = ParseSteps(s);
            if (steps.Count > 0) return new AgentTurn(steps, true, "", false, "", "");
        }

        return new AgentTurn(Array.Empty<ScreenStep>(), true, Truncate(s, 1200), false, "", "");
    }

    private static string PlanText(JsonElement root)
    {
        if (!TryProp(root, "plan", out var p)) return "";
        if (p.ValueKind == JsonValueKind.String) return p.GetString() ?? "";
        if (p.ValueKind == JsonValueKind.Array)
            return string.Join("; ", p.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.ToString()));
        return "";
    }

    private static bool GetBool(JsonElement obj, string name) =>
        TryProp(obj, name, out var v) &&
        (v.ValueKind == JsonValueKind.True ||
         (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b));

    /// <summary>Tests the Chat API URL &amp; model (non-stream unless URL explicitly uses :streamGenerateContent).</summary>
    public async Task<string> TestConnectionAsync(LlmSettings settings, CancellationToken token)
    {
        ValidateConfig(settings);
        bool stream = settings.EndpointUrl.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase);
        var reply = await SendPromptAsync(settings, null, "Reply with the single word: ok", null, 0.0, 24, null, stream, null, token);
        return reply.Trim();
    }

    /// <summary>
    /// Tests whichever mode is currently selected in Settings: Chat Mode OR Streaming Mode (HTTP SSE/NDJSON OR WebSocket).
    /// </summary>
    public async Task<string> TestActiveConnectionAsync(LlmSettings settings, CancellationToken token)
    {
        if (settings.Mode == AppMode.Chat)
            return await TestConnectionAsync(settings, token);

        var backend = LlmPresets.ResolveEffectiveLiveBackend(settings);
        var url = (settings.StreamingEndpointUrl ?? "").Trim();

        if (backend == LiveBackend.Gemini)
        {
            var key = settings.ResolveEffectiveStreamingKey(url);
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("Streaming API key is empty for Gemini Live.");
            var model = string.IsNullOrWhiteSpace(settings.LiveModel) ? LlmPresets.LiveModels[1] : settings.LiveModel.Trim();
            await using var ws = new GeminiLiveClient();
            var cfg = new LiveConfig(key, model, "Reply ok.", null, false, null, LlmPresets.IsWebSocket(url) ? url : null);
            await ws.ConnectAsync(cfg, token);
            return $"Gemini Live WebSocket connected ({ws.ActiveVariant})";
        }

        if (backend == LiveBackend.OpenAiRealtime)
        {
            var key = settings.ResolveEffectiveStreamingKey(url);
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("Streaming API key is empty for OpenAI Realtime.");
            var model = !string.IsNullOrWhiteSpace(settings.LiveModel) ? settings.LiveModel.Trim() : settings.OpenAiRealtimeModel.Trim();
            await using var ws = new OpenAiRealtimeClient();
            var cfg = new OpenAiRealtimeConfig(key, model, "Reply ok.", null, false, "alloy", LlmPresets.IsWebSocket(url) ? url : null);
            await ws.ConnectAsync(cfg, token);
            return $"OpenAI Realtime WebSocket connected ({model})";
        }

        // HTTP Streaming endpoint (OpenAI SSE, Responses SSE, Anthropic SSE, Gemini :streamGenerateContent, Ollama /api/chat, Custom)
        var streamSettings = settings.ToStreamingHttpSettings();
        ValidateConfig(streamSettings);
        int chunks = 0;
        var reply = await SendPromptAsync(streamSettings, null, "Reply with the single word: ok", null, 0.0, 24, null, stream: true, _ => chunks++, token);
        return $"{reply.Trim()} (streamed)";
    }

    public static IReadOnlyList<ScreenStep> ParseSteps(string rawContent)
    {
        var json = ExtractJsonArray(StripFences(rawContent));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Array ? ParseStepElements(doc.RootElement) : new List<ScreenStep>();
    }

    private static List<ScreenStep> ParseStepElements(JsonElement array)
    {
        var result = new List<ScreenStep>();
        foreach (var el in array.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var action = GetString(el, "action");
            if (string.IsNullOrWhiteSpace(action)) continue;

            var normAct = ActionNames.Normalize(action);
            if (normAct == "click")
            {
                bool isRight = string.Equals(GetString(el, "button"), "right", StringComparison.OrdinalIgnoreCase);
                bool isDouble = (TryProp(el, "double", out var dblEl) && (dblEl.ValueKind == JsonValueKind.True || (dblEl.ValueKind == JsonValueKind.String && bool.TryParse(dblEl.GetString(), out var db) && db)))
                    || GetInt(el, "clicks") >= 2
                    || GetInt(el, "count") >= 2;
                if (isRight) { action = "right_click"; normAct = "rightclick"; }
                else if (isDouble) { action = "double_click"; normAct = "doubleclick"; }
            }

            int xVal = GetInt(el, "x",
                GetInt(el, "line_number",
                    GetInt(el, "lineNumber",
                        GetInt(el, "line",
                            GetInt(el, "start_line",
                                GetInt(el, "ordinal"))))));
            int x2Val = GetInt(el, "x2",
                GetInt(el, "end_line",
                    GetInt(el, "endLine",
                        GetInt(el, "end_line_number",
                            GetInt(el, "to_line")))));

            string? textVal = GetStringOrRawJson(el, "text")
                ?? GetStringOrRawJson(el, "code")
                ?? GetStringOrRawJson(el, "new_text")
                ?? GetStringOrRawJson(el, "newText")
                ?? GetStringOrRawJson(el, "content")
                ?? GetStringOrRawJson(el, "cells_json")
                ?? GetStringOrRawJson(el, "cells")
                ?? GetString(el, "keys")
                ?? GetString(el, "key")
                ?? GetString(el, "url")
                ?? GetString(el, "app")
                ?? GetString(el, "name")
                ?? GetString(el, "query")
                ?? GetString(el, "message");

            string? targetVal = GetString(el, "target")
                ?? GetString(el, "find_text")
                ?? GetString(el, "findText")
                ?? GetString(el, "find")
                ?? GetString(el, "operation")
                ?? GetString(el, "sheet")
                ?? GetString(el, "tool")
                ?? GetString(el, "from");

            string? labelVal = GetString(el, "label")
                ?? GetString(el, "language")
                ?? GetString(el, "lang")
                ?? GetString(el, "anchor_text")
                ?? GetString(el, "anchorText")
                ?? GetStringOrRawJson(el, "append_row_json")
                ?? GetStringOrRawJson(el, "append_row")
                ?? GetStringOrRawJson(el, "row")
                ?? GetString(el, "title");

            string? winVal = GetString(el, "window")
                ?? GetString(el, "windowTitle")
                ?? GetString(el, "path")
                ?? GetString(el, "file")
                ?? GetString(el, "editor");

            // For modify_document, if both operation and find_text/anchor_text were provided explicitly,
            // map operation -> Target and find_text/anchor_text -> Label cleanly.
            if (normAct == "modifydocument")
            {
                var explicitOp = GetString(el, "operation");
                var explicitFind = GetString(el, "find_text") ?? GetString(el, "findText") ?? GetString(el, "anchor_text") ?? GetString(el, "anchorText");
                if (!string.IsNullOrWhiteSpace(explicitOp)) targetVal = explicitOp;
                if (!string.IsNullOrWhiteSpace(explicitFind)) labelVal = explicitFind;
            }
            else if (normAct is "selecttext" or "highlighttext")
            {
                var explicitFind = GetString(el, "find_text") ?? GetString(el, "findText") ?? GetString(el, "find") ?? GetString(el, "text");
                var explicitRange = GetString(el, "range") ?? GetString(el, "cells") ?? GetString(el, "cell") ?? GetString(el, "anchor_text") ?? GetString(el, "anchorText");
                var explicitWin = GetString(el, "window") ?? GetString(el, "app") ?? GetString(el, "editor") ?? GetString(el, "path") ?? GetString(el, "file");
                textVal = explicitFind;
                labelVal = explicitRange;
                targetVal = normAct == "highlighttext" ? (GetString(el, "color") ?? "yellow") : null;
                if (!string.IsNullOrWhiteSpace(explicitWin)) winVal = explicitWin;
            }
            else if (normAct == "updateexcel")
            {
                var explicitCells = GetStringOrRawJson(el, "cells_json") ?? GetStringOrRawJson(el, "cells");
                var explicitRow = GetStringOrRawJson(el, "append_row_json") ?? GetStringOrRawJson(el, "append_row") ?? GetStringOrRawJson(el, "row");
                var explicitSheet = GetString(el, "sheet");
                if (!string.IsNullOrWhiteSpace(explicitSheet)) targetVal = explicitSheet;
                if (!string.IsNullOrWhiteSpace(explicitCells)) textVal = explicitCells;
                if (!string.IsNullOrWhiteSpace(explicitRow)) labelVal = explicitRow;

                if (string.IsNullOrWhiteSpace(textVal))
                {
                    var singleCell = GetString(el, "cell");
                    if (!string.IsNullOrWhiteSpace(singleCell) && OfficeDocumentService.TryParseCellRef(singleCell, out _, out _))
                    {
                        var val = GetString(el, "formula") ?? GetString(el, "value") ?? "";
                        textVal = JsonSerializer.Serialize(new Dictionary<string, string> { [singleCell.Trim().ToUpperInvariant()] = val });
                    }
                    else
                    {
                        var tMode = (GetString(el, "total_mode") ?? GetString(el, "operation") ?? "").Trim().ToLowerInvariant();
                        var rIdx = GetString(el, "row_index") ?? (GetInt(el, "row_index") > 0 ? GetInt(el, "row_index").ToString() : "");
                        if (tMode is "row" or "total_row" or "add_total_row" or "bottom" or "auto")
                            textVal = JsonSerializer.Serialize(new Dictionary<string, string> { ["__AUTO_TOTAL_ROW__"] = rIdx });
                        else if (tMode is "column" or "col" or "row_total" or "add_row_total" or "right")
                            textVal = JsonSerializer.Serialize(new Dictionary<string, string> { ["__AUTO_TOTAL_COL__"] = rIdx });
                        else if (tMode == "both")
                            textVal = JsonSerializer.Serialize(new Dictionary<string, string> { ["__AUTO_TOTAL_ROW__"] = rIdx, ["__AUTO_TOTAL_COL__"] = rIdx });
                    }
                }
            }
            if (normAct == "insertcode" && TryProp(el, "format", out var fmtEl) && fmtEl.ValueKind == JsonValueKind.False)
                targetVal = "raw";
            if (normAct == "replacecode" && TryProp(el, "format", out var rfmtEl) && rfmtEl.ValueKind == JsonValueKind.False)
                labelVal = (labelVal ?? "csharp") + "|raw";

            result.Add(new ScreenStep(
                Action: action.Trim(),
                X: xVal, Y: GetInt(el, "y"), X2: x2Val, Y2: GetInt(el, "y2"),
                Width: GetInt(el, "width"), Height: GetInt(el, "height"),
                Radius: GetInt(el, "radius", 36), DeltaY: GetInt(el, "deltaY", -120),
                Text: textVal,
                Label: labelVal,
                Ms: GetInt(el, "ms"), Id: GetInt(el, "id"), Target: targetVal,
                DeltaX: GetInt(el, "deltaX"),
                WindowTitle: winVal,
                ExpectedResult: GetString(el, "expected_result") ?? GetString(el, "expectedResult"),
                Risk: GetString(el, "risk")));
        }
        return result;
    }

    private static bool TryProp(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }

    private static int GetInt(JsonElement obj, string name, int fallback = 0)
    {
        if (!TryProp(obj, name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)Math.Round(d);
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var ds)) return (int)Math.Round(ds);
        return fallback;
    }

    private static string? GetString(JsonElement obj, string name) =>
        TryProp(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? GetStringOrRawJson(JsonElement obj, string name)
    {
        if (!TryProp(obj, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Object or JsonValueKind.Array => v.GetRawText(),
            _ => null
        };
    }

    // ------------------------------------------------------------------ voice transcription

    public const string WebSpeechFallbackSignal = "USE_WEB_SPEECH_FALLBACK";

    public static bool SupportsRemoteTranscription(LlmSettings settings) =>
        LlmPresets.IsGemini(settings.EndpointUrl) ||
        LlmPresets.IsGroq(settings.EndpointUrl) ||
        LlmPresets.IsOpenAi(settings.EndpointUrl) ||
        LlmPresets.IsAzureOpenAi(settings.EndpointUrl) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GROQ_API_KEY")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"));

    public Task<string> TranscribeAudioAsync(LlmSettings settings, byte[] wavBytes, CancellationToken token) =>
        TranscribeAudioAsync(settings, wavBytes, offlineOsTranscriber: null, token);

    public async Task<string> TranscribeAudioAsync(
        LlmSettings settings,
        byte[] wavBytes,
        Func<byte[], CancellationToken, Task<string?>>? offlineOsTranscriber,
        CancellationToken token)
    {
        if (wavBytes is null || wavBytes.Length <= 44) return string.Empty;

        // Tier 1: Configured provider native audio endpoint (skip blind 404 probe on local Ollama/LM Studio)
        try
        {
            if (LlmPresets.IsGemini(settings.EndpointUrl) && !string.IsNullOrWhiteSpace(settings.ApiKey))
                return await TranscribeGeminiAsync(settings, wavBytes, token);

            if (LlmPresets.IsGroq(settings.EndpointUrl) && !string.IsNullOrWhiteSpace(settings.ApiKey))
                return await TranscribeWhisperAsync(settings, wavBytes, "whisper-large-v3-turbo", "Groq audio", token);

            if (LlmPresets.IsOpenAi(settings.EndpointUrl) && !string.IsNullOrWhiteSpace(settings.ApiKey))
                return await TranscribeWhisperAsync(settings, wavBytes, "whisper-1", "OpenAI Whisper", token);

            if (LlmPresets.IsAzureOpenAi(settings.EndpointUrl) && !string.IsNullOrWhiteSpace(settings.ApiKey))
                return await TranscribeWhisperAsync(settings, wavBytes, "whisper", "Azure Whisper", token);

            var proto = LlmPresets.ResolveProtocol(settings);
            bool looksCustomWhisperHost = !LlmPresets.IsLocal(settings.EndpointUrl) ||
                                          settings.EndpointUrl.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
                                          settings.EndpointUrl.Contains("audio", StringComparison.OrdinalIgnoreCase);
            if (proto == LlmProtocol.OpenAiCompatible && !string.IsNullOrWhiteSpace(settings.EndpointUrl) &&
                looksCustomWhisperHost &&
                !LlmPresets.IsAnthropic(settings.EndpointUrl) && !LlmPresets.IsOpenRouter(settings.EndpointUrl))
            {
                using var fastCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                fastCts.CancelAfter(TimeSpan.FromSeconds(4));
                return await TranscribeWhisperAsync(settings, wavBytes, "whisper-1", "Compatible Whisper", fastCts.Token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { /* Fall through to cross-LLM fallbacks below */ }

        // Tier 2: Any available cloud STT API key in environment (works for Anthropic, Ollama, OpenRouter, LM Studio, Custom)
        try
        {
            var groqKey = Environment.GetEnvironmentVariable("GROQ_API_KEY");
            if (!string.IsNullOrWhiteSpace(groqKey))
            {
                var gCfg = settings with { EndpointUrl = LlmPresets.GroqEndpoint, ApiKey = groqKey };
                return await TranscribeWhisperAsync(gCfg, wavBytes, "whisper-large-v3-turbo", "Groq STT fallback", token);
            }
            var oaiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
            if (!string.IsNullOrWhiteSpace(oaiKey))
            {
                var oCfg = settings with { EndpointUrl = LlmPresets.OpenAiEndpoint, ApiKey = oaiKey };
                return await TranscribeWhisperAsync(oCfg, wavBytes, "whisper-1", "OpenAI Whisper fallback", token);
            }
            var gemKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(gemKey))
            {
                var mCfg = settings with { EndpointUrl = LlmPresets.GeminiOpenAiEndpoint, Model = "gemini-3.5-flash-lite", ApiKey = gemKey };
                return await TranscribeGeminiAsync(mCfg, wavBytes, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { /* Fall through to local/offline STT */ }

        // Tier 3: Optional local Whisper CLI (only if binary exists on PATH — zero wasted spawn time)
        if (FindExecutableOnPath("whisper") is { } whisperExe)
        {
            var localTxt = await TryLocalWhisperCliAsync(whisperExe, wavBytes, token);
            if (!string.IsNullOrWhiteSpace(localTxt)) return localTxt;
        }

        // Tier 4: Built-in OS offline speech recognizer hook (e.g. Windows System.Speech.Recognition — zero API key/internet!)
        if (offlineOsTranscriber is not null)
        {
            try
            {
                var osTxt = await offlineOsTranscriber(wavBytes, token);
                if (!string.IsNullOrWhiteSpace(osTxt)) return osTxt.Trim();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { }
        }

        // Tier 5: Signal host shell to use built-in cross-platform Web Speech API
        throw new NotSupportedException(WebSpeechFallbackSignal);
    }

    private static string? FindExecutableOnPath(string baseName)
    {
        try
        {
            var pathVar = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathVar)) return null;
            var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var ext in exts)
                {
                    var candidate = Path.Combine(dir, baseName + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch { }
        return null;
    }

    private static async Task<string?> TryLocalWhisperCliAsync(string whisperExe, byte[] wavBytes, CancellationToken token)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "nanosky-stt-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tmpDir);
            var wavPath = Path.Combine(tmpDir, "audio.wav");
            await File.WriteAllBytesAsync(wavPath, wavBytes, token);

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = whisperExe,
                Arguments = $"\"{wavPath}\" --model tiny.en --language en --output_format txt --output_dir \"{tmpDir}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(18));
            await proc.WaitForExitAsync(cts.Token);
            var txtPath = Path.Combine(tmpDir, "audio.txt");
            if (proc.ExitCode == 0 && File.Exists(txtPath))
                return (await File.ReadAllTextAsync(txtPath, token)).Trim();
            return null;
        }
        catch { return null; }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Direct conversational reply for Chat Mode Window — supports multi-turn history, streaming token callbacks
    /// (fast TTFT), and uploaded file attachments across ALL 5 LLM protocols.
    /// </summary>
    public Task<string> ReplyInChatAsync(
        LlmSettings settings,
        IReadOnlyList<ChatMessageRecord> history,
        string userText,
        IReadOnlyList<ChatAttachment>? attachments,
        string customInstructions,
        CancellationToken token) =>
        ReplyInChatAsync(settings, history, userText, attachments, customInstructions, onToken: null, token);

    public async Task<string> ReplyInChatAsync(
        LlmSettings settings,
        IReadOnlyList<ChatMessageRecord> history,
        string userText,
        IReadOnlyList<ChatAttachment>? attachments,
        string customInstructions,
        Action<string>? onToken,
        CancellationToken token)
    {
        ValidateConfig(settings);

        var sb = new StringBuilder();
        var recent = history.Count > 12 ? history.Skip(history.Count - 12).ToList() : history;
        if (recent.Count > 0)
        {
            sb.AppendLine("Conversation context (oldest first):");
            foreach (var m in recent)
            {
                var who = m.Role == "assistant" ? "Assistant" : "User";
                var attNote = m.Attachments is { Count: > 0 }
                    ? $" [attached: {string.Join(", ", m.Attachments.Select(a => a.FileName))}]"
                    : "";
                sb.Append(who).Append(attNote).Append(": ").AppendLine(Truncate(m.Text, 1200));
            }
            sb.AppendLine();
        }

        CaptureResult? imageAttachment = null;
        if (attachments is { Count: > 0 })
        {
            sb.AppendLine("Uploaded file context:");
            foreach (var att in attachments)
            {
                if (att.IsImage && !string.IsNullOrWhiteSpace(att.Base64Data) && imageAttachment is null)
                {
                    try
                    {
                        var bytes = Convert.FromBase64String(att.Base64Data);
                        imageAttachment = new CaptureResult(bytes, att.ContentType, 1, 1, 1, 1);
                        sb.AppendLine($"- Image attached: {att.FileName} ({att.SizeBytes} bytes, {att.ContentType})");
                        continue;
                    }
                    catch { }
                }
                sb.AppendLine($"--- File: {att.FileName} ({att.ContentType}, {att.SizeBytes} bytes) ---");
                if (!string.IsNullOrWhiteSpace(att.TextContent))
                    sb.AppendLine(Truncate(att.TextContent, 16000));
                else
                    sb.AppendLine("(Binary attachment metadata only — no inline text extracted.)");
                sb.AppendLine("--- End file ---");
            }
            sb.AppendLine();
        }

        sb.Append("User: ").Append(string.IsNullOrWhiteSpace(userText) ? "Please analyze the attached file(s)." : userText.Trim());

        var sys = "You are Nano, a helpful, concise desktop AI assistant in Chat mode. " +
                  "Answer general questions clearly and directly. When files or images are attached, ground your answer carefully in their contents. " +
                  "LANGUAGE LOCK: ALWAYS reply in ENGLISH (en-US) ONLY. NEVER switch to Spanish or any other language unless the user explicitly asks you to switch languages. " +
                  (string.IsNullOrWhiteSpace(customInstructions) ? "" : $"\nUser preferences: {customInstructions.Trim()}");

        return await SendPromptAsync(
            settings,
            sys,
            sb.ToString(),
            imageAttachment,
            temperature: 0.3,
            maxTokens: 1500,
            reasoningEffort: "minimal",
            stream: onToken is not null,
            onToken: onToken,
            token);
    }

    private static async Task<string> TranscribeGeminiAsync(LlmSettings settings, byte[] wavBytes, CancellationToken token)
    {
        var models = new List<string> { settings.Model };
        foreach (var m in GeminiFallbackModels)
            if (!models.Contains(m, StringComparer.OrdinalIgnoreCase)) models.Add(m);

        Exception? lastErr = null;
        foreach (var model in models)
        {
            var url = $"{GeminiNativeBase}/models/{Uri.EscapeDataString(model)}:generateContent";
            var body = new Dictionary<string, object?>
            {
                ["contents"] = new[]
                {
                    new
                    {
                        parts = new object[]
                        {
                            new { text = "Transcribe ONLY clear human speech from this audio into plain English. If there is only background noise, clicks, or silence, return exactly: [silence]" },
                            new { inline_data = new { mime_type = "audio/wav", data = Convert.ToBase64String(wavBytes) } }
                        }
                    }
                }
            };
            body["generationConfig"] = BuildFastGeminiGenConfig(model, temperature: 0);

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add("x-goog-api-key", settings.ApiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                RequestSent?.Invoke();
                using var resp = await SharedHttp.SendAsync(req, token);
                var text = await resp.Content.ReadAsStringAsync(token);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = new HttpRequestException(FriendlyHttpError((int)resp.StatusCode, text, $"audio ({model})"), null, resp.StatusCode);
                    if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests) continue;
                    throw lastErr;
                }

                return ExtractGeminiNativeText(text);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not HttpRequestException)
            {
                lastErr = ex;
            }
        }
        throw lastErr ?? new InvalidOperationException("Audio transcription failed.");
    }

    private static async Task<string> TranscribeWhisperAsync(LlmSettings settings, byte[] wavBytes, string whisperModel, string label, CancellationToken token)
    {
        var chat = NormalizeEndpoint(settings.EndpointUrl);
        var url = chat.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? chat[..^"/chat/completions".Length] + "/audio/transcriptions"
            : chat.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
                ? chat[..^"/responses".Length] + "/audio/transcriptions"
                : chat.TrimEnd('/') + "/audio/transcriptions";

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(wavBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");
        form.Add(new StringContent(whisperModel), "model");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent("json"), "response_format");
        form.Add(new StringContent("0"), "temperature");

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        RequestSent?.Invoke();
        using var resp = await SharedHttp.SendAsync(req, token);
        var text = await resp.Content.ReadAsStringAsync(token);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(FriendlyHttpError((int)resp.StatusCode, text, label), null, resp.StatusCode);

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("text", out var t) ? (t.GetString() ?? "").Trim() : "";
    }

    // ------------------------------------------------------------------ universal protocol transport

    private static bool UrlHasEmbeddedKey(string url) =>
        (url ?? "").Contains("key=", StringComparison.OrdinalIgnoreCase);

    public static void ValidateConfig(LlmSettings settings)
    {
        var url = (settings.EndpointUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Open Settings and choose a provider preset, or enter an Endpoint URL.");

        if (LlmPresets.IsWebSocket(url))
            throw new InvalidOperationException("WebSocket URLs (wss://) belong in Streaming Mode. Switch to Streaming Mode in Settings and paste it in the Streaming API URL box.");

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Endpoint URL must start with http:// or https:// (or wss:// in Streaming Mode).");

        // Gemini native REST URLs may embed the model right inside /models/<name>:generateContent
        bool hasModelInUrl = LlmPresets.IsGeminiNativeRest(url) && url.Contains("/models/", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(settings.Model) && !hasModelInUrl)
            throw new InvalidOperationException("Model name is empty. Open Settings and enter a model name.");

        if (!LlmPresets.IsLocal(url) && string.IsNullOrWhiteSpace(settings.ApiKey) && !UrlHasEmbeddedKey(url))
            throw new InvalidOperationException("API key is empty. Open Settings and enter your API key.");
    }

    public static string NormalizeEndpoint(string url)
    {
        var trimmed = (url ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0) return trimmed;
        if (LlmPresets.IsWebSocket(trimmed)) return trimmed;

        // Preserve Gemini Native REST (:generateContent / :streamGenerateContent), OpenAI /responses, Anthropic /messages, Ollama /api/chat
        if (LlmPresets.IsGeminiNativeRest(trimmed) || LlmPresets.IsOpenAiResponses(trimmed) ||
            LlmPresets.IsAnthropic(trimmed) || LlmPresets.IsOllamaNative(trimmed))
            return trimmed;

        // Bare Gemini root -> Gemini OpenAI-compatible chat/completions
        if (LlmPresets.IsGemini(trimmed) &&
            !trimmed.Contains("/openai/", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return LlmPresets.GeminiOpenAiEndpoint;

        // Bare Ollama host (e.g. http://localhost:11434) -> native /api/chat endpoint
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var ollamaUri) &&
            ollamaUri.Port == 11434 &&
            string.IsNullOrEmpty(ollamaUri.AbsolutePath.Trim('/')))
            return trimmed + "/api/chat";

        // Bare OpenAI-compatible base URLs ending in /v1 -> append /chat/completions
        var pathOnly = trimmed.Split('?')[0].TrimEnd('/');
        if (pathOnly.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains('?'))
            return trimmed + "/chat/completions";

        return trimmed;
    }

    /// <summary>Discovers models currently installed in a local Ollama server via GET /api/tags.</summary>
    public static async Task<IReadOnlyList<string>> FetchOllamaModelsAsync(string? endpointUrl, CancellationToken token)
    {
        var raw = string.IsNullOrWhiteSpace(endpointUrl) ? "http://localhost:11434" : endpointUrl.Trim();
        var baseUrl = Uri.TryCreate(raw, UriKind.Absolute, out var u) && (u.Scheme is "http" or "https")
            ? $"{u.Scheme}://{u.Authority}"
            : "http://localhost:11434";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        using var resp = await SharedHttp.GetAsync($"{baseUrl}/api/tags", cts.Token);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(text);
        var models = new List<string>();
        if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                if (m.TryGetProperty("name", out var nEl) && nEl.GetString() is { Length: > 0 } name)
                    models.Add(name);
            }
        }
        return models;
    }

    /// <summary>Builds a clean Gemini Native REST URL with optional model substitution and SSE parameter.</summary>
    public static string BuildGeminiNativeUrl(string rawEndpoint, string model, bool stream)
    {
        var u = (rawEndpoint ?? "").Trim();
        if (u.Contains("{model}", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(model))
            u = u.Replace("{model}", Uri.EscapeDataString(model.Trim()), StringComparison.OrdinalIgnoreCase);

        // If user switched between chat and stream on a Gemini Native URL, ensure alt=sse when streaming
        if (stream)
        {
            if (u.Contains(":generateContent", StringComparison.OrdinalIgnoreCase))
                u = Regex.Replace(u, ":generateContent", ":streamGenerateContent", RegexOptions.IgnoreCase);
            if (!u.Contains("alt=sse", StringComparison.OrdinalIgnoreCase))
                u += u.Contains('?') ? "&alt=sse" : "?alt=sse";
        }
        else if (u.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase) && !u.Contains("alt=sse", StringComparison.OrdinalIgnoreCase))
        {
            u += u.Contains('?') ? "&alt=sse" : "?alt=sse";
        }
        return u;
    }

    private static async Task<string> SendPromptAsync(
        LlmSettings settings,
        string? systemPrompt,
        string userText,
        CaptureResult? capture,
        double temperature,
        int maxTokens,
        string? reasoningEffort,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        var proto = LlmPresets.ResolveProtocol(settings);
        return proto switch
        {
            LlmProtocol.Anthropic => await SendAnthropicAsync(settings, systemPrompt, userText, capture, temperature, maxTokens, stream, onToken, token),
            LlmProtocol.GeminiNative => await SendGeminiNativeAsync(settings, systemPrompt, userText, capture, temperature, maxTokens, stream, onToken, token),
            LlmProtocol.OpenAiResponses => await SendOpenAiResponsesAsync(settings, systemPrompt, userText, capture, temperature, maxTokens, stream, onToken, token),
            LlmProtocol.OllamaNative => await SendOllamaNativeAsync(settings, systemPrompt, userText, capture, temperature, stream, onToken, token),
            _ => await SendOpenAiCompatPromptAsync(settings, systemPrompt, userText, capture, temperature, maxTokens, reasoningEffort, stream, onToken, token)
        };
    }

    private static Task<string> SendOpenAiCompatPromptAsync(
        LlmSettings settings,
        string? systemPrompt,
        string userText,
        CaptureResult? capture,
        double temperature,
        int maxTokens,
        string? reasoningEffort,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(new { role = "system", content = systemPrompt });

        if (capture is not null)
        {
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = userText },
                    new { type = "image_url", image_url = new { url = $"data:{capture.MimeType};base64,{Convert.ToBase64String(capture.ImageBytes)}" } }
                }
            });
        }
        else
        {
            messages.Add(new { role = "user", content = userText });
        }

        var payload = new Dictionary<string, object?>
        {
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
            ["messages"] = messages
        };
        if (reasoningEffort is not null) payload["reasoning_effort"] = reasoningEffort;
        if (stream) payload["stream"] = true;

        return SendOpenAiCompatAsync(settings, payload, stream, onToken, token);
    }

    private static Dictionary<string, object?> BuildFastGeminiGenConfig(string model, double temperature, int? maxOutputTokens = null)
    {
        var cfg = new Dictionary<string, object?> { ["temperature"] = temperature };
        if (maxOutputTokens is > 0) cfg["maxOutputTokens"] = Math.Max(64, maxOutputTokens.Value);
        if (model.Contains("2.5", StringComparison.Ordinal))
            cfg["thinkingConfig"] = new { thinkingBudget = 0 };
        else if (model.Contains("gemini-3", StringComparison.OrdinalIgnoreCase))
            cfg["thinkingConfig"] = new { thinkingLevel = "minimal" };
        return cfg;
    }

    private static async Task<string> SendOpenAiCompatAsync(
        LlmSettings settings,
        Dictionary<string, object?> payload,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        var endpoint = NormalizeEndpoint(settings.EndpointUrl);
        var isGemini = LlmPresets.IsGemini(endpoint);

        var modelsToTry = new List<string> { settings.Model };
        if (isGemini)
            foreach (var fb in GeminiFallbackModels)
                if (!modelsToTry.Contains(fb, StringComparer.OrdinalIgnoreCase)) modelsToTry.Add(fb);

        HttpRequestException? lastErr = null;

        foreach (var model in modelsToTry)
        {
            var body = new Dictionary<string, object?>(payload) { ["model"] = model };
            if (isGemini && model.Contains("2.5", StringComparison.Ordinal))
            {
                if (!body.ContainsKey("reasoning_effort")) body["reasoning_effort"] = "none";
            }
            else if (isGemini && model.Contains("gemini-3", StringComparison.OrdinalIgnoreCase))
            {
                body["reasoning_effort"] = "minimal";
            }
            else body.Remove("reasoning_effort");

            bool strippedReasoning = false;
            var bodyJson = JsonSerializer.Serialize(body);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                ApplyAuthHeaders(request, endpoint, settings.ApiKey, LlmProtocol.OpenAiCompatible);
                request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

                await GateAsync(endpoint, token);
                RequestSent?.Invoke();

                var completionOption = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                using var response = await SharedHttp.SendAsync(request, completionOption, token);

                if (response.IsSuccessStatusCode)
                {
                    var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                    string content;
                    if (stream && mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                        content = await ReadOpenAiSseAsync(response, onToken, token);
                    else
                    {
                        var text = await response.Content.ReadAsStringAsync(token);
                        content = ExtractMessageContent(text);
                        if (!string.IsNullOrEmpty(content)) onToken?.Invoke(content);
                    }

                    if (!string.IsNullOrWhiteSpace(content)) return content;
                    lastErr = new HttpRequestException($"Model '{model}' returned an empty reply. Try Default speed or another provider/model.");
                    break;
                }

                var errText = await response.Content.ReadAsStringAsync(token);
                var code = (int)response.StatusCode;
                if (code == 400 && !strippedReasoning && body.ContainsKey("reasoning_effort") &&
                    (errText.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase) || errText.Contains("thinking", StringComparison.OrdinalIgnoreCase)))
                {
                    strippedReasoning = true;
                    body.Remove("reasoning_effort");
                    bodyJson = JsonSerializer.Serialize(body);
                    attempt--;
                    continue;
                }

                lastErr = new HttpRequestException(FriendlyHttpError(code, errText, $"{model} @ {endpoint}"), null, response.StatusCode);

                if (code == 404) break;
                if (code is 429 or 500 or 502 or 503 or 504)
                {
                    if (attempt < 2) { await Task.Delay(RetryDelay, token); continue; }
                    if (isGemini) break;
                }
                throw lastErr;
            }
        }

        throw lastErr ?? new HttpRequestException($"No response from {endpoint}");
    }

    private static async Task<string> SendGeminiNativeAsync(
        LlmSettings settings,
        string? systemPrompt,
        string userText,
        CaptureResult? capture,
        double temperature,
        int maxTokens,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        bool useStream = stream || settings.EndpointUrl.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase);
        var url = BuildGeminiNativeUrl(settings.EndpointUrl, settings.Model, useStream);

        var parts = new List<object> { new { text = userText } };
        if (capture is not null)
            parts.Add(new { inline_data = new { mime_type = capture.MimeType, data = Convert.ToBase64String(capture.ImageBytes) } });

        var body = new Dictionary<string, object?>
        {
            ["contents"] = new[] { new { role = "user", parts } },
            ["generationConfig"] = BuildFastGeminiGenConfig(settings.Model, temperature, maxTokens)
        };
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            body["systemInstruction"] = new { parts = new[] { new { text = systemPrompt } } };

        var bodyJson = JsonSerializer.Serialize(body);
        HttpRequestException? lastErr = null;
        bool strippedThinking = false;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyAuthHeaders(req, url, settings.ApiKey, LlmProtocol.GeminiNative);
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            await GateAsync(url, token);
            RequestSent?.Invoke();

            var opt = useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            using var resp = await SharedHttp.SendAsync(req, opt, token);

            if (resp.IsSuccessStatusCode)
            {
                var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                string content;
                if (useStream && mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                    content = await ReadGeminiSseAsync(resp, onToken, token);
                else
                {
                    var text = await resp.Content.ReadAsStringAsync(token);
                    content = ExtractGeminiNativeText(text);
                    if (!string.IsNullOrEmpty(content)) onToken?.Invoke(content);
                }
                if (!string.IsNullOrWhiteSpace(content)) return content;
                throw new HttpRequestException($"Gemini endpoint returned an empty reply.");
            }

            var errText = await resp.Content.ReadAsStringAsync(token);
            int code = (int)resp.StatusCode;
            if (code == 400 && !strippedThinking && errText.Contains("thinking", StringComparison.OrdinalIgnoreCase))
            {
                strippedThinking = true;
                body["generationConfig"] = new Dictionary<string, object?> { ["temperature"] = temperature, ["maxOutputTokens"] = Math.Max(64, maxTokens) };
                bodyJson = JsonSerializer.Serialize(body);
                attempt--;
                continue;
            }
            lastErr = new HttpRequestException(FriendlyHttpError(code, errText, $"Gemini @ {url}"), null, resp.StatusCode);
            if (code is 429 or 500 or 502 or 503 or 504 && attempt < 2)
            {
                await Task.Delay(RetryDelay, token);
                continue;
            }
            throw lastErr;
        }
        throw lastErr ?? new HttpRequestException($"No response from {url}");
    }

    private static async Task<string> SendOpenAiResponsesAsync(
        LlmSettings settings,
        string? systemPrompt,
        string userText,
        CaptureResult? capture,
        double temperature,
        int maxTokens,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        var endpoint = NormalizeEndpoint(settings.EndpointUrl);
        object userContent = capture is null
            ? new object[] { new { type = "input_text", text = userText } }
            : new object[]
            {
                new { type = "input_text", text = userText },
                new { type = "input_image", image_url = $"data:{capture.MimeType};base64,{Convert.ToBase64String(capture.ImageBytes)}" }
            };

        var body = new Dictionary<string, object?>
        {
            ["model"] = settings.Model,
            ["temperature"] = temperature,
            ["max_output_tokens"] = Math.Max(64, maxTokens),
            ["input"] = new object[] { new { role = "user", content = userContent } }
        };
        if (!string.IsNullOrWhiteSpace(systemPrompt)) body["instructions"] = systemPrompt;
        if (stream) body["stream"] = true;

        var bodyJson = JsonSerializer.Serialize(body);
        HttpRequestException? lastErr = null;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            ApplyAuthHeaders(req, endpoint, settings.ApiKey, LlmProtocol.OpenAiResponses);
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            await GateAsync(endpoint, token);
            RequestSent?.Invoke();

            var opt = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            using var resp = await SharedHttp.SendAsync(req, opt, token);

            if (resp.IsSuccessStatusCode)
            {
                var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                string content;
                if (stream && mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                    content = await ReadOpenAiResponsesSseAsync(resp, onToken, token);
                else
                {
                    var text = await resp.Content.ReadAsStringAsync(token);
                    content = ExtractOpenAiResponsesText(text);
                    if (!string.IsNullOrEmpty(content)) onToken?.Invoke(content);
                }
                if (!string.IsNullOrWhiteSpace(content)) return content;
                throw new HttpRequestException($"Model '{settings.Model}' returned an empty reply.");
            }

            var errText = await resp.Content.ReadAsStringAsync(token);
            int code = (int)resp.StatusCode;
            lastErr = new HttpRequestException(FriendlyHttpError(code, errText, $"{settings.Model} @ {endpoint}"), null, resp.StatusCode);
            if (code is 429 or 500 or 502 or 503 or 504 && attempt < 2)
            {
                await Task.Delay(RetryDelay, token);
                continue;
            }
            throw lastErr;
        }
        throw lastErr ?? new HttpRequestException($"No response from {endpoint}");
    }

    private static async Task<string> SendOllamaNativeAsync(
        LlmSettings settings,
        string? systemPrompt,
        string userText,
        CaptureResult? capture,
        double temperature,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        var endpoint = NormalizeEndpoint(settings.EndpointUrl);
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var epUri) &&
            string.IsNullOrEmpty(epUri.AbsolutePath.Trim('/')))
        {
            endpoint = endpoint.TrimEnd('/') + "/api/chat";
        }
        var messages = new List<Dictionary<string, object?>>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(new() { ["role"] = "system", ["content"] = systemPrompt });

        var userMsg = new Dictionary<string, object?> { ["role"] = "user", ["content"] = userText };
        if (capture is not null)
            userMsg["images"] = new[] { Convert.ToBase64String(capture.ImageBytes) };
        messages.Add(userMsg);

        var body = new Dictionary<string, object?>
        {
            ["model"] = settings.Model,
            ["stream"] = stream,
            ["messages"] = messages,
            ["options"] = new { temperature }
        };

        var bodyJson = JsonSerializer.Serialize(body);
        HttpResponseMessage? resp = null;
        bool strippedImages = false;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                ApplyAuthHeaders(req, endpoint, settings.ApiKey, LlmProtocol.OllamaNative);
                req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

                await GateAsync(endpoint, token);
                RequestSent?.Invoke();

                var opt = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                try
                {
                    resp = await SharedHttp.SendAsync(req, opt, token);
                }
                catch (HttpRequestException ex) when (LlmPresets.IsLocal(endpoint))
                {
                    throw new HttpRequestException($"Cannot reach local Ollama at {endpoint}. Make sure Ollama is running ('ollama serve'). Details: {ex.Message}", ex);
                }

                if (resp.IsSuccessStatusCode) break;

                var errText = await resp.Content.ReadAsStringAsync(token);
                int statusCode = (int)resp.StatusCode;
                if (!strippedImages && capture is not null && statusCode == 400 &&
                    (errText.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                     errText.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                     errText.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                     errText.Contains("does not support", StringComparison.OrdinalIgnoreCase)))
                {
                    resp.Dispose();
                    resp = null;
                    strippedImages = true;
                    userMsg.Remove("images");
                    bodyJson = JsonSerializer.Serialize(body);
                    continue;
                }
                var msgErr = FriendlyHttpError(statusCode, errText, $"{settings.Model} @ {endpoint}");
                resp.Dispose();
                resp = null;
                throw new HttpRequestException(msgErr, null, (HttpStatusCode)statusCode);
            }

            if (resp is null)
                throw new HttpRequestException($"No response from local Ollama at {endpoint}.");

            if (stream)
        {
            await using var s = await resp.Content.ReadAsStreamAsync(token);
            using var reader = new StreamReader(s);
            var sb = new StringBuilder();
            string? line;
            while ((line = await reader.ReadLineAsync(token)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("message", out var msg) &&
                        msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        var piece = c.GetString();
                        if (!string.IsNullOrEmpty(piece)) { sb.Append(piece); onToken?.Invoke(piece); }
                    }
                    else if (doc.RootElement.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.String)
                    {
                        var piece = r.GetString();
                        if (!string.IsNullOrEmpty(piece)) { sb.Append(piece); onToken?.Invoke(piece); }
                    }
                }
                catch (JsonException) { }
            }
            if (sb.Length > 0) return sb.ToString();
            throw new HttpRequestException($"Ollama model '{settings.Model}' returned an empty reply.");
        }
        else
        {
            var text = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(text);
            string content = "";
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var c))
                content = c.GetString() ?? "";
            else if (doc.RootElement.TryGetProperty("response", out var r))
                content = r.GetString() ?? "";
                if (!string.IsNullOrEmpty(content)) { onToken?.Invoke(content); return content; }
                throw new HttpRequestException($"Ollama model '{settings.Model}' returned an empty reply.");
            }
        }
        finally { resp?.Dispose(); }
    }

    private static async Task<string> SendAnthropicAsync(
        LlmSettings settings,
        string? systemPrompt,
        string userText,
        CaptureResult? capture,
        double temperature,
        int maxTokens,
        bool stream,
        Action<string>? onToken,
        CancellationToken token)
    {
        var endpoint = NormalizeEndpoint(settings.EndpointUrl);
        object userContent = capture is null
            ? userText
            : new object[]
            {
                new
                {
                    type = "image",
                    source = new
                    {
                        type = "base64",
                        media_type = capture.MimeType,
                        data = Convert.ToBase64String(capture.ImageBytes)
                    }
                },
                new { type = "text", text = userText }
            };

        var body = new Dictionary<string, object?>
        {
            ["model"] = settings.Model,
            ["max_tokens"] = Math.Max(64, maxTokens),
            ["messages"] = new object[] { new { role = "user", content = userContent } }
        };
        var ml = (settings.Model ?? "").ToLowerInvariant();
        bool omitTemp = ml.Contains("claude-sonnet-5") || ml.Contains("claude-opus-5") || ml.Contains("claude-haiku-5") || ml.Contains("claude-fable-5") || ml.Contains("claude-opus-4-7") || ml.Contains("claude-opus-4-8");
        if (!omitTemp) body["temperature"] = temperature;
        if (!string.IsNullOrWhiteSpace(systemPrompt)) body["system"] = systemPrompt;
        if (stream) body["stream"] = true;

        var bodyJson = JsonSerializer.Serialize(body);
        HttpRequestException? lastErr = null;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            ApplyAuthHeaders(request, endpoint, settings.ApiKey, LlmProtocol.Anthropic);
            request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            await GateAsync(endpoint, token);
            RequestSent?.Invoke();

            var completionOption = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            using var response = await SharedHttp.SendAsync(request, completionOption, token);

            if (response.IsSuccessStatusCode)
            {
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                string content;
                if (stream && mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                    content = await ReadAnthropicSseAsync(response, onToken, token);
                else
                {
                    var text = await response.Content.ReadAsStringAsync(token);
                    content = ExtractAnthropicContent(text);
                    if (!string.IsNullOrEmpty(content)) onToken?.Invoke(content);
                }
                if (!string.IsNullOrWhiteSpace(content)) return content;
                throw new HttpRequestException($"Model '{settings.Model}' returned an empty reply.");
            }

            var errText = await response.Content.ReadAsStringAsync(token);
            var code = (int)response.StatusCode;
            lastErr = new HttpRequestException(FriendlyHttpError(code, errText, $"{settings.Model} @ {endpoint}"), null, response.StatusCode);
            if (code is 429 or 500 or 502 or 503 or 504 or 529 && attempt < 2)
            {
                await Task.Delay(RetryDelay, token);
                continue;
            }
            throw lastErr;
        }

        throw lastErr ?? new HttpRequestException($"No response from {endpoint}");
    }

    public static void ApplyAuthHeaders(HttpRequestMessage request, string endpoint, string apiKey, LlmProtocol protocol)
    {
        if (protocol == LlmProtocol.Anthropic)
        {
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            return;
        }

        if (protocol == LlmProtocol.GeminiNative)
        {
            if (!string.IsNullOrWhiteSpace(apiKey) && !UrlHasEmbeddedKey(endpoint))
                request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            return;
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            if (LlmPresets.IsAzureOpenAi(endpoint))
                request.Headers.TryAddWithoutValidation("api-key", apiKey);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        if (LlmPresets.IsOpenRouter(endpoint))
        {
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://localhost/nanosky");
            request.Headers.TryAddWithoutValidation("X-Title", "NanoSky");
        }
    }

    private static async Task<string> ReadOpenAiSseAsync(HttpResponseMessage resp, Action<string>? onToken, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var sb = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0 &&
                    ch[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var piece = c.GetString();
                    if (!string.IsNullOrEmpty(piece)) { sb.Append(piece); onToken?.Invoke(piece); }
                }
            }
            catch (JsonException) { }
        }
        return sb.ToString();
    }

    private static async Task<string> ReadOpenAiResponsesSseAsync(HttpResponseMessage resp, Action<string>? onToken, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var sb = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var t) && t.GetString() == "response.output_text.delta" &&
                    root.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String)
                {
                    var piece = d.GetString();
                    if (!string.IsNullOrEmpty(piece)) { sb.Append(piece); onToken?.Invoke(piece); }
                }
            }
            catch (JsonException) { }
        }
        return sb.ToString();
    }

    private static async Task<string> ReadGeminiSseAsync(HttpResponseMessage resp, Action<string>? onToken, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var sb = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            var piece = ExtractGeminiNativeText(data);
            if (!string.IsNullOrEmpty(piece)) { sb.Append(piece); onToken?.Invoke(piece); }
        }
        return sb.ToString();
    }

    private static async Task<string> ReadAnthropicSseAsync(HttpResponseMessage resp, Action<string>? onToken, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var sb = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var t) && t.GetString() == "content_block_delta" &&
                    root.TryGetProperty("delta", out var d) && d.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    var piece = txt.GetString();
                    if (!string.IsNullOrEmpty(piece)) { sb.Append(piece); onToken?.Invoke(piece); }
                }
            }
            catch (JsonException) { }
        }
        return sb.ToString();
    }

    public static string ExtractGeminiNativeText(string responseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var sb = new StringBuilder();
            void Collect(JsonElement el)
            {
                if (!el.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0) return;
                if (!cands[0].TryGetProperty("content", out var cont) || !cont.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return;
                foreach (var p in parts.EnumerateArray())
                {
                    if (p.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True)
                        continue;
                    if (p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        sb.Append(t.GetString());
                }
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray()) Collect(item);
            }
            else Collect(doc.RootElement);
            return sb.ToString().Trim();
        }
        catch { return ""; }
    }

    public static string ExtractOpenAiResponsesText(string responseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("output_text", out var ot) && ot.ValueKind == JsonValueKind.String)
                return ot.GetString() ?? "";
            var sb = new StringBuilder();
            if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in output.EnumerateArray())
                {
                    if (!item.TryGetProperty("content", out var cont) || cont.ValueKind != JsonValueKind.Array) continue;
                    foreach (var part in cont.EnumerateArray())
                        if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                            sb.Append(t.GetString());
                }
            }
            return sb.ToString();
        }
        catch { return ""; }
    }

    private static string ExtractAnthropicContent(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        if (!doc.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
            if (block.TryGetProperty("type", out var tp) && tp.GetString() == "text" &&
                block.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                sb.Append(t.GetString());
        return sb.ToString();
    }

    private static string ExtractMessageContent(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) return "";
        var msg = choices[0].GetProperty("message");
        if (!msg.TryGetProperty("content", out var c)) return "";

        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in c.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var t)) sb.Append(t.GetString());
            return sb.ToString();
        }
        return "";
    }

    public static string FriendlyHttpError(int code, string body, string where) => code switch
    {
        401 or 403 => $"API key rejected (HTTP {code}). Check the key in Settings. [{where}]",
        429 => $"API rate limit reached (HTTP 429). Wait a moment, use Fast speed, or switch provider. [{where}]",
        404 => $"Not found (HTTP 404): check endpoint/model. {Truncate(body, 160)} [{where}]",
        _ => $"HTTP {code} at {where}: {Truncate(body, 200)}"
    };

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";

    private static string StripFences(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("```")) return trimmed;
        var nl = trimmed.IndexOf('\n');
        if (nl < 0) return trimmed;
        var body = trimmed[(nl + 1)..];
        var end = body.LastIndexOf("```", StringComparison.Ordinal);
        return end >= 0 ? body[..end].Trim() : body.Trim();
    }

    private static string ExtractJsonArray(string raw)
    {
        int start = raw.IndexOf('[');
        int end = raw.LastIndexOf(']');
        return start >= 0 && end > start ? raw[start..(end + 1)] : "[]";
    }

    public void Dispose() { }
}
