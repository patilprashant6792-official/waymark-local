using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentConversationTests
{
    private static ModelMessage Result(string id, int chars) => new(ModelRole.User, [new ModelToolResult(id, new string('r', chars), false)]);

    private static ModelMessage Call(string id) => new(ModelRole.Assistant, [new ModelToolCall(id, "code_read", AgentSamples.Json("{}"))]);

    [Fact]
    public void NothingChangesInsideTheBudget()
    {
        var messages = new List<ModelMessage> { new(ModelRole.User, [new ModelText("go")]), Call("1"), Result("1", 100) };

        Assert.Equal(0, AgentConversation.Trim(messages, 10_000, 2));
        Assert.Equal(100, ((ModelToolResult)messages[2].Parts[0]).Text.Length);
    }

    [Fact]
    public void OldestResultsAreShortenedFirstAndTheNewestKept()
    {
        var messages = new List<ModelMessage> { new(ModelRole.User, [new ModelText("go")]) };
        for (var i = 1; i <= 4; i++)
        {
            messages.Add(Call(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            messages.Add(Result(i.ToString(System.Globalization.CultureInfo.InvariantCulture), 5_000));
        }

        var trimmed = AgentConversation.Trim(messages, 12_000, 1);

        Assert.Equal(2, trimmed);
        var results = messages.SelectMany(m => m.Parts).OfType<ModelToolResult>().ToList();
        Assert.EndsWith(AgentConversation.TrimmedNote, results[0].Text, StringComparison.Ordinal);
        Assert.EndsWith(AgentConversation.TrimmedNote, results[1].Text, StringComparison.Ordinal);
        Assert.Equal(5_000, results[2].Text.Length);
        Assert.Equal(5_000, results[3].Text.Length);
        Assert.Equal(9, messages.Count);
    }

    [Fact]
    public void TheNewestResultsAreNeverShortenedEvenOverBudget()
    {
        var messages = new List<ModelMessage> { Call("1"), Result("1", 50_000) };

        Assert.Equal(0, AgentConversation.Trim(messages, 100, 1));
        Assert.Equal(50_000, ((ModelToolResult)messages[1].Parts[0]).Text.Length);
    }

    [Fact]
    public void AShortenedResultIsNotShortenedAgain()
    {
        var messages = new List<ModelMessage> { Call("1"), Result("1", 5_000), Call("2"), Result("2", 5_000) };
        AgentConversation.Trim(messages, 100, 1);
        var once = ((ModelToolResult)messages[1].Parts[0]).Text;

        Assert.Equal(0, AgentConversation.Trim(messages, 100, 1));
        Assert.Equal(once, ((ModelToolResult)messages[1].Parts[0]).Text);
    }

    [Fact]
    public void SizeCountsTextArgumentsAndResults()
    {
        var messages = new List<ModelMessage> { new(ModelRole.User, [new ModelText("abc")]), Call("1"), Result("1", 10) };

        Assert.Equal(3 + "code_read".Length + 2 + 10, AgentConversation.SizeOf(messages));
    }

    [Fact]
    public void CutSaysHowMuchWasLeftOut()
    {
        Assert.Equal("short", AgentConversation.Cut("short", 10));
        var cut = AgentConversation.Cut(new string('x', 30), 10);
        Assert.StartsWith(new string('x', 10), cut, StringComparison.Ordinal);
        Assert.Contains("20 more characters", cut, StringComparison.Ordinal);
        Assert.Equal(string.Empty, AgentConversation.Cut(null, 10));
    }

    [Fact]
    public void CutNeverSplitsASurrogatePair()
    {
        var text = "ab" + "\U0001F600" + "cd";
        var cut = AgentConversation.Cut(text, 3);

        Assert.StartsWith("ab\n", cut, StringComparison.Ordinal);
    }
}
