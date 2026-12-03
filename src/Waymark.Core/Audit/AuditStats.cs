namespace Waymark.Core.Audit;

/// <summary>Calls and tokens of the tool calls that started in one 15-minute slot (UTC). The admin UI folds slots into local hours and days.</summary>
public sealed record UsageSlot(DateTimeOffset StartUtc, ToolUsage Usage);

/// <summary>
/// The tool calls made in one workspace (the audit target): calls and tokens, how many were refused by a rule, how many secrets were hidden
/// in their results, and when the last one was made.
/// </summary>
public sealed record TargetUsage(string Target, ToolUsage Usage, int Refused, int Hidden, DateTimeOffset LastUtc);

/// <summary>How the owner decided the commands that waited for approval.</summary>
public sealed record DecisionCounts(int Approved, int Denied);

/// <summary>
/// How often tool calls used one source (a package, a file), and in which workspaces. <see cref="Targets"/> holds the distinct workspace
/// names, without empty ones, sorted.
/// </summary>
public sealed record SourceUsage(string Source, int Calls, DateTimeOffset LastUtc, IReadOnlyList<string> Targets);

/// <summary>
/// Calls that hid secrets with the same kinds from the same tool, workspace and source, counted together. <see cref="Kinds"/> is the summary
/// text ("github-token, json-secret x3"), parsed with <c>RedactionSummary.Parse</c>. Rows written to the old exposure ledger have no workspace
/// and no source.
/// </summary>
public sealed record RedactionGroup(string Kinds, string Tool, string? Target, string? Source, int Calls, DateTimeOffset LastUtc);

/// <summary>The minutes of one usage slot.</summary>
public static class UsageSlots
{
    public const int Minutes = 15;
}
