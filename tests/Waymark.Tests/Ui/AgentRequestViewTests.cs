using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Notifications;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>What the owner reads about a request for agents, on the card, in the bell, in a notification and on Home.</summary>
public sealed class AgentRequestViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static AgentPlan Plan(string name = "tmp-scan", int? minutes = 60, string? prompt = "Go.", bool canChange = false) =>
        new(AgentSamples.Settings(name: name, workspaces: ["Shop"]), minutes, Prompt: prompt, CanChange: canChange);

    private static AgentRequest Request(AgentRequestKind kind, params AgentPlan[] plans) => new(
        3, kind, AgentRequestStatus.Waiting, "agent:planner", null, null, 0, "key", null, Now, null, [.. plans.Select((plan, position) => new AgentRequestItem(position, plan, true, null, null))]);

    [Fact]
    public void ARequestIsNamedByWhatItDoes()
    {
        Assert.Equal("Create tmp-scan", AgentRequestView.Title(Request(AgentRequestKind.Create, Plan())));
        Assert.Equal("Create 2 agents", AgentRequestView.Title(Request(AgentRequestKind.Create, Plan(), Plan("stays", null))));
        Assert.Equal("Change reviewer", AgentRequestView.Title(Request(AgentRequestKind.Update, Plan("reviewer", null))));
        Assert.Equal("Change an agent", AgentRequestView.Title(Request(AgentRequestKind.Update)));
        Assert.Equal("tmp-scan (temporary), stays (permanent)", AgentRequestView.Purpose(Request(AgentRequestKind.Create, Plan(), Plan("stays", null))));
    }

    [Fact]
    public void MoreAccessStandsOut()
    {
        var before = AgentSamples.Settings(tools: ["code_read"]);
        var more = new AgentPlan(before with { Tools = ["code_read", "file_write"] }, TargetId: 1, Before: before);
        var less = new AgentPlan(before with { Instructions = "Else." }, TargetId: 1, Before: before);

        Assert.Equal("It gets more access", AgentRequestView.Caution(Request(AgentRequestKind.Update, more)));
        Assert.Null(AgentRequestView.Caution(Request(AgentRequestKind.Update, less)));
        Assert.NotNull(AgentRequestView.Caution(Request(AgentRequestKind.Create, Plan(), Plan(canChange: true))));
        Assert.Null(AgentRequestView.Caution(Request(AgentRequestKind.Create, Plan())));
    }

    [Fact]
    public void ANewAgentIsDescribedByWhereHowLongAndWhatItMayDo()
    {
        var app = Plan() with { ConnectorName = "Tickets", Access = ConnectorAccess.Change };

        Assert.Equal(("Shop", "Tickets and nothing else: it may look and change"), (AgentRequestView.Where(Plan()), AgentRequestView.Where(app)));
        Assert.Equal("Tickets and nothing else: it may only look", AgentRequestView.Where(app with { Access = ConnectorAccess.Look }));
        Assert.Contains("60 min after its last work ended", AgentRequestView.Life(Plan()), StringComparison.Ordinal);
        Assert.StartsWith("Permanent", AgentRequestView.Life(Plan(minutes: null)), StringComparison.Ordinal);
        Assert.StartsWith("Yes", AgentRequestView.Changes(Plan(canChange: true)), StringComparison.Ordinal);
        Assert.Equal("No, it only reads and answers", AgentRequestView.Changes(Plan()));
        Assert.Contains("can save notes", AgentRequestView.Changes(new AgentPlan(AgentSamples.Settings(tools: ["memory_save"]))), StringComparison.Ordinal);
    }

    [Fact]
    public void TheButtonSaysHowManyAndWhetherTheyStart()
    {
        var three = Request(AgentRequestKind.Create, Plan("a1"), Plan("a2"), Plan("a3"));

        Assert.Equal("Approve and start", AgentRequestView.ApproveLabel(Request(AgentRequestKind.Create, Plan()), 1));
        Assert.Equal("Approve", AgentRequestView.ApproveLabel(Request(AgentRequestKind.Create, Plan(prompt: null)), 1));
        Assert.Equal("Approve both and start", AgentRequestView.ApproveLabel(Request(AgentRequestKind.Create, Plan(), Plan()), 2));
        Assert.Equal("Approve all 3 and start", AgentRequestView.ApproveLabel(three, 3));
        Assert.Equal("Approve 2 of 3 and start", AgentRequestView.ApproveLabel(three, 2));
        Assert.Equal("Approve the change", AgentRequestView.ApproveLabel(Request(AgentRequestKind.Update, Plan()), 1));
    }

    [Fact]
    public void TheRulesAreSaidInOneSentence()
    {
        var policy = AgentCreationRules.DefaultPolicy;

        Assert.Equal("Claude may create temporary and permanent agents after you said yes. It may ask to change an agent; you decide each time.", AgentRequestView.PolicySentence(policy));
        Assert.StartsWith("Claude may create permanent agents after you said yes.", AgentRequestView.PolicySentence(policy with { Temporary = AgentCreationMode.Off }), StringComparison.Ordinal);
        Assert.Contains("temporary agents without asking and", AgentRequestView.PolicySentence(policy with { Temporary = AgentCreationMode.Auto }), StringComparison.Ordinal);
        Assert.Contains("still asks when", AgentRequestView.PolicySentence(policy with { Temporary = AgentCreationMode.Auto }), StringComparison.Ordinal);
        Assert.Equal("Claude cannot create agents. It cannot change agents.", AgentRequestView.PolicySentence(AgentCreationRules.ClosedPolicy));
    }

    [Fact]
    public void TheFormReadsBackWhatItShowsAndSaysWhatIsWrong()
    {
        var form = AgentCreationForm.From(AgentCreationRules.DefaultPolicy);
        var (policy, errors) = form.ToPolicy();

        Assert.Empty(errors);
        Assert.Equal(AgentCreationRules.DefaultPolicy with { Models = policy!.Models }, policy);
        Assert.Equal(AgentCreationRules.DefaultPolicy.Models, policy.Models);
        Assert.Equal(1_500_000, (form with { DailyTokens = "1,500 000" }).ToPolicy().Policy!.DailyTokens);
        Assert.Contains("How many at once must be a whole number", Assert.Single((form with { MaxAlive = "1.5" }).ToPolicy().Errors), StringComparison.Ordinal);
        Assert.Contains("must be a whole number", Assert.Single((form with { DailyTokens = "1,5" }).ToPolicy().Errors), StringComparison.Ordinal);
        Assert.Contains("idle time must be a whole number", Assert.Single((form with { IdleMinutes = "soon" }).ToPolicy().Errors), StringComparison.Ordinal);
        Assert.NotEmpty((form with { MaxAlive = "99999999999" }).ToPolicy().Errors);
        Assert.NotEmpty((form with { Models = " , " }).ToPolicy().Errors);
    }

    [Theory]
    [InlineData("2000000", 2_000_000L)]
    [InlineData(" 2,000,000 ", 2_000_000L)]
    [InlineData("2.000.000", 2_000_000L)]
    [InlineData("2_000", 2_000L)]
    [InlineData("0", 0L)]
    [InlineData("-1", -1L)]
    [InlineData("030", 30L)]
    [InlineData("1.5", null)]
    [InlineData("1,5", null)]
    [InlineData("1,50,000", null)]
    [InlineData("1500,000", null)]
    [InlineData("1.500,00", null)]
    [InlineData(",500", null)]
    [InlineData("2e6", null)]
    [InlineData("99999999999999999999", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ASeparatorIsReadOnlyWhereThousandsHaveOne(string? typed, long? number) => Assert.Equal(number, NumberText.Whole(typed));

    [Fact]
    public void TheQuestionBeforeGoingBackNamesWhatComesBackAndWhatStays()
    {
        var own = AgentSamples.Definition();
        var builtIn = own with { BuiltIn = new BuiltInAgentInfo("wm-x", 1, false) };
        var app = own with { ConnectorId = 3 };

        Assert.StartsWith("What it is for, its instructions, what it tells you about, tools, workspaces, model, kind", AgentRequestView.GoingBack(own), StringComparison.Ordinal);
        Assert.StartsWith("Its model and workspaces become", AgentRequestView.GoingBack(builtIn), StringComparison.Ordinal);
        Assert.StartsWith("Its model, turns and time limit become", AgentRequestView.GoingBack(app with { IsConnectorMain = true }), StringComparison.Ordinal);
        Assert.DoesNotContain("tools", AgentRequestView.GoingBack(app), StringComparison.Ordinal);
        Assert.All([own, builtIn, app], agent => Assert.Contains("its daily budget, ", AgentRequestView.GoingBack(agent), StringComparison.Ordinal));
        Assert.Contains("whether it asks before file changes and whether it is on stay", AgentRequestView.GoingBack(own), StringComparison.Ordinal);
    }

    [Fact]
    public void TheBellNamesTheClientLikeTheCard()
    {
        var request = Request(AgentRequestKind.Create, Plan()) with { RequestedBy = Waymark.Host.Auth.RegistrationEndpoint.ClientIdPrefix + "abc" };

        Assert.Equal("Claude", PendingDecisionList.FromAgentRequest(request, Now, new Dictionary<string, string> { [request.RequestedBy] = "Claude" }).Where);
        Assert.Equal("An AI app", PendingDecisionList.FromAgentRequest(request, Now).Where);
    }
    [Fact]
    public void TheBellListsItAndNeverApprovesItFromTheRow()
    {
        var decision = PendingDecisionList.FromAgentRequest(Request(AgentRequestKind.Create, Plan()), Now.AddMinutes(30));

        var listed = Assert.Single(PendingDecisionList.Build([], [], TimeSpan.FromMinutes(10), Now, null, [decision]));

        Assert.Equal((new DecisionRef(DecisionKind.AgentRequest, 3), "Create tmp-scan", true), (listed.Ref, listed.Title, listed.NeedsReview));
        Assert.NotNull(listed.Request);
        Assert.Empty(PendingDecisionList.Build([], [], TimeSpan.FromMinutes(10), Now.AddMinutes(30), null, [decision]));
        Assert.Equal("Create tmp-scan denied: Claude was told.", DecisionActions.OutcomeMessage(DecisionKind.AgentRequest, listed.Title, false));
        Assert.Equal("Create tmp-scan approved: it is done.", DecisionActions.OutcomeMessage(DecisionKind.AgentRequest, listed.Title, true));
    }

    [Theory]
    [InlineData(0, 0, 1, "1 request for agents is waiting. Open the Approvals page")]
    [InlineData(0, 1, 2, "1 app connection and 2 requests for agents are waiting. Open the Approvals page")]
    [InlineData(1, 1, 1, "1 command, 1 app connection and 1 request for agents are waiting. Open the Console page")]
    public void ANotificationCountsThem(int commands, int pairings, int agents, string says) =>
        Assert.StartsWith(says, ApprovalNoticeText.For(new PendingDecisions(commands, pairings, agents), 47100)!.Message, StringComparison.Ordinal);

    [Fact]
    public void HomeSaysWhatACallAskedFor()
    {
        static string? Describe(params (string Name, string Value)[] arguments) => CallIntent.Describe("agents", arguments.ToDictionary(pair => pair.Name, pair => pair.Value));

        Assert.Equal("Create scan, triage", Describe(("action", "create"), ("specs", "[{\"name\":\"scan\",\"prompt\":\"x\"},{\"name\": \"triage\",\"instr")));
        Assert.Equal("Create agents", Describe(("action", "create")));
        Assert.Equal("Change reviewer", Describe(("action", "update"), ("agent", "reviewer")));
        Assert.Equal("How request 4 stands", Describe(("action", "status"), ("requestId", "4")));
        Assert.Equal("Stop request 4", Describe(("action", "cancel"), ("requestId", "4")));
        Assert.Null(AgentLineView.SpecNames("[]"));
    }
}
