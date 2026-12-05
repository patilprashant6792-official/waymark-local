using System.Globalization;
using Waymark.Core.Audit;
using Waymark.Core.Commands;
using Waymark.Core.Security;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Ui;

/// <summary>The periods the Stats page offers. Each starts at local midnight: today, the last 7 days, the last 30 days (today included).</summary>
public enum StatsPeriod
{
    Today,
    Week,
    Month,
}

/// <summary>One bar of the token chart: an hour of today, or a day of the period, in the owner's time.</summary>
public sealed record UsageBar(DateTimeOffset StartLocal, string Label, ToolUsage Usage);

public sealed record KindCount(string Kind, int Count);

/// <summary>Where secrets keep showing up: what was read (or the tool, when the call named nothing) in which workspace.</summary>
public sealed record SecretSource(string Source, string? Workspace, int Calls, int Hidden, DateTimeOffset LastUtc);

/// <summary>
/// One row of the exposure ledger: a call whose result had secrets hidden (<see cref="CallId"/> opens it), or a row of the old ledger written before
/// calls kept this themselves (no call to open).
/// </summary>
public sealed record LedgerRow(long Id, DateTimeOffset AtUtc, string Tool, string? Workspace, string? Source, IReadOnlyList<RedactionFinding> Findings, long? CallId);

public sealed record WorkspaceRow(string Name, ToolUsage Usage, int Refused, int Hidden, DateTimeOffset LastUtc, long? WorkspaceId);

/// <summary>One package looked up in the period: its ecosystem, id and the versions asked for, how often, from which workspaces.</summary>
public sealed record PackageRow(string Ecosystem, string Id, IReadOnlyList<string> Versions, int Calls, DateTimeOffset LastUtc, IReadOnlyList<string> Workspaces);

/// <summary>How far the hidden secrets reached in a period: the calls whose result had at least one secret hidden, and when the last one was.</summary>
public sealed record SecretReach(int Calls, DateTimeOffset? LastUtc);

public sealed record StatsSnapshot(
    StatsPeriod Period,
    DateTimeOffset SinceUtc,
    ToolUsage Usage,
    IReadOnlyList<UsageBar> Bars,
    IReadOnlyList<ToolUsageByTool> ByTool,
    StoredAuditEntry? Largest,
    DecisionCounts Decisions,
    int HeldNow,
    int SecretsHidden,
    SecretReach Reach,
    IReadOnlyList<KindCount> ByKind,
    IReadOnlyList<SecretSource> Sources,
    IReadOnlyList<LedgerRow> Ledger,
    IReadOnlyList<WorkspaceRow> Workspaces,
    IReadOnlyList<PackageRow> Packages);

/// <summary>
/// The figures of the Stats page for one period, read from the audit trail: tokens sent to the AI (per hour or day, per tool, the largest call), the
/// owner's decisions, the secrets hidden (by kind, by source, and the ledger) and the use per workspace and per package.
/// </summary>
public sealed class StatsService(IAuditStore audit, ICommandRuns runs, IWorkspaceService workspaces, TimeProvider time)
{
    public const int TopTools = 10;
    public const int TopSources = 8;
    public const int LedgerRows = 50;
    public const int MaxRows = 50;

