using Waymark.Core.Agents;

namespace Waymark.Core.Connectors;

/// <summary>Connectors, their tools and their encrypted sign-ins. A read of connectors or tools never returns a secret.</summary>
public interface IConnectorStore
{
    Task<IReadOnlyList<Connector>> ListAsync(CancellationToken ct);

    Task<Connector?> GetAsync(long id, CancellationToken ct);

    Task<Connector?> GetBySlugAsync(string slug, CancellationToken ct);

    /// <summary>The tools of an agent's connector with that agent's choices; empty for an agent that has none.</summary>
    Task<IReadOnlyList<ConnectorTool>> ListToolsAsync(long agentId, CancellationToken ct);

    /// <summary>
    /// Saves a connection and its main agent in one write. A connector with the same slug is taken over (reconnected): its tools and sign-in are
    /// replaced, and its agents keep the owner's model and limits. Null when another agent already has the main agent's name.
    /// </summary>
    Task<Connector?> ConnectAsync(NewConnection connection, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Adds an agent to a connected app. The id is null when the name is taken or the app is no longer connected.
    /// </summary>
    /// <param name="tools">The app's tools with this agent's first choices.</param>
    Task<long?> AddAgentAsync(long connectorId, AgentSettings settings, ConnectorAccess access, IReadOnlyList<ConnectorTool> tools, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Replaces the tool list, and every agent's choices, after the app's own list was read. False when the connector is gone.</summary>
    /// <param name="byAgent">The whole list with the choices of each agent, by agent id.</param>
    Task<bool> SaveToolsAsync(long connectorId, IReadOnlyDictionary<long, IReadOnlyList<ConnectorTool>> byAgent, DateTimeOffset now, CancellationToken ct);

    /// <summary>The owner's choice for one tool of one agent; it also ends the tool's review for that agent. False when there is no such tool.</summary>
    Task<bool> SetToolAsync(long agentId, string remoteName, bool enabled, bool asksFirst, CancellationToken ct);

    /// <summary>False when that agent belongs to no connector.</summary>
    Task<bool> SetAccessAsync(long agentId, ConnectorAccess access, CancellationToken ct);

    /// <summary>
    /// How far an agent may go together with its choices for single tools, in one write; each choice ends its tool's review. Tools left out keep what they
    /// have. False when that agent belongs to no connector.
    /// </summary>
    Task<bool> SavePermissionsAsync(long agentId, ConnectorAccess access, IReadOnlyList<ConnectorChoice> choices, CancellationToken ct);

    /// <summary>False when it already was in that state, or is gone or disconnected.</summary>
    Task<bool> SetStateAsync(long id, ConnectorState state, string? detail, DateTimeOffset now, CancellationToken ct);

    /// <summary>Whether the app's window is shown. Disconnecting forgets it. False when the connector is gone or disconnected.</summary>
    Task<bool> SetWindowAsync(long id, bool shown, DateTimeOffset now, CancellationToken ct);
    /// <summary>Deletes the sign-in and the tools and switches its agents off. With <paramref name="remove"/> the connector and its agents go too.</summary>
    Task<bool> DisconnectAsync(long id, bool remove, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Null when it is not stored or can no longer be decrypted on this computer.</summary>
    Task<string?> ReadSecretAsync(long connectorId, string kind, CancellationToken ct);

    /// <summary>Stores a value encrypted; does nothing when the connector is gone or disconnected.</summary>
    Task WriteSecretAsync(long connectorId, string kind, string value, DateTimeOffset now, CancellationToken ct);
}
