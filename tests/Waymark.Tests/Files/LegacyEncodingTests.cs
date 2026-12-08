using System.Text;
using Waymark.Modules.Files;

namespace Waymark.Tests.Files;

/// <summary>
/// Old Java files are not always UTF-8: a .properties file is ISO-8859-1 by specification and old sources can be Windows-1252. The file tools either
/// round-trip such a file byte for byte (when its bytes are plain ASCII) or refuse it; they never rewrite it in another encoding.
/// </summary>
public sealed class LegacyEncodingTests
{
    // "greeting=café" with the é as the single ISO-8859-1 byte 0xE9.
    private static readonly byte[] Latin1Properties = [.. "greeting=caf"u8, 0xE9, (byte)'\n'];

    // A Windows-1252 comment with curly quotes (0x93, 0x94).
    private static readonly byte[] Windows1252Source = [.. "// "u8, 0x93, .. "quoted"u8, 0x94, .. "\nclass A {}\n"u8];

    [Fact]
    public void ALatin1PropertiesFileWithAnAccentIsRefusedNotRewritten()
    {
        var format = TextFileFormat.Detect(Latin1Properties);

        Assert.Throws<DecoderFallbackException>(() => format.DecodeStrict(Latin1Properties));
    }

    [Fact]
    public void AWindows1252SourceWithCurlyQuotesIsRefusedNotRewritten()
    {
        var format = TextFileFormat.Detect(Windows1252Source);

        Assert.Throws<DecoderFallbackException>(() => format.DecodeStrict(Windows1252Source));
    }

    [Fact]
    public void APropertiesFileThatWritesItsAccentsAsUnicodeEscapesRoundTripsByteForByte()
    {
        var original = Encoding.ASCII.GetBytes("# Messages\r\ngreeting=caf\\u00e9\r\nfarewell=au revoir\r\n");

        var format = TextFileFormat.Detect(original);
        var text = format.DecodeStrict(original);

        Assert.Equal(original, format.Encode(text));
        Assert.Equal(original, format.EncodeExact(text));
    }

    [Fact]
    public void AnEditedAsciiPropertiesFileKeepsItsLineEndingsAndStaysAscii()
    {
        var original = Encoding.ASCII.GetBytes("a=1\r\nb=2\r\n");
        var format = TextFileFormat.Detect(original);

        var edited = format.Encode(format.DecodeStrict(original).Replace("b=2", "b=3", StringComparison.Ordinal));

        Assert.Equal(Encoding.ASCII.GetBytes("a=1\r\nb=3\r\n"), edited);
    }
}
