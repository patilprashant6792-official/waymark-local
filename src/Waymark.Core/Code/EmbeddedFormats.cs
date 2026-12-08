namespace Waymark.Core.Code;

/// <summary>
/// The file formats whose code sits inside another format: Razor components and views (C# in markup), Vue and Svelte single-file components
/// (TypeScript or JavaScript in markup), JSP pages and tag files (Java in markup) and Jupyter notebooks (Python in JSON). Their indexers give the host
/// language's parser a projection of the file with the same lines, so every line number in the index is a real line of what the readers show.
/// </summary>
public static class EmbeddedFormats
{
    public const string Razor = ".razor";
    public const string Cshtml = ".cshtml";
    public const string Vue = ".vue";
    public const string Svelte = ".svelte";
    public const string Notebook = ".ipynb";
    public const string Jsp = ".jsp";
    public const string Jspx = ".jspx";
    public const string Jspf = ".jspf";
    public const string Tag = ".tag";
    public const string Tagx = ".tagx";

    /// <summary>The JSP page and tag file extensions, read as the Java inside them.</summary>
    public static IReadOnlySet<string> JspExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Jsp, Jspx, Jspf, Tag, Tagx };

    /// <summary>True for a Jupyter notebook path. Every reader and writer shows a notebook as its decoded cells, never as JSON.</summary>
    public static bool IsNotebook(string? path) =>
        path is not null && path.EndsWith(Notebook, StringComparison.OrdinalIgnoreCase);

    /// <summary>One line for the outline header that says what of the file is indexed; null for an ordinary source file.</summary>
    public static string? Describe(string? path)
    {
        var extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        return extension switch
        {
            Razor => "Razor component: directives, @code members, and one BuildRenderTree member per markup region (its calls are the handlers and expressions of the markup).",
            Cshtml => "Razor view: directives, @functions members, and one ExecuteAsync member per markup region (@{ } blocks and the expressions of the markup).",
            Vue => "Vue component: the script blocks, and a template member whose calls are the handlers and expressions of the template; styles are not indexed.",
            Svelte => "Svelte component: the script blocks, and one template member per markup region whose calls are its handlers and expressions; styles are not indexed.",
            Notebook => "Jupyter notebook, shown as its cells: code lines are the cells' code, markdown lines start with '# ', a '# %%' line opens each cell, outputs are not shown. Edit the code lines with file_edit_lines; the notebook stays valid JSON.",
            Jsp or Jspx or Jspf or Tag or Tagx => "JSP page: page imports, <%! %> declarations as members, and the scriptlets and <%= %> expressions as one _jspService member per run of code; Expression Language and tags are not indexed (code_grep finds them).",
            _ => null,
        };
    }

    /// <summary>
    /// A type name made from a file name, the way a component is named after its file: <c>user-card.vue</c> is <c>UserCard</c>,
    /// <c>+page.svelte</c> is <c>Page</c>, <c>Counter.razor</c> stays <c>Counter</c>. Never empty.
    /// </summary>
    public static string ComponentName(string relativePath)
    {
        var stem = Path.GetFileNameWithoutExtension(relativePath ?? string.Empty);
        var builder = new System.Text.StringBuilder(stem.Length);
        var upperNext = true;
        foreach (var c in stem)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                builder.Append(upperNext ? char.ToUpperInvariant(c) : c);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }

        if (builder.Length == 0)
        {
            return "Component";
        }

        return char.IsDigit(builder[0]) ? "_" + builder : builder.ToString();
    }
}
