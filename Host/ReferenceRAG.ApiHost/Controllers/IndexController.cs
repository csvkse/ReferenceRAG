using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.Services;
using ReferenceRAG.Storage;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 索引统计与管理 — /api/index
/// 合并原 VectorIndexController（统计/重建/清理部分）、VectorsController、DashboardController。
/// </summary>
[ApiController]
[Route("api/index")]
[RequireScope("index:write", "Dangerous")]
public class IndexController : ControllerBase
{
    private readonly IVectorStore _vectorStore;
    private readonly Lazy<IEmbeddingService> _embeddingServiceLazy;
    private IEmbeddingService _embeddingService => _embeddingServiceLazy.Value;
    private readonly IBM25Store _bm25Store;
    private readonly IGraphStore _graphStore;
    private readonly IFileIndexPipeline _pipeline;
    private readonly IModelManager _modelManager;
    private readonly ConfigManager _configManager;
    private readonly IndexService _indexService;
    private readonly IQueryStatsService _queryStats;
    private readonly ILogger<IndexController> _logger;
    private readonly IServiceProvider? _serviceProvider;

    internal static Func<Task>? BeforePreCleanupHook { get; set; }

    public IndexController(
        IVectorStore vectorStore,
        IEmbeddingService embeddingService,
        IBM25Store bm25Store,
        IGraphStore graphStore,
        IFileIndexPipeline pipeline,
        IModelManager modelManager,
        ConfigManager configManager,
        IndexService indexService,
        IQueryStatsService queryStats,
        ILogger<IndexController> logger,
        IServiceProvider? serviceProvider = null)
    {
        _vectorStore = vectorStore;
        _embeddingServiceLazy = new Lazy<IEmbeddingService>(() => embeddingService);
        _bm25Store = bm25Store;
        _graphStore = graphStore;
        _pipeline = pipeline;
        _modelManager = modelManager;
        _configManager = configManager;
        _indexService = indexService;
        _queryStats = queryStats;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    [ActivatorUtilitiesConstructor]
    public IndexController(IVectorStore vectorStore, IBM25Store bm25Store, IGraphStore graphStore,
        IFileIndexPipeline pipeline, IModelManager modelManager, ConfigManager configManager,
        IndexService indexService, IQueryStatsService queryStats, ILogger<IndexController> logger,
        IServiceProvider serviceProvider)
    {
        _vectorStore = vectorStore;
        _embeddingServiceLazy = new Lazy<IEmbeddingService>(() => serviceProvider.GetRequiredService<IEmbeddingService>());
        _bm25Store = bm25Store;
        _graphStore = graphStore;
        _pipeline = pipeline;
        _modelManager = modelManager;
        _configManager = configManager;
        _indexService = indexService;
        _queryStats = queryStats;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    // ==================== 统计 ====================

    /// <summary>
    /// 综合统计：文件数、分块数、向量模型、源数量、平均查询时间。
    /// 合并原 /VectorIndex/summary + /Dashboard/stats。
    /// </summary>
    [RequireScope("index:read", "Read")]
    [HttpGet("summary")]
    public async Task<ActionResult<IndexSummary>> GetSummary()
    {
        var stats = await _vectorStore.GetVectorStatsAsync();
        var config = _configManager.Load();
        var sourceNames = config.Sources.Select(s => s.Name).ToHashSet();

        var sourceStats = (await _vectorStore.GetSourceStatsAsync())
            .Where(s => sourceNames.Contains(s.Source))
            .ToList();

        var avgQueryTime = await _queryStats.GetAverageQueryTimeAsync();

        return Ok(new IndexSummary
        {
            CurrentModel = _embeddingService.ModelName,
            CurrentDimension = _embeddingService.Dimension,
            TotalFiles = sourceStats.Sum(s => s.FileCount),
            TotalChunks = sourceStats.Sum(s => s.ChunkCount),
            SourceCount = config.Sources.Count,
            AvgQueryTime = avgQueryTime,
            ModelStats = stats.Select(s => new ModelStat
            {
                ModelName = s.ModelName,
                Dimension = s.Dimension,
                VectorCount = s.VectorCount,
                StorageMB = s.StorageBytes / (1024.0 * 1024.0),
                IsCurrentModel = s.ModelName == _embeddingService.ModelName
            }).ToList()
        });
    }

    /// <summary>
    /// 所有模型的向量索引列表（含模型文件是否存在）。
    /// 合并原 /VectorIndex/models + /Vectors/stats。
    /// </summary>
    [RequireScope("index:read", "Read")]
    [HttpGet("models")]
    public async Task<ActionResult<List<VectorModelIndex>>> GetModels()
    {
        var stats = await _vectorStore.GetVectorStatsAsync();
        var currentModel = _embeddingService.ModelName;
        var currentDimension = _embeddingService.Dimension;
        var downloadedModels = _modelManager.GetDownloadedModels();

        var result = stats.Select(s => new VectorModelIndex
        {
            ModelName = s.ModelName,
            Dimension = s.Dimension,
            VectorCount = s.VectorCount,
            StorageBytes = s.StorageBytes,
            LastUpdated = s.LastUpdated,
            IsCurrentModel = s.ModelName == currentModel,
            DimensionMatch = s.Dimension == currentDimension,
            ModelExists = downloadedModels.Any(m => m.Name == s.ModelName)
        }).ToList();

        if (!result.Any(m => m.ModelName == currentModel))
            result.Add(new VectorModelIndex
            {
                ModelName = currentModel,
                Dimension = currentDimension,
                IsCurrentModel = true,
                DimensionMatch = true,
                ModelExists = downloadedModels.Any(m => m.Name == currentModel)
            });

        return Ok(result);
    }

    /// <summary>当前模型的向量索引状态。</summary>
    [RequireScope("index:read", "Read")]
    [HttpGet("models/current")]
    public async Task<ActionResult<VectorModelIndex>> GetCurrentModel()
    {
        var stats = await _vectorStore.GetVectorStatsAsync();
        var currentModel = _embeddingService.ModelName;
        var currentDimension = _embeddingService.Dimension;
        var currentStats = stats.FirstOrDefault(s => s.ModelName == currentModel);
        var downloadedModels = _modelManager.GetDownloadedModels();

        return Ok(new VectorModelIndex
        {
            ModelName = currentModel,
            Dimension = currentDimension,
            VectorCount = currentStats?.VectorCount ?? 0,
            StorageBytes = currentStats?.StorageBytes ?? 0,
            LastUpdated = currentStats?.LastUpdated,
            IsCurrentModel = true,
            DimensionMatch = true,
            ModelExists = downloadedModels.Any(m => m.Name == currentModel)
        });
    }

    // ==================== 删除 ====================

    /// <summary>删除指定模型的向量索引。</summary>
    [HttpDelete("models/{modelName}")]
    public async Task<ActionResult<DeleteResult>> DeleteModel(string modelName)
    {
        _logger.LogInformation("删除模型向量: {Model}", modelName);
        var coordinator = _serviceProvider?.GetService<LexicalIndexCoordinator>();
        using var lease = coordinator == null ? null : await coordinator.BeginVectorRecoveryAsync(new[] { "*" }, HttpContext.RequestAborted);
        var deletedCount = await _vectorStore.DeleteVectorsByModelAsync(modelName);
        return Ok(new DeleteResult
        {
            ModelName = modelName,
            DeletedCount = deletedCount,
            Message = $"已删除 {deletedCount} 条向量"
        });
    }

    /// <summary>删除所有模型的向量索引（保留 files/chunks/BM25/图谱）。</summary>
    [HttpDelete("models")]
    public async Task<ActionResult<BulkDeleteResult>> DeleteAllModels()
    {
        _logger.LogWarning("删除所有模型向量索引");
        var coordinator = _serviceProvider?.GetService<LexicalIndexCoordinator>();
        using var lease = coordinator == null ? null : await coordinator.BeginVectorRecoveryAsync(new[] { "*" }, HttpContext.RequestAborted);
        var stats = await _vectorStore.GetVectorStatsAsync();
        var results = new List<DeleteResult>();
        var total = 0;

        foreach (var stat in stats)
        {
            var deleted = await _vectorStore.DeleteVectorsByModelAsync(stat.ModelName);
            results.Add(new DeleteResult { ModelName = stat.ModelName, DeletedCount = deleted });
            total += deleted;
        }

        return Ok(new BulkDeleteResult { Results = results, TotalDeleted = total });
    }

    /// <summary>清空全部索引数据（files + chunks + 向量 + BM25 + 图谱）。</summary>
    [HttpDelete("data")]
    public async Task<ActionResult> DeleteAllData()
    {
        _logger.LogWarning("清空全部索引数据");

        var config = _configManager.Load();
        var existingSourceNames = config.Sources.Select(s => s.Name).ToHashSet();

        var allFiles = await _vectorStore.GetAllFilesAsync();
        var dbSources = allFiles
            .Select(f => f.Source)
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct()
            .ToList();

        var processed = new List<string>();
        foreach (var source in dbSources.Union(existingSourceNames).Distinct())
        {
            await _pipeline.DeleteSourceAsync(source);
            processed.Add(source);
        }

        var coordinator = _serviceProvider?.GetService<LexicalIndexCoordinator>();
        using var lease = coordinator == null ? null : await coordinator.BeginVectorRecoveryAsync(new[] { "*" }, HttpContext.RequestAborted);
        await _bm25Store.ClearIndexAsync();
        await _graphStore.ClearAllAsync();

        return Ok(new { message = $"已清空全部索引数据（{processed.Count} 个源）", sources = processed });
    }

    // ==================== 重建 ====================

    /// <summary>使用当前模型重建所有向量索引。</summary>
    [HttpPost("rebuild")]
    public async Task<ActionResult<RebuildJob>> Rebuild([FromBody] RebuildRequest? request = null)
    {
        var config = _configManager.Load();
        if (!config.Indexing.EmbeddingEnabled)
            return Conflict(new { code = "embedding_disabled", error = "当前已禁用 embedding，不能重建向量索引。" });
        var sources = request?.Sources ?? config.Sources.Where(s => s.Enabled).Select(s => s.Name).ToList();
        if (sources.Count == 0) return BadRequest(new { error = "没有可用的源" });
        var stale = LexicalIndexCoordinator.HasPersistedStaleVectors(Path.Combine(config.DataPath ?? "data", "vectors.db"));
        if (stale && !IndexService.IsFullSourceSelection(config, sources))
            return Conflict(new { code = "vector_index_incomplete", error = "恢复向量检索需要重建所有已启用的数据源。" });
        var currentModel = _embeddingService.ModelName;
        var currentDimension = _embeddingService.Dimension;

        _logger.LogInformation("全量重建: 模型={Model}", currentModel);

        var coordinator = _serviceProvider?.GetService<LexicalIndexCoordinator>();
        if (!stale && (request?.DeleteExisting ?? true))
        {
            if (BeforePreCleanupHook != null)
                await BeforePreCleanupHook();

            using var lease = coordinator == null ? null : await coordinator.AcquireWriteLeaseAsync(HttpContext.RequestAborted);
            var staleNow = LexicalIndexCoordinator.HasPersistedStaleVectors(Path.Combine(config.DataPath ?? "data", "vectors.db"));
            if (!staleNow)
            {
                await _vectorStore.DeleteVectorsByModelAsync(currentModel);
                await _bm25Store.ClearIndexAsync();
                await _graphStore.ClearAllAsync();
            }
        }

        var job = await _indexService.StartIndexAsync(new IndexRequest { Sources = sources, Force = true });

        return Accepted(new RebuildJob
        {
            JobId = job.Id,
            Status = job.Status.ToString(),
            ModelName = currentModel,
            Dimension = currentDimension,
            Sources = sources,
            Message = "向量索引重建任务已启动"
        });
    }

    /// <summary>
    /// 连接器由知识库管理维护，重建索引/切片必须走 /knowledge-bases/{id}/reindex。
    /// 这里显式识别并返回 409，避免误报「源不存在」。
    /// </summary>
    private async Task<ConflictObjectResult?> TryBuildConnectorConflictAsync(string sourceName)
    {
        var catalog = _serviceProvider?.GetService(typeof(ICatalogStore)) as ICatalogStore;
        if (catalog == null) return null;

        var decoded = Uri.UnescapeDataString(sourceName);
        try
        {
            foreach (var kb in await catalog.ListKnowledgeBasesAsync())
            {
                foreach (var conn in await catalog.GetConnectorsByKnowledgeBaseAsync(kb.Id))
                {
                    var folder = Path.GetFileName(conn.TargetPath);
                    var display = string.IsNullOrWhiteSpace(kb.Name)
                        ? (string.IsNullOrWhiteSpace(folder) ? conn.Id : folder)
                        : $"{kb.Name} - {folder}";
                    if (display.Equals(sourceName, StringComparison.OrdinalIgnoreCase)
                        || display.Equals(decoded, StringComparison.OrdinalIgnoreCase)
                        || conn.TargetPath.Equals(sourceName, StringComparison.OrdinalIgnoreCase)
                        || conn.TargetPath.Equals(decoded, StringComparison.OrdinalIgnoreCase))
                    {
                        return Conflict(new
                        {
                            error = $"'{sourceName}' 是知识库连接器，请在知识库管理中重建",
                            code = "ConnectorManagedByKnowledgeBase",
                            knowledgeBaseId = kb.Id,
                            knowledgeBaseName = kb.Name,
                            connectorId = conn.Id
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[IndexController] 解析知识库连接器失败: {Name}", sourceName);
        }
        return null;
    }

    /// <summary>重建指定源的所有索引（向量 + BM25 + 图谱）。</summary>
    [HttpPost("rebuild/{sourceName}")]
    public async Task<ActionResult<RebuildJob>> RebuildSource(string sourceName)
    {
        var config = _configManager.Load();
        var decoded = Uri.UnescapeDataString(sourceName);
        var source = config.Sources.FirstOrDefault(s =>
            s.Name.Equals(sourceName, StringComparison.OrdinalIgnoreCase) ||
            s.Name.Equals(decoded, StringComparison.OrdinalIgnoreCase));
        if (source == null)
        {
            var conflict = await TryBuildConnectorConflictAsync(sourceName);
            if (conflict != null) return conflict;
            return NotFound(new { error = $"源 '{sourceName}' 不存在" });
        }

        var currentModel = _embeddingService.ModelName;
        _logger.LogInformation("源重建: {Source}", source.Name);

        await _pipeline.DeleteSourceAsync(source.Name);
        var job = await _indexService.StartIndexAsync(new IndexRequest
        {
            Sources = new List<string> { source.Name },
            Force = true
        });

        return Accepted(new RebuildJob
        {
            JobId = job.Id,
            Status = job.Status.ToString(),
            ModelName = currentModel,
            Dimension = _embeddingService.Dimension,
            Sources = new List<string> { sourceName },
            Message = $"源 '{sourceName}' 重建任务已启动"
        });
    }

    /// <summary>重建指定源的所有切片（按最新分块设置重新分块，原子替换旧切片并重算向量）。</summary>
    [HttpPost("rechunk/{sourceName}")]
    public async Task<ActionResult<RebuildJob>> RechunkSource(string sourceName)
    {
        var config = _configManager.Load();
        var decoded = Uri.UnescapeDataString(sourceName);
        var source = config.Sources.FirstOrDefault(s =>
            s.Name.Equals(sourceName, StringComparison.OrdinalIgnoreCase) ||
            s.Name.Equals(decoded, StringComparison.OrdinalIgnoreCase));
        if (source == null)
        {
            var conflict = await TryBuildConnectorConflictAsync(sourceName);
            if (conflict != null) return conflict;
            return NotFound(new { error = $"源 '{sourceName}' 不存在" });
        }

        var currentModel = _embeddingService.ModelName;
        _logger.LogInformation("源重建切片: {Source}", source.Name);

        var job = await _indexService.StartIndexAsync(new IndexRequest
        {
            Sources = new List<string> { source.Name },
            Rechunk = true,
            Force = true
        });

        return Accepted(new RebuildJob
        {
            JobId = job.Id,
            Status = job.Status.ToString(),
            ModelName = currentModel,
            Dimension = _embeddingService.Dimension,
            Sources = new List<string> { sourceName },
            Message = $"源 '{sourceName}' 重建切片任务已启动"
        });
    }

    /// <summary>全局重建所有切片（按最新分块设置重新分块，原子替换旧切片并重算向量）。</summary>
    [HttpPost("rechunk")]
    public async Task<ActionResult<RebuildJob>> RechunkAll([FromBody] RechunkRequest? request = null)
    {
        var config = _configManager.Load();
        var sources = request?.Sources ?? config.Sources.Where(s => s.Enabled).Select(s => s.Name).ToList();

        var currentModel = _embeddingService.ModelName;
        _logger.LogInformation("全局重建切片: sources={Sources}", string.Join(",", sources));

        var job = await _indexService.StartIndexAsync(new IndexRequest
        {
            Sources = sources,
            Rechunk = true,
            Force = true
        });

        return Accepted(new RebuildJob
        {
            JobId = job.Id,
            Status = job.Status.ToString(),
            ModelName = currentModel,
            Dimension = _embeddingService.Dimension,
            Sources = sources,
            Message = "全局重建切片任务已启动"
        });
    }

    // ==================== 清理 ====================

    /// <summary>清理孤立索引（向量 + BM25 + 图谱，含 heading 孤儿节点）。</summary>
    [HttpPost("cleanup")]
    public async Task<ActionResult<CleanupResult>> Cleanup()
    {
        _logger.LogInformation("清理孤立索引");
        var coordinator = _serviceProvider?.GetService<LexicalIndexCoordinator>();
        using var lease = coordinator == null ? null : await coordinator.AcquireWriteLeaseAsync(HttpContext.RequestAborted);

        var existingModels = new List<string> { _embeddingService.ModelName };
        var modelDeleted = await _vectorStore.DeleteOrphanedVectorsAsync(existingModels);
        var chunkDeleted = await _vectorStore.CleanupOrphanChunkVectorsAsync();
        var noiseDeleted = await _vectorStore.CleanupNoiseChunksAsync();

        // BM25 / Graph 现在各自独立 DB，需调用方提供有效 ID 集合
        var validChunkIds = await _vectorStore.GetAllChunkIdsAsync();
        var bm25Deleted = await _bm25Store.CleanupOrphanDocumentsAsync(validChunkIds);

        var allFiles = await _vectorStore.GetAllFilesAsync();
        var validFileNodeIds = allFiles.Select(f => f.Path.Replace('\\', '/').TrimStart('/'));
        var graphDeleted = await _graphStore.CleanupOrphanNodesAsync(validFileNodeIds);

        var total = modelDeleted + chunkDeleted + noiseDeleted + bm25Deleted + graphDeleted;
        _logger.LogInformation("清理完成（模型级: {M}, chunk级: {C}, 噪声chunk: {N}, BM25: {B}, 图谱: {G}）",
            modelDeleted, chunkDeleted, noiseDeleted, bm25Deleted, graphDeleted);

        return Ok(new CleanupResult
        {
            DeletedCount = total,
            Message = total > 0
                ? $"已清理孤立数据（向量: {modelDeleted + chunkDeleted + noiseDeleted}, BM25: {bm25Deleted}, 图谱: {graphDeleted}）"
                : "没有发现孤立数据"
        });
    }
}
