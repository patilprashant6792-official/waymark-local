using Waymark.Host.Cli;

namespace Waymark.Host.Updates;

/// <summary>
/// What the update notice tells the owner to run, in the words of the system Waymark runs on. The admin page opens on this computer only, so its system is
/// the owner's. The prompts are not named here: the updated copy has the new ones on its Setup page.
/// </summary>
/// <param name="Terminal">The program the commands are for.</param>
/// <param name="Commands">One per line, to be run in the cloned folder, or anywhere for the package.</param>
/// <param name="SwitchCommands">For a clone: the commands that put the package in its place. Null for a copy that came from the package.</param>
public sealed record UpdateGuide(string Terminal, string Commands, string? SwitchCommands)
{
    /// <summary>How a copy from the package is updated.</summary>
    public const string PackageCommand = PackageLayout.CommandName + " update";

    /// <summary>Installed with the waymark command, so there is no clone.</summary>
    public bool FromPackage => SwitchCommands is null;

    // ".\" works in PowerShell too, which does not run a file of the current folder by its name alone.
    public static UpdateGuide ForClone(bool windows) => new(
        TerminalOf(windows),
        windows ? @".\update.cmd" : "chmod +x update.sh\n./update.sh",
        $"dotnet tool install -g {PackageLayout.PackageId}\n{PackageLayout.CommandName} install");

    public static UpdateGuide ForPackage(bool windows) => new(TerminalOf(windows), PackageCommand, SwitchCommands: null);

    public static UpdateGuide ForThisComputer(PackageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return layout.InstalledPackage is null ? ForClone(OperatingSystem.IsWindows()) : ForPackage(OperatingSystem.IsWindows());
    }

    private static string TerminalOf(bool windows) => windows ? "Command Prompt" : "Terminal";
}
