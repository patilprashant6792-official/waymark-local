using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Server;
using Waymark.Core.Modules;
using Waymark.Core.Code;
using Waymark.Core.Memory;
using Waymark.Core.Text;
using Waymark.Modules.Code.Content;
using Waymark.Modules.Code.Reading;
using Waymark.Modules.Code.Scheduling;
using Waymark.Modules.Code.Rewriting;
using Waymark.Modules.Code.Razor;
using Waymark.Modules.Code.Search;
using Waymark.Modules.Code.Memory;
using Waymark.Modules.Code.Memory.Semantic;
using Waymark.Modules.Code.Memory.Repairs;
using Waymark.Core.Workspaces;
using Waymark.Modules.Code.Skeleton;
using Waymark.Languages.Java;
using Waymark.Languages.Python;
using Waymark.Languages.TypeScript;
using Waymark.Modules.Code.Tools;

namespace Waymark.Modules.Code;

/// <summary>Provides the code module registration boundary.</summary>
public sealed class CodeModule : IMcpModule
{
    public string Name => "code";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(CodeIndexOptions.FromConfiguration(configuration));
        services.TryAddSingleton<CodeIndexLimits>(provider => provider.GetRequiredService<CodeIndexOptions>().Limits);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, CSharpIndexer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, PythonIndexer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, TypeScriptIndexer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, JavaIndexer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, JspIndexer>());

        // Code inside another format, each read by its host language's parser through a projection with the same lines (EmbeddedFormats).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, RazorIndexer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, SfcIndexer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILanguageIndexer, NotebookIndexer>());
        services.TryAddSingleton<LanguageIndexers>();
        services.TryAddSingleton<WorkspaceIndexer>();
        services.TryAddSingleton<IndexScheduler>();
        services.TryAddSingleton<IIndexScheduler>(provider => provider.GetRequiredService<IndexScheduler>());
        services.AddHostedService(provider => provider.GetRequiredService<IndexScheduler>());
        services.AddHostedService<FileWatcherHost>();
        services.TryAddSingleton(SkeletonOptions.FromConfiguration(configuration));
        services.TryAddSingleton<ISkeletonService, SkeletonService>();
        services.TryAddSingleton(CodeReadOptions.FromConfiguration(configuration));
        services.TryAddSingleton<ICodeReadService, CodeReadService>();
        services.TryAddSingleton(CodeSearchOptions.FromConfiguration(configuration));
        services.TryAddSingleton<ICodeSearchService, CodeSearchService>();
        services.TryAddSingleton<ICodeCallersService, CodeCallersService>();
        services.TryAddSingleton<ICodeTypesService, CodeTypesService>();
        services.TryAddSingleton(ContentOptions.FromConfiguration(configuration));
        services.TryAddSingleton<ITextSearchService, TextSearchService>();
        services.TryAddSingleton<ICSharpRewriter, CSharpRewriter>();
        services.TryAddSingleton<IJavaRewriter, JavaRewriter>();
        services.TryAddSingleton(FlowOptions.FromConfiguration(configuration));
        services.TryAddSingleton<FlowStepReader>();
        services.TryAddSingleton<FlowLinkChecker>();
        services.TryAddSingleton<FlowDriftFinder>();
        services.TryAddSingleton<FlowInspector>();
        services.TryAddSingleton<FlowRecallService>();
        services.TryAddSingleton<FlowSaveService>();
        services.TryAddSingleton<NoteAnchors>();
        services.TryAddSingleton<INoteService, NoteService>();
        services.TryAddSingleton<NoteRecallService>();
        services.TryAddSingleton<NoteToolService>();
        services.TryAddSingleton<IFeatureMemoryService, FeatureMemoryService>();
        services.TryAddSingleton<IFeatureComponentChecker, FeatureComponentChecker>();

        // Waymark Memory: one index of vectors for notes and flows, kept in step by one listener, searched together with words.
        // Nothing is sent to a provider while the owner's switch is off; the host registers the providers and the settings.
        services.TryAddSingleton<MemoryVectorCache>();
        services.TryAddSingleton<MemoryIndexStatus>();
        services.TryAddSingleton<IMemoryIndexStatus>(provider => provider.GetRequiredService<MemoryIndexStatus>());
        services.TryAddSingleton<QueryEmbedder>();
        services.TryAddSingleton<MemoryItems>();
        services.TryAddSingleton<MemoryWorkspaceIndexer>();
        services.TryAddSingleton<IMemorySearch, MemorySearch>();
        services.TryAddSingleton<IFlowSemanticIndex, FlowSemanticIndex>();
        services.AddHostedService<MemoryEmbeddingSync>();

        // Last used: models' opens of flows and notes, remembered in memory and written in batches, never on the request path.
        services.TryAddSingleton<MemoryUsageRecorder>();
        services.TryAddSingleton<IMemoryUsage>(provider => provider.GetRequiredService<MemoryUsageRecorder>());
        services.AddHostedService(provider => provider.GetRequiredService<MemoryUsageRecorder>());
        services.TryAddSingleton<FlowWordCache>();

        // Self-healing memory: what is checked out (read on demand, watched for switches), the drift scanner that keeps each workspace's repair queue true
        // to the code, the automatic fix for steps that moved, the owner's repair settings, and what each agent read and repaired this session.
        services.TryAddSingleton<GitBranchMonitor>();
        services.TryAddSingleton<IWorkspaceBranches>(provider => provider.GetRequiredService<GitBranchMonitor>());
        services.AddHostedService(provider => provider.GetRequiredService<GitBranchMonitor>());
        services.TryAddSingleton<IMemoryRepairSettings, MemoryRepairSettings>();
        services.TryAddSingleton<IMemoryRepairLedger, MemoryRepairLedger>();
        services.TryAddSingleton<MemoryAutoRepair>();
        services.TryAddSingleton<RepairRecallService>();
        services.TryAddSingleton<MemoryDriftScanner>();
        services.AddHostedService(provider => provider.GetRequiredService<MemoryDriftScanner>());

        // The files module registers a silent advisor with TryAdd; this one replaces it, whichever module registers first.
        services.Replace(ServiceDescriptor.Singleton<IFlowEditAdvisor, FlowEditAdvisor>());

        // The files module registers an empty catalog with TryAdd (file_replace lists files through it); this one replaces it, whichever module registers first.
        services.Replace(ServiceDescriptor.Singleton<ITextFileCatalog, ContentFileCatalog>());
    }

    public void AddTools(IMcpServerBuilder mcp)
    {
        ArgumentNullException.ThrowIfNull(mcp);
        mcp.WithTools<CodeSkeletonTools>();
        mcp.WithTools<CodeReadTools>();
        mcp.WithTools<CodeSearchTools>();
        mcp.WithTools<CodeGrepTools>();
        mcp.WithTools<MemoryTools>();
    }
}
