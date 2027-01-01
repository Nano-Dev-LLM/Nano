namespace NanoSky.Services;

/// <summary>
/// A live, interruptible conversation that can see the screen, hear the user and call tools.
/// Implemented by the Gemini Live WebSocket client and by <see cref="ChatStreamSession"/>, which does the same job with any
/// OpenAI-compatible chat model (streamed responses + native tool calling).
/// </summary>
public interface ILiveSession : IAsyncDisposable
{
    bool IsConnected { get; }
    string? ResumeHandle { get; }
    string ActiveVariant { get; }

    /// <summary>False when the session can't turn speech into text (e.g. a chat provider without a transcription service).</summary>
    bool AcceptsAudio { get; }

    event Action<string>? InputTranscript;
    event Action<string>? OutputText;
    event Action<byte[]>? AudioReceived;
    event Action<LiveToolCall>? ToolCallReceived;
    event Action<IReadOnlyList<string>>? ToolCallsCancelled;
    event Action? Interrupted;
    event Action? TurnComplete;
    event Action<bool>? VoiceActivity;
    event Action<string>? GoAway;
    event Action<string>? ErrorOccurred;
    event Action<string>? Closed;

    Task SendAudioAsync(byte[] pcm16k);
    Task SendFrameAsync(byte[] jpeg);
    Task SendTextAsync(string text, CancellationToken ct = default);
    Task SendToolResponseAsync(string id, string name, object response, CancellationToken ct = default);
    Task CloseAsync();
}
