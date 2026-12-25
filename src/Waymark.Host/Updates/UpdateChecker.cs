using System.Net;
using System.Text.Json;

namespace Waymark.Host.Updates;

public enum UpdateAnswer
{
    /// <summary>GitHub could not be asked, or its answer could not be read: nothing new is known.</summary>
    Unknown,

    /// <summary>This build has everything main has, or has commits of its own that main lacks.</summary>
    Current,

    /// <summary>Main has commits this build lacks.</summary>
    Newer
}

public interface IUpdateChecker
{
    Task<UpdateAnswer> CheckAsync(BuildSource source, CancellationToken ct);
}

/// <summary>
/// Asks GitHub's public API, without signing in, whether main is ahead of the commit this Waymark was built from. Nothing about the user is
/// sent. Main's build on GitHub is not looked at: GitHub sometimes starts none or cancels one, and users would then never hear of the commit.
/// </summary>
public sealed class UpdateChecker(IHttpClientFactory clients, ILogger<UpdateChecker> logger) : IUpdateChecker
{
    public const string HttpClientName = "waymark-updates";

    public async Task<UpdateAnswer> CheckAsync(BuildSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            using var client = clients.CreateClient(HttpClientName);

            // GitHub lists the changed files, with their patches, on the first page only: the second page keeps the answer small.
            using var response = await client.GetAsync(
                $"repos/{Uri.EscapeDataString(source.Owner)}/{Uri.EscapeDataString(source.Name)}/compare/{source.Commit}...main?per_page=1&page=2", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // A commit GitHub does not have: built from local work, so there is nothing to compare.
                return UpdateAnswer.Current;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("GitHub answered the update check with {Status}; it will be tried again", (int)response.StatusCode);
                return UpdateAnswer.Unknown;
            }

            switch (ReadStatus(await response.Content.ReadAsByteArrayAsync(ct)))
            {
                case "ahead":
                    return UpdateAnswer.Newer;
                case null:
                    logger.LogDebug("GitHub's comparison had no status; the update check will be tried again");
                    return UpdateAnswer.Unknown;
                default:
                    return UpdateAnswer.Current;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Offline, slow or an answer that is not JSON: normal for a computer, so it is not an error in the owner's log.
            logger.LogDebug(ex, "GitHub could not be asked for updates; it will be tried again");
            return UpdateAnswer.Unknown;
        }
    }

    private static string? ReadStatus(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
            ? status.GetString()
            : null;
    }
}
