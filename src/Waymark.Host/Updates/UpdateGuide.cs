namespace Waymark.Host.Updates;

/// <summary>
/// What the update notice tells the owner to do, in the words of the system Waymark runs on. The admin page opens on this computer only, so its system is
/// the owner's. Paths are relative to the folder Waymark was cloned into, which the installed copy does not know.
/// </summary>
/// <param name="Terminal">The program the commands are for.</param>
/// <param name="Commands">One per line, to be run in the cloned folder.</param>
/// <param name="Prompt">The main prompt, for the owner's instructions in Claude.</param>
/// <param name="Skills">The folder of skills.</param>
/// <param name="Help">The file that says where each of them goes.</param>
public sealed record UpdateGuide(string Terminal, string Commands, string Prompt, string Skills, string Help)
{
    public static UpdateGuide ForThisComputer { get; } = For(OperatingSystem.IsWindows());

    // ".\" works in PowerShell too, which does not run a file of the current folder by its name alone.
    public static UpdateGuide For(bool windows) => windows
        ? new("Command Prompt", @".\update.cmd", @"prompts\expert-programmer.md", @"prompts\skills", @"prompts\README.md")
        : new("Terminal", "chmod +x update.sh\n./update.sh", "prompts/expert-programmer.md", "prompts/skills", "prompts/README.md");
}
