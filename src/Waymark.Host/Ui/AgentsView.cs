using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

/// <summary>
/// The agent editor's fields as the page binds them: numbers as text (so a half-typed value is not lost) and limits in the units the owner thinks
/// in (minutes). <see cref="ToSettings"/> turns them back into settings, or says which field is not a number.
/// </summary>
public sealed class AgentForm
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string Instructions { get; set; } = string.Empty;

    public HashSet<string> Tools { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Workspaces { get; } = new(StringComparer.OrdinalIgnoreCase);

    public AgentApprovalMode ApprovalMode { get; set; }

    public AgentKind Kind { get; private set; }
    public bool Enabled { get; set; } = true;

    public string MaxTurns { get; set; } = string.Empty;

    public string MaxOutputTokens { get; set; } = string.Empty;

    public string TimeLimitMinutes { get; set; } = string.Empty;

    public string DailyTokenBudget { get; set; } = string.Empty;

    /// <summary>The ids of the agents this one may give work to.</summary>
    public HashSet<long> Delegates { get; } = [];

    /// <summary>
    /// Changes the kind. Reasoning and summaries need room in a conversation, so the output limit follows as long as it is the one Waymark suggested
    /// for the other kind; a number the owner typed stays.
    /// </summary>
    public void ChooseKind(AgentKind kind)
    {
        var (from, to) = kind == AgentKind.Conversation
            ? (AgentRules.DefaultLimits.MaxOutputTokens, AgentRules.ConversationOutputTokens)
            : (AgentRules.ConversationOutputTokens, AgentRules.DefaultLimits.MaxOutputTokens);
        if (kind != Kind && MaxOutputTokens == Text(from))
        {
            MaxOutputTokens = Text(to);
        }

        Kind = kind;
    }
    public static AgentForm From(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var form = new AgentForm
        {
            Name = settings.Name,
            Description = settings.Description,
            Provider = settings.Provider,
            Model = settings.Model,
            Instructions = settings.Instructions,
            ApprovalMode = settings.ApprovalMode,
            Kind = settings.Kind,
            Enabled = settings.Enabled,
            MaxTurns = Text(settings.Limits.MaxTurns),
            MaxOutputTokens = Text(settings.Limits.MaxOutputTokens),
            TimeLimitMinutes = (settings.Limits.TaskTimeoutSeconds / 60d).ToString("0.##", CultureInfo.InvariantCulture),
            DailyTokenBudget = Text(settings.Limits.DailyTokenBudget),
        };
        form.Tools.UnionWith(settings.Tools);
        form.Workspaces.UnionWith(settings.Workspaces);
        form.Delegates.UnionWith(settings.Delegates);
        return form;
    }

    /// <summary>
    /// The settings; or, when a field is not a number, everything there is to fix: those fields and what AgentRules finds in the others, so the
    /// owner fixes it in one round. Without such a field the other rules are left to the save.
    /// </summary>
    public (AgentSettings? Settings, IReadOnlyList<string> Errors) ToSettings()
    {
        var errors = new List<string>();
        var limits = AgentRules.DefaultLimits;
        if (Number(MaxTurns, "Max turns") is { } turns)
        {
            limits = limits with { MaxTurns = (int)Math.Clamp(turns, int.MinValue, int.MaxValue) };
        }

        if (Number(MaxOutputTokens, "Max output tokens") is { } output)
        {
            limits = limits with { MaxOutputTokens = (int)Math.Clamp(output, int.MinValue, int.MaxValue) };
        }

        if (Number(DailyTokenBudget, "Daily token budget") is { } budget)
        {
            limits = limits with { DailyTokenBudget = budget };
        }

        if (Minutes(TimeLimitMinutes) is { } minutes)
        {
            limits = limits with { TaskTimeoutSeconds = (int)Math.Clamp(Math.Round(minutes * 60), int.MinValue, int.MaxValue) };
        }
        else
        {
            errors.Add("Time limit (minutes) must be a number, such as 15.");
        }

        var settings = new AgentSettings(
            Name,
            Description,
            Provider,
            Model,
            Instructions,
            [.. Tools.Order(StringComparer.Ordinal)],
            [.. Workspaces.Order(StringComparer.OrdinalIgnoreCase)],
            ApprovalMode,
            limits,
            [.. Delegates.Order()],
            Enabled,
            Kind);
        if (errors.Count == 0)
        {
            return (settings, []);
        }

        errors.AddRange(AgentRules.Normalize(settings, out _));
        return (null, errors);

        long? Number(string text, string field)
        {
            var value = Whole(text);
            if (value is null)
            {
                errors.Add($"{field} must be a whole number.");
            }

            return value;
        }
    }

    /// <summary>Whether both forms hold the same settings, so the page offers Save only after a change. The on switch saves itself and is left out.</summary>
    public bool SameAs(AgentForm other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Name == other.Name
            && Description == other.Description
            && Provider == other.Provider
            && Model == other.Model
            && Instructions == other.Instructions
            && ApprovalMode == other.ApprovalMode
            && Kind == other.Kind
            && SameNumber(MaxTurns, other.MaxTurns)
            && SameNumber(MaxOutputTokens, other.MaxOutputTokens)
            && SameMinutes(TimeLimitMinutes, other.TimeLimitMinutes)
            && SameNumber(DailyTokenBudget, other.DailyTokenBudget)
            && Tools.SetEquals(other.Tools)
            && Workspaces.SetEquals(other.Workspaces)
            && Delegates.SetEquals(other.Delegates);
    }

    /// <summary>A copy to compare with later, for whether the owner changed something since.</summary>
    public AgentForm Copy()
    {
        var copy = new AgentForm
        {
            Name = Name,
            Description = Description,
            Provider = Provider,
            Model = Model,
            Instructions = Instructions,
            ApprovalMode = ApprovalMode,
            Kind = Kind,
            Enabled = Enabled,
            MaxTurns = MaxTurns,
            MaxOutputTokens = MaxOutputTokens,
            TimeLimitMinutes = TimeLimitMinutes,
            DailyTokenBudget = DailyTokenBudget,
        };
        copy.Tools.UnionWith(Tools);
        copy.Workspaces.UnionWith(Workspaces);
        copy.Delegates.UnionWith(Delegates);
        return copy;
    }

    /// <summary>
    /// Takes over what changed somewhere else (another tab, an update of Waymark) in every field the owner has not touched here, so saving this form
    /// never puts an old value back.
    /// </summary>
    /// <param name="was">The settings this form started from.</param>
    /// <param name="now">The settings as they are saved now.</param>
    public void Rebase(AgentForm was, AgentForm now)
    {
        ArgumentNullException.ThrowIfNull(was);
        ArgumentNullException.ThrowIfNull(now);
        Name = Name == was.Name ? now.Name : Name;
        Description = Description == was.Description ? now.Description : Description;
        Provider = Provider == was.Provider ? now.Provider : Provider;
        Model = Model == was.Model ? now.Model : Model;
        Instructions = Instructions == was.Instructions ? now.Instructions : Instructions;
        ApprovalMode = ApprovalMode == was.ApprovalMode ? now.ApprovalMode : ApprovalMode;
        Kind = Kind == was.Kind ? now.Kind : Kind;
        MaxTurns = SameNumber(MaxTurns, was.MaxTurns) ? now.MaxTurns : MaxTurns;
        MaxOutputTokens = SameNumber(MaxOutputTokens, was.MaxOutputTokens) ? now.MaxOutputTokens : MaxOutputTokens;
        TimeLimitMinutes = SameMinutes(TimeLimitMinutes, was.TimeLimitMinutes) ? now.TimeLimitMinutes : TimeLimitMinutes;
        DailyTokenBudget = SameNumber(DailyTokenBudget, was.DailyTokenBudget) ? now.DailyTokenBudget : DailyTokenBudget;
        TakeOver(Tools, was.Tools, now.Tools);
        TakeOver(Workspaces, was.Workspaces, now.Workspaces);
        TakeOver(Delegates, was.Delegates, now.Delegates);

        static void TakeOver<T>(HashSet<T> mine, HashSet<T> was, HashSet<T> now)
        {
            if (mine.SetEquals(was))
            {
                mine.Clear();
                mine.UnionWith(now);
            }
        }
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static long? Whole(string? text)
    {
        var clean = (text ?? string.Empty).Replace(",", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal).Trim();
        return long.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? Minutes(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    // 030 is 30, and 2,000 is 2000: only another number is a change.
    private static bool SameNumber(string one, string other) => one == other || (Whole(one) is { } number && number == Whole(other));

    private static bool SameMinutes(string one, string other) => one == other || (Minutes(one) is { } number && number.Equals(Minutes(other)));
}

/// <summary>
/// One job in the editor: the schedule as text (cron or minutes, so a half-typed value is not lost), the time zone, the task and its workspace.
/// <see cref="ToSettings"/> turns it into settings; every other rule is AgentJobRules' to check. A record, so an editor can tell whether the owner
/// changed something since it was refused.
/// </summary>
public sealed record AgentJobForm
{
    public const string CronKind = "cron";
    public const string EveryKind = "every";

    public long? Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Kind { get; set; } = CronKind;

    public string Cron { get; set; } = "0 9 * * 1-5";

    public string EveryMinutes { get; set; } = "60";

    public string TimeZone { get; set; } = AgentJobRules.DefaultTimeZone;

    public string Prompt { get; set; } = string.Empty;

    /// <summary>Empty: the agent uses its own workspaces.</summary>
    public string Workspace { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public static AgentJobForm From(AgentJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var settings = job.Settings;
        return new AgentJobForm
        {
            Id = job.Id,
            Name = settings.Name,
            Kind = settings.Cron is null ? EveryKind : CronKind,
            Cron = settings.Cron ?? "0 9 * * 1-5",
            EveryMinutes = (settings.EveryMinutes ?? 60).ToString(CultureInfo.InvariantCulture),
            TimeZone = settings.TimeZone,
            Prompt = settings.Prompt,
            Workspace = settings.Workspace ?? string.Empty,
            Enabled = settings.Enabled,
        };
    }

    /// <summary>The settings, or why the minutes are not a number.</summary>
    public (AgentJobSettings? Settings, IReadOnlyList<string> Errors) ToSettings()
    {
        int? every = null;
        if (Kind == EveryKind)
        {
            if (!int.TryParse((EveryMinutes ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
            {
                return (null, ["Every (minutes) must be a whole number, such as 60."]);
            }

            every = minutes;
        }

        return (new AgentJobSettings(
            Name,
            Kind == CronKind ? Cron : null,
            every,
            TimeZone,
            Prompt,
            string.IsNullOrWhiteSpace(Workspace) ? null : Workspace,
            Enabled), []);
    }
}

/// <summary>
/// How the Agents pages say things: states, tool summaries, jobs, who asked and token counts. The cards, the agent's page and a workspace's page
/// use the same word for the same state. Pure, so it is tested on its own.
/// </summary>
public static partial class AgentsView
{
    public static (StatusState State, string Text) StateOf(AgentOverviewRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var summary = row.Summary;
        if (summary.Running > 0)
        {
            return (StatusState.Working, "Working");
        }

        if (!row.Agent.Settings.Enabled)
        {
            return (StatusState.Off, "Off");
        }

        if (summary.Queued > 0)
        {
            return row.Waiting is null
                ? (StatusState.Working, $"{summary.Queued} queued")
                : (StatusState.Attention, $"{summary.Queued} waiting" + (row.Brief is { } why ? $": {why}" : string.Empty));
        }

        if (row.Waiting is not null)
        {
            return (StatusState.Attention, row.Brief ?? "Not ready");
        }

        return summary.LastStatus switch
        {
            null => (StatusState.Healthy, "Ready"),
            AgentTaskStatus.Failed => (StatusState.Failed, "Last run failed"),
            _ => (StatusState.Healthy, "Idle"),
        };
    }

    public static (StatusState State, string Text) TaskState(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return TaskState(task.Status);
    }

    public static (StatusState State, string Text) TaskState(AgentTaskStatus status) => status switch
    {
        AgentTaskStatus.Queued => (StatusState.Off, "Queued"),
        AgentTaskStatus.Running => (StatusState.Working, "Working"),
        AgentTaskStatus.Succeeded => (StatusState.Healthy, "Done"),
        AgentTaskStatus.Cancelled => (StatusState.Off, "Cancelled"),
        _ => (StatusState.Failed, "Failed"),
    };

    /// <summary>The preset's name when the tools are exactly a preset, otherwise how many tools. A withheld tool an older agent still names is not counted.</summary>
    public static string ToolsSummary(IReadOnlyCollection<string> tools, IReadOnlyList<ToolDescriptor> registered)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var given = tools.Where(tool => !AgentToolProfiles.IsWithheld(tool)).ToList();
        var preset = AgentToolProfiles.Match(given, registered);
        var title = AgentToolProfiles.All.FirstOrDefault(profile => profile.Id == preset)?.Title;
        var count = given.Count == 1 ? "1 tool" : $"{given.Count} tools";
        return title is null ? count : $"{title} · {count}";
    }

    /// <summary>12, 4.6k, 1.2M.</summary>
    public static string Tokens(long tokens) => tokens switch
    {
        < 1_000 => tokens.ToString(CultureInfo.InvariantCulture),
        < 1_000_000 => (tokens / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => (tokens / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "M",
    };

    public static string Budget(long spent, long budget) =>
        budget <= 0 ? Tokens(spent) : $"{Tokens(spent)} / {Tokens(budget)}";

    /// <summary>The tools in the families the Tools page uses, in its order; each family's tools by name.</summary>
    public static IReadOnlyList<(ToolGroup Group, IReadOnlyList<ToolDescriptor> Tools)> Families(IReadOnlyList<ToolDescriptor> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return
        [
            .. tools
                .GroupBy(tool => ToolGroups.Of(tool.Name))
                .OrderBy(group => IndexOf(group.Key))
                .Select(group => (group.Key, (IReadOnlyList<ToolDescriptor>)[.. group.OrderBy(tool => tool.Name, StringComparer.Ordinal)])),
        ];
    }

    /// <summary>"On demand" without jobs; otherwise how many jobs, and how many of them are on.</summary>
    public static string JobsText(IReadOnlyCollection<AgentJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count == 0)
        {
            return "On demand";
        }

        var on = jobs.Count(job => job.Settings.Enabled);
        var count = jobs.Count == 1 ? "1 job" : $"{jobs.Count} jobs";
        return on == jobs.Count ? count : $"{count}, {on} on";
    }

    /// <summary>
    /// When a job runs next, in its own time zone and from now: "Mon 09:00 Asia/Calcutta · in 3 h 10 min"; "Off" or "Never again" when it will
    /// not run. An interval job has no zone of its own and is shown in this computer's.
    /// </summary>
    public static string NextRunText(AgentJob job, DateTimeOffset now, TimeZoneInfo? local = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!job.Settings.Enabled)
        {
            return "Off";
        }

        if (job.NextRunUtc is not { } next)
        {
            return "Never again";
        }

        var zone = job.Settings.Cron is not null && TimeZoneInfo.TryFindSystemTimeZoneById(job.Settings.TimeZone, out var found) ? found : local ?? TimeZoneInfo.Local;
        var at = TimeZoneInfo.ConvertTime(next, zone);
        // A weekday alone names a run within the week; a later one needs its date.
        var when = at.ToString(next - now < TimeSpan.FromDays(6) ? "ddd HH:mm" : "ddd d MMM HH:mm", CultureInfo.InvariantCulture) + " " + (zone.BaseUtcOffset == TimeSpan.Zero && !zone.SupportsDaylightSavingTime ? "UTC" : zone.Id);
        return next <= now ? $"{when} · due now" : $"{when} · in {AgentToolText.Duration(next - now).Replace(" 0 s", string.Empty, StringComparison.Ordinal)}";
    }

    /// <summary>When a job runs next, from now only, for a narrow figure: "in 12 min", "due now", "Off", "Never again".</summary>
    public static string NextRunIn(AgentJob job, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!job.Settings.Enabled)
        {
            return "Off";
        }

        if (job.NextRunUtc is not { } next)
        {
            return "Never again";
        }

        return next <= now ? "due now" : $"in {AgentToolText.Duration(next - now).Replace(" 0 s", string.Empty, StringComparison.Ordinal)}";
    }

    /// <summary>A time in a job's zone for the editor's preview: "Mon 13 Dec 09:00".</summary>
    public static string InZone(DateTimeOffset at, string timeZone)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var found) ? found : TimeZoneInfo.Utc;
        return TimeZoneInfo.ConvertTime(at, zone).ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>How long a task ran, or has been running.</summary>
    public static string Duration(AgentTask task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.StartedUtc is not { } started)
        {
            return "-";
        }

        var span = (task.FinishedUtc ?? now) - started;
        return span.TotalSeconds < 60
            ? $"{Math.Max(0, (int)span.TotalSeconds)} s"
            : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} min {span.Seconds} s" : $"{(int)span.TotalHours} h {span.Minutes} min";
    }

    private static int IndexOf(ToolGroup group)
    {
        var index = ToolGroups.Ordered.ToList().IndexOf(group);
        return index < 0 ? int.MaxValue : index;
    }
}
