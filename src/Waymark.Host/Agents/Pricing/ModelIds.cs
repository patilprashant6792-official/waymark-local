using System.Text.RegularExpressions;

namespace Waymark.Host.Agents.Pricing;

/// <summary>
/// One spelling for a model, however it is written: a price list says "Claude Haiku 4.5", an agent claude-haiku-4-5-20251001, an older id
/// claude-3-5-haiku-latest.
/// </summary>
internal static partial class ModelIds
{
    public static string Canonical(string? name)
    {
        var text = (name ?? string.Empty).Trim().ToLowerInvariant().Replace('.', '-');
        text = Spaces().Replace(text[(text.LastIndexOf('/') + 1)..], "-");
        text = Version().Replace(text, string.Empty);
        text = NumberFirst().Replace(text, "claude-${family}-${number}");
        return PointZero().Replace(text, "${major}");
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?:-latest|[-@]\d{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex Version();

    // Up to version 3 the number came before the family.
    [GeneratedRegex(@"^claude-(?<number>\d{1,2}(?:-\d{1,2})?)-(?<family>[a-z]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberFirst();

    [GeneratedRegex(@"(?<major>^claude-[a-z]+-\d{1,2})-0$", RegexOptions.CultureInvariant)]
    private static partial Regex PointZero();
}
