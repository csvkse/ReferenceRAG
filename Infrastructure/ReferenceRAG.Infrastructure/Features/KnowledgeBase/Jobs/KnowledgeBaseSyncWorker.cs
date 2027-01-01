using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Metadata;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Chunking;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.ModelManagement.Adapters;
using ReferenceRAG.Core.Features.ModelManagement.Runtime;
using ReferenceRAG.Core.Helpers;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services.Graph;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Jobs;

/// <summary>
/// 知识库同步与索引执行器（单库单连接器执行，支持向量与文本双通道）
/// </summary>
public sealed class KnowledgeBaseSyncWorker
{
    private readonly ICatalogStore _catalog;
    private readonly IKnowledgeBaseStorageManager _storageManager;
    private readonly IModelRouter? _modelRouter;
    private readonly ILogger<KnowledgeBaseSyncWorker>? _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly bool _enableEmbedding;
    private readonly IMarkdownChunker? _chunker;
    private readonly WikiLinkExtractor _linkExtractor = new();
    private readonly IDocumentExtractorRouter _extractorRouter;
    private readonly int _confirmationCount;
    private readonly double _confirmationRatio;
    private readonly ReferenceRAG.Core.Tracing.Persistence.ITraceRecorder? _traceRecorder;

    public KnowledgeBaseSyncWorker(
        ICatalogStore catalog,
        IKnowledgeBaseStorageManager storageManager,
        IModelRouter? modelRouter = null,
        ILogger<KnowledgeBaseSyncWorker>? logger = null,
        ILoggerFactory? loggerFactory = null,
        bool enableEmbedding = true,
        IMarkdownChunker? chunker = null,
        IDocumentExtractorRouter? extractorRouter = null,
        int confirmationCount = 100,
        double confirmationRatio = 0.2,
        ReferenceRAG.Core.Tracing.Persistence.ITraceRecorder? traceRecorder = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
        _modelRouter = modelRouter;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _enableEmbedding = enableEmbedding;
        _chunker = chunker;
        _confirmationCount = Math.Max(1, confirmationCount);
        _confirmationRatio = Math.Clamp(confirmationRatio, 0.01, 1);
        _traceRecorder = traceRecorder;
        _extractorRouter = extractorRouter ?? DocumentExtractorRouter.CreateDefault(
            loggerFactory?.CreateLogger<DocumentExtractorRouter>(),
            loggerFactory?.CreateLogger<PdfPigDocumentExtractor>(),
            loggerFactory?.CreateLogger<GracefulDegradeScannedStrategy>());
    }

    public async Task<FolderReconciliationPreview> PreviewFolderReconciliationAsync(
        ConnectorDefinition connector, CancellationToken ct = default, bool includeExcluded = false,
        IReadOnlyList<string>? deferredPaths = null, IReadOnlyList<string>? retainedIndexPaths = null)
        => (await ReadFolderPlanAsync(connector, includeExcluded, deferredPaths, retainedIndexPaths, ct)).Preview;

    private async Task<FolderReconciliationPlan> ReadFolderPlanAsync(
        ConnectorDefinition connector, bool includeExcluded, IReadOnlyList<string>? deferredPaths,
        IReadOnlyList<string>? retainedIndexPaths, CancellationToken ct)
    {
        if (!connector.Enabled || connector.Kind.ToLowerInvariant() is not ("folder" or "localfolder"))
            throw new InvalidOperationException("文件对账仅适用于已启用的文件夹连接器。");

        var mount = FolderReconciliationPlan.GetMount(connector.TargetPath);
        var disk = FolderFileInventory.Capture(connector.TargetPath, connector.FilePattern, ct);
        var index = await _storageManager.ReadConnectorIndexSnapshotAsync(connector.KnowledgeBaseId, connector.Id, ct);
        return FolderReconciliationPlan.Create(connector, disk, mount, index, _confirmationCount, _confirmationRatio,
            includeExcluded, deferredPaths, retainedIndexPaths);
    }

