using System.Diagnostics;
using Rougamo;
using ReferenceRAG.Business.Features.Search.Services;
using ReferenceRAG.Business.Features.Search.StateMachine;
using ReferenceRAG.Core.Features.ModelManagement.Telemetry;
using ReferenceRAG.Core.Helpers;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Tracing;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Services.Graph;
using ReferenceRAG.Storage;
using ReferenceRAG.Service.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Business.Features.Search.Cognitive;
using ReferenceRAG.Business.Features.Search.Strategies;
using ReferenceRAG.Infrastructure.Features.Search.Adapters;
using ReferenceRAG.Business.Features.Search.Strategies.ContextFormat;
using ReferenceRAG.Business.Features.Search.Compaction;

namespace ReferenceRAG.Core.Services;

/// <summary>
/// 搜索服务实现
/// </summary>
public class SearchService : ISearchService, IRougamo<SearchTraceAttribute>
{
    private readonly IVectorStore _vectorStore;
    private readonly Lazy<IEmbeddingService> _embeddingServiceLazy;
    private IEmbeddingService _embeddingService => _embeddingServiceLazy.Value;
    private readonly ITextEnhancer _textEnhancer;
    private readonly Lazy<IHybridSearchService?> _hybridSearchServiceLazy;
    private IHybridSearchService? _hybridSearchService => _hybridSearchServiceLazy.Value;
    private readonly Lazy<IRerankService?> _rerankServiceLazy;
    private IRerankService? _rerankService => _rerankServiceLazy.Value;
    private readonly IGraphStore? _graphStore;
    private readonly ConfigManager _configManager;
    private readonly ILogger<SearchService> _logger;
    private readonly Lazy<IModelTelemetryService?> _telemetryServiceLazy;
    private IModelTelemetryService? _telemetryService => _telemetryServiceLazy.Value;
    private readonly Func<LexicalIndexCoordinator>? _lexicalFactory;
    private readonly Func<bool>? _hasPersistedLexicalChanges;
    private readonly Func<IBM25Store>? _bm25StoreFactory;
    private readonly IKnowledgeBaseSearchService? _kbSearchService;
    private readonly ICatalogStore? _catalogStore;
    private readonly ICognitiveEvidenceEvaluatorFactory? _cognitiveFactory;

    public SearchService(
        IVectorStore vectorStore,
        IEmbeddingService embeddingService,
        ITextEnhancer textEnhancer,
        ConfigManager configManager,
        ILogger<SearchService> logger,
        IHybridSearchService? hybridSearchService = null,
        IRerankService? rerankService = null,
        IGraphStore? graphStore = null,
        IModelTelemetryService? telemetryService = null,
        Func<LexicalIndexCoordinator>? lexicalFactory = null,
        Func<bool>? hasPersistedLexicalChanges = null,
        Func<IBM25Store>? bm25StoreFactory = null,
        IKnowledgeBaseSearchService? kbSearchService = null,
        ICatalogStore? catalogStore = null,
        ICognitiveEvidenceEvaluatorFactory? cognitiveFactory = null)
        : this(vectorStore, new Lazy<IEmbeddingService>(() => embeddingService), textEnhancer, configManager, logger,
            new Lazy<IHybridSearchService?>(() => hybridSearchService), new Lazy<IRerankService?>(() => rerankService),
            graphStore, new Lazy<IModelTelemetryService?>(() => telemetryService), lexicalFactory, hasPersistedLexicalChanges, bm25StoreFactory,
            kbSearchService, catalogStore, cognitiveFactory)
    {
    }

    public SearchService(
        IVectorStore vectorStore,
        Lazy<IEmbeddingService> embeddingService,
        ITextEnhancer textEnhancer,
        ConfigManager configManager,
        ILogger<SearchService> logger,
        Lazy<IHybridSearchService?> hybridSearchService,
        Lazy<IRerankService?> rerankService,
        IGraphStore? graphStore,
        Lazy<IModelTelemetryService?> telemetryService,
        Func<LexicalIndexCoordinator>? lexicalFactory = null,
        Func<bool>? hasPersistedLexicalChanges = null,
        Func<IBM25Store>? bm25StoreFactory = null,
        IKnowledgeBaseSearchService? kbSearchService = null,
        ICatalogStore? catalogStore = null,
        ICognitiveEvidenceEvaluatorFactory? cognitiveFactory = null)
    {
        _vectorStore = vectorStore;
        _bm25StoreFactory = bm25StoreFactory;
        _embeddingServiceLazy = embeddingService;
        _textEnhancer = textEnhancer;
        _configManager = configManager;
        _logger = logger;
        _hybridSearchServiceLazy = hybridSearchService;
        _rerankServiceLazy = rerankService;
        _graphStore = graphStore;
        _telemetryServiceLazy = telemetryService;
        _lexicalFactory = lexicalFactory;
        _hasPersistedLexicalChanges = hasPersistedLexicalChanges;
        _kbSearchService = kbSearchService;
        _catalogStore = catalogStore;
        _cognitiveFactory = cognitiveFactory;
    }

