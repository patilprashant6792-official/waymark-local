using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Settings;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentKeyStoreTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASavedKeyIsEncryptedAndReadBack()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var config = new ConfigStore(db.Connections, db.Writes, TimeProvider.System);
        var keys = new AgentKeyStore(config, new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance);

        await keys.SetAsync("anthropic", "  sk-ant-example-0123456789-WXYZ ", "owner", _ct);

        Assert.Equal("sk-ant-example-0123456789-WXYZ", await keys.GetAsync("anthropic", _ct));
        Assert.Equal(new AgentKeyInfo("anthropic", true, "WXYZ", false), await keys.GetInfoAsync("anthropic", _ct));
        var stored = (await config.GetAsync(SettingScope.Global, AgentKeyStore.SettingOf("anthropic"), _ct))!.ValueJson;
        Assert.DoesNotContain("sk-ant-example", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClearRemovesTheKey()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var keys = new AgentKeyStore(new ConfigStore(db.Connections, db.Writes, TimeProvider.System), new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance);
        await keys.SetAsync("anthropic", "sk-ant-example-key", "owner", _ct);

        await keys.ClearAsync("anthropic", "owner", _ct);

        Assert.Null(await keys.GetAsync("anthropic", _ct));
        Assert.Equal(new AgentKeyInfo("anthropic", false, null, false), await keys.GetInfoAsync("anthropic", _ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    public async Task AKeyMustBeOnePieceOfText(string key)
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var keys = new AgentKeyStore(new ConfigStore(db.Connections, db.Writes, TimeProvider.System), new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance);

        await Assert.ThrowsAsync<ArgumentException>(() => keys.SetAsync("anthropic", key, "owner", _ct));
    }

    [Fact]
    public async Task AKeyThatCanNoLongerBeDecryptedReadsAsUnreadable()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var config = new ConfigStore(db.Connections, db.Writes, TimeProvider.System);
        await new AgentKeyStore(config, new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance).SetAsync("anthropic", "sk-ant-example-key", "owner", _ct);

        // Another key ring, as after the keys were lost or the machine changed.
        var other = new AgentKeyStore(config, new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance);

        Assert.Null(await other.GetAsync("anthropic", _ct));
        Assert.Equal(new AgentKeyInfo("anthropic", false, null, true), await other.GetInfoAsync("anthropic", _ct));
    }

    [Fact]
    public async Task EachProviderHasItsOwnKey()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var keys = new AgentKeyStore(new ConfigStore(db.Connections, db.Writes, TimeProvider.System), new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance);

        await keys.SetAsync("anthropic", "first-key-value", "owner", _ct);

        Assert.Null(await keys.GetAsync("openai", _ct));
    }
}
