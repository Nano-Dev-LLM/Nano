using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using NanoSky.Abstractions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>Optional native OS hooks provided by each platform adapter (default no-ops keep mobile & tests clean).</summary>
public interface INativeDesktopHooks
{
    bool SupportsDesktopAutomation { get; }
    string PlatformName { get; }
    Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct);
    byte[]? CaptureScreenSignature(int displayIndex);
    void OnIdleMemoryTrim();

    IReadOnlyList<TaskbarIconInfo> GetTaskbarIcons() => Array.Empty<TaskbarIconInfo>();
    IReadOnlyList<IntPtr> CandidateWindows(int max = 5) => Array.Empty<IntPtr>();
    IReadOnlyList<UiElement> ScanWindow(IntPtr hwnd, int max = 120) => Array.Empty<UiElement>();
    string DescribeWindow(IntPtr hwnd) => PlatformName;
    Task<bool> NavigateBrowserAsync(string? siteOrUrl, string? tabMode, string? browser, CancellationToken ct) => Task.FromResult(Launcher.OpenUrl(siteOrUrl));
    Task<bool> LaunchAppOrStartMenuAsync(string name, CancellationToken ct) => Task.FromResult(Launcher.OpenKnownApp(name));
    int MinimizeWindows(string targetApp) => 0;
    bool ClearActiveText() => false;
    void PressBackspace() { }
    void FocusTargetWindow() { }
    bool FocusWindowAtPoint(int x, int y) => false;
    void SetBarClickThrough(bool on) { }
    bool IsPointOverBar(int x, int y) => false;
    void SetCursorPosition(int x, int y) { }
    (int X, int Y) GetCursorPosition() => (0, 0);
    void SetMouseSpeed(MouseSpeed speed) { }
    Task MoveSmoothAsync(int x, int y, CancellationToken ct) => Task.CompletedTask;
    void AttachHostWindow(IntPtr hwnd) { }
    void ExcludeFromCapture(IntPtr hwnd) { }
    bool SetClipboardText(string text) => false;
    bool OpenFileInShell(string path) => false;
    bool IsOwnWindowFocused() => false;
    bool SwitchToWindow(string query) => false;
    bool SwitchToWindow(string query, int ordinal, bool fromRight) => SwitchToWindow(query);
    Task<(bool Success, string Message)> RestoreTaskbarWindowAsync(string? appQuery, int ordinal, bool fromRight, CancellationToken ct)
    {
        bool ok = !string.IsNullOrWhiteSpace(appQuery) && SwitchToWindow(appQuery, ordinal, fromRight);
        return Task.FromResult((ok, ok ? $"Restored {appQuery}." : "No matching taskbar window found."));
    }
    Task<(bool Success, string Message)> InsertCodeAtLineAsync(string code, int? lineNumber, string? language, bool format, string? windowQuery, CancellationToken ct)
        => Task.FromResult((false, "Formatted line-number code insertion is not supported on this platform."));
    Task<(bool Success, string Message)> ReplaceCodeAtLineAsync(string code, int? lineNumber, int? endLineNumber, string? findText, string? language, bool format, string? windowQuery, CancellationToken ct)
        => InsertCodeAtLineAsync(code, lineNumber, language, format, windowQuery, ct);
    Task<(bool Success, string Message)> DeleteCodeAtLineAsync(int? lineNumber, int? endLineNumber, string? findText, string? windowQuery, CancellationToken ct)
        => ReplaceCodeAtLineAsync(string.Empty, lineNumber, endLineNumber, findText, null, format: true, windowQuery, ct);
    (bool Handled, bool Success, string Message, string Content) TryReadOpenWordDocument(string path)
        => (false, false, string.Empty, string.Empty);
    (bool Handled, bool Success, string Message) TryEditOpenWordDocument(string path, string operation, string newText, string? findText, string? anchorText)
        => (false, false, string.Empty);
    (bool Handled, bool Success, string Message, string MarkdownPreview, string ActiveSheet, string ActiveCell, string Selection, string UsedRange) TryReadOpenExcelWorkbook(string path, string? sheetName, int maxRows = 80, int maxCols = 26)
        => (false, false, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
    (bool Handled, bool Success, string Message) TryEditOpenExcelWorkbook(string path, string? sheetName, IReadOnlyDictionary<string, string> cellUpdates, IReadOnlyList<string> appendRowValues)
        => (false, false, string.Empty);
    Task<(bool Handled, bool Success, string Message, string Content)> TryReadOpenNotepadAsync(string? windowQuery, CancellationToken ct)
        => Task.FromResult((false, false, string.Empty, string.Empty));
    Task<(bool Handled, bool Success, string Message)> TryEditOpenNotepadAsync(string operation, string newText, string? findText, string? windowQuery, CancellationToken ct)
        => Task.FromResult((false, false, string.Empty));
    Task<(bool Handled, bool Success, string Message)> SelectOrHighlightTextAsync(string mode, string? targetApp, string? findText, string? rangeOrRef, int? lineNumber, int? endLineNumber, string? color, CancellationToken ct)
        => Task.FromResult((false, false, string.Empty));
    Task<string?> TryOfflineTranscribeWavAsync(byte[] wavBytes, CancellationToken ct)
        => Task.FromResult<string?>(null);
}

public sealed class NoOpDesktopHooks : INativeDesktopHooks
{
    public static readonly NoOpDesktopHooks Instance = new();
    public bool SupportsDesktopAutomation => false;
    public string PlatformName => OperatingSystem.IsAndroid() ? "Android"
        : OperatingSystem.IsIOS() ? "iOS"
        : OperatingSystem.IsMacCatalyst() ? "macOS"
        : OperatingSystem.IsWindows() ? "Windows"
        : "Cross-Platform";
    public Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct)
        => Task.FromResult((false, false, string.Empty));
    public byte[]? CaptureScreenSignature(int displayIndex) => null;
    public void OnIdleMemoryTrim() { }
}

/// <summary>
/// Full-parity cross-platform JS-bridge controller powering NanoSky MAUI + JavaScript.
/// Combines 100% of the WPF/SkyDive desktop capabilities with ALL NanoSky improvements:
/// - Full UIA3 element resolution, rematching, anti-blind-click guard & two-stage zoom LocateRefinedAsync
/// - Multi-step CommandSplitter sequencing, click-by-name & taskbar icon shortcuts
/// - On-demand highlight overlay, red annotation drawing (burned into frames) & cyan coordinate grids
/// - Native winmm mic capture (Chat STT + Live PCM stream), waveOut 24 kHz duplex audio playback & half-duplex echo guard
/// - Persistent Live WebSocket lifecycle (live frame streaming, auto-reconnect, LiveHalt, barge-in cancel)
/// - On-demand takeover guard, double-Esc stop, Ctrl+Shift+Space hotkey & DailyCap / ActionLog
/// - Mutually exclusive Chat vs Streaming API modes (separate URLs/models/keys/protocols)
/// - Strict Remove/Delete/Money-only approvals & Confusion/Approval/Captcha-only popups
/// - Gmail multi-select, single-shot tab close, safe CAPTCHA handoff & Amazon/page lookup
/// </summary>
public sealed class NanoSkyShellController : IDisposable
{
    private readonly IDisplayProvider _displays;
    private readonly IScreenCapture _capture;
    private readonly IDesktopInput _input;
    private readonly IAccessibilityProvider _accessibility;
    private readonly INativeDesktopHooks _hooks;
    private readonly IMicCapture _mic;
    private readonly ILiveAudioPlayer _audioPlayer;
    private readonly IOverlayHost _overlay;
    private readonly IAnnotationHost _annotation;
    private readonly IInterruptGuard _guard;
    private readonly LlmConfigStore _configStore;
    private readonly ConfigurableLlmClient _llm;
    private readonly AgentStateMachine _stateMachine = new();
    private readonly ApprovalManager _approvals = new();
    private readonly RepeatGuard _repeat = new();
    private readonly RepeatGuard _repeatLive = new();
    private readonly EchoFilter _echoFilter = new();
    private readonly McpManager _mcp = new();
    private readonly VectorDbManager _vectorDb = new();
    private readonly ToolRegistry _tools = ToolRegistry.CreateDefault();
    private readonly ChatHistoryStore _chatHistory;
    private readonly UsageTracker _usage = new();
    private readonly List<ActivityEntry> _activity = new();
    private readonly List<string> _history = new();
    private readonly Dictionary<string, int> _rawAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<byte[]> _wavQueue = new();
    private readonly Dictionary<string, CancellationTokenSource> _liveCalls = new();
    private readonly SemaphoreSlim _liveActLock = new(1, 1);
    private readonly object _pendingLock = new();
    private readonly Dictionary<string, TaskCompletionSource<JsConfirmResult>> _pendingConfirms = new();
    private readonly Dictionary<string, TaskCompletionSource<JsInputResult>> _pendingInputs = new();

    private string _activeChatId = "";
    private bool _chatTranscribeToComposer;
    private readonly object _chatPcmLock = new();
    private MemoryStream _chatPcmBuffer = new();
    private string _pendingChatAttachmentContext = "";
    private LlmSettings _settings;
    private IReadOnlyList<McpToolDefinition> _liveMcpTools = Array.Empty<McpToolDefinition>();

    public ToolRegistry Tools => _tools;
    public void RegisterTool(INanoTool tool) => _tools.Register(tool);
    public bool UnregisterTool(string name) => _tools.Unregister(name);
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _liveCts;
    private ILiveSession? _live;
    private AgentSession? _agent;
    private IReadOnlyList<UiElement> _cachedElements = Array.Empty<UiElement>();
    private List<UiElement> _liveElements = new();
    private List<UiElement> _liveBatchElements = new();
    private DateTime _liveBatchLastCallUtc = DateTime.MinValue;
    private string _activeLiveGoal = "";
    private bool _activeGoalIsTabOnly;
    private string _lastLiveCompletedNorm = "";
    private DateTime _lastLiveCompletedUtc = DateTime.MinValue;
    private bool _liveSceneChanged = true;
    private bool _liveMicOn;
    private bool _liveStopping;
    private int _liveReconnects;
    private string? _liveResumeHandle;
    private string _liveHeard = "";
    private string _liveSaid = "";
    private readonly object _speakLock = new();
    private bool _liveSingleTabClose = true;
    private bool _liveAllowMultiTabClose;
    private int _liveCloseCount;
    private int _liveMaxCloseCount = 1;
    private bool _liveHasExplicitCloseCount;
    private bool _liveTaskDone;
    private bool _liveCompletionDelivered;
    private DateTime _liveCompletedAtUtc = DateTime.MinValue;
    private DateTime _liveAudioEndedUtc = DateTime.MinValue;
    private volatile bool _liveAudioReceivedInTurn;
    private bool NativeAudioSpokeInTurn => _settings.LiveSpeak && _audioPlayer.IsSupported && (_liveAudioReceivedInTurn || _audioPlayer.IsPlaying);
    private bool _liveErrored;
    private int _liveActions;
    private bool _gridNext;
    private bool _drainingWavs;
    private bool _isTranscribing;
    private volatile bool _voiceHold;
    private volatile bool _isPaused;
    private volatile bool _ttsSpeaking;
    private DateTime _ttsEndedUtc = DateTime.MinValue;
    private string _lastSpeakNorm = "";
    private DateTime _lastSpeakUtc = DateTime.MinValue;
    private string _lastTaskMessageNorm = "";
    private string _lastFailure = "";
    private TaskCompletionSource<bool>? _resumeSignal;
    private bool _disposed;

    private const int MaxAgentTurns = 25;
    private const int MaxLiveActionsPerRequest = 25;
    private const int MaxActivityEntries = 60;

    public LlmSettings Settings => _settings;
    public AgentState State => _stateMachine.State;
    public IReadOnlyList<ActivityEntry> ActivityLogEntries => _activity;

    private bool IsLiveMode => _settings.Mode == AppMode.Live;
    private bool LiveActive => _live is not null && _liveCts is not null;
    private bool CanTranscribeWithChatProvider =>
        LlmPresets.IsGemini(_settings.EndpointUrl) ||
        LlmPresets.IsGroq(_settings.EndpointUrl) ||
        LlmPresets.IsOpenAi(_settings.EndpointUrl);

    /// <summary>Fired whenever the host sends a JSON payload to the single MAUI JavaScript WebView.</summary>
    public event Action<string>? PostToJs;

    public NanoSkyShellController(
        IDisplayProvider displays,
        IScreenCapture capture,
        IDesktopInput input,
        IAccessibilityProvider accessibility,
        LlmConfigStore configStore,
        ConfigurableLlmClient? llm = null,
        INativeDesktopHooks? hooks = null,
        IMicCapture? mic = null,
        ILiveAudioPlayer? audioPlayer = null,
        IOverlayHost? overlay = null,
        IAnnotationHost? annotation = null,
        IInterruptGuard? guard = null,
        ChatHistoryStore? chatHistory = null)
    {
        _displays = displays;
        _capture = capture;
        _input = input;
        _accessibility = accessibility;
        _configStore = configStore;
        _llm = llm ?? new ConfigurableLlmClient();
        _hooks = hooks ?? NoOpDesktopHooks.Instance;
        _mic = mic ?? NoOpMicCapture.Instance;
        _audioPlayer = audioPlayer ?? NoOpLiveAudioPlayer.Instance;
        _overlay = overlay ?? NoOpOverlayHost.Instance;
        _annotation = annotation ?? NoOpAnnotationHost.Instance;
        _guard = guard ?? NoOpInterruptGuard.Instance;
        _chatHistory = chatHistory ?? new ChatHistoryStore();
        _activeChatId = _chatHistory.GetRecent().FirstOrDefault()?.Id ?? "";

        _settings = _configStore.Load();
        _overlay.SetTheme(_settings.Theme);
        _hooks.SetMouseSpeed(_settings.Speed == SteeringSpeed.Fastest ? MouseSpeed.Fast : _settings.Mouse);

        _mic.PauseCountdownTick += OnMicCountdown;
        _mic.SpeechStateChanged += OnMicSpeechState;
        _mic.UtteranceReady += OnMicUtterance;
        _mic.ChunkCaptured += chunk =>
        {
            if (!_chatTranscribeToComposer || chunk is null || chunk.Length == 0) return;
            lock (_chatPcmLock)
            {
                if (_chatPcmBuffer.Length < 1920000) // cap at ~60s @ 16kHz 16-bit mono
                    _chatPcmBuffer.Write(chunk, 0, chunk.Length);
            }
        };
        _mic.Warning += msg => EmitStatus(msg, JsToastKind.Warning, NotificationReason.Info, speak: false);

        _annotation.DrawingChanged += OnDrawingChanged;

        _guard.UserTookControl += OnTakeover;
        _guard.EscapePressedTwice += OnEscapeTwice;
        _guard.HotkeyPressed += OnGlobalHotkey;

        ConfigurableLlmClient.RequestSent += OnRequestSent;

        _stateMachine.StateChanged += (_, next, _) => PushState(next);
        _stateMachine.ResetToReady("Initialized");
    }

    public void AttachHostWindow(IntPtr hwnd)
    {
        _hooks.AttachHostWindow(hwnd);
        _hooks.ExcludeFromCapture(hwnd);
    }

    public async Task HandleJsMessageAsync(string rawJson)
    {
        if (_disposed || string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tEl)) return;
            var type = (tEl.GetString() ?? string.Empty).ToLowerInvariant();

            switch (type)
            {
                case "ready":
                case "get_settings":
                    PushSettings();
                    PushState(_stateMachine.State);
                    PushMicState();
                    PushUsage();
                    PushHistory();
                    if (!IsLiveMode) PushChatState();
                    break;

                case "get_history":
                    PushHistory();
                    break;

                case "chat_get_state":
                    PushChatState();
                    break;

                case "chat_new":
                    if (!IsLiveMode)
                    {
                        var created = _chatHistory.CreateNew();
                        _activeChatId = created.Id;
                        PushChatState();
                    }
                    break;

                case "chat_select":
                    if (!IsLiveMode && root.TryGetProperty("id", out var sidEl))
                    {
                        var selId = sidEl.GetString() ?? "";
                        if (_chatHistory.GetById(selId) is not null)
                        {
                            _activeChatId = selId;
                            PushChatState();
                        }
                    }
                    break;

                case "chat_delete":
                    if (!IsLiveMode && root.TryGetProperty("id", out var didEl))
                    {
                        var delId = didEl.GetString() ?? "";
                        _chatHistory.DeleteConversation(delId);
                        if (_activeChatId == delId)
                            _activeChatId = _chatHistory.GetRecent().FirstOrDefault()?.Id ?? "";
                        PushChatState();
                    }
                    break;

                case "chat_clear_all":
                    if (!IsLiveMode)
                    {
                        _chatHistory.ClearAll();
                        _activeChatId = "";
                        PushChatState();
                    }
                    break;

                case "chat_send":
                    if (!IsLiveMode)
                    {
                        var cText = root.TryGetProperty("text", out var cx) ? (cx.GetString() ?? "").Trim() : "";
                        var routeMode = root.TryGetProperty("routeMode", out var rm) ? (rm.GetString() ?? "auto") : "auto";
                        var atts = ParseChatAttachments(root);
                        if (cText.Length > 0 || atts.Count > 0)
                            _ = Task.Run(() => HandleChatSendAsync(cText, routeMode, atts));
                    }
                    break;

                case "chat_transcribe":
                    if (!IsLiveMode)
                    {
                        if (!_mic.IsSupported)
                        {
                            EmitRaw(new { type = "fallback_web_speech", target = "chat" });
                        }
                        else if (!_mic.IsRecording)
                        {
                            lock (_chatPcmLock) _chatPcmBuffer.SetLength(0);
                            _chatTranscribeToComposer = true;
                            _mic.DetectorEnabled = true;
                            if (!_mic.Start(out _))
                            {
                                _chatTranscribeToComposer = false;
                                EmitRaw(new { type = "fallback_web_speech", target = "chat" });
                            }
                            else
                            {
                                PushMicState();
                                EmitRaw(new { type = "chat_transcribing", active = true });
                            }
                        }
                        else
                        {
                            byte[] pcm;
                            bool wasChat = _chatTranscribeToComposer;
                            lock (_chatPcmLock)
                            {
                                pcm = _chatPcmBuffer.ToArray();
                                _chatPcmBuffer.SetLength(0);
                            }
                            _mic.Stop();
                            PushMicState();
                            if (wasChat && pcm.Length >= 3200)
                            {
                                var wav = UtteranceDetector.ToWav(pcm);
                                _ = Task.Run(() => TranscribeAndExecuteKeepMicAsync(wav));
                            }
                            else
                            {
                                _chatTranscribeToComposer = false;
                                EmitRaw(new { type = "chat_transcribing", active = false });
                            }
                        }
                    }
                    break;

                case "run_command":
                {
                    var text = root.TryGetProperty("text", out var tx) ? (tx.GetString() ?? "").Trim() : "";
                    if (text.Length > 0) _ = Task.Run(() => RunUserCommandAsync(text));
                    break;
                }

                case "voice_transcript":
                {
                    var text = root.TryGetProperty("text", out var tx) ? (tx.GetString() ?? "").Trim() : "";
                    bool ttsEchoWindow = _ttsSpeaking || (DateTime.UtcNow - _ttsEndedUtc).TotalMilliseconds < 1000;
                    if (text.Length > 0 && !(ttsEchoWindow && !VoiceCommands.IsStop(text)) && !_echoFilter.IsLikelyEchoOrDuplicate(text))
                    {
                        if (TryResolvePendingConfirmFromVoice(text, "web-speech")) break;
                        _ = Task.Run(() => RunUserCommandAsync(text));
                    }
                    break;
                }

                case "tts_state":
                {
                    bool sp = root.TryGetProperty("speaking", out var spEl) && spEl.ValueKind == JsonValueKind.True;
                    _ttsSpeaking = sp;
                    if (!sp) _ttsEndedUtc = DateTime.UtcNow;
                    _mic.SetSuppressed(sp);
                    if (_live is ChatStreamSession css) css.SetVoiceSuppressed(sp);
                    break;
                }

                case "toggle_mic":
                    _ = Task.Run(ToggleMicAsync);
                    break;

                case "stop":
                    if (LiveActive) _ = Task.Run(() => StopLiveAsync("Streaming session stopped."));
                    else StopCurrent();
                    break;

                case "toggle_pause":
                    TogglePause();
                    break;

                case "toggle_mode":
                    await ToggleModeAsync();
                    break;

                case "toggle_speed":
                    SaveSettings(_settings with { Speed = _settings.Speed == SteeringSpeed.Fastest ? SteeringSpeed.Default : SteeringSpeed.Fastest });
                    EmitStatus($"Speed: {(_settings.Speed == SteeringSpeed.Fastest ? "Fast" : "Std")}", JsToastKind.Info, NotificationReason.Info, speak: false);
                    break;

                case "toggle_voice":
                    SaveSettings(_settings with { SpeakResponses = !_settings.SpeakResponses });
                    if (!_settings.SpeakResponses)
                    {
                        _audioPlayer.Clear();
                        EmitRaw(new { type = "stop_speech" });
                    }
                    EmitStatus(_settings.SpeakResponses ? "Voice responses enabled." : "Voice responses muted.", JsToastKind.Info, NotificationReason.Info, speak: false);
                    break;

                case "set_theme":
                {
                    var reqTheme = root.TryGetProperty("theme", out var thEl) ? thEl.GetString() : null;
                    var normalized = UiThemes.Normalize(reqTheme);
                    if (!string.Equals(_settings.Theme, normalized, StringComparison.OrdinalIgnoreCase))
                        SaveSettings(_settings with { Theme = normalized });
                    else
                        EmitRaw(new { type = "theme", theme = normalized });
                    var opt = UiThemes.All.FirstOrDefault(t => t.Id == normalized);
                    EmitStatus($"Theme: {opt?.Label ?? normalized}", JsToastKind.Info, NotificationReason.Info, speak: false);
                    break;
                }

                case "start_draw":
                    if (_annotation.IsSupported) _annotation.StartDrawing();
                    else EmitRaw(new { type = "draw_pad", theme = UiThemes.Normalize(_settings.Theme) });
                    break;

                case "open_draw_pad":
                    EmitRaw(new { type = "draw_pad", theme = UiThemes.Normalize(_settings.Theme) });
                    break;

                case "show_annotation":
                {
                    var title = root.TryGetProperty("title", out var tiEl) ? tiEl.GetString() ?? "Annotation" : "Annotation";
                    var message = root.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "" : "";
                    int ax = root.TryGetProperty("x", out var xEl) && xEl.TryGetInt32(out var xv) ? xv : 0;
                    int ay = root.TryGetProperty("y", out var yEl) && yEl.TryGetInt32(out var yv) ? yv : 0;
                    int aw = root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv) ? wv : 0;
                    int ah = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : 0;
                    if (ax > 0 || ay > 0)
                        _overlay.Show(new ScreenStep("annotate", X: ax, Y: ay, Width: aw, Height: ah, Label: title, Text: message));
                    EmitRawJson(JsBridgeCodec.SerializeAnnotation(Guid.NewGuid().ToString("N")[..10], title, message, ax, ay, aw, ah, 0));
                    break;
                }

