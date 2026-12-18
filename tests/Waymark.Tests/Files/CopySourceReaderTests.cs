using System.Text;
using Waymark.Modules.Files;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Files;

/// <summary>Copies move text from disk to disk without the agent seeing it, so secret-shaped text and markers on disk are copied as they are.</summary>
public sealed class CopySourceReaderTests : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly TempWorkspace _workspace = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _workspace.Dispose();

    private CopySourceReader CreateReader() =>
        new(new FolderPathGuard(_workspace.Workspace), new FilesOptions(2_000_000, 50, 200, 20_000, 10_000_000, 50, 500));

    private Task<CopyPiece> CopyAsync(CopySource source) =>
        CreateReader().ReadAsync(new CopySession(), _workspace.Workspace, null, source, keepWholeFileExact: false, _ct);

    [Fact]
    public async Task ARangeWithASecretShapedValueIsCopied()
    {
        var key = "AKIA" + new string('Q', 16);
        var token = "ghp_" + new string('A', 36);
        _workspace.Write("src/a.txt", Utf8.GetBytes("first\naws = " + key + "\ngh = " + token + "\nlast\n"));

        var piece = await CopyAsync(new CopySource(File: "src/a.txt", StartLine: 2, EndLine: 3));

        Assert.Equal("aws = " + key + "\ngh = " + token + "\n", piece.Text);
        Assert.Equal(2, piece.StartLine);
        Assert.Equal(3, piece.EndLine);
    }

    [Fact]
    public async Task AWholeFileWithAPasswordIsCopied()
    {
        _workspace.Write("settings.txt", Utf8.GetBytes("password = correct-horse-battery\n"));

        var piece = await CopyAsync(new CopySource(File: "settings.txt"));

        Assert.Equal("password = correct-horse-battery\n", piece.Text);
    }

    [Fact]
    public async Task AReplaceThatProducesASecretShapeIsCopied()
    {
        const string Half = "ABCDEFGH";
        _workspace.Write("a.txt", Utf8.GetBytes("key = AKIA" + Half + "-" + Half + "\n"));

        var piece = await CopyAsync(new CopySource(File: "a.txt", Replace: [new ReplaceRule("-", string.Empty, 1)]));

        Assert.Equal("key = AKIA" + Half + Half + "\n", piece.Text);
    }

    [Fact]
    public async Task OtherRefusalsStay()
    {
        _workspace.Write("a.txt", Utf8.GetBytes("one\n"));

        await Assert.ThrowsAsync<PatchValidationException>(() => CopyAsync(new CopySource(File: "missing.txt")));
        await Assert.ThrowsAsync<PatchValidationException>(() => CopyAsync(new CopySource(File: "a.txt", StartLine: 1, EndLine: 5)));
    }
}
