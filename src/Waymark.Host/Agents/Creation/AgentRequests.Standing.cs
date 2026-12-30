using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>Where a request stands besides its time: whether it could still be carried out, and whether the same call was just answered.</summary>
public sealed partial class AgentRequests
{
    /// <summary>
    /// Why a waiting request can only fail, whatever the owner decides: how it ends, the reason for whoever asked, and what the owner reads. Null while
    /// it can still be carried out.
    /// </summary>
    private async Task<(AgentRequestStatus Status, string Reason, string Owner)?> DeadAsync(AgentRequest request, CancellationToken ct)
    {
        if (request.MakerAgentId is { } makerId)
        {
            var maker = await agents.GetAsync(makerId, ct).ConfigureAwait(false);
            if (maker is null)
            {
                return (AgentRequestStatus.Withdrawn, "the agent that asked no longer exists", "The agent that asked for this no longer exists, so nothing was done.");
            }

            if (!AgentCreationRules.MayMake(maker))
            {
                return (AgentRequestStatus.Withdrawn, "the owner no longer lets you create or change agents", $"{maker.Name} may no longer create or change agents, so nothing was done.");
            }

            // Work it had handed on would have been cancelled with it; agents it asked for would only work for nobody.
            if (request.MakerTaskId is { } makerTaskId && await tasks.GetAsync(makerTaskId, ct).ConfigureAwait(false) is { Status: AgentTaskStatus.Cancelled })
            {
                return (AgentRequestStatus.Withdrawn, "the task that asked was cancelled", $"The task of {maker.Name} that asked for this was cancelled, so nothing was done.");
            }
        }

        if (request.Kind != AgentRequestKind.Update || request.Items.Count == 0)
        {
            return null;
        }

        var plan = request.Items[0].Plan;
        var target = plan.TargetId is { } targetId ? await agents.GetAsync(targetId, ct).ConfigureAwait(false) : null;
        return target is null ? (AgentRequestStatus.Outdated, "the agent no longer exists", "That agent no longer exists.")
            : plan.Before is not { } before || !AgentCreationRules.SameWork(target.Settings, before)
                ? (AgentRequestStatus.Outdated, "the agent was changed meanwhile", "The agent was changed since this was asked for, so nothing was done. Claude can look at it again and ask anew.")
                : null;
    }

    private static string? SwitchedOff(AgentRequestKind kind, IReadOnlyList<AgentRequestItem> chosen, AgentCreationPolicy policy) =>
        kind == AgentRequestKind.Update ? policy.Edits ? null : "Changes to agents are"
        : chosen.FirstOrDefault(item => AgentCreationRules.ModeOf(policy, item.Plan.IsTemporary) == AgentCreationMode.Off) is { } off ? $"Creating {(off.Plan.IsTemporary ? "temporary" : "permanent")} agents is"
        : null;

    /// <summary>What the same call made a moment ago. A client that lost the answer sends the call again, and must not get a second set of agents.</summary>
    private Task<AgentRequest?> SentAgainAsync(AgentToolCaller caller, AgentDefinition? maker, string key, CancellationToken ct) =>
        store.FindMadeAsync(caller.ClientId, maker?.Id, key, time.GetUtcNow() - AgentCreationRules.SentAgainWithin, ct);
}
