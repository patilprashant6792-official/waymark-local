using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

/// <summary>Whose an agent is: how the Team page groups them, each in its own colour and shape.</summary>
public enum AgentTeamGroup
{
    Temporary,
    Waymark,
    Yours,
    Connectors
}

/// <summary>What an agent is doing, in the five ways its mark can look.</summary>
public enum AgentTeamMode
{
    Working,
    Idle,
    NeedsYou,
    Failed,
    Off
}

public enum AgentTeamFilter
{
    Everyone,
    NeedsYou,
    Working,
    Idle,
    Off
}

public enum AgentTeamSort
{
    NeedsYou,
    LastWorked,
    Cost,
    Name
}

/// <summary>Why an agent cannot go on without the owner, and the button that leads to the remedy.</summary>
/// <param name="Brief">A few words, for its row.</param>
public sealed record AgentTeamNeed(string Brief, string Why, string Fix, string Href, bool Failed = false);

/// <summary>What the page knows about an agent besides its row.</summary>
/// <param name="CallsWaiting">Its calls that wait for the owner's yes.</param>
/// <param name="Questions">Its open questions on the wall.</param>
/// <param name="Now">The run it works on.</param>
/// <param name="LastFailed">Its newest run that failed today.</param>
/// <param name="Model">What its provider says about its model; null when it is not listed.</param>
/// <param name="App">The name of the app it works in.</param>
/// <param name="Slug">The id of that app, for its icon and its pages.</param>
public sealed record AgentTeamFacts(
    int CallsWaiting = 0, int Questions = 0, AgentNow? Now = null, AgentTask? LastFailed = null, AgentModelInfo? Model = null, string? App = null, string? Slug = null);

/// <summary>One agent on the Team page.</summary>
public sealed record AgentTeamMember(AgentOverviewRow Row, AgentTeamGroup Group, AgentTeamMode Mode, AgentTeamNeed? Need, AgentTeamFacts Facts)
{
    public long Id => Row.Agent.Id;

    public string Name => Row.Agent.Name;

    public bool On => Row.Agent.Settings.Enabled;

    /// <summary>It works, so its mark leads to the run that is under way.</summary>
    public string? LiveHref => Facts.Now is { } now ? AgentSections.TaskHref(Id, now.TaskId) : null;
}

/// <summary>One part of the list: a group, or those of every group that need the owner.</summary>
/// <param name="Group">Null for the ones that need the owner.</param>
public sealed record AgentTeamSection(string Id, string Title, AgentTeamGroup? Group, IReadOnlyList<AgentTeamMember> Members);

/// <summary>What the Team page says and how it orders up to hundreds of agents. Pure, so it is tested on its own.</summary>
public static class AgentTeamView
{
    /// <summary>Up to this many agents of a group show their letters in the band, and their list shows the ones that are off.</summary>
    public const int Few = 12;

    /// <summary>From this share of its budget on an agent's meter warns.</summary>
    public const int HighPercent = 80;

    private const string NeedsId = "needs";

    /// <summary>The order of the list: what goes away by itself first.</summary>
    private static readonly AgentTeamGroup[] ListOrder = [AgentTeamGroup.Temporary, AgentTeamGroup.Waymark, AgentTeamGroup.Yours, AgentTeamGroup.Connectors];

    /// <summary>The order of the band: the three groups that stay, then the small one that comes and goes.</summary>
    public static IReadOnlyList<AgentTeamGroup> BandOrder { get; } = [AgentTeamGroup.Waymark, AgentTeamGroup.Yours, AgentTeamGroup.Connectors, AgentTeamGroup.Temporary];

    public static AgentTeamGroup GroupOf(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.IsTemporary ? AgentTeamGroup.Temporary : agent.IsBuiltIn ? AgentTeamGroup.Waymark : agent.IsConnector ? AgentTeamGroup.Connectors : AgentTeamGroup.Yours;
    }

    public static string Title(AgentTeamGroup group) => group switch
    {
        AgentTeamGroup.Temporary => "Temporary",
        AgentTeamGroup.Waymark => "From Waymark",
        AgentTeamGroup.Yours => "Yours",
        _ => "For your connectors",
    };

    public static string Hint(AgentTeamGroup group) => group switch
    {
        AgentTeamGroup.Temporary => "Made for one piece of work and deleted with it",
        AgentTeamGroup.Waymark => "Kept up to date for you",
        AgentTeamGroup.Yours => "You decide what they do",
        _ => "Each works in one app you connected",
    };

