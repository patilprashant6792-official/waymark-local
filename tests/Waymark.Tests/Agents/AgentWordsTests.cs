using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentWordsTests
{
    [Theory]
    [InlineData(0, "0 turns")]
    [InlineData(1, "1 turn")]
    [InlineData(9, "9 turns")]
    public void OneIsSingular(long count, string expected) => Assert.Equal(expected, AgentWords.Count(count, "turn"));

    [Fact]
    public void OnlyATextThatWasCutSaysSo()
    {
        Assert.True(AgentConversation.IsCut(AgentConversation.Cut(new string('x', 30), 10)));
        Assert.False(AgentConversation.IsCut(AgentConversation.Cut("short", 10)));
        Assert.False(AgentConversation.IsCut("It ends with 5 more characters.]"));
        Assert.False(AgentConversation.IsCut(null));
    }
}
