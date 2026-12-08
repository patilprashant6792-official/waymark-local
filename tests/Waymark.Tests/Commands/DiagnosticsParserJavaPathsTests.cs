using Waymark.Modules.Commands.Execution;
using Waymark.Tests.Support;

namespace Waymark.Tests.Commands;

/// <summary>
/// N28 and N31 of the Java lab: Checkstyle and Spotless findings get workspace-relative paths, Checkstyle through Maven is labelled checkstyle, and
/// Gradle Spotless reports every file, not only the first.
/// </summary>
public sealed class DiagnosticsParserJavaPathsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void MavenCheckstyleIsLabelledAndPlacedInItsModule()
    {
        _temp.Write("lab/01/petstore-service/src/main/java/com/acme/PricingPolicy.java", "class PricingPolicy {}");
        _temp.Write("lab/01/petstore-web/src/main/java/com/acme/Web.java", "class Web {}");
        var output = string.Join('\n',
            "[INFO] --- checkstyle:3.6.0:check (validate) @ petstore-service ---",
            "[WARNING] src/main/java/com/acme/PricingPolicy.java:[32] (sizes) LineLength: Line is longer than 140 characters (found 201).",
            "[INFO] --- checkstyle:3.6.0:check (validate) @ petstore-web ---",
            "[WARNING] src/main/java/com/acme/Web.java:[3] (sizes) LineLength: Line is longer than 140 characters (found 150).");

        var found = DiagnosticsParser.ParseJava(output, _temp.Root, _temp.PathOf("lab/01"));

        var pricing = Assert.Single(found, d => d.Line == 32);
        Assert.Equal(("checkstyle", "lab/01/petstore-service/src/main/java/com/acme/PricingPolicy.java", "LineLength: Line is longer than 140 characters (found 201)."),
            (pricing.Code, pricing.File, pricing.Message));
        Assert.Equal("lab/01/petstore-web/src/main/java/com/acme/Web.java", Assert.Single(found, d => d.Line == 3).File);
    }

    [Fact]
    public void ARelativePathIsMatchedWithAnAbsoluteOneInTheSameOutput()
    {
        var absolute = _temp.Write("ws/svc/src/main/java/A.java", "class A {}");
        var output = $"[WARN] {absolute}:9: Line is longer than 140 characters (found 142). [LineLength]\n" +
                     "[WARNING] src/main/java/A.java:[9] (sizes) LineLength: Line is longer than 140 characters (found 142).";

        var found = DiagnosticsParser.ParseJava(output, _temp.PathOf("ws"));

        Assert.Equal("svc/src/main/java/A.java", Assert.Single(found).File);
    }

    [Fact]
    public void APathThatMatchesNoFileIsKeptAsPrintedAndAnAbsoluteOneIsMadeRelative()
    {
        var output = "[ERROR] /elsewhere/B.java:[1,1] cannot find symbol\n[WARNING] src/main/java/Gone.java:[2] (sizes) LineLength: too long\n" +
                     $"[ERROR] {_temp.PathOf("x/C.java")}:[4,2] ';' expected";

        var found = DiagnosticsParser.ParseJava(output, _temp.Root, _temp.Root);

        Assert.Contains(found, d => d.File == "/elsewhere/B.java");
        Assert.Contains(found, d => d.File == "src/main/java/Gone.java");
        Assert.Contains(found, d => d.File == "x/C.java" && d.Code == "javac");
    }

    [Fact]
    public void GradleSpotlessReportsEveryFileAboveAndBelowItsDiffs()
    {
        foreach (var name in new[] { "Account", "Ledger", "LedgerApp", "Transaction" })
        {
            _temp.Write($"03/src/main/java/com/acme/ledger/{name}.java", "class X {}");
        }

        _temp.Write("03/src/test/java/com/acme/ledger/LedgerTest.java", "class T {}");
        var output = string.Join('\n',
            "* What went wrong:",
            "Execution failed for task ':spotlessJavaCheck'.",
            "> The following files had format violations:",
            "      src/main/java/com/acme/ledger/Account.java",
            "          @@ -9,22 +9,24 @@",
            "           import·lombok.Setter;",
            "          -····private·final·String·number;",
            "          +··private·final·String·number;",
            "      src/main/java/com/acme/ledger/Ledger.java",
            "          @@ -12,29 +12,34 @@",
            "      ... (44 more lines that didn't fit)",
            "  Violations also present in:",
            "      src/main/java/com/acme/ledger/LedgerApp.java",
            "      src/main/java/com/acme/ledger/Transaction.java",
            "      src/test/java/com/acme/ledger/LedgerTest.java",
            "  Run './gradlew :spotlessApply' to fix these violations.",
            "",
            "* Try:");

        var spotless = DiagnosticsParser.ParseJava(output, _temp.Root, _temp.PathOf("03")).Where(d => d.Code == "spotless").Select(d => d.File).ToList();

        Assert.Equal(5, spotless.Count);
        Assert.Contains("03/src/main/java/com/acme/ledger/Account.java", spotless);
        Assert.Contains("03/src/test/java/com/acme/ledger/LedgerTest.java", spotless);
    }

    [Fact]
    public void MavenSpotlessListsItsFilesWithoutTheDiffLines()
    {
        var lines = new[]
        {
            "[ERROR] The following files had format violations:",
            "[ERROR]     src/main/java/A.java",
            "[ERROR]         @@ -1,3 +1,3 @@",
            "[ERROR]         -class·A·{",
            "[ERROR]     src/main/java/B.java",
            "[ERROR] Run 'mvn spotless:apply' to fix these violations.",
            "[ERROR]     src/main/java/NotAViolation.java",
        };

        Assert.Equal(["src/main/java/A.java", "src/main/java/B.java"], DiagnosticsParser.SpotlessFiles(lines, 1));
    }
}