    private async Task ApplyFolderCleanupAsync(string jobId, FolderReconciliationPlan plan, long nextReadRevision,
        JobStateMachine stateMachine, int processed, CancellationToken ct)
    {
        var connector = plan.Connector;
        var mount = FolderReconciliationPlan.GetMount(plan.Disk.RootPath);
        var currentDisk = FolderFileInventory.Capture(connector.TargetPath, connector.FilePattern, ct);
        if (mount == null || FolderReconciliationPlan.GetDiskToken(currentDisk, mount) != plan.DiskToken)
            throw new InvalidOperationException("同步期间磁盘清单或挂载已变更，旧索引已保留。");

        var deleted = 0;
        foreach (var batch in plan.Deletes.Chunk(50))
        {
            ct.ThrowIfCancellationRequested();
            await using var lease = await _storageManager.AcquireLeaseAsync(connector.KnowledgeBaseId, StorageAccess.ReadWrite, ct);
            var result = await lease.Store.DeleteConnectorIndexDocumentsAsync(connector.Id, plan.Index.IndexEpoch,
                nextReadRevision, batch, ct, async token =>
                    await _catalog.GetConnectorAsync(connector.Id, token) == connector &&
                    FolderReconciliationPlan.GetMount(plan.Disk.RootPath) == mount &&
                    batch.All(candidate => plan.CanDelete(candidate.SourceKey)));
            if (!result.Applied)
                throw new InvalidOperationException("清理期间连接器、挂载、候选路径或索引版本已变更，已停止后续清理。");

            deleted += result.DeletedCount;
            nextReadRevision = result.ReadRevision;
            _logger?.LogInformation("文件对账作业 {JobId} 已清理 {Deleted}/{Candidates} 条索引", jobId, deleted, plan.Deletes.Count);
            await stateMachine.UpdateProgressAsync(processed + deleted, ct: ct);
        }

        if (await _catalog.GetConnectorAsync(connector.Id, ct) != connector)
            throw new InvalidOperationException("对账期间连接器设置已变更，请重新预览。");
        var final = await ReadFolderPlanAsync(connector, plan.Preview.IncludeExcluded, plan.Preview.DeferredPaths,
            plan.Preview.RetainedIndexPaths, ct);
        _logger?.LogInformation(
            "文件对账作业 {JobId} 复核：完整 {Complete}，仅磁盘 {DiskOnly}，仅索引 {IndexOnly}，排除 {Excluded}，歧义 {Ambiguous}，解析失败 {ParseFailures}",
            jobId, final.Preview.IsComplete, final.Preview.DiskOnly.Count, final.Preview.IndexOnly.Count,
            final.Preview.ExcludedByRule.Count, final.Preview.Ambiguous.Count, final.Preview.ParseFailures.Count);
        if (!final.Preview.IsComplete || final.Preview.DiskOnly.Count != final.Preview.DeferredPaths.Count ||
            final.Preview.IndexOnly.Count != final.Preview.RetainedIndexPaths.Count ||
            final.Preview.Modified.Count > 0 || (plan.Preview.IncludeExcluded && final.Preview.ExcludedByRule.Count > 0))
            throw new InvalidOperationException("对账收尾时仍有待处理的路径，请重新预览。");
    }

