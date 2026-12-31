using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Security;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Connectors;
using Waymark.Host.Edge;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Connectors;

/// <summary>The connectors on a real database, with a fake app at the far end.</summary>
internal sealed class ConnectorHarness : IAsyncDisposable
{
    private ConnectorHarness(AgentHarness agents, ConnectorCatalog catalog, TimeProvider time)
    {
        Agents = agents;
        Catalog = catalog;
        Store = new ConnectorStore(agents.Db.Connections, agents.Db.Writes, new ReversingProtector());
        Hub = new ConnectorHub(Store, agents.Agents, App, Programs, catalog, new EdgeOptions(5080, 5081), agents.Events, time, NullLogger<ConnectorHub>.Instance);
        Readiness = new AgentReadiness(agents.Providers, agents.Keys, agents.Health, null, Store);
        Admin = new ConnectorAdminService(
            Store, agents.Agents, agents.Tasks, App, Programs, Hub, catalog, Readiness,
            new AgentApprovals(agents.Events, agents.Audit, time, agents.Options, NullLogger<AgentApprovals>.Instance),
            agents.Runs, agents.Signal, agents.Audit, agents.Events, time, NullLogger<ConnectorAdminService>.Instance);
    }

    public AgentHarness Agents { get; }

    public ConnectorCatalog Catalog { get; }

    public FakeApp App { get; } = new();

    public FakePrograms Programs { get; } = new();
    public ConnectorStore Store { get; }

    public ConnectorHub Hub { get; }

    public AgentReadiness Readiness { get; }

    public ConnectorAdminService Admin { get; }

    public static async Task<ConnectorHarness> CreateAsync(CancellationToken ct, ScriptedProvider? provider = null, TimeProvider? time = null, ConnectorCatalog? catalog = null) =>
        new(await AgentHarness.CreateAsync(provider ?? ScriptedProvider.Of(AgentSamples.TextTurn("done")), ct), catalog ?? ConnectorSamples.Catalog(), time ?? TimeProvider.System);

    /// <summary>A stored connection with its agent, without going through a sign-in.</summary>
    public async Task<(Connector Connector, AgentDefinition Agent)> ConnectedAsync(
        CancellationToken ct, ConnectorAccess access = ConnectorAccess.Change, string slug = "tickets", ConnectorSource source = ConnectorSource.Shipped, DateTimeOffset? at = null)
    {
        var connector = (await Store.ConnectAsync(ConnectorSamples.Connection(access, slug, source), "test", at ?? DateTimeOffset.UtcNow, ct))!;
        return (connector, (await Agents.Agents.ListAsync(ct)).Single(agent => agent.ConnectorId == connector.Id && agent.IsConnectorMain));
    }

    /// <summary>Another agent for a connected app, as the owner adds it.</summary>
    public async Task<AgentDefinition> AddedAsync(long connectorId, CancellationToken ct, string name = "tickets-triage", ConnectorAccess access = ConnectorAccess.Look)
    {
        var added = await Admin.AddAgentAsync(connectorId, new NewConnectorAgent(name, "Sorts new tickets.", "Label new tickets.", "fake-model", access), ct);
        Assert.True(added.Saved, string.Join(" ", added.Errors));
        return added.Agent!;
    }

    public AgentTaskExecutor Executor() => new(
        Agents.Agents, Agents.Tasks, Agents.Providers, Agents.Keys, Agents.Health, Agents.Grants, Agents.Factory, Agents.Approvals, new FakeToolRegistry(AgentSamples.Registry),
            Agents.Runs, Agents.Signal, Agents.Events, TimeProvider.System, Agents.Options, Agents.Workspaces, Agents.Wall, NullLogger<AgentTaskExecutor>.Instance, Hub);

    public static async Task UntilAsync(Func<bool> done, CancellationToken ct)
    {
        for (var tries = 0; tries < 500 && !done(); tries++)
        {
            await Task.Delay(10, ct);
        }

        Assert.True(done(), "It did not happen within five seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        await Hub.DisposeAsync();
        await Agents.DisposeAsync();
    }
}

internal static class ConnectorSamples
{
    public const string ReadOnlyJson = "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}}}";

    public static RemoteConnectorTool Find { get; } = new("find_tickets", null, "Finds tickets.", ReadOnlyJson, true);

    public static RemoteConnectorTool Comment { get; } = new("add_comment", "Comment on a ticket", "Adds a comment.", ReadOnlyJson, false);

    public static ConnectorManifest Manifest(string id = "tickets", string kind = "token", string? changes = "Can comment on tickets.") => new(
        1, id, 1, "Tickets", "TI", "Find tickets", "Finds and reads tickets.", changes, "https://mcp.example.com/mcp",
        new ConnectorManifestSignIn(kind, Fields: [new ConnectorManifestField("X-Org", "Organization")]),
        ChangeHeaders: new Dictionary<string, string> { ["X-Read-Only"] = "false" });

