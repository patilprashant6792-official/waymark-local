using System.Collections.Concurrent;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>The model providers this build knows, by id.</summary>
public interface IAgentProviders
{
    IReadOnlyList<IAgentModelProvider> All { get; }

    IAgentModelProvider? Find(string? id);
}

public sealed class AgentProviders(IEnumerable<IAgentModelProvider> providers) : IAgentProviders
{
    private readonly IReadOnlyList<IAgentModelProvider> _all = [.. providers.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)];

    public IReadOnlyList<IAgentModelProvider> All => _all;

    public IAgentModelProvider? Find(string? id) =>
        id is null ? null : _all.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>What Waymark learned about a provider lately: its last key check, and whether it must not be used for a while.</summary>
/// <param name="Rejected">The key was refused: nothing is sent until a new key is saved or a test passes.</param>
/// <param name="PausedUntil">A rate or spend limit: no task starts before then.</param>
public sealed record AgentProviderState(
    string Provider,
    ModelKeyCheck? LastCheck,
    DateTimeOffset? LastCheckUtc,
    bool Rejected,
    string? Problem,
    DateTimeOffset? PausedUntil);

/// <summary>
/// Per-provider health, kept in memory: a rejected key stops the worker from starting tasks for that provider (they stay queued), and a rate
/// limit pauses it until the provider's time. A successful run or test clears it.
/// </summary>
public sealed class AgentProviderHealth(TimeProvider time)
{
    /// <summary>A rate limit without a time from the provider pauses the provider this long.</summary>
    public static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MaxPause = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, AgentProviderState> _states = new(StringComparer.OrdinalIgnoreCase);

    public AgentProviderState Get(string provider) =>
        _states.TryGetValue(provider, out var state) ? state : new AgentProviderState(provider, null, null, false, null, null);

    /// <summary>Null when tasks may start for the provider now; otherwise why not.</summary>
    public string? BlockReason(string provider)
    {
        var state = Get(provider);
        if (state.Rejected)
        {
            return state.Problem ?? "The key was rejected.";
        }

        return state.PausedUntil is { } until && until > time.GetUtcNow()
            ? $"Paused until {until.UtcDateTime:HH:mm} UTC after a rate limit."
            : null;
    }

    /// <summary>A key check: a passed one clears what was learned; a rejected key blocks the provider; a check that could not be made changes nothing else.</summary>
    public void RecordCheck(string provider, ModelKeyCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        var now = time.GetUtcNow();
        _states.AddOrUpdate(
            provider,
            _ => new AgentProviderState(provider, check, now, check.KeyRejected, check.Ok ? null : check.Message, null),
            (_, old) => check.Ok
                ? old with { LastCheck = check, LastCheckUtc = now, Rejected = false, Problem = null, PausedUntil = null }
                : old with { LastCheck = check, LastCheckUtc = now, Rejected = old.Rejected || check.KeyRejected, Problem = check.Message });
    }

    public void ReportFailure(string provider, ModelFailure failure, TimeSpan? retryAfter, string message)
    {
        var now = time.GetUtcNow();
        _states.AddOrUpdate(
            provider,
            _ => Apply(new AgentProviderState(provider, null, null, false, null, null)),
            (_, old) => Apply(old));

        AgentProviderState Apply(AgentProviderState state) => failure switch
        {
            ModelFailure.Unauthorized => state with { Rejected = true, Problem = message },
            ModelFailure.RateLimited => state with { PausedUntil = now + Clamp(retryAfter ?? DefaultPause), Problem = message },
            _ => state with { Problem = message },
        };
    }

    /// <summary>A call worked: the key is good and no pause is needed.</summary>
    public void ReportOk(string provider) =>
        _states.AddOrUpdate(
            provider,
            _ => new AgentProviderState(provider, null, null, false, null, null),
            (_, old) => old with { Rejected = false, Problem = null, PausedUntil = null });

    /// <summary>A new key was saved or the key removed: what was learned about the old one no longer applies.</summary>
    public void Reset(string provider) => _states.TryRemove(provider, out _);

    private static TimeSpan Clamp(TimeSpan pause) => pause < TimeSpan.Zero ? TimeSpan.Zero : pause > MaxPause ? MaxPause : pause;
}
