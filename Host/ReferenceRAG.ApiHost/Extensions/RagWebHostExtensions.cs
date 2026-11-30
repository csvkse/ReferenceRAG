using System.IO;

using McpHelper.Extensions;
using McpHelper.Models;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using ReferenceRAG.ApiHost.Authentication;
using ReferenceRAG.Core.Extensions;
using ReferenceRAG.Core.Helpers;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Business.Features.KnowledgeBase;
using ReferenceRAG.Core.Features.KnowledgeBase;
using ReferenceRAG.Service.Controllers;
using ReferenceRAG.Service.Hubs;
using ReferenceRAG.Service.McpTools;
using ReferenceRAG.Service.Services;
using ReferenceRAG.Storage.Extensions;

namespace ReferenceRAG.Service.Extensions;

/// <summary>
/// Program.cs 与 Desktop/HostBootstrapper 共用的 RAG 宿主扩展。
/// </summary>
public static class RagWebHostExtensions
{
    /// <summary>
    /// 注册 RAG 核心领域服务、后台服务、SignalR。
    /// ConfigManager 必须第一个注册，其余扩展依赖它。
    /// </summary>
    public static IServiceCollection AddRagCoreServices(
        this IServiceCollection services,
        IConfiguration configuration,
        bool signalRDetailedErrors = false)
    {
        try
        {
            ReferenceRAG.Core.Features.HardwareAcceleration.LlamaNativeInitializer.EnsureInitialized(preferCuda: true);
        }
        catch { }

        ReferenceRAG.Business.Composition.BusinessComposition.AddRagBusiness(services, configuration);
        services.AddSingleton<ReferenceRAG.Infrastructure.Features.Graph.Ner.INerChatClientAccessor>(sp =>
            new ReferenceRAG.Infrastructure.Features.Graph.Ner.DelegateNerChatClientAccessor(
                () => sp.GetService<ReferenceRAG.Service.Services.MafChatService>()?.Client));
        services.AddKnowledgeBaseStorage();
        services.AddKnowledgeBaseServices();
        services.AddHttpContextAccessor();
        services.AddSingleton<IRequestSourceScopeAccessor, HttpRequestSourceScopeAccessor>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<ReferenceRAG.Business.Features.App.Contracts.IPlatformActions,ReferenceRAG.Business.Features.App.Contracts.BrowserPlatformActions>(services);
        services.AddSingleton<IndexEventPublisher>();
        services.AddSingleton<ReferenceRAG.Business.Features.Indexing.Contracts.IIndexEventPublisher>(sp => sp.GetRequiredService<IndexEventPublisher>());
        services.AddSingleton<TestRecordStore>();
        services.AddSingleton<ReferenceRAG.ApiHost.Features.Logging.Services.ILogFileService, ReferenceRAG.ApiHost.Features.Logging.Services.LogFileService>();
        services.AddSingleton<ReferenceRAG.ApiHost.Features.Logging.Services.IOperationLogStore, ReferenceRAG.ApiHost.Features.Logging.Services.OperationLogStore>();
        services.AddSignalR(options =>
        {
            options.EnableDetailedErrors = signalRDetailedErrors;
            options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        });

        services.AddHttpClient();

        // MAF 流式聊天服务（内存会话）

        #region MCP Server 配置
        // MCP 传输层与协议端点配置：
        // 鉴权职责由上游全局 ApiKeyMiddleware 统一看门管辖（同时支持系统静态主密钥与数据库动态授权 ApiKey）。
        // McpHelper 禁用内置的单一静态认证，消除双重校验与动态 ApiKey 误杀缺陷。
        var appMiddlewareOptions = new AppMiddlewareOptions
        {
            Authentication = new AuthenticationOptions
            {
                Enabled = false
            },
            Mcp = new MopOptions
            {
                Enabled = true,
                EnableInfo = false,
                ServerName = "ReferenceRAG-MCP",
                ServerVersion = "1.0.0",
                // 跨工具硬约束（先列源、检索四选一、chunkId 链、沙箱、上限、错误码）
                ServerInstructions = McpCatalogRegistry.ServerInstructions,
                TransportType = MopTransportType.Sse,
                SseEndpoint = "/api/mcp",  // SSE 协议暴露端点
                Backends = new List<BackendEndpoint>()
            }
        };

        // 注册完整的中间件套件
        services.AddAppMcpHelper(appMiddlewareOptions);

        // 注册自定义 MCP Tools
        services.AddMcpToolRegistry(registry =>
        {
            registry.RegisterLocalTool<RagSearchTools>();
            registry.RegisterLocalTool<EmbeddingTools>();
            registry.RegisterLocalTool<KnowledgeFileTools>();
            registry.RegisterLocalTool<GraphSearchTools>();
            registry.RegisterLocalTool<IndexStatusTools>();
            registry.RegisterLocalTool<SourceManagementTools>();
            registry.RegisterLocalTool<KnowledgeBaseMcpTools>();
            registry.RegisterLocalTool<OcrMcpTools>();
            registry.RegisterLocalTool<TestTools>();
        });

        // 文件工具的源解析与沙箱：单一事实源（配置源 ∪ KB 连接器）+ 路径包含性校验。
        services.AddSingleton<ISourceCatalog, SourceCatalog>();
        services.AddSingleton<ReferenceRAG.ApiHost.Services.OcrPackageInstaller>();
        services.AddSingleton<ReferenceRAG.ApiHost.Services.OcrBatchJobManager>();
        services.AddSingleton<IFileAccessPolicy, SourceScopedFileAccessPolicy>();
        // 统计读模型的 30s TTL 缓存（索引统计与连接器统计，生产实测 1.2–2.4 秒）。
        services.AddSingleton<IMcpStatsCache, McpStatsCache>();
        #endregion

        return services;
    }

