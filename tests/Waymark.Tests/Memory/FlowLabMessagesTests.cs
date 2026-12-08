using Waymark.Core.Memory;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Memory;
using Waymark.Modules.Code.Reading;
using Waymark.Core.Code;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Memory;

/// <summary>
/// Flow messages from the Java lab: a ~job on the trigger gives one error, not a false second one (N35); a step naming an inherited member says so
/// (N34); a link below a gone step says the step above is gone (N36).
/// </summary>
public sealed class FlowLabMessagesTests : IDisposable
{
    private readonly TempWorkspace _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ALinkOnTheTriggerGivesOneErrorWithTheWayToSayIt()
    {
        Assert.False(FlowStepText.TryParse("src/A.cs:A.Run ~job\n  src/B.cs:B.Do\n    src/C.cs:C.Save", out _, out var errors));

        var error = Assert.Single(errors);
        Assert.StartsWith("Line 1: the trigger has no incoming link, so it takes no ~job.", error, StringComparison.Ordinal);
        Assert.Contains("'| nightly job'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIndentedFirstLineIsStillTheOnlyTriggerError()
    {
        Assert.False(FlowStepText.TryParse("  src/A.cs:A.Run\n  src/B.cs:B.Do", out _, out var errors));

        Assert.Equal("Line 1: the first line is the trigger and has no indent.", errors[0]);
        Assert.DoesNotContain(errors, e => e.Contains("Line 2: the first line", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStepOnAnInheritedMemberSaysItIsInheritedAndWhatToNameInstead()
    {
        _temp.Write("src/PetRepository.cs", System.Text.Encoding.UTF8.GetBytes("public interface PetRepository : IRepository<Pet> { Pet Find(int id); }\n"));
        _temp.Write("src/Plain.cs", System.Text.Encoding.UTF8.GetBytes("public class Plain { void Run() {} }\n"));
        var reader = new FlowStepReader(
            new FolderPathGuard(_temp.Workspace),
            new LanguageIndexers([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()))]),
            CodeReadOptions.FromConfiguration(new TestConfiguration()));
        Assert.True(FlowStepText.TryParse("src/PetRepository.cs:PetRepository.Save\n  src/Plain.cs:Plain.Gone", out var steps, out _));

        var inherited = await reader.DescribeAsync(_temp.Workspace, steps![0], new Dictionary<string, FileView>(), CancellationToken.None);
        var missing = await reader.DescribeAsync(_temp.Workspace, steps[1], new Dictionary<string, FileView>(), CancellationToken.None);

        Assert.False(inherited.Found);
        Assert.Contains("'Save' is not declared in PetRepository (it has: Find)", inherited.Problem, StringComparison.Ordinal);
        Assert.Contains("If it was renamed or removed, name the method as it is now. If it is inherited (from IRepository<Pet>)", inherited.Problem, StringComparison.Ordinal);
        Assert.EndsWith("in that step's label", inherited.Problem, StringComparison.Ordinal);
        Assert.Contains("no such type or member in the file", missing.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStepNamedLikeBothAFieldAndAMethodIsTheMethod()
    {
        _temp.Write("src/Box.cs", System.Text.Encoding.UTF8.GetBytes("public class Box\n{\n    private int size;\n\n    public int Size() => size;\n}\n"));
        _temp.Write("src/Only.cs", System.Text.Encoding.UTF8.GetBytes("public class Only\n{\n    public int count;\n}\n"));
        var reader = new FlowStepReader(
            new FolderPathGuard(_temp.Workspace),
            new LanguageIndexers([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()))]),
            CodeReadOptions.FromConfiguration(new TestConfiguration()));
        Assert.True(FlowStepText.TryParse("src/Box.cs:Box.size\n  src/Only.cs:Only.count", out var steps, out _));

        var both = await reader.DescribeAsync(_temp.Workspace, steps![0], new Dictionary<string, FileView>(), CancellationToken.None);
        var fieldOnly = await reader.DescribeAsync(_temp.Workspace, steps[1], new Dictionary<string, FileView>(), CancellationToken.None);

        Assert.Equal((true, 5, CodeMemberKind.Method), (both.Found, both.StartLine, both.Member!.Kind));
        Assert.Equal((true, CodeMemberKind.Field), (fieldOnly.Found, fieldOnly.Member!.Kind));
    }

    [Theory]
    [InlineData(new[] { true, false, true }, 2, "[link not judged: the step above is gone]")]
    [InlineData(new[] { true, false, true }, 1, "[link not judged: this step is gone]")]
    [InlineData(new[] { false, true, true }, 2, "[link not judged: not on this branch]")]
    [InlineData(new[] { true, true, true }, 2, "[link not judged: not on this branch]")]
    public void ALinkBelowAGoneStepSaysWhichOneIsGone(bool[] found, int index, string expected)
    {
        // A trigger, a step under it and one under that: step 2's caller is step 1.
        Assert.True(FlowStepText.TryParse("src/A.cs:A.Run\n  src/B.cs:B.Do\n    src/C.cs:C.Save", out var steps, out _));
        var parsed = steps!;
        var views = parsed.Select((s, i) => new StepView(s.Component, found[i], found[i] ? null : "gone", StepKind.Method, null, 1, 1, 1, null, null, null)).ToList();
        var map = new FeatureMap(1, "f", "s", 1, true, string.Empty, DateTimeOffset.UnixEpoch, parsed.Select(s => new FeatureMapStep(s.Spec, s.Depth, "call", s.Note)).ToList());
        var report = new FlowReport(map, parsed, new StepsInspection(views, [null, null, null], [null, null, null]));

        var label = FlowRecallRenderer.NotJudgedLabel(report, index);

        // Only the step itself and its own caller count: with the trigger gone, the third step's caller (the second) is still here.
        Assert.Equal(expected, label);
    }

    [Theory]
    [InlineData("'adopt' is not declared in X (it has: a). If it was renamed, name it. Write 'adopt' in that step's label", "'adopt' is not declared in X (it has: a). If it was renamed, name it. Write 'adopt' in that step's label.")]
    [InlineData("the file has only 5 lines", "the file has only 5 lines")]
    [InlineData("no such type or member in the file (it has: A, B)", "no such type or member in the file (it has: A, B)")]
    [InlineData("One. Two.", "One. Two.")]
    [InlineData(null, "not looked at")]
    public void AGoneReasonOfSeveralSentencesEndsWithAPeriod(string? problem, string expected) =>
        Assert.Equal(expected, FlowRecallRenderer.Reason(problem));
}
