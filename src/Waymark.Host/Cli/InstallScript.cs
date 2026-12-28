using System.Diagnostics;
using System.Globalization;

namespace Waymark.Host.Cli;

/// <summary>
/// How the waymark command calls scripts/waymark.sh or waymark.ps1 in its own folder. The scripts are the only installers, for a clone and for the package,
/// so both leave the same thing on the computer.
/// </summary>
public static class InstallScript
{
    /// <param name="processId">This process, which an update on Windows has to wait for.</param>
    public static ProcessStartInfo For(CliCommand command, PackageLayout layout, string version, bool windows, int processId)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(layout);
        if (!command.RunsTheScript)
        {
            throw new ArgumentException($"{command.Verb} is not a command of the install script.", nameof(command));
        }

        var verb = command.Verb.ToString().ToLowerInvariant();
        var scripts = Path.Combine(layout.Folder, "scripts");
        var start = new ProcessStartInfo { UseShellExecute = false };
        if (windows)
        {
            start.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            Add(start, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(scripts, "waymark.ps1"), verb, "-Package");
        }
        else
        {
            start.FileName = "/bin/bash";
            Add(start, Path.Combine(scripts, "waymark.sh"), verb, "--package");
        }

        if (command.Verb is CliVerb.Install or CliVerb.Update)
        {
            // An update needs it to know whether this is a preview.
            Add(start, windows ? "-PackageVersion" : "--package-version", version);
        }

        switch (command.Verb)
        {
            case CliVerb.Install:
                Add(start, windows ? "-From" : "--from", layout.Folder);
                break;
            case CliVerb.Uninstall when command.RemoveData:
                Add(start, windows ? "-RemoveData" : "--remove-data");
                break;
            case CliVerb.Update when windows:
                // Windows cannot replace a program that runs, so the update gets a window of its own and this process ends.
                Add(start, "-WaitFor", processId.ToString(CultureInfo.InvariantCulture));
                start.UseShellExecute = true;
                break;
        }

        return start;
    }

    private static void Add(ProcessStartInfo start, params ReadOnlySpan<string> arguments)
    {
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
    }
}
