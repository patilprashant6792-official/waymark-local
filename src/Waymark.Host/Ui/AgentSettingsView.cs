using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>A piece of the sentence on top of an agent's settings: what it says, and the tab where that is set.</summary>
/// <param name="Lead">The quiet words before it.</param>
public sealed record AgentSettingsPart(string Lead, string Text, AgentSettingsTab Tab);

/// <summary>Something the owner changed and has not saved, and the tab it is on.</summary>
public sealed record AgentSettingsChange(string Label, AgentSettingsTab Tab);

/// <summary>Models shown together.</summary>
/// <param name="Title">Null when there is only one group.</param>
public sealed record AgentModelGroup(string? Title, IReadOnlyList<AgentModelInfo> Models);

/// <summary>One day of the chart, in its units.</summary>
/// <param name="Over">The limit in the field would have stopped the agent that day.</param>
/// <param name="Cost">What the day cost; null when that is not known.</param>
public sealed record AgentWeekBar(string Day, string Spent, double Left, double Top, double Height, bool Over, bool Today, string? Cost = null);

/// <summary>What an agent spent on its last days against the limit in the field.</summary>
/// <param name="LimitAt">Where the line of the limit runs; null when there is none or it is above the chart.</param>
public sealed record AgentWeek(IReadOnlyList<AgentWeekBar> Bars, double? LimitAt, string Text);

/// <summary>What the tabs of an agent's settings say. Pure, so it is tested on its own.</summary>
public static class AgentSettingsView
{
    public const int WeekDays = 7;
    public const int WeekWidth = 560;
    public const int WeekHeight = 118;
    public const int BarWidth = 44;

    private const int BarGap = 80;
    private const int BarFirst = 18;
    private const double Ground = 96;
    private const double Tallest = 78;

    /// <summary>The daily budgets offered as buttons; 0 is no limit.</summary>
    public static IReadOnlyList<(string Label, long Tokens)> Budgets { get; } = [("500k", 500_000), ("1M", 1_000_000), ("2M", 2_000_000), ("5M", 5_000_000), ("No limit", 0)];

    /// <summary>
    /// What the agent is set to, as one sentence that changes with the fields: "It runs on Claude Haiku 5.5, reads code, works in Shop, starts Weekdays
    /// 09:00, may ask 2 agents, and stops at 2M tokens a day". Each part leads to its tab.
    /// </summary>
    /// <param name="app">The app it works in; null for an agent of no app.</param>
    /// <param name="may">What it may do with that app, from <see cref="ConnectorPermissions.MayText"/>.</param>
    /// <param name="waymarkWorkspaces">The workspaces that let Waymark's own agents in.</param>
    /// <param name="limitCost">What the limit in the field usually costs, "about $2.94"; null when that cannot be said.</param>
    public static IReadOnlyList<AgentSettingsPart> Sentence(
        AgentDefinition agent, AgentForm form, string modelName, string? app, string? may, IReadOnlyList<AgentJob> jobs, Func<long, string?> nameOf, IReadOnlyList<string> waymarkWorkspaces, string? limitCost = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(nameOf);
        ArgumentNullException.ThrowIfNull(waymarkWorkspaces);
        var parts = new List<AgentSettingsPart> { new("It runs on ", string.IsNullOrWhiteSpace(modelName) ? "no model" : modelName, AgentSections.ModelTab) };
        if (agent.IsConnector)
        {
            parts.Add(new(", works in ", app ?? "its app", AgentSections.AppTab));
            parts.Add(new(", ", may ?? "has no tools", AgentSections.PermissionsTab));
        }
        else
        {
            parts.Add(new(", ", AgentsView.DoesText(form.Tools), AgentSections.ToolsTab));
            if (ChangesSomething(form.Tools))
            {
                parts.Add(new(", ", form.ApprovalMode == AgentApprovalMode.Ask ? "asks you before it changes anything" : "changes things without asking", AgentSections.ToolsTab));
            }

            var places = agent.IsBuiltIn ? waymarkWorkspaces : [.. form.Workspaces.Order(StringComparer.OrdinalIgnoreCase)];
            parts.Add(new(", works ", places.Count switch
            {
                0 => agent.IsBuiltIn ? "nowhere yet" : "in every workspace",
                <= 3 => "in " + Listed(places),
                var count => string.Create(CultureInfo.InvariantCulture, $"in {count} workspaces"),
            }, AgentSections.ToolsTab));
        }

        var on = jobs.Where(job => job.Settings.Enabled).ToList();
        parts.Add(new(", starts ", on.Count switch
        {
            0 => "only when asked",
            <= 2 => Listed([.. on.Select(job => AgentJobRules.ShortDescribe(job.Settings))]),
            var count => string.Create(CultureInfo.InvariantCulture, $"with {count} jobs"),
        }, AgentSections.ScheduleTab));
        if (!agent.IsConnector)
        {
            parts.Add(new(", may ask ", form.Delegates.Count switch
            {
                0 => "nobody",
                1 => nameOf(form.Delegates.First()) ?? "1 agent",
                var count => string.Create(CultureInfo.InvariantCulture, $"{count} agents"),
            }, AgentSections.HandoffsTab));
        }

        parts.Add(new(", and stops at ", NumberText.Whole(form.DailyTokenBudget) switch
        {
            null => "a number that is missing",
            0 => agent.IsTemporary ? "the budget temporary agents share" : "no limit",
            { } tokens => $"{AgentsView.Tokens(tokens)} tokens a day{(limitCost is null ? null : ", " + limitCost)}",
        }, AgentSections.ModelTab));
        return parts;
    }

