using Waymark.Modules.Commands.Execution;

namespace Waymark.Tests.Commands;

/// <summary>Maven, Gradle, javac, Error Prone, Checkstyle, SpotBugs, PMD and Spotless output, captured as text, read into located findings and test totals.</summary>
public sealed class DiagnosticsParserJavaTests
{
    private const string Root = "/work/petclinic";

    [Fact]
    public void MavenCompilerErrorsAndWarnings()
    {
        const string output = """
            [INFO] --- compiler:3.13.0:compile (default-compile) @ spring-petclinic ---
            [WARNING] /work/petclinic/src/main/java/org/x/Owner.java:[14,8] deprecation: Foo in org.x has been deprecated
            [ERROR] /work/petclinic/src/main/java/org/x/OwnerController.java:[42,17] cannot find symbol
            [ERROR] Failed to execute goal org.apache.maven.plugins:maven-compiler-plugin:3.13.0:compile (default-compile) on project spring-petclinic: Compilation failure
            """;

        var found = DiagnosticsParser.ParseJava(output, Root);

        var error = found.First(d => d.File is not null && d.IsError);
        Assert.Equal(("src/main/java/org/x/OwnerController.java", 42, "javac", "cannot find symbol"), (error.File, error.Line, error.Code, error.Message));
        Assert.Contains(found, d => !d.IsError && d.Line == 14);
        Assert.Contains(found, d => d.Code == "maven" && d.Message.Contains("in module spring-petclinic", StringComparison.Ordinal));
    }

    [Fact]
    public void JavacThroughGradleAppendsSymbolAndLocation()
    {
        const string output = """
            > Task :compileJava FAILED
            /work/petclinic/src/main/java/org/x/Vet.java:12: error: cannot find symbol
                    return specialtiez;
                           ^
              symbol:   variable specialtiez
              location: class Vet
            1 error
            """;

        var error = Assert.Single(DiagnosticsParser.ParseJava(output, Root), d => d.File is not null);

        Assert.Equal("src/main/java/org/x/Vet.java", error.File);
        Assert.Equal(12, error.Line);
        Assert.Equal("cannot find symbol symbol:   variable specialtiez location: class Vet", error.Message);
    }

