using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.NuGetIndex;
using Waymark.Core.Platform;
using Waymark.Data.Stores;
using Waymark.Languages.Java;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Loading;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Code;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>packageId 'jdk': the java.* modules of a JDK's src.zip, from a fake JDK folder.</summary>
public sealed class JdkPackageIndexerTests : IAsyncDisposable
{
    private readonly TempDirectory _folder = new();
    private TestDatabase? _database;

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        _folder.Dispose();
    }

    [Fact]
    public async Task IndexesTheJavaModulesOnly()
    {
        var jdk = FakeJdk("jdk-21", 21, "21.0.2", withSources: true);
        var indexer = await IndexerAsync(jdk);

        var index = await indexer.EnsureIndexedAsync(Request(null), false, TestContext.Current.CancellationToken);
        var lang = await _database!.ScalarLongAsync(
            $"SELECT COUNT(*) FROM nuget_symbols WHERE package_row_id = {index.Id} AND namespace = 'java.lang'", TestContext.Current.CancellationToken);
        var compiler = await _database.ScalarLongAsync(
            $"SELECT COUNT(*) FROM nuget_symbols WHERE package_row_id = {index.Id} AND namespace LIKE 'com.sun.%'", TestContext.Current.CancellationToken);

        Assert.Equal(new NuGetPackageKey("jdk", "21.0.2", PackageEcosystems.MavenTarget), index.Key);
        Assert.Equal(JdkPackageIndexer.SchemaVersion, index.SchemaVersion);
        Assert.True(lang > 0);
        Assert.Equal(0, compiler);
    }

    [Fact]
    public async Task TheSecondCallReusesTheIndex()
    {
        var indexer = await IndexerAsync(FakeJdk("jdk-21", 21, "21.0.2", withSources: true));
        var first = await indexer.EnsureIndexedAsync(Request("21"), false, TestContext.Current.CancellationToken);

        var second = await indexer.EnsureIndexedAsync(Request("21"), false, TestContext.Current.CancellationToken);

        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task AJdkWithoutSourcesSaysSo()
    {
        var indexer = await IndexerAsync(FakeJdk("jdk-17", 17, "17.0.9", withSources: false));

        var ex = await Assert.ThrowsAsync<NuGetLoadException>(() => indexer.EnsureIndexedAsync(Request(null), false, TestContext.Current.CancellationToken));

        Assert.Contains("src.zip", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoJdkSaysSo()
    {
        var indexer = await IndexerAsync();

        var ex = await Assert.ThrowsAsync<NuGetLoadException>(() => indexer.EnsureIndexedAsync(Request(null), false, TestContext.Current.CancellationToken));

        Assert.Contains("No JDK was found", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChooseTakesTheMajorAskedForOrTheHighest()
    {
        JdkInfo[] found =
        [
            new("/a", 17, "17.0.9", null),
            new("/b", 21, "21.0.9", null),
            new("/c", 21, "21.0.10", null),
        ];

        Assert.Equal("/c", JdkPackageIndexer.Choose(found, null).Home);
        Assert.Equal("/a", JdkPackageIndexer.Choose(found, "17").Home);
        Assert.Equal("/a", JdkPackageIndexer.Choose(found, "17.0.1").Home);
        Assert.Contains("Installed: 21, 17", Assert.Throws<NuGetLoadException>(() => JdkPackageIndexer.Choose(found, "11")).Message, StringComparison.Ordinal);
        Assert.Throws<NuGetLoadException>(() => JdkPackageIndexer.Choose(found, "latest"));
    }

    [Theory]
    [InlineData("java.base/java/lang/String.java", true)]
    [InlineData("java.net.http/java/net/http/HttpClient.java", true)]
    [InlineData("java.base/module-info.java", true)]
    [InlineData("jdk.compiler/com/sun/source/tree/Tree.java", false)]
    [InlineData("java/lang/String.java", true)]
    [InlineData("javax/swing/JButton.java", false)]
    [InlineData("java.txt", false)]
    public void OnlyPlatformSourcesAreUnpacked(string entry, bool expected) =>
        Assert.Equal(expected, JdkPackageIndexer.IsPlatformSource(entry));

    [Theory]
    [InlineData("maven", "jdk", true)]
    [InlineData("maven", " JDK ", true)]
    [InlineData("maven", "org.x:jdk", false)]
    [InlineData("nuget", "jdk", false)]
    public void HandlesOnlyMavenJdk(string ecosystem, string id, bool expected) =>
        Assert.Equal(expected, JdkPackageIndexer.Handles(new PackageIndexRequest(id, Ecosystem: ecosystem)));

    private static PackageIndexRequest Request(string? version) =>
        new("jdk", version, PackageEcosystems.MavenTarget, false, null, PackageEcosystems.Maven);

    private JdkInfo FakeJdk(string name, int major, string version, bool withSources)
    {
        var home = _folder.PathOf(name);
        Directory.CreateDirectory(Path.Combine(home, "lib"));
        if (withSources)
        {
            File.WriteAllBytes(Path.Combine(home, "lib", "src.zip"), MavenTestSupport.Jar(
                ("java.base/module-info.java", "module java.base {\n  exports java.lang;\n  exports jdk.internal.misc to jdk.unsupported;\n}\n"),
                ("java.base/java/lang/Thing.java", "package java.lang;\n/** A thing. */\npublic final class Thing {\n  public static Thing of(String name) { return null; }\n}\n"),
                ("java.base/jdk/internal/misc/Unsafe.java", "package jdk.internal.misc;\npublic final class Unsafe {\n  public void put() {}\n}\n"),
                ("jdk.compiler/com/sun/source/tree/Tree.java", "package com.sun.source.tree;\npublic interface Tree {}\n")));
        }

        return new JdkInfo(home, major, version, "Test");
    }

    private async Task<JdkPackageIndexer> IndexerAsync(params JdkInfo[] jdks)
    {
        _database ??= await TestDatabase.CreateAsync(TestContext.Current.CancellationToken);
        return new JdkPackageIndexer(
            new JavaIndexer(JavaTestSupport.Limits, NullLogger<JavaIndexer>.Instance),
            MavenTestSupport.Options(_folder),
            new NuGetIndexStore(_database.Connections, _database.Writes),
            NuGetIndexOptions.FromConfiguration(new ConfigurationBuilder().Build()),
            TimeProvider.System,
            NullLogger<JdkPackageIndexer>.Instance)
        {
            FindJdks = () => jdks,
        };
    }
}
