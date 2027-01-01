using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Thread-safe agent lifecycle state machine per spec section 8.
/// Enforces invariants: no action executes while Stopped/Idle/Paused/Cancelling,
/// user takeover invalidates stale plans, and task/plan versions prevent replay.
/// </summary>
public sealed class AgentStateMachine
{
    private readonly object _lock = new();
    private AgentState _state = AgentState.Idle;
    private string _currentTaskId = string.Empty;
    private int _planVersion;
    private bool _planInvalidated;
    private AgentState _stateBeforePause = AgentState.Ready;

    public event Action<AgentState, AgentState, string>? StateChanged;

    public AgentState State { get { lock (_lock) return _state; } }
    public string CurrentTaskId { get { lock (_lock) return _currentTaskId; } }
    public int PlanVersion { get { lock (_lock) return _planVersion; } }
    public bool IsPlanInvalidated { get { lock (_lock) return _planInvalidated; } }

    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _state is AgentState.Understanding or AgentState.Planning or AgentState.AwaitingApproval
                    or AgentState.Executing or AgentState.Observing or AgentState.Verifying;
            }
        }
    }

    /// <summary>Invariant check immediately before dispatching any desktop action.</summary>
    public bool CanExecuteAction(string? taskId, int? expectedPlanVersion, out string? refusalReason)
    {
        lock (_lock)
        {
            if (_state is AgentState.Stopped or AgentState.Cancelling or AgentState.Idle or AgentState.Ready or AgentState.Completed or AgentState.Failed)
            {
                refusalReason = $"Cannot execute action while agent state is {_state}.";
                return false;
            }
            if (_state == AgentState.Paused)
            {
                refusalReason = "Agent is paused. Resume before acting.";
                return false;
            }
            if (_state == AgentState.AwaitingApproval)
            {
                refusalReason = "Action is still awaiting explicit user approval.";
                return false;
            }
            if (_planInvalidated)
            {
                refusalReason = "Plan was invalidated after user takeover; re-observe and re-plan first.";
                return false;
            }
            if (!string.IsNullOrEmpty(taskId) && !string.Equals(taskId, _currentTaskId, StringComparison.Ordinal))
            {
                refusalReason = "Action belongs to a stale or cancelled task.";
                return false;
            }
            if (expectedPlanVersion.HasValue && expectedPlanVersion.Value != _planVersion)
            {
                refusalReason = "Action belongs to a superseded plan version.";
                return false;
            }
            refusalReason = null;
            return true;
        }
    }

    public string BeginTask(string? taskId = null)
    {
        AgentState prev;
        string tid;
        lock (_lock)
        {
            prev = _state;
            tid = string.IsNullOrWhiteSpace(taskId) ? Guid.NewGuid().ToString("N")[..10] : taskId;
            _currentTaskId = tid;
            _planVersion++;
            _planInvalidated = false;
            _state = AgentState.Understanding;
        }
        Notify(prev, AgentState.Understanding, $"Task {tid} started");
        return tid;
    }

    public int RefreshPlan()
    {
        lock (_lock)
        {
            _planVersion++;
            _planInvalidated = false;
            return _planVersion;
        }
    }

    public bool Transition(AgentState next, string reason = "")
    {
        AgentState prev;
        lock (_lock)
        {
            if (_state == next) return true;
            if (!IsLegalTransition(_state, next)) return false;
            prev = _state;
            _state = next;
        }
        Notify(prev, next, reason);
        return true;
    }

    public bool Pause(string reason = "Paused by user")
    {
        AgentState prev;
        lock (_lock)
        {
            if (_state is AgentState.Idle or AgentState.Ready or AgentState.Completed or AgentState.Stopped or AgentState.Failed or AgentState.Paused)
                return false;
            prev = _state;
            _stateBeforePause = prev;
            _state = AgentState.Paused;
        }
        Notify(prev, AgentState.Paused, reason);
        return true;
    }

    public bool TryResume(bool contextStillValid, string reason = "Resumed by user")
    {
        AgentState prev;
        AgentState target;
        lock (_lock)
        {
            if (_state != AgentState.Paused) return false;
            prev = _state;
            // If user changed the desktop while paused, reconcile via Observing/Planning rather than blindly continuing.
            if (!contextStillValid || _planInvalidated)
            {
                _planInvalidated = false;
                _planVersion++;
                target = AgentState.Observing;
            }
            else
            {
                target = _stateBeforePause is AgentState.Executing or AgentState.Verifying ? AgentState.Observing : _stateBeforePause;
            }
            _state = target;
        }
        Notify(prev, target, reason);
        return true;
    }

    public void OnUserTakeover(string reason = "User took manual control")
    {
        AgentState prev;
        lock (_lock)
        {
            prev = _state;
            _planInvalidated = true;
            _planVersion++;
            _state = AgentState.Paused;
            _stateBeforePause = AgentState.Observing;
        }
        Notify(prev, AgentState.Paused, reason);
    }

    public void Stop(string reason = "Stopped by user")
    {
        AgentState prev;
        lock (_lock)
        {
            prev = _state;
            _planInvalidated = true;
            _planVersion++;
            _currentTaskId = string.Empty;
            _state = AgentState.Cancelling;
        }
        Notify(prev, AgentState.Cancelling, reason);
        lock (_lock) _state = AgentState.Stopped;
        Notify(AgentState.Cancelling, AgentState.Stopped, reason);
    }

    public void ResetToReady(string reason = "Ready")
    {
        AgentState prev;
        lock (_lock)
        {
            prev = _state;
            _currentTaskId = string.Empty;
            _planInvalidated = false;
            _state = AgentState.Ready;
        }
        Notify(prev, AgentState.Ready, reason);
    }

    private static bool IsLegalTransition(AgentState from, AgentState to)
    {
        // Any state can cancel, fail, pause, or reset to Ready/Idle.
        if (to is AgentState.Cancelling or AgentState.Failed or AgentState.Stopped or AgentState.Paused or AgentState.Ready or AgentState.Idle)
            return true;

        return (from, to) switch
        {
            (AgentState.Idle, AgentState.Initializing) => true,
            (AgentState.Initializing, AgentState.Ready) => true,
            (AgentState.Ready, AgentState.Understanding) => true,
            (AgentState.Ready, AgentState.Observing) => true,
            (AgentState.Understanding, AgentState.Planning) => true,
            (AgentState.Understanding, AgentState.Observing) => true,
            (AgentState.Understanding, AgentState.Executing) => true,
            (AgentState.Understanding, AgentState.Completed) => true,
            (AgentState.Planning, AgentState.AwaitingApproval) => true,
            (AgentState.Planning, AgentState.Executing) => true,
            (AgentState.Planning, AgentState.Observing) => true,
            (AgentState.Planning, AgentState.Completed) => true,
            (AgentState.AwaitingApproval, AgentState.Executing) => true,
            (AgentState.AwaitingApproval, AgentState.Planning) => true,
            (AgentState.Executing, AgentState.AwaitingApproval) => true,
            (AgentState.Executing, AgentState.Observing) => true,
            (AgentState.Executing, AgentState.Verifying) => true,
            (AgentState.Executing, AgentState.Completed) => true,
            (AgentState.Observing, AgentState.AwaitingApproval) => true,
            (AgentState.Observing, AgentState.Verifying) => true,
            (AgentState.Observing, AgentState.Planning) => true,
            (AgentState.Observing, AgentState.Understanding) => true,
            (AgentState.Observing, AgentState.Executing) => true,
            (AgentState.Verifying, AgentState.Planning) => true,
            (AgentState.Verifying, AgentState.Observing) => true,
            (AgentState.Verifying, AgentState.Executing) => true,
            (AgentState.Verifying, AgentState.Completed) => true,
            (AgentState.Paused, AgentState.Observing) => true,
            (AgentState.Paused, AgentState.Planning) => true,
            (AgentState.Completed, AgentState.Understanding) => true,
            (AgentState.Stopped, AgentState.Understanding) => true,
            (AgentState.Failed, AgentState.Understanding) => true,
            _ => false
        };
    }

    private void Notify(AgentState from, AgentState to, string reason)
    {
        if (from != to) StateChanged?.Invoke(from, to, reason);
    }
}