    /// <summary>
    /// 注册共用中间件和端点：授权、控制器、SPA fallback、SignalR Hub、数据目录创建。
    /// 调用方须在此之前完成 UseCors()、静态文件等宿主特定中间件。
    /// </summary>
    public static WebApplication UseRagEndpoints(this WebApplication app)
    {
        var dataConfig = app.Services.GetRequiredService<ConfigManager>().Load();
        app.Services.GetRequiredService<ReferenceRAG.Infrastructure.Features.Database.DataDirectoryLease>().Acquire(dataConfig.DataPath ?? "data");
        StaticLogger.LoggerFactory = app.Services.GetRequiredService<ILoggerFactory>();

        // MCP 的 inputSchema / 注解 / 结果信封现在由 McpHelper 2.1.0 内部生成
        // （McpToolSchemaBuilder + ToolAnnotations + 类型化 McpToolResult），宿主不再需要补偿层。
        var mcpRegistry = app.Services.GetService<McpHelper.McpTools.IMcpToolRegistry>();
        if (mcpRegistry is not null)
        {
            // 注解/提示词数据源：既有 McpCatalogRegistry 是工具风险等级与提示词的单一事实源，
            // 启动期一次性写进描述符，避免 SDK 与业务侧维护两份互相漂移的文本。
            foreach (var (name, descriptor) in mcpRegistry.GetAllTools())
            {
                var risk = McpCatalogRegistry.GetRiskLevel(name);
                if (risk is not null) descriptor.Metadata["RiskLevel"] = risk;

                var prompt = McpCatalogRegistry.GetPrompt(name);
                if (!string.IsNullOrWhiteSpace(prompt)) descriptor.Metadata["DescriptionOverride"] = prompt;
            }

            var toolCount = mcpRegistry.GetAllTools().Count;
            app.Logger.LogInformation("[MCP] 已注册工具 {Count} 个（schema/注解由 SDK 生成）", toolCount);
        }

        app.UseAuthorization();
        app.MapControllers();

        // SPA fallback 只对真正提供静态前端的宿主注册（如 WebHost）。
        // 桌面端前端由 app:// 自定义协议提供，其输出目录没有 wwwroot，
        // ASP.NET Core 会把 WebRootPath 置为 null；此前无条件注册会让
        // Path.Combine(null, "index.html") 在请求时抛 ArgumentNullException（HTTP 500）。
        var webRootPath = app.Environment.WebRootPath;
        if (!string.IsNullOrEmpty(webRootPath) && File.Exists(Path.Combine(webRootPath, "index.html")))
        {
            // 这些路径必须与前端 router 的 path 完全一致：后端只负责把 index.html 交出去，
            // 由 Vue Router 匹配。此前这里写 /api-keys 而 router 是 apikeys，
            // 导致深链 /api-keys 返回 200 但页面空白（路由匹配不上）。
            foreach (var route in new[] { "/", "/login", "/dashboard", "/search", "/sources", "/knowledge-bases", "/apikeys", "/settings", "/performance", "/api-help", "/models", "/system", "/bm25-index", "/guide", "/graph", "/chat", "/logs", "/file-search", "/reader" })
                app.MapGet(route, () => Results.File(Path.Combine(webRootPath, "index.html"), "text/html"));

            app.MapFallbackToFile("index.html");
        }
        else
        {
            app.Logger.LogInformation(
                "未检测到静态前端（WebRootPath={WebRootPath}），跳过 SPA 路由注册；桌面端前端经 app:// 协议提供",
                webRootPath ?? "<null>");
        }

        app.MapHub<IndexHub>("/hubs/index")
            .WithMetadata(new RequireScopeAttribute("index:read", "Read"));

        var configManager = app.Services.GetRequiredService<ConfigManager>();
        var config = configManager.Load();
        var dataPath = config.DataPath ?? "data";
        if (!Directory.Exists(dataPath))
            Directory.CreateDirectory(dataPath);

        var modelDir = Path.GetDirectoryName(config.Embedding.ModelPath);
        if (!string.IsNullOrEmpty(modelDir) && !Directory.Exists(modelDir))
            Directory.CreateDirectory(modelDir);

        var catalogStore = app.Services.GetService<ReferenceRAG.Core.Features.KnowledgeBase.Storage.ICatalogStore>();
        if (catalogStore != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.LegacySourceMigrator.MigrateLegacySourcesAsync(
                        catalogStore, configManager, app.Logger);
                }
                catch { }
            });
        }

        return app;
    }

    /// <summary>
    /// 初始化 BM25 索引，须在 Kestrel 启动前调用。
    /// </summary>
    public static async Task InitializeSearchAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var searchService = scope.ServiceProvider.GetRequiredService<ISearchService>();
        try
        {
            await searchService.InitializeAsync();
            app.Logger.LogInformation("搜索服务 BM25 索引初始化完成");
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "BM25 索引初始化失败，混合搜索可能退化为纯向量搜索");
        }
    }
}
