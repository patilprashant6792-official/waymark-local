using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Waymark.Core.Connectors;
using Waymark.Core.Security;
using Waymark.Core.Tools;

namespace Waymark.Core.Agents;

/// <summary>One thing a change to an agent does.</summary>
/// <param name="MoreAccess">The agent can do or reach more afterwards; the owner is warned.</param>
public sealed record AgentChange(string Field, string Before, string After, bool MoreAccess = false);

/// <summary>
/// The rules for agents that Claude or another agent creates or changes: names, limits, when the owner is asked, when a temporary agent ends, and what a
/// change does. Pure, so every case is tested on its own.
/// </summary>
public static class AgentCreationRules
{
    public const int MaxSpecs = 5;

    /// <summary>More waiting requests than this are refused: the owner would decide them without reading.</summary>
    public const int MaxWaiting = 10;

    public const string TemporaryPrefix = "tmp-";
    public const int MinIdleMinutes = 5;
    public const int MaxIdleMinutes = 60;
    public const int HighestMaxAlive = 20;
    public const int MaxModels = 10;

    /// <summary>Earlier settings kept per agent.</summary>
    public const int MaxVersions = 20;

    /// <summary>A decided request can still be looked up this long.</summary>
    public static readonly TimeSpan KeepDecided = TimeSpan.FromHours(1);

    /// <summary>The same call of the same caller within this time is one sent again because its answer was lost, not a wish for more agents.</summary>
    public static readonly TimeSpan SentAgainWithin = TimeSpan.FromMinutes(2);

    /// <summary>The longest name a temporary agent can be given: the mark goes in front, and there must be room for a number behind it.</summary>
    public const int MaxTemporaryName = AgentRules.MaxNameLength - 4 - 4;

    private static readonly JsonSerializerOptions Compared = new() { WriteIndented = false };

    public static AgentCreationPolicy DefaultPolicy { get; } = new(
        AgentCreationMode.Ask, AgentCreationMode.Ask, true, true, MaxIdleMinutes, 5, 2_000_000, ["claude-haiku-5-5", "claude-sonnet-5-5"]);

    /// <summary>What applies when the saved setting cannot be read: nothing may be created or changed.</summary>
    public static AgentCreationPolicy ClosedPolicy { get; } = DefaultPolicy with { Temporary = AgentCreationMode.Off, Permanent = AgentCreationMode.Off, Edits = false };

    /// <summary>What is wrong with a policy, in sentences the owner can act on; none: it can be saved.</summary>
    public static IReadOnlyList<string> Errors(AgentCreationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var errors = new List<string>();
        if (!Enum.IsDefined(policy.Temporary) || !Enum.IsDefined(policy.Permanent))
        {
            errors.Add("Choose Off, Ask or Auto.");
        }

        if (policy.IdleMinutes is < MinIdleMinutes or > MaxIdleMinutes)
        {
            errors.Add($"The idle time must be {MinIdleMinutes} to {MaxIdleMinutes} minutes.");
        }

        if (policy.MaxAlive is < 1 or > HighestMaxAlive)
        {
            errors.Add($"There can be 1 to {HighestMaxAlive} temporary agents at once.");
        }

        if (policy.DailyTokens is < 0 or > AgentRules.MaxDailyTokenBudget)
        {
            errors.Add("The shared daily budget must be 0 (no budget) or a positive number.");
        }

        if (policy.Models is not { Count: > 0 and <= MaxModels } || policy.Models.Any(model => string.IsNullOrWhiteSpace(model) || model.Length > AgentRules.MaxModelLength || model.Any(char.IsWhiteSpace)))
        {
            errors.Add($"List 1 to {MaxModels} models by their id, such as {DefaultPolicy.Models[0]}.");
        }

        return errors;
    }

