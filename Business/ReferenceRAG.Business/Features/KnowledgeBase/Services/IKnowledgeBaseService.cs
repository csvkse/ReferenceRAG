using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Jobs;
using ReferenceRAG.Core.Models;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>
/// 知识库与连接器管理应用服务契约
/// </summary>
public interface IKnowledgeBaseService
{
    Task<KnowledgeBaseDefinition> CreateKnowledgeBaseAsync(
        string name,
        string? description,
        string? embeddingSpecId = null,
        EmbeddingSpec? customSpec = null,
        string? chunkingSpecId = null,
        ChunkingSpec? customChunkingSpec = null,
        CancellationToken ct = default);

    Task<KnowledgeBaseDefinition> UpdateKnowledgeBaseAsync(
        string id,
        UpdateKnowledgeBaseRequest request,
        CancellationToken ct = default);

    Task<bool> ToggleKnowledgeBaseAsync(string id, bool enabled, CancellationToken ct = default);

    Task<IReadOnlyList<EmbeddingSpec>> ListEmbeddingSpecsAsync(CancellationToken ct = default);

    Task<EmbeddingSpec?> GetEmbeddingSpecAsync(string id, CancellationToken ct = default);

    Task SaveEmbeddingSpecAsync(EmbeddingSpec spec, CancellationToken ct = default);

    Task<bool> DeleteEmbeddingSpecAsync(string specId, CancellationToken ct = default);

    Task<IReadOnlyList<ChunkingSpec>> ListChunkingSpecsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ChunkingSpecView>> ListChunkingSpecViewsAsync(bool includeLegacy = false, CancellationToken ct = default);

    Task<ChunkingSpec?> GetChunkingSpecAsync(string id, CancellationToken ct = default);

    Task SaveChunkingSpecAsync(ChunkingSpec spec, CancellationToken ct = default);

    Task<bool> DeleteChunkingSpecAsync(string specId, CancellationToken ct = default);

    Task<ChunkingSpecDefaults> GetChunkingDefaultsAsync(CancellationToken ct = default);

    Task<ChunkingSpecDefaults> SaveChunkingDefaultsAsync(ChunkingSpecDefaults defaults, CancellationToken ct = default);

    Task<ConfigDriftResult> CheckConfigDriftAsync(string knowledgeBaseId, CancellationToken ct = default);

    /// <summary>
    /// 蓝绿影子重构索引作业化入口：校验 + 单飞占位后立即返回 Queued 作业（HTTP 202），
    /// 实际编码在独立后台任务中执行，与请求生命周期解耦。
    /// </summary>
    Task<JobDefinition> TriggerModelReindexJobAsync(string knowledgeBaseId, string? targetSpecId = null, CancellationToken ct = default);

    /// <summary>回滚到上一代向量索引（chunk_vectors_old 存在时可用）。</summary>
    Task<KnowledgeBaseDefinition> RollbackModelReindexAsync(string knowledgeBaseId, CancellationToken ct = default);

    /// <summary>重构作业面板状态：活跃作业 + 物理代次/影子/旧代表信息。</summary>
    Task<ReindexJobStatus> GetReindexStatusAsync(string knowledgeBaseId, CancellationToken ct = default);

    Task<KnowledgeBaseDefinition> UnbindModelAsync(string knowledgeBaseId, CancellationToken ct = default);

    Task<RechunkResult> TriggerRechunkAsync(string knowledgeBaseId, string? targetChunkingSpecId = null, CancellationToken ct = default);

    Task<KnowledgeBaseDefinition?> GetKnowledgeBaseAsync(string id, CancellationToken ct = default);

    Task<IReadOnlyList<KnowledgeBaseDefinition>> ListKnowledgeBasesAsync(CancellationToken ct = default);

    Task<bool> DeleteKnowledgeBaseAsync(string id, CancellationToken ct = default);

    Task<ConnectorDefinition> AddConnectorAsync(
        string knowledgeBaseId,
        string kind,
        string targetPath,
        string? filePattern = null,
        CancellationToken ct = default);

    /// <summary>
    /// 幂等挂载：同一知识库内已存在相同路径的连接器时直接返回，不重复创建。
    /// 跨知识库允许同一路径多次挂载。
    /// </summary>
    Task<(ConnectorDefinition Connector, bool Created)> EnsureConnectorAsync(
        string knowledgeBaseId,
        string kind,
        string targetPath,
        string? filePattern = null,
        CancellationToken ct = default);

    Task<ConnectorDefinition> UpdateConnectorAsync(
        string knowledgeBaseId,
        string connectorId,
        UpdateConnectorRequest request,
        CancellationToken ct = default);

    Task<ConnectorDefinition?> GetConnectorAsync(string connectorId, CancellationToken ct = default);

