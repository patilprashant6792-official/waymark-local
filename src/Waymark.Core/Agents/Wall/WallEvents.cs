namespace Waymark.Core.Agents;

public enum WallChangeKind
{
    /// <summary>An agent reported something that waits for a verdict.</summary>
    Submitted,

    /// <summary>The wall itself changed: a post, a question, a count or a reply.</summary>
    Decided,

    /// <summary>The owner answered, commented or closed something.</summary>
    OwnerActed,

    /// <summary>The owner saw the wall.</summary>
    Seen
}

/// <summary>Something on the wall changed.</summary>
public sealed record WallChanged(WallChangeKind Kind);
