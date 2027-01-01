namespace NanoSky.Models;

public enum SteeringSpeed
{
    Default,
    Fastest
}

/// <summary>Wire protocol used to talk to an HTTP LLM endpoint.</summary>
public enum LlmProtocol
{
    /// <summary>Auto-detect from endpoint URL (OpenAI Chat Completions, OpenAI Responses, Anthropic Messages, Gemini Native REST, or Ollama Native).</summary>
    Auto,
    /// <summary>OpenAI-compatible /v1/chat/completions (OpenAI, Gemini OpenAI endpoint, Groq, OpenRouter, Azure, Ollama /v1, LM Studio, vLLM, Custom).</summary>
    OpenAiCompatible,
    /// <summary>Anthropic Messages API (/v1/messages) for Claude models and compatible proxies.</summary>
    Anthropic,
    /// <summary>Google Gemini Native REST API (:generateContent and :streamGenerateContent).</summary>
    GeminiNative,
    /// <summary>OpenAI Responses API (/v1/responses) supporting both JSON and SSE streaming.</summary>
    OpenAiResponses,
    /// <summary>Ollama Native Chat API (/api/chat) supporting NDJSON streaming.</summary>
    OllamaNative
}

public sealed record LlmPreset(
    string Name,
    string EndpointUrl,
    string Model,
    bool IsFree,
    string Hint,
    LlmProtocol Protocol = LlmProtocol.Auto);

public sealed record StreamingPreset(
    string Name,
    string EndpointUrl,
    string Model,
    LiveBackend Engine,
    LlmProtocol Protocol,
    bool IsFree,
    string Hint);

/// <summary>Mutually exclusive execution mode: ONLY ONE of Chat or Live (Streaming) can be active at any time.</summary>
public enum AppMode
{
    Chat,
    Live
}

/// <summary>Which transport engine powers Streaming (Live) mode.</summary>
public enum LiveBackend
{
    /// <summary>Gemini Live API (WebSocket duplex streaming: raw audio + video frames in, tool calls out).</summary>
    Gemini,
    /// <summary>HTTP Streaming LLM (SSE / NDJSON: OpenAI Chat/Responses, Anthropic Messages, Gemini streamGenerateContent, Groq, OpenRouter, Ollama, LM Studio, Custom).</summary>
    ChatModel,
    /// <summary>OpenAI Realtime WebSocket API (duplex audio + tool calls).</summary>
    OpenAiRealtime
}

public enum MouseSpeed
{
    Slow,
    Normal,
    Fast,
    Instant
}

public enum VoiceGender
{
    Female,
    Male
}

public enum VoiceAccent
{
    UsEnglish,
    UkEnglish,
    AustralianEnglish,
    IndianEnglish,
    CanadianEnglish,
    IrishEnglish
}

public sealed record UiThemeOption(string Id, string Label, string BgHex, string AccentHex, string WinBorderHex = "#04060A");

public static class UiThemes
{
    public const string Default = "midnight";

    public static readonly IReadOnlyList<UiThemeOption> All =
    [
        new("midnight", "Midnight Sky", "#0B0E17", "#38BDF8", "#04060A"),
        new("emerald", "Obsidian Emerald", "#0B110F", "#10B981", "#030605"),
        new("nord", "Nordic Slate", "#1B202B", "#88C0D0", "#0D1017"),
        new("light", "Daylight Pearl", "#E2E8F0", "#0284C7", "#94A3B8")
    ];

    public static string Normalize(string? id)
    {
        var lower = (id ?? "").Trim().ToLowerInvariant();
        return lower switch
        {
            "midnight" or "emerald" or "nord" or "light" => lower,
            _ => Default
        };
    }

    public static string GetBgHex(string? id) => Normalize(id) switch
    {
        "emerald" => "#0B110F",
        "nord" => "#1B202B",
        "light" => "#E2E8F0",
        _ => "#0B0E17"
    };

