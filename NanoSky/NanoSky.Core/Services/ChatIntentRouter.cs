using System.Text.RegularExpressions;

namespace NanoSky.Services;

public enum ChatRouteKind
{
    GeneralReply,
    DesktopOrOfficeAction
}

/// <summary>
/// Fast zero-CPU-overhead router for Chat mode that distinguishes pure conversational questions
/// (answered directly with no screenshot/UIA overhead) from desktop/editor/Office action commands.
/// </summary>
public static class ChatIntentRouter
{
    private static readonly Regex ExplicitActionRx = new(
        @"\b(" +
        @"click|double[\s-]?click|right[\s-]?click|tap|press|type\s+['""]?|scroll|drag|swipe|hover|" +
        @"open\s+(?:the\s+|my\s+|a\s+|an\s+)?(?:app|application|program|browser|web\s*browser|chrome|google\s+chrome|edge|microsoft\s+edge|firefox|brave|opera|vivaldi|safari|notepad(?:\+\+)?|calculator|calc|word|microsoft\s+word|ms\s+word|excel|microsoft\s+excel|ms\s+excel|outlook|powerpoint|onenote|office|visual\s*studio(?:\s+code)?|vs\s*code|vscode|vs|rider|intellij|pycharm|webstorm|clion|sublime|cursor|eclipse|ide|editor|explorer|file\s+explorer|finder|terminal|cmd|command\s+prompt|powershell|settings|tab|new\s+tab|url|website|site|http|google|youtube|gmail|amazon|github|docs|sheets|document|spreadsheet|workbook|presentation|resume|file|folder)|" +
        @"launch|start\s+(?:the\s+)?(?:browser|chrome|edge|firefox|brave|notepad(?:\+\+)?|excel|word|powerpoint|outlook|visual\s*studio(?:\s+code)?|vs\s*code|vscode|rider|intellij|pycharm|calculator|calc|ide|editor)|" +
        @"search\s+(?:for|the\s+web|online|on\s+google|on\s+bing|on\s+amazon|on\s+youtube|google|bing|amazon|youtube)|" +
        @"google\s+(?!drive|docs|sheets|maps|calendar|chrome|mail)|look\s+up\s+|browse\s+(?:to|for)?|shop\s+for\s+|find\s+(?:me\s+)?(?:deals?|products?|prices?|reviews?|flights?|hotels?|restaurants?)|" +
        @"close\s+(?:the\s+|my\s+)?(?:tab|tabs|last\s+\d+\s+tabs|chrome|edge|firefox|brave|browser|notepad(?:\+\+)?|window|excel|word|powerpoint|outlook|visual\s*studio|vs\s*code|vscode|app)|" +
        @"minimize|maximize|restore|switch\s+to|focus\s+|go\s+to\s+(?:https?://|line\s+\d+|tab|google|youtube|gmail|amazon)|" +
        @"insert\s+(?:code|line|lines|row|column|cell|text|paragraph|section|comment|method|function|class|total|sum|formula)|" +
        @"enter\s+(?:a\s+|an\s+|the\s+)?(?:total|sum|subtotal|average|formula|value|values|data|text|number|numbers|row|column|cell)|" +
        @"calculate\s+(?:the\s+)?(?:total|sum|subtotal|average|row|column)|sum\s+(?:the\s+)?(?:row|column|cells|values|numbers)|" +
        @"replace\s+(?:code|syntax|error|line|lines|summary|section|text|word|recipient|email|address|cell|value)|" +
        @"fix\s+(?:the\s+)?(?:error|syntax|bug|code|issue|warning|line)|refactor\s+|comment\s+out\b|uncomment\b|format\s+(?:the\s+)?(?:code|document|file|sheet)|" +
        @"modify|update|edit|change\s+(?:the\s+)?(?:code|text|line|file|cell|value|formula|summary|section|recipient|email|to\s+field|document|resume|sheet)|" +
        @"append\s+to|" +
        @"add\s+(?:a\s+|an\s+|the\s+|some\s+|new\s+)?(?:code|function|method|class|property|field|line|lines|comment|import|using|statement|loop|condition|test|text|content|section|paragraph|bullet|heading|note|row|column|cell|value|formula|total|sum|sheet|item|email|recipient|recipients|address|to\s+cart)|" +
        @"write\s+(?:to|in|into)\s+|save\s+(?:as|to|the)|" +
        @"create\s+(?:a\s+|an\s+|new\s+)?(?:excel|word|notepad|powerpoint|spreadsheet|workbook|docx|xlsx|pptx|txt|document|resume|file|code|script|class|method|email|draft)|" +
        @"select\s+(?:all|multiple|\d+\s+emails?|checkbox|(?:the\s+|this\s+|that\s+|my\s+)?(?:text|word|words|phrase|sentence|paragraph|section|line|lines|code|cell|cells|row|rows|column|columns|range|table|content|everything))|" +
        @"highlight\s+(?:(?:the\s+|this\s+|that\s+|my\s+)?(?:text|word|words|phrase|sentence|paragraph|section|heading|summary|line|lines|code|cell|cells|row|rows|column|columns|range|total|content)|['""])|" +
        @"delete\s+(?:the\s+|this\s+|that\s+|my\s+|all\s+|selected\s+|line\s+\d+\s*)?(?:code|text|line|lines|word|words|sentence|paragraph|section|cell|cells|column|columns|row|rows|sheet|content|summary|comment|function|method|class|block|variable|statement|import|email|recipient|recipients|address|file|item|draft)|" +
        @"remove\s+(?:the\s+|this\s+|that\s+|my\s+)?(?:from\s+cart|item|row|cell|column|sheet|code|text|line|lines|word|sentence|paragraph|section|content|summary|highlight|highlighting|recipient|recipients|email|address|comment|function|method|class|block|import)|" +
        @"buy\s+|checkout|pay\s+|draw\s+|annotate\s+|pin\s+note|inspect\s+(?:screen|window)" +
        @")\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrueQuestionRx = new(
        @"^\s*(?:what|why|how|when|where|who|which|whose|can\s+you\s+(?:explain|tell|describe|summarize|compare|translate|review|help\s+me\s+understand)|could\s+you\s+(?:explain|tell|describe|summarize|compare|translate)|explain|describe|define|summarize|compare|tell\s+me|is\s+there|are\s+there|does\s+|do\s+|should\s+i|difference\s+between)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuestionPrefixRx = new(
        @"^\s*(?:what|why|how|when|where|who|which|whose|can\s+you\s+(?:explain|tell|describe|summarize|compare|draft|translate|review|help\s+me\s+understand)|could\s+you\s+(?:explain|tell|describe|summarize|compare|draft|translate)|explain|describe|define|summarize|compare|list|give\s+me\s+(?:an?\s+)?(?:example|summary|explanation|list|recipe|poem|haiku|idea)|tell\s+me|write\s+(?:a\s+)?(?:poem|haiku|story|email\s+draft|function|code\s+example|sql|regex)|translate|is\s+there|are\s+there|does\s+|do\s+|should\s+i|difference\s+between)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FileOrAppTargetRx = new(
        @"(?:\.(?:docx|xlsx|xlsm|pptx|txt|md|csv|cs|csproj|sln|vb|fs|js|jsx|ts|tsx|py|java|kt|go|rs|rb|php|swift|cpp|c|h|hpp|json|xml|xaml|razor|html|css|sql|yaml|yml)\b|\b(?:word|excel|notepad(?:\+\+)?|wordpad|textedit|powerpoint|spreadsheet|workbook|worksheet|sheet|resume|document|visual\s*stu[dt]io(?:\s+code)?|vs\s*code|vscode|rider|intellij|pycharm|webstorm|clion|goland|phpstorm|android\s+studio|sublime(?:\s+text)?|cursor|windsurf|eclipse|xcode|ide|code\s+editor|editor|gmail|outlook)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EditVerbRx = new(
        @"\b(add|insert|append|enter|fill|set|calculate|sum|total|compute|select|highlight|unhighlight|mark|shade|color|bold|italic|underline|copy|cut|update|edit|modify|replace|change|delete|remove|clear|write|put|paste|format|fix|refactor|comment|uncomment|save|create)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ChatRouteKind Classify(string prompt, string? modeOverride = null, bool hasAttachments = false)
    {
        var ov = (modeOverride ?? "auto").Trim().ToLowerInvariant();
        if (ov is "ask" or "chat" or "reply") return ChatRouteKind.GeneralReply;
        if (ov is "act" or "action" or "agent") return ChatRouteKind.DesktopOrOfficeAction;

        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0) return ChatRouteKind.GeneralReply;

        bool isTrueQuestion = text.EndsWith('?') || TrueQuestionRx.IsMatch(text);
        bool looksQuestion = isTrueQuestion || QuestionPrefixRx.IsMatch(text);
        bool looksTargetEdit = FileOrAppTargetRx.IsMatch(text) && EditVerbRx.IsMatch(text);
        bool looksExplicitAction = ExplicitActionRx.IsMatch(text);
        bool politeAction = Regex.IsMatch(text, @"^\s*(?:can|could|would|please)\s+(?:you\s+)?(?:open|launch|search|google|browse|look\s+up|close|click|double[\s-]?click|right[\s-]?click|type|scroll|switch|insert|add|enter|fill|calculate|sum|select|highlight|replace|update|modify|edit|change|write|put|paste|refactor|create|append|set|fix|delete|remove|draw|annotate)\b", RegexOptions.IgnoreCase);

        // Uploaded files default to Q&A/summarization unless the user asks for an explicit desktop/browser/IDE/Office action.
        if (hasAttachments && !looksTargetEdit && !looksExplicitAction)
            return ChatRouteKind.GeneralReply;

        // App/file-targeted edits ("write a function in visual studio", "write a summary in word", "update notepad")
        // ALWAYS execute as desktop/Office actions unless the user is asking a true question ("How do I edit Word?").
        if (looksTargetEdit && (!isTrueQuestion || politeAction))
            return ChatRouteKind.DesktopOrOfficeAction;

        // "How do I open Chrome?" or "What does update_excel do?" -> pure question reply!
        if (looksQuestion && !politeAction)
            return ChatRouteKind.GeneralReply;

        if (looksExplicitAction) return ChatRouteKind.DesktopOrOfficeAction;

        // Default conversational queries straight to fast text-only reply (lowest CPU/latency).
        return ChatRouteKind.GeneralReply;
    }
}
