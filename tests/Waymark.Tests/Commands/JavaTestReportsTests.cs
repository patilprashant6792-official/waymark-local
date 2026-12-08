using Waymark.Modules.Commands.Execution;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>Test totals from the JUnit XML reports a run wrote, across modules; stale and hostile files are left out.</summary>
public sealed class JavaTestReportsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void PassFailErrorAndSkipOverMavenAndGradleModules()
    {
        _workspace.Text("core/target/surefire-reports/TEST-org.x.ATest.xml", Suite("org.x.ATest", tests: 3, failures: 1, errors: 0, skipped: 1, failed: "shouldA"));
        _workspace.Text("web/target/failsafe-reports/TEST-org.x.BIT.xml", Suite("org.x.BIT", tests: 2, failures: 0, errors: 1, skipped: 0, failed: "shouldB"));
        _workspace.Text("app/build/test-results/test/TEST-org.x.CTest.xml", Suite("org.x.CTest", tests: 5, failures: 0, errors: 0, skipped: 0, failed: null));

        var summary = JavaTestReports.Read(_workspace.Root, null)!;

        Assert.Equal((10, 2, 1, 7), (summary.Total, summary.Failed, summary.Skipped, summary.Passed));
        Assert.Equal(["org.x.ATest.shouldA", "org.x.BIT.shouldB"], summary.FailedTests.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ReportsOlderThanTheRunAreIgnored()
    {
        _workspace.Text("target/surefire-reports/TEST-old.xml", Suite("old", 4, 0, 0, 0, null));
        File.SetLastWriteTimeUtc(_workspace.PathOf("target/surefire-reports/TEST-old.xml"), DateTime.UtcNow.AddHours(-1));

        Assert.Null(JavaTestReports.Read(_workspace.Root, DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    [Fact]
    public void AHostileFileIsSkipped()
    {
        _workspace.Text("target/surefire-reports/TEST-evil.xml", "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><testsuite tests=\"1\">&e;</testsuite>");
        _workspace.Text("target/surefire-reports/TEST-good.xml", Suite("good", 2, 0, 0, 0, null));

        var summary = JavaTestReports.Read(_workspace.Root, null)!;

        Assert.Equal(2, summary.Total);
    }

    [Fact]
    public void ReportsOutsideReportFoldersAreNotRead()
    {
        _workspace.Text("src/test/resources/TEST-fixture.xml", Suite("fixture", 9, 9, 0, 0, null));
        _workspace.Text("other/surefire-reports/TEST-x.xml", Suite("x", 9, 9, 0, 0, null));

        Assert.Null(JavaTestReports.Read(_workspace.Root, null));
    }

    [Fact]
    public void NoReportsGiveNull() => Assert.Null(JavaTestReports.Read(_workspace.Root, null));

    [Fact]
    public void AMissingFolderGivesNull() => Assert.Null(JavaTestReports.Read(_workspace.PathOf("nope"), null));

    [Fact]
    public void IntegrationAskedButOnlyFailingUnitReportsSaysTheyNeverRan()
    {
        _workspace.Text("target/surefire-reports/TEST-org.x.ATest.xml", Suite("org.x.ATest", tests: 67, failures: 1, errors: 0, skipped: 0, failed: "shouldA"));

        var summary = JavaTestReports.Read(_workspace.Root, null, integrationRequested: true)!;

        Assert.Equal((67, 1), (summary.Total, summary.Failed));
        Assert.Equal([JavaTestReports.IntegrationNotRunAfterFailures], summary.Notes);
        Assert.Contains("integration tests not run", summary.Notes[0], StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrationAskedWithPassingUnitsButNoFailsafeReportsSaysSo()
    {
        _workspace.Text("target/surefire-reports/TEST-org.x.ATest.xml", Suite("org.x.ATest", tests: 3, failures: 0, errors: 0, skipped: 0, failed: null));

        var summary = JavaTestReports.Read(_workspace.Root, null, integrationRequested: true)!;

        Assert.Equal([JavaTestReports.IntegrationNotRun], summary.Notes);
    }

    [Fact]
    public void FailsafeReportsMeanTheIntegrationTestsRan()
    {
        _workspace.Text("target/surefire-reports/TEST-org.x.ATest.xml", Suite("org.x.ATest", tests: 3, failures: 0, errors: 0, skipped: 0, failed: null));
        _workspace.Text("target/failsafe-reports/TEST-org.x.BIT.xml", Suite("org.x.BIT", tests: 5, failures: 0, errors: 0, skipped: 0, failed: null));

        var summary = JavaTestReports.Read(_workspace.Root, null, integrationRequested: true)!;

        Assert.Equal(8, summary.Total);
        Assert.Empty(summary.Notes);
    }

    [Fact]
    public void GradleIntegrationTestReportsCount()
    {
        _workspace.Text("app/build/test-results/integrationTest/TEST-org.x.CIT.xml", Suite("org.x.CIT", tests: 2, failures: 0, errors: 0, skipped: 0, failed: null));

        Assert.Empty(JavaTestReports.Read(_workspace.Root, null, integrationRequested: true)!.Notes);
    }

    [Fact]
    public void AStaleFailsafeReportDoesNotCountAsThisRun()
    {
        _workspace.Text("target/surefire-reports/TEST-org.x.ATest.xml", Suite("org.x.ATest", tests: 3, failures: 1, errors: 0, skipped: 0, failed: "shouldA"));
        _workspace.Text("target/failsafe-reports/TEST-org.x.BIT.xml", Suite("org.x.BIT", tests: 5, failures: 0, errors: 0, skipped: 0, failed: null));
        File.SetLastWriteTimeUtc(_workspace.PathOf("target/failsafe-reports/TEST-org.x.BIT.xml"), DateTime.UtcNow.AddHours(-1));

        var summary = JavaTestReports.Read(_workspace.Root, DateTimeOffset.UtcNow.AddMinutes(-1), integrationRequested: true)!;

        Assert.Equal(3, summary.Total);
        Assert.Equal([JavaTestReports.IntegrationNotRunAfterFailures], summary.Notes);
    }

    [Fact]
    public void WithoutIntegrationAskedThereIsNoNote()
    {
        _workspace.Text("target/surefire-reports/TEST-org.x.ATest.xml", Suite("org.x.ATest", tests: 3, failures: 1, errors: 0, skipped: 0, failed: "shouldA"));

        Assert.Empty(JavaTestReports.Read(_workspace.Root, null)!.Notes);
    }

    [Theory]
    [InlineData("java -cp m.jar org.codehaus.plexus.classworlds.launcher.Launcher -B verify", true)]
    [InlineData("java -cp g.jar org.gradle.wrapper.GradleWrapperMain integrationTest", true)]
    [InlineData("java -cp g.jar org.gradle.wrapper.GradleWrapperMain :app:integrationTest --tests \"*IT\"", true)]
    [InlineData("java -cp m.jar org.codehaus.plexus.classworlds.launcher.Launcher -B test", false)]
    [InlineData("java -cp g.jar org.gradle.wrapper.GradleWrapperMain :app:test", false)]
    [InlineData("java -cp m.jar Launcher -Dtest=VerifyTest test", false)]
    [InlineData(null, false)]
    public void TheCommandLineSaysWhetherIntegrationWasAsked(string? commandLine, bool expected) =>
        Assert.Equal(expected, JavaTestReports.AsksForIntegration(commandLine));

    private static string Suite(string name, int tests, int failures, int errors, int skipped, string? failed) =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><testsuite name=\"{name}\" tests=\"{tests}\" failures=\"{failures}\" errors=\"{errors}\" skipped=\"{skipped}\">" +
        $"<testcase classname=\"{name}\" name=\"ok\"/>" +
        (failed is null ? string.Empty : $"<testcase classname=\"{name}\" name=\"{failed}\"><{(failures > 0 ? "failure" : "error")} message=\"m\"/></testcase>") +
        "</testsuite>";
}
