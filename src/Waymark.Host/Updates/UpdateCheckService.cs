namespace Waymark.Host.Updates;

/// <summary>Checks for a newer Waymark shortly after start-up and then every 15 minutes, so a push to main is noticed without a restart.</summary>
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

    // One or two small calls a time: at most 8 an hour of the 60 GitHub allows an address that does not sign in.
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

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
                await CheckOnceAsync(source, stoppingToken);
                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Waymark is stopping.
        }
    }

    /// <summary>One check. A failure is logged and never ends the loop.</summary>
    internal async Task CheckOnceAsync(BuildSource source, CancellationToken ct)
    {
        try
        {
            status.Apply(await checker.CheckAsync(source, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Checking for a newer Waymark failed; it will be tried again");
        }
    }
}

/// <summary>Carries what the build says about itself, which may be nothing, through dependency injection.</summary>
public sealed record BuildSourceHolder(BuildSource? Source);
