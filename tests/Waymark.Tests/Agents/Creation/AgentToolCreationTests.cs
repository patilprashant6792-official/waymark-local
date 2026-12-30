using ModelContextProtocol;
using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Creating agents as a client does it: through the agents tool alone, from the first call to the changed agent.</summary>
public sealed class AgentToolCreationTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheToolCreatesFollowsChangesAndTakesBack()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        var asked = await h.Tool.Agents("create", specs: [CreationHarness.Spec()], cancellationToken: _ct);
        var first = h.Requests.Waiting[0].Id;
        Assert.Contains($"requestId={first}", asked, StringComparison.Ordinal);
        await h.Requests.ApproveAsync(first, null, _ct);
        Assert.Contains("1 agent created", await h.Tool.Agents("Status", requestId: first, cancellationToken: _ct), StringComparison.Ordinal);

        // The new agent is an agent like any other: listed, followed and given more work.
        Assert.Contains("tmp-scan", await h.Tool.Agents("list", cancellationToken: _ct), StringComparison.Ordinal);
        Assert.Contains("queued", await h.Tool.Agents("run", agent: "tmp-scan", prompt: "More.", cancellationToken: _ct), StringComparison.OrdinalIgnoreCase);

        await h.Tool.Agents("update", agent: "tmp-scan", specs: [new AgentSpec { Instructions = "Look twice." }], cancellationToken: _ct);
        var second = h.Requests.Waiting[0].Id;
        Assert.Contains("was taken back", await h.Tool.Agents("cancel", requestId: second, cancellationToken: _ct), StringComparison.Ordinal);
        Assert.Empty(h.Requests.Waiting);
    }

    [Fact]
    public async Task WhatIsRefusedReachesTheModelInWords()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, AgentCreationRules.ClosedPolicy with { Models = ["fake-model"] });

        var off = await Assert.ThrowsAsync<McpException>(() => h.Tool.Agents("create", specs: [CreationHarness.Spec()], cancellationToken: _ct));
        var unknown = await Assert.ThrowsAsync<McpException>(() => h.Tool.Agents("status", requestId: 77, cancellationToken: _ct));
        var delete = await Assert.ThrowsAsync<McpException>(() => h.Tool.Agents("delete", agent: "tmp-scan", cancellationToken: _ct));

        Assert.Contains("does not let temporary agents be created", off.Message, StringComparison.Ordinal);
        Assert.Contains("no request 77", unknown.Message, StringComparison.Ordinal);
        // There is no way to delete an agent.
        Assert.Contains("Unknown action 'delete'", delete.Message, StringComparison.Ordinal);
    }
}
