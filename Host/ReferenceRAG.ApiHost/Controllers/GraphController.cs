using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Business.Features.Indexing.Contracts;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Services.Graph;
using System.Diagnostics;
using ReferenceRAG.Storage;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Infrastructure.Features.FileSystem;
using ReferenceRAG.Infrastructure.Features.Graph.Services;
using ReferenceRAG.Infrastructure.Features.Storage.Services;

namespace ReferenceRAG.Service.Controllers;

[ApiController]
[Route("api/graph")]
[RequireScope("search:graph")]
public partial class GraphController : ControllerBase
{
    private readonly IGraphStore _graphStore;
    private readonly IVectorStore? _vectorStore;
    private readonly IGraphIndexingService _graphIndexingService;
    private readonly ConfigManager _configManager;
    private readonly ILogger<GraphController> _logger;
    private readonly IKnowledgeBaseStorageManager? _kbStorageManager;
    private readonly ICatalogStore? _catalogStore;
    private readonly IServiceProvider? _serviceProvider;
    private readonly KnowledgeBaseJobCoordinator? _jobCoordinator;
    private readonly IIndexEventPublisher? _eventPublisher;
    private readonly ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledRuleCache? _compiledRuleCache;
    private readonly WikiLinkExtractor _wikiLinkExtractor = new();

