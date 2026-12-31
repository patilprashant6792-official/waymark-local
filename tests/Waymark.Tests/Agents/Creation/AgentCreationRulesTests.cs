using Waymark.Core.Agents;
using Waymark.Core.Connectors;

namespace Waymark.Tests.Agents;

public sealed class AgentCreationRulesTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheDefaultsAskForEverythingAndAreValid()
    {
        var policy = AgentCreationRules.DefaultPolicy;

        Assert.Empty(AgentCreationRules.Errors(policy));
        Assert.Equal((AgentCreationMode.Ask, AgentCreationMode.Ask, true, true, 60, 5, 2_000_000L), (policy.Temporary, policy.Permanent, policy.Edits, policy.AskWhenItCanChange, policy.IdleMinutes, policy.MaxAlive, policy.DailyTokens));
        Assert.StartsWith("claude-haiku", policy.Models[0], StringComparison.Ordinal);
    }

    public static TheoryData<AgentCreationPolicy, string> WrongPolicies => new()
    {
        { AgentCreationRules.DefaultPolicy with { IdleMinutes = 4 }, "5 to 60" },
        { AgentCreationRules.DefaultPolicy with { IdleMinutes = 61 }, "5 to 60" },
        { AgentCreationRules.DefaultPolicy with { MaxAlive = 0 }, "1 to 20" },
        { AgentCreationRules.DefaultPolicy with { MaxAlive = 21 }, "1 to 20" },
        { AgentCreationRules.DefaultPolicy with { DailyTokens = -1 }, "shared daily budget" },
        { AgentCreationRules.DefaultPolicy with { Models = [] }, "models" },
        { AgentCreationRules.DefaultPolicy with { Models = ["two words"] }, "models" },
        { AgentCreationRules.DefaultPolicy with { Temporary = (AgentCreationMode)9 }, "Off, Ask or Auto" },
    };

    [Theory]
    [MemberData(nameof(WrongPolicies))]
    public void APolicyOutsideTheLimitsIsNamed(AgentCreationPolicy policy, string says) =>
        Assert.Contains(says, Assert.Single(AgentCreationRules.Errors(policy)), StringComparison.Ordinal);

    [Theory]
    [InlineData(AgentCreationMode.Ask, true, true, false, true)]
    [InlineData(AgentCreationMode.Auto, true, true, false, false)]
    [InlineData(AgentCreationMode.Auto, true, true, true, true)]
    [InlineData(AgentCreationMode.Auto, false, true, true, false)]
    [InlineData(AgentCreationMode.Auto, false, false, false, true)]
    public void TheOwnerIsAskedByModeKindAndWhatItCouldChange(AgentCreationMode temporaryMode, bool stillAsk, bool temporary, bool canChange, bool asks)
    {
        var policy = AgentCreationRules.DefaultPolicy with { Temporary = temporaryMode, Permanent = AgentCreationMode.Ask, AskWhenItCanChange = stillAsk };
        var plan = new AgentPlan(AgentSamples.Settings(), temporary ? 60 : null, CanChange: canChange);

        Assert.Equal(asks, AgentCreationRules.MustAsk(policy, [plan]));
        // One approval covers a whole request, so one agent that needs it decides for all.
        Assert.True(!asks || AgentCreationRules.MustAsk(policy, [new AgentPlan(AgentSamples.Settings(), 60), plan]));
    }

    [Theory]
    [InlineData("scan", "tmp-scan")]
    [InlineData("tmp-scan", "tmp-scan")]
    [InlineData("used", "tmp-used-3")]
    public void ATemporaryNameIsMarkedAndFree(string asked, string expected) =>
        Assert.Equal(expected, AgentCreationRules.TemporaryName(asked, name => name is "tmp-used" or "tmp-used-2"));

    [Fact]
    public void ALongNameLeavesRoomForTheMarkAndANumber()
    {
        var name = AgentCreationRules.TemporaryName(new string('a', 31) + "-" + new string('b', 8), taken => !taken.EndsWith("-999", StringComparison.Ordinal));

        Assert.True(AgentRules.IsValidName(name), name);
        Assert.EndsWith("-999", name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tmp-scan", "scan")]
    [InlineData("scan", "scan")]
    [InlineData("tmp-a", "tmp-a")]
    public void TheMarkIsTakenOffOnlyWhenANameIsLeft(string name, string expected) => Assert.Equal(expected, AgentCreationRules.WithoutPrefix(name));

    [Theory]
    [InlineData(null, "claude-haiku-5-5")]
    [InlineData(" ", "claude-haiku-5-5")]
    [InlineData("sonnet", "claude-sonnet-5-5")]
    [InlineData("CLAUDE-SONNET-5-5", "claude-sonnet-5-5")]
    [InlineData("claude", null)]
    [InlineData("opus", null)]
    public void AModelIsTheOneMeantOrNone(string? asked, string? expected) => Assert.Equal(expected, AgentCreationRules.ModelOf(asked, AgentCreationRules.DefaultPolicy.Models));

    [Fact]
    public void NoTimeRunsWhileThereIsWorkOrForAnAgentThatStays()
    {
        var agent = AgentSamples.Definition() with { CreatedUtc = Start, IdleMinutes = 30 };

        Assert.Null(AgentCreationRules.EndsAt(agent, new AgentTaskSummary(1, 1, 0, null, null, 0)));
        Assert.Null(AgentCreationRules.EndsAt(agent, new AgentTaskSummary(1, 0, 1, null, Start, 0)));
        Assert.Null(AgentCreationRules.EndsAt(agent with { IdleMinutes = null }, null));
        Assert.Equal(Start.AddMinutes(30), AgentCreationRules.EndsAt(agent, null));
        Assert.Equal(Start.AddMinutes(50), AgentCreationRules.EndsAt(agent, new AgentTaskSummary(1, 0, 0, AgentTaskStatus.Succeeded, Start.AddMinutes(20), 0)));
    }

    [Theory]
    [InlineData(null, "time starts when its work is done")]
    [InlineData(43 * 60, "43 min left")]
    [InlineData(43 * 60 + 1, "44 min left")]
    [InlineData(60, "less than a minute left")]
    [InlineData(-5, "less than a minute left")]
    public void TheTimeLeftIsSaidInMinutes(int? seconds, string expected) =>
        Assert.Equal(expected, AgentCreationRules.LifeText(seconds is { } left ? Start.AddSeconds(left) : null, Start));

    [Fact]
    public void OnlyAnAllowedAgentThatStaysAndHasTheToolMakesAgents()
    {
        var maker = AgentSamples.Definition(settings: AgentSamples.Settings(tools: ["agents"])) with { MayCreate = true };

        Assert.True(AgentCreationRules.MayMake(maker));
        Assert.False(AgentCreationRules.MayMake(maker with { MayCreate = false }));
        Assert.False(AgentCreationRules.MayMake(maker with { IdleMinutes = 60 }));
        Assert.False(AgentCreationRules.MayMake(maker with { Settings = AgentSamples.Settings() }));
    }

    [Fact]
    public void AChangeNamesEveryFieldAndMarksMoreAccess()
    {
        var before = AgentSamples.Settings(tools: ["code_read", "memory_recall"], workspaces: ["Shop"], mode: AgentApprovalMode.Ask);
        var after = before with
        {
            Tools = ["code_read", "file_write"], Workspaces = ["Shop", "Api"], Delegates = [4, 5], Instructions = "New.", Model = "other", Kind = AgentKind.Conversation, ApprovalMode = AgentApprovalMode.Auto,
        };

        var changes = AgentCreationRules.Changes(before, after, id => id == 4 ? "reviewer" : null).ToDictionary(change => change.Field);

        Assert.Equal(["Tools", "Workspaces", "May hand work to", "File changes"], changes.Values.Where(change => change.MoreAccess).Select(change => change.Field));
        Assert.Equal(("nobody", "an agent that is gone, reviewer"), (changes["May hand work to"].Before, changes["May hand work to"].After));
        Assert.Equal(("Keep flows accurate.", "New."), (changes["Instructions"].Before, changes["Instructions"].After));
        Assert.Contains("Model", changes.Keys);
        Assert.Contains("Kind", changes.Keys);
    }

    [Theory]
    [InlineData(new[] { "Shop" }, new string[0], true)]
    [InlineData(new string[0], new[] { "Shop" }, false)]
    [InlineData(new[] { "Shop", "Api" }, new[] { "Shop" }, false)]
    [InlineData(new[] { "Shop" }, new[] { "Api" }, true)]
    public void NoWorkspaceNamedMeansEveryOne(string[] before, string[] after, bool more) =>
        Assert.Equal(more, Assert.Single(AgentCreationRules.Changes(AgentSamples.Settings(workspaces: before), AgentSamples.Settings(workspaces: after), _ => null)).MoreAccess);

    [Fact]
    public void FewerToolsIsNotMoreAccess() =>
        Assert.False(Assert.Single(AgentCreationRules.Changes(AgentSamples.Settings(tools: ["code_read", "file_write"]), AgentSamples.Settings(tools: ["code_read"]), _ => null)).MoreAccess);

    [Fact]
    public void BeingOnAndTheLimitsAreNotTheWork()
    {
        var settings = AgentSamples.Settings();

        Assert.True(AgentCreationRules.SameWork(settings, settings with { Enabled = false, Limits = new AgentLimits(1, 60, 5) }));
        Assert.False(AgentCreationRules.SameWork(settings, settings with { Model = "other" }));
    }

    [Fact]
    public void WhatItTellsTheOwnerIsPartOfItsWorkAndComesBackWithAVersion()
    {
        var was = AgentSamples.Settings() with { News = "News: a fault." };
        var now = AgentSamples.Definition();

        Assert.False(AgentCreationRules.SameWork(was, now.Settings));
        Assert.Equal(("What it tells you about", "", "News: a fault.", false), Assert.Single(AgentCreationRules.Changes(now.Settings, was, _ => null)) is var change ? (change.Field, change.Before, change.After, change.MoreAccess) : default);
        Assert.Equal("News: a fault.", AgentCreationRules.Restored(now, was).News);
        Assert.Equal("News: a fault.", AgentCreationRules.Restored(now with { ConnectorId = 3 }, was).News);
        Assert.Empty(AgentCreationRules.Restored(now with { ConnectorId = 3, IsConnectorMain = true }, was).News);
        Assert.Empty(AgentCreationRules.Restored(now with { BuiltIn = new BuiltInAgentInfo("wm-x", 1, false) }, was).News);
        // Settings that were stored before there was such a field.
        Assert.Empty(System.Text.Json.JsonSerializer.Deserialize<AgentSettings>(System.Text.Json.JsonSerializer.Serialize(was).Replace(",\"News\":\"News: a fault.\"", string.Empty, StringComparison.Ordinal))!.News);
    }

    [Fact]
    public void AfterGoingBackOnlyTheNewestVersionIsNow()
    {
        var first = AgentSamples.Settings();
        var changed = first with { Instructions = "New." };
        AgentVersion[] versions = [Version(3, first), Version(2, changed), Version(1, first)];

        Assert.Equal(3, AgentCreationRules.VersionNow(versions, first with { Enabled = false }));
        Assert.True(AgentCreationRules.SameVersion(versions[2].Settings, first));
        Assert.False(AgentCreationRules.SameVersion(versions[1].Settings, first));
    }

    [Fact]
    public void NoVersionIsNowWhenNoneHoldsTheSettings()
    {
        var settings = AgentSamples.Settings();

        Assert.Null(AgentCreationRules.VersionNow([], settings));
        Assert.Null(AgentCreationRules.VersionNow([Version(1, settings)], settings with { Limits = new AgentLimits(1, 60, 5) }));
    }

    private static AgentVersion Version(long id, AgentSettings settings) => new(id, 1, settings, "admin", Start.AddMinutes(id));

    [Fact]
    public void TheSameCallHasTheSameKey()
    {
        Assert.Equal(AgentCreationRules.KeyOf("create", [CreationHarness.Spec()]), AgentCreationRules.KeyOf("create", [CreationHarness.Spec()]));
        Assert.NotEqual(AgentCreationRules.KeyOf("create", [CreationHarness.Spec()]), AgentCreationRules.KeyOf("create", [CreationHarness.Spec("other")]));
        Assert.NotEqual(AgentCreationRules.KeyOf("update 1", [CreationHarness.Spec()]), AgentCreationRules.KeyOf("update 2", [CreationHarness.Spec()]));
    }

    [Fact]
    public void ReadingToolsChangeNothingAndOneThatWritesDoes()
    {
        Assert.False(AgentCreationRules.CanChange(["code_read", "memory_save", "agents"], AgentSamples.Registry));
        Assert.True(AgentCreationRules.CanChange(["code_read", "cmd_shell"], AgentSamples.Registry));
    }

    [Fact]
    public void AnAgentMayCallTheOnesItMadeWithoutBeingOnTheOwnersList()
    {
        var maker = AgentSamples.Definition(1, AgentSamples.Settings(name: "planner", tools: ["agents"]));
        var made = AgentSamples.Definition(2, AgentSamples.Settings(name: "tmp-scan")) with { MadeByAgentId = 1, IdleMinutes = 60 };

        Assert.Null(AgentDelegation.RunRefusal(maker, new AgentCallChain(9, 1, 0, []), made, 0, _ => null));
        Assert.NotNull(AgentDelegation.RunRefusal(maker, new AgentCallChain(9, 1, 0, []), made with { MadeByAgentId = 3 }, 0, _ => null));
    }

    [Fact]
    public void AnAgentIsToldThatItMayMakeAgentsOnlyWhenItMay()
    {
        var maker = AgentSamples.Definition(settings: AgentSamples.Settings(tools: ["agents"])) with { MayCreate = true };

        Assert.Contains("lets you create agents", AgentPrompt.ComposeConversation(maker, "Shop"), StringComparison.Ordinal);
        Assert.DoesNotContain("lets you create agents", AgentPrompt.ComposeConversation(maker with { MayCreate = false }, "Shop"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ConnectorAccess.Look, "look only")]
    [InlineData(ConnectorAccess.Change, "look and change")]
    public void AccessIsSaidInWords(ConnectorAccess access, string expected) => Assert.Equal(expected, AgentCreationRules.AccessText(access));
}
