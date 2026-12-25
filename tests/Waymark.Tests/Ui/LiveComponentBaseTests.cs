using Waymark.Host.Components.Shared;

namespace Waymark.Tests.Ui;

public sealed class LiveComponentBaseTests
{
    [Fact]
    public void ALoadStillUnderWayMayAskForTheTokenAfterThePageIsGone()
    {
        var page = new Page();
        var before = page.Token;
        Assert.False(before.IsCancellationRequested);

        page.Dispose();

        Assert.True(before.IsCancellationRequested);
        Assert.True(page.Token.IsCancellationRequested);
    }

    private sealed class Page : LiveComponentBase
    {
        public CancellationToken Token => Cancel;
    }
}