    // 控制器是 Scoped，用 static 字段跨请求共享重建状态。
    // 按 kbId 分锁：全局单锁会让「全量重建」把其它库的重建请求一并挡掉（Conflict）。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _rebuildingByKb =
        new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim _rebuildLock = new(1, 1);
    private static readonly GraphBuildStateMachine _buildStateMachine = new();
    private static readonly EntityNerExtractor _fallbackNerExtractor = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, GraphEntitySummary? Summary)> _entitySummaryCache =
        new(StringComparer.Ordinal);
    private static readonly TimeSpan EntitySummaryCacheTtl = TimeSpan.FromSeconds(60);

    internal static void InvalidateEntitySummaryCache(string? kbId = null)
    {
        if (string.IsNullOrWhiteSpace(kbId))
        {
            _entitySummaryCache.Clear();
            return;
        }
        var prefix = $"{kbId}::";
        foreach (var key in _entitySummaryCache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) || key.StartsWith("*::", StringComparison.Ordinal))
                _entitySummaryCache.TryRemove(key, out _);
        }
    }

    internal static Func<Task>? BeforeGraphClearHook { get; set; }

    public GraphController(
        IGraphStore graphStore,
        IGraphIndexingService graphIndexingService,
        ConfigManager configManager,
        ILogger<GraphController> logger,
        IVectorStore? vectorStore = null,
        IServiceProvider? serviceProvider = null,
        IKnowledgeBaseStorageManager? kbStorageManager = null,
        ICatalogStore? catalogStore = null,
        KnowledgeBaseJobCoordinator? jobCoordinator = null,
        IIndexEventPublisher? eventPublisher = null)
    {
        _graphStore = graphStore;
        _vectorStore = vectorStore ?? serviceProvider?.GetService<IVectorStore>();
        _graphIndexingService = graphIndexingService;
        _configManager = configManager;
        _logger = logger;
        _serviceProvider = serviceProvider;
        _kbStorageManager = kbStorageManager ?? serviceProvider?.GetService<IKnowledgeBaseStorageManager>();
        _catalogStore = catalogStore ?? serviceProvider?.GetService<ICatalogStore>();
        _jobCoordinator = jobCoordinator ?? serviceProvider?.GetService<KnowledgeBaseJobCoordinator>();
        _eventPublisher = eventPublisher ?? serviceProvider?.GetService<IIndexEventPublisher>();
        _compiledRuleCache = serviceProvider?.GetService<ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledRuleCache>();
    }

    private ApiKeyEntity? CurrentApiKey => HttpContext?.Items["CurrentApiKey"] as ApiKeyEntity;

    /// <summary>
    /// 装饰器/适配器：将 KnowledgeBaseScopeResolver 的解析结果与当前 API Key 的 ABAC 知识库白名单取交集，
    /// 防止受限 Key 通过省略或传 __all__ 越权读取未授权知识库的图谱。
    /// </summary>
    private async Task<(KnowledgeBaseScope? Scope, ActionResult? ErrorResult)> ResolveAuthorizedReadScopeAsync(string? requestedKbId)
    {
        KnowledgeBaseScope scope;
        try
        {
            scope = await KnowledgeBaseScopeResolver.ResolveReadAsync(_catalogStore, requestedKbId);
        }
        catch (KnowledgeBaseScopeNotFoundException ex)
        {
            return (null, NotFound(new { error = ex.Message, errorCode = "knowledge_base_not_found" }));
        }

        var key = CurrentApiKey;
        var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key);
        if (allowedKbs == null) return (scope, null);

        var allowedSet = new HashSet<string>(allowedKbs, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(requestedKbId) &&
            !string.Equals(requestedKbId.Trim(), "__all__", StringComparison.OrdinalIgnoreCase) &&
            !allowedSet.Contains(requestedKbId.Trim()))
        {
            return (null, StatusCode(403, new { error = $"当前 API Key 无权访问知识库 '{requestedKbId}'", errorCode = "permission_denied" }));
        }

        var filtered = scope.Ids.Where(id => allowedSet.Contains(id)).ToList();
        if (scope.Ids.Count > 0 && filtered.Count == 0)
        {
            return (null, StatusCode(403, new { error = "当前 API Key 未被授权访问任何目标知识库", errorCode = "permission_denied" }));
        }

        return (new KnowledgeBaseScope(
            scope.IsAll && filtered.Count > 1 ? KnowledgeBaseScopeKind.All : KnowledgeBaseScopeKind.Single,
            filtered,
            requestedKbId), null);
    }

    private ActionResult? EnsureWriteKbAuthorized(string? targetKbId)
    {
        var key = CurrentApiKey;
        if (key != null && !string.IsNullOrWhiteSpace(targetKbId) && !ApiKeyPermissionMatrix.CanAccessKnowledgeBase(key, targetKbId))
        {
            return StatusCode(403, new { error = $"当前 API Key 无权操作知识库 '{targetKbId}'", errorCode = "permission_denied" });
        }
        return null;
    }

    /// <summary>
    /// 独立重建知识图谱（支持指定知识库或全局）
    /// </summary>
    [RequireScope("index:write", "Execute")]
    [HttpPost("rebuild")]
    public async Task<IActionResult> StartRebuild(
        [FromQuery] string? kbId = null,
        [FromQuery] bool force = false,
        [FromQuery] string? strategy = "auto",
        [FromQuery] string? tier = "auto")
    {
        KnowledgeBaseScope scope;
        try
        {
            // 写接口：缺省作用域直接 400——重建必须能回答「到底重建哪个库」。
            scope = await KnowledgeBaseScopeResolver.ResolveWriteAsync(_catalogStore, kbId);
        }
        catch (KnowledgeBaseScopeRequiredException ex)
        {
            return BadRequest(new { error = ex.Message, errorCode = "scope_required" });
        }
        catch (KnowledgeBaseScopeNotFoundException ex)
        {
            return NotFound(new { error = ex.Message, errorCode = "knowledge_base_not_found" });
        }

        if (scope.Ids.Count == 0)
            return BadRequest(new { error = "没有已启用的知识库可供重建", errorCode = "no_knowledge_base" });

        // 每个库一把「正在重建」标记；已占用则 409（而不是全局 409）。
        var busy = scope.Ids.Where(id => _rebuildingByKb.ContainsKey(id)).ToList();
        if (busy.Count > 0)
            return Conflict(new { error = $"图谱正在重建中：{string.Join(",", busy)}", busyKbs = busy });
        foreach (var id in scope.Ids) _rebuildingByKb[id] = true;

        if (_kbStorageManager == null || _catalogStore == null)
        {
            foreach (var id in scope.Ids) _rebuildingByKb.TryRemove(id, out _);
            if (LegacyGraphUnavailable())
                return Conflict(new { error = "词法索引模式下旧知识图谱可能过期，暂不可用" });
        }

        var entityStrategy = GraphEntityStrategyFactory.Resolve(strategy);
        var parsedTier = GraphQuotaPolicy.ParseTier(tier);
        var tierKey = GraphQuotaPolicy.ToKey(parsedTier);
        var targetKbId = scope.Ids.FirstOrDefault() ?? "default";
        var jobId = Guid.NewGuid().ToString("N")[..16];
        var job = new JobDefinition(
            Id: jobId,
            Operation: "graph_rebuild",
            KnowledgeBaseId: targetKbId,
            ExpectedIndexEpoch: 1,
            Status: JobStatus.Running,
            Phase: OperationPhase.Scanning,
            TotalUnits: 0,
            ProcessedUnits: 0,
            IdempotencyKey: $"graph:{targetKbId}:{DateTime.UtcNow.Ticks}",
            ErrorMessage: null,
            CreatedAt: DateTime.UtcNow,
            FinishedAt: null
        );

        if (_catalogStore != null)
        {
            await _catalogStore.SaveJobAsync(job);
        }

        var cts = new CancellationTokenSource();
        _jobCoordinator?.Register(jobId, cts);

        _ = Task.Run(async () =>
        {
            await _rebuildLock.WaitAsync();
            var sw = Stopwatch.StartNew();
            int rebuilt = 0, failed = 0;

            try
            {
                if (BeforeGraphClearHook != null)
                    await BeforeGraphClearHook();

                // 按作用域逐库重建（Adapter 统一枚举预统计 + Strategy 自适应抽取 + Channel 并行落库 + StateMachine 遥测）
                if (_kbStorageManager != null && _catalogStore != null && scope.Ids.Count > 0)
                {
                  var docRouter = DocumentExtractorRouter.CreateDefault();
                  var pipeline = new GraphBuildPipeline(docRouter, _wikiLinkExtractor, entityStrategy, _logger);

                  foreach (var targetKbId in scope.Ids)
                  {
                    _logger.LogInformation("开始单知识库图谱重建: {KbId}, force={Force}, strategy={Strategy}, tier={Tier}", targetKbId, force, entityStrategy.StrategyName, tierKey);
                    _buildStateMachine.BeginScan(targetKbId);
                    await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadWrite);
                    Dictionary<string, string>? existingHashes = null;
                    if (force)
                    {
                        await lease.Store.GraphStore.ClearAutoGeneratedAsync();
                    }
                    else
                    {
                        existingHashes = await lease.Store.GraphStore.GetDocumentHashesAsync(cts.Token);
                    }

                    var chunkAdapter = new SqliteChunkGraphSourceAdapter(lease.Store);
                    var allItems = await chunkAdapter.EnumerateAsync(cts.Token);
                    if (allItems.Count == 0)
                    {
                        var connectors = await _catalogStore.GetConnectorsByKnowledgeBaseAsync(targetKbId);
                        foreach (var connDef in connectors)
                        {
                            try
                            {
                                IDataConnector? connector = null;
                                if (string.Equals(connDef.Kind, "Folder", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Directory.Exists(connDef.TargetPath))
                                        connector = new LocalFolderConnector(connDef.Id, connDef.KnowledgeBaseId, connDef.TargetPath, connDef.FilePattern);
                                }
                                else if (string.Equals(connDef.Kind, "SingleFile", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(connDef.Kind, "File", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (System.IO.File.Exists(connDef.TargetPath))
                                        connector = new SingleFileConnector(connDef.Id, connDef.KnowledgeBaseId, connDef.TargetPath);
                                }

                                if (connector == null) continue;
                                var adapter = new ConnectorGraphSourceAdapter(connector);
                                var connItems = await adapter.EnumerateAsync(cts.Token);
                                allItems.AddRange(connItems);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "枚举知识库连接器失败: {ConnId}", connDef.Id);
                            }
                        }
                    }

                    if (!force && existingHashes != null && existingHashes.Count > 0)
                    {
                        await lease.Store.GraphStore.CleanupOrphanNodesAsync(allItems.Select(x => x.SourceKey), cts.Token);
                    }

                    var rebuildRuleCache = _compiledRuleCache;
                    var kbLevelRules = rebuildRuleCache != null
                        ? await rebuildRuleCache.GetCompiledAsync(
                            ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Graph,
                            targetKbId,
                            null,
                            "jieba",
                            cts.Token)
                        : null;

                    await pipeline.ExecuteAsync(
                        allItems,
                        lease.Store.GraphStore,
                        _buildStateMachine,
                        async snap =>
                        {
                            job = job with { TotalUnits = snap.TotalFiles, ProcessedUnits = snap.ProcessedFiles };
                            if (_catalogStore != null) await _catalogStore.SaveJobAsync(job);
                            var msg = $"图谱构建 {snap.ProcessedFiles}/{snap.TotalFiles} ({snap.DocsPerSecond:F1} 篇/秒)";
                            await PublishJobEventAsync("IndexProgress", jobId, snap.ProcessedFiles, snap.TotalFiles, msg, snap.Percent);
                            await PublishJobEventAsync("ReindexJobProgress", jobId, snap.ProcessedFiles, snap.TotalFiles, msg, snap.Percent);
                        },
                        cts.Token,
                        existingHashes,
                        tier: tierKey,
                        curationRulesResolver: rebuildRuleCache != null
                            ? docKey => rebuildRuleCache.GetCompiledAsync(
                                ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Graph,
                                targetKbId,
                                docKey,
                                "jieba",
                                cts.Token).GetAwaiter().GetResult()
                            : null);

                    if (kbLevelRules != null)
                    {
                        await lease.Store.GraphStore.ReplayManualOverridesAsync(kbLevelRules, cts.Token);
                    }
                    var entityStatus = await lease.Store.GetEntityExtractionStatusAsync(cts.Token);
                    await lease.Store.MarkEntityExtractionCompletedAsync(entityStatus.ContentGeneration, cts.Token);
                    var kbSnap = _buildStateMachine.GetSnapshot();
                    rebuilt += kbSnap.ProcessedFiles - kbSnap.FailedFiles;
                    failed += kbSnap.FailedFiles;
                    _logger.LogInformation(
                        "知识库图谱独立重建完成: KbId={KbId}, rebuilt={Rebuilt}, failed={Failed}, docsPerSec={DocsPerSec}, charsPerSec={CharsPerSec}, nerMs={NerMs}, dbMs={DbMs}",
                        targetKbId, kbSnap.ProcessedFiles - kbSnap.FailedFiles, kbSnap.FailedFiles, kbSnap.DocsPerSecond, kbSnap.CharsPerSecond, kbSnap.NerMs, kbSnap.DbWriteMs);
                  }

                  sw.Stop();
                  if (cts.Token.IsCancellationRequested)
                  {
                      _buildStateMachine.Cancel();
                      job = job with { Status = JobStatus.Cancelled, FinishedAt = DateTime.UtcNow };
                      if (_catalogStore != null) await _catalogStore.SaveJobAsync(job);
                      await PublishJobEventAsync("IndexCompleted", jobId, rebuilt, rebuilt, "知识图谱重建已取消", 100);
                      await PublishJobEventAsync("ReindexJobCompleted", jobId, rebuilt, rebuilt, "知识图谱重建已取消", 100);
                  }
                  else
                  {
                      _buildStateMachine.Complete();
                      var finalSnap = _buildStateMachine.GetSnapshot();
                      job = job with { Status = JobStatus.Succeeded, TotalUnits = rebuilt + failed, ProcessedUnits = rebuilt, FinishedAt = DateTime.UtcNow };
                      if (_catalogStore != null) await _catalogStore.SaveJobAsync(job);
                      var doneMsg = $"知识图谱重建完成（共 {rebuilt} 篇，{finalSnap.DocsPerSecond:F1} 篇/秒）";
                      await PublishJobEventAsync("IndexCompleted", jobId, rebuilt, rebuilt + failed, doneMsg, 100);
                      await PublishJobEventAsync("ReindexJobCompleted", jobId, rebuilt, rebuilt + failed, doneMsg, 100);
                  }
                  return;
                }

                // 回退到旧全局重建
                if (_vectorStore == null || LegacyGraphUnavailable())
                {
                    _logger.LogWarning("图谱重建被中止：未配置旧存储或图谱处于不可用状态");
                    return;
                }

                var config = _configManager.Load();
                var enabledSources = config.Sources
                    .Where(s => s.Enabled)
                    .Select(s => s.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var files = (await _vectorStore.GetAllFilesAsync())
                    .Where(f => enabledSources.Contains(f.Source))
                    .ToList();

                var filenameMap = GraphFilenameMapper.BuildFilenameMap(files);
                Func<string, string?> resolver = shortId =>
                    filenameMap.TryGetValue(shortId, out var full) ? full : null;

                var fileIds = files.Select(f => f.Id).ToList();
                var chunksByFileId = (await _vectorStore.GetChunksByFileIdsAsync(fileIds))
                    .GroupBy(c => c.FileId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                await _graphStore.ClearAllAsync();

                foreach (var file in files)
                {
                    try
                    {
                        if (!System.IO.File.Exists(file.Path)) continue;
                        var content = await System.IO.File.ReadAllTextAsync(file.Path);
                        var chunks = chunksByFileId.GetValueOrDefault(file.Id, new List<ChunkRecord>());
                        await _graphIndexingService.UpdateGraphAsync(file, content, chunks, default, resolver);
                        rebuilt++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        _logger.LogWarning(ex, "图谱重建单文件失败: {Path}", file.Path);
                    }

                    await Task.Yield();
                }

                sw.Stop();
                _logger.LogInformation(
                    "图谱独立重建完成: rebuilt={Rebuilt}, failed={Failed}, elapsed={Elapsed}ms",
                    rebuilt, failed, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "图谱重建失败");
                job = job with { Status = JobStatus.Failed, ErrorMessage = ex.Message, FinishedAt = DateTime.UtcNow };
                if (_catalogStore != null) await _catalogStore.SaveJobAsync(job);
                await PublishJobEventAsync("IndexCompleted", jobId, 0, 0, $"知识图谱重建失败: {ex.Message}", 0);
                await PublishJobEventAsync("ReindexJobCompleted", jobId, 0, 0, $"知识图谱重建失败: {ex.Message}", 0);
            }
            finally
            {
                _jobCoordinator?.Unregister(jobId);
                cts.Dispose();
                foreach (var id in scope.Ids)
                {
                    _rebuildingByKb.TryRemove(id, out _);
                    InvalidateEntitySummaryCache(id);
                }
                if (scope.Ids.Count == 0) InvalidateEntitySummaryCache();
                _rebuildLock.Release();
            }
        });

        return Accepted(new
        {
            jobId = jobId,
            message = scope.IsAll
                ? $"图谱重建已在后台启动（{scope.Ids.Count} 个知识库）"
                : "图谱重建已在后台启动",
            scope = scope.KindText,
            strategy = entityStrategy.StrategyName,
            tier = tierKey,
            knowledgeBaseIds = scope.Ids
        });
    }

    private async Task PublishJobEventAsync(string eventName, string jobId, int processed, int total, string message, int percent)
    {
        if (_eventPublisher == null) return;
        try
        {
            var payload = new
            {
                jobId,
                status = percent >= 100 ? "Completed" : "Running",
                phase = "Building",
                processedFiles = processed,
                totalFiles = total,
                progressPercent = percent,
                percent = (double)percent,
                message,
                currentFile = message
            };
            await _eventPublisher.PublishAsync(eventName, payload);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "发布图谱作业事件失败（可忽略）: {Msg}", ex.Message);
        }
    }

    /// <summary>获取图谱重建状态（逐库 + 实时吞吐遥测）</summary>
    [RequireScope("index:read", "Read")]
    [HttpGet("rebuild/status")]
    public ActionResult<object> GetRebuildStatus()
        => Ok(new
        {
            isRebuilding = !_rebuildingByKb.IsEmpty,
            buildingKbs = _rebuildingByKb.Keys.ToArray(),
            telemetry = _buildStateMachine.GetSnapshot()
        });

    /// <summary>获取可视化关系图谱裁剪视图（支持知识库、文档、路径前缀、类型、章节、孤立点与度数 Top-N 过滤）</summary>
    [HttpGet("view")]
    public async Task<IActionResult> GetGraphView(
        [FromQuery] string? kbId = null,
        [FromQuery] string? documentId = null,
        [FromQuery] string? pathPrefix = null,
        [FromQuery] string? types = null,
        [FromQuery] bool includeHeadings = false,
        [FromQuery] bool includeOrphans = false,
        [FromQuery] int maxNodes = 800,
        CancellationToken ct = default)
    {
        var typeArr = string.IsNullOrWhiteSpace(types)
            ? null
            : types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var filter = new GraphViewFilter(
            DocumentId: documentId,
            PathPrefix: pathPrefix,
            Types: typeArr,
            IncludeHeadings: includeHeadings,
            IncludeOrphans: includeOrphans,
            MaxNodes: maxNodes);

        if (_kbStorageManager != null && _catalogStore != null)
        {
            var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
            if (scopeErr != null) return scopeErr;
            if (!scope!.IsAll && scope.Ids.Count == 1)
            {
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(scope.Ids[0], StorageAccess.ReadOnly);
                var result = await lease.Store.GraphStore.GetGraphViewAsync(filter, ct);
                return Ok(new
                {
                    nodes = result.Nodes,
                    edges = result.Edges,
                    totalMatchingNodes = result.TotalMatchingNodes,
                    truncated = result.Truncated,
                    scope = scope.KindText,
                    knowledgeBaseIds = scope.Ids
                });
            }

            if (scope.Ids.Count > 0)
            {
                var nodeMap = new Dictionary<string, GraphViewNode>(StringComparer.Ordinal);
                var edgeSet = new HashSet<(string From, string To, string Type)>();
                var mergedEdges = new List<GraphEdge>();
                int totalMatching = 0;

                foreach (var targetKbId in scope.Ids)
                {
                    await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadOnly);
                    var part = await lease.Store.GraphStore.GetGraphViewAsync(filter, ct);
                    totalMatching += part.TotalMatchingNodes;
                    foreach (var n in part.Nodes)
                    {
                        if (nodeMap.TryGetValue(n.Id, out var prev))
                        {
                            nodeMap[n.Id] = prev with { Degree = prev.Degree + n.Degree };
                        }
                        else
                        {
                            nodeMap[n.Id] = n;
                        }
                    }
                    foreach (var e in part.Edges)
                    {
                        if (edgeSet.Add((e.FromId, e.ToId, e.Type)))
                        {
                            mergedEdges.Add(e);
                        }
                    }
                }

                int cap = Math.Clamp(maxNodes, 50, 15000);
                var topNodes = nodeMap.Values
                    .OrderByDescending(n => n.Id == documentId ? int.MaxValue : n.Degree)
                    .Take(cap)
                    .ToList();
                var topSet = topNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
                var filteredEdges = mergedEdges
                    .Where(e => topSet.Contains(e.FromId) && topSet.Contains(e.ToId))
                    .ToList();

                return Ok(new
                {
                    nodes = topNodes,
                    edges = filteredEdges,
                    totalMatchingNodes = totalMatching,
                    truncated = nodeMap.Count > cap || totalMatching > topNodes.Count,
                    scope = scope.KindText,
                    knowledgeBaseIds = scope.Ids
                });
            }
        }

        if (LegacyGraphUnavailable())
        {
            return Ok(new { nodes = Array.Empty<object>(), edges = Array.Empty<object>(), totalMatchingNodes = 0, truncated = false });
        }

        var legacyResult = await _graphStore.GetGraphViewAsync(filter, ct);
        return Ok(new
        {
            nodes = legacyResult.Nodes,
            edges = legacyResult.Edges,
            totalMatchingNodes = legacyResult.TotalMatchingNodes,
            truncated = legacyResult.Truncated
        });
    }

    [HttpGet("node")]
    public async Task<ActionResult<GraphNode>> GetNode([FromQuery] string nodeId, [FromQuery] string? kbId = null)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return BadRequest(new { error = "nodeId 不能为空" });

        var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
        if (scopeErr != null) return scopeErr!;

        if (_kbStorageManager != null && scope.Ids.Count > 0)
        {
            // 全量作用域下逐库查找，返回第一个命中的节点（并标注所属库）。
            foreach (var targetKbId in scope.Ids)
            {
                if (!await _kbStorageManager.ExistsAsync(targetKbId)) continue;
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadOnly);
                var found = await lease.Store.GraphStore.GetNodeAsync(nodeId);
                if (found is null) continue;
                found.Metadata ??= new Dictionary<string, string>();
                found.Metadata["knowledgeBaseId"] = targetKbId;
                return Ok(found);
            }
            return NotFound(new { error = $"节点不存在: {nodeId}" });
        }

        if (LegacyGraphUnavailable()) return Conflict(new { error = "词法索引模式下旧知识图谱可能过期，暂不可用" });
        var legacyNode = await _graphStore.GetNodeAsync(nodeId);
        if (legacyNode == null) return NotFound(new { error = $"节点不存在: {nodeId}" });
        return Ok(legacyNode);
    }

    [HttpGet("neighbors")]
    public async Task<ActionResult<GraphTraversalResult>> GetNeighbors(
        [FromQuery] string nodeId,
        [FromQuery] int depth = 1,
        [FromQuery] string? edgeTypes = null,
        [FromQuery] string? kbId = null)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return BadRequest(new { error = "nodeId 不能为空" });

        depth = Math.Clamp(depth, 1, 3);
        var types = edgeTypes?.Split(',', StringSplitOptions.RemoveEmptyEntries);

        var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
        if (scopeErr != null) return scopeErr!;

        if (_kbStorageManager != null && scope.Ids.Count > 0)
        {
            var merged = new GraphTraversalResult { RootId = nodeId, Depth = depth };
            var seenNodes = new HashSet<string>(StringComparer.Ordinal);
            var seenEdges = new HashSet<string>(StringComparer.Ordinal);
            var nodeKb = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var id in scope.Ids)
            {
                if (!await _kbStorageManager.ExistsAsync(id)) continue;
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                var result = await lease.Store.GraphStore.GetNeighborsAsync(nodeId, depth, types);
                foreach (var n in result.Nodes)
                {
                    if (!seenNodes.Add(n.Id)) continue;
                    // 节点同名可能来自不同库：记录归属，避免「找到了但不知道在哪个库」。
                    n.Metadata ??= new Dictionary<string, string>();
                    n.Metadata["knowledgeBaseId"] = id;
                    nodeKb[n.Id] = id;
                    merged.Nodes.Add(n);
                }
                foreach (var e in result.Edges)
                {
                    var key = $"{nodeKb.GetValueOrDefault(e.FromId, id)}>{e.ToId}>{e.Type}";
                    if (seenEdges.Add(key)) merged.Edges.Add(e);
                }
                // 单库时保留原 RootId 语义；全量时 root 可能只存在于某一个库，取第一个命中即可。
                if (!string.IsNullOrEmpty(result.RootId) && string.IsNullOrEmpty(merged.RootId))
                    merged.RootId = result.RootId;
                if (result.Nodes.Count > 0 && !string.IsNullOrWhiteSpace(kbId))
                    break;
            }
            merged.RootId = nodeId;
            return Ok(merged);
        }

        if (LegacyGraphUnavailable()) return Conflict(new { error = "词法索引模式下旧知识图谱可能过期，暂不可用" });
        var legacyResult = await _graphStore.GetNeighborsAsync(nodeId, depth, types);
        return Ok(legacyResult);
    }

    [HttpGet("search")]
    public async Task<ActionResult<List<GraphNode>>> Search(
        [FromQuery] string q,
        [FromQuery] int limit = 10,
        [FromQuery] string? kbId = null)
    {
        if (string.IsNullOrWhiteSpace(q))
            return BadRequest(new { error = "查询不能为空" });

        limit = Math.Clamp(limit, 1, 50);

        var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
        if (scopeErr != null) return scopeErr!;

        if (_kbStorageManager != null && scope.Ids.Count > 0)
        {
            // 逐个库查询后按 nodeId 去重（同名节点在不同库是不同实体，用 (kbId,nodeId) 区分）。
            var mergedList = new List<GraphNode>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in scope.Ids)
            {
                if (!await _kbStorageManager.ExistsAsync(id)) continue;
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                foreach (var n in await lease.Store.GraphStore.SearchNodesAsync(q, limit))
                {
                    if (!seen.Add($"{id}::{n.Id}")) continue;
                    n.Metadata ??= new Dictionary<string, string>();
                    n.Metadata["knowledgeBaseId"] = id;
                    mergedList.Add(n);
                    if (mergedList.Count >= limit) break;
                }
                if (mergedList.Count >= limit) break;
            }
            return Ok(mergedList);
        }

        if (LegacyGraphUnavailable()) return Conflict(new { error = "词法索引模式下旧知识图谱可能过期，暂不可用" });
        var legacyNodes = await _graphStore.SearchNodesAsync(q, limit);
        return Ok(legacyNodes);
    }

    /// <summary>
    /// 轻量聚合单个实体的图谱关联摘要（供阅读器悬浮卡片单次直查，替代 search + neighbors 瀑布流）。
    /// </summary>
    [HttpGet("entity-summary")]
    public async Task<IActionResult> GetEntitySummary(
        [FromQuery] string? nodeId = null,
        [FromQuery] string? name = null,
        [FromQuery] string? kbId = null,
        [FromQuery] int relatedLimit = 6,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nodeId) && string.IsNullOrWhiteSpace(name))
            return BadRequest(new { error = "nodeId 与 name 不能同时为空" });

        relatedLimit = Math.Clamp(relatedLimit, 1, 20);
        var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
        if (scopeErr != null) return scopeErr!;

        var scopeKey = string.IsNullOrWhiteSpace(kbId) ? "*" : kbId.Trim();
        var cacheKey = $"{scopeKey}::{nodeId ?? ""}::{name ?? ""}::{relatedLimit}";
        var now = DateTimeOffset.UtcNow;
        if (_entitySummaryCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
        {
            if (cached.Summary == null)
                return Ok(new { found = false, kbId = (string?)null, nodeId, name, docCount = 0, chapterCount = 0, relatedEntities = Array.Empty<GraphRelatedEntitySummary>() });

            return Ok(new
            {
                found = true,
                kbId = cached.Summary.NodeId == nodeId ? scopeKey : (string?)null,
                nodeId = cached.Summary.NodeId,
                name = cached.Summary.Name,
                type = cached.Summary.Type,
                docCount = cached.Summary.DocCount,
                chapterCount = cached.Summary.ChapterCount,
                relatedEntities = cached.Summary.RelatedEntities
            });
        }

        GraphEntitySummary? summary = null;
        string? matchedKbId = null;

        if (_kbStorageManager != null && scope.Ids.Count > 0)
        {
            foreach (var id in scope.Ids)
            {
                if (!await _kbStorageManager.ExistsAsync(id)) continue;
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(id, StorageAccess.ReadOnly, ct);
                summary = await lease.Store.GraphStore.GetEntitySummaryAsync(nodeId, name, relatedLimit, ct);
                if (summary != null)
                {
                    matchedKbId = id;
                    break;
                }
            }
        }
        else if (!LegacyGraphUnavailable())
        {
            summary = await _graphStore.GetEntitySummaryAsync(nodeId, name, relatedLimit, ct);
        }

        if (_entitySummaryCache.Count > 2048) _entitySummaryCache.Clear();
        _entitySummaryCache[cacheKey] = (now + EntitySummaryCacheTtl, summary);

        if (summary == null)
        {
            return Ok(new
            {
                found = false,
                kbId = matchedKbId,
                nodeId,
                name,
                docCount = 0,
                chapterCount = 0,
                relatedEntities = Array.Empty<GraphRelatedEntitySummary>()
            });
        }

        return Ok(new
        {
            found = true,
            kbId = matchedKbId,
            nodeId = summary.NodeId,
            name = summary.Name,
            type = summary.Type,
            docCount = summary.DocCount,
            chapterCount = summary.ChapterCount,
            relatedEntities = summary.RelatedEntities
        });
    }

    [HttpPost("subgraph")]
    public async Task<ActionResult<GraphTraversalResult>> GetSubgraph([FromBody] SubgraphRequest request, [FromQuery] string? kbId = null)
    {
        if (request.RootIds == null || request.RootIds.Count == 0)
            return BadRequest(new { error = "rootIds 不能为空" });

        var depth = Math.Clamp(request.Depth, 1, 3);
        var mergedResult = new GraphTraversalResult { Depth = depth };
        var seenNodes = new HashSet<string>();
        var seenEdges = new HashSet<string>();

        var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId ?? request.KnowledgeBaseId);
        if (scopeErr != null) return scopeErr!;

        if (_kbStorageManager != null && scope.Ids.Count > 0)
        {
            foreach (var targetKbId in scope.Ids)
            {
                if (!await _kbStorageManager.ExistsAsync(targetKbId)) continue;
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadOnly);
                foreach (var id in request.RootIds.Distinct())
                {
                    var sub = await lease.Store.GraphStore.GetNeighborsAsync(id, depth);
                    foreach (var n in sub.Nodes)
                    {
                        if (!seenNodes.Add($"{targetKbId}::{n.Id}")) continue;
                        n.Metadata ??= new Dictionary<string, string>();
                        n.Metadata["knowledgeBaseId"] = targetKbId;
                        mergedResult.Nodes.Add(n);
                    }
                    foreach (var e in sub.Edges)
                    {
                        var key = $"{targetKbId}::{e.FromId}>{e.ToId}>{e.Type}";
                        if (seenEdges.Add(key)) mergedResult.Edges.Add(e);
                    }
                }
            }
            return Ok(mergedResult);
        }

        if (LegacyGraphUnavailable()) return Conflict(new { error = "词法索引模式下旧知识图谱可能过期，暂不可用" });
        foreach (var id in request.RootIds.Distinct())
        {
            var sub = await _graphStore.GetNeighborsAsync(id, depth);
            foreach (var n in sub.Nodes)
                if (seenNodes.Add(n.Id)) mergedResult.Nodes.Add(n);
            foreach (var e in sub.Edges)
            {
                var key = $"{e.FromId}>{e.ToId}>{e.Type}";
                if (seenEdges.Add(key)) mergedResult.Edges.Add(e);
            }
        }

        return Ok(mergedResult);
    }

    [HttpGet("stats")]
    public async Task<ActionResult<GraphStatsEnvelope>> GetStats([FromQuery] string? kbId = null)
    {
        var (scope, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
        if (scopeErr != null) return scopeErr!;

        if (_kbStorageManager != null && scope.Ids.Count > 0)
        {
            var perKb = new List<GraphStatsPerKb>();
            var total = new GraphStats();

            foreach (var id in scope.Ids)
            {
                if (!await _kbStorageManager.ExistsAsync(id))
                    continue;

                await using var lease = await _kbStorageManager.AcquireLeaseAsync(id, StorageAccess.ReadOnly);
                var stats = await lease.Store.GraphStore.GetStatsAsync();
                perKb.Add(new GraphStatsPerKb(id, stats.NodeCount, stats.DocCount, stats.TagCount,
                    stats.HeadingCount, stats.ExternalCount, stats.EdgeCount));

                total.NodeCount += stats.NodeCount;
                total.DocCount += stats.DocCount;
                total.TagCount += stats.TagCount;
                total.HeadingCount += stats.HeadingCount;
                total.ExternalCount += stats.ExternalCount;
                total.EdgeCount += stats.EdgeCount;
            }

            return Ok(Wrap(scope, total, perKb));
        }

        if (LegacyGraphUnavailable()) return Conflict(new { error = "词法索引模式下旧知识图谱可能过期，暂不可用" });
        var legacyStats = await _graphStore.GetStatsAsync();
        return Ok(Wrap(scope, legacyStats, new List<GraphStatsPerKb>()));
    }

    /// <summary>
    /// 统一响应信封：聚合值 + 作用域 + 逐库明细。
    /// 只回一个裸数字时，调用方无法判断它是「某个库」还是「全部库之和」——这正是本次缺陷。
    /// </summary>
    private static GraphStatsEnvelope Wrap(KnowledgeBaseScope scope, GraphStats stats, List<GraphStatsPerKb> perKb) =>
        new(scope.KindText, scope.Ids, scope.RequestedRaw,
            stats.NodeCount, stats.DocCount, stats.TagCount, stats.HeadingCount,
            stats.ExternalCount, stats.EdgeCount, perKb);

    private bool LegacyGraphUnavailable()
    {
        var config = _configManager.Load();
        return !config.Indexing.EmbeddingEnabled || config.Search.EnableLexical ||
            LexicalIndexCoordinator.HasPersistedStaleVectors(Path.Combine(config.DataPath ?? "data", "vectors.db"));
    }

    /// <summary>
    /// 人工干预（节点/边增删）必须落到「一个具体的库」：全量作用域对写入没有意义。
    /// 返回 400 语义一致的错误（scope_required）。
    /// </summary>
    private async Task<(string? KbId, IActionResult? Error)> ResolveWriteKbAsync(string? kbId, CancellationToken ct)
    {
        try
        {
            var scope = await KnowledgeBaseScopeResolver.ResolveWriteAsync(_catalogStore, kbId, ct);
            if (scope.IsAll)
            {
                return (null, BadRequest(new
                {
                    error = "人工干预（节点/关系增删）必须指定具体知识库（kbId），不接受 __all__",
                    errorCode = "scope_required"
                }));
            }
            return (scope.Ids[0], null);
        }
        catch (KnowledgeBaseScopeRequiredException ex)
        {
            return (null, BadRequest(new { error = ex.Message, errorCode = "scope_required" }));
        }
        catch (KnowledgeBaseScopeNotFoundException ex)
        {
            return (null, NotFound(new { error = ex.Message, errorCode = "knowledge_base_not_found" }));
        }
    }

    // ==================== 实体与关系人工干预 CRUD ====================
    [RequireScope("index:write", "Execute")]
    [HttpPost("nodes")]
    public async Task<IActionResult> CreateOrUpdateNode(
        [FromBody] CreateOrUpdateGraphNodeDto request,
        [FromQuery] string? kbId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request?.Id))
            return BadRequest(new { error = "节点 Id 不能为空" });

        var (targetKbId, scopeError) = await ResolveWriteKbAsync(kbId, ct);
        if (scopeError != null) return scopeError;

        var meta = request.Metadata != null
            ? new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        meta["origin"] = "manual";

        var node = new GraphNode
        {
            Id = request.Id.Trim(),
            Title = string.IsNullOrWhiteSpace(request.Title) ? request.Id.Trim() : request.Title.Trim(),
            Type = string.IsNullOrWhiteSpace(request.Type) ? "entity" : request.Type.Trim(),
            Metadata = meta
        };

        if (!string.IsNullOrEmpty(targetKbId) && _kbStorageManager != null)
        {
            await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadWrite, ct);
            await lease.Store.GraphStore.UpsertNodeAsync(node, ct);
            InvalidateEntitySummaryCache(targetKbId);
            return Ok(node);
        }

        await _graphStore.UpsertNodeAsync(node, ct);
        InvalidateEntitySummaryCache();
        return Ok(node);
    }

    [RequireScope("index:write", "Execute")]
    [HttpPut("nodes/{nodeId}")]
    public async Task<IActionResult> UpdateNode(
        string nodeId,
        [FromBody] CreateOrUpdateGraphNodeDto request,
        [FromQuery] string? kbId = null,
        CancellationToken ct = default)
    {
        return await CreateOrUpdateNode(request with { Id = nodeId }, kbId, ct);
    }

    [RequireScope("index:write", "Dangerous")]
    [HttpDelete("nodes/{nodeId}")]
    public async Task<IActionResult> DeleteNode(
        string nodeId,
        [FromQuery] string? kbId = null,
        CancellationToken ct = default)
    {
        var (targetKbId, scopeError) = await ResolveWriteKbAsync(kbId, ct);
        if (scopeError != null) return scopeError;

        if (!string.IsNullOrEmpty(targetKbId) && _kbStorageManager != null)
        {
            await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadWrite, ct);
            await lease.Store.GraphStore.DeleteNodeAsync(nodeId, ct);
            InvalidateEntitySummaryCache(targetKbId);
            return NoContent();
        }

        await _graphStore.DeleteNodeAsync(nodeId, ct);
        InvalidateEntitySummaryCache();
        return NoContent();
    }

    [RequireScope("index:write", "Execute")]
    [HttpPost("edges")]
    public async Task<IActionResult> CreateEdge(
        [FromBody] CreateOrDeleteGraphEdgeDto request,
        [FromQuery] string? kbId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request?.FromId) || string.IsNullOrWhiteSpace(request?.ToId))
            return BadRequest(new { error = "FromId 与 ToId 不能为空" });

        var edge = new GraphEdge
        {
            FromId = request.FromId.Trim(),
            ToId = request.ToId.Trim(),
            Type = string.IsNullOrWhiteSpace(request.Type) ? "related" : request.Type.Trim(),
            LineNumber = request.LineNumber,
            Origin = "manual"
        };

        var (targetKbId, scopeError) = await ResolveWriteKbAsync(kbId, ct);
        if (scopeError != null) return scopeError;

        if (!string.IsNullOrEmpty(targetKbId) && _kbStorageManager != null)
        {
            await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadWrite, ct);
            await lease.Store.GraphStore.UpsertEdgesAsync(new[] { edge }, ct);
            InvalidateEntitySummaryCache(targetKbId);
            return Ok(edge);
        }

        await _graphStore.UpsertEdgesAsync(new[] { edge }, ct);
        InvalidateEntitySummaryCache();
        return Ok(edge);
    }

    [RequireScope("index:write", "Dangerous")]
    [HttpDelete("edges")]
    public async Task<IActionResult> DeleteEdge(
        [FromQuery] string fromId,
        [FromQuery] string toId,
        [FromQuery] string? type = null,
        [FromQuery] string? kbId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fromId) || string.IsNullOrWhiteSpace(toId))
            return BadRequest(new { error = "fromId 与 toId 不能为空" });

        var edgeType = string.IsNullOrWhiteSpace(type) ? "related" : type.Trim();
        var (targetKbId, scopeError) = await ResolveWriteKbAsync(kbId, ct);
        if (scopeError != null) return scopeError;

        if (!string.IsNullOrEmpty(targetKbId) && _kbStorageManager != null)
        {
            await using var lease = await _kbStorageManager.AcquireLeaseAsync(targetKbId, StorageAccess.ReadWrite, ct);
            var ok = await lease.Store.GraphStore.DeleteEdgeAsync(fromId, toId, edgeType, ct);
            InvalidateEntitySummaryCache(targetKbId);
            return Ok(new { success = ok });
        }

        var legacyOk = await _graphStore.DeleteEdgeAsync(fromId, toId, edgeType, ct);
        InvalidateEntitySummaryCache();
        return Ok(new { success = legacyOk });
    }

    /// <summary>
    /// 获取指定文档的命名实体列表（人名/地名/机构/术语）。
    /// 优先从知识图谱读取已索引实体；若图谱尚未构建该文档实体，则对文件实时运行轻量 Jieba NER 抽取兜底。
    /// </summary>
    [HttpGet("document-entities")]
    public async Task<IActionResult> GetDocumentEntities(
        [FromQuery] string path,
        [FromQuery] string? kbId = null,
        [FromQuery] int limit = 80,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "path 不能为空" });

        if (!string.IsNullOrWhiteSpace(kbId))
        {
            var (_, scopeErr) = await ResolveAuthorizedReadScopeAsync(kbId);
            if (scopeErr != null) return scopeErr;
        }

        limit = Math.Clamp(limit, 1, 200);
        var normPath = path.Replace('\\', '/');
        var normalizedNodeId = normPath.TrimStart('/');
        var entities = new List<DocumentEntityDto>();

        // 若 kbId 未传，则通过 CatalogStore 反查文件所属知识库，并提取连接器相对 SourceKey（图谱节点 ID 为相对路径/文件名）
        string? resolvedKbId = kbId;
        string? relativeNodeId = null;
        if (_catalogStore != null)
        {
            var kbs = string.IsNullOrWhiteSpace(resolvedKbId)
                ? await _catalogStore.ListKnowledgeBasesAsync(ct)
                : Array.Empty<KnowledgeBaseDefinition>();
            var candidateKbIds = !string.IsNullOrWhiteSpace(resolvedKbId)
                ? new[] { resolvedKbId }
                : kbs.Select(k => k.Id).ToArray();

            foreach (var cid in candidateKbIds)
            {
                var conns = await _catalogStore.GetConnectorsByKnowledgeBaseAsync(cid, ct);
                foreach (var c in conns)
                {
                    if (string.IsNullOrWhiteSpace(c.TargetPath)) continue;
                    var prefix = c.TargetPath.Replace('\\', '/').TrimEnd('/');
                    if (normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedKbId ??= cid;
                        var rel = normPath[prefix.Length..].TrimStart('/');
                        if (!string.IsNullOrWhiteSpace(rel))
                            relativeNodeId = rel;
                        break;
                    }
                }
                if (relativeNodeId != null) break;
            }
        }

        var candidateNodeIds = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(relativeNodeId)) candidateNodeIds.Add(relativeNodeId);
        candidateNodeIds.Add(normalizedNodeId);
        var fileNameOnly = Path.GetFileName(normPath);
        if (!string.IsNullOrWhiteSpace(fileNameOnly) &&
            !candidateNodeIds.Contains(fileNameOnly, StringComparer.OrdinalIgnoreCase))
        {
            candidateNodeIds.Add(fileNameOnly);
        }

        var ruleCache = _compiledRuleCache ?? _serviceProvider?.GetService<ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledRuleCache>();
        var readerRules = ruleCache != null
            ? await ruleCache.GetCompiledAsync(
                ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Reader,
                resolvedKbId,
                path,
                "jieba",
                ct)
            : null;

        try
        {
            async Task PopulateFromStoreAsync(IGraphStore store, string? storeKbId)
            {
                foreach (var nodeKey in candidateNodeIds)
                {
                    var traversal = await store.GetNeighborsAsync(nodeKey, depth: 1, ct: ct);
                    var matchedNodes = traversal.Nodes
                        .Where(n => n.Type is "person" or "location" or "org" or "term")
                        .ToList();
                    if (matchedNodes.Count == 0) continue;

                    var summaries = await store.GetEntitySummariesBatchAsync(
                        matchedNodes.Select(n => n.Id).Take(limit),
                        relatedLimit: 6,
                        ct: ct);

                    foreach (var n in matchedNodes)
                    {
                        summaries.TryGetValue(n.Id, out var summary);
                        entities.Add(new DocumentEntityDto(
                            n.Title,
                            n.Type.ToUpperInvariant(),
                            n.ChunkIds?.Count ?? 1,
                            $"知识图谱实体 ({n.Type})",
                            NodeId: n.Id,
                            KbId: storeKbId,
                            DocCount: summary?.DocCount ?? 0,
                            ChapterCount: summary?.ChapterCount ?? 0,
                            RelatedEntities: summary?.RelatedEntities));
                    }
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(resolvedKbId) && _kbStorageManager != null)
            {
                await using var lease = await _kbStorageManager.AcquireLeaseAsync(resolvedKbId, StorageAccess.ReadOnly, ct);
                await PopulateFromStoreAsync(lease.Store.GraphStore, resolvedKbId);
            }
            else
            {
                await PopulateFromStoreAsync(_graphStore, resolvedKbId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "从图谱读取文档实体失败，将回退至实时 NER");
        }

        // 若图谱中尚无该文档实体，且本地文件可读，实时运行轻量 NER 兜底
        if (entities.Count == 0 && System.IO.File.Exists(path))
        {
            try
            {
                const int maxFallbackBytes = 96 * 1024;
                var fileInfo = new FileInfo(path);
                string sampleText;
                if (fileInfo.Length <= maxFallbackBytes)
                {
                    sampleText = await TextEncodingAdapter.ReadAllTextWithAutoEncodingAsync(path, ct);
                }
                else
                {
                    await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var buf = new byte[maxFallbackBytes];
                    int read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                    sampleText = TextEncodingAdapter.DetectAndDecode(buf.AsSpan(0, read));
                }

                var rawOut = _fallbackNerExtractor.ExtractDetailed(sampleText, maxEntities: limit, minFrequency: 2);
                var curated = readerRules != null ? EntityNerExtractor.ApplyCurationRules(rawOut, readerRules) : rawOut;
                foreach (var ent in curated.Entities)
                {
                    entities.Add(new DocumentEntityDto(
                        ent.Name,
                        ent.Type.ToUpperInvariant(),
                        ent.Frequency,
                        $"文档内出现 {ent.Frequency} 次"));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "实时 NER 抽取失败: {Path}", path);
            }
        }
        else if (readerRules != null && entities.Count > 0)
        {
            // 对图谱返回实体也统一执行停用词剔除、别名归并、类型修正与白名单置顶
            var merged = new Dictionary<string, DocumentEntityDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var ent in entities)
            {
                if (readerRules.Stopwords.Contains(ent.Name)) continue;
                var name = readerRules.Aliases.GetValueOrDefault(ent.Name) ?? ent.Name;
                if (readerRules.Stopwords.Contains(name)) continue;
                var type = (readerRules.TypeOverrides.GetValueOrDefault(name) ?? ent.Type).ToUpperInvariant();
                merged[name] = merged.TryGetValue(name, out var prev)
                    ? prev with { Frequency = prev.Frequency + ent.Frequency }
                    : ent with { Name = name, Type = type };
            }
            foreach (var wl in readerRules.Whitelist)
            {
                if (!readerRules.Stopwords.Contains(wl.Key) && !merged.ContainsKey(wl.Key))
                    merged[wl.Key] = new DocumentEntityDto(wl.Key, wl.Value.ToUpperInvariant(), 1, "固化白名单实体");
            }
            entities = merged.Values.ToList();
        }

        // 将 whitelist / no_split 固化实体置顶保留，不被 Take(limit) 截断挤掉
        var orderedEntities = readerRules != null
            ? entities
                .OrderByDescending(e => readerRules.Whitelist.ContainsKey(e.Name) || readerRules.NoSplitTerms.Contains(e.Name))
                .ThenByDescending(e => e.Frequency)
                .Take(limit)
                .ToList()
            : entities.Take(limit).ToList();

        return Ok(new
        {
            path,
            kbId = resolvedKbId,
            count = orderedEntities.Count,
            entities = orderedEntities
        });
    }

    /// <summary>
    /// 构图策略沙箱对比测试：纯内存运行 exact / balanced / fast，不写入正式图谱库。
    /// </summary>
    [HttpPost("benchmark")]
    [RequireScope("search:benchmark", "Execute")]
    public async Task<IActionResult> BenchmarkStrategies([FromBody] GraphBenchmarkRequest req, CancellationToken ct)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.KbId) || string.IsNullOrWhiteSpace(req.DocumentId))
            return BadRequest(new { error = "请指定有效的知识库与测试文档" });

        if (_catalogStore == null)
            return BadRequest(new { error = "知识库目录服务不可用" });

        KnowledgeBaseScope scope;
        try
        {
            scope = await KnowledgeBaseScopeResolver.ResolveWriteAsync(_catalogStore, req.KbId);
        }
        catch (KnowledgeBaseScopeRequiredException ex)
        {
            return BadRequest(new { error = ex.Message, errorCode = "scope_required" });
        }
        catch (KnowledgeBaseScopeNotFoundException ex)
        {
            return NotFound(new { error = ex.Message, errorCode = "knowledge_base_not_found" });
        }

        var targetKbId = scope.Ids.FirstOrDefault();
        if (string.IsNullOrEmpty(targetKbId))
            return BadRequest(new { error = "请先选择具体物理知识库" });

        GraphBuildSourceItem? matchedItem = null;
        var connectors = await _catalogStore.GetConnectorsByKnowledgeBaseAsync(targetKbId);
        foreach (var connDef in connectors)
        {
            IDataConnector? connector = null;
            if (string.Equals(connDef.Kind, "Folder", StringComparison.OrdinalIgnoreCase) && Directory.Exists(connDef.TargetPath))
                connector = new LocalFolderConnector(connDef.Id, connDef.KnowledgeBaseId, connDef.TargetPath, connDef.FilePattern);
            else if ((string.Equals(connDef.Kind, "SingleFile", StringComparison.OrdinalIgnoreCase) || string.Equals(connDef.Kind, "File", StringComparison.OrdinalIgnoreCase)) && System.IO.File.Exists(connDef.TargetPath))
                connector = new SingleFileConnector(connDef.Id, connDef.KnowledgeBaseId, connDef.TargetPath);

            if (connector == null) continue;
            var adapter = new ConnectorGraphSourceAdapter(connector);
            var items = await adapter.EnumerateAsync(ct);
            matchedItem = items.FirstOrDefault(it =>
                string.Equals(it.SourceKey, req.DocumentId, StringComparison.Ordinal) ||
                string.Equals(it.SourceKey, req.DocumentId, StringComparison.OrdinalIgnoreCase));
            if (matchedItem != null) break;
        }

        if (matchedItem == null)
            return NotFound(new { error = $"未在知识库 {targetKbId} 中找到文档：{req.DocumentId}" });

        var extractSw = Stopwatch.StartNew();
        string content;
        await using (var stream = await matchedItem.OpenStreamAsync(ct))
        {
            var docRouter = DocumentExtractorRouter.CreateDefault();
            var extractRes = await docRouter.ExtractAsync(stream, matchedItem.SourceKey, null, ct);
            if (extractRes.Status != DocumentParseStatus.Success || string.IsNullOrWhiteSpace(extractRes.ExtractedText))
                return BadRequest(new { error = $"文档解析失败或内容为空：{extractRes.Status}" });
            content = extractRes.ExtractedText;
        }
        extractSw.Stop();

        var chapterStarts = GraphBuildPipeline.ExtractChapterStarts(matchedItem.SourceKey, content);
        int lineCount = 1;
        for (int i = 0; i < content.Length; i++) if (content[i] == '\n') lineCount++;

        var parsedTier = GraphQuotaPolicy.ParseTier(req.Tier);
        var tierKey = GraphQuotaPolicy.ToKey(parsedTier);
        var docProfile = GraphDocumentProfileDetector.Detect(matchedItem.SourceKey, content);
        int quotaLimit = GraphQuotaPolicy.ResolveMaxEntities(content.Length, parsedTier);

        var requestedKeys = (req.Strategies != null && req.Strategies.Length > 0)
            ? req.Strategies.Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList()
            : new List<string> { "exact", "balanced_plus", "balanced", "fast" };

        int innerWorkers = Math.Clamp(Environment.ProcessorCount, 2, 6);
        var rawRuns = new List<(string Key, string StrategyName, long NerMs, EntityExtractionOutput Output)>();

        // 严格串行运行各策略，避免 CPU 线程争抢导致耗时失真
        foreach (var key in requestedKeys)
        {
            ct.ThrowIfCancellationRequested();
            var strategy = GraphEntityStrategyFactory.Resolve(key);
            var sw = Stopwatch.StartNew();
            var output = strategy.ExtractWithOptions(
                content,
                new GraphExtractionOptions(matchedItem.SourceKey, parsedTier),
                minFrequency: 2,
                maxInnerWorkers: innerWorkers,
                chapterStarts: chapterStarts);
            sw.Stop();
            rawRuns.Add((key, strategy.StrategyName, Math.Max(1, sw.ElapsedMilliseconds), output));
        }

        var baseline = rawRuns.FirstOrDefault(r => r.Key == "exact");
        if (baseline.Output == null) baseline = rawRuns[0];
        var baselineSet = baseline.Output.Entities.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        double baselineMs = baseline.NerMs;

        var results = rawRuns.Select(r =>
        {
            var currentSet = r.Output.Entities.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            int hitCount = baselineSet.Count(n => currentSet.Contains(n));
            double recall = baselineSet.Count > 0 ? Math.Round(hitCount * 100.0 / baselineSet.Count, 1) : 100.0;
            var missed = baseline.Output.Entities
                .Where(e => !currentSet.Contains(e.Name))
                .Take(10)
                .Select(e => new { e.Name, e.Type, e.Frequency })
                .ToList();
            int chEdges = r.Output.ChapterEntities.Values.Sum(list => list.Count);
            long charsPerSec = r.NerMs > 0 ? (long)(content.Length * 1000.0 / r.NerMs) : content.Length;

            return new
            {
                strategy = r.Key,
                strategyName = r.StrategyName,
                nerMs = r.NerMs,
                speedupVsExact = Math.Round(baselineMs / r.NerMs, 2),
                charsPerSecond = charsPerSec,
                entityCount = r.Output.Entities.Count,
                cooccurrenceCount = r.Output.Cooccurrences.Count,
                chapterEdgeCount = chEdges,
                recallVsExact = recall,
                missedEntities = missed,
                topEntities = r.Output.Entities.Take(12).Select(e => new { e.Name, e.Type, e.Frequency }).ToList()
            };
        }).ToList();

        return Ok(new
        {
            kbId = targetKbId,
            documentId = matchedItem.SourceKey,
            title = Path.GetFileNameWithoutExtension(matchedItem.SourceKey),
            charCount = content.Length,
            lineCount,
            chapterCount = chapterStarts?.Length ?? 0,
            extractMs = extractSw.ElapsedMilliseconds,
            baselineStrategy = baseline.Key,
            tier = tierKey,
            quotaLimit,
            documentProfile = docProfile.ToString(),
            results
        });
    }
}