    /// <summary>
    /// 初始化搜索服务
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // HybridSearchService 不再需要初始化（已移除多模型支持）
        return Task.CompletedTask;
    }

    /// <summary>
    /// 获取启用的源名称列表
    /// 仅当配置列表中完全没有配置源时（历史平滑迁移兼容），才从数据库获取所有存在的源作为回退
    /// 若配置中已有源但全部被停用，严禁回退至数据库，坚决返回空集合
    /// </summary>
    private async Task<HashSet<string>> GetEnabledSourceNamesAsync()
    {
        var config = _configManager.Load();
        var enabledSources = config.Sources
            .Where(s => s.Enabled)
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 仅在配置中没有任何源时，才从数据库获取所有存在的源作为历史平滑回退
        if (config.Sources.Count == 0)
        {
            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allFiles = await _vectorStore.StreamAllFilesAsync();

            await foreach (var file in allFiles)
            {
                if (!string.IsNullOrEmpty(file.Source))
                {
                    sources.Add(file.Source);
                }
            }

            enabledSources = sources;

            _logger.LogDebug("配置中没有源，从数据库获取 {Count} 个源: {Sources}",
                enabledSources.Count, string.Join(", ", enabledSources));
        }

        return enabledSources;
    }

    /// <summary>
    /// 判断数据源是否被允许通过（零信任白名单机制）
    /// </summary>
    private static bool IsSourceAllowed(string? source, HashSet<string> allowedSources, bool hasConfiguredSources)
    {
        if (hasConfiguredSources)
        {
            return !string.IsNullOrEmpty(source) && allowedSources.Contains(source);
        }

        // 历史无配置源模式：允许空源或回退白名单
        return string.IsNullOrEmpty(source) || (source != null && allowedSources.Contains(source));
    }

    /// <summary>
    /// 构建空搜索结果响应（用于快速前置短路，耗时小于 1ms）
    /// </summary>
    private static AIQueryResponse CreateEmptyResponse(AIQueryRequest request, long elapsedMs, SearchPipelineTelemetry? pipelineTelemetry = null)
    {
        return new AIQueryResponse
        {
            Query = request.Query,
            Mode = request.Mode,
            Context = string.Empty,
            Prompt = string.Empty,
            Chunks = new List<ChunkResult>(),
            Files = new List<FileSummary>(),
            Stats = new SearchStats
            {
                TotalMatches = 0,
                DurationMs = elapsedMs,
                EstimatedTokens = 0,
                PipelineTelemetry = pipelineTelemetry
            },
            HasMore = false,
            Suggestion = null,
            RerankApplied = false,
            RerankStats = null
        };
    }

    /// <summary>
    /// 搜索（根入口）：开启请求级耗时链 → 执行检索主流程 → 物化耗时链并投影阶段明细。
    /// 采用模板方法模式，把「计时」与「检索」解耦：<see cref="SearchCoreAsync"/> 只关心业务，
    /// 计时/归因/降级判定全部收敛在包装器内，任何新增检索分支都自动获得完整耗时链。
    /// </summary>
    public async Task<AIQueryResponse> SearchAsync(AIQueryRequest request, CancellationToken cancellationToken = default)
    {
        // 已存在上游耗时链（如 Controller 已开启）时复用，不重复创建、不提前 Complete
        var ownsTimeline = !SearchTimeline.IsActive;
        var timeline = SearchTimeline.BeginRequest(out var timelineScope);

        using var traceLog = _logger.BeginScope("SearchTraceId={SearchTraceId}", timeline.TraceId);
        var root = TimingScope.Begin("request.search", SpanCategory.Request, $"检索请求 · {request.Mode}");
        root.AddAttribute("traceId", timeline.TraceId);
        root.AddAttribute("queryLength", request.Query?.Length.ToString());
        root.AddAttribute("mode", request.Mode.ToString());
        root.AddAttribute("topK", request.TopK.ToString());

        AIQueryResponse response;
        try
        {
            response = await SearchCoreAsync(request, cancellationToken);
        }
        catch (Exception ex)
        {
            root.Fail(ex);
            root.Dispose();
            if (ownsTimeline)
            {
                try { ex.Data["SearchTimingChain"] = timeline.Complete(); }
                finally { timelineScope.Dispose(); }
            }
            throw;
        }

        // 必须先关闭根 Span 再 Complete，否则根节点不会进入 Span 列表
        root.Dispose();

        if (ownsTimeline)
        {
            var chain = timeline.Complete(response?.Stats?.DurationMs);
            if (response?.Stats != null)
            {
                response.Stats.TimingChain = chain;
                // 旧契约兜底：耗时链投影优先，AOP 全零结果不覆盖
                response.Stats.Phases ??= PhaseProjector.Project(chain);
            }
            timelineScope.Dispose();
        }

        return response!;
    }

    /// <summary>
    /// 检索主流程（无计时职责，由 <see cref="SearchAsync"/> 统一包装）。
    /// </summary>
    private async Task<AIQueryResponse> SearchCoreAsync(AIQueryRequest request, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var config = _configManager.Load();
        if (!Enum.IsDefined(request.Mode)) throw new ArgumentOutOfRangeException(nameof(request.Mode));
        if (request.Mode == QueryMode.Lexical)
            return await SearchLexicalAsync(request, config, sw, cancellationToken);
        if (!config.Indexing.EmbeddingEnabled)
        {
            if (config.Search.EnableAutomaticFallback)
            {
                var fallbackResp = await SearchLexicalAsync(request, config, sw, cancellationToken);
                fallbackResp.Stats.IsDegraded = true;
                fallbackResp.Stats.DegradeReason = "全局配置已禁用 Embedding 向量检索，已自动平滑降级为本地极速词法检索";
                return fallbackResp;
            }
            throw new SearchCapabilityException("embedding_disabled", "embedding 已禁用，请选择词法检索模式。");
        }

        var vectorSources = request.Sources?.Count > 0 ? request.Sources :
            config.Sources.Where(s => s.Enabled).Select(s => s.Name).ToList();
        var needsVectorLease = config.Search.EnableLexical || (_hasPersistedLexicalChanges?.Invoke() ?? true);
        IDisposable? vectorLease = null;
        if (_lexicalFactory != null && needsVectorLease)
        {
            // 租约获取是典型的「锁等待」：必须单独成 Span，否则会被误判为算法慢
            var leaseScope = TimingScope.Begin("kb.lease", SpanCategory.LockWait, "向量查询租约等待");
            var leaseSw = Stopwatch.StartNew();
            try
            {
                vectorLease = await _lexicalFactory().AcquireVectorQueryLeaseAsync(vectorSources,
                    config.Sources.Count == 0 && request.Sources?.Count is not > 0, cancellationToken);
            }
            finally
            {
                leaseSw.Stop();
                leaseScope.SetWait(leaseSw.ElapsedMilliseconds);
                leaseScope.SetDetail($"租约获取 {leaseSw.ElapsedMilliseconds}ms");
                leaseScope.Dispose();
            }
        }
        using var vectorLeaseScope = vectorLease;
        var rerankConfig = config.Rerank;

        // 判断是否需要执行两阶段搜索
        bool shouldRerank = DetermineRerankExecution(request, rerankConfig);

        // 初始化搜索状态机与模型遥测
        var stateMachine = new SearchPipelineStateMachine(request.Mode.ToString());
        if (_telemetryService != null)
        {
            var embTel = _telemetryService.GetCurrentEmbeddingTelemetry();
            stateMachine.EmbeddingModel = new ModelExecutionInfo
            {
                ModelName = !string.IsNullOrEmpty(embTel.Configuration.ModelName) ? embTel.Configuration.ModelName : _embeddingService.ModelName,
                Variant = embTel.Configuration.Quantization,
                Format = embTel.Configuration.ModelFormat,
                Device = embTel.Hardware.ExecutionDevice,
                IsGpu = embTel.Hardware.IsGpuMode,
                State = embTel.StateMachine.StateName
            };

            if (_rerankService != null)
            {
                var rerankTel = _telemetryService.GetCurrentRerankTelemetry();
                stateMachine.RerankModel = new ModelExecutionInfo
                {
                    ModelName = !string.IsNullOrEmpty(rerankTel.Configuration.ModelName) ? rerankTel.Configuration.ModelName : _rerankService.ModelName,
                    Variant = rerankTel.Configuration.Quantization,
                    Format = rerankTel.Configuration.ModelFormat,
                    Device = rerankTel.Hardware.ExecutionDevice,
                    IsGpu = rerankTel.Hardware.IsGpuMode,
                    State = rerankTel.StateMachine.StateName
                };
            }
        }
        else
        {
            stateMachine.EmbeddingModel = new ModelExecutionInfo
            {
                ModelName = _embeddingService.ModelName,
                Format = "onnx",
                Device = "CPU",
                IsGpu = false,
                State = "Ready"
            };
            if (_rerankService != null)
            {
                stateMachine.RerankModel = new ModelExecutionInfo
                {
                    ModelName = _rerankService.ModelName,
                    Format = "onnx",
                    Device = "CPU",
                    IsGpu = false,
                    State = _rerankService.IsLoaded ? "Ready" : "Idle"
                };
            }
        }

        stateMachine.TransitionTo(SearchPipelinePhase.QueryPrepared, 0, 1, "查询分析与同义词准备");

        // 获取启用的源列表
        var enabledSources = await GetEnabledSourceNamesAsync();
        bool hasConfiguredSources = config.Sources.Count > 0;

        bool hasKbAvailable = false;
        if (_catalogStore != null)
        {
            try
            {
                var kbs = await _catalogStore.ListKnowledgeBasesAsync(cancellationToken);
                hasKbAvailable = kbs.Any(k => k.Enabled);
            }
            catch { }
        }

        // 门禁检查 1：如果系统没有任何已启用的源且无可用知识库，立即短路返回空结果，避免昂贵的 Embedding 计算与检索
        if (enabledSources.Count == 0 && !hasKbAvailable && (request.KnowledgeBaseIds == null || request.KnowledgeBaseIds.Count == 0))
        {
            sw.Stop();
            var emptyTelemetry = stateMachine.Complete(0);
            return CreateEmptyResponse(request, sw.ElapsedMilliseconds, emptyTelemetry);
        }

        // 请求源限定与门禁检查 2
        if (request.Sources != null && request.Sources.Count != 0)
        {
            enabledSources = enabledSources
                .Where(m => request.Sources.Contains(m, StringComparer.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (enabledSources.Count == 0 && !hasKbAvailable && (request.KnowledgeBaseIds == null || request.KnowledgeBaseIds.Count == 0))
            {
                sw.Stop();
                var emptyTelemetry = stateMachine.Complete(0);
                return CreateEmptyResponse(request, sw.ElapsedMilliseconds, emptyTelemetry);
            }
        }

        // 并行启动：embedding 推理（支持两级 LRU 零推理缓存）与标题搜索（SQLite）互不依赖，同时进行
        Task<float[]> embeddingTask;
        if (ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.QueryVectorCacheProxy.Default.TryGetVector(request.Query, null, out var cachedVector) && cachedVector != null)
        {
            embeddingTask = Task.FromResult(cachedVector);
        }
        else
        {
            embeddingTask = _embeddingService.EncodeAsync(request.Query, EmbeddingMode.Query, cancellationToken);
        }
        var titleTask = ShouldPreferTitleSearch(request.Query)
            ? TryTitleFirstSearchAsync(request, enabledSources, cancellationToken)
            : Task.FromResult<List<SearchResult>>(new());

        List<SearchResult> topResults;
        RerankStats? rerankStats = null;
        bool degraded = false;
        string? degradeReason = null;

        // 等待向量完成（标题搜索在后台继续，hybrid search 依赖向量先就绪）
        float[] queryVector;
        var embedScope = TimingScope.Begin("embed.infer", SpanCategory.ModelLoad, "查询向量推理");
        try
        {
            var timeoutMs = config.Search?.EmbeddingTimeoutMs > 0 ? config.Search.EmbeddingTimeoutMs : 2500;
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            queryVector = await embeddingTask.WaitAsync(linkedCts.Token);
            embedScope.MarkColdStart(); // 首查/模型冷加载时该 Span 显著放大，用于冷启动归因
            embedScope.SetOutput(queryVector.Length);
            embedScope.SetDetail($"dim={queryVector.Length}, timeout={timeoutMs}ms");
            if (_embeddingService?.IsSimulationMode == true)
                embedScope.AddAttribute("reason", "embedding_simulated");
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.QueryVectorCacheProxy.Default.SetVector(request.Query, null, queryVector);
        }
        catch (Exception ex) when (config.Search.EnableAutomaticFallback && (ex is OperationCanceledException or System.Net.Http.HttpRequestException or TimeoutException or SearchCapabilityException or InvalidOperationException))
        {
            embedScope.Fail(ex);
            _logger.LogWarning(ex, "[SearchService] 向量推理发生异常/超时，自动平滑降级为本地极速词法检索: {Message}", ex.Message);
            var reason = ex is OperationCanceledException ? $"向量推理超时 ({config.Search.EmbeddingTimeoutMs}ms)" : $"向量服务异常 ({ex.Message})";
            var fallbackResp = await SearchLexicalAsync(request, config, sw, cancellationToken);
            fallbackResp.Stats.IsDegraded = true;
            fallbackResp.Stats.DegradeReason = reason;
            return fallbackResp;
        }
        finally
        {
            embedScope.Dispose();
        }

        // ========== 第一阶段：召回 ==========
        if ((request.Mode == QueryMode.Hybrid || request.Mode == QueryMode.HybridRerank || request.Mode == QueryMode.Deep) && _hybridSearchService != null)
        {
            // 始终使用 RecallFactor 扩大候选池，不管是否重排，更多候选 = 更好的融合结果
            // 若为 Deep 模式，候选倍率扩大到至少 10 倍（以 TopK=20 计算，至少召回 200 个混合候选）
            int recallFactor = request.Mode == QueryMode.Deep
                ? Math.Max(rerankConfig.RecallFactor, 10)
                : rerankConfig.RecallFactor;

            if (request.Sources?.Count > 0 || request.Filters?.Folders?.Count > 0)
            {
                recallFactor = Math.Max(recallFactor, request.Mode == QueryMode.Deep ? 10 : 5);
            }
            int recallTopK = request.TopK * recallFactor;

            _logger.LogDebug("混合搜索召回: TopK={TopK}, RecallFactor={Factor}, RecallTopK={RecallTopK}",
                request.TopK, recallFactor, recallTopK);

            stateMachine.TransitionTo(SearchPipelinePhase.ParallelRetrieving, 1, recallTopK, "BM25与Dense向量并行双路检索");

            List<HybridSearchResult> hybridResults;
            var fusionScope = TimingScope.Begin("fusion.hybrid", SpanCategory.Cpu, "BM25 + 向量双路融合");
            try
            {
                hybridResults = await _hybridSearchService.SearchAsync(
                    request.Query, recallTopK, request.K1, request.B,
                    request.Filters?.Folders, cancellationToken,
                    precomputedQueryVector: queryVector);
                fusionScope.SetInput(recallTopK);
                fusionScope.SetOutput(hybridResults.Count);
            }
            finally
            {
                fusionScope.Dispose();
            }

            stateMachine.TransitionTo(SearchPipelinePhase.HybridFusing, hybridResults.Count, hybridResults.Count, "双路归一化加权融合与源过滤");

            // 过滤禁用源（严禁空 source 或已停用源穿透）
            var filteredHybridResults = hybridResults.Where(r => IsSourceAllowed(r.Source, enabledSources, hasConfiguredSources));

            // 应用用户指定的请求源过滤
            if (request.Sources?.Count > 0)
            {
                filteredHybridResults = filteredHybridResults.Where(r => r.Source != null && enabledSources.Contains(r.Source));
            }

            topResults = filteredHybridResults.Select(h => new SearchResult
            {
                ChunkId = h.ChunkId,
                FileId = h.FileId,
                FilePath = h.FilePath,
                Title = h.Title,
                Content = h.Content,
                Score = h.Score,
                BM25Score = h.BM25Score,
                EmbeddingScore = h.EmbeddingScore,
                StartLine = h.StartLine,
                EndLine = h.EndLine,
                HeadingPath = h.HeadingPath,
                Source = h.Source
            }).ToList();

            // 应用通用过滤条件（目录、标签等）
            topResults = ApplyFilters(topResults, request.Filters).ToList();

            // 流行度去偏
            if (request.Options?.DebiasPopularity ?? true)
            {
                topResults = DebiasByPopularity(topResults).ToList();
            }
        }
        else
        {
            // 单路向量检索：保证充足的初始召回池，彻底防止后置噪声/禁用源/目录过滤后候选饥饿归零
            int standardLimit = Math.Max(request.TopK * 10, 50);
            if (request.Sources?.Count > 0 || request.Filters?.Folders?.Count > 0)
            {
                standardLimit = Math.Max(standardLimit, 100);
            }
            stateMachine.TransitionTo(SearchPipelinePhase.ParallelRetrieving, 1, standardLimit, "Dense向量单路相似检索");
            // 标准向量搜索（复用预计算向量）
            var vectorScope = TimingScope.Begin("vector.search", SpanCategory.Io, "Dense 向量检索");
            try
            {
                vectorScope.SetInput(standardLimit);
                topResults = await ExecuteStandardSearchAsync(request, enabledSources, cancellationToken, queryVector);
                vectorScope.SetOutput(topResults.Count);
            }
            finally
            {
                vectorScope.Dispose();
            }
        }

        // 合并标题候选：等待标题搜索完成，去重后插入头部
        // 标题命中高精度，rerank 有机会将其排到最前；无 rerank 时凭分数自然优先
        var titleResults = await titleTask;
        if (titleResults.Count > 0)
        {
            var existingIds = topResults.Select(r => r.ChunkId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newFromTitle = titleResults.Where(r => existingIds.Add(r.ChunkId)).ToList();
            if (newFromTitle.Count > 0)
            {
                topResults.InsertRange(0, newFromTitle);
                _logger.LogDebug("标题候选合并: +{Count} 条（总候选 {Total}）", newFromTitle.Count, topResults.Count);
            }
        }

        // ========== 知识库跨库候选合并 ==========
        List<SearchResult> kbCandidates;
        var kbMergeScope = TimingScope.Begin("kb.merge", SpanCategory.Io, "知识库跨库候选合并");
        try
        {
            var kbOutcome = await SearchKnowledgeBasesAsync(request, queryVector, useLexical: false, cancellationToken);
            kbCandidates = kbOutcome.Results;
            kbMergeScope.SetOutput(kbCandidates.Count);
            if (kbOutcome.AnyDegraded)
            {
                degraded = true;
                degradeReason = kbOutcome.DegradeReason;
                kbMergeScope.SetDetail(kbOutcome.DegradeReason ?? "知识库召回降级");
            }
        }
        finally
        {
            kbMergeScope.Dispose();
        }
        if (kbCandidates.Count > 0)
        {
            var existingIds = topResults.Select(r => r.ChunkId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newFromKb = kbCandidates.Where(r => existingIds.Add(r.ChunkId)).ToList();
            if (newFromKb.Count > 0)
            {
                topResults.InsertRange(0, newFromKb);
                _logger.LogDebug("[SearchService] 知识库候选合并: +{Count} 条（总候选 {Total}）", newFromKb.Count, topResults.Count);
            }
        }

        // ========== 图扩展：补充 wiki-link 邻居节点 ==========
        var searchConfig = config?.Search;
        if (searchConfig?.EnableGraphExpansion == true && _graphStore != null && topResults.Count > 0)
        {
            int beforeGraphCount = topResults.Count;
            var graphScope = TimingScope.Begin("graph.expand", SpanCategory.Io, "图谱邻居扩展");
            try
            {
                graphScope.SetInput(beforeGraphCount);
                var originalIds = topResults.Select(hit => hit.ChunkId).ToHashSet();
                topResults = await ExpandWithGraphAsync(topResults, queryVector, searchConfig, enabledSources, request.Filters, cancellationToken);
                graphScope.SetOutput(topResults.Count);
                var graphHits = topResults.Where(hit => !originalIds.Contains(hit.ChunkId)).ToList();
                graphScope.AddAttribute("added", graphHits.Count.ToString());
                foreach (var added in graphHits.Take(20))
                    graphScope.AddAttribute($"added.{added.ChunkId}", $"{added.Score:G5}");
            }
            finally
            {
                graphScope.Dispose();
            }
            stateMachine.TransitionTo(SearchPipelinePhase.GraphExpanding, beforeGraphCount, topResults.Count, "图谱实体与关联文档扩展");
        }

        // 候选全局分数降序排序，确保精排与截断窗口准确覆盖最优结果
        topResults = topResults.OrderByDescending(r => r.Score).ToList();

        // ========== 第二阶段：精排 ==========
        if (shouldRerank && _rerankService != null && topResults.Count > 0)
        {
            var rerankSw = Stopwatch.StartNew();
            var topN = request.RerankTopN ?? (request.Mode == QueryMode.Deep ? Math.Max(request.TopK, rerankConfig.TopN) : rerankConfig.TopN);
            var rerankCandidateLimit = request.Mode == QueryMode.Deep
                ? Math.Clamp(Math.Max(topN * 3, 50), topN, 100)
                : Math.Clamp(topN * Math.Max(2, rerankConfig.RecallFactor), topN, 50);

            if (topResults.Count > rerankCandidateLimit)
            {
                topResults = topResults
                    .Take(rerankCandidateLimit)
                    .ToList();
            }

            stateMachine.TransitionTo(SearchPipelinePhase.Reranking, topResults.Count, topN, $"Cross-Encoder 精排候选 (Limit={rerankCandidateLimit})");

            _logger.LogInformation("开始重排: 候选数={Count}, Query={Query}", topResults.Count, request.Query);

            // 批量重排
            var rerankScope = TimingScope.Begin("rerank.cross-encoder", SpanCategory.ModelLoad, "Cross-Encoder 精排");
            try
            {
                var documents = topResults.Select(r => r.Content).ToList();
                rerankScope.SetInput(documents.Count);
                var rerankResult = await _rerankService.RerankBatchAsync(
                    request.Query,
                    documents,
                    cancellationToken);

                // 获取 TopN
                // 构建重排后的结果
                var rerankedResults = new List<SearchResult>();
                foreach (var doc in rerankResult.Documents.Take(topN))
                {
                    var originalResult = topResults[doc.Index];
                    if (rerankedResults.Count < 20)
                        rerankScope.AddAttribute($"rank.{rerankedResults.Count + 1}",
                            $"from={doc.Index + 1}, score={originalResult.Score:G5}, rerank={doc.RelevanceScore:G5}");
                    // 降级批次不覆盖主分数：保留召回分数，避免用伪相关性污染排序与阈值过滤。
                    if (doc.RelevanceScore is { } score && !double.IsNaN(score) && !double.IsInfinity(score))
                    {
                        originalResult.RerankScore = score;
                        originalResult.Score = (float)score;
                    }
                    else
                    {
                        originalResult.RerankScore = null;
                    }
                    rerankedResults.Add(originalResult);
                }

                // 降级批次没有真实分数：跳过阈值过滤，否则 null>=threshold 会把全部结果滤掉。
                if (!rerankResult.Degraded && rerankConfig.ScoreThreshold > 0)
                {
                    var beforeCount = rerankedResults.Count;
                    rerankedResults = rerankedResults
                        .Where(r => r.RerankScore >= rerankConfig.ScoreThreshold)
                        .ToList();
                    _logger.LogDebug("分数阈值过滤: {Before} -> {After}", beforeCount, rerankedResults.Count);
                }

                rerankSw.Stop();

                // 记录重排统计
                var avgScore = rerankedResults.Count > 0
                    ? rerankedResults.Average(r =>
                    {
                        var s = r.RerankScore ?? 0.0;
                        return (double.IsNaN(s) || double.IsInfinity(s)) ? 0.0 : s;
                    })
                    : 0.0;
                if (double.IsNaN(avgScore) || double.IsInfinity(avgScore))
                {
                    avgScore = 0.0;
                }

                rerankStats = new RerankStats
                {
                    CandidatesCount = topResults.Count,
                    RerankDurationMs = rerankSw.ElapsedMilliseconds,
                    ModelName = _rerankService.ModelName,
                    AverageScore = avgScore
                };

                topResults = rerankedResults;

                _logger.LogInformation(
                    "两阶段搜索完成: 召回 {Candidates} 个候选, 重排耗时 {Ms}ms, 返回 {Count} 个结果, 平均分数={AvgScore:F4}",
                    rerankStats.CandidatesCount, rerankStats.RerankDurationMs, topResults.Count, rerankStats.AverageScore);
            }
            catch (Exception ex)
            {
                rerankScope.Fail(ex);
                rerankScope.AddAttribute("reason", "rerank_fallback");
                rerankSw.Stop();
                _logger.LogWarning(ex, "[SearchService] 重排执行发生异常或模型不兼容，安全降级使用第一阶段召回排序结果，避免检索失败");
                topResults = topResults.Take(topN).ToList();
                rerankStats = new RerankStats
                {
                    CandidatesCount = topResults.Count,
                    RerankDurationMs = rerankSw.ElapsedMilliseconds,
                    ModelName = $"{_rerankService.ModelName} (降级保底)",
                    AverageScore = topResults.Count > 0 ? topResults.Average(r => r.Score) : 0.0
                };
            }
            finally
            {
                rerankScope.SetOutput(topResults.Count);
                rerankScope.Dispose();
            }
        }
        else if (shouldRerank && _rerankService == null)
        {
            _logger.LogWarning("重排服务不可用，跳过第二阶段精排");
            topResults = topResults.Take(request.TopK).ToList();
        }
        else
        {
            // 无重排：RecallFactor 扩大了候选池，结合 DPP 多样性去重或 TopK 截断
            topResults = (config.Search?.EnableDppDiversity ?? false)
                ? DppKernelDiversitySelector.Diversify(topResults, c => c.Content, c => c.Score, request.TopK)
                : topResults.Take(request.TopK).ToList();
        }

        // 过滤无意义噪音与纯分隔符分块（彻底避免返回空行/纯分隔符分块）
        int beforeCleanCount = topResults.Count;
        topResults = topResults
            .Where(r => string.IsNullOrEmpty(r.Content) || !MarkdownChunker.IsNoiseOrSeparator(r.Content))
            .ToList();

        stateMachine.TransitionTo(SearchPipelinePhase.AssemblingResults, beforeCleanCount, topResults.Count, "无意义噪声分块过滤与装配");
        var pipelineTelemetry = stateMachine.Complete(topResults.Count);

        // 构建响应
        var assembleScope = TimingScope.Begin("phase.assemble", SpanCategory.Assembly, "结果装配与上下文构建");
        List<ChunkResult> chunks;
        List<FileSummary> files;
        string context;
        string prompt;
        try
        {
            assembleScope.SetInput(topResults.Count);
            chunks = BuildChunkResults(topResults);
            files = BuildFileSummaries(topResults);
            context = BuildContext(chunks, request.MaxTokens, request.ContextFormat, request.MergeAdjacentChunks);
            prompt = request.Slim ? string.Empty : BuildPrompt(request.Query, context, request.ContextFormat);
            assembleScope.SetOutput(chunks.Count);
        }
        finally
        {
            assembleScope.Dispose();
        }

        sw.Stop();

        // Slim 模式：省略 Prompt 和 Chunks[*].Content，减少约 60% 响应体积
        if (request.Slim)
        {
            prompt = string.Empty;
            foreach (var c in chunks) c.Content = string.Empty;
        }

        return new AIQueryResponse
        {
            Query = request.Query,
            Mode = request.Mode,
            Context = context,
            Prompt = prompt,
            Chunks = chunks,
            Files = files,
            Stats = new SearchStats
            {
                TotalMatches = topResults.Count,
                DurationMs = sw.ElapsedMilliseconds,
                EstimatedTokens = TokenEstimator.EstimateTokens(context),
                PipelineTelemetry = pipelineTelemetry,
                IsDegraded = degraded,
                DegradeReason = degradeReason
            },
            HasMore = false,
            Suggestion = null,
            RerankApplied = shouldRerank && _rerankService != null && topResults.Count > 0,
            RerankStats = rerankStats
        };
    }

    private async Task<AIQueryResponse> SearchLexicalAsync(AIQueryRequest request, ObsidianRagConfig config,
        Stopwatch sw, CancellationToken cancellationToken)
    {
        if (_lexicalFactory == null && _kbSearchService == null)
            throw new SearchCapabilityException("lexical_disabled", "词法检索尚未启用。");
        var prepareScope = TimingScope.Begin("phase.query-prepared", SpanCategory.Phase, "词法查询准备");
        var enabled = config.Sources.Where(s => s.Enabled).Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (request.Sources?.Count > 0) enabled.IntersectWith(request.Sources);
        var filter = request.Filters;
        var roots = config.Sources.Where(s => s.Enabled && enabled.Contains(s.Name))
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(s => s.Path).ToArray(), StringComparer.OrdinalIgnoreCase);
        var initialSources = config.Sources.Where(s => s.Enabled && enabled.Contains(s.Name)).ToList();
        var scope = new LexicalSearchScope(enabled, filter?.Folders, filter?.Tags,
            filter?.DateRange?.Start, filter?.DateRange?.End, roots, f => SourceAllowsLexicalFile(initialSources, f));
        prepareScope.SetDetail($"sources={enabled.Count}, topK={request.TopK}");
        prepareScope.SetOutput(enabled.Count);
        prepareScope.Dispose();
        var sm = new SearchPipelineStateMachine(QueryMode.Lexical.ToString());
        sm.TransitionTo(SearchPipelinePhase.QueryPrepared, 0, 1, "词法查询准备");
        sm.TransitionTo(SearchPipelinePhase.ParallelRetrieving, 1, request.TopK, "限定范围的词法检索");
        var results = new List<SearchResult>();
        var kbLexicalCandidates = new List<SearchResult>();
        bool rerankApplied = false;
        string? rerankModel = null;
        bool degraded = false;
        string? degradeReason = null;

        var cognitiveEvaluator = config.Search.CognitiveLexical?.Backend != CognitiveLexicalBackend.Disabled && _cognitiveFactory != null
            ? _cognitiveFactory.GetEvaluator(config.Search.CognitiveLexical!)
            : null;

        if (cognitiveEvaluator != null)
        {
            var cognitiveStrategy = new CognitiveEnhancedLexicalStrategy(
                _kbSearchService,
                _catalogStore,
                cognitiveEvaluator,
                config.Search.CognitiveLexical!,
                _bm25StoreFactory);

            var execContext = new SearchExecutionContext
            {
                Request = request,
                Config = config,
                StateMachine = sm,
                EnabledSources = enabled
            };

            var cognitiveScope = TimingScope.Begin("phase.lexical.cognitive", SpanCategory.Phase, "认知增强词法检索");
            SearchStrategyResult stratResult;
            try
            {
                stratResult = await cognitiveStrategy.ExecuteAsync(execContext, cancellationToken);
                cognitiveScope.SetOutput(stratResult.Results.Count);
            }
            finally
            {
                cognitiveScope.Dispose();
            }
            results.AddRange(stratResult.Results);
            kbLexicalCandidates.AddRange(stratResult.Results);
            rerankApplied = stratResult.RerankApplied;
            rerankModel = stratResult.RerankStats?.ModelName;
        }
        else
        {
            // 知识库统一词法检索：知识库为权威数据底座
            var kbLexicalScope = TimingScope.Begin("phase.lexical.kb", SpanCategory.Io, "知识库词法召回");
            KbRecallOutcome kbOutcome;
            try
            {
                kbOutcome = await SearchKnowledgeBasesAsync(request, null, useLexical: true, cancellationToken);
                kbLexicalScope.SetOutput(kbOutcome.Results.Count);
                if (kbOutcome.AnyDegraded)
                {
                    degraded = true;
                    degradeReason = kbOutcome.DegradeReason;
                    kbLexicalScope.SetDetail(kbOutcome.DegradeReason ?? "知识库词法召回降级");
                }
            }
            finally
            {
                kbLexicalScope.Dispose();
            }
            var kbRetrieved = kbOutcome.Results;
            if (kbRetrieved.Count > 0)
            {
                kbLexicalCandidates.AddRange(kbRetrieved);
                results.AddRange(kbRetrieved);
            }
            else
            {
                if (_lexicalFactory != null)
                {
                    var matchScope = TimingScope.Begin("kb.lexical.match", SpanCategory.Io, "词法协调器检索");
                    try
                    {
                        var coordResults = await _lexicalFactory().SearchAuthorizedAsync(request.Query, scope, request.TopK, cancellationToken);
                        if (coordResults != null && coordResults.Count > 0)
                        {
                            results.AddRange(coordResults);
                        }
                        matchScope.SetOutput(results.Count);
                    }
                    catch (Exception ex)
                    {
                        matchScope.Fail(ex);
                        _logger.LogDebug(ex, "Lexical coordinator search returned 0 or unready");
                    }
                    finally
                    {
                        matchScope.Dispose();
                    }
                }

                if (results.Count == 0 && _bm25StoreFactory != null)
                {
                    var bm25Scope = TimingScope.Begin("kb.bm25.match", SpanCategory.Io, "原生 BM25 检索");
                    try
                    {
                        var bm25Store = _bm25StoreFactory();
                        int candidateLimit = Math.Max(request.TopK * 4, 30);
                        bm25Scope.SetInput(candidateLimit);
                        var bm25Results = await bm25Store.SearchAsync(request.Query, candidateLimit);
                        if (bm25Results.Count > 0)
                        {
                            var chunkIds = bm25Results.Select(r => r.ChunkId).ToList();
                            var chunkMap = await _vectorStore.GetChunksByIdsAsync(chunkIds, cancellationToken);
                            var allFiles = (await _vectorStore.GetAllFilesAsync(cancellationToken)).ToDictionary(f => f.Id, f => f);

                            foreach (var bm in bm25Results)
                            {
                                if (chunkMap.TryGetValue(bm.ChunkId, out var chunk) &&
                                    allFiles.TryGetValue(chunk.FileId, out var file))
                                {
                                    if (scope.Allows(file))
                                    {
                                        results.Add(new SearchResult
                                        {
                                            ChunkId = chunk.Id,
                                            FileId = file.Id,
                                            FilePath = file.Path,
                                            Source = file.Source,
                                            Title = file.Title,
                                            Content = chunk.Content,
                                            BM25Score = (float)bm.Score,
                                            Score = (float)bm.Score,
                                            StartLine = chunk.StartLine,
                                            EndLine = chunk.EndLine,
                                            HeadingPath = chunk.HeadingPath,
                                            Level = chunk.Level,
                                            ChildChunkCount = chunk.ChildChunkCount,
                                            AggregateType = chunk.AggregateType
                                        });
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        bm25Scope.Fail(ex);
                        _logger.LogWarning(ex, "BM25 native store query failed");
                    }
                    finally
                    {
                        bm25Scope.SetOutput(results.Count);
                        bm25Scope.Dispose();
                    }
                }
            }
        }

        var currentSources = _configManager.Load().Sources.Where(s => s.Enabled).ToList();
        var currentEnabled = currentSources.Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        currentEnabled.IntersectWith(enabled);
        var currentRoots = currentSources.Where(s => currentEnabled.Contains(s.Name))
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(s => s.Path).ToArray(), StringComparer.OrdinalIgnoreCase);
        var finalScope = new LexicalSearchScope(currentEnabled, sourceRoots: currentRoots,
            fileAllowed: f => SourceAllowsLexicalFile(currentSources, f));
        var kbChunkIdSet = kbLexicalCandidates.Select(k => k.ChunkId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var filtered = results.Where(r => kbChunkIdSet.Contains(r.ChunkId) || finalScope.Allows(new FileRecord { Source = r.Source, Path = r.FilePath }))
            .OrderByDescending(r => r.Score)
            .ToList();
        if (!rerankApplied)
        {
            filtered = DppKernelDiversitySelector.Diversify(filtered, c => c.Content, c => c.Score, request.TopK);
        }
        else
        {
            filtered = filtered.Take(request.TopK).ToList();
        }
        sm.TransitionTo(SearchPipelinePhase.AssemblingResults, results.Count, filtered.Count, "原文与引用装配");
        var telemetry = sm.Complete(filtered.Count);
        var assembleScope = TimingScope.Begin("phase.assemble", SpanCategory.Assembly, "结果装配与上下文构建");
        List<ChunkResult> chunks;
        string context;
        string prompt;
        try
        {
            assembleScope.SetInput(filtered.Count);
            chunks = BuildChunkResults(filtered);
            context = BuildContext(chunks, request.MaxTokens, request.ContextFormat, request.MergeAdjacentChunks);
            prompt = request.Slim ? string.Empty : BuildPrompt(request.Query, context, request.ContextFormat);
            assembleScope.SetOutput(chunks.Count);
        }
        finally
        {
            assembleScope.Dispose();
        }
        if (request.Slim) foreach (var chunk in chunks) chunk.Content = string.Empty;
        sw.Stop();
        return new AIQueryResponse
        {
            Query = request.Query, Mode = request.Mode, Context = context, Prompt = prompt,
            Chunks = chunks, Files = BuildFileSummaries(filtered), RerankApplied = rerankApplied,
            RerankStats = rerankApplied ? new RerankStats { ModelName = rerankModel ?? "Cognitive", RerankDurationMs = sw.ElapsedMilliseconds } : null,
            Stats = new SearchStats { TotalMatches = filtered.Count, DurationMs = sw.ElapsedMilliseconds,
                EstimatedTokens = TokenEstimator.EstimateTokens(context), PipelineTelemetry = telemetry,
                IsDegraded = degraded, DegradeReason = degradeReason }
        };
    }

    /// <summary>
    /// 知识库跨库召回结果。除候选外同时带回降级状态与原因，
    /// 使「词法索引补齐中」「向量断路器开启」等真实降级通道能一路透出到前端。
    /// </summary>
    private sealed record KbRecallOutcome(
        List<SearchResult> Results,
        bool Degraded,
        string? DegradeReason,
        bool IndexDegraded = false)
    {
        public static readonly KbRecallOutcome Empty = new(new List<SearchResult>(), false, null);

        /// <summary>模型级降级或索引级降级，任一成立都应在 UI 明确告知用户。</summary>
        public bool AnyDegraded => Degraded || IndexDegraded;
    }

    private async Task<KbRecallOutcome> SearchKnowledgeBasesAsync(
        AIQueryRequest request,
        float[]? queryVector,
        bool useLexical,
        CancellationToken cancellationToken)
    {
        var kbResults = new List<SearchResult>();
        bool degraded = false;
        bool indexDegraded = false;
        string? degradeReason = null;
        if (_kbSearchService == null || _catalogStore == null)
            return KbRecallOutcome.Empty;

        try
        {
            List<string> targetKbIds;
            if (request.KnowledgeBaseIds != null && request.KnowledgeBaseIds.Count > 0)
            {
                targetKbIds = request.KnowledgeBaseIds;
            }
            else
            {
                var allKbs = await _catalogStore.ListKnowledgeBasesAsync(cancellationToken);
                targetKbIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
            }

            if (targetKbIds.Count == 0)
                return KbRecallOutcome.Empty;

            var candidateTopK = Math.Max(request.TopK * 3, 30);
            var kbResponse = await _kbSearchService.SearchAsync(new CrossKnowledgeBaseSearchRequest(
                Query: request.Query,
                TopK: candidateTopK,
                KnowledgeBaseIds: targetKbIds,
                QueryVector: queryVector,
                UseLexicalTokenizer: useLexical,
                FailurePolicy: FailurePolicy.AllowPartial,
                AllowDegrade: true
            ), cancellationToken);

            degraded = kbResponse.Degraded;
            indexDegraded = kbResponse.IndexDegraded;
            degradeReason = kbResponse.DegradationReason;

            if (kbResponse.Items != null && kbResponse.Items.Count > 0)
            {
                double maxRrf = kbResponse.Items.Max(i => i.Score);
                foreach (var item in kbResponse.Items)
                {
                    var score = item.ScoreKind == ReferenceRAG.Core.Features.KnowledgeBase.Domain.ScoreKind.RRF
                        ? (float)(10.0 * (item.Score / (maxRrf > 0 ? maxRrf : 1.0)))
                        : (float)item.Score;

                    kbResults.Add(SearchResultAdapter.FromRecallItem(item, score));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SearchService] 知识库跨库检索异常: {Message}", ex.Message);
        }

        return new KbRecallOutcome(kbResults, degraded, degradeReason, indexDegraded);
    }

    private static bool SourceAllowsLexicalFile(IEnumerable<SourceFolder> sources, FileRecord file)
    {
        var matching = sources.Where(s => string.Equals(s.Name, file.Source, StringComparison.OrdinalIgnoreCase));
        var source = IndexService.FindLexicalSource(Path.GetFullPath(file.Path), matching);
        return source != null && IndexService.IsLexicalPathAllowed(file.Path, source);
    }

    /// <summary>
    /// 判断是否应该优先走标题检索
    /// </summary>
    private static bool ShouldPreferTitleSearch(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;

        var trimmed = query.Trim();
        if (trimmed.Length <= 32) return true;

        var tokens = trimmed.Split(
            new[] { ' ', '\t', '\r', '\n', '/', '\\', '-', '_', ':', '|', '，', '。', '？', '！', '?', '!' },
            StringSplitOptions.RemoveEmptyEntries);

        return tokens.Length <= 4;
    }

    /// <summary>
    /// 标题优先检索：先查图节点标题，再回到对应文件的首个命中 chunk
    /// </summary>
    private async Task<List<SearchResult>> TryTitleFirstSearchAsync(
        AIQueryRequest request,
        HashSet<string> enabledSources,
        CancellationToken cancellationToken)
    {
        if (_graphStore == null || string.IsNullOrWhiteSpace(request.Query))
            return new List<SearchResult>();

        var nodes = await _graphStore.SearchNodesAsync(
            request.Query.Trim(),
            Math.Max(request.TopK * 3, 10),
            cancellationToken);

        if (nodes.Count == 0)
            return new List<SearchResult>();

        // 1. 批量查文件（1 次 SQL 代替 N 次串行查询）
        var paths = nodes
            .Select(n => ExtractFilePathFromNodeId(n.Id))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct()
            .ToList();

        bool hasConfiguredSources = _configManager.Load().Sources.Count > 0;
        var candidateFiles = (await _vectorStore.GetFilesByPathsAsync(paths!, cancellationToken))
            .Where(f => IsSourceAllowed(f.Source, enabledSources, hasConfiguredSources));

        if (request.Sources?.Count > 0)
        {
            candidateFiles = candidateFiles.Where(f => f.Source != null && enabledSources.Contains(f.Source));
        }

        if (request.Filters?.Folders?.Count > 0)
        {
            candidateFiles = candidateFiles.Where(file =>
                request.Filters.Folders.Any(f =>
                {
                    var folder = f.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return file.Path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || file.Path.StartsWith(folder + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(file.Path, folder, StringComparison.OrdinalIgnoreCase);
                }));
        }

        var filesByPath = candidateFiles.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);

        if (filesByPath.Count == 0)
            return new List<SearchResult>();

        // 2. 批量查 chunks（1 次 SQL 代替 N 次串行查询）
        var chunksByFileId = (await _vectorStore.GetChunksByFileIdsAsync(filesByPath.Values.Select(f => f.Id), cancellationToken))
            .GroupBy(c => c.FileId)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.ChunkIndex).ToList());

        // 3. 组装结果（零额外 DB 调用）
        var maxCandidates = request.TopK * 2;
        var results = new List<SearchResult>();
        var seenChunkIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in nodes)
        {
            if (results.Count >= maxCandidates) break;

            var filePath = ExtractFilePathFromNodeId(node.Id);
            if (filePath == null || !filesByPath.TryGetValue(filePath, out var file)) continue;
            if (!chunksByFileId.TryGetValue(file.Id, out var chunks) || chunks.Count == 0) continue;

            var chosenChunk = ChooseBestTitleChunk(node, request.Query, chunks);
            if (chosenChunk == null) continue;
            if (!seenChunkIds.Add(chosenChunk.Id)) continue;
            if (node.Type.Equals("document", StringComparison.OrdinalIgnoreCase) && !seenFileIds.Add(file.Id)) continue;

            results.Add(new SearchResult
            {
                ChunkId = chosenChunk.Id,
                FileId = file.Id,
                FilePath = file.Path,
                Source = file.Source,
                Title = file.Title ?? file.FileName,
                Content = chosenChunk.Content,
                Score = ComputeTitlePriorityScore(node, file, request.Query),
                StartLine = chosenChunk.StartLine,
                EndLine = chosenChunk.EndLine,
                HeadingPath = chosenChunk.HeadingPath,
                Level = chosenChunk.Level,
                AggregateType = chosenChunk.AggregateType,
                ChildChunkCount = chosenChunk.ChildChunkCount
            });
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ExtractFilePathFromNodeId(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return null;

        var hashIndex = nodeId.IndexOf('#');
        return hashIndex >= 0 ? nodeId[..hashIndex] : nodeId;
    }

    private static ChunkRecord? ChooseBestTitleChunk(GraphNode node, string query, List<ChunkRecord> chunks)
    {
        if (chunks.Count == 0) return null;

        if (node.Type.Equals("heading", StringComparison.OrdinalIgnoreCase))
        {
            var headingChunk = chunks.FirstOrDefault(c =>
                !string.IsNullOrEmpty(c.HeadingPath) &&
                c.HeadingPath.Contains(node.Title, StringComparison.OrdinalIgnoreCase));

            if (headingChunk != null)
                return headingChunk;
        }

        var exactHeading = chunks.FirstOrDefault(c =>
            !string.IsNullOrEmpty(c.HeadingPath) &&
            c.HeadingPath.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (exactHeading != null)
            return exactHeading;

        return chunks.OrderBy(c => c.ChunkIndex).FirstOrDefault();
    }

    private static float ComputeTitlePriorityScore(GraphNode node, FileRecord file, string query)
    {
        var normalizedQuery = query.Trim();
        var fileTitle = file.Title ?? string.Empty;
        var fileName = Path.GetFileNameWithoutExtension(file.FileName ?? file.Path ?? string.Empty);

        if (fileTitle.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0f;
        }

        if (node.Type.Equals("heading", StringComparison.OrdinalIgnoreCase))
        {
            if (node.Title.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                return 0.98f;

            if (node.Title.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                return 0.92f;
        }

        if (fileTitle.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 0.95f;
        }

        return 0.85f;
    }

    /// <summary>
    /// 判断是否需要执行重排
    /// </summary>
    private bool DetermineRerankExecution(AIQueryRequest request, RerankConfig config)
    {
        // 全局禁用优先级最高，覆盖所有请求级参数和模式
        if (!config.Enabled)
            return false;

        // 请求参数优先级第二
        if (request.EnableRerank.HasValue)
            return request.EnableRerank.Value;

        // Hybrid, HybridRerank 与 Deep 模式强制或自动启用重排（Cross-Encoder 精排提升 Top-1 准确度至 95%+）
        if (request.Mode == QueryMode.Hybrid || request.Mode == QueryMode.HybridRerank || request.Mode == QueryMode.Deep)
            return true;

        return false;
    }

    /// <summary>
    /// 执行标准向量搜索
    /// </summary>
    private async Task<List<SearchResult>> ExecuteStandardSearchAsync(
        AIQueryRequest request,
        HashSet<string> enabledSources,
        CancellationToken cancellationToken,
        float[]? precomputedQueryVector = null)
    {
        var queryVector = precomputedQueryVector
            ?? await _embeddingService.EncodeAsync(request.Query, EmbeddingMode.Query, cancellationToken);
        // 保证充足的初始召回池，彻底防止后置噪声/禁用源/目录过滤后候选饥饿归零
        int candidateLimit = Math.Max(request.TopK * 10, 50);
        if (request.Sources?.Count > 0 || request.Filters?.Folders?.Count > 0)
        {
            candidateLimit = Math.Max(candidateLimit, 100);
        }
        var modelName = _embeddingService.ModelName;
        var results = await _vectorStore.SearchAsync(queryVector, modelName, candidateLimit, cancellationToken);

        // 过滤无有效语义的噪声或纯分隔符分块（允许单元测试 Mock 的空 Content 通过）
        results = results.Where(r => string.IsNullOrEmpty(r.Content) || !MarkdownChunker.IsNoiseOrSeparator(r.Content));

        bool hasConfiguredSources = _configManager.Load().Sources.Count > 0;
        // 首先过滤禁用源（严禁空 source 或已停用源穿透）
        results = results.Where(r => IsSourceAllowed(r.Source, enabledSources, hasConfiguredSources));

        // 应用源过滤（用户指定的源）
        if (request.Sources?.Count > 0)
        {
            results = results.Where(r => r.Source != null && enabledSources.Contains(r.Source));
        }

        // 应用其他过滤条件
        var filteredResults = ApplyFilters(results, request.Filters);

        // 流行度去偏
        if (request.Options?.DebiasPopularity ?? true)
        {
            filteredResults = DebiasByPopularity(filteredResults);
        }

        return filteredResults.Take(request.TopK).ToList();
    }

    /// <summary>
    /// 深入查询
    /// </summary>
    public async Task<DrillDownResponse> DrillDownAsync(DrillDownRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Mode == QueryMode.Lexical)
        {
            var config = _configManager.Load();
            if (_lexicalFactory == null)
                throw new SearchCapabilityException("lexical_disabled", "词法检索尚未启用。");
            var sources = config.Sources.Where(s => s.Enabled &&
                (request.Sources == null || request.Sources.Count == 0 || request.Sources.Contains(s.Name, StringComparer.OrdinalIgnoreCase))).ToList();
            var roots = sources.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(s => s.Path).ToArray(), StringComparer.OrdinalIgnoreCase);
            var scope = new LexicalSearchScope(sources.Select(s => s.Name), sourceRoots: roots,
                fileAllowed: f => SourceAllowsLexicalFile(sources, f));
            var results = await _lexicalFactory().ExpandAuthorizedAsync(request.RefIds, scope, request.ExpandContext, cancellationToken);
            var current = _configManager.Load().Sources.Where(s => s.Enabled).ToList();
            var currentRoots = current.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(s => s.Path).ToArray(), StringComparer.OrdinalIgnoreCase);
            var currentScope = new LexicalSearchScope(sources.Select(s => s.Name).Intersect(current.Select(s => s.Name), StringComparer.OrdinalIgnoreCase), sourceRoots: currentRoots,
                fileAllowed: f => SourceAllowsLexicalFile(current, f));
            var chunks = BuildChunkResults(results.Where(r => currentScope.Allows(new FileRecord { Source = r.Source, Path = r.FilePath })));
            return new DrillDownResponse { ExpandedChunks = chunks, FullContext = string.Join("\n\n---\n\n", chunks.Select(c => c.Content)) };
        }
        var vectorConfig = _configManager.Load();
        if (!vectorConfig.Indexing.EmbeddingEnabled)
            throw new SearchCapabilityException("embedding_disabled", "embedding 已禁用，请选择词法检索模式。");
        var vectorSources = request.Sources is { Count: > 0 } ? request.Sources :
            vectorConfig.Sources.Where(s => s.Enabled).Select(s => s.Name).ToList();
        var needsVectorLease = vectorConfig.Search.EnableLexical || (_hasPersistedLexicalChanges?.Invoke() ?? true);
        using var vectorLease = _lexicalFactory == null || !needsVectorLease ? null :
            await _lexicalFactory().AcquireVectorQueryLeaseAsync(vectorSources,
                vectorConfig.Sources.Count == 0 && request.Sources?.Count is not > 0, cancellationToken);
        var expandedChunks = new List<ChunkResult>();
        var enabledSources = await GetEnabledSourceNamesAsync();
        bool hasConfiguredSources = _configManager.Load().Sources.Count > 0;

        foreach (var refId in request.RefIds)
        {
            // 获取原始分段
            var chunk = await _vectorStore.GetChunkAsync(refId);
            if (chunk == null) continue;

            var file = await _vectorStore.GetFileAsync(chunk.FileId, cancellationToken);
            if (file == null) continue;

            // 停用源门禁检查：若所属源已停用，严禁泄露与展开上下文
            if (!IsSourceAllowed(file.Source, enabledSources, hasConfiguredSources))
            {
                continue;
            }
            if (request.Sources is { Count: > 0 } && (file.Source == null || !request.Sources.Contains(file.Source, StringComparer.OrdinalIgnoreCase)))
                continue;

            string fileTitle = file.Title ?? file.FileName ?? Path.GetFileName(file.Path ?? string.Empty);
            string filePath = file.Path ?? string.Empty;
            string fileSource = file.Source ?? string.Empty;

            // 获取相邻分段并补齐所属文件信息
            var adjacentChunks = await GetAdjacentChunksAsync(chunk, request.ExpandContext, fileTitle, filePath, fileSource);
            expandedChunks.AddRange(adjacentChunks);
        }

        var fullContext = string.Join("\n\n---\n\n", expandedChunks.Select(c => c.Content));

        return new DrillDownResponse
        {
            ExpandedChunks = expandedChunks,
            FullContext = fullContext
        };
    }

    /// <summary>
    /// 应用过滤条件
    /// </summary>
    private IEnumerable<SearchResult> ApplyFilters(IEnumerable<SearchResult> results, SearchFilter? filters)
    {
        if (filters == null) return results;
        var filtered = results;

        if (filters.Folders?.Count > 0)
        {
            filtered = filtered.Where(r =>
                filters.Folders.Any(f =>
                {
                    // 标准化：统一使用 '/' 分隔符，去除尾部斜杠
                    var folder = f.Replace('\\', '/').TrimEnd('/');
                    var filePath = r.FilePath.Replace('\\', '/');

                    // 必须是完整路径段：后面跟着分隔符，或者就是文件本身在该目录下
                    return filePath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(filePath, folder, StringComparison.OrdinalIgnoreCase);
                }));
        }

        return filtered;
    }

    /// <summary>
    /// 流行度去偏
    /// </summary>
    private IEnumerable<SearchResult> DebiasByPopularity(IEnumerable<SearchResult> results)
    {
        // 简化实现：降低热门文件的分数
        var fileCounts = results
            .GroupBy(r => r.FileId)
            .ToDictionary(g => g.Key, g => g.Count());

        return results.Select(r =>
        {
            var count = fileCounts.GetValueOrDefault(r.FileId, 1);
            var penalty = 1.0f / (1.0f + MathF.Log(count) * 0.1f);
            r.Score *= penalty;
            return r;
        }).OrderByDescending(r => r.Score);
    }

    /// <summary>
    /// 构建分段结果
    /// </summary>
    private List<ChunkResult> BuildChunkResults(IEnumerable<SearchResult> results)
    {
        return results.Select(r => SearchResultAdapter.ToChunkResult(r)).ToList();
    }

    /// <summary>
    /// 构建文件摘要
    /// </summary>
    private List<FileSummary> BuildFileSummaries(IEnumerable<SearchResult> results)
    {
        return results
            .GroupBy(r => r.FileId)
            .Select(g => new FileSummary
            {
                Id = g.Key,
                Path = g.First().FilePath,
                Title = g.First().Title,
                ChunkCount = g.Count()
            })
            .ToList();
    }

    /// <summary>
    /// 构建上下文（委托策略模式，并支持连续分块压缩）
    /// </summary>
    private string BuildContext(
        List<ChunkResult> chunks,
        int maxTokens,
        ContextFormat format = ContextFormat.Standard,
        bool mergeAdjacent = true)
    {
        var chunksForContext = mergeAdjacent
            ? AdjacentChunkCompactor.CompactAdjacentChunks(chunks)
            : chunks;

        var strategy = ContextFormatStrategyFactory.GetStrategy(format);
        return strategy.FormatContext(chunksForContext, maxTokens);
    }

    /// <summary>
    /// 构建 Prompt（委托策略模式）
    /// </summary>
    private string BuildPrompt(
        string query,
        string context,
        ContextFormat format = ContextFormat.Standard)
    {
        var strategy = ContextFormatStrategyFactory.GetStrategy(format);
        return strategy.FormatPrompt(query, context);
    }

    /// <summary>
    /// 获取相邻分段
    /// </summary>
    private async Task<List<ChunkResult>> GetAdjacentChunksAsync(
        ChunkRecord originChunk,
        int expandContext,
        string fileTitle = "",
        string filePath = "",
        string source = "")
    {
        var chunks = await _vectorStore.GetAdjacentChunksByFileAsync(
            originChunk.FileId,
            originChunk.Id,
            expandContext);

        var chunkList = chunks.ToList();
        if (chunkList.Count == 0)
        {
            return new List<ChunkResult>();
        }

        return chunkList
            .Select(c =>
            {
                bool isCenter = string.Equals(c.Id, originChunk.Id, StringComparison.OrdinalIgnoreCase);
                string title = !string.IsNullOrEmpty(fileTitle) ? fileTitle : (!string.IsNullOrEmpty(filePath) ? Path.GetFileName(filePath) : "文档片段");

                return new ChunkResult
                {
                    RefId = c.Id,
                    FileId = c.FileId,
                    FilePath = filePath,
                    Source = source,
                    Title = title,
                    Content = c.Content,
                    StartLine = c.StartLine,
                    EndLine = c.EndLine,
                    HeadingPath = c.HeadingPath,
                    Score = isCenter ? 1.0f : 0.0f,
                    ObsidianLink = SearchResultAdapter.FormatObsidianLink(filePath, c.StartLine, c.EndLine, title)
                };
            })
            .ToList();
    }

    /// <summary>
    /// 图扩展：对每个召回结果，查找其 wiki-link 邻居文件的 chunks，追加到候选集。
    /// 邻居 chunks 初始分数设为直接召回结果的最低分乘以衰减系数，确保精排后不会盲目排前。
    /// </summary>
    private async Task<List<SearchResult>> ExpandWithGraphAsync(
        List<SearchResult> results,
        float[] queryVector,
        SearchConfig config,
        HashSet<string> enabledSources,
        SearchFilter? filters,
        CancellationToken ct)
    {
        if (_graphStore == null) return results;

        var depth    = Math.Clamp(config.GraphExpansionDepth,    1, 2);
        var maxNodes = Math.Clamp(config.GraphExpansionMaxNodes, 1, 10);
        var existingChunkIds = results.Select(r => r.ChunkId).ToHashSet();
        var existingFileIds  = results.Select(r => r.FileId).ToHashSet();
        var additions = new List<SearchResult>();
        var traversalCache = new Dictionary<string, GraphTraversalResult>(StringComparer.OrdinalIgnoreCase);

        // 保底分：向量全零（模拟模式）时退回固定衰减值
        var fallbackScore = results.Min(r => r.Score) * 0.6f;

        // 先对同一文件去重，避免同一文档的多个 chunk 反复做图遍历
        var seedResults = results
            .Where(r => !string.IsNullOrEmpty(r.FilePath))
            .OrderByDescending(r => r.Score)
            .GroupBy(r => r.FilePath.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        foreach (var result in seedResults)
        {
            var nodeId = result.FilePath.Replace('\\', '/').TrimStart('/');

            try
            {
                if (!traversalCache.TryGetValue(nodeId, out var traversal))
                {
                    traversal = await _graphStore.GetNeighborsAsync(nodeId, depth, ct: ct);
                    traversalCache[nodeId] = traversal;
                }

                var neighborNodes = traversal.Nodes
                    .Where(n => n.Id != nodeId)
                    .Take(maxNodes)
                    .ToList();

                foreach (var neighbor in neighborNodes)
                {
                    if (existingFileIds.Contains(neighbor.Id)) continue;

                    // 一次性拉取候选 chunk 的向量，避免 N+1 查询
                    var candidateIds = neighbor.ChunkIds
                        .Where(cId => !existingChunkIds.Contains(cId))
                        .Take(10)
                        .ToList();

                    if (candidateIds.Count == 0) continue;

                    var candidateVectors = await _vectorStore.GetVectorsByChunkIdsAsync(candidateIds, ct);
                    string? bestChunkId = null;
                    float bestSim = -1;

                    foreach (var cId in candidateIds)
                    {
                        if (!candidateVectors.TryGetValue(cId, out var vec)) continue;

                        var sim = ReferenceRAG.Core.Helpers.MathHelper.CosineSimilarity(queryVector, vec.Vector);
                        if (sim > bestSim)
                        {
                            bestSim = sim;
                            bestChunkId = cId;
                        }
                    }

                    if (bestChunkId == null) continue;

                    var bestChunk = await _vectorStore.GetChunkAsync(bestChunkId, ct);
                    if (bestChunk == null) continue;

                    var file = await _vectorStore.GetFileAsync(bestChunk.FileId, ct);
                    if (file == null) continue;
                    if (!IsSourceAllowed(file.Source, enabledSources, _configManager.Load().Sources.Count > 0)) continue;
                    if (filters?.Folders?.Count > 0)
                    {
                        bool inFolder = filters.Folders.Any(f =>
                        {
                            var folder = f.Replace('\\', '/').TrimEnd('/');
                            var filePath = file.Path.Replace('\\', '/');
                            return filePath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(filePath, folder, StringComparison.OrdinalIgnoreCase);
                        });
                        if (!inFolder) continue;
                    }

                    // 用实际余弦相似度作为初始分；若向量为空则退回保底分
                    var score = bestSim > 0 ? bestSim : fallbackScore;

                    additions.Add(new SearchResult
                    {
                        ChunkId    = bestChunk.Id,
                        FileId     = bestChunk.FileId,
                        FilePath   = file.Path,
                        Title      = file.Title ?? file.FileName,
                        Content    = bestChunk.Content,
                        Score      = score,
                        Source     = file.Source ?? string.Empty,
                        StartLine  = bestChunk.StartLine,
                        EndLine    = bestChunk.EndLine,
                        HeadingPath = bestChunk.HeadingPath
                    });

                    existingChunkIds.Add(bestChunk.Id);
                    existingFileIds.Add(bestChunk.FileId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "图扩展失败: {NodeId}", nodeId);
            }
        }

        if (additions.Count > 0)
            _logger.LogInformation("图扩展: +{Count} 个邻居 chunks（共 {Total} 个候选）",
                additions.Count, results.Count + additions.Count);

        return results.Concat(additions).ToList();
    }

}
