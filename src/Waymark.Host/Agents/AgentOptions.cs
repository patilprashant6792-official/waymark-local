using System.Globalization;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>
/// How the agent worker runs, from Waymark:Agents in configuration. McpAvailable is false in --stdio mode, where there is no MCP listener for agents
/// to connect to; the worker then starts nothing and the Agents page says why.
/// </summary>
public sealed record AgentOptions(
    bool Enabled,
    bool McpAvailable,
    int MaxConcurrent,
    int MaxAttempts,
    int RetentionDays,
    TimeSpan PollInterval,
    TimeSpan ScheduleInterval,
    TimeSpan ApprovalTimeout,
    AgentRunnerOptions Runner)
{
    public const int DefaultMaxConcurrent = 4;
    public const int MaxMaxConcurrent = 8;
    public const int DefaultRetentionDays = 30;
    public const int DefaultMaxTurnsPerThread = 30;
    public const int HighestMaxTurnsPerThread = 200;
    public const int DefaultThreadRetentionDays = 7;
    public const int DefaultCompactionTriggerTokens = 80_000;
    public const int DefaultRequestTimeoutMinutes = 30;
    public const int HighestRequestTimeoutMinutes = 1_440;

    /// <summary>The least the Anthropic API accepts as a compaction trigger.</summary>
    public const int LowestCompactionTriggerTokens = 50_000;
    public const int HighestCompactionTriggerTokens = 800_000;

    /// <summary>How many levels deep agents may hand work to agents; 0: not at all.</summary>
    public int MaxDepth { get; init; } = AgentDelegation.DefaultMaxDepth;

    /// <summary>How many turns one conversation may have.</summary>
    public int MaxTurnsPerThread { get; init; } = DefaultMaxTurnsPerThread;

    /// <summary>A conversation can be continued this many days after it was last used.</summary>
    public int ThreadRetentionDays { get; init; } = DefaultThreadRetentionDays;

    /// <summary>Input tokens above which the older part of a conversation is summarized.</summary>
    public int CompactionTriggerTokens { get; init; } = DefaultCompactionTriggerTokens;

    /// <summary>How long a request to create or change agents waits for the owner.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(DefaultRequestTimeoutMinutes);

    /// <summary>Whether Waymark reads what the models cost from the provider's public price list. Nothing but the request is sent.</summary>
    public bool ReadPrices { get; init; } = true;

    public bool CanRun => Enabled && McpAvailable;

    public static AgentOptions Defaults(bool mcpAvailable = true) => new(
        true,
        mcpAvailable,
        DefaultMaxConcurrent,
        2,
        DefaultRetentionDays,
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(10),
        new AgentRunnerOptions());

    public static AgentOptions FromConfiguration(IConfiguration configuration, bool mcpAvailable)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Waymark:Agents");
        var defaults = Defaults(mcpAvailable);
        return defaults with
        {
            Enabled = ReadBool(section["Enabled"], defaults.Enabled, "Waymark:Agents:Enabled"),
            ReadPrices = ReadBool(section["ReadPrices"], defaults.ReadPrices, "Waymark:Agents:ReadPrices"),
            MaxConcurrent = ReadInt(section["MaxConcurrent"], defaults.MaxConcurrent, 1, MaxMaxConcurrent, "Waymark:Agents:MaxConcurrent"),
            RetentionDays = ReadInt(section["RetentionDays"], defaults.RetentionDays, 1, 365, "Waymark:Agents:RetentionDays"),
            ApprovalTimeout = TimeSpan.FromMinutes(ReadInt(section["ApprovalTimeoutMinutes"], (int)defaults.ApprovalTimeout.TotalMinutes, 1, 60, "Waymark:Agents:ApprovalTimeoutMinutes")),
            MaxDepth = ReadInt(section["MaxDepth"], defaults.MaxDepth, 0, AgentDelegation.HighestMaxDepth, "Waymark:Agents:MaxDepth"),
            MaxTurnsPerThread = ReadInt(section["MaxTurnsPerThread"], defaults.MaxTurnsPerThread, 1, HighestMaxTurnsPerThread, "Waymark:Agents:MaxTurnsPerThread"),
            ThreadRetentionDays = ReadInt(section["ThreadRetentionDays"], defaults.ThreadRetentionDays, 1, 365, "Waymark:Agents:ThreadRetentionDays"),
            CompactionTriggerTokens = ReadInt(section["CompactionTriggerTokens"], defaults.CompactionTriggerTokens, LowestCompactionTriggerTokens, HighestCompactionTriggerTokens, "Waymark:Agents:CompactionTriggerTokens"),
            RequestTimeout = TimeSpan.FromMinutes(ReadInt(section["RequestTimeoutMinutes"], DefaultRequestTimeoutMinutes, 1, HighestRequestTimeoutMinutes, "Waymark:Agents:RequestTimeoutMinutes")),
        };
    }

    private static bool ReadBool(string? value, bool fallback, string name) =>
        string.IsNullOrWhiteSpace(value) ? fallback : bool.TryParse(value, out var parsed) ? parsed : throw new InvalidOperationException($"{name} must be true or false.");

    private static int ReadInt(string? value, int fallback, int min, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
        {
            throw new InvalidOperationException($"{name} must be a whole number from {min} to {max}.");
        }

        return parsed;
    }
}
