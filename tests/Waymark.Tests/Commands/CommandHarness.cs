using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Commands;
using Waymark.Core.Events;
using Waymark.Core.LiveFeed;
using Waymark.Core.Settings;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Data.Stores;
using Waymark.Modules.Commands;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Policy;
using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Support;

namespace Waymark.Tests.Commands;

/// <summary>
/// A real command coordinator over a real (throw-away) database, with one workspace. Runs are in-process recipe steps, so a test decides
/// exactly when a run holds the single run slot and when it lets go, and can tell whether a step ever ran.
/// </summary>
internal sealed class CommandHarness : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly TempDirectory _folder;
    private readonly CancellationToken _ct;

    private CommandHarness(TestDatabase db, TempDirectory folder, Workspace workspace, bool keepRawOutput, CancellationToken ct)
    {
        Db = db;
        _folder = folder;
        _ct = ct;
        Workspace = workspace;
        Policies = new CommandPolicyStore(db.Connections, db.Writes);
        ToolSwitches = new ToolSettingsStore(db.Connections, db.Writes);
        Config = new ConfigStore(db.Connections, db.Writes, TimeProvider.System);
        Workspaces = new WorkspaceStore(db.Connections, db.Writes);
        Runs = new CommandRunStore(db.Connections, db.Writes);
        Events = new EventBus(NullLogger<EventBus>.Instance);
        Admission = new RunAdmission(Policies, ToolSwitches, new ToolRegistry([typeof(CommandsModule).Assembly]), Config, Workspaces);
        var runner = new ProcessRunner();
        var executables = new ExecutableLocator();
        var options = new CommandsOptions(Path.Combine(folder.Root, "runs"), TimeSpan.FromMinutes(2), MaxParallelRuns: 1, RetentionDays: 30) { KeepRawOutput = keepRawOutput };
        Coordinator = new CommandCoordinator(
            Runs,
            new TerminalStore(db.Connections, db.Writes),
            new CommandPolicy(Policies),
            Admission,
            Events,
            Audit,
            TimeProvider.System,
            runner,
            new ProcessTree(runner, executables),
            new ListeningPorts(runner, executables),
            executables,
            options,
            Activity,
            NullLogger<CommandCoordinator>.Instance);
    }

    public TestDatabase Db { get; }

    public Workspace Workspace { get; }

    public CommandPolicyStore Policies { get; }

    public ToolSettingsStore ToolSwitches { get; }

    public ConfigStore Config { get; }

    public WorkspaceStore Workspaces { get; }

    public CommandRunStore Runs { get; }

    public FakeAuditStore Audit { get; } = new();

    public LiveActivity Activity { get; } = new(TimeProvider.System);
    public EventBus Events { get; }

    public RunAdmission Admission { get; }

    public CommandCoordinator Coordinator { get; }

    public static async Task<CommandHarness> CreateAsync(CancellationToken ct, bool keepRawOutput = false)
    {
        var db = await TestDatabase.CreateAsync(ct);
        var folder = new TempDirectory();
        var workspace = await new WorkspaceStore(db.Connections, db.Writes).AddAsync("app", folder.Root, DateTimeOffset.UtcNow, ct)
            ?? throw new InvalidOperationException("The test workspace could not be added.");
        return new CommandHarness(db, folder, workspace, keepRawOutput, ct);
    }

    /// <summary>A request as a tool makes it: an in-process step for the operation, asked for through <paramref name="tool"/>.</summary>
    public CommandSubmission Submission(string operation, InProcessAction step, string tool = CommandToolNames.Project, string? commandLine = null) =>
        new(
            Workspace,
            Workspace.Name,
            CommandCatalog.Get(operation),
            CommandTier.Recipe,
            commandLine ?? operation,
            Workspace.Path,
            "test",
            "claude",
            TimeSpan.FromMinutes(1),
            new CommandPlan(operation, "step", [], TimeSpan.FromMinutes(1), step, commandLine ?? operation, null, Workspace.Path),
            null,
            null,
            [],
            ToolName: tool);

    public async Task<long> SubmitAsync(string operation, InProcessAction step, string tool = CommandToolNames.Project)
    {
        var result = await Coordinator.SubmitAsync(Submission(operation, step, tool), _ct);
        Assert.False(result.IsRefused, result.RefusalReason);
        return result.Run.Id;
    }

    public Task SetGateAsync(string operation, CommandGate gate) =>
        Policies.SetGateAsync(CommandCatalog.AllWorkspaces, operation, gate, DateTimeOffset.UtcNow, _ct);

    public Task SetPausedAsync(bool paused) =>
        Config.SetAsync(SettingScope.Global, SettingKeys.Paused, paused ? "true" : "false", "owner", _ct);

    /// <summary>Polls the stored run until <paramref name="until"/> holds; fails with the last state seen.</summary>
    public async Task<CommandRun> WaitForAsync(long runId, Func<CommandRun, bool> until)
    {
        var deadline = DateTimeOffset.UtcNow + Patience;
        CommandRun? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            last = await Runs.GetAsync(runId, _ct);
            if (last is not null && until(last))
            {
                return last;
            }

            await Task.Delay(20, _ct);
        }

        throw new TimeoutException($"Run {runId} did not reach the expected state; last seen: {last?.Status} ({last?.Note}).");
    }

    /// <summary>Waits for the run to end and returns its stored state.</summary>
    public Task<CommandRun> WaitEndedAsync(long runId) => WaitForAsync(runId, run => !run.Status.IsActive());

    public async ValueTask DisposeAsync()
    {
        // Nothing may still write when the database goes: stop whatever a failed test left running.
        foreach (var run in await Runs.ListActiveAsync(CancellationToken.None))
        {
            await Coordinator.StopAsync(run.Id, CancellationToken.None);
        }

        await Coordinator.WaitEndedAsync((await Runs.ListActiveAsync(CancellationToken.None)).Select(r => r.Id), TimeSpan.FromSeconds(5));
        await Db.DisposeAsync();
        _folder.Dispose();
    }
}

/// <summary>An in-process step that holds the run slot until the test releases it.</summary>
internal sealed class BlockingStep
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public InProcessAction Action => async (_, stop) =>
    {
        Started.TrySetResult();
        await Release.Task.WaitAsync(stop);
        return 0;
    };
}

/// <summary>An in-process step that only counts how often it ran.</summary>
internal sealed class CountingStep
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public InProcessAction Action => (_, _) =>
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(0);
    };
}
