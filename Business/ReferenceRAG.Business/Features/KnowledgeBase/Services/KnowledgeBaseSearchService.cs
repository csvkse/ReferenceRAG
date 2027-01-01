using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Business.Features.Search.Cognitive;
using ReferenceRAG.Core.Features.DocumentExtraction.Metadata;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.ModelManagement.Services;
using ReferenceRAG.Core.Features.Search.Fusion;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Tracing;
using ReferenceRAG.Core.Tracing.Diagnostics;
using ReferenceRAG.Infrastructure.Features.Resilience;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>
/// 跨知识库受控扇出检索与单轨统一服务实现
/// </summary>
public sealed class KnowledgeBaseSearchService : IKnowledgeBaseSearchService
{
    private readonly ICatalogStore _catalog;
    private readonly IKnowledgeBaseStorageManager _storageManager;
    private readonly ISearchFusionStrategy _fusionStrategy;
    private readonly ILogger<KnowledgeBaseSearchService>? _logger;
    private readonly ConfigManager? _configManager;
    private readonly IEmbeddingService? _embeddingService;
    private readonly IEmbeddingAdapterResolver? _adapterResolver;
    private readonly IKnowledgeBaseService? _kbService;
    private readonly IRerankService? _rerankService;
    private readonly ISearchTraceRingBuffer? _traceRingBuffer;
    private readonly IMultiHopAssistStrategyFactory? _multiHopAssistFactory;
    private readonly ResilienceCircuitBreaker _circuitBreaker;
    private static readonly ConcurrentDictionary<string, (DateTimeOffset OpenUntilUtc, string Reason)> _specCircuitBreakers = new(StringComparer.OrdinalIgnoreCase);

