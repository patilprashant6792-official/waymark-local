using System.Text.Json;
using Dapper;
using Waymark.Core.Commands;
using Waymark.Data.Sqlite;
using Waymark.Core.Security;

namespace Waymark.Data.Stores;

public sealed class CommandRunStore(ISqliteConnectionFactory connections, IWriteQueue writes) : ICommandRunStore
{
    private const int MaxLimit = 500;
    private const string Columns =
        "id, workspace_id, workspace_name, tier, operation, shell, command_line, original_command, working_dir, purpose, status, exit_code, " +
        "requested_utc, decided_utc, started_utc, ended_utc, actor, decided_by, ask_reason, note, risks, output_bytes, output_path, terminal_id, stopped_by";
    private const string ActiveStatuses = "'waitingapproval', 'queued', 'running'";

    public Task<CommandRun> CreateAsync(NewCommandRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        return writes.ExecuteAsync<CommandRun>(async (connection, tx, k) =>
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO command_runs (workspace_id, workspace_name, tier, operation, shell, command_line, working_dir, purpose, status, requested_utc, actor, ask_reason, risks, terminal_id) " +
                "VALUES (@workspaceId, @workspaceName, @tier, @operation, @shell, @commandLine, @workingDir, @purpose, @status, @requested, @actor, @askReason, @risks, @terminalId)",
                new
                {
                    workspaceId = run.WorkspaceId,
                    workspaceName = run.WorkspaceName,
                    tier = EnumText.ToDb(run.Tier),
                    operation = run.Operation,
                    shell = run.Shell,
                    commandLine = run.CommandLine,
                    workingDir = run.WorkingDirectory,
                    purpose = run.Purpose,
                    status = EnumText.ToDb(run.Status),
                    requested = Timestamp.Format(run.RequestedUtc),
                    actor = run.Actor,
                    askReason = run.AskReason,
                    risks = JsonSerializer.Serialize(run.Risks),
                    terminalId = run.TerminalId,
                },
                tx,
                cancellationToken: k));
            var row = await connection.QuerySingleAsync<RunRow>(new CommandDefinition(
                "SELECT " + Columns + " FROM command_runs WHERE id = last_insert_rowid()",
                transaction: tx,
                cancellationToken: k));
            return ToRun(row);
        }, ct);
    }

    public async Task<CommandRun?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<RunRow>(new CommandDefinition(
            "SELECT " + Columns + " FROM command_runs WHERE id = @id",
            new { id },
            cancellationToken: ct));
        return row is null ? null : ToRun(row);
    }

    public async Task<IReadOnlyList<CommandRun>> ListAsync(CommandRunQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
            "SELECT " + Columns + " FROM command_runs " +
            "WHERE ((@systemOnly = 1 AND workspace_id IS NULL) OR (@systemOnly = 0 AND (@workspaceId IS NULL OR workspace_id = @workspaceId))) " +
            "AND (@status IS NULL OR status = @status) AND (@beforeId IS NULL OR id < @beforeId) " +
            "AND (@inTerminal IS NULL OR (@inTerminal = 1 AND terminal_id IS NOT NULL) OR (@inTerminal = 0 AND terminal_id IS NULL)) " +
            "ORDER BY id DESC LIMIT @limit",
            new
            {
                systemOnly = query.SystemOnly ? 1 : 0,
                workspaceId = query.WorkspaceId,
                status = query.Status is { } status ? EnumText.ToDb(status) : null,
                beforeId = query.BeforeId,
                inTerminal = query.InTerminal is { } inTerminal ? (inTerminal ? 1 : 0) : (int?)null,
                limit = Math.Clamp(query.Limit, 1, MaxLimit),
            },
            cancellationToken: ct));
        return rows.Select(ToRun).ToList();
    }

    public async Task<IReadOnlyList<CommandRun>> ListActiveAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
            "SELECT " + Columns + " FROM command_runs WHERE status IN (" + ActiveStatuses + ") ORDER BY id",
            cancellationToken: ct));
        return rows.Select(ToRun).ToList();
    }

    public async Task<IReadOnlyList<CommandRun>> ListByTerminalAsync(long terminalId, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
            "SELECT " + Columns + " FROM command_runs WHERE terminal_id = @terminalId ORDER BY id DESC LIMIT @limit",
            new { terminalId, limit = Math.Clamp(limit, 1, MaxLimit) },
            cancellationToken: ct));
        return rows.Select(ToRun).ToList();
    }

    public Task<bool> UpdateAsync(long id, CommandRunUpdate update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        return writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE command_runs SET " +
                "status = COALESCE(@status, status), exit_code = COALESCE(@exitCode, exit_code), " +
                "decided_utc = COALESCE(@decided, decided_utc), decided_by = COALESCE(@decidedBy, decided_by), " +
                "started_utc = COALESCE(@started, started_utc), ended_utc = COALESCE(@ended, ended_utc), " +
                "command_line = COALESCE(@commandLine, command_line), original_command = COALESCE(@original, original_command), " +
                "note = COALESCE(@note, note), output_bytes = COALESCE(@outputBytes, output_bytes), output_path = COALESCE(@outputPath, output_path), " +
                "stopped_by = COALESCE(@stoppedBy, stopped_by), ask_reason = COALESCE(@askReason, ask_reason) " +
                "WHERE id = @id",
                new
                {
                    id,
                    status = update.Status is { } status ? EnumText.ToDb(status) : null,
                    exitCode = update.ExitCode,
                    decided = Timestamp.FormatNullable(update.DecidedUtc),
                    decidedBy = update.DecidedBy,
                    started = Timestamp.FormatNullable(update.StartedUtc),
                    ended = Timestamp.FormatNullable(update.EndedUtc),
                    commandLine = update.CommandLine,
                    original = update.OriginalCommand,
                    note = update.Note,
                    outputBytes = update.OutputBytes,
                    outputPath = update.OutputPath,
                    stoppedBy = update.StoppedBy,
                    askReason = update.AskReason,
                },
                tx,
                cancellationToken: k)) > 0,
            ct);
    }

    // Runs of a terminal are closed by the terminal sweep at start-up, which ends their program first and words the note for a terminal.
    public Task<int> FailInterruptedAsync(DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE command_runs SET status = 'failed', ended_utc = @now, note = 'Waymark stopped before this run finished.' " +
                "WHERE status IN (" + ActiveStatuses + ") AND terminal_id IS NULL",
                new { now = Timestamp.Format(now) },
                tx,
                cancellationToken: k)),
            ct);

    public Task<int> EndInterruptedTerminalRunsAsync(DateTimeOffset now, string runsDirectory, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runsDirectory);
        var prefix = Path.Combine(Path.GetFullPath(runsDirectory), "run-");
        return writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE command_runs SET status = 'cancelled', ended_utc = @now, stopped_by = COALESCE(stopped_by, 'waymark'), " +
                "output_path = COALESCE(output_path, @prefix || id || '.log'), " +
                "note = 'Ended: Waymark stopped while it ran.' WHERE status IN (" + ActiveStatuses + ") AND terminal_id IS NOT NULL",
                new { now = Timestamp.Format(now), prefix },
                tx,
                cancellationToken: k)),
            ct);
    }

    public Task<int> HideSecretsInFinishedAsync(CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            var rows = await connection.QueryAsync<CommandTextRow>(new CommandDefinition(
                "SELECT id, command_line, original_command FROM command_runs WHERE status NOT IN (" + ActiveStatuses + ")",
                transaction: tx,
                cancellationToken: k));
            return await HideAsync(connection, tx, rows, k);
        }, ct);

    // Writes back only the rows whose text changed; an already-cleaned row is unchanged by a second pass (markers are not matched again).
    private static async Task<int> HideAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction tx, IEnumerable<CommandTextRow> rows, CancellationToken k)
    {
        var changed = 0;
        foreach (var row in rows)
        {
            var line = SensitiveDataScanner.Redact(row.CommandLine).Text;
            var original = row.OriginalCommand is null ? null : SensitiveDataScanner.Redact(row.OriginalCommand).Text;
            if (string.Equals(line, row.CommandLine, StringComparison.Ordinal) && string.Equals(original, row.OriginalCommand, StringComparison.Ordinal))
            {
                continue;
            }

            changed += await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE command_runs SET command_line = @line, original_command = @original WHERE id = @id",
                new { id = row.Id, line, original },
                tx,
                cancellationToken: k));
        }

        return changed;
    }

    public async Task<IReadOnlyList<string>> ListEndedTerminalLogsAsync(DateTimeOffset? endedSince, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var paths = await connection.QueryAsync<string?>(new CommandDefinition(
            "SELECT output_path FROM command_runs WHERE terminal_id IS NOT NULL AND status NOT IN (" + ActiveStatuses + ") " +
            "AND output_path IS NOT NULL AND ended_utc IS NOT NULL AND (@since IS NULL OR ended_utc >= @since) ORDER BY id",
            new { since = endedSince is { } value ? Timestamp.Format(value) : null },
            cancellationToken: ct));
        return paths.Where(path => !string.IsNullOrEmpty(path)).Select(path => path!).ToList();
    }

    public async Task<bool> EmptyJournalAsync(CancellationToken ct)
    {
        // Outside the write queue: a checkpoint cannot run inside a transaction. It waits (busy_timeout) for writers and readers, and reports busy
        // instead of failing when they do not finish in time; the next pass tries again.
        await using var connection = await connections.OpenAsync(ct);
        var result = await connection.QuerySingleAsync<CheckpointRow>(new CommandDefinition("PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken: ct));
        return result.Busy == 0;
    }

    private sealed class CheckpointRow
    {
        public long Busy { get; init; }

        public long Log { get; init; }

        public long Checkpointed { get; init; }
    }

    public Task<IReadOnlyList<string>> DeleteEndedBeforeAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        writes.ExecuteAsync<IReadOnlyList<string>>(async (connection, tx, k) =>
        {
            var cut = Timestamp.Format(cutoff);
            var paths = (await connection.QueryAsync<string?>(new CommandDefinition(
                "SELECT output_path FROM command_runs WHERE ended_utc IS NOT NULL AND ended_utc < @cut AND output_path IS NOT NULL",
                new { cut },
                tx,
                cancellationToken: k))).Where(path => !string.IsNullOrEmpty(path)).Select(path => path!).ToList();
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM command_runs WHERE ended_utc IS NOT NULL AND ended_utc < @cut",
                new { cut },
                tx,
                cancellationToken: k));
            return paths;
        }, ct);

    public Task<CommandRun?> DeleteFinishedAsync(long id, CancellationToken ct) =>
        writes.ExecuteAsync<CommandRun?>(async (connection, tx, k) =>
        {
            var row = await connection.QuerySingleOrDefaultAsync<RunRow>(new CommandDefinition(
                "SELECT " + Columns + " FROM command_runs WHERE id = @id AND terminal_id IS NULL AND status NOT IN (" + ActiveStatuses + ")",
                new { id },
                tx,
                cancellationToken: k));
            if (row is null)
            {
                return null;
            }

            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM command_runs WHERE id = @id", new { id }, tx, cancellationToken: k));
            return ToRun(row);
        }, ct);

    public Task<IReadOnlyList<CommandRun>> DeleteFinishedInAsync(long? workspaceId, CancellationToken ct) =>
        writes.ExecuteAsync<IReadOnlyList<CommandRun>>(async (connection, tx, k) =>
        {
            // One place at a time: a workspace, or the computer itself (no workspace). Waiting, queued and running runs and every terminal's runs stay.
            const string Where = "terminal_id IS NULL AND status NOT IN (" + ActiveStatuses + ") AND " +
                "((@workspaceId IS NULL AND workspace_id IS NULL) OR workspace_id = @workspaceId)";
            var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
                "SELECT " + Columns + " FROM command_runs WHERE " + Where,
                new { workspaceId },
                tx,
                cancellationToken: k));
            var runs = rows.Select(ToRun).ToList();
            if (runs.Count > 0)
            {
                await connection.ExecuteAsync(new CommandDefinition("DELETE FROM command_runs WHERE " + Where, new { workspaceId }, tx, cancellationToken: k));
            }

            return runs;
        }, ct);

    private static CommandRun ToRun(RunRow row) =>
        new(
            row.Id,
            row.WorkspaceId,
            row.WorkspaceName,
            EnumText.FromDb<CommandTier>(row.Tier),
            row.Operation,
            row.Shell,
            row.CommandLine,
            row.OriginalCommand,
            row.WorkingDir,
            row.Purpose,
            EnumText.FromDb<CommandRunStatus>(row.Status),
            row.ExitCode is { } code ? (int)code : null,
            Timestamp.Parse(row.RequestedUtc),
            Timestamp.ParseNullable(row.DecidedUtc),
            Timestamp.ParseNullable(row.StartedUtc),
            Timestamp.ParseNullable(row.EndedUtc),
            row.Actor,
            row.DecidedBy,
            row.AskReason,
            row.Note,
            ParseRisks(row.Risks),
            row.OutputBytes,
            row.OutputPath,
            row.TerminalId,
            row.StoppedBy);

    private static IReadOnlyList<string> ParseRisks(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class RunRow
    {
        public long Id { get; set; }

        public long? WorkspaceId { get; set; }

        public string WorkspaceName { get; set; } = string.Empty;

        public string Tier { get; set; } = string.Empty;

        public string Operation { get; set; } = string.Empty;

        public string? Shell { get; set; }

        public string CommandLine { get; set; } = string.Empty;

        public string? OriginalCommand { get; set; }

        public string WorkingDir { get; set; } = string.Empty;

        public string Purpose { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public long? ExitCode { get; set; }

        public string RequestedUtc { get; set; } = string.Empty;

        public string? DecidedUtc { get; set; }

        public string? StartedUtc { get; set; }

        public string? EndedUtc { get; set; }

        public string Actor { get; set; } = string.Empty;

        public string? DecidedBy { get; set; }

        public string? AskReason { get; set; }

        public string? Note { get; set; }

        public string Risks { get; set; } = "[]";

        public long OutputBytes { get; set; }

        public string? OutputPath { get; set; }

        public long? TerminalId { get; set; }

        public string? StoppedBy { get; set; }
    }

    private sealed class CommandTextRow
    {
        public long Id { get; set; }

        public string CommandLine { get; set; } = string.Empty;

        public string? OriginalCommand { get; set; }
    }
}
