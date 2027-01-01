using System.IO;
using System.Text.Json;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>Cross-platform secret encryption hook (Windows DPAPI, macOS Keychain/AES-256-GCM, Android/iOS SecureStorage).</summary>
public interface ISecretProtector
{
    string Protect(string? plain);
    string Unprotect(string? stored);
}

public sealed class PassThroughSecretProtector : ISecretProtector
{
    public static readonly PassThroughSecretProtector Instance = new();
    public string Protect(string? plain) => plain ?? string.Empty;
    public string Unprotect(string? stored) => stored ?? string.Empty;
}

/// <summary>Cross-platform JSON configuration store with pluggable secret encryption.</summary>
public sealed class LlmConfigStore
{
    private readonly string _filePath;
    private readonly ISecretProtector _protector;

    public LlmConfigStore(ISecretProtector? protector = null, string? customPath = null)
    {
        _protector = protector ?? PassThroughSecretProtector.Instance;
        _filePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoSky",
            "config.json");
    }

    public LlmSettings Load()
    {
        LlmSettings settings;
        try
        {
            settings = File.Exists(_filePath)
                ? JsonSerializer.Deserialize<LlmSettings>(File.ReadAllText(_filePath)) ?? new LlmSettings()
                : new LlmSettings();
        }
        catch { settings = new LlmSettings(); }

        settings = settings with
        {
            ApiKey = _protector.Unprotect(settings.ApiKey),
            LiveApiKey = _protector.Unprotect(settings.LiveApiKey),
            McpServers = settings.McpServers?.Select(m => m with { AuthToken = _protector.Unprotect(m.AuthToken) }).ToList(),
            VectorDbs = settings.VectorDbs?.Select(v => v with
            {
                ApiKey = _protector.Unprotect(v.ApiKey),
                EmbeddingApiKey = _protector.Unprotect(v.EmbeddingApiKey)
            }).ToList()
        };

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            var envKey = LlmPresets.IsGemini(settings.EndpointUrl)
                ? Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                : LlmPresets.IsOpenAi(settings.EndpointUrl)
                    ? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                    : LlmPresets.IsAnthropic(settings.EndpointUrl)
                        ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
                        : LlmPresets.IsOpenRouter(settings.EndpointUrl)
                            ? Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")
                            : LlmPresets.IsGroq(settings.EndpointUrl)
                                ? Environment.GetEnvironmentVariable("GROQ_API_KEY")
                                : null;
            if (!string.IsNullOrWhiteSpace(envKey))
                settings = settings with { ApiKey = envKey };
        }

        if (string.IsNullOrWhiteSpace(settings.StreamingEndpointUrl))
        {
            settings = settings with
            {
                StreamingEndpointUrl = settings.LiveEngine switch
                {
                    LiveBackend.Gemini => LlmPresets.GeminiLiveWsEndpoint,
                    LiveBackend.OpenAiRealtime => LlmPresets.OpenAiRealtimeWsEndpoint,
                    _ => LlmPresets.GeminiNativeStreamEndpoint
                }
            };
        }

        if (string.IsNullOrWhiteSpace(settings.LiveModel))
            settings = settings with { LiveModel = LlmPresets.DefaultStreaming.Model };

        if (string.IsNullOrWhiteSpace(settings.OpenAiRealtimeModel))
            settings = settings with { OpenAiRealtimeModel = LlmPresets.OpenAiRealtimeModels[0] };

        if (string.IsNullOrWhiteSpace(settings.LiveApiKey))
        {
            var streamUrl = settings.StreamingEndpointUrl;
            var envLive = LlmPresets.IsOpenAi(streamUrl) || settings.LiveEngine == LiveBackend.OpenAiRealtime
                ? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                : LlmPresets.IsAnthropic(streamUrl)
                    ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
                    : LlmPresets.IsGroq(streamUrl)
                        ? Environment.GetEnvironmentVariable("GROQ_API_KEY")
                        : LlmPresets.IsOpenRouter(streamUrl)
                            ? Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")
                            : Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(envLive)) settings = settings with { LiveApiKey = envLive };
        }
        return settings with { Theme = UiThemes.Normalize(settings.Theme) };
    }

    public void Save(LlmSettings settings)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var toStore = settings with
        {
            ApiKey = _protector.Protect(settings.ApiKey),
            LiveApiKey = _protector.Protect(settings.LiveApiKey),
            McpServers = settings.McpServers?.Select(m => m with { AuthToken = _protector.Protect(m.AuthToken) }).ToList(),
            VectorDbs = settings.VectorDbs?.Select(v => v with
            {
                ApiKey = _protector.Protect(v.ApiKey),
                EmbeddingApiKey = _protector.Protect(v.EmbeddingApiKey)
            }).ToList()
        };
        File.WriteAllText(_filePath, JsonSerializer.Serialize(toStore, new JsonSerializerOptions { WriteIndented = true }));
    }
}
