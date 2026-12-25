using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Waymark.Core.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>What the owner typed reaches the server whole: long texts fit in one message, and what is sent is what the field shows.</summary>
public sealed class TypedTextTests
{
    [Fact]
    public async Task TheTextOnScreenWinsOverTheOneTheServerHas()
    {
        var js = new FakeJs((_, _) => "what the owner typed");

        Assert.Equal("what the owner typed", await TypedText.ReadAsync(js, "agent-message", "what", NullLogger.Instance));
        Assert.Equal(("waymark.fieldText", "agent-message"), Assert.Single(js.Calls));
    }

    [Fact]
    public async Task AFieldThatIsNotOnThePageLeavesTheKnownText() =>
        Assert.Equal("known", await TypedText.ReadAsync(new FakeJs((_, _) => null), "agent-message", "known", NullLogger.Instance));

    [Fact]
    public async Task AnEmptiedFieldIsEmptyNotTheOldText() =>
        Assert.Equal(string.Empty, await TypedText.ReadAsync(new FakeJs((_, _) => string.Empty), "agent-message", "old", NullLogger.Instance));

    [Fact]
    public async Task ATextThatCannotBeReadIsNotGuessed()
    {
        Assert.Null(await TypedText.ReadAsync(new FakeJs((_, _) => throw new JSDisconnectedException("gone")), "agent-message", "old", NullLogger.Instance));
        Assert.Null(await TypedText.ReadAsync(new FakeJs((_, _) => throw new JSException("broken")), "agent-message", "old", NullLogger.Instance));
    }

    [Fact]
    public async Task AFocusOnAPageThatIsGoneIsNoError()
    {
        var js = new FakeJs((_, _) => throw new JSDisconnectedException("gone"));

        await TypedText.FocusAsync(js, "give-work-task", NullLogger.Instance);

        Assert.Equal(("waymark.focusField", "give-work-task"), Assert.Single(js.Calls));
    }

    [Fact]
    public void TheLongestTaskFitsInOneMessage()
    {
        var options = new HubOptions();

        CircuitLimits.Apply(options);

        // At most 6 bytes for one character once it is escaped as JSON.
        Assert.True(options.MaximumReceiveMessageSize >= AgentRules.MaxPromptLength * 6L);
    }

    private sealed class FakeJs(Func<string, string?, object?> answer) : IJSRuntime
    {
        public List<(string Function, string? Field)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            var field = args is [string name, ..] ? name : null;
            Calls.Add((identifier, field));
            return ValueTask.FromResult((TValue)answer(identifier, field)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
    }
}
