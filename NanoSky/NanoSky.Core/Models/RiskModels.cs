namespace NanoSky.Models;

/// <summary>Four-tier risk classification per product spec section 5.1.</summary>
public enum RiskLevel
{
    Low = 0,
    Moderate = 1,
    High = 2,
    Critical = 3
}

public enum PolicyOutcome
{
    Allow,
    RequireApproval,
    Block
}

public sealed record PolicyDecision(
    PolicyOutcome Outcome,
    RiskLevel Risk,
    bool Reversible,
    IReadOnlyList<string> Reasons,
    string TargetSummary);

/// <summary>Structured approval prompt payload per product spec sections 5.2 and 13.3.</summary>
public sealed record ApprovalRequest(
    string RequestId,
    string TaskId,
    string ActionType,
    string ActionDescription,
    string TargetApplication,
    string TargetControl,
    string? RecipientOrDestination,
    string? DataAffected,
    RiskLevel Risk,
    bool Reversible,
    IReadOnlyList<string> Reasons,
    string Fingerprint,
    DateTime CreatedUtc,
    TimeSpan ExpiresIn);

/// <summary>Single-use, content-bound approval token that expires on timeout or target/content drift.</summary>
public sealed record ApprovalToken(
    string TokenId,
    string TaskId,
    string ActionType,
    string Fingerprint,
    DateTime IssuedUtc,
    DateTime ExpiresUtc);

public sealed record ApprovalEvaluation(
    bool Approved,
    bool Modified,
    string? UserInstruction = null,
    ApprovalToken? Token = null);
