namespace NanoSky.Models;

/// <summary>Explicit agent lifecycle states per product build specification section 8.</summary>
public enum AgentState
{
    Idle,
    Initializing,
    Ready,
    Understanding,
    Planning,
    AwaitingApproval,
    Executing,
    Observing,
    Verifying,
    Paused,
    Cancelling,
    Completed,
    Failed,
    Stopped
}

public static class AgentStateDisplay
{
    public static (string Label, string AccentHex) Describe(AgentState state, bool micActive = false) => state switch
    {
        AgentState.Idle => ("Ready", "#22C55E"),
        AgentState.Initializing => ("Starting", "#38BDF8"),
        AgentState.Ready => micActive ? ("Listening", "#F43F5E") : ("Ready", "#22C55E"),
        AgentState.Understanding => ("Understanding", "#38BDF8"),
        AgentState.Planning => ("Planning", "#818CF8"),
        AgentState.AwaitingApproval => ("Needs approval", "#F59E0B"),
        AgentState.Executing => ("Acting", "#06B6D4"),
        AgentState.Observing => ("Observing", "#38BDF8"),
        AgentState.Verifying => ("Checking", "#A78BFA"),
        AgentState.Paused => ("Paused", "#EAB308"),
        AgentState.Cancelling => ("Stopping", "#F97316"),
        AgentState.Completed => ("Completed", "#22C55E"),
        AgentState.Failed => ("Error", "#EF4444"),
        AgentState.Stopped => ("Stopped", "#F97316"),
        _ => ("Ready", "#22C55E")
    };
}

public enum PlanStepStatus
{
    Pending,
    Running,
    AwaitingApproval,
    Verified,
    Failed,
    Skipped,
    Cancelled
}

/// <summary>Structured plan step per product spec section 4.4.</summary>
public sealed record PlanStep(
    string StepId,
    string Objective,
    string ExpectedWindow,
    string ProposedAction,
    string ExpectedPostcondition,
    RiskLevel Risk,
    string VerificationMethod,
    string RecoveryStrategy,
    PlanStepStatus Status = PlanStepStatus.Pending,
    string? OutcomeNote = null);

public sealed record TaskPlan(
    string TaskId,
    string Goal,
    int PlanVersion,
    DateTime CreatedUtc,
    IReadOnlyList<PlanStep> Steps);

public sealed record ActivityEntry(
    DateTime TimestampUtc,
    string TaskId,
    string Kind,
    string Summary,
    AgentState State,
    RiskLevel? Risk = null,
    bool? Verified = null,
    long? LatencyMs = null);

public sealed record VerificationInput(
    string ActionType,
    byte[]? BeforeSignature,
    byte[]? AfterSignature,
    bool ScreenChanged,
    string? WindowBefore,
    string? WindowAfter,
    bool UnexpectedModalDetected,
    string? ModalDescription,
    string? ExpectedResult);

public sealed record VerificationResult(
    bool Verified,
    bool ScreenChanged,
    bool UnexpectedModal,
    string Summary,
    bool ShouldPauseForModal = false);
