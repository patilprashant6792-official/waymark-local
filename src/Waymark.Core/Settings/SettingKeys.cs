namespace Waymark.Core.Settings;

/// <summary>Keys used by the edge (tunnel and public URL) and security settings.</summary>
public static class SettingKeys
{
    /// <summary>Random id of this installation; the public-URL round trip must return it.</summary>
    public const string InstanceId = "edge.instance_id";

    public const string PublicUrl = "edge.public_url";

    public const string PublicUrlVerifiedUtc = "edge.public_url_verified_utc";

    public const string TunnelProvider = "edge.tunnel_provider";

    /// <summary>The ngrok authtoken, encrypted (never plain text).</summary>
    public const string NgrokSecret = "edge.ngrok_secret";

    /// <summary>When true every tool call is rejected (the Pause all switch).</summary>
    public const string Paused = "security.paused";

    /// <summary>True (the default) to show a desktop notification when a command or an app connection waits for the owner's approval.</summary>
    public const string DesktopNotifications = "ui.desktop_notifications";

    /// <summary>Which version of each prompt and skill the owner copied or downloaded on the Setup page, as JSON by its id.</summary>
    public const string PromptsTaken = "ui.prompts_taken";

    /// <summary>True to make notes and flows searchable by meaning through the chosen provider. False by default: nothing is sent.</summary>
    public const string MemorySemanticEnabled = "memory.semantic_enabled";

    /// <summary>The active embedding provider: voyage, openai or gemini.</summary>
    public const string MemoryProvider = "memory.provider";

    /// <summary>The embedding model of the active provider.</summary>
    public const string MemoryModel = "memory.model";

    /// <summary>The vector size asked of the provider (default 1024).</summary>
    public const string MemoryDimension = "memory.dimension";

    /// <summary>The prefix of the per-provider key settings ('memory.key.voyage'); each value is encrypted, never plain text.</summary>
    public const string MemoryKeyPrefix = "memory.key.";

    /// <summary>Workspace scope: true when the owner excluded the workspace from search by meaning.</summary>
    public const string MemorySemanticExcluded = "memory.semantic_excluded";

    /// <summary>The <see cref="Waymark.Core.Code.CodeIndexFormat.Version"/> the stored code index was built with; a different number rebuilds it at start-up.</summary>
    public const string CodeIndexFormat = "code.index_format";

    /// <summary>Whether the owner started the built-in agent team ("started") or declined it ("dismissed"); absent until either.</summary>
    public const string AgentsBuiltInTeam = "agents.builtin_team";

    /// <summary>What Claude may do with agents: create them, ask to change them, and the limits of temporary ones (<see cref="Waymark.Core.Agents.AgentCreationPolicy"/>).</summary>
    public const string AgentCreation = "agents.creation";

    /// <summary>What the owner wants to see on the wall, in their own words, for the agent that sorts it. Empty by default.</summary>
    public const string WallHouseRules = "agents.wall_rules";

    public static string MemoryKey(string provider) => MemoryKeyPrefix + provider;
}
