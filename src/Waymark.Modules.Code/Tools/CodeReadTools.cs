using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Security;
using Waymark.Modules.Code.Reading;

namespace Waymark.Modules.Code.Tools;

[McpServerToolType]
public sealed class CodeReadTools(ICodeReadService reader, ILogger<CodeReadTools> logger)
{
    [McpServerTool(Name = "code_outline", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Returns the structure of one or more source files (C#, Python, TypeScript, JavaScript, Java, Razor .razor/.cshtml, Vue, Svelte and Jupyter notebooks) without their bodies, for far fewer tokens than code_read: namespace, package or module, imports, types and their members with signatures, attributes, annotations or decorators and line ranges, module-level functions and variables, and the file's classification.\n" +
        "USE: before code_method, to see what a file holds and where. Not for other file types (→ code_read) or member bodies (→ code_method).\n" +
        "PARAMS: relativeFilePath: several files in one call, comma separated with no spaces, any mix of languages; includePrivateMembers: true for constructors (dependency injection), private helpers or a refactor of internals, false for the public API; guide: true on your first code call adds the code guide.\n" +
        "BEHAVIOR: each file is parsed from disk on every call, so the result is never stale. In TypeScript and JavaScript, functions declared inside a function (a React component's handlers, useCallback and useMemo values, a hook's helpers) are listed indented under it. " +
        "A component's markup is one member (BuildRenderTree in Razor, template in Vue and Svelte, _jspService in a JSP page) whose calls are its handlers and expressions; a notebook is read as its cells. " +
        "In Java, members that exist only after compilation (Lombok accessors and builders, record accessors, enum values) are listed and marked generated; package-private members need includePrivateMembers. " +
        "A file of any other type is refused with a pointer to code_read, which also works when a language parser cannot start.\n" +
        "RETURNS: one section per file; its line numbers are real file lines, usable with code_method and file_edit_lines.")]
    public Task<string> Outline(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description(
            "Path(s) of source file(s) (.cs, .py, .pyi, .ts, .tsx, .js, .jsx, .mts, .cts, .mjs, .cjs, .java, .jsp, .jspx, .jspf, .tag, .tagx, .razor, .cshtml, .vue, .svelte, .ipynb) relative to the workspace root. " +
            "Single: 'Services/UserService.cs' | " +
            "Batch: 'Services/UserService.cs,app/models/user.py,src/components/Table.tsx' (NO SPACES), any mix of languages")]
        string relativeFilePath,
        [Description("Optional: include non-public members (default false, public only)")]
        bool includePrivateMembers = false,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => reader.OutlineAsync(workspace, relativeFilePath, includePrivateMembers, cancellationToken));

    [McpServerTool(Name = "code_method", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Returns the full source of named members of one file, with real line numbers: methods, constructors, properties, module-level functions, and the local functions of a TypeScript or JavaScript function such as a React component's handlers.\n" +
        "USE: after code_outline or code_search, to read only the members a task needs. Not for a whole small or non-code file (→ code_read); when you do not know the file, code_search first.\n" +
        "PARAMS: methodName: several members in one call, comma separated with no spaces; every overload of a name is returned; className: needed only when two types, or two components, in the file declare that name; guide: true on your first code call adds the code guide.\n" +
        "BEHAVIOR: the file is parsed from disk on every call. A member too large for one answer (a big React component) comes back as a map of its local members with line ranges and its opening lines: fetch the parts you need by name.\n" +
        "RETURNS: per member its kind, declaring type or function, namespace, line range, return type, modifiers, doc summary (XML comment, docstring or JSDoc) and body with attributes or decorators; the line numbers go straight into file_edit_lines.")]
    public Task<string> Method(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("Path of the source file relative to the workspace root (e.g. 'Services/UserService.cs', 'app/services/user.py' or 'src/components/TradeTable.tsx')")]
        string relativeFilePath,
        [Description("Member name(s) to fetch. Single: 'GetUsers' | Batch: 'GetUsers,UpdateUser,DeleteUser' (NO SPACES)")]
        string methodName,
        [Description("Optional: class name when the file has several classes with the same member name; in TypeScript and JavaScript also the name of the function (component, hook) that declares a local member")]
        string? className = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => reader.MethodsAsync(workspace, relativeFilePath, methodName, className, cancellationToken));

    [McpServerTool(Name = "code_read", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Returns the raw text of one file with line numbers: whole, as a line range, or only the lines that contain a word. For files the code tools cannot outline (Dockerfile, launchSettings.json, project files, pyproject.toml, .razor) and source files up to about 15 KB.\n" +
        "USE: when code_outline and code_method do not fit. Not for larger C#, Python, TypeScript, JavaScript or Java files (→ code_outline + code_method, far fewer tokens) or text across many files (→ code_grep).\n" +
        "PARAMS: choose one mode, they do not combine: no optional parameter = the whole file; startLine + endLine = a slice; query = only the lines that contain it, any letter case. guide: true on your first code call adds the code guide.\n" +
        "BEHAVIOR: refused, with the reason: sensitive files (secrets, credentials, keys, settings.xml, database files) and build output; a refusal is final, so do not read the file another way. A settings file (appsettings*.json, .env, application*.properties or .yml) shows its keys only, every value replaced by <text>, <number>, <true/false> or <empty>. The file is read from disk on every call.\n" +
        "RETURNS: the requested lines, numbered with their real line numbers (valid for file_edit_lines until the file changes).")]
    public Task<string> Read(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("File path relative to the workspace root (e.g. 'Program.cs', 'Dockerfile')")]
        string relativeFilePath,
        [Description("Optional (range mode): first line to return, 1-based inclusive. Must be paired with endLine.")]
        int? startLine = null,
        [Description("Optional (range mode): last line to return, 1-based inclusive. Must be paired with startLine.")]
        int? endLine = null,
        [Description("Optional (search mode): case-insensitive text. Returns only lines that contain it. Mutually exclusive with startLine/endLine.")]
        string? query = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => reader.ReadAsync(workspace, relativeFilePath, startLine, endLine, query, cancellationToken));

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
            logger.LogWarning(ex, "A code reading tool could not read a file.");
            throw new McpException("The file could not be read. See the Waymark log for details.");
        }
    }
}
