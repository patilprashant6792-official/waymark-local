using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;

namespace Waymark.Host.Ui;

/// <summary>
/// What the owner is choosing for one agent of an app before it is saved: how far it may go, and the tools they decided on. Tools they did not touch
/// keep what is saved, also when the app changes its list meanwhile.
/// </summary>
public sealed class ConnectorPermissions(ConnectorAccess access)
{
    private readonly Dictionary<string, ConnectorToolChoice> _choices = new(StringComparer.Ordinal);

    public ConnectorAccess Access { get; private set; } = access;

    /// <summary>The agent's row as it would be once this is saved.</summary>
    public ConnectorAgentRow Applied(ConnectorAgentRow saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return saved with { Agent = saved.Agent with { Access = Access }, Tools = [.. saved.Tools.Select(Applied)] };
    }

    private ConnectorTool Applied(ConnectorTool tool) => _choices.TryGetValue(tool.RemoteName, out var choice)
        ? tool with { Enabled = choice != ConnectorToolChoice.Off, AsksFirst = AsksFirst(tool, choice), Review = ConnectorToolReview.None }
        : tool;

    // A tool that is switched off remembers whether it asked, as it does when it is saved.
    private static bool AsksFirst(ConnectorTool tool, ConnectorToolChoice choice) => choice == ConnectorToolChoice.Off ? tool.AsksFirst : choice == ConnectorToolChoice.Asks;

    public void Choose(IEnumerable<ConnectorTool> tools, ConnectorToolChoice choice)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var tool in tools)
        {
            _choices[tool.RemoteName] = choice;
        }
    }

    /// <summary>
    /// Look only, or also change things. Opened up while every changing tool is off, each of them comes on and asks first; choices made earlier stay, and
    /// what waits to be checked still waits.
    /// </summary>
    public void SetAccess(ConnectorAccess access, ConnectorAgentRow saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        Access = access;
        var changing = Applied(saved).Tools.Where(tool => tool.Kind == ConnectorToolKind.Change).ToList();
        if (access == ConnectorAccess.Change && changing.All(tool => !tool.Enabled))
        {
            Choose(changing.Where(tool => tool.Review == ConnectorToolReview.None), ConnectorToolChoice.Asks);
        }
    }

    /// <summary>Whether saving this would change anything.</summary>
    public bool Changes(ConnectorAgentRow saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return Access != saved.Agent.Access || Decided(saved).Count > 0;
    }

    /// <summary>The tools whose setting differs from what is saved, or that were waiting for a choice.</summary>
    public IReadOnlyList<ConnectorChoice> Decided(ConnectorAgentRow saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return
        [
            .. saved.Tools.Where(tool => _choices.TryGetValue(tool.RemoteName, out var choice) && (tool.Review != ConnectorToolReview.None || ConnectorsView.ChoiceOf(tool) != choice))
                .Select(tool => new ConnectorChoice(tool.RemoteName, _choices[tool.RemoteName] != ConnectorToolChoice.Off, AsksFirst(tool, _choices[tool.RemoteName]))),
        ];
    }

    /// <summary>What the agent may do with the app, to go on a sentence that began with "It".</summary>
    public static string MayText(ConnectorAgentRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var (looks, asks, runs, _) = Count(row);
        return (looks, asks, runs) switch
        {
            (0, 0, 0) => "can do nothing: every tool is off",
            (_, 0, 0) => "only looks",
            (_, _, 0) => "looks, and asks you before each change",
            (_, 0, _) => "looks and changes without asking",
            _ => string.Create(CultureInfo.InvariantCulture, $"looks and changes, and asks first for {asks} of {asks + runs} kinds of change"),
        };
    }

    /// <summary>How many tools it looks with, how many ask first, how many change something at once, and how many it cannot use.</summary>
    public static (int Looks, int Asks, int Runs, int Off) Count(ConnectorAgentRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var usable = row.Tools.Where(tool => tool.IsUsable(row.Agent.Access)).ToList();
        var looks = usable.Count(tool => tool.Kind == ConnectorToolKind.Look);
        var asks = usable.Count(tool => tool.WaitsForOwner);
        return (looks, asks, usable.Count - looks - asks, row.Tools.Count - usable.Count);
    }
}
