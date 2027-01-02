namespace Waymark.Core.Agents;

/// <summary>A model as its provider lists it.</summary>
/// <param name="Name">What people call it: Claude Haiku 5.5. The id again when the provider gives no name.</param>
/// <param name="Line">The family it belongs to (haiku), as the provider says; null when it says nothing.</param>
/// <param name="MaxInputTokens">How much it reads at once; 0 when unknown.</param>
/// <param name="MaxOutputTokens">How much it writes in one reply; 0 when unknown.</param>
/// <param name="Retiring">The provider said it will stop serving it.</param>
/// <param name="RetiresUtc">When, if the provider says.</param>
public sealed record AgentModelInfo(
    string Id,
    string Name,
    string? Line = null,
    DateTimeOffset? CreatedUtc = null,
    long MaxInputTokens = 0,
    long MaxOutputTokens = 0,
    bool Retiring = false,
    DateTimeOffset? RetiresUtc = null);

/// <summary>What a provider answered when it was asked for its models.</summary>
/// <param name="Problem">Why there is no list, in words for the owner; null when it answered.</param>
/// <param name="KeyRejected">The provider refused the key itself.</param>
public sealed record AgentModelListing(IReadOnlyList<AgentModelInfo> Models, string? Problem = null, bool KeyRejected = false);