    public KnowledgeBaseSearchService(
        ICatalogStore catalog,
        IKnowledgeBaseStorageManager storageManager,
        ISearchFusionStrategy? fusionStrategy = null,
        ILogger<KnowledgeBaseSearchService>? logger = null,
        ConfigManager? configManager = null,
        IEmbeddingService? embeddingService = null,
        ResilienceCircuitBreaker? circuitBreaker = null,
        IEmbeddingAdapterResolver? adapterResolver = null,
        IKnowledgeBaseService? kbService = null,
        IRerankService? rerankService = null,
        ISearchTraceRingBuffer? traceRingBuffer = null,
        IMultiHopAssistStrategyFactory? multiHopAssistFactory = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
        _fusionStrategy = fusionStrategy ?? new RrfSearchFusionStrategy(k: 60);
        _logger = logger;
        _configManager = configManager;
        _embeddingService = embeddingService;
        _adapterResolver = adapterResolver;
        _kbService = kbService;
        _rerankService = rerankService;
        _traceRingBuffer = traceRingBuffer;
        _multiHopAssistFactory = multiHopAssistFactory;
        _circuitBreaker = circuitBreaker ?? new ResilienceCircuitBreaker(failureThreshold: 3, breakDuration: TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// 统一知识库单轨检索入口
    /// </summary>
    public async Task<KnowledgeBaseSearchResponse> SearchAsync(
        KnowledgeBaseSearchRequest request,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();

        var ownsTimeline = !SearchTimeline.IsActive;
        var timeline = SearchTimeline.BeginRequest(out var timelineScope);

        var traceId = timeline.TraceId;
        using var logScope = _logger?.BeginScope("SearchTraceId={SearchTraceId}", traceId);
        var root = TimingScope.Begin("request.kb-search", SpanCategory.Request, "知识库单轨检索请求");
        root.AddAttribute("traceId", timeline.TraceId);
        root.AddAttribute("queryLength", request.Query?.Length.ToString());

        var capture = new TraceCaptureContext();
        KnowledgeBaseSearchResponse response;
        try
        {
            root.AddAttribute("mode", request.Mode);
            response = await SearchUnifiedCoreAsync(request, traceId, sw, warnings, capture, ct);
            root.SetOutput(response.Hits.Count);
            root.AddAttribute("status", response.Completeness);
        }
        catch (Exception ex)
        {
            root.Fail(ex);
            root.Dispose();
            if (ownsTimeline)
            {
                try
                {
                    var errChain = timeline.Complete(sw.ElapsedMilliseconds);
                    ex.Data["SearchTimingChain"] = errChain;
                    TryRecordToRingBuffer(request, response: null, errChain, capture, sw.ElapsedMilliseconds, ex);
                }
                finally { timelineScope.Dispose(); }
            }
            throw;
        }

        root.Dispose();

        if (ownsTimeline)
        {
            var chain = timeline.Complete((long)response.ElapsedMs);
            response = response with { TimingChain = chain };
            TryRecordToRingBuffer(request, response, chain, capture, (long)response.ElapsedMs, error: null);
            timelineScope.Dispose();
        }

        return response;
    }

    private sealed class TraceCaptureContext
    {
        public IReadOnlyList<string> KnowledgeBaseIds { get; set; } = Array.Empty<string>();
        public RecallFilterStats? AggregatedFilterStats { get; set; }
        public bool RerankExecuted { get; set; }
        public bool RerankDegraded { get; set; }
        public List<DegradationCauseDto> DegradationCauses { get; } = new();
        public List<CandidateTraceSummary> CandidateTraces { get; } = new();
    }

    private void TryRecordToRingBuffer(
        KnowledgeBaseSearchRequest request,
        KnowledgeBaseSearchResponse? response,
        TimingChain chain,
        TraceCaptureContext capture,
        long totalMs,
        Exception? error)
    {
        if (_traceRingBuffer == null || !_traceRingBuffer.Options.Enabled) return;

        try
        {
            var opts = _traceRingBuffer.Options;
            var (preview, hash, qLen) = TraceRedactionHelper.RedactQuery(request.Query, opts);
            var sanitizedChain = TraceRedactionHelper.SanitizeTimingChain(chain, opts);

            IReadOnlyList<HitScoreTraceSummary> hitTraces = Array.Empty<HitScoreTraceSummary>();
            if (response != null && response.Hits.Count > 0)
            {
                var maxHits = Math.Clamp(opts.MaxHitTracesPerRecord, 1, 50);
                var count = Math.Min(response.Hits.Count, maxHits);
                var arr = new HitScoreTraceSummary[count];
                for (int i = 0; i < count; i++)
                {
                    var h = response.Hits[i];
                    arr[i] = new HitScoreTraceSummary(
                        Rank: i + 1,
                        KnowledgeBaseId: h.KnowledgeBaseId,
                        DocumentId: h.DocumentId,
                        ChunkId: h.CitationRef.ChunkId,
                        FinalScore: h.Score,
                        Channels: h.Channels,
                        ScoreTrace: h.ScoreTrace);
                }
                hitTraces = arr;
            }

            var record = new SearchTraceRecord
            {
                TraceId = chain.TraceId,
                RecordedAtUtc = DateTimeOffset.UtcNow,
                EntryPoint = ResolveEntryPoint(request),
                RequestedMode = response?.RequestedMode ?? request.Mode ?? "auto",
                Outcome = error != null ? "error" : (response?.Outcome ?? "no_match"),
                Completeness = error != null ? "error" : (response?.Completeness ?? "complete"),
                QueryPreview = preview,
                QueryHash = hash,
                QueryLength = qLen,
                KnowledgeBaseIds = capture.KnowledgeBaseIds.Count > 0
                    ? capture.KnowledgeBaseIds
                    : (request.KnowledgeBaseIds ?? Array.Empty<string>()),
                TotalMs = totalMs,
                HitCount = response?.Hits.Count ?? 0,
                Degraded = response?.Degraded ?? false,
                IndexDegraded = response?.IndexDegraded ?? false,
                EarlyPruned = response?.EarlyPruned ?? false,
                RerankExecuted = capture.RerankExecuted,
                RerankDegraded = capture.RerankDegraded,
                DegradationReason = response?.DegradationReason,
                DegradationCauses = capture.DegradationCauses.ToArray(),
                ErrorType = error?.GetType().Name,
                AggregatedFilterStats = capture.AggregatedFilterStats,
                TimingChain = sanitizedChain,
                HitTraces = hitTraces,
                CandidateTraces = capture.CandidateTraces.ToArray()
            };

            _traceRingBuffer.Record(record);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[KnowledgeBaseSearchService] 写入 SearchTraceRingBuffer 失败（已忽略，不影响检索主链路）");
        }
    }

    private static string ResolveEntryPoint(KnowledgeBaseSearchRequest request)
    {
        var source = request.Caller?.ClientId;
        if (string.IsNullOrWhiteSpace(source)) return "kb_search";
        if (source.Contains("mcp", StringComparison.OrdinalIgnoreCase)) return "mcp";
        if (source.Contains("chat", StringComparison.OrdinalIgnoreCase)) return "chat";
        if (source.Contains("workflow", StringComparison.OrdinalIgnoreCase)) return "workflow";
        return "kb_search";
    }

    private static RecallFilterStats? AggregateFilterStats(IReadOnlyList<RecallSnapshot> snapshots)
    {
        int pre = 0, post = 0, byDate = 0, byCat = 0, bySrc = 0;
        bool any = false;
        string? granularity = null;
        bool exact = true;

        foreach (var s in snapshots)
        {
            if (s.FilterStats is not { HasAnyFilterActivity: true } fs) continue;
            any = true;
            pre += fs.PreFilterCandidates;
            post += fs.PostFilterCandidates;
            byDate += fs.FilteredByDate;
            byCat += fs.FilteredByCategory;
            bySrc += fs.FilteredBySource;
            granularity ??= fs.Granularity;
            if (!string.Equals(granularity, fs.Granularity, StringComparison.Ordinal))
                granularity = "mixed";
            exact &= fs.IsExact;
        }

        return any
            ? new RecallFilterStats(pre, post, byDate, byCat, bySrc, granularity ?? "chunk", exact)
            : null;
    }

    /// <summary>
    /// 兼容旧版跨知识库检索入口（内部直接复用单轨检索能力）
    /// </summary>
    public async Task<CrossKnowledgeBaseSearchResponse> SearchAsync(
        CrossKnowledgeBaseSearchRequest request,
        CancellationToken ct = default)
    {
        var unifiedRequest = (KnowledgeBaseSearchRequest)request;
        var unifiedResponse = await SearchAsync(unifiedRequest, ct);
        return (CrossKnowledgeBaseSearchResponse)unifiedResponse;
    }

    private async Task<KnowledgeBaseSearchResponse> SearchUnifiedCoreAsync(
        KnowledgeBaseSearchRequest request,
        string traceId,
        Stopwatch sw,
        List<string> warnings,
        TraceCaptureContext capture,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return new KnowledgeBaseSearchResponse(
                Outcome: "no_match",
                Completeness: "complete",
                RequestedMode: request.Mode ?? "auto",
                Hits: Array.Empty<KnowledgeEvidenceHit>(),
                Executions: Array.Empty<KnowledgeBaseExecutionRecord>(),
                TraceId: traceId,
                ElapsedMs: sw.ElapsedMilliseconds,
                Warnings: warnings
            ) { Query = request.Query ?? "" };
        }

        var mode = (request.Mode ?? "auto").Trim().ToLowerInvariant();
        if (mode is not ("auto" or "lexical" or "semantic" or "hybrid"))
        {
            throw new ArgumentException($"不支持的检索模式: '{request.Mode}'。支持模式: auto, lexical, semantic, hybrid。");
        }

        // 显式空数组返回 400
        if (request.KnowledgeBaseIds != null && request.KnowledgeBaseIds.Count == 0)
        {
            throw new ArgumentException("knowledgeBaseIds 不能为空数组。如需检索全部可用知识库，请省略该参数或传 null。");
        }

        // 规范化库数量上限（至多 8 库扇出）
        if (request.KnowledgeBaseIds != null && request.KnowledgeBaseIds.Count > 8)
        {
            throw new ArgumentException("超出服务端知识库数量上限（单次最多支持 8 个知识库）。");
        }

        // 约束 connectorId / pathPrefix 规则
        if (!string.IsNullOrWhiteSpace(request.ConnectorId) || !string.IsNullOrWhiteSpace(request.PathPrefix))
        {
            if (request.KnowledgeBaseIds == null || request.KnowledgeBaseIds.Count != 1)
            {
                throw new ArgumentException("指定 connectorId 或 pathPrefix 时，必须且只能指定一个确切的 knowledgeBaseId。");
            }
            if (!string.IsNullOrWhiteSpace(request.PathPrefix) && request.PathPrefix.Contains(".."))
            {
                throw new ArgumentException("pathPrefix 必须是规范化的相对路径，不能包含 '..'。");
            }
        }

        var documentIds = request.DocumentIds;
        if (documentIds != null)
        {
            if (request.KnowledgeBaseIds is not { Count: 1 } || string.IsNullOrWhiteSpace(request.KnowledgeBaseIds[0]))
                throw new ArgumentException("指定 documentIds 时必须指定一个知识库。");
            if (documentIds.Count is 0 or > 32 || documentIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128))
                throw new ArgumentException("documentIds 必须包含 1 至 32 个有效文档 ID。");
            documentIds = documentIds.Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        }

        var metadataFilter = DateRangeFilterNormalizer.Normalize(
            request.DateFrom,
            request.DateTo,
            request.Category,
            request.SourceId);

        var caller = request.Caller;
        if (caller == null && request.AuthorizedSourceNames != null)
        {
            caller = new SearchCaller("legacy", IsAdmin: false, AuthorizedSourceNames: request.AuthorizedSourceNames);
        }

        List<string> targetKbIds;
        if (request.KnowledgeBaseIds != null)
        {
            // 显式请求采用全部目标可用才执行的约定，无权访问则直接抛出 UnauthorizedAccessException
            if (caller != null && !caller.IsAdmin && caller.AuthorizedKnowledgeBaseIds != null)
            {
                var allowedSet = new HashSet<string>(caller.AuthorizedKnowledgeBaseIds, StringComparer.OrdinalIgnoreCase);
                foreach (var id in request.KnowledgeBaseIds)
                {
                    if (!allowedSet.Contains(id))
                    {
                        throw new UnauthorizedAccessException($"无权访问知识库 '{id}' 或该知识库不可见。");
                    }
                }
            }
            targetKbIds = request.KnowledgeBaseIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        else
        {
            var allKbs = await _catalog.ListKnowledgeBasesAsync(ct);
            var enabledKbs = allKbs.Where(k => k.Enabled).ToList();
            if (caller != null && !caller.IsAdmin && caller.AuthorizedKnowledgeBaseIds != null)
            {
                var allowedSet = new HashSet<string>(caller.AuthorizedKnowledgeBaseIds, StringComparer.OrdinalIgnoreCase);
                targetKbIds = enabledKbs.Where(k => allowedSet.Contains(k.Id)).Select(k => k.Id).ToList();
            }
            else if (caller?.AuthorizedSourceNames != null)
            {
                var accessible = await ListAccessibleKnowledgeBasesAsync(caller.AuthorizedSourceNames, ct);
                targetKbIds = accessible.Select(k => k.Id).ToList();
            }
            else
            {
                targetKbIds = enabledKbs.Select(k => k.Id).ToList();
            }
        }

        if (targetKbIds.Count == 0 || (caller != null && !caller.IsAdmin && caller.AuthorizedSourceNames is { Count: 0 }) || request.AuthorizedSourceNames is { Count: 0 })
        {
            if (documentIds != null) throw new UnauthorizedAccessException("指定的文档范围不可用。");
            return new KnowledgeBaseSearchResponse(
                Outcome: "insufficient_evidence",
                Completeness: "complete",
                RequestedMode: mode,
                Hits: Array.Empty<KnowledgeEvidenceHit>(),
                Executions: Array.Empty<KnowledgeBaseExecutionRecord>(),
                TraceId: traceId,
                ElapsedMs: sw.ElapsedMilliseconds,
                Warnings: new[] { "当前无可用或有权的知识库 (scope_empty)" }
            ) { Query = request.Query };
        }

        var kbDefs = new Dictionary<string, KnowledgeBaseDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var kbId in targetKbIds)
        {
            var kbDef = await _catalog.GetKnowledgeBaseAsync(kbId, ct);
            if (kbDef == null || !kbDef.Enabled)
            {
                if (request.KnowledgeBaseIds != null)
                {
                    throw new UnauthorizedAccessException($"知识库 '{kbId}' 不存在或不可用。");
                }
                continue;
            }
            kbDefs[kbId] = kbDef;
        }

        if (kbDefs.Count == 0)
        {
            return new KnowledgeBaseSearchResponse(
                Outcome: "insufficient_evidence",
                Completeness: "complete",
                RequestedMode: mode,
                Hits: Array.Empty<KnowledgeEvidenceHit>(),
                Executions: Array.Empty<KnowledgeBaseExecutionRecord>(),
                TraceId: traceId,
                ElapsedMs: sw.ElapsedMilliseconds,
                Warnings: new[] { "当前无可用或有权的知识库 (scope_empty)" }
            ) { Query = request.Query };
        }

        var embeddingEnabled = _configManager?.Load().Indexing.EmbeddingEnabled ?? true;
        float[]? queryVector = request.QueryVector;
        var specQueryVectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var specQueryErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool isDegraded = false;
        string? degradationReason = null;

        // 纯词法检索严格跳过 Embedding 推理（零模型调用）
        bool needEmbedding;
        if (mode == "lexical" || request.UseLexicalTokenizer)
        {
            needEmbedding = false;
        }
        else if (mode == "auto")
        {
            var allPureLexical = kbDefs.Values.All(k => k.IsPureLexical || string.Equals(k.EmbeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase));
            needEmbedding = !allPureLexical;
        }
        else
        {
            needEmbedding = true;
        }

        // 按目标知识库自己的 EmbeddingSpec 编码查询向量（根治全局模型与独立书架/知识库模型维度或语义空间不一致导致的静默降级）
        if (needEmbedding && (queryVector == null || queryVector.Length == 0))
        {
            var distinctSpecs = kbDefs.Values
                .Where(k => !k.IsPureLexical && !string.Equals(k.EmbeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase))
                .Select(k => k.EmbeddingSpecId)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var globalModelName = _configManager?.Load()?.Embedding?.ModelName;
            var globalDim = _embeddingService?.Dimension ?? 0;

            var specTasks = distinctSpecs.Select(async specId =>
            {
                using var resolve = TimingScope.Begin("embed.resolve", SpanCategory.Phase, "向量规格与服务判断");
                resolve.AddAttribute("spec", specId);
                if (!embeddingEnabled)
                {
                    resolve.AddAttribute("reason", "embedding_disabled");
                    return (SpecId: specId, Vector: (float[]?)null, Error: (string?)"Embedding 服务未启用，已降级为词法检索", Warning: (string?)null, Simulated: false);
                }

                if (_specCircuitBreakers.TryGetValue(specId, out var cb))
                {
                    if (DateTimeOffset.UtcNow < cb.OpenUntilUtc)
                    {
                        resolve.AddAttribute("reason", "spec_circuit_open");
                        return (SpecId: specId, Vector: (float[]?)null, Error: (string?)$"向量模型断路器冷却中 ({specId}): {cb.Reason}", Warning: (string?)null, Simulated: false);
                    }
                    _specCircuitBreakers.TryRemove(specId, out _);
                }

                try
                {
                    EmbeddingSpec? spec = null;
                    if (_adapterResolver != null)
                    {
                        spec = await _catalog.GetEmbeddingSpecAsync(specId, ct);
                        if (spec == null && _kbService != null)
                        {
                            var allSpecs = await _kbService.ListEmbeddingSpecsAsync(ct);
                            spec = allSpecs.FirstOrDefault(s => string.Equals(s.Id, specId, StringComparison.OrdinalIgnoreCase));
                        }
                    }

                    bool isCustomOrRemoteSpec = spec != null && (
                        string.Equals(spec.IngestionBackend, "OpenAiApi", StringComparison.OrdinalIgnoreCase) ||
                        spec.Id.StartsWith("prov_", StringComparison.OrdinalIgnoreCase) ||
                        !string.IsNullOrWhiteSpace(spec.IngestionBaseUrl) ||
                        (globalDim > 0 && spec.Dimension > 0 && spec.Dimension != globalDim) ||
                        (!string.IsNullOrWhiteSpace(globalModelName) && !string.Equals(spec.ModelName, globalModelName, StringComparison.OrdinalIgnoreCase)));

                    if (isCustomOrRemoteSpec && _adapterResolver != null && spec != null)
                    {
                        using var embedSpan = TimingScope.Begin("embed.infer.spec", SpanCategory.ModelLoad, $"按库规格推理查询向量 ({spec.Id})");
                        await using var adapter = await _adapterResolver.CreateForSpecAsync(spec, ct);
                        var batch = await adapter.EncodeBatchAsync(new[] { request.Query }, spec.QueryPrefix, ct);
                        if (batch is { Length: > 0 } && batch[0] is { Length: > 0 })
                        {
                            _specCircuitBreakers.TryRemove(specId, out _);
                            embedSpan.SetOutput(batch[0].Length);
                            return (SpecId: specId, Vector: (float[]?)batch[0], Error: (string?)null, Warning: (string?)null, Simulated: false);
                        }
                    }

                    // 回退使用全局 _embeddingService（仅当规格与全局兼容或未注入 _adapterResolver）
                    if (_embeddingService == null)
                    {
                        resolve.AddAttribute("reason", "embedding_disabled");
                        return (SpecId: specId, Vector: (float[]?)null, Error: (string?)"Embedding 服务未启用，已降级为词法检索", Warning: (string?)null, Simulated: false);
                    }
                    else if (_circuitBreaker.IsOpen)
                    {
                        resolve.AddAttribute("reason", "circuit_open");
                        return (SpecId: specId, Vector: (float[]?)null, Error: (string?)"向量模型断路器开启，已降级为词法检索", Warning: (string?)null, Simulated: false);
                    }
                    else if (spec != null && globalDim > 0 && spec.Dimension > 0 && spec.Dimension != globalDim)
                    {
                        resolve.AddAttribute("reason", "dimension_mismatch");
                        return (SpecId: specId, Vector: (float[]?)null, Error: (string?)$"查询向量维度({globalDim})与知识库规格 {specId} ({spec.Dimension}) 不匹配", Warning: (string?)null, Simulated: false);
                    }
                    else
                    {
                        using var embedSpan = TimingScope.Begin("embed.infer", SpanCategory.ModelLoad, "查询向量推理");
                        var vec = await _embeddingService.EncodeAsync(request.Query, EmbeddingMode.Query, ct);
                        embedSpan.SetOutput(vec.Length);
                        bool simulated = _embeddingService.IsSimulationMode;
                        string? warn = null;
                        if (simulated)
                        {
                            embedSpan.AddAttribute("reason", "embedding_simulated");
                            warn = $"{specId}: embedding_simulated";
                        }
                        _circuitBreaker.RecordSuccess();
                        _specCircuitBreakers.TryRemove(specId, out _);
                        return (SpecId: specId, Vector: (float[]?)vec, Error: (string?)null, Warning: warn, Simulated: simulated);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    resolve.Fail(ex);
                    resolve.AddAttribute("reason", "embedding_failed");
                    _circuitBreaker.RecordFailure();
                    var isAuthError = ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase);
                    var cooldown = isAuthError ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30);
                    _specCircuitBreakers[specId] = (DateTimeOffset.UtcNow.Add(cooldown), ex.Message);
                    _logger?.LogWarning(ex, "[KnowledgeBaseSearchService] 查询向量编码失败 (spec={SpecId}, cooldown={CooldownSec}s): {Msg}", specId, (int)cooldown.TotalSeconds, ex.Message);
                    return (SpecId: specId, Vector: (float[]?)null, Error: (string?)$"向量模型异常 ({specId}): {ex.Message}", Warning: (string?)null, Simulated: false);
                }
            }).ToList();

            var specResults = await Task.WhenAll(specTasks);
            foreach (var r in specResults)
            {
                if (r.Vector is { Length: > 0 })
                {
                    specQueryVectors[r.SpecId] = r.Vector;
                    queryVector ??= r.Vector;
                }
                if (r.Error != null)
                {
                    specQueryErrors[r.SpecId] = r.Error;
                    capture.DegradationCauses.Add(new DegradationCauseDto("embed", "spec_embedding_error", r.Error, null, r.SpecId));
                }
                if (r.Warning != null)
                {
                    warnings.Add(r.Warning);
                }
                if (r.Simulated)
                {
                    isDegraded = true;
                    degradationReason ??= "当前查询向量由模拟服务生成，不能作为有效语义召回依据";
                }
            }

            // 如果全部非词法库都没拿到查询向量
            if (distinctSpecs.Count > 0 && specQueryVectors.Count == 0 && queryVector == null)
            {
                var firstErr = specQueryErrors.Values.FirstOrDefault() ?? "Embedding 服务未启用，已降级为词法检索";
                if (mode == "semantic" && !request.AllowDegrade)
                {
                    throw new InvalidOperationException(firstErr);
                }
                isDegraded = true;
                degradationReason = firstErr;
            }
            else if (specQueryErrors.Count > 0)
            {
                isDegraded = true;
                degradationReason = specQueryErrors.Values.First();
            }
        }

