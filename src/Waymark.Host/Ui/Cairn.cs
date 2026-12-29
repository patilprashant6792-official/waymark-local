using System.Globalization;
using System.Text;
using Waymark.Core.Tools;

namespace Waymark.Host.Ui;

/// <summary>One call of a run as a stone: which family of tools it used, and whether it failed.</summary>
public sealed record CairnStone(ToolGroup Group, bool Failed);

/// <summary>All stones of one colour as one path, so a page of three hundred runs sends hundreds of shapes and not tens of thousands.</summary>
/// <param name="Css">The family's colour class, or <see cref="Cairn.FailedCss"/>.</param>
public sealed record CairnLayer(string Css, string Path);

/// <summary>A run's calls drawn as a small pile of stones, the first call at its foot.</summary>
/// <param name="CallsPerStone">1, or how many calls each stone stands for in a very long run.</param>
public sealed record CairnDrawing(int Width, int Height, IReadOnlyList<CairnLayer> Layers, int Stones, int CallsPerStone);

/// <summary>Lays stones into a cairn: wide at the foot, narrow at the top, each a little out of line. The same run always gives the same cairn. Pure.</summary>
public static class Cairn
{
    public const int MaxStones = 240;
    public const string FailedCss = "err";

    private const double StoneHeight = 5;
    private const double Gap = 1;
    private const double Corner = 1.9;
    private const int Modulus = 233_280;

    /// <param name="seed">What gives the run its own shape: its id.</param>
    /// <returns>Null for a run without calls.</returns>
    public static CairnDrawing? Draw(IReadOnlyList<CairnStone> calls, long seed)
    {
        ArgumentNullException.ThrowIfNull(calls);
        if (calls.Count == 0)
        {
            return null;
        }

        var perStone = (calls.Count + MaxStones - 1) / MaxStones;
        var stones = perStone == 1 ? calls : [.. calls.Chunk(perStone).Select(Together)];
        var state = ((Math.Abs(seed % Modulus) * 9_301) + 49_297) % Modulus;
        double Next()
        {
            state = ((state * 9_301) + 49_297) % Modulus;
            return state / (double)Modulus;
        }

        var wide = Math.Max(12, 7 * Math.Sqrt(stones.Count));
        var sizes = stones.Select(_ => 4.8 + (Next() * 5)).ToArray();
        var rows = Rows(sizes, wide);
        var width = (int)Math.Ceiling(wide + 7);
        var height = (int)Math.Ceiling((rows.Count * (StoneHeight + Gap)) + 1);
        var paths = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        for (var y = 0; y < rows.Count; y++)
        {
            var (from, count, rowWide) = rows[y];
            var x = ((width - (rowWide - Gap)) / 2) + (y == 0 ? 0 : (Next() - 0.5) * 3);
            var top = height - ((y + 1) * (StoneHeight + Gap)) + Gap;
            for (var i = from; i < from + count; i++)
            {
                var css = stones[i].Failed ? FailedCss : ToolGroups.Css(stones[i].Group);
                if (!paths.TryGetValue(css, out var path))
                {
                    paths[css] = path = new StringBuilder();
                }

                Stone(path, x, top, sizes[i]);
                x += sizes[i] + Gap;
            }
        }

        return new CairnDrawing(width, height, [.. paths.Select(pair => new CairnLayer(pair.Key, pair.Value.ToString()))], stones.Count, perStone);
    }

    // Tries a taller pile until the stones fit into one that narrows to a third of its foot.
    private static List<(int From, int Count, double Wide)> Rows(double[] sizes, double foot)
    {
        List<(int From, int Count, double Wide)> rows = [];
        for (var total = 2d; total < 60; total += 0.5)
        {
            rows = [];
            var from = 0;
            var wide = 0d;
            for (var i = 0; i < sizes.Length; i++)
            {
                if (i > from && wide + sizes[i] > foot * (1 - (0.7 * Math.Min(1, rows.Count / total))))
                {
                    rows.Add((from, i - from, wide));
                    from = i;
                    wide = 0;
                }

                wide += sizes[i] + Gap;
            }

            rows.Add((from, sizes.Length - from, wide));
            if (rows.Count <= total + 1)
            {
                break;
            }
        }

        return rows;
    }

    // One stone for several calls: the family most of them used; failed when at least half of them did.
    private static CairnStone Together(CairnStone[] calls) =>
        new(calls.GroupBy(call => call.Group).OrderByDescending(group => group.Count()).First().Key, calls.Count(call => call.Failed) * 2 >= calls.Length);

    private static void Stone(StringBuilder path, double x, double top, double wide)
    {
        var across = N(wide - (2 * Corner));
        var down = N(StoneHeight - (2 * Corner));
        var c = N(Corner);
        path.Append(CultureInfo.InvariantCulture, $"M{N(x + Corner)} {N(top)}h{across}q{c} 0 {c} {c}v{down}q0 {c} -{c} {c}h-{across}q-{c} 0 -{c} -{c}v-{down}q0 -{c} {c} -{c}z");
    }

    private static string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
