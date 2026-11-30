using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.DocumentExtraction;
using ReferenceRAG.Core.Features.KnowledgeBase.Profiles;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.ModelManagement.Runtime;
using ReferenceRAG.Core.Features.Search.Fusion;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Ner;

namespace ReferenceRAG.Core.Features.KnowledgeBase;

public static class KnowledgeBaseStorageExtensions
{
    public static IServiceCollection AddKnowledgeBaseStorage(
        this IServiceCollection services,
        string? customDataRoot = null)
    {
        services.AddSingleton<ICatalogStore>(sp =>
        {
            string dataRoot;
            if (!string.IsNullOrEmpty(customDataRoot))
            {
                dataRoot = customDataRoot;
            }
            else
            {
                var cfg = sp.GetService<ConfigManager>()?.Load();
                dataRoot = cfg?.DataPath ?? "data";
            }

            var catalogDb = Path.Combine(dataRoot, "system", "catalog.db");
            var logger = sp.GetService<ILogger<CatalogStore>>();
            var store = new CatalogStore(catalogDb, logger);
            store.InitializeAsync().GetAwaiter().GetResult();
            return store;
        });

        services.AddSingleton<ICurationStore>(sp =>
        {
            var dataRoot = !string.IsNullOrEmpty(customDataRoot)
                ? customDataRoot
                : (sp.GetService<ConfigManager>()?.Load()?.DataPath ?? "data");
            return new SqliteCurationStore(Path.Combine(dataRoot, "system", "catalog.db"));
        });
        services.AddSingleton<CompiledRuleCache>(sp =>
        {
            var cache = new CompiledRuleCache(sp.GetRequiredService<ICurationStore>());
            ReferenceRAG.Core.Features.KnowledgeBase.Storage.SqliteKnowledgeBaseStore.GlobalRuleCache = cache;
            return cache;
        });
        services.AddSingleton<INerProviderRegistry>(sp =>
            new NerProviderRegistry(
                sp.GetRequiredService<ICurationStore>(),
                sp.GetRequiredService<CompiledRuleCache>(),
                sp.GetService<IChatClient>(),
                httpClient: null,
                chatClientAccessor: sp.GetService<INerChatClientAccessor>(),
                configManager: sp.GetService<ConfigManager>()));

        services.AddSingleton<ReferenceRAG.Infrastructure.Features.ModelManagement.Specialized.ISpecializedModelAdapter>(sp =>
            new ReferenceRAG.Infrastructure.Features.ModelManagement.Specialized.NerSpecializedAdapter(
                sp.GetRequiredService<ConfigManager>()));
        services.AddSingleton<ReferenceRAG.Infrastructure.Features.ModelManagement.Specialized.SpecializedModelHub>();

        services.AddSingleton<IKnowledgeBaseStorageManager>(sp =>
        {
            string dataRoot;
            if (!string.IsNullOrEmpty(customDataRoot))
            {
                dataRoot = customDataRoot;
            }
            else
            {
                var cfg = sp.GetService<ConfigManager>()?.Load();
                dataRoot = cfg?.DataPath ?? "data";
            }

            var logger = sp.GetService<ILogger<KnowledgeBaseStorageManager>>();
            var loggerFactory = sp.GetService<ILoggerFactory>();
            return new KnowledgeBaseStorageManager(dataRoot, logger, loggerFactory);
        });

        services.AddSingleton<IResourceScheduler>(sp =>
        {
            var logger = sp.GetService<ILogger<ResourceScheduler>>();
            return new ResourceScheduler(logger: logger);
        });

        services.AddSingleton<IModelRouter>(sp =>
        {
            var scheduler = sp.GetRequiredService<IResourceScheduler>();
            var loggerFactory = sp.GetService<ILoggerFactory>();
            var logger = sp.GetService<ILogger<ModelRouter>>();
            return new ModelRouter(scheduler, loggerFactory, logger);
        });

        services.AddSingleton<IComponentConfigHub, ComponentConfigHub>();
        services.AddSingleton<ISearchFusionStrategy, RrfSearchFusionStrategy>();
        services.AddSingleton<IContentProfileRegistry, ContentProfileRegistry>();
        services.AddDocumentExtractionServices();

        return services;
    }
}
