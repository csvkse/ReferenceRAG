using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Services.Graph;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Services;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>
/// 知识图谱实体（NER）后台增量补齐 Worker（Two-Stage Progressive Indexing Stage 2）。
/// 设计要点：
///  1. Sync 主流水线只写入文档、分块、词法/向量与 Doc-Tag-Heading 结构图谱，完成后投递信号即返回；
///  2. 本 Worker 直接通过 SqliteChunkGraphSourceAdapter 复用 kb.db 已有分块文本，0 次重复磁盘读取与解析；
///  3. 基于 content_hash 差量跳过未变更文档，并在完成后推进 kb_manifest.entity_generation；
///  4. 全局串行（单 Worker 顺序处理），避免重型 NER 推理与磁盘写踩踏。
/// </summary>
public sealed class EntityExtractionBackfillWorker : BackgroundService
{
    private static readonly ConcurrentDictionary<string, bool> _runningByKb = new(StringComparer.OrdinalIgnoreCase);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EntityExtractionBackfillWorker> _logger;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _idleInterval;

    public static bool IsRunningForKb(string kbId) =>
        !string.IsNullOrWhiteSpace(kbId) && _runningByKb.TryGetValue(kbId, out var running) && running;

    public EntityExtractionBackfillWorker(
        IServiceProvider serviceProvider,
        ILogger<EntityExtractionBackfillWorker> logger,
        TimeSpan? initialDelay = null,
        TimeSpan? idleInterval = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _initialDelay = initialDelay ?? TimeSpan.FromSeconds(25);
        _idleInterval = idleInterval ?? TimeSpan.FromMinutes(5);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "[EntityExtractionBackfill] 启动，首次扫描延迟 {Delay}，空闲轮询 {Interval}",
            _initialDelay, _idleInterval);

        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
            await ScanAllAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                var requested = await EntityExtractionBackfillSignal.ReadAsync(_idleInterval, stoppingToken);
                if (requested != null)
                {
                    await BackfillOneAsync(requested, stoppingToken);
                }
                else
                {
                    await ScanAllAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("[EntityExtractionBackfill] 已停止");
        }
    }

    /// <summary>扫描全部启用知识库，串行补齐待抽取实体的知识库。</summary>
    public async Task ScanAllAsync(CancellationToken ct = default)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<ICatalogStore>();
            var kbs = await catalog.ListKnowledgeBasesAsync(ct);
            foreach (var kb in kbs.Where(k => k.Enabled))
            {
                if (ct.IsCancellationRequested) return;
                await BackfillOneAsync(kb.Id, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[EntityExtractionBackfill] 全量扫描异常");
        }
    }

    /// <summary>增量补齐单个知识库的 NER 实体图谱（幂等：Ready/Empty 则 O(1) 返回）。</summary>
    public async Task<bool> BackfillOneAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) return false;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseStorageManager>();
            if (!await storage.ExistsAsync(knowledgeBaseId, ct))
            {
                return false;
            }

            await using var lease = await storage.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
            var status = await lease.Store.GetEntityExtractionStatusAsync(ct);
            if (status.Status is EntityExtractionStatus.Ready or EntityExtractionStatus.Empty)
            {
                return false;
            }

            _runningByKb[knowledgeBaseId] = true;
            try
            {
                _logger.LogInformation(
                    "[EntityExtractionBackfill] 知识库 {KbId} 实体状态 {Status} (doc={Docs}, contentGen={ContentGen}, entityGen={EntityGen})，开始基于分块增量抽取",
                    knowledgeBaseId, status.Status, status.DocumentCount, status.ContentGeneration, status.EntityGeneration);

                var adapter = new SqliteChunkGraphSourceAdapter(lease.Store);
                var items = await adapter.EnumerateAsync(ct);
                if (items.Count == 0)
                {
                    await lease.Store.MarkEntityExtractionCompletedAsync(status.ContentGeneration, ct);
                    return true;
                }

                var existingHashes = await lease.Store.GraphStore.GetDocumentHashesAsync(ct);
                if (existingHashes.Count > 0)
                {
                    await lease.Store.GraphStore.CleanupOrphanNodesAsync(items.Select(x => x.SourceKey), ct);
                }

                var strategy = GraphEntityStrategyFactory.Resolve("auto");
                var docRouter = DocumentExtractorRouter.CreateDefault();
                var wikiExtractor = new WikiLinkExtractor();
                var pipeline = new GraphBuildPipeline(docRouter, wikiExtractor, strategy, _logger);
                var stateMachine = new GraphBuildStateMachine();
                stateMachine.BeginScan(knowledgeBaseId);

                var ruleCache = scope.ServiceProvider.GetService<CompiledRuleCache>();
                var kbLevelRules = ruleCache != null
                    ? await ruleCache.GetCompiledAsync(CurationChannel.Graph, knowledgeBaseId, null, "jieba", ct)
                    : null;

                Func<string, CompiledCurationRuleSet?>? curationResolver = ruleCache != null
                    ? _ => kbLevelRules
                    : null;

                await pipeline.ExecuteAsync(
                    items,
                    lease.Store.GraphStore,
                    stateMachine,
                    onProgress: null,
                    ct: ct,
                    existingHashes: existingHashes,
                    tier: "auto",
                    curationRulesResolver: curationResolver);

                await lease.Store.MarkEntityExtractionCompletedAsync(status.ContentGeneration, ct);

                var snap = stateMachine.GetSnapshot();
                _logger.LogInformation(
                    "[EntityExtractionBackfill] 知识库 {KbId} 实体补齐完成: processed={Processed}, skipped={Skipped}, nodes={Nodes}, edges={Edges}, elapsed={Elapsed:F1}s",
                    knowledgeBaseId, snap.ProcessedFiles, snap.SkippedFiles, snap.TotalNodes, snap.TotalEdges, snap.ElapsedSeconds);

                return true;
            }
            finally
            {
                _runningByKb.TryRemove(knowledgeBaseId, out _);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[EntityExtractionBackfill] 知识库 {KbId} 实体抽取异常", knowledgeBaseId);
            return false;
        }
    }
}
