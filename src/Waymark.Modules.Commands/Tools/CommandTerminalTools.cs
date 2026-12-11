using System.ComponentModel;
using ModelContextProtocol.Server;
using Waymark.Core.Tools;

namespace Waymark.Modules.Commands.Tools;

/// <summary>
/// The terminal tool: follow and drive programs that keep running in named terminals (apps, dev servers, watchers, long scripts). It is a Confirm
/// tool because 'send' types into a program and 'rerun' starts one; the policy gates each of those like any command.
/// </summary>
[McpServerToolType]
public sealed class CommandTerminalTools(CommandService service)
{
    [McpServerTool(Name = "cmd_terminal", ReadOnly = false, Destructive = false, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Follows and drives programs that keep running in named terminals, like an IDE's terminal tabs: an app (cmd_project run, watch), a dev server (node_run), a Python server (py_run) or a script (cmd_shell with terminal). " +
        "Those tools start a terminal; this one reads it, answers it, restarts or stops it. A terminal runs one program at a time; the owner watches it live in the Waymark Console and can stop it.\n" +
        "ACTIONS (name* = the terminal's name, as list shows it):\n" +
        "  list: -   - every terminal with its state (starting, ready, app down, crashed, stopped), address, uptime and unread error lines\n" +
        "  read: name*, optionsJson {since (line number), lines (1-500, default 40), grep (plain text)}   - without since: the newest lines after where you read last, and a digest of errors; your cursor moves to the end. " +
        "With since: the lines after it in order (older ones come from the stored log) and where the next page starts. With grep: matching lines in order, cursor unmoved\n" +
        "  send: name*, optionsJson {text, enter (default true)}   - types a line into the program, as an answer to its prompt; automatic for typed actions, approved by the owner for a script\n" +
        "  rerun: name*   - starts the last command again (it must not be running); the owner's approval is reused while the command and the project files are unchanged, a script always asks\n" +
        "  restart: name*   - stops it (Ctrl+C, then terminate, then kill) and starts it again, for a change hot reload cannot apply (packages, startup configuration)\n" +
        "  stop: name*   - stops it the same way; clear: name*   - clears what the Console shows and moves your cursor to the end; close: name*   - stops and removes it, its runs stay in the history\n" +
        "PARAMS: workspace: the terminal's workspace; empty for the computer's system terminals; '*' with list for every terminal; purpose: why, for send, rerun and restart, read by the owner before approving; " +
        "waitSeconds: for rerun, restart and an approved send, how long this call waits for the program to come up.\n" +
        "RULES: prefer watch modes (watch, npm run dev, uvicorn --reload) so edits need no restart; do not build a project that a watch terminal already rebuilds, read the terminal instead. If the owner stopped a terminal, start it again only when the user asks.\n" +
        "RETURNS: the terminal's state and the lines asked for, each cut to 240 characters. rerun and restart return the start report: whether the program is up, crashed or waits for the owner, with its last output lines (5 once it is up, 15 while it still starts), or a run id for cmd_wait when it takes longer than waitSeconds.")]
    public Task<string> Terminal(
        [Description("One of: list, read, send, rerun, restart, stop, clear, close")] string action,
        [Description("The terminal's name, as list shows it. Not needed for list.")] string? name = null,
        [Description("Workspace name as shown in Waymark; leave empty for the computer's system terminals; '*' with list for every terminal.")] string? workspace = null,
        [Description("JSON object with the options of the action: read {\"since\":120,\"lines\":80,\"grep\":\"error\"}, send {\"text\":\"y\",\"enter\":true}. Omit when none are needed.")]
        string? optionsJson = null,
        [Description("For send, rerun and restart: one sentence on why. The owner reads it before approving and it is kept in the audit log.")] string? purpose = null,
        [Description("For rerun, restart and an approved send: seconds to wait for the result (default 30, at most about 45).")] int? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        service.TerminalAsync(workspace, action, name, optionsJson, purpose, waitSeconds, cancellationToken);
}
