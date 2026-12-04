using System.Collections;
using System.Text;
using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>The values read out of credential and settings files: what a name or a shape marks as secret, and nothing ordinary.</summary>
public sealed class KnownValueExtractorTests
{
    private static readonly string A = RedactionSamples.Mixed(20, 11);
    private static readonly string B = RedactionSamples.Mixed(40, 12);

    [Fact]
    public void DotEnvGivesTheSecretValuesAndNotTheSettings()
    {
        var text = $"# comment\nDB_PASSWORD={A}\nPORT=3000\nNODE_ENV=development\nexport API_TOKEN=\"{B}\"\nEMPTY=\n";

        var values = KnownValueExtractor.FromFile(".env", text);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.DoesNotContain("3000", values);
        Assert.DoesNotContain("development", values);
    }

    [Fact]
    public void IniFilesSuchAsAwsCredentialsAreRead()
    {
        var text = $"[default]\naws_access_key_id = AKIA{RedactionSamples.From(RedactionSamples.Upper, 16, 3)}\naws_secret_access_key = {B}\nregion = eu-west-1\n";

        var values = KnownValueExtractor.FromFile("credentials", text);

        Assert.Contains(B, values);
        Assert.DoesNotContain("eu-west-1", values);
    }

    [Fact]
    public void AnNpmrcTokenAfterTheRegistryPathIsRead()
    {
        var values = KnownValueExtractor.FromFile(".npmrc", $"//registry.npmjs.org/:_authToken={A}\nregistry=https://registry.npmjs.org/\n");

        Assert.Contains(A, values);
        Assert.DoesNotContain("https://registry.npmjs.org/", values);
    }

    [Fact]
    public void JsonSettingsGiveNamedValuesAndConnectionStringPasswords()
    {
        var password = "Pw_" + RedactionSamples.Mixed(12, 4);
        var json = "{\"ConnectionStrings\":{\"Db\":\"Server=x;Database=y;User Id=sa;Password=" + password + ";\"},"
            + "\"Api\":{\"Key\":\"" + A + "\",\"BaseUrl\":\"https://example.com\"},\"Logging\":{\"LogLevel\":{\"Default\":\"Information\"}}}";

        var values = KnownValueExtractor.FromFile("appsettings.Development.json", json);

        Assert.Contains(password, values);
        Assert.Contains(A, values);
        Assert.DoesNotContain("Information", values);
        Assert.DoesNotContain("https://example.com", values);
    }

    [Fact]
    public void ADockerAuthBlobGivesItselfAndThePasswordInside()
    {
        var password = "Dk_" + RedactionSamples.Mixed(14, 5);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("me:" + password));
        var json = "{\"auths\":{\"ghcr.io\":{\"auth\":\"" + auth + "\"}}}";

        var values = KnownValueExtractor.FromFile("config.json", json);

