using System.Text.Json;
using Waymark.Core.Commands;
using Waymark.Core.Settings;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;

namespace Waymark.Modules.Commands.Policy;

public enum AdmissionVerdict
{
    /// <summary>The run may start now.</summary>
    Allowed,

    /// <summary>The run may start only after the owner approves it: its gate is Ask now and the owner has not approved this run.</summary>
    NeedsOwner,

    /// <summary>The run must not start: Waymark is paused, the tool or the workspace was switched off, or the operation is Off.</summary>
    Refused,
}

/// <param name="Reason">Why it needs the owner or is refused, in plain words; null when allowed.</param>
public sealed record Admission(AdmissionVerdict Verdict, string? Reason)
{
    public static readonly Admission Allowed = new(AdmissionVerdict.Allowed, null);

    public static Admission Refused(string reason) => new(AdmissionVerdict.Refused, reason);

    public static Admission NeedsOwner(string reason) => new(AdmissionVerdict.NeedsOwner, reason);
}

/// <summary>
/// Decides again, with the owner's settings as they are now, whether a run that was accepted earlier may start. A run can wait minutes for
/// the owner's approval or for its turn, and meanwhile the owner can pause Waymark, switch the tool or the workspace off, or change the
/// operation's gate. The coordinator asks this right before a program starts, when the owner approves, and whenever those settings change;
/// the gate checked when Claude asked (<see cref="CommandPolicy"/>) is the first of these checks, not the last.
/// The checks run in a fixed order and the first that fails gives the reason: pause, tool, workspace, gate.
/// </summary>
public sealed class RunAdmission(
    ICommandPolicyStore policies,
    IToolSettingsStore toolSettings,
    IToolRegistry registry,
    IConfigStore config,
    IWorkspaceStore workspaces)
{
    /// <param name="operation">The operation the run performs.</param>
    /// <param name="workspace">The workspace it runs in, or null for a system script.</param>
    /// <param name="toolName">The tool Claude used to ask for it, or null when no tool did (nothing is checked for the tool then).</param>
    /// <param name="ownerApproved">True when the owner approved this run (or an unchanged terminal command it repeats); an Ask gate then lets it start.</param>
    public async Task<Admission> CheckAsync(OperationInfo operation, Workspace? workspace, string? toolName, bool ownerApproved, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (await IsPausedAsync(ct).ConfigureAwait(false))
        {
            return Admission.Refused("Waymark was paused.");
        }

        if (toolName is not null && registry.TryGet(toolName, out var tool))
        {
            var rows = await toolSettings.ListAsync(ct).ConfigureAwait(false);
            var row = rows.FirstOrDefault(r => string.Equals(r.ToolName, tool.Name, StringComparison.OrdinalIgnoreCase));
            if (!ToolDefaults.IsEnabled(tool, row?.Enabled))
            {
                return Admission.Refused($"The tool '{tool.Name}' was switched off.");
            }
        }

        if (workspace is not null)
        {
            var all = await workspaces.ListAsync(ct).ConfigureAwait(false);
            var current = all.FirstOrDefault(w => w.Id == workspace.Id);
            if (current is null)
            {
                return Admission.Refused($"The workspace '{workspace.Name}' was removed.");
            }

            if (!current.Enabled)
            {
                return Admission.Refused($"The workspace '{current.Name}' was switched off.");
            }
        }

        var settings = await policies.ListGatesAsync(ct).ConfigureAwait(false);
        var gate = CommandCatalog.Resolve(operation, workspace?.Id, settings);
        return gate switch
        {
            CommandGate.Off => Admission.Refused($"'{operation.Label}' was switched off."),
            CommandGate.Ask when !ownerApproved => Admission.NeedsOwner($"Your setting for '{operation.Label}' is Ask now, so this run waits for your approval."),
            _ => Admission.Allowed,
        };
    }

    // Read like the call pipeline reads it: no value means not paused, a value that cannot be read counts as paused.
    private async Task<bool> IsPausedAsync(CancellationToken ct)
    {
        var setting = await config.GetAsync(SettingScope.Global, SettingKeys.Paused, ct).ConfigureAwait(false);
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
