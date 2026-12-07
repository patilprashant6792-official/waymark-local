using Waymark.Core.Memory;
using Waymark.Host.Components.Pages;
using Waymark.Host.Notes;

namespace Waymark.Tests.Ui;

public sealed class NotesViewsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private static Note Make(string title = "A title", string body = "The body of the note.", long? mapId = null, string? flow = null, string? step = null, string? about = null, string? detachedFrom = null) =>
        new(7, 1, mapId, flow, step, about, detachedFrom, NoteKind.Why, title, body, "h", new NoteAuthor(NoteAuthorKind.Agent, "client"), null, null, null, null, null, null, null, false, At, At);

    [Theory]
    [InlineData("pinned", NotesView.Pinned)]
    [InlineData("agents", NotesView.FromAgents)]
    [InlineData("stale", NotesView.MayBeStale)]
    [InlineData("detached", NotesView.Detached)]
    [InlineData("retired", NotesView.Retired)]
    [InlineData("all", NotesView.All)]
    [InlineData(" Stale ", NotesView.MayBeStale)]
    [InlineData("RETIRED", NotesView.Retired)]
    [InlineData("", NotesView.All)]
    [InlineData(null, NotesView.All)]
    [InlineData("nonsense", NotesView.All)]
    public void AnAddressPicksAView(string? text, NotesView expected) =>
        Assert.Equal(expected, NotesViews.Parse(text));

    [Fact]
    public void EveryViewIdReadsBackAsTheSameView()
    {
        foreach (var view in Enum.GetValues<NotesView>())
        {
            Assert.Equal(view, NotesViews.Parse(NotesViews.Id(view)));
        }
    }

    [Theory]
    [InlineData(NotesView.All, NoteFilter.All)]
    [InlineData(NotesView.Pinned, NoteFilter.Pinned)]
    [InlineData(NotesView.FromAgents, NoteFilter.FromModels)]
    [InlineData(NotesView.Detached, NoteFilter.Detached)]
    [InlineData(NotesView.Retired, NoteFilter.Retired)]
    [InlineData(NotesView.MayBeStale, NoteFilter.All)]
    public void EachViewReadsItsStoreFilter(NotesView view, NoteFilter expected) =>
        Assert.Equal(expected, NotesViews.FilterOf(view));

    [Theory]
    [InlineData(MemoryMatch.Both, "words + meaning")]
    [InlineData(MemoryMatch.Meaning, "meaning")]
    [InlineData(MemoryMatch.Words, "words")]
    public void ASearchHitSaysWhatFoundIt(MemoryMatch match, string expected) =>
        Assert.Equal(expected, NotesViews.MatchText(match));

    [Fact]
    public void ANoteShowsItsOwnTitle() =>
        Assert.Equal("A title", NotesViews.TitleOf(Make()));

    [Fact]
    public void AnUntitledNoteShowsATitleDerivedFromItsText()
    {
        var note = Make(title: string.Empty, body: "Retries are bounded. More text follows here.");

        Assert.Equal(NoteRules.DeriveTitle(note.Body), NotesViews.TitleOf(note));
        Assert.NotEmpty(NotesViews.TitleOf(note));
    }

    [Fact]
    public void AStepNoteIsAnchoredOnItsFlowAndStep() =>
        Assert.Equal("recall-get › FlowRecallService.Get", NoteAnchorText.Of(Make(mapId: 9, flow: "recall-get", step: "src/Memory/FlowRecallService.cs:FlowRecallService.Get")));

    [Fact]
    public void AStepNoteOfADeletedFlowKeepsTheFlowName() =>
        Assert.Equal("old-flow › A.M", NoteAnchorText.Of(Make(step: "src/A.cs:A.M", detachedFrom: "old-flow")));

    [Fact]
    public void AFlowNoteIsAnchoredOnTheFlow() =>
        Assert.Equal("flow recall-get", NoteAnchorText.Of(Make(mapId: 9, flow: "recall-get")));

    [Fact]
    public void AFileNoteIsAnchoredOnTheFile() =>
        Assert.Equal("src/Waymark.Host/wwwroot/css/pages.css", NoteAnchorText.Of(Make(about: "src/Waymark.Host/wwwroot/css/pages.css")));

    [Fact]
    public void ADetachedFlowNoteNamesItsOldFlow() =>
        Assert.Equal("flow old-flow", NoteAnchorText.Of(Make(detachedFrom: "old-flow")));

    [Fact]
    public void AWorkspaceNoteIsAnchoredOnTheWorkspace() =>
        Assert.Equal("workspace", NoteAnchorText.Of(Make()));
}
