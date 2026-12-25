using Microsoft.Extensions.DependencyInjection.Extensions;
using Waymark.Connectors;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;
using Waymark.Data.Sqlite;
using Waymark.Host.Edge;
using Waymark.Host.Ui;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Host.Connectors;

public static class ConnectorServiceCollectionExtensions
{
    /// <summary>Where the apps Waymark installs are, below the data folder.</summary>
    private const string AppsFolder = "apps";

    /// <summary>Registers the connectors: the shipped list, the way to the apps, the open sessions, what the pages do and what Claude is told.</summary>
    public static IServiceCollection AddWaymarkConnectors(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(provider =>
        {
            var catalog = ShippedConnectors.Load();
            foreach (var problem in catalog.Problems)
            {
                provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ConnectorCatalog)).LogError("A shipped connector was left out: {Problem}", problem);
            }

            return catalog;
        });
        services.TryAddSingleton<IConnectorGateway>(provider => new McpConnectorGateway(
            AppInfo.Version, provider.GetRequiredService<ILoggerFactory>(), ownPorts: provider.GetRequiredService<EdgeOptions>().Ports));
        services.TryAddSingleton(provider =>
        {
            var executables = provider.GetRequiredService<ExecutableLocator>();
            return new NodeRuntime(Path.Combine(AppsOf(provider), LocalApps.NodeFolder), () => executables.Find("node"), executables.FindNpmCli, provider.GetRequiredService<ILogger<NodeRuntime>>());
        });
        services.TryAddSingleton<ILocalApps>(provider => new LocalApps(
            AppsOf(provider), provider.GetRequiredService<EdgeOptions>().Ports, provider.GetRequiredService<NodeRuntime>(), provider.GetRequiredService<ILogger<LocalApps>>()));
        services.TryAddSingleton<ConnectorHub>();
        services.TryAddSingleton<ConnectorTelling>();
        services.TryAddSingleton<ConnectorNotices>();
        services.TryAddSingleton<ConnectorAdminService>();
        return services;
    }

    private static string AppsOf(IServiceProvider provider) => Path.Combine(Path.GetDirectoryName(provider.GetRequiredService<WaymarkDataOptions>().DatabasePath)!, AppsFolder);

    /// <summary>
    /// Where an app sends the owner back after signing in. Only the admin listener serves it (the tunnel answers OAuth and MCP paths only), and an
    /// answer counts only when a sign-in with exactly that state is waiting.
    /// </summary>
    public static void MapConnectorCallback(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet(ConnectorHub.CallbackPath, (HttpContext context, ConnectorAdminService connectors, IListenerClassifier listeners) =>
        {
            if (listeners.Classify(context) != ListenerKind.Admin)
            {
                return Results.NotFound();
            }

            var query = context.Request.Query;
            var done = connectors.Complete(query["state"], query["code"], query["iss"], query["error"]);
            // The code must not stay in a cache or reach another site through a Referer.
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.Text(done ? "Signed in. You can close this tab and go back to Waymark." : "Nothing is waiting for this sign-in. Start again on Waymark's Connectors page.", "text/plain", statusCode: done ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        });
    }
}
