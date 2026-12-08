using System.Globalization;
using System.Text;
using Waymark.Core.NuGetIndex;
using Waymark.Modules.NuGet.Indexing;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// Turns the API of one Java library into the entries the NuGet index holds: one per type and one per method group. Deterministic: the same types always
/// give the same ids. Sections: <c>sig</c> (where the API was read from, then the constructors), <c>methods</c>, <c>props</c> (fields and record
/// components), <c>data</c> (enum constants), <c>doc</c> and <c>rel</c>. The namespace is the Java package. An internal type keeps a fifth of its
/// prominence and says so on its card.
/// </summary>
internal sealed class MavenSymbolFactory(NuGetIndexOptions options)
{
    public const string FromSourcesLine = "// read from the sources jar";
    public const string FromClassesLine = "// read from class files: no Javadoc, and parameter names only when the library was compiled with them";

    private const int MaxSymbols = 40_000;
    private const int MaxTokenNames = 80;
    private const int SummaryChars = 400;

    private static readonly string[] ActionPrefixes =
    [
        "get", "create", "send", "add", "build", "run", "start", "open", "connect", "parse", "read", "write", "put", "delete", "list", "query", "fetch", "load",
        "save", "of", "from", "with", "to",
    ];

    /// <param name="readFrom"><c>sources</c> or <c>classes</c>.</param>
    public SymbolBuild Build(NuGetPackageKey key, IReadOnlyList<JavaApiType> types, string readFrom)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(types);
        var ordered = types.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
        var known = new Dictionary<string, (string Name, string Sid)>(StringComparer.Ordinal);
        foreach (var type in ordered)
        {
            known.TryAdd(SimpleName(type.Name), (type.Name, SymbolDocumentFactory.Sid(key, type.FullName)));
        }

