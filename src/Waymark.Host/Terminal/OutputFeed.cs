using Waymark.Core.Commands;
using Waymark.Host.Ui;

namespace Waymark.Host.Terminal;

/// <summary>
/// The output of one run as a view shows it: the text stored when the view read it, then each chunk that arrives live, once and in order.
/// Chunks that arrive while the stored text is being read are kept and added after it, so no line is lost or drawn twice.
/// Every view of command output (the Console, the terminal under the Home line, the run inside a call's details) reads through one.
/// Not thread safe; use it from one component, whose renderer runs its events one at a time.
/// </summary>
public sealed class OutputFeed
{
    private readonly List<CommandOutputChunk> _early = [];
    private long _loading;
    private long _lastSeq;
    private bool _followsClears;

    /// <summary>The output as it is shown now.</summary>
    public AnsiBuffer Buffer { get; private set; } = new();

    /// <summary>The run whose live chunks are drawn; null when none is shown.</summary>
    public long? RunId { get; private set; }

    /// <summary>Starts reading a run: its chunks are kept from now until <see cref="End"/>, to be added after the stored text. 0 keeps none.</summary>
    public void Begin(long runId)
    {
        _loading = runId;
        _early.Clear();
    }

    /// <summary>
    /// Shows a run: the stored text up to <paramref name="seq"/>, then the kept chunks after it. A terminal (<paramref name="followsClears"/>)
    /// starts again after the last line that says Claude cleared it, as a cleared terminal on screen would.
    /// </summary>
    public void Show(long? runId, string? text, long seq, bool followsClears)
    {
        var buffer = new AnsiBuffer();
        var stored = text ?? string.Empty;
        buffer.Write(followsClears ? TerminalView.AfterClear(stored) ?? stored : stored);
        if (runId is { } id)
        {
            foreach (var chunk in _early.Where(c => c.RunId == id && c.Seq > seq).OrderBy(c => c.Seq))
            {
                buffer.Write(chunk.Text);
                seq = chunk.Seq;
            }
        }

        Buffer = buffer;
        RunId = runId;
        _lastSeq = seq;
        _followsClears = followsClears;
    }

    /// <summary>Ends a read and drops the chunks it kept. Call it only for the newest read, so an older one cannot cut a newer one's chunks off.</summary>
    public void End()
    {
        _loading = 0;
        _early.Clear();
    }

    /// <summary>Shows nothing until the next <see cref="Show"/>.</summary>
    public void Clear()
    {
        Buffer = new AnsiBuffer();
        RunId = null;
        _lastSeq = 0;
    }

    /// <summary>Takes a live chunk: kept while its run is being read, drawn when it is the shown run's next output. True when the output shown changed.</summary>
    public bool Accept(CommandOutputChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (_loading != 0 && chunk.RunId == _loading)
        {
            _early.Add(chunk);
            return false;
        }

        if (RunId != chunk.RunId || chunk.Seq <= _lastSeq)
        {
            return false;
        }

        var text = chunk.Text;
        if (_followsClears && TerminalView.AfterClear(text) is { } rest)
        {
            Buffer = new AnsiBuffer();
            text = rest;
        }

        Buffer.Write(text);
        _lastSeq = chunk.Seq;
        return true;
    }
}
