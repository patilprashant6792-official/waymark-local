using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Waymark.Core.Connectors;

namespace Waymark.Core.Agents;

/// <summary>Whether agents may be created through the agents tool, and whether the owner is asked first.</summary>
public enum AgentCreationMode
{
    Off,
    Ask,
    Auto
}

/// <summary>What the owner lets Claude, and the agents they allow, do with agents. Kept as one setting; the rules are in <see cref="AgentCreationRules"/>.</summary>
/// <param name="Edits">Whether a change to an existing agent may be asked for. It always waits for the owner.</param>
/// <param name="AskWhenItCanChange">Ask even on Auto when a new agent could change something: files, commands, or things in a connected app.</param>
/// <param name="IdleMinutes">A temporary agent is deleted this long after its last work ended.</param>
/// <param name="MaxAlive">How many temporary agents may exist at once.</param>
/// <param name="DailyTokens">What all temporary agents together may spend a day; 0 means no limit.</param>
/// <param name="Models">The models a new agent may be given; the first is used when none is named.</param>
public sealed record AgentCreationPolicy(
    AgentCreationMode Temporary,
    AgentCreationMode Permanent,
    bool Edits,
    bool AskWhenItCanChange,
    int IdleMinutes,
    int MaxAlive,
    long DailyTokens,
    IReadOnlyList<string> Models);

/// <summary>Who made an agent through the agents tool, and for a temporary one how long it may be idle.</summary>
public sealed record AgentOrigin(string MadeBy, long? MadeByAgentId, int? IdleMinutes);

/// <summary>One agent as the caller of the agents tool describes it: to create it, or with only the fields to change. Everything is optional here; the planner says what is missing.</summary>
public sealed record AgentSpec
{
    [Description("create: its name, 2 to 32 lower-case letters, digits or hyphens. A temporary agent's name gets 'tmp-' in front")]
    public string? Name { get; init; }

    [Description("What it is for, in one line; the owner reads it, and you pick the agent by it later")]
    public string? Description { get; init; }

    [Description("How it works: its job, what to look at, what to return. At most 20,000 characters")]
    public string? Instructions { get; init; }

    [Description("What of its work is news for the owner, and what is only routine, in a few lines of plain words. Worth it for an agent that works by itself. At most 1,000 characters")]
    public string? News { get; init; }
    [Description("A starting set of tools: reader (default), memory, editor or orchestrator")]
    public string? Preset { get; init; }

    [Description("Waymark tool names, added to the preset, or alone when no preset is named. update: the whole new list, never empty")]
    public IReadOnlyList<string>? Tools { get; init; }

    [Description("The workspaces it works in, by name; required unless it works in a connected app")]
    public IReadOnlyList<string>? Workspaces { get; init; }

    [Description("create: the connected app it works in, by name, instead of tools and workspaces")]
    public string? Connector { get; init; }

    [Description("create, with connector: 'look' (default) or 'change'")]
    public string? Access { get; init; }

    [Description("One of the models the owner allows; leave out for the default, the first of them")]
    public string? Model { get; init; }

    [Description("'conversation' (default: it can be asked more) or 'task'")]
    public string? Kind { get; init; }

    [Description("create: 'temporary' (default: deleted when idle) or 'permanent'")]
    public string? Lifetime { get; init; }

    [Description("create, temporary: minutes it may be idle after its last work, 5 up to the owner's limit (default)")]
    public int? Minutes { get; init; }

    [Description("Names of existing agents it may hand work to")]
    public IReadOnlyList<string>? MayCall { get; init; }

    [Description("create: its first task, started as soon as the agent exists; precise and self-contained")]
    public string? Prompt { get; init; }

    /// <summary>What the caller sent that is no field: refused by name, so a limit it meant to set is not lost without a word.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>One agent of a request, checked and complete: what the owner sees is what is made.</summary>
/// <param name="IdleMinutes">Set for a temporary agent.</param>
/// <param name="ConnectorId">Set for an agent of a connected app.</param>
/// <param name="Prompt">The first task; null: none.</param>
/// <param name="Workspace">Where the first task works; null: wherever the agent may.</param>
/// <param name="CanChange">It could change files, run commands or change something in its app.</param>
/// <param name="TargetId">The agent to change; null when one is created.</param>
/// <param name="Before">That agent's settings as they were when the change was asked for.</param>
public sealed record AgentPlan(
    AgentSettings Settings,
    int? IdleMinutes = null,
    long? ConnectorId = null,
    string? ConnectorName = null,
    ConnectorAccess Access = ConnectorAccess.Look,
    string? Prompt = null,
    string? Workspace = null,
    bool CanChange = false,
    long? TargetId = null,
    AgentSettings? Before = null)
{
    public bool IsTemporary => IdleMinutes is not null;
}

public enum AgentRequestKind
{
    Create,
    Update
}

public enum AgentRequestStatus
{
    Waiting,
    Approved,
    Denied,

