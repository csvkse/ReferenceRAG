using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Interfaces;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Business.Features.Indexing.Contracts;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Chunking;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Jobs;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.ModelManagement.Runtime;
using ReferenceRAG.Core.Features.ModelManagement.Services;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Features.ModelManagement.Adapters;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Helpers;
using ReferenceRAG.Core.Services.Graph;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>
/// 知识库与数据连接器管理服务实现
/// </summary>
public sealed class KnowledgeBaseService : IKnowledgeBaseService
{
    private readonly ICatalogStore _catalog;
    private readonly IKnowledgeBaseStorageManager _storageManager;
    private readonly IModelRouter? _modelRouter;
    private readonly ILogger<KnowledgeBaseService>? _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ConfigManager? _configManager;
    private readonly IModelManager? _modelManager;
    private readonly IEmbeddingService? _embeddingService;
    private readonly IMarkdownChunker? _markdownChunker;
    private readonly KnowledgeBaseJobCoordinator _coordinator;
    private readonly IEmbeddingAdapterResolver? _adapterResolver;
    private readonly IIndexEventPublisher? _eventPublisher;
    private readonly IDocumentExtractorRouter? _extractorRouter;
    private readonly IKnowledgeBaseJobQueue? _jobQueue;

    public KnowledgeBaseService(
        ICatalogStore catalog,
        IKnowledgeBaseStorageManager storageManager,
        IModelRouter? modelRouter = null,
        ILogger<KnowledgeBaseService>? logger = null,
        ILoggerFactory? loggerFactory = null,
        ConfigManager? configManager = null,
        IModelManager? modelManager = null,
        IEmbeddingService? embeddingService = null,
        IMarkdownChunker? markdownChunker = null,
        KnowledgeBaseJobCoordinator? jobCoordinator = null,
        IEmbeddingAdapterResolver? adapterResolver = null,
        IIndexEventPublisher? eventPublisher = null,
        IDocumentExtractorRouter? extractorRouter = null,
        IKnowledgeBaseJobQueue? jobQueue = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
        _modelRouter = modelRouter;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _configManager = configManager;
        _modelManager = modelManager;
        _embeddingService = embeddingService;
        _markdownChunker = markdownChunker;
        _coordinator = jobCoordinator ?? new KnowledgeBaseJobCoordinator();
        _adapterResolver = adapterResolver;
        _eventPublisher = eventPublisher;
        _extractorRouter = extractorRouter;
        _jobQueue = jobQueue;
    }

