using System.Text.RegularExpressions;

namespace Waymark.Core.Agents;

/// <summary>The names, the limits and the pure decisions of the wall.</summary>
public static partial class WallRules
{
    /// <summary>What every agent reports with. It is given to all of them, so no settings page offers it.</summary>
    public const string ToolName = "wall";

    public const string ReviewTool = "wall_review";
    public const string DecideTool = "wall_decide";

    /// <summary>The agent that keeps the wall. It reads neither code nor memory, so it is the one built-in agent that works outside every workspace.</summary>
    public const string HeraldName = BuiltInAgents.NamePrefix + "herald";

    /// <summary>The name on Waymark's own posts.</summary>
    public const string SystemName = "Waymark";

    public const int MaxAsksPerRun = AgentReportRules.MaxPointsPerRun;
    public const int MaxPostsPerRun = 2;
    public const int MaxTitleChars = 160;
    public const int MaxBodyChars = 2_000;
    public const int MaxReasonChars = 200;
    public const int MaxOptions = 4;
    public const int MaxOptionChars = 60;
    public const int MaxTargets = 6;

    /// <summary>How much one review shows: what a small model can judge with care.</summary>
    public const int ReviewSize = 20;

    public const int BriefOpen = 15;
    public const int BriefAnswered = 8;
    public const int BriefChars = 140;
    public const int MaxHouseRulesChars = 1_200;

    /// <summary>How long a verdict may take before the owner sees a question as it was asked.</summary>
    public static readonly TimeSpan VerdictWait = TimeSpan.FromMinutes(2);

    /// <summary>The same while a review is under way: it is worth waiting for.</summary>
    public static readonly TimeSpan VerdictWaitInReview = TimeSpan.FromMinutes(8);

    /// <summary>How long an agent that asks again gets the old answer.</summary>
    public static readonly TimeSpan AnswerHolds = TimeSpan.FromDays(14);

    public static readonly TimeSpan Snooze = TimeSpan.FromDays(1);
    public static readonly TimeSpan HeldKept = TimeSpan.FromDays(14);

    /// <summary>How long a question waits for the owner after it was asked last, before it closes by itself.</summary>
    public static readonly TimeSpan UnansweredKept = TimeSpan.FromDays(30);

    private const int NamedWeight = 3;
    private const double LeastAlike = 0.25;
    private static readonly int[] TellAgain = [3, 5, 10, 20, 50, 100];
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "is", "it", "its", "was", "be", "to", "of", "in", "on", "and", "or", "that", "this", "for", "your", "you", "i", "should", "whether", "with", "by", "at", "are", "not",
        "from", "still", "open", "earlier", "runs", "confirm", "say",
    };

    public static bool IsWallTool(string tool) => tool is ToolName or ReviewTool or DecideTool;

    public static bool IsHerald(string? agentName) => string.Equals(agentName, HeraldName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a question that was now asked this often is worth telling the owner again.</summary>
    public static bool TellsAgain(int timesAsked) => Array.IndexOf(TellAgain, timesAsked) >= 0;

    /// <summary>
    /// The questions most like a text, the closest first. It only proposes: whether two are the same is judged by an agent, because a wrong guess would hide a
    /// question. What names a thing (a note's number, a time, a member) weighs more than an ordinary word.
    /// </summary>
    public static IReadOnlyList<WallQuestion> Candidates(string text, IEnumerable<WallQuestion> questions, int top)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(questions);
        var words = Words(text);
        return
        [
            .. questions.Select(question => (question, Score: Alike(words, Words(question.Text))))
                .Where(pair => pair.Score >= LeastAlike)
                .OrderByDescending(pair => pair.Score)
                .ThenByDescending(pair => pair.question.TimesAsked)
                .ThenBy(pair => pair.question.Id)
                .Take(top)
                .Select(pair => pair.question),
        ];
    }

    /// <summary>One line without the spaces around it; null when nothing is left.</summary>
    public static string? OneLine(string? text)
    {
        var line = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length == 0 ? null : line;
    }

    public static string Cut(string text, int chars)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= chars)
        {
            return text;
        }

        var keep = chars - 1;
        return text[..(char.IsHighSurrogate(text[keep - 1]) ? keep - 1 : keep)] + "\u2026";
    }

    /// <summary>
    /// The first thing in a text that only someone who saw the agent's work can read: the number of a note, flow or task, or a place in the source. Null
    /// when there is none. A small model writes these however often it is told not to, so news that has one goes back to be said in words.
    /// </summary>
    public static string? MarkOfWork(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WorkMark().Match(text) is { Success: true } mark ? mark.Value : null;
    }
    private static double Alike(Dictionary<string, int> one, Dictionary<string, int> other)
    {
        // Against the shorter of the two: a long line that repeats several questions is like each of them.
        var least = Math.Min(one.Values.Sum(), other.Values.Sum());
        return least == 0 ? 0 : (double)one.Where(word => other.ContainsKey(word.Key)).Sum(word => word.Value) / least;
    }

    private static Dictionary<string, int> Words(string text) =>
        Word().Matches(text).Select(match => match.Value.TrimEnd('.', ':', '-')).Where(word => word.Length > 0)
            .Select(word => (Key: word.ToLowerInvariant(), Named: word.Any(char.IsDigit) || word.Contains('.', StringComparison.Ordinal) || word.Skip(1).Any(char.IsUpper)))
            .Where(word => !Filler.Contains(word.Key))
            .GroupBy(word => word.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Any(word => word.Named) ? NamedWeight : 1, StringComparer.Ordinal);

    [GeneratedRegex(@"[#\p{L}\p{N}][\p{L}\p{N}_.:\-]*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Word();

    // A number of Waymark's own records, or a source file with its folder or its line. An address on the web is neither.
    [GeneratedRegex(
        @"\b(?:notes?|flows?|tasks?|repairs?)\s+#\d+|(?<![:/\\\w.-])[\w.-]+(?:[/\\][\w.-]+)+\.(?:cs|razor|ts|tsx|js|jsx|vue|svelte|py|java|kt|go|rs|php|rb|swift|dart|sql|css|html|json|ya?ml|xml|md)\b|[\w-]+\.(?:cs|razor|ts|tsx|js|jsx|vue|svelte|py|java|kt|go|rs|php|rb|swift|dart|sql|css|html|json|ya?ml|xml|md):\d+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 200)]
    private static partial Regex WorkMark();
}
