using Microsoft.AspNetCore.WebUtilities;
using Waymark.Core.Agents;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

/// <summary>The two pages the owner watches all day: what the connected Claude does (Home), and what the agents do (Base camp).</summary>
public enum WatchSide
{
    Claude,
    Camp
}

/// <summary>What one side does now, in a few words with a dot.</summary>
public sealed record WatchNow(StatusState State, string Text, bool Live = false);

/// <summary>The words of the switch between Home and Base camp, so each page also says how the other one is doing.</summary>
public static class WatchView
{
    private static readonly WatchNow Paused = new(StatusState.Attention, "Paused");
    private static readonly WatchNow Idle = new(StatusState.Off, "Idle");

    /// <summary>Claude works while a call or a command of a connected client is under way; what the agents do belongs to the other side.</summary>
    public static WatchNow Claude(bool paused, IReadOnlyList<ActivityItem> activity, IReadOnlyList<CommandRun> waiting)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(waiting);
        if (paused)
        {
            return Paused;
        }

        // A command that waits for the owner is in flight too, but what matters is that it waits for them.
        var asks = waiting.Count(run => AgentRules.NameOf(run.Actor) is null);
        if (asks > 0)
        {
            return new WatchNow(StatusState.Attention, NeedsText(asks));
        }

        return activity.Any(item => AgentRules.NameOf(item.Actor) is null) ? new WatchNow(StatusState.Working, "Working", Live: true) : Idle;
    }

    /// <summary>A call that waits for the owner colours the dot before work does; questions on the wall can wait, so work goes before them.</summary>
    public static WatchNow Camp(bool paused, int working, int callsWaiting, IReadOnlyList<CommandRun> waiting, int questions)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        if (paused)
        {
            return Paused;
        }

        var asks = callsWaiting + waiting.Count(run => AgentRules.NameOf(run.Actor) is not null);
        var parts = new List<string>(3);
        if (working > 0)
        {
            parts.Add($"{working} working");
        }

        if (asks > 0)
        {
            parts.Add(NeedsText(asks));
        }

        if (questions > 0)
        {
            parts.Add($"{questions} to answer");
        }

        if (parts.Count == 0)
        {
            return Idle;
        }

        var text = string.Join(" · ", parts);
        return asks == 0 && working > 0 ? new WatchNow(StatusState.Working, text, Live: true) : new WatchNow(StatusState.Attention, text);
    }

    private static string NeedsText(int count) => count == 1 ? "1 needs your OK" : $"{count} need your OK";
}

/// <summary>
/// Where the owner was on each of the two pages, so going back and forth returns to the same view (the terminal, one tool family, the team). One browser
/// tab's instance. Only the view is kept: an opened run or a narrowed list belongs to the moment it was opened.
/// </summary>
public sealed class WatchPlaces
{
    private const string Home = "./";

    private static readonly string[] HomeKeys = ["view", "group"];
    private static readonly string[] CampKeys = ["view"];

    private string _claude = Home;
    private string _camp = AgentSections.Wall;

    public string HrefOf(WatchSide side) => side == WatchSide.Claude ? _claude : _camp;

    /// <summary>Takes an address below the admin UI's root; one of another page changes nothing.</summary>
    public void Remember(string relativeUri)
    {
        ArgumentNullException.ThrowIfNull(relativeUri);
        var parts = relativeUri.Split('#', 2)[0].Split('?', 2);
        var query = parts.Length > 1 ? parts[1] : string.Empty;
        var path = parts[0].TrimEnd('/');
        if (path.Length == 0)
        {
            _claude = Kept(Home, query, HomeKeys);
        }
        else if (string.Equals(path, AgentSections.Wall, StringComparison.OrdinalIgnoreCase))
        {
            _camp = Kept(AgentSections.Wall, query, CampKeys);
        }
    }

    private static string Kept(string path, string query, IReadOnlyList<string> keys)
    {
        var values = QueryHelpers.ParseQuery(query);
        return keys.Aggregate(path, (address, key) => values.TryGetValue(key, out var value) && value.ToString() is { Length: > 0 } text
            ? QueryHelpers.AddQueryString(address, key, text)
            : address);
    }
}
