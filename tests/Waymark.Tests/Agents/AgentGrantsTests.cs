using System.Security.Claims;
using Waymark.Host.Agents;
using Waymark.Host.Auth;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentGrantsTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AnIssuedBearerResolvesToItsGrant()
    {
        var grants = new AgentGrants(new StepClock(T1));

        var (bearer, grant) = grants.Issue(3, "memory-curator", 9, ["code_read", "memory_save"], ["Shop"], TimeSpan.FromMinutes(20));

        Assert.StartsWith(AgentGrants.Prefix, bearer, StringComparison.Ordinal);
        var resolved = grants.Resolve(bearer);
        Assert.Same(grant, resolved);
        Assert.Equal((3L, "memory-curator", 9L), (grant.AgentId, grant.AgentName, grant.TaskId));
        Assert.True(grant.Tools.SetEquals(["code_read", "memory_save"]));
        Assert.True(grant.Workspaces!.Contains("shop"));
        Assert.Equal(T1.AddMinutes(20), grant.ExpiresUtc);
        Assert.Equal(1, grants.Count);
    }

    [Fact]
    public void NoWorkspacesMeansEveryWorkspace()
    {
        var grants = new AgentGrants(new StepClock(T1));

        var (_, grant) = grants.Issue(3, "a1", 9, ["code_read"], null, TimeSpan.FromMinutes(1));

        Assert.Null(grant.Workspaces);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("smk_not-an-agent")]
    [InlineData("smg_unknown-value-of-the-right-shape")]
    public void OtherValuesResolveToNothing(string? bearer)
    {
        var grants = new AgentGrants(new StepClock(T1));
        grants.Issue(3, "a1", 9, ["code_read"], null, TimeSpan.FromMinutes(1));

        Assert.Null(grants.Resolve(bearer));
    }

    [Fact]
    public void AGrantEndsWhenItExpires()
    {
        var clock = new StepClock(T1);
        var grants = new AgentGrants(clock);
        var (bearer, grant) = grants.Issue(3, "a1", 9, ["code_read"], null, TimeSpan.FromMinutes(1));

        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(grants.Resolve(bearer));
        Assert.Null(grants.Find(grant.Id));
    }

    [Fact]
    public void ExpiredGrantsAreDroppedWhenTheNextOneIsIssued()
    {
        var clock = new StepClock(T1);
        var grants = new AgentGrants(clock);
        grants.Issue(3, "a1", 9, ["code_read"], null, TimeSpan.FromMinutes(1));
        clock.Advance(TimeSpan.FromMinutes(2));

        grants.Issue(3, "a1", 10, ["code_read"], null, TimeSpan.FromMinutes(1));

        Assert.Equal(1, grants.Count);
    }

    [Fact]
    public void ARevokedGrantEndsAtOnce()
    {
        var grants = new AgentGrants(new StepClock(T1));
        var (bearer, grant) = grants.Issue(3, "a1", 9, ["code_read"], null, TimeSpan.FromHours(1));

        grants.Revoke(grant.Id);

        Assert.Null(grants.Resolve(bearer));
        Assert.Equal(0, grants.Count);
        grants.Revoke(grant.Id);
    }

    [Fact]
    public void ThePrincipalNamesTheAgentAndCarriesTheGrant()
    {
        var grants = new AgentGrants(new StepClock(T1));
        var (_, grant) = grants.Issue(3, "memory-curator", 9, ["code_read"], null, TimeSpan.FromHours(1));

        var principal = AgentGrants.ToPrincipal(grant);

        Assert.Equal("agent:memory-curator", principal.FindFirst(BearerAuthHandler.ClientClaim)?.Value);
        Assert.Equal("mcp", principal.FindFirst(BearerAuthHandler.ScopeClaim)?.Value);
        Assert.Equal(AgentGrants.Kind, principal.FindFirst(BearerAuthHandler.KindClaim)?.Value);
        Assert.True(principal.Identity!.IsAuthenticated);
        var (found, ended) = grants.FromUser(principal);
        Assert.Same(grant, found);
        Assert.False(ended);
    }

    [Fact]
    public void AUserWhoseGrantEndedIsMarkedEnded()
    {
        var grants = new AgentGrants(new StepClock(T1));
        var (_, grant) = grants.Issue(3, "a1", 9, ["code_read"], null, TimeSpan.FromHours(1));
        var principal = AgentGrants.ToPrincipal(grant);
        grants.Revoke(grant.Id);

        var (found, ended) = grants.FromUser(principal);

        Assert.Null(found);
        Assert.True(ended);
    }

    [Fact]
    public void AnOrdinaryClientIsNoAgent()
    {
        var grants = new AgentGrants(new StepClock(T1));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(BearerAuthHandler.ClientClaim, "claude")], "Waymark"));

        Assert.Equal((null, false), grants.FromUser(principal));
        Assert.Equal((null, false), grants.FromUser(null));
    }

    [Fact]
    public void ALifetimeMustBePositive()
    {
        var grants = new AgentGrants(new StepClock(T1));

        Assert.Throws<ArgumentOutOfRangeException>(() => grants.Issue(3, "a1", 9, [], null, TimeSpan.Zero));
    }
}
