using Waymark.Core.Platform;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Policy;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>
/// Turns a Java action (java_*) and its checked options into a command plan. Maven or Gradle is detected from files; the build tool is started as the
/// chosen JDK's java plus its launcher class (<see cref="JavaLaunch"/>), never through a script; every value is matched against an allow-list; a module,
/// profile, plugin or task must be declared by the build; and the approval card lists what in the project can change what runs.
/// </summary>
public sealed partial class JavaRecipes(ExecutableLocator executables, ProcessRunner runner, WrapperChecksums checksums, JavaDepsCache depsCache)
{
    public static readonly IReadOnlyList<string> Actions =
    [
        "java_info", "java_deps", "java_resolve", "java_build", "java_clean", "java_test", "java_lint", "java_format", "java_task", "java_run",
    ];

    private const string NoJdkHint = "Install a JDK (for example Eclipse Temurin) or set JAVA_HOME, and try again.";

    /// <summary>What every Java action needs: the project, the JDK chosen for it and the shared options.</summary>
    internal sealed record Common(
        JavaBuildInfo Info,
        JdkInfo Jdk,
        string? Module,
        bool Offline,
        IReadOnlyList<string> Profiles,
        string? ToolHome,
        string? UserHome)
    {
        public bool IsGradle => Info.Tool == JavaBuildFiles.Gradle;
    }

    public static bool Handles(string action) => Actions.Contains(action, StringComparer.Ordinal);

    public async Task<CommandPlan> PlanAsync(string action, RecipeContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var plan = action switch
        {
            "java_info" => Info(context),
            "java_deps" => await DepsAsync(context, ct).ConfigureAwait(false),
            "java_resolve" => await ResolveAsync(context, ct).ConfigureAwait(false),
            "java_build" => await BuildAsync(context, ct).ConfigureAwait(false),
            "java_clean" => await CleanAsync(context, ct).ConfigureAwait(false),
            "java_test" => await TestAsync(context, ct).ConfigureAwait(false),
            "java_lint" => await LintAsync(context, ct).ConfigureAwait(false),
            "java_format" => await FormatAsync(context, ct).ConfigureAwait(false),
            "java_task" => await TaskOrGoalAsync(context, ct).ConfigureAwait(false),
            "java_run" => await RunAsync(context, ct).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unknown Java action '{action}'. Actions: {string.Join(", ", Actions)}."),
        };
        context.Options.EnsureNoUnknown();
        return plan;
    }

    /// <summary>The JDKs of this computer; a seam for tests.</summary>
    internal Func<string?, IReadOnlyList<JdkInfo>> FindJdks { get; init; } = home => JdkHomes.Find(home, Environment.GetEnvironmentVariable);

