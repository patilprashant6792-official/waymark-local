using System.Globalization;

namespace Waymark.Host.Ui;

/// <summary>
/// Page math shared by every paged list in the admin UI (flows, notes, note search results, the 'May be stale' view): how many pages there are,
/// which page numbers a pager shows, one page of an in-memory list, and the range text. Pages are 0-based here and 1-based on screen.
/// </summary>
public static class Pagination
{
    /// <summary>Stands for left-out pages in <see cref="Numbers"/>.</summary>
    public const int Gap = -1;

    /// <summary>Up to this many pages every number is shown, without gaps.</summary>
    public const int ShowAllUpTo = 7;

    /// <summary>How many pages <paramref name="total"/> items fill; at least one, so an empty list still has page 1.</summary>
    public static int PageCount(int total, int pageSize) =>
        pageSize <= 0 ? 1 : Math.Max(1, (Math.Max(0, total) + pageSize - 1) / pageSize);

    /// <summary>The page moved into range: a page past the end (after deletes, or a smaller total) becomes the last page.</summary>
    public static int Clamp(int page, int total, int pageSize) => Math.Clamp(page, 0, PageCount(total, pageSize) - 1);

    /// <summary>
    /// The 0-based page numbers a pager shows: all of them up to <see cref="ShowAllUpTo"/> pages; otherwise the first, the last and the pages around the
    /// current one, with <see cref="Gap"/> where pages are left out. A gap of a single page shows that page instead.
    /// </summary>
    public static IReadOnlyList<int> Numbers(int page, int pageCount, int around = 1)
    {
        if (pageCount <= 1)
        {
            return [0];
        }

        if (pageCount <= ShowAllUpTo)
        {
            return [.. Enumerable.Range(0, pageCount)];
        }

        var current = Math.Clamp(page, 0, pageCount - 1);
        var keep = new SortedSet<int> { 0, pageCount - 1 };
        for (var near = current - around; near <= current + around; near++)
        {
            if (near >= 0 && near < pageCount)
            {
                keep.Add(near);
            }
        }

        var numbers = new List<int>(keep.Count + 2);
        var previous = -1;
        foreach (var number in keep)
        {
            if (previous >= 0 && number - previous == 2)
            {
                numbers.Add(previous + 1);
            }
            else if (previous >= 0 && number - previous > 2)
            {
                numbers.Add(Gap);
            }

            numbers.Add(number);
            previous = number;
        }

        return numbers;
    }

    /// <summary>One page of a list that is already in memory (search results, the stale notes).</summary>
    public static IReadOnlyList<T> Slice<T>(IReadOnlyList<T> items, int page, int pageSize)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (pageSize <= 0)
        {
            return items;
        }

        return [.. items.Skip(Math.Max(0, page) * pageSize).Take(pageSize)];
    }

    /// <summary>'21–40 of 81', or '0 of 0' for an empty list. The last number never passes the total.</summary>
    public static string Range(int page, int pageSize, int total)
    {
        if (total <= 0)
        {
            return "0 of 0";
        }

        var size = Math.Max(1, pageSize);
        var first = (Clamp(page, total, size) * size) + 1;
        var last = Math.Min(total, first + size - 1);
        return string.Create(CultureInfo.InvariantCulture, $"{first:N0}–{last:N0} of {total:N0}");
    }
}
