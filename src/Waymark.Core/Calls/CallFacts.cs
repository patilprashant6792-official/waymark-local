using Waymark.Core.Security;

namespace Waymark.Core.Calls;

/// <summary>
/// What a tool learns about its own call while it runs and the audit row should keep: that a rule refused it (a blocked path, an operation
/// switched off), what it read (a file, a terminal, a package) and which command run it started. The tool pipeline opens a recorder around every
/// tool call; code deep inside a tool reports through the static methods here without taking a dependency. Outside a tool call (indexing,
/// background work) and after the call ended, every report is ignored.
/// A refusal of one entry of a batch (one file of file_write) marks the whole call: the audit row then says Refused with that reason, so the owner
/// sees that a rule stopped something.
/// </summary>
public static class CallFacts
{
    private static readonly AsyncLocal<CallFactsRecorder?> Current = new();

    /// <summary>
    /// Starts recording for the call running on this async flow. Dispose the recorder when the call ends. <paramref name="onRunId"/>, when given,
    /// hears the run id the moment the tool reports it, so a live view can link the call to its command before the call returns;
    /// <paramref name="onAgentTask"/> likewise hears each agent task the call gave, follows or stops.
    /// </summary>
    public static CallFactsRecorder Begin(Action<long>? onRunId = null, Action<long>? onAgentTask = null)
    {
        var recorder = new CallFactsRecorder(Current.Value, onRunId, onAgentTask);
        Current.Value = recorder;
        return recorder;
    }

    /// <summary>A rule refused the call (or an entry of it); the reason is what the caller is told. The first reason is kept.</summary>
    public static void MarkRefused(string reason) => Current.Value?.MarkRefused(reason);

    /// <summary>What the call read or acted on: a workspace-relative file, a terminal name or 'ecosystem:package@version'. The first is kept.</summary>
    public static void SetSource(string source) => Current.Value?.SetSource(source);

    /// <summary>The command run the call created. The first is kept.</summary>
    public static void SetRunId(long runId) => Current.Value?.SetRunId(runId);

    /// <summary>An agent's task the call is about. A call can name several: the audit row keeps the first, the live view follows them all.</summary>
    public static void AddAgentTask(long taskId) => Current.Value?.AddAgentTask(taskId);

    /// <summary>
    /// For an exception a tool turns into its answer: marks the call refused when the access rules refused a path. Returns the message, so the
    /// tool can pass it on as it did.
    /// </summary>
    public static string NoteRefusal(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is FileAccessDeniedException)
        {
            MarkRefused(ex.Message);
        }

        return ex.Message;
    }

    internal static void End(CallFactsRecorder recorder)
    {
        if (ReferenceEquals(Current.Value, recorder))
        {
            Current.Value = recorder.Previous;
        }
    }
}

/// <summary>The facts of one tool call. Safe to report from several threads of the same call; reports after <see cref="Dispose"/> are ignored.</summary>
public sealed class CallFactsRecorder : IDisposable
{
    /// <summary>Longest source kept; the audit column holds no more.</summary>
    public const int MaxSourceChars = 200;

    /// <summary>Longest refusal reason kept.</summary>
    public const int MaxReasonChars = 500;

    private readonly Lock _gate = new();
    private string? _refused;
    private string? _source;
    private long? _runId;
    private long? _agentTask;
    private bool _closed;
    private readonly Action<long>? _onRunId;
    private readonly Action<long>? _onAgentTask;

    internal CallFactsRecorder(CallFactsRecorder? previous, Action<long>? onRunId = null, Action<long>? onAgentTask = null)
    {
        Previous = previous;
        _onRunId = onRunId;
        _onAgentTask = onAgentTask;
    }

    internal CallFactsRecorder? Previous { get; }

    public string? RefusedReason
    {
        get
        {
            lock (_gate)
            {
                return _refused;
            }
        }
    }

    public string? Source
    {
        get
        {
            lock (_gate)
            {
                return _source;
            }
        }
    }

    public long? RunId
    {
        get
        {
            lock (_gate)
            {
                return _runId;
            }
        }
    }

    /// <summary>The first agent's task the call was about.</summary>
    public long? AgentTask
    {
        get
        {
            lock (_gate)
            {
                return _agentTask;
            }
        }
    }

    internal void MarkRefused(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        var text = reason.Trim();
        text = text.Length > MaxReasonChars ? text[..MaxReasonChars] : text;
        lock (_gate)
        {
            if (!_closed)
            {
                _refused ??= text;
            }
        }
    }

    internal void SetSource(string source)
    {
        var text = Cut(source);
        if (text is null)
        {
            return;
        }

        lock (_gate)
        {
            if (!_closed)
            {
                _source ??= text;
            }
        }
    }

    internal void SetRunId(long runId)
    {
        if (runId <= 0)
        {
            return;
        }

        Action<long>? tell;
        lock (_gate)
        {
            if (_closed || _runId is not null)
            {
                return;
            }

            _runId = runId;
            tell = _onRunId;
        }

        Tell(tell, runId);
    }

    internal void AddAgentTask(long taskId)
    {
        lock (_gate)
        {
            if (_closed || taskId <= 0)
            {
                return;
            }

            _agentTask ??= taskId;
        }

        Tell(_onAgentTask, taskId);
    }

    // Outside the lock: the listener (the live item of the call) raises its own change event.
    private static void Tell(Action<long>? listener, long id)
    {
        try
        {
            listener?.Invoke(id);
        }
        catch (Exception)
        {
            // A listener that fails must never fail the tool that reported it.
        }
    }

    /// <summary>A source on one line, cut to <see cref="MaxSourceChars"/>; null for an empty one.</summary>
    public static string? Cut(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        var text = source.Trim().ReplaceLineEndings(" ");
        if (text.Length <= MaxSourceChars)
        {
            return text;
        }

        var cut = char.IsHighSurrogate(text[MaxSourceChars - 1]) ? MaxSourceChars - 1 : MaxSourceChars;
        return text[..cut];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
        }

        CallFacts.End(this);
    }
}