    /// <summary>Darker shade of the inner window color used for the OS frame/border so dark themes never show a white rim.</summary>
    public static string GetWinBorderHex(string? id) => Normalize(id) switch
    {
        "emerald" => "#030605",
        "nord" => "#0D1017",
        "light" => "#94A3B8",
        _ => "#04060A"
    };
}

public sealed record LlmSettings(
    string PresetName = "Gemini 3.8 Flash (Free)",
    string EndpointUrl = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
    string Model = "gemini-3.8-flash",
    string ApiKey = "",
    SteeringSpeed Speed = SteeringSpeed.Default,
    MouseSpeed Mouse = MouseSpeed.Normal,
    bool ConfirmRisky = true,
    bool KeepActionLog = false,
    int DailyCap = 0,
    AppMode Mode = AppMode.Chat,
    string LiveModel = "gemini-2.5-flash",
    string LiveApiKey = "",
    bool LiveSpeak = false,
    LiveBackend LiveEngine = LiveBackend.ChatModel,
    LlmProtocol Protocol = LlmProtocol.Auto,
    bool StreamChat = false,
    bool SpeakResponses = true,
    VoiceGender VoiceGender = VoiceGender.Female,
    VoiceAccent VoiceAccent = VoiceAccent.UsEnglish,
    string PreferredVoiceName = "",
    double VoiceRate = 1.0,
    double VoiceVolume = 1.0,
    bool ShowJsPopups = true,
    string CustomInstructions = "",
    int DisplayIndex = 0,
    int MicDeviceIndex = -1,
    string OpenAiRealtimeModel = "gpt-4o-realtime-preview",
    string OverlayAccentHex = "#38BDF8",
    string StreamingPresetName = "Gemini 2.5 Flash — SSE Streaming",
    string StreamingEndpointUrl = "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse",
    LlmProtocol StreamingProtocol = LlmProtocol.Auto,
    string Theme = "midnight",
    List<McpServerConfig>? McpServers = null,
    List<VectorDbConfig>? VectorDbs = null)
{
    public bool HasEnabledMcpTools => McpServers is { Count: > 0 } && McpServers.Any(s => s.Enabled);
    public bool HasEnabledVectorDb => VectorDbs is { Count: > 0 } && VectorDbs.Any(d => d.Enabled);

    /// <summary>
    /// Builds an LlmSettings projection for HTTP Streaming mode using the dedicated Streaming API URL, Model, Key, and Protocol.
    /// </summary>
    public LlmSettings ToStreamingHttpSettings()
    {
        var url = !string.IsNullOrWhiteSpace(StreamingEndpointUrl) ? StreamingEndpointUrl.Trim() : EndpointUrl.Trim();
        var model = !string.IsNullOrWhiteSpace(LiveModel) ? LiveModel.Trim() : Model.Trim();
        var key = ResolveEffectiveStreamingKey(url);
        var proto = StreamingProtocol != LlmProtocol.Auto
            ? StreamingProtocol
            : LlmPresets.ResolveProtocol(url, LlmProtocol.Auto);

        return this with
        {
            EndpointUrl = url,
            Model = model,
            ApiKey = key,
            Protocol = proto,
            StreamChat = true
        };
    }

    public string ResolveEffectiveStreamingKey(string? effectiveUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(LiveApiKey)) return LiveApiKey.Trim();
        var url = (effectiveUrl ?? StreamingEndpointUrl ?? "").Trim();

        // Only reuse Chat ApiKey if both point to the same provider family
        if (!string.IsNullOrWhiteSpace(ApiKey) && SameProvider(url, EndpointUrl))
            return ApiKey.Trim();

        if (LlmPresets.IsGemini(url)) return Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? string.Empty;
        if (LlmPresets.IsOpenAi(url)) return Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? string.Empty;
        if (LlmPresets.IsAnthropic(url)) return Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") ?? string.Empty;
        if (LlmPresets.IsGroq(url)) return Environment.GetEnvironmentVariable("GROQ_API_KEY") ?? string.Empty;
        if (LlmPresets.IsOpenRouter(url)) return Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? string.Empty;
        return string.Empty;
    }

    private static bool SameProvider(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (Uri.TryCreate(a, UriKind.Absolute, out var ua) && Uri.TryCreate(b, UriKind.Absolute, out var ub))
            return string.Equals(ua.Host, ub.Host, StringComparison.OrdinalIgnoreCase);
        return false;
    }
}

