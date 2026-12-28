using Waymark.Host.Cli;

namespace Waymark.Host.Updates;

/// <summary>
/// What the update notice tells the owner to do, in the words of the system Waymark runs on. The admin page opens on this computer only, so its system is
/// the owner's. Paths are relative to the folder Waymark was cloned into, which the installed copy does not know; a copy installed from the package has no
/// such folder, so its prompts are on GitHub.
/// </summary>
/// <param name="Terminal">The program the commands are for.</param>
/// <param name="Commands">One per line, to be run in the cloned folder, or anywhere for the package.</param>
/// <param name="Prompt">The main prompt, for the owner's instructions in Claude.</param>
/// <param name="Skills">The folder of skills.</param>
/// <param name="Help">The file that says where each of them goes.</param>
/// <param name="FromPackage">Installed with the waymark command, so there is no clone.</param>
/// <param name="RepositoryUrl">Where the prompts of a package install are; null for a clone, or when the build does not say.</param>
public sealed record UpdateGuide(string Terminal, string Commands, string Prompt, string Skills, string Help, bool FromPackage = false, string? RepositoryUrl = null)
{
    // ".\" works in PowerShell too, which does not run a file of the current folder by its name alone.
    public static UpdateGuide For(bool windows) => windows
        ? new("Command Prompt", @".\update.cmd", @"prompts\expert-programmer.md", @"prompts\skills", @"prompts\README.md")
        : new("Terminal", "chmod +x update.sh\n./update.sh", "prompts/expert-programmer.md", "prompts/skills", "prompts/README.md");

    // The paths are those of the repository's web page, so they have the same slashes on every system.
    public static UpdateGuide ForPackage(bool windows, BuildSource? source) => For(windows: false) with
    {
        Terminal = For(windows).Terminal,
        Commands = PackageLayout.CommandName + " update",
        FromPackage = true,
        RepositoryUrl = source is null ? null : $"https://github.com/{source.Owner}/{source.Name}"
    };

    public static UpdateGuide ForThisComputer(PackageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return layout.InstalledPackage is null ? For(OperatingSystem.IsWindows()) : ForPackage(OperatingSystem.IsWindows(), BuildSource.ForThisProcess());
    }
}
