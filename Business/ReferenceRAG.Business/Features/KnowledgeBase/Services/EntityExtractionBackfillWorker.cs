using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
/// 实体抽取后台调度器状态机（State Machine Pattern）
/// </summary>
public enum EntityBackfillSchedulerState
{
    Idle = 0,
    SelectingNextKb = 1,
    PreemptedBySync = 2,
    RunningWindow = 3,
    Yielded = 4,
    Completed = 5
}

public sealed record EntityBackfillWorkload(
    string KnowledgeBaseId,
    int DocumentCount,
    long EstimatedTokenCount);

/// <summary>
/// 知识图谱实体（NER）后台增量补齐 Worker（Two-Stage Progressive Indexing Stage 2）。
/// 优化要点：
///  1. 前景 Sync 抢占策略（ForegroundSyncPreemption）：同库存在 Running/Queued 的 sync 任务时主动让渡，绝不与 sync 争抢写锁与 CPU；
///  2. 最短作业优先（SJF）：ScanAllAsync 按 EstimatedTokenCount / DocumentCount 从小到大调度，消除大库队头阻塞；
///  3. 分窗微批 + 限流并发：按 50 篇/窗切分、限制后台 NER 并发度（1~2 核），每窗间隙检查前景抢占，断点由 content_hash 自动续抽。
/// </summary>
public sealed class EntityExtractionBackfillWorker : BackgroundService
{
    private const int WindowSize = 50;
    private static readonly ConcurrentDictionary<string, bool> _runningByKb = new(StringComparer.OrdinalIgnoreCase);
    private static volatile EntityBackfillSchedulerState _schedulerState = EntityBackfillSchedulerState.Idle;
    private static string? _activeKbId;

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EntityExtractionBackfillWorker> _logger;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _idleInterval;

    public static bool IsRunningForKb(string kbId) =>
        !string.IsNullOrWhiteSpace(kbId) && _runningByKb.TryGetValue(kbId, out var running) && running;

    public static (EntityBackfillSchedulerState State, string? ActiveKbId) GetSchedulerSnapshot() =>
        (_schedulerState, _activeKbId);

    public static IReadOnlyList<EntityBackfillWorkload> OrderPendingWorkloads(IEnumerable<EntityBackfillWorkload> workloads) =>
        workloads
            .OrderBy(w => w.EstimatedTokenCount > 0 ? w.EstimatedTokenCount : w.DocumentCount)
            .ThenBy(w => w.DocumentCount)
            .ToList();

