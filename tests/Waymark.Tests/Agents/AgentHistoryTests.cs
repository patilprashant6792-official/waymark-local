using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What a conversation is saved as, and the rules that keep its messages acceptable to a provider.</summary>
public sealed class AgentHistoryTests
{
    private static ModelOpaque Thinking(string signature = "s") => new("thinking", ModelOpaqueUse.Reasoning, AgentSamples.Json($"{{\"type\":\"thinking\",\"signature\":\"{signature}\"}}"));

    private static ModelOpaque Summary(string text = "so far") => new("compaction", ModelOpaqueUse.Summary, AgentSamples.Json($"{{\"type\":\"compaction\",\"content\":\"{text}\"}}"));

    private static ModelMessage User(params ModelPart[] parts) => new(ModelRole.User, parts);

    private static ModelMessage Reply(params ModelPart[] parts) => new(ModelRole.Assistant, parts);

    [Fact]
    public void EveryPartComesBackAsItWas()
    {
        var history = new AgentHistory("abc", [
            User(new ModelText("Où est \"Shop\"? 🧭\n<b>")),
            Reply(Thinking("a+b/c=="), new ModelToolCall("c1", "code_read", AgentSamples.Json("{\"a\":[1,null,{\"b\":true}]}"))),
            User(new ModelToolResult("c1", "line 1\nline 2", true)),
            Reply(Summary(), new ModelText("Done.")),
        ]);

        var read = AgentHistoryJson.Read(AgentHistoryJson.Write(history))!;

        Assert.Equal("abc", read.Fingerprint);
        Assert.Equal([ModelRole.User, ModelRole.Assistant, ModelRole.User, ModelRole.Assistant], read.Messages.Select(message => message.Role));
        Assert.Equal(history.Messages[0].Parts, read.Messages[0].Parts);
        Assert.Equal(history.Messages[2].Parts, read.Messages[2].Parts);
        var thinking = Assert.IsType<ModelOpaque>(read.Messages[1].Parts[0]);
        Assert.Equal(("thinking", ModelOpaqueUse.Reasoning, "a+b/c=="), (thinking.Kind, thinking.Use, thinking.Json.GetProperty("signature").GetString()));
        var call = Assert.IsType<ModelToolCall>(read.Messages[1].Parts[1]);
        Assert.Equal(("c1", "code_read", "{\"a\":[1,null,{\"b\":true}]}"), (call.Id, call.Name, call.Arguments.GetRawText()));
        Assert.Equal(ModelOpaqueUse.Summary, Assert.IsType<ModelOpaque>(read.Messages[3].Parts[0]).Use);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"v\":1}")]
    [InlineData("{\"v\":2,\"fingerprint\":\"a\",\"messages\":[]}")]
    [InlineData("{\"v\":1,\"fingerprint\":\"a\",\"messages\":[{\"role\":\"system\",\"parts\":[]}]}")]
    [InlineData("{\"v\":1,\"fingerprint\":\"a\",\"messages\":[{\"role\":\"user\",\"parts\":[{\"type\":\"video\"}]}]}")]
    public void WhatCannotBeReadIsNeverHalfRead(string? json) => Assert.Null(AgentHistoryJson.Read(json));

    [Fact]
    public void ASummaryReplacesWhatCameBeforeItAndTheReasoningAfterIt()
    {
        var messages = new List<ModelMessage> { User(new ModelText("old")), Reply(new ModelText("old answer")), User(new ModelText("new")), Reply(new ModelText("cut"), Summary(), Thinking(), new ModelText("answer")) };

        Assert.True(AgentConversation.StartAtSummary(messages));

        var only = Assert.Single(messages);
        Assert.Equal(2, only.Parts.Count);
        Assert.IsType<ModelOpaque>(only.Parts[0]);
        Assert.Equal("answer", Assert.IsType<ModelText>(only.Parts[1]).Text);
        Assert.False(AgentConversation.StartAtSummary(messages));
    }

    [Fact]
    public void WithoutASummaryNothingIsRemoved()
    {
        var messages = new List<ModelMessage> { User(new ModelText("a")), Reply(Thinking(), new ModelText("b")) };

        Assert.False(AgentConversation.StartAtSummary(messages));
        Assert.Equal(2, messages.Count);
        Assert.True(AgentConversation.HasReasoning(messages));
    }

    [Fact]
    public void ReasoningIsDroppedWholeAndNothingElseIs()
    {
        var messages = new List<ModelMessage> { User(new ModelText("a")), Reply(Thinking(), new ModelText("b")), User(new ModelText("c")), Reply(Summary(), Thinking()) };

        Assert.True(AgentConversation.DropReasoning(messages));

        Assert.False(AgentConversation.HasReasoning(messages));
        Assert.Equal([1, 1, 1, 1], messages.Select(message => message.Parts.Count));
        Assert.False(AgentConversation.DropReasoning(messages));
    }

    [Fact]
    public void ShorteningOldResultsAlsoDropsTheReasoningBoundToThem()
    {
        var messages = new List<ModelMessage>
        {
            User(new ModelText("go")),
            Reply(Thinking(), new ModelToolCall("1", "t", AgentSamples.Json("{}"))),
            User(new ModelToolResult("1", new string('x', 5_000), false)),
            Reply(Thinking(), new ModelToolCall("2", "t", AgentSamples.Json("{}"))),
            User(new ModelToolResult("2", "ok", false)),
        };

        Assert.Equal(0, AgentConversation.Trim(messages, 100_000, 1));
        Assert.True(AgentConversation.HasReasoning(messages));
        Assert.Equal(1, AgentConversation.Trim(messages, 1_000, 1));
        Assert.False(AgentConversation.HasReasoning(messages));
    }

    [Fact]
    public void WhatTheAskerSaysJoinsResultsThatStillWaitForAReply()
    {
        var messages = new List<ModelMessage> { User(new ModelToolResult("1", "ok", false)) };

        AgentConversation.AddUserText(messages, "Go on.");
        Assert.Equal(2, Assert.Single(messages).Parts.Count);

        messages.Add(Reply(new ModelText("Done.")));
        AgentConversation.AddUserText(messages, "More.");
        Assert.Equal(3, messages.Count);
    }

    [Fact]
    public void TheFingerprintChangesWithTheModelTheInstructionsAndTheTools()
    {
        var tools = new[] { AgentSamples.Spec("code_read") };
        var prints = new[]
        {
            AgentConversation.Fingerprint("m", "s", tools),
            AgentConversation.Fingerprint("m2", "s", tools),
            AgentConversation.Fingerprint("m", "s2", tools),
            AgentConversation.Fingerprint("m", "s", [.. tools, AgentSamples.Spec("code_grep")]),
        };

        Assert.Equal(4, prints.Distinct().Count());
        Assert.Equal(prints[0], AgentConversation.Fingerprint("m", "s", [AgentSamples.Spec("code_read")]));
    }
}
