using Microsoft.Extensions.Logging.Abstractions;
using TreeSitter;
using Waymark.Core.Code;
using Waymark.Languages.Java;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>Indexes Java source through the real <see cref="JavaIndexer"/> and parses snippets with the bundled grammar.</summary>
internal static class JavaTestSupport
{
    public const string DefaultPath = "src/main/java/com/acme/A.java";

    public static CodeIndexLimits Limits { get; } = new(1_000_000, 20_000, 50_000);

    public static async Task<CodeFileIndex> IndexAsync(string source, string relativePath = DefaultPath, CodeIndexLimits? limits = null)
    {
        var result = await IndexResultAsync(source, relativePath, limits);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        return result.File!;
    }

    public static async Task<SyntaxIndexResult> IndexResultAsync(string source, string relativePath = DefaultPath, CodeIndexLimits? limits = null, string? knownHash = null)
    {
        using var temp = new TempDirectory();
        var absolutePath = temp.Write(relativePath, source);
        return await new JavaIndexer(limits ?? Limits, NullLogger<JavaIndexer>.Instance)
            .IndexFileAsync(absolutePath, relativePath, knownHash, TestContext.Current.CancellationToken);
    }

    public static CodeTypeEntry Type(CodeFileIndex file, string name) => Assert.Single(file.Types, type => type.Name == name);

    public static int TypeIndex(CodeFileIndex file, string name)
    {
        var index = file.Types.ToList().FindIndex(type => type.Name == name);
        Assert.True(index >= 0, $"No type '{name}' in the file.");
        return index;
    }

    public static CodeMemberEntry Member(CodeFileIndex file, string name) => Assert.Single(file.Members, member => member.Name == name);

    public static CodeMemberEntry Member(CodeFileIndex file, string typeName, string name)
    {
        var index = TypeIndex(file, typeName);
        return Assert.Single(file.Members, member => member.TypeIndex == index && member.Name == name);
    }

    public static CodeCallSiteEntry Call(CodeFileIndex file, string callee) => Assert.Single(file.CallSites, site => site.CalleeName == callee);

    public static bool IsGenerated(CodeMemberEntry member) =>
        member.Modifiers is not null && member.Modifiers.Split(' ').Contains("generated", StringComparer.Ordinal);

    /// <summary>Parses <paramref name="source"/> and gives the first node of <paramref name="type"/> (depth first) to <paramref name="check"/>.</summary>
    public static void WithNode(string source, string type, Action<Node> check)
    {
        using var lease = JavaGrammar.RentParser();
        using var tree = lease.Parser.Parse(source) ?? throw new InvalidOperationException("The parser returned no tree.");
        var node = Find(tree.RootNode, type);
        Assert.True(node is not null, $"No '{type}' in: {tree.RootNode.Expression}");
        check(node);
    }

    public static Node? Find(Node root, string type)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Type == type)
            {
                return node;
            }

            for (var i = node.NamedChildren.Count - 1; i >= 0; i--)
            {
                stack.Push(node.NamedChildren[i]);
            }
        }

        return null;
    }
}
