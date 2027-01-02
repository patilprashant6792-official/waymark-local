using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Waymark.Connectors;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Connectors;
using Waymark.Core.Events;
using Waymark.Host.Agents;

namespace Waymark.Host.Connectors;

/// <summary>One agent of a connected app as the pages show it.</summary>
/// <param name="Tools">The app's tools with this agent's choices.</param>
/// <param name="Hold">Why it cannot work now, in a few words; null when it can.</param>
/// <param name="Fix">What the owner can do about that.</param>
/// <param name="Why">The same reason in full.</param>
public sealed record ConnectorAgentRow(
    AgentDefinition Agent, AgentTaskSummary? Summary, IReadOnlyList<ConnectorTool> Tools, int Waiting, string? Hold, AgentHoldFix Fix = AgentHoldFix.None, string? Why = null)
{
    public bool On => Agent.Settings.Enabled;

    public int ToReview => Tools.Count(tool => tool.Review != ConnectorToolReview.None);
}

/// <summary>One connected app as the pages show it, its main agent first.</summary>
public sealed record ConnectorRow(Connector Connector, IReadOnlyList<ConnectorAgentRow> Agents)
{
    public ConnectorAgentRow? Main => Agents.FirstOrDefault(row => row.Agent.IsConnectorMain);

    public bool On => Agents.Any(row => row.On);
}

/// <summary>What the owner chose and typed to connect an app.</summary>
/// <param name="Slug">A shipped connector's id, or for an app added by address the name of its agent.</param>
public sealed record ConnectRequest(
    string Slug,
    ConnectorAccess Access,
    string? Token = null,
    string? ClientId = null,
    string? ClientSecret = null,
    IReadOnlyDictionary<string, string>? Fields = null,
    NewAddress? Address = null);

/// <summary>An app that is not on Waymark's list.</summary>
/// <param name="Local">It runs on this computer; otherwise it has to be on the internet.</param>
public sealed record NewAddress(string Address, string Does, ConnectorSignIn SignIn, bool Local = false);

public sealed record ConnectStart(ConnectorAttempt? Attempt, IReadOnlyList<string> Errors);

/// <summary>An agent the owner adds to a connected app.</summary>
/// <param name="Description">Its purpose in one line; Claude picks it by this.</param>
/// <param name="Instructions">Its own job. The rules every agent of an app works by are added when it runs.</param>
/// <param name="News">What of its work the owner wants to hear about; empty: the general rule.</param>
public sealed record NewConnectorAgent(string Name, string Description, string Instructions, string Model, ConnectorAccess Access, string News = "");

