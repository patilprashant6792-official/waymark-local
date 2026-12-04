using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Waymark.Core.Security;
using Waymark.Core.Security.Rules;

namespace Waymark.Tests.Security;

/// <summary>The rules generated from Betterleaks: copied exactly, all usable, fast on ordinary output, and catching the formats they name.</summary>
public sealed class ProviderRulesTests
{
    private const string LowerAlnum = RedactionSamples.Lower + RedactionSamples.Digits;

    [Fact]
    public void TheRulesAreExactlyWhatTheGeneratorWrote()
    {
        var parts = ProviderRules.All.Select(rule => string.Join(
            '\n',
            rule.Id,
            rule.Pattern,
            string.Join(',', rule.Keywords),
            rule.SecretGroup.ToString(CultureInfo.InvariantCulture),
            rule.EntropyFloor?.ToString(CultureInfo.InvariantCulture) ?? "null",
            rule.EntropyFloorInclusive ? "true" : "false"));

        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n\n", parts))));

        Assert.Equal(ProviderRules.Fingerprint, digest);
        Assert.Equal(453, ProviderRules.All.Count);
        Assert.Equal(ProviderRules.All.Count, ProviderRules.All.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void EveryRuleBuildsAndFinishesOnOrdinaryOutput()
    {
        var sample = OrdinaryOutput();
        var failures = new List<string>();
        foreach (var definition in ProviderRules.All)
        {
            try
            {
                var rule = WaymarkRules.FromProvider(definition);
                _ = rule.Apply(sample, keepLineBreaks: false, out _);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                failures.Add($"{definition.Id}: {ex.GetType().Name} {ex.Message}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void EveryKindIsAValidMarkerKind()
    {
        foreach (var definition in ProviderRules.All)
        {
            Assert.True(SensitiveDataScanner.ContainsMarker(SensitiveDataScanner.Marker(definition.Kind)), definition.Id);
            Assert.Equal(definition.Kind, Assert.Single(RedactionSummary.Parse(definition.Kind)).Kind);
        }
    }

    [Fact]
    public void EveryRuleCanBeSkippedByItsKeywords()
    {
        Assert.All(ProviderRules.All, definition =>
        {
            Assert.NotEmpty(definition.Keywords);
            Assert.All(definition.Keywords, keyword => Assert.True(keyword.Length > 0 && keyword.All(c => c < 128), definition.Id));
        });
    }

    [Theory]
    [InlineData("glpat-", RedactionSamples.Base62, 20, "gitlab-pat")]
    [InlineData("sk_live_", RedactionSamples.Base62, 24, "stripe-access-token")]
    [InlineData("npm_", LowerAlnum, 36, "npm-access-token")]
    [InlineData("dckr_pat_", RedactionSamples.Base62, 27, "dockerhub-personal-access-token")]
    [InlineData("dop_v1_", RedactionSamples.Hex, 64, "digitalocean-pat")]
    [InlineData("hf_", RedactionSamples.Lower, 34, "huggingface-access-token")]
    public void AProviderFormatIsHiddenUnderItsOwnKind(string prefix, string alphabet, int length, string kind)
    {
        var value = prefix + RedactionSamples.From(alphabet, length, prefix.Length * 31 + length);

        var result = RedactionSamples.Redact("use " + value + " now");

        Assert.Equal("use " + SensitiveDataScanner.Marker(kind) + " now", result.Text);
    }

    [Fact]
    public void ALowEntropyValueIsNotTakenForAProviderKey()
    {
        var text = "use " + "dop_v1_" + new string('a', 64) + " now";

        Assert.Equal(text, RedactionSamples.Redact(text).Text);
    }

    [Fact]
    public void OnlyTheSecretGroupIsHiddenAndTheNameStays()
    {
        var value = RedactionSamples.Mixed(32, 21);

        var result = RedactionSamples.Redact("cloudflare_api_key = " + value + "\n");

        Assert.StartsWith("cloudflare_api_key = [redacted:", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(value, result.Text, StringComparison.Ordinal);
        Assert.EndsWith("]\n", result.Text, StringComparison.Ordinal);
    }

    // Build logs, git output, JSON and code: the kind of text tools return, with many of the rules' keywords in it.
    private static string OrdinaryOutput()
    {
        var builder = new StringBuilder();
        for (var i = 0; i < 300; i++)
        {
            builder.Append("  Restored /src/App/App.csproj (in 120 ms). key=").Append(i).Append('\n');
            builder.Append("commit ").Append(RedactionSamples.From(RedactionSamples.Hex, 40, i)).Append(" Author: dev <dev@example.com>\n");
            builder.Append("{\"token_type\": \"bearer\", \"expires_in\": 3600, \"api\": \"v2\", \"secret\": null, \"access\": [\"read\"]}\n");
            builder.Append("var password = options.Password; // auth via curl -H 'X' https://api.example.com/v1/items?id=").Append(i).Append('\n');
            builder.Append(new string('a', 120)).Append(" ").Append(new string('=', 40)).Append('\n');
        }

        return builder.ToString();
    }
}
