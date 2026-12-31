namespace Waymark.Core.Agents;

/// <summary>
/// One starting point of the New agent page: a tool preset (<see cref="AgentToolProfiles"/>, or none for a blank agent), how file changes are
/// approved, and a worked example of a name, a description, instructions and what is news from it, for the owner to start from.
/// </summary>
public sealed record AgentTemplate(
    string Id,
    string Title,
    string Line,
    string? Profile,
    AgentApprovalMode ApprovalMode,
    string ExampleName,
    string ExampleDescription,
    string ExampleInstructions,
    string ExampleNews);

/// <summary>The starting points for a new agent, and the daily budgets the page offers. Pure.</summary>
public static class AgentTemplates
{
    public const string Memory = AgentToolProfiles.Memory;
    public const string Reader = AgentToolProfiles.Reader;
    public const string Editor = AgentToolProfiles.Editor;
    public const string Orchestrator = AgentToolProfiles.Orchestrator;
    public const string Blank = "blank";

    /// <summary>A background curator of flows and notes: the first use case, and the default.</summary>
    public const string MemoryInstructions =
        "You keep Waymark's memory of the code accurate and fine-grained: its flows (feature maps) and notes.\n\n" +
        "Each task:\n" +
        "1. Call memory_recall(action='repairs') for the workspace and fix what it lists first.\n" +
        "2. Find what changed with code_changes_since, for the period the task names (otherwise the last 24 hours).\n" +
        "3. For each changed area, find its flows with memory_recall(action='list', query=<method or feature>). Read only the steps that changed with code_method, and update a flow (memory_save with expectedVersion) when its path changed.\n" +
        "4. A feature you traced that has no flow yet: save it as a new flow named after its trigger, in kebab-case.\n" +
        "5. Add a note only for what the code does not say (why, gotcha, decision). Search first, and edit a matching note instead of adding a duplicate.\n" +
        "6. Never guess: every step you save must exist in the code now.\n\n" +
        "End with the flows and notes you saved (names and ids) and what you left for the next run.";

    public const string ReaderInstructions =
        "You answer questions about a codebase by reading it, and change nothing.\n\n" +
        "Your tools: code_skeleton and code_folder_files show the layout; code_search and code_types find types and members; code_outline and code_method read them; " +
        "code_callers and code_grep follow calls and text; memory_recall reads the flows and notes others saved; pkg_find and pkg_expand show what a package exposes. " +
        "Pass guide: true on your first call to each tool group.\n\n" +
        "How to work:\n" +
        "1. Start from memory_recall(action='list', query=<the subject>): a saved flow is the fastest map.\n" +
        "2. Read only what the question needs: an outline first, then the members you need.\n" +
        "3. Quote file paths and member names for every claim, so the answer can be checked.\n\n" +
        "End with the answer first, then what you read to reach it.";

    public const string EditorInstructions =
        "You make small, careful changes to a codebase: a fix, a rename, a missing check.\n\n" +
        "Your tools: the code_ tools read the code; file_edit_lines, file_write, file_replace and file_move change files; memory_recall reads saved flows and notes. " +
        "Pass guide: true on your first call to each tool group. File changes may wait for the owner's approval: if one is denied, do not try it again.\n\n" +
        "How to work:\n" +
        "1. Read the code you will change and its callers (code_callers) before you change it.\n" +
        "2. Change as little as the task needs, in the style of the code around it. Never delete files.\n" +
        "3. Re-read each changed range afterwards to confirm it landed where you meant.\n\n" +
        "End with every file you changed, one line each on what and why, and anything you left for the owner.";

    public const string OrchestratorInstructions =
        "You plan work and hand it to other agents, then report what came back.\n\n" +
        "Your tools: the reading tools to understand the task, and agents to give work to the agents you may call and wait for their answers " +
        "(agents(action='run', agent=..., prompt=..., waitSeconds=45), then agents(action='status') while it runs). Pass guide: true on your first call to each tool group.\n\n" +
        "How to work:\n" +
        "1. Read enough to split the task into self-contained pieces; each prompt you send must stand alone, since the other agent sees nothing of yours.\n" +
        "2. Give each piece to the agent whose description fits it, with the workspace it concerns.\n" +
        "3. Wait for each answer and check it against the code where it matters. When it has a gap and the agent holds a conversation, ask it more (agents(action='ask', conversationId=..., prompt=<what is missing>)) instead of starting over; hand on other follow-up work only when needed.\n\n" +
        "End with what each agent did (task ids), what is done, and what is left.";

    public static IReadOnlyList<AgentTemplate> All { get; } =
    [
        new(Memory, "Memory keeper", "Reads code, keeps flows and notes.", AgentToolProfiles.Memory, AgentApprovalMode.Auto,
            "memory-curator", "Keeps flows and notes in step with the code.", MemoryInstructions,
            "News: documentation that says something the code does not do; a decision the code no longer follows.\nRoutine: notes and flows added, repaired or merged."),
        new(Reader, "Reader", "Reads code, memory and package APIs.", AgentToolProfiles.Reader, AgentApprovalMode.Auto,
            "code-explainer", "Answers questions about the code by reading it.", ReaderInstructions,
            "News: a fault, a risk or a contradiction met while reading, also when nobody asked about it.\nRoutine: the answers themselves; whoever asked has them."),
        new(Editor, "Editor", "Reader, plus it writes and moves files.", AgentToolProfiles.Editor, AgentApprovalMode.Ask,
            "small-fixer", "Makes small, careful code changes and asks before each one.", EditorInstructions,
            "News: something that now behaves differently for the people who use it; a problem the change did not solve; work left half done, and why.\nRoutine: a small edit that went as asked."),
        new(Orchestrator, "Orchestrator", "Reader, plus it hands work to agents.", AgentToolProfiles.Orchestrator, AgentApprovalMode.Auto,
            "planner", "Splits work and hands it to the agents it may call.", OrchestratorInstructions,
            "News: a result to use or decide on; work that stopped, and why.\nRoutine: who got which piece, and progress on the way."),
        new(Blank, "Blank", "No tools yet: pick each one yourself.", null, AgentApprovalMode.Auto,
            string.Empty, string.Empty, string.Empty, string.Empty),
    ];

    /// <summary>Daily token budgets offered as one click; 0 is no budget.</summary>
    public static IReadOnlyList<long> Budgets { get; } = [300_000, 1_000_000, 2_000_000, 0];

    /// <summary>The template with this id, or the default (Memory keeper) for an unknown one.</summary>
    public static AgentTemplate Find(string? id) =>
        All.FirstOrDefault(template => string.Equals(template.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}
