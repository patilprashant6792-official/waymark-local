namespace Waymark.Core.Agents;

/// <summary>What a provider asks for a million tokens of each kind, in US dollars.</summary>
/// <param name="CacheWrite">For storing in the provider's cache for five minutes, the only way Waymark uses it.</param>
public sealed record ModelRates(decimal Input, decimal Output, decimal CacheWrite, decimal CacheRead)
{
    /// <summary>A billionth of a dollar is the unit of every stored cost: the cheapest token costs ten of them, so a sum is never rounded to nothing.</summary>
    private const decimal NanosPerTokenAtOneDollar = 1_000m;

    public AgentCostParts CostOf(AgentUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return new AgentCostParts(
            Nanos(usage.InputTokens, Input),
            Nanos(usage.OutputTokens, Output),
            Nanos(usage.CacheReadTokens, CacheRead),
            Nanos(usage.CacheWriteTokens, CacheWrite));
    }

    private static long Nanos(long tokens, decimal dollarsPerMillion) =>
        (long)Math.Round(tokens * dollarsPerMillion * NanosPerTokenAtOneDollar, MidpointRounding.AwayFromZero);
}

/// <summary>What one model costs. Some models cost more for a request with a long prompt, and then the whole request is billed at that price.</summary>
/// <param name="Model">The model's id without a date, such as claude-haiku-5-5.</param>
/// <param name="LongAbove">A request with more prompt tokens than this, cached ones included, is billed at <paramref name="LongRates"/>; null when the length does not matter.</param>
public sealed record ModelPrice(string Model, ModelRates Rates, long? LongAbove = null, ModelRates? LongRates = null)
{
    /// <summary>The cost of one request: its own prompt decides the price.</summary>
    public AgentCostParts CostOf(AgentUsage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var prompt = request.InputTokens + request.CacheReadTokens + request.CacheWriteTokens;
        return (LongAbove is { } above && LongRates is { } rates && prompt > above ? rates : Rates).CostOf(request);
    }
}

/// <summary>A price that changed while Waymark was watching it.</summary>
public sealed record ModelPriceChange(string Model, ModelPrice Before, ModelPrice After, DateTimeOffset SeenUtc);

/// <summary>Where the prices of one provider's models are read: its own price list, or a public catalog that keeps up with it.</summary>
public interface IModelPriceSource
{
    /// <summary>The provider whose models it prices (<see cref="IAgentModelProvider.Id"/>).</summary>
    string Provider { get; }

    /// <summary>Who says so, in the owner's words: "Anthropic's price list".</summary>
    string Name { get; }

    /// <exception cref="ModelPriceException">The source could not be read, or what came back holds no prices.</exception>
    Task<IReadOnlyList<ModelPrice>> ReadAsync(CancellationToken ct);
}

/// <summary>Prices could not be read. The message can be shown to the owner.</summary>
public sealed class ModelPriceException : Exception
{
    public ModelPriceException(string message)
        : base(message)
    {
    }

    public ModelPriceException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public ModelPriceException()
    {
    }
}

/// <summary>The prices of a provider's models were read for the first time, changed, or were set by the owner.</summary>
public sealed record ModelPricesChanged(string Provider);
