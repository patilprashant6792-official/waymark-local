using System.Text.RegularExpressions;
using Waymark.Core.Security;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Policy;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>The Java actions: the arguments each one gives Maven or Gradle.</summary>
public sealed partial class JavaRecipes
{
    private static readonly HashSet<string> MavenPhases = new(StringComparer.Ordinal)
    {
        "validate", "initialize", "generate-sources", "process-sources", "generate-resources", "process-resources", "compile", "process-classes",
        "generate-test-sources", "process-test-sources", "generate-test-resources", "process-test-resources", "test-compile", "process-test-classes",
        "test", "prepare-package", "package", "pre-integration-test", "integration-test", "post-integration-test", "verify", "install", "clean",
    };

    private static readonly string[] RefusedMaven = ["deploy", "jib:build", "jib:dockerBuild", "flyway:migrate", "flyway:clean", "liquibase:update", "liquibase:dropAll"];
    private static readonly string[] RefusedMavenPrefixes = ["release:", "gpg:", "deploy:"];
    private static readonly string[] RefusedGradlePrefixes = ["publish", "upload", "flyway", "liquibase"];

    private static readonly string[] AgentArguments = ["-javaagent", "-agentlib", "-agentpath", "--debug-jvm", "-Xrunjdwp", "-Xdebug"];

    private async Task<CommandPlan> DepsAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var configuration = c.Options.Token("configuration", RecipeRules.GradleConfiguration(), "a Gradle configuration or Maven scope name");
        var args = SharedArguments(common);
        if (common.IsGradle)
        {
            args.AddRange([GradleTask(common, "dependencies"), "--configuration", configuration ?? "runtimeClasspath"]);
        }
        else
        {
            args.Add("dependency:tree");
            if (configuration is not null)
            {
                args.Add($"-Dscope={configuration}");
            }
        }

