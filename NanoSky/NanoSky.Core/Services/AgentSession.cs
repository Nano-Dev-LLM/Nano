using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// State of an active agent session/task: goal, structured plan, activity log, bounded history,
/// and mid-run user redirects or clarification answers.
/// </summary>
public sealed class AgentSession
{
    private readonly object _lock = new();
    private readonly List<string> _redirects = new();
    private readonly List<string> _history = new();
    private readonly List<ActivityEntry> _activities = new();
    private TaskPlan? _plan;

    public string TaskId { get; }
    public string Goal { get; }
    public CancellationTokenSource? TurnCts { get; set; }

    public AgentSession(string goal, string? taskId = null)
    {
        Goal = goal;
        TaskId = string.IsNullOrWhiteSpace(taskId) ? Guid.NewGuid().ToString("N")[..10] : taskId;
    }

    public bool HasRedirects { get { lock (_lock) return _redirects.Count > 0; } }
    public TaskPlan? CurrentPlan { get { lock (_lock) return _plan; } }

    public void UpdatePlan(TaskPlan plan) { lock (_lock) _plan = plan; }

    /// <summary>Typed, spoken, drawn, or JS-popup redirect: queued, and in-flight model call is cancelled immediately.</summary>
    public void Redirect(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_lock) _redirects.Add(text.Trim());
        try { TurnCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public List<string> DrainRedirects()
    {
        lock (_lock) { var l = new List<string>(_redirects); _redirects.Clear(); return l; }
    }

    public void Requeue(IEnumerable<string> items)
    {
        lock (_lock) _redirects.InsertRange(0, items);
    }

    public void AddHistory(string line)
    {
        lock (_lock)
        {
            var safe = ActionLog.RedactSecrets(line);
            _history.Add(safe.Length > 160 ? safe[..160] : safe);
            if (_history.Count > 40) _history.RemoveRange(0, _history.Count - 40);
        }
    }

    public void AddActivity(ActivityEntry entry)
    {
        lock (_lock)
        {
            _activities.Add(entry);
            if (_activities.Count > 120) _activities.RemoveRange(0, _activities.Count - 120);
        }
    }

    public IReadOnlyList<ActivityEntry> GetActivities()
    {
        lock (_lock) return _activities.ToList();
    }

    public IReadOnlyList<string> RecentHistory(int max = 10)
    {
        lock (_lock) return _history.Skip(Math.Max(0, _history.Count - max)).ToList();
    }

    public void ResetContext()
    {
        lock (_lock)
        {
            _redirects.Clear();
            _history.Clear();
            _activities.Clear();
            _plan = null;
        }
    }
}
