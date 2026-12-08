using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>
/// Redaction false positives from the Java lab: a printf placeholder after a password name (N20) and the last part of a qualified Java class name
/// (N33) stay readable; a real value in the same places is still hidden.
/// </summary>
public sealed class RedactionLabFalsePositivesTests
{
    // Built at run time so no secret-shaped literal sits in the repository.
    private static string Value() => string.Concat("Xk29", "fQp7", "Lm3z");

    [Theory]
    [InlineData("printf 'storeFile=keys/release.jks\\nstorePassword=%s\\nkeyPassword=%s\\n' \"$a\" \"$b\"")]
    [InlineData("jdbc:mysql://db/shop?user=shop&password=%s")]
    [InlineData("String.format(\"password=%-8s;\", x)")]
    [InlineData("signing.password=%d")]
    public void APrintfPlaceholderIsAFormatNotASecret(string text)
    {
        var result = SensitiveDataScanner.Redact(text);

        Assert.Equal(text, result.Text);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void ARealValueAfterAPasswordNameIsStillHidden()
    {
        var result = SensitiveDataScanner.Redact("Server=db;Password=" + Value() + ";");

        Assert.DoesNotContain(Value(), result.Text, StringComparison.Ordinal);
        Assert.NotEmpty(result.Findings);
    }

    [Theory]
    [InlineData("mail.smtp.password=$(rand 12)")]
    [InlineData("DB_PASSWORD=$(openssl rand -hex 16)")]
    public void AShellCommandSubstitutionIsHowTheValueIsMadeNotTheValue(string text) =>
        Assert.Equal(text, SensitiveDataScanner.Redact(text).Text);


    [Fact]
    public void AMarkdownRowWithAShellSubstitutionStaysReadable()
    {
        const string row = "| R-N20a | line 37 of make-fixtures.sh (`mail.smtp.password=$( … )`) still redacted | a shell command substitution `$( … )` | call | expect |";

        Assert.Equal(row, SensitiveDataScanner.Redact(row).Text);
    }

    [Fact]
    public void AHiddenValueInATableCellLeavesTheRestOfTheRow()
    {
        var row = $"| R-X | `Password={Value()}` | the next cell | the last cell |";

        var text = SensitiveDataScanner.Redact(row).Text;

        Assert.DoesNotContain(Value(), text, StringComparison.Ordinal);
        Assert.EndsWith("` | the next cell | the last cell |", text, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("Could not create an instance of type com.android.build.gradle.internal.errors.DeprecationReporterImplementationForTests.")]
    [InlineData("at org.example.generated.VeryLongGeneratedServiceImplementationName.run(Main.java:12)")]
    public void TheLastPartOfAQualifiedClassNameStaysReadable(string text)
    {
        var result = SensitiveDataScanner.Redact(text);

        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void AGradleBuildServiceNameWithItsClassLoaderIdStaysReadable()
    {
        // AGP names a shared build service class name + '_' + a per-class-loader id: a UUID (seen in run #1090), or a hex run.
        var uuid = Guid.NewGuid().ToString("D");
        var hex = string.Concat(Enumerable.Repeat("3f2a9c", 6))[..32];
        foreach (var id in new[] { uuid, hex })
        {
            var text = $"> Failed to create service 'com.android.build.gradle.internal.errors.AndroidProblemReporterProvider_{id}'.";

            Assert.Equal(text, SensitiveDataScanner.Redact(text).Text);
        }
    }

    [Fact]
    public void ARandomTokenAfterADotWithAnUnderscoreIsStillHidden()
    {
        var token = string.Concat("Ab3dEf9GhIjK2lMn", "_OpQr5StUvWx7YzAbQ8rT");

        Assert.DoesNotContain(token, SensitiveDataScanner.Redact("key." + token).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AMachineMadeTokenAfterADotIsStillHidden()
    {
        var token = string.Concat("Ab3dEf9GhIjK2lMn", "OpQr5StUvWx7YzAb", "Q8rT");

        var result = SensitiveDataScanner.Redact("key." + token);

        Assert.DoesNotContain(token, result.Text, StringComparison.Ordinal);
    }
}
