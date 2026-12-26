using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Connectors;

/// <summary>What Claude is told about connected apps, and what the owner reads before a change is approved.</summary>
public sealed class ConnectorTellingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheOverviewAndTheAgentsToolNameOnlyWhatIsConnected()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var telling = new ConnectorTelling(h.Store, h.Agents.Agents, NullLogger<ConnectorTelling>.Instance);
        Assert.Equal((string.Empty, string.Empty), (await telling.OverviewAsync(_ct), await telling.SentenceAsync(_ct)));

        var (connector, _) = await h.ConnectedAsync(_ct);
        Assert.Contains("wm-tickets: Tickets.", await telling.OverviewAsync(_ct), StringComparison.Ordinal);
        Assert.Contains("wm-tickets (Tickets)", await telling.SentenceAsync(_ct), StringComparison.Ordinal);

        await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, null, Now, _ct);
        Assert.Contains("Signed out", await telling.OverviewAsync(_ct), StringComparison.Ordinal);
        Assert.Equal(string.Empty, await telling.SentenceAsync(_ct));

        await h.Admin.DisconnectAsync(connector.Id, _ct);
        Assert.Equal(string.Empty, await telling.OverviewAsync(_ct));
    }

    [Fact]
    public async Task AClientHearsAChangeOnceAfterItsNextCall()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        using var notices = new ConnectorNotices(h.Store, h.Agents.Agents, h.Agents.Events, NullLogger<ConnectorNotices>.Instance);
        await notices.Ready;
        Assert.Null(notices.AfterCall(new CallToolResult(), "claude"));
        var (connector, agent) = await h.ConnectedAsync(_ct);
        await h.Agents.Events.PublishAsync(new ConnectorsChanged(connector.Id));
        await Task.Delay(100, _ct);

        var result = new CallToolResult();
        Assert.Contains("wm-tickets", notices.AfterCall(result, "claude"), StringComparison.Ordinal);
        Assert.Single(result.Content);
        Assert.Null(notices.AfterCall(new CallToolResult(), "claude"));
        // One that calls for the first time read the overview.
        Assert.Null(notices.AfterCall(new CallToolResult(), "newcomer"));

        // A switched tool changes nothing Claude is told.
        await h.Admin.SetToolAsync(agent.Id, "add_comment", true, false, _ct);
        await Task.Delay(100, _ct);
        Assert.Null(notices.AfterCall(new CallToolResult(), "claude"));

        await h.Admin.DisconnectAsync(connector.Id, _ct);
        await Task.Delay(100, _ct);
        Assert.Contains("no longer connected", notices.AfterCall(new CallToolResult(), "claude"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheListOfAgentsSaysItWorksInAnApp()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        await h.ConnectedAsync(_ct);

        var text = await h.Agents.Delegation().ListAsync(new AgentToolCaller("claude", null), null, null, null, _ct);

        Assert.Contains("a connected app, in no workspace", text, StringComparison.Ordinal);
        Assert.DoesNotContain("any workspace", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AChangeIsShownInTheOwnersWordsAndALongOneIsReviewedFirst()
    {
        var request = new AgentApprovalRequest(12, 1, "wm-tickets", "con_tickets_add_comment", "{\"body\":\"Hi\"}", null, new AgentToolLabel("Comment on a ticket", "Tickets"));

        var small = PendingDecisionList.FromAgentCall(new PendingAgentApproval(3, request, Now, Now.AddMinutes(5)));
        var large = PendingDecisionList.FromAgentCall(new PendingAgentApproval(4, request with { Arguments = $"{{\"body\":\"{new string('x', 500)}\"}}" }, Now, Now.AddMinutes(5)));

        Assert.Equal(("Comment on a ticket", "Tickets · wm-tickets", false), (small.Title, small.Where, small.NeedsReview));
        Assert.True(large.NeedsReview);
    }

    [Fact]
    public void TheArgumentsAreReadableAndWhole()
    {
        var text = new string('y', 5_000);

        var fields = CallFields.Of($"{{\"issueKey\":\"A-1\",\"comment_body\":\"one\\ntwo {text}\",\"labels\":[\"ä\"],\"notify\":true}}");

        Assert.Equal(["Issue key", "Comment body", "Labels", "Notify"], fields.Select(field => field.Name));
        Assert.Equal("one\ntwo " + text, fields[1].Value);
        Assert.Contains("ä", fields[2].Value, StringComparison.Ordinal);
        Assert.Equal("true", fields[3].Value);
        Assert.Equal(new CallField("Arguments", "not json"), Assert.Single(CallFields.Of("not json")));
        Assert.Empty(CallFields.Of("{}"));
    }

    [Fact]
    public void ConnectorToolsAreAFamilyOfTheirOwn()
    {
        Assert.Equal(ToolGroup.Connectors, ToolGroups.Of("con_jira_search"));
        Assert.Equal("Connectors", ToolGroups.Title(ToolGroup.Connectors));
        Assert.Equal(LineFilter.Connectors, ToolGroupView.FilterOf(ToolGroup.Connectors));
        Assert.StartsWith("Connectors:", ToolGroupView.Description(ToolGroup.Connectors), StringComparison.Ordinal);
    }

    [Fact]
    public void ACardSaysWhatNeedsTheOwnerFirst()
    {
        var agent = AgentSamples.Definition() with { Access = ConnectorAccess.Change };
        var tools = ConnectorSamples.Connection().Tools;
        var one = new ConnectorAgentRow(agent, null, tools, 0, null);
        var connector = ConnectorRulesTests.Connector();
        string TextOf(params ConnectorAgentRow[] agents) => ConnectorsView.State(new ConnectorRow(connector, agents)).Text;
        var off = one with { Agent = agent with { Settings = agent.Settings with { Enabled = false } } };

        Assert.Equal("Ready", TextOf(one));
        Assert.Equal("Signed out", ConnectorsView.State(new ConnectorRow(connector with { State = ConnectorState.SignedOut }, [one with { Waiting = 1 }])).Text);
        Assert.Equal("A change waits for you", TextOf(one with { Waiting = 1 }));
        Assert.Equal("no key", TextOf(one with { Hold = "no key" }));
        Assert.Equal("Off", TextOf(off));
        Assert.Equal("Its agent is missing", TextOf());
        Assert.Equal("1 tool to check", TextOf(one with { Tools = [tools[0] with { Review = ConnectorToolReview.New }, tools[1]] }));

        // Several agents: whichever needs the owner decides.
        Assert.Equal("Ready", TextOf(one, off));
        Assert.Equal("Off", TextOf(off, off));
        Assert.Equal("3 changes wait for you", TextOf(one with { Waiting = 1 }, one with { Waiting = 2 }));
        Assert.Equal("memory-curator: no key", TextOf(one, one with { Hold = "no key" }));
        Assert.Equal("2 agents, 1 on", ConnectorsView.RowText(new ConnectorRow(connector, [one, off])));
        Assert.Equal("No agent", ConnectorsView.RowText(new ConnectorRow(connector, [])));
    }

    [Fact]
    public void ARowSaysInAFewWordsHowFarItsAgentGoes()
    {
        var find = ConnectorSamples.Connection().Tools.Single(tool => tool.Kind == ConnectorToolKind.Look);
        var change = ConnectorSamples.Connection().Tools.Single(tool => tool.Kind == ConnectorToolKind.Change);
        string TextOf(params ConnectorTool[] tools) =>
            ConnectorsView.RowText(new ConnectorRow(ConnectorRulesTests.Connector(), [new ConnectorAgentRow(AgentSamples.Definition() with { Access = ConnectorAccess.Change }, null, tools, 0, null)]));

        Assert.Equal("Every tool is off", TextOf(find with { Enabled = false }));
        Assert.Equal("Looks only", TextOf(find));
        Assert.Equal("Asks before changes", TextOf(find, change with { AsksFirst = true }));
        Assert.Equal("Changes without asking", TextOf(find, change with { AsksFirst = false }));
        Assert.Equal("Asks before some changes", TextOf(change with { AsksFirst = true }, change with { AsksFirst = false }));
    }

    [Fact]
    public void ThePageSumsUpItsAppsAndFindsThem()
    {
        var agent = AgentSamples.Definition(1, AgentSamples.Settings(name: "release-watch"));
        var ready = new ConnectorAgentRow(agent, null, ConnectorSamples.Connection().Tools, 0, null);
        var off = ready with { Agent = agent with { Settings = agent.Settings with { Enabled = false } } };
        var tickets = new ConnectorRow(ConnectorRulesTests.Connector() with { Name = "Tickets", Slug = "tickets", Does = "Finds and reads tickets." }, [ready]);
        var docs = new ConnectorRow(tickets.Connector with { Id = 2, Name = "Docs", Slug = "docs", Does = "Reads pages." }, [off]);

        Assert.Equal("2 connected · 1 on", ConnectorsView.Summary([tickets, docs]));
        Assert.Equal("1 connected · 1 on · 1 needs you", ConnectorsView.Summary([tickets with { Agents = [ready with { Waiting = 1 }] }]));
        Assert.Equal("2 connected · 2 on · 2 need you", ConnectorsView.Summary([tickets with { Agents = [ready with { Hold = "no key" }] }, docs with { Agents = [ready with { Waiting = 1 }] }]));

        IEnumerable<string> Found(string? query) => ConnectorsView.Matching([tickets, docs], query).Select(row => row.Connector.Name);
        Assert.Equal(["Tickets", "Docs"], Found("  "));
        Assert.Equal(["Tickets", "Docs"], Found(null));
        Assert.Equal(["Docs"], Found("PAGES reads"));
        Assert.Equal(["Tickets", "Docs"], Found("release-watch"));
        Assert.Empty(Found("tickets pages"));

        IEnumerable<string> ToAdd(string query) => ConnectorsView.Matching([ConnectorSamples.Installed(), ConnectorSamples.Manifest("docs", "none", null)], query).Select(manifest => manifest.Id);
        Assert.Equal(["browser"], ToAdd("acme"));
        Assert.Equal(["docs"], ToAdd("find tickets"));
    }

    [Fact]
    public void TheToolsAreGroupedWithWhatWaitsForTheOwnerFirst()
    {
        var find = ConnectorSamples.Connection().Tools.Single(tool => tool.Kind == ConnectorToolKind.Look) with { Label = "Find" };
        var change = ConnectorSamples.Connection().Tools.Single(tool => tool.Kind == ConnectorToolKind.Change) with { Label = "Comment", Enabled = true, AsksFirst = true };
        var added = find with { RemoteName = "new", Label = "New", Review = ConnectorToolReview.New };
        ConnectorAgentRow Row(ConnectorAccess access, params ConnectorTool[] tools) => new(AgentSamples.Definition() with { Access = access }, null, tools, 0, null);
        static string Say(ConnectorAgentRow row) => string.Join(" | ", ConnectorsView.Groups(row).Select(group => $"{group.Title}: {string.Join(',', group.Tools.Select(tool => tool.Label))}{(group.ToCheck ? "!" : "")}"));

        Assert.Equal("To check: New! | Looking: Another,Find | Changing: Comment", Say(Row(ConnectorAccess.Change, change, find, added, find with { Label = "Another" })));
        Assert.Equal("Looking: Find", Say(Row(ConnectorAccess.Look, change, find)));
        Assert.Empty(ConnectorsView.Groups(Row(ConnectorAccess.Look, change)));

        Assert.Equal("all on", ConnectorsView.ChoicesText([find, find]));
        Assert.Equal("1 on, 2 off", ConnectorsView.ChoicesText([find, find with { Enabled = false }, added]));
        Assert.Equal("all ask first", ConnectorsView.ChoicesText([change]));
        Assert.Equal("1 run at once, 2 ask first, 1 off", ConnectorsView.ChoicesText([change, change with { AsksFirst = false }, change, change with { Enabled = false }]));
    }
    [Fact]
    public void WhatItMayDoIsOneLine()
    {
        var tools = ConnectorSamples.Connection().Tools;
        var row = new ConnectorAgentRow(AgentSamples.Definition() with { Access = ConnectorAccess.Change }, null, tools, 0, null);

        Assert.Equal("Looks, and asks you before each change", ConnectorsView.MayDo(row));
        Assert.Equal("Looks only", ConnectorsView.MayDo(row with { Agent = AgentSamples.Definition() }));
        Assert.Equal("Looks and changes without asking", ConnectorsView.MayDo(row with { Tools = [.. tools.Select(tool => tool with { AsksFirst = false })] }));
        Assert.StartsWith("Nothing", ConnectorsView.MayDo(row with { Tools = [] }), StringComparison.Ordinal);
        Assert.Equal(ConnectorToolChoice.Asks, ConnectorsView.ChoiceOf(tools.Single(tool => tool.Kind == ConnectorToolKind.Change)));
        Assert.Equal(ConnectorToolChoice.On, ConnectorsView.ChoiceOf(tools.Single(tool => tool.Kind == ConnectorToolKind.Look)));
        Assert.Equal(ConnectorToolChoice.Off, ConnectorsView.ChoiceOf(tools[0] with { Review = ConnectorToolReview.Changed }));
        Assert.Equal(2, ConnectorsView.Choices(ConnectorToolKind.Look).Count);
        Assert.Equal(3, ConnectorsView.Choices(ConnectorToolKind.Change).Count);
    }

    [Theory]
    [InlineData("Reads one page of the docs. Use this tool when the user asks for a page.", "Reads one page of the docs.")]
    [InlineData("Finds what you need, e.g. Azure pages, by words.", "Finds what you need, e.g. Azure pages, by words.")]
    [InlineData("Short. Then more of it.", "Short. Then more of it.")]
    [InlineData("  two\n lines ", "two lines")]
    [InlineData(null, "")]
    public void AToolIsSaidInItsFirstSentence(string? description, string expected) => Assert.Equal(expected, ConnectorsView.ToolText(description));

    [Fact]
    public void ALongToolTextEndsAtAWord()
    {
        var text = ConnectorsView.ToolText(string.Join(' ', Enumerable.Repeat("word", 60)));

        Assert.EndsWith("word…", text, StringComparison.Ordinal);
        Assert.InRange(text.Length, 100, 161);
        Assert.Equal(161, ConnectorsView.ToolText(new string('x', 400)).Length);
    }

    [Fact]
    public void TheWordsAboutTheSignInFitTheApp()
    {
        var shipped = ConnectorRulesTests.Connector();
        var open = shipped with { SignIn = ConnectorSignIn.None };
        var added = shipped with { Source = ConnectorSource.Address };

        Assert.Contains("nothing is stored", ConnectorsView.StoredNote(ConnectorSignIn.None, 2), StringComparison.Ordinal);
        Assert.Contains("on this computer", ConnectorsView.StoredNote(ConnectorSignIn.None, 1, local: true), StringComparison.Ordinal);
        Assert.Contains("shared by its agents", ConnectorsView.StoredNote(ConnectorSignIn.Browser, 2), StringComparison.Ordinal);
        Assert.DoesNotContain("shared", ConnectorsView.StoredNote(ConnectorSignIn.Browser, 1), StringComparison.Ordinal);
        Assert.StartsWith("Nothing to enter", ConnectorsView.EntryNote(ConnectorSignIn.None), StringComparison.Ordinal);
        Assert.StartsWith("Waymark never sees", ConnectorsView.EntryNote(ConnectorSignIn.Browser), StringComparison.Ordinal);
        Assert.StartsWith("What you enter", ConnectorsView.EntryNote(ConnectorSignIn.OwnApp), StringComparison.Ordinal);

        Assert.Contains("sign-in", ConnectorsView.DisconnectNote(shipped), StringComparison.Ordinal);
        Assert.Contains("forgets what you chose", ConnectorsView.DisconnectNote(open), StringComparison.Ordinal);
        Assert.DoesNotContain("sign-in", ConnectorsView.DisconnectNote(open), StringComparison.Ordinal);
        Assert.Contains("(a, b) are switched off", ConnectorsView.DisconnectQuestion(shipped, ["a", "b"]), StringComparison.Ordinal);
        Assert.Contains("cannot be undone", ConnectorsView.DisconnectQuestion(added, ["a"]), StringComparison.Ordinal);
        Assert.DoesNotContain("take back", ConnectorsView.DisconnectQuestion(open, ["a"]), StringComparison.Ordinal);
    }

    [Fact]
    public void ThePageThatConnectsSpeaksOfASignInOnlyWhereThereIsOne()
    {
        Assert.Equal("Connect Docs", ConnectorsView.SetupTitle("Docs", ConnectorSignIn.None, false, false));
        Assert.Equal("Connect Docs again", ConnectorsView.SetupTitle("Docs", ConnectorSignIn.None, false, true));
        Assert.Equal("Sign in to Docs again", ConnectorsView.SetupTitle("Docs", ConnectorSignIn.Token, false, true));
        Assert.Equal("Install Docs", ConnectorsView.SetupTitle("Docs", ConnectorSignIn.None, true, false));
        Assert.Equal("Install Docs again", ConnectorsView.SetupTitle("Docs", ConnectorSignIn.None, true, true));
    }

    // Then going back to that page leads to the app instead.
    [Fact]
    public void AConnectedOpenAppHasNothingLeftToSetUp()
    {
        var open = ConnectorRulesTests.Connector() with { State = ConnectorState.Connected, SignIn = ConnectorSignIn.None };

        Assert.True(ConnectorsView.IsSetUp(open));
        Assert.False(ConnectorsView.IsSetUp(open with { SignIn = ConnectorSignIn.Token }));
        Assert.False(ConnectorsView.IsSetUp(open with { State = ConnectorState.SignedOut }));
        Assert.False(ConnectorsView.IsSetUp(open with { State = ConnectorState.Disconnected }));
        Assert.False(ConnectorsView.IsSetUp(open with { Address = ConnectorSamples.Installed().Address }));
        Assert.False(ConnectorsView.IsSetUp(null));
    }

    [Fact]
    public void ANewAgentIsReadyOnlyWhenItCanWork()
    {
        Assert.Equal("triage is ready. Claude can ask it now.", ConnectorsView.AddedText("triage", null));
        Assert.Equal("triage is added, but it cannot work yet. No key.", ConnectorsView.AddedText("triage", "No key."));
        Assert.Contains($"at most {ConnectorAdminService.MaxAgents} agents", ConnectorsView.FullText, StringComparison.Ordinal);
    }
    [Fact]
    public void TheAgentsPageShowsEachAppsAgentsTogetherAndNamesTheApp()
    {
        static AgentOverviewRow Row(long id, string name, long app, bool main) => new(
            AgentSamples.Definition(id, AgentSamples.Settings(name: name) with { Description = "Does it." }) with { ConnectorId = app, IsConnectorMain = main }, new AgentTaskSummary(id, 0, 0, null, null, 0), null);
        var apps = new Dictionary<long, string> { [1] = "Tickets", [2] = "Docs" };
        var rows = new[] { Row(1, "a-triage", 1, false), Row(2, "wm-tickets", 1, true), Row(3, "wm-docs", 2, true) };

        Assert.Equal(["wm-docs", "wm-tickets", "a-triage"], ConnectorsView.ByApp(rows, apps).Select(row => row.Agent.Name));
        Assert.Equal("Tickets: Does it.", ConnectorsView.CardLine(rows[0].Agent, apps));
        Assert.Equal("Does it.", ConnectorsView.CardLine(rows[1].Agent, apps));
        Assert.Equal("Does it.", ConnectorsView.CardLine(rows[0].Agent, new Dictionary<long, string>()));
        Assert.Equal("Does it.", ConnectorsView.CardLine(AgentSamples.Definition(4, AgentSamples.Settings() with { Description = "Does it." }), apps));
    }

    [Fact]
    public async Task ADisconnectedAppKeepsItsNameForItsAgents()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        await h.Admin.DisconnectAsync(connector.Id, _ct);

        Assert.Equal("Tickets", (await h.Admin.NamesAsync(_ct))[connector.Id]);
    }
}
