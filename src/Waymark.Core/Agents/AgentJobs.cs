using System.Globalization;
using System.Text.RegularExpressions;
using Cronos;

namespace Waymark.Core.Agents;

/// <summary>
/// One scheduled piece of an agent's regular work, as the owner configures it: a prompt (and optionally a workspace) queued either on a cron
/// expression in a time zone, or every few minutes. Exactly one of <paramref name="Cron"/> and <paramref name="EveryMinutes"/> is set.
/// </summary>
/// <param name="Cron">A standard five-field cron expression (minute hour day-of-month month day-of-week) or a macro such as @daily.</param>
/// <param name="TimeZone">The zone the cron expression is read in, as the system names it (Asia/Calcutta). An interval ignores it.</param>
public sealed record AgentJobSettings(
    string Name,
    string? Cron,
    int? EveryMinutes,
    string TimeZone,
    string Prompt,
    string? Workspace,
    bool Enabled);

/// <summary>
/// A saved job. NextRunUtc is when it queues its task next; null when it can never run again. <paramref name="BuiltIn"/> marks a job that
/// comes from a built-in agent's manifest: the owner may switch it on or off, but not change or delete it.
/// </summary>
public sealed record AgentJob(
    long Id,
    long AgentId,
    AgentJobSettings Settings,
    DateTimeOffset? LastRunUtc,
    DateTimeOffset? NextRunUtc,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    string ChangedBy,
    bool BuiltIn = false)
{
    /// <summary>A job's tasks share this key, so a job never queues a second run while its last one still waits or runs.</summary>
    public string DedupeKey => AgentJobRules.DedupeKeyOf(Id);
}

/// <summary>
/// What a valid job is and when it runs. Cron times come from Cronos, which handles daylight saving: a time skipped by a clock change runs at the
/// first moment after it, and a time that happens twice runs once. A job that was due while Waymark was off runs once when it is back, then
/// continues from that moment, so missed runs never pile up.
/// </summary>
public static partial class AgentJobRules
{
    public const int MaxJobsPerAgent = 20;
    public const int MaxNameLength = 60;
    public const int MaxCronLength = 100;
    public const int MinMinutes = 5;
    public const int MaxEveryMinutes = 10_080;

    // How many coming runs are checked for the five-minute floor: enough for any pattern within a day.
    private const int GapSamples = 300;

    /// <summary>Common schedules the editor offers as one click.</summary>
    public static IReadOnlyList<(string Label, string Cron)> CronPresets { get; } =
    [
        ("Every 15 minutes", "*/15 * * * *"),
        ("Every hour", "0 * * * *"),
        ("Every 4 hours", "0 */4 * * *"),
        ("Every day at 09:00", "0 9 * * *"),
        ("Weekdays at 09:00", "0 9 * * 1-5"),
        ("Mondays at 08:00", "0 8 * * 1"),
    ];

    public static string DedupeKeyOf(long jobId) => "job:" + jobId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The time zone the editor starts with: this computer's.</summary>
    public static string DefaultTimeZone => TimeZoneInfo.Local.Id;

    /// <summary>
    /// Cleans a job (trims, collapses the cron's spaces, fills an empty time zone with this computer's) and checks every rule against the agent's
    /// workspaces. Errors are sentences the owner can act on; none means <paramref name="normalized"/> is ready to save.
    /// </summary>
    public static IReadOnlyList<string> Normalize(AgentJobSettings input, IReadOnlyCollection<string> agentWorkspaces, DateTimeOffset now, out AgentJobSettings normalized)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(agentWorkspaces);
        var errors = new List<string>();

