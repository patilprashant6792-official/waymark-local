using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Providers;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Agents.Wall;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

public static class AgentServiceCollectionExtensions
{
    /// <summary>How long a provider may take to begin an answer. How long the answer itself takes is bounded by the run's own time limit.</summary>
    private static readonly TimeSpan ProviderTimeout = TimeSpan.FromMinutes(5);

    /// <summary>For the whole answer, whoever asks: a page shows the last prices meanwhile.</summary>
    private static readonly TimeSpan PriceTimeout = TimeSpan.FromSeconds(20);

    /// <summary>More than the price list and the whole catalog of models.dev take, unpacked.</summary>
    private const long MaxPriceBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Registers the agents: the providers (Anthropic first) and their encrypted keys, the in-memory grants the bearer handler and the tool pipeline
    /// check, the queue, the approvals, the executor, the admin service and the worker. In --stdio mode (mcpAvailable false) everything is
    /// registered so the pages work, but the worker starts nothing.
    /// </summary>
    public static IServiceCollection AddWaymarkAgents(this IServiceCollection services, IConfiguration configuration, bool mcpAvailable)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(AgentOptions.FromConfiguration(configuration, mcpAvailable));
        services.AddSingleton(AnthropicOptions.FromConfiguration(configuration));
        services.AddHttpClient(AnthropicModelProvider.HttpClientName, client =>
        {
            client.Timeout = ProviderTimeout;
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Waymark", "0.1"));
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentModelProvider, AnthropicModelProvider>());
        services.TryAddSingleton<IAgentProviders, AgentProviders>();
        services.TryAddSingleton<AgentKeyStore>();
        services.TryAddSingleton<AgentProviderHealth>();
        services.TryAddSingleton<AgentModelCatalog>();
        AddPrices(services, mcpAvailable);
        services.TryAddSingleton<AgentCreationSettings>();
        services.TryAddSingleton<AgentTemporaryBudget>();
        services.TryAddSingleton<AgentReadiness>();
        services.TryAddSingleton<AgentGrants>();
        services.TryAddSingleton<AgentRuns>();
        services.TryAddSingleton<AgentWorkSignal>();
        services.TryAddSingleton<AgentApprovals>();
        services.TryAddSingleton<IAgentApprovalGate>(provider => provider.GetRequiredService<AgentApprovals>());
        services.TryAddSingleton<IAgentToolHostFactory, McpAgentToolHostFactory>();
        services.TryAddSingleton<IAgentQueue, AgentQueueService>();
        services.TryAddSingleton<AgentTaskExecutor>();
        services.TryAddSingleton<AgentCallerContext>();
        services.TryAddSingleton<AgentDelegationService>();
        services.TryAddSingleton<AgentAdminService>();
        services.TryAddSingleton<ScriptCheckService>();
        services.TryAddSingleton<AgentTrailService>();
        services.TryAddSingleton<WallIntake>();
        services.TryAddSingleton<WallReviewDesk>();
        services.TryAddSingleton<WallService>();
        services.TryAddSingleton<AgentPlanner>();
        services.TryAddSingleton<AgentRequests>();
        services.TryAddSingleton<AgentLife>();

        // The built-in team: read the manifests, sync them into the saved agents before the worker starts (hosted services start in the
        // order they are registered), then wake them on Waymark's events.
        services.TryAddSingleton<BuiltInAgentCatalogProvider>();
        services.TryAddSingleton<BuiltInAgentSync>();
        services.TryAddSingleton<IBuiltInTriggerState, BuiltInTriggerState>();
        services.TryAddSingleton<BuiltInAgentTriggers>();
        services.TryAddSingleton<BuiltInTeamService>();
        services.AddHostedService<BuiltInAgentStartup>();
        services.AddHostedService(provider => provider.GetRequiredService<BuiltInAgentTriggers>());

        // Before the worker, so it hears the first run end.
        services.AddHostedService<WallKeeper>();
        services.AddHostedService<AgentWorker>();
        return services;
    }

    // Where prices are read, the provider's own list first. Another source or provider is one more IModelPriceSource here.
    private static void AddPrices(IServiceCollection services, bool mcpAvailable)
    {
        foreach (var name in new[] { AnthropicPricePage.HttpClientName, ModelsDevPrices.HttpClientName })
        {
            services.AddHttpClient(name, client =>
            {
                client.Timeout = PriceTimeout;
                client.MaxResponseContentBufferSize = MaxPriceBytes;
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Waymark", AppInfo.Version));
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelPriceSource, AnthropicPricePage>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelPriceSource, ModelsDevPrices>());
        services.TryAddSingleton<ModelPriceCatalog>();
        services.TryAddSingleton<AgentSpending>();
        if (mcpAvailable)
        {
            // A client starts and stops a --stdio process often, and no agent runs in it.
            services.AddHostedService<ModelPriceService>();
        }
    }
}
