using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace NanoSky.Services;

public sealed record LiveConfig(
    string ApiKey,
    string Model,
    string SystemInstruction,
    object[]? Tools,
    bool PreferAudioOutput,
    string? ResumeHandle = null,
    string? BaseUrl = null,
    string? VoiceName = null);

/// <summary>Thrown when a live session can't start and trying other setup shapes won't help (bad key, quota, wrong model).</summary>
public sealed class LiveSessionException : Exception
{
    public bool Fatal { get; }
    public LiveSessionException(string message, bool fatal) : base(message) => Fatal = fatal;
}

/// <summary>
/// Gemini Live API client over raw WebSockets (BidiGenerateContent): streams mic audio (PCM16 16 kHz) and screen frames (JPEG) in,
/// receives text/audio, transcripts and function (tool) calls. The Live docs have changed shape several times, so session setup tries
/// a short list of compatible variants (text vs audio output, full vs minimal config) before giving up.
/// </summary>
public sealed class GeminiLiveClient : ILiveSession
{
    public const string DefaultUrl = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _pendingMedia;
    private int _closedRaised;
    private bool _turnSawModelText;
    private bool _turnSawTranscription;
    private volatile bool _suppressAfterFinish;

    public string? ResumeHandle { get; private set; }
    public string ActiveVariant { get; private set; } = "";
    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public bool AcceptsAudio => true;

    public event Action<string>? InputTranscript;
    public event Action<string>? OutputText;
    public event Action<byte[]>? AudioReceived;              // 24 kHz PCM16 mono
    public event Action<LiveToolCall>? ToolCallReceived;
    public event Action<IReadOnlyList<string>>? ToolCallsCancelled;
    public event Action? Interrupted;
    public event Action? TurnComplete;
    public event Action<bool>? VoiceActivity;                // true = user started speaking
    public event Action<string>? GoAway;
    public event Action<string>? ErrorOccurred;
    public event Action<string>? Closed;                     // reason

    // ------------------------------------------------------------------ connect