        var name = new string((input.Name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length == 0)
        {
            errors.Add("Give the job a name, such as nightly-memory-pass.");
        }
        else if (name.Length > MaxNameLength)
        {
            errors.Add($"A job's name can be at most {MaxNameLength} characters.");
        }

        var cron = string.IsNullOrWhiteSpace(input.Cron) ? null : Spaces().Replace(input.Cron.Trim(), " ");
        var every = input.EveryMinutes;
        var zoneId = string.IsNullOrWhiteSpace(input.TimeZone) ? DefaultTimeZone : input.TimeZone.Trim();
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out _))
        {
            // An interval ignores the zone, and the editor hides its field then: a leftover from the other kind must not block the save.
            if (cron is null && every is not null)
            {
                zoneId = DefaultTimeZone;
            }
            else
            {
                errors.Add($"'{zoneId}' is not a time zone this computer knows, such as Asia/Calcutta or UTC.");
            }
        }

        if (cron is null == every is null)
        {
            errors.Add("Choose one schedule: a cron expression or every so many minutes.");
        }
        else if (every is { } minutes && minutes is < MinMinutes or > MaxEveryMinutes)
        {
            errors.Add($"Choose from {MinMinutes} minutes to a week ({MaxEveryMinutes:N0} minutes).");
        }
        else if (cron is not null)
        {
            errors.AddRange(CronErrors(cron, zoneId, now));
        }

        var prompt = (input.Prompt ?? string.Empty).Trim();
        if (AgentRules.PromptError(prompt) is { } promptError)
        {
            errors.Add("Job task: " + promptError);
        }

        var workspace = string.IsNullOrWhiteSpace(input.Workspace) ? null : input.Workspace.Trim();
        if (workspace is not null && (workspace == "*" || !AgentRules.AllowsWorkspace(agentWorkspaces, workspace)))
        {
            errors.Add($"The job's workspace '{workspace}' is not one of the agent's workspaces.");
        }

        normalized = new AgentJobSettings(name, cron, cron is null ? every : null, zoneId, prompt, workspace, input.Enabled);
        return errors;
    }

    /// <summary>When the job queues its task next, strictly after <paramref name="after"/>, in UTC; null when the schedule never fires again or cannot be read.</summary>
    public static DateTimeOffset? NextRun(AgentJobSettings settings, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.EveryMinutes is { } minutes and > 0)
        {
            return after.ToUniversalTime().AddMinutes(minutes);
        }

        if (settings.Cron is null || !TryParse(settings.Cron, out var expression) || !TimeZoneInfo.TryFindSystemTimeZoneById(settings.TimeZone, out var zone))
        {
            return null;
        }

        return expression.GetNextOccurrence(after, zone, inclusive: false)?.ToUniversalTime();
    }

    /// <summary>The next <paramref name="count"/> runs after <paramref name="after"/>, for the editor's preview.</summary>
    public static IReadOnlyList<DateTimeOffset> Upcoming(AgentJobSettings settings, DateTimeOffset after, int count)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var runs = new List<DateTimeOffset>(count);
        var from = after;
        while (runs.Count < count && NextRun(settings, from) is { } next)
        {
            runs.Add(next);
            from = next;
        }

        return runs;
    }

    /// <summary>Whether the job should queue its task now: it is on, its agent is on, and its next run has come.</summary>
    public static bool IsDue(AgentJob job, bool agentEnabled, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);
        return agentEnabled && job.Settings.Enabled && job.NextRunUtc is { } next && next <= now;
    }

    /// <summary>
    /// The tasks a due job queues. A job that names its workspace, or any job of the owner's own agent, queues one task as it is. A job of one of
    /// Waymark's agents that names none (as the manifests ship them) queues one task per workspace that lets Waymark's agents in and that the
    /// agent's own list allows, with {workspace} in the prompt replaced, each with its own dedupe key so the workspaces never wait on each other's
    /// last run.
    /// </summary>
    public static IReadOnlyList<NewAgentTask> TasksOf(AgentJob job, AgentDefinition agent, IReadOnlyList<Workspaces.Workspace> workspaces)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(workspaces);
        if (!agent.IsBuiltIn || job.Settings.Workspace is not null)
        {
            return [new NewAgentTask(agent.Id, job.Settings.Prompt, job.Settings.Workspace, AgentTaskSources.Schedule, job.DedupeKey, AgentPriorities.Job, JobId: job.Id)];
        }

        return [.. workspaces
            .Where(workspace => BuiltInAgents.WorksIn(workspace) && AgentRules.AllowsWorkspace(agent.Settings.Workspaces, workspace.Name))
            .OrderBy(workspace => workspace.Name, StringComparer.OrdinalIgnoreCase)
            .Select(workspace => new NewAgentTask(
                agent.Id,
                job.Settings.Prompt.Replace(BuiltInAgents.WorkspacePlaceholder, workspace.Name, StringComparison.Ordinal),
                workspace.Name,
                AgentTaskSources.Schedule,
                job.DedupeKey + ":" + workspace.Name.ToLowerInvariant(),
                AgentPriorities.Job,
                JobId: job.Id))];
    }

    /// <summary>The schedule in a few words: "Every 2 hours", "0 9 * * 1-5 (Asia/Calcutta)".</summary>
    public static string Describe(AgentJobSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.EveryMinutes is { } minutes)
        {
            return minutes switch
            {
                1 => "Every minute",
                _ when minutes % 1440 == 0 => minutes == 1440 ? "Every day" : $"Every {minutes / 1440} days",
                _ when minutes % 60 == 0 => minutes == 60 ? "Every hour" : $"Every {minutes / 60} hours",
                _ => $"Every {minutes} minutes",
            };
        }

        var preset = CronPresets.FirstOrDefault(p => string.Equals(p.Cron, settings.Cron, StringComparison.Ordinal)).Label;
        return $"{preset ?? settings.Cron} ({settings.TimeZone})";
    }

    /// <summary>
    /// The schedule as a chip: "02:00 daily", "Weekdays 09:00", "Mon 08:00", "Every 15 min", "Hourly", "Every 4 h". A schedule that does not fit
    /// one of these shapes falls back to <see cref="Describe"/>.
    /// </summary>
    public static string ShortDescribe(AgentJobSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.EveryMinutes is { } minutes)
        {
            return minutes switch
            {
                1440 => "Daily",
                60 => "Hourly",
                _ when minutes % 1440 == 0 => $"Every {minutes / 1440} d",
                _ when minutes % 60 == 0 => $"Every {minutes / 60} h",
                _ => $"Every {minutes} min",
            };
        }

        var fields = (settings.Cron ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5 || fields[2] != "*" || fields[3] != "*")
        {
            return Describe(settings);
        }

        var (minute, hour, weekday) = (fields[0], fields[1], fields[4]);
        if (hour == "*" && weekday == "*")
        {
            if (minute.StartsWith("*/", StringComparison.Ordinal) && int.TryParse(minute.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var everyMinutes))
            {
                return $"Every {everyMinutes} min";
            }

            return minute == "0" ? "Hourly" : Describe(settings);
        }

        if (minute == "0" && weekday == "*" && hour.StartsWith("*/", StringComparison.Ordinal)
            && int.TryParse(hour.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var everyHours))
        {
            return $"Every {everyHours} h";
        }

        if (!int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m > 59
            || !int.TryParse(hour, NumberStyles.None, CultureInfo.InvariantCulture, out var h) || h > 23)
        {
            return Describe(settings);
        }

        var at = string.Create(CultureInfo.InvariantCulture, $"{h:00}:{m:00}");
        return weekday switch
        {
            "*" => $"{at} daily",
            "1-5" => $"Weekdays {at}",
            "0,6" or "6,0" => $"Weekends {at}",
            _ when int.TryParse(weekday, NumberStyles.None, CultureInfo.InvariantCulture, out var day) && day <= 7 => $"{DayNames[day % 7]} {at}",
            _ => Describe(settings),
        };
    }

    private static readonly string[] DayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    private static IEnumerable<string> CronErrors(string cron, string zoneId, DateTimeOffset now)
    {
        if (cron.Length > MaxCronLength)
        {
            yield return $"A cron expression can be at most {MaxCronLength} characters.";
            yield break;
        }

        if (!cron.StartsWith('@') && cron.Split(' ').Length != 5)
        {
            yield return "A cron expression has five fields: minute hour day-of-month month day-of-week, such as 0 9 * * 1-5.";
            yield break;
        }

        if (!TryParse(cron, out var expression))
        {
            yield return $"'{cron}' is not a cron expression Waymark can read. Example: 0 9 * * 1-5 runs at 09:00 on weekdays.";
            yield break;
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
        {
            yield break;
        }

        var previous = expression.GetNextOccurrence(now, zone, inclusive: false);
        if (previous is null)
        {
            yield return $"'{cron}' never runs (no such date). Check the day and month fields.";
            yield break;
        }

        for (var i = 0; i < GapSamples; i++)
        {
            var next = expression.GetNextOccurrence(previous.Value, zone, inclusive: false);
            if (next is null)
            {
                yield break;
            }

            if (next.Value - previous.Value < TimeSpan.FromMinutes(MinMinutes))
            {
                yield return $"'{cron}' runs more often than every {MinMinutes} minutes. Agents cost tokens on every run; choose a calmer schedule.";
                yield break;
            }

            previous = next;
        }
    }

    private static bool TryParse(string cron, out CronExpression expression)
    {
        var parsed = CronExpression.TryParse(cron, CronFormat.Standard, out var found);
        expression = found!;
        return parsed && found is not null;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
