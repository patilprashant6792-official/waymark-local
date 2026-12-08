using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>
/// Java settings files as sources of values to hide: Spring properties and YAML, Maven settings and settings-security, gradle.properties and the
/// passwords JDBC URLs carry; and the ordinary values beside them (ports, versions, user names) that stay visible.
/// </summary>
public sealed class KnownValueJavaTests
{
    private static readonly string A = RedactionSamples.Mixed(20, 21);
    private static readonly string B = RedactionSamples.Mixed(24, 22);
    private static readonly string C = RedactionSamples.Mixed(32, 23);

    [Theory]
    [InlineData("src/main/resources/application.properties")]
    [InlineData("application-prod.yml")]
    [InlineData("application.yaml")]
    [InlineData("bootstrap.properties")]
    [InlineData("bootstrap-cloud.yml")]
    [InlineData("bootstrap.yaml")]
    [InlineData("settings.xml")]
    [InlineData(".mvn/settings-security.xml")]
    [InlineData("local.properties")]
    [InlineData("app/keystore.properties")]
    [InlineData("signing.properties")]
    [InlineData("gradle.properties")]
    public void JavaSettingsFilesAreKnownValueFiles(string path) => Assert.True(KnownValueLocations.IsWorkspaceSettingsFile(path), path);

    [Theory]
    [InlineData("Application.java")]
    [InlineData("pom.xml")]
    [InlineData("build.gradle.kts")]
    [InlineData("messages.properties")]
    [InlineData("logback.xml")]
    public void OrdinaryJavaFilesAreNot(string path) => Assert.False(KnownValueLocations.IsWorkspaceSettingsFile(path), path);

    [Theory]
    [InlineData("application.properties", "config-file")]
    [InlineData("application.yml", "config-file")]
    [InlineData("settings.xml", "config-file")]
    public void JavaSettingsFilesGetTheConfigKind(string name, string kind) => Assert.Equal(kind, KnownValueLocations.KindOfWorkspaceFile(name));

