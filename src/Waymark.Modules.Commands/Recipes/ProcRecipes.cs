using System.Diagnostics;
using System.Globalization;
using System.Text;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>
/// Process and clean-up operations. Listing ports, ending a program and deleting build output are done by Waymark itself rather than through a shell,
/// so what they may touch is decided here: a program is ended only when it runs from the workspace, is a dotnet, Python or Node host, or is a java
/// whose command line names the workspace; never Waymark itself.
/// </summary>
public sealed class ProcRecipes(ListeningPorts ports, ProcessCommandLines commandLines)
{
    public static readonly IReadOnlyList<string> Actions = ["ports", "stop_port", "build_server", "clean_outputs"];

    /// <summary>What the command line of a Gradle daemon, a Kotlin compile daemon and an mvnd daemon holds.</summary>
    public static readonly IReadOnlyList<string> JavaDaemonMarkers =
    [
        "org.gradle.launcher.daemon.bootstrap.GradleDaemon", "org.jetbrains.kotlin.daemon.KotlinCompileDaemon", "org.mvndaemon",
    ];

    private static readonly string[] ProjectPatterns = ["*.csproj", "*.fsproj", "*.vbproj"];
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "node_modules", ".git", ".vs", ".idea", ".gradle" };
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);

    public async Task<CommandPlan> PlanAsync(string action, RecipeContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var plan = await BuildAsync(action?.Trim().ToLowerInvariant() ?? string.Empty, context, ct).ConfigureAwait(false);
        context.Options.EnsureNoUnknown();
        return plan;
    }

    private Task<CommandPlan> BuildAsync(string action, RecipeContext c, CancellationToken ct) => action switch
    {
        "ports" => Task.FromResult(Ports(c)),
        "stop_port" => StopPortAsync(c, ct),
        "build_server" => Task.FromResult(BuildServer(c)),
        "clean_outputs" => Task.FromResult(CleanOutputs(c)),
        _ => throw new ArgumentException($"Unknown proc action '{action}'. Actions: {string.Join(", ", Actions)}."),
    };

    private CommandPlan Ports(RecipeContext c)
    {
        var port = c.Options.Number("port", 1, 65535);
        var display = port is null ? "list listening ports" : $"list the program on port {port}";
        return new CommandPlan("proc.ports", "waymark", [], TimeSpan.FromMinutes(1), async (write, stop) =>
        {
            var owners = (await ports.ListAsync(stop).ConfigureAwait(false)).Where(o => port is null || o.Port == port).ToList();
            write(owners.Count == 0 ? "No listening ports found.\n" : Table(owners));
            return 0;
        }, display);
    }

    private async Task<CommandPlan> StopPortAsync(RecipeContext c, CancellationToken ct)
    {
        var port = c.Options.Number("port", 1, 65535) ?? throw new ArgumentException("Option 'port' is required.");
        var root = c.Root;
        var current = (await ports.ListAsync(ct).ConfigureAwait(false)).Where(o => o.Port == port).DistinctBy(o => o.Pid).ToList();
        var who = current.Count == 0
            ? "nothing listens now"
            : string.Join(", ", current.Select(o => string.Create(CultureInfo.InvariantCulture, $"{(o.ProcessName.Length == 0 ? "unknown" : o.ProcessName)} pid {o.Pid}")));
        var display = string.Create(CultureInfo.InvariantCulture, $"stop the program on port {port} ({who})");
        return new CommandPlan("proc.stop_port", "waymark", [], TimeSpan.FromMinutes(1), async (write, stop) =>
        {
            var owners = (await ports.ListAsync(stop).ConfigureAwait(false)).Where(o => o.Port == port).DistinctBy(o => o.Pid).ToList();
            if (owners.Count == 0)
            {
                write($"Nothing listens on port {port}.\n");
                return 0;
            }

            var failed = 0;
            foreach (var owner in owners)
            {
                if (!await TryStopAsync(owner, root, write, stop).ConfigureAwait(false))
                {
                    failed++;
                }
            }

            return failed == 0 ? 0 : 1;
        }, display);
    }

    private CommandPlan BuildServer(RecipeContext c)
    {
        var kind = c.Options.OneOf("kind", "dotnet", "java") ?? "dotnet";
        var minutes = c.Options.Number("timeoutMinutes", 1, 10) ?? 2;
        if (kind == "dotnet")
        {
            return new CommandPlan("proc.build_server", "dotnet", ["build-server", "shutdown"], TimeSpan.FromMinutes(minutes));
        }

        return new CommandPlan("proc.build_server", "waymark", [], TimeSpan.FromMinutes(minutes), async (write, stop) =>
        {
            var daemons = (await commandLines.ListAsync(stop).ConfigureAwait(false))
                .Where(p => p.Pid != Environment.ProcessId && JavaDaemonMarkers.Any(m => p.CommandLine.Contains(m, StringComparison.Ordinal)))
                .ToList();
            foreach (var (pid, commandLine) in daemons)
            {
                ProcessTree.KillTree(pid);
                var marker = JavaDaemonMarkers.First(m => commandLine.Contains(m, StringComparison.Ordinal));
                write(string.Create(CultureInfo.InvariantCulture, $"Ended pid {pid} ({marker[(marker.LastIndexOf('.') + 1)..]}).\n"));
            }

            write(daemons.Count == 0 ? "No Gradle, Kotlin or Maven daemon is running.\n" : $"{daemons.Count} daemon(s) ended.\n");
            return 0;
        }, "stop the Gradle, Kotlin and mvnd daemons of this user");
    }

    private static CommandPlan CleanOutputs(RecipeContext c)
    {
        var start = c.OptionalPath("path") ?? c.Root;
        var dryRun = c.Options.Flag("dryRun");
        var relative = Path.GetRelativePath(c.Root, start).Replace('\\', '/');
        var where = relative.Length == 0 || relative == "." ? "." : relative;
        var display = (dryRun ? "list" : "delete") + " the build output folders (bin and obj, Maven target, Gradle build) under " + where;
        return new CommandPlan("proc.clean_outputs", "waymark", [], TimeSpan.FromMinutes(5), (write, stop) => Task.Run(() => DeleteOutputs(start, dryRun, write, stop), stop), display);
    }

    private static string Table(IReadOnlyList<PortOwner> owners)
    {
        var text = new StringBuilder();
        text.AppendLine("PORT   PID     PROGRAM            ADDRESS");
        foreach (var owner in owners)
        {
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{owner.Port,-6} {owner.Pid,-7} {owner.ProcessName,-18} {owner.Address}"));
        }

        return text.ToString();
    }

    private async Task<bool> TryStopAsync(PortOwner owner, string workspaceRoot, Action<string> write, CancellationToken stop)
    {
        var label = string.Create(CultureInfo.InvariantCulture, $"{(owner.ProcessName.Length == 0 ? "unknown" : owner.ProcessName)} (pid {owner.Pid})");
        if (owner.Pid <= 4 || owner.Pid == Environment.ProcessId)
        {
            write($"Refused: {label} is not a program Waymark may end.\n");
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(owner.Pid);
            var path = TryGetPath(process);

            // A JDK's java runs from outside the workspace; it is ended only when its command line names something inside the workspace.
            if (string.Equals(process.ProcessName, "java", StringComparison.OrdinalIgnoreCase))
            {
                var commandLine = await commandLines.TryGetAsync(owner.Pid, stop).ConfigureAwait(false);
                if (commandLine is null)
                {
                    write($"Refused: the command line of {label} could not be read, so Waymark cannot tell whether it belongs to this workspace. Stop its terminal (cmd_terminal) or use cmd_shell.\n");
                    return false;
                }

                if (!NamesPathInside(commandLine, workspaceRoot))
                {
                    write($"Refused: {label} does not run anything from this workspace. Use cmd_shell if it must be ended.\n");
                    return false;
                }
            }
            else
            {
                // A virtual environment's python.exe on Windows is a launcher: the process that listens is the base Python, which does not run from the workspace.
                var isHost = string.Equals(process.ProcessName, "dotnet", StringComparison.OrdinalIgnoreCase)
                    || process.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(process.ProcessName, "node", StringComparison.OrdinalIgnoreCase);
                if (!isHost && (path is null || !IsInside(workspaceRoot, path)))
                {
                    write($"Refused: {label} does not run from this workspace and is not a dotnet or Python program ({path ?? "path unknown"}). Ask for a shell command if it must be ended.\n");
                    return false;
                }
            }

            process.Kill(entireProcessTree: true);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            wait.CancelAfter(KillWait);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            write($"Ended {label}.\n");
            return true;
        }
        catch (ArgumentException)
        {
            write($"{label} had already ended.\n");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            write($"Could not end {label}: {ex.Message}\n");
            return false;
        }
    }

    private static string? TryGetPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var comparison = Waymark.Core.Platform.PathComparisons.Comparison;
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, comparison);
    }

    /// <summary>Whether a command line names the workspace folder or a path below it (a classpath entry, a jar, a project directory).</summary>
    internal static bool NamesPathInside(string commandLine, string workspaceRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var comparison = Waymark.Core.Platform.PathComparisons.Comparison;
        var index = commandLine.IndexOf(root, comparison);
        while (index >= 0)
        {
            var end = index + root.Length;
            var before = index == 0 ? ' ' : commandLine[index - 1];
            var after = end >= commandLine.Length ? ' ' : commandLine[end];
            var startsPath = before is ' ' or '"' or '\'' or '=' or ':' or ';' or ',';
            var endsPath = after is ' ' or '"' or '\'' or ':' or ';' or ',' || after == Path.DirectorySeparatorChar || after == '/';
            if (startsPath && endsPath)
            {
                return true;
            }

            index = commandLine.IndexOf(root, index + 1, comparison);
        }

        return false;
    }

    // Only output folders that sit next to their build file; a bin, target or build folder of anything else is left alone.
    internal static int DeleteOutputs(string start, bool dryRun, Action<string> write, CancellationToken stop)
    {
        var pending = new Stack<string>();
        pending.Push(start);
        var found = 0;
        var failed = 0;
        while (pending.Count > 0)
        {
            stop.ThrowIfCancellationRequested();
            var folder = pending.Pop();
            foreach (var child in SafeFolders(folder))
            {
                var name = Path.GetFileName(child);
                if (SkippedFolders.Contains(name) || (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (!IsOutputFolder(folder, name))
                {
                    pending.Push(child);
                    continue;
                }

                found++;
                var shown = Path.GetRelativePath(start, child).Replace('\\', '/');
                if (dryRun)
                {
                    write($"Would delete {shown}\n");
                    continue;
                }

                try
                {
                    Directory.Delete(child, recursive: true);
                    write($"Deleted {shown}\n");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    write($"Could not delete {shown}: {ex.Message}\n");
                }
            }
        }

        write(found == 0 ? "No build output folders (bin, obj, target, build) found.\n" : $"{found} folder(s) {(dryRun ? "found" : "handled")}, {failed} failed.\n");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>bin and obj beside a .NET project file, target beside a pom.xml, build beside a Gradle build file; any other folder of that name is left alone.</summary>
    internal static bool IsOutputFolder(string parent, string name) =>
        ((name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)) && HasProjectFile(parent))
        || (name.Equals("target", StringComparison.Ordinal) && File.Exists(Path.Combine(parent, "pom.xml")))
        || (name.Equals("build", StringComparison.Ordinal) && (File.Exists(Path.Combine(parent, "build.gradle")) || File.Exists(Path.Combine(parent, "build.gradle.kts"))));

    private static bool HasProjectFile(string folder) =>
        ProjectPatterns.Any(pattern => Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly).Any());

    private static List<string> SafeFolders(string folder)
    {
        try
        {
            return Directory.EnumerateDirectories(folder).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