public sealed record GraphBenchmarkRequest(string KbId, string DocumentId, string[]? Strategies = null, string? Tier = "auto");

public sealed record DocumentEntityDto(
    string Name,
    string Type,
    int Frequency,
    string Description,
    string? NodeId = null,
    string? KbId = null,
    int DocCount = 0,
    int ChapterCount = 0,
    IReadOnlyList<GraphRelatedEntitySummary>? RelatedEntities = null);

public class SubgraphRequest
{
    public List<string> RootIds { get; set; } = new();
    public int Depth { get; set; } = 1;
    public string? KnowledgeBaseId { get; set; }
}

/// <summary>图谱统计信封：聚合值 + 作用域 + 逐库明细（让「全部」可被拆解核对）。</summary>
public sealed record GraphStatsEnvelope(
    string Scope,
    IReadOnlyList<string> KbIds,
    string? RequestedScope,
    int NodeCount,
    int DocCount,
    int TagCount,
    int HeadingCount,
    int ExternalCount,
    int EdgeCount,
    IReadOnlyList<GraphStatsPerKb> KnowledgeBases);

public sealed record GraphStatsPerKb(
    string KnowledgeBaseId, int NodeCount, int DocCount, int TagCount,
    int HeadingCount, int ExternalCount, int EdgeCount);

public sealed record CreateOrUpdateGraphNodeDto(string Id, string? Title, string? Type, Dictionary<string, string>? Metadata);
public sealed record CreateOrDeleteGraphEdgeDto(string FromId, string ToId, string? Type = "related", int LineNumber = 0);
