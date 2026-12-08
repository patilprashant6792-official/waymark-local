using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Server;
using Waymark.Core.Commands;
using Waymark.Core.Modules;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Policy;
using Waymark.Modules.Commands.Recipes;
using Waymark.Modules.Commands.Terminals;
using Waymark.Modules.Commands.Tools;

namespace Waymark.Modules.Commands;

/// <summary>
/// Provides the commands module: typed project (dotnet, Python, Node, Java), git and process commands and a system shell, all run and approved through
/// the coordinator, and the terminals that keep programs running until they are stopped.
/// </summary>
public sealed class CommandsModule : IMcpModule
{
    public string Name => "commands";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(CommandsOptions.FromConfiguration(configuration));
        services.TryAddSingleton<ExecutableLocator>();
        services.TryAddSingleton<ShellLocator>();
        services.TryAddSingleton<ProcessRunner>();
        services.TryAddSingleton<ProcessTree>();
        services.TryAddSingleton<ListeningPorts>();
        services.TryAddSingleton<ProcessCommandLines>();
        services.TryAddSingleton<ProcRecipes>();
        services.TryAddSingleton<PythonRecipes>();
        services.TryAddSingleton<NodeRecipes>();
        services.TryAddSingleton<WrapperChecksums>(provider => new WrapperChecksums(
            provider.GetRequiredService<CommandsOptions>(), provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WrapperChecksums>>()));
        services.TryAddSingleton<JavaDepsCache>(provider => new JavaDepsCache(
            provider.GetRequiredService<CommandsOptions>(), provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<JavaDepsCache>>()));

        // The pins of the code and packages modules read the versions an approved java_deps run kept; Core registers a cache that keeps nothing.
        services.Replace(ServiceDescriptor.Singleton<Waymark.Core.Text.IJavaDepsCache>(provider => provider.GetRequiredService<JavaDepsCache>()));
        services.TryAddSingleton<JavaRecipes>();
        services.TryAddSingleton<CommandPolicy>();
        services.TryAddSingleton<RunAdmission>();
        services.TryAddSingleton<CommandCoordinator>();
        services.TryAddSingleton<ICommandRuns>(provider => provider.GetRequiredService<CommandCoordinator>());
        services.TryAddSingleton<TerminalCoordinator>();
        services.TryAddSingleton<ITerminals>(provider => provider.GetRequiredService<TerminalCoordinator>());
        services.TryAddSingleton<CommandService>();

        // The terminal sweep runs first at start-up: it ends programs a previous Waymark left running before interrupted runs are closed.
        services.AddHostedService<TerminalLifetimeService>();
        services.AddHostedService<CommandMaintenanceService>();
    }

    public void AddTools(IMcpServerBuilder mcp)
    {
        ArgumentNullException.ThrowIfNull(mcp);
        mcp.WithTools<CommandRunTools>();
        mcp.WithTools<CommandReadTools>();
        mcp.WithTools<CommandTerminalTools>();
    }
}
