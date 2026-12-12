using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentJobStoreTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = T1.AddHours(1);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Setup(TestDatabase Db, AgentStore Agents, AgentJobStore Jobs, long First, long Second) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Setup> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var first = (await agents.CreateAsync(AgentSamples.Settings(name: "first"), "owner", T1, _ct))!.Id;
        var second = (await agents.CreateAsync(AgentSamples.Settings(name: "second"), "owner", T1, _ct))!.Id;
        return new Setup(db, agents, new AgentJobStore(db.Connections, db.Writes), first, second);
    }

    [Fact]
    public async Task CreateKeepsEverySettingAndTheFirstRun()
    {
        await using var s = await CreateAsync();
        var settings = AgentSamples.Job(name: "weekday", cron: "0 9 * * 1-5", timeZone: "Asia/Kolkata", prompt: "Check.", workspace: "Shop", enabled: false);

        var job = (await s.Jobs.CreateAsync(s.First, settings, T2, "owner", T1, _ct))!;

        Assert.Equal(settings, job.Settings);
        Assert.Equal((s.First, (DateTimeOffset?)null, (DateTimeOffset?)T2, T1, T1, "owner"), (job.AgentId, job.LastRunUtc, job.NextRunUtc, job.CreatedUtc, job.UpdatedUtc, job.ChangedBy));
        Assert.Equal(job, await s.Jobs.GetAsync(job.Id, _ct));
    }

    [Fact]
    public async Task AnIntervalJobKeepsItsMinutes()
    {
        await using var s = await CreateAsync();

        var job = (await s.Jobs.CreateAsync(s.First, AgentSamples.Job(cron: null, every: 90), null, "owner", T1, _ct))!;

        Assert.Null(job.Settings.Cron);
        Assert.Equal(90, job.Settings.EveryMinutes);
        Assert.Null(job.NextRunUtc);
    }

    [Fact]
    public async Task AJobForAMissingAgentIsNotCreated()
    {
        await using var s = await CreateAsync();

        Assert.Null(await s.Jobs.CreateAsync(999, AgentSamples.Job(), T2, "owner", T1, _ct));
    }

    [Fact]
    public async Task UpdateReplacesTheSettingsAndTheNextRunAndKeepsTheLastRun()
    {
        await using var s = await CreateAsync();
        var job = (await s.Jobs.CreateAsync(s.First, AgentSamples.Job(), T2, "owner", T1, _ct))!;
        await s.Jobs.MarkRunAsync(job.Id, T1, T2, _ct);

        var updated = (await s.Jobs.UpdateAsync(job.Id, AgentSamples.Job(name: "renamed", cron: null, every: 30), T2.AddHours(1), "admin", T2, _ct))!;

        Assert.Equal("renamed", updated.Settings.Name);
        Assert.Equal(30, updated.Settings.EveryMinutes);
        Assert.Equal(T2.AddHours(1), updated.NextRunUtc);
        Assert.Equal(T1, updated.LastRunUtc);
        Assert.Equal((T1, T2, "admin"), (updated.CreatedUtc, updated.UpdatedUtc, updated.ChangedBy));
        Assert.Null(await s.Jobs.UpdateAsync(999, AgentSamples.Job(), null, "admin", T2, _ct));
    }

    [Fact]
    public async Task ListIsPerAgentOrEveryJobByAgentThenName()
    {
        await using var s = await CreateAsync();
        await s.Jobs.CreateAsync(s.Second, AgentSamples.Job(name: "b"), T2, "owner", T1, _ct);
        await s.Jobs.CreateAsync(s.First, AgentSamples.Job(name: "z"), T2, "owner", T1, _ct);
        await s.Jobs.CreateAsync(s.First, AgentSamples.Job(name: "a"), T2, "owner", T1, _ct);

        Assert.Equal(["a", "z", "b"], (await s.Jobs.ListAsync(null, _ct)).Select(job => job.Settings.Name));
        Assert.Equal(["a", "z"], (await s.Jobs.ListAsync(s.First, _ct)).Select(job => job.Settings.Name));
        Assert.Empty(await s.Jobs.ListAsync(999, _ct));
    }

    [Fact]
    public async Task DueListsOnlyJobsThatAreOnAndWhoseTimeCameOldestFirst()
    {
        await using var s = await CreateAsync();
        var later = (await s.Jobs.CreateAsync(s.First, AgentSamples.Job(name: "later"), T1.AddMinutes(30), "owner", T1, _ct))!;
        var earlier = (await s.Jobs.CreateAsync(s.Second, AgentSamples.Job(name: "earlier"), T1.AddMinutes(10), "owner", T1, _ct))!;
        await s.Jobs.CreateAsync(s.First, AgentSamples.Job(name: "off", enabled: false), T1, "owner", T1, _ct);
        await s.Jobs.CreateAsync(s.First, AgentSamples.Job(name: "never"), null, "owner", T1, _ct);
        await s.Jobs.CreateAsync(s.First, AgentSamples.Job(name: "future"), T2, "owner", T1, _ct);

        var due = await s.Jobs.ListDueAsync(T1.AddMinutes(30), 10, _ct);

        Assert.Equal([earlier.Id, later.Id], due.Select(job => job.Id));
        Assert.Single(await s.Jobs.ListDueAsync(T1.AddMinutes(30), 1, _ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Jobs.ListDueAsync(T1, 0, _ct));
    }

    [Fact]
    public async Task MarkRunRecordsTheRunAndMovesTheNextOne()
    {
        await using var s = await CreateAsync();
        var job = (await s.Jobs.CreateAsync(s.First, AgentSamples.Job(), T1, "owner", T1, _ct))!;

        Assert.True(await s.Jobs.MarkRunAsync(job.Id, T1, T2, _ct));
        var read = (await s.Jobs.GetAsync(job.Id, _ct))!;
        Assert.Equal((T1, T2), (read.LastRunUtc!.Value, read.NextRunUtc!.Value));

        Assert.True(await s.Jobs.MarkRunAsync(job.Id, T2, null, _ct));
        Assert.Null((await s.Jobs.GetAsync(job.Id, _ct))!.NextRunUtc);
        Assert.False(await s.Jobs.MarkRunAsync(999, T2, T2, _ct));
    }

    [Fact]
    public async Task DeletingAJobOrItsAgentRemovesIt()
    {
        await using var s = await CreateAsync();
        var job = (await s.Jobs.CreateAsync(s.First, AgentSamples.Job(), T2, "owner", T1, _ct))!;
        await s.Jobs.CreateAsync(s.Second, AgentSamples.Job(), T2, "owner", T1, _ct);

        Assert.True(await s.Jobs.DeleteAsync(job.Id, _ct));
        Assert.False(await s.Jobs.DeleteAsync(job.Id, _ct));
        Assert.True(await s.Agents.DeleteAsync(s.Second, _ct));

        Assert.Equal(0, await s.Db.CountAsync("agent_jobs", _ct));
    }
}