        var plan = await MakeAsync(c, common, "java.deps", args, 15, 60, ct).ConfigureAwait(false);
        var buildRoot = common.Info.BuildRoot;
        var tool = common.Info.Tool;
        return plan with { Completed = (exitCode, output, token) => depsCache.StoreAsync(buildRoot, tool, exitCode, output, token) };
    }

    private async Task<CommandPlan> ResolveAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        if (common.IsGradle)
        {
            throw new ArgumentException("Gradle downloads dependencies when it builds; use java_build, or java_deps to see what it resolves.");
        }

        var args = SharedArguments(common);
        args.Add("dependency:go-offline");
        return await MakeAsync(c, common, "java.resolve", args, 15, 60, ct).ConfigureAwait(false);
    }

    private async Task<CommandPlan> BuildAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var goal = c.Options.OneOf("goal", "compile", "testCompile", "package", "install") ?? "compile";
        if (goal == "install" && common.IsGradle)
        {
            throw new ArgumentException("Option 'goal' install is a Maven goal (it puts the modules into ~/.m2); a Gradle build has no such step. Use goal package.");
        }

        var args = SharedArguments(common);
        if (common.IsGradle)
        {
            args.Add(GradleTask(common, goal switch { "testCompile" => "testClasses", "package" => "assemble", _ => "classes" }));
        }
        else
        {
            // install (RN2): what java_run on a Maven module needs first, so its sibling modules are in ~/.m2.
            args.AddRange(goal switch { "testCompile" => ["test-compile"], "package" => ["package", "-DskipTests"], "install" => ["install", "-DskipTests"], _ => ["compile"] });
        }

        return await MakeAsync(c, common, "java.build", args, 15, 60, ct).ConfigureAwait(false);
    }

    private async Task<CommandPlan> CleanAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var args = SharedArguments(common);
        args.Add(common.IsGradle ? GradleTask(common, "clean") : "clean");
        return await MakeAsync(c, common, "java.clean", args, 5, 30, ct).ConfigureAwait(false);
    }

    private async Task<CommandPlan> TestAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var filter = c.Options.Token("filter", RecipeRules.JavaTestFilter(), "a test class or method pattern such as OwnerControllerTests or *Owner*#shouldFind");
        var integration = c.Options.Flag("integration");
        var args = SharedArguments(common);
        if (common.IsGradle)
        {
            if (integration && !GradleDeclares(common, "integrationTest"))
            {
                throw new ArgumentException("Option 'integration': this build declares no integrationTest task. Use java_task with the task's name.");
            }

            args.Add(GradleTask(common, integration ? "integrationTest" : "test"));
            if (filter is not null)
            {
                args.AddRange(["--tests", filter]);
            }
        }
        else
        {
            args.Add(integration ? "verify" : "test");
            if (filter is not null)
            {
                args.AddRange([$"-Dtest={filter}", "-Dsurefire.failIfNoSpecifiedTests=false"]);
            }
        }

        return await MakeAsync(c, common, "java.test", args, 20, 120, ct).ConfigureAwait(false);
    }

    private async Task<CommandPlan> LintAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var requested = c.Options.OneOf("linter", "checkstyle", "spotbugs", "pmd");
        (string Name, string Maven, string Gradle)[] linters =
        [
            ("checkstyle", "maven-checkstyle-plugin", "checkstyle"),
            ("spotbugs", "spotbugs-maven-plugin", "com.github.spotbugs"),
            ("pmd", "maven-pmd-plugin", "pmd"),
        ];
        var declared = linters.Where(l => common.Info.HasPlugin(common.IsGradle ? l.Gradle : l.Maven)).ToList();
        var linter = requested is null ? declared.FirstOrDefault() : declared.FirstOrDefault(l => l.Name == requested);
        if (linter.Name is null)
        {
            var names = declared.Count == 0 ? "none" : string.Join(", ", declared.Select(l => l.Name));
            throw new ArgumentException(requested is null
                ? "This build applies no Checkstyle, SpotBugs or PMD plugin, so there is nothing to lint with."
                : $"Option 'linter': the build does not apply the {requested} plugin. Applied: {names}.");
        }

        var args = SharedArguments(common);
        args.Add(common.IsGradle ? GradleTask(common, linter.Name + "Main") : linter.Name + ":check");
        return await MakeAsync(c, common, "java.lint", args, 15, 60, ct).ConfigureAwait(false);
    }

    private async Task<CommandPlan> FormatAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var check = c.Options.Flag("check");
        if (!common.Info.HasPlugin(common.IsGradle ? "com.diffplug.spotless" : "spotless-maven-plugin"))
        {
            throw new ArgumentException("This build applies no Spotless plugin, so there is no formatter to run.");
        }

        var args = SharedArguments(common);
        args.Add(common.IsGradle ? GradleTask(common, check ? "spotlessCheck" : "spotlessApply") : check ? "spotless:check" : "spotless:apply");
        return await MakeAsync(c, common, check ? "java.format_check" : "java.format", args, 10, 30, ct).ConfigureAwait(false);
    }

    private async Task<CommandPlan> TaskOrGoalAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var name = c.Options.RequiredToken("name", RecipeRules.JavaTask(), "a Gradle task (build, :app:check) or a Maven phase or prefix:goal");
        RefuseTask(name, common.IsGradle);
        var args = SharedArguments(common);
        if (common.IsGradle)
        {
            args.Add(GradleTask(common, name));
        }
        else
        {
            RequireMavenGoal(common.Info, name);
            args.Add(name);
        }

        return await MakeAsync(c, common, "java.task", args, 15, 60, ct).ConfigureAwait(false);
    }

    /// <summary>Names that publish, sign, release or change a database are refused: they reach outside the computer, and a typed action never does that.</summary>
    internal static void RefuseTask(string name, bool isGradle)
    {
        var last = name.Split(':')[^1];
        var refused = isGradle
            ? RefusedGradlePrefixes.Any(p => last.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            : RefusedMaven.Contains(name, StringComparer.Ordinal) || RefusedMavenPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))
              || (name.StartsWith("flyway:", StringComparison.Ordinal) || name.StartsWith("liquibase:", StringComparison.Ordinal));
        if (refused)
        {
            throw new ArgumentException($"'{name}' publishes, releases or changes a database, so java_task does not run it. Use cmd_shell, which shows the owner the full script.");
        }
    }

    private static void RequireMavenGoal(JavaBuildInfo info, string name)
    {
        if (MavenPhases.Contains(name))
        {
            return;
        }

        var parts = name.Split(':');
        if (parts.Length != 2)
        {
            throw new ArgumentException($"Option 'name': '{name}' is neither a Maven lifecycle phase nor a prefix:goal.");
        }

        var prefix = parts[0];
        var declared = info.Plugins.Any(p => p.EndsWith($":maven-{prefix}-plugin", StringComparison.Ordinal) || p.EndsWith($":{prefix}-maven-plugin", StringComparison.Ordinal));
        if (!declared)
        {
            throw new ArgumentException($"Option 'name': no plugin with the prefix '{prefix}' is declared in the POMs of this build.");
        }
    }

    private async Task<CommandPlan> RunAsync(RecipeContext c, CancellationToken ct)
    {
        var common = ReadCommon(c);
        var kind = c.Options.OneOf("kind", "spring-boot", "quarkus", "micronaut", "application", "exec", "jar") ?? DefaultRunKind(common.Info);
        var appArgs = c.Options.List("appArgs", 20, 200).Select(CheckedAppArgument).ToList();
        var springProfiles = c.Options.List("springProfiles", 10, 50);
        foreach (var profile in springProfiles)
        {
            if (!RecipeRules.SpringProfile().IsMatch(profile))
            {
                throw new ArgumentException($"Option 'springProfiles': '{profile}' is not a profile name (letters, digits, '.', '_' and '-').");
            }
        }

        if (kind != "jar" && common.Module is null && common.Info.Modules.Count > 0)
        {
            throw new ArgumentException($"This build has several modules; name the one to run with option 'module'. Modules: {string.Join(", ", common.Info.Modules.Take(30))}.");
        }

        if (kind != "jar" && !common.IsGradle && common.Module is not null && CiFriendlyModuleRun(common, c.Root, ct) is { } refusal)
        {
            throw new ArgumentException(refusal);
        }

        var settings = TerminalSettings.Read(c.Options);
        CommandPlan plan;
        if (kind == "jar")
        {
            plan = RunJar(c, common, appArgs, springProfiles);
        }
        else
        {
            var mainClass = kind == "exec" && !common.IsGradle ? c.Options.RequiredToken("mainClass", RecipeRules.JavaMainClass(), "a fully qualified class name") : null;
            var args = SharedArguments(common, alsoMake: common.IsGradle);
            args.AddRange(common.IsGradle ? GradleRun(common, kind, appArgs, springProfiles) : MavenRun(kind, mainClass, appArgs, springProfiles));
            var launch = JavaLaunch.Build(common.Info, common.Jdk, args, common.UserHome, common.ToolHome);
            var run = JavaToolHomes.Resolve(common.Info, common.UserHome, common.ToolHome);
            var risks = (await JavaRiskFlags.ForAsync(common.Info, launch, common.Jdk, checksums, common.UserHome, ct, run).ConfigureAwait(false)).ToList();
            if (!common.IsGradle && common.Module is not null)
            {
                risks.Add(UpstreamFromRepositoryNote);
            }

            plan = new CommandPlan("java.run", "java", launch.Arguments, Timeout.InfiniteTimeSpan, null, launch.Display, common.Jdk.JavaPath, common.Info.BuildRoot)
            {
                Risks = risks,
                Environment = EnvironmentOf(common.Jdk),
            };
        }

        var folder = common.Module is null ? common.Info.ProjectFolder : Path.Combine(common.Info.BuildRoot, common.Module.Trim(':').Replace(':', '/'));
        return plan with
        {
            Lifetime = PlanLifetime.Terminal,
            Terminal = settings,
            ReadyPatterns = ReadySignals.JavaReady,
            AppDownPatterns = ReadySignals.JavaDown,
            AppUpPatterns = ReadySignals.JavaUp,
            DefaultTerminalName = TerminalNames.ForFolder(folder, "app"),
        };
    }

    /// <summary>Shown when a Maven module runs: the run is started without -am, so the modules it depends on come from ~/.m2.</summary>
    internal const string UpstreamFromRepositoryNote =
        "Only the named module runs (no -am, which would run the goal in every module it depends on): the modules it uses are read from ~/.m2, so run java_build with goal install first after changing them.";

    private CommandPlan RunJar(RecipeContext c, Common common, List<string> appArgs, IReadOnlyList<string> springProfiles)
    {
        var jar = RunnableJar(c, common.Info);

        var args = new List<string> { "-jar", jar };
        if (springProfiles.Count > 0)
        {
            args.Add("--spring.profiles.active=" + string.Join(',', springProfiles));
        }

        args.AddRange(appArgs);
        var display = $"java -jar {Path.GetRelativePath(c.Root, jar).Replace('\\', '/')} {string.Join(' ', args.Skip(2))} (JDK {common.Jdk.Version})".Replace("  ", " ", StringComparison.Ordinal);
        return new CommandPlan("java.run", "java", args, Timeout.InfiniteTimeSpan, null, display, common.Jdk.JavaPath, Path.GetDirectoryName(jar) ?? common.Info.BuildRoot)
        {
            Risks = [$"Runs the jar {Path.GetFileName(jar)} from the workspace with JDK {common.Jdk.Version} at {common.Jdk.Home}."],
            Environment = EnvironmentOf(common.Jdk),
        };
    }

    /// <summary>
    /// The jar option of java_run kind jar: an existing .jar the access policy lets through, or one inside the project's own build output (target/ or
    /// build/ of the build root or of one of its modules), which the policy otherwise hides. Never a path outside the workspace or through a link.
    /// </summary>
    internal static string RunnableJar(RecipeContext c, JavaBuildInfo info)
    {
        string jar;
        try
        {
            jar = c.RequiredPathAllowing("jar", path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && IsBuildOutput(path, info));
        }
        catch (FileAccessDeniedException ex)
        {
            throw new ArgumentException($"Option 'jar': {ex.Message} A jar from the project's own target/ or build/ folder is accepted.", ex);
        }

        return jar.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && File.Exists(jar)
            ? jar
            : throw new ArgumentException("Option 'jar' must be an existing .jar file in the workspace (build it first with java_build and goal package).");
    }

    internal static bool IsBuildOutput(string jar, JavaBuildInfo info)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var moduleFolders = info.Modules.Select(m => Path.Combine(info.BuildRoot, Path.Combine(m.Trim(':').Split(':', '/'))));
        foreach (var folder in moduleFolders.Prepend(info.ProjectFolder).Prepend(info.BuildRoot).Distinct(StringComparer.Ordinal))
        {
            foreach (var output in new[] { "target", "build" })
            {
                var prefix = Path.GetFullPath(Path.Combine(folder, output)) + Path.DirectorySeparatorChar;
                if (jar.StartsWith(prefix, comparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> MavenRun(string kind, string? mainClass, List<string> appArgs, IReadOnlyList<string> springProfiles)
    {
        switch (kind)
        {
            case "spring-boot":
                yield return "spring-boot:run";
                if (springProfiles.Count > 0)
                {
                    yield return "-Dspring-boot.run.profiles=" + string.Join(',', springProfiles);
                }

                if (appArgs.Count > 0)
                {
                    yield return "-Dspring-boot.run.arguments=" + string.Join(' ', appArgs);
                }

                break;
            case "quarkus":
                yield return "quarkus:dev";
                break;
            case "micronaut":
                yield return "mn:run";
                break;
            case "application":
                throw new ArgumentException("Option 'kind' application is the Gradle application plugin's run task; for Maven use kind exec with mainClass.");
            default:
                yield return "exec:java";
                yield return "-Dexec.mainClass=" + mainClass;
                if (appArgs.Count > 0)
                {
                    yield return "-Dexec.args=" + string.Join(' ', appArgs);
                }

                break;
        }
    }

    private static IEnumerable<string> GradleRun(Common common, string kind, List<string> appArgs, IReadOnlyList<string> springProfiles)
    {
        if (kind == "exec")
        {
            throw new ArgumentException("Option 'kind' exec is for Maven; a Gradle app runs with kind application (the application plugin's run task).");
        }

        var task = kind switch { "spring-boot" => "bootRun", "quarkus" => "quarkusDev", _ => "run" };

        yield return GradleTask(common, task);
        var all = new List<string>(appArgs);
        if (springProfiles.Count > 0)
        {
            all.Insert(0, "--spring.profiles.active=" + string.Join(',', springProfiles));
        }

        if (all.Count > 0)
        {
            yield return "--args=" + string.Join(' ', all);
        }
    }

    internal static string DefaultRunKind(JavaBuildInfo info)
    {
        var framework = info.Framework ?? string.Empty;
        if (framework.StartsWith("Spring Boot", StringComparison.Ordinal) || info.HasPlugin("spring-boot-maven-plugin") || info.HasPlugin("org.springframework.boot"))
        {
            return "spring-boot";
        }

        if (framework.StartsWith("Quarkus", StringComparison.Ordinal) || info.HasPlugin("io.quarkus") || info.HasPlugin("quarkus-maven-plugin"))
        {
            return "quarkus";
        }

        if (framework.StartsWith("Micronaut", StringComparison.Ordinal))
        {
            return "micronaut";
        }

        return info.Tool == JavaBuildFiles.Gradle ? "application" : "exec";
    }

    /// <summary>An argument for the app: plain characters, and never an option that attaches an agent or a debugger to the JVM.</summary>
    internal static string CheckedAppArgument(string argument)
    {
        if (!AppArgumentRegex().IsMatch(argument))
        {
            throw new ArgumentException("Option 'appArgs' has an entry that is not accepted: letters, digits and _ @ / . : = , + - and space.");
        }

        if (AgentArguments.Any(a => argument.StartsWith(a, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Option 'appArgs': '{argument}' attaches an agent or a debugger to the JVM; it is not accepted.");
        }

        return argument;
    }

    private static bool GradleDeclares(Common common, string taskName)
    {
        var info = common.Info;
        var moduleFolder = common.Module is null ? null : Path.Combine(info.BuildRoot, Path.Combine(common.Module.Trim(':').Split(':')));
        var folders = new[] { info.ProjectFolder, info.BuildRoot, moduleFolder }.OfType<string>().Distinct(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            foreach (var name in new[] { "build.gradle", "build.gradle.kts" })
            {
                var text = JavaBuildFiles.ReadText(Path.Combine(folder, name), 2_000_000);
                if (text is not null && text.Contains(taskName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_@/.:=,+\- ]{1,200}$", RegexOptions.None, 100)]
    private static partial Regex AppArgumentRegex();
}
