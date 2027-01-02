namespace Waymark.Host.Agents.Pricing;

/// <summary>Keeps the prices current: shortly after start-up and then every 15 minutes, so a new price counts from about when it applies.</summary>
public sealed class ModelPriceService(AgentSpending spending, AgentOptions options, TimeProvider time, ILogger<ModelPriceService> logger) : BackgroundService
{
    // At sign-in the network is often not up yet.
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.ReadPrices)
        {
            logger.LogInformation("Prices are not read (Waymark:Agents:ReadPrices is false)");
            return;
        }

        try
        {
            await Task.Delay(FirstDelay, time, stoppingToken);
            while (true)
            {
                await ReadOnceAsync(stoppingToken);
                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Waymark is stopping.
        }
    }

    /// <summary>Reads the prices of every provider that has them. A failure is logged and never ends the loop.</summary>
    internal async Task ReadOnceAsync(CancellationToken ct)
    {
        foreach (var provider in spending.Priced)
        {
            try
            {
                await spending.RefreshPricesAsync(provider.Id, force: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Reading the prices of {Provider} failed; it will be tried again", provider.Id);
            }
        }
    }
}