        Assert.Contains(auth, values);
        Assert.Contains(password, values);
    }

    [Fact]
    public void YamlLinesSuchAsAKubeconfigAreRead()
    {
        var text = $"users:\n- name: dev\n  user:\n    token: {A}\n    client-key-data: {B}\nclusters:\n- cluster:\n    server: https://k8s.example.com\n";

        var values = KnownValueExtractor.FromFile("config", text);

        Assert.Contains(A, values);
        Assert.Contains(B, values);
        Assert.DoesNotContain("dev", values);
    }

    [Fact]
    public void NuGetConfigGivesTheFeedPasswordButNotTheUserName()
    {
        var password = "Feed_" + RedactionSamples.Mixed(12, 6);
        var xml = "<?xml version=\"1.0\"?><configuration><packageSourceCredentials><feed><add key=\"Username\" value=\"someone\" />"
            + "<add key=\"ClearTextPassword\" value=\"" + password + "\" /></feed></packageSourceCredentials></configuration>";

        var values = KnownValueExtractor.FromFile("NuGet.Config", xml);

        Assert.Contains(password, values);
        Assert.DoesNotContain("someone", values);
    }

    [Fact]
    public void XmlElementsAndConnectionStringAttributesAreRead()
    {
        var password = "Mvn_" + RedactionSamples.Mixed(12, 7);
        var db = "Db_" + RedactionSamples.Mixed(12, 8);
        var xml = "<settings><servers><server><id>repo</id><password>" + password + "</password></server></servers>"
            + "<connectionStrings><add name=\"main\" connectionString=\"Server=.;Pwd=" + db + "\" /></connectionStrings></settings>";

        var values = KnownValueExtractor.FromFile("settings.xml", xml);

        Assert.Contains(password, values);
        Assert.Contains(db, values);
        Assert.DoesNotContain("repo", values);
    }

    [Fact]
    public void ADocumentTypeDefinitionIsNotProcessed()
    {
        var xml = "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x><password>&e;</password></x>";

        var values = KnownValueExtractor.FromFile("web.config", xml);

        Assert.DoesNotContain(values, value => value.Contains("root:", StringComparison.Ordinal));
    }

    [Fact]
    public void NetrcGivesThePassword()
    {
        var values = KnownValueExtractor.FromFile(".netrc", $"machine github.com\n  login someone\n  password {A}\n");

        Assert.Equal([A], values);
    }

    [Fact]
    public void GitCredentialsGiveThePasswordAsWrittenAndDecoded()
    {
        var raw = "Gc%40" + RedactionSamples.Mixed(10, 9);

        var values = KnownValueExtractor.FromFile(".git-credentials", $"https://someone:{raw}@github.com\n");

        Assert.Contains(raw, values);
        Assert.Contains(Uri.UnescapeDataString(raw), values);
    }

    [Fact]
    public void PgpassGivesTheLastFieldWithEscapes()
    {
        var values = KnownValueExtractor.FromFile(".pgpass", "localhost:5432:db:someone:Pg\\:pass_77xy\n# comment\n");

        Assert.Equal(["Pg:pass_77xy"], values);
    }

    [Fact]
    public void ALongMachineMadeValueIsKeptWhateverItsName()
    {
        var values = KnownValueExtractor.FromFile(".env", $"STRIPE={B}\nGREETING=hello world how are you\n");

        Assert.Contains(B, values);
        Assert.DoesNotContain("hello world how are you", values);
    }

    [Fact]
    public void TheEnvironmentGivesOnlyCredentialNamedValues()
    {
        var variables = new Hashtable { ["GITHUB_TOKEN"] = A, ["HOME"] = "/Users/someone", ["PATH"] = "/usr/bin:/bin", ["LANG"] = "en_US.UTF-8" };

        Assert.Equal([A], KnownValueExtractor.FromEnvironment(variables));
    }

    [Fact]
    public void AConnectionStringGivesItsSecretParts()
    {
        var values = KnownValueExtractor.FromConnectionString($"Endpoint=sb://x.servicebus.windows.net/;SharedAccessKeyName=root;SharedAccessKey={B}");

        Assert.Equal([B], values);
    }

    [Theory]
    [InlineData("/usr/local/bin/tool")]
    [InlineData("~/projects/app")]
    [InlineData("C:\\Users\\someone")]
    [InlineData("https://example.com/path")]
    [InlineData("123456")]
    [InlineData("localhost")]
    [InlineData("${DB_PASSWORD}")]
    [InlineData("true")]
    [InlineData(null)]
    public void PathsAddressesNumbersWordsAndPlaceholdersAreNotWorthHiding(string? value) =>
        Assert.False(KnownValueExtractor.IsWorthMasking(value));

    [Theory]
    [InlineData("hunter2-real")]
    [InlineData("postgres://someone:pw@db")]
    [InlineData("12345678901234")]
    public void RealValuesAreWorthHiding(string value) => Assert.True(KnownValueExtractor.IsWorthMasking(value));

    [Fact]
    public void BrokenJsonIsReadAsLines()
    {
        var values = KnownValueExtractor.FromFile("secrets.json", "{ \"password\": \"" + A + "\", ");

        Assert.Contains(A, values);
    }
}
