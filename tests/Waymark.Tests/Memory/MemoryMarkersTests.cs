using Waymark.Core.Security;
using Waymark.Modules.Code.Memory;

namespace Waymark.Tests.Memory;

/// <summary>Flows and notes refuse only Waymark's own redaction markers; secret-shaped text the agent writes is stored as it is.</summary>
public sealed class MemoryMarkersTests
{
    [Theory]
    [InlineData("")]
    [InlineData("src/A.cs:A.Run | the trigger")]
    [InlineData("password = correct-horse-battery")]
    [InlineData("see [redacted: in the scanner")]
    public void TextWithoutAFinishedMarkerPasses(string text) => MemoryMarkers.Refuse(text, "note");

    [Fact]
    public void SecretShapedTokensPass()
    {
        MemoryMarkers.Refuse("token " + "ghp_" + new string('A', 36), "flow");
        MemoryMarkers.Refuse("key " + "AKIA" + new string('Q', 16), "flow");
    }

    [Theory]
    [InlineData("aws-access-key")]
    [InlineData("1password-secret-key")]
    public void AFinishedMarkerIsRefusedAndNamesTheSubject(string kind)
    {
        var ex = Assert.Throws<ArgumentException>(() => MemoryMarkers.Refuse("use " + SensitiveDataScanner.Marker(kind) + " here", "flow"));

        Assert.StartsWith("The flow contains a [redacted:...] marker", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NullIsRefused() => Assert.Throws<ArgumentNullException>(() => MemoryMarkers.Refuse(null!, "note"));
}
