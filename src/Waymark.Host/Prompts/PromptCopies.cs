using System.Text.Json;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;
using Waymark.Core.Settings;

namespace Waymark.Host.Prompts;

public enum PromptState
{
    /// <summary>Never copied or downloaded here.</summary>
    NotTaken,

    /// <summary>The owner took the text this version has.</summary>
    Current,

    /// <summary>The text changed since the owner took it, so their Claude has an older one.</summary>
    Changed,
}

/// <param name="TakenUtc">When the owner last copied or downloaded it.</param>
/// <param name="Remind">The header should point to it: something new to take, and the owner did not say "not now" to it.</param>
public sealed record PromptView(PromptItem Item, PromptState State, DateTimeOffset? TakenUtc, bool Remind);

/// <summary>
/// Remembers which version of each prompt the owner copied or downloaded, so an update that changes one can say so. Waymark cannot see what the owner's
/// Claude really has: taking it here counts as given to Claude. Stored as one global setting; a value that cannot be read counts as nothing taken. Every
/// change is written to the audit trail.
/// </summary>
public sealed class PromptCopies(
    PromptCatalog catalog,
    IConfigStore config,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    ILogger<PromptCopies> logger) : IDisposable
{
    // Two clicks in a row each read, change and write the one setting.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The main prompt first, then the skills.</summary>
    public async Task<IReadOnlyList<PromptView>> ListAsync(CancellationToken ct)
    {
        var marks = await ReadAsync(ct).ConfigureAwait(false);
        return [.. catalog.All.Select(item => View(item, marks.GetValueOrDefault(item.Id)))];
    }

    /// <summary>One word for all of them: something changed, else what the main prompt says. The skills are optional.</summary>
    public static PromptState Overall(IReadOnlyList<PromptView> views)
    {
        ArgumentNullException.ThrowIfNull(views);
        return views.Any(view => view.State == PromptState.Changed)
            ? PromptState.Changed
            : views.FirstOrDefault(view => !view.Item.IsSkill)?.State ?? PromptState.NotTaken;
    }

    /// <summary>The owner copied or downloaded the current text.</summary>
    public Task TakeAsync(PromptItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        return ChangeAsync(
            "config.prompt_taken",
            marks =>
            {
                marks[item.Id] = new Mark(item.Hash, time.GetUtcNow(), null);
                return [item.Id];
            },
            ct);
    }

    /// <summary>"Not now": no reminder for what is new at this moment. The next change of a prompt the owner took reminds again.</summary>
    public Task DismissAsync(CancellationToken ct) => ChangeAsync(
        "config.prompt_reminder_dismissed",
        marks =>
        {
            var announced = catalog.All.Where(item => View(item, marks.GetValueOrDefault(item.Id)).Remind).ToList();
            foreach (var item in announced)
            {
                marks[item.Id] = (marks.GetValueOrDefault(item.Id) ?? new Mark(null, null, null)) with { Dismissed = item.Hash };
            }

            return [.. announced.Select(item => item.Id)];
        },
        ct);

    public void Dispose() => _gate.Dispose();

    private static PromptView View(PromptItem item, Mark? mark)
    {
        var state = mark?.Taken is null ? PromptState.NotTaken : mark.Taken == item.Hash ? PromptState.Current : PromptState.Changed;
        var remind = state switch
        {
            PromptState.Changed => mark!.Dismissed != item.Hash,
            // Someone who never took the main prompt hears of it once. A skill is optional, so it is not announced.
            PromptState.NotTaken => !item.IsSkill && mark?.Dismissed is null,
            _ => false,
        };
        return new PromptView(item, state, mark?.TakenUtc, remind);
    }

    // The change returns the ids it touched. None, such as a second "not now" from another tab, writes nothing.
    private async Task ChangeAsync(string action, Func<Dictionary<string, Mark>, IReadOnlyList<string>> change, CancellationToken ct)
    {
        IReadOnlyList<string> changed;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var marks = await ReadAsync(ct).ConfigureAwait(false);
            changed = change(marks);
            if (changed.Count == 0)
            {
                return;
            }

            await config.SetAsync(SettingScope.Global, SettingKeys.PromptsTaken, JsonSerializer.Serialize(marks), AuthDefaults.AdminActor, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        await events.PublishAsync(new PromptsTaken()).ConfigureAwait(false);
        await audit.AppendAsync(
            AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, SettingKeys.PromptsTaken, args: string.Join(", ", changed)),
            ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, Mark>> ReadAsync(CancellationToken ct)
    {
        var setting = await config.GetAsync(SettingScope.Global, SettingKeys.PromptsTaken, ct).ConfigureAwait(false);
        if (setting is null)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Mark>>(setting.ValueJson) ?? [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Which prompts were copied could not be read, so they count as not copied");
            return [];
        }
    }

    /// <param name="Taken">The hash of the text the owner took.</param>
    /// <param name="Dismissed">The hash the owner said "not now" to.</param>
    private sealed record Mark(string? Taken, DateTimeOffset? TakenUtc, string? Dismissed);
}
