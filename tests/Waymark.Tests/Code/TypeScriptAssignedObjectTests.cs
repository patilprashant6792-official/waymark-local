using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Core.Tools;
using Waymark.Languages.TypeScript;
using Waymark.Modules.Code.Reading;

namespace Waymark.Tests.Code;

/// <summary>
/// Scripts without modules build their API by assignment: <c>window.api = { load: function () {} }</c> or an immediately run function that
/// returns one. Those objects must be namespaces with their functions as members, or the outline of such a file is empty.
/// </summary>
public sealed class TypeScriptAssignedObjectTests : IDisposable
{
    private const string ScriptSource = """
        // Small helpers the pages call.
        /** The page helpers. */
        window.waymark = {
            download: function (fileName, text) {
                saveBlob(fileName, text);
            },
            focusById(id) {
                document.getElementById(id).focus();
            },
            /** Copies text. */
            copy: async function (text) {
                await navigator.clipboard.writeText(text);
            },
            follow: (id, force) => scrollDown(id, force),
            states: new WeakMap(),
            count: 3
        };

        window.wmGrid = (function () {
            const COLUMNS = 12;
            const clamp = function (value, low, high) { return Math.max(low, Math.min(high, value)); };
            function begin(id) {
                clamp(id, 0, COLUMNS);
            }
            function end(id) {}
            return { begin: begin, end: end };
        })();

        api.v1 = { get(path) { return fetchJson(path); } };

        window.title = "Waymark";
        settings.ui = { port: 1, host: "local" };
        handlers[key] = { run() {} };
        load().then = { run() {} };
        """;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "waymark-ts-assigned-" + Guid.NewGuid().ToString("N"));

    public TypeScriptAssignedObjectTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is harmless.
        }
    }

    [Fact]
    public async Task AnObjectOfFunctionsIsANamespaceWithItsEntriesAsMembers()
    {
        var file = await IndexAsync("wwwroot/site.js", ScriptSource);

        var index = TypeIndex(file, "waymark");
        var type = file.Types[index];
        Assert.Equal(CodeTypeKind.Namespace, type.Kind);
        Assert.Equal("public", type.Modifiers);
        Assert.Equal("The page helpers.", type.DocSummary);

        var download = Single(file, "download");
        Assert.Equal(index, download.TypeIndex);
        Assert.Equal(CodeMemberKind.Method, download.Kind);
        Assert.Equal("download: function(fileName, text)", download.Signature);

        Assert.Equal(CodeMemberKind.Method, Single(file, "focusById").Kind);
        Assert.Equal(index, Single(file, "focusById").TypeIndex);

        var copy = Single(file, "copy");
        Assert.Contains("async", copy.Modifiers!.Split(' '));
        Assert.Equal("Copies text.", copy.DocSummary);

        Assert.Equal("follow: (id, force) =>", Single(file, "follow").Signature);

        var states = Single(file, "states");
        Assert.Equal(CodeMemberKind.Property, states.Kind);
        Assert.Equal("states: new WeakMap()", states.Signature);
        Assert.Equal(CodeMemberKind.Property, Single(file, "count").Kind);
    }

    [Fact]
    public async Task CallsInsideAnEntryBelongToIt()
    {
        var file = await IndexAsync("wwwroot/site.js", ScriptSource);

        var save = Assert.Single(file.CallSites, site => site.CalleeName == "saveBlob");
        Assert.Equal("waymark", save.CallerType);
        Assert.Equal("download", save.CallerMember);
        Assert.Equal("follow", Assert.Single(file.CallSites, site => site.CalleeName == "scrollDown").CallerMember);
    }

    [Fact]
    public async Task TheDeclarationsOfAnImmediatelyRunFunctionAreItsMembers()
    {
        var file = await IndexAsync("wwwroot/site.js", ScriptSource);

        var index = TypeIndex(file, "wmGrid");
        Assert.Equal(CodeTypeKind.Namespace, file.Types[index].Kind);
        Assert.Equal(index, Single(file, "begin").TypeIndex);
        Assert.Equal(index, Single(file, "end").TypeIndex);
        Assert.Equal(index, Single(file, "clamp").TypeIndex);
        Assert.Equal(index, Single(file, "COLUMNS").TypeIndex);
        Assert.Equal("begin", Assert.Single(file.CallSites, site => site.CalleeName == "clamp").CallerMember);
    }

    [Fact]
    public async Task ADottedTargetKeepsItsPathAndOnlyTheGlobalObjectIsDropped()
    {
        var file = await IndexAsync("wwwroot/site.js", ScriptSource);

        var index = TypeIndex(file, "api.v1");
        Assert.Equal(index, Single(file, "get").TypeIndex);
        Assert.Equal("get", Assert.Single(file.CallSites, site => site.CalleeName == "fetchJson").CallerMember);
    }

    [Fact]
    public async Task OtherAssignmentsAreNotNamespaces()
    {
        var file = await IndexAsync("wwwroot/site.js", ScriptSource);

        // A plain value, an object without functions, a computed key and a call in the path give no type.
        Assert.Equal(["waymark", "wmGrid", "api.v1"], file.Types.Select(type => type.Name));
        Assert.DoesNotContain(file.Members, member => member.Name is "title" or "port" or "host" or "run");
    }

    [Fact]
    public async Task TheOutlineListsTheEntriesUnderTheirObject()
    {
        var file = await IndexAsync("wwwroot/site.js", ScriptSource);
        var output = new OutputBudget(100_000);

        OutlineRenderer.Render(output, "ws", file, includePrivate: false, truncated: false);
        var text = output.Build();

        Assert.Contains("waymark", text, StringComparison.Ordinal);
        Assert.Contains("download: function(fileName, text)", text, StringComparison.Ordinal);
        Assert.Contains("function begin(id)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("No classes, functions or variables found", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeScriptFilesGetTheSameTreatment()
    {
        var file = await IndexAsync("src/globals.ts", "globalThis.tools = { add(a: number, b: number): number { return a + b; } };\n");

        var index = TypeIndex(file, "tools");
        var add = Single(file, "add");
        Assert.Equal(index, add.TypeIndex);
        Assert.Equal("number", add.ReturnType);
    }

    private static int TypeIndex(CodeFileIndex file, string name)
    {
        var index = file.Types.ToList().FindIndex(type => type.Name == name);
        Assert.True(index >= 0, $"no type named {name}");
        return index;
    }

    private static CodeMemberEntry Single(CodeFileIndex file, string name) => Assert.Single(file.Members, member => member.Name == name);

    private async Task<CodeFileIndex> IndexAsync(string relativePath, string text)
    {
        var absolutePath = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        await File.WriteAllTextAsync(absolutePath, text, _ct);

        var indexer = new TypeScriptIndexer(new CodeIndexLimits(1_000_000, 20_000, 50_000), NullLogger<TypeScriptIndexer>.Instance);
        var result = await indexer.IndexFileAsync(absolutePath, relativePath, null, _ct);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        Assert.False(result.Truncated);
        return result.File!;
    }
}
