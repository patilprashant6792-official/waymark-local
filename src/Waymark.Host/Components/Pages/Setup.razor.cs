using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Auth;
using Waymark.Core.Edge;
using Waymark.Core.Events;
using Waymark.Core.Memory;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Edge;
using Waymark.Host.Memory;
using Waymark.Host.Notifications;

namespace Waymark.Host.Components.Pages;

public partial class Setup : LiveComponentBase
{
    private string _address = string.Empty;
    private string _authtoken = string.Empty;
    private NgrokAuthInfo _authInfo = new(false, null);
    private PublicUrlCheck? _check;
    private bool _searchOn;
    private bool _verified;
    private bool _busy;
    private bool _autoRunning;
    private string? _error;
    private bool _notifyEnabled = true;
    // How many times the address was saved here: each save draws its tick afresh. Zero on opening, so the page does not flash on load.
    private int _saveCount;
    // The steps seen done, and those that became done while the page was open: only those flash, once.
    private readonly HashSet<int> _doneSeen = [];
    private readonly HashSet<int> _justDone = [];
    private bool _rendered;

    [Inject]
    private PublicUrlService Urls { get; set; } = default!;

    [Inject]
    private IPublicUrlProvider PublicUrl { get; set; } = default!;

    [Inject]
    private INgrokAuthStore AuthStore { get; set; } = default!;

    [Inject]
    private NgrokTunnel Tunnel { get; set; } = default!;

    /// <summary>Search by meaning: its state shows in the strip at the top, which jumps to its section.</summary>
    [Inject]
    private MemoryAdminService Search { get; set; } = default!;

