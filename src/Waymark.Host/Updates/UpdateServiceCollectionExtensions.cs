using System.Net.Http.Headers;
using Waymark.Host.Ui;

namespace Waymark.Host.Updates;

public static class UpdateServiceCollectionExtensions
{
    private const long MaxAnswerBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Registers the update notice. <paramref name="runChecks"/> is false in --stdio mode: a client starts and stops such a process often, so it
    /// would ask GitHub far more than once a day; the header is still drawn there, without a notice.
    /// </summary>
    public static IServiceCollection AddWaymarkUpdates(this IServiceCollection services, IConfiguration configuration, bool runChecks)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<UpdateStatus>();
        services.AddSingleton(UpdateOptions.FromConfiguration(configuration));
        if (!runChecks)
        {
            return services;
        }

        services.AddHttpClient(UpdateChecker.HttpClientName, client =>
        {
            client.BaseAddress = new Uri("https://api.github.com/");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = MaxAnswerBytes;
            // GitHub refuses a request without a user agent.
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Waymark", AppInfo.Version));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        });
        services.AddSingleton(new BuildSourceHolder(BuildSource.ForThisProcess()));
        services.AddSingleton<IUpdateChecker, UpdateChecker>();
        services.AddHostedService<UpdateCheckService>();
        return services;
    }
}