/// <summary>Curated presets for Chat mode AND Streaming mode spanning free-tier, cloud, local, and custom endpoints.</summary>
public static class LlmPresets
{
    public const string GeminiOpenAiEndpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";
    public const string GeminiNativeStreamEndpoint = "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse";
    public const string GeminiLiveWsEndpoint = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    public const string OpenAiEndpoint = "https://api.openai.com/v1/chat/completions";
    public const string OpenAiResponsesEndpoint = "https://api.openai.com/v1/responses";
    public const string OpenAiRealtimeWsEndpoint = "wss://api.openai.com/v1/realtime";
    public const string AnthropicEndpoint = "https://api.anthropic.com/v1/messages";
    public const string OpenRouterEndpoint = "https://openrouter.ai/api/v1/chat/completions";
    public const string GroqEndpoint = "https://api.groq.com/openai/v1/chat/completions";
    public const string OllamaEndpoint = "http://localhost:11434/v1/chat/completions";
    public const string OllamaNativeChatEndpoint = "http://localhost:11434/api/chat";
    public const string LmStudioEndpoint = "http://localhost:1234/v1/chat/completions";

    public static readonly IReadOnlyList<LlmPreset> All =
    [
        new("Gemini 3.8 Flash (Free)", GeminiOpenAiEndpoint, "gemini-3.8-flash", true,
            "Latest stable Gemini chat model (1M context). Free key at aistudio.google.com.", LlmProtocol.OpenAiCompatible),
        new("Gemini 3.5 Flash-Lite (Free)", GeminiOpenAiEndpoint, "gemini-3.5-flash-lite", true,
            "Fastest Gemini chat model (1M context, low cost / free tier).", LlmProtocol.OpenAiCompatible),
        new("Gemini Native REST — 3.8 Flash (Free)", "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent", "gemini-3.8-flash", true,
            "Native Gemini REST API (:generateContent). Vision + audio.", LlmProtocol.GeminiNative),
        new("OpenAI GPT-6.2 Sol", OpenAiEndpoint, "gpt-6.2-sol", false,
            "Key from platform.openai.com (or OPENAI_API_KEY). Everyday coding, chat & tools.", LlmProtocol.OpenAiCompatible),
        new("OpenAI GPT-6.3 Astra (Responses API)", OpenAiResponsesEndpoint, "gpt-6.3-astra", false,
            "Flagship OpenAI /v1/responses API for complex reasoning & coding.", LlmProtocol.OpenAiResponses),
        new("Anthropic Claude Sonnet 5.6", AnthropicEndpoint, "claude-sonnet-5-6", false,
            "Key from console.anthropic.com (or ANTHROPIC_API_KEY). Speed + intelligence.", LlmProtocol.Anthropic),
        new("Anthropic Claude Haiku 5.5", AnthropicEndpoint, "claude-haiku-5-5", false,
            "Fastest Anthropic Claude via native Messages API.", LlmProtocol.Anthropic),
        new("Groq Llama 4 Scout Vision (Free)", GroqEndpoint, "meta-llama/llama-4-scout-17b-16e-instruct", true,
            "Free key at console.groq.com (or GROQ_API_KEY). Vision + Whisper voice.", LlmProtocol.OpenAiCompatible),
        new("OpenRouter Free Router (Free)", OpenRouterEndpoint, "openrouter/free", true,
            "Free key at openrouter.ai (or OPENROUTER_API_KEY). Auto-picks a free model.", LlmProtocol.OpenAiCompatible),
        new("OpenRouter Nemotron 3.5 Super VL (Free)", OpenRouterEndpoint, "nvidia/nemotron-3.5-super-vl:free", true,
            "Free vision model on OpenRouter (:free).", LlmProtocol.OpenAiCompatible),
        new("Ollama Local (Free)", OllamaEndpoint, "llava", true,
            "No key. Local Ollama vision model (e.g. 'ollama pull llava' or 'qwen2.5vl').", LlmProtocol.OpenAiCompatible),
        new("Ollama Native /api/chat (Free)", OllamaNativeChatEndpoint, "llava", true,
            "No key. Local Ollama native /api/chat endpoint.", LlmProtocol.OllamaNative),
        new("LM Studio Local (Free)", LmStudioEndpoint, "local-model", true,
            "No key. Local LM Studio server on port 1234.", LlmProtocol.OpenAiCompatible),
        new("Azure OpenAI (Custom Deployment)", "", "", false,
            "Enter your Azure OpenAI /chat/completions?api-version=... URL and deployment name.", LlmProtocol.OpenAiCompatible),
        new("Custom (OpenAI-Compatible)", "", "", false,
            "Any OpenAI-compatible /chat/completions endpoint.", LlmProtocol.OpenAiCompatible),
        new("Custom (Anthropic-Compatible)", "", "", false,
            "Any Anthropic Messages API (/v1/messages) compatible endpoint.", LlmProtocol.Anthropic)
    ];

