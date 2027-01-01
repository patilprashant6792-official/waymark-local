namespace Waymark.Core.LiveFeed;

/// <summary>
/// One thing that is happening right now. For a tool call, <see cref="Tool"/>, <see cref="Purpose"/> and <see cref="Workspace"/> say what Claude asked
/// for, and <see cref="RunId"/> is the command run the call created once it created one (a held command, a build), so the Home line can show the
/// call from the moment it arrives instead of when it returns.
/// </summary>
public sealed record ActivityItem(long Id, LogKind Kind, string Label, DateTimeOffset StartedUtc)
{
    public string? Tool { get; init; }

    public string? Purpose { get; init; }

    public string? Workspace { get; init; }

    public long? RunId { get; init; }

    /// <summary>For a call without a reason: what it asked for, described from its arguments.</summary>
    public string? Intent { get; init; }

    /// <summary>The agents' tasks the call gave, follows or stops, as soon as it knows them.</summary>
    public IReadOnlyList<long> AgentTasks { get; init; } = [];

    /// <summary>The client that called, as its audit row will name it; for a command, the one that asked for it.</summary>
    public string? Actor { get; init; }
}

/// <summary>
/// What is in flight at this moment: running tool calls and command runs that wait, queue or run. An item exists only while the work does;
/// nothing is kept afterwards and nothing is written anywhere.
/// </summary>
public sealed class LiveActivity(TimeProvider time)
{
    private const int MaxLabelChars = 400;

    private readonly Lock _gate = new();
    private readonly Dictionary<long, ActivityItem> _items = [];
    private long _last;

    /// <summary>Raised after an item started, changed its label or ended. Handlers run on the thread of the work; pages must marshal.</summary>
    public event Action? Changed;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public IReadOnlyList<ActivityItem> Current()
    {
        lock (_gate)
        {
            return _items.Values.OrderBy(item => item.Id).ToList();
        }
    }

    /// <summary>Starts an item. Dispose the result when the work ends.</summary>
    public ActivityScope Begin(LogKind kind, string label, string? actor = null) => Start(new ActivityItem(0, kind, label, default) { Actor = actor });

    /// <summary>
    /// Starts the item of one tool call: its tool, the reason Claude gave, the workspace it names, and for a call without a reason what it asked
    /// for (described from its arguments), and the client that called. Dispose the result when the call ends.
    /// </summary>
    public ActivityScope BeginCall(string tool, string? purpose, string? workspace, string? intent = null, string? actor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        var reason = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim();
        return Start(new ActivityItem(0, LogKind.Tool, reason is null ? tool : $"{tool}  why: {reason}", default)
        {
            Tool = tool,
            Purpose = reason is null ? null : Cut(reason),
            Workspace = string.IsNullOrWhiteSpace(workspace) ? null : workspace.Trim(),
            Intent = reason is null && !string.IsNullOrWhiteSpace(intent) ? Cut(intent.Trim()) : null,
            Actor = actor,
        });
    }

    private ActivityScope Start(ActivityItem template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template.Label);
        long id;
        lock (_gate)
        {
            id = ++_last;
            _items[id] = template with { Id = id, Label = Cut(template.Label), StartedUtc = time.GetUtcNow() };
        }

        RaiseChanged();
        return new ActivityScope(this, id);
    }

    internal void AttachRun(long id, long runId)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out var item) || item.RunId is not null)
            {
                return;
            }

            _items[id] = item with { RunId = runId };
        }

        RaiseChanged();
    }

    internal void AttachAgentTask(long id, long taskId)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out var item) || item.AgentTasks.Contains(taskId))
            {
                return;
            }

            _items[id] = item with { AgentTasks = [.. item.AgentTasks, taskId] };
        }

        RaiseChanged();
    }

    internal void Rename(long id, string label)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out var item))
            {
                return;
            }

            _items[id] = item with { Label = Cut(label) };
        }

        RaiseChanged();
    }

    internal void End(long id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _items.Remove(id);
        }

        if (removed)
        {
            RaiseChanged();
        }
    }

    private static string Cut(string label) => label.Length <= MaxLabelChars ? label : label[..MaxLabelChars] + "...";

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A page that fails to redraw must never break the work it shows.
        }
    }
}

/// <summary>The handle of one running item. Disposing it ends the item; disposing twice is harmless.</summary>
public sealed class ActivityScope : IDisposable
{
    private readonly LiveActivity _owner;
    private readonly long _id;
    private int _ended;

    internal ActivityScope(LiveActivity owner, long id)
    {
        _owner = owner;
        _id = id;
    }

    public void Update(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (Volatile.Read(ref _ended) == 0)
        {
            _owner.Rename(_id, label);
        }
    }

    /// <summary>Links the item to the command run its call created; the first run is kept.</summary>
    public void AttachRun(long runId)
    {
        if (runId > 0 && Volatile.Read(ref _ended) == 0)
        {
            _owner.AttachRun(_id, runId);
        }
    }

    /// <summary>Links the item to an agent's task its call is about; a call can be about several.</summary>
    public void AttachAgentTask(long taskId)
    {
        if (taskId > 0 && Volatile.Read(ref _ended) == 0)
        {
            _owner.AttachAgentTask(_id, taskId);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
        {
            _owner.End(_id);
        }
    }
}
