using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>Options over temporary folders, a fake repository and jars built in memory.</summary>
internal static class MavenTestSupport
{
    public const string Repository = "https://repo.example.org/maven2/";

    public static MavenOptions Options(TempDirectory folder, bool useLocalCaches = true, long maxArchiveBytes = 50_000_000, int maxFiles = 1_000, long maxFileBytes = 2_000_000, string? secondRepository = null) =>
        new(
            secondRepository is null ? [new Uri(Repository)] : [new Uri(Repository), new Uri(secondRepository)],
            new Uri("https://search.example.org/solrsearch/select"),
            folder.PathOf("work"),
            folder.PathOf("poms"),
            5,
            5,
            maxArchiveBytes,
            100_000_000,
            maxFiles,
            maxFileBytes,
            200,
            folder.PathOf("m2"),
            useLocalCaches)
        {
            GradleCache = folder.PathOf("gradle-cache"),
        };

    public static MavenRepositoryClient Client(MavenOptions options, FakeRepository repository) =>
        new(options, repository, NullLogger.Instance, TimeSpan.Zero);

    public static byte[] Jar(params (string Name, string Text)[] entries) => Jar(entries.Select(e => (e.Name, Encoding.UTF8.GetBytes(e.Text))).ToArray());

    public static byte[] Jar(params (string Name, byte[] Bytes)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }

        return memory.ToArray();
    }

    public static string Sha1(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    public static string Pom(string group, string artifact, string version, string packaging = "jar", string body = "") =>
        $"<project><modelVersion>4.0.0</modelVersion><groupId>{group}</groupId><artifactId>{artifact}</artifactId><version>{version}</version><packaging>{packaging}</packaging>{body}</project>";
}

/// <summary>A repository answering from a dictionary of addresses; every file gets a .sha1 sidecar unless told not to. Records each request.</summary>
internal sealed class FakeRepository : HttpMessageHandler
{
    private readonly Dictionary<string, (HttpStatusCode Status, byte[] Body)> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<HttpStatusCode>> _failures = new(StringComparer.Ordinal);

    public List<(HttpMethod Method, string Url)> Requests { get; } = [];

    public FakeRepository Add(string url, byte[] body, bool withSha1 = true)
    {
        _answers[url] = (HttpStatusCode.OK, body);
        if (withSha1)
        {
            _answers[url + ".sha1"] = (HttpStatusCode.OK, Encoding.ASCII.GetBytes(MavenTestSupport.Sha1(body)));
        }

        return this;
    }

    public FakeRepository Add(string url, string text, bool withSha1 = true) => Add(url, Encoding.UTF8.GetBytes(text), withSha1);

    public FakeRepository Status(string url, HttpStatusCode status)
    {
        _answers[url] = (status, []);
        return this;
    }

    /// <summary>The next requests to the address fail with these statuses, then the normal answer comes.</summary>
    public FakeRepository FailFirst(string url, params HttpStatusCode[] statuses)
    {
        _failures[url] = new Queue<HttpStatusCode>(statuses);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requests.Add((request.Method, url));
        if (_failures.TryGetValue(url, out var queue) && queue.Count > 0)
        {
            return Task.FromResult(new HttpResponseMessage(queue.Dequeue()) { RequestMessage = request });
        }

        if (!_answers.TryGetValue(url, out var answer))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }

        var response = new HttpResponseMessage(answer.Status) { RequestMessage = request };
        if (request.Method != HttpMethod.Head)
        {
            response.Content = new ByteArrayContent(answer.Body);
        }

        return Task.FromResult(response);
    }
}
