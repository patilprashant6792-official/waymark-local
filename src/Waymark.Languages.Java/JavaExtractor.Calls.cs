using TreeSitter;
using Waymark.Core.Code;

namespace Waymark.Languages.Java;

/// <summary>Call sites: method invocations, object creations, <c>this(...)</c> and <c>super(...)</c>, and method references.</summary>
internal sealed partial class JavaExtractor
{
    private const int MaxCalleeChars = 200;

    private static readonly HashSet<string> LocalTypeDeclarations = new(StringComparer.Ordinal)
    {
        "class_declaration", "interface_declaration", "enum_declaration", "record_declaration", "annotation_type_declaration",
    };

    /// <summary>
    /// Every call under <paramref name="scopeNode"/>, found with an explicit stack so the depth of an expression does not matter. Anonymous and local
    /// class bodies are walked as part of the member, and marked, so <c>this</c> inside them is not taken for the enclosing class.
    /// </summary>
    private void AddCalls(Node scopeNode, TypeScope? scope, string? callerMember, MethodLocals locals)
    {
        if (_callsFull)
        {
            return;
        }

        var pending = new Stack<(Node Node, bool InAnonymous)>();
        pending.Push((scopeNode, false));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (node, inAnonymous) = pending.Pop();
            var site = node.Type switch
            {
                "method_invocation" => ReadInvocation(node, scope, callerMember, locals, inAnonymous),
                "object_creation_expression" => ReadCreation(node, scope, callerMember),
                "explicit_constructor_invocation" => ReadExplicitConstructor(node, scope, callerMember),
                "method_reference" => ReadMethodReference(node, scope, callerMember, locals, inAnonymous),
                _ => null,
            };

            if (site is not null)
            {
                if (_calls.Count >= limits.MaxCallSitesPerFile)
                {
                    _callsFull = true;
                    return;
                }

                _calls.Add(site);
            }

            var children = node.NamedChildren;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                var anonymous = inAnonymous
                    || (child.Type == "class_body" && node.Type is "object_creation_expression" or "enum_constant")
                    || LocalTypeDeclarations.Contains(child.Type);
                pending.Push((child, anonymous));
            }
        }
    }

    private CodeCallSiteEntry? ReadInvocation(Node call, TypeScope? scope, string? callerMember, MethodLocals locals, bool inAnonymous)
    {
        var nameNode = call.GetChildForField("name");
        var callee = nameNode?.Text;
        if (nameNode is null || string.IsNullOrEmpty(callee) || callee.Length > MaxCalleeChars)
        {
            return null;
        }

        var target = call.GetChildForField("object");
        var (receiverType, guessed) = JavaReceivers.Resolve(target, scope, locals, _staticImports, callee, inAnonymous);

        // The name's own line: in a builder chain written over many lines the invocation node starts at the chain's first line.
        return new CodeCallSiteEntry(scope?.Name, callerMember, callee, ReceiverText(target), nameNode.StartPosition.Row + 1, receiverType, guessed);
    }

    /// <summary><c>new Foo(x)</c> and <c>new Foo() { }</c> call the constructor, which is named after the class.</summary>
    private static CodeCallSiteEntry? ReadCreation(Node creation, TypeScope? scope, string? callerMember)
    {
        var typeName = JavaText.SimpleName(creation.GetChildForField("type")?.Text);
        return string.IsNullOrEmpty(typeName) || typeName.Length > MaxCalleeChars
            ? null
            : new CodeCallSiteEntry(scope?.Name, callerMember, typeName, null, creation.StartPosition.Row + 1, typeName, false);
    }

    /// <summary><c>this(...)</c> calls a constructor of the class, <c>super(...)</c> one of the superclass.</summary>
    private static CodeCallSiteEntry? ReadExplicitConstructor(Node call, TypeScope? scope, string? callerMember)
    {
        var constructor = call.GetChildForField("constructor") ?? call.NamedChildren.FirstOrDefault(c => c.Type is "this" or "super");
        var target = constructor?.Type switch
        {
            "this" => scope?.Name,
            "super" => scope?.SuperName,
            _ => null,
        };

        return string.IsNullOrEmpty(target)
            ? null
            : new CodeCallSiteEntry(scope?.Name, callerMember, target, null, call.StartPosition.Row + 1, target, false);
    }

    /// <summary><c>Foo::bar</c> calls <c>bar</c> on Foo; <c>this::handle</c> on the enclosing class; <c>Foo::new</c> Foo's constructor.</summary>
    private CodeCallSiteEntry? ReadMethodReference(Node reference, TypeScope? scope, string? callerMember, MethodLocals locals, bool inAnonymous)
    {
        var children = reference.Children;
        var named = reference.NamedChildren;
        if (children.Count < 3 || named.Count == 0)
        {
            return null;
        }

        var target = named[0];
        var last = children[^1];
        string? callee;
        string? receiverType;
        var guessed = false;
        if (last.Type == "new")
        {
            callee = JavaText.SimpleName(target.Text);
            receiverType = callee;
        }
        else
        {
            if (last.Type != "identifier" || ReferenceEquals(last, target))
            {
                return null;
            }

            callee = last.Text;
            (receiverType, guessed) = target.Type is "this" or "super" or "identifier" or "field_access" or "scoped_identifier"
                ? JavaReceivers.Resolve(target, scope, locals, _staticImports, callee, inAnonymous)
                : (JavaText.SimpleName(target.Text), false);
        }

        return string.IsNullOrEmpty(callee) || callee.Length > MaxCalleeChars
            ? null
            : new CodeCallSiteEntry(scope?.Name, callerMember, callee, ReceiverText(target), reference.StartPosition.Row + 1, receiverType, guessed);
    }

    /// <summary>The leftmost name of a receiver chain (<c>this</c> for <c>this.repo.save()</c>); null when the chain does not start with a plain name.</summary>
    private static string? ReceiverText(Node? target)
    {
        var current = target;
        for (var depth = 0; current is not null && depth < MaxChainDepth; depth++)
        {
            switch (current.Type)
            {
                case "identifier":
                case "this":
                case "super":
                    return current.Text;
                case "field_access":
                    current = current.GetChildForField("object");
                    break;
                default:
                    return null;
            }
        }

        return null;
    }
}