    public static readonly IReadOnlyList<StreamingPreset> StreamingAll =
    [
        new("Gemini 2.5 Flash — SSE Streaming", GeminiNativeStreamEndpoint, "gemini-2.5-flash", LiveBackend.ChatModel, LlmProtocol.GeminiNative, true,
            "Streams token-by-token over Gemini :streamGenerateContent?alt=sse with vision & tool calling."),
        new("Gemini Live — Duplex WebSocket", GeminiLiveWsEndpoint, "gemini-2.5-flash-native-audio-preview-12-2025", LiveBackend.Gemini, LlmProtocol.Auto, true,
            "Real-time WebSocket duplex streaming: live microphone audio + live screen frames + tool calls."),
        new("OpenAI GPT-4o — SSE Streaming", OpenAiEndpoint, "gpt-4o", LiveBackend.ChatModel, LlmProtocol.OpenAiCompatible, false,
            "Streams token-by-token over OpenAI /v1/chat/completions with vision, tools & Whisper voice."),
        new("OpenAI GPT-4.1 Mini — Responses SSE", OpenAiResponsesEndpoint, "gpt-4.1-mini", LiveBackend.ChatModel, LlmProtocol.OpenAiResponses, false,
            "Streams via OpenAI /v1/responses SSE API with vision & tool calling."),
        new("OpenAI Realtime — Duplex WebSocket", OpenAiRealtimeWsEndpoint, "gpt-4o-realtime-preview", LiveBackend.OpenAiRealtime, LlmProtocol.Auto, false,
            "Real-time WebSocket duplex voice + tool calling via wss://api.openai.com/v1/realtime."),
        new("Anthropic Claude Sonnet 4 — SSE Streaming", AnthropicEndpoint, "claude-sonnet-4-20250514", LiveBackend.ChatModel, LlmProtocol.Anthropic, false,
            "Streams Claude via Anthropic /v1/messages SSE with vision and native tool_use."),
        new("Groq Llama 4 Scout — SSE Streaming (Free)", GroqEndpoint, "meta-llama/llama-4-scout-17b-16e-instruct", LiveBackend.ChatModel, LlmProtocol.OpenAiCompatible, true,
            "Fast free SSE streaming + Whisper voice via Groq."),
        new("OpenRouter — SSE Streaming (Free)", OpenRouterEndpoint, "openrouter/free", LiveBackend.ChatModel, LlmProtocol.OpenAiCompatible, true,
            "Free SSE streaming router via OpenRouter."),
        new("Ollama Local — Native Streaming (/api/chat)", OllamaNativeChatEndpoint, "llava", LiveBackend.ChatModel, LlmProtocol.OllamaNative, true,
            "Local NDJSON streaming via Ollama /api/chat (no API key needed)."),
        new("LM Studio Local — SSE Streaming", LmStudioEndpoint, "local-model", LiveBackend.ChatModel, LlmProtocol.OpenAiCompatible, true,
            "Local SSE streaming via LM Studio on port 1234."),
        new("Custom Streaming URL (SSE or WebSocket)", "", "", LiveBackend.ChatModel, LlmProtocol.Auto, false,
            "Paste ANY https:// SSE/NDJSON streaming URL or wss:// WebSocket URL (Gemini Live / OpenAI Realtime).")
    ];

