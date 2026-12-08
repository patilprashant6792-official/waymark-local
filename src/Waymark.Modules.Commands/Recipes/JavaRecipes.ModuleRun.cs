using System.Text.RegularExpressions;
using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>Whether a Maven module can run on its own, apart from its reactor.</summary>
public sealed partial class JavaRecipes
{
    /// <summary>
    /// Why a Maven module cannot run on its own, or null when it can (RN3). A reactor versioned with a CI-friendly property (<c>${revision}</c>,
    /// <c>${sha1}</c>, <c>${changelist}</c>) and no flatten-maven-plugin installs POMs that still say <c>${revision}</c>, so Maven cannot read a
    /// sibling module from ~/.m2, and with -am the run goal fails in the parent. Such a module runs from its packaged jar instead.
    /// </summary>
    internal static string? CiFriendlyModuleRun(Common common, string workspaceRoot, CancellationToken ct)
    {
        if (common.Module is null || common.Info.HasPlugin("flatten-maven-plugin"))
        {
            return null;
        }

        var moduleFolder = Path.Combine(common.Info.BuildRoot, common.Module.Trim('/').Replace('/', Path.DirectorySeparatorChar));
        var pomPath = Path.Combine(moduleFolder, "pom.xml");
        var text = JavaBuildFiles.ReadText(pomPath, 2_000_000);
        var pom = text is null ? null : MavenPom.Parse(text);
        var parentVersion = pom?.Parent?.Version;
        if (pom is null || parentVersion is null || !CiFriendlyVersion().IsMatch(parentVersion))
        {
            return null;
        }

        var repository = Path.Combine(common.UserHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".m2", "repository");
        MavenProject? project = null;
        try
        {
            project = MavenResolver.Resolve(pomPath, common.Info.BuildRoot, new LocalRepositoryPomSource(repository), new MavenLimits(), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            // The jar name is then shown with placeholders.
        }

        var artifact = project?.ArtifactId ?? pom.ArtifactId ?? common.Module;
        var version = project?.Version is { } v && !v.Contains("${", StringComparison.Ordinal) ? v : "<version>";
        var jar = $"{Path.GetRelativePath(workspaceRoot, moduleFolder).Replace('\\', '/')}/target/{artifact}-{version}.jar";
        return $"Module '{common.Module}' cannot run on its own: this build's version is {parentVersion} and no flatten-maven-plugin rewrites it, so the POMs " +
            $"installed in ~/.m2 keep {parentVersion} and Maven cannot read the modules it uses. Build it, then run its jar: java_build with goal package " +
            $"and module '{common.Module}', then java_run with kind jar and jar '{jar}' (relative to the workspace).";
    }

    [GeneratedRegex(@"\$\{(?:revision|sha1|changelist)\}", RegexOptions.None, 200)]
    private static partial Regex CiFriendlyVersion();
}
