using Waymark.Core.Platform;
using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>
/// How a Java build tool is started: the JDK's java, the arguments, a short display and the JVM options that were left out.
/// Maven and Gradle start as <c>java</c> plus the launcher class their own scripts would start, never through <c>mvnw</c>, <c>gradlew</c>, <c>mvn</c> or
/// <c>gradle</c>: a script is project text a shell interprets, so starting it would run whatever the repository put there before any check could see it.
/// The argument lists mirror the scripts of Gradle 8 and 9 and Maven 3.9 and 4; a layout that is not recognised is refused with its name, never run.
/// </summary>
public sealed record JavaLaunch(string JavaPath, IReadOnlyList<string> Arguments, string Display, IReadOnlyList<string> DroppedJvmOptions)
{
    public const string GradleWrapperMain = "org.gradle.wrapper.GradleWrapperMain";
    public const string GradleMain = "org.gradle.launcher.GradleMain";
    public const string MavenWrapperMain = "org.apache.maven.wrapper.MavenWrapperMain";
    public const string ClassworldsLauncher = "org.codehaus.plexus.classworlds.launcher.Launcher";
    public const string Maven4MainClass = "org.apache.maven.cling.MavenCling";

    /// <summary>Arguments no Java action ever passes: other settings files, init scripts, build scans and debug modes.</summary>
    public static readonly IReadOnlyList<string> Forbidden =
    [
        "-s", "--settings", "-gs", "--global-settings", "--init-script", "-I", "--scan", "-X", "--debug", "--debug-jvm", "-Dmaven.ext.class.path",
        "-Djava.system.class.loader",
    ];

    private static readonly string[] GradleClientOptions = ["-Xmx64m", "-Xms64m"];

    /// <param name="installedToolHome">The installed Maven or Gradle home, used when there is no wrapper (or a Maven script-only wrapper that never ran).</param>
    /// <exception cref="ArgumentException">The wrapper or tool home has a layout that is not recognised, or no tool is installed.</exception>
    public static JavaLaunch Build(JavaBuildInfo info, JdkInfo jdk, IReadOnlyList<string> toolArguments, string? userHome, string? installedToolHome = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(jdk);
        ArgumentNullException.ThrowIfNull(toolArguments);
        foreach (var argument in toolArguments)
        {
            if (IsForbidden(argument))
            {
                throw new InvalidOperationException($"A Java action built the forbidden argument '{argument}'.");
            }
        }

        return info.Tool == JavaBuildFiles.Gradle
            ? Gradle(info, jdk, toolArguments, installedToolHome)
            : Maven(info, jdk, toolArguments, userHome, installedToolHome);
    }

    public static bool IsForbidden(string argument) =>
        Forbidden.Any(f => string.Equals(argument, f, StringComparison.Ordinal)
            || (f.StartsWith("--", StringComparison.Ordinal) && argument.StartsWith(f + "=", StringComparison.Ordinal))
            || (f.StartsWith("-D", StringComparison.Ordinal) && argument.StartsWith(f, StringComparison.Ordinal)));

    private static JavaLaunch Gradle(JavaBuildInfo info, JdkInfo jdk, IReadOnlyList<string> toolArguments, string? installedToolHome)
    {
        var arguments = new List<string>(GradleClientOptions);
        string label;
        if (info.Wrapper is { } wrapper)
        {
            var jar = wrapper.JarPath ?? throw new ArgumentException(
                "The Gradle wrapper has no gradle/wrapper/gradle-wrapper.jar. Restore it (git) or run the wrapper once by hand; Waymark never starts gradlew.");
            arguments.AddRange(["-Dorg.gradle.appname=gradlew", "-classpath", jar, GradleWrapperMain]);
            label = "gradle wrapper" + (wrapper.Version is null ? string.Empty : " " + wrapper.Version);
        }
        else
        {
            var home = installedToolHome ?? throw new ArgumentException(
                "This Gradle build has no wrapper and no installed Gradle was found (GRADLE_HOME, gradle on PATH, Homebrew, SDKMAN). Install Gradle or add a wrapper.");
            var launcher = FirstFile(Path.Combine(home, "lib"), "gradle-gradle-cli-main-*.jar") ?? FirstFile(Path.Combine(home, "lib"), "gradle-launcher-*.jar")
                ?? throw new ArgumentException($"The Gradle home '{home}' has a layout Waymark does not recognise (no lib/gradle-launcher-*.jar or lib/gradle-gradle-cli-main-*.jar), so it was not started.");
            arguments.AddRange(["-Dorg.gradle.appname=gradle", "-classpath", launcher, GradleMain]);
            label = "gradle (" + home + ")";
        }

        arguments.AddRange(["--no-daemon", "--console=plain"]);
        arguments.AddRange(toolArguments);
        return new JavaLaunch(jdk.JavaPath, arguments, DisplayOf(label, toolArguments, jdk), []);
    }

