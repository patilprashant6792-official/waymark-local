using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Waymark.Core.Audit;
using Waymark.Core.LiveFeed;
using Waymark.Core.Security;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

public sealed class AuditStore(ISqliteConnectionFactory connections, IWriteQueue writes, ILogger<AuditStore> logger) : IAuditStore
{
    private const string InsertSql =
        "INSERT INTO audit_entries (ts_utc, category, actor, action, target, args_redacted, duration_ms, result_bytes, outcome, error, result_tokens, purpose, " +
        "redacted_count, redacted_kinds, source, run_id, agent_task_id) " +
        "VALUES (@ts, @category, @actor, @action, @target, @args, @durationMs, @resultBytes, @outcome, @error, @resultTokens, @purpose, " +
        "@redactedCount, @redactedKinds, @source, @runId, @agentTaskId)";

    private const string SelectColumns =
        "SELECT id AS Id, ts_utc AS TsUtc, category AS Category, actor AS Actor, action AS Action, target AS Target, args_redacted AS ArgsRedacted, " +
        "duration_ms AS DurationMs, result_bytes AS ResultBytes, outcome AS Outcome, error AS Error, result_tokens AS ResultTokens, purpose AS Purpose, " +
        "redacted_count AS RedactedCount, redacted_kinds AS RedactedKinds, source AS Source, run_id AS RunId, agent_task_id AS AgentTaskId FROM audit_entries ";

    // The counted tokens of a call when it has them; for older rows the estimate from the size, rounded up per call like TokenEstimate.FromBytes: (bytes + 3) / 4.
    private const string TokensOfRow = "COALESCE(result_tokens, (IFNULL(result_bytes, 0) + 3) / 4)";
    private const string UsageColumns = "COUNT(*) AS Calls, IFNULL(SUM(" + TokensOfRow + "), 0) AS Tokens";
    private const string UsageWhere = "WHERE category = @category AND (@since IS NULL OR ts_utc >= @since) ";
    private const int MaxUsageTools = 50;
    private const int MaxPrefixes = 10;
    private const int MaxGroups = 2000;
    private const int MaxSourceRows = 5000;

    public async Task AppendAsync(AuditEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await writes.RunAsync(async (connection, tx, k) => await InsertAsync(connection, tx, entry, k), ct);
        ShowLive(entry);
    }

    public async Task AppendBatchAsync(IReadOnlyList<AuditEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        await writes.RunAsync(async (connection, tx, k) =>
        {
            foreach (var entry in entries)
            {
                await InsertAsync(connection, tx, entry, k);
            }
        }, ct);

        foreach (var entry in entries)
        {
            ShowLive(entry);
        }
    }

    public async Task<long> AppendToolCallAsync(AuditEntry entry, ToolPayload? payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var id = await writes.ExecuteAsync<long>(async (connection, tx, k) =>
        {
            await InsertAsync(connection, tx, entry, k);
            var rowId = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT last_insert_rowid()", transaction: tx, cancellationToken: k));
            if (payload is not null)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO audit_payloads (audit_id, stored_utc, input_text, input_chars, input_cut, output_text, output_chars, output_cut) " +
                    "VALUES (@id, @stored, @input, @inputChars, @inputCut, @output, @outputChars, @outputCut)",
                    new
                    {
                        id = rowId,
                        stored = Timestamp.Format(entry.TimestampUtc),
                        input = payload.Input,
                        inputChars = payload.InputChars,
                        inputCut = payload.InputCut ? 1 : 0,
                        output = payload.Output,
                        outputChars = payload.OutputChars,
                        outputCut = payload.OutputCut ? 1 : 0
                    },
                    tx,
                    cancellationToken: k));
            }

