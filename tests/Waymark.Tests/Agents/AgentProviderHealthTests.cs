using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentProviderHealthTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AnUnknownProviderIsReady() => Assert.Null(new AgentProviderHealth(new StepClock(T1)).BlockReason("anthropic"));

    [Fact]
    public void ARejectedKeyBlocksUntilACallWorks()
    {
        var health = new AgentProviderHealth(new StepClock(T1));

        health.ReportFailure("anthropic", ModelFailure.Unauthorized, null, "Anthropic answered 401.");
        Assert.Equal("Anthropic answered 401.", health.BlockReason("anthropic"));

        health.ReportOk("anthropic");
        Assert.Null(health.BlockReason("anthropic"));
    }

    [Fact]
    public void ARateLimitPausesForTheProvidersTime()
    {
        var clock = new StepClock(T1);
        var health = new AgentProviderHealth(clock);

        health.ReportFailure("anthropic", ModelFailure.RateLimited, TimeSpan.FromMinutes(2), "slow");
        Assert.NotNull(health.BlockReason("anthropic"));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(health.BlockReason("anthropic"));
    }

    [Fact]
    public void ARateLimitWithoutATimePausesTheDefaultAndNeverMoreThanAnHour()
    {
        var health = new AgentProviderHealth(new StepClock(T1));

        health.ReportFailure("a", ModelFailure.RateLimited, null, "slow");
        health.ReportFailure("b", ModelFailure.RateLimited, TimeSpan.FromDays(1), "slow");

        Assert.Equal(T1 + AgentProviderHealth.DefaultPause, health.Get("a").PausedUntil);
        Assert.Equal(T1.AddHours(1), health.Get("b").PausedUntil);
    }

    [Fact]
    public void ATransientFailureDoesNotBlock()
    {
        var health = new AgentProviderHealth(new StepClock(T1));

        health.ReportFailure("anthropic", ModelFailure.Transient, null, "overloaded");

        Assert.Null(health.BlockReason("anthropic"));
        Assert.Equal("overloaded", health.Get("anthropic").Problem);
    }

    [Fact]
    public void APassedCheckClearsARejectionAndKeepsTheModels()
    {
        var health = new AgentProviderHealth(new StepClock(T1));
        health.ReportFailure("anthropic", ModelFailure.Unauthorized, null, "401");

        health.RecordCheck("anthropic", new ModelKeyCheck(true, "works", ["m1"]));

        var state = health.Get("anthropic");
        Assert.False(state.Rejected);
        Assert.Null(health.BlockReason("anthropic"));
        Assert.Equal(["m1"], state.LastCheck!.Models);
        Assert.Equal(T1, state.LastCheckUtc);
    }

    [Fact]
    public void ACheckThatCouldNotBeMadeDoesNotBlock()
    {
        var health = new AgentProviderHealth(new StepClock(T1));

        health.RecordCheck("anthropic", new ModelKeyCheck(false, "Anthropic could not be reached.", []));

        Assert.Null(health.BlockReason("anthropic"));
    }

    [Fact]
    public void ARejectedCheckBlocks()
    {
        var health = new AgentProviderHealth(new StepClock(T1));

        health.RecordCheck("anthropic", new ModelKeyCheck(false, "rejected", [], KeyRejected: true));

        Assert.Equal("rejected", health.BlockReason("anthropic"));
    }

    [Fact]
    public void ResetForgetsEverything()
    {
        var health = new AgentProviderHealth(new StepClock(T1));
        health.ReportFailure("anthropic", ModelFailure.Unauthorized, null, "401");

        health.Reset("anthropic");

        Assert.Equal(new AgentProviderState("anthropic", null, null, false, null, null), health.Get("anthropic"));
    }
}
