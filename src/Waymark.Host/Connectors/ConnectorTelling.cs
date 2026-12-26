using System.Globalization;
using System.Text;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Edge;
using Waymark.Host.Ui;

namespace Waymark.Host.Connectors;

/// <summary>
/// What Claude is told about the connected apps, from what is stored now, and which others the owner could add. A failure leaves it out rather than
/// failing the guide or the tool list.
/// </summary>
/// <param name="catalog">The apps this Waymark ships; without it none is suggested.</param>
/// <param name="readiness">Knows whether the agents can work; without it nothing is said about that.</param>
public sealed class ConnectorTelling(
    IConnectorStore store, IAgentStore agents, ILogger<ConnectorTelling> logger, ConnectorCatalog? catalog = null, EdgeOptions? edge = null, AgentReadiness? readiness = null)
{
    /// <summary>The block of the overview: one line per agent of a connected app, then the apps the owner could add; empty when there is neither.</summary>
    public async Task<string> OverviewAsync(CancellationToken ct)
    {
        if (await RowsAsync(ct) is not { } rows)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        if (rows.Count > 0)
        {
            text.Append("- Connected apps. You have no tools for these: ask an agent of the app with agents(action='run', agent='<name>', prompt='...'), and go on in its conversation. When an app has several, pick the one whose line fits; they work at the same time:");
            foreach (var (connector, agent) in rows)
            {
                text.AppendLine().Append("  - ").Append(ConnectorRules.ToldLine(connector, agent));
            }

            if (await LacksKeyAsync(rows, ct))
            {
                text.AppendLine().Append("  They cannot work yet: the owner has not saved a model provider key on Waymark's Setup page. A task you give them waits until then, so tell the owner instead of waiting for it.");
            }
        }

        var connected = rows.Select(row => row.Connector.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var others = (catalog?.Manifests ?? []).Where(manifest => !connected.Contains(manifest.Id)).ToList();
        if (edge is not null && others.Count > 0)
        {
            if (text.Length > 0)
            {
                text.AppendLine();
            }

            // One line for each that runs here, because nothing else gives Claude a browser or a phone; the documentation sources by name.
            var page = string.Create(CultureInfo.InvariantCulture, $"http://localhost:{edge.AdminPort}/");
            text.Append($"- Apps the owner can add with one click; you cannot. When a task needs one, say which and why, and give the link {page}{ConnectorLinks.Connect(string.Empty)}<id>. You are told when it is connected:");
            foreach (var manifest in others.Where(manifest => manifest.Local is not null))
            {
                text.AppendLine().Append("  - ").Append(manifest.Id).Append(": ").Append(manifest.Does);
            }

            if (others.Where(manifest => manifest.Local is null).Select(manifest => $"{manifest.Id} ({manifest.Line})").ToList() is { Count: > 0 } sources)
            {
                text.AppendLine().Append("  - to read and search: ").AppendJoin(", ", sources);
            }
        }

        return text.ToString();
    }

    /// <summary>One sentence for the agents tool's description; empty when nothing is connected.</summary>
    public async Task<string> SentenceAsync(CancellationToken ct)
    {
        var on = (await RowsAsync(ct) ?? []).Where(row => row.Agent.Settings.Enabled && row.Connector.State == ConnectorState.Connected).Select(row => $"{row.Agent.Name} ({row.Connector.Name})").ToList();
        return on.Count == 0 ? string.Empty : $"\nCONNECTED APPS, each through its own agents: {string.Join(", ", on)}. You have no other tools for them.";
    }

    // One key serves all of them today; as soon as one can work, its line says enough and the agents tool names what holds up another.
    private async Task<bool> LacksKeyAsync(IReadOnlyList<(Connector Connector, AgentDefinition Agent)> rows, CancellationToken ct)
    {
        if (readiness is null)
        {
            return false;
        }

        try
        {
            var missing = false;
            foreach (var row in rows.Where(row => row.Agent.Settings.Enabled && row.Connector.State == ConnectorState.Connected))
            {
                if (await readiness.HoldAsync(row.Agent, 0, ct) is not { Fix: AgentHoldFix.AddKey })
                {
                    return false;
                }

                missing = true;
            }

            return missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Whether the agents of connected apps have a provider key could not be read for the clients");
            return false;
        }
    }

    // Null when they could not be read: then nothing is suggested either, because it may be connected already.
    private async Task<IReadOnlyList<(Connector Connector, AgentDefinition Agent)>?> RowsAsync(CancellationToken ct)
    {
        try
        {
            var connected = (await store.ListAsync(ct)).Where(connector => connector.State != ConnectorState.Disconnected).ToList();
            if (connected.Count == 0)
            {
                return [];
            }

            var byConnector = AgentsOf(await agents.ListAsync(ct));
            return [.. connected.SelectMany(connector => byConnector[connector.Id].Select(agent => (connector, agent)))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The connected apps could not be read for the clients");
            return null;
        }
    }

    /// <summary>The agents of each connector, its main one first.</summary>
    internal static ILookup<long, AgentDefinition> AgentsOf(IReadOnlyList<AgentDefinition> all) =>
        all.Where(agent => agent.IsConnector).OrderBy(agent => agent.IsConnectorMain ? 0 : 1).ThenBy(agent => agent.Name, StringComparer.Ordinal).ToLookup(agent => agent.ConnectorId!.Value);
}
