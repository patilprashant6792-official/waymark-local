using Waymark.Core.Tools;
using Waymark.Modules.Code.Reading;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>N13 of the Java lab: a range or a query of a file over the whole-file limit is streamed instead of refused.</summary>
public sealed class LargeFileReaderTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private string Huge(int lines = 50_000) =>
        _temp.Write("Huge.java", string.Join('\n', Enumerable.Range(1, lines).Select(i => i % 1000 == 0 ? $"  void marker{i}() {{}}" : $"  int field{i};")) + "\n");

    [Fact]
    public async Task ARangeIsStreamedAndNumberedLikeAnOrdinaryRead()
    {
        var path = Huge();
        var output = new OutputBudget(60_000);

        await LargeFileReader.AppendRangeAsync(output, path, "Huge.java", 2, 4, _ct);
        var text = output.Build();

        Assert.StartsWith("// Lines 2-4 of more than 4 - Huge.java (a large file, read as a stream)", text, StringComparison.Ordinal);
        Assert.Contains("   2 |   int field2;", text, StringComparison.Ordinal);
        Assert.Contains("   4 |   int field4;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("field5;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARangePastTheEndIsCutToTheFileAndOneBeyondItIsRefused()
    {
        var path = Huge(10);
        var output = new OutputBudget(60_000);

        await LargeFileReader.AppendRangeAsync(output, path, "Huge.java", 9, 20, _ct);

        Assert.StartsWith("// Lines 9-10 of 10 - Huge.java", output.Build(), StringComparison.Ordinal);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => LargeFileReader.AppendRangeAsync(new OutputBudget(1000), path, "Huge.java", 11, 12, _ct));
        Assert.Contains("exceeds the file length (10 lines)", ex.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => LargeFileReader.AppendRangeAsync(new OutputBudget(1000), path, "Huge.java", 5, 4, _ct));
    }

    [Fact]
    public async Task AQueryReadsTheWholeStreamAndCapsTheMatches()
    {
        var path = Huge();
        var output = new OutputBudget(60_000);

        await LargeFileReader.AppendMatchesAsync(output, path, "Huge.java", "MARKER", 3, _ct);
        var text = output.Build();

        Assert.StartsWith("// 50 match(es) for 'MARKER' in Huge.java", text, StringComparison.Ordinal);
        Assert.Contains("1000 |   void marker1000() {}", text, StringComparison.Ordinal);
        Assert.Contains("Showing the first 3 matches", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoMatchAndABinaryFile()
    {
        var path = Huge(5);
        var none = new OutputBudget(1000);
        await LargeFileReader.AppendMatchesAsync(none, path, "Huge.java", "absent", 10, _ct);
        Assert.Contains("No lines found matching 'absent' in Huge.java (5 lines searched).", none.Build(), StringComparison.Ordinal);

        var binary = _temp.Write("lib.bin", "ab\0cd");
        await Assert.ThrowsAsync<InvalidDataException>(() => LargeFileReader.AppendRangeAsync(new OutputBudget(1000), binary, "lib.bin", 1, 2, _ct));
    }
}
