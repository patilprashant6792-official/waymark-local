using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>How the pages say what a request to create or change agents asks for, and what the owner lets Claude do. Pure, so it is tested on its own.</summary>
public static class AgentRequestView
{
    private static readonly IReadOnlyDictionary<string, string> NoNames = new Dictionary<string, string>();

    /// <summary>"Create 2 agents", "Create tmp-scan", "Change reviewer".</summary>
    public static string Title(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (request.Kind, request.Items.Count) switch
        {
            (AgentRequestKind.Update, > 0) => $"Change {request.Items[0].Plan.Settings.Name}",
            (AgentRequestKind.Create, 1) => $"Create {request.Items[0].Plan.Settings.Name}",
            (AgentRequestKind.Create, var count) => string.Create(CultureInfo.InvariantCulture, $"Create {count} agents"),
            _ => "Change an agent",
        };
    }

    /// <summary>The names, for the second line of a row.</summary>
    public static string Purpose(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Kind == AgentRequestKind.Update
            ? "Changes how it works from its next task on"
            : string.Join(", ", request.Items.Select(item => $"{item.Plan.Settings.Name} ({(item.Plan.IsTemporary ? "temporary" : "permanent")})"));
    }

    /// <summary>What to look at before saying yes; null when nothing stands out.</summary>
    public static string? Caution(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind == AgentRequestKind.Update)
        {
            return request.Items.Any(item => MoreAccess(item.Plan)) ? "It gets more access" : null;
        }

        return request.Items.Any(item => item.Plan.CanChange) ? "Can change something: files, commands or things in an app" : null;
    }

    public static bool MoreAccess(AgentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Before is { } before && AgentCreationRules.Changes(before, plan.Settings, _ => null).Any(change => change.MoreAccess);
    }

    /// <summary>What one version of an agent's settings changed from the one before, its limits included, which a request never touches.</summary>
    public static IReadOnlyList<AgentChange> Differences(AgentSettings before, AgentSettings after, Func<long, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changes = AgentCreationRules.Changes(before, after, nameOf).ToList();
        Add("Tokens a day", Day(before), Day(after));
        Add("Turns in one task", Number(before.Limits.MaxTurns), Number(after.Limits.MaxTurns));
        Add("Minutes for one task", Minutes(before), Minutes(after));
        return changes;

        void Add(string field, string was, string now)
        {
            if (was != now)
            {
                changes.Add(new AgentChange(field, was, now));
            }
        }

        static string Day(AgentSettings settings) => settings.Limits.DailyTokenBudget == 0 ? "no limit" : settings.Limits.DailyTokenBudget.ToString("N0", CultureInfo.InvariantCulture);
        static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
        static string Minutes(AgentSettings settings) => (settings.Limits.TaskTimeoutSeconds / 60d).ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>The fields a version changed, as the title of its line: "Model, tools".</summary>
    public static string DifferenceTitle(IReadOnlyList<AgentChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return changes.Count == 0 ? "Nothing visible" : string.Join(", ", changes.Select((change, index) => index == 0 ? change.Field : char.ToLowerInvariant(change.Field[0]) + change.Field[1..]));
    }

    /// <summary>Who asks, or who made an agent: an agent or a client by its name.</summary>
    public static string Who(string requestedBy, IReadOnlyDictionary<string, string>? clients = null) =>
        AgentChatView.AskerName(AgentTaskSources.Api, requestedBy, clients ?? NoNames);

    /// <summary>Where a new agent works.</summary>
    public static string Where(AgentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.ConnectorName is { } app
            ? $"{app} and nothing else: it may {(plan.Access == Waymark.Core.Connectors.ConnectorAccess.Change ? "look and change" : "only look")}"
            : plan.Settings.Workspaces.Count == 0 ? "Every workspace" : string.Join(", ", plan.Settings.Workspaces);
    }

    public static string Life(AgentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.IdleMinutes is { } minutes
            ? string.Create(CultureInfo.InvariantCulture, $"Temporary: deleted with everything it did {minutes} min after its last work ended")
            : $"Permanent: stays until you delete it, with {AgentsView.Tokens(plan.Settings.Limits.DailyTokenBudget)} tokens a day";
    }

    /// <summary>"about $9.57 for 1M tokens, going by what your other agents do": the most an agent costs in a day; null when that cannot be said.</summary>
    /// <param name="spend">What the team did lately, with the prices of the agent's provider.</param>
    /// <param name="sharedLimit">The tokens a day all temporary agents share; 0 for no limit.</param>
    public static string? CostText(AgentPlan plan, AgentWeekSpend? spend, long sharedLimit)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var own = plan.Settings.Limits.DailyTokenBudget;
        var shares = plan.IsTemporary && sharedLimit > 0 && (own <= 0 || own >= sharedLimit);
        var tokens = shares ? sharedLimit : own;
        return spend?.LimitText(plan.Settings.Model, tokens) is { } cost
            ? $"{cost} for {AgentsView.Tokens(tokens)} tokens{(shares ? " that all temporary agents share" : string.Empty)}, going by what your other agents do"
            : null;
    }

    /// <summary>What going back to an earlier version brings back and what stays, for the question before it: that differs by whose agent it is.</summary>
    public static string GoingBack(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var back = agent.IsBuiltIn ? "Its model and workspaces"
            : agent.IsConnectorMain ? "Its model, turns and time limit"
            : agent.IsConnector ? "What it is for, its instructions, what it tells you about, model, turns and time limit"
            : "What it is for, its instructions, what it tells you about, tools, workspaces, model, kind, whom it may hand work to, turns and time limit";
        return $"{back} become what they were then. Its name, its work, its daily budget, {(agent.IsConnector ? string.Empty : "whether it asks before file changes ")}and whether it is on stay as you set them.";
    }

    /// <summary>Whether it could change anything, and what happens then.</summary>
    public static string Changes(AgentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.CanChange ? "Yes, and each such call asks you first"
            : plan.Settings.Tools.Contains("memory_save", StringComparer.Ordinal) ? "No files or commands. It can save notes and flows in Waymark's memory"
            : "No, it only reads and answers";
    }

    /// <summary>The words of the button that says yes.</summary>
    public static string ApproveLabel(AgentRequest request, int picked)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind == AgentRequestKind.Update)
        {
            return "Approve the change";
        }

        var starts = request.Items.Any(item => item.Plan.Prompt is not null) ? " and start" : string.Empty;
        return request.Items.Count == 1 ? "Approve" + starts
            : picked == request.Items.Count ? (picked == 2 ? "Approve both" : string.Create(CultureInfo.InvariantCulture, $"Approve all {picked}")) + starts
            : string.Create(CultureInfo.InvariantCulture, $"Approve {picked} of {request.Items.Count}") + starts;
    }

    /// <summary>What the rules mean, in one sentence at the top of their page.</summary>
    public static string PolicySentence(AgentCreationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var parts = new List<string>();
        if (policy.Temporary == policy.Permanent)
        {
            Add("temporary and permanent agents", policy.Temporary);
        }
        else
        {
            Add("temporary agents", policy.Temporary);
            Add("permanent agents", policy.Permanent);
        }

        var makes = parts.Count == 0 ? "Claude cannot create agents" : "Claude may create " + string.Join(" and ", parts);
        var still = policy.AskWhenItCanChange && (policy.Temporary == AgentCreationMode.Auto || policy.Permanent == AgentCreationMode.Auto)
            ? ", and still asks when a new agent could change something"
            : string.Empty;
        return $"{makes}{still}. {(policy.Edits ? "It may ask to change an agent; you decide each time." : "It cannot change agents.")}";

        void Add(string what, AgentCreationMode mode)
        {
            if (mode != AgentCreationMode.Off)
            {
                parts.Add(what + (mode == AgentCreationMode.Ask ? " after you said yes" : " without asking"));
            }
        }
    }
}

