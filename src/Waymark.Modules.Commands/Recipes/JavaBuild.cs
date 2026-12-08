using System.Text.RegularExpressions;
using System.Xml.Linq;
using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>The wrapper a build root carries, read from its files.</summary>
/// <param name="Tool"><c>maven</c> or <c>gradle</c>.</param>
/// <param name="Kind"><c>gradle</c>, <c>maven-jar</c> or <c>maven-only-script</c>.</param>
/// <param name="JarPath">The wrapper jar, absolute; null when there is none.</param>
/// <param name="Version">The Maven or Gradle version of the distribution.</param>
/// <param name="WrapperVersion">The Maven wrapper's own version (<c>wrapperVersion</c>).</param>
public sealed record WrapperInfo(
    string Tool,
    string Kind,
    string? JarPath,
    string PropertiesPath,
    string? DistributionUrl,
    string? DistributionSha256,
    string? Version,
    string? WrapperVersion)
{
    public const string GradleKind = "gradle";
    public const string MavenJarKind = "maven-jar";
    public const string MavenScriptKind = "maven-only-script";
}

/// <summary>What a Java project is, from its files only.</summary>
/// <param name="Modules">Maven module folders relative to the build root, or Gradle project paths such as <c>:app</c>.</param>
/// <param name="Plugins">Maven <c>group:artifact</c> of every plugin in the POM chain and the modules; Gradle plugin ids of every build file.</param>
/// <param name="Extensions">The coordinates of <c>.mvn/extensions.xml</c>.</param>
/// <param name="MavenConfigLines">The non-empty lines of <c>.mvn/maven.config</c>, which Maven adds to its arguments itself.</param>
/// <param name="JvmConfigTokens">Maven: <c>.mvn/jvm.config</c>. Gradle: <c>org.gradle.jvmargs</c> of <c>gradle.properties</c>, which Gradle applies itself.</param>
/// <param name="HasBuildLogic">Build code kept in the workspace: <c>buildSrc</c>, an included build, an applied script, a Maven plugin module.</param>
public sealed record JavaBuildInfo(
    string Tool,
    string ProjectFolder,
    string BuildRoot,
    WrapperInfo? Wrapper,
    IReadOnlyList<string> Modules,
    IReadOnlyList<string> Profiles,
    IReadOnlyList<string> Plugins,
    int? JavaRelease,
    string? Framework,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<string> MavenConfigLines,
    IReadOnlyList<string> JvmConfigTokens,
    bool HasBuildLogic,
    bool UsesMavenLocal,
    bool HasInsecureRepository,
    bool HasBuildScan)
{
    /// <summary>The module of <see cref="ProjectFolder"/> within the build: its Maven folder or Gradle path, null for the build root.</summary>
    public string? ProjectModule => JavaBuild.ModuleOf(this);

    public bool HasPlugin(string idOrArtifact) =>
        Plugins.Any(p => string.Equals(p, idOrArtifact, StringComparison.Ordinal) || p.EndsWith(":" + idOrArtifact, StringComparison.Ordinal));
}

/// <summary>
/// Detects Maven or Gradle and reads what the typed Java commands need from the build files, never by running them: modules, profiles, plugins, the
/// wrapper, <c>.mvn</c> files and the flags the approval card shows.
/// </summary>
public static partial class JavaBuild
{
    private const int MaxModules = 500;
    private const int MaxFileChars = 2_000_000;

    private static readonly string[] BuildScanIds =
    [
        "com.gradle.develocity", "com.gradle.enterprise", "com.gradle.build-scan", "develocity-maven-extension", "gradle-enterprise-maven-extension",
    ];

    public static JavaBuildInfo Detect(RecipeContext c, string? toolOverride)
    {
        ArgumentNullException.ThrowIfNull(c);
        return Detect(c.Root, c.JavaProjectFolder(), toolOverride);
    }