    /// <summary>The style class that gives a group its colour and the shape of its marks.</summary>
    public static string Css(AgentTeamGroup group) => group switch
    {
        AgentTeamGroup.Temporary => "wm-team-tmp",
        AgentTeamGroup.Waymark => "wm-team-wmk",
        AgentTeamGroup.Yours => "wm-team-own",
        _ => "wm-team-con",
    };

    public static string ModeCss(AgentTeamMode mode) => mode switch
    {
        AgentTeamMode.Working => "work",
        AgentTeamMode.NeedsYou => "need",
        AgentTeamMode.Failed => "fail",
        AgentTeamMode.Off => "off",
        _ => "idle",
    };

    /// <summary>What an agent is, under its name.</summary>
    public static string KindOf(AgentDefinition agent, string? app)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return GroupOf(agent) switch
        {
            AgentTeamGroup.Waymark => agent.BuiltIn is { Retired: true } ? "Retired by Waymark" : "From Waymark",
            AgentTeamGroup.Connectors => app is null ? "For a connector" : $"For {app}",
            var group => Title(group),
        };
    }

    public static AgentTeamMember Member(AgentOverviewRow row, AgentTeamFacts facts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(facts);
        var need = NeedOf(row, facts, now);
        var mode = !row.Agent.Settings.Enabled && row.Summary.Running == 0 ? AgentTeamMode.Off
            : need is { Failed: true } ? AgentTeamMode.Failed
            : need is not null ? AgentTeamMode.NeedsYou
            : row.Summary.Running > 0 ? AgentTeamMode.Working : AgentTeamMode.Idle;
        return new AgentTeamMember(row, GroupOf(row.Agent), mode, need, facts);
    }

    /// <summary>
    /// What only the owner can settle, the most pressing first: a call or a question that waits stops work that is under way; the rest matters once it
    /// works on nothing. An agent that is off needs nothing, and neither does one that only waits for a rate limit to end.
    /// </summary>
    public static AgentTeamNeed? NeedOf(AgentOverviewRow row, AgentTeamFacts facts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(facts);
        var agent = row.Agent;
        if (facts.CallsWaiting > 0)
        {
            return new AgentTeamNeed(
                facts.CallsWaiting == 1 ? "A call waits for you" : Invariant($"{facts.CallsWaiting} calls wait for you"),
                facts.CallsWaiting == 1 ? "One of its calls waits for your yes or no." : Invariant($"{facts.CallsWaiting} of its calls wait for your yes or no."),
                "Decide",
                AgentSections.TeamDecideHref(agent.Id));
        }

        if (!agent.Settings.Enabled)
        {
            return null;
        }

        if (facts.Questions > 0)
        {
            return new AgentTeamNeed(
                facts.Questions == 1 ? "Question for you" : Invariant($"{facts.Questions} questions for you"),
                facts.Questions == 1 ? "It asked you a question on the wall." : Invariant($"It asked you {facts.Questions} questions on the wall."),
                "Answer it",
                AgentSections.WallHref(agent.Id));
        }

        if (row.Summary.Running > 0)
        {
            return null;
        }

        if (HoldNeed(row, facts) is { } held)
        {
            return held;
        }

        if (row.Summary.LastStatus == AgentTaskStatus.Failed)
        {
            var when = row.Summary.LastFinishedUtc is { } at ? " " + DisplayFormat.Ago(at, now) : string.Empty;
            var error = facts.LastFailed is { } failed ? AgentChatView.FailureText(failed) : null;
            return new AgentTeamNeed(
                "Last run failed",
                error is { Length: > 0 } ? $"Its last run failed{when}: {AgentToolText.Short(error, 160)}" : $"Its last run failed{when}.",
                "Read the run",
                facts.LastFailed is { } task ? AgentSections.TaskHref(agent.Id, task.Id) : AgentSections.TrailHref(who: agent.Id),
                Failed: true);
        }

        return facts.Model is { Retiring: true } model
            ? new AgentTeamNeed(
                "Model retires soon",
                model.RetiresUtc is { } ends ? $"{model.Name} stops working on {ends.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}. Pick a newer one before that." : $"{model.Name} will stop working. Pick a newer one before that.",
                "Pick a model",
                AgentSections.ModelHref(agent.Id))
            : null;
    }

    private static AgentTeamNeed? HoldNeed(AgentOverviewRow row, AgentTeamFacts facts)
    {
        var why = row.Waiting ?? string.Empty;
        var waits = row.Summary.Queued > 0 ? $" {AgentWords.Count(row.Summary.Queued, "task waits", "tasks wait")}." : string.Empty;
        return row.Fix switch
        {
            AgentHoldFix.AddKey => new AgentTeamNeed(row.Brief ?? "No provider key", why, "Check the key", "setup#setup-agents"),
            AgentHoldFix.SignIn => new AgentTeamNeed("Sign in again", "Its app does not accept the sign-in any more." + waits, "Sign in", facts.Slug is { } slug ? ConnectorLinks.Connect(slug) : ConnectorLinks.All),
            AgentHoldFix.ConnectApp => new AgentTeamNeed("App not connected", why, "Connect it", facts.Slug is { } gone ? ConnectorLinks.Connect(gone) : ConnectorLinks.All),
            AgentHoldFix.RaiseBudget => new AgentTeamNeed("Budget spent", why + waits, "Raise it", AgentSections.LimitsHref(row.Agent.Id)),
            AgentHoldFix.RaiseSharedBudget => new AgentTeamNeed("Shared budget spent", why + waits, "Raise it", AgentSections.Rules),
            _ => null,
        };
    }

    /// <summary>What a row says it is doing: the one thing that matters most, in a few words.</summary>
    public static string StateText(AgentTeamMember member, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(member);
        var row = member.Row;
        if (member.Need is { } need)
        {
            return need.Brief;
        }

        return member.Mode switch
        {
            AgentTeamMode.Working => "Working",
            AgentTeamMode.Off => row.Summary.Queued > 0 ? $"Off, {AgentWords.Count(row.Summary.Queued, "task waits", "tasks wait")}" : "Off",
            _ when row.Waiting is not null => row.Brief ?? "Not ready",
            _ when row.Summary.Queued > 0 => Invariant($"{row.Summary.Queued} queued"),
            _ when EndsText(row, now) is { } ends => ends,
            _ => row.Summary.LastFinishedUtc is { } last ? DisplayFormat.Ago(last, now) : "Ready",
        };
    }

    public static StatusState StateOf(AgentTeamMode mode) => mode switch
    {
        AgentTeamMode.Working => StatusState.Working,
        AgentTeamMode.NeedsYou => StatusState.Attention,
        AgentTeamMode.Failed => StatusState.Failed,
        AgentTeamMode.Off => StatusState.Off,
        _ => StatusState.Healthy,
    };

    /// <summary>What a working agent does and where: "In Shop: reads Loans.cs". Null for one that works on nothing.</summary>
    public static string? DoingText(AgentTeamMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.Facts.Now is not { } now)
        {
            return null;
        }

        var what = now.Intent is { Length: > 0 } intent ? intent : AgentChatView.Title(now.Prompt);
        return (now.Workspace ?? member.Facts.App) is { } place ? $"In {place}: {what}" : what;
    }

    /// <summary>Where it may work, for its details.</summary>
    public static string WorksIn(AgentTeamMember member, IReadOnlyList<string> waymarkWorkspaces)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(waymarkWorkspaces);
        var agent = member.Row.Agent;
        return agent.IsConnector ? member.Facts.App is { } app ? $"{app} only" : "Its app only"
            : agent.IsBuiltIn ? waymarkWorkspaces.Count == 0 ? "No workspace lets it in yet" : string.Join(", ", waymarkWorkspaces)
            : agent.Settings.Workspaces.Count == 0 ? "Every workspace" : string.Join(", ", agent.Settings.Workspaces);
    }

    /// <summary>"Ends in 21 min" for a temporary agent whose time runs; null for every other.</summary>
    public static string? EndsText(AgentOverviewRow row, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(row);
        return AgentCreationRules.EndsAt(row.Agent, row.Summary) is { } end ? Invariant($"Ends in {MinutesLeft(end, now)} min") : null;
    }

    /// <summary>How much of a temporary agent's time is left, in percent; 100 while it works.</summary>
    public static int EndsPercent(AgentOverviewRow row, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.Agent.IdleMinutes is { } minutes and > 0 && AgentCreationRules.EndsAt(row.Agent, row.Summary) is { } end
            ? (int)Math.Clamp((end - now).TotalMinutes / minutes * 100, 0, 100)
            : 100;
    }

    /// <summary>"Next one ends in 18 min", under the small group of the band; null while none has its time running.</summary>
    public static string? NextEndText(IEnumerable<AgentTeamMember> members, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(members);
        var ends = members.Select(member => AgentCreationRules.EndsAt(member.Row.Agent, member.Row.Summary)).OfType<DateTimeOffset>().ToList();
        return ends.Count == 0 ? null : Invariant($"Next one ends in {MinutesLeft(ends.Min(), now)} min");
    }

    /// <summary>The page's own sentence: whether anyone needs the owner.</summary>
    public static string Sentence(IReadOnlyList<AgentTeamMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var needs = members.Count(member => member.Need is not null);
        var working = members.Count(member => member.LiveHref is not null);
        var busy = working > 0 ? $" {AgentWords.Count(working, "is", "are")} at work now." : string.Empty;
        return needs switch
        {
            0 when members.All(member => !member.On) => "Nobody is on. Switch on the ones you want to work.",
            0 => "Everyone who is on is ready. Nobody needs you." + busy,
            1 => Invariant($"1 of {members.Count} agents needs you. The rest get on without you.") + busy,
            _ => Invariant($"{needs} of {members.Count} agents need you. The rest get on without you.") + busy,
        };
    }

    /// <summary>What a group's head in the band says: who needs the owner and who works, or else how many are on.</summary>
    public static string BandText(IReadOnlyList<AgentTeamMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count == 0)
        {
            return string.Empty;
        }

        var needs = members.Count(member => member.Need is not null);
        var working = members.Count(member => member.Mode == AgentTeamMode.Working);
        var parts = new List<string>(2);
        if (needs > 0)
        {
            parts.Add(needs == 1 ? "1 needs you" : Invariant($"{needs} need you"));
        }

        if (working > 0)
        {
            parts.Add(Invariant($"{working} working"));
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : Invariant($"{members.Count(member => member.On)} on");
    }

    public static bool Fits(AgentTeamMember member, AgentTeamFilter filter)
    {
        ArgumentNullException.ThrowIfNull(member);
        return filter switch
        {
            AgentTeamFilter.NeedsYou => member.Need is not null,
            // One that asks something in the middle of its work is at work all the same.
            AgentTeamFilter.Working => member.Mode == AgentTeamMode.Working || member.LiveHref is not null,
            AgentTeamFilter.Idle => member.Mode == AgentTeamMode.Idle,
            AgentTeamFilter.Off => member.Mode == AgentTeamMode.Off,
            _ => true,
        };
    }

    public static string FilterText(AgentTeamFilter filter) => filter switch
    {
        AgentTeamFilter.NeedsYou => "Needs you",
        AgentTeamFilter.Working => "Working",
        AgentTeamFilter.Idle => "Idle",
        AgentTeamFilter.Off => "Off",
        _ => "Everyone",
    };

    /// <summary>The word of a filter in the page's address; null for everyone.</summary>
    public static string? SlugOf(AgentTeamFilter filter) => filter switch
    {
        AgentTeamFilter.NeedsYou => "needs",
        AgentTeamFilter.Working => "working",
        AgentTeamFilter.Idle => "idle",
        AgentTeamFilter.Off => "off",
        _ => null,
    };

    public static AgentTeamFilter FilterOf(string? slug) =>
        Enum.GetValues<AgentTeamFilter>().FirstOrDefault(filter => SlugOf(filter) is { } word && string.Equals(word, slug, StringComparison.OrdinalIgnoreCase));

    public static string SortText(AgentTeamSort sort) => sort switch
    {
        AgentTeamSort.LastWorked => "Last worked",
        AgentTeamSort.Cost => "Cost today",
        AgentTeamSort.Name => "Name",
        _ => "Needs you first",
    };

    public static IReadOnlyList<AgentTeamMember> Sorted(IEnumerable<AgentTeamMember> members, AgentTeamSort sort)
    {
        ArgumentNullException.ThrowIfNull(members);
        var named = members.OrderBy(member => member.Name, StringComparer.Ordinal);
        return sort switch
        {
            AgentTeamSort.Name => [.. named],
            // Without a price the tokens still say who worked most.
            AgentTeamSort.Cost => [.. named.OrderByDescending(member => member.Row.CostToday?.Nanos ?? 0).ThenByDescending(member => member.Row.Summary.TokensToday)],
            AgentTeamSort.LastWorked => [.. named.OrderByDescending(LastAt)],
            _ => [.. named.OrderBy(Rank).ThenByDescending(LastAt)],
        };

        static int Rank(AgentTeamMember member) => member.Need is not null ? 0 : member.LiveHref is not null ? 1 : member.On ? 2 : 3;

        static DateTimeOffset LastAt(AgentTeamMember member) => member.Mode == AgentTeamMode.Working ? DateTimeOffset.MaxValue : member.Row.Summary.LastFinishedUtc ?? DateTimeOffset.MinValue;
    }

    /// <summary>
    /// The list in its parts. Those that need the owner lead, out of every group, while the owner looks at everyone in that order; any other choice keeps
    /// each agent in its group.
    /// </summary>
    public static IReadOnlyList<AgentTeamSection> Sections(IReadOnlyList<AgentTeamMember> members, AgentTeamGroup? only, AgentTeamFilter filter, AgentTeamSort sort)
    {
        ArgumentNullException.ThrowIfNull(members);
        var shown = Sorted(members.Where(member => (only is null || member.Group == only) && Fits(member, filter)), sort);
        var needsFirst = sort == AgentTeamSort.NeedsYou && filter == AgentTeamFilter.Everyone;
        var sections = new List<AgentTeamSection>(ListOrder.Length + 1);
        if (needsFirst && shown.Where(member => member.Need is not null).ToList() is { Count: > 0 } needs)
        {
            sections.Add(new AgentTeamSection(NeedsId, FilterText(AgentTeamFilter.NeedsYou), null, needs));
        }

        foreach (var group in ListOrder)
        {
            var rows = shown.Where(member => member.Group == group && !(needsFirst && member.Need is not null)).ToList();
            if (rows.Count > 0)
            {
                sections.Add(new AgentTeamSection(group.ToString().ToLowerInvariant(), Title(group), group, rows));
            }
        }

        return sections;
    }

    /// <summary>"$0.39 today", at the right of a group; temporary agents share one limit in tokens, so theirs says how much of it too.</summary>
    public static string SpentText(AgentTeamSection section, (long Spent, long Limit) shared)
    {
        ArgumentNullException.ThrowIfNull(section);
        if (section.Group is not { } group)
        {
            return string.Empty;
        }

        var cost = CostOf(section.Members) is { } known ? MoneyText.Of(known) : null;
        return group == AgentTeamGroup.Temporary && shared.Limit > 0
            ? $"{(cost is null ? null : cost + " · ")}{AgentsView.Tokens(shared.Spent)} of {AgentsView.Tokens(shared.Limit)} shared tokens today"
            : $"{cost ?? AgentsView.Tokens(section.Members.Sum(member => member.Row.Summary.TokensToday)) + " tokens"} today";
    }

    /// <summary>What these agents cost today together; null when that was not read.</summary>
    public static AgentCost? CostOf(IEnumerable<AgentTeamMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        return SpendView.Together(members.Select(member => member.Row.CostToday));
    }

    /// <summary>"$0.17", beside an agent's meter; its tokens where its cost was not read.</summary>
    public static string TodayText(AgentOverviewRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.CostToday is { } cost ? MoneyText.Of(cost) : TokensText(row);
    }

    /// <summary>"525k of 10M", beside an agent's meter.</summary>
    public static string TokensText(AgentOverviewRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var budget = row.Agent.Settings.Limits.DailyTokenBudget;
        return budget > 0 ? $"{AgentsView.Tokens(row.Summary.TokensToday)} of {AgentsView.Tokens(budget)}" : AgentsView.Tokens(row.Summary.TokensToday);
    }

    /// <summary>What a mark says to a screen reader and under the pointer.</summary>
    public static string MarkLabel(AgentTeamMember member, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(member);
        var doing = DoingText(member);
        return member.LiveHref is not null
            ? $"{member.Name}, working{(doing is null ? string.Empty : $". {doing}")}. Watch its run"
            : $"{member.Name}, {(member.Mode == AgentTeamMode.Idle ? "idle" : StateText(member, now))}";
    }

    /// <summary>The agent whose details show: the one the owner picked, else the first that needs them, works, or stands in the list.</summary>
    public static AgentTeamMember? Picked(IReadOnlyList<AgentTeamMember> members, IReadOnlyList<AgentTeamSection> sections, long? picked)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(sections);
        return members.FirstOrDefault(member => member.Id == picked) ?? sections.SelectMany(section => section.Members).FirstOrDefault() ?? (members.Count > 0 ? members[0] : null);
    }

    private static int MinutesLeft(DateTimeOffset end, DateTimeOffset now) => Math.Max(1, (int)Math.Ceiling((end - now).TotalMinutes));

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);
}
