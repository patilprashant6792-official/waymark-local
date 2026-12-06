using Waymark.Core.Commands;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

/// <summary>How a command run is named and shown wherever its output is: its label, its status chip and how long it has run.</summary>
public static class RunView
{
    /// <summary>The operation's label from the command catalog ("dotnet build"), or the operation itself.</summary>
    public static string Label(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return CommandCatalog.TryGet(run.Operation, out var info) && info is not null ? info.Label : run.Operation;
    }

    public static (StatusState State, string Text) Chip(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Status switch
        {
            CommandRunStatus.Succeeded => (StatusState.Healthy, "Succeeded"),
            CommandRunStatus.Failed => (StatusState.Failed, run.ExitCode is { } code ? $"Failed (exit {code})" : "Failed"),
            CommandRunStatus.TimedOut => (StatusState.Failed, "Timed out"),
            CommandRunStatus.Running => (StatusState.Working, "Running"),
            CommandRunStatus.Queued => (StatusState.Attention, "Queued"),
            CommandRunStatus.WaitingApproval => (StatusState.Attention, "Waiting for you"),
            CommandRunStatus.Denied => (StatusState.Off, "Denied"),
            _ => (StatusState.Off, "Stopped"),
        };
    }

    /// <summary>How long the run has run, or ran: "12.4 s", "3 min 5 s".</summary>
    public static string Elapsed(CommandRun run, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.StartedUtc is not { } start)
        {
            return run.Status == CommandRunStatus.WaitingApproval ? "not started" : "0.0 s";
        }

        var seconds = ((run.EndedUtc ?? now) - start).TotalSeconds;
        return seconds < 60 ? $"{seconds:0.0} s" : $"{(int)(seconds / 60)} min {(int)(seconds % 60)} s";
    }
}
