using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>
/// RN5 of the Java lab: Markdown that talks about a secret-named setting (inline code, table rows) is not a secret. The rows are the lab's own
/// RETEST-2-PLAN.md lines that were hidden.
/// </summary>
public sealed class RedactionMarkdownTests
{
    public static TheoryData<string> Readable => new()
    {
        "| R-N20a | line 37 of make-fixtures.sh (`mail.smtp.password=$(...)`) still redacted | a shell command substitution `$( … )` as the whole value is a placeholder, like `${VAR}` | `code_read(...)` | as written |",
        "| RN5 | the R-N20a row of this file was hidden from `mail.smtp.password=` to the end of the line | a backtick now closes a placeholder (`` `x=$( … )` ``) | call | expect |",
        "Set `password=` in the file.",
        "`mail.smtp.password=$( … )`",
        "`mail.smtp.password=$(rand 8)`",
        "password=$(...)",
        "(`mail.smtp.password=$(...)`) still",
    };

    [Theory]
    [MemberData(nameof(Readable))]
    public void MarkdownAboutASecretSettingStaysReadable(string text)
    {
        var result = SensitiveDataScanner.Redact(text);

        Assert.Empty(result.Findings.Select(f => f.Kind));
        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void ARealValueInMarkdownCodeIsStillHidden()
    {
        var value = string.Concat("Xk29", "fQp7", "Lm3z");

        Assert.DoesNotContain(value, SensitiveDataScanner.Redact($"| row | `mail.smtp.password={value}` | next |").Text, StringComparison.Ordinal);
        Assert.DoesNotContain(value, SensitiveDataScanner.Redact($"password=`{value}`").Text, StringComparison.Ordinal);
    }
}
