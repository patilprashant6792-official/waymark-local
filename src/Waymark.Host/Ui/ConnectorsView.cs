using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Connectors;

namespace Waymark.Host.Ui;

/// <summary>The addresses of the Connectors pages.</summary>
public static class ConnectorLinks
{
    public const string All = "connectors";
    public const string OtherApp = "connectors/address";

    /// <param name="agentId">The agent whose permissions the page shows first.</param>
    public static string Item(long connectorId, long? agentId = null) =>
        string.Create(CultureInfo.InvariantCulture, $"connectors/item/{connectorId}") + (agentId is { } id ? string.Create(CultureInfo.InvariantCulture, $"?agent={id}") : string.Empty);

    public static string NewAgent(long connectorId) => string.Create(CultureInfo.InvariantCulture, $"connectors/item/{connectorId}/new-agent");

    public static string Connect(string slug) => $"connectors/connect/{Uri.EscapeDataString(slug)}";
}

/// <summary>How a tool of an app is set, as the one choice the owner makes.</summary>
public enum ConnectorToolChoice
{
    Off,
    On,
    Asks
}

/// <summary>What the Connectors pages say, kept pure so it is tested without rendering.</summary>
public static class ConnectorsView
{
    private const int MaxToolText = 160;
    private const int MinSentence = 20;
    public static string Mark(Connector connector, ConnectorManifest? manifest)
    {
        ArgumentNullException.ThrowIfNull(connector);
        return manifest?.Mark ?? AgentChatView.Initials(connector.Slug);
    }

    /// <summary>A connector's state: its agent's, or for several the one that needs the owner first.</summary>
    public static (StatusState State, string Text, bool Live) State(ConnectorRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Connector.State == ConnectorState.SignedOut)
        {
            return (StatusState.Attention, "Signed out", false);
        }

        if (row.Agents.Count == 0)
        {
            return (StatusState.Failed, "Its agent is missing", false);
        }

        if (row.Agents.Count == 1)
        {
            return State(row.Connector, row.Agents[0]);
        }

        var on = row.Agents.Where(agent => agent.On).ToList();
        if (on.Count == 0)
        {
            return (StatusState.Off, "Off", false);
        }

        if (on.Sum(agent => agent.Waiting) is > 0 and var waiting)
        {
            return (StatusState.Attention, WaitingText(waiting), false);
        }

        if (on.Count(agent => agent.Summary?.Running > 0) is > 0 and var working)
        {
            return (StatusState.Working, $"{working} of {row.Agents.Count} working", true);
        }

        if (on.FirstOrDefault(agent => agent.Hold is not null) is { } held)
        {
            return (StatusState.Attention, $"{held.Agent.Name}: {held.Hold}", false);
        }

