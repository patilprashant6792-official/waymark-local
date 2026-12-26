using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Connectors;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Tests.Connectors;

/// <summary>
/// Installing and running an app with this computer's own Node.js. npm is a stand-in, so nothing is downloaded, and the app is a small MCP server.
/// </summary>
public sealed class LocalAppsTests : IDisposable
{
    private const string Lock = """
        {"lockfileVersion":3,"packages":{"":{},"node_modules/@acme/browser":{"version":"1.2.3","resolved":"https://registry.npmjs.org/@acme/browser/-/browser-1.2.3.tgz","integrity":"sha512-abc"}}}
        """;

    private const string Npm = """
        const fs = require('fs'), path = require('path');
        const here = name => path.join(__dirname, name);
        const setting = name => process.argv.find(arg => arg.startsWith('--' + name + '='))?.split('=')[1];
        if (setting('userconfig') === setting('globalconfig')) { console.error('double-loading config'); process.exit(1); }
        fs.appendFileSync(here('calls.txt'), JSON.stringify({ args: process.argv.slice(2), env: Object.keys(process.env) }) + '\n');
        if (fs.existsSync(here('fail.txt'))) { console.error(fs.readFileSync(here('fail.txt'), 'utf8')); process.exit(1); }
        if (fs.existsSync(here('hang.txt'))) { setInterval(() => {}, 1000); }
        else if (process.argv[2] === 'install') { fs.copyFileSync(here('lock.json'), 'package-lock.json'); }
        else { fs.mkdirSync('cache', { recursive: true }); fs.mkdirSync('node_modules/@acme/browser', { recursive: true }); fs.copyFileSync(here('server.js'), 'node_modules/@acme/browser/cli.js'); }
        """;

    private const string Server = """
        const rl = require('readline').createInterface({ input: process.stdin });
        const say = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\n');
        if (process.argv.includes('--broken')) { console.error('Error: It needs a browser.\n    at start (cli.js:1)\n\nNode.js v20.9.0'); process.exit(3); }
        if (process.argv.includes('--silent')) { process.stdin.resume(); setInterval(() => {}, 1000); return; }
        rl.on('close', () => process.exit(0));
        rl.on('line', line => {
          const m = JSON.parse(line);
          if (m.method === 'initialize') say(m.id, { protocolVersion: m.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'acme', version: '1' } });
          if (m.method === 'tools/list') say(m.id, { tools: [{ name: 'look', description: 'Looks.', inputSchema: { type: 'object' }, annotations: { readOnlyHint: true } }] });
          if (m.method === 'tools/call') say(m.id, { content: [{ type: 'text', text: JSON.stringify({ args: process.argv.slice(2), cwd: process.cwd(), env: process.env }) }] });
        });
        """;

    // With a space, as the home folder of many people on Windows has.
    private readonly string _root = Directory.CreateTempSubdirectory("waymark apps-").FullName;
    private readonly ExecutableLocator _executables = new();
    private readonly ConnectorManifest _manifest;

