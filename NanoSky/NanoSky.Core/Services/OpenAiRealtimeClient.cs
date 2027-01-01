using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace NanoSky.Services;

public sealed record OpenAiRealtimeConfig(
    string ApiKey,
    string Model,
    string SystemInstruction,
    object[]? Tools,
    bool PreferAudioOutput,
    string Voice = "shimmer",
    string? BaseUrl = null,
    string Language = "en");

/// <summary>
/// OpenAI Realtime WebSocket API client implementing ILiveSession for duplex streaming voice + tool calls.
/// </summary>
public sealed class OpenAiRealtimeClient : ILiveSession
{
    public const string DefaultUrl = "wss://api.openai.com/v1/realtime";

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _pendingMedia;
    private int _closedRaised;
    private bool _sawTextDelta;
    private bool _sawAudioTranscript;
    private volatile bool _suppressAfterFinish;

    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public string? ResumeHandle => null;
    public string ActiveVariant => "openai-realtime";
    public bool AcceptsAudio => true;

    public event Action<string>? InputTranscript;
    public event Action<string>? OutputText;
    public event Action<byte[]>? AudioReceived;
    public event Action<LiveToolCall>? ToolCallReceived;
    public event Action<IReadOnlyList<string>>? ToolCallsCancelled { add { } remove { } }
    public event Action? Interrupted;
    public event Action? TurnComplete;
    public event Action<bool>? VoiceActivity;
    public event Action<string>? GoAway { add { } remove { } }
    public event Action<string>? ErrorOccurred;
    public event Action<string>? Closed;