    public async Task<StatsSnapshot> LoadAsync(StatsPeriod period, CancellationToken ct)
    {
        var zone = time.LocalTimeZone;
        var now = time.GetUtcNow();
        var since = SinceOf(period, now, zone);

        var usage = await audit.UsageAsync(since, ct);
        var slots = await audit.UsageBySlotAsync(since, ct);
        var byTool = await audit.UsageByToolAsync(since, TopTools, ct);
        var largest = await audit.LargestCallAsync(since, ct);
        var decisions = await audit.DecisionCountsAsync(since, ct);
        var held = (await runs.ListPendingAsync(ct)).Count;
        var groups = await audit.RedactionGroupsAsync(since, ct);
        var ledger = await audit.RedactionsAsync(since, LedgerRows, ct);
        var targets = await audit.UsageByTargetAsync(since, MaxRows, ct);
        var packages = await audit.SourcesAsync("pkg_", since, MaxRows, ct);
        var known = (await workspaces.ListAsync(ct)).GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var kinds = KindsOf(groups);
        return new StatsSnapshot(
            period,
            since,
            usage,
            Fold(slots, period, now, zone),
            byTool,
            largest,
            decisions,
            held,
            kinds.Sum(kind => kind.Count),
            ReachOf(groups),
            kinds,
            SourcesOf(groups, TopSources),
            ledger.Select(LedgerRowOf).ToList(),
            targets.Select(t => new WorkspaceRow(t.Target, t.Usage, t.Refused, t.Hidden, t.LastUtc, known.TryGetValue(t.Target, out var id) ? id : (long?)null)).ToList(),
            PackagesOf(packages));
    }

    /// <summary>Local midnight of the first day of the period, as UTC.</summary>
    public static DateTimeOffset SinceOf(StatsPeriod period, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var days = period switch
        {
            StatsPeriod.Week => 6,
            StatsPeriod.Month => 29,
            _ => 0,
        };
        var localDate = TimeZoneInfo.ConvertTime(nowUtc, zone).Date.AddDays(-days);
        return LocalStart(localDate, zone);
    }

    /// <summary>
    /// The chart's bars: the 24 hours of today, or one bar per day of the period, every bar present (empty ones at zero) so the time axis is even.
    /// A slot belongs to the bar its start falls in, in the owner's time.
    /// </summary>
    public static IReadOnlyList<UsageBar> Fold(IReadOnlyList<UsageSlot> slots, StatsPeriod period, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(zone);
        var today = TimeZoneInfo.ConvertTime(nowUtc, zone).Date;
        var byDay = period != StatsPeriod.Today;
        var count = period switch
        {
            StatsPeriod.Week => 7,
            StatsPeriod.Month => 30,
            _ => 24,
        };
        var first = byDay ? today.AddDays(1 - count) : today;
        var calls = new int[count];
        var tokens = new long[count];
        foreach (var slot in slots)
        {
            var local = TimeZoneInfo.ConvertTime(slot.StartUtc, zone).DateTime;
            var index = byDay ? (int)(local.Date - first).TotalDays : (local.Date == today ? local.Hour : -1);
            if (index < 0 || index >= count)
            {
                continue;
            }

            calls[index] += slot.Usage.Calls;
            tokens[index] += slot.Usage.Tokens;
        }

        var bars = new List<UsageBar>(count);
        for (var i = 0; i < count; i++)
        {
            var start = byDay ? first.AddDays(i) : today.AddHours(i);
            var label = byDay
                ? start.ToString(count > 7 ? "d MMM" : "ddd d", CultureInfo.CurrentCulture)
                : start.ToString("HH", CultureInfo.InvariantCulture);
            bars.Add(new UsageBar(new DateTimeOffset(start, zone.GetUtcOffset(start)), label, new ToolUsage(calls[i], tokens[i])));
        }

        return bars;
    }

