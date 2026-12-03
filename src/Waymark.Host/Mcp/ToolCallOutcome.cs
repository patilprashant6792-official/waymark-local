using System.Text.Json;
using Waymark.Core.Audit;
using Waymark.Core.Calls;

namespace Waymark.Host.Mcp;

/// <summary>The rules that turn what a tool reported about its own call into the facts of its audit row.</summary>
public static class ToolCallOutcome
{
    /// <summary>The error kept for a tool that returned an error result without saying more.</summary>
    public const string ToolReportedError = "The tool reported an error.";

    // Arguments that name what a call reads, in the order they are tried, for tools that do not say it themselves.
    private static readonly string[] SourceArguments = ["relativeFilePath", "path"];

    /// <summary>
    /// A rule inside the tool refused the call or an entry of it (a blocked path, an operation switched off): the row says Denied, whatever the
    /// result was. The refusal reason replaces a missing or generic error; a specific error the tool gave is kept.
    /// </summary>
    public static (AuditOutcome Outcome, string? Error) WithRefusal(AuditOutcome outcome, string? error, string? refusedReason)
    {
        if (string.IsNullOrWhiteSpace(refusedReason))
        {
            return (outcome, error);
        }

        var kept = error is null || string.Equals(error, ToolReportedError, StringComparison.Ordinal) ? refusedReason : error;
        return (AuditOutcome.Denied, kept);
    }

    /// <summary>What a call read when the tool did not say: the file it names in its arguments, on one line and cut to the column size; null for none.</summary>
    public static string? SourceOf(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null)
        {
            return null;
        }

        foreach (var name in SourceArguments)
        {
            if (arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && CallFactsRecorder.Cut(value.GetString()) is { } source)
            {
                return source;
            }
        }

        return null;
    }
}
