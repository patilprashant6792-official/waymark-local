using Waymark.Core.Agents;

namespace Waymark.Core.Connectors;

/// <summary>Whether Waymark ships the connector (a tested manifest) or the owner added it by its address.</summary>
public enum ConnectorSource
{
    Shipped,
    Address
}

/// <summary>How the owner proves to the app who they are.</summary>
public enum ConnectorSignIn
{
    /// <summary>The app's own page in the browser; Waymark registers itself with the app.</summary>
    Browser,

    /// <summary>Nothing to sign in to.</summary>
    None,

    /// <summary>An access token the owner made in the app.</summary>
    Token,

    /// <summary>The app's page in the browser, for an application the owner registered there first.</summary>
    OwnApp
}

/// <summary>How far one agent of a connector may go: only look, or also change things (each change by its own tool setting).</summary>
public enum ConnectorAccess
{
    Look,
    Change
}

public enum ConnectorState
{
    Connected,

    /// <summary>The app no longer accepts the sign-in: the owner has to sign in again.</summary>
    SignedOut,

    /// <summary>The owner disconnected it: no sign-in and no tools are kept. Its agent stays, switched off, with its conversations.</summary>
    Disconnected
}

public enum ConnectorToolKind
{
    Look,
    Change
}

/// <summary>Why a tool waits for the owner although it is switched on.</summary>
public enum ConnectorToolReview
{
    None,

    /// <summary>The app added it after the connector was set up.</summary>
    New,

    /// <summary>The app changed what it does or takes since the owner allowed it.</summary>
    Changed
}

/// <summary>
/// One connected app. It has no switch of its own: its agents have. The one it was connected with (<see cref="AgentName"/>) is always there; the
/// owner may add others, which share the sign-in and the app's tool list and have their own access and choices.
/// </summary>
/// <param name="Slug">Its short name, also in its tools' names: "linear".</param>
/// <param name="Does">What its agent finds and reads, one sentence. Claude reads it.</param>
/// <param name="Changes">What its agent can change when it may, one sentence; empty when unknown.</param>
/// <param name="StateDetail">Why it is signed out, for the owner.</param>
/// <param name="ToolsReadUtc">When its tool list was last read from the app.</param>
/// <param name="ShowWindow">The owner wants to see the window of an app that otherwise works out of sight, such as a browser.</param>
public sealed record Connector(
    long Id,
    string Slug,
    ConnectorSource Source,
    string Name,
    string Does,
    string Changes,
    string Address,
    ConnectorSignIn SignIn,
    ConnectorState State,
    string? StateDetail,
    DateTimeOffset? ToolsReadUtc,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    bool ShowWindow = false)
{
    public string AgentName => ConnectorRules.AgentNameOf(Slug, Source);

    /// <summary>An app Waymark installed on this computer and starts itself; its address says which package.</summary>
    public bool IsProgram => LocalAppRules.IsProgram(Address);

    /// <summary>An app that runs on this computer: one Waymark installed, or one the owner added by a local address.</summary>
    public bool IsLocal => IsProgram || (Source == ConnectorSource.Address && Uri.TryCreate(Address, UriKind.Absolute, out var uri) && ConnectorRules.IsLocal(uri));
}

/// <summary>One tool of a connector, with one agent's choices (Enabled, AsksFirst, Review) for it.</summary>
/// <param name="RemoteName">Its name in the app.</param>
/// <param name="Name">Its name in Waymark: con_linear_list_issues.</param>
/// <param name="Label">What the owner reads: "List issues".</param>
/// <param name="Fingerprint">A hash of what the agent's model reads of it, to notice that the app changed it.</param>
/// <param name="AsksFirst">For a changing tool: each call waits for the owner.</param>
public sealed record ConnectorTool(
    long ConnectorId,
    string RemoteName,
    string Name,
    string Label,
    string Description,
    string SchemaJson,
    string Fingerprint,
    ConnectorToolKind Kind,
    bool Enabled,
    bool AsksFirst,
    ConnectorToolReview Review)
{
    /// <summary>Whether the agent may use it now.</summary>
    public bool IsUsable(ConnectorAccess access) =>
        Enabled && Review == ConnectorToolReview.None && (Kind == ConnectorToolKind.Look || access == ConnectorAccess.Change);

    public bool WaitsForOwner => Kind == ConnectorToolKind.Change && AsksFirst;
}

/// <summary>What the owner chose for one tool of one agent.</summary>
public sealed record ConnectorChoice(string RemoteName, bool Enabled, bool AsksFirst);

/// <summary>A tool as the app itself lists it.</summary>
/// <param name="ReadOnly">The app's own word on whether it only looks; null when it says nothing.</param>
public sealed record RemoteConnectorTool(string Name, string? Title, string Description, string SchemaJson, bool? ReadOnly);

/// <summary>What is stored when an app is connected, in one write: the connector, its tools, its sign-in and its main agent.</summary>
/// <param name="Access">How far the main agent may go.</param>
/// <param name="Tools">The app's tools with the main agent's choices.</param>
/// <param name="Others">The same tools with the choices of each agent the owner added before, by agent id.</param>
public sealed record NewConnection(
    string Slug,
    ConnectorSource Source,
    string Name,
    string Does,
    string Changes,
    string Address,
    ConnectorSignIn SignIn,
    ConnectorAccess Access,
    IReadOnlyList<ConnectorTool> Tools,
    IReadOnlyDictionary<string, string> Secrets,
    AgentSettings Agent,
    IReadOnlyDictionary<long, IReadOnlyList<ConnectorTool>>? Others = null);

/// <summary>A connector was connected, changed, signed out or disconnected; null when several may have.</summary>
public sealed record ConnectorsChanged(long? ConnectorId);

/// <summary>A sign-in under way moved on: its page is ready, it finished or it failed.</summary>
public sealed record ConnectorAttemptChanged(Guid AttemptId);

/// <summary>The names under which a connector's sign-in is stored, each encrypted.</summary>
public static class ConnectorSecrets
{
    /// <summary>The access and refresh tokens of a browser sign-in, with the registration they belong to.</summary>
    public const string Tokens = "tokens";

    /// <summary>An access token the owner pasted.</summary>
    public const string Token = "token";

    /// <summary>The id and secret of the application the owner registered with the app.</summary>
    public const string ClientId = "client_id";

    public const string ClientSecret = "client_secret";

    /// <summary>What the owner typed into one of the manifest's fields, such as an organization.</summary>
    public static string Field(string header) => "field:" + header;
}
