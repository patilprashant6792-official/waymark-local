using System.Globalization;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Memory;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Notes;

/// <summary>A note drafted from pasted instruction text, before the owner saves it. The title is derived from the body and the owner can change it.</summary>
public sealed record NoteDraft(string Title, string Body, NoteKind Kind, string? About);

/// <summary>What an import of drafts did: how many were saved, and why the others were not.</summary>
public sealed record NoteImportResult(int Saved, IReadOnlyList<string> Problems);

/// <summary>
/// What the owner does with notes in the admin UI: read them a page at a time, add notes, edit any (an edit of an agent's note makes the new revision yours),
/// retire, confirm and pin any, and import drafts from a pasted CLAUDE.md. Every change goes through <see cref="INoteService"/> as the human author (the admin actor),
/// so the same rules and secret check apply as for agents, and every change is written to the audit trail. The service publishes NoteChanged; the pages reload on it.
/// Nothing here records a use: last used is about agents only.
/// </summary>
public sealed class NoteAdminService(INoteService notes, INoteStore store, IMemorySearch search, IMemoryUsageStore usage, IAuditStore audit, TimeProvider time)
{
    /// <summary>How many notes a page lists unless the owner picks another size.</summary>
    public const int PageSize = 20;

    /// <summary>The largest page the Notes page asks for; also the batch the 'May be stale' scan reads at a time.</summary>
    public const int MaxPageSize = 100;

    /// <summary>The page sizes the owner may pick on the Notes page.</summary>
    public static IReadOnlyList<int> PageSizes { get; } = [PageSize, 50, MaxPageSize];

    /// <summary>The owner as the author of a note.</summary>
    public static NoteAuthor Owner { get; } = new(NoteAuthorKind.Human, AuthDefaults.AdminActor);

    /// <summary>A page size within 1 and <see cref="MaxPageSize"/>, so a stale address or a bad value cannot ask for everything at once.</summary>
    public static int ClampPageSize(int pageSize) => Math.Clamp(pageSize, 1, MaxPageSize);

    /// <summary>One page (0-based) of the notes the filter keeps, <paramref name="pageSize"/> at a time, with the total.</summary>
    public Task<NotePage> ListAsync(long workspaceId, NoteFilter filter, int page, int pageSize, CancellationToken ct, MemoryOrder order = MemoryOrder.Changed)
    {
        var size = ClampPageSize(pageSize);
        return store.ListWorkspaceAsync(workspaceId, filter, Math.Max(0, page) * size, size, ct, order);
    }

    /// <summary>
    /// How many notes each filter keeps, for the counts on the view tabs. Each count reads one row and the total, so it stays cheap however many notes there are.
    /// </summary>
    public async Task<IReadOnlyDictionary<NoteFilter, int>> CountsAsync(long workspaceId, CancellationToken ct)
    {
        var counts = new Dictionary<NoteFilter, int>();
        foreach (var filter in Enum.GetValues<NoteFilter>())
        {
            var page = await store.ListWorkspaceAsync(workspaceId, filter, 0, 1, ct).ConfigureAwait(false);
            counts[filter] = page.Total;
        }

        return counts;
    }

    /// <summary>When agents last used these notes; notes never used are missing from the result.</summary>
    public Task<IReadOnlyDictionary<long, DateTimeOffset>> LastUsedAsync(long workspaceId, IReadOnlyCollection<long> ids, CancellationToken ct) =>
        usage.GetAsync(workspaceId, MemoryItemKind.Note, ids, ct);


    public Task<IReadOnlyList<Note>> GetAsync(long workspaceId, IReadOnlyList<long> ids, CancellationToken ct) => store.GetAsync(workspaceId, ids, ct);
    public Task<IReadOnlyList<Note>> ForFlowsAsync(long workspaceId, IReadOnlyList<long> mapIds, CancellationToken ct) =>
        store.ListForFlowsAsync(workspaceId, mapIds, ct);

    public Task<IReadOnlyList<Note>> HistoryAsync(long workspaceId, long id, CancellationToken ct) => store.HistoryAsync(workspaceId, id, ct);

    public Task<IReadOnlyList<Note>> PinnedAsync(long workspaceId, CancellationToken ct) => store.ListPinnedAsync(workspaceId, ct);

    public Task<IReadOnlyDictionary<long, NoteStaleness>> CheckAsync(Workspace workspace, IReadOnlyList<Note> list, CancellationToken ct) =>
        notes.CheckAsync(workspace, list, ct);

    public Task<MemorySearchResult> SearchAsync(long workspaceId, string query, CancellationToken ct) => search.SearchAsync(workspaceId, query, 30, ct);

    public async Task<NoteSaved> AddAsync(Workspace workspace, string? flow, string? step, string? about, NoteKind kind, string title, string body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var saved = await notes.AddAsync(workspace, Owner, flow, step, about, NoteKinds.ToText(kind), title, body, ct).ConfigureAwait(false);
        await AuditAsync("config.note_added", workspace, saved.Note, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<Note> EditAsync(Workspace workspace, long id, string title, string body, NoteKind kind, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var saved = await notes.EditAsync(workspace, Owner, id, title, body, NoteKinds.ToText(kind), ct).ConfigureAwait(false);
        await AuditAsync("config.note_edited", workspace, saved, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<Note> RetireAsync(Workspace workspace, long id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var saved = await notes.RetireAsync(workspace, Owner, id, ct).ConfigureAwait(false);
        await AuditAsync("config.note_retired", workspace, saved, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<Note> ConfirmAsync(Workspace workspace, long id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var saved = await notes.ConfirmAsync(workspace, Owner, id, ct).ConfigureAwait(false);
        await AuditAsync("config.note_confirmed", workspace, saved, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<Note> SetPinnedAsync(Workspace workspace, long id, bool pinned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var saved = await notes.PinAsync(workspace, Owner, id, pinned, ct).ConfigureAwait(false);
        await AuditAsync(pinned ? "config.note_pinned" : "config.note_unpinned", workspace, saved, ct).ConfigureAwait(false);
        return saved;
    }

    /// <summary>Saves the drafts the owner kept as human notes, one by one; a draft that is refused (a secret, too long) is reported and the rest are saved.</summary>
    public async Task<NoteImportResult> ImportAsync(Workspace workspace, IReadOnlyList<NoteDraft> drafts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(drafts);
        var saved = 0;
        var problems = new List<string>();
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            try
            {
                await notes.AddAsync(workspace, Owner, null, null, draft.About, NoteKinds.ToText(draft.Kind), draft.Title, draft.Body, ct).ConfigureAwait(false);
                saved++;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture, $"Draft {i + 1}: {ex.Message}"));
            }
        }

        await audit.AppendAsync(
            AuditEntries.Create(time, AuditCategory.Config, "config.note_imported", AuthDefaults.AdminActor, workspace.Name, AuditOutcome.Ok, string.Create(CultureInfo.InvariantCulture, $"{saved} saved, {problems.Count} refused")),
            ct).ConfigureAwait(false);
        return new NoteImportResult(saved, problems);
    }

    // The audit row names the note and its anchor, never its text: the text is in the database already and may be long.
    private Task AuditAsync(string action, Workspace workspace, Note note, CancellationToken ct) =>
        audit.AppendAsync(
            AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, workspace.Name, AuditOutcome.Ok, string.Create(CultureInfo.InvariantCulture, $"note #{note.Id} ({NoteKinds.ToText(note.Kind)})")),
            ct);
}
