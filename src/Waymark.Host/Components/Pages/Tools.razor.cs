using System.Globalization;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Audit;
using Waymark.Core.Events;
using Waymark.Core.Auth;
using Waymark.Core.Tools;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// The Tools page: every tool as a compact row in its family's card, two columns side by side; the profile (Read-only, Edit, Full) in the header; the
/// budget strip with a bar of where the description tokens go by family; a hint to switch off the tools that are on but were not used lately; and filters
/// by words, kind, switch and family. Every change asks first when it switches on a tool that changes files, is saved, audited and can be undone.
/// </summary>
public partial class Tools : LiveComponentBase
{
    private static readonly IReadOnlyList<WmOption<string>> ProfileOptions =
    [
        new(ToolsView.ReadOnlyProfile, "Read-only"),
        new(ToolsView.EditProfile, "Edit"),
        new(ToolsView.FullProfile, "Full"),
    ];

    private static readonly IReadOnlyList<WmOption<ToolKindFilter>> KindOptions =
    [
        new(ToolKindFilter.All, "All"),
        new(ToolKindFilter.Reads, "Reads", Title: "Tools that only read"),
        new(ToolKindFilter.AsksFirst, "Asks first", Title: "Tools that change files or run commands; each call waits for your approval"),
    ];

    private static readonly IReadOnlyList<WmOption<ToolStateFilter>> StateOptions =
    [
        new(ToolStateFilter.All, "All"),
        new(ToolStateFilter.On, "On"),
        new(ToolStateFilter.Off, "Off"),
    ];

    private IReadOnlyList<ToolRow> _rows = [];
    private string? _error;
    private bool _busy;
    private string _search = string.Empty;
    private ToolKindFilter _kind = ToolKindFilter.All;
    private ToolStateFilter _state = ToolStateFilter.All;
    private ToolGroup? _family;
    private (List<string> On, List<string> Off)? _lastChange;

    [Inject]
    private ToolCatalog Catalog { get; set; } = default!;

    [Inject]
    private IToolSettingsStore Settings { get; set; } = default!;