    public async Task ConnectAsync(OpenAiRealtimeConfig cfg, CancellationToken ct)
    {
        _ws = new ClientWebSocket();
        _ws.Options.SetRequestHeader("Authorization", "Bearer " + cfg.ApiKey);
        _ws.Options.SetRequestHeader("OpenAI-Beta", "realtime=v1");

        var baseUrl = string.IsNullOrWhiteSpace(cfg.BaseUrl) ? DefaultUrl : cfg.BaseUrl;
        var sep = baseUrl.Contains('?') ? "&" : "?";
        var url = $"{baseUrl}{sep}model={Uri.EscapeDataString(cfg.Model)}";

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));
        await _ws.ConnectAsync(new Uri(url), connectCts.Token);

        var session = new Dictionary<string, object?>
        {
            ["modalities"] = cfg.PreferAudioOutput ? new[] { "text", "audio" } : new[] { "text" },
            ["instructions"] = cfg.SystemInstruction,
            ["input_audio_format"] = "pcm16",
            ["output_audio_format"] = "pcm16",
            ["input_audio_transcription"] = new { model = "whisper-1", language = string.IsNullOrWhiteSpace(cfg.Language) ? "en" : cfg.Language },
            ["voice"] = cfg.Voice
        };
        if (cfg.Tools is { Length: > 0 }) session["tools"] = cfg.Tools;

        await SendJsonAsync(new { type = "session.update", session }, ct);

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _closedRaised = 0;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    public Task SendAudioAsync(byte[] pcm16k)
    {
        // Resample 16 kHz -> 24 kHz linearly isn't required for mock/basic; send PCM16 base64 chunk.
        if (Interlocked.Increment(ref _pendingMedia) > 40) { Interlocked.Decrement(ref _pendingMedia); return Task.CompletedTask; }
        return SendMediaInternalAsync(new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(pcm16k) });
    }

    public Task SendFrameAsync(byte[] jpeg) => Task.CompletedTask;

    public async Task SendTextAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _suppressAfterFinish = false;
        await SendJsonAsync(new
        {
            type = "conversation.item.create",
            item = new
            {
                type = "message",
                role = "user",
                content = new[] { new { type = "input_text", text } }
            }
        }, ct);
        await SendJsonAsync(new { type = "response.create" }, ct);
    }

    public async Task SendToolResponseAsync(string id, string name, object response, CancellationToken ct = default)
    {
        await SendJsonAsync(new
        {
            type = "conversation.item.create",
            item = new
            {
                type = "function_call_output",
                call_id = id,
                output = JsonSerializer.Serialize(response)
            }
        }, ct);
        if (string.Equals(name, "finish_task", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "stop", StringComparison.OrdinalIgnoreCase))
        {
            _suppressAfterFinish = true;
            return;
        }
        await SendJsonAsync(new { type = "response.create" }, ct);
    }

    private async Task SendMediaInternalAsync(object payload)
    {
        try { await SendJsonAsync(payload, _cts?.Token ?? CancellationToken.None); }
        catch { }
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

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        string reason = "connection closed";
        var buffer = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && _ws is { State: WebSocketState.Open })
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer, ct);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        reason = _ws.CloseStatusDescription ?? "server closed session";
                        RaiseClosed(reason);
                        return;
                    }
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);

                var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                try { Dispatch(json); }
                catch (Exception ex) { ErrorOccurred?.Invoke("Bad Realtime event: " + ex.Message); }
            }
        }
        catch (OperationCanceledException) { reason = "stopped"; }
        catch (Exception ex) { reason = ex.Message; }
        RaiseClosed(reason);
    }

    private void Dispatch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var tp)) return;
        var type = tp.GetString();

        switch (type)
        {
            case "input_audio_buffer.speech_started":
                VoiceActivity?.Invoke(true);
                Interrupted?.Invoke();
                break;
            case "input_audio_buffer.speech_stopped":
                VoiceActivity?.Invoke(false);
                break;
            case "conversation.item.input_audio_transcription.completed":
                if (root.TryGetProperty("transcript", out var tr) && tr.ValueKind == JsonValueKind.String)
                {
                    var heard = tr.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(heard)) _suppressAfterFinish = false;
                    InputTranscript?.Invoke(heard);
                }
                break;
            case "response.created":
                _sawTextDelta = false;
                _sawAudioTranscript = false;
                break;
            case "response.text.delta":
                if (!_suppressAfterFinish && !_sawAudioTranscript && root.TryGetProperty("delta", out var td) && td.ValueKind == JsonValueKind.String)
                {
                    _sawTextDelta = true;
                    OutputText?.Invoke(td.GetString() ?? "");
                }
                break;
            case "response.audio_transcript.delta":
                if (!_suppressAfterFinish && !_sawTextDelta && root.TryGetProperty("delta", out var atd) && atd.ValueKind == JsonValueKind.String)
                {
                    _sawAudioTranscript = true;
                    OutputText?.Invoke(atd.GetString() ?? "");
                }
                break;
            case "response.audio.delta":
                if (!_suppressAfterFinish && root.TryGetProperty("delta", out var ad) && ad.ValueKind == JsonValueKind.String)
                    AudioReceived?.Invoke(Convert.FromBase64String(ad.GetString() ?? ""));
                break;
            case "response.function_call_arguments.done":
            {
                var id = root.TryGetProperty("call_id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var rawArgs = root.TryGetProperty("arguments", out var aEl) ? aEl.GetString() ?? "{}" : "{}";
                JsonElement args;
                try { args = JsonDocument.Parse(rawArgs).RootElement.Clone(); }
                catch { args = JsonDocument.Parse("{}").RootElement.Clone(); }
                ToolCallReceived?.Invoke(new LiveToolCall(id, name, args));
                break;
            }
            case "response.done":
                _sawTextDelta = false;
                _sawAudioTranscript = false;
                if (!_suppressAfterFinish) TurnComplete?.Invoke();
                break;
            case "error":
                if (root.TryGetProperty("error", out var err))
                    ErrorOccurred?.Invoke(err.TryGetProperty("message", out var msg) ? msg.GetString() ?? err.ToString() : err.ToString());
                break;
        }
    }

    private void RaiseClosed(string reason)
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) == 0) Closed?.Invoke(reason);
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
