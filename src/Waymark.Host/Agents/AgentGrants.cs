using System.Collections.Concurrent;
using System.Security.Claims;
using Waymark.Core.Agents;
using Waymark.Core.Auth;
using Waymark.Host.Auth;

namespace Waymark.Host.Agents;

/// <summary>
/// Short-lived bearer values for running tasks, kept in memory only. A task gets one when it starts and loses it when it ends (or when it expires),
/// so nothing an agent holds outlives its task or Waymark itself. The value is the task's way into Waymark's own MCP endpoint, and its grant is
/// what the tool pipeline enforces: the tools and workspaces the owner gave the agent.
/// </summary>
public sealed class AgentGrants(TimeProvider time)
{
    public const string Prefix = "smg_";
    public const string GrantClaim = "agent_grant";
    public const string Kind = "agent";

    private readonly ConcurrentDictionary<string, AgentGrant> _byHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _hashById = new(StringComparer.Ordinal);

    public int Count => _hashById.Count;

    /// <summary>A new bearer value for one task. The value exists only in the result; Waymark keeps its hash.</summary>
    public (string Bearer, AgentGrant Grant) Issue(
        long agentId,
        string agentName,
        long taskId,
        IEnumerable<string> tools,
        IEnumerable<string>? workspaces,
        TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        PruneExpired();

        var bearer = RandomValues.WithPrefix(Prefix);
        var grant = new AgentGrant(
            "grant_" + RandomValues.Hex(8),
            agentId,
            agentName,
            taskId,
            tools.ToHashSet(StringComparer.Ordinal),
            workspaces?.ToHashSet(StringComparer.OrdinalIgnoreCase),
            time.GetUtcNow() + lifetime);
        var hash = HashOf(bearer);
        _byHash[hash] = grant;
        _hashById[grant.Id] = hash;
        return (bearer, grant);
    }

    /// <summary>The grant of a bearer value presented on /mcp, when it is one of ours and still valid; otherwise null.</summary>
    public AgentGrant? Resolve(string? bearer)
    {
        if (bearer is null || !bearer.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        return _byHash.TryGetValue(HashOf(bearer), out var grant) && Valid(grant) ? grant : null;
    }

    /// <summary>The grant by its id, when it is still valid.</summary>
    public AgentGrant? Find(string? grantId)
    {
        if (grantId is null || !_hashById.TryGetValue(grantId, out var hash) || !_byHash.TryGetValue(hash, out var grant))
        {
            return null;
        }

        return Valid(grant) ? grant : null;
    }

    /// <summary>The grant behind a request's user, when the caller is an agent. A user that claims a grant that has ended gets Ended true.</summary>
    public (AgentGrant? Grant, bool Ended) FromUser(ClaimsPrincipal? user)
    {
        var grantId = user?.FindFirst(GrantClaim)?.Value;
        if (grantId is null)
        {
            return (null, false);
        }

        var grant = Find(grantId);
        return (grant, grant is null);
    }

    public void Revoke(string grantId)
    {
        if (grantId is not null && _hashById.TryRemove(grantId, out var hash))
        {
            _byHash.TryRemove(hash, out _);
        }
    }

    /// <summary>The principal the bearer handler signs an agent in with: the agent's client id, the mcp scope, and the grant.</summary>
    public static ClaimsPrincipal ToPrincipal(AgentGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, grant.ClientId),
                new Claim(BearerAuthHandler.ClientClaim, grant.ClientId),
                new Claim(BearerAuthHandler.ScopeClaim, AuthDefaults.McpScope),
                new Claim(BearerAuthHandler.KindClaim, Kind),
                new Claim(GrantClaim, grant.Id),
            ],
            BearerAuthHandler.SchemeName);
        return new ClaimsPrincipal(identity);
    }

    private bool Valid(AgentGrant grant) => grant.ExpiresUtc > time.GetUtcNow();

    private void PruneExpired()
    {
        var now = time.GetUtcNow();
        foreach (var (hash, grant) in _byHash)
        {
            if (grant.ExpiresUtc <= now)
            {
                _byHash.TryRemove(hash, out _);
                _hashById.TryRemove(grant.Id, out _);
            }
        }
    }

    private static string HashOf(string bearer) => Convert.ToHexString(Sha256Hasher.Hash(bearer));
}
