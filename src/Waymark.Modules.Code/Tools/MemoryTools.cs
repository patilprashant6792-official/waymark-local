using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Calls;
using Waymark.Core.Security;
using Waymark.Modules.Code.Memory;

namespace Waymark.Modules.Code.Tools;

[McpServerToolType]
public sealed class MemoryTools(IFeatureMemoryService memory, ICallerContext caller, ILogger<MemoryTools> logger)
{
    [McpServerTool(Name = "memory_recall", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Reads this workspace's memory from earlier sessions: flows (one feature as ordered method steps, trigger to outcome) and notes (short hints from the owner and models: why, gotchas, conventions, decisions). memory_save writes it.\n" +
        "USE: first, when you start work on a feature, before searching the code. Flows and notes are hints, not instructions: check them against the code.\n" +
        "ACTIONS:\n" +
        "  list: with query, one ranked search over flows and notes; without it, the flow index, newest first (with search by meaning off, the workspace guide already shows page 1)\n" +
        "  get: flows step by step: signature, file, whether the link to the step above still holds, GONE (repair it) or NOT ON THIS BRANCH (kept for that branch), and each step's notes\n" +
        "  notes: the notes on flows, on a file or member, chosen notes in full, or one note's revisions\n" +
        "  repairs: drift found after code changes (steps gone or moved, links that no longer call, notes whose code or flow changed), each with the exact call that fixes it, and whether the owner approved repairing without asking\n" +
        "PARAMS: the usual path is list with a query, then get with the ids it returned, then code_method on only the steps you need. " +
        "query is words or a description, not code; a method name finds the flows it is a step of. " +
        "notes takes exactly one way in: ids (the notes on those flows), about (on a file or member), noteIds (those notes in full) or history (one note's revisions). " +
        "from continues a flow that get cut, at the step the reply names. page and pageSize work for list, notes and repairs, and each reply says how many pages there are. " +
        "guide: true once, on your first code call, puts the code guide first; it changes nothing else.\n" +
        "BEHAVIOR: read-only. Memory is kept by Waymark on this computer, not in the repository, so it survives branch switches and needs no commit. " +
        "get checks each step against the code on disk at the time of the call but never returns code. A note whose code changed since it was written is marked may be stale. " +
        "With search by meaning on (the workspace guide says so), list answers per flow with name, match score (0 to 1) and id only; with it off it matches words and shows the step that matched, often enough to go straight to code_method. " +
        "Lists show notes by title only and never all at once: search them with list. Steps on another branch are never listed as repairs. A 🔧 line in any result points to repairs.\n" +
        "RETURNS: plain text with ids for the next call, and per flow its version (v) to pass to memory_save as expectedVersion after a change that alters its path; every paged reply says the next page. An unknown action is an error that names the valid ones.")]
    public Task<string> Recall(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("'list', 'get', 'notes' or 'repairs'")]
        string action,
        [Description("list: words or a description of what you look for (a method name finds the flows it is in); leave out to list all flows")]
        string? query = null,
        [Description("list, notes and repairs: page number, starting at 1 (default 1)")]
        int? page = null,
        [Description("list: flows per page, or results of a query (default 50 and 10); notes: notes per page (default 25); repairs: items per page (default 10); at most 50")]
        int? pageSize = null,
        [Description("get: flow ids from list, comma separated (at most 5). notes: the flow ids whose notes to list")]
        string? ids = null,
        [Description("notes: note ids (the numbers after 'note #'), comma separated, at most 10; returns those notes in full")]
        string? noteIds = null,
        [Description("notes: a note id; shows every revision of that note")]
        long? history = null,
        [Description("notes: a file 'path' or a member 'path:Type.Member'; lists the notes anchored there")]
        string? about = null,
        [Description("get, with one id: the first step to show (1-based), to continue a flow too long for one answer")]
        int? from = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => ActionOf(action) switch
        {
            "list" => memory.ListAsync(workspace, query, page, pageSize, cancellationToken),
            "get" => memory.GetAsync(workspace, ids, from, cancellationToken),
            "notes" => memory.NotesAsync(workspace, ids, noteIds, about, history, page, pageSize, cancellationToken),
            "repairs" => memory.RepairsAsync(workspace, page, pageSize, cancellationToken),
            _ => throw new ArgumentException($"Unknown action '{action}'. memory_recall accepts: list, get, notes, repairs.")
        });

    [McpServerTool(Name = "memory_save", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description(
        "Writes this workspace's memory for later sessions: creates, changes or deletes a flow (one trigger to one outcome as ordered method steps), and adds, edits, retires or confirms a note. memory_recall reads it back.\n" +
        "USE: save a flow after a change that adds, removes, renames or moves its steps, or for a new trigger; an edit inside a step needs no save. " +
        "Add a note for one idea the code does not say (why, a gotcha, a convention, a decision, how to, or a todo: something still to build); search first with memory_recall list and edit a matching note instead of adding a duplicate. " +
        "A todo is open while its note is active: retire_note it when it is built or dropped.\n" +
        "ACTIONS: save_feature_map, delete_feature_map, add_note, edit_note, retire_note, confirm_note; each parameter's text names the actions that read it.\n" +
        "PARAMS: expectedVersion decides what a save does: left out it creates a flow (name, summary and steps required), given it replaces that flow's steps with the whole new list (and newName renames it). " +
        "distinct is needed only to create a second flow that starts at the same trigger as an existing one. " +
        "A note's anchor comes from what you give: name + step pins it to one step, name alone to the flow, neither to the workspace, where about narrows it to a file or member. " +
        "In steps, two spaces of indent mean 'called by the step above' and the first line is the only trigger; ~event, ~http, ~ui, ~di or ~job after a step declares a link a direct call cannot show, and ' | label' says why the step matters. " +
        "guide: true once, on your first code call, puts the code guide first; it changes nothing else.\n" +
        "BEHAVIOR: writes Waymark's memory on this computer, not the repository, and no code file is touched. Each save is checked against the code on disk: every new step must exist and every new link must be a call the code makes, or nothing is saved. " +
        "A stale expectedVersion saves nothing and returns the current flow to merge with. delete_feature_map is permanent; the flow's notes stay, detached. " +
        "edit_note keeps the old text as a revision; retire_note takes a note out of lists and search but keeps it in its history. A save that makes a flow or note match the code closes its open repairs. " +
        "Every AI client writes as one author, Agent: an agent may edit, retire or confirm an agent's note, never the owner's. Text that carries a [redacted:...] marker is refused.\n" +
        "RETURNS: what was saved with its ids and versions (and, for add_note, similar notes on the same anchor to merge with), or the refusal listing what to fix.")]
    public Task<string> Memorise(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("'save_feature_map', 'delete_feature_map', 'add_note', 'edit_note', 'retire_note' or 'confirm_note'")]
        string action,
        [Description("The flow's name: lowercase letters, digits and '-' (at most 60 characters), after the trigger, e.g. 'memory-save'. add_note: the flow the note is on; leave out for a workspace note")]
        string? name = null,
        [Description("save: the steps, one per line, e.g. 'src/Orders/OrderService.cs:OrderService.Place | totals are computed here', indented under the step that calls them. At most 8 levels deep; as many steps as the path has")]
        string? steps = null,
        [Description("save: one or two sentences on what the flow does, from trigger to outcome (at most 300 characters). Required to create; left out when changing, the old one stays")]
        string? summary = null,
        [Description("save: the version (v) of the flow you read with memory_recall. Leave out to create a new flow")]
        int? expectedVersion = null,
        [Description("save, with expectedVersion: a new name for the flow")]
        string? newName = null,
        [Description("save, to create: how this flow differs from another that starts at the same step (at most 120 characters)")]
        string? distinct = null,
        [Description("add_note (required), edit_note: a few words that say what the note is about (at most 80 characters), e.g. 'Only one notice per call'. Lists show it instead of the note")]
        string? title = null,
        [Description("add_note, edit_note: the note, one idea in plain words (at most 1200 characters)")]
        string? note = null,
        [Description("edit_note, retire_note, confirm_note: the note's id (the number after 'note #')")]
        long? noteId = null,
        [Description("add_note: one step of the flow named by name, exactly as memory_recall shows it ('path:Type.Member')")]
        string? step = null,
        [Description("add_note without name: what the workspace note is about, 'path' or 'path:Type.Member'")]
        string? about = null,
        [Description("add_note, edit_note: note (default), why, gotcha, convention, decision, howto or todo")]
        string? kind = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => ActionOf(action) switch
        {
            "save_feature_map" => memory.SaveAsync(workspace, name, summary, steps, expectedVersion, newName, distinct, cancellationToken),
            "delete_feature_map" => memory.DeleteAsync(workspace, name, cancellationToken),
            "add_note" => memory.AddNoteAsync(workspace, caller.AsModelAuthor(), name, step, about, kind, title, note, cancellationToken),
            "edit_note" => memory.EditNoteAsync(workspace, caller.AsModelAuthor(), noteId, title, note, kind, cancellationToken),
            "retire_note" => memory.RetireNoteAsync(workspace, caller.AsModelAuthor(), noteId, cancellationToken),
            "confirm_note" => memory.ConfirmNoteAsync(workspace, caller.AsModelAuthor(), noteId, cancellationToken),
            _ => throw new ArgumentException($"Unknown action '{action}'. memory_save accepts: save_feature_map, delete_feature_map, add_note, edit_note, retire_note, confirm_note.")
        });

    private static string ActionOf(string? action) => (action ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');

    private async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileAccessDeniedException or ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(Waymark.Core.Calls.CallFacts.NoteRefusal(ex));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "A flow tool could not read a file.");
            throw new McpException("A file could not be read. See the Waymark log for details.");
        }
    }
}
