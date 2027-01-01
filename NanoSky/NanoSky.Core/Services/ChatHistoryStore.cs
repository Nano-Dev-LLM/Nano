using System.Text.Json;

namespace NanoSky.Services;

/// <summary>One file attached by the user in Chat mode (images, Word/Excel, text, code, or any arbitrary binary file).</summary>
public sealed record ChatAttachment(
    string FileName,
    string ContentType = "application/octet-stream",
    long SizeBytes = 0,
    string? Base64Data = null,
    string? TextContent = null,
    string? LocalPath = null)
{
    public bool IsImage =>
        !string.IsNullOrWhiteSpace(ContentType) && ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Compact metadata-only copy persisted in history so chat-history.json stays tiny.</summary>
    public ChatAttachmentSummary ToSummary() => new(FileName, ContentType, SizeBytes);
}

public sealed record ChatAttachmentSummary(string FileName, string ContentType, long SizeBytes);

public sealed record ChatMessageRecord(
    string Role,
    string Text,
    DateTime TimestampUtc,
    string? Kind = null,
    IReadOnlyList<ChatAttachmentSummary>? Attachments = null);

public sealed record ChatConversation(
    string Id,
    string Title,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    List<ChatMessageRecord> Messages);

/// <summary>
/// Persists strictly the last 3 conversations for Chat mode ONLY.
/// Streaming mode never reads from or writes to this store.
/// </summary>
public sealed class ChatHistoryStore
{
    public const int MaxConversations = 3;
    public const int MaxMessagesPerConversation = 80;
    public const int MaxStoredMessageChars = 12000;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private readonly object _sync = new();
    private readonly string _filePath;
    private List<ChatConversation> _items = new();
    private bool _loaded;

    public ChatHistoryStore(string? customPath = null)
    {
        _filePath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoSky",
            "chat-history.json");
    }

    public IReadOnlyList<ChatConversation> GetRecent()
    {
        lock (_sync)
        {
            EnsureLoaded();
            return _items
                .OrderByDescending(c => c.UpdatedUtc)
                .Take(MaxConversations)
                .Select(c => c with { Messages = new List<ChatMessageRecord>(c.Messages) })
                .ToList();
        }
    }

    public ChatConversation? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_sync)
        {
            EnsureLoaded();
            var found = _items.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            return found is null ? null : found with { Messages = new List<ChatMessageRecord>(found.Messages) };
        }
    }

    public ChatConversation CreateNew(string? title = null)
    {
        lock (_sync)
        {
            EnsureLoaded();
            var now = DateTime.UtcNow;
            var conv = new ChatConversation(
                Id: Guid.NewGuid().ToString("N")[..12],
                Title: string.IsNullOrWhiteSpace(title) ? "New Chat" : Truncate(title.Trim(), 48),
                CreatedUtc: now,
                UpdatedUtc: now,
                Messages: new List<ChatMessageRecord>());
            // Only persist non-empty chats in the 3-slot cap; keep an empty draft in memory until first message.
            return conv;
        }
    }

    public ChatConversation AppendMessage(
        string? conversationId,
        string role,
        string text,
        string? kind = null,
        IReadOnlyList<ChatAttachmentSummary>? attachments = null)
    {
        var cleanRole = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
        var cleanText = Truncate(text ?? string.Empty, MaxStoredMessageChars);
        var now = DateTime.UtcNow;

        lock (_sync)
        {
            EnsureLoaded();
            ChatConversation? conv = string.IsNullOrWhiteSpace(conversationId)
                ? null
                : _items.FirstOrDefault(c => string.Equals(c.Id, conversationId, StringComparison.Ordinal));

            if (conv is null)
            {
                var id = string.IsNullOrWhiteSpace(conversationId) ? Guid.NewGuid().ToString("N")[..12] : conversationId!;
                conv = new ChatConversation(id, DeriveTitle(cleanText, attachments), now, now, new List<ChatMessageRecord>());
                _items.Insert(0, conv);
            }
            else if (conv.Messages.Count == 0 || conv.Title == "New Chat")
            {
                var idx = _items.IndexOf(conv);
                if (idx >= 0)
                    _items[idx] = conv = conv with { Title = DeriveTitle(cleanText, attachments) };
            }

            conv.Messages.Add(new ChatMessageRecord(cleanRole, cleanText, now, kind, attachments is { Count: > 0 } ? attachments : null));
            if (conv.Messages.Count > MaxMessagesPerConversation)
                conv.Messages.RemoveRange(0, conv.Messages.Count - MaxMessagesPerConversation);

            var pos = _items.IndexOf(conv);
            if (pos >= 0) _items[pos] = conv = conv with { UpdatedUtc = now };

            TrimAndSaveLocked();
            return conv with { Messages = new List<ChatMessageRecord>(conv.Messages) };
        }
    }

    public bool DeleteConversation(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        lock (_sync)
        {
            EnsureLoaded();
            int removed = _items.RemoveAll(c => string.Equals(c.Id, conversationId, StringComparison.Ordinal));
            if (removed > 0) SaveLocked();
            return removed > 0;
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _items.Clear();
            _loaded = true;
            SaveLocked();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_filePath))
            {
                var parsed = JsonSerializer.Deserialize<List<ChatConversation>>(File.ReadAllText(_filePath));
                if (parsed is not null)
                    _items = parsed.OrderByDescending(c => c.UpdatedUtc).Take(MaxConversations).ToList();
            }
        }
        catch { _items = new List<ChatConversation>(); }
    }

    private void TrimAndSaveLocked()
    {
        _items = _items.OrderByDescending(c => c.UpdatedUtc).Take(MaxConversations).ToList();
        SaveLocked();
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(_items, JsonOpts));
        }
        catch { }
    }

    private static string DeriveTitle(string text, IReadOnlyList<ChatAttachmentSummary>? attachments)
    {
        var single = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        if (single.Length > 0) return Truncate(single, 42);
        if (attachments is { Count: > 0 }) return Truncate($"File: {attachments[0].FileName}", 42);
        return "Chat";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";
}
