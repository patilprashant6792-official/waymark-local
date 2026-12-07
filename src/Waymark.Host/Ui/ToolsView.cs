using System.Globalization;
using Waymark.Core.Tools;

namespace Waymark.Host.Ui;

/// <summary>Which tools the Tools page lists by what they may do.</summary>
public enum ToolKindFilter
{
    All,

    /// <summary>Tools that only read (<see cref="ToolGate.Read"/>).</summary>
    Reads,

    /// <summary>Tools that change files or run commands and ask the owner first (<see cref="ToolGate.Confirm"/>).</summary>
    AsksFirst,
}

/// <summary>Which tools the Tools page lists by their switch.</summary>
public enum ToolStateFilter
{
    All,
    On,
    Off,
}

/// <summary>What the Tools page lists: words in the name, module or family; the kind; the switch; and one family, or every family when null.</summary>
public sealed record ToolFilter(string Search, ToolKindFilter Kind, ToolStateFilter State, ToolGroup? Family)
{
    public static ToolFilter None { get; } = new(string.Empty, ToolKindFilter.All, ToolStateFilter.All, null);

    /// <summary>Whether the row passes every part of the filter.</summary>
    public bool Keeps(ToolRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var group = ToolGroups.Of(row.Tool.Name);
        if (Family is { } family && group != family)
        {
            return false;
        }

        var text = (Search ?? string.Empty).Trim();
        if (text.Length > 0
            && !row.Tool.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
            && !row.Tool.Module.Contains(text, StringComparison.OrdinalIgnoreCase)
            && !ToolGroups.Title(group).Contains(text, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var kindKept = Kind switch
        {
            ToolKindFilter.Reads => row.Tool.Gate == ToolGate.Read,
            ToolKindFilter.AsksFirst => row.Tool.Gate == ToolGate.Confirm,
            _ => true,
        };

        return kindKept && State switch
        {
            ToolStateFilter.On => row.Enabled,
            ToolStateFilter.Off => !row.Enabled,
            _ => true,
        };
    }
}

/// <summary>
/// One family card of the Tools page: the rows the filter shows, and every row of the family for the card's summary. The family switch acts on the shown
/// rows only, so an active filter narrows what 'all' means.
/// </summary>
public sealed record ToolFamily(ToolGroup Group, IReadOnlyList<ToolRow> Shown, IReadOnlyList<ToolRow> All)
{
    public int OnCount => All.Count(row => row.Enabled);

    /// <summary>The tokens of the family's tools that are on: what the family costs every conversation now.</summary>
    public int OnTokens => All.Where(row => row.Enabled).Sum(row => row.Tokens);

    /// <summary>Every shown tool is on, so the family switch reads On.</summary>
    public bool ShownAllOn => Shown.Count > 0 && Shown.All(row => row.Enabled);

    /// <summary>'10 of 10 on · 4,750 tokens'.</summary>
    public string Summary => string.Create(CultureInfo.InvariantCulture, $"{OnCount} of {All.Count} on \u00B7 {OnTokens:N0} tokens");
}

/// <summary>One family's slice of the token bar: where it starts and how wide it is, in percent of every tool description.</summary>
public sealed record ToolShare(ToolGroup Group, int Tokens, double Start, double Width);

/// <summary>
/// The logic of the Tools page, apart from the component so it can be tested: the three profiles and which one the switches match, the change a profile
/// asks for, the family cards in the order the Home line lists families and their split into two balanced columns, the token bar, and the tools that are
/// on but were not used lately.
/// </summary>
public static class ToolsView
{
    public const string ReadOnlyProfile = "readonly";
    public const string EditProfile = "edit";
    public const string FullProfile = "full";
    public const string CustomProfile = "custom";

    // The Edit profile leaves out only the tools that delete (file_delete, folder_delete).
    private const string DeleteWord = "delete";

    // A card header counts as this many rows when the columns are balanced.
    private const int HeaderWeight = 2;

    /// <summary>Whether a profile wants the tool on: Read-only only reading tools, Edit everything but deleting, Full everything.</summary>
    public static bool WantedBy(string profile, ToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return profile switch
        {
            ReadOnlyProfile => tool.Gate == ToolGate.Read,
            EditProfile => !tool.Name.Contains(DeleteWord, StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    /// <summary>The profile the switches match exactly, checked from the narrowest; <see cref="CustomProfile"/> when none does or there are no tools.</summary>
    public static string ProfileOf(IReadOnlyList<ToolRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (var profile in new[] { ReadOnlyProfile, EditProfile, FullProfile })
        {
            if (rows.Count > 0 && rows.All(row => row.Enabled == WantedBy(profile, row.Tool)))
            {
                return profile;
            }
        }

        return CustomProfile;
    }

    /// <summary>The tools a profile switches on and off from the switches as they are now; both empty when they match it already.</summary>
    public static (IReadOnlyList<string> On, IReadOnlyList<string> Off) ProfileChange(IReadOnlyList<ToolRow> rows, string profile)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return (
            [.. rows.Where(row => !row.Enabled && WantedBy(profile, row.Tool)).Select(row => row.Tool.Name)],
            [.. rows.Where(row => row.Enabled && !WantedBy(profile, row.Tool)).Select(row => row.Tool.Name)]);
    }

    /// <summary>The family cards with at least one row the filter shows, in the order the Home line lists families; rows keep the registry's order.</summary>
    public static IReadOnlyList<ToolFamily> Families(IReadOnlyList<ToolRow> rows, ToolFilter filter)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(filter);
        return
        [
            .. rows
                .GroupBy(row => ToolGroups.Of(row.Tool.Name))
                .Select(group => new ToolFamily(group.Key, [.. group.Where(filter.Keeps)], [.. group]))
                .Where(family => family.Shown.Count > 0)
                .OrderBy(family => IndexOf(family.Group)),
        ];
    }

    /// <summary>
    /// The cards in two columns of about the same height: each card, in order, joins the shorter column (a header counts as two rows). Ties go left, so a
    /// single card fills the left column and the right one stays empty.
    /// </summary>
    public static (IReadOnlyList<ToolFamily> Left, IReadOnlyList<ToolFamily> Right) Columns(IReadOnlyList<ToolFamily> families)
    {
        ArgumentNullException.ThrowIfNull(families);
        var left = new List<ToolFamily>();
        var right = new List<ToolFamily>();
        var leftHeight = 0;
        var rightHeight = 0;
        foreach (var family in families.OrderByDescending(family => family.Shown.Count).ThenBy(family => IndexOf(family.Group)))
        {
            var height = family.Shown.Count + HeaderWeight;
            if (leftHeight <= rightHeight)
            {
                left.Add(family);
                leftHeight += height;
            }
            else
            {
                right.Add(family);
                rightHeight += height;
            }
        }

        // Within a column the families keep the Home line's order, whatever order they were placed in.
        return ([.. left.OrderBy(family => IndexOf(family.Group))], [.. right.OrderBy(family => IndexOf(family.Group))]);
    }

    /// <summary>
    /// The token bar: one slice per family that has tools on, its width the tokens of those tools in percent of every tool description, so tools that are off
    /// leave the rest of the bar empty. Families in the Home line's order.
    /// </summary>
    public static IReadOnlyList<ToolShare> Shares(IReadOnlyList<ToolRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var total = rows.Sum(row => row.Tokens);
        if (total <= 0)
        {
            return [];
        }

        var shares = new List<ToolShare>();
        var start = 0d;
        foreach (var group in rows.GroupBy(row => ToolGroups.Of(row.Tool.Name)).OrderBy(group => IndexOf(group.Key)))
        {
            var tokens = group.Where(row => row.Enabled).Sum(row => row.Tokens);
            if (tokens <= 0)
            {
                continue;
            }

            var width = 100d * tokens / total;
            shares.Add(new ToolShare(group.Key, tokens, start, width));
            start += width;
        }

        return shares;
    }

    /// <summary>The tools that are on but not among the recent calls the page reads: switching them off saves their tokens in every conversation.</summary>
    public static IReadOnlyList<ToolRow> Unused(IReadOnlyList<ToolRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return [.. rows.Where(row => row.Enabled && row.LastUsedUtc is null)];
    }

    private static int IndexOf(ToolGroup group)
    {
        for (var i = 0; i < ToolGroups.Ordered.Count; i++)
        {
            if (ToolGroups.Ordered[i] == group)
            {
                return i;
            }
        }

        return ToolGroups.Ordered.Count;
    }
}
