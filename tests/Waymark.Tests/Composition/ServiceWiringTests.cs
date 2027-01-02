using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MudBlazor.Services;
using Waymark.Core.Agents;
using Waymark.Core.Edge;
using Waymark.Core.Modules;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Data;
using Waymark.Data.Sqlite;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Auth;
using Waymark.Host.Cli;
using Waymark.Host.Connectors;
using Waymark.Host.Edge;
using Waymark.Host.Mcp;
using Waymark.Host.Memory;
using Waymark.Host.Notifications;
using Waymark.Host.Ui;
using Waymark.Host.Updates;
using Waymark.Modules.Code;
using Waymark.Logging;
using Waymark.Modules.Commands;
using Waymark.Modules.Files;
using Waymark.Modules.NuGet;
using Waymark.Tests.Support;

namespace Waymark.Tests.Composition;

/// <summary>
/// The services as Program.cs registers them, on a throw-away folder and never started: a constructor nobody can satisfy, two services that need each
/// other, or a page that asks for something unknown would otherwise show only when Waymark runs.
/// </summary>
public sealed class ServiceWiringTests
{
    [Fact]
    public async Task EveryServiceCanBeBuiltAndEveryPageGetsWhatItAsksFor()
    {
        using var folder = new TempDirectory();
        await using var app = Build(folder.Root);
        var known = app.Services.GetRequiredService<IServiceProviderIsService>();

        var missing = typeof(AgentRequests).Assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type) && !type.IsAbstract)
            .SelectMany(Injected)
            .Where(property => !known.IsService(property.PropertyType))
            .Select(property => $"{property.DeclaringType?.Name}.{property.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public async Task TheServicesForCreatedAgentsAreOneOfEach()
    {
        using var folder = new TempDirectory();
        await using var app = Build(folder.Root);
        await using var scope = app.Services.CreateAsyncScope();

        // The tool, the worker and the pages must decide on the same requests.
        Assert.Same(app.Services.GetRequiredService<AgentRequests>(), scope.ServiceProvider.GetRequiredService<AgentRequests>());
        Assert.NotNull(app.Services.GetRequiredService<AgentLife>());
        Assert.NotNull(app.Services.GetRequiredService<AgentReadiness>());
        Assert.NotNull(app.Services.GetRequiredService<IPendingDecisionSource>());
        Assert.NotNull(ActivatorUtilities.CreateInstance<AgentTools>(scope.ServiceProvider));
        Assert.NotNull(ActivatorUtilities.CreateInstance<WallTools>(scope.ServiceProvider));
    }

    [Fact]
    public async Task PricesAreAskedOfTheProviderFirst()
    {
        using var folder = new TempDirectory();
        await using var app = Build(folder.Root);

        Assert.Equal([typeof(AnthropicPricePage), typeof(ModelsDevPrices)], app.Services.GetServices<IModelPriceSource>().Select(source => source.GetType()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyTheRealWaymarkReadsPricesByItself(bool mcpAvailable)
    {
        var services = new ServiceCollection();

        services.AddWaymarkAgents(new ConfigurationBuilder().Build(), mcpAvailable);

        // A client starts a --stdio process often, and no agent runs in it.
        Assert.Equal(mcpAvailable, services.Any(service => service.ImplementationType == typeof(ModelPriceService)));
    }

    private static IEnumerable<PropertyInfo> Injected(Type? type)
    {
        for (; type is not null && type != typeof(object); type = type.BaseType)
        {
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (property.GetCustomAttribute<InjectAttribute>() is { Key: null })
                {
                    yield return property;
                }
            }
        }
    }

    private static WebApplication Build(string folder)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = folder, EnvironmentName = Environments.Production });
        builder.Logging.ClearProviders();
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });
        var services = builder.Services;
        var configuration = builder.Configuration;
        services.AddSingleton(EdgeOptions.FromConfiguration(configuration));
        services.AddSingleton(Host.Feedback.FeedbackOptions.FromConfiguration(configuration));
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddMudServices();
        services.AddWaymarkData(WaymarkDataOptions.ForDirectory(folder));
        services.AddWaymarkWorkspaces(configuration);
        services.AddWaymarkFileAccess(configuration);
        services.AddWaymarkDataProtection(Path.Combine(folder, "keys"));
        services.AddWaymarkEdge();
        services.AddWaymarkAuth();
        services.AddWaymarkUi();
        services.AddWaymarkUpdates(configuration, PackageLayout.ForThisProcess(), runChecks: false);
        services.AddHostedService<Host.Redaction.RedactionRefreshService>();
        services.AddWaymarkMemory();
        services.AddWaymarkAgents(configuration, mcpAvailable: true);
        services.AddWaymarkConnectors();
        builder.Logging.AddLiveLog();
        IMcpModule[] modules = [new CodeModule(), new PackagesModule(), new FilesModule(), new CommandsModule()];
        services.AddWaymarkTools(configuration, [typeof(WaymarkTools).Assembly, .. modules.Select(module => module.GetType().Assembly)]);
        var mcp = services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools<WaymarkTools>().WithTools<AgentTools>().WithTools<WallTools>().WithWaymarkToolPipeline();
        foreach (var module in modules)
        {
            module.AddServices(services, configuration);
            module.AddTools(mcp);
        }

        return builder.Build();
    }
}
