using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Waymark.Core.Agents;

/// <summary>
/// The one place that says what a valid agent and a valid task are, and how input is cleaned before it is saved: names, sizes, limits and the
/// agents it may call. Jobs have their own rules (<see cref="AgentJobRules"/>). Host-side checks (the provider exists, the tools, workspaces and
/// called agents exist) come on top of these.
/// </summary>
public static partial class AgentRules
{
    public const string ClientPrefix = "agent:";

    /// <summary>The one example of a name every message gives.</summary>
    public const string NameExample = "memory-curator";

    public const int MaxNameLength = 40;
    public const int MaxDescriptionLength = 300;
    public const int MaxInstructionsLength = 20_000;

    /// <summary>A few lines: every run of the agent reads it, and so does the agent that sorts the wall.</summary>
    public const int MaxNewsLength = 1_000;
    public const int MaxPromptLength = 20_000;
    public const int MaxModelLength = 100;
    public const int MaxTools = 200;
    public const int MaxWorkspaces = 50;
    public const int MaxWorkspaceNameLength = 200;

    public const int MinTurns = 1;
    public const int MaxTurns = 100;
    public const int MinTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 7_200;
    public const int MaxDelegates = 50;
    public const long MaxDailyTokenBudget = 10_000_000_000;

    /// <summary>30 turns, 15 minutes a task, 2 million tokens a day.</summary>
    public static AgentLimits DefaultLimits { get; } = new(30, 900, 2_000_000);
    /// <summary>
    /// How much of an agent's answer is kept and handed on whole. An agent already boils down what it read, so a cut loses what the asker needs; this
    /// stays below what one tool call returns (<c>Waymark:Tools:MaxOutputChars</c>, 60,000), with room for the lines around the answer.
    /// </summary>
    public const int MaxAnswerChars = 50_000;

    public static string ClientIdOf(string name) => ClientPrefix + name;

    /// <summary>The agent behind a client id (<see cref="ClientIdOf"/>); null for any other client.</summary>
    public static string? NameOf(string? clientId) =>
        clientId is not null && clientId.Length > ClientPrefix.Length && clientId.StartsWith(ClientPrefix, StringComparison.Ordinal) ? clientId[ClientPrefix.Length..] : null;

    /// <summary>Lower-case letters, digits and single hyphens, 2 to 40 characters, starting and ending with a letter or digit: memory-curator.</summary>
    public static bool IsValidName(string? name) =>
        name is { Length: >= 2 and <= MaxNameLength } && NamePattern().IsMatch(name);

    public static bool IsValidToolName(string? name) => name is { Length: > 0 and <= 64 } && ToolPattern().IsMatch(name);

    /// <summary>
    /// Cleans the settings (trims, lower-cases the name and tools, drops duplicates, sorts the tools) and checks every rule. Errors are
    /// sentences the owner can act on; none means <paramref name="normalized"/> is ready to save.
    /// </summary>
    public static IReadOnlyList<string> Normalize(AgentSettings input, out AgentSettings normalized)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new List<string>();

        var name = (input.Name ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidName(name))
        {
            errors.Add($"The name must be 2 to {MaxNameLength} lower-case letters, digits or single hyphens, such as {NameExample}.");
        }

        var description = OneLine(input.Description);
        if (description.Length > MaxDescriptionLength)
        {
            errors.Add($"The description can be at most {MaxDescriptionLength} characters.");
        }

        var provider = (input.Provider ?? string.Empty).Trim().ToLowerInvariant();
        if (provider.Length == 0 || !ProviderPattern().IsMatch(provider))
        {
            errors.Add("Choose a provider.");
        }

        var model = (input.Model ?? string.Empty).Trim();
        if (model.Length == 0 || model.Length > MaxModelLength || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            errors.Add("Choose a model: its id, such as claude-haiku-5-5, with no spaces.");
        }

        var instructions = (input.Instructions ?? string.Empty).Trim();
        if (instructions.Length == 0)
        {
            errors.Add("Write the agent's instructions: what it works on and how.");
        }
        else if (instructions.Length > MaxInstructionsLength)
        {
            errors.Add($"The instructions can be at most {MaxInstructionsLength:N0} characters.");
        }

