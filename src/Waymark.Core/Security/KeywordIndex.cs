namespace Waymark.Core.Security;

/// <summary>
/// Finds which of many short words occur in a text in one pass (Aho-Corasick), ignoring the case of ASCII letters. The rules use it to skip every
/// rule whose words are absent, so hundreds of rules cost about one scan of the text. Words must be ASCII; a non-ASCII character in the text simply
/// ends any word in progress. Immutable and thread-safe after construction.
/// </summary>
internal sealed class KeywordIndex
{
    private const int Alphabet = 128;

    // _next[state * Alphabet + c]: the state after reading c (the full automaton, failure links already folded in).
    private readonly int[] _next;

    // The words that end in each state, including those reached through failure links.
    private readonly int[][] _ends;

    public KeywordIndex(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        Count = words.Count;

        var children = new List<int[]> { NewRow() };
        var ends = new List<List<int>> { new() };
        for (var id = 0; id < words.Count; id++)
        {
            var word = words[id];
            if (string.IsNullOrEmpty(word) || !IsAscii(word))
            {
                throw new ArgumentException($"Keyword {id} must be non-empty ASCII.", nameof(words));
            }

            var state = 0;
            foreach (var raw in word)
            {
                var c = Fold(raw);
                if (children[state][c] < 0)
                {
                    children.Add(NewRow());
                    ends.Add([]);
                    children[state][c] = children.Count - 1;
                }

                state = children[state][c];
            }

            ends[state].Add(id);
        }

        var states = children.Count;
        _next = new int[states * Alphabet];
        var fail = new int[states];
        var queue = new Queue<int>();
        for (var c = 0; c < Alphabet; c++)
        {
            var child = children[0][c];
            if (child < 0)
            {
                _next[c] = 0;
            }
            else
            {
                _next[c] = child;
                fail[child] = 0;
                queue.Enqueue(child);
            }
        }

        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            ends[state].AddRange(ends[fail[state]]);
            for (var c = 0; c < Alphabet; c++)
            {
                var child = children[state][c];
                if (child < 0)
                {
                    _next[(state * Alphabet) + c] = _next[(fail[state] * Alphabet) + c];
                }
                else
                {
                    _next[(state * Alphabet) + c] = child;
                    fail[child] = _next[(fail[state] * Alphabet) + c];
                    queue.Enqueue(child);
                }
            }
        }

        _ends = [.. ends.Select(list => list.Distinct().ToArray())];
    }

    /// <summary>How many words the index knows.</summary>
    public int Count { get; }

    /// <summary>One flag per word: true when the word occurs in the text (ignoring the case of ASCII letters).</summary>
    public bool[] Find(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = new bool[Count];
        if (Count == 0)
        {
            return found;
        }

        var state = 0;
        foreach (var raw in text)
        {
            if (raw >= Alphabet)
            {
                state = 0;
                continue;
            }

            state = _next[(state * Alphabet) + Fold(raw)];
            foreach (var id in _ends[state])
            {
                found[id] = true;
            }
        }

        return found;
    }

    public static bool IsAscii(string word) => word.All(c => c < Alphabet);

    private static int Fold(char c) => c is >= 'A' and <= 'Z' ? c + 32 : c;

    private static int[] NewRow()
    {
        var row = new int[Alphabet];
        Array.Fill(row, -1);
        return row;
    }
}
