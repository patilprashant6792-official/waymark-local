using Waymark.Core.Text;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Maven;

namespace Waymark.Tests.MavenPackages;

/// <summary>pkg_find on a BOM or parent POM: a normal result filtered by the query, versions resolved (demo F2, F3).</summary>
public sealed class MavenPomMarkdownTests
{
    private static readonly ResolvedDependency[] SpringLike =
    [
        Entry("org.flywaydb", "flyway-core", "12.11.0"),
        Entry("org.flywaydb", "flyway-database-postgresql", "12.11.0"),
        Entry("org.springframework", "spring-web", "7.1.0"),
        Entry("org.loose", "floating", null, "property nowhere.version is not set"),
    ];

    [Fact]
    public void TheQueryFiltersTheManagedArtifacts()
    {
        var text = MavenPomMarkdown.Render(Pom(SpringLike), "flyway", 10, 20_000);

        Assert.Contains("manages 4 artifact(s), 2 match 'flyway'", text, StringComparison.Ordinal);
        Assert.Contains("- `org.flywaydb:flyway-core` **12.11.0**", text, StringComparison.Ordinal);
        Assert.Contains("- `org.flywaydb:flyway-database-postgresql` **12.11.0**", text, StringComparison.Ordinal);
        Assert.DoesNotContain("spring-web", text, StringComparison.Ordinal);
        Assert.DoesNotContain("${", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryWordMustMatchInAnyLetterCase()
    {
        var text = MavenPomMarkdown.Render(Pom(SpringLike), "FLYWAY postgresql", 10, 20_000);

        Assert.Contains("flyway-database-postgresql", text, StringComparison.Ordinal);
        Assert.DoesNotContain("flyway-core", text, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAQueryEverythingIsListed()
    {
        var text = MavenPomMarkdown.Render(Pom(SpringLike), null, 10, 20_000);

        Assert.Contains("manages 4 artifact(s)", text, StringComparison.Ordinal);
        Assert.DoesNotContain(" match '", text, StringComparison.Ordinal);
        Assert.Contains("spring-web", text, StringComparison.Ordinal);
        Assert.Contains("- `org.loose:floating` version unresolved (property nowhere.version is not set)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingMatchingSaysSo()
    {
        var text = MavenPomMarkdown.Render(Pom(SpringLike), "hibernate", 10, 20_000);

        Assert.Contains("None of the 4 managed artifacts matches 'hibernate'", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AParentThatManagesNothingPointsToItsParent()
    {
        var text = MavenPomMarkdown.Render(Pom([], "org.springframework.boot:spring-boot-dependencies:4.2.0"), "flyway", 10, 20_000);

        Assert.Contains("Parent: org.springframework.boot:spring-boot-dependencies:4.2.0", text, StringComparison.Ordinal);
        Assert.Contains("packageId org.springframework.boot:spring-boot-dependencies, version 4.2.0", text, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingPomsAreNamed()
    {
        var text = MavenPomMarkdown.Render(Pom(SpringLike, missing: ["org.gone:bom:1"]), null, 10, 20_000);

        Assert.Contains("Not read (versions they manage are missing or unresolved): org.gone:bom:1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ASmallLimitStillShowsAUsefulList()
    {
        var many = Enumerable.Range(0, MavenPomMarkdown.MinEntries + 5).Select(i => Entry("org.many", $"a{i:D3}", "1.0")).ToArray();

        var text = MavenPomMarkdown.Render(Pom(many), null, 1, 200_000);

        Assert.Equal(MavenPomMarkdown.MinEntries, text.Split('\n').Count(l => l.StartsWith("- `", StringComparison.Ordinal)));
        Assert.Contains($"Showing {MavenPomMarkdown.MinEntries} of {MavenPomMarkdown.MinEntries + 5}", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheExceptionMessageNamesWhatItManagesWithResolvedVersions()
    {
        var ex = Pom(SpringLike);

        Assert.Contains("manages 4 artifact(s): org.flywaydb:flyway-core:12.11.0", ex.Message, StringComparison.Ordinal);
        Assert.Contains("org.loose:floating:?", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("org.x:deps:2.0", "org.x:deps", "2.0")]
    [InlineData("org.springframework.boot:spring-boot-dependencies:4.2.0", "org.springframework.boot:spring-boot-dependencies", "4.2.0")]
    public void MissingPomEntriesAreParsed(string entry, string id, string version)
    {
        var parsed = MavenPackageLoader.ParseMissingPom(entry);

        Assert.NotNull(parsed);
        Assert.Equal((id, version), (parsed.Value.Coordinates.Id, parsed.Value.Version));
    }

    [Theory]
    [InlineData("org.x:deps:2.0 (POM limit 200 reached)")]
    [InlineData("org.x:deps (parent without a version)")]
    [InlineData("org.x:deps:${v}")]
    [InlineData("../x:y:1")]
    [InlineData("")]
    public void EntriesWithANoteOrUnsafeTextAreNotFetched(string entry) => Assert.Null(MavenPackageLoader.ParseMissingPom(entry));

    private static ResolvedDependency Entry(string group, string artifact, string? version, string? detail = null) =>
        new(group, artifact, version, "compile", version is null ? "unresolved" : "bom", detail ?? "spring-boot-dependencies 4.2.0", $"{group}:{artifact}:{version}");

    private static MavenPomPackageException Pom(IReadOnlyList<ResolvedDependency> managed, string? parent = null, IReadOnlyList<string>? missing = null) =>
        new("org.springframework.boot:spring-boot-dependencies", "4.2.0", managed, parent, missing ?? []);
}
