using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Settings;
using Waymark.Host.Agents;
using Waymark.Tests.Notifications;

namespace Waymark.Tests.Agents;

/// <summary>The models to pick from: read from the provider, kept over a restart, and still there when it cannot be reached.</summary>
public sealed class AgentModelCatalogTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly Clock _clock = new(Start);

    private AgentModelCatalog Catalog(AgentHarness h, IAgentModelProvider provider) => new(new AgentProviders([provider]), h.Keys, h.Config, _clock, NullLogger<AgentModelCatalog>.Instance);

    private static AgentModelInfo Model(string id) => new(id, "Model " + id);

    private async Task<long> SavedVersionAsync(AgentHarness h) => (await h.Config.GetAsync(SettingScope.Global, AgentModelCatalog.SettingOf("fake"), _ct))?.Version ?? 0;

    [Fact]
    public async Task BeforeItWasAskedOnlyTheKnownNamesAreThere()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var choices = await Catalog(h, new Lister()).GetAsync("fake", _ct);

        Assert.Equal(["fake-model"], choices.Models.Select(model => model.Id));
        Assert.Null(choices.ReadUtc);
        Assert.Empty((await Catalog(h, new Lister()).RefreshAsync("nobody", true, _ct)).Models);
    }

    [Fact]
    public async Task AFreshListIsNotAskedForAgainUnlessTheOwnerWants()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var provider = new Lister(Model("a"));
        var catalog = Catalog(h, provider);

        var read = await catalog.RefreshAsync("fake", false, _ct);
        await catalog.RefreshAsync("fake", false, _ct);

        Assert.Equal(("a", Start), (Assert.Single(read.Models).Id, read.ReadUtc!.Value));
        Assert.Equal(1, provider.Asked);
        await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal(2, provider.Asked);
        _clock.Now += AgentModelCatalog.Fresh;
        await catalog.RefreshAsync("fake", false, _ct);
        Assert.Equal(3, provider.Asked);
        Assert.Equal("Model a", read.Find("a")!.Name);
        Assert.Null(read.Find("b"));
    }

    [Fact]
    public async Task TheListSurvivesARestartAndAnOutage()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await Catalog(h, new Lister(Model("a"), Model("b"))).RefreshAsync("fake", false, _ct);
        _clock.Now += TimeSpan.FromHours(3);

        var after = Catalog(h, new Lister { Answer = _ => throw new HttpRequestException("down") });

        Assert.Equal(2, (await after.GetAsync("fake", _ct)).Models.Count);
        var tried = await after.RefreshAsync("fake", false, _ct);
        Assert.Equal(2, tried.Models.Count);
        Assert.Equal(Start, tried.ReadUtc);
        Assert.Equal("Fake could not be reached.", tried.Problem);
        Assert.Null((await after.GetAsync("fake", _ct)).Problem);
    }

    [Fact]
    public async Task ARefusalAnEmptyListOrSilenceKeepsTheLastList()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var provider = new Lister(Model("a"));
        var catalog = Catalog(h, provider);
        await catalog.RefreshAsync("fake", false, _ct);

        provider.Answer = _ => Task.FromResult(new AgentModelListing([], "The key was refused.", true));
        var refused = await catalog.RefreshAsync("fake", true, _ct);
        provider.Answer = _ => Task.FromResult(new AgentModelListing([]));
        var empty = await catalog.RefreshAsync("fake", true, _ct);
        provider.Answer = _ => throw new OperationCanceledException();
        var silent = await catalog.RefreshAsync("fake", true, _ct);

        Assert.Equal(["The key was refused.", "Fake listed no models.", "Fake did not answer in time."], new[] { refused, empty, silent }.Select(list => list.Problem));
        Assert.All(new[] { refused, empty, silent }, list => Assert.Equal("a", Assert.Single(list.Models).Id));
    }

    [Fact]
    public async Task WithoutAKeyNobodyIsAsked()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct, withKey: false);
        var provider = new Lister(Model("a"));

        var choices = await Catalog(h, provider).RefreshAsync("fake", true, _ct);

        Assert.Equal("No Fake key is saved.", choices.Problem);
        Assert.Equal(0, provider.Asked);
    }

    [Fact]
    public async Task ThePageThatIsClosedStopsTheQuestion()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        using var closed = new CancellationTokenSource();
        var provider = new Lister { Answer = async ct => { await closed.CancelAsync(); ct.ThrowIfCancellationRequested(); return new AgentModelListing([]); } };
        var catalog = Catalog(h, provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.RefreshAsync("fake", true, closed.Token));

        provider.Answer = _ => Task.FromResult(new AgentModelListing([Model("a")]));
        Assert.Single((await catalog.RefreshAsync("fake", true, _ct)).Models);
    }

    [Fact]
    public async Task AnotherKeyMakesTheListStaleAtOnce()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var provider = new Lister(Model("a"));
        var catalog = Catalog(h, provider);
        await catalog.RefreshAsync("fake", false, _ct);

        catalog.Expire("fake");
        await catalog.RefreshAsync("fake", false, _ct);
        await catalog.RefreshAsync("fake", false, _ct);

        Assert.Equal(2, provider.Asked);
    }

    [Fact]
    public async Task TheSameListIsSavedAgainOnlyAfterHalfADay()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var provider = new Lister(Model("a"));
        var catalog = Catalog(h, provider);
        await catalog.RefreshAsync("fake", true, _ct);
        var first = await SavedVersionAsync(h);

        _clock.Now += TimeSpan.FromHours(1);
        await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal(first, await SavedVersionAsync(h));

        provider.Answer = _ => Task.FromResult(new AgentModelListing([Model("b")]));
        await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal(first + 1, await SavedVersionAsync(h));

        _clock.Now += TimeSpan.FromHours(12);
        await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal(first + 2, await SavedVersionAsync(h));
    }

    [Theory]
    [InlineData("\"not a list\"")]
    [InlineData("{\"Models\":[],\"ReadUtc\":\"2027-01-01T00:00:00Z\"}")]
    public async Task ASavedListThatCannotBeReadIsAskedForAgain(string json)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await h.Config.SetAsync(SettingScope.Global, AgentModelCatalog.SettingOf("fake"), json, "test", _ct);
        var catalog = Catalog(h, new Lister(Model("a")));

        Assert.Null((await catalog.GetAsync("fake", _ct)).ReadUtc);
        Assert.Equal("a", Assert.Single((await catalog.RefreshAsync("fake", false, _ct)).Models).Id);
    }

    [Fact]
    public async Task AProviderThatOnlyChecksKeysListsTheNamesItGave()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var provider = ScriptedProvider.Of();
        provider.Check = new ModelKeyCheck(true, "ok", ["x", "y"]);

        Assert.Equal(["x", "y"], (await Catalog(h, provider).RefreshAsync("fake", true, _ct)).Models.Select(model => model.Id));
        provider.Check = new ModelKeyCheck(false, "Refused.", [], KeyRejected: true);
        Assert.Equal("Refused.", (await Catalog(h, provider).RefreshAsync("fake", true, _ct)).Problem);
    }

    /// <summary>A provider that is only asked for its models.</summary>
    private sealed class Lister(params AgentModelInfo[] models) : IAgentModelProvider
    {
        public int Asked { get; private set; }

        public Func<CancellationToken, Task<AgentModelListing>>? Answer { get; set; }

        public string Id => "fake";

        public string DisplayName => "Fake";

        public string DefaultModel => "fake-model";

        public IReadOnlyList<string> SuggestedModels => ["fake-model"];

        public string KeyUrl => "https://example.test/keys";

        public Task<ModelKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct) => throw new NotSupportedException();

        public Task<AgentModelListing> ListModelsAsync(string apiKey, CancellationToken ct)
        {
            Asked++;
            return Answer is { } answer ? answer(ct) : Task.FromResult(new AgentModelListing(models));
        }

        public Task<ModelTurn> CompleteAsync(ModelRequest request, string apiKey, CancellationToken ct) => throw new NotSupportedException();
    }
}
