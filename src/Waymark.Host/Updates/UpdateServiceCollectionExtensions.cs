using System.Net.Http.Headers;
using Waymark.Host.Cli;
using Waymark.Host.Ui;

namespace Waymark.Host.Updates;

public static class UpdateServiceCollectionExtensions
{
    private const long MaxAnswerBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Registers the update notice. <paramref name="runChecks"/> is false in --stdio mode: a client starts and stops such a process often, so it
    /// would ask GitHub at every start; the header is still drawn there, without a notice. A copy installed from the package follows nuget.org, a build
    /// of a clone follows main.
    /// </summary>
    public static IServiceCollection AddWaymarkUpdates(this IServiceCollection services, IConfiguration configuration, PackageLayout layout, bool runChecks)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(layout);
        services.AddSingleton<UpdateStatus>();
        services.AddSingleton(UpdateGuide.ForThisComputer(layout));
        services.AddSingleton(UpdateOptions.FromConfiguration(configuration));
        if (!runChecks)
        {
            return services;
        }

        if (layout.InstalledPackage is { } installed)
        {
            services.AddHttpClient(PackageUpdateChecker.HttpClientName, client => Configure(client, "https://api.nuget.org/", "application/json"));
            services.AddSingleton<IUpdateChecker>(provider => ActivatorUtilities.CreateInstance<PackageUpdateChecker>(provider, installed));
        }
        else
        {
            services.AddHttpClient(UpdateChecker.HttpClientName, client =>
            {
                Configure(client, "https://api.github.com/", "application/vnd.github+json");
                client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            });
            services.AddSingleton<IUpdateChecker, UpdateChecker>();
        }

        services.AddSingleton(new BuildSourceHolder(BuildSource.ForThisProcess()));
        services.AddHostedService<UpdateCheckService>();
        return services;
    }

    private static void Configure(HttpClient client, string address, string accept)
    {
        client.BaseAddress = new Uri(address);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = MaxAnswerBytes;
        // GitHub refuses a request without a user agent.
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Waymark", AppInfo.Version));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
    }
}
