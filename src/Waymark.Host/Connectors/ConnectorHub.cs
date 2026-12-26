using System.Collections.Concurrent;
using System.Text.Json;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Events;
using Waymark.Host.Edge;

namespace Waymark.Host.Connectors;

/// <summary>What an agent of a connected app may use in one run, or why it cannot start.</summary>
/// <param name="Instructions">What an agent the owner added is told: the rules every agent of an app works by, then the owner's own text. Null for the main one.</param>
public sealed record ConnectorRun(Connector? Connector, IReadOnlyList<ConnectorTool> Tools, string? Problem, string? Instructions = null);

/// <summary>
/// The connected apps while Waymark runs: an open session per app, shared by all its agents and closed when idle; the app's tool list, read again
/// from time to time; and the one rule about who may call a connector tool (an agent of that connector, within its own choices, and nobody else).
/// </summary>
public sealed class ConnectorHub : IAsyncDisposable
{
    public const string CallbackPath = "/connectors/callback";

    /// <summary>A tool list older than this is read again before the agent's next run.</summary>
    public static readonly TimeSpan ToolsFreshFor = TimeSpan.FromHours(1);

    /// <summary>Shorter than the pipeline's own limit, so the agent hears that a change may have happened rather than only that time ran out.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(50);

    private static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(10);

    /// <summary>Short beside <see cref="IdleAfter"/>, so a browser window closes about when the page says it does.</summary>
    private static readonly TimeSpan IdleCheck = TimeSpan.FromMinutes(1);

    private readonly IConnectorStore _store;
    private readonly IAgentStore _agents;
    private readonly IConnectorGateway _gateway;
    private readonly ILocalApps _localApps;
    private readonly ConnectorCatalog _catalog;
    private readonly EdgeOptions _edge;
    private readonly IEventBus _events;
    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorHub> _logger;
    private readonly ConcurrentDictionary<(long ConnectorId, ConnectorAccess Access, long AgentId), Slot> _slots = new();
    private readonly ITimer _idle;

    public ConnectorHub(
        IConnectorStore store, IAgentStore agents, IConnectorGateway gateway, ILocalApps localApps, ConnectorCatalog catalog, EdgeOptions edge, IEventBus events, TimeProvider time, ILogger<ConnectorHub> logger)
    {
        _store = store;
        _agents = agents;
        _gateway = gateway;
        _localApps = localApps;
        _catalog = catalog;
        _edge = edge;
        _events = events;
        _time = time;
        _logger = logger;
        _idle = time.CreateTimer(_ => _ = CloseIdleAsync(), null, IdleCheck, IdleCheck);
    }

    /// <summary>Where an app sends the owner back to: the admin listener, which only this computer reaches.</summary>
    public Uri RedirectAddress => new($"http://localhost:{_edge.AdminPort}{CallbackPath}");

    /// <summary>Waymark's own ports, which are never an app on this computer.</summary>
    public IReadOnlyCollection<int> OwnPorts => _edge.Ports;

    /// <summary>The tools a connector's agent may use now, after reading the app's list again when it is old.</summary>
    public async Task<ConnectorRun> PrepareAsync(AgentDefinition agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.ConnectorId is not { } id || await _store.GetAsync(id, ct).ConfigureAwait(false) is not { } connector)
        {
            return new ConnectorRun(null, [], "Its connector no longer exists.");
        }

        if (connector.State == ConnectorState.Connected && (connector.ToolsReadUtc is not { } read || _time.GetUtcNow() - read >= ToolsFreshFor))
        {
            try
            {
                await RefreshToolsAsync(connector, ct).ConfigureAwait(false);
            }
            catch (ConnectorUnavailableException ex)
            {
                // The list from last time still says what the agent may do; a call will say that the app is down.
                _logger.LogWarning(ex, "The tools of connector {Connector} could not be read again", connector.Slug);
            }
            catch (ConnectorSignedOutException)
            {
                // Recorded where it was found; the state read below says it.
            }

            connector = await _store.GetAsync(id, ct).ConfigureAwait(false) ?? connector;
        }

        if (connector.State != ConnectorState.Connected)
        {
            return new ConnectorRun(connector, [], HoldText(connector));
        }

