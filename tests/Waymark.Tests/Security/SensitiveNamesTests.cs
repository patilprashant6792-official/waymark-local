using Waymark.Core.Security;

namespace Waymark.Tests.Security;

public sealed class SensitiveNamesTests
{
    [Theory]
    [InlineData("DB_PASSWORD")]
    [InlineData("aws_secret_access_key")]
    [InlineData("//registry.npmjs.org/:_authToken")]
    [InlineData("client-key-data")]
    [InlineData("ConnectionStrings:Default")]
    [InlineData("AZURE_CLIENT_SECRET")]
    [InlineData("auth")]
    [InlineData("Key")]
    [InlineData("db_pwd")]
    [InlineData("GITHUB_PAT")]
    [InlineData("Credentials")]
    [InlineData("ApiKey")]
    public void NamesThatSayTheValueIsACredentialAreSensitive(string name) => Assert.True(SensitiveNames.IsSensitive(name), name);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("PORT")]
    [InlineData("NODE_ENV")]
    [InlineData("Logging:LogLevel:Default")]
    [InlineData("username")]
    [InlineData("region")]
    [InlineData("keyboard")]
    public void OrdinaryNamesAreNot(string? name) => Assert.False(SensitiveNames.IsSensitive(name), name);
}