    /// <summary>Reads the project of <paramref name="projectFolder"/> inside the workspace <paramref name="root"/>.</summary>
    /// <exception cref="ArgumentException">No Maven or Gradle build there, an Ant build, or a <paramref name="toolOverride"/> the folder does not have.</exception>
    public static JavaBuildInfo Detect(string root, string projectFolder, string? toolOverride)
    {
        var top = Path.GetFullPath(root);
        var folder = Path.GetFullPath(projectFolder);
        var tool = toolOverride ?? JavaBuildFiles.ToolOf(folder);
        if (tool == JavaBuildFiles.Ant)
        {
            throw new ArgumentException("This is an Ant build (build.xml). Waymark has no typed commands for Ant; use cmd_shell.");
        }

        if (tool is null)
        {
            throw new ArgumentException($"No pom.xml, build.gradle(.kts) or settings.gradle(.kts) was found in '{Shown(top, folder)}'. Name the project folder with option 'project'.");
        }

        if (tool == JavaBuildFiles.Maven && !File.Exists(Path.Combine(folder, "pom.xml")))
        {
            throw new ArgumentException($"Option 'tool' is maven, but '{Shown(top, folder)}' has no pom.xml.");
        }

        if (tool == JavaBuildFiles.Gradle && !GradleFileNames.Any(name => File.Exists(Path.Combine(folder, name))))
        {
            throw new ArgumentException($"Option 'tool' is gradle, but '{Shown(top, folder)}' has no Gradle build or settings file.");
        }

        var buildRoot = JavaPins.FindBuildRoot(top, folder, tool);
        var wrapper = ReadWrapper(buildRoot, tool);
        return tool == JavaBuildFiles.Maven ? ReadMaven(top, folder, buildRoot, wrapper) : ReadGradle(folder, buildRoot, wrapper);
    }

    private static readonly string[] GradleFileNames = ["build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts"];

    /// <summary>The wrapper of a build root, or null when it has no wrapper properties file.</summary>
    public static WrapperInfo? ReadWrapper(string buildRoot, string tool)
    {
        if (tool == JavaBuildFiles.Gradle)
        {
            var properties = Path.Combine(buildRoot, "gradle", "wrapper", "gradle-wrapper.properties");
            if (!File.Exists(properties))
            {
                return null;
            }

            var values = ReadProperties(properties);
            var jar = Path.Combine(buildRoot, "gradle", "wrapper", "gradle-wrapper.jar");
            return new WrapperInfo(
                tool,
                WrapperInfo.GradleKind,
                File.Exists(jar) ? jar : null,
                properties,
                values.GetValueOrDefault("distributionUrl"),
                values.GetValueOrDefault("distributionSha256Sum"),
                JavaPins.ToolVersion(buildRoot, tool),
                null);
        }

        var mavenProperties = Path.Combine(buildRoot, ".mvn", "wrapper", "maven-wrapper.properties");
        if (!File.Exists(mavenProperties))
        {
            return null;
        }

        var maven = ReadProperties(mavenProperties);
        var mavenJar = Path.Combine(buildRoot, ".mvn", "wrapper", "maven-wrapper.jar");
        var onlyScript = string.Equals(maven.GetValueOrDefault("distributionType"), "only-script", StringComparison.OrdinalIgnoreCase) || !File.Exists(mavenJar);
        return new WrapperInfo(
            tool,
            onlyScript ? WrapperInfo.MavenScriptKind : WrapperInfo.MavenJarKind,
            onlyScript ? null : mavenJar,
            mavenProperties,
            maven.GetValueOrDefault("distributionUrl"),
            maven.GetValueOrDefault("distributionSha256Sum"),
            JavaPins.ToolVersion(buildRoot, tool),
            maven.GetValueOrDefault("wrapperVersion"));
    }

    internal static string? ModuleOf(JavaBuildInfo info)
    {
        var relative = Path.GetRelativePath(info.BuildRoot, info.ProjectFolder).Replace('\\', '/');
        if (relative == ".")
        {
            return null;
        }

        return info.Tool == JavaBuildFiles.Gradle ? ":" + relative.Replace('/', ':') : relative;
    }

