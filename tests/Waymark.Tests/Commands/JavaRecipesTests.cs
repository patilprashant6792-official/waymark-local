using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>Every Java action's arguments for Maven and Gradle, the checks on modules, profiles, plugins and tasks, and what the plan carries.</summary>
public sealed class JavaRecipesTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task MavenBuildCompilesThroughTheWrapperJarWithTheLowestFittingJdk()
    {
        JavaFixtures.MavenSingle(_workspace);

        var plan = await Plan("java_build", "{}");

        Assert.Equal("java.build", plan.Operation);
        Assert.Equal(JavaFixtures.Jdk(17).JavaPath, plan.ExecutablePath);
        Assert.Equal(Path.GetFullPath(_workspace.Root), plan.WorkingDirectory);
        Assert.Contains(JavaLaunch.MavenWrapperMain, plan.Arguments);
        Assert.Equal(["-B", "-ntp", "compile"], plan.Arguments.TakeLast(3));
        Assert.Equal(JavaFixtures.Jdk(17).Home, plan.Environment!["JAVA_HOME"]);
        Assert.Equal("true", plan.Environment["QUARKUS_ANALYTICS_DISABLED"]);
        Assert.Contains(plan.Risks, r => r.Contains("JDK 17", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromMinutes(15), plan.Timeout);
    }

    [Theory]
    [InlineData("testCompile", new[] { "test-compile" })]
    [InlineData("package", new[] { "package", "-DskipTests" })]
    public async Task MavenBuildGoals(string goal, string[] expected)
    {
        JavaFixtures.MavenSingle(_workspace);

        var plan = await Plan("java_build", $"{{\"goal\":\"{goal}\"}}");

        Assert.Equal(expected, plan.Arguments.TakeLast(expected.Length));
    }

    [Theory]
    [InlineData("compile", "classes")]
    [InlineData("testCompile", "testClasses")]
    [InlineData("package", "assemble")]
    public async Task GradleBuildGoals(string goal, string task)
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var plan = await Plan("java_build", $"{{\"goal\":\"{goal}\",\"module\":\":app\"}}");

        Assert.Equal($":app:{task}", plan.Arguments[^1]);
        Assert.Contains(JavaLaunch.GradleWrapperMain, plan.Arguments);
        Assert.Contains("--no-daemon", plan.Arguments);
        Assert.Contains("--console=plain", plan.Arguments);
    }

    [Fact]
    public async Task AMavenModuleBuildsWithItsDependencies()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var args = (await Plan("java_build", "{\"module\":\"web\"}")).Arguments.ToList();

        var at = args.IndexOf("-pl");
        Assert.Equal("web", args[at + 1]);
        Assert.Equal("-am", args[at + 2]);
    }

    [Theory]
    [InlineData("maven", "api")]
    [InlineData("gradle", ":server")]
    public async Task AnUndeclaredModuleIsRefusedWithTheRealOnes(string tool, string module)
    {
        Write(tool);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_build", $"{{\"module\":\"{module}\"}}"));

        Assert.Contains("is not a module", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeclaredProfileIsPassedAndAnUnknownOneIsRefused()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var args = (await Plan("java_build", "{\"profiles\":[\"it\"]}")).Arguments.ToList();
        Assert.Equal("it", args[args.IndexOf("-P") + 1]);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_build", "{\"profiles\":[\"prod\"]}"));
        Assert.Contains("not declared", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProfilesAreForMavenOnly()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_build", "{\"profiles\":[\"it\"]}"));
    }

    [Theory]
    [InlineData("maven", "-o")]
    [InlineData("gradle", "--offline")]
    public async Task OfflineIsPassed(string tool, string flag)
    {
        Write(tool);

        Assert.Contains(flag, (await Plan("java_clean", "{\"offline\":true}")).Arguments);
    }

    [Fact]
    public async Task MavenTestWithAFilterDoesNotFailModulesWithoutThatTest()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await Plan("java_test", "{\"filter\":\"OwnerTests#find*\"}");

        Assert.Equal(["test", "-Dtest=OwnerTests#find*", "-Dsurefire.failIfNoSpecifiedTests=false"], plan.Arguments.TakeLast(3));
        Assert.Equal(TimeSpan.FromMinutes(20), plan.Timeout);
    }

    [Fact]
    public async Task MavenIntegrationTestsRunVerify()
    {
        JavaFixtures.MavenSingle(_workspace);

        Assert.Equal("verify", (await Plan("java_test", "{\"integration\":true}")).Arguments[^1]);
    }

    [Fact]
    public async Task GradleTestFilterAndIntegrationTask()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var plan = await Plan("java_test", "{\"module\":\":app\",\"filter\":\"com.example.AppTests\",\"integration\":true}");

        Assert.Equal([":app:integrationTest", "--tests", "com.example.AppTests"], plan.Arguments.TakeLast(3));
    }

    [Fact]
    public async Task AGradleIntegrationTaskThatIsNotDeclaredIsRefused()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_test", "{\"module\":\":lib\",\"integration\":true}"));
    }

    [Theory]
    [InlineData("-Dtest=x")]
    [InlineData("a b")]
    public async Task AnUnsafeTestFilterIsRefused(string filter)
    {
        JavaFixtures.MavenSingle(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_test", $"{{\"filter\":\"{filter}\"}}"));
    }

    [Fact]
    public async Task LintUsesTheLinterTheBuildApplies()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        Assert.Equal("checkstyle:check", (await Plan("java_lint", "{}")).Arguments[^1]);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_lint", "{\"linter\":\"pmd\"}"));
        Assert.Contains("does not apply the pmd plugin", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GradleLintRunsTheMainSourceSetTask()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        Assert.Equal(":app:checkstyleMain", (await Plan("java_lint", "{\"module\":\":app\",\"linter\":\"checkstyle\"}")).Arguments[^1]);
    }

    [Fact]
    public async Task ABuildWithoutALinterHasNothingToLint()
    {
        JavaFixtures.MavenSingle(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_lint", "{}"));
    }

    [Fact]
    public async Task FormatAppliesSpotlessAndCheckOnlyChecks()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var apply = await Plan("java_format", "{}");
        var check = await Plan("java_format", "{\"check\":true}");

        Assert.Equal(("java.format", "spotless:apply"), (apply.Operation, apply.Arguments[^1]));
        Assert.Equal(("java.format_check", "spotless:check"), (check.Operation, check.Arguments[^1]));
    }

    [Fact]
    public async Task GradleFormatUsesTheSpotlessTasks()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        Assert.Equal(":app:spotlessCheck", (await Plan("java_format", "{\"module\":\":app\",\"check\":true}")).Arguments[^1]);
    }

    [Fact]
    public async Task FormatWithoutSpotlessIsRefused()
    {
        JavaFixtures.MavenSingle(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_format", "{}"));
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("install")]
    [InlineData("checkstyle:check")]
    public async Task MavenTaskAcceptsPhasesAndGoalsOfDeclaredPlugins(string name)
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await Plan("java_task", $"{{\"name\":\"{name}\"}}");

        Assert.Equal(("java.task", name), (plan.Operation, plan.Arguments[^1]));
    }

    [Fact]
    public async Task AGoalOfAnUndeclaredPluginIsRefused()
    {
        JavaFixtures.MavenSingle(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_task", "{\"name\":\"versions:display-dependency-updates\"}"));

        Assert.Contains("no plugin with the prefix 'versions'", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("release:prepare")]
    [InlineData("gpg:sign")]
    [InlineData("jib:build")]
    [InlineData("jib:dockerBuild")]
    [InlineData("flyway:migrate")]
    [InlineData("flyway:clean")]
    [InlineData("liquibase:update")]
    [InlineData("liquibase:dropAll")]
    public async Task MavenTaskRefusesPublishingAndDatabaseGoals(string name)
    {
        JavaFixtures.MavenSingle(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_task", $"{{\"name\":\"{name}\"}}"));

        Assert.Contains("cmd_shell", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("publishToMavenLocal")]
    [InlineData(":app:uploadArchives")]
    [InlineData("flywayMigrate")]
    [InlineData("liquibaseUpdate")]
    public async Task GradleTaskRefusesPublishingAndDatabaseTasks(string name)
    {
        JavaFixtures.GradleMultiProject(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_task", $"{{\"name\":\"{name}\"}}"));
    }

    [Fact]
    public async Task GradleTaskRunsOneTaskOfTheModule()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        Assert.Equal(":lib:javadoc", (await Plan("java_task", "{\"module\":\":lib\",\"name\":\"javadoc\"}")).Arguments[^1]);
    }

    [Fact]
    public async Task DepsKeepsTheResultAndGradleUsesTheRuntimeClasspath()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var plan = await Plan("java_deps", "{\"module\":\":app\"}");

        Assert.Equal([":app:dependencies", "--configuration", "runtimeClasspath"], plan.Arguments.TakeLast(3));
        Assert.NotNull(plan.Completed);
    }

    [Fact]
    public async Task MavenDepsWithAScope()
    {
        JavaFixtures.MavenSingle(_workspace);

        Assert.Equal(["dependency:tree", "-Dscope=test"], (await Plan("java_deps", "{\"configuration\":\"test\"}")).Arguments.TakeLast(2));
    }

    [Fact]
    public async Task ResolveIsMavenOnly()
    {
        JavaFixtures.MavenSingle(_workspace);
        Assert.Equal("dependency:go-offline", (await Plan("java_resolve", "{}")).Arguments[^1]);

        using var gradle = new TempWorkspace();
        JavaFixtures.GradleMultiProject(gradle);
        await Assert.ThrowsAsync<ArgumentException>(() => JavaFixtures.Recipes(gradle).PlanAsync("java_resolve", JavaFixtures.Context(gradle, "{}"), CancellationToken.None));
    }

    [Fact]
    public async Task RunIsATerminalPlanWithTheJavaReadySignals()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var plan = await Plan("java_run", "{\"module\":\":app\",\"springProfiles\":[\"dev\"],\"appArgs\":[\"--server.port=8081\"]}");

        Assert.Equal(PlanLifetime.Terminal, plan.Lifetime);
        Assert.Equal(Timeout.InfiniteTimeSpan, plan.Timeout);
        Assert.Same(ReadySignals.JavaReady, plan.ReadyPatterns);
        Assert.Same(ReadySignals.JavaDown, plan.AppDownPatterns);
        Assert.Equal("app", plan.DefaultTerminalName);
        Assert.Equal([":app:bootRun", "--args=--spring.profiles.active=dev --server.port=8081"], plan.Arguments.TakeLast(2));
        Assert.Equal(JavaFixtures.Jdk(17).Home, plan.Environment!["JAVA_HOME"]);
    }

    [Fact]
    public async Task MavenExecRunNeedsAMainClass()
    {
        JavaFixtures.MavenSingle(_workspace);

        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_run", "{\"kind\":\"exec\"}"));
        var plan = await Plan("java_run", "{\"kind\":\"exec\",\"mainClass\":\"com.example.App\"}");
        Assert.Equal(["exec:java", "-Dexec.mainClass=com.example.App"], plan.Arguments.TakeLast(2));
    }

    [Fact]
    public async Task RunInAMultiModuleBuildNeedsAModule()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_run", "{\"kind\":\"spring-boot\"}"));

        Assert.Contains("core", ex.Message, StringComparison.Ordinal);
        Assert.Contains("web", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-javaagent:evil.jar")]
    [InlineData("-agentlib:jdwp=transport=dt_socket")]
    [InlineData("-agentpath:/tmp/a.so")]
    [InlineData("--debug-jvm")]
    public async Task AnAgentInAppArgsIsRefused(string argument)
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_run", $"{{\"module\":\":app\",\"appArgs\":[\"{argument}\"]}}"));

        Assert.Contains("agent or a debugger", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAJarStartsJavaDashJar()
    {
        JavaFixtures.MavenSingle(_workspace);
        _workspace.Write("target/app.jar", [0x50, 0x4b]);

        var plan = await Plan("java_run", "{\"kind\":\"jar\",\"jar\":\"target/app.jar\"}");

        Assert.Equal("-jar", plan.Arguments[0]);
        Assert.EndsWith("app.jar", plan.Arguments[1], StringComparison.Ordinal);
        Assert.Equal(PlanLifetime.Terminal, plan.Lifetime);
    }

    [Fact]
    public async Task UnknownOptionsAreReported()
    {
        JavaFixtures.MavenSingle(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_build", "{\"goals\":\"compile\"}"));

        Assert.Contains("Unknown option(s): goals", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestedJdkMustBeInstalledAndFit()
    {
        JavaFixtures.MavenSingle(_workspace);

        Assert.Equal(JavaFixtures.Jdk(21).JavaPath, (await Plan("java_build", "{\"jdk\":21}")).ExecutablePath);
        Assert.Equal(JavaFixtures.Jdk(21).JavaPath, (await Plan("java_build", "{\"jdk\":\"21\"}")).ExecutablePath);
        await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_build", "{\"jdk\":11}"));
    }

    [Fact]
    public async Task NoJdkOrNoFittingJdkIsRefusedWithWhatWasNeeded()
    {
        JavaFixtures.MavenSingle(_workspace);

        var none = await Assert.ThrowsAsync<ArgumentException>(() => JavaFixtures.Recipes(_workspace, []).PlanAsync("java_build", JavaFixtures.Context(_workspace, "{}"), CancellationToken.None));
        var old = await Assert.ThrowsAsync<ArgumentException>(() => JavaFixtures.Recipes(_workspace, [JavaFixtures.Jdk(11)]).PlanAsync("java_build", JavaFixtures.Context(_workspace, "{}"), CancellationToken.None));

        Assert.Contains("No JDK was found", none.Message, StringComparison.Ordinal);
        Assert.Contains("17", old.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAntBuildHasNoTypedCommands()
    {
        _workspace.Text("build.xml", "<project name=\"a\"/>");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Plan("java_build", "{}"));

        Assert.Contains("Ant", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("maven")]
    [InlineData("gradle")]
    public async Task NoActionEverPassesAForbiddenArgument(string tool)
    {
        Write(tool);
        var module = tool == "gradle" ? ":app" : "web";
        foreach (var (action, options) in new[]
        {
            ("java_deps", "{}"), ("java_build", "{}"), ("java_clean", "{}"), ("java_test", "{}"), ("java_lint", "{}"), ("java_format", "{}"),
            ("java_task", tool == "gradle" ? "{\"name\":\"check\"}" : "{\"name\":\"verify\"}"), ("java_run", $"{{\"module\":\"{module}\",\"kind\":\"spring-boot\"}}"),
        })
        {
            var plan = await Plan(action, options);
            Assert.DoesNotContain(plan.Arguments, JavaLaunch.IsForbidden);
        }
    }

    [Theory]
    [InlineData(false, "does not match")]
    [InlineData(null, "could not be checked")]
    public async Task TheWrapperCheckIsOnTheApprovalCard(bool? known, string text)
    {
        JavaFixtures.MavenSingle(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace, wrapperKnown: known).PlanAsync("java_build", JavaFixtures.Context(_workspace, "{}"), CancellationToken.None);

        Assert.Contains(plan.Risks, r => r.Contains(text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InfoRunsInProcess()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await Plan("java_info", "{}");

        Assert.Equal("java.info", plan.Operation);
        Assert.NotNull(plan.InProcess);
    }

    [Theory]
    [InlineData("java_build", true)]
    [InlineData("java_run", true)]
    [InlineData("py_test", false)]
    [InlineData("build", false)]
    public void HandlesOnlyJavaActions(string action, bool expected) => Assert.Equal(expected, JavaRecipes.Handles(action));

    private void Write(string tool)
    {
        if (tool == "gradle")
        {
            JavaFixtures.GradleMultiProject(_workspace);
        }
        else
        {
            JavaFixtures.MavenMultiModule(_workspace);
        }
    }

    private Task<CommandPlan> Plan(string action, string optionsJson) =>
        JavaFixtures.Recipes(_workspace).PlanAsync(action, JavaFixtures.Context(_workspace, optionsJson), CancellationToken.None);
}
