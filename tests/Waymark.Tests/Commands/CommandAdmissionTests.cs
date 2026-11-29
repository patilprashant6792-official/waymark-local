using Waymark.Core.Commands;
using Waymark.Core.Events;
using Waymark.Core.Tools;
using Waymark.Modules.Commands;
using Waymark.Modules.Commands.Policy;

namespace Waymark.Tests.Commands;

/// <summary>
/// A run is checked again right before it starts and when the owner approves it: whatever the owner switched off, paused or changed to Ask
/// while the run waited for approval or for its turn applies before anything runs. Programs that already run are not touched.
/// </summary>
public sealed class CommandAdmissionTests
{
    // dotnet.info: Auto by default, changes nothing, so it needs only the run slot. dotnet.test: Ask by default.
    private const string AutoOperation = "dotnet.info";
    private const string AskOperation = "dotnet.test";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    // ---- the check right before start (no event: proves the last check alone is enough) ----

    [Fact]
    public async Task AQueuedRunSwitchedOffWhileItWaitedForItsTurnNeverStarts()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        var first = await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);

        await h.SetGateAsync(AutoOperation, CommandGate.Off);
        blocker.Release.SetResult();

        var ended = await h.WaitEndedAsync(queued);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("switched off", ended.Note);
        Assert.Contains("Nothing ran", ended.Note);
        Assert.Equal(0, probe.Calls);
        Assert.Equal(CommandRunStatus.Succeeded, (await h.WaitEndedAsync(first)).Status);
    }

    [Fact]
    public async Task AQueuedRunWhoseToolWasSwitchedOffNeverStarts()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action, CommandToolNames.Project);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);

        await h.ToolSwitches.SetAsync(CommandToolNames.Project, false, "owner", DateTimeOffset.UtcNow, _ct);
        blocker.Release.SetResult();

        var ended = await h.WaitEndedAsync(queued);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("'cmd_project' was switched off", ended.Note);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task AQueuedRunDoesNotStartWhileWaymarkIsPaused()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);

        await h.SetPausedAsync(true);
        blocker.Release.SetResult();

        var ended = await h.WaitEndedAsync(queued);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("paused", ended.Note);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task AQueuedRunInAWorkspaceSwitchedOffNeverStarts()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);

        await h.Workspaces.SetEnabledAsync(h.Workspace.Id, false, _ct);
        blocker.Release.SetResult();

        var ended = await h.WaitEndedAsync(queued);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("workspace 'app' was switched off", ended.Note);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task AnAutoRunWhoseGateBecameAskGoesBackToTheOwnerAndRunsOnlyAfterApproval()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);

        await h.SetGateAsync(AutoOperation, CommandGate.Ask);
        await h.Events.PublishAsync(new CommandPolicyChanged(CommandCatalog.AllWorkspaces));
        Assert.Equal(CommandRunStatus.Queued, (await h.Runs.GetAsync(queued, _ct))!.Status);
        blocker.Release.SetResult();

        var waiting = await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.WaitingApproval);
        Assert.Contains("is Ask now", waiting.AskReason);
        Assert.Equal(0, probe.Calls);
        Assert.Contains(waiting.Id, (await h.Coordinator.ListPendingAsync(_ct)).Select(r => r.Id));

        Assert.True(await h.Coordinator.DecideAsync(queued, true, null, null, _ct));

        Assert.Equal(CommandRunStatus.Succeeded, (await h.WaitEndedAsync(queued)).Status);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task AnAutoRunSentBackToTheOwnerCanStillBeDenied()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);
        await h.SetGateAsync(AutoOperation, CommandGate.Ask);
        blocker.Release.SetResult();
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.WaitingApproval);

        Assert.True(await h.Coordinator.DecideAsync(queued, false, "not now", null, _ct));

        var ended = await h.WaitEndedAsync(queued);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Equal(0, probe.Calls);
    }

    // ---- approval ----

    [Fact]
    public async Task ApprovingARunWhoseOperationWasSwitchedOffDeniesItInstead()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);
        await h.SetGateAsync(AskOperation, CommandGate.Off);

        Assert.True(await h.Coordinator.DecideAsync(waiting, true, null, null, _ct));

        var ended = await h.WaitEndedAsync(waiting);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("switched off", ended.Note);
        Assert.Equal(0, probe.Calls);
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "command.deny");
        Assert.DoesNotContain(h.Audit.Entries, entry => entry.Action == "command.approve");
    }

    [Fact]
    public async Task ApprovingARunWhileWaymarkIsPausedDeniesItInstead()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);
        await h.SetPausedAsync(true);

        Assert.True(await h.Coordinator.DecideAsync(waiting, true, null, null, _ct));

        var ended = await h.WaitEndedAsync(waiting);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("paused", ended.Note);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task AnApprovedRunWhoseGateIsAskRunsWithoutAskingTwice()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);

        Assert.True(await h.Coordinator.DecideAsync(waiting, true, null, null, _ct));

        Assert.Equal(CommandRunStatus.Succeeded, (await h.WaitEndedAsync(waiting)).Status);
        Assert.Equal(1, probe.Calls);
    }

    // ---- settings changed while runs wait (the events end them at once) ----

    [Fact]
    public async Task SwitchingAnOperationOffEndsItsQueuedRunAtOnceAndLeavesTheRunningOneAlone()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var blocker = new BlockingStep();
        var probe = new CountingStep();
        var running = await h.SubmitAsync(AutoOperation, blocker.Action);
        await blocker.Started.Task.WaitAsync(_ct);
        var queued = await h.SubmitAsync(AutoOperation, probe.Action);
        await h.WaitForAsync(queued, run => run.Status == CommandRunStatus.Queued);

        await h.SetGateAsync(AutoOperation, CommandGate.Off);
        await h.Events.PublishAsync(new CommandPolicyChanged(CommandCatalog.AllWorkspaces));

        // Ended while the first run still holds the only run slot: the event did it, not the check at its turn.
        var ended = await h.WaitEndedAsync(queued);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("switched off", ended.Note);
        Assert.Equal(CommandRunStatus.Running, (await h.Runs.GetAsync(running, _ct))!.Status);

        blocker.Release.SetResult();
        Assert.Equal(CommandRunStatus.Succeeded, (await h.WaitEndedAsync(running)).Status);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task PausingEndsTheRunsThatWaitForApproval()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);

        await h.SetPausedAsync(true);
        await h.Events.PublishAsync(new ToolAccessChanged("Waymark was paused"));

        var ended = await h.WaitEndedAsync(waiting);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("paused", ended.Note);
        Assert.Empty(await h.Coordinator.ListPendingAsync(_ct));
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task TheReadOnlyProfileEndsWaitingRunsOfTheCommandTools()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action, CommandToolNames.Project);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);

        // The Read-only profile switches off every tool that changes files or runs commands.
        await h.ToolSwitches.SetManyAsync([CommandToolNames.Project, CommandToolNames.Git, CommandToolNames.Proc, CommandToolNames.Shell, CommandToolNames.Terminal], false, "owner", DateTimeOffset.UtcNow, _ct);
        await h.Events.PublishAsync(new ToolAccessChanged("tool switches changed"));

        var ended = await h.WaitEndedAsync(waiting);
        Assert.Equal(CommandRunStatus.Denied, ended.Status);
        Assert.Contains("'cmd_project' was switched off", ended.Note);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task SwitchingAWorkspaceOffEndsItsWaitingRuns()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);

        await h.Workspaces.SetEnabledAsync(h.Workspace.Id, false, _ct);
        await h.Events.PublishAsync(new WorkspaceChanged(h.Workspace.Id, h.Workspace.Name, Waymark.Core.Workspaces.WorkspaceChangeKind.Disabled));

        Assert.Equal(CommandRunStatus.Denied, (await h.WaitEndedAsync(waiting)).Status);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task ASettingChangeThatStillAllowsTheRunLeavesItWaiting()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var probe = new CountingStep();
        var waiting = await h.SubmitAsync(AskOperation, probe.Action);
        await h.WaitForAsync(waiting, run => run.Status == CommandRunStatus.WaitingApproval);

        await h.ToolSwitches.SetAsync("code_search", false, "owner", DateTimeOffset.UtcNow, _ct);
        await h.Events.PublishAsync(new ToolAccessChanged("tool switches changed"));

        Assert.Equal(CommandRunStatus.WaitingApproval, (await h.Runs.GetAsync(waiting, _ct))!.Status);
        Assert.True(await h.Coordinator.DecideAsync(waiting, true, null, null, _ct));
        Assert.Equal(CommandRunStatus.Succeeded, (await h.WaitEndedAsync(waiting)).Status);
    }

    // ---- the admission check itself ----

    [Fact]
    public async Task TheChecksRunInOrderPauseToolWorkspaceGate()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var operation = CommandCatalog.Get(AutoOperation);
        await h.SetGateAsync(AutoOperation, CommandGate.Off);
        await h.Workspaces.SetEnabledAsync(h.Workspace.Id, false, _ct);
        await h.ToolSwitches.SetAsync(CommandToolNames.Project, false, "owner", DateTimeOffset.UtcNow, _ct);
        await h.SetPausedAsync(true);

        Assert.Contains("paused", (await h.Admission.CheckAsync(operation, h.Workspace, CommandToolNames.Project, true, _ct)).Reason);
        await h.SetPausedAsync(false);
        Assert.Contains("cmd_project", (await h.Admission.CheckAsync(operation, h.Workspace, CommandToolNames.Project, true, _ct)).Reason);
        await h.ToolSwitches.SetAsync(CommandToolNames.Project, true, "owner", DateTimeOffset.UtcNow, _ct);
        Assert.Contains("workspace", (await h.Admission.CheckAsync(operation, h.Workspace, CommandToolNames.Project, true, _ct)).Reason);
        await h.Workspaces.SetEnabledAsync(h.Workspace.Id, true, _ct);
        Assert.Contains("'SDK info' was switched off", (await h.Admission.CheckAsync(operation, h.Workspace, CommandToolNames.Project, true, _ct)).Reason);
        await h.SetGateAsync(AutoOperation, CommandGate.Auto);
        Assert.Equal(AdmissionVerdict.Allowed, (await h.Admission.CheckAsync(operation, h.Workspace, CommandToolNames.Project, false, _ct)).Verdict);
    }

    [Fact]
    public async Task AnAskGateNeedsTheOwnerUnlessTheOwnerApproved()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var operation = CommandCatalog.Get(AskOperation);

        Assert.Equal(AdmissionVerdict.NeedsOwner, (await h.Admission.CheckAsync(operation, h.Workspace, null, false, _ct)).Verdict);
        Assert.Equal(AdmissionVerdict.Allowed, (await h.Admission.CheckAsync(operation, h.Workspace, null, true, _ct)).Verdict);
    }

    [Fact]
    public async Task ASystemScriptHasNoWorkspaceToCheckAndAShellGateIsCappedAtAsk()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        var shell = CommandCatalog.Get(CommandCatalog.ShellRun);

        Assert.Equal(AdmissionVerdict.NeedsOwner, (await h.Admission.CheckAsync(shell, null, CommandToolNames.Shell, false, _ct)).Verdict);
        Assert.Equal(AdmissionVerdict.Allowed, (await h.Admission.CheckAsync(shell, null, CommandToolNames.Shell, true, _ct)).Verdict);
    }

    [Fact]
    public async Task AnUnreadablePauseValueCountsAsPaused()
    {
        await using var h = await CommandHarness.CreateAsync(_ct);
        await h.Config.SetAsync(Waymark.Core.Settings.SettingScope.Global, Waymark.Core.Settings.SettingKeys.Paused, "\"maybe\"", "owner", _ct);

        var admission = await h.Admission.CheckAsync(CommandCatalog.Get(AutoOperation), h.Workspace, null, true, _ct);

        Assert.Equal(AdmissionVerdict.Refused, admission.Verdict);
    }

    [Fact]
    public void EveryCommandToolNameIsARegisteredTool()
    {
        var registry = new ToolRegistry([typeof(CommandsModule).Assembly]);

        foreach (var name in new[] { CommandToolNames.Project, CommandToolNames.Git, CommandToolNames.Proc, CommandToolNames.Shell, CommandToolNames.Terminal })
        {
            Assert.True(registry.TryGet(name, out var tool), name);
            Assert.Equal(ToolGate.Confirm, tool.Gate);
        }
    }
}