    /// <summary>An app that is installed here.</summary>
    public static ConnectorManifest Installed(string id = "browser", string version = "1.2.3", bool perAgent = false)
    {
        var app = new LocalApp("@acme/" + id, version, "Acme", "https://example.com", $"node_modules/@acme/{id}/cli.js", ["20.0.0"], 5, "2026-12-25", new string('a', 64), SessionPerAgent: perAgent);
        return new ConnectorManifest(1, id, 1, "Browser", "BR", "Use a page", "Opens pages.", "Can click.", LocalAppRules.AddressOf(app), new ConnectorManifestSignIn("none"), Local: app);
    }
    public static ConnectorCatalog Catalog() => new([Manifest(), Manifest("board", "browser"), Manifest("docs", "none", null)], []);

    public static NewConnection Connection(ConnectorAccess access = ConnectorAccess.Change, string slug = "tickets", ConnectorSource source = ConnectorSource.Shipped) => new(
        slug, source, "Tickets", "Finds and reads tickets.", "Can comment on tickets.", "https://mcp.example.com/mcp", ConnectorSignIn.Token, access,
        ConnectorRules.Merge(0, slug, access, [Find, Comment], null, null),
        new Dictionary<string, string> { [ConnectorSecrets.Token] = "typed-value" },
        AgentSamples.Settings(name: ConnectorRules.AgentNameOf(slug, source), tools: [], workspaces: []) with { Kind = AgentKind.Conversation, ApprovalMode = AgentApprovalMode.Ask });
}

/// <summary>Programs that are installed only on paper.</summary>
internal sealed class FakePrograms : ILocalApps
{
    public List<string> Installed { get; } = [];

    public List<string> Launched { get; } = [];

    /// <summary>Whether each launch showed the window.</summary>
    public List<bool> Windows { get; } = [];

    public List<(string Id, string? Address)> Kept { get; } = [];

    /// <summary>What installing throws, one per try; none once it is empty.</summary>
    public Queue<Exception> FailInstall { get; } = new();

    /// <summary>What installing waits for.</summary>
    public Func<CancellationToken, Task>? During { get; set; }

    public async Task InstallAsync(ConnectorManifest manifest, CancellationToken ct)
    {
        Installed.Add(manifest.Address);
        if (During is { } during)
        {
            await during(ct);
        }

        if (FailInstall.TryDequeue(out var failure))
        {
            throw failure;
        }
    }

    public Task<ConnectorProgram> LaunchAsync(string id, string address, bool window, CancellationToken ct)
    {
        Launched.Add(address);
        Windows.Add(window);
        return Task.FromResult(new ConnectorProgram("node", [address], "files", new Dictionary<string, string>()));
    }

    public void Keep(string id, string? address) => Kept.Add((id, address));
}
/// <summary>An app that answers from the test, and counts how it is used.</summary>
internal sealed class FakeApp : IConnectorGateway
{
    public List<RemoteConnectorTool> Tools { get; } = [ConnectorSamples.Find, ConnectorSamples.Comment];

    public List<ConnectorTarget> Opened { get; } = [];

    public List<string> Called { get; } = [];

    public int Closed { get; private set; }

    /// <summary>What opening a session throws, one per try; none once it is empty.</summary>
    public Queue<Exception> FailOpen { get; } = new();

    public Queue<Exception> FailCall { get; } = new();

    /// <summary>What happens while a call is under way, by the tool's name in the app.</summary>
    public Func<string, Task>? During { get; set; }

    /// <summary>What a call answers; null for the usual words.</summary>
    public string? Says { get; set; }
    /// <summary>The app's sign-in page; null when it accepts what it is given.</summary>
    public Uri? SignInPage { get; set; }

    public ConnectorSignInAnswer? Answer { get; private set; }

    public async Task<IConnectorSession> OpenAsync(ConnectorTarget target, CancellationToken ct)
    {
        Opened.Add(target);
        if (FailOpen.TryDequeue(out var failure))
        {
            throw failure;
        }

        if (SignInPage is { } page)
        {
            Answer = await target.Page!.ShowAsync(page, ct);
            await target.Secrets.WriteAsync(ConnectorSecrets.Tokens, "signed-in", ct);
        }

        return new Session(this);
    }

    private sealed class Session(FakeApp app) : IConnectorSession
    {
        public Task<IReadOnlyList<RemoteConnectorTool>> ListToolsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteConnectorTool>>([.. app.Tools]);

        public async Task<ConnectorCallResult> CallAsync(string remoteName, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
        {
            lock (app.Called)
            {
                app.Called.Add(remoteName);
            }

            if (app.During is { } during)
            {
                await during(remoteName);
            }

            return app.FailCall.TryDequeue(out var failure) ? throw failure : new ConnectorCallResult(app.Says ?? "answer of " + remoteName, false);
        }

        public ValueTask DisposeAsync()
        {
            app.Closed++;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Enough to see that what is stored is not what was typed.</summary>
internal sealed class ReversingProtector : IFieldProtector
{
    private const string Mark = "kept:";

    public string Protect(string plaintext) => Mark + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

    public string? Unprotect(string protectedText) =>
        protectedText.StartsWith(Mark, StringComparison.Ordinal) ? Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[Mark.Length..])) : null;
}
