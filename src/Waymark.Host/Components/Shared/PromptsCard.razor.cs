using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Events;
using Waymark.Host.Prompts;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The Setup page's card with the prompts and skills of this version: the main prompt to copy, each skill to download as a ZIP, and whether the owner
/// already took the newest one.
/// </summary>
public partial class PromptsCard : LiveComponentBase
{
    private IReadOnlyList<PromptView> _views = [];
    private bool _reading;
    private string? _error;

    [Inject]
    private PromptCopies Copies { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<PromptsCard> Logger { get; set; } = default!;

    private (StatusState State, string Text) Overall => PromptCopies.Overall(_views) switch
    {
        PromptState.Changed => (StatusState.Attention, "New version to copy"),
        PromptState.Current => (StatusState.Healthy, "Up to date"),
        _ => (StatusState.Off, "Not copied yet"),
    };

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<PromptsTaken>(LoadAsync);
    }

    private async Task LoadAsync()
    {
        try
        {
            _views = await Copies.ListAsync(Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The prompts could not be loaded");
            _error = "The prompts could not be loaded. The log has the details.";
        }
    }

    private string StateText(PromptView view)
    {
        var verb = view.Item.IsSkill ? "downloaded" : "copied";
        return (view.State, view.TakenUtc) switch
        {
            (PromptState.Changed, { } at) => $"New version since you {verb} it ({DisplayFormat.Ago(at, Time.GetUtcNow())})",
            (PromptState.Current, { } at) => $"Newest version, {verb} {DisplayFormat.Ago(at, Time.GetUtcNow())}",
            _ => $"Not {verb} yet",
        };
    }

    // The text already reached the clipboard or the downloads folder, so a failure here only means the reminder may come again.
    private async Task TakeAsync(PromptItem item)
    {
        try
        {
            await Copies.TakeAsync(item, Cancel);
            _error = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Taking the prompt {Prompt} could not be saved", item.Id);
            _error = "You have it, but Waymark could not remember that. It may remind you again.";
        }
    }

    private async Task<bool?> DownloadAsync(PromptItem item)
    {
        try
        {
            await Js.InvokeVoidAsync("waymark.download", Cancel, item.ZipName, item.ToZip(), "application/zip");
        }
        catch (Exception ex) when (ex is JSDisconnectedException or OperationCanceledException)
        {
            // The page was closed.
            return null;
        }
        catch (JSException ex)
        {
            Logger.LogWarning(ex, "The skill {Skill} could not be downloaded", item.Id);
            Snackbar.Add("The browser did not take the download.", Severity.Warning);
            return false;
        }

        await TakeAsync(item);
        return true;
    }
}
