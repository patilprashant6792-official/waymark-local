using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentDelegationTests
{
    private static readonly AgentDefinition Planner = AgentSamples.Definition(1, AgentSamples.Settings(name: "planner", delegates: [2, 3]));
    private static readonly AgentDefinition Curator = AgentSamples.Definition(2, AgentSamples.Settings(name: "curator"));
    private static readonly AgentDefinition Reviewer = AgentSamples.Definition(3, AgentSamples.Settings(name: "reviewer"));
    private static readonly AgentDefinition Stranger = AgentSamples.Definition(4, AgentSamples.Settings(name: "stranger"));

    private static string? NameOf(long id) => id switch { 1 => "planner", 2 => "curator", 3 => "reviewer", 4 => "stranger", _ => null };

    private static AgentCallChain Chain(int depth = 0, params long[] ancestors) => new(100, Planner.Id, depth, ancestors);

    [Fact]
    public void AnMcpClientMayCallAnyAgentThatIsOn() =>
        Assert.Null(AgentDelegation.RunRefusal(null, null, Stranger, 0, NameOf));

    [Fact]
    public void NobodyMayCallASwitchedOffAgent()
    {
        var off = Curator with { Settings = Curator.Settings with { Enabled = false } };

        Assert.Contains("switched off", AgentDelegation.RunRefusal(null, null, off, 0, NameOf), StringComparison.Ordinal);
        Assert.Contains("switched off", AgentDelegation.RunRefusal(Planner, Chain(), off, 0, NameOf), StringComparison.Ordinal);
    }

    [Fact]
    public void AnMcpClientHasACapOnOpenWork()
    {
        Assert.Null(AgentDelegation.RunRefusal(null, null, Curator, AgentDelegation.MaxOpenPerClient - 1, NameOf));
        Assert.Contains("the most one client may have", AgentDelegation.RunRefusal(null, null, Curator, AgentDelegation.MaxOpenPerClient, NameOf), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentMayCallTheAgentsTheOwnerListed()
    {
        Assert.Null(AgentDelegation.RunRefusal(Planner, Chain(), Curator, 0, NameOf));
        Assert.Null(AgentDelegation.RunRefusal(Planner, Chain(), Reviewer, 0, NameOf));
    }

    [Fact]
    public void AnAgentMayNotCallAnAgentItWasNotGivenAndIsToldWhichItMay()
    {
        var refusal = AgentDelegation.RunRefusal(Planner, Chain(), Stranger, 0, NameOf);

        Assert.Equal("The agent 'planner' may not call 'stranger'. It may call: curator, reviewer.", refusal);
    }

    [Fact]
    public void AnAgentWithNoDelegatesMayCallNoneAndAGoneDelegateIsNotNamed()
    {
        Assert.Contains("may not give work to other agents", AgentDelegation.RunRefusal(Curator, Chain(), Planner, 0, NameOf), StringComparison.Ordinal);

        var withGone = Planner with { Settings = Planner.Settings with { Delegates = [2, 99] } };
        Assert.EndsWith("It may call: curator.", AgentDelegation.RunRefusal(withGone, Chain(), Stranger, 0, NameOf), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentNeverCallsItselfEvenWhenListed()
    {
        var selfListed = Planner with { Settings = Planner.Settings with { Delegates = [1, 2] } };

        Assert.Contains("cannot give work to itself", AgentDelegation.RunRefusal(selfListed, Chain(), Planner, 0, NameOf), StringComparison.Ordinal);
    }

    [Fact]
    public void CallingBackAnAgentAboveInTheChainIsRefused()
    {
        // curator (2) asked planner, planner now tries to call curator back.
        Assert.Contains("would loop", AgentDelegation.RunRefusal(Planner, Chain(1, 2), Curator, 0, NameOf), StringComparison.Ordinal);
        Assert.Null(AgentDelegation.RunRefusal(Planner, Chain(1, 4), Curator, 0, NameOf));
    }

    [Fact]
    public void WorkIsPassedOnAtMostThreeLevelsDeep()
    {
        Assert.Null(AgentDelegation.RunRefusal(Planner, Chain(AgentDelegation.DefaultMaxDepth - 1), Curator, 0, NameOf));
        Assert.Contains("at most 3 levels deep", AgentDelegation.RunRefusal(Planner, Chain(AgentDelegation.DefaultMaxDepth), Curator, 0, NameOf), StringComparison.Ordinal);
        Assert.Null(AgentDelegation.RunRefusal(Planner, Chain(7), Curator, 0, NameOf, AgentDelegation.HighestMaxDepth));
        Assert.Contains("at most 8 levels deep", AgentDelegation.RunRefusal(Planner, Chain(8), Curator, 0, NameOf, AgentDelegation.HighestMaxDepth), StringComparison.Ordinal);
        Assert.Contains("MaxDepth is 0", AgentDelegation.RunRefusal(Planner, Chain(0), Curator, 0, NameOf, 0), StringComparison.Ordinal);
        // The limit is on agents calling agents: a client always reaches level 0.
        Assert.Null(AgentDelegation.RunRefusal(null, null, Curator, 0, NameOf, 0));
    }

    [Fact]
    public void OneTaskHasACapOnOpenWork()
    {
        Assert.Null(AgentDelegation.RunRefusal(Planner, Chain(), Curator, AgentDelegation.MaxOpenPerTask - 1, NameOf));
        Assert.Contains("the most one task may have", AgentDelegation.RunRefusal(Planner, Chain(), Curator, AgentDelegation.MaxOpenPerTask, NameOf), StringComparison.Ordinal);
    }

    [Fact]
    public void WaitingForAnIdleAgentNeverDeadlocks() =>
        Assert.False(AgentDelegation.WouldDeadlock(1, 2, _ => null, _ => null));

    [Fact]
    public void WaitingForYourselfDeadlocks() =>
        Assert.True(AgentDelegation.WouldDeadlock(1, 1, _ => null, _ => null));

    [Fact]
    public void WaitingForABusyAgentThatDoesNotWaitIsFine() =>
        Assert.False(AgentDelegation.WouldDeadlock(1, 2, agent => agent == 2 ? 20 : null, _ => null));

    [Fact]
    public void WaitingForAnAgentWhoseWorkWaitsForYouDeadlocks()
    {
        // Agent 2 runs task 20, which waits for agent 1: agent 1 waiting for agent 2 would never end.
        Assert.True(AgentDelegation.WouldDeadlock(1, 2, agent => agent == 2 ? 20 : null, task => task == 20 ? 1 : null));
    }

    [Fact]
    public void AWaitChainThroughOthersIsFollowed()
    {
        // 2 runs 20 waiting on 3; 3 runs 30 waiting on 1.
        long? Running(long agent) => agent switch { 2 => 20, 3 => 30, _ => null };
        long? Awaits(long task) => task switch { 20 => 3, 30 => 1, _ => null };

        Assert.True(AgentDelegation.WouldDeadlock(1, 2, Running, Awaits));
        Assert.False(AgentDelegation.WouldDeadlock(4, 2, Running, task => task == 20 ? 3 : null));
    }

    [Fact]
    public void AWaitChainThatLoopsElsewhereIsTreatedAsNeverEnding()
    {
        // 2 and 3 wait on each other (which the rules prevent): waiting on 2 could never end, and the walk still stops.
        long? Running(long agent) => agent switch { 2 => 20, 3 => 30, _ => null };
        long? Awaits(long task) => task switch { 20 => 3, 30 => 2, _ => null };

        Assert.True(AgentDelegation.WouldDeadlock(1, 2, Running, Awaits));
    }

    [Theory]
    [InlineData(null, AgentPriorities.Normal)]
    [InlineData("normal", AgentPriorities.Normal)]
    [InlineData(" HIGH ", AgentPriorities.High)]
    [InlineData("urgent", AgentPriorities.Normal)]
    public void PrioritiesAreNormalOrHigh(string? priority, int expected) =>
        Assert.Equal(expected, AgentDelegation.PriorityOf(priority));

    [Fact]
    public void WorkAskedForGoesAheadOfJobsAndTheOwnersRunGoesFirst() =>
        Assert.True(AgentPriorities.Job < AgentPriorities.Normal && AgentPriorities.Normal < AgentPriorities.High && AgentPriorities.High < AgentPriorities.Owner && AgentPriorities.Owner <= AgentPriorities.Max);

    [Theory]
    [InlineData(null, 0)]
    [InlineData(-3, 0)]
    [InlineData(12, 12)]
    [InlineData(45, 45)]
    [InlineData(600, 45)]
    public void AWaitIsZeroToFortyFiveSeconds(int? seconds, int expected) =>
        Assert.Equal(expected, AgentDelegation.WaitSecondsOf(seconds));
}
