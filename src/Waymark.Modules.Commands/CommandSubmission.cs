using Waymark.Core.Commands;
using Waymark.Core.Workspaces;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Recipes;
using Waymark.Modules.Commands.Terminals;

namespace Waymark.Modules.Commands;

/// <summary>
/// One checked request for a command. A recipe run carries its <see cref="Plan"/>; a shell run carries its <see cref="Shell"/> and <see cref="Script"/>.
/// <see cref="Workspace"/> is null for a shell run outside every workspace. <see cref="Terminal"/> is set for a command that keeps running in a terminal.
/// <see cref="ToolName"/> is the tool Claude used to ask for it (<see cref="CommandToolNames"/>): when the owner switches that tool off while the run
/// waits, it does not start.
/// </summary>
public sealed record CommandSubmission(
    Workspace? Workspace,
    string WorkspaceName,
    OperationInfo Operation,
    CommandTier Tier,
    string CommandLine,
    string WorkingDirectory,
    string Purpose,
    string Actor,
    TimeSpan Timeout,
    CommandPlan? Plan,
    ShellInfo? Shell,
    string? Script,
    IReadOnlyList<string> Risks,
    TerminalLaunch? Terminal = null,
    string? ToolName = null);

/// <summary>The names of the tools that start commands, as their [McpServerTool] attributes give them.</summary>
public static class CommandToolNames
{
    public const string Project = "cmd_project";
    public const string Git = "cmd_git";
    public const string Proc = "cmd_proc";
    public const string Shell = "cmd_shell";
    public const string Terminal = "cmd_terminal";
}

/// <summary>The stored run, and the reason when it was refused before it started (the operation is switched off).</summary>
public sealed record SubmitResult(CommandRun Run, string? RefusalReason)
{
    public bool IsRefused => RefusalReason is not null;
}
