using Waymark.Core.Security;

namespace Waymark.Modules.Code.Memory;

/// <summary>
/// The one text check on what flows and notes store. Only a finished redaction marker is refused: it is Waymark's own placeholder for a secret
/// it hid in a result, so memory that holds one points at text that does not exist. Secret-shaped text is not checked: Waymark keeps secrets
/// from reaching the agent on the way out (the result guard), and what the agent writes into memory cannot hold one it never saw.
/// </summary>
internal static class MemoryMarkers
{
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="ArgumentException">The text contains a finished [redacted:...] marker.</exception>
    public static void Refuse(string text, string subject)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (SensitiveDataScanner.ContainsMarker(text))
        {
            throw new ArgumentException($"The {subject} contains a [redacted:...] marker, so nothing was saved. Take it out and call again; refer to a secret by name.");
        }
    }
}
