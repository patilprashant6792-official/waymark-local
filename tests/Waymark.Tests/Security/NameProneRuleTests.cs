using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>Type names in a parameter list stay readable; values after the same words are still hidden.</summary>
public sealed class NameProneRuleTests
{
    [Theory]
    [InlineData("AgentReadiness(IAgentProviders providers, AgentKeyStore keys, AgentProviderHealth health, TimeProvider? time = null)")]
    [InlineData("(IConnectorStore store, AuthCache auth, ConnectorAdminService connectors)")]
    public void TypeNamesAfterAWordLikeKeyStay(string code) => Assert.Equal(code, RedactionSamples.Redact(code).Text);

    [Theory]
    [InlineData("api_key: ")]
    [InlineData("auth = ")]
    [InlineData("credential: ")]
    public void AMachineMadeValueAfterTheSameWordsIsStillHidden(string prefix)
    {
        for (var seed = 1; seed <= 25; seed++)
        {
            var value = RedactionSamples.Mixed(24, seed);

            Assert.DoesNotContain(value, RedactionSamples.Redact(prefix + value + "\n").Text, StringComparison.Ordinal);
        }
    }
}
