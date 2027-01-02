using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>What the owner can do about a hold, so that the pages can lead there.</summary>
public enum AgentHoldFix
{
    None,

    /// <summary>No key is saved for its provider: the Setup page takes one.</summary>
    AddKey,

    /// <summary>Its app was disconnected, which also switched the agent off: switching it on alone would not help.</summary>
    ConnectApp,

    /// <summary>Its app does not accept the sign-in any more.</summary>
    SignIn,

    /// <summary>It spent its tokens of today: its settings hold the budget.</summary>
    RaiseBudget,

    /// <summary>All temporary agents together spent theirs: the budget they share is under What Claude may do.</summary>
    RaiseSharedBudget
}

/// <summary>Why an agent's queued tasks do not start now, for each of its readers.</summary>
/// <param name="Reason">In full, for the client that gave the work.</param>
/// <param name="Owner">In full, for the owner on Waymark's pages, with times of this computer.</param>
/// <param name="Brief">A few words, for the one line of a card.</param>
public sealed record AgentHold(string Reason, string Owner, string Brief, AgentHoldFix Fix = AgentHoldFix.None)
{
    public static AgentHold Of(string reason) => new(reason, reason, reason);
}

/// <summary>
/// Why an agent's queued tasks do not start now, in one place: the Agents page shows it to the owner and the agents tool tells it to the client
/// that gave the work. A busy agent has no reason here: its next task starts when the current one ends.
/// </summary>
public sealed class AgentReadiness(
    IAgentProviders providers, AgentKeyStore keys, AgentProviderHealth health, TimeProvider? time = null, IConnectorStore? connectors = null, AgentTemporaryBudget? temporary = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The reason as a client reads it, or null when the agent's tasks can start.</summary>
    /// <param name="tokensToday">What the agent's tasks of this UTC day count against its budget.</param>
    public async Task<string?> WaitReasonAsync(AgentDefinition agent, long tokensToday, CancellationToken ct) =>
        (await HoldAsync(agent, tokensToday, ct).ConfigureAwait(false))?.Reason;

    /// <param name="tokensToday">What the agent's tasks of this UTC day count against its budget.</param>
    /// <returns>The reason, or null when its tasks can start.</returns>
    public async Task<AgentHold?> HoldAsync(AgentDefinition agent, long tokensToday, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var app = await ConnectorHoldAsync(agent, ct).ConfigureAwait(false);
        if (!agent.Settings.Enabled)
        {
            return app is { Fix: AgentHoldFix.ConnectApp } ? app : AgentHold.Of("Switched off: queued tasks wait.");
        }

        if (app is not null)
        {
            return app;
        }

        var provider = providers.Find(agent.Settings.Provider);
        if (provider is null)
        {
            return AgentHold.Of($"The provider '{agent.Settings.Provider}' is not available.");
        }

        if (await keys.GetAsync(provider.Id, ct).ConfigureAwait(false) is null)
        {
            var missing = $"No {provider.DisplayName} key: add one on the Setup page.";
            return new AgentHold(missing, missing, "No provider key", AgentHoldFix.AddKey);
        }

        if (health.BlockReason(provider.Id) is { } blocked)
        {
            // A rate limit ends by itself; a rejected key waits for the owner.
            return health.Get(provider.Id).Rejected ? new AgentHold(blocked, blocked, "Key rejected", AgentHoldFix.AddKey) : AgentHold.Of(blocked);
        }

        if (await TemporaryHoldAsync(agent, ct).ConfigureAwait(false) is { } shared)
        {
            return shared;
        }

        var budget = agent.Settings.Limits.DailyTokenBudget;
        if (budget <= 0 || tokensToday < budget)
        {
            return null;
        }

        var clock = BudgetClock();
        var spent = AgentsView.Budget(tokensToday, budget);
        return new AgentHold(
            $"Today's token budget is spent ({spent}): tasks wait until midnight UTC, or until the owner raises the budget on the agent's page.",
            $"Today's token budget is spent ({spent}). Its tasks wait until {clock}, or until you raise the budget in its settings.",
            $"Budget spent until {clock}",
            AgentHoldFix.RaiseBudget);
    }

    /// <summary>Why a temporary agent has to wait: all of them together spent what they may a day. Null for every other agent.</summary>
    public async Task<AgentHold?> TemporaryHoldAsync(AgentDefinition agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!agent.IsTemporary || temporary is null || await temporary.SpentAsync(ct).ConfigureAwait(false) is not { } today)
        {
            return null;
        }

        var clock = BudgetClock();
        var spent = AgentsView.Budget(today.Spent, today.Limit);
        return new AgentHold(
            $"The daily token budget that all temporary agents share is spent ({spent}): their tasks wait until midnight UTC, or until the owner raises it or keeps the agent.",
            $"The daily budget all temporary agents share is spent ({spent}). Its tasks wait until {clock}, or until you raise it under What Claude may do, or keep the agent.",
            $"Shared budget spent until {clock}",
            AgentHoldFix.RaiseSharedBudget);
    }

    // Budgets follow the UTC day; the owner reads when that ends on their own clock.
    private string BudgetClock()
    {
        var midnight = new DateTimeOffset(_time.GetUtcNow().UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        return TimeZoneInfo.ConvertTime(midnight, _time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Why a connected app's agent has to wait: the app is signed out or no longer connected. Null for every other agent.</summary>
    public async Task<AgentHold?> ConnectorHoldAsync(AgentDefinition agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.ConnectorId is not { } id || connectors is null)
        {
            return null;
        }

        return await connectors.GetAsync(id, ct).ConfigureAwait(false) switch
        {
            null => AgentHold.Of("Its connector no longer exists."),
            { State: ConnectorState.Connected } => null,
            { State: ConnectorState.SignedOut } connector => new AgentHold(ConnectorHub.HoldText(connector), ConnectorHub.HoldText(connector), $"{connector.Name} is signed out", AgentHoldFix.SignIn),
            { } connector => new AgentHold(ConnectorHub.HoldText(connector), ConnectorHub.HoldText(connector), $"{connector.Name} is not connected", AgentHoldFix.ConnectApp),
        };
    }
}