    public static LlmPreset Default => All[0];
    public static StreamingPreset DefaultStreaming => StreamingAll[0];

    public static readonly IReadOnlyList<string> LiveModels =
    [
        "gemini-2.5-flash",
        "gemini-2.5-flash-native-audio-preview-12-2025",
        "gemini-4-live",
        "gpt-4o",
        "gpt-4.1-mini",
        "gpt-4o-realtime-preview",
        "claude-sonnet-4-20250514",
        "meta-llama/llama-4-scout-17b-16e-instruct",
        "llava"
    ];

    public static readonly IReadOnlyList<string> OpenAiRealtimeModels =
    [
        "gpt-4o-realtime-preview",
        "gpt-4o-mini-realtime-preview"
    ];

    public static bool IsWebSocket(string? url)
    {
        var u = (url ?? "").Trim();
        return u.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) ||
               u.StartsWith("ws://", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGemini(string? url) => (url ?? "").Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase);

    public static bool IsGeminiNativeRest(string? url)
    {
        var u = (url ?? "").Trim();
        if (IsWebSocket(u)) return false;
        return u.Contains(":generateContent", StringComparison.OrdinalIgnoreCase) ||
               u.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOpenAi(string? url) => (url ?? "").Contains("api.openai.com", StringComparison.OrdinalIgnoreCase);

    public static bool IsOpenAiResponses(string? url)
    {
        var u = (url ?? "").Trim();
        if (IsWebSocket(u)) return false;
        var pathOnly = u.Split('?')[0].TrimEnd('/');
        return pathOnly.EndsWith("/responses", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAnthropic(string? url)
    {
        var u = (url ?? "").Trim();
        if (IsWebSocket(u)) return false;
        var pathOnly = u.Split('?')[0].TrimEnd('/');
        return u.Contains("api.anthropic.com", StringComparison.OrdinalIgnoreCase) ||
               pathOnly.EndsWith("/messages", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOllamaNative(string? url)
    {
        var u = (url ?? "").Trim();
        if (IsWebSocket(u)) return false;
        var pathOnly = u.Split('?')[0].TrimEnd('/');
        return pathOnly.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase) ||
               pathOnly.EndsWith("/api/generate", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAzureOpenAi(string? url) => (url ?? "").Contains(".openai.azure.com", StringComparison.OrdinalIgnoreCase);
    public static bool IsGroq(string? url) => (url ?? "").Contains("groq.com", StringComparison.OrdinalIgnoreCase);
    public static bool IsOpenRouter(string? url) => (url ?? "").Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);
    public static bool IsLocal(string? url) =>
        (url ?? "").Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        (url ?? "").Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        (url ?? "").Contains("::1", StringComparison.OrdinalIgnoreCase);

    public static LlmProtocol ResolveProtocol(string? endpointUrl, LlmProtocol explicitProtocol)
    {
        if (explicitProtocol != LlmProtocol.Auto) return explicitProtocol;
        if (IsAnthropic(endpointUrl)) return LlmProtocol.Anthropic;
        if (IsGeminiNativeRest(endpointUrl)) return LlmProtocol.GeminiNative;
        if (IsOpenAiResponses(endpointUrl)) return LlmProtocol.OpenAiResponses;
        if (IsOllamaNative(endpointUrl)) return LlmProtocol.OllamaNative;
        return LlmProtocol.OpenAiCompatible;
    }

    public static LlmProtocol ResolveProtocol(LlmSettings settings) =>
        ResolveProtocol(settings.EndpointUrl, settings.Protocol);

    /// <summary>Determines the actual streaming transport engine from StreamingEndpointUrl and LiveEngine.</summary>
    public static LiveBackend ResolveEffectiveLiveBackend(LlmSettings settings)
    {
        var url = (settings.StreamingEndpointUrl ?? "").Trim();
        if (IsWebSocket(url))
        {
            if (url.Contains("BidiGenerateContent", StringComparison.OrdinalIgnoreCase) || IsGemini(url))
                return LiveBackend.Gemini;
            if (url.Contains("realtime", StringComparison.OrdinalIgnoreCase) || IsOpenAi(url))
                return LiveBackend.OpenAiRealtime;
            return settings.LiveEngine == LiveBackend.OpenAiRealtime ? LiveBackend.OpenAiRealtime : LiveBackend.Gemini;
        }
        // If user entered an http/https streaming URL, always run HTTP streaming (SSE/NDJSON)!
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return LiveBackend.ChatModel;
        return settings.LiveEngine;
    }
}

public sealed record ScreenStep(
    string Action,
    int X = 0,
    int Y = 0,
    int X2 = 0,
    int Y2 = 0,
    int Width = 0,
    int Height = 0,
    int Radius = 36,
    int DeltaY = -120,
    string? Text = null,
    string? Label = null,
    int Ms = 0,
    int Id = 0,
    string? Target = null,
    int DeltaX = 0,
    string? WindowTitle = null,
    string? ExpectedResult = null,
    string? Risk = null,
    string? ActionId = null,
    string? TaskId = null);

/// <summary>One model turn of the observe-act-verify agent loop.</summary>
public sealed record AgentTurn(
    IReadOnlyList<ScreenStep> Steps,
    bool Done,
    string Message,
    bool Risky,
    string RiskReason,
    string Thought,
    string Plan = "",
    string? Question = null,
    IReadOnlyList<string>? Choices = null);

/// <summary>Result of "find this text/control on screen" by vision. Coordinates are physical screen pixels.</summary>
public sealed record LocateResult(bool Found, int X, int Y, int Width, int Height, string Label);

/// <summary>What the agent knows when asking for its next turn.</summary>
public sealed record AgentContext(
    string Goal,
    IReadOnlyList<string> History,
    IReadOnlyList<string> UserUpdates,
    bool ScreenChanged,
    int TurnIndex,
    bool HasAnnotations,
    IReadOnlyList<NanoSky.Services.UiElement>? Elements = null,
    string PlanNotes = "",
    string CustomInstructions = "",
    string ActiveWindowTitle = "",
    string ActiveProcessName = "");

public sealed record TaskbarIconInfo(
    string Name,
    string AutomationId,
    int X,
    int Y,
    int Width,
    int Height)
{
    public int CenterX => X + (Width / 2);
    public int CenterY => Y + (Height / 2);
}

/// <summary>Screenshot plus its image dimensions and monitor screen origin so coordinates scale cleanly across monitors.</summary>
public sealed record CaptureResult(
    byte[] ImageBytes,
    string MimeType,
    int ScreenWidth,
    int ScreenHeight,
    int ImageWidth,
    int ImageHeight,
    int OriginX = 0,
    int OriginY = 0);
