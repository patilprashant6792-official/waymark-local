using Waymark.Core.Commands;
using Waymark.Core.Platform;
using Waymark.Host.Ui;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Recipes;
using Waymark.Modules.Commands.Reporting;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>The java family in the catalog and the tiers, the new recipe patterns, the toolchain list and the Java branch of the run report.</summary>
public sealed class JavaCatalogAndRulesTests
{
    private static readonly string[] Keys =
    [
        "java.info", "java.deps", "java.resolve", "java.build", "java.clean", "java.test", "java.lint", "java.format", "java.format_check", "java.task", "java.run",
    ];

    [Fact]
    public void TheElevenOperationsWithTheirDefaults()
    {
        var java = CommandCatalog.Operations.Where(o => o.Family == CommandCatalog.JavaFamily).ToList();

        Assert.Equal(Keys.Order(StringComparer.Ordinal), java.Select(o => o.Key).Order(StringComparer.Ordinal));
        Assert.Equal(CommandGate.Auto, CommandCatalog.Get("java.info").Default);
        Assert.All(java.Where(o => o.Key != "java.info"), o => Assert.Equal(CommandGate.Ask, o.Default));
        Assert.Equal(CommandGate.Ask, CommandCatalog.Get("java.task").MaxGate);
        Assert.All(java.Where(o => o.Key != "java.info"), o => Assert.True(o.DriftSensitive));
        Assert.False(CommandCatalog.Get("java.format_check").Mutating);
        Assert.False(CommandCatalog.Get("java.run").Mutating);
        Assert.True(CommandCatalog.Get("java.build").Mutating);
    }

    [Fact]
    public void TiersAndProjectCode()
    {
        Assert.Equal(RiskTier.Look, RiskTiers.Of(CommandCatalog.Get("java.info")));
        Assert.False(RiskTiers.RunsProjectCode(CommandCatalog.Get("java.info")));
        foreach (var key in Keys.Where(k => k != "java.info"))
        {
            Assert.True(RiskTiers.RunsProjectCode(CommandCatalog.Get(key)), key);
            Assert.True(RiskTiers.Of(CommandCatalog.Get(key)) >= RiskTier.RunsCode, key);
        }
    }

    [Theory]
    [InlineData("java.resolve")]
    [InlineData("java.deps")]
    public void DownloadsAreProjectCodeFirst(string key) => Assert.Equal(RiskTier.RunsCode, RiskTiers.Of(CommandCatalog.Get(key)));

    [Fact]
    public void JavaIsALanguageToolchainAfterNode()
    {
        var keys = Toolchains.Ordered.Select(t => t.Key).ToList();

        Assert.True(Toolchains.Find("java")!.IsLanguage);
        Assert.Equal(keys.IndexOf(CommandCatalog.NodeFamily) + 1, keys.IndexOf(CommandCatalog.JavaFamily));
        Assert.NotEmpty(Toolchains.OperationsOf(CommandCatalog.JavaFamily));
    }

    [Theory]
    [InlineData("JavaModule", "web", true)]
    [InlineData("JavaModule", ":app:core", true)]
    [InlineData("JavaModule", "services/api", true)]
    [InlineData("JavaModule", "-pl", false)]
    [InlineData("JavaModule", "../x", false)]
    [InlineData("MavenProfile", "it", true)]
    [InlineData("MavenProfile", "-P", false)]
    [InlineData("JavaTask", ":app:check", true)]
    [InlineData("JavaTask", "spotless:apply", true)]
    [InlineData("JavaTask", "--init-script", false)]
    [InlineData("JavaTask", "a b", false)]
    [InlineData("JavaTestFilter", "OwnerTests#find*", true)]
    [InlineData("JavaTestFilter", "!Slow*,Fast$Inner", true)]
    [InlineData("JavaTestFilter", "-Dx=y", false)]
    [InlineData("JavaMainClass", "org.x.App", true)]
    [InlineData("JavaMainClass", "org.x.App;rm", false)]
    [InlineData("SpringProfile", "dev", true)]
    [InlineData("SpringProfile", "-dev", false)]
    [InlineData("GradleConfiguration", "runtimeClasspath", true)]
    [InlineData("GradleConfiguration", "1x", false)]
    [InlineData("JdkMajor", "8", true)]
    [InlineData("JdkMajor", "21", true)]
    [InlineData("JdkMajor", "7", false)]
    [InlineData("JdkMajor", "100", false)]
    public void RecipeRulePatterns(string rule, string value, bool expected)
    {
        var pattern = rule switch
        {
            "JavaModule" => RecipeRules.JavaModule(),
            "MavenProfile" => RecipeRules.MavenProfile(),
            "JavaTask" => RecipeRules.JavaTask(),
            "JavaTestFilter" => RecipeRules.JavaTestFilter(),
            "JavaMainClass" => RecipeRules.JavaMainClass(),
            "SpringProfile" => RecipeRules.SpringProfile(),
            "GradleConfiguration" => RecipeRules.GradleConfiguration(),
            _ => RecipeRules.JdkMajor(),
        };

        Assert.Equal(expected, pattern.IsMatch(value));
    }

