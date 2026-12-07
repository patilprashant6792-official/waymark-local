using Waymark.Core.Memory;

namespace Waymark.Host.Notes;

/// <summary>Where a note is anchored, as one short line for lists and the note card: 'flow › step', 'flow name', a file or member, or 'workspace'.</summary>
public static class NoteAnchorText
{
    public static string Of(Note note)
    {
        ArgumentNullException.ThrowIfNull(note);
        return note.StepSpec is not null ? $"{note.FlowName ?? note.DetachedFrom} › {NoteEmbedText.Label(note.StepSpec)}"
            : note.FlowName is not null ? $"flow {note.FlowName}"
            : note.About is not null ? note.About
            : note.DetachedFrom is not null ? $"flow {note.DetachedFrom}"
            : "workspace";
    }
}
