using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>
/// Waymark's newer rules: secret-named values in any configuration syntax, cloud formats, and long machine-made tokens, while code, hashes,
/// identifiers and paths stay readable.
/// </summary>
public sealed class WaymarkRulesTests
{
    private static readonly string Value = RedactionSamples.Mixed(20, 31);

    [Theory]
    [InlineData("connection_string: ")]
    [InlineData("my_passphrase = ")]
    [InlineData("Db_Pwd: ")]
    [InlineData("G01 connection_string: ")]
    [InlineData("  - my_passphrase: ")]
    [InlineData("2026-12-04T10:00:00Z INFO Db_Pwd: ")]
    [InlineData("* connection_string = ")]
    public void ASecretNamedKeyOnAConfigurationLineLosesItsValue(string prefix)
    {
        var result = RedactionSamples.Redact(prefix + Value + "\nnext: line");

        Assert.Equal(prefix + SensitiveDataScanner.Marker("config-secret") + "\nnext: line", result.Text);
    }

    [Fact]
    public void ReadingMarkersAgainReportsNothingNew()
    {
        var text = "clone https://" + SensitiveDataScanner.Marker("url-credentials") + "@example.com/x.git\n"
            + "Endpoint=sb://x/;SharedAccessSignature=" + SensitiveDataScanner.Marker("azure-sas") + ";\n"
            + "https://acct.blob.core.windows.net/c/f?sv=2022-11-02&sig=" + SensitiveDataScanner.Marker("azure-sas") + "&se=2026-12-31\n"
            + "\"tenantId\": \"" + SensitiveDataScanner.Marker("cloud-id") + "\"\n";

        var result = RedactionSamples.Redact(text);

        Assert.Equal(text, result.Text);
        Assert.False(result.HasFindings);
    }
    // These names are also caught by the broader provider rules (generic-api-key runs before Waymark's trailing rules), so only the outcome is checked.
    [Theory]
    [InlineData("  export lower_secret=")]
    [InlineData("Credentials=")]
    [InlineData("client_secret: ")]
    public void AnyRuleThatCatchesASecretNamedValueKeepsTheName(string prefix)
    {
        var result = RedactionSamples.Redact(prefix + Value + "\nnext: line");

        Assert.StartsWith(prefix + SensitiveDataScanner.MarkerPrefix, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Value, result.Text, StringComparison.Ordinal);
        Assert.EndsWith("]\nnext: line", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("var passphrase = \"", "\";")]
    [InlineData("connectionString: '", "',")]
    [InlineData("call(passphrase=`", "`)")]
    public void ASecretNamedKeyWithAQuotedValueLosesItAnywhere(string before, string after)
    {
        var result = RedactionSamples.Redact(before + Value + after);

        Assert.Equal(before + SensitiveDataScanner.Marker("config-secret") + after, result.Text);
    }

    [Theory]
    [InlineData("user.Password = hash;")]
    [InlineData("password: string")]
    [InlineData("apiKey: process.env.API_KEY")]
    [InlineData("token: ${{ secrets.GH_TOKEN }}")]
    [InlineData("if (password == settings.Password) Run();")]
    [InlineData("secret = GetSecret(name)")]
    [InlineData("var tokens = 4096;")]
    [InlineData("title: \"Reset the password\"")]
    public void CodeAndReferencesStayReadable(string text) => Assert.Equal(text, RedactionSamples.Redact(text).Text);

    [Fact]
    public void AnXmlElementOrAppSettingWithASecretNameLosesItsValue()
    {
        var element = RedactionSamples.Redact("<Passphrase>" + Value + "</Passphrase>");
        var setting = RedactionSamples.Redact("<add key=\"ClientSecret\" value=\"" + Value + "\" />");

        var marker = SensitiveDataScanner.Marker("xml-secret");
        Assert.Equal("<Passphrase>" + marker + "</Passphrase>", element.Text);
        Assert.Equal("<add key=\"ClientSecret\" value=\"" + marker + "\" />", setting.Text);
    }

    [Fact]
    public void TheSignatureOfAnAzureSasUrlIsHidden()
    {
        var signature = RedactionSamples.Mixed(43, 32) + "%3D";
        var url = "https://acct.blob.core.windows.net/box/file.txt?sv=2022-11-02&ss=b&sig=" + signature + "&se=2026-12-31";

        var result = RedactionSamples.Redact(url);

        Assert.Equal(url.Replace(signature, SensitiveDataScanner.Marker("azure-sas"), StringComparison.Ordinal), result.Text);
    }

    [Theory]
    [InlineData("\"tenantId\": \"", "\"")]
    [InlineData("AZURE_CLIENT_ID=", "")]
    [InlineData("subscription_id = '", "'")]
    public void ACloudIdUnderItsNameIsHidden(string before, string after)
    {
        const string Id = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

        var result = RedactionSamples.Redact(before + Id + after);

        Assert.Equal(before + SensitiveDataScanner.Marker("cloud-id") + after, result.Text);
    }

    [Fact]
    public void AGuidWithoutACloudNameStaysReadable()
    {
        const string Text = "request 3f2504e0-4f89-11d3-9a0c-0305e82c3301 finished";

        Assert.Equal(Text, RedactionSamples.Redact(Text).Text);
    }

    [Fact]
    public void TheKeyIdOfAGoogleServiceAccountIsHidden()
    {
        var id = RedactionSamples.From(RedactionSamples.Hex, 40, 33);

        var result = RedactionSamples.Redact("{\"private_key_id\": \"" + id + "\"}");

        Assert.Equal("{\"private_key_id\": \"" + SensitiveDataScanner.Marker("gcp-key-id") + "\"}", result.Text);
    }

    [Fact]
    public void ALongMachineMadeTokenIsHiddenWithoutAName()
    {
        var token = RedactionSamples.Mixed(40, 34);

        var result = RedactionSamples.Redact("reply " + token + " end");

        Assert.Equal("reply " + SensitiveDataScanner.Marker("random-token") + " end", result.Text);
    }

    [Theory]
    [InlineData("commit 3f2504e04f8911d39a0c0305e82c3301deadbeef (HEAD -> main)")]
    [InlineData("ConfigureWaymarkToolPipelineExtensions2Async was called")]
    [InlineData("see src/Waymark.Core/Security/Rules/ProviderRules.g.cs line 4")]
    [InlineData("https://github.com/betterleaks/betterleaks/blob/main/config/betterleaks.toml")]
    [InlineData("TerminalStoredCommandEncryptionV2Tests_RunsFine_Async")]
    public void HashesIdentifiersPathsAndAddressesStayReadable(string text) => Assert.Equal(text, RedactionSamples.Redact(text).Text);

    [Fact]
    public void IntegrityAndContentHashesStayReadable()
    {
        var hash = RedactionSamples.Mixed(86, 35) + "==";
        var text = "\"integrity\": \"sha512-" + hash + "\",\n\"contentHash\": \"" + hash + "\",\nsha512-" + hash + "\n";

        Assert.Equal(text, RedactionSamples.Redact(text).Text);
    }

    [Fact]
    public void ADataUriStaysReadable()
    {
        var text = "<img src=\"data:image/png;base64," + RedactionSamples.Mixed(120, 36) + "\">";

        Assert.Equal(text, RedactionSamples.Redact(text).Text);
    }

    [Fact]
    public void RedactingTheNewRulesTwiceChangesNothing()
    {
        var text = "connection_string: " + Value + "\nreply " + RedactionSamples.Mixed(40, 37) + "\n<Passphrase>" + Value + "</Passphrase>";

        var first = RedactionSamples.Redact(text);
        var second = RedactionSamples.Redact(first.Text);

        Assert.True(first.HasFindings);
        Assert.Equal(first.Text, second.Text);
        Assert.False(second.HasFindings);
    }
}
