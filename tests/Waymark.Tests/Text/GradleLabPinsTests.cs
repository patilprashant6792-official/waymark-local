using Waymark.Core.Text;
using Waymark.Tests.Support;
using static Waymark.Tests.Text.MavenResolverTests;

namespace Waymark.Tests.Text;

/// <summary>
/// Gradle findings of the Java lab: a version from ext or def is tagged as a property (N3), a map-form dependency with a bare variable resolves
/// (known 5), a subproject takes the root build's toolchain (known 7), and an Android build names its plugin (known 8).
/// </summary>
public sealed class GradleLabPinsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakePoms _poms = new();

    public void Dispose() => _temp.Dispose();

    private JavaProjectPins Read(string folder) =>
        JavaPins.Read(_temp.Root, _temp.PathOf(folder), _poms, new NullJavaDepsCache(), CancellationToken.None) ?? throw new InvalidOperationException("No pins.");

    private const string Ledger =
        "plugins { id 'java' }\n" +
        "ext {\n    commonsLangVersion = '3.18.0'\n}\n" +
        "def jacksonVersion = '2.19.2'\n" +
        "dependencies {\n" +
        "    implementation \"org.apache.commons:commons-lang3:${commonsLangVersion}\"\n" +
        "    implementation group: 'com.fasterxml.jackson.core', name: 'jackson-databind', version: jacksonVersion\n" +
        "    implementation group: 'org.x', name: 'quoted', version: \"$jacksonVersion\"\n" +
        "    implementation group: 'org.x', name: 'missing', version: notSetAnywhere\n" +
        "    implementation 'org.slf4j:slf4j-api:2.0.17'\n" +
        "}\n";

    [Fact]
    public void VersionsFromVariablesAreTaggedAsPropertiesWithTheirName()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'ledger'\n");
        _temp.Write("build.gradle", Ledger);

        var pins = Read(".");

        Assert.Equal(("3.18.0", "property", "commonsLangVersion"), Triple(pins, "commons-lang3"));
        Assert.Equal(("2.19.2", "property", "jacksonVersion"), Triple(pins, "jackson-databind"));
        Assert.Equal(("2.19.2", "property", "jacksonVersion"), Triple(pins, "quoted"));
        Assert.Equal(("2.0.17", "literal", null), Triple(pins, "slf4j-api"));
        var missing = Assert.Single(pins.Dependencies, d => d.Artifact == "missing");
        Assert.Equal("unresolved", missing.Source);
        Assert.Contains("notSetAnywhere", missing.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ASingleProjectGradleSectionIsHeadedByItsBuildFile()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'ledger'\n");
        _temp.Write("build.gradle", Ledger);

        var pins = Read(".");

        Assert.Equal("build.gradle", Waymark.Modules.Code.Skeleton.JavaProjectSummarizer.Heading("settings.gradle", pins));
    }

    [Fact]
    public void AMultiProjectGradleSectionKeepsTheSettingsFileAndAMavenOneThePom()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'shop'\ninclude 'app'\n");
        _temp.Write("build.gradle", "plugins { id 'java' }\n");
        _temp.Write("app/build.gradle", "plugins { id 'java' }\n");

        Assert.Equal("settings.gradle", Waymark.Modules.Code.Skeleton.JavaProjectSummarizer.Heading("settings.gradle", Read(".")));
        Assert.Equal("x/pom.xml", Waymark.Modules.Code.Skeleton.JavaProjectSummarizer.Heading("x/pom.xml", null));
    }

    [Fact]
    public void ASubprojectTakesTheRootBuildsToolchainWhenItSetsNone()
    {
        _temp.Write("settings.gradle.kts", "rootProject.name = \"inv\"\ninclude(\":app\", \":core\")\n");
        _temp.Write("build.gradle.kts", "subprojects {\n  java { toolchain { languageVersion = JavaLanguageVersion.of(21) } }\n}\n");
        _temp.Write("app/build.gradle.kts", "plugins { java }\n");
        _temp.Write("core/build.gradle.kts", "plugins { java }\njava { toolchain { languageVersion = JavaLanguageVersion.of(17) } }\n");

        Assert.Equal("21", Read("app").JavaRelease);
        Assert.Equal("17", Read("core").JavaRelease);
    }

    [Theory]
    [InlineData("id 'com.android.library' version '8.11.1'", "Android Gradle Plugin 8.11.1 (library)")]
    [InlineData("id 'com.android.application' version '8.11.1'", "Android Gradle Plugin 8.11.1 (app)")]
    [InlineData("id 'com.android.library'", "Android Gradle Plugin (library)")]
    public void AnAndroidBuildNamesItsPlugin(string plugin, string expected)
    {
        _temp.Write("settings.gradle", "rootProject.name = 'droid'\n");
        _temp.Write("build.gradle", $"plugins {{ {plugin} }}\n");

        Assert.Equal(expected, Read(".").Framework);
    }

    [Fact]
    public void ADependencyLeftToABomNotFetchedYetSaysSo()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'inv'\n");
        _temp.Write("build.gradle", "dependencies {\n  testImplementation platform('org.junit:junit-bom:5.13.4')\n  testImplementation 'org.junit.jupiter:junit-jupiter'\n}\n");

        var jupiter = Assert.Single(Read(".").Dependencies, d => d.Artifact == "junit-jupiter");

        Assert.Equal("unresolved", jupiter.Source);
        Assert.Equal("its BOM is not on this computer yet (the first pkg_* call fetches it)", jupiter.Detail);
    }

    [Fact]
    public void ADependencyWithNoVersionAndNoPlatformKeepsThePlainReason()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'inv'\n");
        _temp.Write("build.gradle", "dependencies {\n  implementation 'org.lib:loose'\n}\n");

        Assert.Equal("no version and no managing BOM", Assert.Single(Read(".").Dependencies).Detail);
    }
    private static (string? Version, string Source, string? Detail) Triple(JavaProjectPins pins, string artifact)
    {
        var dependency = Assert.Single(pins.Dependencies, d => d.Artifact == artifact);
        return (dependency.Version, dependency.Source, dependency.Detail);
    }
}
