using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Universal HTTP Streaming session supporting ALL 5 streaming LLM APIs:
/// - OpenAI-compatible SSE (/v1/chat/completions)
/// - OpenAI Responses SSE (/v1/responses)
/// - Anthropic Messages SSE (/v1/messages)
/// - Google Gemini Native REST SSE (:streamGenerateContent?alt=sse)
/// - Ollama Native NDJSON (/api/chat)
/// Stops immediately on finish_task so it NEVER loops after completing a task.
/// </summary>
public sealed class ChatStreamSession : ILiveSession
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
    { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class CallAcc { public string Id = ""; public string Name = ""; public readonly StringBuilder Args = new(); }

    private readonly LlmSettings _s;
    private readonly LlmProtocol _protocol;
    private readonly string _system;
    private readonly object[] _tools;
    private readonly Func<CancellationToken, Task<byte[]?>>? _frameProvider;
    private readonly Func<byte[], CancellationToken, Task<string>>? _transcribe;
    private readonly UtteranceDetector? _detector;

    private readonly List<Dictionary<string, object?>> _history = new();
    private readonly List<string> _pending = new();
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _waiters = new();
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _turnCts;
    private int _turnId, _callSeq, _closedRaised;
    private volatile bool _closed, _running;
    private bool _toolsUnsupported;

    public int MaxRequestsPerTurn { get; set; } = 20;
    public bool AllowJsonFallback { get; set; }
    public bool IsConnected => !_closed;
    public string? ResumeHandle => null;
    public string ActiveVariant => _protocol switch
    {
        LlmProtocol.Anthropic => "anthropic-stream",
        LlmProtocol.GeminiNative => "gemini-rest-stream",
        LlmProtocol.OpenAiResponses => "openai-responses-stream",
        LlmProtocol.OllamaNative => "ollama-native-stream",
        _ => _toolsUnsupported ? "chat-stream-json" : "chat-stream"
    };
    public bool AcceptsAudio => _transcribe is not null;

    public event Action<string>? InputTranscript;
    public event Action<string>? OutputText;
    public event Action<byte[]>? AudioReceived { add { } remove { } }
    public event Action<LiveToolCall>? ToolCallReceived;
    public event Action<IReadOnlyList<string>>? ToolCallsCancelled;
    public event Action? Interrupted;
    public event Action? TurnComplete;
    public event Action<bool>? VoiceActivity;
    public event Action<string>? GoAway { add { } remove { } }
    public event Action<string>? ErrorOccurred;
    public event Action<string>? Closed;

    public ChatStreamSession(LlmSettings settings, string systemInstruction, object[] tools,
        Func<CancellationToken, Task<byte[]?>>? frameProvider,
        Func<byte[], CancellationToken, Task<string>>? transcribe,
        double pauseSeconds = 0.8,
        IReadOnlyList<McpToolDefinition>? extraTools = null,
        bool includeVectorSearch = false)
    {
        _s = settings;
        _protocol = LlmPresets.ResolveProtocol(settings);
        _system = systemInstruction;
        _tools = _protocol switch
        {
            LlmProtocol.Anthropic => LiveTools.AnthropicTools(extraTools, includeVectorSearch),
            LlmProtocol.GeminiNative => LiveTools.Declarations(extraTools, includeVectorSearch),
            LlmProtocol.OpenAiResponses => LiveTools.OpenAiRealtimeTools(extraTools, includeVectorSearch),
            _ => tools
        };
        _frameProvider = frameProvider;
        _transcribe = transcribe;
        if (transcribe is not null)
        {
            _detector = new UtteranceDetector(pauseSeconds);
            _detector.SpeechStateChanged += v => VoiceActivity?.Invoke(v);
            _detector.UtteranceReady += pcm => _ = Task.Run(() => OnUtteranceAsync(pcm));
        }
    }

    public void SetVoiceSuppressed(bool suppressed) => _detector?.SetSuppressed(suppressed);

    // ------------------------------------------------------------------ input

    public Task SendAudioAsync(byte[] pcm16k)
    {
        if (!_closed) _detector?.Feed(pcm16k, pcm16k.Length);
        return Task.CompletedTask;
    }

    public Task SendFrameAsync(byte[] jpeg) => Task.CompletedTask;

    public Task SendTextAsync(string text, CancellationToken ct = default)
    {
        if (_closed || string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        lock (_lock) _pending.Add(text.Trim());
        StartTurn();
        return Task.CompletedTask;
    }

    public Task SendToolResponseAsync(string id, string name, object response, CancellationToken ct = default)
    {
        if (_waiters.TryGetValue(id, out var tcs)) tcs.TrySetResult(JsonSerializer.Serialize(response));
        return Task.CompletedTask;
    }

    private async Task OnUtteranceAsync(byte[] pcm)
    {
        try
        {
            var text = TranscriptFilter.Clean(await _transcribe!(UtteranceDetector.ToWav(pcm), _life.Token));
            if (text.Length == 0) return;
            InputTranscript?.Invoke(text);
            await SendTextAsync(text);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorOccurred?.Invoke("Speech-to-text: " + ex.Message); }
    }

    // ------------------------------------------------------------------ turns

    private void StartTurn()
    {
        int id;
        CancellationTokenSource cts;
        bool wasRunning;
        lock (_lock)
        {
            id = ++_turnId;
            wasRunning = _running;
            var old = _turnCts;
            cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            _turnCts = cts;
            try { old?.Cancel(); } catch { }
        }

        var waiting = _waiters.Keys.ToList();
        if (waiting.Count > 0) ToolCallsCancelled?.Invoke(waiting);
        if (wasRunning) Interrupted?.Invoke();
        _ = Task.Run(() => RunTurnAsync(id, cts.Token));
    }

    private async Task RunTurnAsync(int id, CancellationToken ct)
    {
        try { await _turnLock.WaitAsync(ct); }
        catch (OperationCanceledException) { return; }

        try
        {
            if (id != Volatile.Read(ref _turnId)) return;
            _running = true;

            var turnEmitted = new StringBuilder();
            for (int request = 0; request < MaxRequestsPerTurn; request++)
            {
                ct.ThrowIfCancellationRequested();
                await AppendPendingUserAsync(ct);
                if (!HasAnyUserMessage()) return;

                var (content, calls) = await StreamOnceAsync(ct);
                if (!string.IsNullOrEmpty(content)) turnEmitted.Append(content);

                if (calls.Count == 0)
                {
                    if (!string.IsNullOrEmpty(content))
                        AppendAssistantText(content);
                    TrimOldHistory();
                    TurnComplete?.Invoke();
                    return;
                }

                bool finishedTask = calls.Any(c =>
                    string.Equals(c.Name, "finish_task", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Name, "stop", StringComparison.OrdinalIgnoreCase));

                if (!await RunToolCallsAsync(content, calls, ct)) return;

                if (finishedTask)
                {
                    var summary = TryExtractFinishSummary(calls);
                    var prev = turnEmitted.ToString();
                    static string Norm(string s) => System.Text.RegularExpressions.Regex.Replace(s.ToLowerInvariant(), @"[\p{P}\s]+", " ").Trim();
                    var normSum = Norm(summary ?? "");
                    if (!string.IsNullOrWhiteSpace(summary) &&
                        string.IsNullOrWhiteSpace(content) &&
                        normSum.Length > 0 &&
                        !Norm(prev).Contains(normSum, StringComparison.Ordinal))
                    {
                        OutputText?.Invoke(summary);
                    }
                    TrimOldHistory();
                    TurnComplete?.Invoke();
                    return;
                }

                await AppendScreenFollowUpAsync(ct);
            }

            OutputText?.Invoke($"\n(stopped after {MaxRequestsPerTurn} steps)");
            TrimOldHistory();
            TurnComplete?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(ex.Message);
            TurnComplete?.Invoke();
        }
        finally
        {
            _running = false;
            _turnLock.Release();
        }
    }

    private bool HasAnyUserMessage() => _history.Any(m => (string?)m.GetValueOrDefault("role") == "user");

    private void AppendAssistantText(string content)
    {
        if (_protocol == LlmProtocol.GeminiNative)
            _history.Add(new() { ["role"] = "model", ["parts"] = new List<Dictionary<string, object?>> { new() { ["text"] = content } } });
        else if (_protocol == LlmProtocol.OpenAiResponses)
            _history.Add(new() { ["role"] = "assistant", ["content"] = new List<Dictionary<string, object?>> { new() { ["type"] = "output_text", ["text"] = content } } });
        else
            _history.Add(new() { ["role"] = "assistant", ["content"] = content });
    }

    private static string? TryExtractFinishSummary(List<(string Id, string Name, string Args)> calls)
    {
        var fin = calls.FirstOrDefault(c => string.Equals(c.Name, "finish_task", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(fin.Args)) return null;
        try
        {
            using var doc = JsonDocument.Parse(fin.Args);
            if (doc.RootElement.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String)
                return s.GetString();
        }
        catch { }
        return null;
    }

    private async Task AppendPendingUserAsync(CancellationToken ct)
    {
        string text;
        lock (_lock)
        {
            if (_pending.Count == 0) return;
            text = string.Join("\n", _pending);
            _pending.Clear();
        }
        await AddUserMessageAsync(text, ct);
    }

    private async Task AppendScreenFollowUpAsync(CancellationToken ct) =>
        await AddUserMessageAsync("Screen after your actions. Continue with the NEXT step, or call finish_task if the request is complete.", ct);

    private async Task AddUserMessageAsync(string text, CancellationToken ct)
    {
        byte[]? frame = null;
        if (_frameProvider is not null)
        {
            try { frame = await _frameProvider(ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        StripOldImages();

        switch (_protocol)
        {
            case LlmProtocol.GeminiNative:
            {
                var parts = new List<Dictionary<string, object?>> { new() { ["text"] = text } };
                if (frame is not null)
                    parts.Add(new() { ["inline_data"] = new Dictionary<string, object?> { ["mime_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(frame) } });
                _history.Add(new() { ["role"] = "user", ["parts"] = parts });
                return;
            }
            case LlmProtocol.OpenAiResponses:
            {
                var parts = new List<Dictionary<string, object?>> { new() { ["type"] = "input_text", ["text"] = text } };
                if (frame is not null)
                    parts.Add(new() { ["type"] = "input_image", ["image_url"] = "data:image/jpeg;base64," + Convert.ToBase64String(frame) });
                _history.Add(new() { ["role"] = "user", ["content"] = parts });
                return;
            }
            case LlmProtocol.OllamaNative:
            {
                var msg = new Dictionary<string, object?> { ["role"] = "user", ["content"] = text };
                if (frame is not null) msg["images"] = new[] { Convert.ToBase64String(frame) };
                _history.Add(msg);
                return;
            }
            case LlmProtocol.Anthropic:
            {
                if (frame is null) { _history.Add(new() { ["role"] = "user", ["content"] = text }); return; }
                _history.Add(new()
                {
                    ["role"] = "user",
                    ["content"] = new List<Dictionary<string, object?>>
                    {
                        new()
                        {
                            ["type"] = "image",
                            ["source"] = new Dictionary<string, object?>
                            {
                                ["type"] = "base64",
                                ["media_type"] = "image/jpeg",
                                ["data"] = Convert.ToBase64String(frame)
                            }
                        },
                        new() { ["type"] = "text", ["text"] = text }
                    }
                });
                return;
            }
            default:
            {
                if (frame is null) { _history.Add(new() { ["role"] = "user", ["content"] = text }); return; }
                _history.Add(new()
                {
                    ["role"] = "user",
                    ["content"] = new List<Dictionary<string, object?>>
                    {
                        new() { ["type"] = "text", ["text"] = text },
                        new() { ["type"] = "image_url", ["image_url"] = new Dictionary<string, object?> { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(frame) } }
                    }
                });
                return;
            }
        }
    }

    private void StripOldImages()
    {
        foreach (var m in _history)
        {
            if (m.ContainsKey("images")) m.Remove("images");
            if (m.TryGetValue("parts", out var pObj) && pObj is List<Dictionary<string, object?>> gParts)
            {
                gParts.RemoveAll(p => p.ContainsKey("inline_data"));
            }
            if (m.TryGetValue("content", out var c) && c is List<Dictionary<string, object?>> parts)
            {
                if (parts.Any(p => (string?)p.GetValueOrDefault("type") is "image_url" or "image"))
                {
                    var t = parts.FirstOrDefault(p => (string?)p.GetValueOrDefault("type") == "text")?["text"] as string ?? "";
                    m["content"] = t + " [earlier screenshot omitted]";
                }
                else if (parts.Any(p => (string?)p.GetValueOrDefault("type") == "input_image"))
                {
                    parts.RemoveAll(p => (string?)p.GetValueOrDefault("type") == "input_image");
                }
            }
        }
    }

    private void TrimOldHistory(int maxMessages = 24)
    {
        if (_history.Count <= maxMessages) return;
        // Start trimming near Count - maxMessages, advancing to a clean plain "user" message so tool_use/tool_result pairs never break.
        int cut = _history.Count - maxMessages;
        for (int i = cut; i < _history.Count; i++)
        {
            var m = _history[i];
            if ((string?)m.GetValueOrDefault("role") == "user" && !IsToolResultMessage(m))
            {
                _history.RemoveRange(0, i);
                return;
            }
        }
    }

    private static bool IsToolResultMessage(Dictionary<string, object?> msg)
    {
        if (msg.TryGetValue("parts", out var pObj) && pObj is List<Dictionary<string, object?>> gp && gp.Any(p => p.ContainsKey("functionResponse")))
            return true;
        if (msg.TryGetValue("content", out var cObj) && cObj is List<Dictionary<string, object?>> cp && cp.Any(p => (string?)p.GetValueOrDefault("type") == "tool_result"))
            return true;
        return false;
    }

    private async Task<bool> RunToolCallsAsync(string content, List<(string Id, string Name, string Args)> raw, CancellationToken ct)
    {
        var calls = raw.Select(c => (Id: string.IsNullOrEmpty(c.Id) ? $"call_{Interlocked.Increment(ref _callSeq)}" : c.Id, c.Name, Args: string.IsNullOrWhiteSpace(c.Args) ? "{}" : c.Args)).ToList();

        var waits = new List<(string Id, TaskCompletionSource<string> Tcs)>();
        foreach (var c in calls)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters[c.Id] = tcs;
            waits.Add((c.Id, tcs));
        }

        foreach (var c in calls)
        {
            JsonElement args;
            try { args = JsonDocument.Parse(c.Args).RootElement.Clone(); }
            catch (JsonException)
            {
                _waiters[c.Id].TrySetResult("{\"ok\":false,\"error\":\"Your arguments were not valid JSON. Call the tool again with valid JSON.\"}");
                continue;
            }
            ToolCallReceived?.Invoke(new LiveToolCall(c.Id, c.Name, args));
        }

        string[] results;
        bool cancelled = false;
        try { results = await Task.WhenAll(waits.Select(w => w.Tcs.Task)).WaitAsync(ct); }
        catch (OperationCanceledException)
        {
            cancelled = true;
            results = waits.Select(w => w.Tcs.Task.IsCompletedSuccessfully ? w.Tcs.Task.Result : "{\"ok\":false,\"error\":\"cancelled because the user sent a new message\"}").ToArray();
        }
        foreach (var w in waits) _waiters.TryRemove(w.Id, out _);

        switch (_protocol)
        {
            case LlmProtocol.Anthropic:
            {
                var assistantBlocks = new List<Dictionary<string, object?>>();
                if (!string.IsNullOrEmpty(content))
                    assistantBlocks.Add(new() { ["type"] = "text", ["text"] = content });
                foreach (var c in calls)
                {
                    object inputObj;
                    try { inputObj = JsonSerializer.Deserialize<object>(c.Args) ?? new Dictionary<string, object>(); }
                    catch { inputObj = new Dictionary<string, object>(); }
                    assistantBlocks.Add(new() { ["type"] = "tool_use", ["id"] = c.Id, ["name"] = c.Name, ["input"] = inputObj });
                }
                _history.Add(new() { ["role"] = "assistant", ["content"] = assistantBlocks });

                var resultBlocks = new List<Dictionary<string, object?>>();
                for (int i = 0; i < calls.Count; i++)
                    resultBlocks.Add(new() { ["type"] = "tool_result", ["tool_use_id"] = calls[i].Id, ["content"] = results[i] });
                _history.Add(new() { ["role"] = "user", ["content"] = resultBlocks });
                break;
            }
            case LlmProtocol.GeminiNative:
            {
                var modelParts = new List<Dictionary<string, object?>>();
                if (!string.IsNullOrEmpty(content)) modelParts.Add(new() { ["text"] = content });
                foreach (var c in calls)
                {
                    object argObj;
                    try { argObj = JsonSerializer.Deserialize<object>(c.Args) ?? new Dictionary<string, object>(); }
                    catch { argObj = new Dictionary<string, object>(); }
                    modelParts.Add(new() { ["functionCall"] = new Dictionary<string, object?> { ["name"] = c.Name, ["args"] = argObj } });
                }
                _history.Add(new() { ["role"] = "model", ["parts"] = modelParts });

                var respParts = new List<Dictionary<string, object?>>();
                for (int i = 0; i < calls.Count; i++)
                {
                    object resObj;
                    try { resObj = JsonSerializer.Deserialize<object>(results[i]) ?? new Dictionary<string, object> { ["result"] = results[i] }; }
                    catch { resObj = new Dictionary<string, object> { ["result"] = results[i] }; }
                    respParts.Add(new() { ["functionResponse"] = new Dictionary<string, object?> { ["name"] = calls[i].Name, ["response"] = resObj } });
                }
                _history.Add(new() { ["role"] = "user", ["parts"] = respParts });
                break;
            }
            case LlmProtocol.OpenAiResponses:
            {
                foreach (var c in calls)
                    _history.Add(new() { ["type"] = "function_call", ["call_id"] = c.Id, ["name"] = c.Name, ["arguments"] = c.Args });
                for (int i = 0; i < calls.Count; i++)
                    _history.Add(new() { ["type"] = "function_call_output", ["call_id"] = calls[i].Id, ["output"] = results[i] });
                break;
            }
            default:
            {
                if (_toolsUnsupported)
                {
                    _history.Add(new() { ["role"] = "assistant", ["content"] = content });
                    var summary = string.Join("\n", calls.Select((c, i) => $"Tool {c.Name} result: {results[i]}"));
                    _history.Add(new() { ["role"] = "user", ["content"] = summary });
                }
                else
                {
                    var assistant = new Dictionary<string, object?>
                    {
                        ["role"] = "assistant",
                        ["content"] = string.IsNullOrEmpty(content) ? null : content,
                        ["tool_calls"] = calls.Select(c => new Dictionary<string, object?>
                        {
                            ["id"] = c.Id,
                            ["type"] = "function",
                            ["function"] = new Dictionary<string, object?> { ["name"] = c.Name, ["arguments"] = c.Args }
                        }).ToList()
                    };
                    _history.Add(assistant);
                    for (int i = 0; i < calls.Count; i++)
                        _history.Add(new() { ["role"] = "tool", ["tool_call_id"] = calls[i].Id, ["content"] = results[i] });
                }
                break;
            }
        }

        return !cancelled;
    }

    // ------------------------------------------------------------------ streamed requests by protocol

    private IEnumerable<Dictionary<string, object?>> TrimmedHistory()
    {
        int start = Math.Max(0, _history.Count - 30);
        while (start < _history.Count && (string?)_history[start].GetValueOrDefault("role") != "user") start++;
        return start >= _history.Count ? _history : _history.Skip(start);
    }

    private Task<(string Content, List<(string Id, string Name, string Args)> Calls)> StreamOnceAsync(CancellationToken ct) => _protocol switch
    {
        LlmProtocol.Anthropic => StreamAnthropicAsync(ct),
        LlmProtocol.GeminiNative => StreamGeminiNativeAsync(ct),
        LlmProtocol.OpenAiResponses => StreamOpenAiResponsesAsync(ct),
        LlmProtocol.OllamaNative => StreamOllamaNativeAsync(ct),
        _ => StreamOpenAiCompatAsync(ct)
    };

    private async Task<(string Content, List<(string Id, string Name, string Args)> Calls)> StreamOpenAiCompatAsync(CancellationToken ct)
    {
        var endpoint = ConfigurableLlmClient.NormalizeEndpoint(_s.EndpointUrl);
        var messages = new List<object?> { new Dictionary<string, object?> { ["role"] = "system", ["content"] = _system } };
        messages.AddRange(TrimmedHistory());

        var body = new Dictionary<string, object?>
        {
            ["model"] = _s.Model,
            ["stream"] = true,
            ["temperature"] = 0.2,
            ["max_tokens"] = 1200,
            ["messages"] = messages
        };
        if (!_toolsUnsupported) body["tools"] = _tools;
        if (LlmPresets.IsGemini(endpoint) && _s.Model.Contains("2.5", StringComparison.Ordinal))
            body["reasoning_effort"] = _s.Speed == SteeringSpeed.Fastest ? "none" : "low";
        var json = JsonSerializer.Serialize(body);

        for (int attempt = 0; ; attempt++)
        {
            await ConfigurableLlmClient.GateAsync(endpoint, ct);
            ConfigurableLlmClient.NotifyRequestSent();

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            ConfigurableLlmClient.ApplyAuthHeaders(req, endpoint, _s.ApiKey, LlmProtocol.OpenAiCompatible);

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (code is 429 or 500 or 502 or 503 or 504 && attempt < 2)
                {
                    await Task.Delay(ConfigurableLlmClient.RetryDelay, ct);
                    continue;
                }
                if (code == 400 && text.Contains("tool", StringComparison.OrdinalIgnoreCase))
                {
                    if (AllowJsonFallback && !_toolsUnsupported)
                    {
                        _toolsUnsupported = true;
                        body.Remove("tools");
                        json = JsonSerializer.Serialize(body);
                        continue;
                    }
                    throw new HttpRequestException($"{_s.Model} doesn't support tool calling here. Pick another model (or use Chat mode, which works with any model). {text[..Math.Min(text.Length, 120)]}");
                }
                throw new HttpRequestException(ConfigurableLlmClient.FriendlyHttpError(code, text, $"{_s.Model} @ {endpoint}"));
            }

            return await ReadOpenAiStreamAsync(resp, ct);
        }
    }

    private async Task<(string Content, List<(string Id, string Name, string Args)> Calls)> StreamGeminiNativeAsync(CancellationToken ct)
    {
        var url = ConfigurableLlmClient.BuildGeminiNativeUrl(_s.EndpointUrl, _s.Model, stream: true);
        var body = new Dictionary<string, object?>
        {
            ["systemInstruction"] = new { parts = new[] { new { text = _system } } },
            ["contents"] = TrimmedHistory().ToList(),
            ["tools"] = _tools,
            ["generationConfig"] = new Dictionary<string, object?> { ["temperature"] = 0.2, ["maxOutputTokens"] = 1400 }
        };
        var json = JsonSerializer.Serialize(body);

        for (int attempt = 0; ; attempt++)
        {
            await ConfigurableLlmClient.GateAsync(url, ct);
            ConfigurableLlmClient.NotifyRequestSent();

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            ConfigurableLlmClient.ApplyAuthHeaders(req, url, _s.ApiKey, LlmProtocol.GeminiNative);

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (code is 429 or 500 or 502 or 503 or 504 && attempt < 2)
                {
                    await Task.Delay(ConfigurableLlmClient.RetryDelay, ct);
                    continue;
                }
                throw new HttpRequestException(ConfigurableLlmClient.FriendlyHttpError(code, text, $"Gemini Stream @ {url}"));
            }

            return await ReadGeminiStreamAsync(resp, ct);
        }
    }

    private async Task<(string Content, List<(string Id, string Name, string Args)> Calls)> StreamOpenAiResponsesAsync(CancellationToken ct)
    {
        var endpoint = ConfigurableLlmClient.NormalizeEndpoint(_s.EndpointUrl);
        var body = new Dictionary<string, object?>
        {
            ["model"] = _s.Model,
            ["stream"] = true,
            ["temperature"] = 0.2,
            ["max_output_tokens"] = 1400,
            ["instructions"] = _system,
            ["input"] = TrimmedHistory().ToList(),
            ["tools"] = _tools
        };
        var json = JsonSerializer.Serialize(body);

        for (int attempt = 0; ; attempt++)
        {
            await ConfigurableLlmClient.GateAsync(endpoint, ct);
            ConfigurableLlmClient.NotifyRequestSent();

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            ConfigurableLlmClient.ApplyAuthHeaders(req, endpoint, _s.ApiKey, LlmProtocol.OpenAiResponses);

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (code is 429 or 500 or 502 or 503 or 504 && attempt < 2)
                {
                    await Task.Delay(ConfigurableLlmClient.RetryDelay, ct);
                    continue;
                }
                throw new HttpRequestException(ConfigurableLlmClient.FriendlyHttpError(code, text, $"{_s.Model} @ {endpoint}"));
            }

            return await ReadOpenAiResponsesStreamAsync(resp, ct);
        }
    }

    private async Task<(string Content, List<(string Id, string Name, string Args)> Calls)> StreamOllamaNativeAsync(CancellationToken ct)
    {
        var endpoint = ConfigurableLlmClient.NormalizeEndpoint(_s.EndpointUrl);
        var messages = new List<object?> { new Dictionary<string, object?> { ["role"] = "system", ["content"] = _system } };
        messages.AddRange(TrimmedHistory());

        var body = new Dictionary<string, object?>
        {
            ["model"] = _s.Model,
            ["stream"] = true,
            ["messages"] = messages
        };
        if (!_toolsUnsupported) body["tools"] = _tools;
        var json = JsonSerializer.Serialize(body);

        for (int attempt = 0; ; attempt++)
        {
            await ConfigurableLlmClient.GateAsync(endpoint, ct);
            ConfigurableLlmClient.NotifyRequestSent();

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            ConfigurableLlmClient.ApplyAuthHeaders(req, endpoint, _s.ApiKey, LlmProtocol.OllamaNative);

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (code == 400 && text.Contains("tool", StringComparison.OrdinalIgnoreCase) && AllowJsonFallback && !_toolsUnsupported)
                {
                    _toolsUnsupported = true;
                    body.Remove("tools");
                    json = JsonSerializer.Serialize(body);
                    continue;
                }
                throw new HttpRequestException(ConfigurableLlmClient.FriendlyHttpError(code, text, $"{_s.Model} @ {endpoint}"));
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            var content = new StringBuilder();
            var calls = new List<(string Id, string Name, string Args)>();
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("message", out var msg))
                    {
                        if (msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                        {
                            var piece = c.GetString();
                            if (!string.IsNullOrEmpty(piece)) { content.Append(piece); OutputText?.Invoke(piece); }
                        }
                        if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tc in tcs.EnumerateArray())
                            {
                                if (tc.TryGetProperty("function", out var fn) && fn.TryGetProperty("name", out var nEl))
                                {
                                    var name = nEl.GetString() ?? "";
                                    var args = fn.TryGetProperty("arguments", out var aEl) ? aEl.GetRawText() : "{}";
                                    if (name.Length > 0) calls.Add(($"call_{Interlocked.Increment(ref _callSeq)}", name, args));
                                }
                            }
                        }
                    }
                }
                catch (JsonException) { }
            }
            return (content.ToString(), calls);
        }
    }

    private async Task<(string Content, List<(string Id, string Name, string Args)> Calls)> StreamAnthropicAsync(CancellationToken ct)
    {
        var endpoint = ConfigurableLlmClient.NormalizeEndpoint(_s.EndpointUrl);
        var body = new Dictionary<string, object?>
        {
            ["model"] = _s.Model,
            ["stream"] = true,
            ["max_tokens"] = 1400,
            ["temperature"] = 0.2,
            ["system"] = _system,
            ["messages"] = TrimmedHistory().ToList(),
            ["tools"] = _tools
        };
        var json = JsonSerializer.Serialize(body);

        for (int attempt = 0; ; attempt++)
        {
            await ConfigurableLlmClient.GateAsync(endpoint, ct);
            ConfigurableLlmClient.NotifyRequestSent();

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            ConfigurableLlmClient.ApplyAuthHeaders(req, endpoint, _s.ApiKey, LlmProtocol.Anthropic);

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (code is 429 or 500 or 502 or 503 or 504 or 529 && attempt < 2)
                {
                    await Task.Delay(ConfigurableLlmClient.RetryDelay, ct);
                    continue;
                }
                throw new HttpRequestException(ConfigurableLlmClient.FriendlyHttpError(code, text, $"{_s.Model} @ {endpoint}"));
            }

            return await ReadAnthropicStreamAsync(resp, ct);
        }
    }

    // ------------------------------------------------------------------ SSE stream readers

    private async Task<(string, List<(string, string, string)>)> ReadOpenAiStreamAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var content = new StringBuilder();
        var calls = new SortedDictionary<int, CallAcc>();
        string? line;

        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0) continue;
            if (payload == "[DONE]") break;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(payload); } catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var err)) throw new HttpRequestException(err.ToString());
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) continue;
                if (!choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) continue;

                if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var t = c.GetString();
                    if (!string.IsNullOrEmpty(t)) { content.Append(t); OutputText?.Invoke(t); }
                }

                if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        string? name = tc.TryGetProperty("function", out var fn) && fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                        int index = tc.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number
                            ? ix.GetInt32()
                            : !string.IsNullOrEmpty(name) || calls.Count == 0 ? calls.Count : calls.Keys.Max();
                        if (!calls.TryGetValue(index, out var acc)) calls[index] = acc = new CallAcc();
                        if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(idEl.GetString())) acc.Id = idEl.GetString()!;
                        if (!string.IsNullOrEmpty(name)) acc.Name = name!;
                        if (fn.ValueKind == JsonValueKind.Object && fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String) acc.Args.Append(a.GetString());
                    }
                }
            }
        }

        return (content.ToString(), calls.Values.Where(c => c.Name.Length > 0).Select(c => (c.Id, c.Name, c.Args.ToString())).ToList());
    }

    private async Task<(string, List<(string, string, string)>)> ReadGeminiStreamAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var content = new StringBuilder();
        var calls = new List<(string Id, string Name, string Args)>();

        void ParseChunk(string json)
        {
            using var doc = JsonDocument.Parse(json);
            void Collect(JsonElement el)
            {
                if (!el.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0) return;
                if (!cands[0].TryGetProperty("content", out var cont) || !cont.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return;
                foreach (var p in parts.EnumerateArray())
                {
                    if (p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    {
                        var piece = t.GetString();
                        if (!string.IsNullOrEmpty(piece)) { content.Append(piece); OutputText?.Invoke(piece); }
                    }
                    if (p.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
                    {
                        var name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var args = fc.TryGetProperty("args", out var aEl) ? aEl.GetRawText() : "{}";
                        if (name.Length > 0) calls.Add(($"call_{Interlocked.Increment(ref _callSeq)}", name, args));
                    }
                }
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) Collect(item);
            else Collect(doc.RootElement);
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var whole = await reader.ReadToEndAsync(ct);
            try { ParseChunk(whole); } catch (JsonException) { }
            return (content.ToString(), calls);
        }

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]") continue;
            try { ParseChunk(payload); } catch (JsonException) { }
        }
        return (content.ToString(), calls);
    }

    private async Task<(string, List<(string, string, string)>)> ReadOpenAiResponsesStreamAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var content = new StringBuilder();
        var calls = new List<(string Id, string Name, string Args)>();
        var callNamesByItem = new Dictionary<string, (string CallId, string Name)>();
        string? line;

        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]") continue;
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var tp)) continue;
                var type = tp.GetString();

                if (type == "response.output_text.delta" && root.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String)
                {
                    var piece = d.GetString();
                    if (!string.IsNullOrEmpty(piece)) { content.Append(piece); OutputText?.Invoke(piece); }
                }
                else if (type == "response.output_item.added" && root.TryGetProperty("item", out var item) &&
                         item.TryGetProperty("type", out var it) && it.GetString() == "function_call")
                {
                    var itemId = item.TryGetProperty("id", out var iid) ? iid.GetString() ?? "" : "";
                    var callId = item.TryGetProperty("call_id", out var cid) ? cid.GetString() ?? "" : itemId;
                    var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (itemId.Length > 0) callNamesByItem[itemId] = (callId, name);
                }
                else if (type == "response.function_call_arguments.done")
                {
                    var itemId = root.TryGetProperty("item_id", out var iid) ? iid.GetString() ?? "" : "";
                    var callId = root.TryGetProperty("call_id", out var cid) ? cid.GetString() ?? "" : "";
                    var name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var args = root.TryGetProperty("arguments", out var aEl) ? aEl.GetString() ?? "{}" : "{}";
                    if (string.IsNullOrEmpty(name) && callNamesByItem.TryGetValue(itemId, out var meta))
                    {
                        name = meta.Name;
                        if (string.IsNullOrEmpty(callId)) callId = meta.CallId;
                    }
                    if (name.Length > 0) calls.Add((callId, name, args));
                }
            }
            catch (JsonException) { }
        }
        return (content.ToString(), calls);
    }

    private async Task<(string, List<(string, string, string)>)> ReadAnthropicStreamAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var content = new StringBuilder();
        var calls = new SortedDictionary<int, CallAcc>();
        string? line;

        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(payload); } catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var tp)) continue;
                var type = tp.GetString();

                if (type == "error") throw new HttpRequestException(root.ToString());
                if (type == "content_block_start" && root.TryGetProperty("content_block", out var cb) &&
                    cb.TryGetProperty("type", out var cbt) && cbt.GetString() == "tool_use")
                {
                    int idx = root.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : calls.Count;
                    var acc = new CallAcc
                    {
                        Id = cb.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
                        Name = cb.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : ""
                    };
                    calls[idx] = acc;
                }
                else if (type == "content_block_delta" && root.TryGetProperty("delta", out var delta))
                {
                    var dt = delta.TryGetProperty("type", out var dtp) ? dtp.GetString() : "";
                    if (dt == "text_delta" && delta.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    {
                        var piece = txt.GetString();
                        if (!string.IsNullOrEmpty(piece)) { content.Append(piece); OutputText?.Invoke(piece); }
                    }
                    else if (dt == "input_json_delta" && delta.TryGetProperty("partial_json", out var pj) && pj.ValueKind == JsonValueKind.String)
                    {
                        int idx = root.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : (calls.Count > 0 ? calls.Keys.Max() : 0);
                        if (calls.TryGetValue(idx, out var acc)) acc.Args.Append(pj.GetString());
                    }
                }
            }
        }

        return (content.ToString(), calls.Values.Where(c => c.Name.Length > 0).Select(c => (c.Id, c.Name, c.Args.ToString())).ToList());
    }

    // ------------------------------------------------------------------ close

    public async Task CloseAsync()
    {
        _closed = true;
        try { _life.Cancel(); } catch { }
        foreach (var w in _waiters.Values) w.TrySetResult("{\"ok\":false,\"error\":\"session closed\"}");
        if (Interlocked.Exchange(ref _closedRaised, 1) == 0) Closed?.Invoke("stopped");
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
