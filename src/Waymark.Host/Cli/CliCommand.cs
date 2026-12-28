namespace Waymark.Host.Cli;

public enum CliVerb
{
    /// <summary>No command: this process is the Waymark server, as it always was.</summary>
    Serve,
    Help,
    Version,
    Mcp,
    Install,
    Update,
    Uninstall,
    Start,
    Stop,
    Open,
    Status,

    /// <summary>Something the waymark command does not know; <see cref="CliCommand.Problem"/> says what.</summary>
    Invalid
}

/// <summary>What the command line asks for.</summary>
public sealed record CliCommand(CliVerb Verb, bool RemoveData = false, string? Problem = null)
{
    private const string RemoveDataOption = "--remove-data";

    private static readonly Dictionary<string, CliVerb> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["help"] = CliVerb.Help,
        ["--help"] = CliVerb.Help,
        ["-h"] = CliVerb.Help,
        ["--version"] = CliVerb.Version,
        ["mcp"] = CliVerb.Mcp,
        ["install"] = CliVerb.Install,
        ["update"] = CliVerb.Update,
        ["uninstall"] = CliVerb.Uninstall,
        ["start"] = CliVerb.Start,
        ["stop"] = CliVerb.Stop,
        ["open"] = CliVerb.Open,
        ["status"] = CliVerb.Status
    };

    /// <summary>Whether the install script does the work.</summary>
    public bool RunsTheScript => Verb is CliVerb.Install or CliVerb.Update or CliVerb.Uninstall or CliVerb.Start or CliVerb.Stop or CliVerb.Open or CliVerb.Status;

    /// <param name="args">The arguments without the program's name.</param>
    /// <param name="isTool">Only the waymark command manages the installed copy; the program itself without a command is the server.</param>
    public static CliCommand Parse(IReadOnlyList<string> args, bool isTool)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count == 0)
        {
            return new CliCommand(isTool ? CliVerb.Help : CliVerb.Serve);
        }

        var word = args[0];
        if (!Verbs.TryGetValue(word, out var verb))
        {
            // Options such as --stdio or --Waymark:McpPort=... belong to the server.
            return !isTool || word.StartsWith('-') ? new CliCommand(CliVerb.Serve) : Invalid($"There is no command '{word}'.");
        }

        var command = new CliCommand(verb);
        if (command.RunsTheScript && !isTool)
        {
            return Invalid($"'{word}' works with the waymark command of the {PackageLayout.PackageId} package. In a clone, use its install, update and uninstall scripts.");
        }

        foreach (var option in args.Skip(1))
        {
            if (verb != CliVerb.Uninstall || !string.Equals(option, RemoveDataOption, StringComparison.OrdinalIgnoreCase))
            {
                return Invalid($"'{word}' has no option '{option}'.");
            }

            command = command with { RemoveData = true };
        }

        return command;
    }

    private static CliCommand Invalid(string problem) => new(CliVerb.Invalid, Problem: problem);
}