    public async Task<KnowledgeBaseDefinition> CreateKnowledgeBaseAsync(
        string name,
        string? description,
        string? embeddingSpecId = null,
        EmbeddingSpec? customSpec = null,
        string? chunkingSpecId = null,
        ChunkingSpec? customChunkingSpec = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("知识库名称不能为空", nameof(name));

        var id = Guid.NewGuid().ToString("N")[..16];
        var now = DateTime.UtcNow;

        // 1. 处理 EmbeddingSpec 固化快照
        string finalEmbeddingSpecId;
        if (customSpec != null)
        {
            await _catalog.SaveEmbeddingSpecAsync(customSpec, ct);
            finalEmbeddingSpecId = customSpec.Id;
        }
        else if (string.Equals(embeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(embeddingSpecId, "lexical", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(embeddingSpecId, "none", StringComparison.OrdinalIgnoreCase))
        {
            finalEmbeddingSpecId = "spec_lexical_only";
        }
        else if (!string.IsNullOrWhiteSpace(embeddingSpecId) && embeddingSpecId != "default-spec")
        {
            finalEmbeddingSpecId = embeddingSpecId;
            var existingSpec = await _catalog.GetEmbeddingSpecAsync(finalEmbeddingSpecId, ct);
            if (existingSpec == null)
            {
                var allSpecs = await ListEmbeddingSpecsAsync(ct);
                var matched = allSpecs.FirstOrDefault(s => s.Id == finalEmbeddingSpecId);
                if (matched != null)
                {
                    await _catalog.SaveEmbeddingSpecAsync(matched, ct);
                }
            }
        }
        else
        {
            // 原型快照：从全局当前模型配置复制并固化；若全局未配置模型则优雅回退至纯词法
            var globalCfg = _configManager?.Load()?.Embedding;
            if (string.IsNullOrWhiteSpace(globalCfg?.ModelName) || globalCfg.ModelName.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                finalEmbeddingSpecId = "spec_lexical_only";
            }
            else
            {
                var snapshotSpecId = $"spec_emb_{id}";
                var isApiBackend = string.Equals(globalCfg?.ActiveBackend, "OpenAiApi", StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(globalCfg?.ApiBaseUrl);
                var snapshotDim = isApiBackend && globalCfg?.ApiDimension is > 0
                    ? globalCfg.ApiDimension.Value
                    : (_embeddingService?.Dimension > 0 ? _embeddingService.Dimension : 512);
                var snapshotSpec = new EmbeddingSpec(
                    Id: snapshotSpecId,
                    ModelName: globalCfg?.ModelName ?? "default-model",
                    Dimension: snapshotDim,
                    Metric: "cosine",
                    MaxTokens: globalCfg?.MaxSequenceLength > 0 ? globalCfg.MaxSequenceLength : 512,
                    IngestionBackend: isApiBackend ? "OpenAiApi" : (globalCfg?.ActiveBackend ?? "local"),
                    IngestionBaseUrl: isApiBackend ? globalCfg?.ApiBaseUrl : null,
                    IngestionApiKey: isApiBackend ? globalCfg?.ApiKey : null,
                    SearchBackend: isApiBackend ? "OpenAiApi" : (globalCfg?.ActiveBackend ?? "local")
                );
                await _catalog.SaveEmbeddingSpecAsync(snapshotSpec, ct);
                finalEmbeddingSpecId = snapshotSpecId;
            }
        }

        // 2. 处理 ChunkingSpec 统一绑定（Clean-Break：不再从全局配置生成 spec_chunk_<kbId> 匿名快照）
        string finalChunkingSpecId;
        if (customChunkingSpec != null)
        {
            await _catalog.SaveChunkingSpecAsync(customChunkingSpec, ct);
            finalChunkingSpecId = customChunkingSpec.Id;
        }
        else if (!string.IsNullOrWhiteSpace(chunkingSpecId))
        {
            finalChunkingSpecId = chunkingSpecId.Trim();
        }
        else
        {
            var defaults = await _catalog.GetChunkingDefaultsAsync(ct);
            finalChunkingSpecId = string.Equals(finalEmbeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase)
                ? defaults.DefaultLexicalSpecId
                : defaults.DefaultDenseSpecId;
        }

        // 校验 ChunkingSpec 与 EmbeddingSpec 的相容性（模型刚性物理上限守卫）
        var chunkSpecToValidate = customChunkingSpec
            ?? (finalChunkingSpecId.StartsWith("spec_chunk_") ? await _catalog.GetChunkingSpecAsync(finalChunkingSpecId, ct) : null)
            ?? await _catalog.GetChunkingSpecAsync(finalChunkingSpecId, ct);
        if (chunkSpecToValidate != null)
        {
            await ValidateChunkingSpecAgainstModelAsync(chunkSpecToValidate, finalEmbeddingSpecId, ct);
        }

        var kb = new KnowledgeBaseDefinition(
            Id: id,
            Name: name.Trim(),
            Description: description?.Trim(),
            Enabled: true,
            DesiredConfigRevision: 1,
            EffectiveConfigRevision: 1,
            EmbeddingSpecId: finalEmbeddingSpecId,
            CreatedAt: now,
            UpdatedAt: now,
            ChunkingSpecId: finalChunkingSpecId
        );

        // 初始化底层存储
        await using var lease = await _storageManager.AcquireLeaseAsync(id, StorageAccess.ReadWrite, ct);
        await lease.Store.InitializeAsync(ct);

        await _catalog.SaveKnowledgeBaseAsync(kb, ct);
        _logger?.LogInformation("[KnowledgeBaseService] 创建知识库成功: {Id} ({Name}), EmbeddingSpec: {EmbSpec}, ChunkingSpec: {ChunkSpec}",
            id, name, finalEmbeddingSpecId, finalChunkingSpecId);
        return kb;
    }

    public Task<KnowledgeBaseDefinition?> GetKnowledgeBaseAsync(string id, CancellationToken ct = default)
    {
        return _catalog.GetKnowledgeBaseAsync(id, ct);
    }

    public Task<IReadOnlyList<KnowledgeBaseDefinition>> ListKnowledgeBasesAsync(CancellationToken ct = default)
    {
        return _catalog.ListKnowledgeBasesAsync(ct);
    }

    public async Task<bool> DeleteKnowledgeBaseAsync(string id, CancellationToken ct = default)
    {
        var deleted = await _catalog.DeleteKnowledgeBaseAsync(id, ct);
        if (deleted)
        {
            try
            {
                await _storageManager.DeleteKnowledgeBaseAsync(id, ct);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 物理删除知识库存储目录失败: {Id}", id);
            }
        }
        return deleted;
    }

    public async Task<ConnectorDefinition> AddConnectorAsync(
        string knowledgeBaseId,
        string kind,
        string targetPath,
        string? filePattern = null,
        CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct);
        if (kb == null)
        {
            throw new InvalidOperationException($"知识库未找到: {knowledgeBaseId}");
        }
        if (!KnowledgeBaseMutationPolicies.For(kb).CanManageConnectors)
        {
            throw new KnowledgeBaseForbiddenOperationException($"托管书架知识库 [{kb.Name}] 的数据源已锁定，禁止手动新增连接器。");
        }

        var id = Guid.NewGuid().ToString("N")[..16];
        var now = DateTime.UtcNow;

        var connector = new ConnectorDefinition(
            Id: id,
            KnowledgeBaseId: knowledgeBaseId,
            Kind: kind,
            TargetPath: targetPath,
            FilePattern: filePattern,
            ConfigRevision: 1,
            Enabled: true,
            CreatedAt: now,
            UpdatedAt: now
        );

        await _catalog.SaveConnectorAsync(connector, ct);
        _logger?.LogInformation("[KnowledgeBaseService] 新增连接器成功: {Id} -> KB {KbId}", id, knowledgeBaseId);
        return connector;
    }

    public async Task<(ConnectorDefinition Connector, bool Created)> EnsureConnectorAsync(
        string knowledgeBaseId,
        string kind,
        string targetPath,
        string? filePattern = null,
        CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct);
        if (kb == null)
        {
            throw new InvalidOperationException($"知识库未找到: {knowledgeBaseId}");
        }
        if (!KnowledgeBaseMutationPolicies.For(kb).CanManageConnectors)
        {
            throw new KnowledgeBaseForbiddenOperationException($"托管书架知识库 [{kb.Name}] 的数据源已锁定，禁止手动新增连接器。");
        }

        var key = NormalizePathKey(targetPath);
        var existing = (await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct))
            .FirstOrDefault(c => NormalizePathKey(c.TargetPath) == key);

        if (existing != null)
        {
            // 已有连接器：仅在原规则为空时补齐，不覆盖用户配置
            if (!string.IsNullOrWhiteSpace(filePattern) && string.IsNullOrWhiteSpace(existing.FilePattern))
            {
                var patched = existing with { FilePattern = filePattern, UpdatedAt = DateTime.UtcNow };
                await _catalog.SaveConnectorAsync(patched, ct);
                return (patched, false);
            }
            return (existing, false);
        }

        try
        {
            var created = await AddConnectorAsync(knowledgeBaseId, kind, targetPath, filePattern, ct);
            return (created, true);
        }
        catch (Exception)
        {
            // 并发插入触发唯一索引冲突时回查已存在记录，保持幂等
            var raced = (await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct))
                .FirstOrDefault(c => NormalizePathKey(c.TargetPath) == key);
            if (raced != null) return (raced, false);
            throw;
        }
    }

    private static string NormalizePathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
    }

    // ==================== P2：事件驱动与漂移治理（remaining-plan §1） ====================

    /// <summary>
    /// 只读对账：connectors（事实） vs config.Sources（投影）。
    /// 产出 Orphaned（物理目录消失且无候选）/ Drifted（消失但有疑似改名候选）/ Unlinked（残留投影）。
    /// 首版只报告，不删除连接器、不清理语料。
    /// </summary>
    public async Task<SourceLinkReconcileReport> ReconcileAsync(CancellationToken ct = default)
    {
        var kbs = await _catalog.ListKnowledgeBasesAsync(ct);
        var connectors = new List<(KnowledgeBaseDefinition Kb, ConnectorDefinition Connector)>();
        foreach (var kb in kbs)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var conn in await _catalog.GetConnectorsByKnowledgeBaseAsync(kb.Id, ct))
                connectors.Add((kb, conn));
        }

        var configSources = _configManager?.Load()?.Sources?.ToList() ?? new List<SourceFolder>();
        var linkedKeys = new HashSet<string>(
            connectors.Select(x => NormalizePathKey(x.Connector.TargetPath)),
            StringComparer.OrdinalIgnoreCase);
        var issues = new List<SourceLinkDriftIssue>();

        // 1) 事实侧：连接器指向的物理目录是否还在（跳过托管书架内部连接器，避免产生外部源误报）
        foreach (var group in connectors.Where(x => !x.Connector.IsManaged && !x.Kb.IsBookshelf).GroupBy(x => NormalizePathKey(x.Connector.TargetPath)))
        {
            ct.ThrowIfCancellationRequested();
            var path = group.First().Connector.TargetPath;
            if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path)) continue;

            var candidates = FindRebindCandidates(path, linkedKeys);
            foreach (var (kb, connector) in group)
            {
                if (candidates.Count > 0)
                {
                    issues.Add(new SourceLinkDriftIssue(
                        SourceLinkDriftKind.Drifted,
                        path,
                        $"物理目录不存在，检测到 {candidates.Count} 个疑似改名/迁移的候选目录；确认后可重绑（保留原连接器与索引数据）。",
                        KnowledgeBaseId: kb.Id,
                        KnowledgeBaseName: kb.Name,
                        ConnectorId: connector.Id,
                        RebindCandidates: candidates));
                }
                else
                {
                    issues.Add(new SourceLinkDriftIssue(
                        SourceLinkDriftKind.Orphaned,
                        path,
                        "连接器指向的物理目录已不存在（孤儿连接器），可在确认后一键清理。",
                        KnowledgeBaseId: kb.Id,
                        KnowledgeBaseName: kb.Name,
                        ConnectorId: connector.Id));
                }
            }
        }

        // 2) 投影侧：config.Sources 中是否存在没有任何连接器指向的残留行
        foreach (var source in configSources)
        {
            if (linkedKeys.Contains(NormalizePathKey(source.Path))) continue;
            issues.Add(new SourceLinkDriftIssue(
                SourceLinkDriftKind.Unlinked,
                source.Path,
                "源仍在配置中，但已未挂载到任何知识库（解绑后的残留投影）。",
                SourceName: source.Name));
        }

        var report = new SourceLinkReconcileReport(
            DateTime.UtcNow, kbs.Count, connectors.Count, configSources.Count, issues);
        _logger?.LogInformation(
            "[KnowledgeBaseService] 对账完成: KB={KbCount} Connector={ConnCount} Source={SourceCount} Issues={IssueCount}",
            kbs.Count, connectors.Count, configSources.Count, issues.Count);
        return report;
    }

    /// <summary>
    /// 在缺失目录的同级下寻找「名称相似」的候选目录（模拟用户把 foo 改成 bar 的场景）。
    /// 只做名称相似度（Dice 字符二元组），不递归扫描、不比较体积，避免对账变成重 IO。
    /// </summary>
    private static IReadOnlyList<string> FindRebindCandidates(string missingPath, ISet<string> linkedKeys)
    {
        try
        {
            var trimmed = Path.TrimEndingDirectorySeparator(missingPath);
            var parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return Array.Empty<string>();
            var leaf = Path.GetFileName(trimmed);

            return Directory.EnumerateDirectories(parent)
                .Take(256)
                .Where(d => !linkedKeys.Contains(NormalizePathKey(d)))
                .Select(d => (Path: d, Score: NameSimilarity(leaf, Path.GetFileName(Path.TrimEndingDirectorySeparator(d)))))
                .Where(x => x.Score >= 0.6)
                .OrderByDescending(x => x.Score)
                .Take(3)
                .Select(x => x.Path)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static double NameSimilarity(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return 1.0;
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
        a = a.ToLowerInvariant();
        b = b.ToLowerInvariant();
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)) return 0.8;

        var bigrams = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < a.Length - 1; i++)
        {
            var g = a.Substring(i, 2);
            bigrams[g] = bigrams.GetValueOrDefault(g) + 1;
        }
        var matches = 0;
        for (var i = 0; i < b.Length - 1; i++)
        {
            var g = b.Substring(i, 2);
            if (bigrams.TryGetValue(g, out var remaining) && remaining > 0)
            {
                matches++;
                bigrams[g] = remaining - 1;
            }
        }
        var total = Math.Max(1, (a.Length - 1) + (b.Length - 1));
        return 2.0 * matches / total;
    }

    /// <summary>
    /// 确认重绑：原地更新 target_path（CatalogStore.SaveConnectorAsync 的 ON CONFLICT(id) DO UPDATE
    /// 会同步刷新 path_key），保留 connectorId 与全部已索引语料。
    /// 若目标路径已被同 KB 的另一连接器占用，则拒绝，避免触发 ux_connectors_kb_path 唯一约束。
    /// </summary>
    public async Task<ConnectorDefinition> RebindConnectorAsync(
        string knowledgeBaseId,
        string connectorId,
        string newTargetPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newTargetPath))
            throw new ArgumentException("新路径不能为空", nameof(newTargetPath));
        if (!Directory.Exists(newTargetPath))
            throw new InvalidOperationException($"目标目录不存在或不可访问: {newTargetPath}");

        var connector = await _catalog.GetConnectorAsync(connectorId, ct);
        if (connector == null || !string.Equals(connector.KnowledgeBaseId, knowledgeBaseId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"连接器未找到: {connectorId}");
        if (connector.IsManaged)
            throw new KnowledgeBaseForbiddenOperationException("托管书架内部数据源已锁定，禁止重绑路径。");

        var key = NormalizePathKey(newTargetPath);
        var conflict = (await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct))
            .FirstOrDefault(c => c.Id != connectorId && NormalizePathKey(c.TargetPath) == key);
        if (conflict != null)
            throw new InvalidOperationException($"知识库内已存在指向该路径的连接器: {conflict.Id}");

        var rebound = connector with { TargetPath = newTargetPath, UpdatedAt = DateTime.UtcNow };
        await _catalog.SaveConnectorAsync(rebound, ct);
        _logger?.LogInformation(
            "[KnowledgeBaseService] 连接器 {Id} 已重绑: {Old} -> {New}（保留索引数据）",
            connectorId, connector.TargetPath, newTargetPath);
        return rebound;
    }

    public async Task<IReadOnlyList<ConnectorDetailDto>> GetConnectorsAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        var rawConnectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct);
        if (rawConnectors.Count == 0) return Array.Empty<ConnectorDetailDto>();

        var result = new List<ConnectorDetailDto>(rawConnectors.Count);
        try
        {
            await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadOnly, ct);
            foreach (var c in rawConnectors)
            {
                var (state, isReachable, diagMsg) = ProbeDirectory(c.TargetPath, c.Kind);
                var (docCount, chunkCount) = await lease.Store.GetConnectorStatsAsync(c.Id, ct);
                result.Add(new ConnectorDetailDto(
                    Id: c.Id,
                    KnowledgeBaseId: c.KnowledgeBaseId,
                    Kind: c.Kind,
                    TargetPath: c.TargetPath,
                    FilePattern: c.FilePattern,
                    ConfigRevision: c.ConfigRevision,
                    Enabled: c.Enabled,
                    CreatedAt: c.CreatedAt,
                    UpdatedAt: c.UpdatedAt,
                    DocumentCount: docCount,
                    ChunkCount: chunkCount,
                    IsReachable: isReachable,
                    Reachability: state,
                    DiagnosticMessage: diagMsg,
                    IsManaged: c.IsManaged
                ));
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[KnowledgeBaseService] 获取连接器聚合统计降级: {Message}", ex.Message);
            result.Clear();
            foreach (var c in rawConnectors)
            {
                var (state, isReachable, diagMsg) = ProbeDirectory(c.TargetPath, c.Kind);
                result.Add(new ConnectorDetailDto(
                    Id: c.Id,
                    KnowledgeBaseId: c.KnowledgeBaseId,
                    Kind: c.Kind,
                    TargetPath: c.TargetPath,
                    FilePattern: c.FilePattern,
                    ConfigRevision: c.ConfigRevision,
                    Enabled: c.Enabled,
                    CreatedAt: c.CreatedAt,
                    UpdatedAt: c.UpdatedAt,
                    DocumentCount: 0,
                    ChunkCount: 0,
                    IsReachable: isReachable,
                    Reachability: state,
                    DiagnosticMessage: diagMsg ?? $"统计暂不可用: {ex.Message}",
                    IsManaged: c.IsManaged
                ));
            }
            return result;
        }
    }

    public async Task<IReadOnlyList<ConnectorStatsSnapshot>> GetConnectorStatsSnapshotAsync(CancellationToken ct = default)
    {
        var kbs = await _catalog.ListKnowledgeBasesAsync(ct);
        var result = new List<ConnectorStatsSnapshot>();
        foreach (var kb in kbs)
        {
            ct.ThrowIfCancellationRequested();
            var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(kb.Id, ct);
            if (connectors.Count == 0) continue;

            var kbStats = new List<ConnectorStatsSnapshot>(connectors.Count);
            try
            {
                await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
                foreach (var c in connectors)
                {
                    var (docCount, chunkCount) = await lease.Store.GetConnectorStatsAsync(c.Id, ct);
                    kbStats.Add(new ConnectorStatsSnapshot(
                        kb.Id, c.Id, c.TargetPath, c.FilePattern, c.Enabled, docCount, chunkCount, c.UpdatedAt));
                }
            }
            catch (Exception ex)
            {
                // 单库统计失败不应污染其余知识库：跳过该库并记录告警。
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 连接器统计快照跳过知识库 {KbId}: {Message}", kb.Id, ex.Message);
                continue;
            }
            result.AddRange(kbStats);
        }
        return result;
    }

    private static (ConnectorReachabilityState State, bool IsReachable, string? Message) ProbeDirectory(string targetPath, string kind)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return (ConnectorReachabilityState.Unreachable, false, "路径为空");

        var cleanPath = targetPath.Trim();
        try
        {
            if (string.Equals(kind, "singlefile", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(kind, "file", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(cleanPath))
                    return (ConnectorReachabilityState.Reachable, true, null);
                return (ConnectorReachabilityState.Unreachable, false, "文件不存在");
            }

            if (Directory.Exists(cleanPath))
            {
                try
                {
                    _ = Directory.EnumerateFileSystemEntries(cleanPath).Take(1).ToList();
                    return (ConnectorReachabilityState.Reachable, true, null);
                }
                catch (UnauthorizedAccessException)
                {
                    return (ConnectorReachabilityState.AccessDenied, false, "目录存在但当前进程无访问/遍历权限");
                }
            }

            return (ConnectorReachabilityState.Unreachable, false, "目录不存在");
        }
        catch (Exception ex)
        {
            return (ConnectorReachabilityState.Unknown, false, $"探测发生异常: {ex.Message}");
        }
    }

    public async Task<bool> DeleteConnectorAsync(string knowledgeBaseId, string connectorId, bool cascade = true, CancellationToken ct = default)
    {
        var connector = await _catalog.GetConnectorAsync(connectorId, ct);
        if (connector == null || !string.Equals(connector.KnowledgeBaseId, knowledgeBaseId, StringComparison.Ordinal))
        {
            return false;
        }
        if (connector.IsManaged)
        {
            throw new KnowledgeBaseForbiddenOperationException("托管书架内部数据源已锁定，禁止删除连接器。");
        }

        if (cascade)
        {
            try
            {
                await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
                await lease.Store.PurgeConnectorDataAsync(connectorId, ct);
                _logger?.LogInformation("[KnowledgeBaseService] 已物理级联清空连接器 {ConnectorId} 对应全部数据", connectorId);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "[KnowledgeBaseService] 级联清除连接器 {ConnectorId} 失败，保留连接器记录以允许安全重试", connectorId);
                throw;
            }
        }
        return await _catalog.DeleteConnectorAsync(connectorId, ct);
    }

    public async Task<PathsResponse> GetPathsAsync(IReadOnlyList<string> knowledgeBaseIds, CancellationToken ct = default)
    {
        var response = new PathsResponse();
        var targetIds = knowledgeBaseIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList() ?? new List<string>();

        if (targetIds.Count == 0)
        {
            var allKbs = await _catalog.ListKnowledgeBasesAsync(ct);
            targetIds = allKbs.Where(k => k.Enabled).Select(k => k.Id).ToList();
        }

        var isMultiKb = targetIds.Count > 1;
        foreach (var kbId in targetIds)
        {
            try
            {
                var kb = await _catalog.GetKnowledgeBaseAsync(kbId, ct);
                if (kb == null || !kb.Enabled) continue;

                var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(kbId, ct);
                if (connectors.Count == 0) continue;

                await using var lease = await _storageManager.AcquireLeaseAsync(kbId, StorageAccess.ReadOnly, ct);
                var paths = await lease.Store.GetPathsAsync(connectors, ct);

                foreach (var p in paths)
                {
                    if (isMultiKb)
                    {
                        p.Name = $"{kb.Name} - {p.Name}";
                    }
                    response.Sources.Add(p);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 获取知识库 {KbId} 路径失败", kbId);
            }
        }

        return response;
    }

    public Task<JobDefinition> TriggerSyncJobAsync(string knowledgeBaseId, string connectorId, CancellationToken ct = default)
        => TriggerSyncJobCoreAsync(knowledgeBaseId, connectorId, null, ct);

    public async Task<FolderReconciliationPreview> PreviewFolderReconciliationAsync(
        string knowledgeBaseId, string connectorId, CancellationToken ct = default, bool includeExcluded = false,
        IReadOnlyList<string>? deferredPaths = null, IReadOnlyList<string>? retainedIndexPaths = null)
    {
        var connector = await _catalog.GetConnectorAsync(connectorId, ct);
        if (connector == null || connector.KnowledgeBaseId != knowledgeBaseId)
            throw new KeyNotFoundException("知识库连接器不存在。");

        return await CreateSyncWorker().PreviewFolderReconciliationAsync(connector, ct, includeExcluded,
            deferredPaths, retainedIndexPaths);
    }

    public async Task<JobDefinition> ApplyFolderReconciliationAsync(string knowledgeBaseId, string connectorId,
        FolderReconciliationRequest request, CancellationToken ct = default)
    {
        var preview = await PreviewFolderReconciliationAsync(knowledgeBaseId, connectorId, ct, request.IncludeExcluded,
            request.DeferredPaths, request.RetainedIndexPaths);
        if (preview.PlanToken == null || preview.PlanToken != request.PlanToken)
            throw new KnowledgeBaseJobConflictException("对账预览已过期或文件清单不完整，请重新预览。");
        if (preview.RequiresConfirmation && !request.Confirm)
            throw new InvalidOperationException("本次对账范围需要确认。");

        return await TriggerSyncJobCoreAsync(knowledgeBaseId, connectorId, request, ct);
    }

    private KnowledgeBaseSyncWorker CreateSyncWorker()
    {
        var settings = _configManager?.Load().Indexing;
        return new KnowledgeBaseSyncWorker(_catalog, _storageManager, _modelRouter,
            _loggerFactory?.CreateLogger<KnowledgeBaseSyncWorker>(), _loggerFactory,
            settings?.EmbeddingEnabled ?? true, _markdownChunker, _extractorRouter,
            settings?.ReconciliationConfirmationCount ?? 100, settings?.ReconciliationConfirmationRatio ?? 0.2);
    }

    private async Task<JobDefinition> TriggerSyncJobCoreAsync(string knowledgeBaseId, string connectorId,
        FolderReconciliationRequest? reconciliation, CancellationToken ct)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct);
        if (kb == null) throw new InvalidOperationException($"知识库未找到: {knowledgeBaseId}");

        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct);
        var connectorDef = connectors.FirstOrDefault(c => c.Id == connectorId)
            ?? throw new InvalidOperationException($"连接器未找到: {connectorId}");

        var jobId = Guid.NewGuid().ToString("N")[..16];
        var cts = new CancellationTokenSource();

        // 单飞互斥门禁：检查知识库是否已有长时写任务，若有抛出 409
        if (!_coordinator.TryBeginJob(knowledgeBaseId, jobId, JobOperation.Sync, cts, out var activeConflict))
        {
            cts.Dispose();
            throw new KnowledgeBaseJobConflictException(
                $"知识库 [{knowledgeBaseId}] 已有进行中的后台任务: {activeConflict?.JobId} ({activeConflict?.Operation})，请等待完成或先取消。");
        }

        var job = new JobDefinition(
            Id: jobId,
            Operation: JobOperation.Sync,
            KnowledgeBaseId: knowledgeBaseId,
            ExpectedIndexEpoch: 1,
            Status: JobStatus.Queued,
            Phase: OperationPhase.None,
            TotalUnits: 0,
            ProcessedUnits: 0,
            IdempotencyKey: $"{knowledgeBaseId}:{connectorId}:{DateTime.UtcNow.Ticks}",
            ErrorMessage: null,
            CreatedAt: DateTime.UtcNow,
            FinishedAt: null
        );

        var saved = false;
        try
        {
            await _catalog.SaveJobAsync(job, ct);
            saved = true;
            if (_jobQueue != null)
            {
                await _jobQueue.EnqueueAsync(KnowledgeBaseJobRequest.ForSync(job, connectorDef, cts, reconciliation), ct);
                return job;
            }
        }
        catch (Exception ex)
        {
            try
            {
                if (saved)
                {
                    await _catalog.SaveJobAsync(job with
                    {
                        Status = ex is OperationCanceledException ? JobStatus.Cancelled : JobStatus.Failed,
                        ErrorMessage = "同步任务未能入队。",
                        FinishedAt = DateTime.UtcNow
                    }, CancellationToken.None);
                }
            }
            catch (Exception saveError)
            {
                _logger?.LogError(saveError, "无法记录同步任务 {JobId} 的入队失败状态。", jobId);
            }
            finally
            {
                _coordinator.EndJob(knowledgeBaseId, jobId);
                cts.Dispose();
            }
            throw;
        }

        // 无受管队列的宿主仍以相同工作者执行同步。
        _ = Task.Run(async () =>
        {
            try
            {
                await using IDataConnector connectorInstance = connectorDef.Kind.ToLowerInvariant() switch
                {
                    "singlefile" or "file" => new SingleFileConnector(connectorDef.Id, knowledgeBaseId, connectorDef.TargetPath),
                    _ => new LocalFolderConnector(connectorDef.Id, knowledgeBaseId, connectorDef.TargetPath, connectorDef.FilePattern)
                };
                await CreateSyncWorker().ExecuteSyncAsync(job, connectorInstance, cts.Token, reconciliation);
            }
            finally
            {
                _coordinator.EndJob(knowledgeBaseId, jobId);
                cts.Dispose();
            }
        });

        return job;
    }

    public Task<JobDefinition?> GetJobAsync(string jobId, CancellationToken ct = default)
    {
        return _catalog.GetJobAsync(jobId, ct);
    }

    public Task<IReadOnlyList<JobDefinition>> ListJobsAsync(string? knowledgeBaseId = null, CancellationToken ct = default)
    {
        return _catalog.ListJobsAsync(knowledgeBaseId, ct);
    }

    public async Task<bool> CancelJobAsync(string jobId, CancellationToken ct = default)
    {
        var job = await _catalog.GetJobAsync(jobId, ct);
        if (job == null) return false;

        // 如果已在终态，幂等返回成功
        if (job.Status is JobStatus.Succeeded or JobStatus.PartiallySucceeded or JobStatus.Failed or JobStatus.Cancelled)
        {
            return true;
        }

        bool hasRunningWorker = _coordinator.TryGetCts(jobId, out var cts) && cts != null;

        if (hasRunningWorker)
        {
            var smLogger = _loggerFactory?.CreateLogger<JobStateMachine>();
            var sm = new JobStateMachine(job, _catalog, smLogger,
                changed: j => BroadcastReindexJobAsync(j, CancellationToken.None));
            await sm.RequestCancelAsync(CancellationToken.None);

            try
            {
                cts!.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
        else
        {
            // 孤儿任务或无本地工作者：直接安全收口为已取消终态
            var updated = job with
            {
                Status = JobStatus.Cancelled,
                ErrorMessage = job.ErrorMessage ?? "用户手动取消任务",
                FinishedAt = DateTime.UtcNow
            };
            await _catalog.SaveJobAsync(updated, CancellationToken.None);
            await BroadcastReindexJobAsync(updated, CancellationToken.None);
        }

        _coordinator.EndJob(job.KnowledgeBaseId, jobId);
        return true;
    }

    public Task<bool> DeleteJobAsync(string jobId, CancellationToken ct = default)
    {
        return _catalog.DeleteJobAsync(jobId, ct);
    }

    public Task<int> PruneJobsAsync(string? knowledgeBaseId = null, TimeSpan? olderThan = null, CancellationToken ct = default)
    {
        return _catalog.PruneJobsAsync(knowledgeBaseId, olderThan, ct);
    }

    public async Task<IReadOnlyList<EmbeddingSpec>> ListEmbeddingSpecsAsync(CancellationToken ct = default)
    {
        var result = new List<EmbeddingSpec>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 系统默认模板 (Default Template)
        var defaultSpec = new EmbeddingSpec(
            Id: "default-spec",
            ModelName: "bge-small-zh-v1.5",
            Dimension: 512,
            Metric: "cosine",
            MaxTokens: 512
        );
        result.Add(defaultSpec);
        seenIds.Add(defaultSpec.Id);

        // 2. 本地已下载、物理存在且已启用的 Embedding 模型 (Strict Physical Validity Gate)
        if (_modelManager != null)
        {
            var downloaded = _modelManager.GetDownloadedModels()
                .Where(m => m.ModelType.Equals("embedding", StringComparison.OrdinalIgnoreCase)
                            && m.IsDownloaded
                            && m.PhysicalExists
                            && m.IsEnabled)
                .ToList();

            foreach (var m in downloaded)
            {
                var specId = $"local_{m.Name}";
                if (!seenIds.Contains(specId))
                {
                    result.Add(new EmbeddingSpec(
                        Id: specId,
                        // ModelName 必须是规范 ID（m.Name）而非展示名（m.DisplayName）：
                        // 该字段是模型身份键，与全局配置 Embedding.ModelName 及 Spec Id 同源比较；
                        // 存入展示名会使漂移检测恒不相等（"BGE M3" vs "bge-m3"），
                        // 导致已对齐的模型被误报为「偏离(建议重排)」。展示名仅用于 UI 呈现。
                        ModelName: m.Name,
                        Dimension: m.Dimension > 0 ? m.Dimension : 512,
                        Metric: "cosine",
                        MaxTokens: m.MaxSequenceLength > 0 ? m.MaxSequenceLength : 512,
                        SearchBackend: "LocalOnnx"
                    ));
                    seenIds.Add(specId);
                }
            }
        }

        // 3. 集中式模型服务商已启用的 Embedding 模型 (Centralized Model Providers)
        if (_configManager != null)
        {
            var config = _configManager.Load();
            if (config.ModelProviders != null)
            {
                foreach (var prov in config.ModelProviders.Where(p => p.Enabled))
                {
                    if (prov.Models != null)
                    {
                        foreach (var mod in prov.Models.Where(m => m.Enabled && m.ModelType.Equals("embedding", StringComparison.OrdinalIgnoreCase)))
                        {
                            var specId = $"prov_{prov.Id}_{mod.ModelId}";
                            if (!seenIds.Contains(specId))
                            {
                                result.Add(new EmbeddingSpec(
                                    Id: specId,
                                    // 同 local_* 分支：ModelName 承载模型身份，须用规范 ModelId；
                                    // Provider 名另由 IngestionBackend 等字段承载，不混入身份键。
                                    ModelName: mod.ModelId,
                                    Dimension: mod.Dimension > 0 ? mod.Dimension : 1024,
                                    Metric: "cosine",
                                    MaxTokens: mod.MaxTokens > 0 ? mod.MaxTokens : 8192,
                                    EnableDualChannel: false,
                                    IngestionBackend: "OpenAiApi",
                                    IngestionBaseUrl: prov.BaseUrl,
                                    IngestionApiKey: prov.ApiKey,
                                    SearchBackend: null
                                ));
                                seenIds.Add(specId);
                            }
                        }
                    }
                }
            }
        }

        // 4. 合并 catalog 中已存在的自定义 specs (如有，剔除历史幽灵硬编码)
        var customSpecs = await _catalog.ListEmbeddingSpecsAsync(ct);
        foreach (var cs in customSpecs)
        {
            if (cs.Id == "bge-m3-default" || cs.Id == "bge-small-zh-default" || cs.Id == "openai-small-default" || cs.Id == "minilm-default")
            {
                continue;
            }
            if (!seenIds.Contains(cs.Id))
            {
                result.Add(cs);
                seenIds.Add(cs.Id);
            }
        }

        return result;
    }

    public async Task<KnowledgeBaseDefinition> UpdateKnowledgeBaseAsync(
        string id,
        UpdateKnowledgeBaseRequest request,
        CancellationToken ct = default)
    {
        var existing = await _catalog.GetKnowledgeBaseAsync(id, ct)
            ?? throw new KeyNotFoundException($"知识库不存在: {id}");

        var name = string.IsNullOrWhiteSpace(request.Name) ? existing.Name : request.Name.Trim();
        var desc = request.Description != null ? request.Description.Trim() : existing.Description;
        var enabled = request.Enabled ?? existing.Enabled;
        var specId = string.IsNullOrWhiteSpace(request.EmbeddingSpecId) ? existing.EmbeddingSpecId : request.EmbeddingSpecId.Trim();
        var chunkSpecId = string.IsNullOrWhiteSpace(request.ChunkingSpecId) ? existing.ChunkingSpecId : request.ChunkingSpecId.Trim();

        // 校验变更的分段规格与当前模型的相容性
        if (!string.IsNullOrWhiteSpace(request.ChunkingSpecId) && !string.Equals(request.ChunkingSpecId.Trim(), existing.ChunkingSpecId, StringComparison.OrdinalIgnoreCase))
        {
            var targetChunkSpec = await _catalog.GetChunkingSpecAsync(request.ChunkingSpecId.Trim(), ct)
                ?? (await ListChunkingSpecsAsync(ct)).FirstOrDefault(s => s.Id.Equals(request.ChunkingSpecId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"分段配置未找到: {request.ChunkingSpecId}");
            await ValidateChunkingSpecAgainstModelAsync(targetChunkSpec, specId, ct);
        }

        var updated = existing with
        {
            Name = name,
            Description = desc,
            Enabled = enabled,
            EmbeddingSpecId = specId,
            ChunkingSpecId = chunkSpecId,
            DesiredConfigRevision = existing.DesiredConfigRevision + 1,
            EffectiveConfigRevision = existing.EffectiveConfigRevision + 1,
            UpdatedAt = DateTime.UtcNow
        };

        await _catalog.SaveKnowledgeBaseAsync(updated, ct);
        _logger?.LogInformation("[KnowledgeBaseService] 知识库已更新: {Id} ({Name})", id, name);
        return updated;
    }

    public async Task<bool> ToggleKnowledgeBaseAsync(string id, bool enabled, CancellationToken ct = default)
    {
        var existing = await _catalog.GetKnowledgeBaseAsync(id, ct);
        if (existing == null) return false;
        var updated = existing with
        {
            Enabled = enabled,
            DesiredConfigRevision = existing.DesiredConfigRevision + 1,
            EffectiveConfigRevision = existing.EffectiveConfigRevision + 1,
            UpdatedAt = DateTime.UtcNow
        };
        await _catalog.SaveKnowledgeBaseAsync(updated, ct);
        _logger?.LogInformation("[KnowledgeBaseService] 知识库启停翻转: {Id} -> {Enabled}", id, enabled);
        return true;
    }

    public async Task<ConnectorDefinition> UpdateConnectorAsync(
        string knowledgeBaseId,
        string connectorId,
        UpdateConnectorRequest request,
        CancellationToken ct = default)
    {
        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct);
        var existing = connectors.FirstOrDefault(c => c.Id == connectorId)
            ?? throw new KeyNotFoundException($"连接器不存在: {connectorId}");
        if (existing.IsManaged)
        {
            throw new KnowledgeBaseForbiddenOperationException("托管书架内部数据源已锁定，禁止修改连接器配置。");
        }

        var targetPath = string.IsNullOrWhiteSpace(request.TargetPath) ? existing.TargetPath : request.TargetPath.Trim();
        var pattern = request.FilePattern != null ? request.FilePattern.Trim() : existing.FilePattern;
        var enabled = request.Enabled ?? existing.Enabled;

        var updated = existing with
        {
            TargetPath = targetPath,
            FilePattern = pattern,
            Enabled = enabled,
            ConfigRevision = existing.ConfigRevision + 1,
            UpdatedAt = DateTime.UtcNow
        };

        await _catalog.SaveConnectorAsync(updated, ct);
        _logger?.LogInformation("[KnowledgeBaseService] 连接器已更新: {Id} (KB: {KbId})", connectorId, knowledgeBaseId);
        return updated;
    }

    public Task<ConnectorDefinition?> GetConnectorAsync(string connectorId, CancellationToken ct = default)
    {
        return _catalog.GetConnectorAsync(connectorId, ct);
    }

    public Task<EmbeddingSpec?> GetEmbeddingSpecAsync(string id, CancellationToken ct = default)
    {
        return _catalog.GetEmbeddingSpecAsync(id, ct);
    }

    public Task SaveEmbeddingSpecAsync(EmbeddingSpec spec, CancellationToken ct = default)
    {
        return _catalog.SaveEmbeddingSpecAsync(spec, ct);
    }

    public Task<bool> DeleteEmbeddingSpecAsync(string specId, CancellationToken ct = default)
    {
        return _catalog.DeleteEmbeddingSpecAsync(specId, ct);
    }

    // ==================== 文档增删改查实现 ====================
    public async Task<(IReadOnlyList<KnowledgeBaseDocumentRecord> Documents, int TotalCount)> GetDocumentsAsync(
        string knowledgeBaseId,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        string? connectorId = null,
        CancellationToken ct = default,
        string? name = null,
        DocumentNameMatch nameMatch = DocumentNameMatch.Contains,
        IReadOnlyList<string>? allowedSources = null,
        ReferenceRAG.Core.Features.DocumentExtraction.Metadata.DocumentMetadataFilter? metadataFilter = null)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadOnly, ct);
        var authorizeDocument = await ResolveDocumentAuthorizationAsync(knowledgeBaseId, allowedSources, ct);
        return await lease.Store.GetDocumentsAsync(page, pageSize, search, connectorId, ct, name, nameMatch, authorizeDocument, metadataFilter);
    }

    private async Task<Func<string, string, string?, bool>?> ResolveDocumentAuthorizationAsync(
        string knowledgeBaseId, IReadOnlyList<string>? allowedSources, CancellationToken ct)
    {
        if (allowedSources == null) return null;
        if (allowedSources.Count == 0 || _configManager == null) return (_, _, _) => false;
        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct);
        return new KnowledgeBaseFileAuthorization(_configManager, allowedSources, connectors).Allows;
    }

    public async Task<KnowledgeBaseDocumentRecord?> GetDocumentByIdAsync(
        string knowledgeBaseId,
        string documentId,
        CancellationToken ct = default)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadOnly, ct);
        return await lease.Store.GetDocumentByIdAsync(documentId, ct);
    }

    public async Task<bool> DeleteDocumentByIdAsync(
        string knowledgeBaseId,
        string documentId,
        CancellationToken ct = default)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        return await lease.Store.DeleteDocumentByIdAsync(documentId, ct);
    }

    public async Task<KnowledgeBaseDocumentRecord> CreateDocumentAsync(
        string knowledgeBaseId,
        string? connectorId,
        string? title,
        string content,
        string? sourceKey = null,
        CancellationToken ct = default)
    {
        var targetConnectorId = !string.IsNullOrWhiteSpace(connectorId) ? connectorId : "manual";
        var finalSourceKey = !string.IsNullOrWhiteSpace(sourceKey) ? sourceKey : (string.IsNullOrWhiteSpace(title) ? $"doc_{Guid.NewGuid():N}"[..12] + ".md" : title);

        ChunkingSpec? spec = null;
        using (var specSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.resolve-spec", ReferenceRAG.Core.Tracing.SpanCategory.SubPhase, "解析切片规范"))
        {
            var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct);
            if (kb != null && !string.IsNullOrWhiteSpace(kb.ChunkingSpecId))
            {
                spec = await _catalog.GetChunkingSpecAsync(kb.ChunkingSpecId, ct);
            }
            spec ??= await _catalog.GetChunkingSpecAsync("spec_chunk_default", ct);
            specSpan.SetDetail(spec?.Id ?? "default");
        }

        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        KnowledgeBaseDocumentRecord doc;
        using (var writeSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.db-write", ReferenceRAG.Core.Tracing.SpanCategory.Io, "文档切片与入库"))
        {
            writeSpan.SetInput(content.Length);
            doc = await lease.Store.CreateDocumentAsync(targetConnectorId, finalSourceKey, title, content, spec, ct);
            writeSpan.SetOutput(1);
        }

        // 小文档（<=32KB）同步直写词法 FTS，消除刚入库首查 Stale 降级；大文档交由后台 LexicalIndexBackfillWorker 异步分批
        if (content.Length <= 32768)
        {
            using var lexSpan = ReferenceRAG.Core.Tracing.TimingScope.Begin("ingest.lexical-sync", ReferenceRAG.Core.Tracing.SpanCategory.Io, "小文档同步词法索引");
            try
            {
                await lease.Store.EnsureLexicalIndexAsync(ct);
                lexSpan.SetDetail("sync_ready");
            }
            catch (Exception ex)
            {
                lexSpan.Fail(ex);
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 小文档同步词法索引失败，将由后台 Worker 补齐: kb={KbId}, doc={DocId}", knowledgeBaseId, doc.Id);
            }
        }

        return doc;
    }

    public async Task<RechunkDocumentResult> RechunkDocumentAsync(
        string knowledgeBaseId,
        string documentId,
        bool enableOcr = false,
        int? startPage = null,
        int? maxPages = null,
        CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct)
            ?? throw new KeyNotFoundException($"知识库未找到: {knowledgeBaseId}");

        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        var doc = await lease.Store.GetDocumentByIdAsync(documentId, ct)
            ?? throw new KeyNotFoundException($"文档未找到: {documentId}");

        var specId = kb.EmbeddingSpecId ?? "default-spec";
        var chunkSpecId = kb.ChunkingSpecId ?? "spec_chunk_default";
        var chunkSpec = await _catalog.GetChunkingSpecAsync(chunkSpecId, ct)
            ?? await _catalog.GetChunkingSpecAsync("spec_chunk_default", ct)
            ?? new ChunkingSpec("spec_chunk_default");

        var isPureLexical = string.Equals(specId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase);
        var enableEmbedding = _configManager?.Load().Indexing.EmbeddingEnabled ?? true;

        var router = _extractorRouter ?? DocumentExtractorRouter.CreateDefault(
            _loggerFactory?.CreateLogger<DocumentExtractorRouter>(),
            _loggerFactory?.CreateLogger<PdfPigDocumentExtractor>(),
            _loggerFactory?.CreateLogger<GracefulDegradeScannedStrategy>());

        // 1. 获取文档内容
        string? textContent = null;
        var title = doc.Title;
        string? filePath = null;

        if (doc.Locator?.StartsWith("manual://", StringComparison.OrdinalIgnoreCase) == true)
        {
            var (existingChunks, _) = await lease.Store.GetChunksAsync(documentId: doc.Id, pageSize: 10000, ct: ct);
            if (existingChunks.Count > 0)
            {
                textContent = string.Join("\n\n", existingChunks.OrderBy(c => c.Ordinal).Select(c => c.Text));
            }
            else
            {
                textContent = string.Empty;
            }
        }
        else
        {
            // 物理文件路径寻址
            filePath = doc.Locator;
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct);
                var connDef = connectors.FirstOrDefault(c => c.Id == doc.ConnectorId);
                if (connDef != null && !string.IsNullOrEmpty(connDef.TargetPath))
                {
                    var candidate = Path.Combine(connDef.TargetPath, doc.SourceKey.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(candidate)) filePath = candidate;
                }

                // 2. 遍历该知识库下所有连接器候选根目录
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    foreach (var conn in connectors)
                    {
                        if (string.IsNullOrEmpty(conn.TargetPath)) continue;
                        var candidate = Path.Combine(conn.TargetPath, doc.SourceKey.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(candidate))
                        {
                            filePath = candidate;
                            break;
                        }
                    }
                }

                // 3. 容错探测：若连接器物理根目录曾发生层级调整（例如上移包含子文件夹 Note/ 等）
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    var targetConns = connDef != null ? new[] { connDef } : connectors.ToArray();
                    foreach (var conn in targetConns)
                    {
                        if (string.IsNullOrEmpty(conn.TargetPath) || !Directory.Exists(conn.TargetPath)) continue;
                        try
                        {
                            var subDirs = Directory.GetDirectories(conn.TargetPath);
                            foreach (var sub in subDirs)
                            {
                                var candidate = Path.Combine(sub, doc.SourceKey.Replace('/', Path.DirectorySeparatorChar));
                                if (File.Exists(candidate))
                                {
                                    filePath = candidate;
                                    break;
                                }
                            }
                            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath)) break;
                        }
                        catch
                        {
                            // 忽略文件系统遍历异常
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException($"无法重新切片：文档物理源文件不存在 [{doc.Locator ?? doc.SourceKey}]", filePath);
            }

            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            DocumentExtractResult? extractResult;
            if (enableOcr || startPage.HasValue || maxPages.HasValue)
            {
                var extractionOptions = enableOcr
                    ? DocumentExtractionOptions.WithOcr(startPage: startPage, maxPages: maxPages)
                    : new DocumentExtractionOptions(StartPage: startPage, MaxPages: maxPages);
                extractResult = await router.ExtractAsync(stream, doc.SourceKey, extractionOptions, ct);
            }
            else
            {
                extractResult = await router.ExtractAsync(stream, doc.SourceKey, ct);
            }

            extractResult ??= new DocumentExtractResult(
                Status: DocumentParseStatus.ExtractionFailed,
                ExtractedText: string.Empty,
                PageCount: 0,
                ExtractedCharCount: 0,
                IsScannedPdf: false,
                DiagnosticMessage: "文档抽取解析器返回空结果");

            if (extractResult.Status != DocumentParseStatus.Success)
            {
                _logger?.LogInformation("[KnowledgeBaseService] 文档重新切片被解析门禁标记为 [{Status}]: {Key}, 诊断: {Diag}",
                    extractResult.Status, doc.SourceKey, extractResult.DiagnosticMessage);

                // 核心故障隔离门禁 (G-PDF-FAILSAFE-01)：
                // 仅当确定物理文件无文本层（如纯图片扫描件、空文档、不支持二进制）时，才允许原子化清洗历史切片；
                // 若为 ExtractionFailed（如解析器内部异常、I/O超时），必须严格保留旧切片，拒绝误删历史有效内容！
                if (extractResult.Status == DocumentParseStatus.ExtractionFailed)
                {
                    return new RechunkDocumentResult(
                        DocumentId: doc.Id,
                        SourceKey: doc.SourceKey,
                        ChunkCount: doc.ChunkCount,
                        DocumentVersion: doc.DocumentVersion,
                        Status: extractResult.Status.ToString(),
                        Message: $"重新切片解析失败，已安全保留旧版本与切片: {extractResult.DiagnosticMessage}"
                    );
                }

                // 确定是扫描件/空文档/不支持二进制，原子化提交空批次清除历史乱码切片，并持久化状态与诊断信息
                if (!enableEmbedding || isPureLexical)
                    await lease.Store.EnsureLexicalIndexAsync(ct);

                var emptyBatch = new IndexBatch(
                    KnowledgeBaseId: knowledgeBaseId,
                    ExpectedIndexEpoch: lease.IndexEpochSnapshot,
                    ExpectedDocumentVersion: 0,
                    ConnectorId: doc.ConnectorId,
                    SourceKey: doc.SourceKey,
                    Locator: filePath ?? doc.Locator,
                    SourceRevision: doc.SourceRevision,
                    ContentHash: KnowledgeBaseSyncWorker.ComputeSha256(filePath ?? doc.SourceKey),
                    Chunks: Array.Empty<ChunkData>(),
                    Vectors: null,
                    ProducerCohort: specId,
                    ParseStatus: extractResult.Status.ToString(),
                    DiagnosticMessage: extractResult.DiagnosticMessage,
                    Title: extractResult.Title
                );

                var emptyCommitResult = await lease.Store.CommitDocumentAsync(emptyBatch, ct);
                if (!emptyCommitResult.Success)
                {
                    throw new InvalidOperationException($"清洗历史切片提交失败: {emptyCommitResult.ErrorMessage}");
                }

                await lease.Store.GraphStore.DeleteNodeAsync(doc.SourceKey, ct);

                return new RechunkDocumentResult(
                    DocumentId: doc.Id,
                    SourceKey: doc.SourceKey,
                    ChunkCount: 0,
                    DocumentVersion: emptyCommitResult.PublishedDocumentVersion > 0 ? emptyCommitResult.PublishedDocumentVersion : doc.DocumentVersion + 1,
                    Status: extractResult.Status.ToString(),
                    Message: $"文档被标记为 [{extractResult.Status}]，已彻底清理历史残留乱码切片: {extractResult.DiagnosticMessage}"
                );
            }

            textContent = extractResult.ExtractedText;
            title = extractResult.Title;
        }

        // 2. 切分并过滤噪声
        var rawChunks = KnowledgeBaseSyncWorker.ChunkTextWithSpec(textContent, chunkSpec, _markdownChunker);
        var sanitizedChunks = new List<ChunkData>(rawChunks.Count);
        foreach (var c in rawChunks)
        {
            if (!NoiseChunkDetector.IsCorruptedOrPdfSyntaxNoise(c.Text))
            {
                sanitizedChunks.Add(c);
            }
            else
            {
                _logger?.LogWarning("[KnowledgeBaseService] 重新切片过滤了噪音切片: {Key}#chunk{Ord}", doc.SourceKey, c.Ordinal);
            }
        }

        // 3. 计算向量（若启用且非纯词法，并显式透出成功/降级状态而非静默吞异常）
        List<float[]>? vectors = null;
        string embeddingStatus = isPureLexical || !enableEmbedding ? "NotRequired" : "Pending";
        string? embeddingWarning = null;
        // 零成本入库侧结构上下文增强（书名/卷/章/标题路径写入 EmbeddingText，原文 Text 保持不变）
        if (sanitizedChunks.Count > 0)
        {
            sanitizedChunks = DocumentContextEnrichmentPipeline.EnrichChunks(
                sanitizedChunks,
                new DocumentStructureInput(doc.SourceKey, doc.Title, textContent));
        }

        int embeddedCount = 0;
        if (enableEmbedding && !isPureLexical && (_adapterResolver != null || _modelRouter != null) && sanitizedChunks.Count > 0)
        {
            IEmbeddingBackendAdapter? resolvedAdapter = null;
            IModelLease<IEmbeddingBackendAdapter>? modelLease = null;
            string? docPrefix = null;
            try
            {
                if (_adapterResolver != null)
                {
                    var spec = await _catalog.GetEmbeddingSpecAsync(specId, ct);
                    if (spec == null)
                    {
                        var allSpecs = await ListEmbeddingSpecsAsync(ct);
                        spec = allSpecs.FirstOrDefault(s => string.Equals(s.Id, specId, StringComparison.OrdinalIgnoreCase));
                    }
                    if (spec != null)
                    {
                        docPrefix = spec.DocumentPrefix;
                        resolvedAdapter = await _adapterResolver.CreateForSpecAsync(spec, ct);
                    }
                }

                if (resolvedAdapter == null && _modelRouter != null)
                {
                    modelLease = await _modelRouter.AcquireLeaseAsync<IEmbeddingBackendAdapter>(
                        new ModelSelection(specId, "embedding"),
                        new WorkloadContext($"rechunk_{doc.Id}", Priority: 1),
                        ct);
                }

                var client = resolvedAdapter ?? modelLease?.Client
                    ?? throw new InvalidOperationException($"无法解析向量模型规格 '{specId}' 的可用适配器。");

                var texts = sanitizedChunks.Select(c => c.EmbeddingText ?? c.Text).ToList();
                var rawVectors = await client.EncodeBatchAsync(texts, docPrefix, ct);
                vectors = rawVectors.ToList();
                embeddedCount = vectors.Count;
                embeddingStatus = embeddedCount == sanitizedChunks.Count ? "Ready" : "Degraded";
                if (embeddingStatus == "Degraded")
                {
                    embeddingWarning = $"仅完成 {embeddedCount}/{sanitizedChunks.Count} 个切片向量化。";
                }
            }
            catch (Exception ex)
            {
                embeddingStatus = "Degraded";
                embeddingWarning = $"向量提取异常，已降级保留词法切片: {ex.Message}";
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 重新切片向量提取异常，降级为词法索引: {Msg}", ex.Message);
            }
            finally
            {
                if (resolvedAdapter != null) await resolvedAdapter.DisposeAsync();
                if (modelLease != null) await modelLease.DisposeAsync();
            }
        }
        else if (!isPureLexical && enableEmbedding && _adapterResolver == null && _modelRouter == null && sanitizedChunks.Count > 0)
        {
            embeddingStatus = "Pending";
            embeddingWarning = "未配置可用模型路由器或适配器解析器，切片已保存但尚未向量化。";
        }

        // 4. 原子提交更新
        if (!enableEmbedding || isPureLexical)
            await lease.Store.EnsureLexicalIndexAsync(ct);

        string parseStatus = "Success";
        string? diagMsg = null;
        if (sanitizedChunks.Count == 0 && rawChunks.Count > 0)
        {
            parseStatus = "QualityRejected";
            diagMsg = "切片包含过多底层语法噪音或乱码字符，未通过质量准入门禁 (G-CHUNK-CORRUPT-04)";
        }

        var batch = new IndexBatch(
            KnowledgeBaseId: knowledgeBaseId,
            ExpectedIndexEpoch: lease.IndexEpochSnapshot,
            ExpectedDocumentVersion: 0,
            ConnectorId: doc.ConnectorId,
            SourceKey: doc.SourceKey,
            Locator: filePath ?? doc.Locator,
            SourceRevision: doc.SourceRevision,
            ContentHash: KnowledgeBaseSyncWorker.ComputeSha256(textContent),
            Chunks: sanitizedChunks,
            Vectors: vectors,
            ProducerCohort: specId,
            ParseStatus: parseStatus,
            DiagnosticMessage: diagMsg,
            Title: title
        );

        var commitResult = await lease.Store.CommitDocumentAsync(batch, ct);
        if (!commitResult.Success)
        {
            throw new InvalidOperationException($"重新切片提交失败: {commitResult.ErrorMessage}");
        }

        // 5. 更新图谱节点
        try
        {
            var graphLinks = new WikiLinkExtractor().Extract(textContent);
            var fileNode = new GraphNode
            {
                Id = doc.SourceKey,
                Title = Path.GetFileNameWithoutExtension(doc.SourceKey),
                Type = "document",
                ChunkIds = sanitizedChunks.Select(c => c.ChunkId).ToList()
            };
            var extraNodes = new List<GraphNode>();
            var edges = new List<GraphEdge>();
            foreach (var (target, heading, type, line) in graphLinks)
            {
                var targetId = target;
                if (!string.IsNullOrEmpty(heading))
                {
                    targetId = $"{target}#{heading}";
                    extraNodes.Add(new GraphNode { Id = targetId, Title = heading, Type = "heading" });
                }
                else if (type == "tag")
                {
                    targetId = $"#{target}";
                    extraNodes.Add(new GraphNode { Id = targetId, Title = target, Type = "tag" });
                }
                edges.Add(new GraphEdge
                {
                    FromId = doc.SourceKey,
                    ToId = targetId,
                    Type = type,
                    LineNumber = line
                });
            }
            await lease.Store.GraphStore.UpsertFileGraphAsync(doc.SourceKey, fileNode, extraNodes, edges, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "更新图谱节点失败（忽略）: {Msg}", ex.Message);
        }

        _logger?.LogInformation("[KnowledgeBaseService] 单文档重新切片成功: {DocId} ({Key}), 生成 {Count} 个切片",
            doc.Id, doc.SourceKey, sanitizedChunks.Count);

        return new RechunkDocumentResult(
            DocumentId: doc.Id,
            SourceKey: doc.SourceKey,
            ChunkCount: sanitizedChunks.Count,
            DocumentVersion: commitResult.PublishedDocumentVersion > 0 ? commitResult.PublishedDocumentVersion : doc.DocumentVersion + 1,
            Status: parseStatus,
            Message: sanitizedChunks.Count > 0
                ? $"文档重新切片完成，成功生成 {sanitizedChunks.Count} 个切片"
                : (diagMsg ?? "文档未生成有效切片"),
            EmbeddingStatus: embeddingStatus,
            EmbeddingWarning: embeddingWarning,
            EmbeddedCount: embeddedCount
        );
    }

    // ==================== 切片增删改查实现 (HITL) ====================
    public async Task<(IReadOnlyList<KnowledgeBaseChunkRecord> Chunks, int TotalCount)> GetChunksAsync(
        string knowledgeBaseId,
        string? documentId = null,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        bool? enabledOnly = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? allowedSources = null)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadOnly, ct);
        var authorizeDocument = await ResolveDocumentAuthorizationAsync(knowledgeBaseId, allowedSources, ct);
        return await lease.Store.GetChunksAsync(documentId, page, pageSize, search, enabledOnly, ct, authorizeDocument);
    }

    public async Task<KnowledgeBaseChunkRecord?> GetChunkByIdAsync(
        string knowledgeBaseId,
        string chunkId,
        CancellationToken ct = default)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadOnly, ct);
        return await lease.Store.GetChunkByIdAsync(chunkId, ct);
    }

    public async Task<KnowledgeBaseChunkRecord> CreateChunkAsync(
        string knowledgeBaseId,
        CreateChunkRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new ArgumentException("切片文本不能为空", nameof(request.Text));

        float[]? vector = null;
        if (_embeddingService != null)
        {
            try
            {
                vector = await _embeddingService.EncodeAsync(request.Text.Trim(), EmbeddingMode.Document, ct);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 生成切片嵌入向量失败，切片将以无向量状态保存");
            }
        }

        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        return await lease.Store.CreateChunkAsync(request.DocumentId, request.Text.Trim(), request.EmbeddingText, vector, ct);
    }

    public async Task<KnowledgeBaseChunkRecord?> UpdateChunkAsync(
        string knowledgeBaseId,
        string chunkId,
        UpdateChunkRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new ArgumentException("切片文本不能为空", nameof(request.Text));

        float[]? vector = null;
        if (_embeddingService != null && request.RecomputeEmbeddingImmediately)
        {
            try
            {
                vector = await _embeddingService.EncodeAsync(request.Text.Trim(), EmbeddingMode.Document, ct);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[KnowledgeBaseService] 生成切片嵌入向量失败，仅更新文本与词法索引");
            }
        }

        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        return await lease.Store.UpdateChunkAtomicAsync(chunkId, request.Text.Trim(), request.EmbeddingText, vector, ct);
    }

    public async Task<bool> ToggleChunkAsync(
        string knowledgeBaseId,
        string chunkId,
        bool enabled,
        CancellationToken ct = default)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        return await lease.Store.ToggleChunkAsync(chunkId, enabled, ct);
    }

    public async Task<bool> DeleteChunkAsync(
        string knowledgeBaseId,
        string chunkId,
        CancellationToken ct = default)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        return await lease.Store.DeleteChunkByIdAsync(chunkId, ct);
    }

    // ==================== ChunkingSpec 规格管理 ====================
    public Task<IReadOnlyList<ChunkingSpec>> ListChunkingSpecsAsync(CancellationToken ct = default)
    {
        return _catalog.ListChunkingSpecsAsync(ct);
    }

    public async Task<IReadOnlyList<ChunkingSpecView>> ListChunkingSpecViewsAsync(bool includeLegacy = false, CancellationToken ct = default)
    {
        var specs = await _catalog.ListChunkingSpecsAsync(ct);
        var refCounts = await _catalog.GetChunkingSpecReferenceCountsAsync(ct);
        var kbs = await _catalog.ListKnowledgeBasesAsync(ct);
        var kbIdSet = kbs.Select(k => k.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var views = new List<ChunkingSpecView>(specs.Count);
        foreach (var spec in specs)
        {
            var isLegacy = !spec.IsBuiltin
                && spec.Id.StartsWith("spec_chunk_", StringComparison.OrdinalIgnoreCase)
                && kbIdSet.Contains(spec.Id["spec_chunk_".Length..]);

            if (!includeLegacy && isLegacy) continue;

            var displayName = !string.IsNullOrWhiteSpace(spec.DisplayName)
                ? spec.DisplayName
                : (isLegacy ? $"历史快照 ({spec.StrategyType})" : $"{spec.StrategyType} ({spec.Mode})");
            var description = !string.IsNullOrWhiteSpace(spec.Description)
                ? spec.Description
                : $"Max {spec.MaxTokens} / Min {spec.MinTokens} / 重叠 {spec.OverlapTokens} tokens";

            views.Add(new ChunkingSpecView(
                Id: spec.Id,
                DisplayName: displayName,
                Description: description,
                Mode: spec.Mode,
                StrategyType: spec.StrategyType,
                AdaptiveLevel: spec.AdaptiveLevel,
                MaxTokens: spec.MaxTokens,
                MinTokens: spec.MinTokens,
                OverlapTokens: spec.OverlapTokens,
                TargetWindowUtilizationPercent: spec.TargetWindowUtilizationPercent,
                PreserveCodeBlocks: spec.PreserveCodeBlocks,
                PreserveTables: spec.PreserveTables,
                PreserveHeadings: spec.PreserveHeadings,
                IsBuiltin: spec.IsBuiltin,
                IsLegacySnapshot: isLegacy,
                ReferencedKbCount: refCounts.TryGetValue(spec.Id, out var count) ? count : 0));
        }

        return views;
    }

    public Task<ChunkingSpec?> GetChunkingSpecAsync(string id, CancellationToken ct = default)
    {
        return _catalog.GetChunkingSpecAsync(id, ct);
    }

    public async Task SaveChunkingSpecAsync(ChunkingSpec spec, CancellationToken ct = default)
    {
        if (spec.MaxTokens <= 0)
            throw new ArgumentException("分段最大Token数必须大于0", nameof(spec.MaxTokens));
        if (spec.MinTokens < 0 || spec.MinTokens >= spec.MaxTokens)
            throw new ArgumentException("分段最小Token数不能小于0且必须小于最大Token数", nameof(spec.MinTokens));
        if (spec.OverlapTokens < 0 || spec.OverlapTokens >= spec.MaxTokens)
            throw new ArgumentException("分段重叠Token数不能小于0且必须小于最大Token数", nameof(spec.OverlapTokens));

        var existing = await _catalog.GetChunkingSpecAsync(spec.Id, ct);
        var normalized = existing != null
            ? spec with { IsBuiltin = existing.IsBuiltin }
            : spec with { IsBuiltin = false };

        await _catalog.SaveChunkingSpecAsync(normalized, ct);

        if (existing != null && HasChunkingParameterChange(existing, normalized))
        {
            var kbs = await _catalog.ListKnowledgeBasesAsync(ct);
            foreach (var kb in kbs.Where(k => string.Equals(k.ChunkingSpecId, normalized.Id, StringComparison.OrdinalIgnoreCase)))
            {
                await _catalog.SaveKnowledgeBaseAsync(kb with
                {
                    DesiredConfigRevision = kb.DesiredConfigRevision + 1,
                    UpdatedAt = DateTime.UtcNow
                }, ct);
            }
        }
    }

    private static bool HasChunkingParameterChange(ChunkingSpec a, ChunkingSpec b) =>
        !string.Equals(a.Mode, b.Mode, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(a.StrategyType, b.StrategyType, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(a.AdaptiveLevel, b.AdaptiveLevel, StringComparison.OrdinalIgnoreCase)
        || a.MaxTokens != b.MaxTokens
        || a.MinTokens != b.MinTokens
        || a.OverlapTokens != b.OverlapTokens
        || a.TargetWindowUtilizationPercent != b.TargetWindowUtilizationPercent
        || a.PreserveCodeBlocks != b.PreserveCodeBlocks
        || a.PreserveTables != b.PreserveTables
        || a.PreserveHeadings != b.PreserveHeadings;

    public async Task<bool> DeleteChunkingSpecAsync(string specId, CancellationToken ct = default)
    {
        var spec = await _catalog.GetChunkingSpecAsync(specId, ct);
        if (spec == null) return false;
        if (spec.IsBuiltin)
            throw new KnowledgeBaseJobConflictException($"内置分段预设 [{spec.DisplayName}] 不允许删除。");

        var refCounts = await _catalog.GetChunkingSpecReferenceCountsAsync(ct);
        if (refCounts.TryGetValue(specId, out var count) && count > 0)
            throw new KnowledgeBaseJobConflictException($"分段规格 [{specId}] 正在被 {count} 个知识库引用，请先切换目标规格后再删除。");

        var defaults = await _catalog.GetChunkingDefaultsAsync(ct);
        if (string.Equals(defaults.DefaultDenseSpecId, specId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(defaults.DefaultLexicalSpecId, specId, StringComparison.OrdinalIgnoreCase))
        {
            throw new KnowledgeBaseJobConflictException($"分段规格 [{specId}] 当前被设为全局默认规格，请先在设置页更换默认指派后再删除。");
        }

        return await _catalog.DeleteChunkingSpecAsync(specId, ct);
    }

    public Task<ChunkingSpecDefaults> GetChunkingDefaultsAsync(CancellationToken ct = default)
    {
        return _catalog.GetChunkingDefaultsAsync(ct);
    }

    public async Task<ChunkingSpecDefaults> SaveChunkingDefaultsAsync(ChunkingSpecDefaults defaults, CancellationToken ct = default)
    {
        var denseSpec = await _catalog.GetChunkingSpecAsync(defaults.DefaultDenseSpecId, ct)
            ?? throw new KeyNotFoundException($"默认向量分段规格不存在: {defaults.DefaultDenseSpecId}");
        var lexicalSpec = await _catalog.GetChunkingSpecAsync(defaults.DefaultLexicalSpecId, ct)
            ?? throw new KeyNotFoundException($"默认纯词法分段规格不存在: {defaults.DefaultLexicalSpecId}");

        var normalized = new ChunkingSpecDefaults(denseSpec.Id, lexicalSpec.Id);
        await _catalog.SaveChunkingDefaultsAsync(normalized, ct);
        return normalized;
    }

    // ==================== 配置漂移与升级诊断 ====================
    public async Task<ConfigDriftResult> CheckConfigDriftAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct);
        if (kb == null)
            throw new KeyNotFoundException($"知识库不存在: {knowledgeBaseId}");

        var currentSpec = await _catalog.GetEmbeddingSpecAsync(kb.EmbeddingSpecId, ct);
        var currentChunkSpec = await _catalog.GetChunkingSpecAsync(kb.ChunkingSpecId, ct);

        var globalConfig = _configManager?.Load();
        var globalModel = globalConfig?.Embedding?.ModelName ?? "default-model";
        var globalChunkMode = globalConfig?.Chunking?.AdaptiveStrategyType ?? "Balanced";

        var currentModel = currentSpec?.ModelName ?? "unknown";
        var currentChunk = currentChunkSpec?.StrategyType ?? "Balanced";

        // 纯词法知识库判定：免模型是主动设定，状态为 Aligned，提示可随时绑定模型
        if (string.Equals(kb.EmbeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase))
        {
            return new ConfigDriftResult(
                KnowledgeBaseId: knowledgeBaseId,
                Status: DriftStatus.Aligned,
                CurrentEmbeddingModel: "Pure Lexical (FTS5 BM25)",
                GlobalDefaultEmbeddingModel: globalModel,
                CurrentChunkingStrategy: currentChunk,
                GlobalChunkingStrategy: globalChunkMode,
                CanUpgrade: true,
                UpgradeRecommendation: "当前知识库为纯词法模式（零显存消耗）。可随时绑定目标向量模型平滑升级为混合检索。"
            );
        }

        // 模型身份比较必须走规范化键：Spec.ModelName 与全局配置可能分别来自
        // DisplayName（"BGE M3"）与规范 ID（"bge-m3"）两种称谓体系，
        // 直接字符串比较会把同一模型误判为偏离。历史数据已含展示名，故不能仅靠上游修正。
        bool modelMatches = ModelIdentity.IsSameModel(currentModel, globalModel);
        bool chunkMatches = string.Equals(currentChunk, globalChunkMode, StringComparison.OrdinalIgnoreCase);

        DriftStatus status;
        string? recommendation;
        bool canUpgrade = false;

        if (modelMatches && chunkMatches)
        {
            status = DriftStatus.Aligned;
            recommendation = "知识库规格与全局配置完全对齐，无需更新。";
        }
        else if (!modelMatches)
        {
            status = DriftStatus.Drifted;
            canUpgrade = true;
            recommendation = $"全局默认模型已演进至 [{globalModel}]，当前知识库仍固化在历史版本 [{currentModel}]。建议执行蓝绿影子重构索引进行升级。";
        }
        else
        {
            status = DriftStatus.Customized;
            recommendation = $"知识库使用了独立自定义的分块策略 [{currentChunk}]。";
        }

        return new ConfigDriftResult(
            KnowledgeBaseId: knowledgeBaseId,
            Status: status,
            CurrentEmbeddingModel: currentModel,
            GlobalDefaultEmbeddingModel: globalModel,
            CurrentChunkingStrategy: currentChunk,
            GlobalChunkingStrategy: globalChunkMode,
            CanUpgrade: canUpgrade,
            UpgradeRecommendation: recommendation
        );
    }

    // ==================== 蓝绿影子重构索引（作业化） ====================
    public async Task<JobDefinition> TriggerModelReindexJobAsync(
        string knowledgeBaseId,
        string? targetSpecId = null,
        CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct);
        if (kb == null)
            throw new KeyNotFoundException($"知识库不存在: {knowledgeBaseId}");

        if (string.IsNullOrWhiteSpace(targetSpecId))
            throw new InvalidOperationException("必须显式指定目标向量模型规格 (targetEmbeddingSpecId)，禁止静默回退全局模型。");

        var targetSpec = await _catalog.GetEmbeddingSpecAsync(targetSpecId, ct);
        if (targetSpec == null)
        {
            var allSpecs = await ListEmbeddingSpecsAsync(ct);
            targetSpec = allSpecs.FirstOrDefault(s => string.Equals(s.Id, targetSpecId, StringComparison.OrdinalIgnoreCase));
        }
        if (targetSpec == null)
            throw new InvalidOperationException($"目标向量模型规格未找到: {targetSpecId}");
        if (string.Equals(targetSpec.Id, "spec_lexical_only", StringComparison.OrdinalIgnoreCase) || targetSpec.Dimension == 0)
            throw new InvalidOperationException("目标规格为纯词法（无向量），请使用解绑模型接口而非重构索引。");

        // 校验目标模型上下文长度是否兼容当前知识库的分段 Token 上限（反向相容性防御门禁）
        var currentChunkSpec = await _catalog.GetChunkingSpecAsync(kb.ChunkingSpecId, ct)
            ?? await _catalog.GetChunkingSpecAsync("spec_chunk_default", ct);
        if (currentChunkSpec != null)
        {
            int targetLimit = targetSpec.MaxTokens > 0 ? targetSpec.MaxTokens : 512;
            var targetName = (targetSpec.ModelName ?? "").ToLowerInvariant();
            if (targetName.Contains("bge-m3") || targetName.Contains("jina") || targetName.Contains("text-embedding-3"))
            {
                targetLimit = Math.Max(targetLimit, 8192);
            }
            else if (targetName.Contains("small") || targetName.Contains("minilm") || targetName.Contains("text2vec"))
            {
                targetLimit = Math.Min(targetLimit, 512);
            }

            if (currentChunkSpec.MaxTokens > targetLimit)
            {
                throw new InvalidOperationException(
                    $"目标模型 '{targetSpec.ModelName}' 最大上下文上限 ({targetLimit} tokens) 小于当前知识库分段规格 ({currentChunkSpec.MaxTokens} tokens)。切换后将引发严重截断或向量生成失败，请先调整知识库分段规格并重新分段。");
            }
        }

        // 单飞占位：同知识库已有进行中 reindex → 409 冲突
        var jobId = Guid.NewGuid().ToString("N")[..16];
        var cts = new CancellationTokenSource(); // 独立于 HTTP 请求生命周期
        if (!_coordinator.TryBeginReindex(knowledgeBaseId, jobId, cts))
        {
            cts.Dispose();
            var activeId = _coordinator.GetActiveReindexJobId(knowledgeBaseId);
            throw new KnowledgeBaseJobConflictException($"知识库已有进行中的重构索引作业 ({activeId})，请等待完成或先取消。");
        }

        var job = new JobDefinition(
            Id: jobId,
            Operation: JobOperation.Reindex,
            KnowledgeBaseId: knowledgeBaseId,
            ExpectedIndexEpoch: 1,
            Status: JobStatus.Queued,
            Phase: OperationPhase.Planning,
            TotalUnits: 0,
            ProcessedUnits: 0,
            IdempotencyKey: $"{knowledgeBaseId}:reindex:{targetSpec.Id}",
            ErrorMessage: null,
            CreatedAt: DateTime.UtcNow,
            FinishedAt: null
        );

        try
        {
            await _catalog.SaveJobAsync(job, ct);
            await _catalog.SaveEmbeddingSpecAsync(targetSpec, ct);
        }
        catch
        {
            _coordinator.EndReindex(knowledgeBaseId, jobId);
            cts.Dispose();
            throw;
        }

        await PublishReindexEventAsync("ReindexJobStarted", job, ct);
        _ = Task.Run(() => RunReindexWorkerAsync(job, targetSpec, cts));

        _logger?.LogInformation("[KnowledgeBaseService] 知识库 {KbId} 重构索引作业已入队: {JobId} → {SpecId}",
            knowledgeBaseId, jobId, targetSpec.Id);
        return job;
    }

    private async Task RunReindexWorkerAsync(JobDefinition job, EmbeddingSpec targetSpec, CancellationTokenSource cts)
    {
        var knowledgeBaseId = job.KnowledgeBaseId;
        var sm = new JobStateMachine(job, _catalog, _loggerFactory?.CreateLogger<JobStateMachine>(),
            changed: j => BroadcastReindexJobAsync(j, CancellationToken.None));
        try
        {
            await sm.TransitionToAsync(OperationPhase.Planning, JobStatus.Running, ct: cts.Token);

            if (_adapterResolver == null)
                throw new InvalidOperationException("嵌入适配器解析器未注册，无法按目标规格创建真实编码器。");

            await using var adapter = await _adapterResolver.CreateForSpecAsync(targetSpec, cts.Token);
            await sm.TransitionToAsync(OperationPhase.Embedding, ct: cts.Token);

            Func<IReadOnlyList<string>, Task<IReadOnlyList<float[]>>> vectorProvider = async texts =>
                await adapter.EncodeBatchAsync(texts, targetSpec.DocumentPrefix, cts.Token);

            var progress = new Progress<ShadowReindexProgress>(p => _ = ReportReindexProgressAsync(sm, p));

            await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, cts.Token);
            var result = await lease.Store.ExecuteShadowModelReindexAsync(
                vectorProvider,
                targetSpec.Id,
                targetSpec.Dimension,
                progress,
                cts.Token);

            await sm.TransitionToAsync(OperationPhase.Publishing, ct: cts.Token);
            var freshKb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, cts.Token)
                ?? throw new InvalidOperationException($"知识库不存在: {knowledgeBaseId}");
            var updatedKb = freshKb with
            {
                EmbeddingSpecId = targetSpec.Id,
                DesiredConfigRevision = freshKb.DesiredConfigRevision + 1,
                EffectiveConfigRevision = freshKb.EffectiveConfigRevision + 1,
                UpdatedAt = DateTime.UtcNow
            };
            await _catalog.SaveKnowledgeBaseAsync(updatedKb, cts.Token);

            await sm.UpdateProgressAsync(result.TotalChunks, result.TotalChunks, cts.Token);
            await sm.TransitionToAsync(OperationPhase.None, JobStatus.Succeeded, ct: CancellationToken.None);

            _logger?.LogInformation(
                "[KnowledgeBaseService] 知识库 {KbId} 蓝绿影子重构索引完成: 共 {Total} 切片（续跑 {Resumed}），新代次 {Gen}，规格 {Spec}",
                knowledgeBaseId, result.TotalChunks, result.ResumedChunks, result.NewVectorGeneration, targetSpec.Id);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await TryDropShadowAsync(knowledgeBaseId);
            await sm.TransitionToAsync(OperationPhase.None, JobStatus.Cancelled, "用户取消了重构索引作业", CancellationToken.None);
            _logger?.LogInformation("[KnowledgeBaseService] 知识库 {KbId} 重构索引作业 {JobId} 已取消", knowledgeBaseId, job.Id);
        }
        catch (Exception ex)
        {
            await TryDropShadowAsync(knowledgeBaseId);
            await sm.TransitionToAsync(OperationPhase.None, JobStatus.Failed, ex.Message, CancellationToken.None);
            _logger?.LogError(ex, "[KnowledgeBaseService] 知识库 {KbId} 重构索引作业 {JobId} 失败", knowledgeBaseId, job.Id);
        }
        finally
        {
            _coordinator.EndReindex(knowledgeBaseId, job.Id);
            cts.Dispose();
        }
    }

    private static async Task ReportReindexProgressAsync(JobStateMachine sm, ShadowReindexProgress p)
    {
        try
        {
            await sm.UpdateProgressAsync(p.ProcessedChunks, p.TotalChunks, CancellationToken.None);
        }
        catch
        {
            // 进度写入失败不影响重构主流程
        }
    }

    /// <summary>
    /// 广播 reindex 作业事件（Started/Progress/Completed）。失败仅记录，绝不影响作业主流程。
    /// status/phase 显式 ToString()，保证 SignalR 与 REST 一致输出字符串枚举。
    /// </summary>
    private async Task PublishReindexEventAsync(string eventName, JobDefinition job, CancellationToken ct)
    {
        if (_eventPublisher == null) return;
        try
        {
            var payload = new
            {
                jobId = job.Id,
                knowledgeBaseId = job.KnowledgeBaseId,
                operation = job.Operation,
                status = job.Status.ToString(),
                phase = job.Phase.ToString(),
                processedUnits = job.ProcessedUnits,
                totalUnits = job.TotalUnits,
                percent = job.TotalUnits > 0 ? Math.Round(100.0 * job.ProcessedUnits / job.TotalUnits, 1) : 0,
                errorMessage = job.ErrorMessage,
                createdAt = job.CreatedAt,
                finishedAt = job.FinishedAt
            };
            await _eventPublisher.PublishAsync(eventName, payload, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[KnowledgeBaseService] 广播 {Event} 失败（作业 {JobId}，不影响主流程）", eventName, job.Id);
        }
    }

    /// <summary>
    /// 状态机变更通知回调：终态 → Completed，其余 → Progress。
    /// </summary>
    private Task BroadcastReindexJobAsync(JobDefinition job, CancellationToken ct)
    {
        var isTerminal = job.Status is JobStatus.Succeeded or JobStatus.PartiallySucceeded or JobStatus.Failed or JobStatus.Cancelled;
        return PublishReindexEventAsync(isTerminal ? "ReindexJobCompleted" : "ReindexJobProgress", job, ct);
    }

    private async Task TryDropShadowAsync(string knowledgeBaseId)
    {
        try
        {
            await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, CancellationToken.None);
            await lease.Store.DropShadowVectorTableAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[KnowledgeBaseService] 清理知识库 {KbId} 影子表失败（下次触发将自动重建）", knowledgeBaseId);
        }
    }

    public async Task<KnowledgeBaseDefinition> RollbackModelReindexAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct)
            ?? throw new KeyNotFoundException($"知识库不存在: {knowledgeBaseId}");

        if (_coordinator.GetActiveReindexJobId(knowledgeBaseId) != null)
            throw new KnowledgeBaseJobConflictException("重构索引作业进行中，禁止回滚向量代次。");

        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadWrite, ct);
        var previousSpecId = await lease.Store.RollbackVectorGenerationAsync(ct);
        if (previousSpecId == null)
            throw new InvalidOperationException("没有可回滚的上一代向量索引（chunk_vectors_old 不存在）。");

        var updatedKb = kb with
        {
            EmbeddingSpecId = previousSpecId,
            DesiredConfigRevision = kb.DesiredConfigRevision + 1,
            EffectiveConfigRevision = kb.EffectiveConfigRevision + 1,
            UpdatedAt = DateTime.UtcNow
        };
        await _catalog.SaveKnowledgeBaseAsync(updatedKb, ct);

        _logger?.LogInformation("[KnowledgeBaseService] 知识库 {KbId} 向量代次已回滚至规格 {Spec}", knowledgeBaseId, previousSpecId);
        return updatedKb;
    }

    public async Task<ReindexJobStatus> GetReindexStatusAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct)
            ?? throw new KeyNotFoundException($"知识库不存在: {knowledgeBaseId}");

        await using var lease = await _storageManager.AcquireLeaseAsync(knowledgeBaseId, StorageAccess.ReadOnly, ct);
        var generation = await lease.Store.GetVectorGenerationInfoAsync(ct);

        var jobs = await _catalog.ListJobsAsync(knowledgeBaseId, ct);
        var active = jobs
            .Where(j => j.Operation == JobOperation.Reindex &&
                        j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Cancelling)
            .OrderByDescending(j => j.CreatedAt)
            .FirstOrDefault();

        if (active != null && _coordinator.GetActiveReindexJobId(knowledgeBaseId) == null)
        {
            // 进程重启后的孤儿作业：标记中断；影子表保留，重新触发可断点续跑
            active = active with
            {
                Status = JobStatus.Failed,
                ErrorMessage = "进程重启导致作业中断；影子表已保留，重新触发可断点续跑。",
                FinishedAt = DateTime.UtcNow
            };
            await _catalog.SaveJobAsync(active, ct);
            active = null;
        }

        return new ReindexJobStatus(active, generation);
    }

    // ==================== 全库重新分段与重索引 ====================
    public async Task<RechunkResult> TriggerRechunkAsync(
        string knowledgeBaseId,
        string? targetChunkingSpecId = null,
        CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct)
            ?? throw new KeyNotFoundException($"知识库未找到: {knowledgeBaseId}");

        ChunkingSpec? targetChunkSpec = null;
        if (!string.IsNullOrWhiteSpace(targetChunkingSpecId))
        {
            targetChunkSpec = await _catalog.GetChunkingSpecAsync(targetChunkingSpecId.Trim(), ct);
            if (targetChunkSpec == null)
            {
                var allSpecs = await ListChunkingSpecsAsync(ct);
                targetChunkSpec = allSpecs.FirstOrDefault(s => s.Id.Equals(targetChunkingSpecId.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            if (targetChunkSpec == null)
                throw new KeyNotFoundException($"分段配置未找到: {targetChunkingSpecId}");
        }
        else
        {
            targetChunkSpec = await _catalog.GetChunkingSpecAsync(kb.ChunkingSpecId, ct)
                ?? await _catalog.GetChunkingSpecAsync("spec_chunk_default", ct);
        }

        if (targetChunkSpec == null)
        {
            throw new InvalidOperationException("未找到可用的分段规格。");
        }

        // 校验目标分段规格与当前嵌入模型的相容性
        await ValidateChunkingSpecAgainstModelAsync(targetChunkSpec, kb.EmbeddingSpecId, ct);

        // 校验互斥锁：如果同库已有长时任务进行中，抛出 409
        var activeJob = _coordinator.GetActiveJob(knowledgeBaseId);
        if (activeJob != null)
        {
            throw new KnowledgeBaseJobConflictException(
                $"知识库 [{knowledgeBaseId}] 已有进行中的后台任务: {activeJob.JobId} ({activeJob.Operation})，请等待完成或先取消后再重新分段。");
        }

        var jobId = Guid.NewGuid().ToString("N")[..16];
        var cts = new CancellationTokenSource();
        if (!_coordinator.TryBeginJob(knowledgeBaseId, jobId, JobOperation.Rechunk, cts, out var conflict))
        {
            cts.Dispose();
            throw new KnowledgeBaseJobConflictException(
                $"知识库 [{knowledgeBaseId}] 已有进行中的后台任务: {conflict?.JobId} ({conflict?.Operation})，请等待完成或先取消后再重新分段。");
        }

        // 更新知识库分段规格与期望版本（注意：只有重切全部成功后才提升 EffectiveConfigRevision）
        var updatedKb = kb with
        {
            ChunkingSpecId = targetChunkSpec.Id,
            DesiredConfigRevision = kb.DesiredConfigRevision + 1,
            UpdatedAt = DateTime.UtcNow
        };
        await _catalog.SaveKnowledgeBaseAsync(updatedKb, ct);

        // 触发连接器全量重新同步与切分
        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(knowledgeBaseId, ct);
        var enabledConnectors = connectors.Where(c => c.Enabled).ToList();

        var parentJob = new JobDefinition(
            Id: jobId,
            Operation: JobOperation.Rechunk,
            KnowledgeBaseId: knowledgeBaseId,
            ExpectedIndexEpoch: 1,
            Status: JobStatus.Queued,
            Phase: OperationPhase.Planning,
            TotalUnits: enabledConnectors.Count,
            ProcessedUnits: 0,
            IdempotencyKey: $"{knowledgeBaseId}:rechunk:{DateTime.UtcNow.Ticks}",
            ErrorMessage: null,
            CreatedAt: DateTime.UtcNow,
            FinishedAt: null
        );
        await _catalog.SaveJobAsync(parentJob, ct);

        if (_jobQueue != null)
        {
            await _jobQueue.EnqueueAsync(KnowledgeBaseJobRequest.ForRechunk(parentJob, enabledConnectors, cts), ct);
        }
        else
        {
            // 回退兼容：若无工作队列（如单元测试单例未注册），直接异步处理
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var connDef in enabledConnectors)
                    {
                        var connectorInstance = connDef.Kind.ToLowerInvariant() switch
                        {
                            "singlefile" or "file" => (IDataConnector)new SingleFileConnector(connDef.Id, knowledgeBaseId, connDef.TargetPath),
                            _ => new LocalFolderConnector(connDef.Id, knowledgeBaseId, connDef.TargetPath, connDef.FilePattern)
                        };
                        try
                        {
                            var workerLogger = _loggerFactory?.CreateLogger<KnowledgeBaseSyncWorker>();
                            var worker = new KnowledgeBaseSyncWorker(_catalog, _storageManager, _modelRouter, workerLogger, _loggerFactory, _configManager?.Load().Indexing.EmbeddingEnabled ?? true, _markdownChunker, _extractorRouter);
                            await worker.ExecuteSyncAsync(parentJob, connectorInstance, cts.Token);
                        }
                        finally
                        {
                            await connectorInstance.DisposeAsync();
                        }
                    }
                }
                finally
                {
                    _coordinator.EndJob(knowledgeBaseId, jobId);
                    cts.Dispose();
                }
            });
        }

        _logger?.LogInformation("[KnowledgeBaseService] 触发全库重新分段作业: KB {Id}, Spec {SpecId}, JobId {JobId}",
            knowledgeBaseId, targetChunkSpec.Id, jobId);

        return new RechunkResult(
            KnowledgeBaseId: knowledgeBaseId,
            TargetChunkingSpecId: targetChunkSpec.Id,
            ProcessedDocuments: enabledConnectors.Count,
            ProcessedChunks: 0,
            Success: true,
            Message: $"已成功应用分段规格 [{targetChunkSpec.Id}] 并启动全库重新切分受管后台作业。",
            JobId: jobId
        );
    }

    public async Task<KnowledgeBaseDefinition> UnbindModelAsync(string knowledgeBaseId, CancellationToken ct = default)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(knowledgeBaseId, ct)
            ?? throw new KeyNotFoundException($"知识库不存在: {knowledgeBaseId}");

        var updatedKb = kb with
        {
            EmbeddingSpecId = "spec_lexical_only",
            DesiredConfigRevision = kb.DesiredConfigRevision + 1,
            EffectiveConfigRevision = kb.EffectiveConfigRevision + 1,
            UpdatedAt = DateTime.UtcNow
        };

        await _catalog.SaveKnowledgeBaseAsync(updatedKb, ct);
        _logger?.LogInformation("[KnowledgeBaseService] 知识库 {Id} 已解绑模型，成功切换为纯词法模式 (spec_lexical_only)", knowledgeBaseId);
        return updatedKb;
    }

    private async Task ValidateChunkingSpecAgainstModelAsync(
        ChunkingSpec chunkSpec,
        string embeddingSpecId,
        CancellationToken ct = default)
    {
        if (chunkSpec == null) return;

        // 1. 纯词法知识库特殊放行与安全边界守卫
        if (string.Equals(embeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase))
        {
            if (chunkSpec.MaxTokens > 2048)
            {
                throw new InvalidOperationException(
                    $"纯词法分段配置不合法: 分段最大Token数 ({chunkSpec.MaxTokens}) 超过了认知检索与下游 Agent 上下文建议安全上限 (2048)。过大切片会导致 BM25 长度惩罚失效与召回噪声稀释，请调整至 2048 以内（推荐 400~800 Tokens）。");
            }
            if (chunkSpec.MaxTokens < 100)
            {
                throw new InvalidOperationException($"纯词法分段配置不合法: 分段最大Token数 ({chunkSpec.MaxTokens}) 过小，会导致词汇共现密度不足，必须 >= 100 Tokens。");
            }
            return;
        }

        var embSpec = await _catalog.GetEmbeddingSpecAsync(embeddingSpecId, ct);
        if (embSpec == null)
        {
            var allSpecs = await ListEmbeddingSpecsAsync(ct);
            embSpec = allSpecs.FirstOrDefault(s => s.Id.Equals(embeddingSpecId, StringComparison.OrdinalIgnoreCase));
        }

        if (string.Equals(embSpec?.Id, "spec_lexical_only", StringComparison.OrdinalIgnoreCase) || embSpec?.Dimension == 0)
        {
            if (chunkSpec.MaxTokens > 2048)
            {
                throw new InvalidOperationException(
                    $"纯词法分段配置不合法: 分段最大Token数 ({chunkSpec.MaxTokens}) 超过了认知检索与下游 Agent 上下文建议安全上限 (2048)。过大切片会导致 BM25 长度惩罚失效与召回噪声稀释，请调整至 2048 以内（推荐 400~800 Tokens）。");
            }
            if (chunkSpec.MaxTokens < 100)
            {
                throw new InvalidOperationException($"纯词法分段配置不合法: 分段最大Token数 ({chunkSpec.MaxTokens}) 过小，会导致词汇共现密度不足，必须 >= 100 Tokens。");
            }
            return;
        }

        int modelLimit = embSpec?.MaxTokens > 0 ? embSpec.MaxTokens : 512;
        var modelName = embSpec?.ModelName ?? embeddingSpecId;

        var lowerModelName = modelName.ToLowerInvariant();
        if (lowerModelName.Contains("bge-m3") || lowerModelName.Contains("jina") || lowerModelName.Contains("text-embedding-3"))
        {
            modelLimit = Math.Max(modelLimit, 8192);
        }
        else if (lowerModelName.Contains("small") || lowerModelName.Contains("minilm") || lowerModelName.Contains("text2vec"))
        {
            modelLimit = Math.Min(modelLimit, 512);
        }

        if (chunkSpec.MaxTokens > modelLimit)
        {
            throw new InvalidOperationException(
                $"分段配置不合法: 分段最大Token数 ({chunkSpec.MaxTokens}) 超过了当前绑定模型 '{modelName}' 的物理上下文上限 ({modelLimit})。必须先配置有效兼容的长上下文模型，或将分段大小调小至 {modelLimit} 以内。");
        }
    }
}
