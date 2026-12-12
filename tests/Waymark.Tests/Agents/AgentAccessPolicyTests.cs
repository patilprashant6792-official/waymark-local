using System.Text.Json;
using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentAccessPolicyTests
{
    private static AgentGrant Grant(IReadOnlySet<string>? workspaces) =>
        new("grant_1", 1, "memory-curator", 7, new HashSet<string>(StringComparer.Ordinal) { "code_read", "file_write", "waymark_guide", "cmd_shell" }, workspaces, DateTimeOffset.MaxValue);

    [Fact]
    public void ALimitedAgentCannotRunASystemScript()
    {
        var refusal = AgentAccessPolicy.Refusal(Grant(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Shop" }), "cmd_shell", Args("{\"script\":\"ls\"}"));

        Assert.NotNull(refusal);
        Assert.Contains("only inside one of its workspaces", refusal, StringComparison.Ordinal);
        Assert.Null(AgentAccessPolicy.Refusal(Grant(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Shop" }), "cmd_shell", Args("{\"script\":\"ls\",\"workspace\":\"Shop\"}")));
        Assert.NotNull(AgentAccessPolicy.Refusal(Grant(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Shop" }), "cmd_shell", null));
    }

    [Fact]
    public void AnUnlimitedAgentMayRunASystemScriptIfGivenTheTool() =>
        Assert.Null(AgentAccessPolicy.Refusal(Grant(null), "cmd_shell", Args("{\"script\":\"ls\"}")));

    private static IDictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static readonly HashSet<string> ShopOnly = new(StringComparer.OrdinalIgnoreCase) { "Shop" };

    [Fact]
    public void ListsOnlyGrantedTools()
    {
        Assert.True(AgentAccessPolicy.Lists(Grant(null), "code_read"));
        Assert.False(AgentAccessPolicy.Lists(Grant(null), "file_delete"));
    }

    [Fact]
    public void WaymarkGuideIsNeverListedNorCallableEvenWhenTheGrantNamesIt()
    {
        var grant = Grant(null);

        Assert.Contains("waymark_guide", grant.Tools);
        Assert.False(AgentAccessPolicy.Lists(grant, "waymark_guide"));
        var refusal = AgentAccessPolicy.Refusal(grant, "waymark_guide", Args("{\"workspace\":\"Shop\"}"));
        Assert.NotNull(refusal);
        Assert.Contains("do not use 'waymark_guide'", refusal, StringComparison.Ordinal);
        Assert.Contains("memory-curator", refusal, StringComparison.Ordinal);
        Assert.NotNull(AgentAccessPolicy.Refusal(grant, "waymark_guide", null));
    }

    [Fact]
    public void AToolOutsideTheGrantIsRefusedWithTheAgentsName()
    {
        var refusal = AgentAccessPolicy.Refusal(Grant(null), "file_delete", Args("{}"));

        Assert.NotNull(refusal);
        Assert.Contains("memory-curator", refusal, StringComparison.Ordinal);
        Assert.Contains("file_delete", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAWorkspaceLimitAnyWorkspaceIsFine() =>
        Assert.Null(AgentAccessPolicy.Refusal(Grant(null), "code_read", Args("{\"workspace\":\"Api\"}")));

    [Theory]
    [InlineData("{\"workspace\":\"shop\"}", true)]
    [InlineData("{\"workspace\":\"Api\"}", false)]
    [InlineData("{\"workspace\":\"*\"}", false)]
    [InlineData("{\"workspace\":\"\"}", true)]
    [InlineData("{}", true)]
    [InlineData("{\"workspace\":3}", true)]
    public void TheTopLevelWorkspaceMustBeGranted(string arguments, bool allowed) =>
        Assert.Equal(allowed, AgentAccessPolicy.Refusal(Grant(ShopOnly), "code_read", Args(arguments)) is null);

    [Fact]
    public void AWorkspaceNamedInsideJsonTextIsCheckedToo()
    {
        // file_write copying from another workspace: the source is inside filesJson, a string holding JSON.
        var arguments = Args("{\"workspace\":\"Shop\",\"filesJson\":\"[{\\\"relativeFilePath\\\":\\\"a.cs\\\",\\\"from\\\":{\\\"workspace\\\":\\\"Secret\\\",\\\"file\\\":\\\"b.cs\\\"}}]\"}");

        var refusal = AgentAccessPolicy.Refusal(Grant(ShopOnly), "file_write", arguments);

        Assert.NotNull(refusal);
        Assert.Contains("Secret", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void ANestedObjectWorkspaceIsChecked()
    {
        var arguments = Args("{\"workspace\":\"Shop\",\"options\":{\"from\":{\"workspace\":\"Api\"}}}");

        Assert.NotNull(AgentAccessPolicy.Refusal(Grant(ShopOnly), "code_read", arguments));
    }

    [Fact]
    public void TextThatOnlyLooksLikeJsonIsIgnored()
    {
        var arguments = Args("{\"workspace\":\"Shop\",\"query\":\"[not json\"}");

        Assert.Null(AgentAccessPolicy.Refusal(Grant(ShopOnly), "code_read", arguments));
    }

    [Fact]
    public void WorkspacesNamedListsEveryMention()
    {
        var named = AgentAccessPolicy.WorkspacesNamed(Args("{\"workspace\":\" Shop \",\"x\":[{\"workspace\":\"Api\"}],\"y\":\"{\\\"workspace\\\":\\\"Lab\\\"}\"}"));

        Assert.Equal(["Shop", "Api", "Lab"], named);
    }

    [Fact]
    public void TheGrantsClientIdIsTheAgents() => Assert.Equal("agent:memory-curator", Grant(null).ClientId);
}
