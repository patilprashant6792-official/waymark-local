namespace Waymark.Core.Audit;

public interface IAuditStore
{
    Task AppendAsync(AuditEntry entry, CancellationToken ct);

    Task AppendBatchAsync(IReadOnlyList<AuditEntry> entries, CancellationToken ct);

    /// <summary>
    /// Writes the audit row of a tool call and, when there is one, its input and output, in one transaction. Returns the id of the audit row,
    /// which the details page and the live log use as the call's reference.
    /// </summary>
    Task<long> AppendToolCallAsync(AuditEntry entry, ToolPayload? payload, CancellationToken ct);

    Task<IReadOnlyList<StoredAuditEntry>> QueryAsync(AuditQuery query, CancellationToken ct);

    /// <summary>One entry by its id; null when it does not exist (or has been removed by the retention period).</summary>
    Task<StoredAuditEntry?> GetAsync(long id, CancellationToken ct);

    /// <summary>The entries with these ids that still exist, at most 500 at a time, in no particular order.</summary>
    Task<IReadOnlyList<StoredAuditEntry>> ListByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>The tool calls that started these command runs, at most 500 runs at a time, oldest first.</summary>
    Task<IReadOnlyList<StoredAuditEntry>> ListByRunsAsync(IReadOnlyCollection<long> runIds, CancellationToken ct);

    /// <summary>The kept input of a call and the facts about its output, without the output text; null when nothing was kept.</summary>
    Task<StoredToolPayload?> GetPayloadAsync(long id, CancellationToken ct);

    /// <summary>The kept output text of a call. Read only when the owner asks for it, because it can be long.</summary>
    Task<string?> GetPayloadOutputAsync(long id, CancellationToken ct);

    /// <summary>
    /// The action argument of each call whose input was kept whole ("run" for cmd_project run), at most 500 calls at a time. Calls without one are left out.
    /// </summary>
    Task<IReadOnlyDictionary<long, string>> OperationsOfAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>
    /// Chosen top-level arguments of each call whose input was kept whole, read in the database so a long input is never loaded: names are plain
    /// identifiers (at most 40), values come back as text cut to 200 characters (an array as its JSON). At most 500 calls at a time; calls without
    /// any of the names are left out. The Home line describes a call without a reason from these.
    /// </summary>
    Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> ArgumentsOfAsync(IReadOnlyCollection<long> ids, IReadOnlyList<string> names, CancellationToken ct);

    /// <summary>
    /// The start of each call's kept output, at most <paramref name="chars"/> characters (1 to 4000), read in the database so a long output is
    /// never loaded. At most 500 calls at a time; calls without a kept output are left out. The Home line says what came back from it.
    /// </summary>
    Task<IReadOnlyDictionary<long, string>> OutputHeadsOfAsync(IReadOnlyCollection<long> ids, int chars, CancellationToken ct);
    /// <summary>Deletes the kept inputs and outputs older than the moment; the audit rows stay. Returns how many were removed.</summary>
    Task<int> PrunePayloadsAsync(DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>Deletes every kept input and output; the audit rows stay. Returns how many were removed.</summary>
    Task<int> ClearPayloadsAsync(CancellationToken ct);

    Task<ToolPayloadStats> PayloadStatsAsync(CancellationToken ct);

    /// <summary>How many entries match the filters of the query; BeforeId, AfterId and Limit are ignored.</summary>
    Task<int> CountAsync(AuditQuery query, CancellationToken ct);

    /// <summary>The distinct values of Action for one category (for example every tool name that has been called), sorted.</summary>
    Task<IReadOnlyList<string>> DistinctActionsAsync(AuditCategory category, CancellationToken ct);

    /// <summary>The distinct non-empty values of Target for one category (for example every workspace named in a tool call), sorted.</summary>
    Task<IReadOnlyList<string>> DistinctTargetsAsync(AuditCategory category, CancellationToken ct);

    /// <summary>The tool calls since the moment (all of them when null) and the estimated tokens their output added to the AI's context.</summary>
    Task<ToolUsage> UsageAsync(DateTimeOffset? sinceUtc, CancellationToken ct);

    /// <summary>How many secrets were hidden in the results of the tool calls made since the moment.</summary>
    Task<int> HiddenSinceAsync(DateTimeOffset sinceUtc, CancellationToken ct);

    /// <summary>The same figures per tool, the tool that sent the most first. The limit is 1 to 50.</summary>
    Task<IReadOnlyList<ToolUsageByTool>> UsageByToolAsync(DateTimeOffset? sinceUtc, int limit, CancellationToken ct);

    /// <summary>Calls and tokens of the tool calls since the moment, per 15-minute slot (UTC), oldest first. Slots without calls are left out.</summary>
    Task<IReadOnlyList<UsageSlot>> UsageBySlotAsync(DateTimeOffset sinceUtc, CancellationToken ct);

    /// <summary>The tool calls since the moment per workspace, the one that sent the most tokens first. The limit is 1 to 50.</summary>
    Task<IReadOnlyList<TargetUsage>> UsageByTargetAsync(DateTimeOffset sinceUtc, int limit, CancellationToken ct);

    /// <summary>The tool call since the moment that sent the most tokens; null when there was none.</summary>
    Task<StoredAuditEntry?> LargestCallAsync(DateTimeOffset sinceUtc, CancellationToken ct);

    /// <summary>How many commands the owner approved and denied since the moment.</summary>
    Task<DecisionCounts> DecisionCountsAsync(DateTimeOffset sinceUtc, CancellationToken ct);

    /// <summary>
    /// The sources of the tool calls whose name starts with the prefix ("pkg_" for package lookups) since the moment, the most used first.
    /// Calls without a source are left out. The limit is 1 to 50.
    /// </summary>
    Task<IReadOnlyList<SourceUsage>> SourcesAsync(string actionPrefix, DateTimeOffset sinceUtc, int limit, CancellationToken ct);

    /// <summary>
    /// What was hidden since the moment, counted per summary, tool, workspace and source: from tool calls, and from the exposure-ledger rows written
    /// before the calls kept it themselves. At most 2,000 groups.
    /// </summary>
    Task<IReadOnlyList<RedactionGroup>> RedactionGroupsAsync(DateTimeOffset sinceUtc, CancellationToken ct);

    /// <summary>
    /// The tool calls since the moment whose result had secrets hidden, with the old exposure-ledger rows (category Config, action
    /// <c>exposure.redacted</c>, the tool in Target), newest first. The limit is 1 to 500.
    /// </summary>
    Task<IReadOnlyList<StoredAuditEntry>> RedactionsAsync(DateTimeOffset sinceUtc, int limit, CancellationToken ct);
    Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken ct);
}
