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
    public const int DefaultMaxConcurrent = 2;
    public const int MaxMaxConcurrent = 8;
    public const int DefaultRetentionDays = 30;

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
            Enabled = ReadBool(section["Enabled"], defaults.Enabled),
            MaxConcurrent = ReadInt(section["MaxConcurrent"], defaults.MaxConcurrent, 1, MaxMaxConcurrent, "Waymark:Agents:MaxConcurrent"),
            RetentionDays = ReadInt(section["RetentionDays"], defaults.RetentionDays, 1, 365, "Waymark:Agents:RetentionDays"),
            ApprovalTimeout = TimeSpan.FromMinutes(ReadInt(section["ApprovalTimeoutMinutes"], (int)defaults.ApprovalTimeout.TotalMinutes, 1, 60, "Waymark:Agents:ApprovalTimeoutMinutes")),
        };
    }

    private static bool ReadBool(string? value, bool fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : bool.TryParse(value, out var parsed) ? parsed : throw new InvalidOperationException("Waymark:Agents:Enabled must be true or false.");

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