    public static AgentCreationMode ModeOf(AgentCreationPolicy policy, bool temporary)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return temporary ? policy.Temporary : policy.Permanent;
    }

    /// <summary>Whether the owner has to say yes before these agents are made. One approval covers them all, so one that needs it decides.</summary>
    public static bool MustAsk(AgentCreationPolicy policy, IReadOnlyCollection<AgentPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(plans);
        return plans.Any(plan => ModeOf(policy, plan.IsTemporary) != AgentCreationMode.Auto || (policy.AskWhenItCanChange && plan.CanChange));
    }

    /// <summary>Whether an agent with these tools could change files or run commands.</summary>
    public static bool CanChange(IReadOnlyCollection<string> tools, IEnumerable<ToolDescriptor> registered)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(registered);
        return registered.Any(tool => tool.Gate == ToolGate.Confirm && tools.Contains(tool.Name, StringComparer.Ordinal));
    }

    /// <summary>Whether this agent may create agents: the owner allowed it, it has the tool for it, and it is there to stay.</summary>
    public static bool MayMake(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent is { MayCreate: true, IsTemporary: false } && agent.Settings.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal);
    }

    public static bool IsTemporaryName(string? name) => name is not null && name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name without the mark of a temporary agent; the name itself when nothing would be left.</summary>
    public static string WithoutPrefix(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return IsTemporaryName(name) && AgentRules.IsValidName(name[TemporaryPrefix.Length..]) ? name[TemporaryPrefix.Length..] : name;
    }

    /// <summary>The name of a temporary agent: marked, and with a number behind it when that is needed to be the only one.</summary>
    public static string TemporaryName(string name, Func<string, bool> taken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(taken);
        var stem = WithoutPrefix(name);
        if (stem.Length > MaxTemporaryName)
        {
            stem = stem[..MaxTemporaryName].TrimEnd('-');
        }

        var root = TemporaryPrefix + stem;
        var free = root;
        for (var number = 2; taken(free); number++)
        {
            free = root + "-" + number.ToString(CultureInfo.InvariantCulture);
        }

        return free;
    }

    /// <summary>The allowed model a caller means: its whole id or a word of it (haiku). None named: the first. Null when it is not allowed or could be several.</summary>
    public static string? ModelOf(string? asked, IReadOnlyList<string> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        var wanted = asked?.Trim();
        if (string.IsNullOrEmpty(wanted))
        {
            return allowed.Count > 0 ? allowed[0] : null;
        }

        if (allowed.FirstOrDefault(model => string.Equals(model, wanted, StringComparison.OrdinalIgnoreCase)) is { } exact)
        {
            return exact;
        }

        var close = allowed.Where(model => model.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        return close.Count == 1 ? close[0] : null;
    }

    /// <summary>
    /// When a temporary agent is deleted: its idle time after the last work ended, or after it was made when it had none. Null while work is open, and
    /// for every agent that stays.
    /// </summary>
    public static DateTimeOffset? EndsAt(AgentDefinition agent, AgentTaskSummary? summary)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.IdleMinutes is not { } minutes || summary is { Queued: > 0 } or { Running: > 0 })
        {
            return null;
        }

        return EndsAt(agent.CreatedUtc, summary?.LastFinishedUtc, minutes);
    }

    public static DateTimeOffset EndsAt(DateTimeOffset created, DateTimeOffset? lastEnded, int minutes) =>
        (lastEnded is { } ended && ended > created ? ended : created) + TimeSpan.FromMinutes(minutes);

    /// <summary>"12 min left", "less than a minute left", or that no time runs while it works.</summary>
    public static string LifeText(DateTimeOffset? endsAt, DateTimeOffset now)
    {
        if (endsAt is not { } end)
        {
            return "time starts when its work is done";
        }

        var minutes = (int)Math.Ceiling((end - now).TotalMinutes);
        return minutes <= 1 ? "less than a minute left" : string.Create(CultureInfo.InvariantCulture, $"{minutes} min left");
    }

    /// <summary>A hidden secret's marker in a spec would be saved as if it were the text: the field that has one, or null.</summary>
    public static string? MarkedField(AgentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new (string Name, string? Text)[]
        {
            ("name", spec.Name), ("description", spec.Description), ("instructions", spec.Instructions), ("news", spec.News), ("prompt", spec.Prompt),
        }.FirstOrDefault(field => field.Text is { } text && SensitiveDataScanner.ContainsMarker(text)).Name;
    }

    /// <summary>Equal for the same caller asking for the same agents.</summary>
    public static string KeyOf(string target, IReadOnlyList<AgentSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(specs);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(target + "\n" + JsonSerializer.Serialize(specs, Compared))));
    }

    /// <summary>Whether two settings say the same about how an agent works. Being switched on or off and its limits are the owner's and do not count.</summary>
    public static bool SameWork(AgentSettings one, AgentSettings other)
    {
        ArgumentNullException.ThrowIfNull(one);
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Text(one), Text(other), StringComparison.Ordinal);

        static string Text(AgentSettings settings) => JsonSerializer.Serialize(settings with { Enabled = true, Limits = AgentRules.DefaultLimits }, Compared);
    }

    /// <summary>Whether two versions hold the same settings, limits included. Only being switched on or off does not count.</summary>
    public static bool SameVersion(AgentSettings one, AgentSettings other) => SameWork(one, other) && one.Limits == other.Limits;

    /// <summary>The version an agent is at now: the newest that holds its settings. After going back an older one holds the same, and only one can be now.</summary>
    public static long? VersionNow(IReadOnlyList<AgentVersion> newestFirst, AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);
        return newestFirst.FirstOrDefault(version => SameVersion(version.Settings, settings))?.Id;
    }

    /// <summary>
    /// An agent's settings after going back to earlier ones. What the owner decided since stays: the name, whether it is on, whether it asks before file
    /// changes, and its daily budget. A temporary agent had no budget of its own, so an old version would otherwise leave a kept one without any limit.
    /// Of Waymark's own agents and an app's agents only what the owner may set comes back.
    /// </summary>
    public static AgentSettings Restored(AgentDefinition agent, AgentSettings was)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(was);
        var now = agent.Settings;
        var limits = was.Limits with { DailyTokenBudget = now.Limits.DailyTokenBudget };
        return agent.IsBuiltIn ? now with { Model = was.Model, Workspaces = was.Workspaces }
            : agent.IsConnectorMain ? now with { Model = was.Model, Limits = limits }
            : agent.IsConnector ? now with { Model = was.Model, Limits = limits, Description = was.Description, Instructions = was.Instructions, News = was.News }
            : was with { Name = now.Name, Enabled = now.Enabled, ApprovalMode = now.ApprovalMode, Limits = limits };
    }

    /// <summary>Whether going back to these settings would bring anything back.</summary>
    public static bool WouldRestore(AgentDefinition agent, AgentSettings was)
    {
        var next = Restored(agent, was);
        return !SameWork(next, agent.Settings) || next.Limits != agent.Settings.Limits;
    }

    /// <summary>What a change does, field by field, in the order the owner should read it.</summary>
    public static IReadOnlyList<AgentChange> Changes(AgentSettings before, AgentSettings after, Func<long, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(nameOf);
        var changes = new List<AgentChange>();
        Text("Name", before.Name, after.Name);
        Text("What it is for", before.Description, after.Description);
        Text("Model", before.Model, after.Model);
        var newTools = after.Tools.Except(before.Tools, StringComparer.Ordinal).ToList();
        if (newTools.Count > 0 || before.Tools.Except(after.Tools, StringComparer.Ordinal).Any())
        {
            changes.Add(new AgentChange("Tools", ListOf(before.Tools, "none"), ListOf(after.Tools, "none"), newTools.Count > 0));
        }

        if (!before.Workspaces.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(after.Workspaces))
        {
            // No list means every workspace, so going from none to some is less, and from some to none is more.
            var more = before.Workspaces.Count > 0 && (after.Workspaces.Count == 0 || after.Workspaces.Except(before.Workspaces, StringComparer.OrdinalIgnoreCase).Any());
            changes.Add(new AgentChange("Workspaces", ListOf(before.Workspaces, "every workspace"), ListOf(after.Workspaces, "every workspace"), more));
        }

        if (!before.Delegates.ToHashSet().SetEquals(after.Delegates))
        {
            changes.Add(new AgentChange("May hand work to", Names(before.Delegates), Names(after.Delegates), after.Delegates.Except(before.Delegates).Any()));
        }

        if (before.Kind != after.Kind)
        {
            changes.Add(new AgentChange("Kind", KindText(before.Kind), KindText(after.Kind)));
        }

        if (before.ApprovalMode != after.ApprovalMode)
        {
            changes.Add(new AgentChange("File changes", ApprovalText(before.ApprovalMode), ApprovalText(after.ApprovalMode), after.ApprovalMode == AgentApprovalMode.Auto));
        }

        Text("Instructions", before.Instructions, after.Instructions);
        Text("What it tells you about", before.News, after.News);
        return changes;

        void Text(string field, string was, string now)
        {
            if (!string.Equals(was, now, StringComparison.Ordinal))
            {
                changes.Add(new AgentChange(field, was, now));
            }
        }

        string Names(IReadOnlyList<long> ids) => ListOf([.. ids.Select(id => nameOf(id) ?? "an agent that is gone")], "nobody");
    }

    public static string KindText(AgentKind kind) => kind == AgentKind.Conversation ? "holds a conversation" : "single tasks";

    public static string AccessText(ConnectorAccess access) => access == ConnectorAccess.Change ? "look and change" : "look only";

    private static string ApprovalText(AgentApprovalMode mode) => mode == AgentApprovalMode.Auto ? "run at once" : "ask first";

    private static string ListOf(IReadOnlyCollection<string> items, string none) => items.Count == 0 ? none : string.Join(", ", items.Order(StringComparer.OrdinalIgnoreCase));
}
