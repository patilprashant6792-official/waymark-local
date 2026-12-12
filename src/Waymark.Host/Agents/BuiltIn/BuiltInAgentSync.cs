using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Events;

namespace Waymark.Host.Agents.BuiltIn;

/// <summary>What the last sync did, and what kept a built-in agent out, for the Agents page.</summary>
public sealed record BuiltInSyncReport(string Source, int Created, int Updated, int Retired, IReadOnlyList<string> Problems, DateTimeOffset AtUtc)
{
    public static BuiltInSyncReport None { get; } = new(BuiltInAgentCatalogProvider.EmbeddedSource, 0, 0, 0, [], DateTimeOffset.MinValue);

    public bool Changed => Created + Updated + Retired > 0;
}

/// <summary>
/// Brings the saved built-in agents in line with the catalog, at every start. New ones are created switched off; what a manifest owns replaces
/// the saved fields; the owner's dials stay; one no longer shipped is switched off and marked retired. Then the agents they call (by name in
/// the manifest, by id when saved) and their jobs. Every change is audited. It never throws: a failure is logged and reported.
/// </summary>
public sealed class BuiltInAgentSync(
    IAgentStore agents,
    IAgentJobStore jobs,
    BuiltInAgentCatalogProvider catalogs,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    ILogger<BuiltInAgentSync> logger)
{
    /// <summary>Who the audit trail and the saved rows name as having made these changes.</summary>
    public const string Actor = "waymark";

    private volatile BuiltInSyncReport _last = BuiltInSyncReport.None;

    public BuiltInSyncReport Last => _last;

    public async Task<BuiltInSyncReport> SyncAsync(CancellationToken ct)
    {
        var catalog = catalogs.Load();
        var now = time.GetUtcNow();
        if (!catalog.IsValid)
        {
            return _last = new BuiltInSyncReport(catalog.Source, 0, 0, 0, catalog.Errors, now);
        }

        try
        {
            var report = await ApplyAsync(catalog, now, ct);
            if (report.Changed)
            {
                await AuditAsync(report, ct);
                await events.PublishAsync(new AgentsChanged(null));
            }

            return _last = report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The built-in agents could not be synced");
            return _last = new BuiltInSyncReport(catalog.Source, 0, 0, 0, ["The built-in agents could not be brought up to date: " + ex.Message], now);
        }
    }

    private async Task<BuiltInSyncReport> ApplyAsync(BuiltInCatalog catalog, DateTimeOffset now, CancellationToken ct)
    {
        var problems = new List<string>();
        int created = 0, updated = 0, retired = 0;
        var saved = await agents.ListAsync(ct);
        var byId = saved.ToDictionary(agent => agent.Id);

        foreach (var plan in BuiltInSync.PlanAgents(catalog, saved))
        {
            switch (plan.Change)
            {
                case BuiltInChange.Create:
                {
                    var manifest = plan.Manifest!;
                    var settings = BuiltInAgents.ToSettings(manifest, BuiltInAgents.DefaultDials(manifest), []);
                    if (await agents.SaveBuiltInAsync(null, settings, new BuiltInAgentInfo(plan.Id, manifest.Version, false), Actor, now, ct) is null)
                    {
                        problems.Add($"{plan.Id} could not be created: its name is taken.");
                    }
                    else
                    {
                        created++;
                    }

                    break;
                }

                case BuiltInChange.Update:
                {
                    var manifest = plan.Manifest!;
                    var existing = byId[plan.AgentId!.Value];
                    var settings = BuiltInAgents.ToSettings(manifest, BuiltInAgents.DialsOf(existing.Settings), existing.Settings.Delegates);
                    if (await agents.SaveBuiltInAsync(existing.Id, settings, new BuiltInAgentInfo(plan.Id, manifest.Version, false), Actor, now, ct) is null)
                    {
                        problems.Add($"{plan.Id} could not be updated.");
                    }
                    else
                    {
                        updated++;
                    }

                    break;
                }

                case BuiltInChange.Retire:
                {
                    var existing = byId[plan.AgentId!.Value];
                    var info = existing.BuiltIn! with { Retired = true };
                    if (await agents.SaveBuiltInAsync(existing.Id, existing.Settings with { Enabled = false }, info, Actor, now, ct) is not null)
                    {
                        retired++;
                    }

                    break;
                }

                case BuiltInChange.Conflict:
                    problems.Add(plan.Reason ?? $"{plan.Id} conflicts with one of your agents.");
                    break;
            }
        }

        // The agents they call, now that every built-in has an id.
        var builtIns = (await agents.ListAsync(ct)).Where(agent => agent.BuiltIn is { Retired: false }).ToDictionary(agent => agent.BuiltIn!.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in catalog.Agents)
        {
            if (!builtIns.TryGetValue(manifest.Id.Trim(), out var agent))
            {
                continue;
            }

            var calls = BuiltInSync.ResolveCalls(manifest, name => builtIns.TryGetValue(name, out var target) ? target.Id : null);
            if (!agent.Settings.Delegates.ToHashSet().SetEquals(calls))
            {
                await agents.SaveBuiltInAsync(agent.Id, agent.Settings with { Delegates = calls }, agent.BuiltIn!, Actor, now, ct);
            }

            await SyncJobsAsync(agent, manifest, now, ct);
        }

        return new BuiltInSyncReport(catalog.Source, created, updated, retired, problems, now);
    }

    private async Task SyncJobsAsync(AgentDefinition agent, BuiltInAgentManifest manifest, DateTimeOffset now, CancellationToken ct)
    {
        var saved = await jobs.ListAsync(agent.Id, ct);
        foreach (var plan in BuiltInSync.PlanJobs(manifest, saved, AgentJobRules.DefaultTimeZone, now))
        {
            switch (plan.Change)
            {
                case BuiltInJobChange.Create:
                    await jobs.CreateBuiltInAsync(agent.Id, plan.Settings!, AgentJobRules.NextRun(plan.Settings!, now), Actor, now, ct);
                    break;
                case BuiltInJobChange.Update:
                    await jobs.UpdateAsync(plan.JobId!.Value, plan.Settings!, AgentJobRules.NextRun(plan.Settings!, now), Actor, now, ct);
                    break;
                case BuiltInJobChange.Delete:
                    await jobs.DeleteAsync(plan.JobId!.Value, ct);
                    break;
            }
        }
    }

    private async Task AuditAsync(BuiltInSyncReport report, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(
                AuditEntries.Create(time, AuditCategory.Config, "agent.builtin.synced", Actor, report.Source, AuditOutcome.Ok, $"created {report.Created}, updated {report.Updated}, retired {report.Retired}"),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for the built-in agent sync");
        }
    }
}

/// <summary>Runs the sync once when Waymark starts, after the database is ready and before agents take work.</summary>
public sealed class BuiltInAgentStartup(BuiltInAgentSync sync) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => sync.SyncAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
