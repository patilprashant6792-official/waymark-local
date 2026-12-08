namespace Waymark.Languages.Java;

/// <summary>
/// The type a JDK container method returns, read from the receiver's declared type arguments: <c>accounts.get(n)</c> on a
/// <c>Map&lt;String, Account&gt;</c> is an <c>Account</c>, so a call on its result has a known receiver (Java lab known finding 11:
/// <c>accounts.get(number).bookings()</c> linked by name only). Only well-known JDK types and methods that return an element are listed; anything
/// else stays unknown, as before.
/// </summary>
internal static class JavaGenericReturns
{
    private static readonly HashSet<string> MapTypes = new(StringComparer.Ordinal)
    {
        "Map", "HashMap", "LinkedHashMap", "TreeMap", "SortedMap", "NavigableMap", "ConcurrentMap", "ConcurrentHashMap", "ConcurrentSkipListMap",
        "EnumMap", "Hashtable", "WeakHashMap", "IdentityHashMap", "SequencedMap",
    };

    private static readonly HashSet<string> MapValueMethods = new(StringComparer.Ordinal)
    {
        "get", "getOrDefault", "remove", "put", "putIfAbsent", "computeIfAbsent", "computeIfPresent", "compute", "merge", "replace",
    };

    private static readonly HashSet<string> SequenceTypes = new(StringComparer.Ordinal)
    {
        "List", "ArrayList", "LinkedList", "Vector", "Stack", "CopyOnWriteArrayList", "SequencedCollection", "Deque", "ArrayDeque", "Queue",
        "PriorityQueue", "BlockingQueue", "LinkedBlockingQueue", "ArrayBlockingQueue", "ConcurrentLinkedQueue", "ConcurrentLinkedDeque", "SortedSet",
        "NavigableSet", "TreeSet", "SequencedSet", "LinkedHashSet",
    };

    private static readonly HashSet<string> SequenceElementMethods = new(StringComparer.Ordinal)
    {
        "get", "getFirst", "getLast", "removeFirst", "removeLast", "poll", "pollFirst", "pollLast", "peek", "peekFirst", "peekLast", "element",
        "pop", "first", "last", "take", "floor", "ceiling", "higher", "lower",
    };

    private static readonly Dictionary<string, HashSet<string>> SingleValueTypes = new(StringComparer.Ordinal)
    {
        ["Optional"] = new(StringComparer.Ordinal) { "get", "orElse", "orElseGet", "orElseThrow" },
        ["Iterator"] = new(StringComparer.Ordinal) { "next" },
        ["ListIterator"] = new(StringComparer.Ordinal) { "next", "previous" },
        ["Supplier"] = new(StringComparer.Ordinal) { "get" },
        ["AtomicReference"] = new(StringComparer.Ordinal) { "get", "getAndSet", "getPlain", "getAcquire" },
        ["ThreadLocal"] = new(StringComparer.Ordinal) { "get" },
        ["Future"] = new(StringComparer.Ordinal) { "get", "resultNow" },
        ["CompletableFuture"] = new(StringComparer.Ordinal) { "get", "join", "getNow", "resultNow" },
        ["Callable"] = new(StringComparer.Ordinal) { "call" },
    };

    /// <summary>The simple name of what <paramref name="method"/> returns on a receiver declared as <paramref name="declaredType"/>, or null.</summary>
    public static string? ReturnOf(string? declaredType, string method)
    {
        if (string.IsNullOrWhiteSpace(declaredType) || string.IsNullOrEmpty(method))
        {
            return null;
        }

        var open = declaredType.IndexOf('<', StringComparison.Ordinal);
        var close = declaredType.LastIndexOf('>');
        if (open <= 0 || close <= open)
        {
            return null;
        }

        var baseName = JavaText.SimpleName(declaredType[..open].Trim());
        var arguments = SplitArguments(declaredType[(open + 1)..close]);
        string? argument = null;
        if (baseName is not null && MapTypes.Contains(baseName) && arguments.Count == 2 && MapValueMethods.Contains(method))
        {
            argument = arguments[1];
        }
        else if (baseName is not null && SequenceTypes.Contains(baseName) && arguments.Count == 1 && SequenceElementMethods.Contains(method))
        {
            argument = arguments[0];
        }
        else if (baseName is not null && arguments.Count == 1 && SingleValueTypes.TryGetValue(baseName, out var methods) && methods.Contains(method))
        {
            argument = arguments[0];
        }

        return argument is null ? null : ElementName(argument);
    }

    // Account, ? extends Account → Account; a wildcard alone, an array or a type variable written as one capital stays unknown.
    private static string? ElementName(string argument)
    {
        var text = argument.Trim();
        if (text.StartsWith('?'))
        {
            var bound = text.IndexOf("extends", StringComparison.Ordinal);
            if (bound < 0)
            {
                return null;
            }

            text = text[(bound + "extends".Length)..].Trim();
        }

        if (text.Length == 0 || JavaText.IsArray(text) || (text.Length == 1 && char.IsUpper(text[0])))
        {
            return null;
        }

        return JavaText.SimpleName(text);
    }

    private static List<string> SplitArguments(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<':
                    depth++;
                    break;
                case '>':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(text[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }

        parts.Add(text[start..].Trim());
        return parts.Where(p => p.Length > 0).ToList();
    }
}
