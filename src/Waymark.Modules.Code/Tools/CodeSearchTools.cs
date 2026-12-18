using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Security;
using Waymark.Modules.Code.Search;

namespace Waymark.Modules.Code.Tools;

[McpServerToolType]
public sealed class CodeSearchTools(ICodeSearchService search, ICodeCallersService callers, ICodeTypesService types)
{
    [McpServerTool(Name = "code_search", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Finds types, members and attributes (decorators, Java annotations) in C#, Python, TypeScript, JavaScript and Java (also inside Razor, Vue and Svelte components and Jupyter notebooks) by name or by what the code does, ranked best first. Unlike code_grep it searches symbols, not raw text.\n" +
        "USE: to locate code whose file you do not know. Not for config keys, routes, log messages or SQL (→ code_grep). Next: read a hit with code_outline + code_method; its callers with code_callers; its implementers with code_types.\n" +
        "PARAMS: query: a name ('UserService'), camel-case initials ('PSS' finds ProjectSkeletonService), a word start ('Skeleton'), several words of one name ('search global'), or 2 to 5 words describing the code ('refresh token rotation'); " +
        "\"quoted\" words must be adjacent, +word must match, -word must not; terms: synonyms or other spellings the code may use, each worth half a query word; " +
        "memberType: one kind; Interface also finds the types that list it as a base, Attribute finds where an attribute is used; matchIn: Names ignores bodies and docs, Code searches body words only; " +
        "pathGlob and includeTests: narrow by place; caseSensitive: applies to names only; page/pageSize: continue; workspace: '*' searches every enabled workspace.\n" +
        "BEHAVIOR: reads a syntax index, not compiled symbols. Besides names it matches doc comments, file paths and the words inside member bodies (identifiers, comments, strings), with stemming, so code is found even when its name says none of the query. " +
        "An exact name always ranks first, then words covered, kind of symbol and how often a method is called; tests come last. " +
        "Body words are stored as single words with secrets masked first, never as lines of code; a secret written in an unusual way can remain, so keep credentials out of source.\n" +
        "RETURNS: hits with kind, name, file and line and, for a multi-word query, the words each matched; a count ending in '+' means more candidates than were ranked: narrow the query.")]
    public Task<string> Search(
        [Description("What to find: a type or member name, camel-case initials, or a description in a few words ('Redis', 'UserService', 'refresh token rotation'). Syntax: \"phrase\", +required, -excluded. At most 200 characters and 16 words (terms included); a query of only filler words (how, does, the) is rejected. Quoted phrases need adjacent words in a name, signature or doc; with matchIn=Code they mean 'all these words'.")]
        string query,
        [Description("Workspace name as shown in Waymark, or '*' for ALL enabled workspaces")]
        string workspace,
        [Description("Optional: All (default), Class, Interface, Struct, Record, RecordStruct, Enum, Delegate, TypeAlias, Method, Constructor, Property, Field, Event, Indexer, Operator, EnumMember, Function, Variable, Attribute")]
        string memberType = "All",
        [Description("Optional: case-sensitive name matching (default false). Doc and body words are always matched ignoring case.")]
        bool caseSensitive = false,
        [Description("Optional: results per page (default 20, max 200). Use with 'page' to paginate large result sets.")]
        int? pageSize = null,
        [Description("Optional: page number, 1-based (default 1). Increment to retrieve subsequent pages.")]
        int? page = null,
        [Description("Optional: extra words that widen the search - synonyms, other spellings, the vocabulary the code probably uses (['jwt','bearer']). Up to 16 words together with the query.")]
        string[]? terms = null,
        [Description("Optional: where to look. All (default) = names, doc comments, paths and body words; Names = symbol names only; Docs = doc comments only; Code = the words used in member bodies only")]
        string matchIn = "All",
        [Description("Optional: only files matching this glob, e.g. 'src/Billing/**', '**/*.py' or 'Program.cs' (a pattern without '/' matches the file name in any folder). Only '*', '**' and '?' are patterns; '[ ] { }' are rejected.")]
        string? pathGlob = null,
        [Description("Optional: include hits in test folders (default true; false leaves them out and reports how many)")]
        bool includeTests = true,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => search.SearchAsync(workspace, query, memberType, caseSensitive, pageSize, page, terms, matchIn, pathGlob, includeTests, cancellationToken));

