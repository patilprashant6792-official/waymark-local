using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Waymark.Core.Audit;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Data.Stores;
using Waymark.Host.Mcp;
using Waymark.Host.Vault;
using Waymark.Tests.Support;

namespace Waymark.Tests.Mcp;

public sealed class ToolResultGuardTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    // Secret-shaped values are built at run time, so no token-like literal sits in the repository.
    private static string GitHubToken(char fill = 'A') => "ghp_" + new string(fill, 36);

    private static CallToolResult ResultOf(params string[] texts) =>
        new() { Content = [.. texts.Select(text => (ContentBlock)new TextContentBlock { Text = text })] };

    private static string TextOf(CallToolResult result, int index) => ((TextContentBlock)result.Content[index]).Text;

    private sealed class Harness(
        TestDatabase db,
        VaultService vault,
        FakeAuditStore audit,
        CapturingLogger<ToolResultGuard> log,
        ToolResultGuard guard) : IAsyncDisposable
    {
        public VaultService Vault => vault;

        public FakeAuditStore Audit => audit;

        public CapturingLogger<ToolResultGuard> Log => log;

        public ToolResultGuard Guard => guard;

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    private async Task<Harness> CreateAsync(SafetyOptions? options = null, bool brokenVault = false)
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var audit = new FakeAuditStore();
        var clock = new StepClock(Start);
        IVaultStoreFactory factory = brokenVault ? new BrokenFactory() : new RealFactory(db);
        var vault = new VaultService(
            factory.Create(),
            new EphemeralDataProtectionProvider(),
            new FakeAuditStore(),
            clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<VaultService>.Instance);
        var log = new CapturingLogger<ToolResultGuard>();
        var guard = new ToolResultGuard(vault, options ?? new SafetyOptions(true, false, SafetyOptions.DefaultFooterText), log);
        return new Harness(db, vault, audit, log, guard);
    }

    private interface IVaultStoreFactory
    {
        Waymark.Core.Vault.IVaultStore Create();
    }

    private sealed class RealFactory(TestDatabase db) : IVaultStoreFactory
    {
        public Waymark.Core.Vault.IVaultStore Create() => new VaultStore(db.Connections, db.Writes);
    }

    private sealed class BrokenFactory : IVaultStoreFactory
    {
        public Waymark.Core.Vault.IVaultStore Create() => new BrokenVaultStore();
    }

    [Fact]
    public async Task ASecretInAResultIsReplacedByItsMarkerAndReported()
    {
        await using var h = await CreateAsync();
        var token = GitHubToken();
        var result = ResultOf("token is " + token + " ok");

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Equal("token is " + SensitiveDataScanner.Marker("github-token") + " ok", TextOf(result, 0));
        var finding = Assert.Single(findings);
        Assert.Equal("github-token", finding.Kind);
        Assert.Equal(1, finding.Count);
    }

    [Fact]
    public async Task ACleanResultIsLeftAlone()
    {
        await using var h = await CreateAsync();
        var result = ResultOf("var x = 1;", "second block");

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Empty(findings);
        Assert.Equal("var x = 1;", TextOf(result, 0));
        Assert.Equal("second block", TextOf(result, 1));
    }

    [Fact]
    public async Task EveryTextBlockIsCheckedAndTheCountsAreMerged()
    {
        await using var h = await CreateAsync();
        var result = ResultOf(GitHubToken('A'), "plain", GitHubToken('B'));

        var findings = await h.Guard.RedactAsync(result, _ct);

        var finding = Assert.Single(findings);
        Assert.Equal("github-token", finding.Kind);
        Assert.Equal(2, finding.Count);
        Assert.Equal(SensitiveDataScanner.Marker("github-token"), TextOf(result, 0));
        Assert.Equal("plain", TextOf(result, 1));
        Assert.Equal(SensitiveDataScanner.Marker("github-token"), TextOf(result, 2));
    }

    [Fact]
    public async Task EmptyTextBlocksAreSkipped()
    {
        await using var h = await CreateAsync();
        var result = ResultOf(string.Empty);

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Empty(findings);
        Assert.Equal(string.Empty, TextOf(result, 0));
    }

    [Fact]
    public async Task WithRedactionSwitchedOffNothingIsChanged()
    {
        await using var h = await CreateAsync(new SafetyOptions(false, false, SafetyOptions.DefaultFooterText));
        var token = GitHubToken();
        var result = ResultOf(token);

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Empty(findings);
        Assert.Equal(token, TextOf(result, 0));
    }

    [Fact]
    public async Task ASavedVaultValueIsReplacedByItsName()
    {
        await using var h = await CreateAsync();
        await h.Vault.SaveAsync("DB_PASS", "correct-horse-battery", _ct);
        var result = ResultOf("connecting with correct-horse-battery now");

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.DoesNotContain("correct-horse-battery", TextOf(result, 0), StringComparison.Ordinal);
        Assert.Contains("DB_PASS", TextOf(result, 0), StringComparison.Ordinal);
        Assert.Contains(findings, f => f.Kind == "vault-secret" && f.Count == 1);
    }

    [Fact]
    public async Task ABrokenVaultDoesNotStopThePatternCheck()
    {
        await using var h = await CreateAsync(brokenVault: true);
        var result = ResultOf("token " + GitHubToken());

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Equal("token " + SensitiveDataScanner.Marker("github-token"), TextOf(result, 0));
        Assert.Contains(findings, f => f.Kind == "github-token");
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ANullResultIsRefused()
    {
        await using var h = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(() => h.Guard.RedactAsync(null!, _ct));
    }

    [Fact]
    public async Task CleanTextHidesSecretsWithoutWritingAnything()
    {
        await using var h = await CreateAsync();

        var cleaned = await h.Guard.CleanTextAsync("use " + GitHubToken(), _ct);

        Assert.Equal("use " + SensitiveDataScanner.Marker("github-token"), cleaned);
        Assert.Empty(h.Audit.Entries);
    }

    [Fact]
    public async Task CleanTextReturnsEmptyTextAndAnUnchangedTextWhenRedactionIsOff()
    {
        await using var off = await CreateAsync(new SafetyOptions(false, false, SafetyOptions.DefaultFooterText));
        var token = GitHubToken();

        Assert.Equal(token, await off.Guard.CleanTextAsync(token, _ct));
        Assert.Equal(string.Empty, await off.Guard.CleanTextAsync(string.Empty, _ct));
    }

    [Fact]
    public async Task CleanTextOfNullIsRefused()
    {
        await using var h = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(() => h.Guard.CleanTextAsync(null!, _ct));
    }

    [Fact]
    public async Task NothingHiddenAndNoFooterAddsNothing()
    {
        await using var h = await CreateAsync();
        var result = ResultOf("hello");

        var bytes = h.Guard.AppendNotice(result, []);

        Assert.Equal(0, bytes);
        Assert.Single(result.Content);
    }

    [Fact]
    public async Task WhenSomethingWasHiddenTheNoticeNamesWhatAndTellsClaudeToStop()
    {
        await using var h = await CreateAsync();
        var result = ResultOf("hello");

        var bytes = h.Guard.AppendNotice(result, [new RedactionFinding("github-token", 2)]);

        Assert.Equal(2, result.Content.Count);
        var notice = TextOf(result, 1);
        Assert.StartsWith("Waymark hid github-token x2 in this output", notice, StringComparison.Ordinal);
        Assert.Contains("rotate", notice, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetByteCount(notice), bytes);
    }

    [Theory]
    [InlineData("github-token", false)]
    [InlineData("vault-secret", true)]
    public async Task OnlyASecretOfThisComputerIsAWorryInWhatAnAppReturned(string kind, bool worry)
    {
        await using var h = await CreateAsync();
        var result = ResultOf("a page");

        h.Guard.AppendNotice(result, [new RedactionFinding("jwt", 3), new RedactionFinding(kind, 1)], fromApp: true);

        var notice = TextOf(result, 1);
        Assert.StartsWith("Waymark hid jwt x3, " + kind, notice, StringComparison.Ordinal);
        Assert.Equal(worry, notice.Contains("tell the user to rotate", StringComparison.Ordinal));
        Assert.Equal(!worry, notice.Contains("no reason to change credentials", StringComparison.Ordinal));
    }
    [Fact]
    public async Task AnIncompleteScanIsReportedSeparately()
    {
        await using var h = await CreateAsync();
        var result = ResultOf("hello");

        var bytes = h.Guard.AppendNotice(result, [new RedactionFinding(SensitiveDataScanner.IncompleteKind, 1)]);

        var notice = TextOf(result, 1);
        Assert.Contains("could not finish checking", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("Waymark hid", notice, StringComparison.Ordinal);
        Assert.True(bytes > 0);
    }

    [Fact]
    public async Task TheOptionalFooterIsAppendedAfterTheNotice()
    {
        await using var h = await CreateAsync(new SafetyOptions(true, true, "Footer line."));
        var result = ResultOf("hello");

        h.Guard.AppendNotice(result, [new RedactionFinding("github-token", 1)]);

        var notice = TextOf(result, 1);
        Assert.Contains("Waymark hid github-token", notice, StringComparison.Ordinal);
        Assert.EndsWith("Footer line.", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFooterAloneIsAddedEvenWhenNothingWasHidden()
    {
        await using var h = await CreateAsync(new SafetyOptions(true, true, "Footer line."));
        var result = ResultOf("hello");

        var bytes = h.Guard.AppendNotice(result, []);

        Assert.Equal("Footer line.", TextOf(result, 1));
        Assert.Equal(Encoding.UTF8.GetByteCount("Footer line."), bytes);
    }

    [Fact]
    public async Task AppendNoticeRefusesNulls()
    {
        await using var h = await CreateAsync();

        Assert.Throws<ArgumentNullException>(() => h.Guard.AppendNotice(null!, []));
        Assert.Throws<ArgumentNullException>(() => h.Guard.AppendNotice(ResultOf("x"), null!));
    }

    [Fact]
    public async Task NoFindingsMeansNothingToKeepAndNoLogLine()
    {
        await using var h = await CreateAsync();

        var hidden = h.Guard.Record([], "code_read");

        Assert.Null(hidden);
        Assert.Empty(h.Log.Entries);
    }

    [Fact]
    public async Task FindingsAreKeptForTheCallRowAsKindsAndCountsOnlyAndNoLedgerRowIsWritten()
    {
        await using var h = await CreateAsync();

        var hidden = h.Guard.Record([new RedactionFinding("github-token", 2), new RedactionFinding("jwt", 1)], "code_read");

        Assert.NotNull(hidden);
        Assert.Equal(3, hidden.Count);
        Assert.Equal("github-token x2, jwt", hidden.Kinds);
        Assert.Empty(h.Audit.Entries);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("code_read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnfinishedCheckAloneIsLoggedButNotCountedAsHidden()
    {
        await using var h = await CreateAsync();

        var hidden = h.Guard.Record([new RedactionFinding(SensitiveDataScanner.IncompleteKind, 1)], "code_read");

        Assert.Null(hidden);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task AnUnfinishedCheckIsLeftOutOfTheKeptKinds()
    {
        await using var h = await CreateAsync();

        var hidden = h.Guard.Record([new RedactionFinding("jwt", 1), new RedactionFinding(SensitiveDataScanner.IncompleteKind, 1)], "code_read");

        Assert.NotNull(hidden);
        Assert.Equal(1, hidden.Count);
        Assert.Equal("jwt", hidden.Kinds);
    }

    [Fact]
    public async Task RecordRefusesNullFindings()
    {
        await using var h = await CreateAsync();

        Assert.Throws<ArgumentNullException>(() => h.Guard.Record(null!, "t"));
    }

    [Fact]
    public async Task TheTextOfAnEmbeddedResourceIsCheckedToo()
    {
        await using var h = await CreateAsync();
        var resource = new TextResourceContents { Uri = "file:///notes.txt", Text = "key " + GitHubToken() };
        var result = new CallToolResult { Content = [new EmbeddedResourceBlock { Resource = resource }] };

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Equal("key " + SensitiveDataScanner.Marker("github-token"), resource.Text);
        Assert.Contains(findings, f => f.Kind == "github-token");
    }

    [Fact]
    public async Task ImagesAndBinaryResourcesHoldNoTextAndAreLeftAlone()
    {
        await using var h = await CreateAsync();
        var result = new CallToolResult
        {
            Content =
            [
                new ImageContentBlock { MimeType = "image/png", Data = new byte[] { 1, 2, 3 } },
                new EmbeddedResourceBlock { Resource = new BlobResourceContents { Uri = "file:///a.bin", Blob = new byte[] { 4, 5, 6 } } },
            ],
        };

        var findings = await h.Guard.RedactAsync(result, _ct);

        Assert.Empty(findings);
        Assert.Equal(2, result.Content.Count);
    }

    [Fact]
    public async Task ContentTheGuardCannotReadIsRefusedSoThePipelineWithholdsTheResult()
    {
        await using var h = await CreateAsync();
        var result = new CallToolResult { Content = [new ResourceLinkBlock { Uri = "file:///x", Name = GitHubToken() }] };

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Guard.RedactAsync(result, _ct));
    }

    [Fact]
    public async Task EveryStringOfTheStructuredContentIsChecked()
    {
        await using var h = await CreateAsync();
        var json = "{\"name\":\"build\",\"count\":3,\"items\":[\"plain\",\"use " + GitHubToken() + "\"],\"nested\":{\"value\":\"" + GitHubToken('B') + "\"}}";
        var result = new CallToolResult { Content = [], StructuredContent = System.Text.Json.JsonDocument.Parse(json).RootElement.Clone() };

        var findings = await h.Guard.RedactAsync(result, _ct);

        var text = result.StructuredContent!.Value.GetRawText();
        Assert.DoesNotContain(GitHubToken(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(GitHubToken('B'), text, StringComparison.Ordinal);
        Assert.Contains("\"build\"", text, StringComparison.Ordinal);
        Assert.Contains("\"plain\"", text, StringComparison.Ordinal);
        Assert.Equal(3, result.StructuredContent.Value.GetProperty("count").GetInt32());
        Assert.Equal(2, Assert.Single(findings, f => f.Kind == "github-token").Count);
    }

    [Fact]
    public async Task AnIncompleteScanNoticeSaysTheUncheckedPartWasWithheld()
    {
        await using var h = await CreateAsync();
        var result = ResultOf(SensitiveDataScanner.UncheckedText);

        h.Guard.AppendNotice(result, [new RedactionFinding(SensitiveDataScanner.IncompleteKind, 1)]);

        Assert.Contains("withheld", TextOf(result, 1), StringComparison.Ordinal);
    }
}
