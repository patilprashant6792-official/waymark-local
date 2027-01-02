using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;

namespace Waymark.Host.Agents.Pricing;

/// <summary>
/// What the agents cost in dollars: it prices every request when it is made, prices later what ran before its price was known, and reads the sums back.
/// Limits stay in tokens; nothing here stops an agent, and a run never waits for a price.
/// </summary>
public sealed class AgentSpending(
    IAgentCostStore costs,
    ModelPriceCatalog prices,
    IAgentProviders providers,
    IAuditStore audit,
    IEventBus events,
    AgentOptions options,
    TimeProvider time,
    ILogger<AgentSpending> logger)
{
    /// <summary>The days that say what an agent usually costs.</summary>
    public const int UsualDays = 7;

    /// <summary>Whether Waymark may ask for prices (Waymark:Agents:ReadPrices).</summary>
    public bool ReadsPrices => options.ReadPrices;

    /// <summary>
    /// Keeps what a reply cost, each request at its own price. Nothing that goes wrong here may end the run it belongs to: it is logged, and the tokens
    /// are on the task all the same.
    /// </summary>
    public async Task RecordAsync(AgentTask task, string provider, string model, IReadOnlyList<AgentUsage> requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(requests);
        try
        {
            var usage = requests.Aggregate(AgentUsage.Zero, (sum, request) => sum.Add(request));
            if (usage.Total == 0)
            {
                return;
            }

            var price = (await prices.GetAsync(provider, ct).ConfigureAwait(false)).Find(model);
            var cost = price is null ? AgentCostParts.Zero : requests.Aggregate(AgentCostParts.Zero, (sum, request) => sum.Add(price.CostOf(request)));
            var now = time.GetUtcNow();
            await costs.AddAsync(
                new NewAgentCost(task.Id, task.StartedUtc ?? now, task.AgentId, task.AgentName, provider, model, price is null ? AgentCostState.None : AgentCostState.Live, usage, cost, requests.Count),
                now,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "What agent task {TaskId} just cost could not be kept", task.Id);
        }
    }

    /// <summary>What the agents cost on these days of the owner's calendar, both included.</summary>
    public Task<IReadOnlyList<AgentCostEntry>> ListAsync(DateOnly from, DateOnly to, long? agentId, CancellationToken ct) =>
        costs.ListAsync(StartOf(from), StartOf(to.AddDays(1)), agentId, ct);

    /// <summary>What was paid for in one task, its interrupted starts included.</summary>
    public Task<IReadOnlyList<AgentCostEntry>> ListByTaskAsync(long taskId, CancellationToken ct) => costs.ListByTaskAsync(taskId, ct);

    /// <summary>Today in the owner's calendar.</summary>
    public DateOnly Today => DateOnly.FromDateTime(time.GetLocalNow().DateTime);

    public DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, time.LocalTimeZone).DateTime);

    public Task<ModelPriceList> PricesAsync(string provider, CancellationToken ct) => prices.GetAsync(provider, ct);

    /// <summary>Everybody whose prices can be read.</summary>
    public IReadOnlyList<IAgentModelProvider> Priced => [.. providers.All.Where(provider => prices.HasSource(provider.Id))];

    /// <summary>Reads the prices again, and prices what had none. Pages hear of it when something they show is different.</summary>
    public async Task<ModelPriceList> RefreshPricesAsync(string provider, bool force, CancellationToken ct)
    {
        var before = await prices.GetAsync(provider, ct).ConfigureAwait(false);
        var after = ReadsPrices ? await prices.RefreshAsync(provider, force, ct).ConfigureAwait(false) : before;
        var estimated = await EstimateAsync(after, ct).ConfigureAwait(false);
        if (estimated > 0 || before.Problem != after.Problem || !before.Listed.SequenceEqual(after.Listed))
        {
            await events.PublishAsync(new ModelPricesChanged(provider)).ConfigureAwait(false);
        }

        return after;
    }

    /// <summary>The owner says what a model costs that no price list has; null takes that back. What already ran on it is priced at once.</summary>
    public async Task<ModelPriceList> SetPriceAsync(string provider, string model, ModelRates? rates, CancellationToken ct)
    {
        var list = await prices.SetOwnAsync(provider, model, rates, AuthDefaults.AdminActor, ct).ConfigureAwait(false);
        await AuditAsync(rates is null ? "agent.price.cleared" : "agent.price.set", $"{provider}/{model}", rates?.ToString(), ct).ConfigureAwait(false);
        await EstimateAsync(list, ct).ConfigureAwait(false);
        await events.PublishAsync(new ModelPricesChanged(provider)).ConfigureAwait(false);
        return list;
    }

    private async Task<int> EstimateAsync(ModelPriceList list, CancellationToken ct)
    {
        var priced = 0;
        foreach (var model in await costs.UnpricedAsync(ct).ConfigureAwait(false))
        {
            if (string.Equals(model.Provider, list.Provider, StringComparison.OrdinalIgnoreCase) && list.Find(model.Model) is { } price)
            {
                // How long each request was is not known any more, so the ordinary price is the best guess.
                priced += await costs.EstimateAsync(model, price.Rates, time.GetUtcNow(), ct).ConfigureAwait(false);
            }
        }

        if (priced > 0)
        {
            logger.LogInformation("Priced {Runs} earlier agent runs of {Provider} from their tokens", priced, list.Provider);
        }

        return priced;
    }

    // Local midnight as an instant. A midnight skipped by a clock change starts a little later.
    private DateTimeOffset StartOf(DateOnly day)
    {
        var start = day.ToDateTime(TimeOnly.MinValue);
        while (time.LocalTimeZone.IsInvalidTime(start))
        {
            start = start.AddMinutes(15);
        }

        return new DateTimeOffset(start, time.LocalTimeZone.GetUtcOffset(start)).ToUniversalTime();
    }

    private async Task AuditAsync(string action, string target, string? args, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, target, AuditOutcome.Ok, args), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
