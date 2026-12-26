using MudBlazor;

namespace Waymark.Host.Ui;

/// <summary>
/// The picture of a shipped connector: the app's own logo where Simple Icons has it, otherwise a symbol of what the app is for. All are drawn in the
/// text colour, so they fit both themes.
/// </summary>
public static class ConnectorIcons
{
    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["context7"] = Icons.Material.Outlined.MenuBook,
        ["deepwiki"] = Icons.Material.Outlined.AccountTree,
        ["exa"] = Icons.Material.Outlined.TravelExplore,
        ["grep"] = Icons.Material.Outlined.ManageSearch,
        ["microsoft-learn"] = Icons.Material.Outlined.School,
        ["mobile"] = Icons.Material.Outlined.Smartphone,
        ["openai-docs"] = Icons.Material.Outlined.Description,
        ["playwright"] = Icons.Material.Outlined.AdsClick,
        ["primer"] = Icons.Material.Outlined.Palette,
    };

    /// <summary>SVG content for a MudIcon; null for an app Waymark does not ship, which keeps its initials.</summary>
    public static string? Of(string? slug) =>
        slug is null ? null : ConnectorLogos.All.GetValueOrDefault(slug) ?? Symbols.GetValueOrDefault(slug);
}
