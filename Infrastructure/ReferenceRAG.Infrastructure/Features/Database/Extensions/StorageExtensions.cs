using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Annotations;
using ReferenceRAG.Core.Features.Feedback;
using ReferenceRAG.Core.Features.Presets;
using ReferenceRAG.Core.Features.Rules;
using ReferenceRAG.Core.Features.Schedules;
using ReferenceRAG.Core.Features.Workflows;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Tracing.Persistence;
using ReferenceRAG.Infrastructure.Features.FileSystem;
using ReferenceRAG.Infrastructure.Features.Security;

namespace ReferenceRAG.Storage.Extensions;

public static class StorageExtensions
{
    public static IServiceCollection AddRagStorage(this IServiceCollection services)
    {
        // VectorStore: vectors.db（含 files / chunks / vec_* 表）
        services.AddSingleton<SharedSqliteConnection>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigManager>().Load();
            var dbPath = Path.Combine(cfg.DataPath ?? "data", "vectors.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            return new SharedSqliteConnection(dbPath);
        });

        services.AddSingleton<IVectorStore>(sp =>
            new SqliteVectorStore(sp.GetRequiredService<SharedSqliteConnection>()));

        services.AddSingleton<IDocumentStore>(sp =>
            (IDocumentStore)sp.GetRequiredService<IVectorStore>());

        services.AddSingleton<LexicalIndexCoordinator>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigManager>().Load();
            var dataPath = cfg.DataPath ?? "data";
            Directory.CreateDirectory(dataPath);
            var coordinator = new LexicalIndexCoordinator(
                Path.Combine(dataPath, "vectors.db"), Path.Combine(dataPath, "bm25.db"));
            try
            {
                coordinator.RecoverAsync().GetAwaiter().GetResult();
                return coordinator;
            }
            catch
            {
                coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }
        });

        // BM25Store: bm25.db（独立连接+锁，重建时不阻塞向量检索）
        services.AddSingleton<IBM25Store>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigManager>().Load();
            var dbPath = Path.Combine(cfg.DataPath ?? "data", "bm25.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            return new Fts5BM25Store(dbPath);
        });

        services.AddSingleton<IScopedLexicalStore>(sp =>
            (IScopedLexicalStore)sp.GetRequiredService<IBM25Store>());

        // GraphStore: graph.db（独立连接+锁，图谱重建时不阻塞向量检索）
        services.AddSingleton<IGraphStore>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigManager>().Load();
            var dbPath = Path.Combine(cfg.DataPath ?? "data", "graph.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            return new SqliteGraphStore(dbPath);
        });

        // QueryStats: query_stats.db（查询统计持久化属于存储层）
        services.AddSingleton<IQueryStatsService>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigManager>().Load();
            var dbPath = Path.Combine(cfg.DataPath ?? "data", "query_stats.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            return new QueryStatsService(dbPath);
        });

        // ApiKeyStore: auth.db（API Key 树状授权与微秒并发缓存）
        services.AddSingleton<IApiKeyStore>(sp =>
        {
            var cfg = sp.GetRequiredService<ConfigManager>().Load();
            var dbPath = Path.Combine(cfg.DataPath ?? "data", "auth.db");
            var logger = sp.GetService<ILogger<ApiKeyStore>>();
            var store = new ApiKeyStore(dbPath, logger);
            store.InitializeAsync().GetAwaiter().GetResult();
            return store;
        });

        // FileReaderService: 流式行范围读取与 Markdown 大纲状态机
        services.AddSingleton<IFileReaderService>(sp =>
        {
            var vectorStore = sp.GetService<IVectorStore>();
            var logger = sp.GetService<ILogger<FileReaderService>>();
            return new FileReaderService(vectorStore, logger);
        });

        // FileSearchEngine: Agent 级文件高效关键字与正则搜索引擎
        services.AddSingleton<IFileSearchEngine>(sp =>
        {
            var configMgr = sp.GetRequiredService<ConfigManager>();
            var catalogStore = sp.GetService<ReferenceRAG.Core.Features.KnowledgeBase.Storage.ICatalogStore>();
            var logger = sp.GetService<ILogger<ManagedFileSearchEngine>>();
            return new ManagedFileSearchEngine(configMgr, catalogStore, logger);
        });

        // SearchTracePersistence: data/system/search_traces.db（独立 WAL 分库 + 非阻塞微批 + 状态机熔断）
        services.AddSearchTracePersistence();

        // SearchFeedback & HitHistory: data/system/search_feedback.db（独立 WAL 分库 + 内存 O(1) 评分缓存 + 异步命中日志）
        services.AddSearchFeedbackAndHitHistory();

        // FineGrainedAnnotations: data/system/annotations.db（独立 L2 细粒度标注与高维关联图谱）
        services.AddFineGrainedAnnotations();

        // DurableWorkflowEngine: data/system/workflows.db（通用轻量持久化工作流底座）
        services.AddDurableWorkflowEngine();

        // DurableScheduling & ConnectorScanPolicies: data/system/schedules.db（通用定时任务与可配置知识库增量扫描）
        services.AddDurableScheduling();

        // DynamicPresets & GraphCuration: data/system/presets.db（动态策略注册表与图谱治理规则）
        services.AddDynamicPresetsAndCuration();

        // Unified DynamicRuleRegistry: data/system/rules.db（统一动态字典与规则注册中心基础设施，双缓冲零锁快照）
        services.AddDynamicRuleRegistry();

        return services;
    }
}
