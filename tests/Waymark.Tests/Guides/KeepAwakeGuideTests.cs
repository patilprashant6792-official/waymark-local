using System.Text;
using Waymark.Core.Guides;
using Waymark.Host.Prompts;

namespace Waymark.Tests.Guides;

/// <summary>
/// Keeping the computer awake during long work nobody watches is taught in two places that must agree: one trigger line in the
/// connected agent's prompt, and the details in the commands guide (the script per system, what still stops the work, who stops it).
/// </summary>
public sealed class KeepAwakeGuideTests
{
    private const string Heading = "### Keeping the computer awake";

    [Fact]
    public void ThePromptHasOneTriggerLineThatPointsToTheCommandsGuide()
    {
        var line = Assert.Single(Prompt().Split('\n'), text => text.Contains("awake", StringComparison.OrdinalIgnoreCase));

        Assert.StartsWith("- ", line, StringComparison.Ordinal);
        Assert.Contains("ask once", line, StringComparison.Ordinal);
        Assert.Contains("commands guide", line, StringComparison.Ordinal);
        Assert.Contains("Stop it when the work ends", line, StringComparison.Ordinal);
    }

    /// <summary>The prompt only triggers; a script repeated there would drift from the guide.</summary>
    [Theory]
    [InlineData("caffeinate")]
    [InlineData("SetThreadExecutionState")]
    public void ThePromptLeavesTheScriptsToTheGuide(string command) =>
        Assert.DoesNotContain(command, Prompt(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The ready text must be printed by the script itself, and a pipe inside a script would split its table cell.</summary>
    [Theory]
    [InlineData("macOS", "exec caffeinate -ims")]
    [InlineData("Windows", "SetThreadExecutionState(1)")]
    public void TheGuideGivesOneScriptPerSystem(string system, string command)
    {
        var row = Assert.Single(Section().Split('\n'), text => text.StartsWith($"| {system} |", StringComparison.Ordinal));

        Assert.Contains(command, row, StringComparison.Ordinal);
        Assert.Contains("keep-awake started", row, StringComparison.Ordinal);
        Assert.Equal(3, row.Count(character => character == '|'));
    }

    [Theory]
    [InlineData("ask once")]
    [InlineData("no `workspace`")]
    [InlineData("terminal: \"keep-awake\"")]
    [InlineData("readyPattern: \"keep-awake started\"")]
    [InlineData("no admin rights")]
    [InlineData("closed laptop lid")]
    [InlineData("empty battery")]
    [InlineData("gate is Ask")]
    [InlineData("`cmd_terminal` `close`")]
    public void TheGuideSaysHowItStartsWhatStillStopsTheWorkAndWhoStopsIt(string text) =>
        Assert.Contains(text, Section(), StringComparison.Ordinal);

    /// <summary>The section of the commands guide, from its heading to the next section; the guide must hold it exactly once.</summary>
    private static string Section()
    {
        var guide = CommandsGuide();
        var start = guide.IndexOf(Heading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"The commands guide has no '{Heading}' section.");
        Assert.Equal(start, guide.LastIndexOf(Heading, StringComparison.Ordinal));

        var end = guide.IndexOf("\n## ", start, StringComparison.Ordinal);
        return end < 0 ? guide[start..] : guide[start..end];
    }

    private static string Prompt() => PromptCatalog.Load().Main.Text;

    private static string CommandsGuide()
    {
        var assembly = typeof(Waymark.Modules.Commands.CommandsModule).Assembly;
        var resource = Assert.Single(
            assembly.GetManifestResourceNames(),
            name => name.StartsWith(GuideRules.ResourcePrefix, StringComparison.Ordinal) && name.EndsWith(GuideRules.ResourceSuffix, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return GuideRules.Normalize(reader.ReadToEnd());
    }
}
