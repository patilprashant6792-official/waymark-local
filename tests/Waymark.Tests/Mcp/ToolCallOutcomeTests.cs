using System.Text.Json;
using Waymark.Core.Audit;
using Waymark.Core.Calls;
using Waymark.Host.Mcp;

namespace Waymark.Tests.Mcp;

public sealed class ToolCallOutcomeTests
{
    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void WithoutARefusalNothingChanges()
    {
        Assert.Equal((AuditOutcome.Error, "boom"), ToolCallOutcome.WithRefusal(AuditOutcome.Error, "boom", null));
        Assert.Equal((AuditOutcome.Ok, (string?)null), ToolCallOutcome.WithRefusal(AuditOutcome.Ok, null, " "));
    }

    [Fact]
    public void ARefusedCallIsDeniedWithTheReasonInPlaceOfAGenericError()
    {
        Assert.Equal((AuditOutcome.Denied, "blocked"), ToolCallOutcome.WithRefusal(AuditOutcome.Error, ToolCallOutcome.ToolReportedError, "blocked"));
        Assert.Equal((AuditOutcome.Denied, "blocked"), ToolCallOutcome.WithRefusal(AuditOutcome.Error, null, "blocked"));
    }

    [Fact]
    public void ABatchWithARefusedEntryIsDeniedButKeepsTheToolsOwnError()
    {
        Assert.Equal((AuditOutcome.Denied, "blocked"), ToolCallOutcome.WithRefusal(AuditOutcome.Ok, null, "blocked"));
        Assert.Equal((AuditOutcome.Denied, "Timed out"), ToolCallOutcome.WithRefusal(AuditOutcome.Error, "Timed out", "blocked"));
    }

    [Fact]
    public void TheSourceIsTheFileTheArgumentsName()
    {
        Assert.Null(ToolCallOutcome.SourceOf(null));
        Assert.Null(ToolCallOutcome.SourceOf(Args("{\"workspace\":\"ws\"}")));
        Assert.Null(ToolCallOutcome.SourceOf(Args("{\"relativeFilePath\":3}")));
        Assert.Null(ToolCallOutcome.SourceOf(Args("{\"relativeFilePath\":\"  \"}")));
        Assert.Equal("src/A.cs", ToolCallOutcome.SourceOf(Args("{\"relativeFilePath\":\"src/A.cs\",\"path\":\"other\"}")));
        Assert.Equal("docs", ToolCallOutcome.SourceOf(Args("{\"relativeFilePath\":\" \",\"path\":\"docs\"}")));
        Assert.Equal(CallFactsRecorder.MaxSourceChars, ToolCallOutcome.SourceOf(Args($"{{\"path\":\"{new string('p', 400)}\"}}"))!.Length);
    }
}