    public static async Task<bool> HasActiveSyncJobAsync(ICatalogStore catalog, string kbId, CancellationToken ct = default)
    {
        var jobs = await catalog.ListJobsAsync(kbId, ct);
        return jobs.Any(j =>
            string.Equals(j.Operation, "sync", StringComparison.OrdinalIgnoreCase) &&
            j.Status is JobStatus.Running or JobStatus.Queued);
    }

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
                _schedulerState = EntityBackfillSchedulerState.Idle;
                _activeKbId = null;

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
            _schedulerState = EntityBackfillSchedulerState.Idle;
            _activeKbId = null;
            _logger.LogDebug("[EntityExtractionBackfill] 已停止");
        }
    }

    /// <summary>扫描全部启用知识库，按 SJF（工作量从小到大）顺序串行补齐。</summary>
    public async Task ScanAllAsync(CancellationToken ct = default)
    {
        try
        {
            _schedulerState = EntityBackfillSchedulerState.SelectingNextKb;
            using var scope = _serviceProvider.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<ICatalogStore>();
            var storage = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseStorageManager>();

            var kbs = await catalog.ListKnowledgeBasesAsync(ct);
            var candidates = new List<EntityBackfillWorkload>();

            foreach (var kb in kbs.Where(k => k.Enabled))
            {
                if (ct.IsCancellationRequested) return;
                if (!await storage.ExistsAsync(kb.Id, ct)) continue;
                if (await HasActiveSyncJobAsync(catalog, kb.Id, ct)) continue;

                await using var lease = await storage.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
                var status = await lease.Store.GetEntityExtractionStatusAsync(ct);
                if (status.Status == EntityExtractionStatus.Pending)
                {
                    candidates.Add(new EntityBackfillWorkload(kb.Id, status.DocumentCount, status.EstimatedTokenCount));
                }
            }

            foreach (var workload in OrderPendingWorkloads(candidates))
            {
                if (ct.IsCancellationRequested) return;
                await BackfillOneAsync(workload.KnowledgeBaseId, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[EntityExtractionBackfill] 全量扫描异常");
        }
        finally
        {
            _schedulerState = EntityBackfillSchedulerState.Idle;
            _activeKbId = null;
        }
    }

    /// <summary>增量补齐单个知识库的 NER 实体图谱（支持前景 Sync 抢占、分窗微批、断点续抽）。</summary>
    public async Task<bool> BackfillOneAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) return false;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<ICatalogStore>();
            var storage = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseStorageManager>();
            if (!await storage.ExistsAsync(knowledgeBaseId, ct))
            {
                return false;
            }

            // 前景 Sync 抢占判定：同库存在活跃 sync 任务时直接让渡，避免争抢 _writeGate 与 CPU
            if (await HasActiveSyncJobAsync(catalog, knowledgeBaseId, ct))
            {
                _schedulerState = EntityBackfillSchedulerState.PreemptedBySync;
                _activeKbId = knowledgeBaseId;
                _logger.LogInformation(
                    "[EntityExtractionBackfill] 知识库 {KbId} 存在活跃 sync 任务，主动让渡调度权",
                    knowledgeBaseId);
                return false;
            }

            await using var lease = await storage.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
            var status = await lease.Store.GetEntityExtractionStatusAsync(ct);
            if (status.Status is EntityExtractionStatus.Ready or EntityExtractionStatus.Empty)
            {
                return false;
            }

            _runningByKb[knowledgeBaseId] = true;
            _activeKbId = knowledgeBaseId;
            try
            {
                _logger.LogInformation(
                    "[EntityExtractionBackfill] 知识库 {KbId} 开始分窗增量实体抽取 (docs={Docs}, tokens={Tokens}, contentGen={ContentGen}, entityGen={EntityGen})",
                    knowledgeBaseId, status.DocumentCount, status.EstimatedTokenCount, status.ContentGeneration, status.EntityGeneration);

                var adapter = new SqliteChunkGraphSourceAdapter(lease.Store);
                var items = await adapter.EnumerateAsync(ct);
                if (items.Count == 0)
                {
                    await lease.Store.MarkEntityExtractionCompletedAsync(status.ContentGeneration, ct);
                    _schedulerState = EntityBackfillSchedulerState.Completed;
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

                var ruleCache = scope.ServiceProvider.GetService<CompiledRuleCache>();
                var kbLevelRules = ruleCache != null
                    ? await ruleCache.GetCompiledAsync(CurationChannel.Graph, knowledgeBaseId, null, "jieba", ct)
                    : null;

                Func<string, CompiledCurationRuleSet?>? curationResolver = ruleCache != null
                    ? _ => kbLevelRules
                    : null;

                int maxWorkers = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);
                int totalProcessed = 0;
                int totalSkipped = 0;
                int totalNodes = 0;
                int totalEdges = 0;

                // 混合库画像过滤：仅对 TechDoc / Narrative 执行中文 NER，跳过 Code / StructuredData 避免图谱噪音与 CPU 浪费
                var nerItems = items
                    .Where(x => ReferenceRAG.Core.Features.KnowledgeBase.Domain.DefaultDocumentProfileClassifier.Default.ShouldRunChineseNer(
                        ReferenceRAG.Core.Features.KnowledgeBase.Domain.DefaultDocumentProfileClassifier.Default.Classify(x.SourceKey)))
                    .ToList();
                var profileSkipped = items.Count - nerItems.Count;
                if (profileSkipped > 0)
                {
                    totalSkipped += profileSkipped;
                    _logger.LogInformation(
                        "[EntityExtractionBackfill] 知识库 {KbId} 按文档画像跳过 {Skipped} 篇非自然语言文档（Code/StructuredData）",
                        knowledgeBaseId, profileSkipped);
                }

                for (int offset = 0; offset < nerItems.Count; offset += WindowSize)
                {
                    if (ct.IsCancellationRequested) return false;

                    // 每窗间隙检查前景 Sync 抢占：若新 sync 启动则立即让渡，已落库窗口由 existingHashes 断点续抽
                    if (offset > 0 && await HasActiveSyncJobAsync(catalog, knowledgeBaseId, ct))
                    {
                        _schedulerState = EntityBackfillSchedulerState.Yielded;
                        _logger.LogInformation(
                            "[EntityExtractionBackfill] 知识库 {KbId} 在第 {Offset}/{Total} 篇处被前景 sync 抢占让渡，已保留断点进度",
                            knowledgeBaseId, offset, nerItems.Count);
                        return false;
                    }

                    _schedulerState = EntityBackfillSchedulerState.RunningWindow;
                    var window = nerItems.Skip(offset).Take(WindowSize).ToList();
                    var stateMachine = new GraphBuildStateMachine();
                    stateMachine.BeginScan(knowledgeBaseId);

                    await pipeline.ExecuteAsync(
                        window,
                        lease.Store.GraphStore,
                        stateMachine,
                        onProgress: null,
                        ct: ct,
                        existingHashes: existingHashes,
                        tier: "auto",
                        curationRulesResolver: curationResolver,
                        maxDegreeOfParallelism: maxWorkers);

                    var snap = stateMachine.GetSnapshot();
                    totalProcessed += snap.ProcessedFiles;
                    totalSkipped += snap.SkippedFiles;
                    totalNodes += snap.TotalNodes;
                    totalEdges += snap.TotalEdges;
                }

                await lease.Store.MarkEntityExtractionCompletedAsync(status.ContentGeneration, ct);
                _schedulerState = EntityBackfillSchedulerState.Completed;

                _logger.LogInformation(
                    "[EntityExtractionBackfill] 知识库 {KbId} 实体补齐完成: processed={Processed}, skipped={Skipped}, nodes={Nodes}, edges={Edges}",
                    knowledgeBaseId, totalProcessed, totalSkipped, totalNodes, totalEdges);

                var traceBuilder = ReferenceRAG.Core.Tracing.SearchTimeline.BeginRequest(out var traceScope);
                try
                {
                    using (var span = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.graph-backfill", ReferenceRAG.Core.Tracing.SpanCategory.Cpu, "后台图谱实体补齐"))
                    {
                        span.SetInput(nerItems.Count);
                        span.SetOutput(totalNodes);
                        span.SetDetail($"processed={totalProcessed}, skipped={totalSkipped}, edges={totalEdges}");
                    }
                    ReferenceRAG.Core.Tracing.Persistence.TracePersistenceWorker.AmbientRecorder?.TryRecord(
                        new ReferenceRAG.Core.Tracing.Persistence.TraceEnvelope
                        {
                            Chain = traceBuilder.Complete(),
                            PipelineType = "ingestion",
                            Endpoint = "graph-backfill-worker",
                            KnowledgeBaseId = knowledgeBaseId,
                            ScopeKind = "kb",
                            SearchMode = "graph-backfill",
                            Status = "ok",
                            ResultCount = totalNodes
                        });
                }
                finally
                {
                    traceScope.Dispose();
                }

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
