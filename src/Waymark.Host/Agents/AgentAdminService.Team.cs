using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>One change for several agents; null leaves that setting as each agent has it.</summary>
public sealed record AgentManyChange(bool? On = null, string? Model = null, long? DailyTokens = null);

/// <param name="Changed">How many agents are different now.</param>
/// <param name="Errors">Why others are not, each with the agent's name.</param>
public sealed record AgentManyResult(int Changed, IReadOnlyList<string> Errors);

/// <summary>What the Team page and the limits of an agent ask for beside the single changes.</summary>
public sealed partial class AgentAdminService
{
    /// <summary>What an agent spent on each of the last days, the oldest first and today last, by UTC day like its budget.</summary>
    public async Task<IReadOnlyList<AgentDayTokens>> TokensByDayAsync(long agentId, int days, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        var today = AgentWorker.StartOfDay(time.GetUtcNow());
        var first = today.AddDays(1 - days);
        var spent = (await tasks.TokensByDayAsync(agentId, first, ct)).ToDictionary(day => day.Day, day => day.Tokens);
        return [.. Enumerable.Range(0, days).Select(offset => DateOnly.FromDateTime(first.AddDays(offset).UtcDateTime)).Select(day => new AgentDayTokens(day, spent.GetValueOrDefault(day)))];
    }

    /// <summary>
    /// The same change for several agents the owner picked, one after the other: one that cannot take it is named and the others still change. Null
    /// leaves a setting as it is.
    /// </summary>
    public async Task<AgentManyResult> ChangeManyAsync(IReadOnlyCollection<long> ids, AgentManyChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(change);
        var changed = 0;
        var errors = new List<string>();
        foreach (var id in ids.Distinct())
        {
            if (await agents.GetAsync(id, ct) is not { } agent)
            {
                // Deleted since the owner picked it: nothing is left to change.
                continue;
            }

            var next = agent.Settings with
            {
                Model = change.Model ?? agent.Settings.Model,
                Limits = agent.Settings.Limits with { DailyTokenBudget = change.DailyTokens ?? agent.Settings.Limits.DailyTokenBudget },
            };
            var touched = false;
            if (next.Model != agent.Settings.Model || next.Limits != agent.Settings.Limits)
            {
                var saved = await SaveAsync(id, next, ct, agent.UpdatedUtc);
                if (!saved.Saved)
                {
                    errors.Add($"{agent.Name}: {string.Join(" ", saved.Errors)}");
                    continue;
                }

                touched = true;
            }

            if (change.On is { } on && on != agent.Settings.Enabled)
            {
                if (!await SetEnabledAsync(id, on, ct))
                {
                    errors.Add(agent.BuiltIn is { Retired: true } ? $"{agent.Name} was retired by Waymark and stays off." : $"{agent.Name} could not be switched.");
                    continue;
                }

                touched = true;
            }

            changed += touched ? 1 : 0;
        }

        return new AgentManyResult(changed, errors);
    }
}
