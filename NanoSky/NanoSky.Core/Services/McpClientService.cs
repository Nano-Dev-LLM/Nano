using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Pure .NET 10 MCP (Model Context Protocol) client manager supporting Stdio JSON-RPC 2.0 and Streamable HTTP/SSE.
/// Strictly opt-in: zero subprocesses, zero HTTP calls, and zero tool exposure unless at least one server is enabled.
/// </summary>
public sealed class McpManager : IDisposable
{
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(12);
    private readonly HttpClient _http = new() { Timeout = RpcTimeout };
    private readonly object _lock = new();
    private readonly Dictionary<string, StdioSession> _stdio = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _httpSessions = new(StringComparer.OrdinalIgnoreCase);
    private int _rpcSeq;
    private bool _disposed;

    public static bool HasEnabled(LlmSettings? settings) =>
        settings?.McpServers is { Count: > 0 } list && list.Any(s => s.Enabled);

    public async Task<McpTestResult> TestServerAsync(McpServerConfig server, CancellationToken ct = default)
    {
        var id = string.IsNullOrWhiteSpace(server.Id) ? Guid.NewGuid().ToString("N")[..8] : server.Id;
        var label = string.IsNullOrWhiteSpace(server.Name) ? "MCP Server" : server.Name.Trim();
        try
        {
            var err = ValidateServer(server);
            if (err is not null) return new McpTestResult(id, false, Array.Empty<McpToolInfo>(), err);

            var tools = await ListToolsRawAsync(server, ct);
            var infos = tools.Select(t => new McpToolInfo(t.RawName, t.Description)).ToList();
            return new McpTestResult(id, true, infos, $"Connected to {label}");
        }
        catch (Exception ex)
        {
            return new McpTestResult(id, false, Array.Empty<McpToolInfo>(), ex.Message);
        }
    }

