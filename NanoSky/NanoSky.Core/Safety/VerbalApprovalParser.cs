using System.Text.RegularExpressions;

namespace NanoSky.Services;

public enum VerbalApprovalKind { None, Approve, Deny }

/// <summary>
/// Strict, echo-safe parser for spoken or typed responses while an approval prompt is open.
/// Negations are evaluated BEFORE affirmative phrases so "don't approve" or "no, cancel"
/// always resolve to Deny — never Approve.
/// </summary>
public static class VerbalApprovalParser
{
    private static readonly Regex DenyRx = new(
        @"^(?:(?:no|nope|nah|cancel|deny|denied|decline|declined|reject|rejected|abort|stop|skip|hold\s+on|wait|never\s?mind|don'?t|do\s+not|not\s+now|no\s+thanks|don'?t\s+do\s+it|do\s+not\s+do\s+it|don'?t\s+approve|do\s+not\s+approve|don'?t\s+proceed|do\s+not\s+proceed|no\s+cancel|no\s+stop|no\s+don'?t)(?:\s+(?:please|now|thanks|thank\s+you|nano|nanosky|it|that|this|proceed|approve|go\s+ahead))?)[.!?,\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ApproveRx = new(
        @"^(?:(?:yes|yeah|yep|yup|approve|approved|i\s+approve|confirm|confirmed|i\s+confirm|go\s+ahead|proceed|do\s+it|allow|allowed|accept|accepted|ok|okay|sure|fine|sounds\s+good|yes\s+approve|yes\s+proceed|yes\s+go\s+ahead|yes\s+do\s+it|yes\s+confirm|ok\s+approve|okay\s+approve|please\s+approve|sure\s+go\s+ahead|go\s+ahead\s+and\s+do\s+it)(?:\s+(?:please|now|thanks|thank\s+you|nano|nanosky|it|that|this))?)[.!?,\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NegationGuardRx = new(
        @"\b(no|nope|not|don'?t|do\s+not|never|cancel|deny|reject|decline|abort|stop|wait|maybe|unsure|hold\s+on)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static VerbalApprovalKind Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return VerbalApprovalKind.None;
        var clean = Regex.Replace(text.Trim(), @"[,;]+", " ");
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        if (clean.Length > 64) return VerbalApprovalKind.None;

        // Always evaluate denials/negations first.
        if (DenyRx.IsMatch(clean)) return VerbalApprovalKind.Deny;

        // Refuse ambiguous hedged phrases ("yes wait no", "maybe ok", "not sure approve").
        if (NegationGuardRx.IsMatch(clean)) return VerbalApprovalKind.None;

        return ApproveRx.IsMatch(clean) ? VerbalApprovalKind.Approve : VerbalApprovalKind.None;
    }
}
