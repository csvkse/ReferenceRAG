using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;

namespace ReferenceRAG.Business.Features.KnowledgeBase;

public static class KnowledgeBaseBusinessExtensions
{
    public static IServiceCollection AddKnowledgeBaseServices(this IServiceCollection services)
    {
        // 进程级作业协调器：Scoped 服务跨请求共享 CTS 注册表与单飞互斥占位
        services.AddSingleton<KnowledgeBaseJobCoordinator>();
        services.AddScoped<IKnowledgeBaseService, KnowledgeBaseService>();
        services.AddScoped<IBookshelfService, BookshelfService>();
        services.AddScoped<IKnowledgeBaseSearchService, KnowledgeBaseSearchService>();
        services.AddScoped<IKnowledgeBaseChatService, KnowledgeBaseChatService>();

        // 宿主启动期孤儿作业恢复对账服务（必须在工作者之前注册，优先收口历史中断作业）
        services.AddHostedService<JobRecoveryService>();

        // 受管后台作业队列与工作者（替代请求内裸 Task.Run，受宿主生命周期管辖）
        services.AddSingleton<IKnowledgeBaseJobQueue, KnowledgeBaseJobQueue>();
        services.AddHostedService<KnowledgeBaseJobWorker>();

        // P2 事件驱动与漂移治理（remaining-plan §1）：进程内同步事件派发 + 投影缓存 + 定时对账。
        services.AddSingleton<ISourceLinkProjectionCache, SourceLinkProjectionCache>();
        services.AddSingleton<ISourceLinkEventHandler, SourceProjectionCacheInvalidationHandler>();
        services.AddSingleton<ISourceLinkEventPublisher, SourceLinkEventPublisher>();
        services.AddSingleton<IReconciliationState, ReconciliationState>();
        services.AddHostedService<ReconciliationJob>();

        // 词法倒排索引后台补齐：查询读路径只投递意图，构建全部在后台完成（消除首查 16 秒阻塞）。
        services.AddHostedService<LexicalIndexBackfillWorker>();

        // 知识图谱实体（NER）后台增量补齐：直接复用 kb.db 分块文本，0 次重复磁盘读取与解析。
        services.AddHostedService<EntityExtractionBackfillWorker>();

        // 分词器预热：jieba 词典是进程级静态单例，首次分词要 1.2s。
        // 不预热的话，这笔成本会精确落在"用户第一次检索"上。
        services.AddHostedService<LexicalSegmenterWarmupService>();
        return services;
    }
}
