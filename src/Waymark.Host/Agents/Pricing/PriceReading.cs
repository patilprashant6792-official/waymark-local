using Waymark.Core.Agents;
namespace Waymark.Host.Agents.Pricing;

/// <summary>Turns everything that can go wrong with a request for prices into one exception that can be shown.</summary>
internal static class PriceReading
{
    /// <param name="who">Who was asked, at the start of a sentence.</param>
    public static async Task<T> AskAsync<T>(HttpClient client, HttpRequestMessage request, string who, Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            return await read(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ModelPriceException($"{who} could not be reached.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ModelPriceException($"{who} did not answer in time.", ex);
        }
    }

    public static void Check(HttpResponseMessage response, string who)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new ModelPriceException($"{who} answered {(int)response.StatusCode}.");
        }
    }
}