    Task<IReadOnlyList<ConnectorDetailDto>> GetConnectorsAsync(string knowledgeBaseId, CancellationToken ct = default);

    /// <summary>
    /// 全库连接器物理统计快照（只读租约直读各库 kb.db，不做目录可达性探测）。
    /// 源管理读模型的计数口径必须以此为准——旧单库 vectors.db 在物理隔离架构下已不再收到新写入。
    /// </summary>
    Task<IReadOnlyList<ConnectorStatsSnapshot>> GetConnectorStatsSnapshotAsync(CancellationToken ct = default);

    Task<bool> DeleteConnectorAsync(string knowledgeBaseId, string connectorId, bool cascade = true, CancellationToken ct = default);

    /// <summary>
    /// P2 对账：以 connectors 为事实来源、config.Sources 为投影，产出孤儿 / 未挂载 / 路径漂移报告。
    /// 只读，不修改任何数据（ReportOnly）。
    /// </summary>
    Task<SourceLinkReconcileReport> ReconcileAsync(CancellationToken ct = default);

    /// <summary>
    /// 路径迁移确认重绑：保留 connectorId 与既有索引数据，仅更新 target_path / path_key。
    /// 目标目录须存在，且同一知识库内不得已有连接器指向该路径。
    /// </summary>
    Task<ConnectorDefinition> RebindConnectorAsync(
        string knowledgeBaseId,
        string connectorId,
        string newTargetPath,
        CancellationToken ct = default);

    Task<JobDefinition> TriggerSyncJobAsync(string knowledgeBaseId, string connectorId, CancellationToken ct = default);
    Task<FolderReconciliationPreview> PreviewFolderReconciliationAsync(string knowledgeBaseId, string connectorId,
        CancellationToken ct = default, bool includeExcluded = false, IReadOnlyList<string>? deferredPaths = null,
        IReadOnlyList<string>? retainedIndexPaths = null);
    Task<JobDefinition> ApplyFolderReconciliationAsync(string knowledgeBaseId, string connectorId, FolderReconciliationRequest request, CancellationToken ct = default);

    Task<JobDefinition?> GetJobAsync(string jobId, CancellationToken ct = default);

    Task<IReadOnlyList<JobDefinition>> ListJobsAsync(string? knowledgeBaseId = null, CancellationToken ct = default);

    Task<bool> CancelJobAsync(string jobId, CancellationToken ct = default);

    Task<bool> DeleteJobAsync(string jobId, CancellationToken ct = default);

    Task<int> PruneJobsAsync(string? knowledgeBaseId = null, TimeSpan? olderThan = null, CancellationToken ct = default);

    // ==================== 文档增删改查 ====================
    Task<(IReadOnlyList<KnowledgeBaseDocumentRecord> Documents, int TotalCount)> GetDocumentsAsync(
        string knowledgeBaseId,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        string? connectorId = null,
        CancellationToken ct = default,
        string? name = null,
        DocumentNameMatch nameMatch = DocumentNameMatch.Contains,
        IReadOnlyList<string>? allowedSources = null,
        ReferenceRAG.Core.Features.DocumentExtraction.Metadata.DocumentMetadataFilter? metadataFilter = null);

    Task<KnowledgeBaseDocumentRecord?> GetDocumentByIdAsync(
        string knowledgeBaseId,
        string documentId,
        CancellationToken ct = default);

    Task<bool> DeleteDocumentByIdAsync(
        string knowledgeBaseId,
        string documentId,
        CancellationToken ct = default);

    Task<KnowledgeBaseDocumentRecord> CreateDocumentAsync(
        string knowledgeBaseId,
        string? connectorId,
        string? title,
        string content,
        string? sourceKey = null,
        CancellationToken ct = default);

    /// <summary>
    /// 对单篇文档执行重新切片与重索引（支持覆盖清除历史异常切片与向量，支持按需开启端侧 OCR 识别）
    /// </summary>
    Task<RechunkDocumentResult> RechunkDocumentAsync(
        string knowledgeBaseId,
        string documentId,
        bool enableOcr = false,
        int? startPage = null,
        int? maxPages = null,
        CancellationToken ct = default);

    // ==================== 切片增删改查 (HITL) ====================
    Task<(IReadOnlyList<KnowledgeBaseChunkRecord> Chunks, int TotalCount)> GetChunksAsync(
        string knowledgeBaseId,
        string? documentId = null,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        bool? enabledOnly = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? allowedSources = null);

    Task<KnowledgeBaseChunkRecord?> GetChunkByIdAsync(
        string knowledgeBaseId,
        string chunkId,
        CancellationToken ct = default);

    Task<KnowledgeBaseChunkRecord> CreateChunkAsync(
        string knowledgeBaseId,
        CreateChunkRequest request,
        CancellationToken ct = default);