    public async Task ConnectAsync(LiveConfig cfg, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var (name, setup) in BuildVariants(cfg))
        {
            try
            {
                await ConnectOnceAsync(cfg, setup, ct);
                ActiveVariant = name;
                return;
            }
            catch (LiveSessionException ex) when (ex.Fatal) { await DropSocketAsync(); throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
                await DropSocketAsync();
            }
        }
        throw last ?? new LiveSessionException("Could not start the live session.", true);
    }

    private async Task ConnectOnceAsync(LiveConfig cfg, Dictionary<string, object?> setup, CancellationToken ct)
    {
        _ws = new ClientWebSocket();
        var url = $"{cfg.BaseUrl ?? DefaultUrl}?key={Uri.EscapeDataString(cfg.ApiKey)}";
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(15));
            await _ws.ConnectAsync(new Uri(url), connectCts.Token);
        }
        catch (WebSocketException ex)
        {
            var m = ex.Message;
            if (m.Contains("401") || m.Contains("403") || m.Contains("400"))
                throw new LiveSessionException("Gemini rejected the connection (check the API key, and that the Live API is available for it).", true);
            throw new LiveSessionException($"Can't reach the Gemini Live service: {m}", false);
        }

        await SendJsonAsync(new Dictionary<string, object?> { ["setup"] = setup }, ct);

        string? first;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(12));
            try { first = await ReceiveMessageAsync(wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LiveSessionException("Timed out waiting for the live session to start.", false); }
        }

        if (first is null)
            throw ClassifyClose(_ws.CloseStatusDescription ?? _ws.CloseStatus?.ToString() ?? "connection closed during setup");

        using (var doc = JsonDocument.Parse(first))
        {
            if (doc.RootElement.TryGetProperty("error", out var err))
                throw ClassifyClose(err.ToString());
            if (!doc.RootElement.TryGetProperty("setupComplete", out _))
                throw new LiveSessionException("Unexpected reply to session setup.", false);
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _closedRaised = 0;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    /// <summary>Quota/billing/key/model problems are fatal (retrying other shapes can't help); modality or unknown-field problems are not.</summary>
    private static LiveSessionException ClassifyClose(string reason)
    {
        var r = reason.ToLowerInvariant();
        if (r.Contains("modalit") || r.Contains("unknown name") || r.Contains("invalid json") || r.Contains("not supported for") && r.Contains("field"))
            return new LiveSessionException(reason, false);
        bool fatal = r.Contains("api key") || r.Contains("permission") || r.Contains("quota") || r.Contains("billing") || r.Contains("paid") ||
                     r.Contains("exhaust") || r.Contains("unauthent") || r.Contains("not found") || r.Contains("resource_exhausted");
        return new LiveSessionException(reason, fatal);
    }

    private static List<(string Name, Dictionary<string, object?> Setup)> BuildVariants(LiveConfig c)
    {
        Dictionary<string, object?> Make(string modality, bool full, bool includeVoice)
        {
            var gen = new Dictionary<string, object?> { ["responseModalities"] = new[] { modality } };
            if (modality == "AUDIO" && includeVoice && !string.IsNullOrWhiteSpace(c.VoiceName))
            {
                gen["speechConfig"] = new Dictionary<string, object?>
                {
                    ["voiceConfig"] = new Dictionary<string, object?>
                    {
                        ["prebuiltVoiceConfig"] = new Dictionary<string, object?>
                        {
                            ["voiceName"] = c.VoiceName.Trim()
                        }
                    }
                };
            }
            var setup = new Dictionary<string, object?>
            {
                ["model"] = c.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? c.Model : "models/" + c.Model,
                ["generationConfig"] = gen,
                ["systemInstruction"] = new Dictionary<string, object?> { ["parts"] = new[] { new { text = c.SystemInstruction } } },
                ["inputAudioTranscription"] = new Dictionary<string, object?>()
            };
            if (c.Tools is { Length: > 0 }) setup["tools"] = c.Tools;
            if (modality == "AUDIO") setup["outputAudioTranscription"] = new Dictionary<string, object?>();
            if (full)
            {
                setup["sessionResumption"] = string.IsNullOrEmpty(c.ResumeHandle)
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?> { ["handle"] = c.ResumeHandle };
                setup["contextWindowCompression"] = new Dictionary<string, object?> { ["slidingWindow"] = new Dictionary<string, object?>() };
            }
            return setup;
        }

        bool hasVoice = !string.IsNullOrWhiteSpace(c.VoiceName);
        if (c.PreferAudioOutput)
        {
            var variants = new List<(string, Dictionary<string, object?>)>
            {
                ("audio-full", Make("AUDIO", true, hasVoice)),
                ("audio-min", Make("AUDIO", false, hasVoice))
            };
            if (hasVoice) variants.Add(("audio-default-min", Make("AUDIO", false, false)));
            variants.Add(("text-full", Make("TEXT", true, false)));
            variants.Add(("text-min", Make("TEXT", false, false)));
            return variants;
        }

        return new()
        {
            ("text-full", Make("TEXT", true, false)),
            ("audio-full", Make("AUDIO", true, hasVoice)),
            ("text-min", Make("TEXT", false, false)),
            ("audio-min", Make("AUDIO", false, hasVoice))
        };
    }

    // ------------------------------------------------------------------ send

    public Task SendAudioAsync(byte[] pcm16k) =>
        SendMediaAsync(new { realtimeInput = new { audio = new { data = Convert.ToBase64String(pcm16k), mimeType = "audio/pcm;rate=16000" } } });

    public Task SendFrameAsync(byte[] jpeg) =>
        SendMediaAsync(new { realtimeInput = new { video = new { data = Convert.ToBase64String(jpeg), mimeType = "image/jpeg" } } });

    public Task SendTextAsync(string text, CancellationToken ct = default)
    {
        _suppressAfterFinish = false;
        return SendJsonAsync(new { realtimeInput = new { text } }, ct);
    }

    public Task SendToolResponseAsync(string id, string name, object response, CancellationToken ct = default)
    {
        if (string.Equals(name, "finish_task", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "stop", StringComparison.OrdinalIgnoreCase))
            _suppressAfterFinish = true;
        return SendJsonAsync(new { toolResponse = new { functionResponses = new[] { new { id, name, response } } } }, ct);
    }

    /// <summary>Audio/video are best-effort: if the network falls behind, drop instead of building a backlog.</summary>
    private async Task SendMediaAsync(object payload)
    {
        if (Interlocked.Increment(ref _pendingMedia) > 40) { Interlocked.Decrement(ref _pendingMedia); return; }
        try { await SendJsonAsync(payload, _cts?.Token ?? CancellationToken.None); }
        catch { /* connection issues surface through the receive loop */ }
        finally { Interlocked.Decrement(ref _pendingMedia); }
    }

    private async Task SendJsonAsync(object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws?.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally { _sendLock.Release(); }
    }

    // ------------------------------------------------------------------ receive

    private async Task<string?> ReceiveMessageAsync(CancellationToken ct)
    {
        var ws = _ws!;
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);   // text OR binary frames both carry JSON
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        string reason = "connection closed";
        try
        {
            while (!ct.IsCancellationRequested && _ws is { State: WebSocketState.Open })
            {
                var msg = await ReceiveMessageAsync(ct);
                if (msg is null)
                {
                    reason = string.IsNullOrWhiteSpace(_ws?.CloseStatusDescription) ? "server closed the session" : _ws!.CloseStatusDescription!;
                    break;
                }
                try { Dispatch(msg); }
                catch (Exception ex) { ErrorOccurred?.Invoke("Bad message from server: " + ex.Message); }
            }
        }
        catch (OperationCanceledException) { reason = "stopped"; }
        catch (Exception ex) { reason = ex.Message; }
        RaiseClosed(reason);
    }

    private void RaiseClosed(string reason)
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) == 0) Closed?.Invoke(reason);
    }

    private void Dispatch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("serverContent", out var sc))
        {
            if (sc.TryGetProperty("inputTranscription", out var it) && it.TryGetProperty("text", out var itt))
            {
                var heard = itt.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(heard)) _suppressAfterFinish = false;
                InputTranscript?.Invoke(heard);
            }
            if (!_suppressAfterFinish)
            {
                if (sc.TryGetProperty("modelTurn", out var mt) && mt.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True)
                            continue;
                        if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        {
                            _turnSawModelText = true;
                            if (!_turnSawTranscription) OutputText?.Invoke(t.GetString() ?? "");
                        }
                        if (part.TryGetProperty("inlineData", out var inline) &&
                            inline.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String &&
                            (!inline.TryGetProperty("mimeType", out var mime) || (mime.GetString() ?? "").StartsWith("audio", StringComparison.OrdinalIgnoreCase)))
                            AudioReceived?.Invoke(Convert.FromBase64String(d.GetString() ?? ""));
                    }
                }
                if (sc.TryGetProperty("outputTranscription", out var ot) && ot.TryGetProperty("text", out var ott))
                {
                    _turnSawTranscription = true;
                    if (!_turnSawModelText) OutputText?.Invoke(ott.GetString() ?? "");
                }
            }
            if (sc.TryGetProperty("interrupted", out var intr) && intr.ValueKind == JsonValueKind.True)
            {
                _turnSawModelText = false;
                _turnSawTranscription = false;
                Interrupted?.Invoke();
            }
            if (sc.TryGetProperty("turnComplete", out var tc) && tc.ValueKind == JsonValueKind.True)
            {
                _turnSawModelText = false;
                _turnSawTranscription = false;
                if (!_suppressAfterFinish) TurnComplete?.Invoke();
            }
        }

        if (root.TryGetProperty("toolCall", out var call) && call.TryGetProperty("functionCalls", out var fcs) && fcs.ValueKind == JsonValueKind.Array)
        {
            foreach (var fc in fcs.EnumerateArray())
            {
                var id = fc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var args = fc.TryGetProperty("args", out var aEl) ? aEl.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
                ToolCallReceived?.Invoke(new LiveToolCall(id, name, args));
            }
        }

        if (root.TryGetProperty("toolCallCancellation", out var cancel) && cancel.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
            ToolCallsCancelled?.Invoke(ids.EnumerateArray().Select(i => i.GetString() ?? "").Where(s => s.Length > 0).ToList());

        if (root.TryGetProperty("goAway", out var ga))
            GoAway?.Invoke(ga.TryGetProperty("timeLeft", out var tl) ? tl.ToString() : "");

        if (root.TryGetProperty("sessionResumptionUpdate", out var sr) &&
            sr.TryGetProperty("newHandle", out var nh) && nh.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(nh.GetString()) &&
            (!sr.TryGetProperty("resumable", out var rs) || rs.ValueKind == JsonValueKind.True))
            ResumeHandle = nh.GetString();

        if (root.TryGetProperty("voiceActivity", out var va) && va.TryGetProperty("type", out var vt))
            VoiceActivity?.Invoke(string.Equals(vt.GetString(), "ACTIVITY_START", StringComparison.OrdinalIgnoreCase));

        if (root.TryGetProperty("error", out var er)) ErrorOccurred?.Invoke(er.ToString());
    }

    // ------------------------------------------------------------------ close

    private async Task DropSocketAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _ws = null;
        await Task.CompletedTask;
    }

    public async Task CloseAsync()
    {
        try { _cts?.Cancel(); } catch { }
        var ws = _ws;
        if (ws is { State: WebSocketState.Open })
        {
            try
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", t.Token);
            }
            catch { }
        }
        RaiseClosed("stopped");
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        try { _ws?.Dispose(); } catch { }
        _ws = null;
    }
}
