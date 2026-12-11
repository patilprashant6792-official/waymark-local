using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Core.Tools;
using Waymark.Languages.Java;
using Waymark.Languages.Python;
using Waymark.Languages.TypeScript;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Reading;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// Pins the outline of one fixed file per language (public only and all members), so a change for one language cannot change another's output.
/// The expected text lives in <c>Code/Snapshots/*.txt</c> beside this file. A missing snapshot is written from the current output and the test is
/// skipped with a message, so the first run records it; review the new file in the diff and run again. After that any difference fails.
/// </summary>
public sealed class OutlineSnapshotTests : IDisposable
{
    private const string CSharpSource = """
        using System;

        namespace Demo.Orders;

        /// <summary>Places orders.</summary>
        [Service]
        public sealed class OrderService : IOrderService
        {
            private readonly int _count;

            public OrderService(int count) { _count = count; }

            public int Count => _count;

            /// <summary>Places one order.</summary>
            public Task<int> PlaceAsync(string id, CancellationToken ct) => Task.FromResult(_count);

            private void Hidden() { }
        }

        public interface IOrderService { Task<int> PlaceAsync(string id, CancellationToken ct); }

        """;

    private const string PythonSource = """"
        import os
        from app.db import session


        class OrderService(BaseService):
            """Places orders."""

            def __init__(self, repo):
                self.repo = repo

            @property
            def count(self) -> int:
                return 1

            def place(self, order_id: str) -> bool:
                return self._save(order_id)

            def _save(self, order_id):
                return True


        def helper(x):
            return x


        LIMIT = 10

        """";

    private const string TypeScriptSource = """
        import { Repo } from './repo';

        /** Places orders. */
        export class OrderService {
          constructor(private repo: Repo) {}

          place(id: string): boolean {
            return this.save(id);
          }

          private save(id: string): boolean {
            return true;
          }
        }

        export function helper(x: number): number {
          return x;
        }

        export const LIMIT = 10;

        """;

