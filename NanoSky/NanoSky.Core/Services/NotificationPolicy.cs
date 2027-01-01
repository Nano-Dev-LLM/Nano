using System.Text.RegularExpressions;

namespace NanoSky.Services;

public enum NotificationReason
{
    Reply,
    Progress,
    Completed,
    Info,
    Confusion,
    ApprovalRequired,
    CaptchaRequired
}

/// <summary>
/// Controls popup notification noise per user requirement #4:
/// Normal replies, progress updates, and completions NEVER show popup notifications.
/// Popups appear ONLY when there is confusion (ambiguity, clarification, unexpected dialog,
/// inability to locate a target) or when approval / manual human verification is required.
/// </summary>
public static class NotificationPolicy
{
    private static readonly Regex ConfusionRx = new(
        @"\b(which\s+(?:one|account|file|email|tab|window)|please\s+(?:clarify|specify)|did\s+you\s+mean|multiple\s+matches|unexpected\s+(?:dialog|modal|popup)|api\s+key\s+(?:missing|needed|required)|stopped\s+to\s+avoid\s+repeating|couldn'?t\s+(?:find|locate)\s+\w+|cannot\s+find\s+\w+|ambiguous\s+(?:target|request|command|match))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BenignNegationRx = new(
        @"\b(no\s+(?:issues?|errors?|warnings?|missing|problems?|conflicts?)|couldn'?t\s+find\s+any\s+(?:issues?|errors?|warnings?|problems?)|zero\s+errors?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True ONLY for confusion, approval-required, or manual CAPTCHA handoff notifications.</summary>
    public static bool ShouldShowPopup(NotificationReason reason) =>
        reason is NotificationReason.Confusion or NotificationReason.ApprovalRequired or NotificationReason.CaptchaRequired;

    /// <summary>Detects whether a message reflects genuine blocking confusion or requires user guidance.</summary>
    public static bool IsConfusionMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message) && !BenignNegationRx.IsMatch(message) && ConfusionRx.IsMatch(message);

    /// <summary>Classifies a status/reply message into a <see cref="NotificationReason"/>.</summary>
    public static NotificationReason ClassifyMessage(
        string? message,
        bool requiresApproval = false,
        bool requiresCaptcha = false,
        bool isConfusion = false)
    {
        if (requiresApproval) return NotificationReason.ApprovalRequired;
        if (requiresCaptcha) return NotificationReason.CaptchaRequired;
        if (isConfusion || IsConfusionMessage(message)) return NotificationReason.Confusion;
        return NotificationReason.Reply;
    }
}
