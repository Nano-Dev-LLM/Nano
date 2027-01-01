using System.Text.Json.Serialization;

namespace NanoSky.Models;

/// <summary>Opt-in configuration for an external MCP (Model Context Protocol) tool server.</summary>
public sealed record McpServerConfig(
    string Id = "",
    string Name = "",
    string Transport = "stdio",
    string Command = "",
    string Arguments = "",
    string EndpointUrl = "",
    string AuthToken = "",
    bool Enabled = false,
    bool ConfirmCalls = true)
{
    public bool HasAuthToken => !string.IsNullOrWhiteSpace(AuthToken);
}

public sealed record McpToolInfo(string Name, string Description);

public sealed record McpToolDefinition(
    string ServerId,
    string ServerName,
    string QualifiedName,
    string RawName,
    string Description,
    string InputSchemaJson,
    bool ConfirmCalls);

public sealed record McpTestResult(string Id, bool Ok, IReadOnlyList<McpToolInfo> Tools, string Message);

/// <summary>Opt-in configuration for a local or remote Vector DB / RAG store.</summary>
public sealed record VectorDbConfig(
    string Id = "",
    string Name = "",
    bool Enabled = false,
    string Provider = "localjson",
    string EndpointUrl = "",
    string Collection = "nanosky",
    string ApiKey = "",
    string Embedding = "local",
    string EmbeddingEndpointUrl = "",
    string EmbeddingModel = "",
    string EmbeddingApiKey = "",
    int TopK = 5,
    double MinScore = 0.25,
    bool AutoInjectRag = true)
{
    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
    public bool HasEmbeddingApiKey => !string.IsNullOrWhiteSpace(EmbeddingApiKey);
}

public sealed record VectorChunkMatch(string Id, string Source, string Text, double Score);

public sealed record VectorDbTestResult(string Id, bool Ok, int Count, string Message);

public sealed record VectorDbIngestResult(string Id, bool Ok, int AddedChunks, int Count, string Message);

public sealed record TaskbarRestoreRequest(string? AppQuery, int Ordinal, bool FromRight);

public sealed record InsertCodeRequest(int? LineNumber, string Code, string? Language, string? WindowQuery);
