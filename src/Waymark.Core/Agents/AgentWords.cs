using System.Globalization;

namespace Waymark.Core.Agents;

/// <summary>Small wordings the agents' messages share, so one turn never reads "1 turns".</summary>
public static class AgentWords
{
    /// <summary>"1 turn", "9 turns".</summary>
    public static string Count(long count, string one) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {one}{(count == 1 ? string.Empty : "s")}");

    /// <summary>"1 reply", "2 replies".</summary>
    public static string Count(long count, string one, string many) => string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");
}