    [Inject]
    private IAuditStore Audit { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<Tools> Logger { get; set; } = default!;

    private int EnabledCount => _rows.Count(r => r.Enabled);

    private int EnabledTokens => _rows.Where(r => r.Enabled).Sum(r => r.Tokens);

    private int TotalTokens => _rows.Sum(r => r.Tokens);

    private int FamilyCount => _rows.Select(r => ToolGroups.Of(r.Tool.Name)).Distinct().Count();

    private int TokenSharePercent => TotalTokens == 0 ? 0 : (int)Math.Round(100d * EnabledTokens / TotalTokens);

    private int ConfirmTotal => _rows.Count(r => r.Tool.Gate == ToolGate.Confirm);

    private int ConfirmEnabledCount => _rows.Count(r => r.Enabled && r.Tool.Gate == ToolGate.Confirm);

    private ToolRow? LastUsedRow => _rows.Where(r => r.LastUsedUtc.HasValue).MaxBy(r => r.LastUsedUtc);

    /// <summary>The longest description, so each row's token bar is drawn against the same scale.</summary>
    private int MaxTokens => _rows.Count == 0 ? 1 : Math.Max(1, _rows.Max(r => r.Tokens));

    private string CurrentProfile => ToolsView.ProfileOf(_rows);

    private ToolFilter Filter => new(_search, _kind, _state, _family);

    private IReadOnlyList<ToolFamily> Families => ToolsView.Families(_rows, Filter);

    private int VisibleCount => _rows.Count(Filter.Keeps);

    private IReadOnlyList<ToolRow> Unused => ToolsView.Unused(_rows);

    private IReadOnlyList<WmShareSegment<ToolGroup>> Shares =>
    [
        .. ToolsView.Shares(_rows).Select(share => new WmShareSegment<ToolGroup>(
            share.Group,
            ToolGroups.Title(share.Group),
            DisplayFormat.Count(share.Tokens),
            share.Start,
            share.Width,
            ToolGroups.Css(share.Group))),
    ];

    protected override async Task OnInitializedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            _rows = await Catalog.ListAsync(Cancel);
            _error = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The tool list could not be loaded");
            _error = "The tools could not be loaded.";
        }
    }

    private void SetKind(ToolKindFilter kind) => _kind = kind;

    private void SetState(ToolStateFilter state) => _state = state;

    // A legend key shows only its family; pressed again, every family.
    private void PickFamily(ToolGroup family) => _family = _family == family ? null : family;

    private void ShowEveryFamily() => _family = null;

    private async Task ApplyProfileAsync(string profile)
    {
        if (profile == CurrentProfile || _busy)
        {
            return;
        }

        var (turnOn, turnOff) = ToolsView.ProfileChange(_rows, profile);
        var confirmOn = turnOn.Count(IsConfirmTool);
        if (confirmOn > 0)
        {
            var confirmed = await ConfirmDialogs.AskAsync(
                Dialogs,
                "Let Claude change files?",
                $"This switches on {confirmOn} tools that create, edit, move or delete files in your workspaces. Each change is still recorded in the audit trail.",
                "Switch on",
                destructive: false);
            if (!confirmed)
            {
                return;
            }
        }

        await ChangeAsync(turnOn, turnOff, $"config.profile.{profile}");
    }

    private async Task ToggleAsync(ToolRow row, bool enabled)
    {
        if (enabled && row.Tool.Gate == ToolGate.Confirm)
        {
            var confirmed = await ConfirmDialogs.AskAsync(
                Dialogs,
                $"Switch on {row.Tool.Name}?",
                "This tool changes files in your workspaces. It adds about " + DisplayFormat.Count(row.Tokens) + " tokens to every conversation.",
                "Switch on",
                destructive: false);
            if (!confirmed)
            {
                // The switch moved on screen; read the saved state again so it moves back.
                await LoadAsync();
                return;
            }
        }

        List<string> on = enabled ? [row.Tool.Name] : [];
        List<string> off = enabled ? [] : [row.Tool.Name];
        await ChangeAsync(on, off, enabled ? "config.tool.on" : "config.tool.off");
    }

    // Acts on the tools the card shows, so an active filter narrows what "all" means.
    private async Task SetFamilyAsync(ToolFamily family, bool enabled)
    {
        if (_busy)
        {
            return;
        }

        var targets = family.Shown.Where(r => r.Enabled != enabled).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var confirmCount = enabled ? targets.Count(r => r.Tool.Gate == ToolGate.Confirm) : 0;
        if (confirmCount > 0)
        {
            var confirmed = await ConfirmDialogs.AskAsync(
                Dialogs,
                $"Switch on {targets.Count} {ToolGroups.Title(family.Group).ToLowerInvariant()} tools?",
                $"This includes {confirmCount} tools that change files in your workspaces. Each change is still recorded in the audit trail.",
                "Switch on",
                destructive: false);
            if (!confirmed)
            {
                await LoadAsync();
                return;
            }
        }

        var names = targets.Select(r => r.Tool.Name).ToList();
        List<string> on = enabled ? names : [];
        List<string> off = enabled ? [] : names;
        await ChangeAsync(on, off, enabled ? "config.group.on" : "config.group.off");
    }

    // Switches off the tools that are on but not among the recent calls; one Undo puts them all back.
    private async Task TrimUnusedAsync()
    {
        var unused = Unused;
        if (_busy || unused.Count == 0)
        {
            return;
        }

        var tokens = unused.Sum(r => r.Tokens);
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Switch off {unused.Count} unused tools?",
            $"{string.Join(", ", unused.Select(r => r.Tool.Name))}. None is among the last {ToolCatalog.RecentCalls} calls. This saves about {DisplayFormat.Count(tokens)} tokens in every conversation; you can switch any of them on again, or undo right away.",
            "Switch off",
            destructive: false);
        if (!confirmed)
        {
            return;
        }

        await ChangeAsync([], [.. unused.Select(r => r.Tool.Name)], "config.tool.trim");
    }

    private bool IsConfirmTool(string name) =>
        _rows.Any(r => r.Tool.Name == name && r.Tool.Gate == ToolGate.Confirm);

    private async Task ChangeAsync(IReadOnlyCollection<string> turnOn, IReadOnlyCollection<string> turnOff, string auditAction)
    {
        if (turnOn.Count == 0 && turnOff.Count == 0)
        {
            return;
        }

        _busy = true;
        try
        {
            await WriteAsync(turnOn, turnOff, auditAction);
            await LoadAsync();
            _lastChange = (turnOn.ToList(), turnOff.ToList());
            Snackbar.Add(
                "Saved. Claude sees the change the next time it connects.",
                Severity.Success,
                options =>
                {
                    options.Action = "Undo";
                    options.OnClick = _ => InvokeAsync(UndoAsync);
                });
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The tool switches could not be saved");
            _error = "The change could not be saved.";
            await LoadAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task UndoAsync()
    {
        if (_lastChange is not { } change)
        {
            return;
        }

        _lastChange = null;
        _busy = true;
        StateHasChanged();
        try
        {
            await WriteAsync(change.Off, change.On, "config.undo");
            await LoadAsync();
            Snackbar.Add("Undone. Claude sees the change the next time it connects.", Severity.Info);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The tool switches could not be put back");
            _error = "The change could not be undone.";
            await LoadAsync();
        }
        finally
        {
            _busy = false;

            // Undo runs from the snackbar's button, not from an event of this page, so Blazor does not draw the page again by itself.
            StateHasChanged();
        }
    }

    private async Task WriteAsync(IReadOnlyCollection<string> turnOn, IReadOnlyCollection<string> turnOff, string auditAction)
    {
        var now = Time.GetUtcNow();
        if (turnOn.Count > 0)
        {
            await Settings.SetManyAsync(turnOn, true, AuthDefaults.AdminActor, now, Cancel);
        }

        if (turnOff.Count > 0)
        {
            await Settings.SetManyAsync(turnOff, false, AuthDefaults.AdminActor, now, Cancel);
        }

        var target = string.Join(',', turnOn.Select(n => "+" + n).Concat(turnOff.Select(n => "-" + n)));
        await Audit.AppendAsync(AuditEntries.Create(Time, AuditCategory.Config, auditAction, AuthDefaults.AdminActor, target), Cancel);

        // Commands asked for through a tool just switched off do not start: the coordinator checks the runs that wait.
        await Events.PublishAsync(new ToolAccessChanged("tool switches changed"));
    }

    private static string GateTitle(ToolRow row) =>
        row.Tool.Gate == ToolGate.Confirm ? "Changes files or runs commands: each call waits for your approval." : "Only reads.";

    private string UnusedText()
    {
        var unused = Unused;
        var tokens = DisplayFormat.Count(unused.Sum(r => r.Tokens));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{unused.Count} {(unused.Count == 1 ? "tool that is on is" : "tools that are on are")} not among the last {ToolCatalog.RecentCalls} calls. Switching {(unused.Count == 1 ? "it" : "them")} off saves about {tokens} tokens in every conversation.");
    }
}
