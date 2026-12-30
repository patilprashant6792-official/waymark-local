using System.Text.Json;
using System.Text.Json.Serialization;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents;

/// <summary>What the owner lets Claude do with agents, as saved. A saved value that cannot be read allows nothing, and the page shows it that way.</summary>
public sealed class AgentCreationSettings(IConfigStore config, IAuditStore audit, IEventBus events, AgentWorkSignal signal, TimeProvider time, ILogger<AgentCreationSettings> logger)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public async Task<AgentCreationPolicy> GetAsync(CancellationToken ct)
    {
        if (await config.GetAsync(SettingScope.Global, SettingKeys.AgentCreation, ct).ConfigureAwait(false) is not { } saved)
        {
            return AgentCreationRules.DefaultPolicy;
        }

        try
        {
            if (JsonSerializer.Deserialize<AgentCreationPolicy>(saved.ValueJson, Json) is { } policy && AgentCreationRules.Errors(policy).Count == 0)
            {
                return policy;
            }

            logger.LogWarning("The setting {Key} holds values that are not allowed; no agent can be created until it is saved again", SettingKeys.AgentCreation);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The setting {Key} cannot be read; no agent can be created until it is saved again", SettingKeys.AgentCreation);
        }

        return AgentCreationRules.ClosedPolicy;
    }

    /// <summary>Saves the policy; what is wrong with it otherwise.</summary>
    public async Task<IReadOnlyList<string>> SaveAsync(AgentCreationPolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var clean = policy with { Models = [.. (policy.Models ?? []).Select(model => (model ?? string.Empty).Trim()).Where(model => model.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)] };
        var errors = AgentCreationRules.Errors(clean);
        if (errors.Count > 0)
        {
            return errors;
        }

        await config.SetAsync(SettingScope.Global, SettingKeys.AgentCreation, JsonSerializer.Serialize(clean, Json), AuthDefaults.AdminActor, ct).ConfigureAwait(false);
        try
        {
            await audit.AppendAsync(
                AuditEntries.Create(
                    time, AuditCategory.Config, "agent.creation.saved", AuthDefaults.AdminActor, null, AuditOutcome.Ok,
                    $"temporary {clean.Temporary}, permanent {clean.Permanent}, still ask when it can change something {(clean.AskWhenItCanChange ? "on" : "off")}, changes {(clean.Edits ? "ask" : "off")}, {clean.IdleMinutes} min idle, {clean.MaxAlive} at once, {clean.DailyTokens} tokens a day, models {string.Join(", ", clean.Models)}"),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for the saved rules about creating agents");
        }

        await events.PublishAsync(new AgentsChanged(null)).ConfigureAwait(false);
        signal.Notify();
        return [];
    }
}

/// <summary>The daily budget all temporary agents share, those already deleted included: otherwise new ones could go on spending all day.</summary>
public sealed class AgentTemporaryBudget(IAgentStore agents, AgentCreationSettings settings, TimeProvider time)
{
    public async Task<(long Spent, long Limit)> TodayAsync(CancellationToken ct)
    {
        var policy = await settings.GetAsync(ct).ConfigureAwait(false);
        return (await agents.TemporaryTokensAsync(AgentWorker.StartOfDay(time.GetUtcNow()), ct).ConfigureAwait(false), policy.DailyTokens);
    }

    /// <summary>What is spent and the limit when nothing is left; null while temporary agents may work.</summary>
    public async Task<(long Spent, long Limit)?> SpentAsync(CancellationToken ct)
    {
        var (spent, limit) = await TodayAsync(ct).ConfigureAwait(false);
        return limit > 0 && spent >= limit ? (spent, limit) : null;
    }
}