    [McpServerTool(Name = "code_callers", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Lists the call sites of one method or function (file, line, calling type and member, receiver) and the calls the method itself makes.\n" +
        "USE: before changing a method's signature or behavior, renaming it or deleting it, to see what breaks. Not for implementations or overrides (→ code_types); when you do not know the method's file, code_search first.\n" +
        "PARAMS: relativeFilePath + methodName: where the method is declared, not a call site; a Python class name or '__init__' finds the calls that create the class; " +
        "className: needed when two types, or two components, in the file declare that name; includeUnrelated: true lists calls whose receiver has an unrelated declared type, false only counts them; " +
        "includeTests: true when tests must change too; countOnly: true when you only need how many call sites there are and where (the size of a change), not each line; page/pageSize: continue a long list.\n" +
        "BEHAVIOR: callers are matched by name in the syntax index, then sorted by their receiver's declared type; '?' marks a receiver whose type is unknown, common in Python and JavaScript. All overloads share one result. " +
        "A TypeScript or JavaScript local function (a handler or useCallback in a React component) works too, and calls inside it are reported under its own name. " +
        "With no symbol resolution, zero callers is not proof of none (reflection, generated or dynamic code): a clean build is.\n" +
        "RETURNS: the callers page by page with the total, how many test and unrelated calls were left out, and the calls made inside the method; with countOnly one line per calling file and member with its number of call sites, the same totals, and no call-site lines or outgoing calls.")]
    public Task<string> Callers(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("Path of the source file (.cs, .py, .ts, .tsx, .js, .jsx, .java, .razor, .vue, .svelte, .ipynb and the like) that defines the method or function, relative to the workspace root (e.g. 'Services/UserService.cs')")]
        string relativeFilePath,
        [Description("Method or function name to analyze (e.g. 'GetUser', 'ProcessOrder'). A Python class name, or '__init__', finds the calls that create the class.")]
        string methodName,
        [Description("Optional: class name when the file has several classes with this method; in TypeScript and JavaScript also the function (component, hook) that declares a local function")]
        string? className = null,
        [Description("Optional: include callers in test folders (default false, production code only; their number is reported)")]
        bool includeTests = false,
        [Description("Optional: also list calls whose receiver is declared as an unrelated type, marked [on Type] (default false: they are only counted)")]
        bool includeUnrelated = false,
        [Description("Optional: callers per page, or calling members per page with countOnly (default 20, max 200). Use with 'page' when a method has many callers.")]
        int? pageSize = null,
        [Description("Optional: page number, 1-based (default 1). Increment to see more callers.")]
        int? page = null,
        [Description("Optional: true returns only the number of call sites per calling file and member (default false)")]
        bool countOnly = false,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => callers.CallersAsync(workspace, relativeFilePath, methodName, className, includeTests, includeUnrelated, pageSize, page, countOnly, cancellationToken));

    [McpServerTool(Name = "code_types", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Shows a type's whole inheritance tree in one call: every type that implements or derives from it, directly or through others, and every base type and interface it builds on, each with kind, file and line.\n" +
        "USE: before changing an interface, base class or virtual member (every implementer and subclass is affected), or to answer 'who implements IFoo' or 'what does this class inherit'. " +
        "Not for call sites (→ code_callers); when you do not know the exact name, code_search first.\n" +
        "PARAMS: typeName must match letter case exactly; a namespace prefix or type arguments are stripped, so 'App.Repo' and 'Repo<T>' both mean Repo. " +
        "memberName turns the tree into an override finder: each listed type that declares it is marked with its line and a note counts them, so one call replaces a code_method per class. " +
        "direction only shortens the answer when one side matters (a deep hierarchy can otherwise reach the output limit); it never changes what is found on the side it keeps.\n" +
        "BEHAVIOR: read-only. Built from the base lists in the syntax index and matched by simple name, without the compiler, so a subclass made by reflection or generated code can be missing: the build stays the proof. " +
        "Types that share the name are merged and named in a note; a base from a library shows as 'not in the index'; a workspace still on its first index says the result may be incomplete. " +
        "Each level is sorted by name; the walk stops at 2,000 types or 12 levels and says so; derived types in test folders that includeTests=false leaves out are counted, not dropped silently.\n" +
        "RETURNS: a header with where the type is defined and how many types are on each side, then '## Derived and implementing' and '## Bases' as indented trees (one line per type: name, kind, file:line, plus '[declares M :line]' with memberName), then the notes. " +
        "A name not in the index is an error that points to code_search.")]
    public Task<string> Types(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("Exact type name, letter case included, e.g. 'IAuditStore' or 'OrderService'. A namespace prefix or type arguments ('Repo<T>') are ignored.")]
        string typeName,
        [Description("Optional: 'both' (default), 'derived' (implementers and subclasses only) or 'bases' (what it builds on only)")]
        string? direction = null,
        [Description("Optional: a member name such as 'UsageAsync'; each listed type that declares it is marked, and a note counts them.")]
        string? memberName = null,
        [Description("Optional: include derived types in test folders (default true)")]
        bool includeTests = true,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => types.TypesAsync(workspace, typeName, direction, memberName, includeTests, cancellationToken));

    private static async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileAccessDeniedException or ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(Waymark.Core.Calls.CallFacts.NoteRefusal(ex));
        }
    }
}