        // The rules every agent of an app works by come first, whatever the owner wrote for this one; the main agent's instructions hold them already.
        var instructions = agent.IsConnectorMain ? null : ConnectorRules.Instructions(connector.Name, connector.Does, _catalog.Find(connector.Slug)?.Agent?.Instructions, agent.Settings.Instructions, connector.IsLocal);
        var tools = (await _store.ListToolsAsync(agent.Id, ct).ConfigureAwait(false)).Where(tool => tool.IsUsable(agent.Access)).ToList();
        return tools.Count > 0
            ? new ConnectorRun(connector, tools, null, instructions)
            : new ConnectorRun(connector, [], $"Every tool of {connector.Name} is off for {agent.Name}. Switch on what it may use on the connector's page.");
    }

    /// <summary>Why a connector that is not connected holds up its agents.</summary>
    public static string HoldText(Connector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        return connector.State == ConnectorState.Disconnected
            ? $"{connector.Name} is not connected. Connect it on the Connectors page."
            : $"{connector.Name} is signed out. Sign in again on the Connectors page.";
    }

    /// <summary>The tools an agent of a connected app may use now; empty for every other agent.</summary>
    public async Task<IReadOnlyList<ConnectorTool>> ToolsOfAsync(long agentId, CancellationToken ct) =>
        await FindAsync(agentId, ct).ConfigureAwait(false) is var (connector, agent) && connector.State == ConnectorState.Connected
            ? [.. (await _store.ListToolsAsync(agentId, ct).ConfigureAwait(false)).Where(tool => tool.IsUsable(agent.Access))]
            : [];

    /// <summary>Null when this caller may call the connector tool now; otherwise why not.</summary>
    /// <param name="agentId">The background agent that calls; null for any other client.</param>
    public async Task<string?> RefusalAsync(long? agentId, string tool, CancellationToken ct)
    {
        if (agentId is not { } id)
        {
            return $"There is no tool '{tool}' for you. A connected app is used through its own agent: agents(action='list') shows them.";
        }

        if (await FindAsync(id, ct).ConfigureAwait(false) is not var (connector, agent))
        {
            return $"The tool '{tool}' belongs to a connected app this agent does not have.";
        }

        if (connector.State != ConnectorState.Connected)
        {
            return HoldText(connector);
        }

        var found = (await _store.ListToolsAsync(id, ct).ConfigureAwait(false)).FirstOrDefault(entry => string.Equals(entry.Name, tool, StringComparison.Ordinal));
        return found is null
            ? $"The tool '{tool}' does not belong to {connector.Name}, or {connector.Name} no longer offers it."
            : found.IsUsable(agent.Access) ? null : $"The owner has switched off '{found.Label}' for this agent. Continue without it.";
    }

    /// <summary>
    /// Carries out a call that <see cref="RefusalAsync"/> let through. Looking is tried once more when the connection broke; a change never is.
    /// Failures come back as an error result that says what to do next; only the caller's own cancellation throws.
    /// </summary>
    public async Task<ConnectorCallResult> CallAsync(long agentId, string tool, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (await FindAsync(agentId, ct).ConfigureAwait(false) is not var (connector, agent)
            || (await _store.ListToolsAsync(agentId, ct).ConfigureAwait(false)).FirstOrDefault(entry => string.Equals(entry.Name, tool, StringComparison.Ordinal)) is not { } found)
        {
            return new ConnectorCallResult($"The tool '{tool}' is no longer there.", true);
        }

        var changes = found.Kind == ConnectorToolKind.Change;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CallTimeout);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var answer = await WithSessionAsync(connector, agent.Access, agentId, session => session.CallAsync(found.RemoteName, arguments, limit.Token), limit.Token).ConfigureAwait(false);
                return connector.IsProgram && LocalAppRules.BlockedNote(OwnPorts, answer.Text, (arguments?.Values ?? []).Select(value => value.GetRawText())) is { } note
                    ? answer with { Text = answer.Text + note }
                    : answer;
            }
            catch (ConnectorUnavailableException ex) when (!changes && attempt == 1)
            {
                _logger.LogInformation(ex, "A call to {Connector} failed on a broken connection; trying once more", connector.Slug);
            }
            catch (ConnectorUnavailableException ex)
            {
                _logger.LogWarning(ex, "A call to {Connector} failed", connector.Slug);
                return new ConnectorCallResult(ex.Message + (!changes ? string.Empty : ex.NotCarriedOut ? NothingChanged : MayHaveHappened), true);
            }
            catch (ConnectorSignedOutException)
            {
                return new ConnectorCallResult($"{connector.Name} is signed out. Stop here and tell the owner to sign in again on Waymark's Connectors page.", true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("A call to {Connector} took longer than {Seconds} seconds", connector.Slug, CallTimeout.TotalSeconds);
                return new ConnectorCallResult($"{connector.Name} did not answer within {CallTimeout.TotalSeconds:0} seconds.{(changes ? MayHaveHappened : " Ask for less.")}", true);
            }
        }
    }

    private const string MayHaveHappened = " The change may have happened anyway: look before you do anything else, and do not send it again.";
    private const string NothingChanged = " The change was not made.";

    /// <summary>Reads the app's own tool list and stores what is new, changed or gone, for each of its agents.</summary>
    public async Task RefreshToolsAsync(Connector connector, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connector);
        // Read as an agent that may change things: an app that hides its changing tools otherwise would seem to drop them.
        var remote = await WithSessionAsync(connector, ConnectorAccess.Change, NoAgent, session => session.ListToolsAsync(ct), ct).ConfigureAwait(false);
        var byAgent = new Dictionary<long, IReadOnlyList<ConnectorTool>>();
        var changed = false;
        foreach (var agent in (await _agents.ListAsync(ct).ConfigureAwait(false)).Where(agent => agent.ConnectorId == connector.Id))
        {
            var known = await _store.ListToolsAsync(agent.Id, ct).ConfigureAwait(false);
            var merged = ConnectorRules.Merge(connector.Id, connector.Slug, agent.Access, remote, known, _catalog.Find(connector.Slug)?.Tools);
            byAgent[agent.Id] = merged;
            changed |= !merged.SequenceEqual(known);
        }

        await _store.SaveToolsAsync(connector.Id, byAgent, _time.GetUtcNow(), ct).ConfigureAwait(false);
        if (changed)
        {
            await _events.PublishAsync(new ConnectorsChanged(connector.Id)).ConfigureAwait(false);
        }
    }

    /// <summary>Gives up the open sessions of an app, so the next call uses its new sign-in or none at all.</summary>
    public async Task CloseAsync(long connectorId)
    {
        foreach (var slot in _slots.Where(slot => slot.Key.ConnectorId == connectorId).Select(slot => slot.Value))
        {
            if (slot.Current is { } current)
            {
                await DropAsync(slot, current).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _idle.DisposeAsync().ConfigureAwait(false);
        foreach (var id in _slots.Keys.Select(key => key.ConnectorId).Distinct())
        {
            await CloseAsync(id).ConfigureAwait(false);
        }
    }

    private async Task<(Connector Connector, AgentDefinition Agent)?> FindAsync(long agentId, CancellationToken ct) =>
        await _agents.GetAsync(agentId, ct).ConfigureAwait(false) is { ConnectorId: { } id } agent && await _store.GetAsync(id, ct).ConfigureAwait(false) is { } connector
            ? (connector, agent)
            : null;

    /// <summary>The place of the session all agents share.</summary>
    private const long NoAgent = 0;

    // All agents of an app share one session. Only an app that is told by a header whether changes are allowed needs one for each access, and one that
    // holds a single thing at a time (a browser) one for each agent: two agents would take the page from under each other.
    private Slot SlotOf(Connector connector, ConnectorAccess access, long agentId)
    {
        var manifest = _catalog.Find(connector.Slug);
        return _slots.GetOrAdd(
            (connector.Id, manifest?.ChangeHeaders is { Count: > 0 } ? access : ConnectorAccess.Change, manifest?.Local?.SessionPerAgent == true ? agentId : NoAgent),
            _ => new Slot());
    }

    private async Task<T> WithSessionAsync<T>(Connector connector, ConnectorAccess access, long agentId, Func<IConnectorSession, Task<T>> work, CancellationToken ct)
    {
        var slot = SlotOf(connector, access, agentId);
        for (var attempt = 1; ; attempt++)
        {
            var signIn = await SignInNowAsync(connector, ct).ConfigureAwait(false);
            try
            {
                return await OnceAsync(connector, access, slot, work, ct).ConfigureAwait(false);
            }
            catch (ConnectorSignedOutException ex) when (connector.SignIn == ConnectorSignIn.None)
            {
                // An open app has no sign-in that could have ended and none to renew: this call failed, and the next one may work.
                throw new ConnectorUnavailableException($"{connector.Name} asked for a sign-in, although it needs none. It may be a passing fault of the app: try again later.", ex, notCarriedOut: true);
            }
            catch (ConnectorSignedOutException ex) when (attempt == 1)
            {
                // Agents work side by side, and many apps accept a refresh token once: another call may have renewed the sign-in under this one.
                // Then the new one is stored, and the call, which the app never carried out, is made again with it.
                if (signIn is null || string.Equals(signIn, await SignInNowAsync(connector, ct).ConfigureAwait(false), StringComparison.Ordinal))
                {
                    await SignedOutAsync(connector, ex.Message).ConfigureAwait(false);
                    throw;
                }
            }
            catch (ConnectorSignedOutException ex)
            {
                await SignedOutAsync(connector, ex.Message).ConfigureAwait(false);
                throw;
            }
        }
    }

    // Only a browser sign-in is renewed; null for every other kind.
    private async Task<string?> SignInNowAsync(Connector connector, CancellationToken ct) =>
        connector.SignIn is ConnectorSignIn.Browser or ConnectorSignIn.OwnApp ? await _store.ReadSecretAsync(connector.Id, ConnectorSecrets.Tokens, ct).ConfigureAwait(false) : null;

    private async Task<T> OnceAsync<T>(Connector connector, ConnectorAccess access, Slot slot, Func<IConnectorSession, Task<T>> work, CancellationToken ct)
    {
        OpenSession open;
        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            open = slot.Current ??= new OpenSession(await OpenAsync(connector, access, ct).ConfigureAwait(false), _time.GetUtcNow());
            open.Enter();
        }
        finally
        {
            slot.Gate.Release();
        }

        try
        {
            return await work(open.Session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ConnectorUnavailableException or ConnectorSignedOutException)
        {
            await DropAsync(slot, open).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (open.Leave(_time.GetUtcNow()))
            {
                await CloseQuietlyAsync(open).ConfigureAwait(false);
            }
        }
    }

    // Without a session nothing was asked of the app yet, so whatever went wrong here changed nothing in it.
    private async Task<IConnectorSession> OpenAsync(Connector connector, ConnectorAccess access, CancellationToken ct)
    {
        try
        {
            return await _gateway.OpenAsync(await TargetAsync(connector, access, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (ConnectorUnavailableException ex) when (!ex.NotCarriedOut)
        {
            throw new ConnectorUnavailableException(ex.Message, ex, notCarriedOut: true);
        }
    }

    private async Task<ConnectorTarget> TargetAsync(Connector connector, ConnectorAccess access, CancellationToken ct)
    {
        var secrets = new StoredSecrets(_store, connector.Id, _time);
        var program = connector.IsProgram ? await _localApps.LaunchAsync(connector.Slug, connector.Address, connector.ShowWindow, ct).ConfigureAwait(false) : null;
        return await BuildTargetAsync(new Uri(connector.Address), connector.SignIn, access, _catalog.Find(connector.Slug), secrets, RedirectAddress, null, program, ct).ConfigureAwait(false);
    }

    /// <summary>Everything the gateway needs for one app, from its manifest and its stored or just typed sign-in.</summary>
    internal static async Task<ConnectorTarget> BuildTargetAsync(
        Uri address, ConnectorSignIn signIn, ConnectorAccess access, ConnectorManifest? manifest, IConnectorSecrets secrets, Uri redirect, IConnectorSignInPage? page, ConnectorProgram? program, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in manifest?.SignIn.Fields ?? [])
        {
            if (await secrets.ReadAsync(ConnectorSecrets.Field(field.Header), ct).ConfigureAwait(false) is { Length: > 0 } value)
            {
                headers[field.Header] = value;
            }
        }

        if (access == ConnectorAccess.Change)
        {
            foreach (var (header, value) in manifest?.ChangeHeaders ?? new Dictionary<string, string>())
            {
                headers[header] = value;
            }
        }

        // A shipped app is never reached at a local address, whatever its manifest says.
        var local = manifest is null && ConnectorRules.IsLocal(address);
        return new ConnectorTarget(address, signIn, headers, manifest?.SignIn.Scopes ?? [], manifest?.SignIn.Parameters ?? new Dictionary<string, string>(), redirect, secrets, page, local, program);
    }

    private async Task SignedOutAsync(Connector connector, string detail)
    {
        if (await _store.SetStateAsync(connector.Id, ConnectorState.SignedOut, detail, _time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false))
        {
            _logger.LogWarning("The connector {Connector} is signed out: {Detail}", connector.Slug, detail);
            await _events.PublishAsync(new ConnectorsChanged(connector.Id)).ConfigureAwait(false);
        }
    }

    // No new call uses the session; it closes once the calls that already do have ended.
    private async Task DropAsync(Slot slot, OpenSession session)
    {
        await slot.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(slot.Current, session))
            {
                slot.Current = null;
            }
        }
        finally
        {
            slot.Gate.Release();
        }

        if (session.GiveUp())
        {
            await CloseQuietlyAsync(session).ConfigureAwait(false);
        }
    }

    private async Task CloseIdleAsync()
    {
        try
        {
            foreach (var slot in _slots.Values)
            {
                // A slot that is being opened right now is not idle.
                if (!await slot.Gate.WaitAsync(0).ConfigureAwait(false))
                {
                    continue;
                }

                OpenSession? idle = null;
                try
                {
                    if (slot.Current is { } current && current.IsIdle(_time.GetUtcNow()))
                    {
                        (idle, slot.Current) = (current, null);
                    }
                }
                finally
                {
                    slot.Gate.Release();
                }

                if (idle?.GiveUp() == true)
                {
                    await CloseQuietlyAsync(idle).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Idle connector sessions could not be closed");
        }
    }

    private async Task CloseQuietlyAsync(OpenSession session)
    {
        try
        {
            await session.Session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A connector session did not close cleanly");
        }
    }

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public OpenSession? Current;
    }

    /// <summary>
    /// One session and the calls that use it now. Several agents share it, so when it is given up it closes only after the last of their calls: one
    /// agent's broken call must not cut off a change another one is making.
    /// </summary>
    private sealed class OpenSession(IConnectorSession session, DateTimeOffset now)
    {
        private readonly Lock _gate = new();
        private int _calls;
        private bool _givenUp;
        private DateTimeOffset _used = now;

        public IConnectorSession Session { get; } = session;

        public void Enter()
        {
            lock (_gate)
            {
                _calls++;
            }
        }

        /// <returns>True when the caller has to close it: it was given up and this was its last call.</returns>
        public bool Leave(DateTimeOffset now)
        {
            lock (_gate)
            {
                _used = now;
                return --_calls == 0 && _givenUp;
            }
        }

        /// <returns>True when the caller has to close it now; false when a call still uses it, or it was given up before.</returns>
        public bool GiveUp()
        {
            lock (_gate)
            {
                var first = !_givenUp;
                _givenUp = true;
                return first && _calls == 0;
            }
        }

        public bool IsIdle(DateTimeOffset now)
        {
            lock (_gate)
            {
                return _calls == 0 && now - _used >= IdleAfter;
            }
        }
    }

    private sealed class StoredSecrets(IConnectorStore store, long connectorId, TimeProvider time) : IConnectorSecrets
    {
        public Task<string?> ReadAsync(string kind, CancellationToken ct) => store.ReadSecretAsync(connectorId, kind, ct);

        public Task WriteAsync(string kind, string value, CancellationToken ct) => store.WriteSecretAsync(connectorId, kind, value, time.GetUtcNow(), ct);
    }
}
