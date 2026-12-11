using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Waymark.Modules.Commands.Tools;

/// <summary>Tools to follow commands that were started: wait for them, read their output, list them, stop them. They cannot approve anything.</summary>
[McpServerToolType]
public sealed class CommandReadTools(CommandService service)
{
    [McpServerTool(Name = "cmd_wait", ReadOnly = true, Idempotent = true)]
    [Description(
        "Waits for one command run to end, or for the owner to approve or deny it, then returns its report: status, exit code, duration, parsed errors and test totals, and a few of the last output lines.\n" +
        "USE: cmd_project, cmd_git, cmd_proc or cmd_shell returned a run id instead of a result, because the run waits for approval or takes longer than its waitSeconds. " +
        "Not for more output now (→ cmd_output), ending a run (→ cmd_stop) or a lost run id (→ cmd_list).\n" +
        "PARAMS: runId: from the starting call or cmd_list; waitSeconds: how long this call blocks; the run goes on after it, so call again.\n" +
        "BEHAVIOR: returns as soon as the run ends. A run in a terminal (an app, a dev server, a watcher) counts as done once its program is up, since it never ends by itself. A request the owner leaves undecided is denied after about 10 minutes.\n" +
        "RETURNS: the same report as the starting call or, when waitSeconds runs out first, the current state (waiting for approval, queued or running). An unknown run id is an error.")]
    public Task<string> Wait(
        [Description("The run number the starting call returned, for example 12.")] long runId,
        [Description("Seconds to wait before reporting the current state (default 30, at most about 45, which keeps the call inside the client's time limit).")] int? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        service.WaitAsync(runId, waitSeconds, cancellationToken);

    [McpServerTool(Name = "cmd_output", ReadOnly = true, Idempotent = true)]
    [Description(
        "Reads the output of one command run, finished or still running, as plain text with line numbers and colours removed.\n" +
        "USE: you need more than the few lines a cmd_* result or cmd_wait showed, such as the first compiler error or a whole test failure. Not for waiting (→ cmd_wait) or finding a run id (→ cmd_list).\n" +
        "PARAMS: choose one view: no option = the end of the output; fromLine (+ lines) = a window, for paging with the total from the header; grep = only the lines that contain that text, searched from fromLine on. " +
        "Prefer grep to a large window; width: raise it only to read more of a line the reply marked as cut.\n" +
        "BEHAVIOR: every line is cut to width, a grep match to a window around the match, and the reply says when a line was cut. A very long reply is cut to the size limit. A run that is still going says so: call again for newer lines.\n" +
        "RETURNS: a header with the run's status and total line count, then the numbered lines and, when there are more, the fromLine that continues. An unknown run id is an error.")]
    public Task<string> Output(
        [Description("The run number from a cmd_* result or cmd_list, for example 12.")] long runId,
        [Description("Optional: first line to show (1-based). Omit for the last lines. With grep: the line the search starts at.")] int? fromLine = null,
        [Description("Optional: how many lines (default 40, or 30 with grep; 1 to 500).")] int? lines = null,
        [Description("Optional: plain text, not a pattern; only lines that contain it are shown, any letter case. Example: 'error CS', 'FAILED'.")] string? grep = null,
        [Description("Optional: characters shown per line (default 240; 40 to 4000).")] int? width = null,
        CancellationToken cancellationToken = default) =>
        service.OutputAsync(runId, fromLine, lines, grep, width, cancellationToken);

    [McpServerTool(Name = "cmd_list", ReadOnly = true, Idempotent = true)]
    [Description(
        "Lists the most recent command runs, newest first: run number, status (waiting for approval, queued, running, succeeded, failed, timed out, cancelled or denied), operation, workspace, command line (cut at 90 characters) and how long ago it was requested.\n" +
        "USE: to find a run id you no longer have, to see what still runs before you start another build or app, or to check whether the owner approved or denied a request. " +
        "Then cmd_output reads a run, cmd_wait follows one still going and cmd_stop ends one. Not for output: rows carry none.\n" +
        "PARAMS: workspace: one workspace's runs only; leave it out to see every workspace and the system scripts of cmd_shell; limit: raise it only when the run you need is older than the default shows.\n" +
        "RETURNS: one row per run.")]
    public Task<string> List(
        [Description("Optional: only runs of this workspace (name as shown in Waymark). Omit for runs of every workspace and system scripts.")] string? workspace = null,
        [Description("Optional: how many runs to show (default 10, 1 to 30).")] int? limit = null,
        CancellationToken cancellationToken = default) =>
        service.ListAsync(workspace, limit, cancellationToken);

    [McpServerTool(Name = "cmd_stop", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description(
        "Ends one command run: a run that still waits for approval or is queued is withdrawn and never starts; a running one is stopped.\n" +
        "USE: a hung build or test, a request you no longer want, or an app in a terminal (cmd_terminal stop does the same by terminal name). Not for a program Waymark did not start that holds a port (→ cmd_proc stop_port).\n" +
        "PARAMS: runId: from a cmd_* result or cmd_list; stopping a run that already ended is harmless.\n" +
        "BEHAVIOR: a program in a terminal is stopped as a developer would: Ctrl+C to it and its child processes, then after the grace period (5 seconds unless the owner changed it) a request to terminate, then after 3 more seconds a kill of the whole tree; on Windows the tree is ended at once. " +
        "Any other run is killed at once with its processes. The call waits up to 8 seconds for a plain run and up to 40 for a terminal program, then reports.\n" +
        "RETURNS: the run's report like cmd_wait, with its final state, or its current state if it is still stopping (check again with cmd_wait); for a run that had already ended, its status. An unknown run id is an error.")]
    public Task<string> Stop(
        [Description("The run number to end, from a cmd_* result or cmd_list, for example 12.")] long runId,
        CancellationToken cancellationToken = default) =>
        service.StopAsync(runId, cancellationToken);
}
