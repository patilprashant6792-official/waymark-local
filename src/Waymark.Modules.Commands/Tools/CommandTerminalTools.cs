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
        "  list: -   - every terminal with its state, address, uptime and unread error lines. Live states: starting (not up yet), ready (up), app down (the program still runs but its app stopped, such as a watcher waiting for a fix). " +
        "Ended states: idle, exited, crashed, stopped, ended by a Waymark restart\n" +
        "  read: name*, optionsJson {since, lines, grep}   - see PARAMS\n" +
        "  send: name*, optionsJson {text (up to 4,000 characters), enter (default true)}   - types a line into the program, as an answer to its prompt\n" +
        "  rerun: name*   - starts the last command again; refused while it runs (use restart)\n" +
        "  restart: name*   - stops it, then starts it again, for a change hot reload cannot apply (packages, startup configuration)\n" +
        "  stop: name*   - stops it; clear: name*   - empties what the Console shows and moves your cursor to the end; close: name*   - stops and removes it\n" +
        "PARAMS: read keeps a cursor per terminal: without since it returns only the lines after your last read (40 unless lines says more, at most 500) and moves the cursor to the end; " +
        "since pages through the whole stored log in order without moving it; grep returns matching lines and leaves it too. " +
        "workspace is the terminal's workspace, empty for the computer's system terminals, and '*' works with list only. " +
        "purpose (send, rerun, restart) is what the owner reads before approving. waitSeconds (at most about 45) matters only for rerun, restart and an approved send: how long to wait for the program to come up. " +
        "guide: true once, on your first commands call, puts the commands guide first; it changes nothing else.\n" +
        "BEHAVIOR: list and read change nothing. send is immediate for a typed action (an app) and waits for the owner's approval for a script, since a script can run anything. " +
        "rerun and restart reuse the owner's approval while the command and the project files are unchanged; a script always asks. stop and restart send Ctrl+C, then terminate, then kill, like cmd_stop. " +
        "A terminal that is starting counts as running. stop or clear on a terminal with nothing running says so and changes nothing; close keeps its runs in the history. " +
        "Commands that change files run one at a time per workspace, and a terminal holds that turn only while it builds and starts, never while it runs.\n" +
        "RULES: prefer watch modes (watch, npm run dev, uvicorn --reload) so edits need no restart; do not build a project that a watch terminal already rebuilds, read the terminal instead. If the owner stopped a terminal, start it again only when the user asks.\n" +
        "RETURNS: the terminal's state and the lines asked for, each cut to 240 characters, with where the next page starts. rerun and restart return the start report: whether the program is up, crashed or waits for the owner, with its last output lines (5 once it is up, 15 while it still starts), " +
        "or a run id for cmd_wait when it takes longer than waitSeconds. An unknown name is an error that lists the terminals there are.")]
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