    public async Task<IReadOnlyList<McpToolDefinition>> DiscoverEnabledToolsAsync(LlmSettings settings, CancellationToken ct = default)
    {
        if (!HasEnabled(settings)) return Array.Empty<McpToolDefinition>();
        var result = new List<McpToolDefinition>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var srv in settings.McpServers!.Where(s => s.Enabled))
        {
            if (ValidateServer(srv) is not null) continue;
            try
            {
                var tools = await ListToolsRawAsync(srv, ct);
                foreach (var t in tools)
                {
                    var qName = MakeQualifiedName(srv, t.RawName, usedNames);
                    result.Add(t with { QualifiedName = qName });
                }
            }
            catch (Exception ex)
            {
                ActionLog.Write(settings.KeepActionLog, $"MCP discover failed for '{srv.Name}': {ex.Message}");
            }
        }
        return result;
    }

    public async Task<(bool Ok, string Output)> CallToolAsync(
        LlmSettings settings,
        McpToolDefinition tool,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var srv = settings.McpServers?.FirstOrDefault(s =>
            s.Enabled && string.Equals(s.Id, tool.ServerId, StringComparison.OrdinalIgnoreCase));
        if (srv is null) return (false, $"MCP server '{tool.ServerName}' is not enabled.");

        var rpcArgs = new
        {
            name = tool.RawName,
            arguments = arguments.ValueKind == JsonValueKind.Object ? (object)arguments : new { }
        };

        using var doc = await SendRpcAsync(srv, "tools/call", rpcArgs, ct);
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var em) ? em.GetString() : err.GetRawText();
            return (false, msg ?? "MCP tool call failed.");
        }
        if (!doc.RootElement.TryGetProperty("result", out var res))
            return (true, "OK");

        bool isError = res.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True;
        var sb = new StringBuilder();
        if (res.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(tx.GetString());
                }
            }
        }
        var text = sb.Length > 0 ? sb.ToString() : res.GetRawText();
        return (!isError, text.Length > 4000 ? text[..4000] + "\n…(truncated)" : text);
    }

    public static string? ValidateServer(McpServerConfig srv)
    {
        var tr = (srv.Transport ?? "stdio").Trim().ToLowerInvariant();
        if (tr == "stdio")
        {
            if (string.IsNullOrWhiteSpace(srv.Command))
                return "Command is required for Stdio MCP server.";
            return null;
        }
        if (tr is "http" or "sse")
        {
            if (!Uri.TryCreate(srv.EndpointUrl?.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return "Valid http(s):// Endpoint URL is required for HTTP/SSE MCP server.";
            return null;
        }
        return $"Unsupported MCP transport '{srv.Transport}'.";
    }

    private async Task<List<McpToolDefinition>> ListToolsRawAsync(McpServerConfig srv, CancellationToken ct)
    {
        using var doc = await SendRpcAsync(srv, "tools/list", new { }, ct);
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var em) ? em.GetString() : err.GetRawText();
            throw new InvalidOperationException(msg ?? "MCP tools/list failed.");
        }

        var list = new List<McpToolDefinition>();
        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("tools", out var tools) &&
            tools.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tools.EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                var desc = t.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                var schema = t.TryGetProperty("inputSchema", out var sEl) ? sEl.GetRawText() : "{\"type\":\"object\",\"properties\":{}}";
                list.Add(new McpToolDefinition(
                    ServerId: srv.Id,
                    ServerName: string.IsNullOrWhiteSpace(srv.Name) ? "mcp" : srv.Name.Trim(),
                    QualifiedName: name,
                    RawName: name,
                    Description: desc,
                    InputSchemaJson: schema,
                    ConfirmCalls: srv.ConfirmCalls));
            }
        }
        return list;
    }

    private async Task<JsonDocument> SendRpcAsync(McpServerConfig srv, string method, object? @params, CancellationToken ct)
    {
        var tr = (srv.Transport ?? "stdio").Trim().ToLowerInvariant();
        int id = Interlocked.Increment(ref _rpcSeq);
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params ?? new { }
        };

        if (tr == "stdio")
        {
            var session = await EnsureStdioAsync(srv, ct);
            return await session.SendRequestAsync(id, payload, ct);
        }
        return await SendHttpRpcAsync(srv, payload, ct);
    }

    private async Task<StdioSession> EnsureStdioAsync(McpServerConfig srv, CancellationToken ct)
    {
        var key = $"{srv.Id}|{srv.Command}|{srv.Arguments}";
        StdioSession session;
        bool needInit = false;
        lock (_lock)
        {
            if (_stdio.TryGetValue(key, out var existing) && existing.IsAlive)
                return existing;
            if (existing is not null) { existing.Dispose(); _stdio.Remove(key); }
            session = new StdioSession(srv.Command.Trim(), srv.Arguments ?? "");
            _stdio[key] = session;
            needInit = true;
        }
        if (needInit)
        {
            try
            {
                int initId = Interlocked.Increment(ref _rpcSeq);
                using var _ = await session.SendRequestAsync(initId, new
                {
                    jsonrpc = "2.0",
                    id = initId,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { },
                        clientInfo = new { name = "NanoSky", version = "2.0.0" }
                    }
                }, ct);
                await session.SendNotificationAsync(new { jsonrpc = "2.0", method = "notifications/initialized" }, ct);
            }
            catch
            {
                lock (_lock) { if (_stdio.TryGetValue(key, out var cur) && ReferenceEquals(cur, session)) _stdio.Remove(key); }
                session.Dispose();
                throw;
            }
        }
        return session;
    }

    private async Task<JsonDocument> SendHttpRpcAsync(McpServerConfig srv, object payload, CancellationToken ct)
    {
        var url = srv.EndpointUrl.Trim();
        var json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(srv.AuthToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", srv.AuthToken.Trim());
        lock (_lock)
        {
            if (_httpSessions.TryGetValue(url, out var sid) && !string.IsNullOrWhiteSpace(sid))
                req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sid);
        }

        using var resp = await _http.SendAsync(req, ct);
        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var vals))
        {
            var sid = vals.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid)) lock (_lock) _httpSessions[url] = sid;
        }
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Truncate(body, 200)}");

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase) || body.TrimStart().StartsWith("data:", StringComparison.Ordinal))
        {
            var dataLine = body.Split('\n')
                .Select(l => l.Trim())
                .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal) && l.Length > 5);
            if (dataLine is not null)
                body = dataLine[5..].Trim();
        }
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
    }

    private static string MakeQualifiedName(McpServerConfig srv, string rawName, HashSet<string> used)
    {
        var prefix = Regex.Replace((srv.Name ?? "mcp").ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        var tool = Regex.Replace((rawName ?? "tool").ToLowerInvariant(), @"[^a-z0-9_]+", "_").Trim('_');
        if (prefix.Length == 0) prefix = "srv";
        if (prefix.Length > 18) prefix = prefix[..18];
        if (tool.Length == 0) tool = "tool";
        var cand = $"mcp_{prefix}_{tool}";
        if (cand.Length > 60) cand = cand[..60];
        var unique = cand;
        int n = 2;
        while (!used.Add(unique))
        {
            var suffix = $"_{n++}";
            unique = (cand.Length + suffix.Length > 64 ? cand[..(64 - suffix.Length)] : cand) + suffix;
        }
        return unique;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            foreach (var s in _stdio.Values) s.Dispose();
            _stdio.Clear();
        }
        _http.Dispose();
    }

    private sealed class StdioSession : IDisposable
    {
        private readonly Process _proc;
        private readonly SemaphoreSlim _ioLock = new(1, 1);

        public bool IsAlive => !_proc.HasExited;

        public StdioSession(string command, string args)
        {
            var psi = new ProcessStartInfo(command)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var a in SplitArguments(args))
                psi.ArgumentList.Add(a);
            _proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start MCP process '{command}'.");
        }

        public async Task SendNotificationAsync(object payload, CancellationToken ct)
        {
            await _ioLock.WaitAsync(ct);
            try
            {
                var line = JsonSerializer.Serialize(payload);
                await _proc.StandardInput.WriteLineAsync(line.AsMemory(), ct);
                await _proc.StandardInput.FlushAsync(ct);
            }
            finally { _ioLock.Release(); }
        }

        public async Task<JsonDocument> SendRequestAsync(int id, object payload, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(RpcTimeout);
            await _ioLock.WaitAsync(linked.Token);
            try
            {
                var line = JsonSerializer.Serialize(payload);
                await _proc.StandardInput.WriteLineAsync(line.AsMemory(), linked.Token);
                await _proc.StandardInput.FlushAsync(linked.Token);

                while (!linked.IsCancellationRequested)
                {
                    var respLine = await _proc.StandardOutput.ReadLineAsync(linked.Token);
                    if (respLine is null)
                        throw new InvalidOperationException("MCP stdio server closed unexpectedly.");
                    respLine = respLine.Trim();
                    if (!respLine.StartsWith('{')) continue; // ignore non-JSON banners
                    var doc = JsonDocument.Parse(respLine);
                    if (doc.RootElement.TryGetProperty("id", out var idEl) &&
                        idEl.ValueKind == JsonValueKind.Number &&
                        idEl.TryGetInt32(out var rid) && rid == id)
                        return doc;
                    doc.Dispose();
                }
                throw new TimeoutException("Timed out waiting for MCP stdio response.");
            }
            finally { _ioLock.Release(); }
        }

        private static IEnumerable<string> SplitArguments(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) yield break;
            var cur = new StringBuilder();
            bool inQuote = false;
            char qChar = '\0';
            foreach (var ch in raw)
            {
                if (inQuote)
                {
                    if (ch == qChar) inQuote = false;
                    else cur.Append(ch);
                }
                else if (ch is '"' or '\'') { inQuote = true; qChar = ch; }
                else if (char.IsWhiteSpace(ch))
                {
                    if (cur.Length > 0) { yield return cur.ToString(); cur.Clear(); }
                }
                else cur.Append(ch);
            }
            if (cur.Length > 0) yield return cur.ToString();
        }

        public void Dispose()
        {
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            _proc.Dispose();
            _ioLock.Dispose();
        }
    }
}
