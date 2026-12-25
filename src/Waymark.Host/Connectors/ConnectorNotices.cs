using System.Collections.Concurrent;
using ModelContextProtocol.Protocol;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Events;

namespace Waymark.Host.Connectors;

/// <summary>
/// Tells a client that is in the middle of a chat what changed about the connected apps (one connected, signed out or disconnected, an agent of one
/// added, renamed, switched or opened up), as at most one line after its next tool call. The overview has the whole list; a client that calls for
/// the first time already read it.
/// </summary>
public sealed class ConnectorNotices : IDisposable
{
    private const string Unknown = "unknown";
    private readonly IConnectorStore _store;
    private readonly IAgentStore _agents;
    private readonly ILogger<ConnectorNotices> _logger;
    private readonly ConcurrentDictionary<string, long> _told = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _subscriptions = [];
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Told> _lines = [];
    private long _latest;

    public ConnectorNotices(IConnectorStore store, IAgentStore agents, IEventBus events, ILogger<ConnectorNotices> logger)
    {
        ArgumentNullException.ThrowIfNull(events);
        _store = store;
        _agents = agents;
        _logger = logger;
        // What is there now is no news: without it the first switched tool after a start would be announced as a change.
        Ready = NoteAsync(asNews: false);
        _subscriptions.Add(events.Subscribe<ConnectorsChanged>(async _ => await NoteAfterStartAsync()));
        _subscriptions.Add(events.Subscribe<AgentsChanged>(async _ => await NoteAfterStartAsync()));
    }

    /// <summary>Ends once what was connected at the start is known.</summary>
    internal Task Ready { get; }

    /// <summary>Adds at most one line to the result. Returns the text added, or null.</summary>
    public string? AfterCall(CallToolResult result, string? client)
    {
        ArgumentNullException.ThrowIfNull(result);
        var key = string.IsNullOrWhiteSpace(client) ? Unknown : client;
        lock (_gate)
        {
            var seen = _told.GetOrAdd(key, _latest);
            var fresh = _lines.Values.Where(line => line.Seq > seen).OrderBy(line => line.Seq).Select(line => line.Text).ToList();
            _told[key] = _latest;
            if (fresh.Count == 0)
            {
                return null;
            }

            var text = "🔌 Connected apps changed. " + string.Join(" ", fresh);
            result.Content.Add(new TextContentBlock { Text = text });
            return text;
        }
    }

    public void Dispose() => _subscriptions.ForEach(subscription => subscription.Dispose());

    private async Task NoteAfterStartAsync()
    {
        await Ready.ConfigureAwait(false);
        await NoteAsync(asNews: true).ConfigureAwait(false);
    }

    // Reads all of them: an agent's change does not say whose connector it is, and a deleted one can no longer be asked.
    private async Task NoteAsync(bool asNews)
    {
        try
        {
            var connected = (await _store.ListAsync(CancellationToken.None).ConfigureAwait(false)).Where(connector => connector.State != ConnectorState.Disconnected).ToList();
            var agents = ConnectorTelling.AgentsOf(await _agents.ListAsync(CancellationToken.None).ConfigureAwait(false));
            var now = connected.ToDictionary(
                connector => connector.Id,
                connector => (Names: string.Join(", ", agents[connector.Id].Select(agent => agent.Name)), Text: string.Join(" ", agents[connector.Id].Select(agent => ConnectorRules.ToldLine(connector, agent)))));
            lock (_gate)
            {
                foreach (var (id, (names, text)) in now)
                {
                    Note(id, names, text, asNews);
                }

                foreach (var (id, gone) in _lines.Where(line => !now.ContainsKey(line.Key)).ToList())
                {
                    Note(id, gone.Names, $"{gone.Names}: no longer connected.", asNews);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A change of the connected apps could not be noted for the clients");
        }
    }

    // Only a text that differs is news: a tool the owner switched changes nothing Claude is told.
    private void Note(long id, string names, string text, bool asNews)
    {
        if (!_lines.TryGetValue(id, out var last) || !string.Equals(last.Text, text, StringComparison.Ordinal))
        {
            _lines[id] = new Told(asNews ? ++_latest : 0, names, text);
        }
    }

    private sealed record Told(long Seq, string Names, string Text);
}
