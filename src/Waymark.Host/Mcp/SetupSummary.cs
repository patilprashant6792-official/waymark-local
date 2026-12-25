using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Waymark.Core.Commands;
using Waymark.Core.Guides;
using Waymark.Core.Memory;
using Waymark.Core.Settings;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Mcp;

/// <summary>
/// Tells an agent what is different from the defaults right now, so it does not try a tool the owner turned off or a command that asks first.
/// It holds names and switches only: no paths, no secrets, nothing the agent could not learn from its own tool list or the owner.
/// </summary>
public sealed class SetupSummary(
    IToolRegistry registry,
    IToolSettingsStore toolSettings,
    IConfigStore config,
    IWorkspaceService workspaces,
    ICommandPolicyStore policy,
    IFeatureMapStore featureMaps,
    IWorkspaceGuides workspaceGuides,
    TimeProvider time,
    IMemoryRepairStore? repairs = null,
    ILogger<SetupSummary>? logger = null,
    ITerminals? terminals = null,
    Waymark.Host.Connectors.ConnectorTelling? connected = null) : ISetupSummary
{
    private const string None = "none";
    private const int MaxWorkspaceSummaryChars = WorkspaceGuideRules.MaxSummaryChars;

    public async Task<string> DescribeAsync(CancellationToken ct)
    {
        var rows = await toolSettings.ListAsync(ct);
        var gates = await policy.ListGatesAsync(ct);
        var folders = await workspaces.ListAsync(ct);
        var paused = await IsPausedAsync(ct);

        var off = registry.Tools
            .Where(tool =>
            {
                var row = rows.FirstOrDefault(r => string.Equals(r.ToolName, tool.Name, StringComparison.OrdinalIgnoreCase));
                return !ToolDefaults.IsEnabled(tool, row?.Enabled);
            })
            .Select(tool => tool.Name)
            .Order(StringComparer.Ordinal);

        var text = new StringBuilder();
        text.Append("Snapshot taken ").Append(time.GetUtcNow().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture))
            .AppendLine(". Call waymark_guide for a fresh one.");
        text.AppendLine(paused
            ? "- State: PAUSED. Every tool call is refused until the owner resumes Waymark in the admin UI."
            : "- State: running.");
        text.Append("- Computer: ").AppendLine(RuntimeInformation.OSDescription);
        // One line per workspace. Its flows, its own gates and the owner's instructions for it are in its own guide, so this list stays short
        // however many workspaces and flows there are.
        var texts = await workspaceGuides.ListAsync(ct);
        var counts = await featureMaps.CountByWorkspaceAsync(ct);
        var repairCounts = await RepairCountsAsync(ct);
        var terminalInfos = await TerminalsAsync(ct);
        text.Append("- Workspaces (each has its own guide with the owner's instructions for it, its flows, its terminals and its own command gates: call ")
            .Append(GuideRules.OverviewTool)
            .AppendLine(" with workspace='<name>' before you work in one; 'has instructions' marks those the owner wrote instructions for; 🔧 marks memory that drifted from the code, see memory_recall(action='repairs'); 🖥 marks programs that keep running in its terminals):");
        if (folders.Count == 0)
        {
            text.AppendLine("  - none");
        }

        foreach (var folder in folders.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            text.AppendLine(WorkspaceLine(folder, texts.GetValueOrDefault(folder.Id), counts.GetValueOrDefault(folder.Id), repairCounts.GetValueOrDefault(folder.Id))
                + TerminalGuideText.Marks(terminalInfos.Where(t => t.Terminal.WorkspaceId == folder.Id)));
        }

        if (terminals is not null)
        {
            var system = terminalInfos.Where(t => t.Terminal.WorkspaceId is null).ToList();
            text.Append("- System terminals (scripts that keep running outside every workspace): ")
                .AppendLine(TerminalGuideText.Block(system, time.GetUtcNow(), "cmd_terminal(action='read', name=...) with no workspace gives one's new output:"));
        }

        if (connected is not null && await connected.OverviewAsync(ct) is { Length: > 0 } apps)
        {
            text.AppendLine(apps);
        }

        text.Append("- Tools switched off (not in your list; ask the owner to turn one on): ").AppendLine(Names(off));

        // Auto is what most operations do, so only the ones that ask or are refused are listed.
        var byGate = CommandCatalog.Operations
            .GroupBy(op => CommandCatalog.Resolve(op, null, gates))
            .ToDictionary(g => g.Key, g => g.Select(op => op.Key));
        text.AppendLine("- Command operations that ask the owner first (a workspace can set its own gates, listed in its guide; every other operation runs at once):");
        text.Append("  - Ask: ").AppendLine(Names(byGate.GetValueOrDefault(CommandGate.Ask, [])));
        text.Append("  - Off (refused): ").Append(Names(byGate.GetValueOrDefault(CommandGate.Off, [])));
        return text.ToString();
    }

    private static string Names(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count == 0 ? None : string.Join(", ", list);
    }

    // The repair counts per workspace. A failure leaves them out rather than failing the guide.
    private async Task<IReadOnlyDictionary<long, RepairCounts>> RepairCountsAsync(CancellationToken ct)
    {
        if (repairs is null)
        {
            return new Dictionary<long, RepairCounts>();
        }

        try
        {
            return await repairs.CountsAllAsync(time.GetUtcNow().AddDays(-7), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "The memory repair counts could not be read for the overview");
            return new Dictionary<long, RepairCounts>();
        }
    }

    // Every terminal, for the workspace marks and the system terminals. A failure leaves them out rather than failing the guide.
    private async Task<IReadOnlyList<TerminalInfo>> TerminalsAsync(CancellationToken ct)
    {
        if (terminals is null)
        {
            return [];
        }

        try
        {
            return await terminals.ListAsync(new TerminalQuery(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "The terminals could not be read for the overview");
            return [];
        }
    }
    // One line on one workspace: its name, whether it is on, the owner's summary, how many flows it has, whether the owner wrote instructions for it,
    // and how many memory repairs wait in it, so an agent knows from the start which workspace's memory drifted.
    private static string WorkspaceLine(Workspace workspace, WorkspaceGuideText? text, int flows, RepairCounts? repairs)
    {
        var line = new StringBuilder();
        line.Append("  - ").Append(workspace.Name).Append(workspace.Enabled ? " (on)" : " (off)");
        var summary = text?.Summary ?? string.Empty;
        if (summary.Length > MaxWorkspaceSummaryChars)
        {
            summary = summary[..(MaxWorkspaceSummaryChars - 3)] + "...";
        }

        if (summary.Length > 0)
        {
            line.Append(": ").Append(summary);
        }

        line.Append(string.Create(CultureInfo.InvariantCulture, $" · {flows} {(flows == 1 ? "flow" : "flows")}"));
        if (text?.HasInstructions == true)
        {
            line.Append(" · has instructions");
        }

        if (workspace.Enabled && repairs is { ForAgents: > 0 } waiting)
        {
            line.Append(string.Create(CultureInfo.InvariantCulture, $" · 🔧 {waiting.ForAgents} memory {(waiting.ForAgents == 1 ? "repair" : "repairs")}"));
        }

        return line.ToString();
    }

    // A value that cannot be read counts as paused, the same way the call pipeline treats it.
    private async Task<bool> IsPausedAsync(CancellationToken ct)
    {
        var setting = await config.GetAsync(SettingScope.Global, SettingKeys.Paused, ct);
        if (setting is null)
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize<bool>(setting.ValueJson);
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
