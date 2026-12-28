namespace Waymark.Host.Cli;

/// <summary>
/// Where this program runs from: the folder of the .NET tool (the waymark command), an installed copy, or a build. It is read from files that are only
/// there in that layout, so nothing has to be passed along.
/// </summary>
/// <param name="Folder">The program's own folder.</param>
/// <param name="IsTool">It runs as the .NET tool: its commands work, and without one it explains itself instead of starting a server.</param>
/// <param name="InstalledPackage">The package version the install script wrote into an installed copy; null for a build of a clone.</param>
public sealed record PackageLayout(string Folder, bool IsTool, string? InstalledPackage)
{
    public const string PackageId = "Waymark.Local";
    public const string CommandName = "waymark";

    /// <summary>Every .NET tool package has this file beside its program. The install scripts leave it out of the installed copy.</summary>
    internal const string ToolFile = "DotnetToolSettings.xml";

    /// <summary>Written by scripts/waymark.sh and waymark.ps1; the name must stay the same in all three.</summary>
    internal const string InstalledPackageFile = "waymark.package";

    /// <summary>
    /// The folder of appsettings.json and wwwroot. A client starts --stdio in a folder of its own choice, so a published copy uses its own folder. Null for
    /// a build, which has no wwwroot beside it: the default, the project's folder, is right there.
    /// </summary>
    public string? ContentRoot => Directory.Exists(Path.Combine(Folder, "wwwroot")) ? Folder : null;

    public static PackageLayout ForThisProcess() => Read(AppContext.BaseDirectory);

    internal static PackageLayout Read(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var marker = Path.Combine(root, InstalledPackageFile);
        var version = File.Exists(marker) ? File.ReadAllText(marker).Trim() : null;
        return new PackageLayout(root, File.Exists(Path.Combine(root, ToolFile)), string.IsNullOrEmpty(version) ? null : version);
    }
}
