using System.Globalization;
using System.Threading.Channels;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Host.Edge;

namespace Waymark.Host.Notifications;

/// <summary>
/// Tells the owner on the desktop what on the wall is worth leaving another app for: a reply to their comment, and a question that holds up work. Everything
/// else waits for their next look. It follows the switch for desktop notifications, and like the notice about approvals says how much, never what.
/// </summary>
public sealed class WallNudgeService : BackgroundService
{
    /// <summary>Long enough that what the owner is looking at already counts as seen.</summary>
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private const int MostRead = 100;

    // One slot: any number of changes before the loop wakes up are one signal.
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, SingleWriter = false });

    private readonly IWallStore _wall;
    private readonly IDesktopNotificationSettings _settings;
    private readonly IDesktopNotifier _notifier;
    private readonly EdgeOptions _edge;
    private readonly TimeProvider _time;
    private readonly ILogger<WallNudgeService> _logger;
    private readonly IDisposable _subscription;
    private long? _told;

    public WallNudgeService(IEventBus events, IWallStore wall, IDesktopNotificationSettings settings, IDesktopNotifier notifier, EdgeOptions edge, TimeProvider time, ILogger<WallNudgeService> logger)
    {
        ArgumentNullException.ThrowIfNull(events);
        _wall = wall;
        _settings = settings;
        _notifier = notifier;
        _edge = edge;
        _time = time;
        _logger = logger;
        _subscription = events.Subscribe<WallChanged>(change =>
        {
            if (change.Kind == WallChangeKind.Decided)
            {
                _signals.Writer.TryWrite(true);
            }

            return ValueTask.CompletedTask;
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_notifier.IsSupported)
        {
            return;
        }

        try
        {
            await StartHereAsync(stoppingToken).ConfigureAwait(false);
            while (await _signals.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                await Task.Delay(QuietPeriod, _time, stoppingToken).ConfigureAwait(false);
                _signals.Reader.TryRead(out _);
                if (await NudgeAsync(stoppingToken).ConfigureAwait(false) == NudgeOutcome.Shown)
                {
                    await Task.Delay(Cooldown, _time, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Waymark is stopping.
        }
    }

    /// <summary>What happened before Waymark started is on the wall, and no news on the desktop.</summary>
    internal async Task StartHereAsync(CancellationToken ct)
    {
        try
        {
            _told ??= (await _wall.CountsAsync(_time.GetUtcNow(), ct).ConfigureAwait(false)).LastEvent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Where the wall's desktop notifications start could not be read; they start with the next change");
        }
    }

    /// <summary>Shows one notice for everything new that is worth one. Never throws, except when <paramref name="ct"/> is cancelled.</summary>
    internal async Task<NudgeOutcome> NudgeAsync(CancellationToken ct)
    {
        try
        {
            if (_told is null)
            {
                await StartHereAsync(ct).ConfigureAwait(false);
                return NudgeOutcome.NothingWaiting;
            }

            var after = Math.Max(_told.Value, await _wall.SeenAsync(ct).ConfigureAwait(false));
            var fresh = await _wall.EventsAsync(after, MostRead, ct).ConfigureAwait(false);
            if (fresh.Count > 0)
            {
                // Before showing, so a notifier that keeps failing is not started again for the same news.
                _told = fresh[0].No;
            }

            var notice = NoticeFor(fresh, _edge.AdminPort);
            if (notice is null)
            {
                return NudgeOutcome.NothingWaiting;
            }

            if (!await _settings.IsEnabledAsync(ct).ConfigureAwait(false))
            {
                return NudgeOutcome.Disabled;
            }

            await _notifier.ShowAsync(notice, ct).ConfigureAwait(false);
            return NudgeOutcome.Shown;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The desktop notification about the wall could not be shown; the wall still has it");
            return NudgeOutcome.Failed;
        }
    }

    internal static DesktopNotice? NoticeFor(IReadOnlyList<WallEvent> fresh, int adminPort)
    {
        var replies = fresh.Count(one => one.Kind == WallEventKind.Reply);
        var blocking = fresh.Where(one => one.Blocking && one.Kind is WallEventKind.Question or WallEventKind.Repeat or WallEventKind.CameBack).Select(one => one.QuestionId).Distinct().Count();
        if (replies + blocking == 0)
        {
            return null;
        }

        var parts = new List<string>(2);
        if (replies > 0)
        {
            parts.Add($"{AgentWords.Count(replies, "reply", "replies")} to your comments");
        }

        if (blocking > 0)
        {
            parts.Add($"{AgentWords.Count(blocking, "question")} that {(blocking == 1 ? "holds" : "hold")} up work");
        }

        var host = "localhost:" + adminPort.ToString(CultureInfo.InvariantCulture);
        return new DesktopNotice(blocking > 0 ? "Your agents need an answer" : "An agent replied", $"{string.Join(" and ", parts)}. Open the wall at {host}/agents.", new Uri($"http://{host}/agents"));
    }

    public override void Dispose()
    {
        _subscription.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
