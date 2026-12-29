using System.Text.Json;
using Waymark.Core.Events;
using Waymark.Core.Settings;
using Waymark.Host.Prompts;
using Waymark.Tests.Notifications;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Prompts;

/// <summary>What the owner took, and when the header reminds them.</summary>
public sealed class PromptCopiesTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    private readonly PromptCatalog _catalog = PromptCatalog.Load();
    private readonly InMemoryConfigStore _config = new();
    private readonly FakeAuditStore _audit = new();
    private readonly RecordingEventBus _events = new();
    private readonly CapturingLogger<PromptCopies> _logger = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly PromptCopies _copies;

    public PromptCopiesTests() => _copies = new PromptCopies(_catalog, _config, _audit, _events, new Clock(Now), _logger);

    public void Dispose() => _copies.Dispose();

    [Fact]
    public async Task AtFirstOnlyTheMainPromptIsAnnounced()
    {
        var views = await _copies.ListAsync(_ct);

        Assert.Equal(_catalog.All, views.Select(view => view.Item));
        Assert.All(views, view => Assert.Equal((PromptState.NotTaken, null), (view.State, view.TakenUtc)));
        Assert.Equal([PromptCatalog.MainId], views.Where(view => view.Remind).Select(view => view.Item.Id));
        Assert.Equal(PromptState.NotTaken, PromptCopies.Overall(views));
    }

    [Fact]
    public async Task TakingOneIsRememberedWithItsTimeAndAnnounced()
    {
        await _copies.TakeAsync(_catalog.Main, _ct);

        var views = await _copies.ListAsync(_ct);
        Assert.Equal(new PromptView(_catalog.Main, PromptState.Current, Now, Remind: false), views[0]);
        Assert.DoesNotContain(views, view => view.Remind);
        Assert.Equal(PromptState.Current, PromptCopies.Overall(views));
        Assert.IsType<PromptsTaken>(Assert.Single(_events.Published));
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("config.prompt_taken", PromptCatalog.MainId), (entry.Action, entry.ArgsRedacted));
    }

    [Fact]
    public async Task TakingTwoAtOnceKeepsBoth()
    {
        await Task.WhenAll(_catalog.All.Select(item => _copies.TakeAsync(item, _ct)));

        Assert.All(await _copies.ListAsync(_ct), view => Assert.Equal(PromptState.Current, view.State));
    }

    /// <summary>The ritual: an update that changed a prompt the owner has reminds them until they take the new one.</summary>
    [Fact]
    public async Task AnUpdateThatChangedATakenPromptReminds()
    {
        await StoreAsync(_catalog.Main.Id, taken: "older");

        var main = (await _copies.ListAsync(_ct))[0];
        Assert.Equal((PromptState.Changed, true), (main.State, main.Remind));
        Assert.Equal(PromptState.Changed, PromptCopies.Overall(await _copies.ListAsync(_ct)));

        await _copies.TakeAsync(_catalog.Main, _ct);
        main = (await _copies.ListAsync(_ct))[0];
        Assert.Equal((PromptState.Current, false), (main.State, main.Remind));
    }

    [Fact]
    public async Task AChangedSkillRemindsOnlyWhoeverHasIt()
    {
        var skill = _catalog.Skills[0];
        await StoreAsync(skill.Id, taken: "older");

        var views = await _copies.ListAsync(_ct);

        Assert.True(views.Single(view => view.Item == skill).Remind);
        Assert.DoesNotContain(views, view => view.Item.IsSkill && view.Item != skill && view.Remind);
        Assert.Equal(PromptState.Changed, PromptCopies.Overall(views));
    }

    /// <summary>A second tab may still show the reminder the first one closed.</summary>
    [Fact]
    public async Task NotNowASecondTimeChangesNothing()
    {
        await _copies.DismissAsync(_ct);
        await _copies.DismissAsync(_ct);

        Assert.DoesNotContain(await _copies.ListAsync(_ct), view => view.Remind);
        Assert.Single(_events.Published);
        Assert.Equal("config.prompt_reminder_dismissed", Assert.Single(_audit.Entries).Action);
    }

    [Fact]
    public async Task NotNowIsQuietButTheSetupPageStillSaysChanged()
    {
        await StoreAsync(_catalog.Main.Id, taken: "older");

        await _copies.DismissAsync(_ct);

        var main = (await _copies.ListAsync(_ct))[0];
        Assert.Equal((PromptState.Changed, false), (main.State, main.Remind));
        Assert.IsType<PromptsTaken>(Assert.Single(_events.Published));
    }

    [Theory]
    [InlineData("older", true)] // They use the prompt: "not now" was about the version before this one.
    [InlineData(null, false)] // They never wanted it: one "not now" is enough.
    public async Task AfterNotNowTheNextChangeRemindsOnlyWhoeverTookIt(string? taken, bool reminds)
    {
        await StoreAsync(_catalog.Main.Id, taken, dismissed: "the version before");

        Assert.Equal(reminds, (await _copies.ListAsync(_ct))[0].Remind);
    }

    [Theory]
    [InlineData("[1,2]", true)]
    [InlineData("null", false)]
    public async Task AValueThatCannotBeReadCountsAsNothingTaken(string stored, bool logged)
    {
        await _config.SetAsync(SettingScope.Global, SettingKeys.PromptsTaken, stored, "test", _ct);

        Assert.All(await _copies.ListAsync(_ct), view => Assert.Equal(PromptState.NotTaken, view.State));
        Assert.Equal(logged, _logger.Entries.Count > 0);

        await _copies.TakeAsync(_catalog.Main, _ct);
        Assert.Equal(PromptState.Current, (await _copies.ListAsync(_ct))[0].State);
    }

    // The stored shape, spelled out: an update must still read what an older version wrote.
    private Task StoreAsync(string id, string? taken, string? dismissed = null)
    {
        DateTimeOffset? takenUtc = taken is null ? null : Now.AddDays(-28);
        var marks = new Dictionary<string, object> { [id] = new { Taken = taken, TakenUtc = takenUtc, Dismissed = dismissed } };
        return _config.SetAsync(SettingScope.Global, SettingKeys.PromptsTaken, JsonSerializer.Serialize(marks), "test", _ct);
    }
}