    [Theory]
    [InlineData("gradle", "8.10", 8, 23)]
    [InlineData("gradle", "8.14.3", 8, 24)]
    [InlineData("gradle", "9.0.0", 17, 24)]
    [InlineData("gradle", "9.3.1", 17, 25)]
    [InlineData("gradle", "9.4.0", 17, 26)]
    [InlineData("gradle", "9.7", 17, 26)]
    [InlineData("gradle", "9.8.0", 17, null)]
    [InlineData("gradle", "9.9.3", 17, null)]
    [InlineData("gradle", "7.6.4", 8, 19)]
    [InlineData("gradle", "6.0", 8, 14)]
    [InlineData("maven", "3.9.9", 8, null)]
    [InlineData("maven", "4.0.0-rc-2", 17, null)]
    [InlineData("maven", null, 8, null)]
    [InlineData("gradle", "not-a-version", 8, null)]
    public void ToolRequirements(string tool, string? version, int minimum, int? maximum) =>
        Assert.Equal((minimum, maximum), JavaToolRequirements.For(tool, version));
}

/// <summary>The Java branch of the run report: totals from the XML reports, the console as a fallback, and Java findings.</summary>
public sealed class RunReportJavaTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void TestTotalsComeFromTheXmlReports()
    {
        _workspace.Text("target/surefire-reports/TEST-a.xml", "<testsuite tests=\"4\" failures=\"1\" errors=\"0\" skipped=\"0\"><testcase classname=\"a.T\" name=\"x\"><failure/></testcase></testsuite>");

        var report = RunReport.Build(Run("java.test", DateTimeOffset.UtcNow.AddMinutes(-1)), "[INFO] Results:\n[INFO] Tests run: 99, Failures: 0, Errors: 0, Skipped: 0", _workspace.Root, DateTimeOffset.UtcNow, 20_000);

        Assert.Contains("tests: 3 passed, 1 failed, 0 skipped, 4 total", report, StringComparison.Ordinal);
        Assert.Contains("failed: a.T.x", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TheConsoleIsTheFallback()
    {
        var report = RunReport.Build(Run("java.test", DateTimeOffset.UtcNow), "[INFO] Results:\n[INFO] Tests run: 5, Failures: 0, Errors: 0, Skipped: 1", _workspace.Root, DateTimeOffset.UtcNow, 20_000);

        Assert.Contains("tests: 4 passed, 0 failed, 1 skipped, 5 total", report, StringComparison.Ordinal);
    }

    [Fact]
    public void JavaFindingsAreListed()
    {
        var output = $"[ERROR] {Path.Combine(_workspace.Root, "src", "A.java")}:[3,1] cannot find symbol";

        var report = RunReport.Build(Run("java.build", DateTimeOffset.UtcNow), output, _workspace.Root, DateTimeOffset.UtcNow, 20_000);

        Assert.Contains("errors (1):", report, StringComparison.Ordinal);
        Assert.Contains("cannot find symbol", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AMavenVerifyStoppedByAFailingUnitTestSaysTheIntegrationTestsNeverRan()
    {
        _workspace.Text("target/surefire-reports/TEST-a.xml", "<testsuite tests=\"67\" failures=\"1\" errors=\"0\" skipped=\"0\"><testcase classname=\"a.T\" name=\"x\"><failure/></testcase></testsuite>");

        var report = RunReport.Build(Run("java.test", DateTimeOffset.UtcNow.AddMinutes(-1), "java -cp m.jar Launcher -B verify"), "BUILD FAILURE", _workspace.Root, DateTimeOffset.UtcNow, 20_000);

        Assert.Contains("tests: 66 passed, 1 failed, 0 skipped, 67 total", report, StringComparison.Ordinal);
        Assert.Contains("integration tests not run: the unit tests failed first", report, StringComparison.Ordinal);
    }

    [Fact]
    public void APlainTestRunHasNoIntegrationNote()
    {
        _workspace.Text("target/surefire-reports/TEST-a.xml", "<testsuite tests=\"4\" failures=\"1\" errors=\"0\" skipped=\"0\"><testcase classname=\"a.T\" name=\"x\"><failure/></testcase></testsuite>");

        var report = RunReport.Build(Run("java.test", DateTimeOffset.UtcNow.AddMinutes(-1), "java -cp m.jar Launcher -B test"), "BUILD FAILURE", _workspace.Root, DateTimeOffset.UtcNow, 20_000);

        Assert.DoesNotContain("integration tests not run", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRootCompileErrorComesBeforeLombokCascadesWithAHint()
    {
        var src = Path.Combine(_workspace.Root, "src", "main", "java", "com", "lendr");
        var cascades = string.Concat(Enumerable.Range(0, 26).Select(i =>
            $"[ERROR] {Path.Combine(src, "api", $"A{i:D2}Controller.java")}:[{10 + i},9] cannot find symbol\n[ERROR]   symbol:   method getAmount()\n[ERROR]   location: class Loan\n"));
        var output = cascades + $"[ERROR] {Path.Combine(src, "domain", "Loan.java")}:[31,20] variable amount is already defined in class com.lendr.domain.Loan\n";

        var report = RunReport.Build(Run("java.build", DateTimeOffset.UtcNow), output, _workspace.Root, DateTimeOffset.UtcNow, 50_000);

        var errorLines = report.Split('\n').SkipWhile(l => !l.StartsWith("errors (", StringComparison.Ordinal)).Skip(1).ToList();
        Assert.Contains("variable amount is already defined", errorLines[0], StringComparison.Ordinal);
        Assert.Contains("hint: 26 'cannot find symbol' error(s) are listed after the other errors", report, StringComparison.Ordinal);
        Assert.Contains("Lombok did not run", report, StringComparison.Ordinal);
    }

    private CommandRun Run(string operation, DateTimeOffset started, string commandLine = "java ...") =>
        new(7, 1, "test", CommandTier.Recipe, operation, null, commandLine, null, _workspace.Root, "p", CommandRunStatus.Failed, 1,
            started, started, started, started.AddSeconds(5), "claude", null, null, null, [], 0, null);
}

/// <summary>JDK discovery from folder trees and the choice of a JDK.</summary>
public sealed class JdkHomesTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData("21.0.2", 21)]
    [InlineData("17", 17)]
    [InlineData("1.8.0_392", 8)]
    [InlineData("11.0.22+7", 11)]
    [InlineData("abc", null)]
    [InlineData(null, null)]
    public void MajorVersions(string? version, int? major) => Assert.Equal(major, JdkHomes.MajorOf(version));

    [Fact]
    public void AJdkNeedsJavaAndAReleaseFile()
    {
        var home = WriteJdk("jdks/temurin-21", "21.0.2", "Eclipse Adoptium");
        _workspace.Write("jdks/broken/bin/" + Launcher, [1]);

        var jdk = JdkHomes.Read(home)!;

        Assert.Equal((21, "21.0.2", "Eclipse Adoptium"), (jdk.Major, jdk.Version, jdk.Vendor));
        Assert.Null(JdkHomes.Read(_workspace.PathOf("jdks/broken")));
    }

    [Fact]
    public void EachLocationIsSearchedAndDuplicatesAreDropped()
    {
        var javaHome = WriteJdk("javahome", "17.0.10", null);
        WriteJdk("home/.gradle/jdks/jdk-11", "11.0.22", null);
        WriteJdk("home/.sdkman/candidates/java/21-tem", "21.0.2", null);
        WriteJdk("home/.asdf/installs/java/zulu-8", "1.8.0_392", null);
        WriteJdk("home/.jdks/corretto-22", "22.0.1", null);
        var environment = new Dictionary<string, string?> { ["JAVA_HOME"] = javaHome, ["PATH"] = Path.Combine(javaHome, "bin") };

        var found = JdkHomes.Find(_workspace.PathOf("home"), name => environment.GetValueOrDefault(name));

        // The computer's own JDKs are found too, so only the ones written here are checked.
        Assert.Equal(17, found[0].Major);
        Assert.Equal(Path.GetFullPath(javaHome), found[0].Home);
        Assert.Equal(1, found.Count(j => string.Equals(j.Home, Path.GetFullPath(javaHome), StringComparison.Ordinal)));
        Assert.Contains(found, j => j.Major == 8 && j.Home.Contains("zulu-8", StringComparison.Ordinal));
        Assert.Contains(found, j => j.Major == 11 && j.Home.Contains("jdk-11", StringComparison.Ordinal));
        Assert.Contains(found, j => j.Major == 21 && j.Home.Contains("21-tem", StringComparison.Ordinal));
        Assert.Contains(found, j => j.Major == 22 && j.Home.Contains("corretto-22", StringComparison.Ordinal));
    }

    [Fact]
    public void TheMacOsStubIsNeverUsed()
    {
        var found = JdkHomes.Find(_workspace.PathOf("empty-home"), name => name == "PATH" ? "/usr/bin" : null);

        if (OperatingSystem.IsMacOS())
        {
            Assert.DoesNotContain(found, j => j.Home.StartsWith("/usr", StringComparison.Ordinal) && !j.Home.StartsWith("/usr/local", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ChooseTheLowestThatFits()
    {
        var found = new[] { Jdk(8), Jdk(11), Jdk(17), Jdk(21) };

        Assert.Equal(17, JdkHomes.Choose(found, 17, 8, null, null).Jdk!.Major);
        Assert.Equal(17, JdkHomes.Choose(found, 11, 17, null, null).Jdk!.Major);
        Assert.Equal(11, JdkHomes.Choose(found, null, 8, 11, 11).Jdk!.Major);
    }

    [Fact]
    public void ChooseExplainsWhatWasNeeded()
    {
        var found = new[] { Jdk(8), Jdk(11) };

        Assert.Contains("No JDK was found", JdkHomes.Choose([], 17, 8, null, null).Error, StringComparison.Ordinal);
        Assert.Contains("needs Java 17 or newer (found: 8, 11)", JdkHomes.Choose(found, 17, 8, null, null).Error, StringComparison.Ordinal);
        Assert.Contains("JDK 21 is not installed", JdkHomes.Choose(found, null, 8, null, 21).Error, StringComparison.Ordinal);
        Assert.Contains("needs Java 8 to 10", JdkHomes.Choose(found, null, 8, 10, 11).Error, StringComparison.Ordinal);
        Assert.Null(JdkHomes.Choose([Jdk(25)], 17, 8, 24, null).Jdk);
    }

    private static string Launcher => OperatingSystem.IsWindows() ? "java.exe" : "java";

    private static JdkInfo Jdk(int major) => new("/jdk/" + major, major, major + ".0.1", null);

    private string WriteJdk(string relative, string version, string? vendor)
    {
        _workspace.Write($"{relative}/bin/{Launcher}", [1]);
        _workspace.Text($"{relative}/release", $"JAVA_VERSION=\"{version}\"\n" + (vendor is null ? string.Empty : $"IMPLEMENTOR=\"{vendor}\"\n"));
        return _workspace.PathOf(relative);
    }
}

/// <summary>Installed Maven and Gradle homes and the script-only wrapper's unpacked distribution.</summary>
public sealed class JavaToolHomesTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void TheHomeVariableWins()
    {
        _workspace.Text("maven/bin/m2.conf", "x");
        Directory.CreateDirectory(_workspace.PathOf("maven/boot"));

        var home = JavaToolHomes.Find("maven", null, name => name == "MAVEN_HOME" ? _workspace.PathOf("maven") : null, _ => null);

        Assert.Equal(_workspace.PathOf("maven"), home);
    }

    [Fact]
    public void TheProgramOnPathGivesTheHomeAboveBin()
    {
        _workspace.Write("gradle-8/bin/gradle", [1]);
        Directory.CreateDirectory(_workspace.PathOf("gradle-8/lib"));

        var home = JavaToolHomes.Find("gradle", null, _ => null, name => name == "gradle" ? _workspace.PathOf("gradle-8/bin/gradle") : null);

        Assert.Equal(_workspace.PathOf("gradle-8"), home);
    }

    [Fact]
    public void AnSdkmanHomeIsFound()
    {
        _workspace.Text("home/.sdkman/candidates/maven/current/bin/m2.conf", "x");
        Directory.CreateDirectory(_workspace.PathOf("home/.sdkman/candidates/maven/current/boot"));

        var home = JavaToolHomes.Find("maven", _workspace.PathOf("home"), _ => null, _ => null);

        // Homebrew's folders are searched before SDKMAN; on a computer with Maven from Homebrew that one is found first.
        Assert.NotNull(home);
    }
    [Theory]
    [InlineData(null)]
    [InlineData("https://example.com/not-a-zip")]
    [InlineData("https://example.com/../../evil.zip")]
    public void AWrapperDistributionThatIsNotThereIsNull(string? url) =>
        Assert.Null(JavaToolHomes.FindWrapperDistribution(_workspace.Root, url));
}

/// <summary>What ProcRecipes may touch: output folders beside their build file, a java whose command line names the workspace, and the ps and CIM readers.</summary>
public sealed class ProcRecipesJavaTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void TargetAndBuildCountOnlyBesideTheirBuildFile()
    {
        _workspace.Text("api/pom.xml", "<project/>");
        _workspace.Text("api/target/a.class", "x");
        _workspace.Text("app/build.gradle.kts", "x");
        _workspace.Text("app/build/a.class", "x");
        _workspace.Text("docs/target/keep.txt", "x");
        _workspace.Text("docs/build/keep.txt", "x");

        Assert.True(ProcRecipes.IsOutputFolder(_workspace.PathOf("api"), "target"));
        Assert.True(ProcRecipes.IsOutputFolder(_workspace.PathOf("app"), "build"));
        Assert.False(ProcRecipes.IsOutputFolder(_workspace.PathOf("docs"), "target"));
        Assert.False(ProcRecipes.IsOutputFolder(_workspace.PathOf("docs"), "build"));
    }

    [Fact]
    public void ADryRunDeletesNothingAndARealRunDeletesOnlyOutput()
    {
        _workspace.Text("api/pom.xml", "<project/>");
        _workspace.Text("api/target/a.class", "x");
        _workspace.Text("docs/build/keep.txt", "x");
        var lines = new List<string>();

        ProcRecipes.DeleteOutputs(_workspace.Root, dryRun: true, lines.Add, CancellationToken.None);
        Assert.True(Directory.Exists(_workspace.PathOf("api/target")));
        Assert.Contains(lines, l => l.Contains("Would delete api/target", StringComparison.Ordinal));

        ProcRecipes.DeleteOutputs(_workspace.Root, dryRun: false, lines.Add, CancellationToken.None);
        Assert.False(Directory.Exists(_workspace.PathOf("api/target")));
        Assert.True(File.Exists(_workspace.PathOf("docs/build/keep.txt")));
    }

    [Fact]
    public void AJavaCommandLineMustNameThePathOfTheWorkspace()
    {
        var root = Path.GetFullPath(_workspace.Root);
        var sep = Path.DirectorySeparatorChar;

        Assert.True(ProcRecipes.NamesPathInside($"/jdk/bin/java -classpath {root}{sep}target{sep}classes org.x.App", root));
        Assert.True(ProcRecipes.NamesPathInside($"java -Dmaven.multiModuleProjectDirectory={root} org.Launcher", root));
        Assert.True(ProcRecipes.NamesPathInside($"java -jar \"{root}{sep}app.jar\"", root));
        Assert.False(ProcRecipes.NamesPathInside($"java -jar {root}-other{sep}app.jar", root));
        Assert.False(ProcRecipes.NamesPathInside("java -jar /opt/other/app.jar", root));
    }

    [Fact]
    public void PsOutputIsRead()
    {
        var list = ProcessCommandLines.ParsePs("  101 /usr/bin/java -cp x org.gradle.launcher.daemon.bootstrap.GradleDaemon 8.10\n  202 zsh\nbad line\n");

        Assert.Equal([(101, "/usr/bin/java -cp x org.gradle.launcher.daemon.bootstrap.GradleDaemon 8.10"), (202, "zsh")], list);
    }

    [Fact]
    public void CimJsonIsRead()
    {
        Assert.Equal([(4, "java -jar a.jar")], ProcessCommandLines.ParseCimJson("[{\"ProcessId\":4,\"CommandLine\":\"java -jar a.jar\"},{\"ProcessId\":5,\"CommandLine\":null}]"));
        Assert.Equal([(9, "x")], ProcessCommandLines.ParseCimJson("{\"ProcessId\":9,\"CommandLine\":\"x\"}"));
        Assert.Empty(ProcessCommandLines.ParseCimJson("not json"));
        Assert.Empty(ProcessCommandLines.ParseCimJson(string.Empty));
    }

    [Fact]
    public void TheDaemonMarkersAreTheThreeDaemons() =>
        Assert.Equal(3, ProcRecipes.JavaDaemonMarkers.Count);
}