    /// <summary>The user's home folder; a seam for tests.</summary>
    internal string? UserHome { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal Common ReadCommon(RecipeContext c)
    {
        var tool = c.Options.OneOf("tool", JavaBuildFiles.Maven, JavaBuildFiles.Gradle);
        var info = JavaBuild.Detect(c, tool);
        var module = ReadModule(c, info);
        var requested = ReadJdk(c);
        var offline = c.Options.Flag("offline");
        var profiles = ReadProfiles(c, info);
        var (jdk, toolHome) = ChooseJdk(info, requested);
        return new Common(info, jdk, module, offline, profiles, toolHome, UserHome);
    }

    /// <summary>Option <c>jdk</c>: a major version from 8 to 99, given as a number (21) or a string ("21").</summary>
    internal static int? ReadJdk(RecipeContext c)
    {
        try
        {
            return c.Options.Number("jdk", 8, 99);
        }
        catch (ArgumentException)
        {
            var text = c.Options.Token("jdk", RecipeRules.JdkMajor(), "a JDK major version from 8 to 99, such as 17 or 21");
            return text is null ? null : int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private (JdkInfo Jdk, string? ToolHome) ChooseJdk(JavaBuildInfo info, int? requested)
    {
        var (minimum, maximum, _) = Requirements(info, out var installedHome);
        var found = FindJdks(UserHome);
        if (found.Count == 0)
        {
            throw new ArgumentException(
                "No JDK was found (JAVA_HOME, java on PATH, ~/.gradle/jdks, SDKMAN, asdf, ~/.jdks and the system JDK folders were searched). " + NoJdkHint);
        }

        var (jdk, error) = JdkHomes.Choose(found, info.JavaRelease, minimum, maximum, requested);
        return jdk is null ? throw new ArgumentException(error ?? "No installed JDK fits this project.") : (jdk, installedHome);
    }

    private (int Minimum, int? Maximum, JavaToolRun Run) Requirements(JavaBuildInfo info) => Requirements(info, out _);

    /// <summary>
    /// The JDK range for the tool that will really run (a wrapper's version, else the installed tool's own version read from its home), raised to the
    /// framework's minimum when the project sets no release, so a Gradle 9 or Spring Boot 4 build never gets JDK 8 or 11.
    /// </summary>
    private (int Minimum, int? Maximum, JavaToolRun Run) Requirements(JavaBuildInfo info, out string? installedHome)
    {
        var needsInstalled = info.Wrapper is null || info.Wrapper.Kind == WrapperInfo.MavenScriptKind;
        installedHome = needsInstalled ? JavaToolHomes.Find(info.Tool, UserHome, Environment.GetEnvironmentVariable, executables.Find) : null;
        var run = JavaToolHomes.Resolve(info, UserHome, installedHome);
        var (minimum, maximum) = JavaToolRequirements.For(info.Tool, run.Version);
        if (info.JavaRelease is null && JavaToolRequirements.FrameworkMinimum(info.Framework) is { } frameworkMinimum)
        {
            minimum = Math.Max(minimum, frameworkMinimum);
        }

        return (minimum, maximum, run);
    }

    /// <summary>The tool line of java_info: which Maven or Gradle runs, and where it comes from.</summary>
    internal static string ToolText(JavaBuildInfo info, JavaToolRun run)
    {
        var name = info.Tool == JavaBuildFiles.Gradle ? "Gradle" : "Maven";
        var version = run.Version is null ? name : $"{name} {run.Version}";
        return run switch
        {
            { FromWrapper: true, Home: null } => $"{version} from the wrapper",
            { FromWrapper: true } => $"{version} the wrapper already unpacked at {run.Home}",
            { Home: not null } => $"installed {version} at {run.Home}",
            _ => $"installed {name} not found (set {(info.Tool == JavaBuildFiles.Gradle ? "GRADLE_HOME" : "MAVEN_HOME")} or put it on PATH)",
        };
    }

    private static string? ReadModule(RecipeContext c, JavaBuildInfo info)
    {
        var module = c.Options.Token("module", RecipeRules.JavaModule(), "a Maven module folder or a Gradle project path such as :app");
        if (module is null)
        {
            return info.ProjectModule;
        }

        var normalised = info.Tool == JavaBuildFiles.Gradle
            ? ":" + module.Trim(':').Replace('/', ':')
            : module.Trim('/').Replace(':', '/');
        if (!info.Modules.Contains(normalised, StringComparer.Ordinal))
        {
            var known = info.Modules.Count == 0 ? "none" : string.Join(", ", info.Modules.Take(30));
            throw new ArgumentException($"Option 'module': '{module}' is not a module of this build. Modules: {known}.");
        }

        return normalised;
    }

    private static IReadOnlyList<string> ReadProfiles(RecipeContext c, JavaBuildInfo info)
    {
        var profiles = c.Options.List("profiles", 10, 60);
        if (profiles.Count == 0)
        {
            return [];
        }

        if (info.Tool != JavaBuildFiles.Maven)
        {
            throw new ArgumentException("Option 'profiles' is for Maven builds only.");
        }

        foreach (var profile in profiles)
        {
            if (!RecipeRules.MavenProfile().IsMatch(profile))
            {
                throw new ArgumentException($"Option 'profiles': '{profile}' is not a profile id (letters, digits, '.', '_' and '-').");
            }

            if (!info.Profiles.Contains(profile, StringComparer.Ordinal))
            {
                var known = info.Profiles.Count == 0 ? "none" : string.Join(", ", info.Profiles.Take(30));
                throw new ArgumentException($"Option 'profiles': '{profile}' is not declared in the POMs of this build. Profiles: {known}.");
            }
        }

        return profiles;
    }

    /// <summary>The arguments every Maven or Gradle action shares, before its goals or tasks.</summary>
    /// <param name="alsoMake">
    /// Maven: add <c>-am</c> so the modules the named one depends on are built in the same reactor. A run goal (spring-boot:run, exec:java) must not:
    /// with <c>-am</c> Maven runs the goal in every upstream module too, and a library module has nothing to run, so the run fails.
    /// </param>
    internal static List<string> SharedArguments(Common common, bool alsoMake = true)
    {
        var arguments = new List<string>();
        if (common.IsGradle)
        {
            if (common.Offline)
            {
                arguments.Add("--offline");
            }

            if (common.Info.Plugins.Any(p => p.StartsWith("org.jetbrains.kotlin", StringComparison.Ordinal) || p.StartsWith("kotlin", StringComparison.Ordinal)))
            {
                arguments.Add("-Pkotlin.compiler.execution.strategy=in-process");
            }

            return arguments;
        }

        if (common.Offline)
        {
            arguments.Add("-o");
        }

        if (common.Profiles.Count > 0)
        {
            arguments.Add("-P");
            arguments.Add(string.Join(',', common.Profiles));
        }

        if (common.Module is not null)
        {
            arguments.AddRange(alsoMake ? ["-pl", common.Module, "-am"] : ["-pl", common.Module]);
        }

        return arguments;
    }

    /// <summary>A Gradle task for the chosen module: <c>:app:build</c>; the task as given when there is no module.</summary>
    internal static string GradleTask(Common common, string task) =>
        common.Module is null || task.StartsWith(':') ? task : $"{common.Module}:{task}";

    internal async Task<CommandPlan> MakeAsync(
        RecipeContext c,
        Common common,
        string operation,
        IReadOnlyList<string> toolArguments,
        int defaultMinutes,
        int maxMinutes,
        CancellationToken ct)
    {
        var launch = JavaLaunch.Build(common.Info, common.Jdk, toolArguments, common.UserHome, common.ToolHome);
        var run = JavaToolHomes.Resolve(common.Info, common.UserHome, common.ToolHome);
        var risks = await JavaRiskFlags.ForAsync(common.Info, launch, common.Jdk, checksums, common.UserHome, ct, run).ConfigureAwait(false);
        var minutes = c.Options.Number("timeoutMinutes", 1, maxMinutes) ?? defaultMinutes;
        return new CommandPlan(operation, "java", launch.Arguments, TimeSpan.FromMinutes(minutes), null, launch.Display, common.Jdk.JavaPath, common.Info.BuildRoot)
        {
            Risks = risks,
            Environment = EnvironmentOf(common.Jdk),
        };
    }

    /// <summary>JAVA_HOME of the chosen JDK, so a forked compiler, test JVM or toolchain lookup uses it too; Quarkus is asked not to send analytics.</summary>
    internal static IReadOnlyDictionary<string, string> EnvironmentOf(JdkInfo jdk) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["JAVA_HOME"] = jdk.Home,
            ["QUARKUS_ANALYTICS_DISABLED"] = "true",
        };

    private CommandPlan Info(RecipeContext c)
    {
        var tool = c.Options.OneOf("tool", JavaBuildFiles.Maven, JavaBuildFiles.Gradle);
        var requestedJdk = ReadJdk(c);
        var info = JavaBuild.Detect(c, tool);
        var relative = Path.GetRelativePath(c.Root, info.BuildRoot).Replace('\\', '/');
        return new CommandPlan(
            "java.info",
            "waymark",
            [],
            TimeSpan.FromMinutes(2),
            async (write, stop) =>
            {
                var found = FindJdks(UserHome);
                write($"build    {(info.Tool == JavaBuildFiles.Gradle ? "Gradle" : "Maven")} at {(relative == "." ? "the workspace folder" : relative)}\n");
                write($"wrapper  {WrapperText(info.Wrapper)}\n");
                write($"java     release {info.JavaRelease?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "not set"}{(info.Framework is null ? string.Empty : ", " + info.Framework)}\n");
                write($"modules  {(info.Modules.Count == 0 ? "none" : string.Join(", ", info.Modules.Take(20)))}\n");
                if (info.Profiles.Count > 0)
                {
                    write($"profiles {string.Join(", ", info.Profiles.Take(20))}\n");
                }

                write($"JAVA_HOME {Environment.GetEnvironmentVariable("JAVA_HOME") ?? "not set"}\n");
                write(JdksText(found, NoJdkHint));
                var (minimum, maximum, run) = Requirements(info);
                write($"tool     {ToolText(info, run)}\n");
                var requested = requestedJdk;
                var (jdk, error) = JdkHomes.Choose(found, info.JavaRelease, minimum, maximum, requested);
                if (jdk is null)
                {
                    write($"chosen   none: {error}\n");
                    return 0;
                }

                write($"chosen   {jdk.Version} at {jdk.Home}\n");
                var (code, output) = await runner.CaptureAsync(jdk.JavaPath, ["-version"], TimeSpan.FromSeconds(20), stop).ConfigureAwait(false);
                var first = output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "(no output)";
                write(code == 0 ? $"java -version  {first}\n" : $"java -version  could not run: {first}\n");
                return 0;
            },
            "check the JDKs on this computer and the Java build of the project",
            null,
            info.BuildRoot);
    }

    private static string WrapperText(WrapperInfo? wrapper) => wrapper switch
    {
        null => "none (the installed tool runs)",
        { Kind: WrapperInfo.MavenScriptKind } => $"Maven wrapper, script-only{(wrapper.Version is null ? string.Empty : ", Maven " + wrapper.Version)}",
        { Kind: WrapperInfo.MavenJarKind } => $"Maven wrapper {wrapper.WrapperVersion ?? "?"}{(wrapper.Version is null ? string.Empty : ", Maven " + wrapper.Version)}",
        _ => $"Gradle wrapper{(wrapper.Version is null ? string.Empty : ", Gradle " + wrapper.Version)}{(wrapper.JarPath is null ? " (jar missing)" : string.Empty)}",
    };

    /// <summary>The jdks lines of java_info: one JDK per line, so a long list is never cut in the middle of a path (known lab finding 10).</summary>
    internal static string JdksText(IReadOnlyList<JdkInfo> found, string noJdkHint)
    {
        if (found.Count == 0)
        {
            return $"jdks     none found. {noJdkHint}\n";
        }

        var text = new System.Text.StringBuilder($"jdks     {found.Count} found\n");
        foreach (var jdk in found.OrderBy(j => j.Major).ThenBy(j => j.Version, StringComparer.Ordinal))
        {
            text.Append("  ").Append(jdk.Version).Append("  ").Append(jdk.Home).Append('\n');
        }

        return text.ToString();
    }
}