/// <summary>
/// What the Connectors pages do: connect, sign in again, add agents, choose how far each may go, switch their tools, disconnect. Every change is
/// audited and announced.
/// </summary>
public sealed class ConnectorAdminService(
    IConnectorStore store,
    IAgentStore agents,
    IAgentTaskStore tasks,
    IConnectorGateway gateway,
    ILocalApps localApps,
    ConnectorHub hub,
    ConnectorCatalog catalog,
    AgentReadiness readiness,
    AgentApprovals approvals,
    AgentRuns runs,
    AgentWorkSignal signal,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    ILogger<ConnectorAdminService> logger)
{
    public const int MaxSecretChars = 4_096;

    /// <summary>Enough for any split of one app's work, and few enough that Claude can still tell them apart.</summary>
    public const int MaxAgents = 20;
    private const string Provider = "anthropic";
    private const string NeedsSignIn = "This app asks for a sign-in. Waymark connects open apps only for now.";
    private static readonly TimeSpan KeepEnded = TimeSpan.FromMinutes(10);

    /// <summary>For downloading and starting an app that runs here, besides the time a sign-in may take.</summary>
    private static readonly TimeSpan InstallTime = TimeSpan.FromMinutes(15);

    // One install or update of an app at a time: a second try waits until the first one has cleaned up after itself.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _installing = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<Guid, ConnectorAttempt> _attempts = new();

    public ConnectorCatalog Catalog => catalog;

    public Uri RedirectAddress => hub.RedirectAddress;

    public async Task<IReadOnlyList<ConnectorRow>> ListAsync(CancellationToken ct)
    {
        var rows = new List<ConnectorRow>();
        var all = (await agents.ListAsync(ct)).Where(agent => agent.IsConnector).ToLookup(agent => agent.ConnectorId!.Value);
        var summaries = (await tasks.SummarizeAsync(AgentWorker.StartOfDay(time.GetUtcNow()), ct)).ToDictionary(summary => summary.AgentId);
        var waiting = approvals.List();
        foreach (var connector in (await store.ListAsync(ct)).Where(connector => connector.State != ConnectorState.Disconnected))
        {
            var mine = new List<ConnectorAgentRow>();
            foreach (var agent in all[connector.Id].OrderBy(agent => agent.IsConnectorMain ? 0 : 1).ThenBy(agent => agent.Name, StringComparer.Ordinal))
            {
                var summary = summaries.GetValueOrDefault(agent.Id);
                var hold = await readiness.HoldAsync(agent, summary?.TokensToday ?? 0, ct);
                mine.Add(new ConnectorAgentRow(
                    agent, summary, await store.ListToolsAsync(agent.Id, ct), waiting.Count(call => call.Request.AgentId == agent.Id), hold?.Brief, hold?.Fix ?? AgentHoldFix.None, hold?.Owner));
            }

            rows.Add(new ConnectorRow(connector, mine));
        }

        return rows;
    }

    /// <summary>One connected app; null when it is not connected (any more).</summary>
    public async Task<ConnectorRow?> GetAsync(long id, CancellationToken ct) => (await ListAsync(ct)).FirstOrDefault(row => row.Connector.Id == id);

    /// <summary>The names of the apps by their id, also of disconnected ones, whose agents are kept.</summary>
    public async Task<IReadOnlyDictionary<long, string>> NamesAsync(CancellationToken ct) => (await store.ListAsync(ct)).ToDictionary(connector => connector.Id, connector => connector.Name);

    /// <summary>The short names of the apps by their id, also of disconnected ones: they lead to the apps' icons.</summary>
    public async Task<IReadOnlyDictionary<long, string>> SlugsAsync(CancellationToken ct) => (await store.ListAsync(ct)).ToDictionary(connector => connector.Id, connector => connector.Slug);

    public Task<Connector?> FindAsync(string slug, CancellationToken ct) => store.GetBySlugAsync(slug, ct);

    /// <summary>The version of an installed app this Waymark was tested with, when it is another one than the owner has; null otherwise.</summary>
    public string? UpdateOf(Connector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        return connector.IsProgram && catalog.Find(connector.Slug) is { Local: not null } manifest && manifest.Address != connector.Address ? LocalAppRules.TextOf(manifest.Address) : null;
    }

    /// <summary>Whether the app has a window the owner can choose to see: a browser Waymark installed.</summary>
    public bool HasWindow(Connector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        return connector.IsProgram && catalog.Find(connector.Slug)?.Local is { } app && LocalAppRules.HidesWindow(app);
    }
    public ConnectorAttempt? Attempt(Guid id) => _attempts.GetValueOrDefault(id);

    /// <summary>Checks the request and starts connecting in the background; the attempt says how it goes.</summary>
    public async Task<ConnectStart> StartAsync(ConnectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var slug = (request.Slug ?? string.Empty).Trim().ToLowerInvariant();
        var existing = slug.Length == 0 ? null : await store.GetBySlugAsync(slug, ct);
        var manifest = request.Address is null ? catalog.Find(slug) : null;
        var plan = manifest is not null
            ? new Plan(slug, ConnectorSource.Shipped, manifest.Name, manifest.Does, manifest.Changes ?? string.Empty, manifest.Address, manifest.SignInKind, manifest)
            : request.Address is { } typed
                ? new Plan(slug, ConnectorSource.Address, slug, ConnectorRules.OneLine(typed.Does, ConnectorRules.MaxDoes), string.Empty, (typed.Address ?? string.Empty).Trim(), typed.SignIn, null)
                : existing is { Source: ConnectorSource.Address } known ? new Plan(slug, known.Source, known.Name, known.Does, known.Changes, known.Address, known.SignIn, null) : null;
        if (plan is null)
        {
            return new ConnectStart(null, ["There is no such connector."]);
        }

        var attempt = new ConnectorAttempt(AnnounceAsync, time.GetUtcNow() + McpConnectorGateway.SignInTimeout);
        var errors = Errors(plan, request, existing, catalog.Find(slug) is not null);
        await KeepSecretsAsync(attempt, plan, request, existing, errors, ct);
        if (errors.Count > 0)
        {
            return new ConnectStart(null, errors);
        }

        Forget();
        _attempts[attempt.Id] = attempt;
        var access = plan.Manifest is { CanChange: false } ? ConnectorAccess.Look : request.Access;
        _ = Task.Run(() => RunAsync(attempt, plan, access, existing), CancellationToken.None);
        return new ConnectStart(attempt, []);
    }

    /// <summary>The app sent the owner back to Waymark. True when a sign-in was waiting for exactly this answer.</summary>
    public bool Complete(string? state, string? code, string? issuer, string? error)
    {
        if (string.IsNullOrEmpty(state) || _attempts.Values.FirstOrDefault(attempt => SameState(attempt.State, state)) is not { } waiting)
        {
            return false;
        }

        return !string.IsNullOrEmpty(code) && string.IsNullOrEmpty(error)
            ? waiting.Answer(new ConnectorSignInAnswer(code, state, issuer))
            : waiting.Refuse(error == "access_denied" ? "You did not allow it on the app's page." : "The app refused the sign-in: " + ConnectorRules.OneLine(error ?? "it sent no code", 120));
    }

    public void Cancel(Guid attemptId)
    {
        if (_attempts.TryRemove(attemptId, out var attempt))
        {
            attempt.Cancellation.Cancel();
        }
    }

    /// <summary>
    /// Adds an agent to a connected app: its own job, access, tool choices, budget and conversations, with the app's sign-in and tool list. It works
    /// beside the others.
    /// </summary>
    public async Task<AgentSaveResult> AddAgentAsync(long connectorId, NewConnectorAgent request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mine = (await agents.ListAsync(ct)).Where(agent => agent.ConnectorId == connectorId).ToList();
        if (await store.GetAsync(connectorId, ct) is not { State: not ConnectorState.Disconnected } connector || mine.FirstOrDefault(agent => agent.IsConnectorMain) is not { } main)
        {
            return new AgentSaveResult(null, ["This app is no longer connected."]);
        }

        if (mine.Count >= MaxAgents)
        {
            return new AgentSaveResult(null, [$"An app can have at most {MaxAgents} agents."]);
        }

        // Checked with one real tool, because an agent without tools is an error for every other kind.
        var errors = AgentRules.Normalize(
            main.Settings with
            {
                Name = request.Name, Description = request.Description, Instructions = request.Instructions, News = request.News, Model = request.Model,
                Tools = [AgentPrompt.AgentToolName], Enabled = true,
            },
            out var clean).ToList();
        if (AgentAdminService.NameError(null, clean.Name) is { } nameError)
        {
            errors.Add(nameError);
        }

        if (clean.Description.Length == 0)
        {
            errors.Add("Say in one line what this agent is for: Claude picks between the app's agents by it.");
        }

        if (!Enum.IsDefined(request.Access))
        {
            errors.Add("Choose what the agent may do.");
        }

        if (errors.Count > 0)
        {
            return new AgentSaveResult(null, errors);
        }

        var tools = ConnectorRules.FirstChoices(await store.ListToolsAsync(main.Id, ct), request.Access);
        var id = await store.AddAgentAsync(connectorId, clean with { Tools = [] }, request.Access, tools, AuthDefaults.AdminActor, time.GetUtcNow(), ct);
        if (id is not { } added || await agents.GetAsync(added, ct) is not { } saved)
        {
            return new AgentSaveResult(null, [$"There already is an agent named {clean.Name}, or the app was just disconnected."]);
        }

        await ChangedAsync("connector.agent_added", connector, $"{saved.Name}, {request.Access.ToString().ToLowerInvariant()}", ct);
        return new AgentSaveResult(saved, []);
    }

    public async Task<bool> SetAccessAsync(long agentId, ConnectorAccess access, CancellationToken ct)
    {
        if (await ConnectorOfAsync(agentId, ct) is not var (connector, agent) || !await store.SetAccessAsync(agentId, access, ct))
        {
            return false;
        }

        // Opened up for the first time: everything the app offers becomes usable, and each change asks first. Choices made earlier stay.
        if (access == ConnectorAccess.Change)
        {
            var changing = (await store.ListToolsAsync(agentId, ct)).Where(tool => tool.Kind == ConnectorToolKind.Change).ToList();
            if (changing.All(tool => !tool.Enabled))
            {
                foreach (var tool in changing.Where(tool => tool.Review == ConnectorToolReview.None))
                {
                    await store.SetToolAsync(agentId, tool.RemoteName, enabled: true, asksFirst: true, ct);
                }
            }
        }

        await ChangedAsync("connector.access", connector, $"{agent.Name}: {access.ToString().ToLowerInvariant()}", ct);
        return true;
    }

    public async Task<bool> SetToolAsync(long agentId, string remoteName, bool enabled, bool asksFirst, CancellationToken ct)
    {
        if (await ConnectorOfAsync(agentId, ct) is not var (connector, agent) || !await store.SetToolAsync(agentId, remoteName, enabled, asksFirst, ct))
        {
            return false;
        }

        await ChangedAsync("connector.tool", connector, $"{agent.Name}, {ConnectorRules.OneLine(remoteName, 80)}: {(enabled ? asksFirst ? "on, asks first" : "on, runs without asking" : "off")}", ct);
        return true;
    }

    /// <summary>
    /// Saves how far an agent may go and what it may do with each tool the owner decided on, as one step: both or neither. False when the agent is gone.
    /// </summary>
    public async Task<bool> SavePermissionsAsync(long agentId, ConnectorAccess access, IReadOnlyList<ConnectorChoice> choices, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(choices);
        if (await ConnectorOfAsync(agentId, ct) is not var (connector, agent) || !await store.SavePermissionsAsync(agentId, access, choices, ct))
        {
            return false;
        }

        var tools = choices.Select(choice => $"{ConnectorRules.OneLine(choice.RemoteName, 80)} {(!choice.Enabled ? "off" : choice.AsksFirst ? "asks first" : "runs without asking")}");
        await ChangedAsync("connector.permissions", connector, $"{agent.Name}: {string.Join(", ", tools.Prepend(access.ToString().ToLowerInvariant()))}", ct);
        return true;
    }

    /// <summary>Shows or hides the app's window. A running copy ends, so the next call starts one the new way.</summary>
    public async Task<bool> SetWindowAsync(long id, bool shown, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } connector || !HasWindow(connector) || !await store.SetWindowAsync(id, shown, time.GetUtcNow(), ct))
        {
            return false;
        }

        await hub.CloseAsync(id);
        await ChangedAsync("connector.window", connector, shown ? "shown" : "hidden", ct);
        return true;
    }
    private async Task<(Connector Connector, AgentDefinition Agent)?> ConnectorOfAsync(long agentId, CancellationToken ct) =>
        await agents.GetAsync(agentId, ct) is { ConnectorId: { } id } agent && await store.GetAsync(id, ct) is { } connector ? (connector, agent) : null;

    /// <summary>Reads the app's tool list now. Null when it worked, otherwise why not.</summary>
    public async Task<string?> RefreshAsync(long id, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { State: ConnectorState.Connected } connector)
        {
            return "It is not connected.";
        }

        try
        {
            await hub.RefreshToolsAsync(connector, ct);
            return null;
        }
        catch (Exception ex) when (ex is ConnectorSignedOutException or ConnectorUnavailableException)
        {
            return ex.Message;
        }
    }

    /// <summary>Stops its agents' runs and deletes the sign-in. A shipped connector keeps its agents, switched off; one added by address goes with them.</summary>
    public async Task<bool> DisconnectAsync(long id, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } connector)
        {
            return false;
        }

        var own = (await agents.ListAsync(ct)).Where(agent => agent.ConnectorId == id).Select(agent => agent.Id).ToList();
        foreach (var agentId in own)
        {
            runs.CancelAgent(agentId);
        }

        await hub.CloseAsync(id);
        if (!await store.DisconnectAsync(id, remove: connector.Source == ConnectorSource.Address, AuthDefaults.AdminActor, time.GetUtcNow(), ct))
        {
            return false;
        }

        // Again, now that they are off or gone: a task claimed meanwhile had read its agent before its run could be stopped above.
        foreach (var agentId in own)
        {
            runs.CancelAgent(agentId);
        }

        if (connector.IsProgram)
        {
            localApps.Keep(connector.Slug, null);
        }
        await ChangedAsync("connector.disconnected", connector, null, ct);
        return true;
    }

    private async Task RunAsync(ConnectorAttempt attempt, Plan plan, ConnectorAccess access, Connector? existing)
    {
        if (plan.Manifest is not { Local: not null })
        {
            await ConnectAsync(attempt, plan, access, existing);
            return;
        }

        var gate = _installing.GetOrAdd(plan.Slug, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await ConnectAsync(attempt, plan, access, existing);
            // What is connected now stays, whether this try worked or not; without a connection nothing does.
            var kept = await store.GetBySlugAsync(plan.Slug, CancellationToken.None);
            localApps.Keep(plan.Slug, kept is { IsProgram: true, State: not ConnectorState.Disconnected } ? kept.Address : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "What {Connector} left on the disk could not be tidied up", plan.Slug);
        }
        finally
        {
            gate.Release();
        }
    }

    // Puts the app's program on this computer; null for an app on the internet.
    private async Task<ConnectorProgram?> InstallAsync(ConnectorAttempt attempt, Plan plan, Connector? existing, CancellationToken ct)
    {
        if (plan.Manifest is not { Local: { } app } manifest)
        {
            return null;
        }

        await attempt.StepAsync($"Installing {app.Package} {app.Version} from npm, about {app.SizeMb} MB. This can take a minute.");
        if (existing is not null)
        {
            // Its running copy would hold on to the files.
            await hub.CloseAsync(existing.Id);
        }

        await localApps.InstallAsync(manifest, ct);
        await attempt.StepAsync("Installed. Starting it and reading its tools.");
        // Only its tool list is read, which opens no window.
        return await localApps.LaunchAsync(manifest.Id, manifest.Address, window: false, ct);
    }

    private async Task ConnectAsync(ConnectorAttempt attempt, Plan plan, ConnectorAccess access, Connector? existing)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(attempt.Cancellation.Token);
        limit.CancelAfter(plan.Manifest?.Local is null ? McpConnectorGateway.SignInTimeout + TimeSpan.FromMinutes(1) : InstallTime);
        try
        {
            var program = await InstallAsync(attempt, plan, existing, limit.Token);
            // The list is read as for an agent that may change things, so the owner sees every tool the app has.
            var target = await ConnectorHub.BuildTargetAsync(new Uri(plan.Address), plan.SignIn, ConnectorAccess.Change, plan.Manifest, attempt, hub.RedirectAddress, attempt, program, limit.Token);
            IReadOnlyList<RemoteConnectorTool> remote;
            await using (var session = await gateway.OpenAsync(target, limit.Token))
            {
                remote = await session.ListToolsAsync(limit.Token);
            }

            if (remote.Count == 0)
            {
                await attempt.FailedAsync(plan.SignIn == ConnectorSignIn.None ? $"{plan.Name} answered, but offers no tools." : $"{plan.Name} answered, but offers no tools to this account.");
                return;
            }

            // Signing in again keeps what the owner chose for each tool of each agent; connecting anew starts over, and agents the owner added stay off.
            var again = existing is { State: not ConnectorState.Disconnected };
            var mine = existing is null ? [] : (await agents.ListAsync(limit.Token)).Where(agent => agent.ConnectorId == existing.Id).ToList();
            if (again && mine.FirstOrDefault(agent => agent.IsConnectorMain) is { } main)
            {
                access = main.Access;
            }

            async Task<IReadOnlyList<ConnectorTool>> ToolsForAsync(long? agentId, ConnectorAccess may)
            {
                var known = again && agentId is { } id ? await store.ListToolsAsync(id, limit.Token) : [];
                return ConnectorRules.Merge(existing?.Id ?? 0, plan.Slug, may, remote, known.Count > 0 ? known : null, plan.Manifest?.Tools);
            }

            var tools = await ToolsForAsync(mine.FirstOrDefault(agent => agent.IsConnectorMain)?.Id, access);
            var others = new Dictionary<long, IReadOnlyList<ConnectorTool>>();
            foreach (var other in mine.Where(agent => !agent.IsConnectorMain))
            {
                others[other.Id] = await ToolsForAsync(other.Id, other.Access);
            }

            var secrets = attempt.Secrets.ToDictionary(secret => secret.Key, secret => secret.Value);
            var saved = await store.ConnectAsync(
                new NewConnection(plan.Slug, plan.Source, plan.Name, plan.Does, plan.Changes, plan.Address, plan.SignIn, access, tools, secrets, AgentOf(plan), others),
                AuthDefaults.AdminActor,
                time.GetUtcNow(),
                limit.Token);
            if (saved is null)
            {
                await attempt.FailedAsync($"Another agent is already named {ConnectorRules.AgentNameOf(plan.Slug, plan.Source)}. Rename that agent first.");
                return;
            }

            await hub.CloseAsync(saved.Id);
            await ChangedAsync(existing is { State: ConnectorState.SignedOut } ? "connector.signed_in" : "connector.connected", saved, access.ToString().ToLowerInvariant(), CancellationToken.None);
            await attempt.ConnectedAsync(saved.Id);
        }
        catch (OperationCanceledException)
        {
            await attempt.FailedAsync(attempt.Cancellation.IsCancellationRequested ? "You cancelled it."
                : plan.Manifest?.Local is not null ? "It took too long. Check the internet connection, then try again."
                : plan.SignIn == ConnectorSignIn.None ? "The app did not answer in time." : "Nobody finished the sign-in in time. Start again.");
        }
        catch (Exception ex) when (ex is ConnectorSignedOutException or ConnectorUnavailableException)
        {
            logger.LogWarning(ex, "The connector {Connector} could not be connected", plan.Slug);
            // An open app has no sign-in that could have ended: it asks for one that Waymark does not offer.
            await attempt.FailedAsync(ex is ConnectorSignedOutException && plan.SignIn == ConnectorSignIn.None ? NeedsSignIn : ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Connecting {Connector} failed unexpectedly", plan.Slug);
            await attempt.FailedAsync("That did not work. The Live page has the details.");
        }
    }

    private static AgentSettings AgentOf(Plan plan) => new(
        ConnectorRules.AgentNameOf(plan.Slug, plan.Source),
        ConnectorRules.OneLine($"{plan.Name}: {plan.Does}", AgentRules.MaxDescriptionLength),
        Provider,
        plan.Manifest?.Agent?.Model ?? ConnectorManifests.DefaultModel,
        ConnectorRules.Instructions(plan.Name, plan.Does, plan.Manifest?.Agent?.Instructions, local: plan.IsLocal),
        [],
        [],
        AgentApprovalMode.Ask,
        AgentRules.DefaultLimits with
        {
            DailyTokenBudget = plan.Manifest?.Agent?.DailyTokens ?? ConnectorManifests.DefaultDailyTokens,
        },
        [],
        true,
        AgentKind.Conversation);

    /// <param name="shipped">Whether a connector of that name comes with Waymark: its list entry would be taken for this one.</param>
    private List<string> Errors(Plan plan, ConnectRequest request, Connector? existing, bool shipped)
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(request.Access))
        {
            errors.Add("Choose what its agent may do.");
        }

        // Connecting a stored app again goes by its address, which was checked for the owner's choice when it was added. An app Waymark installs has none.
        var problem = plan.Manifest?.Local is not null ? null
            : request.Address?.Local ?? plan.IsLocal ? ConnectorRules.LocalAddressError(plan.Address, hub.OwnPorts) : ConnectorRules.AddressError(plan.Address);
        if (problem is { } address)
        {
            errors.Add(address);
        }

        if (request.Address is null)
        {
            return errors;
        }

        if (!AgentRules.IsValidName(plan.Slug))
        {
            errors.Add($"The agent's name must be 2 to {AgentRules.MaxNameLength} lower-case letters, digits or single hyphens, such as shop-orders.");
        }
        else if (AgentAdminService.NameError(null, plan.Slug) is { } nameError)
        {
            errors.Add(nameError);
        }
        else if (existing is not null || shipped)
        {
            errors.Add($"There already is a connector named {plan.Slug}.");
        }

        if (plan.Does.Length == 0)
        {
            errors.Add("Say in one line what the app is for: Claude reads it to know when to ask its agent.");
        }

        return errors;
    }

    // What the owner typed, or for signing in again what is stored when the field was left empty.
    private async Task KeepSecretsAsync(ConnectorAttempt attempt, Plan plan, ConnectRequest request, Connector? existing, List<string> errors, CancellationToken ct)
    {
        async Task KeepAsync(string kind, string? typed, string label, bool required)
        {
            var value = (typed ?? string.Empty).Trim();
            if (value.Length > MaxSecretChars || value.Any(char.IsControl))
            {
                errors.Add($"{label}: paste it as one piece of text.");
                return;
            }

            if (value.Length == 0 && existing is { State: not ConnectorState.Disconnected })
            {
                value = await store.ReadSecretAsync(existing.Id, kind, ct) ?? string.Empty;
            }

            if (value.Length > 0)
            {
                attempt.Keep(kind, value);
            }
            else if (required)
            {
                errors.Add($"{label} is missing.");
            }
        }

        if (plan.SignIn == ConnectorSignIn.Token)
        {
            await KeepAsync(ConnectorSecrets.Token, request.Token, "The access token", true);
        }

        if (plan.SignIn == ConnectorSignIn.OwnApp)
        {
            await KeepAsync(ConnectorSecrets.ClientId, request.ClientId, "The client ID", true);
            await KeepAsync(ConnectorSecrets.ClientSecret, request.ClientSecret, "The client secret", false);
        }

        foreach (var field in plan.Manifest?.SignIn.Fields ?? [])
        {
            await KeepAsync(ConnectorSecrets.Field(field.Header), request.Fields?.GetValueOrDefault(field.Header), field.Label, field.Required);
        }
    }

    private async Task ChangedAsync(string action, Connector connector, string? detail, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, connector.Slug, AuditOutcome.Ok, detail), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }

        await events.PublishAsync(new ConnectorsChanged(connector.Id));
        await events.PublishAsync(new AgentsChanged(null));
        signal.Notify();
    }

    private async Task AnnounceAsync(ConnectorAttempt attempt) => await events.PublishAsync(new ConnectorAttemptChanged(attempt.Id));

    private void Forget()
    {
        var before = time.GetUtcNow() - KeepEnded;
        foreach (var attempt in _attempts.Values.Where(attempt => attempt.IsOver && attempt.ExpiresUtc < before))
        {
            _attempts.TryRemove(attempt.Id, out _);
        }
    }

    private static bool SameState(string? mine, string theirs) =>
        mine is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(mine), Encoding.UTF8.GetBytes(theirs));

    private sealed record Plan(string Slug, ConnectorSource Source, string Name, string Does, string Changes, string Address, ConnectorSignIn SignIn, ConnectorManifest? Manifest)
    {
        public bool IsLocal => Manifest is null ? Uri.TryCreate(Address, UriKind.Absolute, out var uri) && ConnectorRules.IsLocal(uri) : Manifest.Local is not null;
    }
}