        // A withheld tool (waymark_guide) is dropped, not refused: agents saved before it was withheld still hold it, and saving them cleans it up.
        var tools = (input.Tools ?? [])
            .Select(tool => (tool ?? string.Empty).Trim().ToLowerInvariant())
            .Where(tool => tool.Length > 0 && !AgentToolProfiles.IsWithheld(tool))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        // The one agent that needs none: it judges a text it is handed and must not be able to do anything a script could talk it into.
        if (tools.Count == 0 && !BuiltInAgents.WorksWithoutTools(name))
        {
            errors.Add("Give the agent at least one tool, or pick a preset.");
        }
        else if (tools.Count > MaxTools)
        {
            errors.Add($"An agent can have at most {MaxTools} tools.");
        }
        else if (tools.FirstOrDefault(tool => !IsValidToolName(tool)) is { } badTool)
        {
            errors.Add($"'{badTool}' is not a tool name.");
        }

        var workspaces = (input.Workspaces ?? [])
            .Select(workspace => (workspace ?? string.Empty).Trim())
            .Where(workspace => workspace.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (workspaces.Count > MaxWorkspaces)
        {
            errors.Add($"An agent can be limited to at most {MaxWorkspaces} workspaces.");
        }

        if (workspaces.Any(workspace => workspace == "*" || workspace.Length > MaxWorkspaceNameLength))
        {
            errors.Add("List workspaces by name; leave the list empty to allow every workspace.");
        }

        var limits = input.Limits ?? DefaultLimits;
        if (limits.MaxTurns is < MinTurns or > MaxTurns)
        {
            errors.Add($"Max turns must be between {MinTurns} and {MaxTurns}.");
        }

        if (limits.TaskTimeoutSeconds is < MinTimeoutSeconds or > MaxTimeoutSeconds)
        {
            errors.Add($"Time limit (minutes) must be between {(MinTimeoutSeconds / 60d).ToString("0.#", CultureInfo.InvariantCulture)} and {MaxTimeoutSeconds / 60}.");
        }

        if (limits.DailyTokenBudget is < 0 or > MaxDailyTokenBudget)
        {
            errors.Add("The daily token budget must be 0 (no budget) or a positive number.");
        }

        var delegates = (input.Delegates ?? []).Where(id => id > 0).Distinct().Order().ToList();
        if (delegates.Count > MaxDelegates)
        {
            errors.Add($"An agent can call at most {MaxDelegates} other agents.");
        }

        if (!Enum.IsDefined(input.Kind))
        {
            errors.Add("Choose whether the agent takes single tasks or holds conversations.");
        }

        var news = (input.News ?? string.Empty).Trim();
        if (news.Length > MaxNewsLength)
        {
            errors.Add($"What it should tell you about can be at most {MaxNewsLength:N0} characters.");
        }

        normalized = new AgentSettings(name, description, provider, model, instructions, tools, workspaces, input.ApprovalMode, limits, delegates, input.Enabled, input.Kind, news);
        return errors;
    }

    /// <summary>Null when the prompt can be queued; otherwise why not.</summary>
    public static string? PromptError(string? prompt)
    {
        var text = (prompt ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return "Say what the agent should do.";
        }

        return text.Length > MaxPromptLength ? $"The task can be at most {MaxPromptLength:N0} characters." : null;
    }

    /// <summary>An empty list allows every workspace; otherwise the name must be in it, ignoring case.</summary>
    public static bool AllowsWorkspace(IReadOnlyCollection<string> allowed, string workspace)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        return allowed.Count == 0 || allowed.Contains(workspace, StringComparer.OrdinalIgnoreCase);
    }


    /// <summary>The text on one line: a line break or another control character, with the spaces around it, becomes one space, so no two words run together.</summary>
    public static string OneLine(string? text)
    {
        var line = new StringBuilder();
        var source = (text ?? string.Empty).Trim();
        for (var at = 0; at < source.Length;)
        {
            var end = at;
            var broken = false;
            while (end < source.Length && (char.IsWhiteSpace(source[end]) || char.IsControl(source[end])))
            {
                broken |= char.IsControl(source[end]);
                end++;
            }

            if (end == at)
            {
                line.Append(source[at++]);
                continue;
            }

            line.Append(broken ? " " : source[at..end]);
            at = end;
        }

        return line.ToString().Trim();
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9]|-(?=[a-z0-9]))*$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[a-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolPattern();

    [GeneratedRegex("^[a-z0-9-]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderPattern();
}