        // 可选 Rerank 重排阶段（支持 LazyRerankService 按需懒加载，不前置检查 IsLoaded 以免阻断首次加载）
        var rerankEnabled = _rerankService != null
            && (_configManager == null || (_configManager.Load()?.Rerank?.Enabled ?? false));
        var experiment = request.Experiment;
        var budget = SearchCandidateBudget.Resolve(request.TopK, mode, rerankEnabled, experiment?.Arm);
        var snapshots = new List<RecallSnapshot>();
        var executions = new List<KnowledgeBaseExecutionRecord>();
        var effectiveKbIds = kbDefs.Keys.ToList();

        var fanoutScope = TimingScope.Begin("kb.fanout", SpanCategory.Phase, $"跨库扇出检索（{effectiveKbIds.Count} 库）");
        fanoutScope.SetInput(effectiveKbIds.Count);

        var tasks = effectiveKbIds.Select(async kbId =>
        {
            var recallSpan = TimingScope.Begin("kb.recall", SpanCategory.Io, "知识库召回");
            recallSpan.AddAttribute("kbId", kbId);
            var plannedChannels = new List<string>();
            try
            {
                var kbDef = kbDefs[kbId];
                var isKbPureLexical = kbDef.IsPureLexical || string.Equals(kbDef.EmbeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase);
                float[]? kbResolvedQueryVector = request.QueryVector is { Length: > 0 }
                    ? request.QueryVector
                    : (specQueryVectors.TryGetValue(kbDef.EmbeddingSpecId, out var sv) ? sv : queryVector);

                if (isKbPureLexical)
                {
                    plannedChannels.Add("lexical");
                }
                else if (mode == "lexical" || request.UseLexicalTokenizer || (kbResolvedQueryVector == null && request.AllowDegrade))
                {
                    plannedChannels.Add("lexical");
                }
                else if (mode == "semantic")
                {
                    plannedChannels.Add("vector");
                }
                else // hybrid or auto
                {
                    plannedChannels.Add("lexical");
                    if (kbResolvedQueryVector != null && kbResolvedQueryVector.Length > 0)
                    {
                        plannedChannels.Add("vector");
                    }
                }

                var missingVector = (mode is "hybrid" or "semantic") && !request.UseLexicalTokenizer
                    && !plannedChannels.Contains("vector");
                recallSpan.AddAttribute("planned", string.Join(",", plannedChannels));
                if (isKbPureLexical && mode == "semantic" && !request.AllowDegrade)
                {
                    recallSpan.AddAttribute("reason", "mode_unavailable");
                    recallSpan.SetDetail("纯词法库不支持语义检索");
                    return (KbId: kbId, Success: false, Snapshot: (RecallSnapshot?)null, PlannedChannels: (IReadOnlyList<string>)plannedChannels, CompletedChannels: (IReadOnlyList<string>)Array.Empty<string>(), ReasonCode: "mode_unavailable");
                }

                IStorageLease? lease = null;
                var leaseSpan = TimingScope.Begin("kb.lease", SpanCategory.LockWait, "知识库存储租约获取");
                var leaseSw = Stopwatch.StartNew();
                try
                {
                    lease = await _storageManager.AcquireLeaseAsync(kbId, StorageAccess.ReadOnly, ct);
                }
                finally
                {
                    leaseSw.Stop();
                    leaseSpan.SetWait(leaseSw.ElapsedMilliseconds);
                    leaseSpan.SetDetail($"租约获取 {leaseSw.ElapsedMilliseconds}ms");
                    leaseSpan.Dispose();
                }

                await using (lease)
                {
                    KnowledgeBaseFileAuthorization? auth = null;
                    if (caller?.AuthorizedSourceNames != null && _configManager != null)
                    {
                        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(kbId, ct);
                        auth = new KnowledgeBaseFileAuthorization(_configManager, caller.AuthorizedSourceNames, connectors);
                    }
                    else if (documentIds != null && caller?.AuthorizedSourceNames != null)
                    {
                        throw new UnauthorizedAccessException("指定的文档范围不可用。");
                    }

                    var effectiveFolders = request.Folders?.ToList() ?? new List<string>();
                    if (documentIds == null && !string.IsNullOrWhiteSpace(request.PathPrefix))
                    {
                        effectiveFolders.Add(request.PathPrefix);
                    }
                    var topKCandidate = budget.Recall;
                    var kbUseLexical = plannedChannels.Contains("lexical");
                    var kbQueryVector = plannedChannels.Contains("vector") ? kbResolvedQueryVector : null;

                    var effectiveAllowDegrade = request.AllowDegrade || (mode == "auto" && kbUseLexical);
                    var snapshot = await lease.Store.RecallAsync(new RecallRequest(
                        Query: request.Query,
                        TopK: topKCandidate,
                        QueryVector: kbQueryVector,
                        UseLexicalTokenizer: kbUseLexical,
                        AllowDegrade: effectiveAllowDegrade,
                        ConnectorId: request.ConnectorId,
                        Folders: effectiveFolders.Count > 0 ? effectiveFolders : null,
                        DocumentIds: documentIds,
                        PathPrefix: documentIds == null ? null : request.PathPrefix,
                        VectorOnly: !kbUseLexical && kbQueryVector is { Length: > 0 },
                        MetadataFilter: metadataFilter.IsEmpty ? null : metadataFilter
                    ) { AuthorizeDocument = auth == null ? null : auth.Allows }, ct);

                    // 长句多路子查询补漏：当查询较长且启用词法通道时，提取核心子句做一次轻量级词法补漏，
                    // 将主查询因长句噪声/BM25 长度惩罚漏掉的候选捞入融合与重排池。
                    if (kbUseLexical && request.Query.Length >= 18)
                    {
                        var subQuery = ExtractCoreSubQuery(request.Query);
                        if (!string.IsNullOrWhiteSpace(subQuery) && !string.Equals(subQuery, request.Query.Trim(), StringComparison.Ordinal))
                        {
                            var subSnapshot = await lease.Store.RecallAsync(new RecallRequest(
                                Query: subQuery,
                                TopK: Math.Min(20, topKCandidate),
                                QueryVector: null,
                                UseLexicalTokenizer: true,
                                AllowDegrade: true,
                                ConnectorId: request.ConnectorId,
                                Folders: effectiveFolders.Count > 0 ? effectiveFolders : null,
                                DocumentIds: documentIds,
                                PathPrefix: documentIds == null ? null : request.PathPrefix,
                                VectorOnly: false,
                                MetadataFilter: metadataFilter.IsEmpty ? null : metadataFilter
                            ) { AuthorizeDocument = auth == null ? null : auth.Allows }, ct);

                            if (subSnapshot.Items.Count > 0)
                            {
                                var seenChunks = snapshot.Items.Select(x => x.ChunkId).ToHashSet(StringComparer.Ordinal);
                                var mergedItems = new List<RecallItem>(snapshot.Items);
                                foreach (var subItem in subSnapshot.Items)
                                {
                                    if (seenChunks.Add(subItem.ChunkId))
                                    {
                                        mergedItems.Add(subItem);
                                    }
                                }
                                snapshot = snapshot with { Items = mergedItems };
                            }
                        }
                    }

                    // 可选多跳词法辅助策略（适配器 + 策略模式，默认 NoOp 零开销；按请求 MultiHopAssistProvider 动态解析）
                    var assistProvider = request.MultiHopAssistProvider;
                    if (kbUseLexical && !string.IsNullOrWhiteSpace(assistProvider)
                        && !string.Equals(assistProvider, "none", StringComparison.OrdinalIgnoreCase)
                        && _multiHopAssistFactory != null)
                    {
                        var assistStrategy = _multiHopAssistFactory.Resolve(assistProvider);
                        if (assistStrategy.Name != "none")
                        {
                            using var hop0Span = TimingScope.Begin("cognitive.multihop.hop0", SpanCategory.Phase, $"多跳辅助 Hop0 判定 ({assistStrategy.Name})");
                            hop0Span.AddAttribute("provider", assistStrategy.Name);
                            hop0Span.AddAttribute("kbId", kbId);
                            try
                            {
                                using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                gateCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
                                var gateDecision = await assistStrategy.EvaluateHop0Async(
                                    new Hop0GateContext(request.Query, snapshot.Items.Take(3).ToList()),
                                    gateCts.Token);
                                _multiHopAssistFactory.RecordSuccess(assistStrategy.Name);
                                hop0Span.AddAttribute("decision", gateDecision.Decision);
                                hop0Span.AddAttribute("maxConfidence", gateDecision.MaxConfidence.ToString("F2"));

                                if (gateDecision.ShouldExpandHop1 && snapshot.Items.Count > 0)
                                {
                                    var candidateTerms = ExtractBridgeCandidateTerms(request.Query, snapshot.Items.Take(5).ToList());
                                    if (candidateTerms.Count > 0)
                                    {
                                        using var bridgeSpan = TimingScope.Begin("cognitive.multihop.bridge", SpanCategory.Phase, $"多跳辅助桥接词剪枝 ({assistStrategy.Name})");
                                        bridgeSpan.AddAttribute("candidateTermsCount", candidateTerms.Count.ToString());
                                        var rankedTerms = await assistStrategy.RankBridgeTermsAsync(request.Query, candidateTerms, 2, gateCts.Token);
                                        var hop1Query = string.Join(" ", rankedTerms.Select(t => t.Term));
                                        bridgeSpan.AddAttribute("selectedCount", rankedTerms.Count.ToString());

                                        if (!string.IsNullOrWhiteSpace(hop1Query))
                                        {
                                            using var hop1Span = TimingScope.Begin("kb.recall.hop1", SpanCategory.Io, "多跳 Hop1 词法补漏");
                                            hop1Span.AddAttribute("kbId", kbId);
                                            var hop1Snapshot = await lease.Store.RecallAsync(new RecallRequest(
                                                Query: hop1Query,
                                                TopK: Math.Min(20, topKCandidate),
                                                QueryVector: null,
                                                UseLexicalTokenizer: true,
                                                AllowDegrade: true,
                                                ConnectorId: request.ConnectorId,
                                                Folders: effectiveFolders.Count > 0 ? effectiveFolders : null,
                                                DocumentIds: documentIds,
                                                PathPrefix: documentIds == null ? null : request.PathPrefix,
                                                VectorOnly: false,
                                                MetadataFilter: metadataFilter.IsEmpty ? null : metadataFilter
                                            ) { AuthorizeDocument = auth == null ? null : auth.Allows }, ct);

                                            if (hop1Snapshot.Items.Count > 0)
                                            {
                                                var seenChunks = snapshot.Items.Select(x => x.ChunkId).ToHashSet(StringComparer.Ordinal);
                                                var mergedItems = new List<RecallItem>(snapshot.Items);
                                                int added = 0;
                                                foreach (var h1Item in hop1Snapshot.Items)
                                                {
                                                    if (seenChunks.Add(h1Item.ChunkId))
                                                    {
                                                        mergedItems.Add(h1Item);
                                                        added++;
                                                    }
                                                }
                                                hop1Span.AddAttribute("addedCandidates", added.ToString());
                                                snapshot = snapshot with { Items = mergedItems };
                                            }
                                        }
                                    }
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                            {
                                hop0Span.Fail(ex);
                                hop0Span.AddAttribute("decision", "fallback");
                                _multiHopAssistFactory.RecordFailure(assistStrategy.Name, ex);
                                capture.DegradationCauses.Add(new DegradationCauseDto("cognitive.multihop", "multihop_assist_error", ex.Message, kbId, assistStrategy.Name));
                            }
                        }
                    }

                    if (auth != null || documentIds != null)
                    {
                        snapshot = snapshot with
                        {
                            Items = snapshot.Items.Where(i =>
                                (documentIds == null || documentIds.Contains(i.DocumentId, StringComparer.Ordinal)) &&
                                (auth == null || (i.ConnectorId != null && auth.Allows(i.ConnectorId, i.SourceKey, i.Locator)))).ToArray()
                        };
                    }

                    var completedChannels = new List<string>();
                    if (snapshot.ExecutedChannels.HasFlag(RecallChannel.Lexical)) completedChannels.Add("lexical");
                    if (snapshot.ExecutedChannels.HasFlag(RecallChannel.Vector)) completedChannels.Add("vector");

                    recallSpan.SetOutput(snapshot.Items.Count);
                    if (snapshot.Degraded) recallSpan.SetDetail(snapshot.DegradationReason ?? "降级");
                    var reasonCode = snapshot.VectorCoverageIncomplete ? "vector_coverage_incomplete"
                        : snapshot.Degraded ? "index_degraded"
                        : missingVector ? (isKbPureLexical ? "lexical_only" : "query_vector_unavailable")
                        : null;
                    recallSpan.AddAttribute("channels", string.Join(",", completedChannels));
                    recallSpan.AddAttribute("reason", reasonCode);
                    if (snapshot.FilterStats is { HasAnyFilterActivity: true } filterStats)
                    {
                        recallSpan.AddAttribute("preFilterCandidates", filterStats.PreFilterCandidates.ToString());
                        recallSpan.AddAttribute("postFilterCandidates", filterStats.PostFilterCandidates.ToString());
                        recallSpan.AddAttribute("filteredByDate", filterStats.FilteredByDate.ToString());
                        recallSpan.AddAttribute("filteredByCategory", filterStats.FilteredByCategory.ToString());
                        recallSpan.AddAttribute("filteredBySource", filterStats.FilteredBySource.ToString());
                        recallSpan.AddAttribute("filterGranularity", filterStats.Granularity);
                    }
                    return (KbId: kbId, Success: true, Snapshot: (RecallSnapshot?)snapshot, PlannedChannels: (IReadOnlyList<string>)plannedChannels, CompletedChannels: (IReadOnlyList<string>)completedChannels, ReasonCode: reasonCode);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                recallSpan.SetDetail("请求取消");
                throw;
            }
            catch (UnauthorizedAccessException) when (documentIds != null)
            {
                throw;
            }
            catch (Exception ex)
            {
                var reasonCode = ex is IncompleteVectorCoverageException ? "vector_coverage_incomplete" : "recall_failed";
                recallSpan.Fail(ex);
                recallSpan.AddAttribute("reason", reasonCode);
                _logger?.LogWarning(ex, "[KnowledgeBaseSearchService] 知识库 {KbId} 召回异常", kbId);
                return (KbId: kbId, Success: false, Snapshot: (RecallSnapshot?)null, PlannedChannels: (IReadOnlyList<string>)plannedChannels, CompletedChannels: (IReadOnlyList<string>)Array.Empty<string>(), ReasonCode: reasonCode);
            }
            finally
            {
                recallSpan.Dispose();
            }
        });

        (string KbId, bool Success, RecallSnapshot? Snapshot, IReadOnlyList<string> PlannedChannels, IReadOnlyList<string> CompletedChannels, string? ReasonCode)[] results;
        try
        {
            results = await Task.WhenAll(tasks);
            fanoutScope.SetOutput(results.Count(r => r.Success));
        }
        finally
        {
            fanoutScope.Dispose();
        }

        foreach (var r in results)
        {
            if (r.ReasonCode is "query_vector_unavailable" or "lexical_only")
            {
                isDegraded = true;
                degradationReason ??= r.ReasonCode == "lexical_only" ? "目标库仅支持词法检索" : "查询向量不可用";
            }
            if (r.ReasonCode != null)
                warnings.Add($"{r.KbId}: {r.ReasonCode}");
            if (r.Success && r.Snapshot != null)
            {
                snapshots.Add(r.Snapshot);
                var status = !r.Snapshot.Degraded && (r.Snapshot.EarlyPruned ||
                    r.PlannedChannels.All(r.CompletedChannels.Contains)) ? "success" : "partial";
                executions.Add(new KnowledgeBaseExecutionRecord(r.KbId, r.PlannedChannels, r.CompletedChannels, status, r.ReasonCode));
            }
            else
            {
                executions.Add(new KnowledgeBaseExecutionRecord(r.KbId, r.PlannedChannels, r.CompletedChannels, "failed", r.ReasonCode));
            }
        }

        if (executions.All(e => e.Status == "failed") && !request.AllowDegrade)
        {
            throw new InvalidOperationException("知识库检索执行失败，所有知识库均无法完成检索。");
        }

        var preserveChannelTopN = rerankEnabled && snapshots.Count > 1 ? 2 : 0;
        var strategy = _fusionStrategy is RrfSearchFusionStrategy
            ? new RrfSearchFusionStrategy(k: 60, query: request.Query, preserveChannelTopN: preserveChannelTopN)
            : _fusionStrategy;

        capture.KnowledgeBaseIds = effectiveKbIds;
        capture.AggregatedFilterStats = AggregateFilterStats(snapshots);

        var fusionTopK = budget.Fusion;

        IReadOnlyList<RecallItem> fusedItems;
        var fusionSpan = TimingScope.Begin("fusion.rrf", SpanCategory.Cpu, "RRF 多路融合");
        try
        {
            fusionSpan.SetInput(snapshots.Sum(s => s.Items.Count));
            fusionSpan.AddAttribute("snapshots", string.Join(",", snapshots.Select(s => $"{s.KnowledgeBaseId}:{s.Items.Count}")));
            fusedItems = strategy.Fuse(snapshots, fusionTopK);
            fusionSpan.SetOutput(fusedItems.Count);
            if (experiment != null)
            {
                fusionSpan.AddAttribute("arm", experiment.Arm);
                fusionSpan.AddAttribute("policy", budget.Reason);
                fusionSpan.AddAttribute("budget", $"{budget.Recall},{budget.Fusion},{budget.Rerank}");
                fusionSpan.AddAttribute("scope", experiment.Tag(string.Join(",", effectiveKbIds) + "|" +
                    string.Join(",", request.DocumentIds ?? Array.Empty<string>()) + "|" + request.PathPrefix));
                foreach (var snapshot in snapshots)
                {
                    var id = experiment.Tag(snapshot.KnowledgeBaseId);
                    fusionSpan.AddAttribute("recall." + id, experiment.Snapshot(snapshot));
                    fusionSpan.AddAttribute("count." + id, snapshot.Items.Count.ToString());
                }
                fusionSpan.AddAttribute("fused", experiment.Ranking(fusedItems));
            }
        }
        finally
        {
            fusionSpan.Dispose();
        }

        var postFusionRankMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < fusedItems.Count; i++)
        {
            var k = $"{fusedItems[i].KnowledgeBaseId ?? ""}::{fusedItems[i].ChunkId}";
            postFusionRankMap.TryAdd(k, i + 1);
        }

        if (rerankEnabled && fusedItems.Count > 1)
        {
            var rerankSpan = TimingScope.Begin("rerank.execute", SpanCategory.Phase, "重排阶段");
            var sent = Math.Min(fusedItems.Count, budget.Rerank);
            rerankSpan.SetInput(sent);
            rerankSpan.AddAttribute("model", _rerankService!.ModelName);
            try
            {
                var candidateTexts = fusedItems.Take(sent).Select(x => x.Text).ToList();
                var rerankResult = await _rerankService.RerankBatchAsync(request.Query, candidateTexts, ct);

                    if (rerankResult.Degraded)
                    {
                        capture.RerankDegraded = true;
                        isDegraded = true;
                        var reason = string.IsNullOrWhiteSpace(rerankResult.DegradationReason)
                            ? "rerank_model_degraded"
                            : rerankResult.DegradationReason;
                        capture.DegradationCauses.Add(new DegradationCauseDto("rerank", "rerank_degraded", reason));
                    degradationReason ??= reason;
                    warnings.Add($"rerank: {reason}");
                    rerankSpan.AddAttribute("status", "degraded");
                    rerankSpan.AddAttribute("reason", reason);
                    rerankSpan.SetOutput(fusedItems.Count);
                }
                else
                {
                    var measuredScores = new Dictionary<int, double>();
                    foreach (var doc in rerankResult.Documents)
                    {
                        if (doc.Index >= 0 && doc.Index < sent
                            && doc.ScoreKind == RerankScoreKind.Measured
                            && doc.RelevanceScore.HasValue)
                        {
                            measuredScores[doc.Index] = doc.RelevanceScore.Value;
                        }
                    }

                    rerankSpan.AddAttribute("measured", measuredScores.Count.ToString());
                    rerankSpan.AddAttribute("missing", (sent - measuredScores.Count).ToString());
                    if (measuredScores.Count == 0)
                    {
                        capture.RerankDegraded = true;
                        isDegraded = true;
                        degradationReason ??= "rerank_no_measured_scores";
                        warnings.Add("rerank: rerank_no_measured_scores");
                        rerankSpan.AddAttribute("status", "degraded");
                        rerankSpan.AddAttribute("reason", "rerank_no_measured_scores");
                        rerankSpan.SetOutput(fusedItems.Count);
                    }
                    else
                    {
                        var ranked = new List<(RecallItem Item, int PreRank, double? RerankScore)>(fusedItems.Count);
                        for (int i = 0; i < sent; i++)
                        {
                            measuredScores.TryGetValue(i, out var score);
                            ranked.Add((fusedItems[i], i + 1, measuredScores.ContainsKey(i) ? score : (double?)null));
                        }

                        ranked.Sort((a, b) =>
                        {
                            var hasA = a.RerankScore.HasValue;
                            var hasB = b.RerankScore.HasValue;
                            if (hasA != hasB) return hasB.CompareTo(hasA);
                            if (hasA && hasB)
                            {
                                var cmp = b.RerankScore!.Value.CompareTo(a.RerankScore!.Value);
                                if (cmp != 0) return cmp;
                            }
                            return a.PreRank.CompareTo(b.PreRank);
                        });

                        var reordered = new List<RecallItem>(ranked.Count);
                        int reorderedCount = 0;
                        int maxRankShift = 0;

                        for (int newIdx = 0; newIdx < ranked.Count; newIdx++)
                        {
                            var (item, preRank, rScore) = ranked[newIdx];
                            var rerankRank = newIdx + 1;
                            var rankDelta = preRank - rerankRank;
                            if (rankDelta != 0) reorderedCount++;
                            var absShift = Math.Abs(rankDelta);
                            if (absShift > maxRankShift) maxRankShift = absShift;

                            var updatedTrace = (item.ScoreTrace ?? new ScoreTrace()) with
                            {
                                PreRerankRank = preRank,
                                RerankScore = rScore,
                                RerankRank = rerankRank,
                                RankDelta = rankDelta
                            };

                            reordered.Add(item with
                            {
                                Score = rScore ?? item.Score,
                                ScoreTrace = updatedTrace
                            });
                        }

                        if (sent < fusedItems.Count) reordered.AddRange(fusedItems.Skip(sent));
                        fusedItems = reordered;
                        capture.RerankExecuted = true;
                        rerankSpan.AddAttribute("status", "ok");
                        rerankSpan.AddAttribute("reorderedCount", reorderedCount.ToString());
                        rerankSpan.AddAttribute("maxRankShift", maxRankShift.ToString());
                        rerankSpan.SetOutput(fusedItems.Count);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                rerankSpan.Fail(ex);
                rerankSpan.AddAttribute("status", "error");
                rerankSpan.AddAttribute("reason", ex.GetType().Name);
                rerankSpan.SetOutput(fusedItems.Count);
                capture.RerankDegraded = true;
                isDegraded = true;
                degradationReason ??= $"rerank_error: {ex.Message}";
                warnings.Add($"rerank: {ex.GetType().Name}");
                _logger?.LogWarning(ex, "[KnowledgeBaseSearchService] 重排执行异常，已降级保持原序");
            }
            finally
            {
                if (experiment != null) rerankSpan.AddAttribute("ranked", experiment.Ranking(fusedItems));
                rerankSpan.Dispose();
            }
        }

        if (fusedItems.Count > 0)
        {
            var traceLimit = Math.Min(fusedItems.Count, experiment == null ? 30 : 40);
            for (int i = 0; i < traceLimit; i++)
            {
                var item = fusedItems[i];
                var kbIdVal = item.KnowledgeBaseId ?? string.Empty;
                var k = $"{kbIdVal}::{item.ChunkId}";
                postFusionRankMap.TryGetValue(k, out var preRank);
                var postRerankRank = capture.RerankExecuted && i < budget.Rerank ? (int?)(i + 1) : null;
                var droppedBy = i >= request.TopK ? "top_k_cutoff" : null;
                capture.CandidateTraces.Add(new CandidateTraceSummary(
                    kbIdVal,
                    item.ChunkId,
                    preRank > 0 ? preRank : (int?)(i + 1),
                    postRerankRank,
                    droppedBy));
            }
        }

        if (fusedItems.Count > request.TopK)
        {
            fusedItems = fusedItems.Take(request.TopK).ToList();
        }

        List<KnowledgeEvidenceHit> hits;
        using (var assemblySpan = TimingScope.Begin("kb.assembly", SpanCategory.Assembly, "结果装配与引用摘要"))
        {
            assemblySpan.SetInput(fusedItems.Count);
            var fbCache = ReferenceRAG.Core.Features.Feedback.HitHistoryPersistenceWorker.AmbientCache;
            var hitLogs = new List<ReferenceRAG.Core.Features.Feedback.SearchHitLog>(Math.Min(fusedItems.Count, 10));

            var scored = new List<(KnowledgeEvidenceHit Hit, double BaseScore, double Mult)>(fusedItems.Count);
            foreach (var item in fusedItems)
            {
                var kbId = item.KnowledgeBaseId ?? effectiveKbIds.FirstOrDefault() ?? "";
                var digest = CitationRef.ComputeDigest(item.ChunkId, item.Text, item.StartLine, item.EndLine);
                var citation = new CitationRef(
                    KnowledgeBaseId: kbId,
                    DocumentId: item.DocumentId,
                    ChunkId: item.ChunkId,
                    DocumentVersion: item.DocumentVersion,
                    Digest: digest
                );
                var channels = new List<string>();
                if (item.Channels.HasFlag(RecallChannel.Lexical)) channels.Add("lexical");
                if (item.Channels.HasFlag(RecallChannel.Vector)) channels.Add("vector");
                if (channels.Count == 0) channels.Add("lexical");

                var title = !string.IsNullOrWhiteSpace(item.SourceKey)
                    ? Path.GetFileName(item.SourceKey)
                    : item.ChunkId;

                ReferenceRAG.Core.Features.Feedback.FeedbackAggregate? kbFb = null;
                ReferenceRAG.Core.Features.Feedback.FeedbackAggregate? pathFb = null;
                ReferenceRAG.Core.Features.Feedback.FeedbackAggregate? docFb = null;
                ReferenceRAG.Core.Features.Feedback.FeedbackAggregate? chunkFb = null;
                fbCache?.TryGetKbFeedback(kbId, out kbFb);
                fbCache?.TryGetPathPrefixFeedback(kbId, item.SourceKey, out pathFb);
                fbCache?.TryGetDocumentFeedback(kbId, item.DocumentId, out docFb);
                fbCache?.TryGetChunkFeedback(kbId, item.ChunkId, digest, out chunkFb);
                var fbResult = ReferenceRAG.Core.Features.Feedback.BoundedTanhBoostStrategy.Default.EvaluateHierarchical(
                    item.Score, kbFb, null, pathFb, docFb, chunkFb);

                var hit = new KnowledgeEvidenceHit(
                    CitationRef: citation,
                    Title: title,
                    SourceKey: item.SourceKey,
                    StartLine: item.StartLine,
                    EndLine: item.EndLine,
                    Excerpt: item.Text,
                    Score: fbResult.FinalScore,
                    Channels: channels,
                    KnowledgeBaseId: kbId,
                    ScoreKind: item.ScoreKind,
                    IsFloor: item.IsFloor,
                    Coverage: item.Coverage,
                    HeadingPath: item.HeadingPath,
                    DocDateUtc: item.DocDateUtc,
                    DocDateSource: item.DocDateSource,
                    Category: item.Category,
                    SourceId: item.SourceId
                ) { ScoreTrace = item.ScoreTrace };

                scored.Add((hit, item.Score, fbResult.Multiplier));
            }

            // 若存在反馈调权，按 FinalScore 平滑重排
            if (scored.Any(x => Math.Abs(x.Mult - 1.0) > 1e-6))
            {
                scored.Sort((a, b) => b.Hit.Score.CompareTo(a.Hit.Score));
            }

            hits = new List<KnowledgeEvidenceHit>(scored.Count);
            for (int i = 0; i < scored.Count; i++)
            {
                var (hit, baseScore, mult) = scored[i];
                hits.Add(hit);
                if (i < 10)
                {
                    hitLogs.Add(new ReferenceRAG.Core.Features.Feedback.SearchHitLog
                    {
                        TraceId = traceId,
                        KnowledgeBaseId = hit.KnowledgeBaseId,
                        DocumentId = hit.DocumentId,
                        SourceKey = hit.SourceKey,
                        ChunkId = hit.CitationRef.ChunkId,
                        ChunkDigest = hit.CitationRef.Digest,
                        Rank = i + 1,
                        BaseScore = baseScore,
                        FeedbackMultiplier = mult,
                        FinalScore = hit.Score
                    });
                }
            }

            ReferenceRAG.Core.Features.Feedback.HitHistoryPersistenceWorker.AmbientRecorder?.TryRecordHits(hitLogs);

            // Phase 2 动态父窗口展开（Sentence-Window / Parent-Child）：按需合并相邻 ordinal ± 1 切片，不破坏 Child 精确行号 CitationRef
            if (request.ExpandParentContext && hits.Count > 0)
            {
                int parentExpandedCount = 0;
                var expandedHits = new List<KnowledgeEvidenceHit>(hits.Count);
                foreach (var h in hits)
                {
                    string? parentExcerpt = null;
                    try
                    {
                        await using var lease = await _storageManager.AcquireLeaseAsync(h.KnowledgeBaseId, StorageAccess.ReadOnly, ct);
                        var center = await lease.Store.GetChunkByIdAsync(h.ChunkId, ct);
                        if (center != null)
                        {
                            var pageIdx = Math.Max(1, (center.Ordinal / 10) + 1);
                            var (pageChunks, _) = await lease.Store.GetChunksAsync(center.DocumentId, pageIdx, 10, enabledOnly: true, ct: ct);
                            var window = pageChunks
                                .Where(c => Math.Abs(c.Ordinal - center.Ordinal) <= 1)
                                .OrderBy(c => c.Ordinal)
                                .Select(c => c.Text?.Trim())
                                .Where(t => !string.IsNullOrWhiteSpace(t))
                                .ToList();
                            if (window.Count > 1)
                            {
                                var merged = string.Join("\n", window);
                                parentExcerpt = merged.Length > 1800 ? merged[..1800] : merged;
                                parentExpandedCount++;
                            }
                        }
                    }
                    catch
                    {
                        // 父窗口展开失败静默兜底，保留原 Child Excerpt
                    }
                    expandedHits.Add(parentExcerpt != null ? h with { ParentExcerpt = parentExcerpt } : h);
                }
                hits = expandedHits;
                assemblySpan.AddAttribute("parentExpandedCount", parentExpandedCount.ToString());
            }

            assemblySpan.SetOutput(hits.Count);
        }

        var (noMatch, noMatchReason) = QueryMatchSignals.Evaluate(request.Query, fusedItems, snapshots.Any(s => s.UsedRecallFloor), semantic: mode == "semantic");

        string outcome;
        if (hits.Count > 0 && !noMatch)
        {
            outcome = "matched";
        }
        else if (executions.All(e => e.Status == "success") && (hits.Count == 0 || noMatch))
        {
            outcome = "no_match";
        }
        else
        {
            outcome = "insufficient_evidence";
        }

        var completeness = executions.All(e => e.Status == "success") && !isDegraded ? "complete" : "partial";
        bool indexDegraded = snapshots.Any(s => s.Degraded);
        if (indexDegraded && string.IsNullOrWhiteSpace(degradationReason))
        {
            degradationReason = snapshots.FirstOrDefault(s => s.Degraded && !string.IsNullOrWhiteSpace(s.DegradationReason))?.DegradationReason;
        }

        sw.Stop();
        var totalCandidates = snapshots.Sum(s => s.Items.Count);

        return new KnowledgeBaseSearchResponse(
            Outcome: outcome,
            Completeness: completeness,
            RequestedMode: mode,
            Hits: hits,
            Executions: executions,
            TraceId: traceId,
            ElapsedMs: sw.ElapsedMilliseconds,
            Warnings: warnings.Count > 0 ? warnings : null,
            Truncated: totalCandidates > hits.Count
        )
        {
            Query = request.Query,
            MatchFailureReason = noMatchReason,
            EarlyPruned = snapshots.Any(s => s.EarlyPruned),
            Degraded = isDegraded,
            DegradationReason = degradationReason,
            IndexDegraded = indexDegraded
        };
    }

    /// <summary>
    /// 结构化版本化证据批量回读
    /// </summary>
    public async Task<EvidenceReadResponse> ReadEvidenceAsync(
        EvidenceReadRequest request,
        SearchCaller? caller = null,
        CancellationToken ct = default)
    {
        if (request.Citations == null || request.Citations.Count == 0)
        {
            return new EvidenceReadResponse(Array.Empty<VerifiedEvidenceItem>());
        }

        var allowedKbSet = caller?.AuthorizedKnowledgeBaseIds != null && !caller.IsAdmin
            ? new HashSet<string>(caller.AuthorizedKnowledgeBaseIds, StringComparer.OrdinalIgnoreCase)
            : null;

        var grouped = request.Citations
            .Select((cit, index) => (cit, index))
            .GroupBy(x => x.cit.KnowledgeBaseId);

        var results = new VerifiedEvidenceItem[request.Citations.Count];

        foreach (var group in grouped)
        {
            var kbId = group.Key;
            if (allowedKbSet != null && !allowedKbSet.Contains(kbId))
            {
                foreach (var (cit, idx) in group)
                {
                    results[idx] = new VerifiedEvidenceItem(cit, Status: "forbidden");
                }
                continue;
            }

            var kbDef = await _catalog.GetKnowledgeBaseAsync(kbId, ct);
            if (kbDef == null || !kbDef.Enabled)
            {
                foreach (var (cit, idx) in group)
                {
                    results[idx] = new VerifiedEvidenceItem(cit, Status: "not_found");
                }
                continue;
            }

            IStorageLease? lease = null;
            try
            {
                lease = await _storageManager.AcquireLeaseAsync(kbId, StorageAccess.ReadOnly, ct);
            }
            catch
            {
                foreach (var (cit, idx) in group)
                {
                    results[idx] = new VerifiedEvidenceItem(cit, Status: "not_found");
                }
                continue;
            }

            await using (lease)
            {
                KnowledgeBaseFileAuthorization? auth = null;
                if (caller?.AuthorizedSourceNames != null && _configManager != null)
                {
                    var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(kbId, ct);
                    auth = new KnowledgeBaseFileAuthorization(_configManager, caller.AuthorizedSourceNames, connectors);
                }

                foreach (var (cit, idx) in group)
                {
                    var doc = await lease.Store.GetDocumentByIdAsync(cit.DocumentId, ct);
                    if (doc == null)
                    {
                        results[idx] = new VerifiedEvidenceItem(cit, Status: "not_found");
                        continue;
                    }

                    if (doc.DocumentVersion != cit.DocumentVersion)
                    {
                        results[idx] = new VerifiedEvidenceItem(cit, Status: "stale_reference");
                        continue;
                    }

                    if (auth != null && !auth.Allows(doc.ConnectorId, doc.SourceKey, doc.Locator))
                    {
                        results[idx] = new VerifiedEvidenceItem(cit, Status: "forbidden");
                        continue;
                    }

                    var chunk = await lease.Store.GetChunkByIdAsync(cit.ChunkId, ct);
                    if (chunk == null || chunk.DocumentId != cit.DocumentId)
                    {
                        results[idx] = new VerifiedEvidenceItem(cit, Status: "not_found");
                        continue;
                    }

                    var expectedDigest = CitationRef.ComputeDigest(chunk.Id, chunk.Text, chunk.StartLine, chunk.EndLine);
                    if (!string.Equals(expectedDigest, cit.Digest, StringComparison.OrdinalIgnoreCase))
                    {
                        results[idx] = new VerifiedEvidenceItem(cit, Status: "stale_reference");
                        continue;
                    }

                    results[idx] = new VerifiedEvidenceItem(
                        Citation: cit,
                        Status: "ok",
                        Text: chunk.Text,
                        StartLine: chunk.StartLine,
                        EndLine: chunk.EndLine,
                        HeadingPath: chunk.HeadingPath,
                        SourceKey: doc.SourceKey ?? chunk.DocumentSourceKey
                    );
                }
            }
        }

        return new EvidenceReadResponse(results);
    }

    /// <summary>
    /// 获取当前可信身份下的知识库检索状态摘要
    /// </summary>
    public async Task<KnowledgeBaseSearchStatusResponse> GetStatusAsync(
        SearchCaller? caller = null,
        CancellationToken ct = default)
    {
        var allowedKbSet = caller?.AuthorizedKnowledgeBaseIds != null
            ? new HashSet<string>(caller.AuthorizedKnowledgeBaseIds, StringComparer.OrdinalIgnoreCase)
            : null;
        var restrictedSources = caller?.AuthorizedSourceNames;
        var accessibleKbs = restrictedSources == null
            ? await _catalog.ListKnowledgeBasesAsync(ct)
            : await ListAccessibleKnowledgeBasesAsync(restrictedSources, ct);

        var summaries = new List<KnowledgeBaseStatusSummary>();
        foreach (var kb in accessibleKbs.Where(k => k.Enabled && (allowedKbSet == null || allowedKbSet.Contains(k.Id))))
        {
            var summary = new KnowledgeBaseStatusSummary(kb.Id, kb.Name, kb.Enabled,
                kb.IsPureLexical || string.Equals(kb.EmbeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase),
                kb.EmbeddingSpecId, null, null, null, null, "unavailable");
            if (restrictedSources != null)
            {
                summaries.Add(summary with { Status = "restricted" });
                continue;
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                if (!await _storageManager.ExistsAsync(kb.Id, ct))
                {
                    summaries.Add(summary);
                    continue;
                }
                await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
                var lexicalStatus = await lease.Store.GetLexicalIndexStatusAsync(ct);
                var (documents, chunks, vectorized) = await lease.Store.GetSearchIndexCountsAsync(ct);
                summaries.Add(summary with
                {
                    DocumentCount = documents,
                    ChunkCount = chunks,
                    VectorizedChunkCount = vectorized,
                    LexicalStatus = lexicalStatus.Status,
                    Status = "available"
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "[KnowledgeBaseSearchService] 获取知识库 {KbId} 状态失败", kb.Id);
                summaries.Add(summary);
            }
        }

        IReadOnlyList<JobDefinition> recentJobs = Array.Empty<JobDefinition>();
        if (restrictedSources == null && (caller == null || caller.IsAdmin))
        {
            try
            {
                var jobs = await _catalog.ListJobsAsync(ct: ct);
                recentJobs = jobs.Where(j => allowedKbSet == null || allowedKbSet.Contains(j.KnowledgeBaseId))
                    .Take(20).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "[KnowledgeBaseSearchService] 获取最近作业失败");
            }
        }

        var config = _configManager?.Load();
        return new KnowledgeBaseSearchStatusResponse(summaries, recentJobs, DateTime.UtcNow,
            config?.Indexing.EmbeddingEnabled, config?.Rerank.Enabled);
    }

    public async Task<IReadOnlyList<KnowledgeBaseDefinition>> ListAccessibleKnowledgeBasesAsync(
        IReadOnlyList<string> authorizedSourceNames, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorizedSourceNames);
        if (authorizedSourceNames.Count == 0) return Array.Empty<KnowledgeBaseDefinition>();
        if (_configManager == null) throw new InvalidOperationException("受限知识库检索缺少数据源配置。");
        var visible = new List<KnowledgeBaseDefinition>();
        foreach (var kb in await _catalog.ListKnowledgeBasesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!kb.Enabled) continue;
            var authorization = new KnowledgeBaseFileAuthorization(_configManager, authorizedSourceNames,
                await _catalog.GetConnectorsByKnowledgeBaseAsync(kb.Id, ct));
            await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
            if (!await lease.Store.HasAuthorizedDocumentsAsync(authorization.Allows, ct)) continue;
            var latest = new KnowledgeBaseFileAuthorization(_configManager, authorizedSourceNames,
                await _catalog.GetConnectorsByKnowledgeBaseAsync(kb.Id, ct));
            if (await lease.Store.HasAuthorizedDocumentsAsync(latest.Allows, ct))
                visible.Add(kb with { Description = null, EmbeddingSpecId = string.Empty });
        }
        return visible;
    }

    private static readonly char[] SubQueryDelimiters =
        ['，', '。', '！', '？', '；', '：', '、', '（', '）', '(', ')', '“', '”', '"', '\'', '\n', '\r', '\t'];

    private static string? ExtractCoreSubQuery(string query)
    {
        var trimmed = query.Trim();
        if (trimmed.Length < 18) return null;

        var parts = trimmed.Split(SubQueryDelimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? best = null;
        foreach (var p in parts)
        {
            if (p.Length >= 6 && p.Length < trimmed.Length - 2 && (best == null || p.Length > best.Length))
            {
                best = p;
            }
        }
        if (best != null) return best.Length > 24 ? best[..24] : best;

        // 无明显标点时取中段高信息量片段
        var start = Math.Max(0, (trimmed.Length - 14) / 2);
        return trimmed.Substring(start, Math.Min(14, trimmed.Length - start));
    }

    private static List<string> ExtractBridgeCandidateTerms(string query, IReadOnlyList<RecallItem> topItems)
    {
        var freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in topItems)
        {
            if (string.IsNullOrWhiteSpace(item.Text)) continue;
            var segs = item.Text.Split(SubQueryDelimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var seg in segs)
            {
                if (seg.Length < 2 || seg.Length > 8) continue;
                if (query.Contains(seg, StringComparison.OrdinalIgnoreCase)) continue;
                freq[seg] = freq.TryGetValue(seg, out var c) ? c + 1 : 1;
            }
        }
        return freq
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => kv.Key.Length)
            .Take(6)
            .Select(kv => kv.Key)
            .ToList();
    }
}