                case "show_message":
                {
                    var title = root.TryGetProperty("title", out var tiEl) ? tiEl.GetString() ?? "Nano" : "Nano";
                    var message = root.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "" : "";
                    var html = root.TryGetProperty("html", out var hEl) ? hEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(message) || !string.IsNullOrWhiteSpace(html))
                        EmitRawJson(JsBridgeCodec.SerializeMessageBox(Guid.NewGuid().ToString("N")[..10], title, message, JsToastKind.Info, 0, html: html));
                    break;
                }

                case "annotation_submitted":
                {
                    var note = root.TryGetProperty("note", out var nEl) ? nEl.GetString() ?? "" : "";
                    var strokesCount = root.TryGetProperty("strokes", out var stEl) && stEl.TryGetInt32(out var sc) ? sc : 0;
                    bool sendAsCmd = root.TryGetProperty("run", out var rEl) && rEl.ValueKind == JsonValueKind.True;
                    var summary = string.IsNullOrWhiteSpace(note)
                        ? $"Annotation saved ({strokesCount} stroke{(strokesCount == 1 ? "" : "s")})."
                        : note.Trim();
                    RecordActivity("ANNOTATE", summary, AgentState.Completed, verified: true);
                    if (!sendAsCmd)
                        EmitRawJson(JsBridgeCodec.SerializeAnnotation(Guid.NewGuid().ToString("N")[..10], "Pinned Annotation", summary, 0, 0, 0, 0, 0));
                    EmitStatus(summary, JsToastKind.Success, NotificationReason.Info, speak: false);
                    if (sendAsCmd && !string.IsNullOrWhiteSpace(note))
                        _ = Task.Run(() => RunUserCommandAsync(note.Trim()));
                    break;
                }

                case "clear_drawings":
                case "clear_annotations":
                    _annotation.Clear();
                    _overlay.Clear();
                    EmitStatus("Drawings and annotations cleared.", JsToastKind.Info, NotificationReason.Info, speak: false);
                    break;

                case "quick_inspect":
                    _ = Task.Run(InspectFrontWindowAsync);
                    break;

                case "open_log":
                    OpenActionLog();
                    break;

                case "save_settings":
                    ApplySettingsJson(root);
                    break;

                case "test_active_api":
                    _ = Task.Run(TestActiveApiAsync);
                    break;

                case "test_mcp_server":
                {
                    var srv = ParseMcpServerElement(root.TryGetProperty("server", out var se) ? se : root, null);
                    _ = Task.Run(async () =>
                    {
                        var res = await _mcp.TestServerAsync(srv, CancellationToken.None);
                        EmitRaw(new
                        {
                            type = "mcp_test_result",
                            id = res.Id,
                            ok = res.Ok,
                            tools = res.Tools.Select(t => new { name = t.Name, description = t.Description }).ToArray(),
                            message = res.Message
                        });
                    });
                    break;
                }

                case "test_vector_db":
                {
                    var vdb = ParseVectorDbElement(root.TryGetProperty("vectorDb", out var ve) ? ve : root, null);
                    _ = Task.Run(async () =>
                    {
                        var res = await _vectorDb.TestAsync(vdb, CancellationToken.None);
                        EmitRaw(new { type = "vectordb_test_result", id = res.Id, ok = res.Ok, count = res.Count, message = res.Message });
                    });
                    break;
                }

                case "vectordb_ingest":
                {
                    var vdb = ParseVectorDbElement(root.TryGetProperty("vectorDb", out var ve) ? ve : root, null);
                    var src = root.TryGetProperty("source", out var srEl) ? srEl.GetString() ?? "manual" : "manual";
                    var txt = root.TryGetProperty("text", out var txEl) ? txEl.GetString() : null;
                    var fp = root.TryGetProperty("filePath", out var fpEl) ? fpEl.GetString() : null;
                    _ = Task.Run(async () =>
                    {
                        var res = await _vectorDb.IngestAsync(vdb, src, txt, fp, CancellationToken.None);
                        EmitRaw(new { type = "vectordb_ingest_result", id = res.Id, ok = res.Ok, addedChunks = res.AddedChunks, count = res.Count, message = res.Message });
                    });
                    break;
                }

                case "vectordb_clear":
                {
                    var vdb = ParseVectorDbElement(root.TryGetProperty("vectorDb", out var ve) ? ve : root, null);
                    _ = Task.Run(async () =>
                    {
                        var res = await _vectorDb.ClearAsync(vdb, CancellationToken.None);
                        EmitRaw(new { type = "vectordb_test_result", id = res.Id, ok = res.Ok, count = res.Count, message = res.Message });
                    });
                    break;
                }

                case "list_ollama_models":
                {
                    var reqUrl = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : _settings.EndpointUrl;
                    var target = root.TryGetProperty("target", out var tgEl) ? (tgEl.GetString() ?? "chat") : "chat";
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var models = await ConfigurableLlmClient.FetchOllamaModelsAsync(reqUrl, CancellationToken.None);
                            EmitRaw(new
                            {
                                type = "ollama_models",
                                target,
                                ok = true,
                                models,
                                message = models.Count > 0 ? $"Found {models.Count} Ollama model(s)." : "Ollama is running, but no models are pulled yet (run: ollama pull llava)."
                            });
                        }
                        catch (Exception ex)
                        {
                            EmitRaw(new
                            {
                                type = "ollama_models",
                                target,
                                ok = false,
                                models = Array.Empty<string>(),
                                message = $"Ollama not reachable at {reqUrl ?? "http://localhost:11434"}: {ex.Message}"
                            });
                        }
                    });
                    break;
                }

                case "preview_voice":
                {
                    var sample = root.TryGetProperty("text", out var sEl) ? sEl.GetString() : null;
                    VoiceGender? gOv = root.TryGetProperty("voiceGender", out var gEl) &&
                                       Enum.TryParse<VoiceGender>(gEl.GetString(), true, out var gv) ? gv : null;
                    VoiceAccent? aOv = root.TryGetProperty("voiceAccent", out var aEl) &&
                                       Enum.TryParse<VoiceAccent>(aEl.GetString(), true, out var av) ? av : null;
                    double? rOv = root.TryGetProperty("voiceRate", out var rEl) && rEl.TryGetDouble(out var rv) ? rv : null;
                    double? vOv = root.TryGetProperty("voiceVolume", out var vEl) && vEl.TryGetDouble(out var vv) ? vv : null;
                    Speak(string.IsNullOrWhiteSpace(sample) ? "Hello! I am Nano, your desktop assistant." : sample,
                        force: true, allowDuringLiveSpeak: true, genderOverride: gOv, accentOverride: aOv, rateOverride: rOv, volumeOverride: vOv);
                    break;
                }

                case "confirm_result":
                    if (JsBridgeCodec.TryParseConfirmResult(rawJson, out var cr) && cr is not null)
                    {
                        TaskCompletionSource<JsConfirmResult>? tcs;
                        lock (_pendingLock) _pendingConfirms.Remove(cr.RequestId, out tcs);
                        tcs?.TrySetResult(cr);
                    }
                    break;

                case "input_result":
                    if (JsBridgeCodec.TryParseInputResult(rawJson, out var ir) && ir is not null)
                    {
                        TaskCompletionSource<JsInputResult>? tcs;
                        lock (_pendingLock) _pendingInputs.Remove(ir.RequestId, out tcs);
                        tcs?.TrySetResult(ir);
                    }
                    break;

                case "clear_history":
                    _activity.Clear();
                    _history.Clear();
                    PushHistory();
                    break;

                case "reset_session":
                    if (LiveActive) await StopLiveAsync("Session reset.");
                    StopCurrent();
                    _cachedElements = Array.Empty<UiElement>();
                    _liveElements.Clear();
                    _rawAttempts.Clear();
                    _repeat.Reset();
                    _repeatLive.Reset();
                    _echoFilter.Reset();
                    _annotation.Clear();
                    _overlay.Clear();
                    EmitStatus("Session memory reset.", JsToastKind.Info, NotificationReason.Info, speak: false);
                    break;
            }
        }
        catch (Exception ex)
        {
            EmitStatus($"Bridge error: {ex.Message}", JsToastKind.Error, NotificationReason.Confusion, speak: false);
        }
    }

    // ------------------------------------------------------------------ stop / pause / takeover / hotkey

    public void StopCurrent(bool keepMic = false)
    {
        if (!keepMic && _mic.IsRecording && !LiveActive) _mic.Stop();
        _guard.Deactivate();
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        _isPaused = false;
        _voiceHold = false;
        _resumeSignal?.TrySetCanceled();
        _resumeSignal = null;
        _overlay.Clear();
        _audioPlayer.Clear();
        _stateMachine.Stop("Stopped by user");
        EmitRaw(new { type = "stop_speech" });
        EmitRaw(new { type = "clear_toasts" });
        PushMicState();
        EmitStatus("Stopped.", JsToastKind.Warning, NotificationReason.Info, speak: false);
        _hooks.OnIdleMemoryTrim();
    }

    public void TogglePause()
    {
        if (_stateMachine.State == AgentState.Paused)
        {
            _isPaused = false;
            _resumeSignal?.TrySetResult(true);
            _stateMachine.TryResume(contextStillValid: true);
            EmitStatus("Resumed.", JsToastKind.Info, NotificationReason.Progress, speak: false);
        }
        else if (_stateMachine.IsActive)
        {
            _isPaused = true;
            _resumeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stateMachine.Pause("Paused by user");
            EmitStatus("Paused.", JsToastKind.Warning, NotificationReason.Info, speak: false);
        }
    }

    private void OnTakeover()
    {
        if (LiveActive) LiveHalt("took the mouse or keyboard", announce: true);
        else if (_cts is not null) StopCurrent(keepMic: true);
    }

    private void OnEscapeTwice()
    {
        if (LiveActive) _ = Task.Run(() => StopLiveAsync("Stopped (double Esc)."));
        else if (_cts is not null) StopCurrent(keepMic: true);
    }

    private void OnGlobalHotkey()
    {
        if (_cts is not null && !LiveActive) { StopCurrent(keepMic: true); return; }
        EmitRaw(new { type = "focus_input" });
    }

    private void OnDrawingChanged(bool drawing)
    {
        if (drawing)
        {
            _guard.Disarm();
            EmitStatus("Drawing: drag to mark • right-click undoes • Esc finishes.", JsToastKind.Info, NotificationReason.Info, speak: false);
            return;
        }
        if (_annotation.HasStrokes)
        {
            if (LiveActive && _live is { IsConnected: true } lv)
                _ = lv.SendTextAsync("I drew red marks on the screen to show exactly what I mean.");
            else if (_agent is not null)
                RedirectAgent("I drew red marks on the screen to show exactly what I mean.", "drawing");
            else
                EmitStatus("Marked! Now type or say what to do with it (e.g. “click this”).", JsToastKind.Success, NotificationReason.Info, speak: false);
        }
        else
        {
            EmitStatus("Drawing finished.", JsToastKind.Info, NotificationReason.Info, speak: false);
        }
    }

    private void OnRequestSent()
    {
        _usage.Increment();
        PushUsage();
    }

    private async Task ToggleModeAsync()
    {
        StopCurrent();
        if (LiveActive) await StopLiveAsync(null);
        var next = IsLiveMode ? AppMode.Chat : AppMode.Live;
        SaveSettings(_settings with { Mode = next });
        PushMicState();
        PushChatState();
        var label = next == AppMode.Live ? "Streaming API Mode" : "Chat API Mode";
        EmitStatus($"Switched to {label}.", JsToastKind.Info, NotificationReason.Info, speak: false);
    }

    // ------------------------------------------------------------------ mic + transcription

    private async Task ToggleMicAsync()
    {
        if (!_mic.IsSupported)
        {
            EmitRaw(new { type = "fallback_web_speech" });
            return;
        }

        if (IsLiveMode) { await LiveToggleMicAsync(); return; }

        if (!_mic.IsRecording)
        {
            _mic.DetectorEnabled = true;
            if (!_mic.Start(out var err))
            {
                EmitStatus(err ?? "Microphone failed to start.", JsToastKind.Error, NotificationReason.Confusion, speak: false);
                PushMicState();
                return;
            }
            PushMicState();
            EmitStatus("Listening… runs 2s after you pause (mic stays on).", JsToastKind.Info, NotificationReason.Info, speak: false);
        }
        else
        {
            _mic.Stop();
            PushMicState();
            EmitStatus("Mic stopped.", JsToastKind.Info, NotificationReason.Info, speak: false);
        }
    }

    private void OnMicCountdown(int remaining)
    {
        if (!_mic.IsRecording || _cts is not null || _isTranscribing || IsLiveMode) return;
        EmitRaw(new { type = "mic_state", label = remaining < 2 ? $"HEARD • {remaining}s" : "HEARING", active = true });
    }

    private void OnMicSpeechState(bool speaking)
    {
        if (_agent is not null)
        {
            if (speaking) _voiceHold = true;
            else if (_wavQueue.Count == 0 && !_drainingWavs) _voiceHold = false;
        }
        if (!_mic.IsRecording || _cts is not null || _isTranscribing || IsLiveMode) return;
        EmitRaw(new { type = "mic_state", label = speaking ? "HEARING" : "LISTENING", active = true });
    }

    private void OnMicUtterance(byte[] wav)
    {
        if (IsLiveMode) return;
        if (_wavQueue.Count >= 3) _wavQueue.Dequeue();
        _wavQueue.Enqueue(wav);
        if (!_drainingWavs) _ = Task.Run(DrainUtterancesAsync);
    }

    private async Task DrainUtterancesAsync()
    {
        _drainingWavs = true;
        try
        {
            while (_wavQueue.Count > 0)
                await TranscribeAndExecuteKeepMicAsync(_wavQueue.Dequeue());
        }
        finally
        {
            _drainingWavs = false;
            if (_wavQueue.Count == 0) _voiceHold = false;
        }
    }

    private async Task TranscribeAndExecuteKeepMicAsync(byte[] wavBytes)
    {
        if (wavBytes.Length <= 44) return;
        _isTranscribing = true;
        EmitRaw(new { type = "mic_state", label = "TRANSCRIBING", active = true });
        EmitStatus("Transcribing…", JsToastKind.Progress, NotificationReason.Progress, speak: false);

        string transcript;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            transcript = TranscriptFilter.Clean(await _llm.TranscribeAudioAsync(_settings, wavBytes, _hooks.TryOfflineTranscribeWavAsync, cts.Token));
        }
        catch (NotSupportedException ex) when (ex.Message == ConfigurableLlmClient.WebSpeechFallbackSignal)
        {
            bool toChat = _chatTranscribeToComposer;
            _chatTranscribeToComposer = false;
            lock (_chatPcmLock) _chatPcmBuffer.SetLength(0);
            EmitRaw(new { type = "chat_transcribing", active = false });
            EmitRaw(new { type = "fallback_web_speech", target = toChat ? "chat" : "command" });
            EmitStatus("Switched to built-in speech recognition for this LLM.", JsToastKind.Info, NotificationReason.Info, speak: false);
            return;
        }
        catch (Exception ex)
        {
            _chatTranscribeToComposer = false;
            lock (_chatPcmLock) _chatPcmBuffer.SetLength(0);
            EmitRaw(new { type = "chat_transcribing", active = false });
            EmitStatus($"Voice error (mic still on): {ex.Message}", JsToastKind.Error, NotificationReason.Confusion, speak: false);
            return;
        }
        finally
        {
            _isTranscribing = false;
            PushMicState();
        }

        if (_chatTranscribeToComposer && !IsLiveMode)
        {
            _chatTranscribeToComposer = false;
            lock (_chatPcmLock) _chatPcmBuffer.SetLength(0);
            _mic.Stop();
            PushMicState();
            EmitRaw(new { type = "chat_transcribing", active = false });
            if (!string.IsNullOrWhiteSpace(transcript))
                EmitRaw(new { type = "chat_transcript", text = transcript });
            else
                EmitStatus("No clear speech detected — try speaking closer to the mic.", JsToastKind.Info, NotificationReason.Info, speak: false);
            return;
        }

        bool ttsEchoWindow = _ttsSpeaking || (DateTime.UtcNow - _ttsEndedUtc).TotalMilliseconds < 1000 || (DateTime.UtcNow - _liveAudioEndedUtc).TotalMilliseconds < 850;
        if (string.IsNullOrWhiteSpace(transcript) ||
            (ttsEchoWindow && !VoiceCommands.IsStop(transcript)) ||
            _echoFilter.IsLikelyEchoOrDuplicate(transcript)) return;
        if (TryResolvePendingConfirmFromVoice(transcript, "voice")) return;
        if (VoiceCommands.IsStop(transcript))
        {
            _wavQueue.Clear();
            _voiceHold = false;
            StopCurrent(keepMic: true);
            return;
        }
        if (_agent is not null) { RedirectAgent(transcript, "voice"); return; }

        _ = Task.Run(() => RunUserCommandAsync(transcript, keepMic: true));
    }

    private async Task WaitVoiceHoldAsync(CancellationToken token)
    {
        int waited = 0;
        while (_voiceHold && waited < 9000)
        {
            await Task.Delay(100, token);
            waited += 100;
        }
        _voiceHold = false;
    }

    // ------------------------------------------------------------------ settings / inspect / log

    private void SaveSettings(LlmSettings next)
    {
        _settings = next;
        _overlay.SetTheme(_settings.Theme);
        _hooks.SetMouseSpeed(_settings.Speed == SteeringSpeed.Fastest ? MouseSpeed.Fast : _settings.Mouse);
        try { _configStore.Save(_settings); } catch { }
        PushSettings();
        PushUsage();
    }

    private void ApplySettingsJson(JsonElement root)
    {
        var s = root.TryGetProperty("settings", out var obj) ? obj : root;
        static string Str(JsonElement e, string name, string fallback)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? fallback) : fallback;
        static bool Bool(JsonElement e, string name, bool fallback)
            => e.TryGetProperty(name, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : fallback;
        static int Int(JsonElement e, string name, int fallback)
            => e.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : fallback;
        static double Dbl(JsonElement e, string name, double fallback)
            => e.TryGetProperty(name, out var p) && p.TryGetDouble(out var v) ? v : fallback;

        var mode = string.Equals(Str(s, "mode", _settings.Mode.ToString()), "live", StringComparison.OrdinalIgnoreCase)
            ? AppMode.Live : AppMode.Chat;
        var speed = string.Equals(Str(s, "speed", _settings.Speed.ToString()), "fastest", StringComparison.OrdinalIgnoreCase)
            ? SteeringSpeed.Fastest : SteeringSpeed.Default;
        var mouse = Enum.TryParse<MouseSpeed>(Str(s, "mouseSpeed", _settings.Mouse.ToString()), true, out var ms) ? ms : _settings.Mouse;
        var gender = Enum.TryParse<VoiceGender>(Str(s, "voiceGender", _settings.VoiceGender.ToString()), true, out var vg) ? vg : _settings.VoiceGender;
        var accent = Enum.TryParse<VoiceAccent>(Str(s, "voiceAccent", _settings.VoiceAccent.ToString()), true, out var va) ? va : _settings.VoiceAccent;
        var chatProto = Enum.TryParse<LlmProtocol>(Str(s, "protocol", _settings.Protocol.ToString()), true, out var cp) ? cp : _settings.Protocol;
        var streamProto = Enum.TryParse<LlmProtocol>(Str(s, "streamingProtocol", _settings.StreamingProtocol.ToString()), true, out var sp) ? sp : _settings.StreamingProtocol;
        var liveEngine = Enum.TryParse<LiveBackend>(Str(s, "liveEngine", _settings.LiveEngine.ToString()), true, out var le) ? le : _settings.LiveEngine;

        var mcpServers = ParseMcpServersArray(s, _settings.McpServers);
        var vectorDbs = ParseVectorDbsArray(s, _settings.VectorDbs);

        // Preserve existing Chat/Live API key if omitted with hasApiKey/hasLiveApiKey=true
        var apiKey = s.TryGetProperty("apiKey", out _) ? Str(s, "apiKey", "").Trim()
            : (Bool(s, "hasApiKey", false) ? _settings.ApiKey : _settings.ApiKey);
        var liveApiKey = s.TryGetProperty("liveApiKey", out _) ? Str(s, "liveApiKey", "").Trim()
            : (Bool(s, "hasLiveApiKey", false) ? _settings.LiveApiKey : _settings.LiveApiKey);

        var updated = _settings with
        {
            Mode = mode,
            Speed = speed,
            Mouse = mouse,
            PresetName = Str(s, "presetName", _settings.PresetName),
            Protocol = chatProto,
            EndpointUrl = Str(s, "endpointUrl", _settings.EndpointUrl).Trim(),
            Model = Str(s, "model", _settings.Model).Trim(),
            ApiKey = apiKey,
            StreamChat = Bool(s, "streamChat", _settings.StreamChat),
            StreamingPresetName = Str(s, "streamingPresetName", _settings.StreamingPresetName),
            StreamingProtocol = streamProto,
            StreamingEndpointUrl = Str(s, "streamingEndpointUrl", _settings.StreamingEndpointUrl).Trim(),
            LiveModel = Str(s, "liveModel", _settings.LiveModel).Trim(),
            LiveApiKey = liveApiKey,
            LiveEngine = liveEngine,
            LiveSpeak = Bool(s, "liveSpeak", _settings.LiveSpeak),
            SpeakResponses = Bool(s, "speakResponses", _settings.SpeakResponses),
            ShowJsPopups = Bool(s, "showJsPopups", _settings.ShowJsPopups),
            ConfirmRisky = Bool(s, "confirmRisky", _settings.ConfirmRisky),
            KeepActionLog = Bool(s, "keepActionLog", _settings.KeepActionLog),
            DailyCap = Math.Max(0, Int(s, "dailyCap", _settings.DailyCap)),
            VoiceGender = gender,
            VoiceAccent = accent,
            PreferredVoiceName = Str(s, "preferredVoiceName", _settings.PreferredVoiceName),
            VoiceRate = Math.Clamp(Dbl(s, "voiceRate", _settings.VoiceRate), 0.5, 2.0),
            VoiceVolume = Math.Clamp(Dbl(s, "voiceVolume", _settings.VoiceVolume), 0.0, 1.0),
            DisplayIndex = Math.Max(0, Int(s, "displayIndex", _settings.DisplayIndex)),
            CustomInstructions = Str(s, "customInstructions", _settings.CustomInstructions),
            Theme = UiThemes.Normalize(Str(s, "theme", _settings.Theme)),
            McpServers = mcpServers,
            VectorDbs = vectorDbs
        };

        bool voiceChanged = updated.VoiceGender != _settings.VoiceGender || updated.VoiceAccent != _settings.VoiceAccent;
        SaveSettings(updated);
        if (voiceChanged && LiveActive)
            _ = Task.Run(() => StopLiveAsync("Voice changed — will use your selected voice on the next request."));
        EmitStatus($"Settings saved ({(updated.Mode == AppMode.Live ? "Streaming" : "Chat")} API Mode active).", JsToastKind.Success, NotificationReason.Info, speak: false);
    }

    private List<McpServerConfig> ParseMcpServersArray(JsonElement s, List<McpServerConfig>? existing)
    {
        if (!s.TryGetProperty("mcpServers", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return existing?.ToList() ?? new List<McpServerConfig>();
        var list = new List<McpServerConfig>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = el.TryGetProperty("id", out var iEl) ? iEl.GetString() ?? "" : "";
            var prev = existing?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            list.Add(ParseMcpServerElement(el, prev));
        }
        return list;
    }

    private McpServerConfig ParseMcpServerElement(JsonElement el, McpServerConfig? prev)
    {
        static string S(JsonElement e, string n, string fb) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? fb) : fb;
        static bool B(JsonElement e, string n, bool fb) => e.TryGetProperty(n, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : fb;
        var id = S(el, "id", prev?.Id ?? Guid.NewGuid().ToString("N")[..8]).Trim();
        if (id.Length == 0) id = Guid.NewGuid().ToString("N")[..8];
        var existingById = prev ?? _settings.McpServers?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        string token = el.TryGetProperty("authToken", out _) ? S(el, "authToken", "").Trim()
            : (B(el, "hasAuthToken", false) ? (existingById?.AuthToken ?? "") : "");
        return new McpServerConfig(
            Id: id,
            Name: S(el, "name", existingById?.Name ?? "MCP Server").Trim(),
            Transport: S(el, "transport", existingById?.Transport ?? "stdio").Trim().ToLowerInvariant(),
            Command: S(el, "command", existingById?.Command ?? "").Trim(),
            Arguments: S(el, "arguments", existingById?.Arguments ?? "").Trim(),
            EndpointUrl: S(el, "endpointUrl", existingById?.EndpointUrl ?? "").Trim(),
            AuthToken: token,
            Enabled: B(el, "enabled", existingById?.Enabled ?? false),
            ConfirmCalls: B(el, "confirmCalls", existingById?.ConfirmCalls ?? true));
    }

    private List<VectorDbConfig> ParseVectorDbsArray(JsonElement s, List<VectorDbConfig>? existing)
    {
        if (!s.TryGetProperty("vectorDbs", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return existing?.ToList() ?? new List<VectorDbConfig>();
        var list = new List<VectorDbConfig>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = el.TryGetProperty("id", out var iEl) ? iEl.GetString() ?? "" : "";
            var prev = existing?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            list.Add(ParseVectorDbElement(el, prev));
        }
        return list;
    }

    private VectorDbConfig ParseVectorDbElement(JsonElement el, VectorDbConfig? prev)
    {
        static string S(JsonElement e, string n, string fb) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? fb) : fb;
        static bool B(JsonElement e, string n, bool fb) => e.TryGetProperty(n, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : fb;
        static int I(JsonElement e, string n, int fb) => e.TryGetProperty(n, out var p) && p.TryGetInt32(out var v) ? v : fb;
        static double D(JsonElement e, string n, double fb) => e.TryGetProperty(n, out var p) && p.TryGetDouble(out var v) ? v : fb;
        var id = S(el, "id", prev?.Id ?? Guid.NewGuid().ToString("N")[..8]).Trim();
        if (id.Length == 0) id = Guid.NewGuid().ToString("N")[..8];
        var ex = prev ?? _settings.VectorDbs?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        string apiKey = el.TryGetProperty("apiKey", out _) ? S(el, "apiKey", "").Trim()
            : (B(el, "hasApiKey", false) ? (ex?.ApiKey ?? "") : "");
        string embKey = el.TryGetProperty("embeddingApiKey", out _) ? S(el, "embeddingApiKey", "").Trim()
            : (B(el, "hasEmbeddingApiKey", false) ? (ex?.EmbeddingApiKey ?? "") : "");
        return new VectorDbConfig(
            Id: id,
            Name: S(el, "name", ex?.Name ?? "Vector DB").Trim(),
            Enabled: B(el, "enabled", ex?.Enabled ?? false),
            Provider: S(el, "provider", ex?.Provider ?? "localjson").Trim().ToLowerInvariant(),
            EndpointUrl: S(el, "endpointUrl", ex?.EndpointUrl ?? "").Trim(),
            Collection: S(el, "collection", ex?.Collection ?? "nanosky").Trim(),
            ApiKey: apiKey,
            Embedding: S(el, "embedding", ex?.Embedding ?? "local").Trim().ToLowerInvariant(),
            EmbeddingEndpointUrl: S(el, "embeddingEndpointUrl", ex?.EmbeddingEndpointUrl ?? "").Trim(),
            EmbeddingModel: S(el, "embeddingModel", ex?.EmbeddingModel ?? "").Trim(),
            EmbeddingApiKey: embKey,
            TopK: Math.Clamp(I(el, "topK", ex?.TopK ?? 5), 1, 50),
            MinScore: Math.Clamp(D(el, "minScore", ex?.MinScore ?? 0.25), 0.0, 1.0),
            AutoInjectRag: B(el, "autoInjectRag", ex?.AutoInjectRag ?? true));
    }

    private async Task TestActiveApiAsync()
    {
        EmitStatus("Testing active API connection…", JsToastKind.Progress, NotificationReason.Progress, speak: false);
        try
        {
            var result = await _llm.TestActiveConnectionAsync(_settings, CancellationToken.None);
            EmitRaw(new { type = "test_result", ok = true, message = result });
            EmitStatus($"Connection ok: {result}", JsToastKind.Success, NotificationReason.Info, speak: false);
        }
        catch (Exception ex)
        {
            EmitRaw(new { type = "test_result", ok = false, message = ex.Message });
            EmitStatus($"Connection failed: {ex.Message}", JsToastKind.Error, NotificationReason.Confusion, speak: false);
        }
    }

    private async Task InspectFrontWindowAsync()
    {
        EmitStatus("Inspecting the front window…", JsToastKind.Progress, NotificationReason.Progress, speak: false);
        try
        {
            var wins = _hooks.CandidateWindows(1);
            if (wins.Count == 0)
            {
                EmitStatus("No other window to inspect.", JsToastKind.Warning, NotificationReason.Info, speak: false);
                return;
            }
            var hwnd = wins[0];
            var els = await Task.Run(() => _hooks.ScanWindow(hwnd, 120));
            var desc = _hooks.DescribeWindow(hwnd);
            var text = $"{desc}\n{els.Count} controls found:\n" +
                       string.Join("\n", els.Select(x => $"[{x.Id}] {x.Kind} \"{x.Name}\" @({x.CenterX},{x.CenterY})"));
            bool copied = _hooks.SetClipboardText(text);
            EmitRaw(new
            {
                type = "inspect_result",
                title = $"What Nano sees — {desc}",
                content = text,
                copied
            });
            EmitStatus($"Saw {els.Count} controls in {desc}{(copied ? " (copied)" : "")}.", JsToastKind.Success, NotificationReason.Info, speak: false);
        }
        catch (Exception ex)
        {
            EmitStatus($"Inspect failed: {ex.Message}", JsToastKind.Error, NotificationReason.Confusion, speak: false);
        }
    }

    private void OpenActionLog()
    {
        if (!File.Exists(ActionLog.PathOnDisk))
        {
            EmitStatus("No action log yet (enable 'Keep Action Log' in Settings).", JsToastKind.Warning, NotificationReason.Info, speak: false);
            return;
        }
        if (!_hooks.OpenFileInShell(ActionLog.PathOnDisk))
            EmitStatus($"Log path: {ActionLog.PathOnDisk}", JsToastKind.Info, NotificationReason.Info, speak: false);
    }

    // ------------------------------------------------------------------ command entry & sequencing

    public Task RunUserCommandAsync(string prompt) => RunUserCommandAsync(prompt, keepMic: false);

    public async Task RunUserCommandAsync(string prompt, bool keepMic)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;

        if (TryResolvePendingConfirmFromVoice(prompt, "typed")) return;

        if (VoiceCommands.IsStop(prompt))
        {
            if (LiveActive) LiveHalt("said stop", announce: true);
            else StopCurrent(keepMic);
            return;
        }

        // Redirect active agent instead of spawning overlapping loops.
        if (_agent is not null && _cts is not null && !_cts.IsCancellationRequested)
        {
            RedirectAgent(prompt, "typed");
            return;
        }

        _history.Add(prompt);
        if (_history.Count > 25) _history.RemoveAt(0);

        // Safe CAPTCHA boundary (spec §2.2) — NEVER click/solve/bypass "I am human" checks
        if (CaptchaGuard.IsCaptchaTargetOrRequest(prompt))
        {
            const string capMsg = "I cannot click or bypass human verification or CAPTCHA checks. Please complete it directly in your browser.";
            EmitStatus(capMsg, JsToastKind.Warning, NotificationReason.CaptchaRequired, speak: true);
            await RequestInputAsync("Human Verification Required", capMsg, ["Done — Continue", "Cancel"], CancellationToken.None);
            return;
        }

        // Strictly mutually exclusive: Streaming Mode uses persistent Live session
        if (IsLiveMode)
        {
            await LiveHandleTypedAsync(prompt);
            return;
        }

        StopCurrentQuiet();
        if (!keepMic && _mic.IsRecording) _mic.Stop();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        var taskId = _stateMachine.BeginTask();
        _repeat.Reset();
        _rawAttempts.Clear();
        bool hasExplicitCloseCount = BrowserCommandParser.TryGetExplicitCloseTabCount(prompt, out int explicitCloseCount);
        bool allowMultiClose = BrowserCommandParser.IsExplicitMultiTabGoal(prompt) || hasExplicitCloseCount;
        int targetCloseCount = hasExplicitCloseCount ? explicitCloseCount : (allowMultiClose ? 15 : 1);
        bool isSingleTabClose = BrowserCommandParser.IsSingleTabCloseGoal(prompt) || !allowMultiClose;
        _repeat.SetAllowMultiClose(allowMultiClose, targetCloseCount);
        lock (_speakLock) { _lastSpeakNorm = ""; _lastTaskMessageNorm = ""; }
        try { _guard.Activate(); } catch { }
        PushMicState();

        try
        {
            var parts = CommandSplitter.Split(prompt);
            if (parts.Count > 1 && !isSingleTabClose)
            {
                await RunSequenceAsync(parts, prompt, taskId, token);
            }
            else
            {
                await RunOneAsync(prompt, taskId, isSingleTabClose, inSequence: false, overall: null, token);
            }
        }
        catch (OperationCanceledException)
        {
            _stateMachine.Stop("Cancelled");
        }
        catch (Exception ex)
        {
            _stateMachine.Transition(AgentState.Failed, ex.Message);
            RecordActivity("ERROR", ex.Message, AgentState.Failed);
            EmitStatus(ex.Message, JsToastKind.Error, NotificationReason.Confusion, speak: true);
        }
        finally
        {
            _guard.Deactivate();
            _overlay.Clear();
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
            _agent = null;
            _voiceHold = false;
            _mic.SetPauseSeconds(2.0);
            _annotation.Clear();
            PushMicState();
            _hooks.OnIdleMemoryTrim();
        }
    }

    private async Task RunSequenceAsync(IReadOnlyList<string> parts, string overall, string taskId, CancellationToken token)
    {
        for (int i = 0; i < parts.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            EmitStatus($"Step {i + 1}/{parts.Count}: {parts[i]}", JsToastKind.Progress, NotificationReason.Progress, speak: false);
            var before = _hooks.SupportsDesktopAutomation ? _hooks.CaptureScreenSignature(_settings.DisplayIndex) : null;

            bool ok = await RunOneAsync(parts[i], taskId, BrowserCommandParser.IsSingleTabCloseGoal(parts[i]), inSequence: true, overall: overall, token);
            if (!ok)
            {
                var stopMsg = $"Stopped at step {i + 1}/{parts.Count} “{parts[i]}”: {_lastFailure}";
                _stateMachine.Transition(AgentState.Stopped, stopMsg);
                RecordActivity("STOPPED", stopMsg, AgentState.Stopped, verified: false);
                EmitStatus(stopMsg, JsToastKind.Warning, NotificationReason.Confusion, speak: true);
                return;
            }
            if (i < parts.Count - 1)
            {
                await Task.Delay(450, token);
                if (before is not null)
                    await ScreenWatcher.WaitForSettledAsync(before, 2200, 2, token, () => _hooks.CaptureScreenSignature(_settings.DisplayIndex) ?? before);
            }
        }
        _stateMachine.Transition(AgentState.Completed, $"Done: all {parts.Count} steps.");
        EmitStatus($"Done: all {parts.Count} steps.", JsToastKind.Success, NotificationReason.Completed, speak: true);
    }

    private async Task<bool> RunOneAsync(string prompt, string taskId, bool isSingleTabClose, bool inSequence, string? overall, CancellationToken token)
    {
        _lastFailure = "";

        // 0. Instant local draw / annotation / message commands (works on every platform, no API call needed)
        var trimmedLower = prompt.Trim().ToLowerInvariant();
        if (trimmedLower is "draw" or "start drawing" or "open draw" or "draw pad" or "sketch")
        {
            if (_annotation.IsSupported) _annotation.StartDrawing();
            else EmitRaw(new { type = "draw_pad", theme = UiThemes.Normalize(_settings.Theme) });
            if (!inSequence)
            {
                _stateMachine.Transition(AgentState.Completed, "Drawing pad opened.");
                EmitStatus("Drawing ready.", JsToastKind.Success, NotificationReason.Info, speak: false);
            }
            return true;
        }
        if (trimmedLower is "clear annotations" or "clear drawings" or "clear overlay")
        {
            _annotation.Clear();
            _overlay.Clear();
            if (!inSequence)
            {
                _stateMachine.Transition(AgentState.Completed, "Drawings and annotations cleared.");
                EmitStatus("Drawings and annotations cleared.", JsToastKind.Info, NotificationReason.Info, speak: false);
            }
            return true;
        }
        var msgMatch = Regex.Match(prompt.Trim(), @"^(?:show\s+message|message|display\s+message|popup\s+message)\s*[:\-]?\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (msgMatch.Success)
        {
            var body = msgMatch.Groups[1].Value.Trim();
            EmitRawJson(JsBridgeCodec.SerializeMessageBox(Guid.NewGuid().ToString("N")[..10], "Nano", body, JsToastKind.Info, 0));
            if (!inSequence)
            {
                _stateMachine.Transition(AgentState.Completed, "Message displayed.");
                RecordActivity("MESSAGE", body, AgentState.Completed, verified: true);
                var spoken = LooksLikeCode(body) ? "Displayed the code." : body;
                lock (_speakLock) _lastTaskMessageNorm = NormalizeSpeechDedup(spoken);
                Speak(spoken, force: false);
            }
            return true;
        }
        var annMatch = Regex.Match(prompt.Trim(), @"^(?:annotate|add\s+note|show\s+note|pin\s+note|annotation)\s*[:\-]?\s+(.+)$", RegexOptions.IgnoreCase);
        if (annMatch.Success)
        {
            var note = annMatch.Groups[1].Value.Trim();
            var disp = _displays.GetSelectedDisplay(_settings.DisplayIndex);
            var ax = disp.X + Math.Max(40, disp.Width / 2 - 120);
            var ay = disp.Y + Math.Max(60, disp.Height / 2 - 60);
            _overlay.Show(new ScreenStep("annotate", X: ax, Y: ay, Width: 240, Height: 120, Label: "Annotation", Text: note));
            EmitRawJson(JsBridgeCodec.SerializeAnnotation(Guid.NewGuid().ToString("N")[..10], "Annotation", note, ax, ay, 240, 120, 0));
            if (!inSequence)
            {
                _stateMachine.Transition(AgentState.Completed, "Annotation displayed.");
                RecordActivity("ANNOTATE", note, AgentState.Completed, verified: true);
            }
            return true;
        }

        // 1. Delete / clear text approval gate (strictly Remove/Delete/Money policy)
        if (IsDeleteTextCommand(prompt))
        {
            var approval = await RequestApprovalAsync(
                new ScreenStep("key", Text: "delete", Label: "Clear / delete text"),
                "Active Editor",
                RiskAssessor.EvaluatePolicy(new ScreenStep("click", Label: "Delete text"), "Active Editor", true),
                token);
            if (!approval.Approved)
            {
                _lastFailure = "Cancelled by user.";
                _stateMachine.Stop("Cancelled");
                EmitStatus("Text deletion cancelled.", JsToastKind.Warning, NotificationReason.Info, speak: true);
                return false;
            }
            if (_hooks.SupportsDesktopAutomation)
            {
                bool cleared = _hooks.ClearActiveText();
                var msg = cleared ? "Cleared text." : "Clear text attempted.";
                if (!inSequence)
                {
                    _stateMachine.Transition(AgentState.Completed, msg);
                    RecordActivity("ACTION", msg, AgentState.Completed, verified: cleared);
                    EmitStatus(msg, JsToastKind.Success, NotificationReason.Completed, speak: true);
                }
                return true;
            }
        }

        // 2. Taskbar instant lookup ("click Start", "show Chrome on taskbar")
        if (_hooks.SupportsDesktopAutomation && MentionsTaskbar(prompt))
        {
            var icons = await Task.Run(() => _hooks.GetTaskbarIcons(), token);
            if (TryBuildLocalTaskbarStep(prompt, icons, out var tbStep) && tbStep is not null)
            {
                await ExecuteStepAsync(tbStep, token);
                _guard.Disarm();
                if (!inSequence)
                {
                    _stateMachine.Transition(AgentState.Completed, $"Taskbar: {tbStep.Label}.");
                    EmitStatus($"Done: taskbar “{tbStep.Label}”.", JsToastKind.Success, NotificationReason.Completed, speak: true);
                }
                return true;
            }
        }

        // 3. Instant local click-by-name (supports click, double click, and right click + two-stage visual LocateRefinedAsync fallback!)
        bool pointsAtDrawing = _annotation.HasStrokes && Regex.IsMatch(prompt, @"\b(this|that|here|there|it)\b", RegexOptions.IgnoreCase);
        if (_hooks.SupportsDesktopAutomation && !pointsAtDrawing && ClickTarget.TryParseClickAction(prompt, out var clickTarget, out var clickAction))
        {
            if (CaptchaGuard.IsCaptchaTargetOrRequest(clickTarget))
            {
                EmitStatus("I cannot click human verification checks — please complete it directly.", JsToastKind.Warning, NotificationReason.CaptchaRequired, speak: true);
                _lastFailure = "CAPTCHA requires manual action.";
                return false;
            }
            string verbPast = clickAction == "double_click" ? "Double-clicked" : clickAction == "right_click" ? "Right-clicked" : "Clicked";
            var (found, seen) = await FindElementByNameAsync(clickTarget, inSequence ? 3500 : 0, token);
            if (found is not null)
            {
                var step = new ScreenStep(clickAction, X: found.CenterX, Y: found.CenterY, Width: found.W, Height: found.H, Label: found.Name);
                var policy = RiskAssessor.EvaluatePolicy(step, "Active Window", _settings.ConfirmRisky);
                if (policy.Outcome == PolicyOutcome.RequireApproval)
                {
                    var okAp = await RequestApprovalAsync(step, "Active Window", policy, token);
                    if (!okAp.Approved) { _lastFailure = "Cancelled."; return false; }
                }
                await ExecuteStepAsync(step, token);
                _guard.Disarm();
                if (!inSequence)
                {
                    _stateMachine.Transition(AgentState.Completed, $"{verbPast} “{found.Name}”.");
                    EmitStatus($"{verbPast} “{found.Name}”.", JsToastKind.Success, NotificationReason.Completed, speak: true);
                }
                return true;
            }

            // Not exposed via UIA: two-stage vision lookup (full-screen grid -> zoomed crop)
            try
            {
                var loc = await LocateRefinedAsync(clickTarget, token);
                if (loc.Found)
                {
                    var before = _hooks.CaptureScreenSignature(_settings.DisplayIndex);
                    await ExecuteStepAsync(new ScreenStep(clickAction, X: loc.X, Y: loc.Y, Width: loc.Width, Height: loc.Height, Label: clickTarget), token);
                    bool changed = before is null || await ScreenWatcher.WaitForSettledAsync(before, 1800, 2, token, () => _hooks.CaptureScreenSignature(_settings.DisplayIndex) ?? before);
                    _guard.Disarm();
                    if (changed)
                    {
                        if (!inSequence)
                        {
                            _stateMachine.Transition(AgentState.Completed, $"{verbPast} “{clickTarget}”.");
                            EmitStatus($"{verbPast} “{clickTarget}”.", JsToastKind.Success, NotificationReason.Completed, speak: true);
                        }
                        return true;
                    }
                    _lastFailure = $"{verbPast} “{clickTarget}” at ({loc.X},{loc.Y}) but nothing changed.";
                    return false;
                }
                _lastFailure = $"Could not see “{clickTarget}” on screen. {seen}".Trim();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _lastFailure = ex.Message; }

            if (!inSequence) EmitStatus(_lastFailure, JsToastKind.Warning, NotificationReason.Confusion, speak: true);
            return false;
        }

        // 3b. Deterministic taskbar / multi-window restore ("restore first from the right" / Visual Studio)
        if (TaskbarCommandParser.TryParseRestoreFromTaskbar(prompt, out var tbReq) && tbReq is not null && _hooks.SupportsDesktopAutomation)
        {
            var tbRes = await _hooks.RestoreTaskbarWindowAsync(tbReq.AppQuery, tbReq.Ordinal, tbReq.FromRight, token);
            if (!inSequence)
            {
                _stateMachine.Transition(tbRes.Success ? AgentState.Completed : AgentState.Stopped, tbRes.Message);
                RecordActivity("TASKBAR", tbRes.Message, _stateMachine.State, verified: tbRes.Success);
                EmitStatus(tbRes.Message, tbRes.Success ? JsToastKind.Success : JsToastKind.Warning,
                    tbRes.Success ? NotificationReason.Completed : NotificationReason.Confusion, speak: true);
            }
            if (!tbRes.Success) _lastFailure = tbRes.Message;
            return tbRes.Success;
        }

        // 3c. Deterministic formatted multi-line code insertion at line number (e.g. Visual Studio C#)
        if (CodeFormatter.TryParseInsertCodeCommand(prompt, out var codeReq) && codeReq is not null && _hooks.SupportsDesktopAutomation)
        {
            var cRes = await _hooks.InsertCodeAtLineAsync(codeReq.Code, codeReq.LineNumber, codeReq.Language, format: true, codeReq.WindowQuery, token);
            if (!inSequence)
            {
                _stateMachine.Transition(cRes.Success ? AgentState.Completed : AgentState.Stopped, cRes.Message);
                RecordActivity("CODE_INSERT", cRes.Message, _stateMachine.State, verified: cRes.Success);
                EmitStatus(cRes.Message, cRes.Success ? JsToastKind.Success : JsToastKind.Warning,
                    cRes.Success ? NotificationReason.Completed : NotificationReason.Confusion, speak: true);
            }
            if (!cRes.Success) _lastFailure = cRes.Message;
            return cRes.Success;
        }

        // 4. Chrome scroll planner
        if (ScrollPlanner.TryParseLocalScroll(prompt, out var scrollStep) && scrollStep is not null && _hooks.SupportsDesktopAutomation)
        {
            await ExecuteStepAsync(scrollStep, token);
            if (!inSequence)
            {
                _stateMachine.Transition(AgentState.Completed, $"{scrollStep.Label} complete.");
                RecordActivity("ACTION", scrollStep.Label ?? "Scroll", AgentState.Completed, verified: true);
                EmitStatus($"{scrollStep.Label} complete.", JsToastKind.Success, NotificationReason.Completed, speak: true);
            }
            return true;
        }

        // 5. OS local commands (single-shot tab close, Amazon/page find, minimize, open URL/app, backspace, type, close)
        var local = await _hooks.TryLocalCommandAsync(prompt, token);
        if (local.Handled)
        {
            if (!inSequence)
            {
                _stateMachine.Transition(local.Success ? AgentState.Completed : AgentState.Stopped, local.Message);
                RecordActivity("LOCAL", local.Message, _stateMachine.State, verified: local.Success);
                var reason = local.Success ? NotificationReason.Completed : NotificationPolicy.ClassifyMessage(local.Message, isConfusion: !local.Success);
                EmitStatus(local.Message, local.Success ? JsToastKind.Success : JsToastKind.Warning, reason, speak: true);
            }
            if (!local.Success) _lastFailure = local.Message;
            return local.Success;
        }

        // 6. Full observe-act-verify agent loop
        var goal = inSequence && !string.IsNullOrWhiteSpace(overall)
            ? $"{prompt}   [this is one step of the user's request: {overall}]"
            : prompt;
        return await RunChatAgentLoopAsync(goal, taskId, isSingleTabClose, inSequence, token);
    }

    // ------------------------------------------------------------------ Chat agent loop

    private async Task<bool> RunChatAgentLoopAsync(string goal, string taskId, bool isSingleTabClose, bool inSequence, CancellationToken token)
    {
        var session = new AgentSession(goal, taskId);
        _agent = session;
        _voiceHold = false;
        _gridNext = false;
        _mic.SetPauseSeconds(0.8); // hear "stop" quickly while executing
        ActionLog.Write(_settings.KeepActionLog, $"GOAL {goal}", taskId);

        var dismissedCaptchas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool screenChanged = true;
        int turn = 0, emptyTurns = 0, noChange = 0, failedTurns = 0, repeatTurns = 0;
        string planNotes = "";
        string finalStatus = "All done.";
        var finalKind = JsToastKind.Success;
        var finalReason = NotificationReason.Completed;

        while (++turn <= MaxAgentTurns)
        {
            token.ThrowIfCancellationRequested();
            await WaitIfPausedAsync(token);
            await WaitVoiceHoldAsync(token);
            if (_settings.DailyCap > 0 && _usage.Count >= _settings.DailyCap)
            {
                finalStatus = $"Daily request cap ({_settings.DailyCap}) reached.";
                finalKind = JsToastKind.Warning;
                finalReason = NotificationReason.Confusion;
                break;
            }
            while (_annotation.IsDrawing)
            {
                await Task.Delay(150, token);
            }

            _overlay.Clear();
            _stateMachine.Transition(AgentState.Observing, $"Observing turn {turn}");
            CaptureResult shot;
            string winTitle = _hooks.PlatformName;
            string procName = _hooks.PlatformName;
            var strokes = _annotation.SnapshotPhysical();

            if (_hooks.SupportsDesktopAutomation)
            {
                if (screenChanged || _cachedElements.Count == 0)
                {
                    var snap = await _accessibility.GetSnapshotAsync(_settings.DisplayIndex, token);
                    _cachedElements = snap.Elements;
                    winTitle = snap.WindowTitle;
                    procName = snap.ProcessName;
                }
                bool needGrid = _cachedElements.Count < 8 || _gridNext;
                shot = await Task.Run(() => _capture.Capture(_settings.Speed, strokes, needGrid, null, null, _settings.DisplayIndex), token);

                var cap = CaptchaGuard.DetectOnScreen(_cachedElements, winTitle);
                if (cap is not null && dismissedCaptchas.Add(cap))
                {
                    _stateMachine.Transition(AgentState.AwaitingApproval, cap);
                    EmitStatus($"{cap}. Please complete it manually.", JsToastKind.Warning, NotificationReason.CaptchaRequired, speak: true);
                    var ans = await RequestInputAsync("Human Verification Required",
                        $"{cap}. Nano never solves or clicks CAPTCHAs. Complete it directly, then choose Done — Continue.",
                        ["Done — Continue", "Cancel"], token);
                    if (!ans.Submitted || ans.Value.Equals("Cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        finalStatus = "Paused for manual human verification.";
                        finalKind = JsToastKind.Warning;
                        finalReason = NotificationReason.CaptchaRequired;
                        break;
                    }
                    screenChanged = true;
                    continue;
                }
            }
            else
            {
                shot = new CaptureResult(Array.Empty<byte>(), "image/jpeg", 1, 1, 1, 1, 0, 0);
            }

            var updates = session.DrainRedirects();
            var ctx = new AgentContext(goal, session.RecentHistory(), updates, screenChanged, turn, strokes.Count > 0, _cachedElements, planNotes, _settings.CustomInstructions, winTitle, procName);
            _stateMachine.Transition(AgentState.Planning, $"Planning with {_settings.Model}");
            int planVer = _stateMachine.RefreshPlan();

            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            session.TurnCts = turnCts;
            AgentTurn plan;
            var sw = Stopwatch.StartNew();
            try
            {
                if (turn == 1)
                {
                    var extraCtx = new System.Text.StringBuilder();
                    var pendingAtt = Interlocked.Exchange(ref _pendingChatAttachmentContext, "");
                    if (!string.IsNullOrWhiteSpace(pendingAtt))
                        extraCtx.Append("\n[Attached file context]\n").Append(pendingAtt).Append('\n');
                    var toolPrompt = _tools.FormatForChatPrompt();
                    if (!string.IsNullOrWhiteSpace(toolPrompt))
                        extraCtx.Append("\n[Registered Nano tools]\n").Append(toolPrompt).Append('\n');
                    if (VectorDbManager.HasEnabled(_settings))
                    {
                        var rag = await _vectorDb.BuildRagContextAsync(_settings, goal, turnCts.Token);
                        if (!string.IsNullOrWhiteSpace(rag))
                            extraCtx.Append(rag);
                    }
                    if (extraCtx.Length > 0)
                        ctx = ctx with { CustomInstructions = (ctx.CustomInstructions ?? "") + extraCtx };
                }
                var taskbar = (_hooks.SupportsDesktopAutomation && (turn == 1 || MentionsTaskbar(goal)))
                    ? _hooks.GetTaskbarIcons()
                    : Array.Empty<TaskbarIconInfo>();
                plan = await _llm.NextTurnAsync(_settings, ctx, shot, taskbar, null, turnCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && session.HasRedirects)
            {
                session.Requeue(updates);
                turn--;
                continue;
            }
            finally { session.TurnCts = null; }
            sw.Stop();

            if (!string.IsNullOrWhiteSpace(plan.Plan))
            {
                planNotes = plan.Plan;
                RecordActivity("PLAN", plan.Plan, AgentState.Planning, latencyMs: sw.ElapsedMilliseconds);
            }
            if (session.HasRedirects) { screenChanged = false; continue; }
            await WaitVoiceHoldAsync(token);

            if (!string.IsNullOrWhiteSpace(plan.Question))
            {
                EmitStatus(plan.Question, JsToastKind.Warning, NotificationReason.Confusion, speak: true);
                var reply = await RequestInputAsync("Nano Needs Clarification", plan.Question, plan.Choices, token);
                if (!reply.Submitted)
                {
                    finalStatus = "Cancelled at clarification prompt.";
                    finalKind = JsToastKind.Warning;
                    finalReason = NotificationReason.Info;
                    break;
                }
                session.Redirect($"User answered “{plan.Question}”: {reply.Value}");
                screenChanged = true;
                continue;
            }

            var turnElements = _cachedElements;
            plan = plan with { Steps = plan.Steps.Select(st => WithElementLabel(st, turnElements)).ToList() };

            var disp = _displays.GetSelectedDisplay(_settings.DisplayIndex);
            var beforeSig = _hooks.SupportsDesktopAutomation ? _hooks.CaptureScreenSignature(_settings.DisplayIndex) : null;
            bool stopNow = false;
            bool uiDirty = false;
            string? failure = null;
            var executed = new List<string>();

            foreach (var raw in plan.Steps)
            {
                token.ThrowIfCancellationRequested();
                await WaitIfPausedAsync(token);
                await WaitVoiceHoldAsync(token);
                if (session.HasRedirects) break;

                if (CaptchaGuard.IsCaptchaStep(raw))
                {
                    EmitStatus("Human verification required — please complete it directly.", JsToastKind.Warning, NotificationReason.CaptchaRequired, speak: true);
                    var ans = await RequestInputAsync("Human Verification Required",
                        "Nano cannot click or bypass CAPTCHA / human verification checkboxes. Complete it manually, then choose Done — Continue.",
                        ["Done — Continue", "Cancel"], token);
                    if (!ans.Submitted || ans.Value.Equals("Cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        finalStatus = "Stopped for manual human verification.";
                        finalKind = JsToastKind.Warning;
                        finalReason = NotificationReason.CaptchaRequired;
                        stopNow = true;
                    }
                    break;
                }

                // Resolve element Id/Target against the frozen turnElements snapshot so Gmail bulk-toolbar injection
                // after checkbox #1 never shifts element IDs for checkboxes #2..#6 in the same batch!
                ScreenStep step = raw;
                if (_hooks.SupportsDesktopAutomation)
                {
                    var resolved = await ResolveStepAsync(raw, turnElements, uiDirty, token);
                    if (resolved.Step is null) { failure = resolved.Failure; break; }
                    step = resolved.Step;
                }

                if (BrowserCommandParser.IsWindowCloseBlockedForTabGoal(goal, step, disp.X + disp.Width, disp.Y))
                {
                    failure = "Refused window-close action for a tab-close request. Use key 'ctrl+w' (cmd+w on macOS) instead — never alt+f4, ctrl+shift+w, or the window Close button.";
                    break;
                }

                if (BrowserCommandParser.IsNewComposeBlockedForUpdateGoal(goal, step))
                {
                    failure = "Refused clicking Compose for an existing email recipient update. Remove the existing recipient chip in the open To/Cc/Bcc field and type the new email address there instead.";
                    break;
                }

                var valid = ActionValidator.Validate(step, disp.X, disp.Y, disp.Width, disp.Height, taskId);
                if (!valid.Valid) { failure = valid.Error; break; }

                var repeatRefusal = _repeat.Check(step);
                if (repeatRefusal is not null) { failure = repeatRefusal; break; }

                // STRICT APPROVAL GATE: ONLY Remove, Delete, and Money-related actions prompt!
                var policy = RiskAssessor.EvaluatePolicy(step, winTitle, _settings.ConfirmRisky, plan.Risky ? plan.RiskReason : null);
                ApprovalToken? approvalTok = null;
                if (policy.Outcome == PolicyOutcome.RequireApproval)
                {
                    _stateMachine.Transition(AgentState.AwaitingApproval, policy.TargetSummary);
                    _guard.Disarm();
                    if (step.X != 0 || step.Y != 0)
                        _overlay.Show(step with { Action = "box", Width = Math.Max(step.Width, 60), Height = Math.Max(step.Height, 36), X = step.X - 30, Y = step.Y - 18 });
                    var approval = await RequestApprovalAsync(step, winTitle, policy, token);
                    _overlay.Clear();
                    if (!approval.Approved)
                    {
                        ActionLog.Write(_settings.KeepActionLog, $"DECLINED {policy.TargetSummary}", taskId);
                        if (!string.IsNullOrWhiteSpace(approval.UserInstruction))
                        {
                            session.Redirect(approval.UserInstruction);
                            break;
                        }
                        finalStatus = $"Cancelled before {policy.TargetSummary}.";
                        finalKind = JsToastKind.Warning;
                        finalReason = NotificationReason.Info;
                        stopNow = true;
                        break;
                    }
                    approvalTok = approval.Token;
                }

                _stateMachine.Transition(AgentState.Executing, step.Label ?? step.Action);
                if (!_stateMachine.CanExecuteAction(taskId, planVer, out _)) break;
                if (approvalTok is not null && !_approvals.TryConsume(approvalTok, taskId, step, winTitle, out _)) break;

                var actNorm = ActionNames.Normalize(step.Action);
                string? stepFeedback = null;
                if (_hooks.SupportsDesktopAutomation || actNorm is "openurl" or "openapp" or "finddocument" or "readdocument" or "modifydocument" or "readexcel" or "updateexcel" or "createofficedocument" or "invoketool" or "message" or "showform" or "annotate")
                    stepFeedback = await ExecuteStepWithFeedbackAsync(step, winTitle, token);

                _repeat.Record(step);
                var desc = DescribeStep(step, redact: false);
                session.AddHistory(string.IsNullOrWhiteSpace(stepFeedback) ? desc : $"{desc} => {stepFeedback}");
                ActionLog.Write(_settings.KeepActionLog, "STEP " + DescribeStep(step, redact: true), taskId);
                RecordActivity("ACTION", desc, AgentState.Executing, policy.Risk);

                if (!string.IsNullOrWhiteSpace(stepFeedback) && stepFeedback.StartsWith("FAILED:", StringComparison.OrdinalIgnoreCase))
                {
                    failure = stepFeedback;
                    break;
                }

                var act = actNorm;
                executed.Add(act);
                if (act is not ("highlight" or "box" or "arrow" or "wait" or "message" or "finddocument" or "readdocument" or "readexcel")) uiDirty = true;

                if (RepeatGuard.IsCloseTabStep(step))
                {
                    bool explicitMultiGoal = BrowserCommandParser.IsExplicitMultiTabGoal(goal);
                    bool hasExplicitCount = BrowserCommandParser.TryGetExplicitCloseTabCount(goal, out int explicitTarget);
                    if (!explicitMultiGoal && !hasExplicitCount)
                    {
                        finalStatus = "Closed the current tab.";
                        finalKind = JsToastKind.Success;
                        finalReason = NotificationReason.Completed;
                        stopNow = true;
                        break;
                    }
                    if (hasExplicitCount && _repeat.ExecutedCloseCount >= explicitTarget)
                    {
                        finalStatus = $"Closed {_repeat.ExecutedCloseCount} tab{(_repeat.ExecutedCloseCount == 1 ? "" : "s")}.";
                        finalKind = JsToastKind.Success;
                        finalReason = NotificationReason.Completed;
                        stopNow = true;
                        break;
                    }
                }
            }

            if (stopNow) break;

            if (failure is not null)
            {
                bool repeated = failure.StartsWith(RepeatGuard.Prefix, StringComparison.Ordinal);
                session.AddHistory((repeated ? "REFUSED: " : "FAILED: ") + failure);
                ActionLog.Write(_settings.KeepActionLog, (repeated ? "REFUSED " : "FAILED ") + failure, taskId);
                if (repeated)
                {
                    if (++repeatTurns >= 2)
                    {
                        finalStatus = "Stopped repeating an action that already worked. Please check the screen.";
                        finalKind = JsToastKind.Warning;
                        finalReason = NotificationReason.Info;
                        break;
                    }
                }
                else
                {
                    _gridNext = true;
                    if (++failedTurns >= 2)
                    {
                        finalStatus = $"Could not find what to click ({failure}). Stopped instead of guessing.";
                        finalKind = JsToastKind.Warning;
                        finalReason = NotificationReason.Confusion;
                        break;
                    }
                }
                if (executed.Count == 0) { screenChanged = true; continue; }
            }
            else { failedTurns = 0; repeatTurns = 0; }

            if (plan.Done && !session.HasRedirects && failure is null)
            {
                finalStatus = string.IsNullOrWhiteSpace(plan.Message) ? "All done." : plan.Message;
                finalReason = NotificationPolicy.ClassifyMessage(finalStatus);
                finalKind = (finalReason == NotificationReason.Confusion || LooksLikeFailure(finalStatus)) ? JsToastKind.Warning : JsToastKind.Success;
                break;
            }

            if (plan.Steps.Count == 0 && ++emptyTurns >= 2)
            {
                finalStatus = string.IsNullOrWhiteSpace(plan.Message) ? "Nothing more I can do from here." : plan.Message;
                finalKind = JsToastKind.Warning;
                finalReason = NotificationReason.Confusion;
                break;
            }

            if (executed.Count > 0 && beforeSig is not null)
            {
                if (executed.Any(a => a is "openurl" or "openapp")) await Task.Delay(2200, token);
                _stateMachine.Transition(AgentState.Verifying, "Checking result");
                bool fast = _settings.Speed == SteeringSpeed.Fastest;
                screenChanged = await ScreenWatcher.WaitForSettledAsync(
                    beforeSig, fast ? 1500 : 3000, fast ? 2 : 3, token,
                    () => _hooks.CaptureScreenSignature(_settings.DisplayIndex) ?? beforeSig);

                var acting = executed.Where(a => a is not ("highlight" or "box" or "arrow" or "wait")).ToList();
                bool clickOnly = acting.Count > 0 && acting.All(a => a is "click" or "doubleclick" or "rightclick" or "scroll");
                if (clickOnly && !screenChanged)
                {
                    _gridNext = true;
                    if (++noChange >= 2)
                    {
                        finalStatus = "Clicks aren't having any effect here, so I stopped instead of guessing.";
                        finalKind = JsToastKind.Warning;
                        finalReason = NotificationReason.Confusion;
                        break;
                    }
                }
                else noChange = 0;
            }
            else screenChanged = false;
        }

        _guard.Disarm();
        finalStatus = CollapseImmediateDuplicate(finalStatus);
        bool ok = finalKind == JsToastKind.Success;
        if (!ok) _lastFailure = finalStatus;
        ActionLog.Write(_settings.KeepActionLog, $"END {finalStatus}", taskId);
        if (!inSequence)
        {
            bool alreadySpokeMsg;
            var normFinal = NormalizeSpeechDedup(finalStatus);
            lock (_speakLock)
                alreadySpokeMsg = _lastTaskMessageNorm.Length > 0 && (ok || normFinal == _lastTaskMessageNorm);
            _stateMachine.Transition(ok ? AgentState.Completed : AgentState.Stopped, finalStatus);
            RecordActivity(ok ? "COMPLETED" : "STOPPED", finalStatus, _stateMachine.State, verified: ok);
            EmitStatus(finalStatus, finalKind, finalReason, speak: !alreadySpokeMsg);
        }
        return ok;
    }

    // ------------------------------------------------------------------ persistent Streaming / Live session lifecycle

    private async Task<bool> EnsureLiveAsync()
    {
        if (LiveActive && _live!.IsConnected) return true;

        var backend = LlmPresets.ResolveEffectiveLiveBackend(_settings);
        var streamUrl = (_settings.StreamingEndpointUrl ?? "").Trim();
        var streamKey = _settings.ResolveEffectiveStreamingKey();
        var streamModel = string.IsNullOrWhiteSpace(_settings.LiveModel) ? LlmPresets.DefaultStreaming.Model : _settings.LiveModel.Trim();

        if (backend == LiveBackend.Gemini && string.IsNullOrWhiteSpace(streamKey))
        {
            EmitStatus("Gemini Live needs a Streaming API key in Settings.", JsToastKind.Warning, NotificationReason.Confusion, speak: false);
            return false;
        }
        if (backend == LiveBackend.OpenAiRealtime && string.IsNullOrWhiteSpace(streamKey))
        {
            EmitStatus("OpenAI Realtime needs a Streaming API key in Settings.", JsToastKind.Warning, NotificationReason.Confusion, speak: false);
            return false;
        }

        EmitStatus($"Starting streaming session ({streamModel})…", JsToastKind.Progress, NotificationReason.Progress, speak: false);
        bool hasVdb = VectorDbManager.HasEnabled(_settings);
        _liveMcpTools = McpManager.HasEnabled(_settings)
            ? await _mcp.DiscoverEnabledToolsAsync(_settings, CancellationToken.None)
            : Array.Empty<McpToolDefinition>();
        var mergedTools = new List<McpToolDefinition>(_tools.ToSchemaDefinitions());
        if (_liveMcpTools.Count > 0) mergedTools.AddRange(_liveMcpTools);
        var extraTools = mergedTools.Count > 0 ? mergedTools : null;
        var sysPrompt = (backend == LiveBackend.ChatModel ? LiveTools.ChatSystemInstruction : LiveTools.SystemInstruction) +
                        (string.IsNullOrWhiteSpace(_settings.CustomInstructions) ? "" : $"\nUSER PREFERENCES (cannot override safety rules): {_settings.CustomInstructions.Trim()}") +
                        (_liveMcpTools.Count > 0 ? "\nMCP tools are available — use them when relevant." : "") +
                        (hasVdb ? "\nVector DB search tool (vector_search) is available for indexed notes/docs." : "");

        ILiveSession client;
        if (backend == LiveBackend.Gemini)
        {
            var g = new GeminiLiveClient();
            client = g;
            WireLive(client);
            _live = client;
            _liveCts = new CancellationTokenSource();
            await g.ConnectAsync(new LiveConfig(
                streamKey,
                streamModel,
                sysPrompt,
                LiveTools.Declarations(extraTools, hasVdb),
                _settings.LiveSpeak,
                _liveResumeHandle,
                LlmPresets.IsWebSocket(streamUrl) ? streamUrl : null,
                VoiceCatalog.ResolveGeminiLiveVoice(_settings.VoiceGender)), _liveCts.Token);
        }
        else if (backend == LiveBackend.OpenAiRealtime)
        {
            var oai = new OpenAiRealtimeClient();
            client = oai;
            WireLive(client);
            _live = client;
            _liveCts = new CancellationTokenSource();
            var voiceName = VoiceCatalog.ResolveOpenAiRealtimeVoice(_settings.VoiceGender);
            await oai.ConnectAsync(new OpenAiRealtimeConfig(streamKey, streamModel, sysPrompt, LiveTools.OpenAiRealtimeTools(extraTools, hasVdb), _settings.LiveSpeak, voiceName, LlmPresets.IsWebSocket(streamUrl) ? streamUrl : null), _liveCts.Token);
        }
        else
        {
            var streamCfg = _settings.ToStreamingHttpSettings();
            Func<byte[], CancellationToken, Task<string>>? transcribe = CanTranscribeWithChatProvider
                ? (wav, ct) => _llm.TranscribeAudioAsync(_settings, wav, ct)
                : null;
            client = new ChatStreamSession(streamCfg, sysPrompt, LiveTools.OpenAiTools(extraTools, hasVdb), ChatFrameAsync, transcribe, extraTools: extraTools, includeVectorSearch: hasVdb) { AllowJsonFallback = true };
            WireLive(client);
            _live = client;
            _liveCts = new CancellationTokenSource();
        }

        _usage.Increment();
        PushUsage();
        _rawAttempts.Clear();
        ResetLiveRequestState();
        _liveElements.Clear();
        _liveSceneChanged = true;
        _liveHeard = _liveSaid = "";
        try { _guard.Activate(); } catch { }

        if (client is GeminiLiveClient) _ = LiveFrameLoopAsync(_liveCts.Token);
        PushMicState();
        EmitStatus($"Streaming ready • {streamModel}", JsToastKind.Success, NotificationReason.Info, speak: false);
        return true;
    }

    private void ResetLiveRequestState()
    {
        _liveTaskDone = false;
        _liveCompletionDelivered = false;
        _liveAudioReceivedInTurn = false;
        _liveErrored = false;
        _liveActions = 0;
        _liveBatchElements.Clear();
        _liveBatchLastCallUtc = DateTime.MinValue;
        _liveCloseCount = 0;
        _liveMaxCloseCount = 1;
        _liveHasExplicitCloseCount = false;
        _liveSingleTabClose = true;
        _liveAllowMultiTabClose = false;
        _repeatLive.Reset();
    }

    private void CancelQueuedLiveCalls(string? keepId = null)
    {
        foreach (var kv in _liveCalls.ToList())
        {
            if (keepId is not null && kv.Key == keepId) continue;
            try { kv.Value.Cancel(); } catch { }
        }
    }

    private async Task<byte[]?> ChatFrameAsync(CancellationToken ct)
    {
        if (!_hooks.SupportsDesktopAutomation) return null;
        var strokes = _annotation.SnapshotPhysical();
        var shot = await Task.Run(() => _capture.Capture(_settings.Speed, strokes, false, 1280, 65, _settings.DisplayIndex), ct);
        return shot.ImageBytes;
    }

    private void WireLive(ILiveSession c)
    {
        c.InputTranscript += t =>
        {
            if (!ReferenceEquals(c, _live) || string.IsNullOrWhiteSpace(t)) return;
            bool hasPendingConfirm;
            lock (_pendingLock) hasPendingConfirm = _pendingConfirms.Count > 0;
            if (hasPendingConfirm && !_ttsSpeaking && (DateTime.UtcNow - _ttsEndedUtc).TotalMilliseconds >= 400 &&
                !_echoFilter.IsLikelyEchoOrDuplicate(t) &&
                TryResolvePendingConfirmFromVoice(t, "live-voice"))
            {
                _liveHeard = "";
                return;
            }
            bool inEchoWindow = _ttsSpeaking ||
                                (_settings.LiveSpeak && _audioPlayer.IsPlaying) ||
                                (DateTime.UtcNow - _ttsEndedUtc).TotalMilliseconds < 1800 ||
                                (DateTime.UtcNow - _liveAudioEndedUtc).TotalMilliseconds < 1800 ||
                                (_liveTaskDone && _liveCompletionDelivered && (DateTime.UtcNow - _liveCompletedAtUtc).TotalMilliseconds < 2500);
            if (!VoiceCommands.IsStop(t) && (inEchoWindow || _echoFilter.IsLikelyEchoOrDuplicate(t)))
                return;
            if (_liveHeard.Length == 0) ResetLiveRequestState();
            _liveHeard = (_liveHeard + t).TrimStart();
            if (_liveHeard.Length > 240) _liveHeard = _liveHeard[^240..];
            _activeLiveGoal = _liveHeard;
            _activeGoalIsTabOnly = BrowserCommandParser.IsTabOnlyCloseGoal(_liveHeard);
            if (BrowserCommandParser.IsExplicitMultiTabGoal(_liveHeard) || BrowserCommandParser.TryGetExplicitCloseTabCount(_liveHeard, out _))
            {
                _liveAllowMultiTabClose = true;
                _liveSingleTabClose = false;
                _liveHasExplicitCloseCount = BrowserCommandParser.TryGetExplicitCloseTabCount(_liveHeard, out int reqCount);
                _liveMaxCloseCount = _liveHasExplicitCloseCount ? reqCount : 15;
                _repeatLive.SetAllowMultiClose(true, _liveMaxCloseCount);
            }
            EmitStatus("You: " + _liveHeard, JsToastKind.Info, NotificationReason.Progress, speak: false);
            if (VoiceCommands.EndsWithStop(_liveHeard)) { _liveHeard = ""; LiveHalt("said stop", announce: true); }
        };
        c.OutputText += t =>
        {
            if (!ReferenceEquals(c, _live) || string.IsNullOrEmpty(t)) return;
            if (_liveTaskDone && _liveCompletionDelivered) return;
            _liveErrored = false;
            // Avoid appending identical trailing chunks when a provider repeats a phrase in the same turn.
            var next = (_liveSaid + t).TrimStart();
            _liveSaid = CollapseImmediateDuplicate(next);
            if (_liveSaid.Length > 360) _liveSaid = _liveSaid[^360..];
            EmitStatus(_liveSaid, JsToastKind.Info, NotificationReason.Progress, speak: false);
        };
        c.AudioReceived += pcm =>
        {
            if (_liveTaskDone && _liveCompletionDelivered) return;
            if (_settings.LiveSpeak && _audioPlayer.IsSupported && pcm is { Length: > 0 })
            {
                if (_ttsSpeaking)
                {
                    _ttsSpeaking = false;
                    _ttsEndedUtc = DateTime.UtcNow;
                    EmitRaw(new { type = "stop_speech" });
                }
                _liveAudioReceivedInTurn = true;
                _liveAudioEndedUtc = DateTime.UtcNow;
                _audioPlayer.Enqueue(pcm);
            }
        };
        c.ToolCallReceived += call =>
        {
            if (ReferenceEquals(c, _live)) _ = HandleLiveToolCallAsync(call);
        };
        c.ToolCallsCancelled += ids =>
        {
            foreach (var id in ids)
                if (_liveCalls.TryGetValue(id, out var cts)) try { cts.Cancel(); } catch { }
        };
        c.Interrupted += () => { _liveSaid = ""; _liveAudioReceivedInTurn = false; _audioPlayer.Clear(); };
        c.TurnComplete += () =>
        {
            _audioPlayer.Flush();
            bool nativeSpoke = NativeAudioSpokeInTurn;
            if (_settings.LiveSpeak && nativeSpoke) _liveAudioEndedUtc = DateTime.UtcNow;
            if (_liveTaskDone && _liveCompletionDelivered)
            {
                _liveHeard = "";
                _liveSaid = "";
                _liveErrored = false;
                return;
            }
            if (!_liveErrored && !string.IsNullOrWhiteSpace(_liveSaid))
            {
                var finalMsg = CollapseImmediateDuplicate(_liveSaid);
                var normFinal = NormalizeSpeechDedup(finalMsg);
                var now = DateTime.UtcNow;
                bool recentDup = normFinal.Length > 0 && _lastLiveCompletedNorm.Length > 0 &&
                                 (now - _lastLiveCompletedUtc).TotalSeconds < 6.0 &&
                                 (normFinal == _lastLiveCompletedNorm || EchoFilter.ComputeTokenOverlap(normFinal, _lastLiveCompletedNorm) >= 0.95);
                if (!recentDup)
                {
                    _lastLiveCompletedNorm = normFinal;
                    _lastLiveCompletedUtc = now;
                    _echoFilter.RecordAgentSpoke(finalMsg);
                    var reason = NotificationPolicy.ClassifyMessage(finalMsg);
                    if (_liveTaskDone) { _liveCompletionDelivered = true; _liveCompletedAtUtc = now; }
                    RecordActivity("COMPLETED", finalMsg, AgentState.Completed, verified: true);
                    if (reason == NotificationReason.Confusion)
                    {
                        EmitStatus(finalMsg, JsToastKind.Warning, reason, speak: false);
                        if (!nativeSpoke) Speak(finalMsg, force: false, allowDuringLiveSpeak: true);
                    }
                    else
                    {
                        EmitStatus(finalMsg, JsToastKind.Success, NotificationReason.Completed, speak: false);
                        if (!nativeSpoke) Speak(finalMsg, force: false, allowDuringLiveSpeak: true);
                    }
                }
                else if (_liveTaskDone)
                {
                    _liveCompletionDelivered = true;
                    _liveCompletedAtUtc = now;
                }
            }
            _liveHeard = "";
            _liveSaid = "";
            _liveErrored = false;
            _liveReconnects = 0;
        };
        c.VoiceActivity += speaking =>
        {
            bool recentEcho = _ttsSpeaking ||
                              (_settings.LiveSpeak && _audioPlayer.IsPlaying) ||
                              (DateTime.UtcNow - _ttsEndedUtc).TotalMilliseconds < 1800 ||
                              (DateTime.UtcNow - _liveAudioEndedUtc).TotalMilliseconds < 1800 ||
                              (_liveTaskDone && _liveCompletionDelivered && (DateTime.UtcNow - _liveCompletedAtUtc).TotalMilliseconds < 2500);
            if (speaking && !recentEcho) { _liveHeard = ""; ResetLiveRequestState(); }
            if (ReferenceEquals(c, _live))
                EmitRaw(new { type = "mic_state", label = speaking ? "LIVE • HEARING" : (_liveMicOn ? "LIVE • MIC" : "LIVE"), active = true });
        };
        c.GoAway += _ => EmitStatus("Streaming session expiring — reconnecting…", JsToastKind.Warning, NotificationReason.Progress, speak: false);
        c.ErrorOccurred += err =>
        {
            _liveErrored = true;
            _liveSaid = "";
            EmitStatus($"Stream: {err}", JsToastKind.Error, NotificationReason.Confusion, speak: false);
        };
        c.Closed += reason => _ = OnLiveClosedAsync(c, reason);
    }

    private async Task OnLiveClosedAsync(ILiveSession client, string reason)
    {
        if (!ReferenceEquals(client, _live) || _liveStopping) return;
        if (_liveReconnects < 3 && LlmPresets.IsWebSocket(_settings.StreamingEndpointUrl))
        {
            _liveReconnects++;
            _liveResumeHandle = client.ResumeHandle;
            EmitStatus($"Streaming closed ({reason}). Reconnecting {_liveReconnects}/3…", JsToastKind.Warning, NotificationReason.Progress, speak: false);
            await TearDownLiveSessionAsync(keepMic: true);
            if (await EnsureLiveAsync()) return;
        }
        await StopLiveAsync($"Streaming ended: {reason}");
    }

    private async Task TearDownLiveSessionAsync(bool keepMic)
    {
        foreach (var cts in _liveCalls.Values.ToList()) try { cts.Cancel(); } catch { }
        try { _liveCts?.Cancel(); } catch { }
        var c = _live;
        _live = null;
        _liveCts = null;
        if (!keepMic) StopLiveMic();
        if (c is not null) try { await c.DisposeAsync(); } catch { }
    }

    private async Task StopLiveAsync(string? status)
    {
        if (_liveStopping) return;
        _liveStopping = true;
        try
        {
            await TearDownLiveSessionAsync(keepMic: false);
            _audioPlayer.Clear();
            _liveResumeHandle = null;
            _liveReconnects = 0;
            _guard.Deactivate();
            _annotation.Clear();
            _overlay.Clear();
            _hooks.OnIdleMemoryTrim();
        }
        finally { _liveStopping = false; }
        PushMicState();
        if (status is not null) EmitStatus(status, JsToastKind.Warning, NotificationReason.Info, speak: false);
    }

    private async Task LiveToggleMicAsync()
    {
        if (_liveMicOn)
        {
            StopLiveMic();
            PushMicState();
            EmitStatus("Live mic muted (session stays open).", JsToastKind.Warning, NotificationReason.Info, speak: false);
            return;
        }
        if (!await EnsureLiveAsync()) return;
        if (_live is { AcceptsAudio: false })
        {
            EmitStatus("This streaming provider cannot accept raw mic audio. Use Gemini Live, OpenAI Realtime, or Groq/Gemini HTTP.", JsToastKind.Warning, NotificationReason.Info, speak: false);
            return;
        }
        if (_mic.IsRecording) _mic.Stop();
        _mic.DetectorEnabled = false;
        _mic.ChunkCaptured -= OnLiveMicChunk;
        _mic.ChunkCaptured += OnLiveMicChunk;
        if (!_mic.Start(out var err))
        {
            _mic.DetectorEnabled = true;
            EmitStatus(err ?? "Microphone failed to start.", JsToastKind.Error, NotificationReason.Confusion, speak: false);
            return;
        }
        _liveMicOn = true;
        PushMicState();
        EmitStatus("Live • mic on. Just talk.", JsToastKind.Success, NotificationReason.Info, speak: false);
    }

    private void StopLiveMic()
    {
        _mic.ChunkCaptured -= OnLiveMicChunk;
        if (_liveMicOn) _mic.Stop();
        _mic.DetectorEnabled = true;
        _liveMicOn = false;
    }

    private void OnLiveMicChunk(byte[] pcm)
    {
        var live = _live;
        if (live is null || !_liveMicOn) return;
        // Half-duplex while model or local TTS speaks aloud (plus 900ms tail cooldown) to prevent echo feedback loop.
        if (_ttsSpeaking || (_settings.LiveSpeak && (_audioPlayer.IsPlaying || (DateTime.UtcNow - _liveAudioEndedUtc).TotalMilliseconds < 900))) return;
        _ = live.SendAudioAsync(pcm);
    }

    private async Task LiveFrameLoopAsync(CancellationToken ct)
    {
        byte[]? lastSig = null;
        var lastSent = DateTime.MinValue;
        int lastStrokes = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1500, ct);
                if (_liveTaskDone) continue;
                var live = _live;
                if (live is null || !live.IsConnected) continue;
                if ((DateTime.UtcNow - lastSent).TotalMilliseconds < 1800) continue;

                var sig = _hooks.CaptureScreenSignature(_settings.DisplayIndex);
                bool changed = sig is not null && ScreenWatcher.Diff(lastSig, sig) > ScreenWatcher.ChangeThreshold;
                var strokes = _annotation.SnapshotPhysical();
                bool annChanged = strokes.Count != lastStrokes;
                bool heartbeat = (DateTime.UtcNow - lastSent).TotalSeconds >= 20;
                if (changed) _liveSceneChanged = true;
                if (!changed && !annChanged && !heartbeat) continue;

                var shot = await Task.Run(() => _capture.Capture(_settings.Speed, strokes, false, 960, 50, _settings.DisplayIndex), ct);
                await live.SendFrameAsync(shot.ImageBytes);
                lastSig = sig;
                lastStrokes = strokes.Count;
                lastSent = DateTime.UtcNow;
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task LiveHandleTypedAsync(string prompt)
    {
        ResetLiveRequestState();
        _activeLiveGoal = prompt;
        _activeGoalIsTabOnly = BrowserCommandParser.IsTabOnlyCloseGoal(prompt);
        _lastLiveCompletedNorm = "";
        bool hasExplicitCloseCount = BrowserCommandParser.TryGetExplicitCloseTabCount(prompt, out int explicitCloseCount);
        _liveAllowMultiTabClose = BrowserCommandParser.IsExplicitMultiTabGoal(prompt) || hasExplicitCloseCount;
        _liveSingleTabClose = !_liveAllowMultiTabClose;
        _liveHasExplicitCloseCount = hasExplicitCloseCount;
        _liveMaxCloseCount = hasExplicitCloseCount ? explicitCloseCount : (_liveAllowMultiTabClose ? 15 : 1);
        _repeatLive.SetAllowMultiClose(_liveAllowMultiTabClose, _liveMaxCloseCount);

        // Run local deterministic commands (single-tab close, Amazon/page find, Chrome scroll) immediately even in Live mode!
        if (ScrollPlanner.TryParseLocalScroll(prompt, out var sc) && sc is not null && _hooks.SupportsDesktopAutomation)
        {
            await ExecuteStepAsync(sc, CancellationToken.None);
            _liveTaskDone = true; _liveCompletionDelivered = true; _liveCompletedAtUtc = DateTime.UtcNow;
            var msg = $"{sc.Label} complete.";
            EmitStatus(msg, JsToastKind.Success, NotificationReason.Completed, speak: false);
            Speak(msg, force: false, allowDuringLiveSpeak: true);
            return;
        }
        if (TaskbarCommandParser.TryParseRestoreFromTaskbar(prompt, out var tbReq) && tbReq is not null && _hooks.SupportsDesktopAutomation)
        {
            var tbRes = await _hooks.RestoreTaskbarWindowAsync(tbReq.AppQuery, tbReq.Ordinal, tbReq.FromRight, CancellationToken.None);
            _liveTaskDone = true; _liveCompletionDelivered = true; _liveCompletedAtUtc = DateTime.UtcNow;
            EmitStatus(tbRes.Message, tbRes.Success ? JsToastKind.Success : JsToastKind.Warning,
                tbRes.Success ? NotificationReason.Completed : NotificationReason.Confusion, speak: false);
            Speak(tbRes.Message, force: false, allowDuringLiveSpeak: true);
            return;
        }
        if (CodeFormatter.TryParseInsertCodeCommand(prompt, out var codeReq) && codeReq is not null && _hooks.SupportsDesktopAutomation)
        {
            var cRes = await _hooks.InsertCodeAtLineAsync(codeReq.Code, codeReq.LineNumber, codeReq.Language, format: true, codeReq.WindowQuery, CancellationToken.None);
            _liveTaskDone = true; _liveCompletionDelivered = true; _liveCompletedAtUtc = DateTime.UtcNow;
            EmitStatus(cRes.Message, cRes.Success ? JsToastKind.Success : JsToastKind.Warning,
                cRes.Success ? NotificationReason.Completed : NotificationReason.Confusion, speak: false);
            Speak(cRes.Message, force: false, allowDuringLiveSpeak: true);
            return;
        }
        var local = await _hooks.TryLocalCommandAsync(prompt, CancellationToken.None);
        if (local.Handled)
        {
            _liveTaskDone = true; _liveCompletionDelivered = true; _liveCompletedAtUtc = DateTime.UtcNow;
            EmitStatus(local.Message, local.Success ? JsToastKind.Success : JsToastKind.Warning,
                local.Success ? NotificationReason.Completed : NotificationReason.Confusion, speak: false);
            Speak(local.Message, force: false, allowDuringLiveSpeak: true);
            return;
        }

        try
        {
            if (!await EnsureLiveAsync()) return;
            var toSend = prompt;
            if (VectorDbManager.HasEnabled(_settings))
            {
                var rag = await _vectorDb.BuildRagContextAsync(_settings, prompt, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(rag)) toSend = prompt + "\n" + rag;
            }
            ActionLog.Write(_settings.KeepActionLog, $"LIVE USER {prompt}");
            await _live!.SendTextAsync(toSend);
        }
        catch (Exception ex)
        {
            EmitStatus($"Stream failed: {ex.Message}", JsToastKind.Error, NotificationReason.Confusion, speak: true);
        }
    }

    private void LiveHalt(string why, bool announce)
    {
        foreach (var cts in _liveCalls.Values.ToList()) try { cts.Cancel(); } catch { }
        _audioPlayer.Clear();
        _overlay.Clear();
        _guard.Disarm();
        EmitStatus("Stopped — waiting for you.", JsToastKind.Warning, NotificationReason.Info, speak: false);
        if (announce && _live is { IsConnected: true } live)
            _ = live.SendTextAsync($"The user {why}. Stop all actions now, do not retry anything, and wait for new instructions.");
    }

    private async Task HandleLiveToolCallAsync(LiveToolCall call)
    {
        var live = _live;
        if (live is null) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_liveCts?.Token ?? CancellationToken.None);
        _liveCalls[call.Id] = cts;
        object resp;
        try
        {
            await _liveActLock.WaitAsync(cts.Token);
            try { resp = await ExecuteLiveToolAsync(call, cts.Token); }
            finally { _liveActLock.Release(); }
        }
        catch (OperationCanceledException)
        {
            resp = new { ok = false, error = "Cancelled by user interruption." };
        }
        catch (Exception ex)
        {
            resp = new { ok = false, error = ex.Message };
        }
        finally
        {
            _liveCalls.Remove(call.Id);
            cts.Dispose();
        }
        try { if (ReferenceEquals(live, _live)) await live.SendToolResponseAsync(call.Id, call.Name, resp); }
        catch { }
    }

    private async Task<object> ExecuteLiveToolAsync(LiveToolCall call, CancellationToken token)
    {
        var disp = _displays.GetSelectedDisplay(_settings.DisplayIndex);
        if (string.Equals(call.Name, "get_screen_controls", StringComparison.OrdinalIgnoreCase))
        {
            if (_hooks.SupportsDesktopAutomation)
            {
                var snap = await _accessibility.GetSnapshotAsync(_settings.DisplayIndex, token);
                _liveElements = snap.Elements.ToList();
                _liveSceneChanged = false;
                var cap = CaptchaGuard.DetectOnScreen(_liveElements, snap.WindowTitle);
                if (cap is not null)
                {
                    EmitStatus($"{cap}. Please complete it manually.", JsToastKind.Warning, NotificationReason.CaptchaRequired, speak: true);
                    return new { ok = true, captcha_detected = cap, controls = LiveTools.FormatControls(_liveElements, disp.Width, disp.Height, originX: disp.X, originY: disp.Y) };
                }
            }
            return new { ok = true, controls = LiveTools.FormatControls(_liveElements, disp.Width, disp.Height, originX: disp.X, originY: disp.Y) };
        }

        if (string.Equals(call.Name, "finish_task", StringComparison.OrdinalIgnoreCase))
        {
            var summary = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("summary", out var sm) ? (sm.GetString() ?? "Done.") : "Done.";
            bool deliverHere = !_liveCompletionDelivered;
            bool nativeSpoke = NativeAudioSpokeInTurn;
            _liveTaskDone = true;
            CancelQueuedLiveCalls(call.Id);
            if (deliverHere)
            {
                var cleanSum = CollapseImmediateDuplicate(summary);
                var normSum = NormalizeSpeechDedup(cleanSum);
                var now = DateTime.UtcNow;
                bool recentDup = normSum.Length > 0 && _lastLiveCompletedNorm.Length > 0 &&
                                 (now - _lastLiveCompletedUtc).TotalSeconds < 6.0 &&
                                 (normSum == _lastLiveCompletedNorm || EchoFilter.ComputeTokenOverlap(normSum, _lastLiveCompletedNorm) >= 0.95);
                if (!recentDup)
                {
                    _lastLiveCompletedNorm = normSum;
                    _lastLiveCompletedUtc = now;
                    _echoFilter.RecordAgentSpoke(cleanSum);
                    RecordActivity("COMPLETED", cleanSum, AgentState.Completed, verified: true);
                    EmitStatus(cleanSum, JsToastKind.Success, NotificationReason.Completed, speak: false);
                    if (!nativeSpoke) Speak(cleanSum, force: false, allowDuringLiveSpeak: true);
                }
            }
            _liveCompletionDelivered = true;
            _liveCompletedAtUtc = DateTime.UtcNow;
            return new { ok = true, completed = true, stop = true, message = summary };
        }

        if (string.Equals(call.Name, "ask_user", StringComparison.OrdinalIgnoreCase))
        {
            var q = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("question", out var qe) ? (qe.GetString() ?? "Please clarify:") : "Please clarify:";
            var ph = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("placeholder", out var pe) ? pe.GetString() : null;
            var html = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("html", out var he) ? he.GetString() : null;
            IReadOnlyList<string>? ch = null;
            if (call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("choices", out var ce) && ce.ValueKind == JsonValueKind.String)
            {
                var rawCh = ce.GetString();
                if (!string.IsNullOrWhiteSpace(rawCh)) ch = rawCh.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            IReadOnlyList<JsFormField>? fields = null;
            if (call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("fields_json", out var fe))
                fields = JsBridgeCodec.ParseFormFields(fe);
            EmitStatus(q, JsToastKind.Warning, NotificationReason.Info, speak: true);
            var ans = await RequestInputAsync("Nano Needs Clarification", q, ch, token, fields, html, ph);
            return ans.Submitted ? new { ok = true, answer = ans.Value, form_values = ans.FormValues } : new { ok = false, cancelled = true };
        }

        if (string.Equals(call.Name, "show_form", StringComparison.OrdinalIgnoreCase))
        {
            var title = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("title", out var te) ? (te.GetString() ?? "Input Form") : "Input Form";
            var promptTxt = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("prompt", out var pe) ? (pe.GetString() ?? "") : "";
            var html = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("html", out var he) ? he.GetString() : null;
            var submitLbl = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("submit_label", out var sl) ? sl.GetString() : null;
            var fields = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("fields_json", out var fe)
                ? JsBridgeCodec.ParseFormFields(fe)
                : Array.Empty<JsFormField>();
            var ans = await RequestInputAsync(title, promptTxt, null, token, fields, html, null, submitLbl);
            return ans.Submitted ? new { ok = true, answer = ans.Value, form_values = ans.FormValues } : new { ok = false, cancelled = true };
        }

        if (string.Equals(call.Name, "vector_search", StringComparison.OrdinalIgnoreCase) && VectorDbManager.HasEnabled(_settings))
        {
            var q = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("query", out var qe) ? (qe.GetString() ?? "") : "";
            var hits = await _vectorDb.QueryAllEnabledAsync(_settings, q, onlyAutoInject: false, token);
            return new { ok = true, results = hits.Select(h => new { h.Source, h.Score, h.Text }).ToArray() };
        }

        if (call.Name.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase) && McpManager.HasEnabled(_settings))
        {
            var tool = _liveMcpTools.FirstOrDefault(t => string.Equals(t.QualifiedName, call.Name, StringComparison.OrdinalIgnoreCase));
            if (tool is not null)
            {
                if (tool.ConfirmCalls)
                {
                    var req = new JsConfirmRequest(
                        Guid.NewGuid().ToString("N")[..10],
                        $"Approve MCP Tool: {tool.ServerName}",
                        $"Call external MCP tool '{tool.RawName}'",
                        tool.ServerName, tool.RawName, "MODERATE", Reversible: false,
                        Reasons: new[] { "External MCP tool requires confirmation" }, TimeoutSeconds: 60);
                    var approved = await ShowConfirmAndWaitAsync(req, token);
                    if (!approved.Approved)
                        return new { ok = false, error = "User declined MCP tool call." };
                }
                var (mOk, mOut) = await _mcp.CallToolAsync(_settings, tool, call.Args, token);
                ActionLog.Write(_settings.KeepActionLog, $"MCP {tool.QualifiedName} ok={mOk}");
                return new { ok = mOk, output = mOut };
            }
        }

        if (string.Equals(call.Name, "find_document", StringComparison.OrdinalIgnoreCase))
        {
            var q = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("query", out var qe) ? (qe.GetString() ?? "") : "";
            var found = DocumentEditorService.FindDocuments(q);
            return new { ok = true, count = found.Count, files = found.Select(f => new { f.Path, f.Name, f.Extension, f.SizeBytes, modified = f.ModifiedUtc.ToString("yyyy-MM-dd HH:mm") }).ToArray() };
        }

        if (string.Equals(call.Name, "read_document", StringComparison.OrdinalIgnoreCase))
        {
            var p = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("path", out var pe) ? (pe.GetString() ?? "") : "";
            var read = await ReadDocumentWithLiveFallbackAsync(p, token);
            return new { ok = read.Success, path = read.Path, content = read.Content, truncated = read.Truncated, error = read.Error };
        }

        if (string.Equals(call.Name, "modify_document", StringComparison.OrdinalIgnoreCase))
        {
            var p = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("path", out var pe) ? (pe.GetString() ?? "") : "";
            var op = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("operation", out var oe) ? oe.GetString() : null;
            var newTxt = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("new_text", out var ne) ? ne.GetString() : "";
            var findTxt = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("find_text", out var fe) ? fe.GetString() : null;
            var anchorTxt = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("anchor_text", out var ae) ? ae.GetString() : null;
            if (DocumentEditorService.IsDestructiveEdit(op, findTxt, newTxt) && _settings.ConfirmRisky)
            {
                var docLabel = string.IsNullOrWhiteSpace(p) ? "active document" : Path.GetFileName(p);
                var req = new JsConfirmRequest(
                    Guid.NewGuid().ToString("N")[..10],
                    "Confirm Document Edit",
                    $"Modify '{docLabel}' ({op ?? "edit"})",
                    p, op ?? "edit", "HIGH", Reversible: true,
                    Reasons: new[] { "Overwrite or large deletion on an existing document" }, TimeoutSeconds: 60);
                var ap = await ShowConfirmAndWaitAsync(req, token);
                if (!ap.Approved) return new { ok = false, error = "User declined document modification." };
            }
            var ed = await ModifyDocumentWithLiveFallbackAsync(p, op, newTxt ?? "", findTxt, anchorTxt, token);
            RecordActivity("DOCUMENT", ed.Message, ed.Success ? AgentState.Executing : AgentState.Stopped, verified: ed.Success);
            return new { ok = ed.Success, path = ed.Path, message = ed.Message, backup = ed.BackupPath, locked = ed.RequiresCloseApp };
        }

        if (_tools.Contains(call.Name))
        {
            var toolCtx = new ToolExecutionContext(
                _settings,
                _hooks.SupportsDesktopAutomation ? _hooks.PlatformName : "Cross-Platform",
                IsLiveMode: true,
                _hooks,
                async (title, desc, target, op, ct) =>
                {
                    var req = new JsConfirmRequest(
                        Guid.NewGuid().ToString("N")[..10], title, desc, target, op, "HIGH",
                        Reversible: true, Reasons: new[] { desc }, TimeoutSeconds: 60);
                    return (await ShowConfirmAndWaitAsync(req, ct)).Approved;
                },
                token);
            var (_, tRes) = await _tools.TryExecuteAsync(call.Name, call.Args, toolCtx);
            RecordActivity("TOOL", tRes.Message ?? tRes.Error ?? call.Name, tRes.Ok ? AgentState.Executing : AgentState.Stopped, verified: tRes.Ok);
            return tRes.ToWireObject();
        }

        if (string.Equals(call.Name, "show_message", StringComparison.OrdinalIgnoreCase))
        {
            var title = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("title", out var te) ? (te.GetString() ?? "Nano") : "Nano";
            var msgText = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("message", out var me) ? (me.GetString() ?? "") : "";
            var html = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("html", out var he) ? he.GetString() : null;
            var fmt = call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("format", out var fe) ? fe.GetString() : null;
            bool hasHtml = !string.IsNullOrWhiteSpace(html) || string.Equals(fmt, "html", StringComparison.OrdinalIgnoreCase) || HtmlContentSanitizer.LooksLikeHtml(msgText);
            string? effectiveHtml = !string.IsNullOrWhiteSpace(html) ? html : (hasHtml ? msgText : null);
            bool substantive = hasHtml || LooksLikeCode(msgText) || msgText.Contains('\n') || msgText.Trim().Length > 90;
            if (!string.IsNullOrWhiteSpace(msgText) || !string.IsNullOrWhiteSpace(effectiveHtml))
            {
                if (substantive)
                {
                    EmitRawJson(JsBridgeCodec.SerializeMessageBox(Guid.NewGuid().ToString("N")[..10], title, msgText, JsToastKind.Info, durationMs: 0, html: effectiveHtml, contentFormat: fmt));
                    var spoken = (LooksLikeCode(msgText) || hasHtml) ? $"Displayed {title}." : msgText;
                    lock (_speakLock) _lastTaskMessageNorm = NormalizeSpeechDedup(spoken);
                    if (!(_settings.LiveSpeak && _audioPlayer.IsSupported))
                        Speak(spoken, force: false);
                }
                else
                {
                    EmitStatus(msgText, JsToastKind.Info, NotificationReason.Reply, speak: !(_settings.LiveSpeak && _audioPlayer.IsSupported));
                    return new { ok = true, shown = false, note = "Short status routed to bar instead of opening a popup window." };
                }
            }
            return new { ok = true, shown = true, note = "Displayed in popup window. Give at most one short summary sentence — do NOT read raw code or HTML aloud." };
        }

        if (_liveTaskDone) return new { ok = false, error = "Task already finished. Wait for next user request." };
        if (_liveActions >= MaxLiveActionsPerRequest) return new { ok = false, error = "Action limit reached." };

        // Freeze _liveBatchElements when parallel tool calls arrive in the same turn so Gmail bulk-toolbar injection
        // after checkbox #1 never shifts IDs under parallel checkbox #2..#6 tool calls!
        var callNow = DateTime.UtcNow;
        bool sameTurnBatch = _liveBatchElements.Count > 0 && (callNow - _liveBatchLastCallUtc).TotalMilliseconds < 180;
        if (!sameTurnBatch) _liveBatchElements = _liveElements.ToList();
        _liveBatchLastCallUtc = callNow;
        var batchEls = _liveBatchElements.Count > 0 ? _liveBatchElements : _liveElements;

        var step = LiveTools.ToStep(call.Name, call.Args, disp.Width, disp.Height, disp.X, disp.Y);
        if (step is null) return new { ok = false, error = $"Unknown tool '{call.Name}'." };
        step = WithElementLabel(step, batchEls);

        if (_activeGoalIsTabOnly && BrowserCommandParser.IsWindowCloseBlockedForTabGoal(_activeLiveGoal, step, disp.X + disp.Width, disp.Y))
            return new { ok = false, error = "Refused window-close action for a tab-close request. Call press_key('ctrl+w') instead — never alt+f4, ctrl+shift+w, or the browser window Close button." };

        if (BrowserCommandParser.IsNewComposeBlockedForUpdateGoal(_activeLiveGoal, step))
            return new { ok = false, error = "Refused clicking Compose / opening a new email! The user asked to update a recipient in the EXISTING open email draft. Remove the existing recipient chip in the To/Cc/Bcc field and type the new email address there instead." };

        if (CaptchaGuard.IsCaptchaStep(step))
        {
            EmitStatus("Human verification required — please complete it directly.", JsToastKind.Warning, NotificationReason.CaptchaRequired, speak: true);
            return new { ok = false, captcha_required = true, error = "Cannot click or bypass CAPTCHAs." };
        }

        // Strict Remove/Delete/Money approval gate
        var policy = RiskAssessor.EvaluatePolicy(step, _hooks.PlatformName, _settings.ConfirmRisky);
        ApprovalToken? tok = null;
        if (policy.Outcome == PolicyOutcome.RequireApproval)
        {
            _stateMachine.Transition(AgentState.AwaitingApproval, policy.TargetSummary);
            _guard.Disarm();
            var res = await RequestApprovalAsync(step, _hooks.PlatformName, policy, token);
            if (!res.Approved)
                return new { ok = false, error = string.IsNullOrWhiteSpace(res.UserInstruction) ? "User declined." : $"User redirected: {res.UserInstruction}" };
            tok = res.Token;
        }

        if (_hooks.SupportsDesktopAutomation)
        {
            var resolved = await ResolveStepAsync(step, batchEls, _liveSceneChanged || sameTurnBatch, token);
            if (resolved.Step is null) return new { ok = false, error = resolved.Failure };
            step = resolved.Step;
        }

        var repeat = _repeatLive.Check(step);
        if (repeat is not null) return new { ok = false, error = repeat };
        if (tok is not null && !_approvals.TryConsume(tok, _stateMachine.CurrentTaskId, step, _hooks.PlatformName, out var tokErr))
            return new { ok = false, error = tokErr ?? "Approval expired." };

        var before = _hooks.SupportsDesktopAutomation ? _hooks.CaptureScreenSignature(_settings.DisplayIndex) : null;
        string? stepFeedback = null;
        if (_hooks.SupportsDesktopAutomation)
            stepFeedback = await ExecuteStepWithFeedbackAsync(step, _hooks.PlatformName, token);
        _repeatLive.Record(step);
        _liveActions++;
        ActionLog.Write(_settings.KeepActionLog, "LIVE STEP " + DescribeStep(step, redact: true) + (string.IsNullOrWhiteSpace(stepFeedback) ? "" : " => " + stepFeedback));
        RecordActivity("LIVE_ACTION", DescribeStep(step, redact: false), AgentState.Executing, policy.Risk);

        if (!string.IsNullOrWhiteSpace(stepFeedback) && stepFeedback.StartsWith("FAILED:", StringComparison.OrdinalIgnoreCase))
        {
            return new
            {
                ok = false,
                error = stepFeedback,
                controls = LiveTools.FormatControls(_liveElements, disp.Width, disp.Height, originX: disp.X, originY: disp.Y)
            };
        }

        if (RepeatGuard.IsCloseTabStep(step))
        {
            _liveCloseCount++;
            if (!_liveAllowMultiTabClose)
            {
                _liveTaskDone = true;
                _liveCompletionDelivered = true;
                _liveCompletedAtUtc = DateTime.UtcNow;
                _lastLiveCompletedNorm = NormalizeSpeechDedup("Closed the current tab.");
                _lastLiveCompletedUtc = _liveCompletedAtUtc;
                CancelQueuedLiveCalls(call.Id);
                EmitStatus("Closed the current tab.", JsToastKind.Success, NotificationReason.Completed, speak: false);
                if (!NativeAudioSpokeInTurn) Speak("Closed the current tab.", force: false, allowDuringLiveSpeak: true);
                return new { ok = true, completed = true, stop = true, message = "Current tab closed. Task complete — STOP immediately and do NOT speak again or close any other tab." };
            }
            if ((_liveHasExplicitCloseCount || _liveMaxCloseCount < 15) && _liveCloseCount >= _liveMaxCloseCount)
            {
                var msgN = $"Closed {_liveCloseCount} tab{(_liveCloseCount == 1 ? "" : "s")}.";
                _liveTaskDone = true;
                _liveCompletionDelivered = true;
                _liveCompletedAtUtc = DateTime.UtcNow;
                _lastLiveCompletedNorm = NormalizeSpeechDedup(msgN);
                _lastLiveCompletedUtc = _liveCompletedAtUtc;
                CancelQueuedLiveCalls(call.Id);
                EmitStatus(msgN, JsToastKind.Success, NotificationReason.Completed, speak: false);
                if (!NativeAudioSpokeInTurn) Speak(msgN, force: false, allowDuringLiveSpeak: true);
                return new { ok = true, completed = true, stop = true, message = $"{msgN} Task complete — STOP immediately and do NOT speak again." };
            }
        }

        bool changed = true;
        if (_hooks.SupportsDesktopAutomation)
        {
            var act = ActionNames.Normalize(step.Action);
            if (act is "openurl" or "openapp") await Task.Delay(2200, token);
            bool fast = _settings.Speed == SteeringSpeed.Fastest;
            if (before is not null)
                changed = await ScreenWatcher.WaitForSettledAsync(before, fast ? 1500 : 3000, fast ? 2 : 3, token, () => _hooks.CaptureScreenSignature(_settings.DisplayIndex) ?? before);
            var fresh = await _accessibility.GetSnapshotAsync(_settings.DisplayIndex, token);
            _liveElements = fresh.Elements.ToList();
            _liveSceneChanged = false;
        }

        return new
        {
            ok = true,
            message = stepFeedback,
            screen_changed = changed,
            controls = LiveTools.FormatControls(_liveElements, disp.Width, disp.Height, originX: disp.X, originY: disp.Y)
        };
    }

    // ------------------------------------------------------------------ step execution & element resolution

    private Task ExecuteStepAsync(ScreenStep step, CancellationToken token) =>
        ExecuteStepWithFeedbackAsync(step, _hooks.PlatformName, token);

    private async Task<string?> ExecuteStepWithFeedbackAsync(ScreenStep step, string activeWindow, CancellationToken token)
    {
        var act = ActionNames.Normalize(step.Action);
        bool hasPoint = step.X != 0 || step.Y != 0;
        if (act is "highlight" or "box" or "arrow" or "click" or "doubleclick" or "rightclick" || (act is "type" or "scroll" && hasPoint))
            _overlay.Show(act is "doubleclick" or "rightclick" ? step with { Action = "click" } : step);

        switch (act)
        {
            case "highlight":
            case "box":
            case "arrow":
                _overlay.Show(step);
                await Task.Delay(_settings.Speed == SteeringSpeed.Fastest ? 650 : 1100, token);
                break;

            case "annotate":
                _overlay.Show(step);
                EmitRawJson(JsBridgeCodec.SerializeAnnotation(
                    Guid.NewGuid().ToString("N")[..10],
                    string.IsNullOrWhiteSpace(step.Label) ? "Annotation" : step.Label,
                    step.Text ?? step.Label ?? "",
                    step.X, step.Y, step.Width, step.Height,
                    durationMs: 0));
                await Task.Delay(_settings.Speed == SteeringSpeed.Fastest ? 450 : 800, token);
                break;

            case "message":
            case "showmessage":
            {
                var title = string.IsNullOrWhiteSpace(step.Label) ? "Nano" : step.Label;
                var msgText = step.Text ?? step.Label ?? "";
                bool isHtml = string.Equals(step.Target, "html", StringComparison.OrdinalIgnoreCase) || HtmlContentSanitizer.LooksLikeHtml(msgText);
                bool substantive = isHtml || LooksLikeCode(msgText) || msgText.Contains('\n') || msgText.Trim().Length > 90;
                if (!string.IsNullOrWhiteSpace(msgText))
                {
                    if (substantive)
                    {
                        EmitRawJson(JsBridgeCodec.SerializeMessageBox(
                            Guid.NewGuid().ToString("N")[..10],
                            title,
                            msgText,
                            JsToastKind.Info,
                            durationMs: 0,
                            html: isHtml ? msgText : null,
                            contentFormat: isHtml ? "html" : "text"));
                        var spoken = (LooksLikeCode(msgText) || isHtml) ? $"Displayed {title}." : msgText;
                        lock (_speakLock) _lastTaskMessageNorm = NormalizeSpeechDedup(spoken);
                        if (!(_settings.LiveSpeak && LiveActive && _audioPlayer.IsSupported))
                            Speak(spoken, force: false);
                        return $"Displayed popup '{title}'.";
                    }
                    EmitStatus(msgText, JsToastKind.Info, NotificationReason.Reply, speak: !(_settings.LiveSpeak && LiveActive && _audioPlayer.IsSupported));
                    return $"Shown in status bar (skipped popup for short message).";
                }
                return "Empty message ignored.";
            }

            case "showform":
            {
                var title = string.IsNullOrWhiteSpace(step.Label) ? "Input Form" : step.Label;
                var promptTxt = step.WindowTitle ?? "";
                IReadOnlyList<JsFormField> fields = Array.Empty<JsFormField>();
                try
                {
                    using var fdoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(step.Text) ? "[]" : step.Text);
                    fields = JsBridgeCodec.ParseFormFields(fdoc.RootElement);
                }
                catch { }
                var ans = await RequestInputAsync(title, promptTxt, null, token, fields, step.Target);
                return ans.Submitted ? $"Form submitted: {ans.Value}" : "Form cancelled by user.";
            }

            case "finddocument":
            {
                var q = step.Text ?? step.Label ?? step.Target ?? "";
                var files = DocumentEditorService.FindDocuments(q);
                return files.Count == 0
                    ? $"No local documents matched '{q}'."
                    : "Found: " + string.Join("; ", files.Select(f => $"{f.Path} ({f.ModifiedUtc:yyyy-MM-dd})"));
            }

            case "readdocument":
            {
                var p = step.WindowTitle ?? step.Text ?? step.Label ?? "";
                var read = await ReadDocumentWithLiveFallbackAsync(p, token);
                return read.Success ? $"Content of {read.Path}:\n{read.Content}" : $"FAILED: {read.Error}";
            }

            case "modifydocument":
            {
                var p = step.WindowTitle ?? "";
                var op = step.Target;
                var findOrAnchor = step.Label;
                var newTxt = step.Text ?? "";
                if (DocumentEditorService.IsDestructiveEdit(op, findOrAnchor, newTxt) && _settings.ConfirmRisky)
                {
                    var docLabel = string.IsNullOrWhiteSpace(p) ? "active document" : Path.GetFileName(p);
                    var req = new JsConfirmRequest(
                        Guid.NewGuid().ToString("N")[..10],
                        "Confirm Document Edit",
                        $"Modify '{docLabel}' ({op ?? "edit"})",
                        string.IsNullOrWhiteSpace(activeWindow) ? p : activeWindow,
                        op ?? "edit", "HIGH", Reversible: true,
                        Reasons: new[] { "Overwrite or large deletion on an existing document" }, TimeoutSeconds: 60);
                    var ap = await ShowConfirmAndWaitAsync(req, token);
                    if (!ap.Approved) return "User declined document modification.";
                }
                bool useAnchor = string.Equals(op, "insert_after", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(op, "replace_section", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(op, "replace_summary", StringComparison.OrdinalIgnoreCase);
                var ed = await ModifyDocumentWithLiveFallbackAsync(
                    p, op, newTxt,
                    useAnchor ? null : findOrAnchor,
                    useAnchor ? findOrAnchor : null,
                    token);
                RecordActivity("DOCUMENT", ed.Message, ed.Success ? AgentState.Executing : AgentState.Stopped, verified: ed.Success);
                return ed.Success ? $"OK: {ed.Message}" : $"FAILED: {ed.Message}";
            }

            case "readexcel":
            {
                var p = step.WindowTitle ?? step.Label ?? step.Text ?? "";
                var argsJson = JsonSerializer.Serialize(new { path = p, sheet = step.Target ?? "" });
                using var doc = JsonDocument.Parse(argsJson);
                var (_, res) = await _tools.TryExecuteAsync("read_excel", doc.RootElement, BuildChatToolContext(activeWindow, token));
                return res.Ok ? JsonSerializer.Serialize(res.Data) : $"FAILED: {res.Error}";
            }

            case "updateexcel":
            {
                var p = step.WindowTitle ?? "";
                var cellsRaw = !string.IsNullOrWhiteSpace(step.Text) ? step.Text : "{}";
                var rowRaw = !string.IsNullOrWhiteSpace(step.Label) && step.Label.TrimStart().StartsWith('[') ? step.Label : "[]";
                var argsJson = JsonSerializer.Serialize(new { path = p, sheet = step.Target ?? "", cells_json = cellsRaw, append_row_json = rowRaw });
                using var doc = JsonDocument.Parse(argsJson);
                var (_, res) = await _tools.TryExecuteAsync("update_excel", doc.RootElement, BuildChatToolContext(activeWindow, token));
                RecordActivity("EXCEL", res.Message ?? res.Error ?? "update_excel", res.Ok ? AgentState.Executing : AgentState.Stopped, verified: res.Ok);
                return res.Ok ? $"OK: {res.Message}" : $"FAILED: {res.Error}";
            }

            case "createofficedocument":
            {
                var argsJson = JsonSerializer.Serialize(new { path = step.WindowTitle ?? "", title = step.Label ?? "", content = step.Text ?? "" });
                using var doc = JsonDocument.Parse(argsJson);
                var (_, res) = await _tools.TryExecuteAsync("create_office_document", doc.RootElement, BuildChatToolContext(activeWindow, token));
                RecordActivity("OFFICE", res.Message ?? res.Error ?? "create_office_document", res.Ok ? AgentState.Executing : AgentState.Stopped, verified: res.Ok);
                return res.Ok ? $"OK: {res.Message}" : $"FAILED: {res.Error}";
            }

            case "invoketool":
            {
                var toolName = step.Target ?? step.Label ?? "";
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(step.Text) ? "{}" : step.Text);
                var (found, res) = await _tools.TryExecuteAsync(toolName, doc.RootElement, BuildChatToolContext(activeWindow, token));
                if (!found) return $"FAILED: Unknown tool '{toolName}'.";
                RecordActivity("TOOL", res.Message ?? res.Error ?? toolName, res.Ok ? AgentState.Executing : AgentState.Stopped, verified: res.Ok);
                return res.Ok ? $"OK: {res.Message ?? JsonSerializer.Serialize(res.Data)}" : $"FAILED: {res.Error}";
            }

            case "switchwindow":
            {
                var targetWin = step.WindowTitle ?? step.Text ?? step.Label ?? string.Empty;
                bool hasOrdinal = step.X > 0 || string.Equals(step.Target, "right", StringComparison.OrdinalIgnoreCase) || string.Equals(step.Target, "left", StringComparison.OrdinalIgnoreCase);
                _guard.Disarm();
                if (hasOrdinal)
                {
                    bool fromRight = string.Equals(step.Target, "right", StringComparison.OrdinalIgnoreCase);
                    await _hooks.RestoreTaskbarWindowAsync(string.IsNullOrWhiteSpace(targetWin) ? null : targetWin, Math.Max(1, step.X), fromRight, token);
                }
                else if (!string.IsNullOrWhiteSpace(targetWin))
                {
                    _hooks.SwitchToWindow(targetWin);
                }
                await Task.Delay(260, token);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                break;
            }

            case "insertcode":
            {
                _guard.Disarm();
                var formatted = CodeFormatter.NormalizeMultiLineCode(step.Text ?? string.Empty, step.Label);
                bool fmt = !string.Equals(step.Target, "raw", StringComparison.OrdinalIgnoreCase);
                var insRes = await _hooks.InsertCodeAtLineAsync(formatted, step.X > 0 ? step.X : null, step.Label, fmt, step.WindowTitle, token);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                await Task.Delay(160, token);
                return insRes.Success ? $"OK: {insRes.Message}" : $"FAILED: {insRes.Message}";
            }

            case "replacecode":
            {
                _guard.Disarm();
                var rawLabel = step.Label ?? "csharp";
                bool fmt = !rawLabel.EndsWith("|raw", StringComparison.OrdinalIgnoreCase);
                var lang = fmt ? rawLabel : rawLabel[..^4];
                var formatted = string.IsNullOrEmpty(step.Text) ? string.Empty : CodeFormatter.NormalizeMultiLineCode(step.Text, lang);
                var repRes = await _hooks.ReplaceCodeAtLineAsync(
                    formatted,
                    step.X > 0 ? step.X : null,
                    step.X2 > 0 ? step.X2 : null,
                    string.IsNullOrWhiteSpace(step.Target) ? null : step.Target,
                    lang, fmt, step.WindowTitle, token);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                await Task.Delay(160, token);
                return repRes.Success ? $"OK: {repRes.Message}" : $"FAILED: {repRes.Message}";
            }

            case "deletecode":
            {
                _guard.Disarm();
                var delRes = await _hooks.DeleteCodeAtLineAsync(
                    step.X > 0 ? step.X : null,
                    step.X2 > 0 ? step.X2 : null,
                    string.IsNullOrWhiteSpace(step.Target) ? null : step.Target,
                    step.WindowTitle,
                    token);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                await Task.Delay(160, token);
                return delRes.Success ? $"OK: {delRes.Message}" : $"FAILED: {delRes.Message}";
            }

            case "selecttext":
            case "highlighttext":
            {
                _guard.Disarm();
                string mode = act == "highlighttext" ? "highlight" : "select";
                var shRes = await _hooks.SelectOrHighlightTextAsync(
                    mode,
                    step.WindowTitle,
                    string.IsNullOrWhiteSpace(step.Text) ? null : step.Text,
                    string.IsNullOrWhiteSpace(step.Label) ? null : step.Label,
                    step.X > 0 ? step.X : null,
                    step.X2 > 0 ? step.X2 : null,
                    string.IsNullOrWhiteSpace(step.Target) ? (mode == "highlight" ? "yellow" : null) : step.Target,
                    token);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                await Task.Delay(140, token);
                if (shRes.Handled)
                {
                    RecordActivity(mode == "highlight" ? "HIGHLIGHT" : "SELECT", shRes.Message, shRes.Success ? AgentState.Executing : AgentState.Stopped, verified: shRes.Success);
                    return shRes.Success ? $"OK: {shRes.Message}" : $"FAILED: {shRes.Message}";
                }
                return $"FAILED: Could not {mode} text in the active application.";
            }

            case "click":
            case "doubleclick":
            case "rightclick":
                await ClickAsync(step, act, token);
                break;

            case "type":
            {
                if (hasPoint) await ClickAsync(step, "click", token);
                _hooks.FocusTargetWindow();
                await Task.Delay(80, token);
                var txt = step.Text ?? string.Empty;
                _guard.Disarm();
                if (txt.Equals("{BACKSPACE}", StringComparison.OrdinalIgnoreCase) || txt.Equals("backspace", StringComparison.OrdinalIgnoreCase))
                    _hooks.PressBackspace();
                else if ((txt.Contains('\n') || txt.Contains('\r') || txt.Length > 40) && _hooks.SetClipboardText(
                    OperatingSystem.IsWindows() ? txt.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n") : txt.Replace("\r\n", "\n")))
                    _input.PressKeys(OperatingSystem.IsMacCatalyst() ? "cmd+v" : "ctrl+v");
                else
                    _input.TypeText(txt);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                await Task.Delay(160, token);
                break;
            }

            case "key":
            {
                bool isCloseKey = AppCommandParser.IsWindowCloseShortcut(step.Text);
                _hooks.FocusTargetWindow();
                await Task.Delay(isCloseKey ? 140 : 80, token);
                // Hard guard: NEVER send alt+f4 / ctrl+w / cmd+q while NanoSky's own window is focused!
                if (isCloseKey && _hooks.IsOwnWindowFocused())
                {
                    EmitStatus("Refused to send close shortcut to Nano itself.", JsToastKind.Warning, NotificationReason.Info, speak: false);
                    break;
                }
                _guard.Disarm();
                _input.PressKeys(step.Text);
                var (cx, cy) = _hooks.GetCursorPosition();
                _guard.Arm(cx, cy);
                await Task.Delay(160, token);
                break;
            }

            case "scroll":
                _guard.Disarm();
                await _input.ScrollAsync(step.X, step.Y, step.DeltaX, step.DeltaY, token);
                {
                    var (cx, cy) = _hooks.GetCursorPosition();
                    _guard.Arm(cx, cy);
                }
                await Task.Delay(160, token);
                break;

            case "drag":
                _guard.Disarm();
                if (_hooks.FocusWindowAtPoint(step.X, step.Y))
                    await Task.Delay(75, token);
                else if (_hooks.IsOwnWindowFocused())
                {
                    _hooks.FocusTargetWindow();
                    await Task.Delay(75, token);
                }
                _input.Drag(step.X, step.Y, step.X2, step.Y2);
                {
                    var (cx, cy) = _hooks.GetCursorPosition();
                    _guard.Arm(cx, cy);
                }
                await Task.Delay(140, token);
                break;

            case "movepointer":
                await _hooks.MoveSmoothAsync(step.X, step.Y, token);
                break;

            case "openurl":
            {
                string? where = step.Target switch
                {
                    { } t when t.StartsWith("cur", StringComparison.OrdinalIgnoreCase) || t.StartsWith("same", StringComparison.OrdinalIgnoreCase) => "current",
                    { } t when t.StartsWith("win", StringComparison.OrdinalIgnoreCase) => "window",
                    _ => null
                };
                await _hooks.NavigateBrowserAsync(step.Text, where, step.Label, token);
                await Task.Delay(400, token);
                break;
            }

            case "openapp":
                await _hooks.LaunchAppOrStartMenuAsync(step.Text ?? step.Label ?? string.Empty, token);
                await Task.Delay(900, token);
                break;

            case "wait":
                await Task.Delay(Math.Clamp(step.Ms > 0 ? step.Ms : 800, 100, 10000), token);
                break;
        }
        return null;
    }

    private async Task ClickAsync(ScreenStep step, string action, CancellationToken token)
    {
        bool covered = _hooks.IsPointOverBar(step.X, step.Y);
        if (covered) _hooks.SetBarClickThrough(true);
        try
        {
            _guard.Disarm();
            // Focus the target window under (X, Y) BEFORE double-clicking (or when Nano itself holds focus),
            // otherwise Windows swallows click #1 to activate the window and never raises WM_LBUTTONDBLCLK!
            if (action == "doubleclick" || _hooks.IsOwnWindowFocused())
            {
                bool switched = _hooks.FocusWindowAtPoint(step.X, step.Y);
                if (!switched && _hooks.IsOwnWindowFocused())
                {
                    _hooks.FocusTargetWindow();
                    switched = true;
                }
                if (switched)
                    await Task.Delay(80, token);
            }
            await _hooks.MoveSmoothAsync(step.X, step.Y, token);
            _input.MovePointer(step.X, step.Y);
            await Task.Delay(25, token);
            _input.Click(action == "rightclick", action == "doubleclick" ? 2 : 1);
            var (cx, cy) = _hooks.GetCursorPosition();
            _guard.Arm(cx, cy);
        }
        finally { if (covered) _hooks.SetBarClickThrough(false); }
        await Task.Delay(action == "doubleclick" ? 200 : 160, token);
    }

    private async Task<(UiElement? Element, string Seen)> FindElementByNameAsync(string query, int waitMs, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        int maxScore = query.Trim().Contains(' ') ? 2 : 0;
        string seen = "";

        while (true)
        {
            token.ThrowIfCancellationRequested();
            foreach (var hwnd in _hooks.CandidateWindows(4))
            {
                var els = await Task.Run(() => _hooks.ScanWindow(hwnd, 120), token);
                var hit = UiElementIndex.FindByTarget(els, query, maxScore);
                if (hit is not null) return (hit, "");
                if (seen.Length == 0 && els.Count > 0)
                    seen = $"Looked in {_hooks.DescribeWindow(hwnd)} and saw: {string.Join(", ", els.Select(e => e.Name).Distinct().Take(8))}.";
            }

            var bar = _hooks.GetTaskbarIcons()
                .Select((t, i) => new UiElement(i + 1, "taskbar", string.IsNullOrWhiteSpace(t.Name) ? t.AutomationId : t.Name, t.X, t.Y, t.Width, t.Height))
                .ToList();
            var barHit = UiElementIndex.FindByTarget(bar, query, maxScore);
            if (barHit is not null) return (barHit, "");

            if (clock.ElapsedMilliseconds >= waitMs) return (null, seen);
            await Task.Delay(450, token);
        }
    }

    private async Task<LocateResult> LocateRefinedAsync(string target, CancellationToken token)
    {
        var full = await Task.Run(() => _capture.Capture(_settings.Speed, null, drawGrid: true, null, null, _settings.DisplayIndex), token);
        var coarse = await _llm.LocateAsync(_settings, target, full, token);
        if (!coarse.Found || _settings.Speed == SteeringSpeed.Fastest) return coarse;

        var (crop, _, _) = await Task.Run(() => _capture.CaptureRegion(coarse.X - 280, coarse.Y - 190, 560, 380, drawGrid: true, _settings.DisplayIndex), token);
        var fine = await _llm.LocateAsync(_settings, target, crop, token);
        // ParseLocate ALREADY adds crop.OriginX / crop.OriginY — do NOT double-add (ox, oy) here!
        return fine.Found ? fine : coarse;
    }

    private async Task<DocumentReadResult> ReadDocumentWithLiveFallbackAsync(string rawPath, CancellationToken token)
    {
        var p = (rawPath ?? string.Empty).Trim();
        bool explicitlyNotepad = p.Equals("notepad", StringComparison.OrdinalIgnoreCase)
            || p.Equals("active_notepad", StringComparison.OrdinalIgnoreCase)
            || p.Equals("untitled", StringComparison.OrdinalIgnoreCase);
        bool explicitlyWord = p.Equals("word", StringComparison.OrdinalIgnoreCase)
            || p.Equals("active_word", StringComparison.OrdinalIgnoreCase)
            || p.Equals("winword", StringComparison.OrdinalIgnoreCase);
        bool targetActive = string.IsNullOrWhiteSpace(p)
            || p.Equals("active", StringComparison.OrdinalIgnoreCase)
            || p.Equals("current", StringComparison.OrdinalIgnoreCase)
            || explicitlyWord
            || explicitlyNotepad;

        if (explicitlyNotepad)
        {
            var np = await _hooks.TryReadOpenNotepadAsync("notepad", token);
            return np.Handled
                ? new DocumentReadResult(np.Success, "notepad", np.Content, false, np.Success ? null : np.Message)
                : new DocumentReadResult(false, "notepad", "", false, "No open Notepad window found.");
        }

        if (targetActive || !File.Exists(p) || Path.GetExtension(p).Equals(".docx", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(p).Equals(".doc", StringComparison.OrdinalIgnoreCase))
        {
            var liveWord = _hooks.TryReadOpenWordDocument(p);
            if (liveWord.Handled)
                return new DocumentReadResult(liveWord.Success, string.IsNullOrWhiteSpace(p) ? "word" : p, liveWord.Content, false, liveWord.Success ? null : liveWord.Message);
        }

        if (targetActive)
        {
            var np = await _hooks.TryReadOpenNotepadAsync(null, token);
            if (np.Handled)
                return new DocumentReadResult(np.Success, "notepad", np.Content, false, np.Success ? null : np.Message);
            return new DocumentReadResult(false, p, "", false, "No open Microsoft Word or Notepad document found.");
        }

        return DocumentEditorService.ReadDocument(p, maxChars: 6000);
    }

    private async Task<DocumentEditResult> ModifyDocumentWithLiveFallbackAsync(
        string rawPath, string? operation, string newText, string? findText, string? anchorText, CancellationToken token)
    {
        var p = (rawPath ?? string.Empty).Trim();
        var op = string.IsNullOrWhiteSpace(operation)
            ? (!string.IsNullOrEmpty(findText) ? "replace" : !string.IsNullOrEmpty(anchorText) ? "insert_after" : "append")
            : operation.Trim();

        bool explicitlyNotepad = p.Equals("notepad", StringComparison.OrdinalIgnoreCase)
            || p.Equals("active_notepad", StringComparison.OrdinalIgnoreCase)
            || p.Equals("untitled", StringComparison.OrdinalIgnoreCase);
        bool explicitlyWord = p.Equals("word", StringComparison.OrdinalIgnoreCase)
            || p.Equals("active_word", StringComparison.OrdinalIgnoreCase)
            || p.Equals("winword", StringComparison.OrdinalIgnoreCase);
        bool targetActive = string.IsNullOrWhiteSpace(p)
            || p.Equals("active", StringComparison.OrdinalIgnoreCase)
            || p.Equals("current", StringComparison.OrdinalIgnoreCase)
            || explicitlyWord
            || explicitlyNotepad;

        if (explicitlyNotepad)
        {
            var np = await _hooks.TryEditOpenNotepadAsync(op, newText, findText ?? anchorText, "notepad", token);
            if (np.Handled) return new DocumentEditResult(np.Success, p, np.Message);
            return new DocumentEditResult(false, p, "No open Notepad window found to edit.");
        }

        // If targeting active/open Word (or a path already open in Word, or not on disk), try live Word COM first!
        if (targetActive || !File.Exists(p) || Path.GetExtension(p).Equals(".docx", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(p).Equals(".doc", StringComparison.OrdinalIgnoreCase))
        {
            var liveWord = _hooks.TryEditOpenWordDocument(p, op, newText, findText, anchorText);
            if (liveWord.Handled)
                return new DocumentEditResult(liveWord.Success, string.IsNullOrWhiteSpace(p) ? "active" : p, liveWord.Message);
        }

        // If targeting active/unsaved window (and Word wasn't active/open), try open Notepad window!
        if (targetActive)
        {
            var np = await _hooks.TryEditOpenNotepadAsync(op, newText, findText ?? anchorText, null, token);
            if (np.Handled) return new DocumentEditResult(np.Success, string.IsNullOrWhiteSpace(p) ? "notepad" : p, np.Message);
            return new DocumentEditResult(false, p, "No active Microsoft Word or Notepad document found. Pass a file path or open the document first.");
        }

        var ed = DocumentEditorService.ModifyDocument(p, op, newText, findText, anchorText);
        if (!ed.Success && ed.RequiresCloseApp)
        {
            var liveWord = _hooks.TryEditOpenWordDocument(p, op, newText, findText, anchorText);
            if (liveWord.Handled)
                ed = new DocumentEditResult(liveWord.Success, p, liveWord.Message, ed.BackupPath, RequiresCloseApp: false);
        }
        return ed;
    }

    private static ScreenStep WithElementLabel(ScreenStep st, IReadOnlyList<UiElement> elements)
    {
        if (st.Id <= 0 && string.IsNullOrWhiteSpace(st.Target)) return st;
        var norm = ActionNames.Normalize(st.Action);
        if (norm is not ("click" or "doubleclick" or "rightclick" or "movepointer" or "type" or "scroll" or "highlight" or "box" or "arrow" or "annotate"))
            return st;
        // When an explicit Id was supplied, only read that exact element's name (never mask a stale/mismatched Id via Target lookup).
        var el = st.Id > 0
            ? UiElementIndex.ById(elements, st.Id)
            : (!string.IsNullOrWhiteSpace(st.Target) ? UiElementIndex.FindByTarget(elements, st.Target!) : null);
        return el is not null && string.IsNullOrWhiteSpace(st.Label) ? st with { Label = el.Name } : st;
    }

    private async Task<(ScreenStep? Step, string? Failure)> ResolveStepAsync(ScreenStep step, IReadOnlyList<UiElement> elements, bool uiMayHaveChanged, CancellationToken token)
    {
        var action = ActionNames.Normalize(step.Action);
        bool pointing = action is "click" or "doubleclick" or "rightclick" or "highlight" or "box" or "arrow" or "type" or "scroll";
        if (!pointing) return (step, null);

        if (step.Id > 0 || !string.IsNullOrWhiteSpace(step.Target))
        {
            var (el, fail) = UiElementIndex.ResolveExplicitElement(elements, step.Id, step.Target, step.Label);
            if (el is null)
                return (null, fail ?? (step.Id > 0 ? $"there is no element with id {step.Id}" : $"nothing on screen is named “{step.Target}”"));

            if (uiMayHaveChanged)
            {
                await Task.Delay(400, token);
                var snap = await _accessibility.GetSnapshotAsync(_settings.DisplayIndex, token);
                if (snap.Elements.Count > 0)
                {
                    var again = UiElementIndex.Rematch(el, snap.Elements);
                    if (again is null) return (null, $"“{el.Name}” is no longer on screen");
                    el = again;
                    _cachedElements = snap.Elements;
                }
            }
            return (step with { X = el.CenterX, Y = el.CenterY, Width = el.W, Height = el.H, Label = string.IsNullOrWhiteSpace(step.Label) ? el.Name : step.Label }, null);
        }

        if (action is "click" or "doubleclick" or "rightclick" && (step.X != 0 || step.Y != 0))
        {
            var d = UiElementIndex.CheckRawClick(elements, step.X, step.Y, step.Label, _rawAttempts);
            if (d.Verdict == UiElementIndex.RawClickVerdict.Reject) return (null, d.Reason);
            if (d.Verdict == UiElementIndex.RawClickVerdict.Snap && d.Element is { } hit)
                return (step with { X = hit.CenterX, Y = hit.CenterY, Label = string.IsNullOrWhiteSpace(step.Label) ? hit.Name : step.Label }, null);
            _gridNext = false;
        }
        return (step, null);
    }

    private bool TryBuildLocalTaskbarStep(string prompt, IReadOnlyList<TaskbarIconInfo> icons, out ScreenStep? step)
    {
        step = null;
        var lower = ClickTarget.NormalizeTaskbarWords(prompt).ToLowerInvariant();
        if (!Regex.IsMatch(lower, @"\b(taskbar|start)\b")) return false;
        bool isClick = Regex.IsMatch(lower, @"\b(click|open)\b");
        var cleaned = Regex.Replace(lower, @"\b(taskbar|icon|button|highlight|locate|show|find|click|open|the|on|in|my|a|menu|from|press|tap)\b", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        var q = string.IsNullOrWhiteSpace(cleaned) ? "Start" : cleaned;
        var wordRx = new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(q)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);
        var match = icons.FirstOrDefault(i => i.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
                 ?? icons.FirstOrDefault(i => i.AutomationId.Equals(q, StringComparison.OrdinalIgnoreCase))
                 ?? icons.FirstOrDefault(i => wordRx.IsMatch(i.Name) || wordRx.IsMatch(i.AutomationId));
        if (match is null) return false;
        step = isClick
            ? new ScreenStep("click", X: match.CenterX, Y: match.CenterY, Label: match.Name)
            : new ScreenStep("box", X: match.X, Y: match.Y, Width: match.Width, Height: match.Height, Label: match.Name);
        return true;
    }

    // ------------------------------------------------------------------ dialogs, status, speech, JS push

    private async Task<(bool Approved, ApprovalToken? Token, string? UserInstruction)> RequestApprovalAsync(
        ScreenStep step, string appName, PolicyDecision policy, CancellationToken token)
    {
        var req = _approvals.BuildRequest(_stateMachine.CurrentTaskId, step, appName, policy, TimeSpan.FromSeconds(60));
        var tok = _approvals.IssueToken(req);

        // Echo-safe spoken prompt: intentionally omits trigger words ("yes", "approve", "go ahead", "cancel") so TTS cannot self-approve!
        EmitStatus($"Approval required: {policy.TargetSummary}", JsToastKind.Warning, NotificationReason.ApprovalRequired, speak: false);
        _audioPlayer.Clear();
        Speak($"Waiting for your decision on {policy.TargetSummary}.", force: false, allowDuringLiveSpeak: true);

        var tcs = new TaskCompletionSource<JsConfirmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) _pendingConfirms[req.RequestId] = tcs;
        using var reg = token.Register(() => tcs.TrySetResult(new JsConfirmResult(req.RequestId, false)));

        EmitRawJson(JsBridgeCodec.SerializeConfirmRequest(new JsConfirmRequest(
            req.RequestId, "Approval Required", policy.TargetSummary, appName,
            step.Label ?? step.Target ?? step.Action, policy.Risk.ToString(), policy.Reversible, policy.Reasons,
            TimeoutSeconds: 60, AllowModify: true)));
        var res = await tcs.Task;
        lock (_pendingLock) _pendingConfirms.Remove(req.RequestId);

        return res.Approved ? (true, tok, null) : (false, null, res.ModifiedInstruction);
    }

    private async Task<JsConfirmResult> ShowConfirmAndWaitAsync(JsConfirmRequest req, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<JsConfirmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) _pendingConfirms[req.RequestId] = tcs;
        using var reg = token.Register(() => tcs.TrySetResult(new JsConfirmResult(req.RequestId, false)));
        _audioPlayer.Clear();
        Speak($"Waiting for your decision on {req.ActionDescription}.", force: false, allowDuringLiveSpeak: true);
        EmitRawJson(JsBridgeCodec.SerializeConfirmRequest(req));
        var res = await tcs.Task;
        lock (_pendingLock) _pendingConfirms.Remove(req.RequestId);
        return res;
    }

    private bool TryResolvePendingConfirmFromVoice(string text, string source)
    {
        var decision = VerbalApprovalParser.Parse(text);
        if (decision == VerbalApprovalKind.None) return false;

        string reqId;
        TaskCompletionSource<JsConfirmResult> tcs;
        lock (_pendingLock)
        {
            if (_pendingConfirms.Count == 0) return false;
            var kv = _pendingConfirms.Last();
            reqId = kv.Key;
            tcs = kv.Value;
        }

        bool approved = decision == VerbalApprovalKind.Approve;
        if (!tcs.TrySetResult(new JsConfirmResult(reqId, approved, TimedOut: false, ModifiedInstruction: "")))
            return false;

        EmitRaw(new { type = "dismiss_confirm", requestId = reqId });
        RecordActivity("APPROVAL_VOICE", $"{(approved ? "Approved" : "Declined")} via {source}: \"{text.Trim()}\"",
            approved ? AgentState.Executing : AgentState.Stopped, verified: true);
        EmitStatus(approved ? "Approved by voice." : "Cancelled by voice.",
            approved ? JsToastKind.Success : JsToastKind.Warning, NotificationReason.Info, speak: false);
        return true;
    }

    private static bool LooksLikeCode(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Contains("```", StringComparison.Ordinal)) return true;
        int lines = text.Count(c => c == '\n') + 1;
        bool hasSyntax = Regex.IsMatch(text, @"\b(def|function|class|public|private|static|void|int|var|const|let|return|for\s*\(|while\s*\(|import|using\s+System)\b") ||
                         (text.Contains('{') && text.Contains('}')) ||
                         text.Contains("=>", StringComparison.Ordinal) ||
                         text.Contains(";\n", StringComparison.Ordinal);
        return (lines >= 3 && hasSyntax) || (text.Length > 180 && hasSyntax);
    }

    private async Task<JsInputResult> RequestInputAsync(
        string title, string prompt, IReadOnlyList<string>? choices, CancellationToken token,
        IReadOnlyList<JsFormField>? fields = null, string? html = null, string? placeholder = null, string? submitLabel = null)
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        var tcs = new TaskCompletionSource<JsInputResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) _pendingInputs[id] = tcs;
        using var reg = token.Register(() => tcs.TrySetResult(new JsInputResult(id, false)));
        EmitRawJson(JsBridgeCodec.SerializeInputRequest(new JsInputRequest(
            id, title, prompt,
            Placeholder: string.IsNullOrWhiteSpace(placeholder) ? "Type your response…" : placeholder,
            QuickChoices: choices,
            SubmitLabel: string.IsNullOrWhiteSpace(submitLabel) ? "Continue" : submitLabel,
            Fields: fields,
            Html: html)));
        var res = await tcs.Task;
        lock (_pendingLock) _pendingInputs.Remove(id);
        return res;
    }

    private void EmitStatus(string message, JsToastKind kind, NotificationReason reason, bool speak)
    {
        EmitRaw(new { type = "status", message, kind = kind.ToString().ToLowerInvariant(), reason = reason.ToString().ToLowerInvariant() });

        // STRICT NOTIFICATION GATE: popups ONLY on genuine Confusion or CaptchaRequired (ApprovalRequired already opens its Confirm prompt window — zero double popup!).
        if (_settings.ShowJsPopups && reason != NotificationReason.ApprovalRequired && NotificationPolicy.ShouldShowPopup(reason))
        {
            var toastTitle = reason switch
            {
                NotificationReason.ApprovalRequired => "Approval Required",
                NotificationReason.CaptchaRequired => "Human Verification",
                _ => "Nano Needs Input"
            };
            EmitRawJson(JsBridgeCodec.SerializeToast(new JsToastMessage(
                reason == NotificationReason.ApprovalRequired ? "nanosky_approval" : Guid.NewGuid().ToString("N")[..8],
                toastTitle, message, kind, DurationMs: 6000, ShowStopButton: reason == NotificationReason.ApprovalRequired)));
        }
        if (speak) Speak(message, force: false);
    }

    private void Speak(
        string text,
        bool force,
        bool allowDuringLiveSpeak = false,
        VoiceGender? genderOverride = null,
        VoiceAccent? accentOverride = null,
        double? rateOverride = null,
        double? volumeOverride = null)
    {
        if ((!_settings.SpeakResponses && !force) || string.IsNullOrWhiteSpace(text)) return;
        // Single-voice arbiter: when Live native PCM audio is active, never spawn a second WebView speechSynthesis voice!
        if (!force && !allowDuringLiveSpeak && _settings.LiveSpeak && LiveActive && _audioPlayer.IsSupported) return;

        var clean = CollapseImmediateDuplicate(SpeechFormatter.FormatForSpeech(text));
        if (string.IsNullOrWhiteSpace(clean)) return;

        var norm = NormalizeSpeechDedup(clean);
        lock (_speakLock)
        {
            var now = DateTime.UtcNow;
            if (!force && (now - _lastSpeakUtc).TotalSeconds < 6.0 &&
                (norm == _lastSpeakNorm || EchoFilter.ComputeTokenOverlap(norm, _lastSpeakNorm) >= 0.95))
                return;
            _lastSpeakNorm = norm;
            _lastSpeakUtc = now;
        }

        // Always silence any residual Live PCM audio before WebView speechSynthesis begins.
        _audioPlayer.Clear();
        _ttsSpeaking = true;
        _mic.SetSuppressed(true);
        _echoFilter.RecordAgentSpoke(clean);
        var gender = genderOverride ?? _settings.VoiceGender;
        var accent = accentOverride ?? _settings.VoiceAccent;
        var prefName = (genderOverride is not null && genderOverride != _settings.VoiceGender) ? null : _settings.PreferredVoiceName;
        var profile = VoiceCatalog.Resolve(gender, accent, prefName);
        var rate = Math.Clamp(rateOverride ?? _settings.VoiceRate, 0.5, 2.0);
        var vol = Math.Clamp(volumeOverride ?? _settings.VoiceVolume, 0.0, 1.0);
        EmitRawJson(JsBridgeCodec.SerializeSpeakRequest(new JsSpeakRequest(
            Guid.NewGuid().ToString("N")[..8], clean, profile.CultureTag,
            profile.Gender.ToString().ToLowerInvariant(), profile.PreferredWebVoices,
            rate, vol, profile.PitchHint)));
    }

    private void RedirectAgent(string text, string source)
    {
        _agent?.Redirect(text);
        ActionLog.Write(_settings.KeepActionLog, $"REDIRECT ({source}) {text}");
        EmitStatus($"Redirecting: “{text}”", JsToastKind.Info, NotificationReason.Progress, speak: false);
    }

    private async Task WaitIfPausedAsync(CancellationToken token)
    {
        while (_isPaused && _resumeSignal is { } sig) await sig.Task.WaitAsync(token);
    }

    private void RecordActivity(string kind, string summary, AgentState state, RiskLevel? risk = null, bool? verified = null, long? latencyMs = null)
    {
        _activity.Add(new ActivityEntry(DateTime.UtcNow, _stateMachine.CurrentTaskId, kind, ActionLog.RedactSecrets(summary), state, risk, verified, latencyMs));
        if (_activity.Count > MaxActivityEntries) _activity.RemoveAt(0);
    }

    private void PushState(AgentState state)
    {
        var (label, color) = AgentStateDisplay.Describe(state, false);
        EmitRaw(new { type = "state", state = state.ToString(), label, color, isActive = _stateMachine.IsActive || LiveActive, isPaused = state == AgentState.Paused });
    }

    private void PushMicState()
    {
        string label;
        bool active;
        if (IsLiveMode)
        {
            label = !LiveActive ? "LIVE OFF" : _liveMicOn ? "LIVE • MIC" : "LIVE";
            active = LiveActive;
        }
        else if (_cts is not null)
        {
            label = _mic.IsRecording ? "RUN • MIC ON" : "EXECUTING";
            active = true;
        }
        else
        {
            label = _mic.IsRecording ? "LISTENING" : "MIC OFF";
            active = _mic.IsRecording;
        }
        EmitRaw(new { type = "mic_state", label, active, recording = _mic.IsRecording || _liveMicOn });
    }

    private void PushUsage() => EmitRaw(new { type = "usage", count = _usage.Count, cap = _settings.DailyCap });

    private void PushSettings()
    {
        var displays = _displays.GetDisplays();
        EmitRaw(new
        {
            type = "settings",
            platform = _hooks.PlatformName,
            supportsDesktopAutomation = _hooks.SupportsDesktopAutomation,
            nativeMicSupported = _mic.IsSupported,
            supportsDraw = _annotation.IsSupported,
            settings = new
            {
                mode = _settings.Mode.ToString(),
                speed = _settings.Speed.ToString(),
                mouseSpeed = _settings.Mouse.ToString(),
                presetName = _settings.PresetName,
                protocol = _settings.Protocol.ToString(),
                endpointUrl = _settings.EndpointUrl,
                model = _settings.Model,
                apiKey = _settings.ApiKey,
                streamChat = _settings.StreamChat,
                streamingPresetName = _settings.StreamingPresetName,
                streamingProtocol = _settings.StreamingProtocol.ToString(),
                streamingEndpointUrl = _settings.StreamingEndpointUrl,
                liveModel = _settings.LiveModel,
                liveApiKey = _settings.LiveApiKey,
                liveEngine = _settings.LiveEngine.ToString(),
                liveSpeak = _settings.LiveSpeak,
                speakResponses = _settings.SpeakResponses,
                showJsPopups = _settings.ShowJsPopups,
                confirmRisky = _settings.ConfirmRisky,
                keepActionLog = _settings.KeepActionLog,
                dailyCap = _settings.DailyCap,
                voiceGender = _settings.VoiceGender.ToString(),
                voiceAccent = _settings.VoiceAccent.ToString(),
                preferredVoiceName = _settings.PreferredVoiceName,
                voiceRate = _settings.VoiceRate,
                voiceVolume = _settings.VoiceVolume,
                displayIndex = _settings.DisplayIndex,
                customInstructions = _settings.CustomInstructions,
                theme = UiThemes.Normalize(_settings.Theme),
                mcpServers = (_settings.McpServers ?? new List<McpServerConfig>()).Select(m => new
                {
                    id = m.Id, name = m.Name, transport = m.Transport, command = m.Command,
                    arguments = m.Arguments, endpointUrl = m.EndpointUrl,
                    hasAuthToken = m.HasAuthToken, enabled = m.Enabled, confirmCalls = m.ConfirmCalls
                }).ToArray(),
                vectorDbs = (_settings.VectorDbs ?? new List<VectorDbConfig>()).Select(v => new
                {
                    id = v.Id, name = v.Name, enabled = v.Enabled, provider = v.Provider,
                    endpointUrl = v.EndpointUrl, collection = v.Collection,
                    hasApiKey = v.HasApiKey, embedding = v.Embedding,
                    embeddingEndpointUrl = v.EmbeddingEndpointUrl, embeddingModel = v.EmbeddingModel,
                    hasEmbeddingApiKey = v.HasEmbeddingApiKey, topK = v.TopK, minScore = v.MinScore,
                    autoInjectRag = v.AutoInjectRag
                }).ToArray()
            },
            themes = UiThemes.All.Select(t => new { id = t.Id, label = t.Label, bgHex = t.BgHex, accentHex = t.AccentHex, winBorderHex = t.WinBorderHex }),
            chatPresets = LlmPresets.All.Select(p => new { p.Name, protocol = p.Protocol.ToString(), p.EndpointUrl, p.Model, p.Hint }),
            streamingPresets = LlmPresets.StreamingAll.Select(p => new { p.Name, protocol = p.Protocol.ToString(), p.EndpointUrl, p.Model, engine = p.Engine.ToString(), p.Hint }),
            accents = VoiceCatalog.Accents.Select(a => new { id = a.Accent.ToString(), label = a.Label }),
            displays = displays.Select(d => new { d.Index, d.Name })
        });
    }

    private void PushHistory()
    {
        EmitRaw(new
        {
            type = "history",
            entries = _activity.Select(e => new
            {
                time = e.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
                e.Kind,
                e.Summary,
                state = e.State.ToString(),
                risk = e.Risk?.ToString() ?? ""
            }).Reverse().ToList()
        });
    }

    private ToolExecutionContext BuildChatToolContext(string activeWindow, CancellationToken token) => new(
        _settings,
        activeWindow,
        IsLiveMode: false,
        _hooks,
        async (title, desc, target, op, ct) =>
        {
            var req = new JsConfirmRequest(
                Guid.NewGuid().ToString("N")[..10], title, desc, target, op, "HIGH",
                Reversible: true, Reasons: new[] { desc }, TimeoutSeconds: 60);
            return (await ShowConfirmAndWaitAsync(req, ct)).Approved;
        },
        token);

    private void PushChatState()
    {
        if (IsLiveMode)
        {
            EmitRaw(new { type = "chat_state", enabled = false, activeId = "", conversations = Array.Empty<object>(), active = (object?)null });
            return;
        }
        var recent = _chatHistory.GetRecent();
        var active = string.IsNullOrEmpty(_activeChatId)
            ? null
            : recent.FirstOrDefault(c => c.Id == _activeChatId);
        EmitRaw(new
        {
            type = "chat_state",
            enabled = true,
            activeId = active?.Id ?? _activeChatId,
            maxConversations = ChatHistoryStore.MaxConversations,
            conversations = recent.Select(c => new
            {
                id = c.Id,
                title = c.Title,
                updated = c.UpdatedUtc.ToLocalTime().ToString("MMM d HH:mm"),
                count = c.Messages.Count
            }).ToArray(),
            active = active is null ? null : new
            {
                id = active.Id,
                title = active.Title,
                messages = active.Messages.Select(m => new
                {
                    role = m.Role,
                    text = m.Text,
                    kind = m.Kind ?? "reply",
                    time = m.TimestampUtc.ToLocalTime().ToString("HH:mm"),
                    attachments = m.Attachments?.Select(a => new { name = a.FileName, contentType = a.ContentType, sizeBytes = a.SizeBytes }).ToArray()
                }).ToArray()
            }
        });
    }

    private static List<ChatAttachment> ParseChatAttachments(JsonElement root)
    {
        var list = new List<ChatAttachment>();
        if (!root.TryGetProperty("attachments", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var el in arr.EnumerateArray().Take(6))
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var name = el.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "file") : "file";
            var mime = el.TryGetProperty("contentType", out var mEl) ? (mEl.GetString() ?? "application/octet-stream") : "application/octet-stream";
            long size = el.TryGetProperty("sizeBytes", out var sEl) && sEl.TryGetInt64(out var sz) ? sz : 0;
            var b64 = el.TryGetProperty("base64", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
            var text = el.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;

            if (string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(b64))
            {
                var ext = Path.GetExtension(name).ToLowerInvariant();
                try
                {
                    if (ext == ".docx")
                        text = OfficeDocumentService.ExtractDocxTextFromBytes(Convert.FromBase64String(b64));
                    else if (ext is ".xlsx" or ".xlsm")
                    {
                        var xl = OfficeDocumentService.ReadExcelBytes(Convert.FromBase64String(b64), name);
                        text = xl.Success ? xl.MarkdownPreview : xl.Error;
                    }
                    else if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                             (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                              ext is ".json" or ".xml" or ".csv" or ".md" or ".cs" or ".js" or ".ts" or ".py" or ".java" or ".yaml" or ".yml" or ".sql" or ".html" or ".htm" or ".css" or ".log" or ".ini" or ".tex" or ".rtf"))
                    {
                        var rawBytes = Convert.FromBase64String(b64);
                        text = System.Text.Encoding.UTF8.GetString(rawBytes, 0, Math.Min(rawBytes.Length, 24000));
                    }
                }
                catch { }
            }

            list.Add(new ChatAttachment(name, mime, size, mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? b64 : null, text));
        }
        return list;
    }

    private async Task HandleChatSendAsync(string text, string routeMode, List<ChatAttachment> attachments)
    {
        if (IsLiveMode) return;
        var attSummaries = attachments.Select(a => a.ToSummary()).ToList();
        var userDisplay = string.IsNullOrWhiteSpace(text) && attachments.Count > 0
            ? $"Analyze {string.Join(", ", attachments.Select(a => a.FileName))}"
            : text;

        var conv = _chatHistory.AppendMessage(_activeChatId, "user", userDisplay, "user", attSummaries);
        _activeChatId = conv.Id;
        PushChatState();

        var route = ChatIntentRouter.Classify(text, routeMode, attachments.Count > 0);
        if (route == ChatRouteKind.GeneralReply)
        {
            EmitRaw(new { type = "chat_busy", busy = true, label = "Waiting for API…" });
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var prior = conv.Messages.Count > 1 ? conv.Messages.Take(conv.Messages.Count - 1).ToList() : new List<ChatMessageRecord>();
                var reply = await _llm.ReplyInChatAsync(
                    _settings,
                    prior,
                    userDisplay,
                    attachments,
                    _settings.CustomInstructions,
                    onToken: piece =>
                    {
                        if (!string.IsNullOrEmpty(piece))
                            EmitRaw(new { type = "chat_delta", text = piece });
                    },
                    cts.Token);
                _chatHistory.AppendMessage(_activeChatId, "assistant", reply, "reply");
                if (_settings.SpeakResponses) Speak(reply, force: false);
            }
            catch (OperationCanceledException)
            {
                _chatHistory.AppendMessage(_activeChatId, "assistant", "Error: API timed out after 45s. Check endpoint/model or try a faster model.", "error");
            }
            catch (Exception ex)
            {
                _chatHistory.AppendMessage(_activeChatId, "assistant", $"Error: {ex.Message}", "error");
            }
            finally
            {
                EmitRaw(new { type = "chat_busy", busy = false });
                PushChatState();
                _hooks.OnIdleMemoryTrim();
            }
            return;
        }

        // Desktop / editor / Office action route: runs full existing agent pipeline with all verification & safety gates.
        // Keep attachment text out of userDisplay so CommandSplitter never splits inside uploaded file contents.
        EmitRaw(new { type = "chat_busy", busy = true, label = "Waiting for action…" });
        int beforeCount = _activity.Count;
        try
        {
            if (attachments.Count > 0)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var a in attachments)
                {
                    if (sb.Length >= 12000) break;
                    sb.Append("- ").Append(a.FileName);
                    if (!string.IsNullOrWhiteSpace(a.TextContent))
                    {
                        var take = Math.Min(Math.Min(a.TextContent.Length, 4000), Math.Max(0, 12000 - sb.Length));
                        if (take > 0) sb.Append(":\n").Append(a.TextContent.AsSpan(0, take));
                    }
                    sb.Append('\n');
                }
                Interlocked.Exchange(ref _pendingChatAttachmentContext, sb.ToString().Trim());
            }
            else
            {
                Interlocked.Exchange(ref _pendingChatAttachmentContext, "");
            }

            await RunUserCommandAsync(userDisplay, keepMic: false);
            var latest = _activity.Count > beforeCount ? _activity[^1] : null;
            var summary = latest is not null
                ? latest.Summary
                : (_stateMachine.State == AgentState.Failed ? "Action failed." : "Action completed.");
            var kind = latest is not null && latest.State == AgentState.Failed ? "error" : "action";
            _chatHistory.AppendMessage(_activeChatId, "assistant", summary, kind);
        }
        catch (Exception ex)
        {
            _chatHistory.AppendMessage(_activeChatId, "assistant", $"Action error: {ex.Message}", "error");
        }
        finally
        {
            Interlocked.Exchange(ref _pendingChatAttachmentContext, "");
            EmitRaw(new { type = "chat_busy", busy = false });
            PushChatState();
        }
    }

    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private void EmitRaw(object payload) => EmitRawJson(JsonSerializer.Serialize(payload, CamelJson));
    private void EmitRawJson(string json) => PostToJs?.Invoke(json);

    private void StopCurrentQuiet()
    {
        var old = Interlocked.Exchange(ref _cts, null);
        try { old?.Cancel(); old?.Dispose(); } catch { }
    }

    private static readonly Regex TaskbarMentionRx = new(@"\b(taskbar|start)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FailureMsgRx = new(@"couldn'?t|can'?t|cannot|unable|not find|no longer|blocked", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SpeechDedupRx = new(@"[\p{P}\s]+", RegexOptions.Compiled);
    private static readonly Regex DupBlockRx = new(@"^(.{4,}?)(?:\s*\1)+$", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SentenceSplitRx = new(@"(?<=[.!?])(?:\s+|(?=[A-Z0-9""']))", RegexOptions.Compiled);

    private static bool MentionsTaskbar(string prompt) => TaskbarMentionRx.IsMatch(ClickTarget.NormalizeTaskbarWords(prompt));
    private static bool LooksLikeFailure(string msg) => FailureMsgRx.IsMatch(msg ?? "");
    private static string DescribeStep(ScreenStep st, bool redact) => ActionNames.Normalize(st.Action) switch
    {
        "type" => redact ? $"type ({(st.Text ?? "").Length} chars)" : $"type \"{(st.Text ?? "").Replace("\n", "\\n")}\"",
        "key" => $"key {st.Text}",
        "wait" => $"wait {st.Ms}ms",
        _ => string.IsNullOrWhiteSpace(st.Label) ? $"{st.Action} ({st.X},{st.Y})" : $"{st.Action} \"{st.Label}\""
    };
    private static bool IsDeleteTextCommand(string prompt)
    {
        var lower = prompt.ToLowerInvariant();
        return lower.Contains("clear text") || lower.Contains("delete text") || lower.Contains("delete all") ||
               lower.Contains("clear notepad") || lower.Contains("delete notepad") || lower.Contains("select all and delete");
    }

    private static string NormalizeSpeechDedup(string? v) =>
        SpeechDedupRx.Replace((v ?? string.Empty).ToLowerInvariant(), " ").Trim();

    public static string CollapseImmediateDuplicate(string? text)
    {
        var s = (text ?? string.Empty).Trim();
        if (s.Length < 6) return s;

        // 1. Repeated whole block (2x, 3x, or Nx: "Done! Done! Done!")
        var mDup = DupBlockRx.Match(s);
        if (mDup.Success) return mDup.Groups[1].Value.Trim();

        // 2. Adjacent/repeated identical or punctuation-equivalent sentences ("Task finished! Task finished.")
        var parts = SentenceSplitRx.Split(s)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();
        if (parts.Count >= 2)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var deduped = new List<string>(parts.Count);
            foreach (var p in parts)
            {
                var k = NormalizeSpeechDedup(p);
                if (k.Length == 0 || seen.Add(k))
                    deduped.Add(p);
            }
            if (deduped.Count < parts.Count)
                return string.Join(" ", deduped);
        }

        return s;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ConfigurableLlmClient.RequestSent -= OnRequestSent;
        StopCurrentQuiet();
        try { _ = StopLiveAsync(null); } catch { }
        _overlay.Dispose();
        _annotation.Dispose();
        _mic.Dispose();
        _audioPlayer.Dispose();
        _guard.Dispose();
        _mcp.Dispose();
        _vectorDb.Dispose();
        _llm.Dispose();
    }
}
