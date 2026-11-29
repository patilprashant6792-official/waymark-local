using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Waymark.Core.Commands;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Modules.Commands;

/// <summary>
/// At start-up: runs that were waiting or running when Waymark stopped can never finish, so they are closed as failed (runs of a terminal are closed
/// by <see cref="Terminals.TerminalLifetimeService"/>, which ends their programs first). Secrets are hidden in history and terminal logs written
/// before they were hidden as runs end (or by a run Waymark never saw end). Then, every few hours, finished runs older than the retention time are
/// removed together with their stored output (the rotated files of a terminal's log included), and so are terminals nobody used since. After each
/// pass the database journal is emptied, so older versions of cleaned rows do not stay in it.
/// </summary>
public sealed class CommandMaintenanceService(
    ICommandRunStore runs,
    ITerminalStore terminals,
    CommandsOptions options,
    TimeProvider time,
    ILogger<CommandMaintenanceService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    // When the terminal logs were last cleaned at start-up: the next start cleans only the logs of runs that ended since.
    private const string LogsCleanedFile = ".secrets-hidden-since";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var interrupted = await runs.FailInterruptedAsync(time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
            if (interrupted > 0)
            {
                logger.LogWarning("{Count} command run(s) were interrupted by the last shutdown and were closed as failed.", interrupted);
            }

            // History written before secrets were hidden in it (or by a run that never reached its end) is cleaned once at start-up.
            var cleaned = await runs.HideSecretsInFinishedAsync(stoppingToken).ConfigureAwait(false);
            if (cleaned > 0)
            {
                logger.LogInformation("Secrets were hidden in the stored command of {Count} finished run(s).", cleaned);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Interrupted command runs could not be closed.");
        }

        // Terminals saved before their launch and approval were stored encrypted are encrypted once at start-up.
        try
        {
            var protectedTerminals = await terminals.ProtectStoredAsync(stoppingToken).ConfigureAwait(false);
            if (protectedTerminals > 0)
            {
                logger.LogInformation("The saved command of {Count} terminal(s) was encrypted.", protectedTerminals);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The saved commands of older terminals could not be encrypted; they are encrypted when each terminal starts again.");
        }

        await HideSecretsInTerminalLogsAsync(stoppingToken).ConfigureAwait(false);
        await EmptyJournalAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(Interval);
        do
        {
            await PruneAsync(stoppingToken).ConfigureAwait(false);
            await EmptyJournalAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    // Logs of terminal runs that ended before this build hid secrets as a run ends, or that a crash left unfinished, are cleaned once.
    private async Task HideSecretsInTerminalLogsAsync(CancellationToken stop)
    {
        if (options.KeepRawOutput)
        {
            return;
        }

        try
        {
            var started = time.GetUtcNow();
            var marker = Path.Combine(options.RunsDirectory, LogsCleanedFile);
            var since = ReadMarker(marker);
            var paths = await runs.ListEndedTerminalLogsAsync(since, stop).ConfigureAwait(false);
            var hidden = await Task.Run(
                () => paths.Sum(path =>
                {
                    stop.ThrowIfCancellationRequested();
                    return RunOutputFiles.HideSecrets(path, options.RunsDirectory, options.TerminalLogFiles, logger);
                }),
                stop).ConfigureAwait(false);
            if (hidden > 0)
            {
                logger.LogInformation("{Count} secret(s) were hidden in the stored logs of ended terminal runs.", hidden);
            }

            Directory.CreateDirectory(options.RunsDirectory);
            await File.WriteAllTextAsync(marker, started.ToString("O", CultureInfo.InvariantCulture), stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down; the next start does it again.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Secrets could not be hidden in the stored logs of ended terminal runs.");
        }
    }

    private static DateTimeOffset? ReadMarker(string path)
    {
        try
        {
            return File.Exists(path) && DateTimeOffset.TryParse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
                ? value
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task EmptyJournalAsync(CancellationToken stop)
    {
        try
        {
            if (!await runs.EmptyJournalAsync(stop).ConfigureAwait(false))
            {
                logger.LogDebug("The database journal was busy and is emptied on the next pass.");
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The database journal could not be emptied.");
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stop)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task PruneAsync(CancellationToken stop)
    {
        try
        {
            var cutoff = time.GetUtcNow() - TimeSpan.FromDays(options.RetentionDays);
            var files = await runs.DeleteEndedBeforeAsync(cutoff, stop).ConfigureAwait(false);
            foreach (var file in files)
            {
                RunOutputFiles.Delete(file, options.RunsDirectory, options.TerminalLogFiles, logger);
            }

            var removed = await terminals.DeleteUnusedBeforeAsync(cutoff, stop).ConfigureAwait(false);
            if (removed > 0)
            {
                logger.LogInformation("{Count} terminal(s) unused for {Days} days were removed.", removed, options.RetentionDays);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Old command runs could not be removed.");
        }
    }
}
