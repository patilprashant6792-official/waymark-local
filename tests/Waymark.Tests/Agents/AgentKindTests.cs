using Waymark.Core.Agents;
using Waymark.Core.Guides;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Ui;

namespace Waymark.Tests.Agents;

/// <summary>The two kinds of agent: how the kind is chosen, saved and shipped, what each is told, and that the guides teach how to talk with one.</summary>
public sealed class AgentKindTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 11, 5, 0, TimeSpan.Zero);

    private static AgentTask Turn(int number, AgentTaskStatus status = AgentTaskStatus.Running, string prompt = "q", string? error = null, AgentEndReason? reason = null, bool started = true) =>
        AgentSamples.Task(id: 40 + number, prompt: prompt, status: status, requestedBy: "claude") with { ThreadId = 5, ThreadTurn = number, Error = error, EndReason = reason, StartedUtc = started ? Now : null };

    [Fact]
    public void TheFormKeepsTheKind()
    {
        var form = AgentForm.From(AgentSamples.Settings());

        form.Kind = AgentKind.Conversation;

        Assert.Equal(AgentKind.Conversation, form.ToSettings().Settings!.Kind);
        Assert.Equal(AgentKind.Conversation, AgentForm.From(form.ToSettings().Settings!).Kind);
    }

    [Fact]
    public void TheRulesKeepTheKindAndRefuseAnUnknownOne()
    {
        Assert.Empty(AgentRules.Normalize(AgentSamples.Settings() with { Kind = AgentKind.Conversation }, out var clean));
        Assert.Equal(AgentKind.Conversation, clean.Kind);
        Assert.NotEmpty(AgentRules.Normalize(AgentSamples.Settings() with { Kind = (AgentKind)9 }, out _));
    }

    [Fact]
    public void AManifestOwnsTheKind()
    {
        var single = BuiltInSamples.Agent();
        var talks = single with { Kind = "conversation" };
        var saved = BuiltInSamples.Saved(1, single);

        Assert.Equal(AgentKind.Task, saved.Settings.Kind);
        Assert.Equal(AgentKind.Conversation, BuiltInSamples.Saved(1, talks).Settings.Kind);
        Assert.True(BuiltInSync.NeedsUpdate(talks, saved, new Dictionary<long, string>()));
        Assert.Contains("whether it holds conversations", BuiltInAgents.OwnedChanges(saved.Settings, saved.Settings with { Kind = AgentKind.Conversation }));
        Assert.False(BuiltInSamples.Catalog(single with { Kind = "chatty" }).IsValid);
    }

    [Fact]
    public void TheCartographerHoldsConversationsAndTheStewardDoesNot()
    {
        var files = BuiltInAgentCatalogProvider.ReadEmbedded(typeof(BuiltInAgentCatalogProvider).Assembly);
        var text = files.ToDictionary(file => Path.GetFileNameWithoutExtension(file.FileName), file => System.Text.Json.JsonDocument.Parse(file.Json).RootElement);

        var cartographer = text.Single(file => file.Key.EndsWith("wm-cartographer", StringComparison.Ordinal)).Value;
        var steward = text.Single(file => file.Key.EndsWith("wm-memory-steward", StringComparison.Ordinal)).Value;
        Assert.Equal("conversation", cartographer.GetProperty("kind").GetString());
        Assert.False(steward.TryGetProperty("kind", out _));
        Assert.Contains("agents(action='ask', conversationId", steward.GetProperty("instructions").GetString(), StringComparison.Ordinal);
        // No length limit of its own: thinking counts as output, and set limits ended real runs before their answer was whole.
        Assert.All([cartographer, steward], agent => Assert.False(agent.GetProperty("limits").TryGetProperty("maxOutputTokens", out _)));
        // Both reach the owner on the wall, and use the line the trail reads.
        Assert.All([cartographer, steward], agent => Assert.Contains("with the wall tool", agent.GetProperty("instructions").GetString(), StringComparison.Ordinal));
        // The one that sorts the wall may do nothing else.
        var herald = text.Single(file => file.Key.EndsWith(WallRules.HeraldName, StringComparison.Ordinal)).Value;
        Assert.Equal([WallRules.DecideTool, WallRules.ReviewTool], herald.GetProperty("tools").EnumerateArray().Select(tool => tool.GetString()));
        Assert.Equal("claude-haiku-5-5", herald.GetProperty("model").GetString());
        Assert.Contains(AgentReportRules.QuietLine, steward.GetProperty("instructions").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryShippedAgentThatReportsSaysWhatIsNewsFromIt()
    {
        var agents = BuiltInAgentCatalogProvider.ReadEmbedded(typeof(BuiltInAgentCatalogProvider).Assembly)
            .Select(file => System.Text.Json.JsonDocument.Parse(file.Json).RootElement)
            .Where(manifest => manifest.TryGetProperty("id", out _))
            .ToDictionary(manifest => manifest.GetProperty("id").GetString()!, manifest => manifest.TryGetProperty("news", out var news) ? news.GetString()! : string.Empty);

        // The one that sorts reports to nobody, and the script checker answers on the approval card: neither hands in news.
        Assert.Empty(agents[WallRules.HeraldName]);
        Assert.Empty(agents[ScriptCheckRules.AgentName]);
        Assert.All(agents.Where(agent => !BuiltInAgents.StaysOffTheWall(agent.Key)), agent =>
        {
            Assert.StartsWith("News: ", agent.Value, StringComparison.Ordinal);
            Assert.Contains("\nRoutine: ", agent.Value, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AConversationsSystemPromptNamesNothingOfATurn()
    {
        var prompt = AgentPrompt.ComposeConversation(AgentSamples.Definition(), "Shop");

        Assert.Contains("In the workspace 'Shop' only.", prompt, StringComparison.Ordinal);
        Assert.Contains("what you did not check", prompt, StringComparison.Ordinal);
        Assert.Contains("end the turn with that one question", prompt, StringComparison.Ordinal);
        Assert.Contains("The owner's instructions for you:" + Environment.NewLine + "Keep flows accurate.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Task #", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("UTC", prompt, StringComparison.Ordinal);
        // A single task is still told to decide alone.
        Assert.Contains("nobody can answer questions", AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now), StringComparison.Ordinal);
    }

    [Fact]
    public void ATurnSaysWhichItIsAndThenOnlyWhatWasAsked()
    {
        var text = AgentPrompt.ComposeTurn(Turn(2, prompt: "And tests?"), [Turn(1, AgentTaskStatus.Succeeded)], 1, Now).ReplaceLineEndings("\n");

        Assert.Equal("[Turn 2, task #42, asked by claude, 2026-12-24 11:05 UTC]\n\nAnd tests?", text);
    }

    [Fact]
    public void ATurnTellsWhatBecameOfTheOnesTheAgentDoesNotHave()
    {
        var earlier = new[]
        {
            Turn(1, AgentTaskStatus.Succeeded, "first"),
            Turn(2, AgentTaskStatus.Failed, new string('x', AgentPrompt.MaxMissedPromptChars + 10), "Out of time."),
            Turn(3, AgentTaskStatus.Cancelled, "withdrawn", "Cancelled before it started.", started: false),
        };

        var text = AgentPrompt.ComposeTurn(Turn(4), earlier, 1, Now);

        Assert.DoesNotContain("first", text, StringComparison.Ordinal);
        Assert.Contains("Turn 2 did not finish and is not in this conversation: Out of time.", text, StringComparison.Ordinal);
        Assert.Contains("[Cut: 10 more characters.]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("withdrawn", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ATurnAfterOneStoppedAtItsLimitSaysItsWorkIsThere()
    {
        var stopped = Turn(1, AgentTaskStatus.Failed, error: "Reached the limit.", reason: AgentEndReason.TurnLimit);

        Assert.Contains("Its work so far is above.", AgentPrompt.ComposeTurn(Turn(2), [stopped], 1, Now), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AgentEndReason.OutputLimit, "Your answer to turn 1 was cut off")]
    [InlineData(AgentEndReason.TimeLimit, "Turn 1 ended early: Stopped at the time limit. Its work so far is above")]
    [InlineData(AgentEndReason.ProviderFailed, "A call that was still running is not there and may have taken effect.")]
    public void ATurnAfterOneWhoseWorkIsKeptIsToldNotToReadItAgain(AgentEndReason reason, string expected)
    {
        var stopped = Turn(1, AgentTaskStatus.Failed, error: "Stopped at the time limit.", reason: reason);

        var text = AgentPrompt.ComposeTurn(Turn(2), [stopped], 1, Now);

        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains("do not read the same again", text, StringComparison.Ordinal);
        Assert.DoesNotContain("is not in this conversation", text, StringComparison.Ordinal);
    }

    [Fact]
    public void KeptWorkIsStillNamedAfterALaterTurnWasLost()
    {
        var text = AgentPrompt.ComposeTurn(
            Turn(3),
            [Turn(1, AgentTaskStatus.Failed, reason: AgentEndReason.OutputLimit), Turn(2, AgentTaskStatus.Cancelled, "second", "Cancelled by the owner.", AgentEndReason.CancelledByOwner)],
            1,
            Now);

        Assert.Contains("Turn 2 did not finish and is not in this conversation", text, StringComparison.Ordinal);
        Assert.Contains("Your answer to turn 1 was cut off", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePromptAsksForAnAnswerAsLongAsItNeedsToBe()
    {
        var connected = AgentSamples.Definition() with { ConnectorId = 3 };

        foreach (var prompt in new[]
        {
            AgentPrompt.ComposeConversation(AgentSamples.Definition(), "Shop"),
            AgentPrompt.ComposeConversation(connected, null),
            AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now),
            AgentPrompt.Compose(connected, AgentSamples.Task(), Now),
        })
        {
            Assert.Contains("as long as the information asked for, 5 lines or 200, and no longer", prompt, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0, "switched off in this Waymark (Waymark:Agents:MaxDepth is 0)")]
    [InlineData(1, "at most 1 level deep")]
    [InlineData(3, "at most 3 levels deep")]
    public void ThePagesNameTheOwnersDepth(int depth, string expected) => Assert.Equal(expected, AgentsView.DepthText(depth));

    [Fact]
    public void TheGuidesTeachTheLoopAndWhenToStop()
    {
        var assembly = typeof(AgentsView).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.StartsWith(GuideRules.ResourcePrefix, StringComparison.Ordinal) && resource.Contains("host", StringComparison.OrdinalIgnoreCase));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        var overview = reader.ReadToEnd();

        foreach (var part in new[] { "## Talking with an agent", "action='run'", "action='status', conversationId=", "action='ask', conversationId=", "action='tasks', conversationId=", "**Judge the answer**", "**Stop** when you can act" })
        {
            Assert.Contains(part, overview, StringComparison.Ordinal);
        }

        Assert.Contains("action ask and its conversationId", GuideRules.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("action='ask'", AgentTemplates.OrchestratorInstructions, StringComparison.Ordinal);
    }
}
