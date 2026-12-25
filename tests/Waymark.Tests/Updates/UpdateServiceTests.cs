using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Host.Ui;
using Waymark.Host.Updates;

namespace Waymark.Tests.Updates;

public sealed class UpdateServiceTests
{
    private static readonly string Commit = new('b', 40);
    private static readonly BuildSource Source = new("octo", "waymark", Commit);

    private static IConfiguration Config(string? check = null) =>
        new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string?>(UpdateOptions.CheckKey, check)]).Build();

    private static UpdateCheckService Service(IUpdateChecker checker, UpdateStatus status, bool check = true, BuildSource? source = null) =>
        new(checker, status, new UpdateOptions(check), new BuildSourceHolder(source), TimeProvider.System, NullLogger<UpdateCheckService>.Instance);

    // ---------- settings ----------

    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData("true", true)]
    [InlineData("False", false)]
    public void TheCheckIsOnUnlessSwitchedOff(string? value, bool expected) =>
        Assert.Equal(expected, UpdateOptions.FromConfiguration(Config(value)).Check);

    [Fact]
    public void AnythingElseStopsTheStartUp() =>
        Assert.Throws<InvalidOperationException>(() => UpdateOptions.FromConfiguration(Config("maybe")));

    // ---------- what the build says about itself ----------

    [Theory]
    [InlineData(null, null)]
    [InlineData("0.6.0", null)]
    [InlineData("0.6.0+", null)]
    [InlineData("0.6.0+eb7f7da0123456789", "eb7f7da0123456789")]
    public void TheCommitIsReadInFull(string? informational, string? expected) => Assert.Equal(expected, AppInfo.CommitOf(informational));

    [Theory]
    [InlineData("https://github.com/octo/waymark")]
    [InlineData("https://github.com/octo/waymark.git")]
    [InlineData("git@github.com:octo/waymark.git")]
    public void AGitHubBuildKnowsItsSource(string url) => Assert.Equal(Source, BuildSource.Create(url, Commit));

    [Fact]
    public void ABuildWithoutAGitHubAddressOrAFullCommitHasNoSource()
    {
        Assert.Null(BuildSource.Create(null, Commit));
        Assert.Null(BuildSource.Create("https://gitlab.com/octo/waymark", Commit));
        Assert.Null(BuildSource.Create("https://github.com/octo/waymark", null));
        Assert.Null(BuildSource.Create("https://github.com/octo/waymark", "bbbbbbb"));
        Assert.Null(BuildSource.Create("https://github.com/octo/waymark", new string('z', 40)));
    }

    // ---------- the notice ----------

    [Fact]
    public void TheNoticeShowsOnlyWhileANewerVersionIsKnown()
    {
        var status = new UpdateStatus();
        var changes = 0;
        status.Changed += () => changes++;
        Assert.False(status.Available);

        status.Apply(UpdateAnswer.Unknown);
        status.Apply(UpdateAnswer.Current);
        Assert.False(status.Available);
        Assert.Equal(0, changes);

        status.Apply(UpdateAnswer.Newer);
        status.Apply(UpdateAnswer.Newer);
        status.Apply(UpdateAnswer.Unknown);
        Assert.True(status.Available);
        Assert.Equal(1, changes);

        status.Apply(UpdateAnswer.Current);
        Assert.False(status.Available);
        Assert.Equal(2, changes);
    }

    // ---------- the background check ----------

    [Theory]
    [InlineData(UpdateAnswer.Newer, true, 24)]
    [InlineData(UpdateAnswer.Current, false, 24)]
    [InlineData(UpdateAnswer.Unknown, false, 1)]
    public async Task AnAnswerSetsTheNoticeAndTheNextCheck(UpdateAnswer answer, bool available, int hours)
    {
        var status = new UpdateStatus();
        using var service = Service(new FakeChecker(() => answer), status);

        Assert.Equal(TimeSpan.FromHours(hours), await service.CheckOnceAsync(Source, TestContext.Current.CancellationToken));
        Assert.Equal(available, status.Available);
    }

    [Fact]
    public async Task AnUnexpectedFailureKeepsTheNoticeAndIsTriedAgain()
    {
        var status = new UpdateStatus();
        status.Apply(UpdateAnswer.Newer);
        using var service = Service(new FakeChecker(() => throw new InvalidOperationException("boom")), status);

        Assert.Equal(UpdateCheckService.RetryInterval, await service.CheckOnceAsync(Source, TestContext.Current.CancellationToken));
        Assert.True(status.Available);
    }

    [Fact]
    public async Task StoppingEndsACheck()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        using var service = Service(new FakeChecker(() => throw new OperationCanceledException(cancel.Token)), new UpdateStatus());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckOnceAsync(Source, cancel.Token));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SwitchedOffOrWithoutASourceNothingIsAsked(bool check, bool hasSource)
    {
        var checker = new FakeChecker(() => UpdateAnswer.Newer);
        var status = new UpdateStatus();
        using var service = Service(checker, status, check, hasSource ? Source : null);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(0, checker.Calls);
        Assert.False(status.Available);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCheckRunsOnlyWhenAskedForButTheHeaderAlwaysHasItsStatus(bool runChecks)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddWaymarkUpdates(Config(), runChecks);
        using var provider = services.BuildServiceProvider();

        Assert.False(provider.GetRequiredService<UpdateStatus>().Available);
        Assert.Equal(runChecks, provider.GetServices<IHostedService>().OfType<UpdateCheckService>().Any());
    }

    private sealed class FakeChecker(Func<UpdateAnswer> answer) : IUpdateChecker
    {
        public int Calls { get; private set; }

        public Task<UpdateAnswer> CheckAsync(BuildSource source, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }
}
