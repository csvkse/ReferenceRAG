using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Chunking;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Jobs;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.ModelManagement.Adapters;
using ReferenceRAG.Core.Features.ModelManagement.Runtime;
using ReferenceRAG.Core.Features.ModelManagement.Services;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Helpers;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Services.Graph;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Services;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>
/// 快速书架应用服务实现（Facade）：复用现有 Catalog、KnowledgeBaseStorageManager、
/// DocumentExtractorRouter、Chunker、IModelRouter 与 GraphBuildPipeline。
/// </summary>
public sealed class BookshelfService : IBookshelfService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ICatalogStore _catalog;
    private readonly IKnowledgeBaseStorageManager _storageManager;
    private readonly IKnowledgeBaseService _kbService;
    private readonly ConfigManager? _configManager;
    private readonly IModelRouter? _modelRouter;
    private readonly IEmbeddingAdapterResolver? _adapterResolver;
    private readonly IMarkdownChunker? _markdownChunker;
    private readonly IDocumentExtractorRouter? _extractorRouter;
    private readonly KnowledgeBaseJobCoordinator _coordinator;
    private readonly CompiledRuleCache? _compiledRuleCache;
    private readonly IKnowledgeBaseSearchService? _searchService;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ILogger<BookshelfService>? _logger;

    private static readonly IReadOnlyList<BookshelfTemplateDto> BuiltInTemplates =
    [
        new(
            Id: "pure_lexical",
            Name: "纯词法极速",
            Description: "零向量模型成本，按自然段 800 tokens 无重叠切分，秒级建库与精确关键词检索。",
            EmbeddingSpecId: "spec_lexical_only",
            ChunkingSpecId: "spec_chunk_lexical_paragraph",
            RecommendedFor: "大型参考书、纯关键词查证或无 GPU/API 环境"),
        new(
            Id: "standard_hybrid",
            Name: "标准混合均衡",
            Description: "沿用系统默认向量模型 + 通用平衡切片（512 tokens / 50 overlap），兼顾语义与精确匹配。",
            EmbeddingSpecId: null,
            ChunkingSpecId: "spec_chunk_default",
            RecommendedFor: "通用电子书、技术资料与日常问答"),
        new(
            Id: "precision_dense",
            Name: "精读细切片",
            Description: "沿用系统默认向量模型 + 高密度问答切片（256 tokens / 30 overlap），提升细粒度事实召回。",
            EmbeddingSpecId: null,
            ChunkingSpecId: "spec_chunk_precision_dense",
            RecommendedFor: "制度条款、手册条目与高精准事实核验"),
        new(
            Id: "long_book_fast",
            Name: "长书连续阅读",
            Description: "沿用系统默认向量模型 + 长篇叙事切片（1500 tokens / 150 overlap），保留完整章节语境。",
            EmbeddingSpecId: null,
            ChunkingSpecId: "spec_chunk_narrative",
            RecommendedFor: "长篇小说、传记与连续论证类书籍")
    ];

    public BookshelfService(
        ICatalogStore catalog,
        IKnowledgeBaseStorageManager storageManager,
        IKnowledgeBaseService kbService,
        ConfigManager? configManager = null,
        IModelRouter? modelRouter = null,
        IEmbeddingAdapterResolver? adapterResolver = null,
        IMarkdownChunker? markdownChunker = null,
        IDocumentExtractorRouter? extractorRouter = null,
        KnowledgeBaseJobCoordinator? coordinator = null,
        CompiledRuleCache? compiledRuleCache = null,
        IKnowledgeBaseSearchService? searchService = null,
        ILoggerFactory? loggerFactory = null,
        ILogger<BookshelfService>? logger = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
        _kbService = kbService ?? throw new ArgumentNullException(nameof(kbService));
        _configManager = configManager;
        _modelRouter = modelRouter;
        _adapterResolver = adapterResolver;
        _markdownChunker = markdownChunker;
        _extractorRouter = extractorRouter;
        _coordinator = coordinator ?? new KnowledgeBaseJobCoordinator();
        _compiledRuleCache = compiledRuleCache;
        _searchService = searchService;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    private string DataRoot => _configManager?.Load()?.DataPath ?? "data";

    public bool IsEnabled => _configManager?.Load()?.Bookshelf?.Enabled ?? true;

    public IReadOnlyList<BookshelfTemplateDto> Templates => BuiltInTemplates;

    private void EnsureEnabled()
    {
        if (!IsEnabled)
            throw new BookshelfDisabledException("快速书架功能已通过 Bookshelf:Enabled=false 降级关闭（只读查询仍可用）。");
    }

    public long MaxUploadBytes
    {
        get
        {
            var configured = _configManager?.Load()?.Bookshelf?.MaxUploadBytes ?? 200L * 1024 * 1024;
            return configured > 0 ? configured : 200L * 1024 * 1024;
        }
    }

    public IReadOnlyList<string> AllowedExtensions
    {
        get
        {
            var configured = _configManager?.Load()?.Bookshelf?.AllowedExtensions;
            if (configured is { Length: > 0 }) return configured;
            return new[] { ".pdf", ".epub", ".docx", ".txt", ".md", ".markdown", ".csv", ".rst", ".html", ".htm", ".json", ".yaml", ".yml", ".xml", ".log" };
        }
    }

    public async Task<IReadOnlyList<BookshelfSummaryDto>> ListBookshelvesAsync(CancellationToken ct = default)
    {
        var allKbs = await _catalog.ListKnowledgeBasesAsync(ct);
        var shelves = allKbs.Where(k => k.IsBookshelf).ToList();
        var result = new List<BookshelfSummaryDto>(shelves.Count);

        foreach (var kb in shelves)
        {
            result.Add(await BuildSummaryAsync(kb, ct));
        }

        return result;
    }

    public async Task<BookshelfSummaryDto> CreateBookshelfAsync(CreateBookshelfRequest request, CancellationToken ct = default)
    {
        EnsureEnabled();
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("书架名称不能为空。");

        string? resolvedEmbeddingSpecId = string.IsNullOrWhiteSpace(request.EmbeddingSpecId) ? null : request.EmbeddingSpecId.Trim();
        string? resolvedChunkingSpecId = string.IsNullOrWhiteSpace(request.ChunkingSpecId) ? null : request.ChunkingSpecId.Trim();

        if (!string.IsNullOrWhiteSpace(request.TemplateId))
        {
            var template = BuiltInTemplates.FirstOrDefault(t =>
                string.Equals(t.Id, request.TemplateId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"未知的书架模板: {request.TemplateId}");
            resolvedEmbeddingSpecId ??= template.EmbeddingSpecId;
            resolvedChunkingSpecId ??= template.ChunkingSpecId;
        }

        // 复用现有 CreateKnowledgeBaseAsync 完成 EmbeddingSpec/ChunkingSpec 校验与 kb.db 初始化
        var created = await _kbService.CreateKnowledgeBaseAsync(
            name: request.Name.Trim(),
            description: request.Description?.Trim(),
            embeddingSpecId: resolvedEmbeddingSpecId,
            customSpec: null,
            chunkingSpecId: resolvedChunkingSpecId,
            customChunkingSpec: null,
            ct: ct);

        // 升级为 Bookshelf 托管类型并绑定内部不可编辑连接器
        var shelfKb = created with { Kind = "Bookshelf", UpdatedAt = DateTime.UtcNow };
        await _catalog.SaveKnowledgeBaseAsync(shelfKb, ct);

        var filesRoot = ManagedBookshelfPathGuard.GetBookshelfRoot(DataRoot, shelfKb.Id);
        Directory.CreateDirectory(filesRoot);

        var now = DateTime.UtcNow;
        var connector = new ConnectorDefinition(
            Id: $"conn_shelf_{shelfKb.Id}",
            KnowledgeBaseId: shelfKb.Id,
            Kind: "Folder",
            TargetPath: filesRoot,
            FilePattern: "*.*",
            ConfigRevision: 1,
            Enabled: true,
            CreatedAt: now,
            UpdatedAt: now,
            IsManaged: true);
        await _catalog.SaveConnectorAsync(connector, ct);

        _logger?.LogInformation("[BookshelfService] 创建书架成功: {Id} ({Name}), Root={Root}", shelfKb.Id, shelfKb.Name, filesRoot);
        return await BuildSummaryAsync(shelfKb, ct);
    }

    public async Task<BookshelfSummaryDto> UpdateBookshelfAsync(string shelfId, UpdateBookshelfRequest request, CancellationToken ct = default)
    {
        EnsureEnabled();
        var kb = await RequireBookshelfAsync(shelfId, ct);
        var updated = await _kbService.UpdateKnowledgeBaseAsync(
            kb.Id,
            new UpdateKnowledgeBaseRequest(
                Name: request.Name,
                Description: request.Description,
                Enabled: request.Enabled,
                EmbeddingSpecId: request.EmbeddingSpecId,
                ChunkingSpecId: request.ChunkingSpecId),
            ct);
        return await BuildSummaryAsync(updated, ct);
    }

    public async Task<bool> DeleteBookshelfAsync(string shelfId, CancellationToken ct = default)
    {
        EnsureEnabled();
        var kb = await _catalog.GetKnowledgeBaseAsync(shelfId, ct);
        if (kb == null || !kb.IsBookshelf) return false;

        var active = _coordinator.GetActiveJob(shelfId);
        if (active != null)
            throw new KnowledgeBaseJobConflictException($"书架 [{kb.Name}] 存在进行中的任务 ({active.Operation})，请等待完成或先取消。");

        return await _kbService.DeleteKnowledgeBaseAsync(shelfId, ct);
    }

    public async Task<BookshelfBookListResponse> ListBooksAsync(
        string shelfId,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        CancellationToken ct = default)
    {
        var kb = await RequireBookshelfAsync(shelfId, ct);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
        var (docs, total) = await lease.Store.GetDocumentsAsync(page, pageSize, search, ct: ct);
        var stats = await lease.Store.GetDocumentReadinessStatsAsync(ct);

        var items = docs.Select(doc =>
        {
            stats.TryGetValue(doc.Id, out var pair);
            return ToBookDto(kb, doc, pair.VectorCount, pair.GraphNodeCount);
        }).ToList();

        return new BookshelfBookListResponse(items, total, page, pageSize);
    }

    public async Task<BookshelfBookDto?> GetBookAsync(string shelfId, string bookId, CancellationToken ct = default)
    {
        var kb = await RequireBookshelfAsync(shelfId, ct);
        await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
        var doc = await lease.Store.GetDocumentByIdAsync(bookId, ct);
        if (doc == null) return null;

        var stats = await lease.Store.GetDocumentReadinessStatsAsync(ct);
        stats.TryGetValue(doc.Id, out var pair);
        return ToBookDto(kb, doc, pair.VectorCount, pair.GraphNodeCount);
    }

    public async Task<BookshelfUploadResult> UploadBookAsync(
        string shelfId,
        Stream content,
        string rawFileName,
        long contentLength,
        string conflictPolicy = "prompt",
        string autoProcess = "none",
        CancellationToken ct = default)
    {
        EnsureEnabled();
        var kb = await RequireBookshelfAsync(shelfId, ct);
        EnsureNoConflictingKbJob(shelfId, "上传书籍");

        var maxBytes = MaxUploadBytes;
        if (contentLength > maxBytes)
            throw new InvalidOperationException($"文件大小超过上限（{maxBytes / (1024 * 1024)} MiB）。");

        var safeFileName = ManagedBookshelfPathGuard.SanitizeAndValidateFileName(rawFileName, AllowedExtensions);
        var connector = await RequireManagedConnectorAsync(kb.Id, ct);
        var filesRoot = ManagedBookshelfPathGuard.GetBookshelfRoot(DataRoot, kb.Id);
        var stagingRoot = ManagedBookshelfPathGuard.GetBookshelfStagingRoot(DataRoot, kb.Id);
        Directory.CreateDirectory(filesRoot);
        Directory.CreateDirectory(stagingRoot);

        var normalizedPolicy = (conflictPolicy ?? "prompt").Trim().ToLowerInvariant();
        if (normalizedPolicy is not ("prompt" or "rename" or "replace"))
            throw new ArgumentException("conflictPolicy 仅支持 prompt、rename 或 replace。");

        // 检查同名冲突（同时检查磁盘与 DB 记录）
        string finalFileName = safeFileName;
        string actionTaken = "uploaded";
        KnowledgeBaseDocumentRecord? existingDoc = null;

        await using (var roLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct))
        {
            var (existingDocs, _) = await roLease.Store.GetDocumentsAsync(1, 5, connectorId: connector.Id, name: safeFileName, nameMatch: DocumentNameMatch.Exact, ct: ct);
            existingDoc = existingDocs.FirstOrDefault(d => string.Equals(d.SourceKey, safeFileName, StringComparison.OrdinalIgnoreCase));
        }

        var targetCandidate = ManagedBookshelfPathGuard.EnsureSafeTargetPath(filesRoot, safeFileName);
        var diskExists = File.Exists(targetCandidate);
        if (diskExists || existingDoc != null)
        {
            if (normalizedPolicy == "prompt")
            {
                var suggested = ManagedBookshelfPathGuard.GenerateUniqueFileName(filesRoot, safeFileName);
                throw new BookshelfFileConflictException(safeFileName, existingDoc?.Id, suggested);
            }
            if (normalizedPolicy == "rename")
            {
                finalFileName = ManagedBookshelfPathGuard.GenerateUniqueFileName(filesRoot, safeFileName);
                actionTaken = "renamed";
            }
            else if (normalizedPolicy == "replace")
            {
                actionTaken = "replaced";
            }
        }

        var stagingPath = Path.Combine(stagingRoot, $"{Guid.NewGuid():N}.tmp");
        string contentHash;
        long bytesWritten = 0;
        var headerBuf = new byte[512];
        int headerRead = 0;

        try
        {
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var fs = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    bytesWritten += read;
                    if (bytesWritten > maxBytes)
                        throw new InvalidOperationException($"文件大小超过上限（{maxBytes / (1024 * 1024)} MiB）。");

                    if (headerRead < headerBuf.Length)
                    {
                        var take = Math.Min(headerBuf.Length - headerRead, read);
                        Array.Copy(buffer, 0, headerBuf, headerRead, take);
                        headerRead += take;
                    }

                    sha.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                contentHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            if (bytesWritten == 0)
                throw new ArgumentException("上传文件内容为空。");

            ManagedBookshelfPathGuard.ValidateFileMagic(finalFileName, headerBuf.AsSpan(0, headerRead));

            var finalTargetPath = ManagedBookshelfPathGuard.EnsureSafeTargetPath(filesRoot, finalFileName);

            // 若选择覆盖替换，先清理旧文档记录/向量/图谱，确保不残留脏数据
            if (normalizedPolicy == "replace" && existingDoc != null)
            {
                await using var cleanLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct);
                await cleanLease.Store.DeleteDocumentByIdAsync(existingDoc.Id, ct);
                try { await cleanLease.Store.GraphStore.DeleteNodeAsync(existingDoc.SourceKey, ct); } catch { }
            }

            File.Move(stagingPath, finalTargetPath, overwrite: normalizedPolicy == "replace");
            stagingPath = string.Empty; // 已移交 finalTargetPath

            KnowledgeBaseDocumentRecord doc;
            try
            {
                var fileInfo = new FileInfo(finalTargetPath);
                var revision = $"{fileInfo.LastWriteTimeUtc.Ticks}_{fileInfo.Length}";
                await using var rwLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct);
                doc = await rwLease.Store.RegisterUploadedDocumentAsync(
                    connectorId: connector.Id,
                    sourceKey: finalFileName,
                    locator: finalTargetPath,
                    contentHash: contentHash,
                    fileSizeBytes: bytesWritten,
                    sourceRevision: revision,
                    title: Path.GetFileNameWithoutExtension(finalFileName),
                    ct: ct);
            }
            catch
            {
                // DB 登记失败时回滚删除刚移入的新文件
                try { if (File.Exists(finalTargetPath)) File.Delete(finalTargetPath); } catch { }
                throw;
            }

            // 可选自动流水线
            BookChunkResult? chunkResult = null;
            BookEmbedResult? embedResult = null;
            BookGraphResult? graphResult = null;
            var mode = (autoProcess ?? "none").Trim().ToLowerInvariant();
            if (mode is "chunk" or "chunk_embed" or "full")
            {
                chunkResult = await ChunkBookAsync(kb.Id, doc.Id, new BookChunkOptions(EmbedAfterChunk: false), ct);
                if (chunkResult.ChunkCount > 0 && mode is "chunk_embed" or "full" && !kb.IsPureLexical)
                {
                    embedResult = await EmbedBookAsync(kb.Id, doc.Id, ct);
                }
                if (chunkResult.ChunkCount > 0 && mode == "full")
                {
                    graphResult = await BuildBookGraphAsync(kb.Id, doc.Id, ct: ct);
                }
            }

            var latest = await GetBookAsync(kb.Id, doc.Id, ct) ?? ToBookDto(kb, doc, 0, 0);
            return new BookshelfUploadResult(latest, actionTaken, chunkResult, embedResult, graphResult);
        }
        finally
        {
            if (!string.IsNullOrEmpty(stagingPath) && File.Exists(stagingPath))
            {
                try { File.Delete(stagingPath); } catch { }
            }
        }
    }

    public async Task<bool> DeleteBookAsync(string shelfId, string bookId, CancellationToken ct = default)
    {
        EnsureEnabled();
        var kb = await RequireBookshelfAsync(shelfId, ct);
        EnsureNoConflictingKbJob(shelfId, "删除书籍");

        var filesRoot = ManagedBookshelfPathGuard.GetBookshelfRoot(DataRoot, kb.Id);
        KnowledgeBaseDocumentRecord? doc;
        await using (var roLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct))
        {
            doc = await roLease.Store.GetDocumentByIdAsync(bookId, ct);
        }
        if (doc == null) return false;

        // 1. 先提交 DB 删除与图谱节点清理（保证不出现"磁盘已删但索引仍残留"）
        bool deleted;
        await using (var rwLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct))
        {
            deleted = await rwLease.Store.DeleteDocumentByIdAsync(bookId, ct);
            if (deleted)
            {
                try
                {
                    await rwLease.Store.GraphStore.DeleteHeadingNodesAsync(doc.SourceKey, ct);
                    await rwLease.Store.GraphStore.DeleteNodeAsync(doc.SourceKey, ct);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[BookshelfService] 删除书籍图谱节点失败（忽略）: {SourceKey}", doc.SourceKey);
                }
            }
        }

        // 2. 再删除物理文件（仅限托管根目录内，防止越界删除）
        if (deleted && !string.IsNullOrWhiteSpace(doc.Locator))
        {
            try
            {
                var check = SafePathGuard.ValidatePathWithinRoot(
                    filesRoot, doc.Locator, SymlinkGuardMode.RejectAnyLink, allowMissingLeafOrSegments: true);
                if (check.IsAllowed && File.Exists(doc.Locator))
                {
                    File.Delete(doc.Locator);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[BookshelfService] 书籍数据库已删除但磁盘文件清理失败: {Path}", doc.Locator);
            }
        }

        return deleted;
    }

    public async Task<BookshelfBookDto> UpdateBookConfigAsync(
        string shelfId,
        string bookId,
        UpdateBookConfigRequest request,
        CancellationToken ct = default)
    {
        EnsureEnabled();
        var kb = await RequireBookshelfAsync(shelfId, ct);

        // 关键逻辑边界：禁止单书覆盖书库级 Embedding 模型（防止同库向量空间不可比）
        if (!string.IsNullOrWhiteSpace(request.EmbeddingSpecId) &&
            !string.Equals(request.EmbeddingSpecId.Trim(), kb.EmbeddingSpecId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("禁止单书独立切换向量模型（EmbeddingSpecId）；请创建新书架以使用不同的向量模型。");
        }

        await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct);
        var doc = await lease.Store.GetDocumentByIdAsync(bookId, ct)
            ?? throw new KeyNotFoundException($"书籍不存在: {bookId}");

        if (request.ResetToShelfDefault)
        {
            await lease.Store.UpdateDocumentBookConfigAsync(doc.Id, null, null, ct);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.ChunkingSpecId))
            {
                var spec = await _catalog.GetChunkingSpecAsync(request.ChunkingSpecId.Trim(), ct);
                if (spec == null)
                    throw new KeyNotFoundException($"切片规格不存在: {request.ChunkingSpecId}");
                await ValidateMaxTokensAgainstEmbeddingAsync(spec.MaxTokens, kb.EmbeddingSpecId, ct);
            }

            if (request.InlineMaxTokens.HasValue)
            {
                if (request.InlineMaxTokens.Value is < 64 or > 8192)
                    throw new ArgumentException("InlineMaxTokens 必须在 64~8192 之间。");
                await ValidateMaxTokensAgainstEmbeddingAsync(request.InlineMaxTokens.Value, kb.EmbeddingSpecId, ct);
            }

            if (request.InlineOverlapTokens.HasValue && request.InlineMaxTokens.HasValue &&
                request.InlineOverlapTokens.Value > request.InlineMaxTokens.Value / 2)
            {
                throw new ArgumentException("InlineOverlapTokens 不能超过 InlineMaxTokens 的一半。");
            }

            var cfg = new BookProcessingConfig(
                ChunkingSpecId: string.IsNullOrWhiteSpace(request.ChunkingSpecId) ? null : request.ChunkingSpecId.Trim(),
                InlineMaxTokens: request.InlineMaxTokens,
                InlineMinTokens: request.InlineMinTokens,
                InlineOverlapTokens: request.InlineOverlapTokens,
                InlineStrategyType: string.IsNullOrWhiteSpace(request.InlineStrategyType) ? null : request.InlineStrategyType.Trim(),
                EnableOcr: request.EnableOcr,
                StartPage: request.StartPage,
                MaxPages: request.MaxPages,
                GraphStrategy: string.IsNullOrWhiteSpace(request.GraphStrategy) ? null : request.GraphStrategy.Trim(),
                GraphTier: string.IsNullOrWhiteSpace(request.GraphTier) ? null : request.GraphTier.Trim());

            var json = JsonSerializer.Serialize(cfg, JsonOptions);
            await lease.Store.UpdateDocumentBookConfigAsync(doc.Id, cfg.ChunkingSpecId, json, ct);
        }

        return (await GetBookAsync(kb.Id, doc.Id, ct))!;
    }

    public async Task<BookChunkResult> ChunkBookAsync(
        string shelfId,
        string bookId,
        BookChunkOptions? options = null,
        CancellationToken ct = default)
    {
        EnsureEnabled();
        var sw = Stopwatch.StartNew();
        var kb = await RequireBookshelfAsync(shelfId, ct);
        EnsureNoConflictingKbJob(shelfId, "单书切片");

        KnowledgeBaseDocumentRecord doc;
        await using (var roLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct))
        {
            doc = await roLease.Store.GetDocumentByIdAsync(bookId, ct)
                ?? throw new KeyNotFoundException($"书籍不存在: {bookId}");
        }

        var overrideCfg = DeserializeBookConfig(doc.BookConfigJson);
        var (chunkSpec, effectiveSpecId) = await ResolveEffectiveChunkingSpecAsync(kb, doc, overrideCfg, ct);

        var filePath = ResolveBookFilePath(kb.Id, doc);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException($"书籍物理文件不存在: {doc.SourceKey}");

        var router = _extractorRouter ?? DocumentExtractorRouter.CreateDefault(
            _loggerFactory?.CreateLogger<DocumentExtractorRouter>(),
            _loggerFactory?.CreateLogger<PdfPigDocumentExtractor>(),
            _loggerFactory?.CreateLogger<GracefulDegradeScannedStrategy>());

        var enableOcr = options?.EnableOcr ?? overrideCfg?.EnableOcr ?? false;
        var startPage = options?.StartPage ?? overrideCfg?.StartPage;
        var maxPages = options?.MaxPages ?? overrideCfg?.MaxPages;

        DocumentExtractResult extractResult;
        await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (enableOcr || startPage.HasValue || maxPages.HasValue)
            {
                var extractOpts = enableOcr
                    ? DocumentExtractionOptions.WithOcr(startPage: startPage, maxPages: maxPages)
                    : new DocumentExtractionOptions(StartPage: startPage, MaxPages: maxPages);
                extractResult = await router.ExtractAsync(stream, doc.SourceKey, extractOpts, ct)
                    ?? new DocumentExtractResult(DocumentParseStatus.ExtractionFailed, string.Empty, 0, 0, false, "解析器返回空结果");
            }
            else
            {
                extractResult = await router.ExtractAsync(stream, doc.SourceKey, ct)
                    ?? new DocumentExtractResult(DocumentParseStatus.ExtractionFailed, string.Empty, 0, 0, false, "解析器返回空结果");
            }
        }

        if (extractResult.Status != DocumentParseStatus.Success)
        {
            sw.Stop();
            // 故障隔离：ExtractionFailed 保留历史切片
            if (extractResult.Status == DocumentParseStatus.ExtractionFailed)
            {
                await using var errLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct);
                await errLease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, diagnosticMessage: extractResult.DiagnosticMessage, ct: ct);
                return new BookChunkResult(doc.Id, doc.FileName, doc.ChunkCount, doc.DocumentVersion,
                    extractResult.Status.ToString(), doc.EmbeddingStatus ?? "None", effectiveSpecId,
                    sw.ElapsedMilliseconds, $"解析失败，已保留旧切片: {extractResult.DiagnosticMessage}");
            }

            await using var emptyLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct);
            await emptyLease.Store.EnsureLexicalIndexAsync(ct);
            var emptyBatch = new IndexBatch(
                KnowledgeBaseId: kb.Id,
                ExpectedIndexEpoch: emptyLease.IndexEpochSnapshot,
                ExpectedDocumentVersion: 0,
                ConnectorId: doc.ConnectorId,
                SourceKey: doc.SourceKey,
                Locator: filePath,
                SourceRevision: doc.SourceRevision,
                ContentHash: KnowledgeBaseSyncWorker.ComputeSha256(filePath),
                Chunks: Array.Empty<ChunkData>(),
                Vectors: null,
                ProducerCohort: kb.EmbeddingSpecId,
                ParseStatus: extractResult.Status.ToString(),
                DiagnosticMessage: extractResult.DiagnosticMessage,
                Title: extractResult.Title ?? doc.Title);
            var emptyCommit = await emptyLease.Store.CommitDocumentAsync(emptyBatch, ct);
            await emptyLease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, embeddingStatus: kb.IsPureLexical ? "NotRequired" : "None", ct: ct);

            return new BookChunkResult(doc.Id, doc.FileName, 0,
                emptyCommit.PublishedDocumentVersion > 0 ? emptyCommit.PublishedDocumentVersion : doc.DocumentVersion + 1,
                extractResult.Status.ToString(), kb.IsPureLexical ? "NotRequired" : "None", effectiveSpecId,
                sw.ElapsedMilliseconds, extractResult.DiagnosticMessage);
        }

        // 在写锁外完成切片与噪音过滤
        var rawChunks = KnowledgeBaseSyncWorker.ChunkTextWithSpec(extractResult.ExtractedText, chunkSpec, _markdownChunker);
        var sanitized = rawChunks.Where(c => !NoiseChunkDetector.IsCorruptedOrPdfSyntaxNoise(c.Text)).ToList();
        if (sanitized.Count > 0)
        {
            sanitized = DocumentContextEnrichmentPipeline.EnrichChunks(
                sanitized,
                new DocumentStructureInput(doc.SourceKey, extractResult.Title ?? doc.Title, extractResult.ExtractedText));
        }

        var parseStatus = sanitized.Count == 0 && rawChunks.Count > 0 ? "QualityRejected" : "Success";
        var diagMsg = parseStatus == "QualityRejected" ? "切片未通过噪音质量门禁" : null;
        var nextEmbeddingStatus = kb.IsPureLexical ? "NotRequired" : (sanitized.Count > 0 ? "Pending" : "None");

        long publishedVersion;
        await using (var rwLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct))
        {
            await rwLease.Store.EnsureLexicalIndexAsync(ct);
            var batch = new IndexBatch(
                KnowledgeBaseId: kb.Id,
                ExpectedIndexEpoch: rwLease.IndexEpochSnapshot,
                ExpectedDocumentVersion: 0,
                ConnectorId: doc.ConnectorId,
                SourceKey: doc.SourceKey,
                Locator: filePath,
                SourceRevision: doc.SourceRevision,
                ContentHash: KnowledgeBaseSyncWorker.ComputeSha256(extractResult.ExtractedText),
                Chunks: sanitized,
                Vectors: null, // 重切阶段清理旧向量，避免切片/向量错位
                ProducerCohort: kb.EmbeddingSpecId,
                ParseStatus: parseStatus,
                DiagnosticMessage: diagMsg,
                Title: extractResult.Title ?? doc.Title);

            var commit = await rwLease.Store.CommitDocumentAsync(batch, ct);
            if (!commit.Success)
                throw new InvalidOperationException($"单书切片提交失败: {commit.ErrorMessage}");

            publishedVersion = commit.PublishedDocumentVersion > 0 ? commit.PublishedDocumentVersion : doc.DocumentVersion + 1;
            await rwLease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, embeddingStatus: nextEmbeddingStatus, ct: ct);
        }

        if (options?.EmbedAfterChunk == true && sanitized.Count > 0 && !kb.IsPureLexical)
        {
            var embedRes = await EmbedBookAsync(kb.Id, doc.Id, ct);
            nextEmbeddingStatus = embedRes.Status;
        }

        sw.Stop();
        return new BookChunkResult(
            BookId: doc.Id,
            FileName: doc.FileName,
            ChunkCount: sanitized.Count,
            DocumentVersion: publishedVersion,
            ParseStatus: parseStatus,
            EmbeddingStatus: nextEmbeddingStatus,
            EffectiveChunkingSpecId: effectiveSpecId,
            DurationMs: sw.ElapsedMilliseconds,
            Message: sanitized.Count > 0 ? $"切片完成，共 {sanitized.Count} 个有效切片" : diagMsg);
    }

    private static async IAsyncEnumerable<KnowledgeBaseChunkRecord> ReadBookChunksAsync(
        IKnowledgeBaseStore store, string documentId, bool enabledOnly,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 200;
        for (var page = 1; ; page++)
        {
            var (rows, total) = await store.GetChunksAsync(documentId, page, pageSize, enabledOnly: enabledOnly, ct: ct);
            foreach (var row in rows)
                yield return row;
            if ((long)page * pageSize >= total)
                yield break;
        }
    }

    public async Task<BookEmbedResult> EmbedBookAsync(string shelfId, string bookId, CancellationToken ct = default)
    {
        EnsureEnabled();
        var sw = Stopwatch.StartNew();
        var kb = await RequireBookshelfAsync(shelfId, ct);
        EnsureNoConflictingKbJob(shelfId, "单书向量化");

        if (kb.IsPureLexical)
            throw new InvalidOperationException("当前书架为纯词法模式（spec_lexical_only），不支持向量化。请先为书架绑定向量模型。");

        KnowledgeBaseDocumentRecord doc;
        List<KnowledgeBaseChunkRecord> chunks;
        await using (var roLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct))
        {
            doc = await roLease.Store.GetDocumentByIdAsync(bookId, ct)
                ?? throw new KeyNotFoundException($"书籍不存在: {bookId}");
            chunks = new();
            await foreach (var chunk in ReadBookChunksAsync(roLease.Store, doc.Id, enabledOnly: true, ct))
                chunks.Add(chunk);
        }

        if (chunks.Count == 0)
            throw new InvalidOperationException("该书籍尚无有效切片，请先执行「快速切片」。");

        if (_adapterResolver == null && _modelRouter == null)
        {
            await MarkEmbeddingStatusAsync(kb.Id, doc.Id, "Failed", "未配置可用模型路由器或适配器解析器", ct);
            sw.Stop();
            return new BookEmbedResult(doc.Id, doc.FileName, chunks.Count, 0, kb.EmbeddingSpecId, "Failed", sw.ElapsedMilliseconds, "未配置可用模型路由器或适配器解析器");
        }

        var pairs = new List<(string ChunkId, float[] Vector)>(chunks.Count);
        string status = "Ready";
        string? warning = null;

        try
        {
            // 优先使用 IEmbeddingAdapterResolver.CreateForSpecAsync（与 TriggerModelReindexJobAsync 同源，支持远程 SiliconFlow/OpenAI 及本地模型）
            IEmbeddingBackendAdapter? resolvedAdapter = null;
            IModelLease<IEmbeddingBackendAdapter>? modelLease = null;
            string? docPrefix = null;
            try
            {
                if (_adapterResolver != null)
                {
                    var spec = await _catalog.GetEmbeddingSpecAsync(kb.EmbeddingSpecId, ct);
                    if (spec == null)
                    {
                        var allSpecs = await _kbService.ListEmbeddingSpecsAsync(ct);
                        spec = allSpecs.FirstOrDefault(s => string.Equals(s.Id, kb.EmbeddingSpecId, StringComparison.OrdinalIgnoreCase));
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
                        new ModelSelection(kb.EmbeddingSpecId, "embedding"),
                        new WorkloadContext($"bookshelf_embed_{doc.Id}", Priority: 1),
                        ct);
                }

                var client = resolvedAdapter ?? modelLease?.Client
                    ?? throw new InvalidOperationException($"无法解析向量模型规格 '{kb.EmbeddingSpecId}' 的可用适配器。");

                const int batchSize = 32;
                foreach (var slice in chunks.Chunk(batchSize))
                {
                    ct.ThrowIfCancellationRequested();
                    var texts = slice.Select(c => c.EmbeddingText ?? c.Text).ToList();
                    var vectors = (await client.EncodeBatchAsync(texts, docPrefix, ct)).ToList();
                    var count = Math.Min(slice.Length, vectors.Count);
                    for (int i = 0; i < count; i++)
                    {
                        if (vectors[i] is { Length: > 0 })
                            pairs.Add((slice[i].Id, vectors[i]));
                    }
                }
            }
            finally
            {
                if (resolvedAdapter != null) await resolvedAdapter.DisposeAsync();
                if (modelLease != null) await modelLease.DisposeAsync();
            }

            if (pairs.Count < chunks.Count)
            {
                status = pairs.Count > 0 ? "Degraded" : "Failed";
                warning = $"仅完成 {pairs.Count}/{chunks.Count} 个切片向量化。";
            }
        }
        catch (Exception ex)
        {
            status = "Failed";
            warning = ex.Message;
            _logger?.LogWarning(ex, "[BookshelfService] 单书向量化失败: {BookId}", doc.Id);
            await MarkEmbeddingStatusAsync(kb.Id, doc.Id, status, $"向量化失败: {ex.Message}", ct);
            sw.Stop();
            return new BookEmbedResult(doc.Id, doc.FileName, chunks.Count, 0, kb.EmbeddingSpecId, status, sw.ElapsedMilliseconds, warning);
        }

        int inserted;
        await using (var rwLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct))
        {
            inserted = await rwLease.Store.ReplaceDocumentVectorsAsync(doc.Id, pairs, kb.EmbeddingSpecId, ct);
            await rwLease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, embeddingStatus: status, ct: ct);
        }

        sw.Stop();
        return new BookEmbedResult(doc.Id, doc.FileName, chunks.Count, inserted, kb.EmbeddingSpecId, status, sw.ElapsedMilliseconds, warning);
    }

    public async Task<BookGraphResult> BuildBookGraphAsync(
        string shelfId,
        string bookId,
        string? strategy = null,
        string? tier = null,
        CancellationToken ct = default)
    {
        EnsureEnabled();
        var sw = Stopwatch.StartNew();
        var kb = await RequireBookshelfAsync(shelfId, ct);
        EnsureNoConflictingKbJob(shelfId, "单书图谱构建");

        KnowledgeBaseDocumentRecord doc;
        await using (var roLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct))
        {
            doc = await roLease.Store.GetDocumentByIdAsync(bookId, ct)
                ?? throw new KeyNotFoundException($"书籍不存在: {bookId}");
        }

        var overrideCfg = DeserializeBookConfig(doc.BookConfigJson);
        var effectiveStrategy = !string.IsNullOrWhiteSpace(strategy) ? strategy : (overrideCfg?.GraphStrategy ?? "auto");
        var effectiveTier = !string.IsNullOrWhiteSpace(tier) ? tier : (overrideCfg?.GraphTier ?? "auto");

        var entityStrategy = GraphEntityStrategyFactory.Resolve(effectiveStrategy);
        var parsedTier = GraphQuotaPolicy.ParseTier(effectiveTier);
        var tierKey = GraphQuotaPolicy.ToKey(parsedTier);

        await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite, ct);
        await lease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, graphStatus: "Running", ct: ct);

        try
        {
            var docRouter = _extractorRouter as DocumentExtractorRouter ?? DocumentExtractorRouter.CreateDefault();
            var pipeline = new GraphBuildPipeline(docRouter, new WikiLinkExtractor(), entityStrategy, _logger);
            var adapter = new SingleDocumentGraphSourceAdapter(lease.Store, doc.Id, doc.SourceKey, ResolveBookFilePath(kb.Id, doc));
            var items = await adapter.EnumerateAsync(ct);

            var sm = new GraphBuildStateMachine();
            sm.BeginScan(kb.Id);

            // 关键：传入非 null 的空字典，禁止 GraphBuildPipeline 调用 ClearAutoGeneratedAsync 清空全库图谱
            var noSkipHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            await pipeline.ExecuteAsync(
                items,
                lease.Store.GraphStore,
                sm,
                onProgress: null,
                ct: ct,
                existingHashes: noSkipHashes,
                tier: tierKey,
                curationRulesResolver: _compiledRuleCache != null
                    ? docKey => _compiledRuleCache.GetCompiledAsync(
                        CurationChannel.Graph, kb.Id, docKey, "jieba", ct).GetAwaiter().GetResult()
                    : null,
                maxDegreeOfParallelism: 1);

            if (_compiledRuleCache != null)
            {
                var kbRules = await _compiledRuleCache.GetCompiledAsync(CurationChannel.Graph, kb.Id, null, "jieba", ct);
                if (kbRules != null)
                {
                    await lease.Store.GraphStore.ReplayManualOverridesAsync(kbRules, ct);
                }
            }

            var snap = sm.GetSnapshot();
            var finalStatus = snap.FailedFiles > 0 && snap.TotalNodes == 0 ? "Failed" : "Ready";
            await lease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, graphStatus: finalStatus, ct: ct);
            sw.Stop();

            return new BookGraphResult(
                BookId: doc.Id,
                FileName: doc.FileName,
                NodeCount: snap.TotalNodes,
                EdgeCount: snap.TotalEdges,
                Strategy: entityStrategy.StrategyName,
                Tier: tierKey,
                Status: finalStatus,
                DurationMs: sw.ElapsedMilliseconds,
                Message: finalStatus == "Ready"
                    ? $"单书图谱生成完成：{snap.TotalNodes} 个节点，{snap.TotalEdges} 条边"
                    : "单书图谱未生成有效节点（请先确保已完成切片且文本非空）");
        }
        catch (Exception ex)
        {
            await lease.Store.UpdateDocumentProcessingStatusAsync(doc.Id, graphStatus: "Failed", diagnosticMessage: ex.Message, ct: ct);
            sw.Stop();
            return new BookGraphResult(doc.Id, doc.FileName, 0, 0, entityStrategy.StrategyName, tierKey, "Failed", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public async Task<BookVerifyResult> VerifyBookAsync(string shelfId, string bookId, CancellationToken ct = default)
    {
        var kb = await RequireBookshelfAsync(shelfId, ct);
        await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
        var doc = await lease.Store.GetDocumentByIdAsync(bookId, ct)
            ?? throw new KeyNotFoundException($"书籍不存在: {bookId}");

        var chunks = new List<KnowledgeBaseChunkRecord>(8);
        var totalChunks = 0;
        var totalTokens = 0;
        await foreach (var chunk in ReadBookChunksAsync(lease.Store, doc.Id, enabledOnly: false, ct))
        {
            totalChunks++;
            totalTokens = checked(totalTokens + chunk.TokenCount);
            if (chunks.Count < 8)
                chunks.Add(chunk);
        }
        var vecCount = await lease.Store.GetDocumentVectorCountAsync(doc.Id, ct);
        var stats = await lease.Store.GetDocumentReadinessStatsAsync(ct);
        stats.TryGetValue(doc.Id, out var pair);

        var avgTokens = totalChunks > 0 ? totalTokens / totalChunks : 0;
        var ratio = totalChunks > 0 ? Math.Round((double)vecCount / totalChunks, 4) : 0.0;

        var warnings = new List<string>();
        if (totalChunks == 0)
            warnings.Add("尚无有效切片，请先执行「快速切片」。");
        if (!kb.IsPureLexical && totalChunks > 0 && vecCount < totalChunks)
            warnings.Add($"向量覆盖率不足（{vecCount}/{totalChunks}），请执行「快速向量化」。");
        if (pair.GraphNodeCount == 0 && totalChunks > 0)
            warnings.Add("尚未生成知识图谱（可选执行「快速生成图谱」）。");
        if (string.Equals(doc.ParseStatus, "ScannedPdfNeedsOcr", StringComparison.OrdinalIgnoreCase))
            warnings.Add("检测到扫描版 PDF，建议在单书配置中开启 OCR 后重新切片。");

        var samples = chunks.OrderBy(c => c.Ordinal).Take(8).Select(c => new BookVerifyChunkSample(
            Id: c.Id,
            Ordinal: c.Ordinal,
            TokenCount: c.TokenCount,
            HeadingPath: c.HeadingPath,
            StartLine: c.StartLine,
            EndLine: c.EndLine,
            HasVector: c.HasVector,
            Preview: c.Text.Length > 240 ? c.Text[..240] + "…" : c.Text)).ToList();

        var bookDto = ToBookDto(kb, doc, vecCount, pair.GraphNodeCount);
        var isSearchReady = totalChunks > 0 && (kb.IsPureLexical || vecCount > 0);

        return new BookVerifyResult(
            Book: bookDto,
            TotalChunks: totalChunks,
            VectorizedChunks: vecCount,
            VectorCoverageRatio: ratio,
            TotalTokens: totalTokens,
            AvgTokensPerChunk: avgTokens,
            GraphNodeCount: pair.GraphNodeCount,
            IsSearchReady: isSearchReady,
            Warnings: warnings,
            SampleChunks: samples);
    }

    public async Task<BookCompareResult> CompareBookRetrievalAsync(
        string shelfId,
        string bookId,
        BookCompareRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
            throw new ArgumentException("对比查询词 query 不能为空。");

        var searchService = _searchService
            ?? throw new InvalidOperationException("服务端未注册检索服务 IKnowledgeBaseSearchService，无法执行对比基准。");

        var kb = await RequireBookshelfAsync(shelfId, ct);
        KnowledgeBaseDocumentRecord doc;
        await using (var roLease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct))
        {
            doc = await roLease.Store.GetDocumentByIdAsync(bookId, ct)
                ?? throw new KeyNotFoundException($"书籍不存在: {bookId}");
        }

        var topK = Math.Clamp(request.TopK <= 0 ? 5 : request.TopK, 1, 20);
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "auto" : request.Mode.Trim();
        var query = request.Query.Trim();

        var bookRes = await searchService.SearchAsync(new KnowledgeBaseSearchRequest(
            Query: query,
            Mode: mode,
            KnowledgeBaseIds: [kb.Id],
            TopK: topK,
            AllowDegrade: true,
            DocumentIds: [doc.Id]), ct);

        var shelfRes = await searchService.SearchAsync(new KnowledgeBaseSearchRequest(
            Query: query,
            Mode: mode,
            KnowledgeBaseIds: [kb.Id],
            TopK: topK,
            AllowDegrade: true), ct);

        static BookCompareHitDto MapHit(KnowledgeEvidenceHit h)
        {
            var raw = h.Excerpt ?? string.Empty;
            var preview = raw.Length > 180 ? raw[..180] + "…" : raw;
            return new BookCompareHitDto(h.ChunkId, h.DocumentId, h.Title, h.StartLine, h.EndLine, Math.Round(h.Score, 4), h.Channels, preview);
        }

        var bookHits = bookRes.Hits.Select(MapHit).ToList();
        var shelfHits = shelfRes.Hits.Select(MapHit).ToList();
        var bookChunkIds = new HashSet<string>(bookHits.Select(h => h.ChunkId), StringComparer.Ordinal);
        var overlap = shelfHits.Count(h => bookChunkIds.Contains(h.ChunkId));
        var rankIdx = shelfHits.FindIndex(h => string.Equals(h.DocumentId, doc.Id, StringComparison.Ordinal));

        return new BookCompareResult(
            BookId: doc.Id,
            FileName: doc.FileName,
            Query: query,
            RequestedMode: mode,
            TopK: topK,
            BookHitCount: bookHits.Count,
            ShelfHitCount: shelfHits.Count,
            OverlapChunkCount: overlap,
            TargetBookRankInShelf: rankIdx >= 0 ? rankIdx + 1 : null,
            BookElapsedMs: bookRes.ElapsedMs,
            ShelfElapsedMs: shelfRes.ElapsedMs,
            BookHits: bookHits,
            ShelfHits: shelfHits);
    }

    // ==================== 内部辅助方法 ====================
    private async Task<KnowledgeBaseDefinition> RequireBookshelfAsync(string shelfId, CancellationToken ct)
    {
        var kb = await _catalog.GetKnowledgeBaseAsync(shelfId, ct)
            ?? throw new KeyNotFoundException($"书架不存在: {shelfId}");
        if (!kb.IsBookshelf)
            throw new InvalidOperationException($"知识库 '{kb.Name}' 不是托管书架类型。");
        return kb;
    }

    private async Task<ConnectorDefinition> RequireManagedConnectorAsync(string shelfId, CancellationToken ct)
    {
        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(shelfId, ct);
        return connectors.FirstOrDefault(c => c.IsManaged)
            ?? connectors.FirstOrDefault()
            ?? throw new InvalidOperationException($"书架 [{shelfId}] 缺少内部托管连接器。");
    }

    private void EnsureNoConflictingKbJob(string shelfId, string action)
    {
        var active = _coordinator.GetActiveJob(shelfId);
        if (active != null)
            throw new KnowledgeBaseJobConflictException($"书架正执行后台任务 ({active.Operation})，暂时无法{action}，请稍后重试。");
    }

    private async Task<BookshelfSummaryDto> BuildSummaryAsync(KnowledgeBaseDefinition kb, CancellationToken ct)
    {
        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(kb.Id, ct);
        var managed = connectors.FirstOrDefault(c => c.IsManaged) ?? connectors.FirstOrDefault();
        var rootPath = managed?.TargetPath ?? ManagedBookshelfPathGuard.GetBookshelfRoot(DataRoot, kb.Id);

        int bookCount = 0, chunkCount = 0, vecCount = 0, graphedCount = 0;
        try
        {
            if (await _storageManager.ExistsAsync(kb.Id, ct))
            {
                await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadOnly, ct);
                var counts = await lease.Store.GetSearchIndexCountsAsync(ct);
                bookCount = counts.Documents;
                chunkCount = counts.Chunks;
                vecCount = counts.VectorizedChunks;
                var stats = await lease.Store.GetDocumentReadinessStatsAsync(ct);
                graphedCount = stats.Values.Count(v => v.GraphNodeCount > 0);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[BookshelfService] 读取书架统计降级: {KbId}", kb.Id);
        }

        return new BookshelfSummaryDto(
            Id: kb.Id,
            Name: kb.Name,
            Description: kb.Description,
            Enabled: kb.Enabled,
            Kind: kb.Kind,
            IsManaged: true,
            Mode: kb.Mode.ToString(),
            EmbeddingSpecId: kb.EmbeddingSpecId,
            ChunkingSpecId: kb.ChunkingSpecId,
            LockedConnectorId: managed?.Id,
            LockedRootPath: rootPath,
            BookCount: bookCount,
            ChunkCount: chunkCount,
            VectorizedChunkCount: vecCount,
            GraphedBookCount: graphedCount,
            CreatedAt: kb.CreatedAt,
            UpdatedAt: kb.UpdatedAt);
    }

    private async Task<(ChunkingSpec Spec, string EffectiveSpecId)> ResolveEffectiveChunkingSpecAsync(
        KnowledgeBaseDefinition kb,
        KnowledgeBaseDocumentRecord doc,
        BookProcessingConfig? overrideCfg,
        CancellationToken ct)
    {
        var specId = !string.IsNullOrWhiteSpace(overrideCfg?.ChunkingSpecId)
            ? overrideCfg!.ChunkingSpecId!
            : (!string.IsNullOrWhiteSpace(doc.ChunkingSpecId) ? doc.ChunkingSpecId! : kb.ChunkingSpecId);

        var baseSpec = await _catalog.GetChunkingSpecAsync(specId, ct)
            ?? await _catalog.GetChunkingSpecAsync("spec_chunk_default", ct)
            ?? new ChunkingSpec("spec_chunk_default");

        var effectiveSpec = baseSpec with
        {
            MaxTokens = overrideCfg?.InlineMaxTokens ?? baseSpec.MaxTokens,
            MinTokens = overrideCfg?.InlineMinTokens ?? baseSpec.MinTokens,
            OverlapTokens = overrideCfg?.InlineOverlapTokens ?? baseSpec.OverlapTokens,
            StrategyType = !string.IsNullOrWhiteSpace(overrideCfg?.InlineStrategyType)
                ? overrideCfg!.InlineStrategyType!
                : baseSpec.StrategyType
        };

        return (effectiveSpec, baseSpec.Id);
    }

    private async Task ValidateMaxTokensAgainstEmbeddingAsync(int maxTokens, string embeddingSpecId, CancellationToken ct)
    {
        if (string.Equals(embeddingSpecId, "spec_lexical_only", StringComparison.OrdinalIgnoreCase))
            return;

        var emb = await _catalog.GetEmbeddingSpecAsync(embeddingSpecId, ct);
        if (emb == null) return;

        int limit = emb.MaxTokens > 0 ? emb.MaxTokens : 512;
        var model = (emb.ModelName ?? string.Empty).ToLowerInvariant();
        if (model.Contains("bge-m3") || model.Contains("jina") || model.Contains("text-embedding-3"))
            limit = Math.Max(limit, 8192);
        else if (model.Contains("small") || model.Contains("minilm") || model.Contains("text2vec"))
            limit = Math.Min(limit, 512);

        if (maxTokens > limit)
            throw new ArgumentException($"单书 MaxTokens ({maxTokens}) 超过当前书架向量模型 '{emb.ModelName}' 上限 ({limit})。");
    }

    private string? ResolveBookFilePath(string shelfId, KnowledgeBaseDocumentRecord doc)
    {
        if (!string.IsNullOrWhiteSpace(doc.Locator) && File.Exists(doc.Locator))
            return doc.Locator;

        var candidate = Path.Combine(ManagedBookshelfPathGuard.GetBookshelfRoot(DataRoot, shelfId), doc.SourceKey);
        return File.Exists(candidate) ? candidate : doc.Locator;
    }

    private async Task MarkEmbeddingStatusAsync(string shelfId, string bookId, string status, string? diag, CancellationToken ct)
    {
        await using var lease = await _storageManager.AcquireLeaseAsync(shelfId, StorageAccess.ReadWrite, ct);
        await lease.Store.UpdateDocumentProcessingStatusAsync(bookId, embeddingStatus: status, diagnosticMessage: diag, ct: ct);
    }

    private static BookProcessingConfig? DeserializeBookConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<BookProcessingConfig>(json, JsonOptions); }
        catch { return null; }
    }

    private static BookshelfBookDto ToBookDto(
        KnowledgeBaseDefinition kb,
        KnowledgeBaseDocumentRecord doc,
        int vectorCount,
        int graphNodeCount)
    {
        var overrideCfg = DeserializeBookConfig(doc.BookConfigJson);
        var hasOverride = !string.IsNullOrWhiteSpace(doc.ChunkingSpecId) || overrideCfg != null;

        var effective = new BookProcessingConfig(
            ChunkingSpecId: overrideCfg?.ChunkingSpecId ?? doc.ChunkingSpecId ?? kb.ChunkingSpecId,
            InlineMaxTokens: overrideCfg?.InlineMaxTokens,
            InlineMinTokens: overrideCfg?.InlineMinTokens,
            InlineOverlapTokens: overrideCfg?.InlineOverlapTokens,
            InlineStrategyType: overrideCfg?.InlineStrategyType,
            EnableOcr: overrideCfg?.EnableOcr ?? false,
            StartPage: overrideCfg?.StartPage,
            MaxPages: overrideCfg?.MaxPages,
            GraphStrategy: overrideCfg?.GraphStrategy ?? "auto",
            GraphTier: overrideCfg?.GraphTier ?? "auto");

        var embStatus = doc.EmbeddingStatus;
        if (string.IsNullOrWhiteSpace(embStatus))
        {
            embStatus = kb.IsPureLexical ? "NotRequired"
                : (doc.ChunkCount == 0 ? "None" : (vectorCount >= doc.ChunkCount ? "Ready" : (vectorCount > 0 ? "Degraded" : "Pending")));
        }

        var graphStatus = doc.GraphStatus;
        if (string.IsNullOrWhiteSpace(graphStatus))
            graphStatus = graphNodeCount > 0 ? "Ready" : "None";

        return new BookshelfBookDto(
            Id: doc.Id,
            ShelfId: kb.Id,
            ConnectorId: doc.ConnectorId,
            FileName: doc.FileName,
            SourceKey: doc.SourceKey,
            Title: doc.Title,
            FileSizeBytes: doc.FileSizeBytes,
            ContentHash: doc.ContentHash,
            DocumentVersion: doc.DocumentVersion,
            ParseStatus: doc.ParseStatus ?? (doc.ChunkCount > 0 ? "Success" : "Uploaded"),
            DiagnosticMessage: doc.DiagnosticMessage,
            ChunkCount: doc.ChunkCount,
            VectorCount: vectorCount,
            EmbeddingStatus: embStatus,
            GraphNodeCount: graphNodeCount,
            GraphStatus: graphStatus,
            HasConfigOverride: hasOverride,
            EffectiveConfig: effective,
            OverrideConfig: overrideCfg,
            CreatedAt: doc.CreatedAt,
            UpdatedAt: doc.UpdatedAt);
    }
}
