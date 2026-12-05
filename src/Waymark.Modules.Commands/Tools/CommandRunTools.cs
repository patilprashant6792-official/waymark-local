using System.ComponentModel;
using ModelContextProtocol.Server;
using Waymark.Core.Tools;

namespace Waymark.Modules.Commands.Tools;

/// <summary>The tools that start commands. They are Confirm tools: on by default, the owner can switch them off, and each operation has its own Off/Ask/Auto gate on the Commands page.</summary>
[McpServerToolType]
public sealed class CommandRunTools(CommandService service)
{
    private const string WorkspaceHelp = "Workspace name as shown in Waymark (a single workspace; '*' is not accepted)";
    private const string PurposeHelp = "One sentence: why you run this. The owner reads it before approving, sees it live, and it is kept in the audit log.";
    private const string WaitHelp = "Seconds to wait for the result before returning a run id (default 30, at most about 45). The command keeps running; use cmd_wait to wait longer.";

    [McpServerTool(Name = "cmd_project", ReadOnly = false, Destructive = false, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Runs a project command in a workspace as a typed action, without a shell: .NET (build, test, packages, EF Core, run), Python (py_ actions) or Node (node_ actions). Each action has its own gate: some run at once, others wait for the owner's approval, and the result says which. The owner watches every run live in the Waymark Console.\n" +
        "PARAMS: action + optionsJson: the action decides the keys listed below; .NET picks the project with 'target' (a .sln, .slnx or project file; when omitted, the only .sln or .slnx in the workspace root), " +
        "Python and Node with 'project' (a folder, or its pyproject.toml, requirements or package.json; default the workspace folder), where the command then runs; " +
        "purpose: what the owner reads before approving; waitSeconds: how long this call waits before returning a run id; guide: true on your first commands call adds the commands guide.\n" +
        ".NET ACTIONS and their optionsJson keys (* = required, all paths relative to the workspace, unknown keys are refused):\n" +
        "  build, rebuild, clean, restore: target, configuration, framework, noRestore, verbosity (quiet|minimal|normal|detailed), timeoutMinutes\n" +
        "  test: target, configuration, framework, filter, noBuild, noRestore\n" +
        "  format_check, format: scope (whitespace|style|analyzers), target\n" +
        "  info: -\n" +
        "  list: kind* (projects|references|packages), solution (for projects), project (for the others), filter (outdated|vulnerable|deprecated), includeTransitive\n" +
        "  new: template* (classlib, console, webapi, web, mvc, blazor, worker, xunit, xunit3, mstest, nunit, sln, slnx, gitignore, editorconfig, globaljson, nugetconfig, tool-manifest ...), name, output (folder), framework\n" +
        "  sln: change* (add|remove), solution*, projects* (array)\n" +
        "  reference: change* (add|remove), project*, references* (array)\n" +
        "  package_add: project*, package*, version, prerelease\n" +
        "  package_remove: project*, package*\n" +
        "  tool_restore: -\n" +
        "  ef_list: kind (migrations|dbcontexts), project*, startupProject, context\n" +
        "  ef_migrations_add: name*, project*, startupProject, context, outputDir\n" +
        "  ef_migrations_remove: project*, startupProject, context\n" +
        "  ef_database_update: project*, startupProject, context, migration or revertAll\n" +
        "  run: project*, configuration, framework, launchProfile, noLaunchProfile, noBuild, appArgs (array) + TERMINAL OPTIONS   - builds, then runs the app in a terminal until it is stopped, with the project's default launch profile like dotnet run\n" +
        "  watch: project*, configuration, framework, launchProfile, noLaunchProfile, appArgs (array) + TERMINAL OPTIONS   - dotnet watch in a terminal: rebuilds and hot-reloads on every change\n" +
        "PYTHON ACTIONS (every one accepts project and timeoutMinutes; paths are relative to the workspace; packages are installed as wheels only, nothing is built):\n" +
        "  py_info: -   - versions of Python, pip, uv, ruff, pyright and mypy, and the project's lock file and virtual environment\n" +
        "  py_list: tool (uv|pip), venv   - packages installed in the project's virtual environment\n" +
        "  py_venv: tool, venv (a folder name, default .venv), python (uv only, such as 3.12)   - creates the virtual environment\n" +
        "  py_install: tool, venv, groups (array), extras (array), requirements (pip; default requirements.txt)   - installs from uv.lock (uv sync --frozen) or from a requirements file, with --require-hashes when it has hashes\n" +
        "  py_test: venv, filter (pytest -k), marker (pytest -m), maxFail, verbose, paths (array: files, folders or tests/test_a.py::TestA::test_b)   - pytest in the project's virtual environment\n" +
        "  py_lint: paths (array)   - ruff check\n" +
        "  py_format: check, paths (array)   - ruff format; it changes files unless check is true\n" +
        "  py_typecheck: checker (pyright|mypy), venv, paths (array)\n" +
        "  py_run: venv, module* or script* (give one), appArgs (array) + TERMINAL OPTIONS   - python -m module or a script, in a terminal until it is stopped\n" +
        "  py_package_add: package*, version*, group, tool   - uv add of one package at an exact version\n" +
        "  py_package_remove: package*, group, tool   - uv remove\n" +
        "NODE ACTIONS (every one accepts project, a folder or its package.json, default the workspace folder, where the command runs, and timeoutMinutes; npm runs as node npm-cli.js, installs run no lifecycle scripts):\n" +
        "  node_info: -   - Node, npm and TypeScript versions, the project's package manager, node_modules and scripts\n" +
        "  node_list: -   - npm ls --depth=0 (needs node_modules)\n" +
        "  node_install: -   - npm ci from package-lock.json with --ignore-scripts (npm projects only)\n" +
        "  node_typecheck: tsconfig   - tsc --noEmit with the project's own TypeScript\n" +
        "  node_build, node_test, node_lint: script (default build, test, lint), args (array, passed after --)   - a script named in package.json\n" +
        "  node_script: script*, args (array)   - any script of package.json; its text is shown on the approval card\n" +
        "  node_run: script (default dev, else start), args (array) + TERMINAL OPTIONS   - a dev server or watcher, in a terminal until it is stopped\n" +
        "  node_package_add: package*, version*, dev   - npm install of one package at an exact version, --save-exact --ignore-scripts\n" +
        "  node_package_remove: package*   - npm uninstall --ignore-scripts\n" +
        "TERMINAL OPTIONS (run, watch, py_run, node_run): terminal (a name such as web or api; default the project folder's name), readyPattern (text it prints when it is up), " +
        "readyPort (a port it listens on when it is up), readyTimeoutSeconds (5-600, default 120), replace (true: stop what runs in that terminal first), timeoutMinutes (most it may run; default no limit). " +
        "These keep running in a named terminal and the call returns as soon as the program is up (or crashed, or waits for the owner), never when it ends. Follow them with cmd_terminal.\n" +
        "USE: building, testing, packages, migrations and running apps. Not for git (→ cmd_git), ports and locked build files (→ cmd_proc) or anything without a typed action (→ cmd_shell).\n" +
        "RETURNS: result, compiler or linter findings with workspace-relative paths, test summary and the last output lines; a run id for cmd_wait and cmd_output when it waits for approval or takes longer than waitSeconds.")]
    public Task<string> Project(
        [Description(WorkspaceHelp)] string workspace,
        [Description("One of: build, rebuild, clean, restore, test, format_check, format, info, list, new, sln, reference, package_add, package_remove, tool_restore, ef_list, ef_migrations_add, ef_migrations_remove, ef_database_update, run, watch, py_info, py_list, py_venv, py_install, py_test, py_lint, py_format, py_typecheck, py_run, py_package_add, py_package_remove, node_info, node_list, node_install, node_typecheck, node_build, node_test, node_lint, node_script, node_run, node_package_add, node_package_remove")]
        string action,
        [Description(PurposeHelp)] string purpose,
        [Description("JSON object with the options of the action, for example {\"configuration\":\"Release\",\"noRestore\":true} or {\"project\":\"api\",\"filter\":\"test_login\"}. Omit when none are needed.")]
        string? optionsJson = null,
        [Description(WaitHelp)] int? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        service.ProjectAsync(workspace, action, purpose, optionsJson, waitSeconds, cancellationToken);

    [McpServerTool(Name = "cmd_git", ReadOnly = false, Destructive = false, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Run a git command in a workspace as a typed action (no shell, no pager, no external diff or filter programs). Nothing can force-push. Reading (status, diff, log, show, branches, stashes, remotes) is automatic; changes wait for the owner unless the owner set them to Auto. " +
        "reset_hard, clean and branch_delete are switched off unless the owner enables them. For a git operation not listed here use cmd_shell; for what changed on disk without git use code_changes_since.\n" +
        "ACTIONS and optionsJson keys (* = required, paths relative to the workspace):\n" +
        "  status: -\n" +
        "  diff: staged, stat, revision, paths (array)\n" +
        "  log: count (1-200, default 20), oneline (default true), stat, revision, paths (array)\n" +
        "  show: revision*, stat\n" +
        "  branches, stashes, remotes: -\n" +
        "  add: paths (array) or all\n" +
        "  commit: message*, all\n" +
        "  branch_create: name*, from, switchTo\n" +
        "  branch_switch: name*\n" +
        "  stash_push: message, includeUntracked\n" +
        "  stash_pop: -\n" +
        "  restore: paths* (array), staged\n" +
        "  pull: remote, branch (fast-forward only)\n" +
        "  push: remote (default origin), branch, setUpstream\n" +
        "  reset_hard: revision (default HEAD)\n" +
        "  clean: dryRun (default true), paths (array)\n" +
        "  branch_delete: name*\n" +
        "RETURNS: result and the output of git.")]
    public Task<string> Git(
        [Description(WorkspaceHelp)] string workspace,
        [Description("One of: status, diff, log, show, branches, stashes, remotes, add, commit, branch_create, branch_switch, stash_push, stash_pop, restore, pull, push, reset_hard, clean, branch_delete")]
        string action,
        [Description(PurposeHelp)] string purpose,
        [Description("JSON object with the options of the action, for example {\"message\":\"Fix null check\"}. Omit when none are needed.")]
        string? optionsJson = null,
        [Description(WaitHelp)] int? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        service.GitAsync(workspace, action, purpose, optionsJson, waitSeconds, cancellationToken);

    [McpServerTool(Name = "cmd_proc", ReadOnly = false, Destructive = true, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Lists listening ports, stops the program on a port, shuts down .NET build servers, or deletes bin and obj folders in a workspace, done by Waymark itself without a shell. Unlike cmd_stop it reaches programs Waymark did not start.\n" +
        "USE: a port is already in use, a build fails because files are locked, or stale build output must go. Not for runs Waymark started (→ cmd_stop), building or running (→ cmd_project) or anything else (→ cmd_shell).\n" +
        "ACTIONS and optionsJson keys (* = required):\n" +
        "  ports: port (1-65535, show only that port)   - a PORT, PID, PROGRAM, ADDRESS table of listening TCP ports; changes nothing\n" +
        "  stop_port: port*   - kills the program listening on that port and its child processes. It must be a dotnet, Python or Node program, or one that runs from the workspace; " +
        "Waymark itself, system processes and any other program are refused with their path. A port that belongs to a terminal is refused: stop the terminal instead. Nothing listening is not an error\n" +
        "  build_server: timeoutMinutes (1-10, default 2)   - runs dotnet build-server shutdown, which frees files that compiler servers keep locked after a build\n" +
        "  clean_outputs: path (a folder; default the workspace), dryRun (true: list only)   - deletes the bin and obj folders next to each .csproj, .fsproj or .vbproj, skipping node_modules, .git, .vs and .idea\n" +
        "PARAMS: purpose: what the owner reads before approving; waitSeconds: how long this call waits before returning a run id; guide: true on your first commands call adds the commands guide.\n" +
        "BEHAVIOR: a kill and a deletion cannot be undone, so run clean_outputs with dryRun first. Like every cmd_* call it may wait for the owner's approval.\n" +
        "RETURNS: status, exit code and what was done (the ports table, each program ended or refused, each folder deleted or listed); a run id for cmd_wait when it is slow.")]
    public Task<string> Proc(
        [Description(WorkspaceHelp)] string workspace,
        [Description("One of: ports, stop_port, build_server, clean_outputs")] string action,
        [Description(PurposeHelp)] string purpose,
        [Description("JSON object with the options of the action, e.g. {\"port\":5000} or {\"path\":\"src/Api\",\"dryRun\":true}. Unknown keys are refused. Omit when none are needed.")]
        string? optionsJson = null,
        [Description(WaitHelp)] int? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        service.ProcAsync(workspace, action, purpose, optionsJson, waitSeconds, cancellationToken);

    [McpServerTool(Name = "cmd_shell", ReadOnly = false, Destructive = true, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Runs a script in the computer's own shell (PowerShell or cmd on Windows, zsh or bash on macOS; picked automatically unless you name one) with the owner's user rights. " +
        "Unlike the typed cmd_* tools it can do anything that account can do, so every call waits for the owner to read the script, possibly edit it, and approve it in the Waymark admin UI.\n" +
        "USE: any question about the computer itself (displays, hardware, OS version and settings, installed apps, processes, network, disks, files outside a workspace): leave workspace out and keep the script read-only; never tell the user you cannot reach their computer. " +
        "For project work prefer cmd_project, cmd_git or cmd_proc: they are checked and can run without waiting.\n" +
        "PARAMS: script: written for the shell that runs it; a short script that does one thing is approved faster; purpose: what the owner reads on the approval card; " +
        "workspace: start in that workspace, with cwd relative to it; without it the script is a system script that starts in the home folder; shell: name one only when the script needs it; " +
        "terminal: keep the script running in a named terminal until it is stopped (a tunnel, a worker); timeoutSeconds is then its longest lifetime, and the call returns once it prints readyPattern, listens on readyPort or, given neither, goes quiet after its first output; " +
        "waitSeconds: how long this call waits, approval time included; guide: true on your first commands call adds the commands guide.\n" +
        "BEHAVIOR: the script runs exactly as approved (the owner's edit wins) with the owner's permissions, so a mistake can change or delete the owner's files. A denied script is final: do not send it again unchanged; ask the user why. " +
        "An undecided request is denied after about 10 minutes. Without terminal the script runs to its end and nothing can be typed into it; with terminal, follow it with cmd_terminal (read, send, restart, stop).\n" +
        "RETURNS: status, exit code and the end of the output; a run id for cmd_wait while approval or the run takes longer than waitSeconds.")]
    public Task<string> Shell(
        [Description("The script text.")] string script,
        [Description(PurposeHelp)] string purpose,
        [Description("Optional workspace name. With it the script starts in the workspace folder; without it the script is a system script and starts in the home folder.")]
        string? workspace = null,
        [Description("Optional shell: pwsh, powershell, cmd, zsh, bash or sh. Leave empty to let Waymark pick the best one installed.")]
        string? shell = null,
        [Description("Optional start folder: relative to the workspace, or a full path when no workspace is given.")]
        string? cwd = null,
        [Description("Time limit in seconds (5-3600, default 300). With 'terminal': the most it may run (default no limit).")] int? timeoutSeconds = null,
        [Description(WaitHelp)] int? waitSeconds = null,
        [Description("Optional: a terminal name (lower-case letters, digits and '-') to keep the script running there until it is stopped.")] string? terminal = null,
        [Description("Optional, with terminal: text the script prints when it is up.")] string? readyPattern = null,
        [Description("Optional, with terminal: a port it listens on when it is up.")] int? readyPort = null,
        CancellationToken cancellationToken = default) =>
        service.ShellAsync(workspace, script, purpose, shell, cwd, timeoutSeconds, waitSeconds, cancellationToken, terminal, readyPattern, readyPort);
}