    public LocalAppsTests()
    {
        File.WriteAllText(Tool("npm.js"), Npm);
        File.WriteAllText(Tool("server.js"), Server);
        File.WriteAllText(Tool("lock.json"), Lock);
        _manifest = With(ConnectorSamples.Installed().Local! with { Digest = LocalAppRules.DigestOf(Lock)! });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Home => Path.Combine(_root, "apps", "browser");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Windows may still hold a file of a program that just ended; the temp folder is cleaned by the system.
        }
    }

    [Fact]
    public async Task ItIsInstalledStartedUsedAndEnded()
    {
        var config = JsonSerializer.SerializeToElement(new { launch = new { args = new[] { "{blockWaymark}" } }, output = "{files}" });
        var manifest = With(_manifest.Local! with { Args = ["--config", "{config}", "--block={blockWaymark}"], Env = new Dictionary<string, string> { ["ACME_QUIET"] = "1" }, Config = config });
        var apps = Apps();
        await apps.InstallAsync(manifest, Ct);
        var program = await apps.LaunchAsync("browser", manifest.Address, false, Ct);

        await using var session = await Gateway().OpenAsync(Target(manifest, program), Ct);
        var tool = Assert.Single(await session.ListToolsAsync(Ct));
        var told = JsonDocument.Parse((await session.CallAsync("look", null, Ct)).Text).RootElement;

        Assert.Equal(("look", true), (tool.Name, tool.ReadOnly));
        var args = told.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()!).ToList();
        Assert.Equal("--block=--host-resolver-rules=MAP *:5080 ~NOTFOUND,MAP *:5081 ~NOTFOUND", args[2]);
        var written = JsonDocument.Parse(await File.ReadAllTextAsync(args[1], Ct)).RootElement;
        Assert.Equal(LocalAppRules.BlockArgument([5080, 5081]), written.GetProperty("launch").GetProperty("args")[0].GetString());
        Assert.Equal(Path.Combine(Home, "files"), written.GetProperty("output").GetString());
        Assert.EndsWith("files", told.GetProperty("cwd").GetString(), StringComparison.Ordinal);
        Assert.Equal("1", told.GetProperty("env").GetProperty("ACME_QUIET").GetString());
        Assert.Equal(["1.2.3-" + manifest.Local!.Digest[..8], "files"], Directory.GetDirectories(Home).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheWindowIsChosenAtEachStartOfTheSameInstall()
    {
        var config = JsonSerializer.SerializeToElement(new { launch = new { headless = true, args = new[] { "{blockWaymark}" } } });
        var manifest = With(_manifest.Local! with { Args = ["--headless", "--config", "{config}"], Config = config });
        var apps = Apps();
        await apps.InstallAsync(manifest, Ct);

        foreach (var window in new[] { false, true, false })
        {
            var program = await apps.LaunchAsync("browser", manifest.Address, window, Ct);
            var launch = JsonDocument.Parse(await File.ReadAllTextAsync(program.Arguments[^1], Ct)).RootElement.GetProperty("launch");

            Assert.Equal(!window, program.Arguments.Contains("--headless"));
            Assert.Equal(!window, launch.GetProperty("headless").GetBoolean());
            Assert.Equal(LocalAppRules.BlockArgument([5080, 5081]), launch.GetProperty("args")[0].GetString());
        }
    }
    [Fact]
    public async Task NeitherNpmNorTheAppSeesWaymarksEnvironment()
    {
        const string name = "WAYMARK_TEST_ONLY_VALUE";
        Environment.SetEnvironmentVariable(name, "x");
        try
        {
            var apps = Apps();
            await apps.InstallAsync(_manifest, Ct);
            await using var session = await Gateway().OpenAsync(Target(_manifest, await apps.LaunchAsync("browser", _manifest.Address, false, Ct)), Ct);

            Assert.DoesNotContain(name, (await session.CallAsync("look", null, Ct)).Text, StringComparison.Ordinal);
            Assert.DoesNotContain(name, await File.ReadAllTextAsync(Tool("calls.txt"), Ct), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task NpmRunsNoScriptsAndReadsNoSettingsOfTheOwner()
    {
        await Apps().InstallAsync(_manifest, Ct);

        var calls = (await File.ReadAllLinesAsync(Tool("calls.txt"), Ct)).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()!).ToList()).ToList();
        Assert.Equal(["install", "ci"], calls.Select(call => call[0]));
        Assert.Contains("--package-lock-only", calls[0]);
        Assert.Contains("--before=2026-12-25T00:00:00Z", calls[0]);
        Assert.All(calls, call =>
        {
            Assert.Contains("--ignore-scripts", call);
            Assert.Contains("--registry=https://registry.npmjs.org/", call);
            Assert.Contains(call, arg => arg.StartsWith("--userconfig=" + Home, StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task OtherPackagesThanTheTestedOnesAreNotDownloaded()
    {
        await File.WriteAllTextAsync(Tool("lock.json"), Lock.Replace("sha512-abc", "sha512-other", StringComparison.Ordinal), Ct);

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Apps().InstallAsync(_manifest, Ct));

        Assert.Contains("other packages than the ones tested", error.Message, StringComparison.Ordinal);
        Assert.Single(await File.ReadAllLinesAsync(Tool("calls.txt"), Ct));
        Assert.Empty(Directory.GetDirectories(Home));
    }

    [Theory]
    [InlineData("npm error code ENOTFOUND", "internet connection")]
    [InlineData("npm error code EINTEGRITY", "checksum")]
    [InlineData("npm error code ENOSPC", "disk is full")]
    [InlineData("npm error something\nelse", "npm error something else")]
    public async Task AFailedInstallSaysWhyAndKeepsWhatWasThere(string npm, string expected)
    {
        var apps = Apps();
        await apps.InstallAsync(_manifest, Ct);
        await File.WriteAllTextAsync(Tool("fail.txt"), npm, Ct);

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => apps.InstallAsync(_manifest, Ct));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.Single(Directory.GetDirectories(Home));
        Assert.NotNull(await apps.LaunchAsync("browser", _manifest.Address, false, Ct));
    }

    [Fact]
    public async Task CancellingStopsNpmAndLeavesNothing()
    {
        await File.WriteAllTextAsync(Tool("hang.txt"), string.Empty, Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var install = Apps().InstallAsync(_manifest, cancel.Token);
        await ConnectorHarness.UntilAsync(() => File.Exists(Tool("calls.txt")), Ct);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install);
        Assert.Empty(Directory.GetDirectories(Home));
    }

    [Fact]
    public async Task WithoutANodeThatFitsWaymarkFetchesOneForItself()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in for Node.js is a shell script.");
        using var site = new FakeRegistry($"#!/bin/sh\nexec \"{Node()}\" \"$@\"\n", Npm.Replace("__dirname", JsonSerializer.Serialize(_root), StringComparison.Ordinal));
        var apps = Apps(() => null, site);

        await apps.InstallAsync(_manifest, Ct);
        await apps.InstallAsync(_manifest, Ct);
        var program = await apps.LaunchAsync("browser", _manifest.Address, false, Ct);
        await using (var session = await Gateway().OpenAsync(Target(_manifest, program), Ct))
        {
            Assert.Single(await session.ListToolsAsync(Ct));
        }

        Assert.StartsWith(Path.Combine(_root, "apps", LocalApps.NodeFolder), program.File, StringComparison.Ordinal);
        Assert.Equal(["node.tgz", "npm.tgz"], site.Asked);

        // The last app takes Waymark's own Node.js with it.
        apps.Keep("browser", null);
        Assert.False(Directory.Exists(Path.Combine(_root, "apps", LocalApps.NodeFolder)));
    }

    [Fact]
    public async Task ANodeWithAnotherChecksumIsNotUsed()
    {
        using var site = new FakeRegistry("node", "npm") { Tampered = true };

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Apps(() => null, site).InstallAsync(_manifest, Ct));

        Assert.Contains("did not match its checksum", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "apps", LocalApps.NodeFolder)));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task ANodeThatCannotBeFetchedIsSaidWithWhatToDo()
    {
        using var offline = new FakeRegistry("node", "npm") { Offline = true };
        using var none = new FakeRegistry("node", "npm") { NoBuild = true };

        Assert.Contains("internet connection", (await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Apps(() => null, offline).InstallAsync(_manifest, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("nodejs.org", (await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Apps(() => null, none).InstallAsync(_manifest, Ct))).Message, StringComparison.Ordinal);
        // One Waymark could fetch, but too old for the app.
        Assert.Contains("needs Node.js 999.0.0", (await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Apps().InstallAsync(With(_manifest.Local! with { Node = ["999.0.0"] }), Ct))).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task StartingNeverDownloads()
    {
        await Apps().InstallAsync(_manifest, Ct);
        using var site = new FakeRegistry("node", "npm");

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Apps(() => null, site).LaunchAsync("browser", _manifest.Address, false, Ct));

        Assert.Contains("install the app again", error.Message, StringComparison.Ordinal);
        Assert.Empty(site.Asked);
    }

    /// <summary>What Waymark fetches must run every app it ships, or an owner without Node.js could not install it.</summary>
    [Fact]
    public void WaymarksOwnNodeFitsEveryShippedApp()
    {
        Assert.NotNull(NodeRelease.Shipped.Node);
        Assert.All(ShippedConnectors.Load().Manifests.Where(manifest => manifest.Local is not null), manifest => Assert.True(LocalAppRules.NodeFits(manifest.Local!.Node, Version.Parse(NodeRelease.Shipped.Version)), manifest.Id));
    }

    [Fact]
    public async Task AProgramThatIsGoneIsSaidWithWhatToDo()
    {
        var apps = Apps();
        await Assert.ThrowsAsync<ConnectorUnavailableException>(() => apps.LaunchAsync("browser", _manifest.Address, false, Ct));
        await apps.InstallAsync(_manifest, Ct);
        File.Delete(Path.Combine(Home, LocalAppRules.FolderOf(_manifest.Address)!, "node_modules", "@acme", "browser", "cli.js"));

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => apps.LaunchAsync("browser", _manifest.Address, false, Ct));

        Assert.Contains("install it again", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProgramThatDoesNotStartSaysItsOwnReason()
    {
        var manifest = With(_manifest.Local! with { Args = ["--broken"] });
        var apps = Apps();
        await apps.InstallAsync(manifest, Ct);

        var program = await apps.LaunchAsync("browser", manifest.Address, false, Ct);
        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Gateway().OpenAsync(Target(manifest, program), Ct));

        Assert.Contains("It needs a browser.", error.Message, StringComparison.Ordinal);
    }

    /// <summary>On Windows a shell between Waymark and the app would change these, or not find the program at all.</summary>
    [Fact]
    public async Task TheAppGetsItsArgumentsUnchanged()
    {
        string[] sent = ["--a=one two", "--b=%PATH% & more", "--c=x&y^z|w", "--d=say \"hi\"", "--e=C:\\with space\\"];
        var manifest = With(_manifest.Local! with { Args = sent });
        var apps = Apps();
        await apps.InstallAsync(manifest, Ct);

        await using var session = await Gateway().OpenAsync(Target(manifest, await apps.LaunchAsync("browser", manifest.Address, false, Ct)), Ct);
        var told = JsonDocument.Parse((await session.CallAsync("look", null, Ct)).Text).RootElement;

        Assert.Equal(sent, told.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()!));
    }

    [Fact]
    public async Task AProgramThatNeverAnswersIsGivenUp()
    {
        var manifest = With(_manifest.Local! with { Args = ["--silent"] });
        var apps = Apps();
        await apps.InstallAsync(manifest, Ct);
        var program = await apps.LaunchAsync("browser", manifest.Address, false, Ct);

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Gateway(TimeSpan.FromSeconds(1)).OpenAsync(Target(manifest, program), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Contains("did not answer in time", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProgramThatCannotBeStartedSaysSo()
    {
        var program = new ConnectorProgram(Tool("no-such-program"), [], _root, new Dictionary<string, string>());

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => Gateway().OpenAsync(Target(_manifest, program), Ct));

        Assert.StartsWith("Its program did not start", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOlderVersionStaysUntilTheNewOneIsKept()
    {
        var apps = Apps();
        await apps.InstallAsync(_manifest, Ct);
        var old = With(_manifest.Local! with { Version = "1.0.0" });
        await apps.InstallAsync(old, Ct);
        await apps.LaunchAsync("browser", old.Address, false, Ct);
        await File.WriteAllTextAsync(Path.Combine(Home, "files", "saved.txt"), "x", Ct);
        Assert.Equal(3, Directory.GetDirectories(Home).Length);

        apps.Keep("browser", _manifest.Address);
        Assert.Equal([LocalAppRules.FolderOf(_manifest.Address), "files"], Directory.GetDirectories(Home).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(Home, "files", "saved.txt")));

        apps.Keep("browser", null);
        Assert.False(Directory.Exists(Home));
        apps.Keep("browser", null);
    }

    private string Tool(string name) => Path.Combine(_root, name);

    private string? Node()
    {
        var found = _executables.Find("node");
        Assert.SkipWhen(found is null, "Node.js is not installed on this machine; this check did not run.");
        return found;
    }

    private LocalApps Apps(Func<string?>? node = null, FakeRegistry? site = null)
    {
        var root = Path.Combine(_root, "apps");
        var runtime = new NodeRuntime(Path.Combine(root, LocalApps.NodeFolder), node ?? Node, _ => Tool("npm.js"), NullLogger<NodeRuntime>.Instance, site?.Release, site is null ? null : () => site.Handler());
        return new LocalApps(root, [5080, 5081], runtime, NullLogger<LocalApps>.Instance);
    }

    private static ConnectorManifest With(LocalApp app) => ConnectorSamples.Installed() with { Local = app, Address = LocalAppRules.AddressOf(app) };

    private static McpConnectorGateway Gateway(TimeSpan? openTimeout = null) => new("1.0", NullLoggerFactory.Instance, openTimeout: openTimeout);

    private static ConnectorTarget Target(ConnectorManifest manifest, ConnectorProgram program) => new(
        new Uri(manifest.Address), ConnectorSignIn.None, new Dictionary<string, string>(), [], new Dictionary<string, string>(), new Uri("http://localhost/x"), new NoSecrets(), Program: program);

    private sealed class NoSecrets : IConnectorSecrets
    {
        public Task<string?> ReadAsync(string kind, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task WriteAsync(string kind, string value, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>The two downloads Waymark's own Node.js is made of.</summary>
    private sealed class FakeRegistry(string node, string npm) : IDisposable
    {
        private readonly byte[] _node = Pack("package/bin/" + (OperatingSystem.IsWindows() ? "node.exe" : "node"), node);
        private readonly byte[] _npm = Pack("package/bin/npm-cli.js", npm);

        public bool Tampered { get; init; }

        public bool Offline { get; init; }

        public bool NoBuild { get; init; }

        public List<string> Asked { get; } = [];

        public NodeRelease Release => new("24.0.0", NoBuild ? null : new NodeFile("node.tgz", Tampered ? "other" : Sum(_node)), new NodeFile("npm.tgz", Sum(_npm)));

        public HttpMessageHandler Handler() => new Answers(this);

        public void Dispose() => Asked.Clear();

        private static string Sum(byte[] file) => Convert.ToBase64String(SHA512.HashData(file));

        private static byte[] Pack(string name, string text)
        {
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionMode.Compress))
            using (var tar = new TarWriter(gzip))
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            }

            return packed.ToArray();
        }

        private sealed class Answers(FakeRegistry site) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.StartsWith(LocalAppRules.Registry, request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
                var file = request.RequestUri.Segments[^1];
                site.Asked.Add(file);
                return site.Offline ? throw new HttpRequestException("no network") : Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(file == "node.tgz" ? site._node : site._npm) });
            }
        }
    }
}
