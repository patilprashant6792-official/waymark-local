using Waymark.Core.NuGetIndex;
using Waymark.Modules.NuGet.Indexing;

namespace Waymark.Tests.MavenPackages;

/// <summary>N26 of the Java lab: pkg_find with a query equal to a type's name lists that type first, above its own methods.</summary>
public sealed class FindRankingTests
{
    private static NuGetSymbolHit Hit(string fullName, NuGetSymbolKind kind, double relevance, double prominence = 0) =>
        new(fullName, kind, fullName, "ns", "card", prominence, relevance, new Dictionary<string, string>());

    [Theory]
    [InlineData("ImmutableList")]
    [InlineData("immutablelist")]
    [InlineData(" ImmutableList ")]
    public void AnExactTypeNameComesFirst(string query)
    {
        var hits = new[]
        {
            Hit("com.google.common.collect.ImmutableList.of", NuGetSymbolKind.MethodGroup, 9.0, 80),
            Hit("com.google.common.collect.ImmutableList.copyOf", NuGetSymbolKind.MethodGroup, 8.0, 80),
            Hit("com.google.common.collect.ImmutableList<E>", NuGetSymbolKind.Class, 2.0, 10),
            Hit("com.google.common.collect.ImmutableListMultimap", NuGetSymbolKind.Class, 7.0, 10),
        };

        var ranked = NuGetSymbolService.Rank(hits, query).Select(h => h.FullName).ToList();

        Assert.Equal("com.google.common.collect.ImmutableList<E>", ranked[0]);
        Assert.Equal("com.google.common.collect.ImmutableList.of", ranked[1]);
    }

    [Fact]
    public void WithoutAnExactNameTheOrderIsByRelevanceAndProminence()
    {
        var hits = new[]
        {
            Hit("java.net.http.HttpClient.send", NuGetSymbolKind.MethodGroup, 1.0),
            Hit("java.net.http.HttpClient$Builder", NuGetSymbolKind.Interface, 3.0),
            Hit("java.net.http.HttpRequest", NuGetSymbolKind.Class, 2.0, 100),
        };

        Assert.Equal(
            ["java.net.http.HttpRequest", "java.net.http.HttpClient$Builder", "java.net.http.HttpClient.send"],
            NuGetSymbolService.Rank(hits, "http send").Select(h => h.FullName));
        Assert.Equal("java.net.http.HttpClient$Builder", NuGetSymbolService.Rank(hits, "Builder").First().FullName);
    }

    [Theory]
    [InlineData("ImmutableList", true)]
    [InlineData(" HttpClient ", true)]
    [InlineData("Http_Client2", true)]
    [InlineData("http send", false)]
    [InlineData("java.net.http.HttpClient", false)]
    [InlineData("2fa", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyOneIdentifierIsATypeNameQuery(string? query, bool expected) => Assert.Equal(expected, NuGetSymbolService.IsTypeNameQuery(query));

    [Fact]
    public void TypesFoundByKindJoinTheCandidatesOnceAndThenRankFirst()
    {
        var methods = Enumerable.Range(0, 40).Select(i => Hit($"java.net.http.HttpClient.m{i}", NuGetSymbolKind.MethodGroup, 9.0 - (i / 10.0), 50)).ToList();
        var type = Hit("java.net.http.HttpClient", NuGetSymbolKind.Class, 1.0);
        var builder = Hit("java.net.http.HttpClient$Builder", NuGetSymbolKind.Interface, 1.5);

        var merged = NuGetSymbolService.MergeTypeHits(methods, [[type, methods[0]], [builder], []]);

        Assert.Equal(42, merged.Count);
        Assert.Equal("java.net.http.HttpClient", NuGetSymbolService.Rank(merged, "HttpClient").First().FullName);
    }
}
