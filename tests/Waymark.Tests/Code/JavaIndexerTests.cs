using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Languages.Java;
using Waymark.Tests.Support;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>Phase J1: the indexer shell (size limit, hash skip, decoding, line breaks, recovery, limits).</summary>
public sealed class JavaIndexerTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ItClaimsJavaFilesOnly()
    {
        var indexer = new JavaIndexer(Limits, NullLogger<JavaIndexer>.Instance);

        Assert.Equal(CodeLanguage.Java, indexer.Language);
        Assert.Equal([".java"], indexer.Extensions);
        Assert.Contains(".JAVA", indexer.Extensions);
    }

    [Fact]
    public async Task AFileOverTheLimitIsTooLarge()
    {
        var result = await IndexResultAsync("class A { void m() {} }", limits: new CodeIndexLimits(10, 100, 100));

        Assert.Equal(SyntaxIndexOutcome.TooLarge, result.Outcome);
        Assert.Null(result.File);
    }

    [Fact]
    public async Task AFileWithTheKnownHashIsUnchanged()
    {
        const string source = "class A {}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

        var result = await IndexResultAsync(source, knownHash: hash);

        Assert.Equal(SyntaxIndexOutcome.Unchanged, result.Outcome);
    }

    [Fact]
    public async Task AFileWithNulBytesIsNotText()
    {
        var path = _temp.PathOf("src/A.java");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [0x63, 0x6C, 0x00, 0x61, 0x73], _ct);

        var result = await new JavaIndexer(Limits, NullLogger<JavaIndexer>.Instance).IndexFileAsync(path, "src/A.java", null, _ct);

        Assert.Equal(SyntaxIndexOutcome.NotText, result.Outcome);
    }

    [Fact]
    public async Task CrlfLineBreaksGiveTheEditorsLineNumbers()
    {
        var file = await IndexAsync("class A {\r\n\r\n    void m() {\r\n        run();\r\n    }\r\n}\r\n");

        var m = Member(file, "m");
        Assert.Equal((3, 5), (m.StartLine, m.EndLine));
        Assert.Equal(4, Call(file, "run").Line);
        Assert.Equal(6, file.LineCount);
    }

    [Fact]
    public async Task ASyntaxErrorMidFileKeepsTheMembersBeforeAndAfterIt()
    {
        var file = await IndexAsync("""
            class A {
                void before() {}
                void broken( { int = ; }
                void after() {}
            }
            """);

        Assert.Contains(file.Members, m => m.Name == "before");
        Assert.Contains(file.Members, m => m.Name == "after");
    }

    [Fact]
    public async Task TheMemberLimitTruncatesTheFile()
    {
        var result = await IndexResultAsync("class A { void a() {} void b() {} void c() {} void d() {} }", limits: new CodeIndexLimits(1_000_000, 3, 100));

        Assert.True(result.Truncated);
        Assert.True(result.File!.Members.Count <= 3);
    }

    [Fact]
    public async Task Utf16WithAByteOrderMarkIsRead()
    {
        var path = _temp.PathOf("src/Wide.java");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "class Wide { void m() {} }", new UnicodeEncoding(bigEndian: false, byteOrderMark: true), _ct);

        var result = await new JavaIndexer(Limits, NullLogger<JavaIndexer>.Instance).IndexFileAsync(path, "src/Wide.java", null, _ct);

        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        Assert.Equal("Wide", Assert.Single(result.File!.Types).Name);
    }

    [Fact]
    public async Task AnEmptyFileIsIndexedWithNothingInIt()
    {
        var file = await IndexAsync(string.Empty);

        Assert.Equal(0, file.LineCount);
        Assert.Empty(file.Types);
        Assert.Empty(file.Members);
        Assert.Equal(CodeFileClassification.Source, file.Classification);
    }

    [Fact]
    public async Task TheStampCarriesThePathHashAndSize()
    {
        const string source = "class A {}\n";
        var file = await IndexAsync(source, "src/main/java/A.java");

        Assert.Equal("src/main/java/A.java", file.Stamp.RelativePath);
        Assert.Equal(Encoding.UTF8.GetByteCount(source), file.Stamp.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))), file.Stamp.Hash);
    }
}