    [Inject]
    private EdgeOptions Edge { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILogger<Setup> Logger { get; set; } = default!;

    [Inject]
    private DesktopNotificationSettings NotifySettings { get; set; } = default!;

    [Inject]
    private IDesktopNotifier Notifier { get; set; } = default!;

    private string? SavedUrl => PublicUrl.Current;

    private string? ConnectorUrl => SavedUrl is null ? null : SavedUrl + "/mcp";

    private string TunnelCommand => $"ngrok http {Edge.McpPort}";

    private string LocalMcpUrl => $"http://localhost:{Edge.McpPort}/mcp";

    private string ClaudeCodeCommand => $"claude mcp add --transport http waymark {LocalMcpUrl}";

    private string McpConfigJson => $$"""
        {
          "mcpServers": {
            "waymark": {
              "type": "http",
              "url": "{{LocalMcpUrl}}"
            }
          }
        }
        """;

    /// <summary>Claude Desktop reads only stdio servers, so mcp-remote bridges to the HTTP address and sends the access key as a Bearer header. The key is a placeholder here and is never stored in this page.</summary>
    private string ClaudeDesktopConfigJson => $$"""
        {
          "mcpServers": {
            "waymark": {
              "command": "npx",
              "args": [
                "-y",
                "mcp-remote",
                "{{LocalMcpUrl}}",
                "--allow-http",
                "--transport",
                "http-only",
                "--header",
                "Authorization:${WAYMARK_AUTH}"
              ],
              "env": {
                "WAYMARK_AUTH": "Bearer YOUR_ACCESS_KEY"
              }
            }
          }
        }
        """;

    private TunnelStatus TunnelNow => Tunnel.Status;

    private bool ConnectorUnlocked => _verified && ConnectorUrl is not null;

    private bool HasFailure => _check is { Success: false } || TunnelNow.Phase == TunnelPhase.Failed;

    private static readonly IReadOnlyList<WmTab> AgentTabs =
    [
        new("claude-code", "Claude Code"),
        new("other", "Other agents"),
        new("claude-desktop", "Claude Desktop"),
    ];

    private string _agentTab = "claude-code";

    /// <summary>The three steps for Claude on the web, as the progress strip at the top shows them. The first step not done is the current one.</summary>
    private IReadOnlyList<SetupStep> Steps =>
    [
        new(1, "Public address", SavedUrl is null ? "Not set" : "Saved", SavedUrl is not null, "setup-1"),
        new(2, "Tunnel", _verified ? "Online, checked" : TunnelChip().Text, _verified, "setup-2"),
        new(3, "Claude connector", ConnectorUnlocked ? "Ready to add" : "Locked", ConnectorUnlocked, "setup-3"),
    ];

    // The search-by-meaning link at the end of the strip: off, or on with what the index is doing.
    private string SearchDetail => !_searchOn
        ? "Off"
        : Search.Status.State switch
        {
            MemoryIndexState.Working => "On · embedding",
            MemoryIndexState.KeyRejected => "On · key refused",
            MemoryIndexState.Backoff => "On · waiting to retry",
            _ => "On",
        };

    private sealed record SetupStep(int Number, string Name, string Detail, bool Done, string Anchor);

    // The class of a step's mark: current, done, and "fresh" for a step that became done while the page was open (it flashes once).
    private string? StepCss(SetupStep step, int? current)
    {
        if (!step.Done)
        {
            _doneSeen.Remove(step.Number);
            _justDone.Remove(step.Number);
            return step.Number == current ? "current" : null;
        }

        if (_doneSeen.Add(step.Number) && _rendered)
        {
            _justDone.Add(step.Number);
        }

        return _justDone.Contains(step.Number) ? "done fresh" : "done";
    }

    // The check icon's tooltip after a check: how many of its steps passed.
    private string? CheckResultText => _check is { } check
        ? check.Success ? $"Checked: all {check.Steps.Count} passed" : $"Checked: {check.Steps.Count(s => !s.Passed)} of {check.Steps.Count} failed"
        : null;

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender)
        {
            _rendered = true;
        }
    }

    protected override async Task OnInitializedAsync()
    {
        _address = SavedUrl ?? string.Empty;
        await LoadAsync();
        RefreshOn<TunnelStatusChanged>(() =>
        {
            _ = AutoVerifyAsync();
            return Task.CompletedTask;
        });
        RefreshOn<PublicUrlChanged>(LoadAsync);
        RefreshOn<MemorySettingsChanged>(LoadAsync);
        RefreshOn<MemoryIndexStatusChanged>(() => Task.CompletedTask);
        _ = AutoVerifyAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _authInfo = await AuthStore.GetInfoAsync(Cancel);
            _searchOn = (await Search.GetAsync(Cancel)).Enabled;
            _notifyEnabled = await NotifySettings.IsEnabledAsync(Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The setup state could not be loaded");
            _error = "The setup state could not be loaded.";
        }
    }

    // The check only reads, so it runs by itself once the tunnel is online and step 3 unlocks without a click.
    private async Task AutoVerifyAsync()
    {
        if (_busy || _autoRunning || _verified || _check is not null || SavedUrl is null || TunnelNow.Phase != TunnelPhase.Online)
        {
            return;
        }

        _autoRunning = true;
        try
        {
            var check = await Urls.VerifyCurrentAsync(Cancel);
            await InvokeAsync(() =>
            {
                if (TunnelNow.Phase == TunnelPhase.Online)
                {
                    _check = check;
                    _verified = check.Success;
                }

                StateHasChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The automatic tunnel check failed");
        }
        finally
        {
            _autoRunning = false;
        }
    }

    private async Task SaveAsync()
    {
        var saved = await RunAsync(async () =>
        {
            _check = await Urls.VerifyAndSaveAsync(_address, EmptyToNull(_authtoken), AuthDefaults.AdminActor, Cancel);
            _verified = _check.Success;
            _authtoken = string.Empty;
            await LoadAsync();
        });
        if (saved && _check is { Success: true })
        {
            _saveCount++;
        }
    }

    private async Task<bool?> CheckRunAsync()
    {
        var ran = await RunAsync(async () =>
        {
            _check = await Urls.VerifyCurrentAsync(Cancel);
            _verified = _check.Success;
        });
        return ran && _check is { Success: true };
    }

    private Task<bool?> StopRunAsync() => AsResult(RunAsync(async () =>
    {
        await Urls.StopTunnelAsync(AuthDefaults.AdminActor, Cancel);
        _verified = false;
        _check = null;
    }));

    // Null when the owner cancels the confirm: nothing happened, so the icon goes back to rest.
    private async Task<bool?> DisconnectRunAsync()
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            "Disconnect the public address?",
            "The tunnel stops and the saved address is forgotten. Claude can no longer reach this computer until you set it up again. Your ngrok authtoken is kept.",
            "Disconnect",
            destructive: true);
        if (!confirmed)
        {
            return null;
        }

        return await RunAsync(async () =>
        {
            await Urls.DisconnectAsync(AuthDefaults.AdminActor, Cancel);
            _address = string.Empty;
            _verified = false;
            _check = null;
        });
    }

    private static async Task<bool?> AsResult(Task<bool> run) => await run;

    private async Task SetNotifyAsync(bool enabled)
    {
        await RunAsync(async () =>
        {
            await NotifySettings.SetEnabledAsync(enabled, Cancel);
            _notifyEnabled = enabled;
        });
    }

    // Shown straight away, without the quiet period and the pause between notifications, so the owner sees at once whether it works. The icon reports
    // that it was sent; a failure also says why.
    private async Task<bool?> SendTestNotificationAsync()
    {
        _error = null;
        _busy = true;
        try
        {
            await Notifier.ShowAsync(ApprovalNoticeText.Test(Edge.AdminPort), Cancel);
            return true;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The test desktop notification could not be shown");
            Snackbar.Add("The notification could not be shown: " + ex.Message, Severity.Warning);
            return false;
        }
        finally
        {
            _busy = false;
        }
    }

    // True when the step ran without an unexpected error; a failure is said in the alert at the top.
    private async Task<bool> RunAsync(Func<Task> work)
    {
        _error = null;
        _busy = true;
        try
        {
            await work();
            return true;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A setup step failed");
            _error = "That step failed unexpectedly. The log has the details.";
            return false;
        }
        finally
        {
            _busy = false;
        }
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private (StatusState State, string Text) TunnelChip() => TunnelNow.Phase switch
    {
        TunnelPhase.Online => (StatusState.Healthy, "Tunnel online"),
        TunnelPhase.Installing or TunnelPhase.Starting => (StatusState.Working, "Starting"),
        TunnelPhase.Failed => (StatusState.Failed, "Tunnel failed"),
        _ => (StatusState.Off, "Tunnel stopped")
    };
}
