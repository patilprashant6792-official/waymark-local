namespace Waymark.Host.Components.Ui;

/// <summary>Where the keyboard enters a segmented control. Pure, so it is tested without rendering.</summary>
public static class SegmentedKeys
{
    /// <summary>The option Tab stops at: the chosen one, or the first that can be used when none is chosen or the chosen one cannot; -1 for none.</summary>
    /// <param name="usable">For each option, whether it can be chosen.</param>
    /// <param name="chosen">The index of the chosen option; -1 for none.</param>
    public static int TabStop(IReadOnlyList<bool> usable, int chosen)
    {
        ArgumentNullException.ThrowIfNull(usable);
        if (chosen >= 0 && chosen < usable.Count && usable[chosen])
        {
            return chosen;
        }

        for (var i = 0; i < usable.Count; i++)
        {
            if (usable[i])
            {
                return i;
            }
        }

        return -1;
    }
}
