using Waymark.Core.Text;
using Waymark.Tests.Support;

namespace Waymark.Tests.Text;

public sealed class MavenResolverTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakePoms _source = new();

    public void Dispose() => _temp.Dispose();

    internal sealed class FakePoms : IPomSource
    {
        public Dictionary<string, string> Poms { get; } = new(StringComparer.Ordinal);

        public List<string> Asked { get; } = [];

        public PomModel? Find(string groupId, string artifactId, string version)
        {
            Asked.Add($"{groupId}:{artifactId}:{version}");
            return Poms.TryGetValue($"{groupId}:{artifactId}:{version}", out var xml) ? MavenPom.Parse(xml) : null;
        }
    }

    internal static string Pom(string? groupId, string artifactId, string? version, string body = "", string? parent = null) =>
        $"<project>{parent}{(groupId is null ? string.Empty : $"<groupId>{groupId}</groupId>")}<artifactId>{artifactId}</artifactId>{(version is null ? string.Empty : $"<version>{version}</version>")}{body}</project>";

    internal static string Parent(string groupId, string artifactId, string version, string? relativePath = null) =>
        $"<parent><groupId>{groupId}</groupId><artifactId>{artifactId}</artifactId><version>{version}</version>{(relativePath is null ? string.Empty : $"<relativePath>{relativePath}</relativePath>")}</parent>";

    internal static string Dep(string groupId, string artifactId, string? version = null, string? scope = null, string? type = null) =>
        $"<dependency><groupId>{groupId}</groupId><artifactId>{artifactId}</artifactId>{(version is null ? string.Empty : $"<version>{version}</version>")}{(scope is null ? string.Empty : $"<scope>{scope}</scope>")}{(type is null ? string.Empty : $"<type>{type}</type>")}</dependency>";

    internal static string Deps(params string[] dependencies) => "<dependencies>" + string.Concat(dependencies) + "</dependencies>";

    internal static string Managed(params string[] dependencies) => "<dependencyManagement>" + Deps(dependencies) + "</dependencyManagement>";

    internal static string Props(params (string Key, string Value)[] values) =>
        "<properties>" + string.Concat(values.Select(v => $"<{v.Key}>{v.Value}</{v.Key}>")) + "</properties>";

    private MavenProject Resolve(string relativePom, MavenLimits? limits = null) =>
        MavenResolver.Resolve(_temp.PathOf(relativePom), _temp.Root, _source, limits ?? new MavenLimits(), CancellationToken.None);

    private static ResolvedDependency Dependency(MavenProject project, string artifactId) => Assert.Single(project.Dependencies, d => d.ArtifactId == artifactId);

    [Fact]
    public void AParentIsReadFromItsRelativePathAndManagesTheVersion()
    {
        _temp.Write("pom.xml", Pom("acme", "parent", "1", Props(("lib.version", "2.0")) + Managed(Dep("org.lib", "core", "${lib.version}"))));
        _temp.Write("app/pom.xml", Pom(null, "app", null, Deps(Dep("org.lib", "core")), Parent("acme", "parent", "1")));

        var project = Resolve("app/pom.xml");

        Assert.Equal(("acme", "app", "1"), (project.GroupId, project.ArtifactId, project.Version));
        var core = Dependency(project, "core");
        Assert.Equal(("2.0", "parent", "parent 1, property lib.version"), (core.Version, core.Source, core.Detail));
        Assert.Empty(project.MissingPoms);
        Assert.Empty(_source.Asked);
    }

    [Fact]
    public void AParentOutsideTheWorkspaceComesFromTheLocalRepository()
    {
        var repository = Path.Combine(_temp.Root, "repo");
        _temp.Write("repo/org/x/base/3/base-3.pom", Pom("org.x", "base", "3", Managed(Dep("org.lib", "util", "4.5"))));
        _temp.Write("ws/pom.xml", Pom("acme", "app", "1", Deps(Dep("org.lib", "util")), Parent("org.x", "base", "3", string.Empty)));

        var project = MavenResolver.Resolve(_temp.PathOf("ws/pom.xml"), _temp.PathOf("ws"), new LocalRepositoryPomSource(repository), new MavenLimits(), CancellationToken.None);

        Assert.Equal("4.5", Dependency(project, "util").Version);
        Assert.Equal("parent", Dependency(project, "util").Source);
    }

    [Fact]
    public void AMissingParentIsListed()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Deps(Dep("org.lib", "util")), Parent("org.x", "gone", "1")));

        var project = Resolve("pom.xml");

        Assert.Contains("org.x:gone:1", project.MissingPoms);
        Assert.Equal("unresolved", Dependency(project, "util").Source);
    }

    [Fact]
    public void APropertyFromTheParentResolvesAVersionAndTheRelease()
    {
        _source.Poms["acme:parent:1"] = Pom("acme", "parent", "1", Props(("lib.version", "3.1"), ("java.version", "21")));
        _temp.Write("pom.xml", Pom(null, "app", "2", Deps(Dep("org.lib", "core", "${lib.version}")), Parent("acme", "parent", "1")));

        var project = Resolve("pom.xml");

        Assert.Equal(("3.1", "property"), (Dependency(project, "core").Version, Dependency(project, "core").Source));
        Assert.Equal("21", project.JavaRelease);
    }

    [Fact]
    public void AChildPropertyOverridesAParentManagedVersion()
    {
        _source.Poms["acme:parent:1"] = Pom("acme", "parent", "1", Props(("lib.version", "1.0")) + Managed(Dep("org.lib", "core", "${lib.version}")));
        _temp.Write("pom.xml", Pom(null, "app", "2", Props(("lib.version", "2.0")) + Deps(Dep("org.lib", "core")), Parent("acme", "parent", "1")));

        Assert.Equal("2.0", Dependency(Resolve("pom.xml"), "core").Version);
    }

    [Fact]
    public void AChildPropertyDoesNotReachIntoAnImportedBom()
    {
        _source.Poms["org.bom:bom:1"] = Pom("org.bom", "bom", "1", Props(("v", "5")) + Managed(Dep("org.lib", "x", "${v}")));
        _temp.Write("pom.xml", Pom("acme", "app", "1", Props(("v", "9")) + Managed(Dep("org.bom", "bom", "1", "import", "pom")) + Deps(Dep("org.lib", "x"))));

        var x = Dependency(Resolve("pom.xml"), "x");

        Assert.Equal(("5", "bom", "bom 1"), (x.Version, x.Source, x.Detail));
    }

    [Fact]
    public void TheFirstOfTwoBomsWins()
    {
        _source.Poms["org.a:bom-a:1"] = Pom("org.a", "bom-a", "1", Managed(Dep("org.lib", "x", "1")));
        _source.Poms["org.b:bom-b:1"] = Pom("org.b", "bom-b", "1", Managed(Dep("org.lib", "x", "2")));
        _temp.Write("pom.xml", Pom("acme", "app", "1", Managed(Dep("org.a", "bom-a", "1", "import", "pom"), Dep("org.b", "bom-b", "1", "import", "pom")) + Deps(Dep("org.lib", "x"))));

        Assert.Equal("1", Dependency(Resolve("pom.xml"), "x").Version);
    }

    [Fact]
    public void AnOwnManagedEntryBeatsABom()
    {
        _source.Poms["org.a:bom-a:1"] = Pom("org.a", "bom-a", "1", Managed(Dep("org.lib", "x", "1")));
        _temp.Write("pom.xml", Pom("acme", "app", "1", Managed(Dep("org.a", "bom-a", "1", "import", "pom"), Dep("org.lib", "x", "3")) + Deps(Dep("org.lib", "x"))));

        var x = Dependency(Resolve("pom.xml"), "x");

        Assert.Equal(("3", "pom"), (x.Version, x.Source));
    }

    [Fact]
    public void AnActiveByDefaultProfileAppliesItsProperties()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1",
            Props(("v", "1")) + Deps(Dep("org.lib", "x", "${v}"))
            + "<profiles><profile><id>dev</id><activation><activeByDefault>true</activeByDefault></activation>" + Props(("v", "7")) + "</profile>"
            + "<profile><id>ci</id>" + Props(("v", "8")) + "</profile></profiles>"));

        Assert.Equal("7", Dependency(Resolve("pom.xml"), "x").Version);
    }

    [Fact]
    public void TheRevisionComesFromMavenConfig()
    {
        _temp.Write(".mvn/maven.config", "-B -Drevision=1.2.3 -Dchangelist=");
        _temp.Write("pom.xml", Pom("acme", "app", "${revision}${changelist}"));

        Assert.Equal("1.2.3", Resolve("pom.xml").Version);
    }

    [Fact]
    public void AParentCycleEnds()
    {
        _source.Poms["acme:a:1"] = Pom("acme", "a", "1", parent: Parent("acme", "b", "1"));
        _source.Poms["acme:b:1"] = Pom("acme", "b", "1", parent: Parent("acme", "a", "1"));
        _temp.Write("pom.xml", Pom("acme", "app", "1", parent: Parent("acme", "a", "1")));

        var project = Resolve("pom.xml");

        Assert.Equal("app", project.ArtifactId);
        Assert.True(_source.Asked.Count <= 3);
    }

    [Fact]
    public void TheDepthCapStopsALongParentChain()
    {
        for (var i = 0; i < 15; i++)
        {
            _source.Poms[$"acme:p{i}:1"] = Pom("acme", $"p{i}", "1", parent: Parent("acme", $"p{i + 1}", "1"));
        }

        _temp.Write("pom.xml", Pom("acme", "app", "1", parent: Parent("acme", "p0", "1")));

        Resolve("pom.xml", new MavenLimits(MaxDepth: 3));

        Assert.True(_source.Asked.Count <= 4);
    }

    [Fact]
    public void ThePomCapStopsReadingAndSaysSo()
    {
        _source.Poms["org.a:bom-a:1"] = Pom("org.a", "bom-a", "1", Managed(Dep("org.lib", "x", "1")));
        _source.Poms["org.b:bom-b:1"] = Pom("org.b", "bom-b", "1", Managed(Dep("org.lib", "y", "1")));
        _temp.Write("pom.xml", Pom("acme", "app", "1", Managed(Dep("org.a", "bom-a", "1", "import", "pom"), Dep("org.b", "bom-b", "1", "import", "pom"))));

        var project = Resolve("pom.xml", new MavenLimits(MaxPoms: 1));

        Assert.Contains(project.MissingPoms, m => m.Contains("POM limit", StringComparison.Ordinal));
    }

    [Fact]
    public void ARangeIsUnresolvedAndASingleVersionRangeIsExact()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Deps(Dep("org.lib", "ranged", "[1.0,2.0)"), Dep("org.lib", "single", "[1.5]"), Dep("org.lib", "latest", "LATEST"))));

        var project = Resolve("pom.xml");

        Assert.Equal((null, "unresolved", "range"), (Dependency(project, "ranged").Version, Dependency(project, "ranged").Source, Dependency(project, "ranged").Detail));
        Assert.Equal("1.5", Dependency(project, "single").Version);
        Assert.Equal("LATEST", Dependency(project, "latest").Detail);
    }

    [Fact]
    public void TheFrameworkComesFromTheParentOrABom()
    {
        _temp.Write("boot/pom.xml", Pom("acme", "boot", "1", parent: Parent("org.springframework.boot", "spring-boot-starter-parent", "3.4.1")));
        _temp.Write("quarkus/pom.xml", Pom("acme", "q", "1", Managed(Dep("io.quarkus.platform", "quarkus-bom", "3.17.0", "import", "pom"))));
        _temp.Write("release/pom.xml", Pom("acme", "r", "1", Props(("maven.compiler.release", "17"), ("java.version", "11"))));

        Assert.Equal("Spring Boot 3.4.1", Resolve("boot/pom.xml").Framework);
        Assert.Equal("Quarkus 3.17.0", Resolve("quarkus/pom.xml").Framework);
        Assert.Equal("17", Resolve("release/pom.xml").JavaRelease);
    }

    [Fact]
    public void AnUnreadablePomIsListedAsMissing()
    {
        var project = Resolve("nothing/pom.xml");

        Assert.Single(project.MissingPoms);
        Assert.Empty(project.Dependencies);
    }

    [Theory]
    [InlineData("${a}-${b}", "1-2")]
    [InlineData("${c}", "1")]
    [InlineData("${missing}", "${missing}")]
    [InlineData("plain", "plain")]
    public void InterpolationFollowsPropertiesThatPointAtProperties(string value, string expected) =>
        Assert.Equal(expected, MavenResolver.Interpolate(value, new Dictionary<string, string> { ["a"] = "1", ["b"] = "2", ["c"] = "${a}" }));

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData(null)]
    public void UnsafeCoordinatesNeverReachTheDisk(string? value) => Assert.False(LocalRepositoryPomSource.IsSafeCoordinate(value));
}
