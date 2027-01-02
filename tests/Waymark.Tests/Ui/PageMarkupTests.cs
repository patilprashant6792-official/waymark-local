using System.Text.RegularExpressions;

namespace Waymark.Tests.Ui;

/// <summary>Mistakes in a page that compile and then show on it.</summary>
public sealed partial class PageMarkupTests
{
    [Theory]
    [InlineData("<h3>days@if (x) { }</h3>", true)]
    [InlineData("<p>7 days @if (x) { }</p>", false)]
    [InlineData("<b>@label@if (x) { }</b>", false)]
    [InlineData("<b>@need.Why@if (x) { }</b>", false)]
    [InlineData("<b>@Text(task)@if (x) { }</b>", false)]
    public void AWordRightBeforeAnAtSignMakesItAnAddress(string markup, bool wrong) => Assert.Equal(wrong, Glued().IsMatch(markup));

    [Fact]
    public void NoPagePrintsItsOwnCode()
    {
        var folder = Path.Combine(Root(), "src", "Waymark.Host", "Components");
        var pages = Directory.GetFiles(folder, "*.razor", SearchOption.AllDirectories);

        Assert.NotEmpty(pages);
        Assert.Empty(pages.SelectMany(page => File.ReadLines(page).Select((line, index) => (Line: line, Place: $"{Path.GetFileName(page)}:{index + 1}"))).Where(line => Glued().IsMatch(line.Line)).Select(line => line.Place));
    }

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Waymark.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The tests do not run inside the repository.");
    }

    // Razor reads "days@if" as an e-mail address and writes it out, code and all. After an expression of its own (@label@if) it is code.
    [GeneratedRegex(@"(?<![@\w.])\w+@(?:if|foreach|for|while|switch)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Glued();
}