        var sourceLine = readFrom == "classes" ? FromClassesLine : FromSourcesLine;
        var symbols = new List<NuGetSymbolEntry>();
        var packages = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var type in ordered)
        {
            var entry = BuildType(key, type, known, sourceLine);
            symbols.Add(entry);
            packages[type.Package] = packages.GetValueOrDefault(type.Package) + 1;
            if (type.Kind != "enum" || type.Members.Any(m => m.Kind == JavaApiModel.Method))
            {
                symbols.AddRange(BuildMethodGroups(key, type, entry.Prominence));
            }
        }

        var unique = symbols.DistinctBy(s => s.Sid, StringComparer.Ordinal).ToList();
        if (unique.Count > MaxSymbols)
        {
            unique = [.. unique.OrderByDescending(s => s.Prominence).ThenBy(s => s.Sid, StringComparer.Ordinal).Take(MaxSymbols)];
        }

        return new SymbolBuild(unique, packages);
    }

    private NuGetSymbolEntry BuildType(NuGetPackageKey key, JavaApiType type, Dictionary<string, (string Name, string Sid)> known, string sourceLine)
    {
        var sid = SymbolDocumentFactory.Sid(key, type.FullName);
        var constructors = type.Members.Where(m => m.Kind == JavaApiModel.Constructor).Select(m => m.Signature).Distinct(StringComparer.Ordinal).ToList();
        var groups = MethodGroups(type);
        var properties = type.Members
            .Where(m => m.Kind is JavaApiModel.Field or JavaApiModel.Component)
            .OrderBy(m => m.Kind == JavaApiModel.Component ? 0 : 1)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => m.Kind == JavaApiModel.Component ? $"{m.Signature}  (component)" : m.Signature)
            .ToList();
        var constants = type.Members.Where(m => m.Kind == JavaApiModel.Constant).Select(m => m.Name).ToList();
        var counts = type.Kind == "enum"
            ? string.Create(CultureInfo.InvariantCulture, $"{constants.Count} constants, {groups.Count} methods")
            : string.Create(CultureInfo.InvariantCulture, $"{constructors.Count} ctor, {groups.Count} methods, {properties.Count} fields");
        var summary = type.Doc ?? string.Empty;
        var flags = (type.Internal ? " · internal" : string.Empty) + (type.Deprecated ? " · deprecated" : string.Empty);
        var card = $"{type.Kind} {type.FullName} \u2014 {counts}{flags}" + (summary.Length > 0 ? " \u00b7 " + summary : string.Empty);

        var words = new List<string>();
        words.AddRange(SymbolText.Tokenize(SimpleName(type.Name)));
        words.AddRange(SymbolText.Tokenize(type.Package));
        words.AddRange(properties.Take(MaxTokenNames).SelectMany(p => SymbolText.Tokenize(p.Split(' ')[^1])));
        words.AddRange(groups.Take(MaxTokenNames).SelectMany(g => SymbolText.Tokenize(g[0].Name)));

        var signature = new List<string> { sourceLine, type.Header };
        signature.AddRange(constructors);
        return new NuGetSymbolEntry(
            sid,
            ToSymbolKind(type.Kind),
            SimpleName(type.Name),
            type.FullName,
            type.Package,
            null,
            type.Header,
            SymbolFormatting.Truncate(card, options.MaxCardChars),
            TypeProminence(type, groups.Count, constructors.Count, summary.Length > 0),
            JoinTokens(words),
            SymbolFormatting.Truncate(summary, SummaryChars),
            RelatedLines(type, known, sid),
            SymbolFormatting.JoinLines(signature, options.MaxLinesPerSection),
            SymbolFormatting.JoinLines(groups.Select(MethodGroupLine).ToList(), options.MaxLinesPerSection),
            SymbolFormatting.JoinLines(properties, options.MaxLinesPerSection),
            SymbolFormatting.JoinLines(constants, options.MaxLinesPerSection),
            DocSection(summary));
    }

    private IEnumerable<NuGetSymbolEntry> BuildMethodGroups(NuGetPackageKey key, JavaApiType type, double typeProminence)
    {
        var typeSid = SymbolDocumentFactory.Sid(key, type.FullName);
        foreach (var group in MethodGroups(type))
        {
            var first = group[0];
            var full = $"{type.FullName}.{first.Name}";
            var summary = group.Select(m => m.Doc).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? string.Empty;
            var overloads = group
                .Select(m => m.Signature)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(line => line.Length)
                .ThenBy(line => line, StringComparer.Ordinal)
                .Take(options.MaxOverloadsPerExpand)
                .ToList();
            var extra = group.Count - 1;
            var card = $"{SimpleName(type.Name)}.{first.Signature}" + (extra > 0 ? string.Create(CultureInfo.InvariantCulture, $" (+{extra})") : string.Empty);
            var words = new List<string>();
            words.AddRange(SymbolText.Tokenize(first.Name));
            words.AddRange(SymbolText.Tokenize(SimpleName(type.Name)));
            yield return new NuGetSymbolEntry(
                SymbolDocumentFactory.Sid(key, full),
                NuGetSymbolKind.MethodGroup,
                first.Name,
                full,
                type.Package,
                type.Name,
                $"method {full}",
                SymbolFormatting.Truncate(card, options.MaxCardChars),
                MethodProminence(typeProminence * 0.6, first.Name, summary.Length > 0, group.All(m => m.Static)),
                JoinTokens(words),
                SymbolFormatting.Truncate(summary, SummaryChars),
                $"{SimpleName(type.Name)}={typeSid}",
                SymbolFormatting.JoinLines(overloads, options.MaxLinesPerSection),
                string.Empty,
                string.Empty,
                string.Empty,
                DocSection(summary));
        }
    }

    private static List<List<JavaApiMember>> MethodGroups(JavaApiType type) =>
        type.Members
            .Where(m => m.Kind == JavaApiModel.Method)
            .GroupBy(m => m.Name, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.ToList())
            .ToList();

    private static string MethodGroupLine(List<JavaApiMember> group) =>
        group.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $"{group[0].Signature}   // +{group.Count - 1} overloads") : group[0].Signature;

    private static string RelatedLines(JavaApiType type, Dictionary<string, (string Name, string Sid)> known, string ownSid) =>
        string.Join('\n', (type.BaseList ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(b => SimpleName(b.Split('<')[0].Trim()))
            .Distinct(StringComparer.Ordinal)
            .Where(known.ContainsKey)
            .Select(name => known[name])
            .Where(item => !string.Equals(item.Sid, ownSid, StringComparison.Ordinal))
            .Take(12)
            .Select(item => $"{SimpleName(item.Name)}={item.Sid}"));

    private static string DocSection(string summary) =>
        summary.Length == 0 ? string.Empty : SymbolFormatting.DocJson(new XmlDocEntry { Summary = summary });

    private static string SimpleName(string name) => name[(name.LastIndexOf('.') + 1)..];

    private static double TypeProminence(JavaApiType type, int methodGroups, int constructors, bool hasSummary)
    {
        var score = 100 + Math.Min(45, methodGroups * 0.65);
        score += constructors > 0 ? 12 : 0;
        score += hasSummary ? 10 : 0;
        score -= type.Name.Contains('.', StringComparison.Ordinal) ? 20 : 0;
        score -= type.Kind is "enum" or "annotation" ? 15 : 0;
        score -= methodGroups == 0 && constructors == 0 ? 15 : 0;
        score -= type.Deprecated ? 30 : 0;
        if (type.Name.EndsWith("Exception", StringComparison.Ordinal))
        {
            score -= 20;
        }

        score = Math.Clamp(score, 1, 400);
        return type.Internal ? Math.Max(1, score / 5) : score;
    }

    private static double MethodProminence(double baseScore, string name, bool hasSummary, bool isStatic)
    {
        var score = baseScore;
        score += ActionPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) ? 8 : 0;
        score += hasSummary ? 8 : 0;
        score += isStatic && name is "of" or "from" or "builder" or "create" or "newInstance" ? 6 : 0;
        return Math.Clamp(score, 1, 400);
    }

    private string JoinTokens(IEnumerable<string> words)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var text = new StringBuilder();
        foreach (var word in words)
        {
            if (!seen.Add(word))
            {
                continue;
            }

            if (text.Length + word.Length + 1 > options.MaxTokenFieldChars)
            {
                break;
            }

            if (text.Length > 0)
            {
                text.Append(' ');
            }

            text.Append(word);
        }

        return text.ToString();
    }

    private static NuGetSymbolKind ToSymbolKind(string kind) => kind switch
    {
        "interface" or "annotation" => NuGetSymbolKind.Interface,
        "enum" => NuGetSymbolKind.Enum,
        _ => NuGetSymbolKind.Class,
    };
}