    private static JavaBuildInfo ReadMaven(string top, string folder, string buildRoot, WrapperInfo? wrapper)
    {
        var modules = new List<string>();
        var poms = new List<(string Folder, PomModel Pom, string Text)>();
        CollectMavenModules(buildRoot, buildRoot, modules, poms, 0);

        // The project's own POM and its parents inside the workspace, when the project is not part of the reactor read above.
        for (var current = folder; current is not null && JavaBuildFiles.IsInside(top, current); current = Path.GetDirectoryName(current))
        {
            if (poms.Any(p => string.Equals(p.Folder, current, Waymark.Core.Platform.PathComparisons.Comparison)))
            {
                continue;
            }

            var text = JavaBuildFiles.ReadText(Path.Combine(current, "pom.xml"), MaxFileChars);
            if (text is not null && MavenPom.Parse(text) is { } pom)
            {
                poms.Add((current, pom, text));
            }
        }

        var profiles = poms.SelectMany(p => p.Pom.Profiles).Select(p => p.Id).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var plugins = poms.SelectMany(p => p.Pom.Plugins)
            .Select(p => $"{p.GroupId ?? "org.apache.maven.plugins"}:{p.ArtifactId}")
            .Concat(poms.SelectMany(p => PluginManagementArtifacts(p.Text)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var mvn = Path.Combine(buildRoot, ".mvn");
        var extensions = ReadExtensions(Path.Combine(mvn, "extensions.xml"));
        var configLines = (JavaBuildFiles.ReadText(Path.Combine(mvn, "maven.config"), 100_000) ?? string.Empty)
            .Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#')).ToList();
        var jvmTokens = Tokens(JavaBuildFiles.ReadText(Path.Combine(mvn, "jvm.config"), 100_000));
        var texts = poms.Select(p => p.Text).ToList();
        var pins = JavaPins.Read(top, folder, MavenLocations.DefaultPomSource(), new NullJavaDepsCache(), CancellationToken.None);
        return new JavaBuildInfo(
            JavaBuildFiles.Maven,
            folder,
            buildRoot,
            wrapper,
            modules,
            profiles,
            plugins,
            ParseRelease(pins?.JavaRelease),
            pins?.Framework,
            extensions,
            configLines,
            jvmTokens,
            poms.Any(p => string.Equals(p.Pom.Packaging, "maven-plugin", StringComparison.Ordinal)),
            texts.Any(text => RepositoryUrls(text).Any(url => url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))),
            texts.Any(text => RepositoryUrls(text).Any(url => url.StartsWith("http:", StringComparison.OrdinalIgnoreCase))),
            extensions.Any(e => BuildScanIds.Any(id => e.Contains(id, StringComparison.Ordinal))));
    }

    private static void CollectMavenModules(string buildRoot, string folder, List<string> modules, List<(string, PomModel, string)> poms, int depth)
    {
        if (depth > 8 || modules.Count >= MaxModules)
        {
            return;
        }

        var text = JavaBuildFiles.ReadText(Path.Combine(folder, "pom.xml"), MaxFileChars);
        if (text is null || MavenPom.Parse(text) is not { } pom)
        {
            return;
        }

        poms.Add((folder, pom, text));
        foreach (var module in pom.Modules.Concat(pom.Profiles.SelectMany(p => p.Modules)).Distinct(StringComparer.Ordinal))
        {
            var child = Path.GetFullPath(Path.Combine(folder, module.Trim()));
            if (!JavaBuildFiles.IsInside(buildRoot, child) || !Directory.Exists(child))
            {
                continue;
            }

            var relative = Path.GetRelativePath(buildRoot, child).Replace('\\', '/');
            if (!modules.Contains(relative, StringComparer.Ordinal))
            {
                modules.Add(relative);
                CollectMavenModules(buildRoot, child, modules, poms, depth + 1);
            }
        }
    }

    private static JavaBuildInfo ReadGradle(string folder, string buildRoot, WrapperInfo? wrapper)
    {
        var settingsPath = new[] { "settings.gradle.kts", "settings.gradle" }.Select(n => Path.Combine(buildRoot, n)).FirstOrDefault(File.Exists);
        var settingsText = settingsPath is null ? null : JavaBuildFiles.ReadText(settingsPath, MaxFileChars);
        var settings = settingsText is null ? new GradleSettings(null, [], []) : GradleBuildText.ReadSettings(settingsText);
        var gradleProperties = ReadProperties(Path.Combine(buildRoot, "gradle.properties"));
        var modules = settings.Includes.Take(MaxModules).ToList();

        var folders = new List<string> { buildRoot };
        folders.AddRange(modules.Select(m => Path.Combine(buildRoot, Path.Combine(m.Trim(':').Split(':')))));
        if (!folders.Contains(folder, StringComparer.Ordinal))
        {
            folders.Add(folder);
        }

        var builds = new List<(GradleBuild Build, string Text)>();
        foreach (var candidate in folders)
        {
            var path = new[] { "build.gradle.kts", "build.gradle" }.Select(n => Path.Combine(candidate, n)).FirstOrDefault(File.Exists);
            var text = path is null ? null : JavaBuildFiles.ReadText(path, MaxFileChars);
            if (text is not null)
            {
                builds.Add((GradleBuildText.ReadBuild(text, gradleProperties), text));
            }
        }

        var plugins = builds.SelectMany(b => b.Build.Plugins).Select(p => p.Id).Distinct(StringComparer.Ordinal).ToList();
        var allText = (settingsText ?? string.Empty) + "\n" + string.Join('\n', builds.Select(b => b.Text));
        var pins = JavaPins.Read(buildRoot, folder, MavenLocations.DefaultPomSource(), new NullJavaDepsCache(), CancellationToken.None);
        var release = ParseRelease(pins?.JavaRelease) ?? builds.Select(b => ParseRelease(b.Build.JavaRelease)).FirstOrDefault(r => r is not null);
        return new JavaBuildInfo(
            JavaBuildFiles.Gradle,
            folder,
            buildRoot,
            wrapper,
            modules,
            [],
            plugins,
            release,
            pins?.Framework,
            [],
            [],
            Tokens(gradleProperties.GetValueOrDefault("org.gradle.jvmargs")),
            Directory.Exists(Path.Combine(buildRoot, "buildSrc")) || settings.IncludedBuilds.Count > 0 || builds.Any(b => b.Build.AppliesScripts),
            builds.Any(b => b.Build.UsesMavenLocal),
            builds.Any(b => b.Build.HasInsecureRepository),
            BuildScanIds.Any(id => allText.Contains(id, StringComparison.Ordinal)));
    }

    private static IReadOnlyList<string> ReadExtensions(string path)
    {
        var text = JavaBuildFiles.ReadText(path, 200_000);
        var document = text is null ? null : MavenPom.LoadSafe(text, 200_000);
        if (document?.Root is null)
        {
            return [];
        }

        return document.Root.Descendants().Where(e => e.Name.LocalName == "extension")
            .Select(e => $"{Child(e, "groupId")}:{Child(e, "artifactId")}:{Child(e, "version")}")
            .Take(50)
            .ToList();
    }

    private static IEnumerable<string> PluginManagementArtifacts(string pomText)
    {
        var document = MavenPom.LoadSafe(pomText);
        if (document?.Root is null)
        {
            return [];
        }

        return document.Root.Descendants().Where(e => e.Name.LocalName == "pluginManagement")
            .SelectMany(e => e.Descendants().Where(p => p.Name.LocalName == "plugin"))
            .Select(p => $"{Child(p, "groupId") ?? "org.apache.maven.plugins"}:{Child(p, "artifactId")}")
            .ToList();
    }

    private static string? Child(XElement element, string name) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

    private static IReadOnlyDictionary<string, string> ReadProperties(string path)
    {
        var text = JavaBuildFiles.ReadText(path, 200_000);
        return text is null ? new Dictionary<string, string>() : JavaProperties.Parse(text);
    }

    private static List<string> Tokens(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(t => !t.StartsWith('#')).Take(200).ToList();

    /// <summary>A release such as <c>21</c>, <c>17</c>, <c>1.8</c> or <c>JavaVersion.VERSION_17</c> as a major version.</summary>
    public static int? ParseRelease(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = ReleaseRegex().Match(value);
        if (!match.Success)
        {
            return null;
        }

        var major = int.Parse(match.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (major == 1 && match.Groups["minor"].Success)
        {
            major = int.Parse(match.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        return major is >= 5 and <= 99 ? major : null;
    }

    private static string Shown(string root, string folder)
    {
        var relative = Path.GetRelativePath(root, folder).Replace('\\', '/');
        return relative == "." ? "the workspace folder" : relative;
    }

    [GeneratedRegex(@"(?<major>\d{1,2})(?:[._](?<minor>\d{1,2}))?", RegexOptions.None, 100)]
    private static partial Regex ReleaseRegex();

    private static List<string> RepositoryUrls(string pomText)
    {
        try
        {
            return RepositoryUrlRegex().Matches(pomText).Select(m => m.Groups["url"].Value).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"<repository>[\s\S]{0,2000}?<url>\s*(?<url>[^<\s]{1,500})\s*</url>", RegexOptions.None, 200)]
    private static partial Regex RepositoryUrlRegex();
}
