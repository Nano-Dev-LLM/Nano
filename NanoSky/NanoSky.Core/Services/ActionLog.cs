using System.IO;
using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>
/// Privacy-safe structured audit & observability log (spec section 11.3).
/// Stores session/task/action metadata and latency only; automatically redacts credentials, tokens, and API keys.
/// </summary>
public static class ActionLog
{
    public static readonly string PathOnDisk = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NanoSky", "actions.log");

    public static string SessionId { get; } = Guid.NewGuid().ToString("N")[..8];

    private const long MaxBytes = 512 * 1024;

    private static readonly Regex SecretRx = new(
        @"(sk-[A-Za-z0-9\-_]{12,}|AIza[0-9A-Za-z\-_]{20,}|gsk_[A-Za-z0-9]{12,}|Bearer\s+[A-Za-z0-9\-_\.]{10,}|(password|secret|auth[_-]?token|embedding[_-]?api[_-]?key|x-api-key|api[_-]?key|token)\s*[:=]\s*\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string RedactSecrets(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : SecretRx.Replace(text, "[REDACTED]");

    public static void Write(bool enabled, string line, string? taskId = null, long? latencyMs = null)
    {
        if (!enabled) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOnDisk)!);
            var fi = new FileInfo(PathOnDisk);
            if (fi.Exists && fi.Length > MaxBytes) File.Move(PathOnDisk, PathOnDisk + ".1", overwrite: true);
            var safe = RedactSecrets(line);
            var meta = $"sid={SessionId}" + (string.IsNullOrEmpty(taskId) ? "" : $" tid={taskId}") + (latencyMs.HasValue ? $" ms={latencyMs.Value}" : "");
            File.AppendAllText(PathOnDisk, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{meta}] {safe}\r\n");
        }
        catch { }
    }
}