    /// <summary>Nobody decided in time.</summary>
    Expired,

    /// <summary>Whoever asked took it back.</summary>
    Withdrawn,

    /// <summary>The agent to change was changed meanwhile, so the owner would approve something else than they saw.</summary>
    Outdated
}

/// <param name="MakerAgentId">The agent that asks; null when an MCP client does.</param>
/// <param name="MakerTaskId">The task that agent works on.</param>
/// <param name="Key">Equal for two calls that ask for the same, so that a call sent again does not ask twice.</param>
public sealed record NewAgentRequest(
    AgentRequestKind Kind, string RequestedBy, long? MakerAgentId, long? MakerTaskId, int MakerDepth, string Key, IReadOnlyList<AgentPlan> Plans);

/// <param name="Picked">False for an agent the owner left out.</param>
/// <param name="AgentId">The agent that was made, or the one to change.</param>
/// <param name="TaskId">Its first task.</param>
public sealed record AgentRequestItem(int Position, AgentPlan Plan, bool Picked, long? AgentId, long? TaskId);

/// <summary>A request to create agents or to change one. It waits in the database, so a restart does not lose it.</summary>
public sealed record AgentRequest(
    long Id,
    AgentRequestKind Kind,
    AgentRequestStatus Status,
    string RequestedBy,
    long? MakerAgentId,
    long? MakerTaskId,
    int MakerDepth,
    string Key,
    string? Outcome,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? DecidedUtc,
    IReadOnlyList<AgentRequestItem> Items)
{
    public bool IsWaiting => Status == AgentRequestStatus.Waiting;
}

/// <summary>One agent to make now.</summary>
/// <param name="ConnectorTools">For an agent of a connected app: the app's tools with this agent's choices.</param>
public sealed record AgentCreation(int Position, AgentPlan Plan, IReadOnlyList<ConnectorTool>? ConnectorTools = null);

/// <summary>The settings an agent had once.</summary>
public sealed record AgentVersion(long Id, long AgentId, AgentSettings Settings, string ChangedBy, DateTimeOffset CreatedUtc);

/// <summary>An agent could not be made; nothing of the request was. The message is for whoever decides or asked.</summary>
public sealed class AgentCreationException(string message) : InvalidOperationException(message);

/// <summary>The requests to create or change agents, and the one write that makes what a request asks for.</summary>
public interface IAgentRequestStore
{
    /// <summary>Stores a request that waits for the owner.</summary>
    Task<AgentRequest> AddAsync(NewAgentRequest request, DateTimeOffset now, CancellationToken ct);

    Task<AgentRequest?> GetAsync(long id, CancellationToken ct);

    /// <summary>Oldest first. A request whose plan cannot be read is left out, so it never holds up the others.</summary>
    Task<IReadOnlyList<AgentRequest>> ListWaitingAsync(CancellationToken ct);

    /// <summary>Ends the waiting requests that cannot be read (written by another Waymark, or damaged): nobody could decide them. Returns their numbers.</summary>
    Task<IReadOnlyList<long>> EndUnreadableAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>The newest request with this key that this caller made and that was carried out since the moment; null when there is none.</summary>
    Task<AgentRequest?> FindMadeAsync(string requestedBy, long? makerAgentId, string key, DateTimeOffset since, CancellationToken ct);

    /// <summary>Ends a waiting request. False when it no longer waited.</summary>
    Task<bool> EndAsync(long id, AgentRequestStatus status, string? outcome, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Makes the agents of a waiting request (<paramref name="requestId"/>) or of one that needs no approval (<paramref name="direct"/>), queues their
    /// first tasks and records it, all in one write: either everything is there afterwards or nothing is. Null when the request no longer waited.
    /// </summary>
    /// <exception cref="AgentCreationException">A limit is reached, a name is taken or an app is gone.</exception>
    Task<AgentRequest?> CreateAgentsAsync(
        long? requestId, NewAgentRequest? direct, IReadOnlyList<AgentCreation> agents, int maxAlive, int maxPerConnector, DateTimeOffset now, CancellationToken ct);

    /// <summary>Deletes requests decided before the moment, and the daily totals of days before <paramref name="usageBefore"/>. Returns how many requests.</summary>
    Task<int> PruneAsync(DateTimeOffset decidedBefore, DateTimeOffset usageBefore, CancellationToken ct);
}