    [Fact]
    public void TheMavenMasterPasswordFileIsAMachineFile()
    {
        var home = Path.Combine(Path.GetTempPath(), "home-java");

        var files = KnownValueLocations.MachineFiles(home, null);

        Assert.Contains(files, f => f.Path == Path.Combine(home, ".m2", "settings-security.xml") && f.Kind == "maven-settings");
        Assert.Contains(files, f => f.Path == Path.Combine(home, ".m2", "settings.xml") && f.Kind == "maven-settings");
        Assert.Contains(files, f => f.Path == Path.Combine(home, ".gradle", "gradle.properties"));
        Assert.Equal(files.Count, files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void SpringPropertiesGiveTheDatasourcePasswordAndKeepTheSettings()
    {
        var text = "server.port=8080\nspring.datasource.url=jdbc:postgresql://db:5432/orders\nspring.datasource.username=orders_app\n"
            + "spring.datasource.password=" + A + "\nspring.profiles.active=dev\nspring.mail.password = " + B + "\n";

        var values = KnownValueExtractor.FromFile("application.properties", text);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.DoesNotContain("8080", values);
        Assert.DoesNotContain("orders_app", values);
        Assert.DoesNotContain("dev", values);
        Assert.DoesNotContain("jdbc:postgresql://db:5432/orders", values);
    }

    [Fact]
    public void SpringYamlGivesNestedPasswordsAndKeepsTheSettings()
    {
        var text = "server:\n  port: 8443\nspring:\n  datasource:\n    username: orders_app\n    password: " + A + "\n  mail:\n    password: \"" + B + "\"\n"
            + "app:\n  jwt:\n    secret: '" + C + "'\n  feature:\n    enabled: true\n";

        var values = KnownValueExtractor.FromFile("application.yml", text);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.Contains(C, values);
        Assert.DoesNotContain("8443", values);
        Assert.DoesNotContain("orders_app", values);
        Assert.DoesNotContain("true", values);
    }

    [Fact]
    public void AJdbcUrlGivesThePasswordInItsUserPart()
    {
        var values = KnownValueExtractor.FromFile("application.properties", "spring.datasource.url=jdbc:postgresql://orders:" + A + "@db:5432/orders\n");

        Assert.Contains(A, values);
        Assert.DoesNotContain("orders", values);
    }

    [Fact]
    public void AJdbcUrlGivesThePasswordInItsParameters()
    {
        var text = "spring.datasource.url=jdbc:mysql://db:3306/orders?user=orders_app&password=" + A + "&useSSL=true\n"
            + "reporting.url=jdbc:sqlserver://db:1433;databaseName=reports;password=" + B + ";encrypt=true\n";

        var values = KnownValueExtractor.FromFile("application.properties", text);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.DoesNotContain("orders_app", values);
        Assert.DoesNotContain("true", values);
        Assert.DoesNotContain("reports", values);
    }

    [Fact]
    public void APercentEncodedParameterIsKeptAsWrittenAndDecoded()
    {
        var values = KnownValueExtractor.FromFile("application.properties", "db.url=jdbc:mysql://db/app?pwd=" + A + "%21x\n");

        Assert.Contains(A + "%21x", values);
        Assert.Contains(A + "!x", values);
    }

    [Fact]
    public void AnAddressWithoutCredentialsGivesNothing()
    {
        var values = KnownValueExtractor.FromFile("application.properties", "eureka.url=https://registry.example/eureka?zone=eu&retries=3\n");

        Assert.Empty(values);
    }

    [Fact]
    public void MavenSettingsGiveServerPasswordsAndPassphrasesButNotUserNames()
    {
        var xml = "<settings><servers><server><id>nexus</id><username>deployer</username><password>" + A + "</password></server>"
            + "<server><id>signing</id><passphrase>" + B + "</passphrase></server></servers>"
            + "<profiles><profile><id>release</id><properties><gpg.passphrase>" + C + "</gpg.passphrase></properties></profile></profiles></settings>";

        var values = KnownValueExtractor.FromFile("settings.xml", xml);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.Contains(C, values);
        Assert.DoesNotContain("deployer", values);
        Assert.DoesNotContain("nexus", values);
        Assert.DoesNotContain("release", values);
    }

    [Fact]
    public void TheMavenMasterPasswordIsHiddenByItsShapeInsideItsBraces()
    {
        var inner = RedactionSamples.Mixed(44, 24);

        var values = KnownValueExtractor.FromFile("settings-security.xml", "<settingsSecurity><master>{" + inner + "}</master></settingsSecurity>");

        Assert.Contains(inner, values);
    }

    [Fact]
    public void AnEncryptedServerPasswordIsHiddenInsideItsBraces()
    {
        var inner = RedactionSamples.Mixed(32, 25);

        var values = KnownValueExtractor.FromFile("settings.xml", "<settings><servers><server><id>nexus</id><password>{" + inner + "}</password></server></servers></settings>");

        Assert.Contains(inner, values);
    }

    [Theory]
    [InlineData("{password}")]
    [InlineData("{}")]
    public void ABracedPlaceholderGivesNothing(string placeholder)
    {
        var values = KnownValueExtractor.FromFile("settings.xml", "<settings><servers><server><password>" + placeholder + "</password></server></servers></settings>");

        Assert.Empty(values);
    }

    [Fact]
    public void GradlePropertiesGiveSigningPasswordsAndTokensButNotVersions()
    {
        var text = "org.gradle.jvmargs=-Xmx2g -Dfile.encoding=UTF-8\nversion=3.4.1\nspringBootVersion=3.4.1\nkotlin.code.style=official\n"
            + "signing.password=" + A + "\nstorePassword=" + B + "\nsonar.token=" + C + "\n";

        var values = KnownValueExtractor.FromFile("gradle.properties", text);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.Contains(C, values);
        Assert.DoesNotContain("3.4.1", values);
        Assert.DoesNotContain("-Xmx2g -Dfile.encoding=UTF-8", values);
        Assert.DoesNotContain("official", values);
    }
}
