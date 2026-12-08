using System.Text;
using Waymark.Core.Text;

namespace Waymark.Tests.Text;

public sealed class MavenPomTests
{
    private const string Body = """
          <modelVersion>4.0.0</modelVersion>
          <parent>
            <groupId>com.acme</groupId><artifactId>parent</artifactId><version>1.0</version><relativePath>../parent/pom.xml</relativePath>
          </parent>
          <artifactId>orders</artifactId>
          <packaging>jar</packaging>
          <properties><java.version>21</java.version><lib.version>2.3</lib.version></properties>
          <modules><module>core</module><module>web</module></modules>
          <dependencies>
            <dependency><groupId>org.lib</groupId><artifactId>core</artifactId><version>${lib.version}</version><scope>test</scope><type>jar</type><classifier>tests</classifier><optional>true</optional></dependency>
          </dependencies>
          <dependencyManagement><dependencies>
            <dependency><groupId>org.bom</groupId><artifactId>bom</artifactId><version>5</version><type>pom</type><scope>import</scope></dependency>
          </dependencies></dependencyManagement>
          <build><plugins>
            <plugin><artifactId>maven-compiler-plugin</artifactId><version>3.13.0</version>
              <configuration><annotationProcessorPaths><path><groupId>org.projectlombok</groupId><artifactId>lombok</artifactId><version>1.18.34</version></path></annotationProcessorPaths></configuration>
            </plugin>
          </plugins></build>
          <profiles><profile><id>dev</id><activation><activeByDefault>true</activeByDefault></activation><properties><env>dev</env></properties></profile></profiles>
          <distributionManagement><relocation><groupId>com.new</groupId><artifactId>orders-new</artifactId></relocation></distributionManagement>
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APomWithOrWithoutTheNamespaceReadsTheSame(bool withNamespace)
    {
        var open = withNamespace ? "<project xmlns=\"http://maven.apache.org/POM/4.0.0\">" : "<project>";
        var pom = MavenPom.Parse(open + Body + "</project>");

        Assert.NotNull(pom);
        Assert.Null(pom.GroupId);
        Assert.Equal("com.acme", pom.EffectiveGroupId);
        Assert.Equal("orders", pom.ArtifactId);
        Assert.Equal("1.0", pom.EffectiveVersion);
        Assert.Equal("jar", pom.Packaging);
        Assert.Equal(new PomParent("com.acme", "parent", "1.0", "../parent/pom.xml"), pom.Parent);
        Assert.Equal("21", pom.Properties["java.version"]);
        Assert.Equal(["core", "web"], pom.Modules);
        Assert.Equal(new PomDependency("org.lib", "core", "${lib.version}", "test", "jar", "tests", true), Assert.Single(pom.Dependencies));
        Assert.Equal("import", Assert.Single(pom.Managed).Scope);
        Assert.Equal(new PomPlugin("org.apache.maven.plugins", "maven-compiler-plugin", "3.13.0"), Assert.Single(pom.Plugins));
        Assert.Equal("lombok", Assert.Single(pom.AnnotationProcessors).ArtifactId);
        var profile = Assert.Single(pom.Profiles);
        Assert.True(profile.ActiveByDefault);
        Assert.Equal("dev", profile.Properties["env"]);
        Assert.Equal(new PomRelocation("com.new", "orders-new", null), pom.Relocation);
    }

    [Fact]
    public void Maven4SubprojectsAreModules() =>
        Assert.Equal(["a", "b"], MavenPom.Parse("<project><subprojects><subproject>a</subproject><subproject>b</subproject></subprojects></project>")!.Modules);

    [Fact]
    public void AnEmptyRelativePathIsKept() =>
        Assert.Equal(string.Empty, MavenPom.Parse("<project><parent><groupId>g</groupId><artifactId>a</artifactId><version>1</version><relativePath/></parent></project>")!.Parent!.RelativePath);

    [Fact]
    public void ADtdIsRefused() =>
        Assert.Null(MavenPom.Parse("<!DOCTYPE project [<!ENTITY x \"y\">]><project><artifactId>&x;</artifactId></project>"));

    [Fact]
    public void AnExternalEntityIsRefused() =>
        Assert.Null(MavenPom.Parse("<!DOCTYPE project [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><project><artifactId>&x;</artifactId></project>"));

    [Fact]
    public void NestingDeeperThanTheCapIsRefused()
    {
        var xml = new StringBuilder("<project>");
        for (var i = 0; i < 70; i++)
        {
            xml.Append("<a>");
        }

        for (var i = 0; i < 70; i++)
        {
            xml.Append("</a>");
        }

        Assert.Null(MavenPom.Parse(xml.Append("</project>").ToString()));
    }

    [Fact]
    public void OversizedTextIsRefused() => Assert.Null(MavenPom.LoadSafe("<project><artifactId>long-enough</artifactId></project>", maxChars: 10));

    [Theory]
    [InlineData("<project><artifactId>x</artifactId>")]
    [InlineData("not xml")]
    [InlineData("<settings><x/></settings>")]
    [InlineData("")]
    public void MalformedOrForeignXmlGivesNull(string xml) => Assert.Null(MavenPom.Parse(xml));
}
