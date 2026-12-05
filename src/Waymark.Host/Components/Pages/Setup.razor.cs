using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Auth;
using Waymark.Core.Edge;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Edge;
using Waymark.Host.Notifications;

namespace Waymark.Host.Components.Pages;

public partial class Setup : LiveComponentBase
{
    private string _address = string.Empty;
    private string _authtoken = string.Empty;
    private NgrokAuthInfo _authInfo = new(false, null);
    private PublicUrlCheck? _check;
    private int _workspaceCount;
    private bool _verified;
    private bool _busy;
    private bool _autoRunning;
    private string? _error;
    private bool _notifyEnabled = true;

    [Inject]
    private PublicUrlService Urls { get; set; } = default!;

    [Inject]
    private IPublicUrlProvider PublicUrl { get; set; } = default!;

    [Inject]
    private INgrokAuthStore AuthStore { get; set; } = default!;

    [Inject]
    private NgrokTunnel Tunnel { get; set; } = default!;

    [Inject]
    private IWorkspaceService WorkspaceService { get; set; } = default!;

    [Inject]
    private EdgeOptions Edge { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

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

    /// <summary>The four steps for Claude on the web, as the progress strip at the top shows them. The first step not done is the current one.</summary>
    private IReadOnlyList<SetupStep> Steps =>
    [
        new(1, "Public address", SavedUrl is null ? "Not set" : "Saved", SavedUrl is not null, "setup-1"),
        new(2, "Tunnel", _verified ? "Online, checked" : TunnelChip().Text, _verified, "setup-2"),
        new(3, "Claude connector", ConnectorUnlocked ? "Ready to add" : "Locked", ConnectorUnlocked, "setup-3"),
        new(4, "Workspaces", _workspaceCount > 0 ? $"{_workspaceCount} added" : "None yet", _workspaceCount > 0, "setup-4"),
    ];

    private sealed record SetupStep(int Number, string Name, string Detail, bool Done, string Anchor);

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
        RefreshOn<WorkspaceChanged>(LoadAsync);
        _ = AutoVerifyAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _authInfo = await AuthStore.GetInfoAsync(Cancel);
            _workspaceCount = (await WorkspaceService.ListAsync(Cancel)).Count;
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
        await RunAsync(async () =>
        {
            _check = await Urls.VerifyAndSaveAsync(_address, EmptyToNull(_authtoken), AuthDefaults.AdminActor, Cancel);
            _verified = _check.Success;
            _authtoken = string.Empty;
            await LoadAsync();
        });
    }

    private async Task CheckAsync()
    {
        await RunAsync(async () =>
        {
            _check = await Urls.VerifyCurrentAsync(Cancel);
            _verified = _check.Success;
        });
    }

    private async Task StopAsync()
    {
        await RunAsync(async () =>
        {
            await Urls.StopTunnelAsync(AuthDefaults.AdminActor, Cancel);
            _verified = false;
            _check = null;
        });
    }

    private async Task DisconnectAsync()
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            "Disconnect the public address?",
            "The tunnel stops and the saved address is forgotten. Claude can no longer reach this computer until you set it up again. Your ngrok authtoken is kept.",
            "Disconnect",
            destructive: true);
        if (!confirmed)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await Urls.DisconnectAsync(AuthDefaults.AdminActor, Cancel);
            _address = string.Empty;
            _verified = false;
            _check = null;
        });
    }

    private async Task CopyAsync(string text)
    {
        try
        {
            await Js.InvokeVoidAsync("waymark.copy", Cancel, text);
            Snackbar.Add("Copied.", Severity.Success);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            Snackbar.Add("Copying was blocked. Select the text and copy it by hand.", Severity.Warning);
        }
    }

    private async Task SetNotifyAsync(bool enabled)
    {
        await RunAsync(async () =>
        {
            await NotifySettings.SetEnabledAsync(enabled, Cancel);
            _notifyEnabled = enabled;
        });
    }

    // Shown straight away, without the quiet period and the pause between notifications, so the owner sees at once whether it works.
    private async Task SendTestNotificationAsync()
    {
        _error = null;
        _busy = true;
        try
        {
            await Notifier.ShowAsync(ApprovalNoticeText.Test(Edge.AdminPort), Cancel);
            Snackbar.Add("Test notification sent. If nothing appeared, read the note under the button.", Severity.Success);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The test desktop notification could not be shown");
            Snackbar.Add("The notification could not be shown: " + ex.Message, Severity.Warning);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task RunAsync(Func<Task> work)
    {
        _error = null;
        _busy = true;
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A setup step failed");
            _error = "That step failed unexpectedly. The log has the details.";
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
