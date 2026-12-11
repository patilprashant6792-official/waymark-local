using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Events;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Reading;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>code_read of a blocked settings file shows its keys only; every other refusal stands.</summary>
public sealed class CodeReadKeysViewTests : IDisposable
{
    private const string Secret = "Sup3rS3cretValue";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempWorkspace _temp = new();
    private readonly AccessRuleCache _cache;
    private readonly CodeReadService _reader;

    public CodeReadKeysViewTests()
    {
        _cache = new AccessRuleCache(new InMemoryAccessRuleStore(), new EventBus(NullLogger<EventBus>.Instance));
        var guard = new PathGuard(new InMemoryWorkspaceStore(_temp.Workspace), new FileAccessPolicy(), _cache);
        _reader = new CodeReadService(
            guard,
            new LanguageIndexers([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()))]),
            new CodeReadOptions(10, 5, 1_000_000, 100),
            Waymark.Modules.Code.Skeleton.SkeletonOptions.FromConfiguration(new TestConfiguration()),
            new ToolPipelineOptions(TimeSpan.FromSeconds(30), 100_000));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task ABlockedApplicationYmlShowsKeys()
    {
        Write("src/main/resources/application.yml", $"spring:\n  datasource:\n    password: {Secret}\n");

        var result = await Read("src/main/resources/application.yml");

        Assert.Contains("values are hidden", result, StringComparison.Ordinal);
        Assert.Contains("password: <text>", result, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEnvFileShowsNamesAndIgnoresTheRange()
    {
        Write(".env", $"API_KEY={Secret}\n");

        var result = await _reader.ReadAsync(_temp.Workspace.Name, ".env", 1, 1, null, false, _ct);

        Assert.Contains("API_KEY=<text>", result, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsXmlStaysRefused()
    {
        Write("settings.xml", $"<settings><password>{Secret}</password></settings>");

        await Assert.ThrowsAsync<FileAccessDeniedException>(() => Read("settings.xml"));
    }

    [Fact]
    public async Task ASettingsFileInABlockedFolderStaysRefused()
    {
        Write("logs/application.yml", $"a: {Secret}\n");

        var ex = await Assert.ThrowsAsync<FileAccessDeniedException>(() => Read("logs/application.yml"));

        Assert.Contains("restricted folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASettingsFileWithASensitiveWordInItsPathStaysRefused()
    {
        Write("secrets/appsettings.json", $"{{\"a\":\"{Secret}\"}}");

        await Assert.ThrowsAsync<FileAccessDeniedException>(() => Read("secrets/appsettings.json"));
    }

    [Fact]
    public async Task AMissingSettingsFileSaysSo()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Read("appsettings.json"));

        Assert.Contains("File not found", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOtherToolsStillRefuseByTheNormalResolve()
    {
        Write("appsettings.json", "{}");
        var guard = new PathGuard(new InMemoryWorkspaceStore(_temp.Workspace), new FileAccessPolicy(), _cache);

        Assert.Throws<FileAccessDeniedException>(() => guard.Resolve(_temp.Workspace, "appsettings.json"));
        Assert.Equal("appsettings.json", guard.ResolveKeysView(_temp.Workspace, "appsettings.json").RelativePath);
    }

    private Task<string> Read(string path) => _reader.ReadAsync(_temp.Workspace.Name, path, null, null, null, false, _ct);

    private void Write(string path, string text) => _temp.Write(path, Encoding.UTF8.GetBytes(text));
}
