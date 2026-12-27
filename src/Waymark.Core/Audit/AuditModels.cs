namespace Waymark.Core.Audit;

public enum AuditCategory
{
    Auth,
    Approval,
    Config,
    Tool
}

public enum AuditOutcome
{
    Ok,
    Denied,
    Error
}

/// <summary>
/// One audit row. ResultBytes is the size of what a tool sent back; ResultTokens is how many tokens that was for the AI
/// (null on rows recorded before tokens were counted). Purpose is the one-sentence reason the AI gave for a command (null for
/// everything else and for rows recorded before purposes were kept). The last four are filled for tool calls only:
/// RedactedCount and RedactedKinds say how many secrets Waymark hid in the result and of which kinds ("github-token, json-secret x3",
/// never a value); Source is what the call read (a file, a terminal, 'nuget:Package@1.0'); RunId is the command run it started.
/// </summary>
public sealed record AuditEntry(
    DateTimeOffset TimestampUtc,
    AuditCategory Category,
    string? Actor,
    string Action,
    string? Target,
    string? ArgsRedacted,
    int? DurationMs,
    int? ResultBytes,
    AuditOutcome Outcome,
    string? Error,
    int? ResultTokens = null,
    string? Purpose = null,
    int? RedactedCount = null,
    string? RedactedKinds = null,
    string? Source = null,
    long? RunId = null,
    long? AgentTaskId = null);

public sealed record StoredAuditEntry(long Id, AuditEntry Entry);

/// <summary>
/// Newest-first query. BeforeId pages towards older entries and AfterId towards newer ones. Action is an exact name (a tool name for
/// tool calls), Target an exact value (the workspace), Text a case-insensitive search over action, actor, target and error.
/// ActionPrefixes keeps the rows whose action starts with one of them ("cmd_", "code_"); RedactedOnly keeps the tool calls whose result
/// had secrets hidden; NotActorPrefix leaves out the rows whose actor starts with it ("agent:" for the background agents). WithoutAgentWork leaves
/// out the calls that went through and were about an agent's task, while that task is kept: its work has a line of its own. WithoutAction leaves out
/// the calls of that exact tool that went through.
/// </summary>
public sealed record AuditQuery(
    AuditCategory? Category = null,
    AuditOutcome? Outcome = null,
    long? BeforeId = null,
    int Limit = 50,
    string? Action = null,
    string? Target = null,
    string? Text = null,
    DateTimeOffset? SinceUtc = null,
    long? AfterId = null,
    IReadOnlyList<string>? ActionPrefixes = null,
    bool RedactedOnly = false,
    string? NotActorPrefix = null,
    bool WithoutAgentWork = false,
    string? WithoutAction = null);
