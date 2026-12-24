using Waymark.Core.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>
/// Why an agent's queued tasks do not start now, in one place: the Agents page shows it to the owner and the agents tool tells it to the client
/// that gave the work, in the same words. A busy agent has no reason here: its next task starts when the current one ends.
/// </summary>
public sealed class AgentReadiness(IAgentProviders providers, AgentKeyStore keys, AgentProviderHealth health)
{
    /// <param name="tokensToday">What the agent's tasks of this UTC day count against its budget.</param>
    /// <returns>The reason, or null when its tasks can start.</returns>
    public async Task<string?> WaitReasonAsync(AgentDefinition agent, long tokensToday, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!agent.Settings.Enabled)
        {
            return "Switched off: queued tasks wait.";
        }

        var provider = providers.Find(agent.Settings.Provider);
        if (provider is null)
        {
            return $"The provider '{agent.Settings.Provider}' is not available.";
        }

        if (await keys.GetAsync(provider.Id, ct).ConfigureAwait(false) is null)
        {
            return $"No {provider.DisplayName} key: add one on the Setup page.";
        }

        if (health.BlockReason(provider.Id) is { } blocked)
        {
            return blocked;
        }

        var budget = agent.Settings.Limits.DailyTokenBudget;
        return budget > 0 && tokensToday >= budget
            ? $"Today's token budget is spent ({AgentsView.Budget(tokensToday, budget)}): tasks wait until midnight UTC, or until the owner raises the budget on the agent's page."
            : null;
    }
}
