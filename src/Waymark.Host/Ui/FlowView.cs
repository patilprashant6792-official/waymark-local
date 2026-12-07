using System.Globalization;
using Waymark.Core.Memory;

namespace Waymark.Host.Ui;

/// <summary>What the check of one flow found: whether it was checked at all, how many steps are not on this branch, and how many links do not call.</summary>
public sealed record FlowHealth(bool Checked, int Missing, int Broken)
{
    public static FlowHealth NotChecked { get; } = new(false, 0, 0);

    /// <summary>The health of a flow from its step statuses; null means the flow has not been checked.</summary>
    public static FlowHealth Of(IReadOnlyList<FeatureComponentStatus>? statuses) =>
        statuses is null
            ? NotChecked
            : new FlowHealth(true, statuses.Count(status => !status.Available), statuses.Count(status => status.Link == FlowLinkState.DoesNotCall));

    /// <summary>Checked, and every step is in the code with every link holding.</summary>
    public bool Matches => Checked && Missing == 0 && Broken == 0;
}

/// <summary>
/// How the Flows page shows a flow and its steps: the state dot of a list row, the node of a step on the tree, the indent class of a depth, and the one-line
/// summary of a path. Every state has a shape as well as a colour, and every class is a literal name defined in pages.css.
/// </summary>
public static class FlowView
{
    /// <summary>The deepest indent the tree draws; deeper steps share it.</summary>
    public const int MaxDepth = 8;

    /// <summary>The state dot of a list row: broken links win over steps off the branch, and a flow not checked yet is a ring.</summary>
    public static string DotClass(FlowHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);
        return !health.Checked ? "off" : health.Broken > 0 ? "err" : health.Missing > 0 ? "warn" : "ok";
    }

    /// <summary>The same state in words, for screen readers and tooltips.</summary>
    public static string DotText(FlowHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);
        return !health.Checked ? "Not checked yet"
            : health.Broken > 0 ? string.Create(CultureInfo.InvariantCulture, $"{health.Broken} {(health.Broken == 1 ? "link does" : "links do")} not call")
            : health.Missing > 0 ? string.Create(CultureInfo.InvariantCulture, $"{health.Missing} {(health.Missing == 1 ? "step" : "steps")} not on this branch")
            : "Every step matches the code";
    }

    /// <summary>
    /// Whether a flow belongs under 'Needs attention': a step off the branch, a link that does not call, saved before flows were ordered, a note on a step the
    /// flow no longer has, or a note that may be stale.
    /// </summary>
    public static bool NeedsAttention(FlowHealth health, bool ordered, int detachedNotes, int staleNotes)
    {
        ArgumentNullException.ThrowIfNull(health);
        return health.Missing > 0 || health.Broken > 0 || !ordered || detachedNotes > 0 || staleNotes > 0;
    }

    /// <summary>The indent class of a step at this depth; a negative depth is the top, a depth past <see cref="MaxDepth"/> shares the last indent.</summary>
    public static string DepthClass(int depth) => depth switch
    {
        <= 0 => "wm-depth-0",
        1 => "wm-depth-1",
        2 => "wm-depth-2",
        3 => "wm-depth-3",
        4 => "wm-depth-4",
        5 => "wm-depth-5",
        6 => "wm-depth-6",
        7 => "wm-depth-7",
        _ => "wm-depth-8",
    };

    /// <summary>The node of a step on the tree: the trigger of an ordered flow, then what the check says (not checked, not on this branch, does not call, fine).</summary>
    public static string NodeClass(bool isTrigger, FeatureComponentStatus? status) =>
        isTrigger ? "trigger"
        : status is null ? "off"
        : !status.Available ? "warn"
        : status.Link == FlowLinkState.DoesNotCall ? "err"
        : "ok";

    /// <summary>A step spec is 'path:Type.Member', 'path#L10-40' or 'path'. The member is split off so it is the headline and the long path the small print.</summary>
    public static (string Path, string? Member) SplitSpec(string spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var colon = spec.LastIndexOf(':');
        if (colon > 0 && colon < spec.Length - 1)
        {
            var tail = spec[(colon + 1)..];
            if (tail.IndexOfAny(['/', '\\']) < 0)
            {
                return (spec[..colon], tail);
            }
        }

        return (spec, null);
    }

    /// <summary>'9 steps in 5 files · 5 levels deep': the files are the distinct paths of the steps, in any letter case.</summary>
    public static string PathSummary(IReadOnlyList<FeatureMapStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var files = steps.Select(step => SplitSpec(step.Spec).Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var depth = steps.Count == 0 ? 0 : steps.Max(step => Math.Max(0, step.Depth)) + 1;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{steps.Count} {(steps.Count == 1 ? "step" : "steps")} in {files} {(files == 1 ? "file" : "files")} · {depth} {(depth == 1 ? "level" : "levels")} deep");
    }
}