    /// <summary>Secrets hidden per kind across the groups, the most first. An unfinished check is not a secret and is left out.</summary>
    public static IReadOnlyList<KindCount> KindsOf(IReadOnlyList<RedactionGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var finding in RedactionSummary.Hidden(RedactionSummary.Parse(group.Kinds)))
            {
                totals[finding.Kind] = totals.GetValueOrDefault(finding.Kind) + (finding.Count * group.Calls);
            }
        }

        return totals.Select(pair => new KindCount(pair.Key, pair.Value)).OrderByDescending(k => k.Count).ThenBy(k => k.Kind, StringComparer.Ordinal).ToList();
    }

    /// <summary>The calls whose result had a secret hidden, and the latest of them. An unfinished check is not a secret and is left out, as in KindsOf.</summary>
    public static SecretReach ReachOf(IReadOnlyList<RedactionGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var hiding = groups.Where(g => RedactionSummary.Count(RedactionSummary.Parse(g.Kinds)) > 0).ToList();
        return new SecretReach(hiding.Sum(g => g.Calls), hiding.Count == 0 ? null : hiding.Max(g => g.LastUtc));
    }

    /// <summary>The sources that hid the most secrets: what the call read, or the tool when it read nothing named.</summary>
    public static IReadOnlyList<SecretSource> SourcesOf(IReadOnlyList<RedactionGroup> groups, int top)
    {
        ArgumentNullException.ThrowIfNull(groups);
        return groups
            .GroupBy(g => (Source: g.Source ?? g.Tool, g.Target))
            .Select(group => new SecretSource(
                group.Key.Source,
                group.Key.Target,
                group.Sum(g => g.Calls),
                group.Sum(g => RedactionSummary.Count(RedactionSummary.Parse(g.Kinds)) * g.Calls),
                group.Max(g => g.LastUtc)))
            .Where(source => source.Hidden > 0)
            .OrderByDescending(source => source.Hidden)
            .ThenByDescending(source => source.LastUtc)
            .Take(top)
            .ToList();
    }

    /// <summary>A ledger row from a call (the tool is its action) or from the old ledger (the tool is in the target and the kinds in the arguments).</summary>
    public static LedgerRow LedgerRowOf(StoredAuditEntry row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var entry = row.Entry;
        return entry.Category == AuditCategory.Tool
            ? new LedgerRow(row.Id, entry.TimestampUtc, entry.Action, entry.Target, entry.Source, RedactionSummary.Hidden(RedactionSummary.Parse(entry.RedactedKinds)), row.Id)
            : new LedgerRow(row.Id, entry.TimestampUtc, entry.Target ?? "unknown tool", null, null, RedactionSummary.Hidden(RedactionSummary.Parse(entry.ArgsRedacted)), null);
    }

    /// <summary>Package lookups grouped by package: 'nuget:Polly@8.4.0' and 'nuget:Polly@latest' are one row with two versions.</summary>
    public static IReadOnlyList<PackageRow> PackagesOf(IReadOnlyList<SourceUsage> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources
            .Select(source => (Parsed: ParsePackage(source.Source), Usage: source))
            .Where(item => item.Parsed is not null)
            .GroupBy(item => (item.Parsed!.Value.Ecosystem, Id: item.Parsed!.Value.Id.ToLowerInvariant()))
            .Select(group => new PackageRow(
                group.Key.Ecosystem,
                group.First().Parsed!.Value.Id,
                group.Select(item => item.Parsed!.Value.Version).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                group.Sum(item => item.Usage.Calls),
                group.Max(item => item.Usage.LastUtc),
                group.SelectMany(item => item.Usage.Targets).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderByDescending(row => row.Calls)
            .ThenByDescending(row => row.LastUtc)
            .ToList();
    }

    /// <summary>'ecosystem:id@version' as the package tools write it; null for anything else. A scoped npm id keeps its leading '@'.</summary>
    public static (string Ecosystem, string Id, string Version)? ParsePackage(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        var colon = source.IndexOf(':', StringComparison.Ordinal);
        var at = source.LastIndexOf('@');
        if (colon <= 0 || at <= colon + 1 || at == source.Length - 1)
        {
            return null;
        }

        return (source[..colon], source[(colon + 1)..at], source[(at + 1)..]);
    }

    // Local midnight of a date as an instant. A midnight skipped by a clock change starts an hour later.
    private static DateTimeOffset LocalStart(DateTime localDate, TimeZoneInfo zone)
    {
        var start = DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(start))
        {
            start = start.AddMinutes(15);
        }

        return new DateTimeOffset(start, zone.GetUtcOffset(start)).ToUniversalTime();
    }
}
