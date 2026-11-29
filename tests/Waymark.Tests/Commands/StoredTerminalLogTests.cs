using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.Commands.Execution;
using Waymark.Tests.Support;

namespace Waymark.Tests.Commands;

/// <summary>
/// The stored log of a terminal run, once the run has ended: recognisable secrets are hidden in it and its rotated files, every line keeps its
/// number and its own line ending, a key block is hidden even where the file is read in parts, and a file without secrets is left as it was.
/// </summary>
public sealed class StoredTerminalLogTests : IDisposable
{
    private const int Files = 3;

    // Secret-shaped values are built at run time, so no token-like literal sits in the repository.
    private static readonly string Value = "q" + new string('9', 15);
    private static readonly string KeyBegin = "-----BEGIN " + "PRIVATE KEY-----";
    private static readonly string KeyEnd = "-----END " + "PRIVATE KEY-----";

    private readonly TempDirectory _runs = new();
    private readonly TempDirectory _outside = new();

    public void Dispose()
    {
        _runs.Dispose();
        _outside.Dispose();
    }

    [Fact]
    public void ASecretIsHiddenAndEveryLineKeepsItsNumberAndEnding()
    {
        var path = _runs.PathOf("run-7.log");
        var text = "start\r\nexport API_KEY=" + Value + "\r\nmiddle\n" + Key() + "after key\nlast";
        File.WriteAllText(path, text);

        var hidden = RunOutputFiles.HideSecrets(path, _runs.Root, Files, NullLogger.Instance);

        var stored = File.ReadAllText(path);
        Assert.Equal(2, hidden);
        Assert.DoesNotContain(Value, stored);
        Assert.DoesNotContain("PRIVATE KEY", stored);
        Assert.Equal(Count(text, '\n'), Count(stored, '\n'));
        Assert.Equal(Count(text, '\r'), Count(stored, '\r'));
        Assert.StartsWith("start\r\nexport API_KEY=[redacted:", stored);
        Assert.EndsWith("after key\nlast", stored);
        Assert.False(File.Exists(path + ".hiding"));
    }

    [Fact]
    public void AKeyBlockWhereTheFileIsReadInPartsIsStillHidden()
    {
        var path = _runs.PathOf("run-8.log");
        var text = Filler(512 * 1024 - 40) + Key() + Filler(600 * 1024) + "TOKEN=" + Value + "\n";
        File.WriteAllText(path, text);

        Assert.Equal(2, RunOutputFiles.HideSecrets(path, _runs.Root, Files, NullLogger.Instance));

        var stored = File.ReadAllText(path);
        Assert.DoesNotContain("PRIVATE KEY", stored);
        Assert.DoesNotContain(Value, stored);
        Assert.Equal(Count(text, '\n'), Count(stored, '\n'));
    }

    [Fact]
    public void TheRotatedFilesAreCleanedTooAndTheLineIndexIsLeftAlone()
    {
        var path = _runs.PathOf("run-9.log");
        var rotated = TerminalLog.RotatedPaths(path, Files);
        File.WriteAllText(path, "now\n");
        File.WriteAllText(rotated[0], "TOKEN=" + Value + "\n");
        File.WriteAllText(rotated[1], "older --password " + Value + "\n");
        File.WriteAllText(path + ".lines", "0 3\n1 2\n2 1\n");

        Assert.Equal(2, RunOutputFiles.HideSecrets(path, _runs.Root, Files, NullLogger.Instance));

        Assert.DoesNotContain(Value, File.ReadAllText(rotated[0]));
        Assert.DoesNotContain(Value, File.ReadAllText(rotated[1]));
        Assert.Equal("now\n", File.ReadAllText(path));
        Assert.Equal("0 3\n1 2\n2 1\n", File.ReadAllText(path + ".lines"));
    }

    [Fact]
    public void AFileWithoutSecretsIsNotRewritten()
    {
        var path = _runs.PathOf("run-10.log");
        File.WriteAllText(path, "nothing to hide\nTOKEN=$TOKEN\n");
        var before = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, before);

        Assert.Equal(0, RunOutputFiles.HideSecrets(path, _runs.Root, Files, NullLogger.Instance));

        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        Assert.False(File.Exists(path + ".hiding"));
    }

    [Fact]
    public void AStoredPathOutsideTheRunsFolderIsNeverTouched()
    {
        var path = _outside.PathOf("run-11.log");
        File.WriteAllText(path, "TOKEN=" + Value + "\n");

        Assert.Equal(0, RunOutputFiles.HideSecrets(path, _runs.Root, Files, NullLogger.Instance));

        Assert.Contains(Value, File.ReadAllText(path));
    }

    [Fact]
    public void AMissingLogIsSkipped() =>
        Assert.Equal(0, RunOutputFiles.HideSecrets(_runs.PathOf("run-12.log"), _runs.Root, Files, NullLogger.Instance));

    [Fact]
    public void DeletingARunAlsoDeletesACopyLeftBehind()
    {
        var path = _runs.PathOf("run-13.log");
        File.WriteAllText(path, "x\n");
        File.WriteAllText(path + ".hiding", "x\n");

        RunOutputFiles.Delete(path, _runs.Root, Files, NullLogger.Instance);

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".hiding"));
    }

    private static string Key()
    {
        var body = Convert.ToBase64String(Enumerable.Range(0, 120).Select(i => (byte)(i * 7)).ToArray());
        return KeyBegin + "\n" + body[..64] + "\n" + body[64..128] + "\n" + body[128..] + "\n" + KeyEnd + "\n";
    }

    private static string Filler(int chars)
    {
        var text = new StringBuilder();
        while (text.Length < chars)
        {
            text.Append("test passed ").Append(text.Length).Append('\n');
        }

        return text.ToString();
    }

    private static int Count(string text, char c) => text.Count(x => x == c);
}
