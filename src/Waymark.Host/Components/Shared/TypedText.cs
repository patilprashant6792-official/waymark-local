using Microsoft.JSInterop;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The text a field shows in the browser, read just before it is sent. A connection that dropped while the owner typed leaves the server with an
/// older text; sending that would put words in the owner's mouth.
/// </summary>
internal static class TypedText
{
    public const string Unreadable = "What you typed could not be read from the page, so nothing was sent. Try again.";

    /// <param name="field">The field's data-wm-field.</param>
    /// <param name="known">The text the server has, used when the field is not on the page.</param>
    /// <returns>The text on screen; null when it could not be read.</returns>
    public static async Task<string?> ReadAsync(IJSRuntime js, string field, string known, ILogger logger)
    {
        try
        {
            return await js.InvokeAsync<string?>("waymark.fieldText", field) ?? known;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning(ex, "The text of the field {Field} could not be read from the page", field);
            return null;
        }
    }

    /// <summary>Puts the cursor in the field; a page that is gone needs none.</summary>
    public static async Task FocusAsync(IJSRuntime js, string field, ILogger logger)
    {
        try
        {
            await js.InvokeVoidAsync("waymark.focusField", field);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogDebug(ex, "The field {Field} could not be focused", field);
        }
    }
}
