using System.Net;
using System.Text.Json;

namespace Waymark.Host.Updates;

public enum UpdateAnswer
{
    /// <summary>GitHub could not be asked, or main's build is still running or failed: nothing new is known.</summary>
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
/// sent. A main whose build is running or failed is not announced; a main without any build is, because GitHub sometimes starts none for a merge.
/// </summary>
public sealed class UpdateChecker(IHttpClientFactory clients, ILogger<UpdateChecker> logger) : IUpdateChecker
{
    public const string HttpClientName = "waymark-updates";

    public async Task<UpdateAnswer> CheckAsync(BuildSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        var repository = $"repos/{Uri.EscapeDataString(source.Owner)}/{Uri.EscapeDataString(source.Name)}";
        try
        {
            using var client = clients.CreateClient(HttpClientName);

            // GitHub lists the changed files, with their patches, on the first page only: the second page keeps the answer small.
            using var compared = await client.GetAsync($"{repository}/compare/{source.Commit}...main?per_page=1&page=2", ct);
            if (compared.StatusCode == HttpStatusCode.NotFound)
            {
                // A commit GitHub does not have: built from local work, so there is nothing to compare.
                return UpdateAnswer.Current;
            }

            if (!IsAnswered(compared))
            {
                return UpdateAnswer.Unknown;
            }

            var status = await ReadStatusAsync(compared, ct);
            if (status is null)
            {
                logger.LogDebug("GitHub's comparison had no status; the update check will be tried again");
                return UpdateAnswer.Unknown;
            }

            if (status != "ahead")
            {
                return UpdateAnswer.Current;
            }

            using var checks = await client.GetAsync($"{repository}/commits/main/check-runs?per_page=100", ct);
            return IsAnswered(checks) && await AllPassedAsync(checks, ct) ? UpdateAnswer.Newer : UpdateAnswer.Unknown;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Offline, slow or an answer that is not JSON: normal for a computer, so it is not an error in the owner's log.
            logger.LogDebug(ex, "GitHub could not be asked for updates; it will be tried again");
            return UpdateAnswer.Unknown;
        }
    }

    private bool IsAnswered(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        logger.LogDebug("GitHub answered the update check with {Status}; it will be tried again", (int)response.StatusCode);
        return false;
    }

    private static async Task<string?> ReadStatusAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return Text(json.RootElement, "status");
    }

    private static async Task<bool> AllPassedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("check_runs", out var runs)
            && runs.ValueKind == JsonValueKind.Array
            && runs.EnumerateArray().All(run => Text(run, "conclusion") is "success" or "neutral" or "skipped");
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
