using System.Security.Cryptography;
using System.Text;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Manages explicit, specific, expiring, single-use approvals per product spec sections 5.2 and 13.3.
/// An approval expires when timeout elapses OR when target, window, recipient, or content changes materially.
/// </summary>
public sealed class ApprovalManager
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ApprovalToken> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _consumed = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;

    public ApprovalManager(Func<DateTime>? utcNow = null) => _utcNow = utcNow ?? (() => DateTime.UtcNow);

    public static string ComputeFingerprint(string actionType, string targetApp, string targetControl, string? dataAffected)
    {
        var payload = $"{ActionNames.Normalize(actionType)}|{(targetApp ?? "").Trim().ToLowerInvariant()}|{(targetControl ?? "").Trim().ToLowerInvariant()}|{(dataAffected ?? "").Trim()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..16];
    }

    public ApprovalRequest BuildRequest(
        string taskId,
        ScreenStep step,
        string targetApp,
        PolicyDecision decision,
        TimeSpan? timeout = null)
    {
        var action = ActionNames.Normalize(step.Action);
        var control = step.Label ?? step.Target ?? $"({step.X},{step.Y})";
        var data = action == "type" ? $"{(step.Text ?? "").Length} characters" : step.Text;
        var fp = ComputeFingerprint(action, targetApp, control, data);

        return new ApprovalRequest(
            RequestId: Guid.NewGuid().ToString("N")[..12],
            TaskId: taskId,
            ActionType: action,
            ActionDescription: decision.TargetSummary,
            TargetApplication: string.IsNullOrWhiteSpace(targetApp) ? "Active window" : targetApp,
            TargetControl: control,
            RecipientOrDestination: action == "openurl" ? step.Text : null,
            DataAffected: data,
            Risk: decision.Risk,
            Reversible: decision.Reversible,
            Reasons: decision.Reasons,
            Fingerprint: fp,
            CreatedUtc: _utcNow(),
            ExpiresIn: timeout ?? TimeSpan.FromSeconds(60));
    }

    public ApprovalToken IssueToken(ApprovalRequest request)
    {
        var now = _utcNow();
        var token = new ApprovalToken(
            TokenId: Guid.NewGuid().ToString("N")[..12],
            TaskId: request.TaskId,
            ActionType: request.ActionType,
            Fingerprint: request.Fingerprint,
            IssuedUtc: now,
            ExpiresUtc: now.Add(request.ExpiresIn));
        lock (_lock) _active[token.TokenId] = token;
        return token;
    }

    /// <summary>Validates and consumes a token once. Rejects expired, replayed, or materially drifted actions.</summary>
    public bool TryConsume(ApprovalToken? token, string taskId, ScreenStep step, string targetApp, out string? error)
    {
        if (token is null) { error = "No approval token present."; return false; }

        var action = ActionNames.Normalize(step.Action);
        var control = step.Label ?? step.Target ?? $"({step.X},{step.Y})";
        var data = action == "type" ? $"{(step.Text ?? "").Length} characters" : step.Text;
        var fp = ComputeFingerprint(action, targetApp, control, data);

        lock (_lock)
        {
            if (_consumed.Contains(token.TokenId))
            {
                error = "Approval has already been used and cannot be replayed.";
                return false;
            }
            if (!_active.TryGetValue(token.TokenId, out var stored))
            {
                error = "Approval token is unknown or was revoked.";
                return false;
            }
            if (_utcNow() > stored.ExpiresUtc)
            {
                _active.Remove(token.TokenId);
                error = "Approval expired before execution.";
                return false;
            }
            if (!string.Equals(stored.TaskId, taskId, StringComparison.Ordinal))
            {
                error = "Approval belongs to a different task.";
                return false;
            }
            if (!string.Equals(stored.Fingerprint, fp, StringComparison.Ordinal))
            {
                _active.Remove(token.TokenId);
                error = "Approval expired because the target, application, or content changed.";
                return false;
            }
            _active.Remove(token.TokenId);
            _consumed.Add(token.TokenId);
            error = null;
            return true;
        }
    }

    public void RevokeAll()
    {
        lock (_lock) _active.Clear();
    }
}
