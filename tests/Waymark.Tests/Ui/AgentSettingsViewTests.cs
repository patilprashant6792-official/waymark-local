using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>What the tabs of an agent's settings say: the sentence, what is not saved, where to fix a refusal, the models, the chart and the hand-offs.</summary>
public sealed class AgentSettingsViewTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Text(IEnumerable<AgentSettingsPart> parts) => string.Concat(parts.Select(part => part.Lead + part.Text));

    private static AgentForm Form(Action<AgentForm>? change = null, IReadOnlyList<string>? tools = null)
    {
        var form = AgentForm.From(AgentSamples.Settings(tools: tools ?? ["code_read"], limits: AgentRules.DefaultLimits with { DailyTokenBudget = 2_000_000 }));
        change?.Invoke(form);
        return form;
    }

    private static AgentJob Job(string cron = "0 9 * * 1-5", bool on = true) => new(1, 1, AgentSamples.Job(cron: cron, enabled: on), null, Now, Now, Now, "test");

    private static string Say(AgentDefinition agent, AgentForm form, string? app = null, string? may = null, IReadOnlyList<AgentJob>? jobs = null, IReadOnlyList<string>? spaces = null) =>
        Text(AgentSettingsView.Sentence(agent, form, "Claude Haiku 5.5", app, may, jobs ?? [], id => id == 4 ? "scout" : null, spaces ?? []));

    [Fact]
    public void TheSentenceSaysEverythingTheTabsSet()
    {
        var agent = AgentSamples.Definition();
        var said = Say(agent, Form(form => { form.Workspaces.Add("Shop"); form.Delegates.Add(4); }), jobs: [Job()]);

        Assert.StartsWith("It runs on Claude Haiku 5.5, ", said, StringComparison.Ordinal);
        Assert.Contains(", works in Shop, starts ", said, StringComparison.Ordinal);
        Assert.EndsWith(", may ask scout, and stops at 2M tokens a day", said, StringComparison.Ordinal);
    }

    [Fact]
    public void EachPartLeadsToATabTheAgentHas()
    {
        foreach (var agent in new[] { AgentSamples.Definition(), AgentSamples.Definition() with { ConnectorId = 1 } })
        {
            var tabs = AgentSections.TabsOf(agent);
            Assert.All(AgentSettingsView.Sentence(agent, Form(), "m", "Tickets", "only looks", [], _ => null, []), part => Assert.Contains(part.Tab, tabs));
        }
    }

    [Fact]
    public void TheSentenceFollowsTheFields()
    {
        var agent = AgentSamples.Definition();

        Assert.Contains("works in every workspace, starts only when asked, may ask nobody, and stops at no limit", Say(agent, Form(form => form.DailyTokenBudget = "0")), StringComparison.Ordinal);
        Assert.Contains("stops at a number that is missing", Say(agent, Form(form => form.DailyTokenBudget = "soon")), StringComparison.Ordinal);
        Assert.Contains("may ask 2 agents", Say(agent, Form(form => form.Delegates.UnionWith([4, 5]))), StringComparison.Ordinal);
        Assert.Contains("may ask 1 agent", Say(agent, Form(form => form.Delegates.Add(5))), StringComparison.Ordinal);
        Assert.Contains("works in 4 workspaces", Say(agent, Form(form => form.Workspaces.UnionWith(["A", "B", "C", "D"]))), StringComparison.Ordinal);
        Assert.Contains("starts with 3 jobs", Say(agent, Form(), jobs: [Job(), Job("0 1 * * *"), Job("0 2 * * *")]), StringComparison.Ordinal);
        Assert.Contains("starts only when asked", Say(agent, Form(), jobs: [Job(on: false)]), StringComparison.Ordinal);
        Assert.StartsWith("It runs on no model", Text(AgentSettingsView.Sentence(agent, Form(), " ", null, null, [], _ => null, [])), StringComparison.Ordinal);
    }

    [Fact]
    public void TheLimitStaysInTokensWithItsCostBehindIt()
    {
        var agent = AgentSamples.Definition();

        string With(string? cost, string budget = "2000000") =>
            Text(AgentSettingsView.Sentence(agent, Form(form => form.DailyTokenBudget = budget), "m", null, null, [], _ => null, [], cost));

        Assert.EndsWith("and stops at 2M tokens a day, about $0.20", With("about $0.20"), StringComparison.Ordinal);
        Assert.EndsWith("and stops at 2M tokens a day", With(null), StringComparison.Ordinal);
        Assert.EndsWith("and stops at no limit", With("about $0.20", "0"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADayOfTheChartSaysWhatItCostWhenThatIsKnown()
    {
        var day = new DateOnly(2027, 1, 1);
        var week = AgentSettingsView.Week([new(day, 5), new(day.AddDays(1), 9)], null, new Dictionary<DateOnly, AgentCost> { [day] = new(180_000_000, Estimated: true) });

        Assert.Equal(["about $0.18", null], week.Bars.Select(bar => bar.Cost));
    }

    [Theory]
    [InlineData(AgentApprovalMode.Ask, "asks you before it changes anything")]
    [InlineData(AgentApprovalMode.Auto, "changes things without asking")]
    public void OnlyAnAgentThatCanChangeSomethingSaysWhetherItAsks(AgentApprovalMode mode, string words)
    {
        Assert.Contains(words, Say(AgentSamples.Definition(), Form(form => form.ApprovalMode = mode, ["file_write"])), StringComparison.Ordinal);
        Assert.DoesNotContain(words, Say(AgentSamples.Definition(), Form(form => form.ApprovalMode = mode)), StringComparison.Ordinal);
    }

    [Fact]
    public void ABuiltInAgentWorksWhereItIsLetIn()
    {
        var agent = AgentSamples.Definition() with { BuiltIn = new BuiltInAgentInfo("wm-keeper", 1, false) };

        Assert.Contains("works nowhere yet", Say(agent, Form()), StringComparison.Ordinal);
        Assert.Contains("works in Shop and Lab", Say(agent, Form(), spaces: ["Shop", "Lab"]), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppsAgentSaysWhatItMayDoThereAndHandsNothingOn()
    {
        var agent = AgentSamples.Definition() with { ConnectorId = 9 };
        var said = Say(agent, Form(), "Tickets", "looks, and asks you before each change");

        Assert.Contains("works in Tickets, looks, and asks you before each change", said, StringComparison.Ordinal);
        Assert.DoesNotContain("may ask", said, StringComparison.Ordinal);
        Assert.Contains("works in its app, has no tools", Say(agent, Form()), StringComparison.Ordinal);
    }

    [Fact]
    public void ATemporaryAgentWithoutALimitSpendsWhatTheyShare() =>
        Assert.EndsWith("stops at the budget temporary agents share", Say(AgentSamples.Definition() with { IdleMinutes = 30 }, Form(form => form.DailyTokenBudget = "0")), StringComparison.Ordinal);

    [Theory]
    [InlineData("", "")]
    [InlineData("A", "A")]
    [InlineData("A,B", "A and B")]
    [InlineData("A,B,C", "A, B and C")]
    public void NamesAreListedAsInASentence(string names, string text) => Assert.Equal(text, AgentSettingsView.Listed(names.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    [Fact]
    public void EveryFieldThatChangedIsNamedWithItsTab()
    {
        var was = Form();
        var now = Form(form =>
        {
            form.Name = "other";
            form.Description = "Other.";
            form.Kind = form.Kind == AgentKind.Task ? AgentKind.Conversation : AgentKind.Task;
            form.News = "News: all.";
            form.Instructions = "Else.";
            form.Provider = "p";
            form.Model = "m";
            form.DailyTokenBudget = "5";
            form.MaxTurns = "3";
            form.TimeLimitMinutes = "1";
            form.Tools.Add("memory_recall");
            form.ApprovalMode = AgentApprovalMode.Ask;
            form.Workspaces.Add("Shop");
            form.Delegates.Add(4);
        });

        var fields = now.ChangedFrom(was);
        var changes = AgentSettingsView.Changes(fields, permissions: true);

        Assert.Equal(Enum.GetValues<AgentFormField>(), fields);
        Assert.Equal(fields.Count + 1, changes.Select(change => change.Label).Distinct().Count());
        Assert.Equal(AgentSections.PermissionsTab, changes[^1].Tab);
        Assert.Equal(6, changes.Select(change => change.Tab.Title).Distinct().Count());
        Assert.Empty(AgentSettingsView.Changes(was.ChangedFrom(Form()), permissions: false));
    }

    [Fact]
    public void TheSameNumberWrittenOtherwiseIsNoChange() => Assert.Empty(Form(form => form.DailyTokenBudget = "2,000,000").ChangedFrom(Form()));

    [Theory]
    [InlineData("Max turns must be a whole number.", "model")]
    [InlineData("Time limit (minutes) must be a number, such as 15.", "model")]
    [InlineData("Daily token budget must be a whole number.", "model")]
    public void ARefusalOfANumberLeadsToItsTab(string error, string slug) => Assert.Equal(slug, AgentSettingsView.TabOfError(error)!.Slug);

    [Fact]
    public void WhatTheRulesRefuseLeadsToTheTabWhereItIsSet()
    {
        static string? SlugOf(AgentSettings settings) => AgentSettingsView.TabOfError(AgentRules.Normalize(settings, out _)[0])?.Slug;
        var good = AgentSamples.Settings();

        Assert.Equal("profile", SlugOf(good with { Name = "Not Good!" }));
        Assert.Equal("profile", SlugOf(good with { Description = new string('a', AgentRules.MaxDescriptionLength + 1) }));
        Assert.Equal("profile", SlugOf(good with { News = new string('a', AgentRules.MaxNewsLength + 1) }));
        Assert.Equal("handoffs", SlugOf(good with { Delegates = [.. Enumerable.Range(1, 500).Select(id => (long)id)] }));
        Assert.Equal("instructions", SlugOf(good with { Instructions = string.Empty }));
        Assert.Equal("model", SlugOf(good with { Model = string.Empty }));
        Assert.Equal("model", SlugOf(good with { Limits = good.Limits with { MaxTurns = 0 } }));
        Assert.Equal("tools", SlugOf(good with { Tools = [] }));
        Assert.Null(AgentSettingsView.TabOfError("That did not work. The Live page has the details."));
    }

    private static AgentModelInfo Model(string id, string? line = null, int month = 1, bool retiring = false) =>
        new(id, "Claude " + id, line, new DateTimeOffset(2026, month, 1, 0, 0, 0, TimeSpan.Zero), 1_000_000, 128_000, retiring);

    [Fact]
    public void TheNewestOfEachLineLeads()
    {
        AgentModelInfo[] models = [Model("haiku-5", "haiku", 8), Model("opus-5", "opus", 7), Model("opus-4", "opus", 2), Model("lone")];

        var groups = AgentSettingsView.ModelGroups(models, null);

        Assert.Equal(["Newest of each line", "Older"], groups.Select(group => group.Title));
        Assert.Equal(["haiku-5", "opus-5"], groups[0].Models.Select(model => model.Id));
        Assert.Equal(["opus-4", "lone"], groups[1].Models.Select(model => model.Id));
    }

    [Fact]
    public void ASearchNeverTurnsAnOlderModelIntoTheNewest()
    {
        AgentModelInfo[] models = [Model("opus-5", "opus", 7), Model("opus-4", "opus", 2)];

        Assert.Equal("Older", Assert.Single(AgentSettingsView.ModelGroups(models, "claude 4")).Title);
        Assert.Empty(AgentSettingsView.ModelGroups(models, "gpt"));
        Assert.Null(Assert.Single(AgentSettingsView.ModelGroups([new AgentModelInfo("a", "a")], null)).Title);
        Assert.Empty(AgentSettingsView.ModelGroups([], null));
    }

    [Fact]
    public void AModelsSizeAndEndAreSaidWhenTheyAreKnown()
    {
        Assert.Equal("1M in, 128k out", AgentSettingsView.SizeText(Model("a")));
        Assert.Equal("200k in", AgentSettingsView.SizeText(new AgentModelInfo("a", "a", MaxInputTokens: 200_000)));
        Assert.Empty(AgentSettingsView.SizeText(new AgentModelInfo("a", "a")));
        Assert.Contains("1 Mar 2027", AgentSettingsView.RetiringTitle(new AgentModelInfo("a", "a", RetiresUtc: new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero))), StringComparison.Ordinal);
        Assert.Contains("not said when", AgentSettingsView.RetiringTitle(new AgentModelInfo("a", "a")), StringComparison.Ordinal);
    }

    [Fact]
    public void TheListSaysHowCurrentItIs()
    {
        string Say(DateTimeOffset? read, string? problem) => AgentSettingsView.ListText(new AgentModelChoices("anthropic", [], read, problem), "Anthropic", Now);

        Assert.StartsWith("Live from Anthropic, ", Say(Now, null), StringComparison.Ordinal);
        Assert.StartsWith("Down. This is the list of ", Say(Now.AddHours(-2), "Down."), StringComparison.Ordinal);
        Assert.Equal("Down. These are the few models Waymark knows by itself.", Say(null, "Down."));
        Assert.Equal("The few models Waymark knows by itself", Say(null, null));
    }

    private static IReadOnlyList<AgentDayTokens> Days(params long[] tokens) => [.. tokens.Select((count, index) => new AgentDayTokens(new DateOnly(2026, 12, 26).AddDays(index), count))];

    [Fact]
    public void TheChartShowsWhichDaysTheLimitWouldHaveCut()
    {
        var week = AgentSettingsView.Week(Days(100_000, 0, 900_000, 1_200_000, 50_000, 0, 300_000), 1_000_000);

        Assert.Equal(7, week.Bars.Count);
        Assert.Equal(["Sat", "Today"], [week.Bars[0].Day, week.Bars[^1].Day]);
        Assert.Equal([3], week.Bars.Select((bar, index) => (bar.Over, index)).Where(pair => pair.Over).Select(pair => pair.index));
        Assert.Equal("1.2M", week.Bars[3].Spent);
        Assert.Empty(week.Bars[1].Spent);
        Assert.NotNull(week.LimitAt);
        Assert.True(week.LimitAt > week.Bars[3].Top);
        Assert.Equal("The line is the limit: 1 of these days would have stopped early.", week.Text);
        Assert.Contains("2 of these days", AgentSettingsView.Week(Days(5, 5, 1), 3).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ALimitFarAboveIsNotDrawn()
    {
        var week = AgentSettingsView.Week(Days(100_000, 200_000), 5_000_000);

        Assert.Null(week.LimitAt);
        Assert.Equal("The busiest day took 200k, so this limit would have stopped none of them.", week.Text);
        Assert.NotNull(AgentSettingsView.Week(Days(100_000, 200_000), 250_000).LimitAt);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(null)]
    public void WithoutALimitTheChartOnlyTells(long? budget)
    {
        var week = AgentSettingsView.Week(Days(1, 2), budget);

        Assert.Null(week.LimitAt);
        Assert.DoesNotContain(week.Bars, bar => bar.Over);
        Assert.Equal("The busiest day took 2.", week.Text);
    }

    [Fact]
    public void QuietDaysStayOnTheGround()
    {
        var week = AgentSettingsView.Week(Days(0, 0), 1_000);

        Assert.Equal("It spent nothing on these days.", week.Text);
        Assert.All(week.Bars, bar => Assert.True(bar.Top + bar.Height <= AgentSettingsView.WeekHeight && bar.Height > 0));
        Assert.Empty(AgentSettingsView.Week([], null).Bars);
    }

    [Fact]
    public void TheChartFitsItsFrame()
    {
        var week = AgentSettingsView.Week(Days(1, 2, 3, 4, 5, 6, 7), 7);

        Assert.All(week.Bars, bar => Assert.InRange(bar.Left + AgentSettingsView.BarWidth, 0, AgentSettingsView.WeekWidth));
        Assert.All(week.Bars, bar => Assert.True(bar.Top > 11));
    }

    private static AgentDefinition Named(long id, string name, string text = "Reads code.") => AgentSamples.Definition(id, AgentSamples.Settings(name: name) with { Description = text });

    [Fact]
    public void ASearchFindsByNameAndPurposeInTheGroupsOfTheTeam()
    {
        AgentDefinition[] all = [Named(1, "zeta"), Named(2, "alpha"), Named(3, "wm-docs", "Looks up documentation.") with { ConnectorId = 1 }, Named(4, "wm-map") with { BuiltIn = new BuiltInAgentInfo("wm-map", 1, false) }];

        Assert.Equal([AgentTeamGroup.Waymark, AgentTeamGroup.Yours, AgentTeamGroup.Connectors], AgentSettingsView.Found(all, null).Select(group => group.Group));
        Assert.Equal(["alpha", "zeta"], AgentSettingsView.Found(all, "reads")[1].Agents.Select(agent => agent.Name));
        Assert.Equal(3, Assert.Single(Assert.Single(AgentSettingsView.Found(all, " DOCUMENTATION wm ")).Agents).Id);
        Assert.Empty(AgentSettingsView.Found(all, "nobody"));
    }

    [Fact]
    public void WorkIsNeverOfferedToItselfToOneThatEndsOrToOneThatIsRetired()
    {
        AgentDefinition[] all =
        [
            Named(1, "self"), Named(2, "other"), Named(3, "chosen"), Named(4, "tmp-scan") with { IdleMinutes = 30 }, Named(5, "wm-old") with { BuiltIn = new BuiltInAgentInfo("wm-old", 1, true) },
        ];

        Assert.Equal([2], AgentSettingsView.Candidates(1, all, new HashSet<long> { 3 }).Select(agent => agent.Id));
        Assert.Equal([1, 2, 3], AgentSettingsView.Candidates(null, all, new HashSet<long>()).Select(agent => agent.Id));
    }

    [Fact]
    public void TheBudgetsEndWithNoLimit() => Assert.Equal(("No limit", 0L), AgentSettingsView.Budgets[^1]);

    [Fact]
    public void WhatWaymarkAddsDependsOnWhoseAgentItIs()
    {
        var own = AgentSamples.Definition();
        AgentDefinition[] all = [own, own with { ConnectorId = 1 }, own with { ConnectorId = 1, IsConnectorMain = true }, own with { BuiltIn = new BuiltInAgentInfo("wm-keeper", 1, false) }];

        Assert.Equal(4, all.Select(AgentSettingsView.AddsNote).Distinct().Count());
        Assert.All(all, agent => Assert.NotEmpty(AgentSettingsView.Adds(agent)));
    }

    [Fact]
    public void AVersionSaysWhatItChangedItsLimitsIncluded()
    {
        var was = AgentSamples.Settings();
        var now = was with { Model = "new-model", Limits = was.Limits with { DailyTokenBudget = 0, MaxTurns = was.Limits.MaxTurns + 1, TaskTimeoutSeconds = was.Limits.TaskTimeoutSeconds + 60 } };

        var changes = AgentRequestView.Differences(was, now, _ => null);

        Assert.Equal(["Model", "Tokens a day", "Turns in one task", "Minutes for one task"], changes.Select(change => change.Field));
        Assert.Equal("no limit", changes[1].After);
        Assert.Equal("Model, tokens a day, turns in one task, minutes for one task", AgentRequestView.DifferenceTitle(changes));
        Assert.Equal("Nothing visible", AgentRequestView.DifferenceTitle(AgentRequestView.Differences(was, was, _ => null)));
    }

    [Fact]
    public void AModelIsAddedToTheRulesOnceAndBehindTheDefault()
    {
        var form = new AgentCreationForm { Models = "a b" };

        form.AddModel("c");
        form.AddModel("c");
        form.AddModel(" ");
        form.AddModel(null);

        Assert.Equal("a, b, c", form.Models);
        Assert.Equal(["a", "b", "c"], form.ModelIds);
    }
}
