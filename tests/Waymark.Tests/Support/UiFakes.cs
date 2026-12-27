using Waymark.Core.Commands;
using Waymark.Core.Workspaces;

namespace Waymark.Tests.Support;

/// <summary>Command runs kept in a list: the waiting ones are those with WaitingApproval. Deciding, stopping and deleting are not needed here.</summary>
internal sealed class FakeCommandRuns : ICommandRuns
{
    public List<CommandRun> Runs { get; } = [];

    /// <summary>How many single runs were read with GetAsync.</summary>
    public int Gets { get; private set; }

    public Task<IReadOnlyList<CommandRun>> ListAsync(CommandRunQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CommandRun>>(Runs.OrderByDescending(r => r.Id).Take(query.Limit).ToList());

    public Task<IReadOnlyList<CommandRun>> ListPendingAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CommandRun>>(Runs.Where(r => r.Status == CommandRunStatus.WaitingApproval).OrderBy(r => r.Id).ToList());

    public Task<IReadOnlyList<CommandRun>> ListActiveAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CommandRun>>(Runs.Where(r => r.Status.IsActive()).OrderBy(r => r.Id).ToList());
    public Task<CommandRun?> GetAsync(long id, CancellationToken ct)
    {
        Gets++;
        return Task.FromResult(Runs.FirstOrDefault(r => r.Id == id));
    }

    public Task<RunOutputSnapshot?> GetOutputAsync(long runId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> DecideAsync(long runId, bool approve, string? reason, string? editedScript, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> StopAsync(long runId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> DeleteAsync(long runId, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> ClearHistoryAsync(long? workspaceId, CancellationToken ct) => throw new NotSupportedException();

    public static CommandRun Run(long id, CommandRunStatus status, DateTimeOffset requested, string? decidedBy = null, string workspace = "ws", long? terminalId = null, int? exitCode = null) =>
        new(id, 1, workspace, CommandTier.Recipe, "dotnet.test", null, "dotnet test", null, "/ws", "Check the tests", status, exitCode, requested, null, null, null,
            "claude", decidedBy, null, null, [], 0, null, terminalId);
}

/// <summary>Terminal events handed in by the test.</summary>
internal sealed class FakeNoticeFeed : ITerminalNoticeFeed
{
    public List<TerminalNotice> Notices { get; } = [];

    public DateTimeOffset? AskedSince { get; private set; }

    public IReadOnlyList<TerminalNotice> Recent(DateTimeOffset sinceUtc, int limit)
    {
        AskedSince = sinceUtc;
        return Notices.Where(n => n.AtUtc >= sinceUtc).OrderByDescending(n => n.Seq).Take(limit).ToList();
    }
}

/// <summary>A fixed list of workspaces; nothing can be added or changed.</summary>
internal sealed class FakeWorkspaceService(params Workspace[] workspaces) : IWorkspaceService
{
    public Task<WorkspaceValidation> ValidateAsync(string? path, CancellationToken ct) => throw new NotSupportedException();

    public Task<WorkspaceAddResult> AddAsync(string? name, string? path, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<Workspace>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Workspace>>(workspaces);

    public Task<bool> SetEnabledAsync(long id, bool enabled, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> SetWaymarkAgentsAsync(long id, bool allowed, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
}