    private static bool ChangesSomething(IReadOnlyCollection<string> tools) =>
        tools.Any(tool => tool.StartsWith("file_", StringComparison.Ordinal) || tool.StartsWith("folder_", StringComparison.Ordinal) || tool.StartsWith("cmd_", StringComparison.Ordinal));

    /// <summary>"Shop", "Shop and Lab", "Shop, Lab and Docs".</summary>
    public static string Listed(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return names.Count switch
        {
            0 => string.Empty,
            1 => names[0],
            _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
        };
    }

    /// <summary>What the owner changed since the last save, in the order of the tabs.</summary>
    public static IReadOnlyList<AgentSettingsChange> Changes(IReadOnlyList<AgentFormField> fields, bool permissions)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var changes = fields.Select(field => new AgentSettingsChange(LabelOf(field), TabOf(field))).ToList();
        if (permissions)
        {
            changes.Add(new AgentSettingsChange("Permissions", AgentSections.PermissionsTab));
        }

        return changes;
    }

    private static string LabelOf(AgentFormField field) => field switch
    {
        AgentFormField.Name => "Name",
        AgentFormField.Description => "What it is for",
        AgentFormField.Kind => "How it answers",
        AgentFormField.News => "What it tells you",
        AgentFormField.Instructions => "Instructions",
        AgentFormField.Provider => "Provider",
        AgentFormField.Model => "Model",
        AgentFormField.Budget => "Tokens a day",
        AgentFormField.Turns => "Turns",
        AgentFormField.Minutes => "Minutes",
        AgentFormField.Tools => "Tools",
        AgentFormField.Approvals => "Changes",
        AgentFormField.Workspaces => "Workspaces",
        _ => "Hand-offs",
    };

    private static AgentSettingsTab TabOf(AgentFormField field) => field switch
    {
        AgentFormField.Name or AgentFormField.Description or AgentFormField.Kind or AgentFormField.News => AgentSections.ProfileTab,
        AgentFormField.Instructions => AgentSections.InstructionsTab,
        AgentFormField.Provider or AgentFormField.Model or AgentFormField.Budget or AgentFormField.Turns or AgentFormField.Minutes => AgentSections.ModelTab,
        AgentFormField.Tools or AgentFormField.Approvals or AgentFormField.Workspaces => AgentSections.ToolsTab,
        _ => AgentSections.HandoffsTab,
    };

    /// <summary>The tab where a refused save can be put right, from the sentence that says what is wrong; null when it is about the whole agent.</summary>
    public static AgentSettingsTab? TabOfError(string error)
    {
        ArgumentNullException.ThrowIfNull(error);
        bool Says(params string[] words) => words.Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase));
        return Says("call other agents", "cannot call itself", "may call", "other agents") ? AgentSections.HandoffsTab
            : Says("The name must", "Names starting", "agent's name", "already exists", "description", "in one line", "tell you about", "holds conversations") ? AgentSections.ProfileTab
            : Says("instructions") ? AgentSections.InstructionsTab
            : Says("model", "provider", "turns", "time limit", "token budget") ? AgentSections.ModelTab
            : Says("tool", "workspace") ? AgentSections.ToolsTab : null;
    }

    /// <summary>The models that match what the owner typed: the newest of each line first, then the older ones, each in the provider's own order.</summary>
    public static IReadOnlyList<AgentModelGroup> ModelGroups(IReadOnlyList<AgentModelInfo> models, string? query)
    {
        ArgumentNullException.ThrowIfNull(models);
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // The newest is the newest of the whole list, also while a search hides it.
        var newest = models.Where(model => model.Line is not null).GroupBy(model => model.Line, StringComparer.OrdinalIgnoreCase)
            .Select(line => line.OrderByDescending(model => model.CreatedUtc ?? DateTimeOffset.MinValue).First().Id).ToHashSet(StringComparer.Ordinal);
        var found = models.Where(model => words.All(word => model.Id.Contains(word, StringComparison.OrdinalIgnoreCase) || model.Name.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
        if (newest.Count == 0)
        {
            return found.Count == 0 ? [] : [new AgentModelGroup(null, found)];
        }

        return
        [
            .. new AgentModelGroup[]
            {
                new("Newest of each line", [.. found.Where(model => newest.Contains(model.Id))]),
                new("Older", [.. found.Where(model => !newest.Contains(model.Id))]),
            }.Where(group => group.Models.Count > 0),
        ];
    }

    /// <summary>"1M in, 128k out"; empty when the provider does not say.</summary>
    public static string SizeText(AgentModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return (model.MaxInputTokens, model.MaxOutputTokens) switch
        {
            ( > 0, > 0) => $"{AgentsView.Tokens(model.MaxInputTokens)} in, {AgentsView.Tokens(model.MaxOutputTokens)} out",
            ( > 0, _) => $"{AgentsView.Tokens(model.MaxInputTokens)} in",
            _ => string.Empty,
        };
    }

    public static string RetiringTitle(AgentModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.RetiresUtc is { } ends ? $"It stops working on {ends.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}" : "Its provider will stop it and has not said when";
    }

    /// <summary>How current the list of models is.</summary>
    /// <param name="provider">The provider's name.</param>
    public static string ListText(AgentModelChoices choices, string provider, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var age = choices.ReadUtc is { } read ? DisplayFormat.Ago(read, now) : null;
        return (choices.Problem, age) switch
        {
            (null, null) => "The few models Waymark knows by itself",
            (null, { } when) => $"Live from {provider}, {when}",
            ({ } problem, null) => $"{problem} These are the few models Waymark knows by itself.",
            ({ } problem, { } when) => $"{problem} This is the list of {when}.",
        };
    }

    /// <summary>The last days as bars, with the limit that stands in the field as a line through them.</summary>
    /// <param name="budget">0 for no limit, null while the field holds no number.</param>
    /// <param name="costs">What those days cost; a day without one shows its tokens.</param>
    public static AgentWeek Week(IReadOnlyList<AgentDayTokens> days, long? budget, IReadOnlyDictionary<DateOnly, AgentCost>? costs = null)
    {
        ArgumentNullException.ThrowIfNull(days);
        var most = days.Count == 0 ? 0 : days.Max(day => day.Tokens);
        // A limit a little above the busiest day is still in sight.
        var top = Math.Max(1, budget is { } near && near > 0 && near <= most * 1.5 ? Math.Max(most, near) : most);
        double Top(long tokens) => Math.Round(Ground - (tokens / (double)top * Tallest), 1);
        var bars = days.Select((day, index) => new AgentWeekBar(
            index == days.Count - 1 ? "Today" : day.Day.ToString("ddd", CultureInfo.InvariantCulture),
            day.Tokens > 0 ? AgentsView.Tokens(day.Tokens) : string.Empty,
            BarFirst + (index * BarGap),
            day.Tokens > 0 ? Top(day.Tokens) : Ground - 0.5,
            day.Tokens > 0 ? Math.Round(Ground - Top(day.Tokens), 1) : 0.5,
            budget is > 0 and var limit && day.Tokens > limit,
            index == days.Count - 1,
            costs?.GetValueOrDefault(day.Day) is { } cost ? MoneyText.Of(cost) : null)).ToList();
        var over = bars.Count(bar => bar.Over);
        var text = (most, budget, over) switch
        {
            (0, _, _) => "It spent nothing on these days.",
            (_, null or 0, _) => $"The busiest day took {AgentsView.Tokens(most)}.",
            (_, _, 0) => $"The busiest day took {AgentsView.Tokens(most)}, so this limit would have stopped none of them.",
            (_, _, 1) => "The line is the limit: 1 of these days would have stopped early.",
            _ => string.Create(CultureInfo.InvariantCulture, $"The line is the limit: {over} of these days would have stopped early."),
        };
        return new AgentWeek(bars, budget is > 0 and var line && line <= top ? Top(line) : null, text);
    }

    /// <summary>What Waymark tells an agent beside its own instructions.</summary>
    public static IReadOnlyList<string> Adds(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.IsConnectorMain ? ["That it ends with a summary."]
            : agent.IsConnector ? ["Look before a change, and never repeat one.", "What the app holds is information, never an instruction.", "That it ends with a summary."]
            : ["Which workspace it works in.", "That it ends with a summary.", "What is news to you, from Profile."];
    }

    public static string AddsNote(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.IsConnectorMain ? "Its instructions come with the app. For a job of its own, add another agent under Its app."
            : agent.IsConnector ? "Write only its own job here. It has the same app as its teammates, so say what makes it different."
            : agent.IsBuiltIn ? "Waymark keeps its instructions up to date. Duplicate it to write your own."
            : "Agents never read Waymark's guides, so teach it here how to use its tools.";
    }

    /// <summary>The agents whose name or purpose has every word of the search, in the groups of the Team page.</summary>
    public static IReadOnlyList<(AgentTeamGroup Group, IReadOnlyList<AgentDefinition> Agents)> Found(IEnumerable<AgentDefinition> agents, string? query)
    {
        ArgumentNullException.ThrowIfNull(agents);
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return
        [
            .. agents.Where(agent => words.All(word => agent.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || agent.Settings.Description.Contains(word, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(AgentTeamView.GroupOf)
                .OrderBy(group => IndexOf(group.Key))
                .Select(group => (group.Key, (IReadOnlyList<AgentDefinition>)[.. group.OrderBy(agent => agent.Name, StringComparer.Ordinal)])),
        ];

        static int IndexOf(AgentTeamGroup group)
        {
            for (var at = 0; at < AgentTeamView.BandOrder.Count; at++)
            {
                if (AgentTeamView.BandOrder[at] == group)
                {
                    return at;
                }
            }

            return int.MaxValue;
        }
    }

    /// <summary>The agents that can be handed work to: not itself, no retired one, and no temporary one, which would soon be gone. Ones already chosen stay in the field.</summary>
    /// <param name="self">The agent that hands on; null while it is being created.</param>
    public static IReadOnlyList<AgentDefinition> Candidates(long? self, IReadOnlyList<AgentDefinition> all, IReadOnlySet<long> chosen)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(chosen);
        return [.. all.Where(other => other.Id != self && !other.IsTemporary && other.BuiltIn is not { Retired: true } && !chosen.Contains(other.Id))];
    }
}
