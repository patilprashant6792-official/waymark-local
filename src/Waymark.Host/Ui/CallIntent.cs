using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Waymark.Logging;

namespace Waymark.Host.Ui;

/// <summary>
/// What a call asked for, in a few words, for a call that gave no reason: "Find “AKIA” in tests/**", "Read LineView.cs lines 1–40",
/// "Recall list “home live line”", "Look up “MudIcon” in MudBlazor 9.14.0", "git log". It is built from the tool's name and the call's own
/// arguments, not from a list of tools: the verb comes from the words of the tool name, the object from the arguments that say most about a call
/// (a query, a method, a file, a package, an action, ids), so a new tool is described too. Values with a secret-like name are left out and
/// every value is scrubbed. The Home line shows it where Claude's reason would be, marked as read from the arguments.
/// </summary>
public static partial class CallIntent
{
    public const int MaxChars = 140;
    private const int MaxValueChars = 60;
    private const int MaxFiles = 3;

    /// <summary>The arguments read from a call, the ones that describe it best first. The store reads only these from the kept input.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "action", "query", "methodName", "memberName", "typeName", "className", "relativeFilePath", "file", "path", "folderPath", "from", "to",
        "startLine", "endLine", "pathGlob", "find", "with", "packageId", "version", "ecosystem", "identifiers", "ids", "noteIds", "name",
        "runId", "revision", "since", "searchPattern", "script", "text", "workspace", "filesJson",
        AgentLineView.AgentArgument, AgentLineView.PromptArgument, AgentLineView.TaskArgument, AgentLineView.TasksArgument, AgentLineView.ConversationArgument,
        AgentLineView.SpecsArgument, AgentLineView.RequestArgument,
    ];

    // The first word of a tool's name after its group (code_, file_, pkg_...) gives the verb; an unknown word is used as it is.
    private static readonly Dictionary<string, string> Verbs = new(StringComparer.Ordinal)
    {
        ["read"] = "Read", ["grep"] = "Find", ["search"] = "Search", ["outline"] = "Outline", ["method"] = "Read", ["skeleton"] = "Map",
        ["folder"] = "List", ["callers"] = "Who calls", ["types"] = "Who implements", ["changes"] = "Changes since", ["recall"] = "Recall",
        ["save"] = "Save", ["write"] = "Write", ["edit"] = "Edit", ["replace"] = "Replace", ["move"] = "Move", ["delete"] = "Delete",
        ["create"] = "Create", ["find"] = "Look up", ["expand"] = "Expand", ["guide"] = "Read the guide", ["list"] = "List runs",
        ["output"] = "Output of", ["wait"] = "Wait for", ["stop"] = "Stop", ["terminal"] = "Terminal", ["git"] = "git", ["project"] = "Project",
        ["proc"] = "Processes", ["shell"] = "Shell",
    };

    /// <summary>The words for a call, or null when there is nothing to say beyond the tool's name.</summary>
    public static string? Describe(string tool, IReadOnlyDictionary<string, string> arguments)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(arguments);
        string? Get(string name) => arguments.TryGetValue(name, out var value) && !LogScrubber.IsSensitiveKey(name) && Clean(value) is { } clean ? clean : null;

        if (string.Equals(tool, Waymark.Core.Agents.AgentPrompt.AgentToolName, StringComparison.Ordinal))
        {
            // Which agent, and what about: neither is in the names other tools use. Of new agents only the names, taken before the text is cut.
            return AgentLineView.Asks(name => name == AgentLineView.SpecsArgument ? AgentLineView.SpecNames(arguments.GetValueOrDefault(name)) : Get(name));
        }
        var parts = new List<string>();
        var verb = VerbOf(tool);
        // The action follows the verb in lower case: "Recall list", "Save edit note".
        parts.Add(Get("action") is { } action ? $"{verb} {Humanize(action).ToLowerInvariant()}" : verb);

        if ((Get("query") ?? Get("find") ?? Get("searchPattern")) is { } query)
        {
            parts.Add(Get("with") is { } with && Get("find") is not null ? $"“{query}” → “{with}”" : $"“{query}”");
        }

        var member = Get("methodName") ?? Get("memberName") ?? Get("typeName") ?? Get("className");
        if (member is not null)
        {
            parts.Add(member.Replace(",", ", ", StringComparison.Ordinal));
        }

        if (Files(Get("relativeFilePath") ?? Get("file") ?? Get("path") ?? Get("folderPath") ?? Clean(Files(PathsIn(arguments.GetValueOrDefault("filesJson"))))) is { } files)
        {
            parts.Add(member is null ? files : "in " + files);
            if (Get("startLine") is { } start)
            {
                parts.Add(Get("endLine") is { } end && end != start ? $"lines {start}–{end}" : $"line {start}");
            }
        }
        else if (Get("from") is { } from && Get("to") is { } to)
        {
            parts.Add($"{Files(from)} → {Files(to)}");
        }

        if (Get("pathGlob") is { } glob)
        {
            parts.Add("in " + glob);
        }

        if (Get("packageId") is { } package)
        {
            var named = Get("version") is { } version ? $"{package} {version}" : package;
            parts.Add(parts.Count > 1 ? "in " + named : named);
        }

        var reference = Get("name") ?? (Get("runId") is { } run ? "run " + run : null);
        reference ??= Get("ids") is { } ids ? "#" + ids.Trim('[', ']').Replace(",", ", #", StringComparison.Ordinal) : null;
        reference ??= Get("noteIds") is { } notes ? "note #" + notes.Replace(",", ", #", StringComparison.Ordinal) : null;
        reference ??= Get("revision") ?? Get("since");
        if (reference is not null)
        {
            parts.Add(reference);
        }

        // Nothing more specific: the identifiers, a script's first line or a short text, and last the workspace the call names.
        if (parts.Count == 1)
        {
            var fallback = Get("identifiers") ?? FirstLine(Get("script")) ?? Get("text") ?? Get("workspace");
            if (fallback is not null)
            {
                parts.Add(fallback);
            }
        }

        // Only the verb (and the action, which the line already shows beside the tool): nothing worth saying.
        if (parts.Count == 1)
        {
            return null;
        }

        var text = string.Join(' ', parts);
        return text.Length <= MaxChars ? text : text[..(MaxChars - 3)] + "...";
    }

    /// <summary>The same, from the arguments of a call as the MCP server received them.</summary>
    public static string? Describe(string tool, IDictionary<string, JsonElement>? arguments)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments is not null)
        {
            foreach (var name in Names)
            {
                if (arguments.TryGetValue(name, out var value) && TextOf(value) is { } text)
                {
                    values[name] = text;
                }
            }
        }

        return Describe(tool, values);
    }

    private static string? TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.Array => value.GetRawText(),
        _ => null,
    };

    private static string VerbOf(string tool)
    {
        var words = tool.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return tool;
        }

        // "cmd_git" → git, "code_folder_files" → List, "waymark_guide" → Read the guide; a one-word tool is its own verb.
        var key = words.Length > 1 ? words[1] : words[0];
        return Verbs.TryGetValue(key, out var verb) ? verb : Humanize(string.Join(' ', words.Skip(words.Length > 1 ? 1 : 0)));
    }

    // "save_feature_map" → "save feature map"; a camel-case word is split too.
    private static string Humanize(string text)
    {
        var words = new StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '_' or '-' or '.')
            {
                words.Append(' ');
            }
            else if (char.IsUpper(c) && i > 0 && char.IsLower(text[i - 1]))
            {
                words.Append(' ').Append(char.ToLowerInvariant(c));
            }
            else
            {
                words.Append(c);
            }
        }

        var result = words.ToString().Trim();
        return result.Length == 0 ? result : char.ToUpper(result[0], CultureInfo.InvariantCulture) + result[1..];
    }

    // Files given as JSON (file_write) name their paths inside it. Read as text, because the kept copy of a long input holds only its start.
    private static string? PathsIn(string? filesJson) =>
        filesJson is null ? null : string.Join(',', FilePath().Matches(filesJson).Select(match => match.Groups[1].Value)) is { Length: > 0 } paths ? paths : null;

    [GeneratedRegex("\"(?:relativeFilePath|toFolder)\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex FilePath();
    // A file path is shown by its name; several ("A.cs,B.cs") by the first few names.
    private static string? Files(string? paths)
    {
        if (paths is null)
        {
            return null;
        }

        var names = paths.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => path.TrimEnd('/', '\\'))
            .Select(path => path.LastIndexOfAny(['/', '\\']) is var cut and >= 0 && cut < path.Length - 1 ? path[(cut + 1)..] : path)
            .Where(name => name.Length > 0)
            .ToList();
        if (names.Count == 0)
        {
            return null;
        }

        var shown = string.Join(", ", names.Take(MaxFiles));
        return names.Count > MaxFiles ? $"{shown} +{names.Count - MaxFiles}" : shown;
    }

    private static string? FirstLine(string? text) =>
        text?.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var line = LogScrubber.Scrub(string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        return line.Length <= MaxValueChars ? line : line[..MaxValueChars] + "...";
    }
}