        return on.Sum(agent => agent.ToReview) > 0 ? (StatusState.Attention, "Tools to check", false) : (StatusState.Healthy, "Ready", false);
    }

    /// <summary>The state of one agent of a connected app.</summary>
    public static (StatusState State, string Text, bool Live) State(Connector connector, ConnectorAgentRow row)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(row);
        if (connector.State == ConnectorState.SignedOut)
        {
            return (StatusState.Attention, "Signed out", false);
        }

        if (!row.On)
        {
            return (StatusState.Off, "Off", false);
        }

        if (row.Waiting > 0)
        {
            return (StatusState.Attention, WaitingText(row.Waiting), false);
        }

        if (row.Hold is { } hold)
        {
            return (StatusState.Attention, hold, false);
        }

        if (row.Summary?.Running > 0)
        {
            return (StatusState.Working, "Working", true);
        }

        return row.ToReview > 0 ? (StatusState.Attention, ReviewText(row.ToReview), false) : (StatusState.Healthy, "Ready", false);
    }

    /// <summary>The line at the foot of a connector's card: what its agent may do, or how many there are.</summary>
    public static string CardText(ConnectorRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.Agents.Count switch
        {
            0 => "No agent",
            1 => MayDo(row.Agents[0]),
            _ => $"{row.Agents.Count} agents, {row.Agents.Count(agent => agent.On)} on",
        };
    }

    private static string WaitingText(int count) => count == 1 ? "A change waits for you" : $"{count} changes wait for you";

    public static string ReviewText(int count) => count == 1 ? "1 tool to check" : $"{count} tools to check";

    /// <summary>What one agent may do with the app now, in one line.</summary>
    public static string MayDo(ConnectorAgentRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var usable = row.Tools.Where(tool => tool.IsUsable(row.Agent.Access)).ToList();
        var changing = usable.Count(tool => tool.Kind == ConnectorToolKind.Change);
        if (usable.Count == 0)
        {
            return "Nothing: every tool is off";
        }

        if (changing == 0)
        {
            return "Looks only";
        }

        var asking = usable.Count(tool => tool.WaitsForOwner);
        return asking == changing ? "Looks, and asks you before each change" : asking == 0 ? "Looks and changes without asking" : $"Looks and changes; {asking} of {changing} kinds of change ask you first";
    }

    /// <summary>
    /// What a tool does, short enough for its row: the first sentence of the app's own text, which goes on with advice for models. A long one ends
    /// at a word.
    /// </summary>
    public static string ToolText(string? description)
    {
        var text = ConnectorRules.OneLine(description, int.MaxValue);
        for (var at = text.IndexOf(". ", StringComparison.Ordinal); at >= 0 && at < MaxToolText; at = text.IndexOf(". ", at + 1, StringComparison.Ordinal))
        {
            // "e.g. Azure" does not end a sentence.
            if (at >= MinSentence && char.IsUpper(text[at + 2]) && text[at - 2] != '.')
            {
                return text[..(at + 1)];
            }
        }

        if (text.Length <= MaxToolText)
        {
            return text;
        }

        var word = text.LastIndexOf(' ', MaxToolText - 1);
        return (word > MaxToolText / 2 ? text[..word] : ConnectorRules.OneLine(text, MaxToolText)).TrimEnd(' ', ',', ';', ':', '.', '-', '(') + "…";
    }

    /// <summary>What a card of the list to add says about an app that runs here.</summary>
    public static string InstallText(LocalApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return $"{app.Publisher} · {app.SizeMb} MB";
    }

    /// <summary>What has to be on the computer for an app that runs here, on its set-up page.</summary>
    public static string NeedsText(LocalApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return (app.Needs is { Length: > 0 } needs ? $"Needs {needs}. " : string.Empty)
            + $"Runs on Node.js {LocalAppRules.NodeText(app.Node)}: if yours is older or missing, Waymark downloads a copy for itself, about 50 MB, and leaves yours alone.";
    }
    /// <summary>What becomes of a sign-in, on a connected app's page.</summary>
    public static string StoredNote(ConnectorSignIn signIn, int agents, bool local = false) => signIn == ConnectorSignIn.None
        ? local ? "The app runs on this computer and asks for no sign-in, so nothing is stored." : "The app is open to everyone, so nothing is stored."
        : agents > 1 ? "Stored encrypted on this computer and shared by its agents." : "Stored encrypted on this computer.";

    /// <summary>What becomes of what the owner enters, beside the fields of a sign-in.</summary>
    public static string EntryNote(ConnectorSignIn signIn) => signIn switch
    {
        ConnectorSignIn.None => "Nothing to enter, and nothing is stored.",
        ConnectorSignIn.Browser => "Waymark never sees your password. The access the app gives it is stored encrypted on this computer, and no agent and no client sees it.",
        _ => "What you enter is stored encrypted on this computer. No agent and no client ever sees it.",
    };

    /// <summary>What disconnecting does, beside its button.</summary>
    public static string DisconnectNote(Connector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        return (connector.SignIn == ConnectorSignIn.None ? string.Empty : "Deletes the sign-in. ") + (connector.IsProgram ? "Deletes the installed program and the files it saved. " : string.Empty)
            + (connector.Source == ConnectorSource.Shipped
            ? "Switches every agent of this app off and forgets what you chose for their tools. Their settings and conversations stay."
            : "Deletes every agent of this app and their conversations.");
    }

    /// <summary>What the owner confirms before an app is disconnected.</summary>
    public static string DisconnectQuestion(Connector connector, IEnumerable<string> agents)
    {
        ArgumentNullException.ThrowIfNull(connector);
        var names = string.Join(", ", agents);
        var signsIn = connector.SignIn != ConnectorSignIn.None;
        return "Running work is stopped. " + (signsIn ? "The sign-in is deleted here. " : string.Empty)
            + (connector.IsProgram ? "The installed program is deleted, with the files it saved. " : string.Empty) + (connector.Source == ConnectorSource.Shipped
                ? $"Its agents ({names}) are switched off, and what you chose for their tools is forgotten."
                : $"Its agents ({names}) and all their conversations are deleted. This cannot be undone.")
            + (signsIn ? " To take back the access in the app too, remove Waymark in the app's own settings." : string.Empty);
    }

    /// <summary>The agents of connected apps app by app, each app's first agent leading.</summary>
    /// <param name="apps">The names of the connectors by their id.</param>
    public static IReadOnlyList<AgentOverviewRow> ByApp(IEnumerable<AgentOverviewRow> rows, IReadOnlyDictionary<long, string> apps) =>
        [.. rows.OrderBy(row => AppOf(row.Agent, apps), StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Agent.IsConnectorMain ? 0 : 1).ThenBy(row => row.Agent.Name, StringComparer.Ordinal)];

    /// <summary>What an agent's card says it is for. One the owner added names its app, as the first agent's own line does.</summary>
    public static string CardLine(AgentDefinition agent, IReadOnlyDictionary<long, string> apps)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return !agent.IsConnectorMain && AppOf(agent, apps) is { Length: > 0 } app ? $"{app}: {agent.Settings.Description}" : agent.Settings.Description;
    }

    private static string AppOf(AgentDefinition agent, IReadOnlyDictionary<long, string> apps)
    {
        ArgumentNullException.ThrowIfNull(apps);
        return agent.ConnectorId is { } id ? apps.GetValueOrDefault(id) ?? string.Empty : string.Empty;
    }
    public static ConnectorToolChoice ChoiceOf(ConnectorTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return !tool.Enabled || tool.Review != ConnectorToolReview.None ? ConnectorToolChoice.Off : tool.WaitsForOwner ? ConnectorToolChoice.Asks : ConnectorToolChoice.On;
    }

    /// <summary>The choices for one tool: a looking tool never asks.</summary>
    public static IReadOnlyList<WmOption<ConnectorToolChoice>> Choices(ConnectorToolKind kind) => kind == ConnectorToolKind.Look
        ? [new(ConnectorToolChoice.Off, "Off"), new(ConnectorToolChoice.On, "On")]
        : [new(ConnectorToolChoice.Off, "Off"), new(ConnectorToolChoice.Asks, "Ask me first"), new(ConnectorToolChoice.On, "Run at once")];

    public static string? ReviewNote(ConnectorToolReview review) => review switch
    {
        ConnectorToolReview.New => "New in the app. Off until you choose.",
        ConnectorToolReview.Changed => "The app changed what it does. Off until you choose again.",
        _ => null,
    };

    public static string SignInText(ConnectorSignIn signIn) => signIn switch
    {
        ConnectorSignIn.Browser => "You signed in on the app's own page",
        ConnectorSignIn.Token => "An access token you made in the app",
        ConnectorSignIn.OwnApp => "You signed in through the application you registered there",
        _ => "No sign-in needed",
    };

    /// <summary>What a card of the list to add says about signing in.</summary>
    public static string NeedsText(ConnectorSignIn signIn) => signIn switch
    {
        ConnectorSignIn.Browser => "Sign in with your browser",
        ConnectorSignIn.Token => "Needs an access token",
        ConnectorSignIn.OwnApp => "Needs your own app registration",
        _ => "No sign-in",
    };
}