    [Fact]
    public void ErrorProneNamesTheCheck()
    {
        const string output = "/work/petclinic/src/main/java/org/x/Pet.java:30: warning: [MissingOverride] toString implements method in Object; expected @Override";

        var warning = Assert.Single(DiagnosticsParser.ParseJava(output, Root));

        Assert.False(warning.IsError);
        Assert.Equal("MissingOverride", warning.Code);
        Assert.StartsWith("toString implements", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckstyleThroughGradle()
    {
        const string output = "[ant:checkstyle] [WARN] /work/petclinic/src/main/java/org/x/Pet.java:7:1: Missing a Javadoc comment. [MissingJavadocType]";

        var warning = Assert.Single(DiagnosticsParser.ParseJava(output, Root));

        Assert.Equal(("MissingJavadocType", "src/main/java/org/x/Pet.java", 7, false), (warning.Code, warning.File, warning.Line, warning.IsError));
    }

    [Fact]
    public void SpotBugsAndPmd()
    {
        const string output = """
            [ERROR] Medium: Possible null pointer dereference of name in org.x.Owner.getName() [org.x.Owner] At Owner.java:[line 55] NP_NULL_ON_SOME_PATH
            [WARNING] PMD Failure: org.x.Visit:21 Rule:UnusedLocalVariable Priority:3 Avoid unused local variables such as 'x'.
            """;

        var found = DiagnosticsParser.ParseJava(output, Root);

        Assert.Contains(found, d => d.Code == "NP_NULL_ON_SOME_PATH" && d.File == "Owner.java" && d.Line == 55 && d.IsError);
        Assert.Contains(found, d => d.Code == "UnusedLocalVariable" && d.File == "org/x/Visit.java" && d.Line == 21);
    }

    [Fact]
    public void SpotlessListsEachFile()
    {
        const string output = """
            [ERROR] Failed to execute goal com.diffplug.spotless:spotless-maven-plugin:2.43.0:check (default-cli) on project petclinic: The following files had format violations:
            [ERROR]     src/main/java/org/x/Owner.java
            [ERROR]     src/main/java/org/x/Pet.java
            [ERROR] Run 'mvn spotless:apply' to fix these violations.
            """;

        var files = DiagnosticsParser.ParseJava(output, Root).Where(d => d.Code == "spotless").Select(d => d.File).ToList();

        Assert.Equal(["src/main/java/org/x/Owner.java", "src/main/java/org/x/Pet.java"], files);
    }

    [Fact]
    public void AMultiModuleFailureNamesTheModule()
    {
        const string output = """
            [INFO] Reactor Summary for parent 1.0:
            [INFO] core ............................................... SUCCESS [  1.2 s]
            [INFO] web ................................................ FAILURE [  0.8 s]
            """;

        var failure = Assert.Single(DiagnosticsParser.ParseJava(output, Root));

        Assert.Equal("Module web failed.", failure.Message);
    }

    [Fact]
    public void GradleWhatWentWrong()
    {
        const string output = """
            FAILURE: Build failed with an exception.

            * What went wrong:
            Execution failed for task ':app:compileJava'.
            > Compilation failed; see the compiler error output for details.

            * Try:
            > Run with --stacktrace option to get the stack trace.
            """;

        var failure = Assert.Single(DiagnosticsParser.ParseJava(output, Root));

        Assert.Equal("gradle", failure.Code);
        Assert.Contains("Execution failed for task ':app:compileJava'.", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[ERROR] Failed to execute goal on project app: Could not resolve dependencies for project com.x:app:jar:1.0: Could not find artifact com.acme:secret:jar:2.0")]
    [InlineData("[ERROR] Failed to execute goal on project app: Could not transfer artifact com.acme:a:pom:1 from/to acme (https://repo.acme.com): status code: 401, reason phrase: Unauthorized")]
    public void ResolutionFailuresGetAPrivateRepositoryHint(string line)
    {
        var failure = Assert.Single(DiagnosticsParser.ParseJava(line, Root));

        Assert.Equal("resolve", failure.Code);
        Assert.Contains("settings.xml", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KotlinErrors()
    {
        var error = Assert.Single(DiagnosticsParser.ParseJava("e: file:///work/petclinic/src/main/kotlin/App.kt:9:5 Unresolved reference: foo", Root));

        Assert.Equal(("kotlinc", "src/main/kotlin/App.kt", 9, true), (error.Code, error.File, error.Line, error.IsError));
    }

    [Fact]
    public void SurefireTotalsAreSummedOverModules()
    {
        const string output = """
            [INFO] Tests run: 3, Failures: 0, Errors: 0, Skipped: 0, Time elapsed: 0.5 s - in org.x.ATest
            [INFO] Results:
            [INFO] Tests run: 10, Failures: 0, Errors: 0, Skipped: 1
            [INFO] Results:
            [ERROR] Failures:
            [ERROR]   OwnerTests.shouldFind:42 expected: <1> but was: <2>
            [ERROR] Tests run: 5, Failures: 1, Errors: 1, Skipped: 0
            [INFO] Results:
            [INFO] Tests run: 7, Failures: 0, Errors: 0, Skipped: 2
            """;

        var summary = DiagnosticsParser.ParseJavaTests(output)!;

        Assert.Equal((22, 2, 3, 17), (summary.Total, summary.Failed, summary.Skipped, summary.Passed));
        Assert.Equal(["OwnerTests.shouldFind"], summary.FailedTests);
    }

    [Fact]
    public void GradleFailedTestLines()
    {
        const string output = """
            OwnerControllerTests > testProcessFindFormSuccess() FAILED
                org.opentest4j.AssertionFailedError at OwnerControllerTests.java:88
            12 tests completed, 1 failed, 2 skipped
            """;

        var summary = DiagnosticsParser.ParseJavaTests(output)!;

        Assert.Equal((12, 1, 2, 9), (summary.Total, summary.Failed, summary.Skipped, summary.Passed));
        Assert.Equal(["OwnerControllerTests.testProcessFindFormSuccess()"], summary.FailedTests);
    }

    [Fact]
    public void NoTestOutputIsNull() => Assert.Null(DiagnosticsParser.ParseJavaTests("BUILD SUCCESSFUL in 3s"));

    [Fact]
    public void ARootCompileErrorIsListedBeforeTheCannotFindSymbolErrorsItCaused()
    {
        const string output = """
            [ERROR] /work/petclinic/src/main/java/org/x/api/AController.java:[10,9] cannot find symbol
            [ERROR]   symbol:   variable log
            [ERROR]   location: class AController
            [ERROR] /work/petclinic/src/main/java/org/x/api/BController.java:[12,9] cannot find symbol
            [ERROR]   symbol:   method getName()
            [ERROR]   location: class Owner
            [ERROR] /work/petclinic/src/main/java/org/x/model/Owner.java:[31,20] variable name is already defined in class org.x.model.Owner
            [ERROR] Failed to execute goal org.apache.maven.plugins:maven-compiler-plugin:3.13.0:compile (default-compile) on project spring-petclinic: Compilation failure
            """;

        var found = DiagnosticsParser.ParseJava(output, Root);

        Assert.Equal(
            ["src/main/java/org/x/model/Owner.java", "src/main/java/org/x/api/AController.java", "src/main/java/org/x/api/BController.java", null],
            found.Where(d => d.IsError).Select(d => d.File));
        Assert.Equal("cannot find symbol symbol:   variable log location: class AController", found[1].Message);
    }

    [Fact]
    public void TheHintNamesLombokWhenGeneratedMembersAreMissing()
    {
        const string output = """
            /work/petclinic/src/main/java/org/x/Vet.java:12: error: cannot find symbol
              symbol:   method getSpecialties()
              location: variable vet of type Vet
            """;

        var hint = DiagnosticsParser.JavaCascadeHint(DiagnosticsParser.ParseJava(output, Root));

        Assert.NotNull(hint);
        Assert.Contains("Lombok did not run", hint, StringComparison.Ordinal);
        Assert.Contains("annotation processor path", hint, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHintAsksToFixTheRootErrorsFirst()
    {
        const string output = """
            /work/petclinic/src/main/java/org/x/Vet.java:12: error: cannot find symbol
              symbol:   variable specialtiez
            /work/petclinic/src/main/java/org/x/Pet.java:3: error: ';' expected
            """;

        var hint = DiagnosticsParser.JavaCascadeHint(DiagnosticsParser.ParseJava(output, Root));

        Assert.NotNull(hint);
        Assert.Contains("1 'cannot find symbol' error(s)", hint, StringComparison.Ordinal);
        Assert.Contains("Fix the errors above them first", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("Lombok", hint, StringComparison.Ordinal);
    }

    [Fact]
    public void ALoneTypoNeedsNoHint()
    {
        const string output = """
            /work/petclinic/src/main/java/org/x/Vet.java:12: error: cannot find symbol
              symbol:   variable specialtiez
            """;

        Assert.Null(DiagnosticsParser.JavaCascadeHint(DiagnosticsParser.ParseJava(output, Root)));
    }

    [Fact]
    public void NoCascadesNeedNoHint() =>
        Assert.Null(DiagnosticsParser.JavaCascadeHint(DiagnosticsParser.ParseJava("/work/petclinic/src/main/java/org/x/Pet.java:3: error: ';' expected", Root)));

    [Theory]
    [InlineData("cannot find symbol symbol:   method getName()", true)]
    [InlineData("cannot find symbol symbol: method isActive()", true)]
    [InlineData("cannot find symbol symbol:   method builder()", true)]
    [InlineData("cannot find symbol symbol:   class LoanBuilder", true)]
    [InlineData("cannot find symbol symbol:   variable log", true)]
    [InlineData("cannot find symbol symbol:   method getaway()", false)]
    [InlineData("cannot find symbol symbol:   variable logger", false)]
    public void LombokMembersAreRecognised(string message, bool lombok)
    {
        var hint = DiagnosticsParser.JavaCascadeHint([new BuildDiagnostic(true, "javac", "A.java", 1, message)]);

        Assert.Equal(lombok, hint is not null);
    }
}
