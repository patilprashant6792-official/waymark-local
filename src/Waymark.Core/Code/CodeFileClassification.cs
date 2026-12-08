namespace Waymark.Core.Code;

/// <summary>The values stored in <see cref="CodeFileIndex.Classification"/>. One value per file; the first matching rule in this order wins.</summary>
public static class CodeFileClassification
{
    /// <summary>A UI component file: a .tsx or .jsx file that declares exported PascalCase functions or classes, a .vue or .svelte single-file component, or a .razor component without @page.</summary>
    public const string Component = "component";

    /// <summary>A routable page: a .razor component or a .cshtml Razor Page with an @page directive.</summary>
    public const string Page = "page";

    /// <summary>An MVC view: a .cshtml file without @page.</summary>
    public const string View = "view";

    /// <summary>A Jupyter notebook.</summary>
    public const string Notebook = "notebook";
    /// <summary>Declares MCP tools (a type or member carries an McpServerTool attribute).</summary>
    public const string Tools = "tools";

    /// <summary>Configures an MCP server (AddMcpServer, WithTools, MapMcp...).</summary>
    public const string McpConfiguration = "mcp-configuration";

    /// <summary>Has top-level statements (a Program.cs in the modern style).</summary>
    public const string TopLevelStatements = "top-level-statements";

    /// <summary>Registers services with the dependency injection container.</summary>
    public const string DependencyInjection = "dependency-injection";

    /// <summary>Declares an API controller.</summary>
    public const string Controller = "controller";

    /// <summary>Declares only interfaces.</summary>
    public const string Interfaces = "interfaces";

    /// <summary>Test code: a test file name or folder (<c>test_x.py</c>, <c>tests/</c>, <c>conftest.py</c>).</summary>
    public const string Tests = "tests";

    /// <summary>Type declarations only, no code (a Python <c>.pyi</c> stub).</summary>
    public const string Declarations = "declarations";

    /// <summary>Settings of a project or an application (<c>settings.py</c>, <c>config.py</c>).</summary>
    public const string Configuration = "configuration";

    /// <summary>A persisted entity: a Java type annotated <c>@Entity</c>, <c>@Table</c>, <c>@MappedSuperclass</c>, <c>@Embeddable</c>, <c>@Document</c> or <c>@Node</c>.</summary>
    public const string Entity = "entity";

    /// <summary>Where an application starts: <c>@SpringBootApplication</c>, <c>@QuarkusMain</c>, or a Java <c>main</c> method.</summary>
    public const string EntryPoint = "entry-point";

    /// <summary>Code an annotation processor or a code generator wrote (<c>target/generated-sources</c>, <c>build/generated</c>); ranked last in search, like tests.</summary>
    public const string Generated = "generated";

    /// <summary>Any other source file.</summary>
    public const string Source = "source";
}