    private const string JavaSource = """
        package com.acme.orders;

        import lombok.Getter;

        /** Places orders. */
        @Getter
        public class OrderService extends BaseService implements Placing {
            private final OrderRepository repo;

            public OrderService(OrderRepository repo) { this.repo = repo; }

            /** Places one order. */
            public boolean place(String id) { return repo.save(id); }

            void audit() { }
        }

        /** Marks audited calls. */
        @interface Audited { String value() default ""; }

        """;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCSharpOutlineIsUnchanged(bool includePrivate)
    {
        var file = await IndexAsync(new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration())), "src/Orders/OrderService.cs", CSharpSource);

        MatchesSnapshot(Render(file, includePrivate), $"csharp-{(includePrivate ? "all" : "public")}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePythonOutlineIsUnchanged(bool includePrivate)
    {
        var file = await IndexAsync(new PythonIndexer(JavaTestSupport.Limits, NullLogger<PythonIndexer>.Instance), "app/orders/service.py", PythonSource);

        MatchesSnapshot(Render(file, includePrivate), $"python-{(includePrivate ? "all" : "public")}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTypeScriptOutlineIsUnchanged(bool includePrivate)
    {
        var file = await IndexAsync(new TypeScriptIndexer(JavaTestSupport.Limits, NullLogger<TypeScriptIndexer>.Instance), "src/orders/service.ts", TypeScriptSource);

        MatchesSnapshot(Render(file, includePrivate), $"typescript-{(includePrivate ? "all" : "public")}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheJavaOutlineIsUnchanged(bool includePrivate)
    {
        var file = await IndexAsync(new JavaIndexer(JavaTestSupport.Limits, NullLogger<JavaIndexer>.Instance), "src/main/java/com/acme/orders/OrderService.java", JavaSource);

        MatchesSnapshot(Render(file, includePrivate), $"java-{(includePrivate ? "all" : "public")}");
    }

    [Fact]
    public async Task TheJavaOutlineShowsPackageGeneratedMembersAnnotationTypesAndHiddenCount()
    {
        var file = await IndexAsync(new JavaIndexer(JavaTestSupport.Limits, NullLogger<JavaIndexer>.Instance), "src/main/java/com/acme/orders/OrderService.java", JavaSource);

        var publicOnly = Render(file, includePrivate: false);
        Assert.Contains("# `src/main/java/com/acme/orders/OrderService.java`", publicOnly, StringComparison.Ordinal);
        Assert.Contains("**Package:** `com.acme.orders`", publicOnly, StringComparison.Ordinal);
        Assert.Contains("non-public member(s) hidden", publicOnly, StringComparison.Ordinal);
        Assert.Contains("public class OrderService  // extends / implements: BaseService, Placing", publicOnly, StringComparison.Ordinal);
        Assert.Contains("public OrderRepository getRepo() // Line 8 // generated", publicOnly, StringComparison.Ordinal);
        Assert.Contains("@interface Audited", publicOnly, StringComparison.Ordinal);
        Assert.Contains("```java", publicOnly, StringComparison.Ordinal);
        Assert.Contains("@Getter", publicOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("void audit()", publicOnly, StringComparison.Ordinal);

        var all = Render(file, includePrivate: true);
        Assert.Contains("void audit()", all, StringComparison.Ordinal);
        Assert.DoesNotContain("Public members only", all, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", all, StringComparison.Ordinal);
    }

    [Fact]
    public void AJavaFileWithNoTypesSaysSoLikeCSharp()
    {
        var empty = new CodeFileIndex(new CodeFileStamp("src/main/java/com/acme/Empty.java", "h", 0, DateTimeOffset.UnixEpoch), 0, "source", [], [], [], [], CodeLanguage.Java);

        var text = Render(empty, includePrivate: false);

        Assert.Contains("*No types found*", text, StringComparison.Ordinal);
        Assert.Contains("**Package:** `com.acme`", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportsAreListedOnlyWhenAskedFor(bool includeImports)
    {
        var file = await IndexAsync(new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration())), "src/Orders/OrderService.cs", CSharpSource);

        var text = Render(file, includePrivate: false, includeImports);

        Assert.Equal(includeImports, text.Contains("using System;", StringComparison.Ordinal));
        Assert.Equal(includeImports, text.Contains("<summary>Using Directives</summary>", StringComparison.Ordinal));
        Assert.Contains("## Types (2)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheHeaderIsTwoLinesWithoutWorkspaceOrPlainClassification()
    {
        var file = await IndexAsync(new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration())), "src/Orders/OrderService.cs", CSharpSource);

        var lines = Render(file, includePrivate: true).Split('\n');

        Assert.Equal("# `src/Orders/OrderService.cs`", lines[0]);
        Assert.Equal("**Lines:** 21 | **Namespace:** `Demo.Orders`", lines[1]);
        Assert.Equal(string.Empty, lines[2]);
        Assert.DoesNotContain(lines, line => line.Contains("**Workspace:**", StringComparison.Ordinal) || line.Contains("**Classification:**", StringComparison.Ordinal));
    }

    [Fact]
    public void AClassificationOtherThanSourceIsNamed()
    {
        var test = new CodeFileIndex(new CodeFileStamp("tests/OrderTests.cs", "h", 0, DateTimeOffset.UnixEpoch), 3, CodeFileClassification.Tests, [], [], [], [], CodeLanguage.CSharp);

        var text = Render(test, includePrivate: true);

        Assert.Contains("**Lines:** 3 | **Namespace:** (none) | **Classification:** " + CodeFileClassification.Tests, text, StringComparison.Ordinal);
    }

    private static string Render(CodeFileIndex file, bool includePrivate, bool includeImports = false)
    {
        var output = new OutputBudget(200_000);
        OutlineRenderer.Render(output, file, includePrivate, truncated: false, includeImports);
        return output.Build().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private async Task<CodeFileIndex> IndexAsync(ILanguageIndexer indexer, string relativePath, string source)
    {
        var absolutePath = _temp.Write(relativePath, source);
        var result = await indexer.IndexFileAsync(absolutePath, relativePath, null, _ct);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        return result.File!;
    }

    private static void MatchesSnapshot(string actual, string name, [CallerFilePath] string sourceFile = "")
    {
        var folder = Path.Combine(Path.GetDirectoryName(sourceFile)!, "Snapshots");
        var path = Path.Combine(folder, $"outline-{name}.txt");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, actual);
            Assert.Skip($"Snapshot {Path.GetFileName(path)} was missing and has been recorded from the current output. Review it, then run again.");
        }

        var expected = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(expected, actual);
    }
}
