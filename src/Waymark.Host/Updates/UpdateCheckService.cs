namespace Waymark.Host.Updates;

/// <summary>Checks for a newer Waymark shortly after start-up and then once a day, or sooner when the last check gave no answer.</summary>
public sealed class UpdateCheckService(
    IUpdateChecker checker,
    UpdateStatus status,
    UpdateOptions options,
    BuildSourceHolder build,
    TimeProvider time,
    ILogger<UpdateCheckService> logger) : BackgroundService
{
    // Start-up has enough to do, and at sign-in the network is often not up yet.
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Check)
        {
            return;
        }

        if (build.Source is not { } source)
        {
            logger.LogInformation("This build does not say which GitHub commit it came from, so Waymark does not check for updates");
            return;
        }

        try
        {
            await Task.Delay(FirstDelay, time, stoppingToken);
            while (true)
            {
                await Task.Delay(await CheckOnceAsync(source, stoppingToken), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Waymark is stopping.
        }
    }

    /// <summary>One check. Returns how long to wait for the next one; a failure is logged and never ends the loop.</summary>
    internal async Task<TimeSpan> CheckOnceAsync(BuildSource source, CancellationToken ct)
    {
        try
        {
            var answer = await checker.CheckAsync(source, ct);
            status.Apply(answer);
            return answer == UpdateAnswer.Unknown ? RetryInterval : Interval;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Checking for a newer Waymark failed; it will be tried again");
            return RetryInterval;
        }
    }
}

/// <summary>Carries what the build says about itself, which may be nothing, through dependency injection.</summary>
public sealed record BuildSourceHolder(BuildSource? Source);