    private static JavaLaunch Maven(JavaBuildInfo info, JdkInfo jdk, IReadOnlyList<string> toolArguments, string? userHome, string? installedToolHome)
    {
        var (kept, dropped) = JvmConfigFilter.Filter(info.JvmConfigTokens);
        var arguments = new List<string>(kept);
        string label;
        if (info.Wrapper is { Kind: WrapperInfo.MavenJarKind, JarPath: { } jar } wrapper)
        {
            arguments.AddRange([$"-Dmaven.multiModuleProjectDirectory={info.BuildRoot}", "-classpath", jar, MavenWrapperMain]);
            label = "maven wrapper" + (wrapper.Version is null ? string.Empty : " " + wrapper.Version);
        }
        else
        {
            var unpacked = info.Wrapper is { Kind: WrapperInfo.MavenScriptKind } scriptOnly
                ? JavaToolHomes.FindWrapperDistribution(userHome, scriptOnly.DistributionUrl)
                : null;
            var home = unpacked ?? installedToolHome ?? throw new ArgumentException(info.Wrapper is null
                ? "This Maven build has no wrapper and no installed Maven was found (MAVEN_HOME, mvn on PATH, Homebrew, SDKMAN). Install Maven or add a wrapper."
                : "The Maven wrapper is script-only and its distribution is not unpacked under ~/.m2/wrapper/dists yet, and no installed Maven was found. Run the wrapper once by hand (./mvnw -v), then try again; Waymark never starts mvnw.");
            arguments.AddRange(MavenHomeArguments(home, info.BuildRoot));
            label = unpacked is not null ? "maven wrapper distribution" + (info.Wrapper?.Version is { } v ? " " + v : string.Empty) : "maven (" + home + ")";
        }

        arguments.AddRange(["-B", "-ntp"]);
        arguments.AddRange(toolArguments);
        return new JavaLaunch(jdk.JavaPath, arguments, DisplayOf(label, toolArguments, jdk), dropped);
    }

    /// <summary>What <c>bin/mvn</c> passes to java for a Maven home: the class-worlds jar, <c>m2.conf</c>, the home and the project directory.</summary>
    public static IReadOnlyList<string> MavenHomeArguments(string home, string buildRoot)
    {
        var classworlds = FirstFile(Path.Combine(home, "boot"), "plexus-classworlds-*.jar");
        var conf = Path.Combine(home, "bin", "m2.conf");
        if (classworlds is null || !File.Exists(conf))
        {
            throw new ArgumentException($"The Maven home '{home}' has a layout Waymark does not recognise (no boot/plexus-classworlds-*.jar or bin/m2.conf), so it was not started.");
        }

        var arguments = new List<string> { "-classpath", classworlds, $"-Dclassworlds.conf={conf}", $"-Dmaven.home={home}" };

        // Maven 4's m2.conf names its main class through a property its script sets.
        var confText = JavaBuildFiles.ReadText(conf, 100_000) ?? string.Empty;
        if (confText.Contains("${maven.mainClass}", StringComparison.Ordinal))
        {
            arguments.Add($"-Dmaven.mainClass={Maven4MainClass}");
        }

        arguments.Add($"-Dmaven.multiModuleProjectDirectory={buildRoot}");
        arguments.Add(ClassworldsLauncher);
        return arguments;
    }

    private static string DisplayOf(string label, IReadOnlyList<string> toolArguments, JdkInfo jdk) =>
        $"{label} {string.Join(' ', toolArguments)} (JDK {jdk.Version})".Replace("  ", " ", StringComparison.Ordinal);

    private static string? FirstFile(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern).Order(StringComparer.Ordinal).FirstOrDefault() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
