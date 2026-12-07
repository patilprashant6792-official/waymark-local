using Waymark.Host.Notes;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class PaginationTests
{
    [Theory]
    [InlineData(0, 20, 1)]
    [InlineData(1, 20, 1)]
    [InlineData(20, 20, 1)]
    [InlineData(21, 20, 2)]
    [InlineData(81, 20, 5)]
    [InlineData(-5, 20, 1)]
    [InlineData(10, 0, 1)]
    public void PageCountIsAtLeastOne(int total, int pageSize, int expected) =>
        Assert.Equal(expected, Pagination.PageCount(total, pageSize));

    [Theory]
    [InlineData(9, 81, 20, 4)]
    [InlineData(-1, 81, 20, 0)]
    [InlineData(2, 0, 20, 0)]
    [InlineData(3, 81, 20, 3)]
    public void APagePastTheEndBecomesTheLastPage(int page, int total, int pageSize, int expected) =>
        Assert.Equal(expected, Pagination.Clamp(page, total, pageSize));

    [Fact]
    public void FewPagesShowEveryNumber() =>
        Assert.Equal([0, 1, 2, 3, 4], Pagination.Numbers(2, 5));

    [Fact]
    public void ManyPagesShowTheEndsAndTheCurrentWithGaps() =>
        Assert.Equal([0, Pagination.Gap, 8, 9, 10, Pagination.Gap, 20], Pagination.Numbers(9, 21));

    [Fact]
    public void AGapOfOnePageShowsThatPage() =>
        Assert.Equal([0, 1, 2, 3, Pagination.Gap, 20], Pagination.Numbers(2, 21));

    [Fact]
    public void TheLastPageKeepsItsNeighbour() =>
        Assert.Equal([0, Pagination.Gap, 19, 20], Pagination.Numbers(20, 21));

    [Fact]
    public void OnePageIsJustTheFirst() =>
        Assert.Equal([0], Pagination.Numbers(0, 1));

    [Fact]
    public void SliceTakesOnePageOfAList()
    {
        var items = Enumerable.Range(1, 45).ToList();

        Assert.Equal(Enumerable.Range(21, 20), Pagination.Slice(items, 1, 20));
        Assert.Equal(Enumerable.Range(41, 5), Pagination.Slice(items, 2, 20));
        Assert.Empty(Pagination.Slice(items, 3, 20));
    }

    [Theory]
    [InlineData(0, 20, 81, "1–20 of 81")]
    [InlineData(4, 20, 81, "81–81 of 81")]
    [InlineData(9, 20, 81, "81–81 of 81")]
    [InlineData(0, 20, 0, "0 of 0")]
    [InlineData(0, 50, 1234, "1–50 of 1,234")]
    public void TheRangeNeverPassesTheTotal(int page, int pageSize, int total, string expected) =>
        Assert.Equal(expected, Pagination.Range(page, pageSize, total));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(20, 20)]
    [InlineData(5000, NoteAdminService.MaxPageSize)]
    public void ANotePageSizeStaysWithinTheLimit(int asked, int expected) =>
        Assert.Equal(expected, NoteAdminService.ClampPageSize(asked));

    [Fact]
    public void EveryPickableNotePageSizeIsWithinTheLimit() =>
        Assert.All(NoteAdminService.PageSizes, size => Assert.InRange(size, 1, NoteAdminService.MaxPageSize));
}
