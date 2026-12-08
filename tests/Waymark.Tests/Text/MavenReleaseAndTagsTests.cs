using Waymark.Core.Text;
using Waymark.Tests.Support;
using static Waymark.Tests.Text.MavenResolverTests;

namespace Waymark.Tests.Text;

/// <summary>
/// The Java release and the tags of a Maven project whose parent sets maven.compiler.release to ${java.version} (spring-boot-starter-parent), and a
/// parent version written as ${revision}. Found by the Java lab: once the Spring Boot parent was in ~/.m2 the release read as 'not set' and the
/// lowest JDK was chosen.
/// </summary>
public sealed class MavenReleaseAndTagsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakePoms _poms = new();

    public void Dispose() => _temp.Dispose();

    private void BootParentInRepository() =>
        _poms.Poms["org.springframework.boot:spring-boot-starter-parent:4.2.0"] = Pom(
            "org.springframework.boot",
            "spring-boot-starter-parent",
            "4.2.0",
            Props(("java.version", "17"), ("maven.compiler.release", "${java.version}")));

    private MavenProject Resolve(string relativePom) =>
        MavenResolver.Resolve(_temp.PathOf(relativePom), _temp.Root, _poms, new MavenLimits(), CancellationToken.None);

    [Fact]
    public void AReleaseThatPointsToAPropertyIsInterpolatedWithTheChildsValue()
    {
        BootParentInRepository();
        _temp.Write("pom.xml", Pom("acme", "app", "1", Props(("java.version", "21")), Parent("org.springframework.boot", "spring-boot-starter-parent", "4.2.0", string.Empty)));

        Assert.Equal("21", Resolve("pom.xml").JavaRelease);
    }

    [Fact]
    public void TheParentsOwnValueIsUsedWhenTheChildSetsNone()
    {
        BootParentInRepository();
        _temp.Write("pom.xml", Pom("acme", "app", "1", parent: Parent("org.springframework.boot", "spring-boot-starter-parent", "4.2.0", string.Empty)));

        Assert.Equal("17", Resolve("pom.xml").JavaRelease);
    }

    [Fact]
    public void AnUnresolvableReleaseFallsBackToTheNextKey()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Props(("maven.compiler.release", "${not.set}"), ("maven.compiler.target", "11"))));

        Assert.Equal("11", Resolve("pom.xml").JavaRelease);
    }

    [Fact]
    public void NoUsableValueGivesNoRelease()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Props(("maven.compiler.release", "${not.set}"), ("java.version", "  "))));

        Assert.Null(Resolve("pom.xml").JavaRelease);
    }

    [Fact]
    public void AManagedVersionNamesTheParentsResolvedVersionAndItsProperty()
    {
        _temp.Write("pom.xml", Pom("acme", "root", "${revision}", Props(("revision", "1.4.0"), ("lib.version", "2.0")) + Managed(Dep("org.lib", "core", "${lib.version}"), Dep("org.lib", "fixed", "3.0"))));
        _temp.Write("app/pom.xml", Pom(null, "app", null, Deps(Dep("org.lib", "core"), Dep("org.lib", "fixed")), Parent("acme", "root", "${revision}")));

        var project = Resolve("app/pom.xml");

        var core = Assert.Single(project.Dependencies, d => d.ArtifactId == "core");
        var fixedOne = Assert.Single(project.Dependencies, d => d.ArtifactId == "fixed");
        Assert.Equal(("2.0", "parent", "root 1.4.0, property lib.version"), (core.Version, core.Source, core.Detail));
        Assert.Equal("root 1.4.0", fixedOne.Detail);
        Assert.Equal("1.4.0", project.Version);
    }

    [Fact]
    public void ThePinsShowTheParentWithItsVersionInterpolated()
    {
        _temp.Write(".mvn/maven.config", "-Drevision=2.0.0\n");
        _temp.Write("pom.xml", Pom("acme", "root", "${revision}", "<packaging>pom</packaging><modules><module>app</module></modules>"));
        _temp.Write("app/pom.xml", Pom(null, "app", null, parent: Parent("acme", "root", "${revision}")));

        var pins = JavaPins.Read(_temp.Root, _temp.PathOf("app"), _poms, new NullJavaDepsCache(), CancellationToken.None)!;

        Assert.Equal("acme:root:2.0.0", pins.Parent);
    }
}