            return rowId;
        }, ct);
        ShowLive(entry);
        return id;
    }

    /// <summary>
    /// The audit trail is stored. Sign-in and approval entries are also shown on the Live page (in memory only). Tool calls are shown by the
    /// tool pipeline, which knows the arguments; configuration changes and command decisions have their own places.
    /// </summary>
    private void ShowLive(AuditEntry entry)
    {
        if (entry.Category is not (AuditCategory.Auth or AuditCategory.Approval) || entry.Action.StartsWith("command.", StringComparison.Ordinal))
        {
            return;
        }

        var outcome = entry.Outcome.ToString().ToLowerInvariant();
        if (entry.Error is not null)
        {
            outcome += ": " + entry.Error;
        }

        var level = entry.Outcome switch
        {
            AuditOutcome.Error => LogLevel.Error,
            AuditOutcome.Denied => LogLevel.Warning,
            _ => LogLevel.Information
        };
        logger.LogAuth(level, entry.Action, entry.Actor ?? "system", entry.Target ?? "-", outcome);
    }

    public async Task<IReadOnlyList<StoredAuditEntry>> QueryAsync(AuditQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The limit must be between 1 and 500.");
        }

        var (where, parameters) = Filter(query);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            SelectColumns + where + "AND (@beforeId IS NULL OR id < @beforeId) AND (@afterId IS NULL OR id > @afterId) ORDER BY id DESC LIMIT @limit",
            parameters,
            cancellationToken: ct));

        return rows.Select(ToStored).ToList();
    }

    public async Task<int> CountAsync(AuditQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (where, parameters) = Filter(query);
        await using var connection = await connections.OpenAsync(ct);
        return await connection.QuerySingleAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM audit_entries " + where, parameters, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<string>> DistinctActionsAsync(AuditCategory category, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var values = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT action FROM audit_entries WHERE category = @category ORDER BY action",
            new { category = EnumText.ToDb(category) },
            cancellationToken: ct));
        return values.ToList();
    }

    public async Task<IReadOnlyList<string>> DistinctTargetsAsync(AuditCategory category, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var values = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT target FROM audit_entries WHERE category = @category AND target IS NOT NULL AND target <> '' ORDER BY target",
            new { category = EnumText.ToDb(category) },
            cancellationToken: ct));
        return values.ToList();
    }

    public async Task<ToolUsage> UsageAsync(DateTimeOffset? sinceUtc, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<UsageRow>(new CommandDefinition(
            "SELECT " + UsageColumns + " FROM audit_entries " + UsageWhere,
            UsageParameters(sinceUtc, 1),
            cancellationToken: ct));
        return ToUsage(row);
    }

    public async Task<int> HiddenSinceAsync(DateTimeOffset sinceUtc, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var hidden = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT IFNULL(SUM(redacted_count), 0) FROM audit_entries " + UsageWhere + "AND redacted_count > 0",
            UsageParameters(sinceUtc, 1),
            cancellationToken: ct));
        return checked((int)hidden);
    }

    public async Task<IReadOnlyList<ToolUsageByTool>> UsageByToolAsync(DateTimeOffset? sinceUtc, int limit, CancellationToken ct)
    {
        CheckLimit(limit);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<UsageByToolRow>(new CommandDefinition(
            "SELECT action AS Tool, " + UsageColumns + " FROM audit_entries " + UsageWhere + "GROUP BY action ORDER BY Tokens DESC, action LIMIT @limit",
            UsageParameters(sinceUtc, limit),
            cancellationToken: ct));
        return rows.Select(row => new ToolUsageByTool(row.Tool, ToUsage(row))).ToList();
    }

    public async Task<IReadOnlyList<UsageSlot>> UsageBySlotAsync(DateTimeOffset sinceUtc, CancellationToken ct)
    {
        // The slot start as a full stored timestamp: the hour, then the minutes rounded down to the slot.
        const string Slot = "substr(ts_utc, 1, 14) || printf('%02d', (CAST(substr(ts_utc, 15, 2) AS INTEGER) / 15) * 15) || ':00.000Z'";
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<SlotRow>(new CommandDefinition(
            "SELECT " + Slot + " AS Slot, " + UsageColumns + " FROM audit_entries " + UsageWhere + "GROUP BY Slot ORDER BY Slot",
            UsageParameters(sinceUtc, 1),
            cancellationToken: ct));
        return rows.Select(row => new UsageSlot(Timestamp.Parse(row.Slot), ToUsage(row))).ToList();
    }

    public async Task<IReadOnlyList<TargetUsage>> UsageByTargetAsync(DateTimeOffset sinceUtc, int limit, CancellationToken ct)
    {
        CheckLimit(limit);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<TargetRow>(new CommandDefinition(
            "SELECT target AS Target, " + UsageColumns + ", " +
            "IFNULL(SUM(CASE WHEN outcome = @denied THEN 1 ELSE 0 END), 0) AS Refused, IFNULL(SUM(redacted_count), 0) AS Hidden, MAX(ts_utc) AS LastUtc " +
            "FROM audit_entries " + UsageWhere + "AND target IS NOT NULL AND target <> '' GROUP BY target ORDER BY Tokens DESC, target LIMIT @limit",
            new
            {
                category = EnumText.ToDb(AuditCategory.Tool),
                since = Timestamp.Format(sinceUtc),
                denied = EnumText.ToDb(AuditOutcome.Denied),
                limit
            },
            cancellationToken: ct));
        return rows.Select(row => new TargetUsage(row.Target, ToUsage(row), checked((int)row.Refused), checked((int)row.Hidden), Timestamp.Parse(row.LastUtc))).ToList();
    }

    public async Task<StoredAuditEntry?> LargestCallAsync(DateTimeOffset sinceUtc, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QueryFirstOrDefaultAsync<AuditRow>(new CommandDefinition(
            SelectColumns + UsageWhere + "ORDER BY " + TokensOfRow + " DESC, id DESC LIMIT 1",
            UsageParameters(sinceUtc, 1),
            cancellationToken: ct));
        return row is null ? null : ToStored(row);
    }

    public async Task<DecisionCounts> DecisionCountsAsync(DateTimeOffset sinceUtc, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<DecisionRow>(new CommandDefinition(
            "SELECT IFNULL(SUM(CASE WHEN action = 'command.approve' THEN 1 ELSE 0 END), 0) AS Approved, " +
            "IFNULL(SUM(CASE WHEN action = 'command.deny' THEN 1 ELSE 0 END), 0) AS Denied " +
            "FROM audit_entries WHERE category = @category AND ts_utc >= @since AND action IN ('command.approve', 'command.deny')",
            new { category = EnumText.ToDb(AuditCategory.Approval), since = Timestamp.Format(sinceUtc) },
            cancellationToken: ct));
        return new DecisionCounts(checked((int)row.Approved), checked((int)row.Denied));
    }

    public async Task<IReadOnlyList<SourceUsage>> SourcesAsync(string actionPrefix, DateTimeOffset sinceUtc, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionPrefix);
        CheckLimit(limit);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<SourceRow>(new CommandDefinition(
            "SELECT source AS Source, IFNULL(target, '') AS Target, COUNT(*) AS Calls, MAX(ts_utc) AS LastUtc FROM audit_entries " +
            "WHERE category = @category AND ts_utc >= @since AND source IS NOT NULL AND action LIKE @prefix ESCAPE '\\' " +
            "GROUP BY source, IFNULL(target, '') LIMIT @max",
            new
            {
                category = EnumText.ToDb(AuditCategory.Tool),
                since = Timestamp.Format(sinceUtc),
                prefix = EscapeLike(actionPrefix.Trim()) + "%",
                max = MaxSourceRows
            },
            cancellationToken: ct));

        return rows
            .GroupBy(row => row.Source, StringComparer.Ordinal)
            .Select(group => new SourceUsage(
                group.Key,
                checked((int)group.Sum(row => row.Calls)),
                group.Select(row => Timestamp.Parse(row.LastUtc)).Max(),
                group.Select(row => row.Target).Where(target => target.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderByDescending(usage => usage.Calls)
            .ThenByDescending(usage => usage.LastUtc)
            .ThenBy(usage => usage.Source, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<RedactionGroup>> RedactionGroupsAsync(DateTimeOffset sinceUtc, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RedactionGroupRow>(new CommandDefinition(
            "SELECT redacted_kinds AS Kinds, action AS Tool, target AS Target, source AS Source, COUNT(*) AS Calls, MAX(ts_utc) AS LastUtc FROM audit_entries " +
            "WHERE category = @tool AND ts_utc >= @since AND redacted_count > 0 AND redacted_kinds IS NOT NULL GROUP BY redacted_kinds, action, target, source " +
            "UNION ALL " +
            "SELECT args_redacted, IFNULL(target, ''), NULL, NULL, COUNT(*), MAX(ts_utc) FROM audit_entries " +
            "WHERE category = @config AND action = @ledger AND ts_utc >= @since AND args_redacted IS NOT NULL GROUP BY args_redacted, target " +
            "LIMIT @max",
            new
            {
                tool = EnumText.ToDb(AuditCategory.Tool),
                config = EnumText.ToDb(AuditCategory.Config),
                ledger = ExposureLedger.Action,
                since = Timestamp.Format(sinceUtc),
                max = MaxGroups
            },
            cancellationToken: ct));
        return rows.Select(row => new RedactionGroup(row.Kinds, row.Tool, row.Target, row.Source, checked((int)row.Calls), Timestamp.Parse(row.LastUtc))).ToList();
    }

    public async Task<IReadOnlyList<StoredAuditEntry>> RedactionsAsync(DateTimeOffset sinceUtc, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "The limit must be between 1 and 500.");
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            SelectColumns + "WHERE ts_utc >= @since AND ((category = @tool AND redacted_count > 0) OR (category = @config AND action = @ledger)) ORDER BY id DESC LIMIT @limit",
            new
            {
                tool = EnumText.ToDb(AuditCategory.Tool),
                config = EnumText.ToDb(AuditCategory.Config),
                ledger = ExposureLedger.Action,
                since = Timestamp.Format(sinceUtc),
                limit
            },
            cancellationToken: ct));
        return rows.Select(ToStored).ToList();
    }

    private static void CheckLimit(int limit)
    {
        if (limit is < 1 or > MaxUsageTools)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), $"The limit must be between 1 and {MaxUsageTools}.");
        }
    }

    private static object UsageParameters(DateTimeOffset? sinceUtc, int limit) =>
        new
        {
            category = EnumText.ToDb(AuditCategory.Tool),
            since = sinceUtc is null ? null : Timestamp.Format(sinceUtc.Value),
            limit
        };

    private static ToolUsage ToUsage(UsageRow row) => new(checked((int)row.Calls), row.Tokens);

    private const string FilterSql =
        "WHERE (@category IS NULL OR category = @category) AND (@outcome IS NULL OR outcome = @outcome) " +
        "AND (@action IS NULL OR action = @action) AND (@target IS NULL OR target = @target) " +
        "AND (@since IS NULL OR ts_utc >= @since) " +
        "AND (@text IS NULL OR action LIKE @text ESCAPE '\\' OR IFNULL(target, '') LIKE @text ESCAPE '\\' " +
        "OR IFNULL(actor, '') LIKE @text ESCAPE '\\' OR IFNULL(error, '') LIKE @text ESCAPE '\\' OR IFNULL(purpose, '') LIKE @text ESCAPE '\\' " +
        "OR IFNULL(source, '') LIKE @text ESCAPE '\\') ";

    private static (string Where, DynamicParameters Parameters) Filter(AuditQuery query)
    {
        var parameters = new DynamicParameters();
        parameters.Add("category", query.Category is null ? null : EnumText.ToDb(query.Category.Value));
        parameters.Add("outcome", query.Outcome is null ? null : EnumText.ToDb(query.Outcome.Value));
        parameters.Add("action", string.IsNullOrWhiteSpace(query.Action) ? null : query.Action.Trim());
        parameters.Add("target", string.IsNullOrWhiteSpace(query.Target) ? null : query.Target.Trim());
        parameters.Add("since", query.SinceUtc is null ? null : Timestamp.Format(query.SinceUtc.Value));
        parameters.Add("text", string.IsNullOrWhiteSpace(query.Text) ? null : "%" + EscapeLike(query.Text.Trim()) + "%");
        parameters.Add("beforeId", query.BeforeId);
        parameters.Add("afterId", query.AfterId);
        parameters.Add("limit", query.Limit);

        var where = new StringBuilder(FilterSql);
        if (query.RedactedOnly)
        {
            where.Append("AND redacted_count > 0 ");
        }

        if (!string.IsNullOrEmpty(query.NotActorPrefix))
        {
            where.Append("AND (actor IS NULL OR substr(actor, 1, length(@notActor)) <> @notActor) ");
            parameters.Add("notActor", query.NotActorPrefix);
        }

        if (query.WithoutAgentWork)
        {
            // Only while the task is there to be shown: once it is pruned, or its agent deleted, the calls stand for themselves again.
            where.Append("AND NOT (outcome = 'ok' AND agent_task_id IS NOT NULL AND EXISTS (SELECT 1 FROM agent_tasks w WHERE w.id = audit_entries.agent_task_id)) ");
        }

        if (!string.IsNullOrWhiteSpace(query.WithoutAction))
        {
            where.Append("AND NOT (outcome = 'ok' AND action = @withoutAction) ");
            parameters.Add("withoutAction", query.WithoutAction.Trim());
        }

        var prefixes = (query.ActionPrefixes ?? [])
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(prefix => prefix.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (prefixes.Count > MaxPrefixes)
        {
            throw new ArgumentOutOfRangeException(nameof(query), $"At most {MaxPrefixes} action prefixes.");
        }

        if (prefixes.Count > 0)
        {
            where.Append("AND (");
            for (var i = 0; i < prefixes.Count; i++)
            {
                var name = "prefix" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                where.Append(i == 0 ? string.Empty : " OR ").Append("action LIKE @").Append(name).Append(" ESCAPE '\\'");
                parameters.Add(name, EscapeLike(prefixes[i]) + "%");
            }

            where.Append(") ");
        }

        return (where.ToString(), parameters);
    }

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM audit_entries WHERE ts_utc < @olderThan",
                new { olderThan = Timestamp.Format(olderThan) },
                tx,
                cancellationToken: k)),
            ct);

    public async Task<StoredAuditEntry?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<AuditRow>(new CommandDefinition(
            SelectColumns + "WHERE id = @id",
            new { id },
            cancellationToken: ct));
        return row is null ? null : ToStored(row);
    }

    public async Task<IReadOnlyList<StoredAuditEntry>> ListByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(ids), "At most 500 calls at a time.");
        }

        if (ids.Count == 0)
        {
            return [];
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            SelectColumns + "WHERE id IN @ids",
            new { ids = ids.Distinct().ToArray() },
            cancellationToken: ct));
        return [.. rows.Select(ToStored)];
    }

    public async Task<IReadOnlyList<StoredAuditEntry>> ListByRunsAsync(IReadOnlyCollection<long> runIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        if (runIds.Count > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(runIds), "At most 500 runs at a time.");
        }

        if (runIds.Count == 0)
        {
            return [];
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            SelectColumns + "WHERE run_id IN @ids AND category = 'tool' ORDER BY id",
            new { ids = runIds.Distinct().ToArray() },
            cancellationToken: ct));
        return [.. rows.Select(ToStored)];
    }
    public async Task<StoredToolPayload?> GetPayloadAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
            "SELECT input_text AS Input, input_cut AS InputCut, input_chars AS InputChars, output_cut AS OutputCut, output_chars AS OutputChars, stored_utc AS StoredUtc " +
            "FROM audit_payloads WHERE audit_id = @id",
            new { id },
            cancellationToken: ct));
        return row is null
            ? null
            : new StoredToolPayload(row.Input, row.InputCut != 0, checked((int)row.InputChars), row.OutputCut != 0, checked((int)row.OutputChars), Timestamp.Parse(row.StoredUtc));
    }

    public async Task<IReadOnlyDictionary<long, string>> OperationsOfAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return new Dictionary<long, string>();
        }

        if (ids.Count > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(ids), "At most 500 calls at a time.");
        }

        // A cut input is not valid JSON any more, so it has no action to read.
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<OperationRow>(new CommandDefinition(
            "SELECT audit_id AS Id, json_extract(input_text, '$.action') AS Operation FROM audit_payloads " +
            "WHERE audit_id IN @ids AND input_cut = 0 AND json_valid(input_text) AND json_type(input_text, '$.action') = 'text'",
            new { ids = ids.Distinct().ToArray() },
            cancellationToken: ct));
        return rows
            .Where(row => !string.IsNullOrWhiteSpace(row.Operation))
            .ToDictionary(row => row.Id, row => row.Operation!.Trim().Length > 40 ? row.Operation.Trim()[..40] : row.Operation.Trim());
    }

    private static readonly System.Text.RegularExpressions.Regex ArgumentName = new("^[A-Za-z][A-Za-z0-9_]{0,39}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> ArgumentsOfAsync(IReadOnlyCollection<long> ids, IReadOnlyList<string> names, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(names);
        if (ids.Count > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(ids), "At most 500 calls at a time.");
        }

        if (names.Count > 40 || names.Any(name => !ArgumentName.IsMatch(name)))
        {
            throw new ArgumentException("Argument names are plain identifiers, at most 40 of them.", nameof(names));
        }

        var result = new Dictionary<long, IReadOnlyDictionary<string, string>>();
        if (ids.Count == 0 || names.Count == 0)
        {
            return result;
        }

        // One column per name; the JSON paths are parameters, and only text, numbers and arrays are read, cut to 200 characters.
        var parameters = new DynamicParameters();
        parameters.Add("ids", ids.Distinct().ToArray());
        var columns = new List<string>(names.Count);
        for (var i = 0; i < names.Count; i++)
        {
            var path = "p" + i.ToString(CultureInfo.InvariantCulture);
            parameters.Add(path, "$." + names[i]);
            columns.Add($"CASE WHEN json_type(input_text, @{path}) IN ('text', 'integer', 'real', 'array') THEN substr(CAST(json_extract(input_text, @{path}) AS TEXT), 1, 200) END AS a{i.ToString(CultureInfo.InvariantCulture)}");
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(
            "SELECT audit_id AS Id, " + string.Join(", ", columns) + " FROM audit_payloads WHERE audit_id IN @ids AND input_cut = 0 AND json_valid(input_text)",
            parameters,
            cancellationToken: ct));
        foreach (IDictionary<string, object?> row in rows)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < names.Count; i++)
            {
                if (row["a" + i.ToString(CultureInfo.InvariantCulture)] is { } value && Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text)
                {
                    values[names[i]] = text;
                }
            }

            if (values.Count > 0)
            {
                result[Convert.ToInt64(row["Id"], CultureInfo.InvariantCulture)] = values;
            }
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<long, string>> OutputHeadsOfAsync(IReadOnlyCollection<long> ids, int chars, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfLessThan(chars, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(chars, 4000);
        if (ids.Count > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(ids), "At most 500 calls at a time.");
        }

        if (ids.Count == 0)
        {
            return new Dictionary<long, string>();
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<OperationRow>(new CommandDefinition(
            "SELECT audit_id AS Id, substr(output_text, 1, @chars) AS Operation FROM audit_payloads WHERE audit_id IN @ids AND output_text IS NOT NULL AND output_text <> ''",
            new { ids = ids.Distinct().ToArray(), chars },
            cancellationToken: ct));
        return rows.Where(row => !string.IsNullOrWhiteSpace(row.Operation)).ToDictionary(row => row.Id, row => row.Operation!);
    }
    public async Task<string?> GetPayloadOutputAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT output_text FROM audit_payloads WHERE audit_id = @id",
            new { id },
            cancellationToken: ct));
    }

    public Task<int> PrunePayloadsAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM audit_payloads WHERE stored_utc < @olderThan",
                new { olderThan = Timestamp.Format(olderThan) },
                tx,
                cancellationToken: k)),
            ct);

    public Task<int> ClearPayloadsAsync(CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM audit_payloads", transaction: tx, cancellationToken: k)),
            ct);

    public async Task<ToolPayloadStats> PayloadStatsAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<PayloadStatsRow>(new CommandDefinition(
            "SELECT COUNT(*) AS Calls, IFNULL(SUM(LENGTH(input_text) + LENGTH(output_text)), 0) AS Chars FROM audit_payloads",
            cancellationToken: ct));
        return new ToolPayloadStats(checked((int)row.Calls), row.Chars);
    }

    private static Task InsertAsync(SqliteConnection connection, SqliteTransaction tx, AuditEntry entry, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(
            InsertSql,
            new
            {
                ts = Timestamp.Format(entry.TimestampUtc),
                category = EnumText.ToDb(entry.Category),
                actor = entry.Actor,
                action = entry.Action,
                target = entry.Target,
                args = entry.ArgsRedacted,
                durationMs = entry.DurationMs,
                resultBytes = entry.ResultBytes,
                resultTokens = entry.ResultTokens,
                outcome = EnumText.ToDb(entry.Outcome),
                error = entry.Error,
                purpose = entry.Purpose,
                redactedCount = entry.RedactedCount,
                redactedKinds = entry.RedactedKinds,
                source = entry.Source,
                runId = entry.RunId,
                agentTaskId = entry.AgentTaskId
            },
            tx,
            cancellationToken: ct));

    private static StoredAuditEntry ToStored(AuditRow row) =>
        new(
            row.Id,
            new AuditEntry(
                Timestamp.Parse(row.TsUtc),
                EnumText.FromDb<AuditCategory>(row.Category),
                row.Actor,
                row.Action,
                row.Target,
                row.ArgsRedacted,
                row.DurationMs is null ? null : checked((int)row.DurationMs.Value),
                row.ResultBytes is null ? null : checked((int)row.ResultBytes.Value),
                EnumText.FromDb<AuditOutcome>(row.Outcome),
                row.Error,
                row.ResultTokens is null ? null : checked((int)row.ResultTokens.Value),
                row.Purpose,
                row.RedactedCount is null ? null : checked((int)row.RedactedCount.Value),
                row.RedactedKinds,
                row.Source,
                row.RunId,
                row.AgentTaskId));

    private sealed class AuditRow
    {
        public long Id { get; set; }

        public string TsUtc { get; set; } = string.Empty;

        public string Category { get; set; } = string.Empty;

        public string? Actor { get; set; }

        public string Action { get; set; } = string.Empty;

        public string? Target { get; set; }

        public string? ArgsRedacted { get; set; }

        public long? DurationMs { get; set; }

        public long? ResultBytes { get; set; }

        public string Outcome { get; set; } = string.Empty;

        public string? Error { get; set; }

        public long? ResultTokens { get; set; }

        public string? Purpose { get; set; }

        public long? RedactedCount { get; set; }

        public string? RedactedKinds { get; set; }

        public string? Source { get; set; }

        public long? RunId { get; set; }

        public long? AgentTaskId { get; set; }
    }

    private class UsageRow
    {
        public long Calls { get; set; }

        public long Tokens { get; set; }
    }

    private sealed class UsageByToolRow : UsageRow
    {
        public string Tool { get; set; } = string.Empty;
    }

    private sealed class SlotRow : UsageRow
    {
        public string Slot { get; set; } = string.Empty;
    }

    private sealed class TargetRow : UsageRow
    {
        public string Target { get; set; } = string.Empty;

        public long Refused { get; set; }

        public long Hidden { get; set; }

        public string LastUtc { get; set; } = string.Empty;
    }

    private sealed class DecisionRow
    {
        public long Approved { get; set; }

        public long Denied { get; set; }
    }

    private sealed class SourceRow
    {
        public string Source { get; set; } = string.Empty;

        public string Target { get; set; } = string.Empty;

        public long Calls { get; set; }

        public string LastUtc { get; set; } = string.Empty;
    }

    private sealed class RedactionGroupRow
    {
        public string Kinds { get; set; } = string.Empty;

        public string Tool { get; set; } = string.Empty;

        public string? Target { get; set; }

        public string? Source { get; set; }

        public long Calls { get; set; }

        public string LastUtc { get; set; } = string.Empty;
    }

    private sealed class PayloadRow
    {
        public string Input { get; set; } = string.Empty;

        public long InputCut { get; set; }

        public long InputChars { get; set; }

        public long OutputCut { get; set; }

        public long OutputChars { get; set; }

        public string StoredUtc { get; set; } = string.Empty;
    }

    private sealed class PayloadStatsRow
    {
        public long Calls { get; set; }

        public long Chars { get; set; }
    }

    private sealed class OperationRow
    {
        public long Id { get; set; }

        public string? Operation { get; set; }
    }
}