/// <summary>The rules as the page binds them: numbers as text, so a half-typed value is not lost.</summary>
public sealed record AgentCreationForm
{
    public AgentCreationMode Temporary { get; set; }

    public AgentCreationMode Permanent { get; set; }

    public bool Edits { get; set; }

    public bool AskWhenItCanChange { get; set; }

    public string IdleMinutes { get; set; } = string.Empty;

    public string MaxAlive { get; set; } = string.Empty;

    public string DailyTokens { get; set; } = string.Empty;

    /// <summary>Model ids, one or several, separated by commas or spaces; the first is the default.</summary>
    public string Models { get; set; } = string.Empty;

    public IReadOnlyList<string> ModelIds => Models.Split([',', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Puts a model behind the others, so the default stays what it is.</summary>
    public void AddModel(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id) && !ModelIds.Contains(id, StringComparer.Ordinal))
        {
            Models = string.Join(", ", ModelIds.Append(id));
        }
    }

    public static AgentCreationForm From(AgentCreationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return new AgentCreationForm
        {
            Temporary = policy.Temporary,
            Permanent = policy.Permanent,
            Edits = policy.Edits,
            AskWhenItCanChange = policy.AskWhenItCanChange,
            IdleMinutes = policy.IdleMinutes.ToString(CultureInfo.InvariantCulture),
            MaxAlive = policy.MaxAlive.ToString(CultureInfo.InvariantCulture),
            DailyTokens = policy.DailyTokens.ToString(CultureInfo.InvariantCulture),
            Models = string.Join(", ", policy.Models),
        };
    }

    public (AgentCreationPolicy? Policy, IReadOnlyList<string> Errors) ToPolicy()
    {
        var errors = new List<string>();
        var idle = Whole(IdleMinutes, "The idle time");
        var alive = Whole(MaxAlive, "How many at once");
        var tokens = Whole(DailyTokens, "The shared daily budget");
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var policy = new AgentCreationPolicy(
            Temporary, Permanent, Edits, AskWhenItCanChange, (int)Math.Clamp(idle, int.MinValue, int.MaxValue), (int)Math.Clamp(alive, int.MinValue, int.MaxValue), tokens,
            [.. ModelIds]);
        return AgentCreationRules.Errors(policy) is { Count: > 0 } wrong ? (null, wrong) : (policy, []);

        long Whole(string? text, string what)
        {
            if (NumberText.Whole(text) is { } value)
            {
                return value;
            }

            errors.Add($"{what} must be a whole number.");
            return 0;
        }
    }
}