    public async Task<JobDefinition> ExecuteSyncAsync(
        JobDefinition job,
        IDataConnector connector,
        CancellationToken ct = default,
        FolderReconciliationRequest? reconciliation = null,
        bool forceRechunk = false)
    {
        var smLogger = _loggerFactory?.CreateLogger<JobStateMachine>();
        var stateMachine = new JobStateMachine(job, _catalog, smLogger);

        await stateMachine.TransitionToAsync(OperationPhase.Scanning, JobStatus.Running, ct: ct);

        try
        {
            var kbDef = await _catalog.GetKnowledgeBaseAsync(job.KnowledgeBaseId, ct);
            var specId = kbDef?.EmbeddingSpecId ?? "default-spec";
            var chunkSpecId = kbDef?.ChunkingSpecId ?? "spec_chunk_default";
            var chunkSpec = await _catalog.GetChunkingSpecAsync(chunkSpecId, ct)
                ?? await _catalog.GetChunkingSpecAsync("spec_chunk_default", ct)
                ?? new ChunkingSpec("spec_chunk_default");

            // 1. 扫描全部变更项
            var changes = new List<SourceChange>();
            FolderReconciliationPlan? plan = null;
            long nextReadRevision = 0;
            if (reconciliation != null)
            {
                var definition = await _catalog.GetConnectorAsync(connector.Id, ct);
                if (definition == null || definition.KnowledgeBaseId != job.KnowledgeBaseId)
                    throw new InvalidOperationException("连接器已变更，请重新预览。");
                plan = await ReadFolderPlanAsync(definition, reconciliation.IncludeExcluded, reconciliation.DeferredPaths,
                    reconciliation.RetainedIndexPaths, ct);
                if (plan.Preview.PlanToken == null || plan.Preview.PlanToken != reconciliation.PlanToken)
                    throw new InvalidOperationException("对账预览已过期或文件清单不完整，请重新预览。");
                if (plan.Preview.RequiresConfirmation && !reconciliation.Confirm)
                    throw new InvalidOperationException("本次对账范围需要确认，请重新预览后确认。");

                nextReadRevision = plan.Index.ReadRevision;
                changes.AddRange(plan.Upserts.Select(file => new SourceChange(
                    ConnectorId: connector.Id, SourceKey: file.SourceKey, Kind: ChangeKind.Upsert,
                    Locator: file.Locator, SourceRevision: file.SourceRevision)));
            }
            else
            {
                await foreach (var change in connector.ScanAsync(new SyncRequest(FullScan: true), ct))
                    changes.Add(change);
            }

            await stateMachine.UpdateProgressAsync(0, changes.Count + (plan?.Deletes.Count ?? 0), ct);

            // 2. 依次处理并分块提交（先在循环外检查一次词法表/历史缺口，严禁在逐文件循环内全库 backfill + optimize）
            await stateMachine.TransitionToAsync(OperationPhase.Chunking, ct: ct);

            var isPureLexicalJob = !_enableEmbedding || string.Equals(specId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase);
            if (isPureLexicalJob && changes.Count > 0)
            {
                await using var preLease = await _storageManager.AcquireLeaseAsync(job.KnowledgeBaseId, StorageAccess.ReadWrite, ct);
                var lexStatus = await preLease.Store.GetLexicalIndexStatusAsync(ct);
                if (lexStatus.Status != LexicalIndexStatus.Ready && lexStatus.Status != LexicalIndexStatus.Empty)
                {
                    await preLease.Store.EnsureLexicalIndexAsync(ct);
                }
            }

            Dictionary<string, string>? existingRevisions = null;
            if (!forceRechunk && plan == null && changes.Count > 0 && await _storageManager.ExistsAsync(job.KnowledgeBaseId, ct))
            {
                try
                {
                    var snapshot = await _storageManager.ReadConnectorIndexSnapshotAsync(job.KnowledgeBaseId, connector.Id, ct);
                    existingRevisions = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var doc in snapshot.Documents)
                    {
                        if (!string.IsNullOrEmpty(doc.SourceKey) && !string.IsNullOrEmpty(doc.SourceRevision))
                        {
                            existingRevisions[doc.SourceKey] = doc.SourceRevision;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "[KnowledgeBaseSyncWorker] 读取断点快照失败，回退全量比对: {KbId}", job.KnowledgeBaseId);
                }
            }

            int processed = 0;
            int committedDocs = 0;
            int errors = 0;
            var failureExamples = new List<string>(3);
            void RecordFailure(string path, string? diagnostic)
            {
                errors++;
                if (failureExamples.Count < 5)
                {
                    var reason = string.IsNullOrWhiteSpace(diagnostic) ? "未返回错误详情" : diagnostic;
                    failureExamples.Add($"{path}（{reason[..Math.Min(reason.Length, 200)]}）");
                }
            }


            foreach (var change in changes)
            {
                if (stateMachine.Status == JobStatus.Cancelling || ct.IsCancellationRequested)
                {
                    _logger?.LogInformation("[KnowledgeBaseSyncWorker] 检测到取消请求，停止后续文档处理: {JobId}", job.Id);
                    await stateMachine.TransitionToAsync(OperationPhase.None, JobStatus.Cancelled, ct: ct);
                    return stateMachine.CurrentJob;
                }

                if (change.Kind == ChangeKind.Delete)
                {
                    await using var lease = await _storageManager.AcquireLeaseAsync(job.KnowledgeBaseId, StorageAccess.ReadWrite, ct);
                    await lease.Store.DeleteDocumentAsync(connector.Id, change.SourceKey, ct);
                    await lease.Store.GraphStore.DeleteNodeAsync(change.SourceKey, ct);
                    committedDocs++;
                    processed++;
                    await stateMachine.UpdateProgressAsync(processed, ct: ct);
                    continue;
                }

                // 断点续跑与增量快速跳过：若 source_revision (Size + Mtime) 未变化，免读盘与免哈希直接跳过
                if (existingRevisions != null &&
                    !string.IsNullOrEmpty(change.SourceRevision) &&
                    existingRevisions.TryGetValue(change.SourceKey, out var existingRev) &&
                    string.Equals(existingRev, change.SourceRevision, StringComparison.Ordinal))
                {
                    processed++;
                    if (processed % 50 == 0 || processed == changes.Count)
                    {
                        await stateMachine.UpdateProgressAsync(processed, ct: ct);
                    }
                    continue;
                }

                var docProfile = DefaultDocumentProfileClassifier.Default.Classify(change.SourceKey);
                var traceRecorder = _traceRecorder ?? ReferenceRAG.Core.Tracing.Persistence.TracePersistenceWorker.AmbientRecorder;
                var ingestBuilder = ReferenceRAG.Core.Tracing.SearchTimeline.BeginRequest(out var ingestTraceScope);
                string? ingestStatus = null;
                string? ingestErrorCode = null;
                string? ingestErrorMsg = null;
                int ingestChunkCount = 0;
                try
                {
                    DocumentExtractResult extractResult;
                    using (var extSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.extract", ReferenceRAG.Core.Tracing.SpanCategory.Io, "文档读取与文本抽取"))
                    {
                        using var extractTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        extractTimeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
                        await using (var stream = await connector.OpenReadAsync(change, extractTimeoutCts.Token))
                        {
                            extractResult = await _extractorRouter.ExtractAsync(stream, change.SourceKey, extractTimeoutCts.Token);
                        }
                        extSpan.SetOutput(extractResult.ExtractedCharCount);
                        extSpan.SetDetail(extractResult.Status.ToString());
                    }

                    if (extractResult.Status != DocumentParseStatus.Success)
                    {
                        if (plan != null)
                        {
                            RecordFailure(change.SourceKey, $"{extractResult.Status} {extractResult.DiagnosticMessage}");
                            processed++;
                            await stateMachine.UpdateProgressAsync(processed, ct: ct);
                            continue;
                        }

                        _logger?.LogInformation("[KnowledgeBaseSyncWorker] 文档未生成有效文本切片 [{Status}]: {Key}, 诊断信息: {Msg}",
                            extractResult.Status, change.SourceKey, extractResult.DiagnosticMessage);

                        // 故障隔离门禁 (G-PDF-FAILSAFE-01)：
                        // 若解析器发生非受控异常失败 (ExtractionFailed)，保留现有版本，不可盲目提交空批次清除！
                        if (extractResult.Status == DocumentParseStatus.ExtractionFailed)
                        {
                            RecordFailure(change.SourceKey, $"{extractResult.Status}: {extractResult.DiagnosticMessage}");
                            processed++;
                            await stateMachine.UpdateProgressAsync(processed, ct: ct);
                            continue;
                        }

                        await using var cleanLease = await _storageManager.AcquireLeaseAsync(job.KnowledgeBaseId, StorageAccess.ReadWrite, ct);

                        var emptyMetadata = DocumentMetadataExtractor.Default.Extract(
                            text: null,
                            sourceKey: change.SourceKey,
                            locator: change.Locator,
                            sourceRevision: change.SourceRevision,
                            fallbackTitle: extractResult.Title);

                        var emptyBatch = new IndexBatch(
                            KnowledgeBaseId: job.KnowledgeBaseId,
                            ExpectedIndexEpoch: cleanLease.IndexEpochSnapshot,
                            ExpectedDocumentVersion: 0,
                            ConnectorId: connector.Id,
                            SourceKey: change.SourceKey,
                            Locator: change.Locator,
                            SourceRevision: change.SourceRevision,
                            ContentHash: ComputeSha256(change.SourceKey),
                            Chunks: Array.Empty<ChunkData>(),
                            Vectors: null,
                            ProducerCohort: specId,
                            ParseStatus: extractResult.Status.ToString(),
                            DiagnosticMessage: extractResult.DiagnosticMessage,
                            Title: emptyMetadata.Title ?? extractResult.Title,
                            Metadata: emptyMetadata
                        );
                        var cleanCommit = await cleanLease.Store.CommitDocumentAsync(emptyBatch, ct);
                        if (cleanCommit.Success)
                        {
                            await cleanLease.Store.GraphStore.DeleteNodeAsync(change.SourceKey, ct);
                        }

                        processed++;
                        await stateMachine.UpdateProgressAsync(processed, ct: ct);
                        continue;
                    }

                    string textContent = extractResult.ExtractedText;
                    var hash = ComputeSha256(textContent);
                    IReadOnlyList<ChunkData> rawChunks;
                    using (var chunkSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.chunk", ReferenceRAG.Core.Tracing.SpanCategory.Cpu, "文档切片"))
                    {
                        chunkSpan.SetInput(textContent.Length);
                        rawChunks = ChunkTextWithSpec(textContent, chunkSpec, _chunker);
                        if (docProfile == DocumentContentProfile.Code && rawChunks.Count > 0)
                        {
                            var symbols = ReferenceRAG.Core.Features.Codebase.LightweightCodeSymbolExtractor.Default.ExtractSymbols(change.SourceKey, textContent);
                            if (symbols.Count > 0)
                            {
                                var enriched = new List<ChunkData>(rawChunks.Count);
                                foreach (var c in rawChunks)
                                {
                                    var hp = ReferenceRAG.Core.Features.Codebase.LightweightCodeSymbolExtractor.Default.ResolveHeadingPath(change.SourceKey, c.StartLine, symbols);
                                    enriched.Add(c with { HeadingPath = hp });
                                }
                                rawChunks = enriched;
                            }
                        }
                        chunkSpan.SetOutput(rawChunks.Count);
                    }
                    ingestChunkCount = rawChunks.Count;
                    var chunks = rawChunks;

                    // 门禁 G-INGEST-TOKEN-02 & G-CHUNK-CORRUPT-04: 过滤残留的 PDF 语法噪音或高乱码率切片
                    if (rawChunks.Count > 0)
                    {
                        var sanitizedChunks = new List<ChunkData>(rawChunks.Count);
                        foreach (var c in rawChunks)
                        {
                            if (!NoiseChunkDetector.IsCorruptedOrPdfSyntaxNoise(c.Text))
                            {
                                sanitizedChunks.Add(c);
                            }
                            else
                            {
                                _logger?.LogWarning("[KnowledgeBaseSyncWorker] 门禁拦截了包含 PDF 语法或乱码的切片: 文档={Key}, 切片序号={Ordinal}",
                                    change.SourceKey, c.Ordinal);
                            }
                        }
                        chunks = sanitizedChunks;
                    }

                    // 零成本入库侧结构上下文增强（书名/卷/章/标题路径写入 EmbeddingText，原文 Text 保持不变）
                    if (chunks.Count > 0)
                    {
                        chunks = DocumentContextEnrichmentPipeline.EnrichChunks(
                            chunks,
                            new DocumentStructureInput(change.SourceKey, extractResult.Title, textContent));
                    }

                    string docStatus = "Success";
                    string? docDiag = null;
                    if (chunks.Count == 0 && rawChunks.Count > 0)
                    {
                        docStatus = "QualityRejected";
                        docDiag = "切片包含过多底层语法噪音或乱码字符，未通过质量准入门禁";
                    }
                    if (plan != null && chunks.Count == 0)
                        throw new InvalidOperationException("对账文档未生成可检索切片。");

                    // 可选向量提取（纯词法模式下直接旁路跳过）
                    var isPureLexical = string.Equals(specId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase);
                    List<float[]>? vectors = null;
                    if (_enableEmbedding && !isPureLexical && _modelRouter != null && chunks.Count > 0)
                    {
                        using var embedSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.embed", ReferenceRAG.Core.Tracing.SpanCategory.ModelLoad, "批量向量推理");
                        embedSpan.SetInput(chunks.Count);
                        try
                        {
                            await using var modelLease = await _modelRouter.AcquireLeaseAsync<IEmbeddingBackendAdapter>(
                                new ModelSelection(specId, "embedding"),
                                new WorkloadContext($"job_{job.Id}", Priority: -1),
                                ct);
                            var texts = chunks.Select(c => c.EmbeddingText ?? c.Text).ToList();
                            var rawVectors = await modelLease.Client.EncodeBatchAsync(texts, null, ct);
                            vectors = rawVectors.ToList();
                            embedSpan.SetOutput(vectors.Count);
                        }
                        catch (Exception ex)
                        {
                            embedSpan.Fail(ex);
                            if (plan != null) throw;
                            _logger?.LogDebug("[KnowledgeBaseSyncWorker] 模型向量提取未就绪，降级为纯文本索引: {Msg}", ex.Message);
                        }
                    }

                    await using var lease = await _storageManager.AcquireLeaseAsync(job.KnowledgeBaseId, StorageAccess.ReadWrite, ct);

                    Func<CancellationToken, Task<bool>>? validateCommit = null;
                    if (plan is { } currentPlan)
                        validateCommit = async token =>
                            await _catalog.GetConnectorAsync(connector.Id, token) == currentPlan.Connector &&
                            FolderReconciliationPlan.GetMount(currentPlan.Disk.RootPath) == currentPlan.Mount &&
                            currentPlan.IsCurrentFile(change);

                    var docMetadata = DocumentMetadataExtractor.Default.Extract(
                        text: textContent,
                        sourceKey: change.SourceKey,
                        locator: change.Locator,
                        sourceRevision: change.SourceRevision,
                        fallbackTitle: extractResult.Title);

                    var batch = new IndexBatch(
                        KnowledgeBaseId: job.KnowledgeBaseId,
                        ExpectedIndexEpoch: plan?.Index.IndexEpoch ?? lease.IndexEpochSnapshot,
                        ExpectedDocumentVersion: 0,
                        ConnectorId: connector.Id,
                        SourceKey: change.SourceKey,
                        Locator: change.Locator,
                        SourceRevision: change.SourceRevision,
                        ContentHash: hash,
                        Chunks: chunks,
                        Vectors: vectors,
                        ProducerCohort: specId,
                        ParseStatus: docStatus,
                        DiagnosticMessage: docDiag,
                        ExpectedReadRevision: plan != null ? nextReadRevision : null,
                        Graph: plan != null ? BuildFileGraph(change.SourceKey, textContent, chunks) : null,
                        ValidateBeforeCommit: validateCommit,
                        Title: docMetadata.Title ?? extractResult.Title,
                        Metadata: docMetadata
                    );

                    CommitResult commitResult;
                    using (var commitSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.commit", ReferenceRAG.Core.Tracing.SpanCategory.Io, "提交文档与切片"))
                    {
                        commitSpan.SetInput(chunks.Count);
                        commitResult = await lease.Store.CommitDocumentAsync(batch, ct);
                        commitSpan.SetOutput(commitResult.Success ? chunks.Count : 0);
                    }
                    if (!commitResult.Success)
                    {
                        _logger?.LogWarning("[KnowledgeBaseSyncWorker] 提交文档失败: {Key}, 错误: {Err}", change.SourceKey, commitResult.ErrorMessage);
                        RecordFailure(change.SourceKey, commitResult.ErrorMessage);
                    }
                    else if (plan != null)
                    {
                        committedDocs++;
                        nextReadRevision = commitResult.PublishedReadRevision;
                    }
                    else
                    {
                        committedDocs++;
                        if (docProfile != DocumentContentProfile.StructuredData)
                        {
                            using var graphSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.graph", ReferenceRAG.Core.Tracing.SpanCategory.Cpu, "单库图谱写入");
                            try
                            {
                                var graph = BuildFileGraph(change.SourceKey, textContent, chunks);
                                await lease.Store.GraphStore.UpsertFileGraphAsync(change.SourceKey, graph.Node, graph.ExtraNodes, graph.Edges, ct);
                                graphSpan.SetOutput(graph.Edges.Count);
                            }
                            catch (Exception gEx)
                            {
                                graphSpan.Fail(gEx);
                                _logger?.LogWarning(gEx, "[KnowledgeBaseSyncWorker] 单库图谱构建降级: {Key}", change.SourceKey);
                            }
                        }
                    }
                    ingestStatus = "ok";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ingestStatus = "error";
                    ingestErrorCode = ex.GetType().Name;
                    ingestErrorMsg = ex.Message;
                    _logger?.LogError(ex, "[KnowledgeBaseSyncWorker] 处理文档异常: {Key}", change.SourceKey);
                    RecordFailure(change.SourceKey, ex.Message);
                }
                finally
                {
                    if (ingestStatus != null)
                    {
                        var ingestChain = ingestBuilder.Complete();
                        traceRecorder?.TryRecord(new ReferenceRAG.Core.Tracing.Persistence.TraceEnvelope
                        {
                            Chain = ingestChain,
                            PipelineType = "ingestion",
                            Endpoint = "sync-worker",
                            KnowledgeBaseId = job.KnowledgeBaseId,
                            ScopeKind = "single_doc",
                            SearchMode = $"sync:{docProfile}",
                            Status = ingestStatus,
                            ErrorCode = ingestErrorCode,
                            ErrorMessage = ingestErrorMsg,
                            QueryText = change.SourceKey,
                            ResultCount = ingestChunkCount
                        });
                    }
                    ingestTraceScope.Dispose();
                }

                processed++;
                await stateMachine.UpdateProgressAsync(processed, ct: ct);
            }

            await stateMachine.TransitionToAsync(OperationPhase.Publishing, ct: ct);
            if (committedDocs > 0 && isPureLexicalJob)
            {
                await using var optLease = await _storageManager.AcquireLeaseAsync(job.KnowledgeBaseId, StorageAccess.ReadWrite, ct);
                await optLease.Store.OptimizeLexicalIndexAsync(ct);
            }
            if (committedDocs > 0)
            {
                EntityExtractionBackfillSignal.Request(job.KnowledgeBaseId);
            }
            if (plan != null && errors == 0)
                await ApplyFolderCleanupAsync(job.Id, plan, nextReadRevision, stateMachine, processed, ct);

            var finalStatus = errors == 0 ? JobStatus.Succeeded :
                (errors < processed ? JobStatus.PartiallySucceeded : JobStatus.Failed);

            await stateMachine.TransitionToAsync(
                OperationPhase.None,
                finalStatus,
                errorMessage: errors > 0
                    ? (plan == null
                        ? $"{errors} 个文档处理失败：{string.Join("；", failureExamples)}"
                        : $"{errors} 个文档处理失败，旧索引已保留。{string.Join("、", failureExamples)}")
                    : null,
                ct: ct);

            return stateMachine.CurrentJob;
        }
        catch (OperationCanceledException)
        {
            await stateMachine.TransitionToAsync(OperationPhase.None, JobStatus.Cancelled, ct: CancellationToken.None);
            return stateMachine.CurrentJob;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[KnowledgeBaseSyncWorker] 任务执行致命异常: {JobId}", job.Id);
            await stateMachine.TransitionToAsync(OperationPhase.None, JobStatus.Failed, errorMessage: ex.Message, ct: CancellationToken.None);
            return stateMachine.CurrentJob;
        }
    }

    private IndexFileGraph BuildFileGraph(string sourceKey, string textContent, IReadOnlyList<ChunkData> chunks)
    {
        var graphLinks = _linkExtractor.Extract(textContent);
        var fileNode = new GraphNode
        {
            Id = sourceKey,
            Title = Path.GetFileNameWithoutExtension(sourceKey),
            Type = "document",
            ChunkIds = chunks.Select(c => c.ChunkId).ToList()
        };
        var extraNodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();
        foreach (var (target, heading, type, line) in graphLinks)
        {
            var targetId = target;
            if (!string.IsNullOrEmpty(heading))
            {
                targetId = $"{target}#{heading}";
                extraNodes.Add(new GraphNode
                {
                    Id = targetId,
                    Title = heading,
                    Type = "heading"
                });
            }
            else if (type == "tag")
            {
                targetId = $"#{target}";
                extraNodes.Add(new GraphNode
                {
                    Id = targetId,
                    Title = target,
                    Type = "tag"
                });
            }
            edges.Add(new GraphEdge
            {
                FromId = sourceKey,
                ToId = targetId,
                Type = type,
                LineNumber = line
            });
        }
        return new(fileNode, extraNodes, edges);
    }

    public static IReadOnlyList<ChunkData> ChunkTextWithSpec(
        string text,
        ChunkingSpec chunkSpec,
        IMarkdownChunker? chunker)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<ChunkData>();

        // 大文档（> 4M 字符，如超长小说）绕过全量 Markdig AST，改用零拷贝流式行扫描切片，根治 LOH OOM
        if (chunker != null && text.Length <= 4_000_000)
        {
            var opt = new ChunkingOptions
            {
                MaxTokens = chunkSpec.MaxTokens > 0 ? chunkSpec.MaxTokens : 512,
                MinTokens = chunkSpec.MinTokens > 0 ? chunkSpec.MinTokens : 50,
                OverlapTokens = chunkSpec.OverlapTokens >= 0 ? chunkSpec.OverlapTokens : 50,
                PreserveCodeBlocks = chunkSpec.PreserveCodeBlocks,
                PreserveTables = chunkSpec.PreserveTables,
                PreserveHeadings = chunkSpec.PreserveHeadings,
                Mode = chunkSpec.Mode ?? "Adaptive",
                AdaptiveStrategyType = chunkSpec.StrategyType ?? "Balanced",
                AdaptiveLevel = chunkSpec.AdaptiveLevel ?? "Level2",
                TargetWindowUtilizationPercent = chunkSpec.TargetWindowUtilizationPercent > 0 ? chunkSpec.TargetWindowUtilizationPercent : 70
            };

            var records = chunker.Chunk(text, opt);
            if (records != null && records.Count > 0)
            {
                var result = new List<ChunkData>(records.Count);
                for (int i = 0; i < records.Count; i++)
                {
                    var r = records[i];
                    result.Add(new ChunkData(
                        ChunkId: Guid.NewGuid().ToString("N"),
                        Ordinal: i,
                        Text: r.Content,
                        TokenCount: r.TokenCount > 0 ? r.TokenCount : Math.Max(1, r.Content.Length / 4),
                        EmbeddingText: r.EnhancedContent ?? r.Content,
                        StartLine: r.StartLine,
                        EndLine: r.EndLine,
                        HeadingPath: r.HeadingPath
                    ));
                }
                return result;
            }
        }

        return FallbackLineChunk(text, chunkSpec);
    }

    private static IReadOnlyList<ChunkData> FallbackLineChunk(string text, ChunkingSpec chunkSpec)
    {
        string? currentHeading = null;
        var list = new List<ChunkData>();
        var currentChunkBuilder = new StringBuilder();
        int chunkStartLine = 1;
        int ordinal = 0;

        int maxChars = Math.Max(128, (chunkSpec.MaxTokens > 0 ? chunkSpec.MaxTokens : 512) * 2);
        int minChars = Math.Min(30, (chunkSpec.MinTokens > 0 ? chunkSpec.MinTokens : 50));
        bool preserveCode = chunkSpec.PreserveCodeBlocks;
        bool insideCodeFence = false;

        int lineIdx = 0;
        int pos = 0;
        int len = text.Length;
        while (pos <= len)
        {
            int nextNl = pos < len ? text.IndexOf('\n', pos) : -1;
            int lineEnd = nextNl >= 0 ? nextNl : len;
            int trimmedEnd = lineEnd > pos && text[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            var lineSpan = text.AsSpan(pos, trimmedEnd - pos);
            int lineNum = lineIdx + 1;

            var trimmedStart = lineSpan.TrimStart();
            if (preserveCode && trimmedStart.StartsWith("```", StringComparison.Ordinal))
            {
                insideCodeFence = !insideCodeFence;
            }

            if (!insideCodeFence && trimmedStart.StartsWith('#'))
            {
                currentHeading = trimmedStart.TrimStart("# ").Trim().ToString();
            }

            if (currentChunkBuilder.Length == 0)
            {
                chunkStartLine = lineNum;
            }

            if (currentChunkBuilder.Length > 0)
            {
                currentChunkBuilder.Append('\n');
            }
            currentChunkBuilder.Append(lineSpan);

            bool isSplitBoundary = !insideCodeFence && (
                (lineSpan.IsWhiteSpace() && currentChunkBuilder.Length >= minChars) ||
                currentChunkBuilder.Length >= maxChars
            );

            if (isSplitBoundary)
            {
                var chunkText = currentChunkBuilder.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(chunkText))
                {
                    list.Add(new ChunkData(
                        ChunkId: Guid.NewGuid().ToString("N"),
                        Ordinal: ordinal++,
                        Text: chunkText,
                        TokenCount: Math.Max(1, chunkText.Length / 4),
                        EmbeddingText: chunkText,
                        StartLine: chunkStartLine,
                        EndLine: lineNum,
                        HeadingPath: currentHeading
                    ));
                }
                currentChunkBuilder.Clear();
            }

            lineIdx++;
            if (nextNl < 0) break;
            pos = nextNl + 1;
        }

        if (currentChunkBuilder.Length > 0)
        {
            var remaining = currentChunkBuilder.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(remaining))
            {
                list.Add(new ChunkData(
                    ChunkId: Guid.NewGuid().ToString("N"),
                    Ordinal: ordinal++,
                    Text: remaining,
                    TokenCount: Math.Max(1, remaining.Length / 4),
                    EmbeddingText: remaining,
                    StartLine: chunkStartLine,
                    EndLine: Math.Max(chunkStartLine, lineIdx),
                    HeadingPath: currentHeading
                ));
            }
        }

        return list;
    }

    public static string ComputeSha256(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
