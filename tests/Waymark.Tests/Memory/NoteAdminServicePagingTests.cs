using Waymark.Core.Memory;
using Waymark.Host.Notes;
using Waymark.Tests.Support;

namespace Waymark.Tests.Memory;

public sealed class NoteAdminServicePagingTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, 20, 0, 20)]
    [InlineData(2, 20, 40, 20)]
    [InlineData(1, 50, 50, 50)]
    [InlineData(-3, 20, 0, 20)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(1, 5000, NoteAdminService.MaxPageSize, NoteAdminService.MaxPageSize)]
    public async Task APageAsksTheStoreForThatSliceWithinTheLimit(int page, int pageSize, int skip, int take)
    {
        var store = new PagingNoteStore();
        var service = new NoteAdminService(null!, store, new EmptyMemorySearch(), null!, null!, TimeProvider.System);

        await service.ListAsync(1, NoteFilter.Pinned, page, pageSize, _ct, MemoryOrder.Used);

        var call = Assert.Single(store.Calls);
        Assert.Equal((1L, NoteFilter.Pinned, skip, take, MemoryOrder.Used), call);
    }

    [Fact]
    public async Task CountsReadOneRowAndTheTotalForEveryFilter()
    {
        var store = new PagingNoteStore
        {
            Totals = { [NoteFilter.All] = 81, [NoteFilter.Pinned] = 3, [NoteFilter.FromModels] = 74, [NoteFilter.Detached] = 2, [NoteFilter.Retired] = 9 },
        };
        var service = new NoteAdminService(null!, store, new EmptyMemorySearch(), null!, null!, TimeProvider.System);

        var counts = await service.CountsAsync(4, _ct);

        Assert.Equal(81, counts[NoteFilter.All]);
        Assert.Equal(3, counts[NoteFilter.Pinned]);
        Assert.Equal(74, counts[NoteFilter.FromModels]);
        Assert.Equal(2, counts[NoteFilter.Detached]);
        Assert.Equal(9, counts[NoteFilter.Retired]);
        Assert.Equal(Enum.GetValues<NoteFilter>().Length, counts.Count);
        Assert.All(store.Calls, call => Assert.Equal((4L, 0, 1), (call.WorkspaceId, call.Skip, call.Take)));
    }

    [Fact]
    public async Task AWorkspaceWithoutNotesCountsZeroEverywhere()
    {
        var service = new NoteAdminService(null!, new PagingNoteStore(), new EmptyMemorySearch(), null!, null!, TimeProvider.System);

        var counts = await service.CountsAsync(1, _ct);

        Assert.All(counts.Values, count => Assert.Equal(0, count));
    }

    [Fact]
    public void TheDefaultPageSizeIsOneOfThePickableSizes()
    {
        Assert.Contains(NoteAdminService.PageSize, NoteAdminService.PageSizes);
        Assert.Contains(NoteAdminService.MaxPageSize, NoteAdminService.PageSizes);
        Assert.Equal(NoteAdminService.PageSizes.OrderBy(size => size), NoteAdminService.PageSizes);
    }

    /// <summary>Records each page asked of it and answers with the total set for the filter; nothing else of the store is used by paging.</summary>
    private sealed class PagingNoteStore : INoteStore
    {
        public List<(long WorkspaceId, NoteFilter Filter, int Skip, int Take, MemoryOrder Order)> Calls { get; } = [];

        public Dictionary<NoteFilter, int> Totals { get; } = [];

        public Task<NotePage> ListWorkspaceAsync(long workspaceId, NoteFilter filter, int skip, int take, CancellationToken ct, MemoryOrder order = MemoryOrder.Changed)
        {
            Calls.Add((workspaceId, filter, skip, take, order));
            return Task.FromResult(new NotePage([], Totals.TryGetValue(filter, out var total) ? total : 0));
        }

        public Task<Note> AddAsync(NewNote note, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<NoteWriteResult> ReviseAsync(long workspaceId, long id, NoteAuthor author, string title, string body, NoteKind kind, string? codeHash, int? flowVersion, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<NoteWriteResult> RetireAsync(long workspaceId, long id, NoteAuthor author, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<NoteWriteResult> ConfirmAsync(long workspaceId, long id, NoteAuthor author, string? codeHash, int? flowVersion, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<NoteWriteResult> SetPinnedAsync(long workspaceId, long id, bool pinned, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Note>> GetAsync(long workspaceId, IReadOnlyList<long> ids, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Note>> ListForFlowsAsync(long workspaceId, IReadOnlyList<long> mapIds, CancellationToken ct) => throw new NotSupportedException();

        public Task<NotePage> PageForFlowsAsync(long workspaceId, IReadOnlyList<long> mapIds, int skip, int take, CancellationToken ct) => throw new NotSupportedException();

        public Task<NotePage> PageByPathAsync(long workspaceId, string path, int skip, int take, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Note>> HistoryAsync(long workspaceId, long id, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<NoteWordHit>> SearchWordsAsync(long workspaceId, string ftsQuery, int take, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<long>> ListPinnedWorkspaceIdsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Note>> ListPinnedAsync(long workspaceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Note>> ListActiveAsync(long workspaceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> CountActiveAsync(long workspaceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<NotePage> ListOpenTodosAsync(long workspaceId, int take, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<long>> FindActiveByPathAsync(long workspaceId, string path, int limit, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RebaseStepAsync(long workspaceId, long mapId, string oldSpec, string newSpec, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RebaseFlowVersionAsync(long workspaceId, long mapId, int fromVersion, int toVersion, CancellationToken ct) => throw new NotSupportedException();
    }
}