    Task<KnowledgeBaseChunkRecord?> UpdateChunkAsync(
        string knowledgeBaseId,
        string chunkId,
        UpdateChunkRequest request,
        CancellationToken ct = default);

    Task<bool> ToggleChunkAsync(
        string knowledgeBaseId,
        string chunkId,
        bool enabled,
        CancellationToken ct = default);

    Task<bool> DeleteChunkAsync(
        string knowledgeBaseId,
        string chunkId,
        CancellationToken ct = default);

    /// <summary>
    /// 获取指定知识库或批量知识库的连接器路由与目录树
    /// </summary>
    Task<PathsResponse> GetPathsAsync(IReadOnlyList<string> knowledgeBaseIds, CancellationToken ct = default);
}

/// <summary>
/// 跨知识库检索应用服务契约
/// </summary>
public interface IKnowledgeBaseSearchService
{
    Task<IReadOnlyList<KnowledgeBaseDefinition>> ListAccessibleKnowledgeBasesAsync(
        IReadOnlyList<string> authorizedSourceNames, CancellationToken ct = default);

    Task<CrossKnowledgeBaseSearchResponse> SearchAsync(
        CrossKnowledgeBaseSearchRequest request,
        CancellationToken ct = default);

    Task<KnowledgeBaseSearchResponse> SearchAsync(
        KnowledgeBaseSearchRequest request,
        CancellationToken ct = default);

    Task<EvidenceReadResponse> ReadEvidenceAsync(
        EvidenceReadRequest request,
        SearchCaller? caller = null,
        CancellationToken ct = default);

    Task<KnowledgeBaseSearchStatusResponse> GetStatusAsync(
        SearchCaller? caller = null,
        CancellationToken ct = default);
}

public sealed record CrossKnowledgeBaseSearchRequest(
    string Query,
    IReadOnlyList<string>? KnowledgeBaseIds = null,
    int TopK = 10,
    FailurePolicy FailurePolicy = FailurePolicy.AllowPartial,
    TimeSpan? Timeout = null,
    float[]? QueryVector = null,
    bool UseLexicalTokenizer = false,
    bool AllowDegrade = false,
    IReadOnlyList<string>? Folders = null,
    string? DateFrom = null,
    string? DateTo = null,
    string? Category = null,
    string? SourceId = null)
{
    /// <summary>Trusted server-side API-key scope; null means unrestricted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? AuthorizedSourceNames { get; init; }
}

public sealed record CrossKnowledgeBaseSearchResponse(
    string Query,
    IReadOnlyList<RecallItem> Items,
    IReadOnlyList<string> SuccessfulKnowledgeBaseIds,
    IReadOnlyList<string> FailedKnowledgeBaseIds,
    bool PartialSuccess,
    ScoreKind ScoreKind,
    TimeSpan Elapsed,
    bool EarlyPruned = false,
    bool Degraded = false,
    /// <summary>降级原因（如"词法索引补齐中 (42%)"），用于前端明确告知用户当前走的是哪条降级通道。</summary>
    string? DegradationReason = null,
    /// <summary>
    /// 索引级降级：存储层因「词法索引未就绪 / 向量覆盖不全」而走了降级召回通道。
    /// 与 <paramref name="Degraded"/>（模型/服务级降级）区分开，避免把索引构建状态误判为模型故障。
    /// </summary>
    bool IndexDegraded = false,
    /// <summary>本次跨库检索的全链路耗时链（扇出 / 各库召回 / 融合），未开启时为 null。</summary>
    ReferenceRAG.Core.Tracing.TimingChain? TimingChain = null,
    /// <summary>
    /// 本次召回是否触发了词法「召回地板」：查询的内容词在本语料中不存在，
    /// 只能回落到虚词做宽松兜底。前端应提示"未找到匹配内容，以下为宽松结果"，
    /// 否则这些结果会被误认为精确命中（上一轮遗留的 P1）。
    /// </summary>
    bool UsedRecallFloor = false,
    /// <summary>
    /// 各库实际走的召回通道（kbId → "lexical" / "vector" / "hybrid"）。
    /// 纯词法库（spec_lexical_only）会被自动切到词法通道，但此前响应里没有任何字段说明这件事，
    /// 导致「语义检索」在纯词法库上看起来和真向量命中一样。
    /// </summary>
    IReadOnlyDictionary<string, string>? KbChannels = null,
    /// <summary>
    /// 没有任何一条结果达到可用阈值（或查询词在本语料完全不存在）。
    /// 与「返回 0 条」不同：此前不存在的词也会凑满 topK 条，模型无法识别「其实没命中」。
    /// </summary>
    bool NoMatch = false,
    /// <summary>NoMatch 的可读说明（模型据此决定是否改写查询）。</summary>
    string? NoMatchReason = null);
