namespace Waymark.Core.Code;

/// <summary>
/// The version of what the indexers store for a file. The index skips a file whose bytes did not change, so a change to an indexer reaches the files
/// already indexed only through a rebuild: at start-up the scheduler compares this number with the one stored under
/// <see cref="Settings.SettingKeys.CodeIndexFormat"/> and rebuilds every enabled workspace once when they differ.
/// </summary>
public static class CodeIndexFormat
{
    /// <summary>Bump when an indexer stores something different for the same bytes (a new member kind, a parser fix that changes line ranges).</summary>
    // 2: a .cshtml @model line declares a typed Model property, so calls through Model have a receiver type.
    public const int Version = 2;
}
