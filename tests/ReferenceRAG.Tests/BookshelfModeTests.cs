using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.ModelManagement.Adapters;
using ReferenceRAG.Core.Features.ModelManagement.Runtime;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class BookshelfModeTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _catalogDb;
    private readonly CatalogStore _catalog;
    private readonly KnowledgeBaseStorageManager _storage;
    private readonly ConfigManager _configManager;
    private readonly KnowledgeBaseService _kbService;
    private readonly BookshelfService _bookshelfService;

    public BookshelfModeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "refrg_bookshelf_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);

        var cfg = new ObsidianRagConfig
        {
            DataPath = _tempRoot,
            Indexing = new IndexingConfig { EmbeddingEnabled = true },
            Bookshelf = new BookshelfConfig { MaxUploadBytes = 200L * 1024 * 1024 }
        };
        _configManager = new ConfigManager(cfg, Path.Combine(_tempRoot, "config.json"));
        _configManager.Save(cfg);

        _catalogDb = Path.Combine(_tempRoot, "system", "catalog.db");
        _catalog = new CatalogStore(_catalogDb, NullLogger<CatalogStore>.Instance);
        _storage = new KnowledgeBaseStorageManager(_tempRoot, NullLogger<KnowledgeBaseStorageManager>.Instance);
        _kbService = new KnowledgeBaseService(_catalog, _storage, configManager: _configManager);
        _bookshelfService = new BookshelfService(_catalog, _storage, _kbService, configManager: _configManager);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task ShadowSwapAndRollback_ReconcileBookEmbeddingStatus()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(
            "重建书架", EmbeddingSpecId: "minilm-default", ChunkingSpecId: "spec_chunk_default"));
        var bytes = Encoding.UTF8.GetBytes("用于验证影子表切换和向量代次回滚的正文。");
        var upload = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(bytes), "swap.md", bytes.Length);
        var id = upload.Book.Id;
        var chunks = await _bookshelfService.ChunkBookAsync(shelf.Id, id);
        Assert.True(chunks.ChunkCount > 0);
        await using var lease = await _storage.AcquireLeaseAsync(shelf.Id, StorageAccess.ReadWrite, CancellationToken.None);
        var store = lease.Store;
        await store.UpdateDocumentProcessingStatusAsync(id, embeddingStatus: "Failed", diagnosticMessage: "向量化失败: timeout");
        var longText = new string('易', 600);
        await store.CreateChunkAsync(id, longText);
        await store.CreateChunkAsync(id, new string('道', 600), embeddingText: "自定义嵌入文本");
        Task<IReadOnlyList<float[]>> Embed(IReadOnlyList<string> texts)
        {
            Assert.Contains(longText, texts);
            Assert.Contains("自定义嵌入文本", texts);
            return Task.FromResult<IReadOnlyList<float[]>>(texts.Select(_ => new float[] { 1, 0 }).ToArray());
        }

        await store.ExecuteShadowModelReindexAsync(Embed, "swap-one", 2);
        var ready = await store.GetDocumentByIdAsync(id);
        Assert.Equal("Ready", ready!.EmbeddingStatus);
        Assert.Null(ready.DiagnosticMessage);

        await store.ExecuteShadowModelReindexAsync(Embed, "swap-two", 2);
        await store.UpdateDocumentProcessingStatusAsync(id, embeddingStatus: "Pending", diagnosticMessage: "解析提示");
        await store.RollbackVectorGenerationAsync();
        var restored = await store.GetDocumentByIdAsync(id);
        Assert.Equal("Ready", restored!.EmbeddingStatus);
        Assert.Equal("解析提示", restored.DiagnosticMessage);
    }

    [Fact]
    public async Task CreateBookshelf_SetsKindAndLockedManagedConnector_AndBlocksConnectorMutations()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(
            Name: "测试书架",
            Description: "验证不可编辑锁定源",
            EmbeddingSpecId: "spec_lexical_only",
            ChunkingSpecId: "spec_chunk_lexical_paragraph"));

        Assert.Equal("Bookshelf", shelf.Kind);
        Assert.True(shelf.IsManaged);
        Assert.True(Directory.Exists(shelf.LockedRootPath));

        var kb = await _catalog.GetKnowledgeBaseAsync(shelf.Id);
        Assert.NotNull(kb);
        Assert.True(kb!.IsBookshelf);

        var connectors = await _catalog.GetConnectorsByKnowledgeBaseAsync(shelf.Id);
        var managed = Assert.Single(connectors);
        Assert.True(managed.IsManaged);

        // AC-2: 禁止手动新增/修改/重绑/删除连接器
        await Assert.ThrowsAsync<KnowledgeBaseForbiddenOperationException>(() =>
            _kbService.AddConnectorAsync(shelf.Id, "Folder", _tempRoot));
        await Assert.ThrowsAsync<KnowledgeBaseForbiddenOperationException>(() =>
            _kbService.EnsureConnectorAsync(shelf.Id, "Folder", _tempRoot));
        await Assert.ThrowsAsync<KnowledgeBaseForbiddenOperationException>(() =>
            _kbService.UpdateConnectorAsync(shelf.Id, managed.Id, new UpdateConnectorRequest(TargetPath: _tempRoot)));
        await Assert.ThrowsAsync<KnowledgeBaseForbiddenOperationException>(() =>
            _kbService.RebindConnectorAsync(shelf.Id, managed.Id, _tempRoot));
        await Assert.ThrowsAsync<KnowledgeBaseForbiddenOperationException>(() =>
            _kbService.DeleteConnectorAsync(shelf.Id, managed.Id));

        // AC-2: 对账报告不将托管书架连接器误判为外部源问题
        var report = await _kbService.ReconcileAsync();
        Assert.DoesNotContain(report.Issues, i => i.KnowledgeBaseId == shelf.Id);
    }

    [Fact]
    public async Task ManagedBookshelfPathGuard_BlocksDirectMutationsAndBadNames()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest("路径守卫书架", EmbeddingSpecId: "spec_lexical_only"));
        var targetFile = Path.Combine(shelf.LockedRootPath, "secret.md");

        Assert.True(ManagedBookshelfPathGuard.IsProtectedManagedPath(_tempRoot, shelf.LockedRootPath));
        Assert.True(ManagedBookshelfPathGuard.IsProtectedManagedPath(_tempRoot, targetFile));
        Assert.True(ManagedBookshelfPathGuard.IsProtectedManagedPath(_tempRoot, Path.Combine(_tempRoot, "kbs", shelf.Id)));
        Assert.False(ManagedBookshelfPathGuard.IsProtectedManagedPath(_tempRoot, Path.Combine(_tempRoot, "other_dir", "note.md")));

        // 路径穿越 / 隐藏文件 / 非法扩展名 / 伪装 PDF 魔数
        Assert.Throws<ArgumentException>(() => ManagedBookshelfPathGuard.SanitizeAndValidateFileName("../evil.md"));
        Assert.Throws<ArgumentException>(() => ManagedBookshelfPathGuard.SanitizeAndValidateFileName("sub/book.pdf"));
        Assert.Throws<ArgumentException>(() => ManagedBookshelfPathGuard.SanitizeAndValidateFileName(".hidden.txt"));
        Assert.Throws<ArgumentException>(() => ManagedBookshelfPathGuard.SanitizeAndValidateFileName("virus.exe"));
        Assert.Throws<ArgumentException>(() => ManagedBookshelfPathGuard.ValidateFileMagic("fake.pdf", Encoding.ASCII.GetBytes("MZ\x90\x00\x03\x00")));
    }

    [Fact]
    public async Task UploadConflictPolicy_PromptRenameReplace_AndDoubleDelete()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest("冲突策略书架", EmbeddingSpecId: "spec_lexical_only"));
        byte[] content1 = Encoding.UTF8.GetBytes("# 第一版\n\n这是设计模式的第一版测试内容。");
        byte[] content2 = Encoding.UTF8.GetBytes("# 第二版\n\n这是观察者模式的第二版测试内容。");

        // 首次上传成功
        var first = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(content1), "design.md", content1.Length);
        Assert.Equal("uploaded", first.ActionTaken);
        Assert.True(File.Exists(Path.Combine(shelf.LockedRootPath, "design.md")));

        // 同名默认 prompt 抛冲突异常，携带建议名
        var conflict = await Assert.ThrowsAsync<BookshelfFileConflictException>(() =>
            _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(content2), "design.md", content2.Length, conflictPolicy: "prompt"));
        Assert.Equal("design.md", conflict.FileName);
        Assert.Equal(first.Book.Id, conflict.ExistingBookId);
        Assert.Contains("design (1).md", conflict.SuggestedFileName);

        // 选择 rename 共存
        var renamed = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(content2), "design.md", content2.Length, conflictPolicy: "rename");
        Assert.Equal("renamed", renamed.ActionTaken);
        Assert.Equal("design (1).md", renamed.Book.FileName);
        Assert.True(File.Exists(Path.Combine(shelf.LockedRootPath, "design (1).md")));

        // 选择 replace 覆盖替换
        var replaced = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(content2), "design.md", content2.Length, conflictPolicy: "replace");
        Assert.Equal("replaced", replaced.ActionTaken);
        Assert.Equal("design.md", replaced.Book.FileName);
        Assert.Equal(await File.ReadAllTextAsync(Path.Combine(shelf.LockedRootPath, "design.md")), Encoding.UTF8.GetString(content2));

        // 双删（DB + 物理文件）
        var deleted = await _bookshelfService.DeleteBookAsync(shelf.Id, renamed.Book.Id);
        Assert.True(deleted);
        Assert.False(File.Exists(Path.Combine(shelf.LockedRootPath, "design (1).md")));
        Assert.Null(await _bookshelfService.GetBookAsync(shelf.Id, renamed.Book.Id));
        Assert.NotNull(await _bookshelfService.GetBookAsync(shelf.Id, replaced.Book.Id));
    }

    [Fact]
    public async Task SingleBook_ConfigOverride_RejectsEmbeddingModelSwitch_AndSupportsChunkAndGraph()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(
            "单书闭环书架",
            EmbeddingSpecId: "spec_lexical_only",
            ChunkingSpecId: "spec_chunk_lexical_paragraph"));

        var bookText = "# 第一章 令狐冲\n\n令狐冲在华山派师从岳不群，后来在思过崖遇到风清扬学会独孤九剑。\n\n# 第二章 黑木崖\n\n任盈盈与令狐冲前往黑木崖挑战东方不败。\n";
        var bytes = Encoding.UTF8.GetBytes(bookText);
        var uploaded = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(bytes), "xiaoao.md", bytes.Length);
        var bookId = uploaded.Book.Id;

        // AC-9: 禁止单书切换 Embedding 模型
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _bookshelfService.UpdateBookConfigAsync(shelf.Id, bookId, new UpdateBookConfigRequest(EmbeddingSpecId: "bge-m3-default")));

        // 保存单书切片覆写
        var updated = await _bookshelfService.UpdateBookConfigAsync(shelf.Id, bookId, new UpdateBookConfigRequest(
            ChunkingSpecId: "spec_chunk_precision_dense",
            InlineMaxTokens: 128,
            InlineOverlapTokens: 16,
            GraphStrategy: "auto",
            GraphTier: "standard"));
        Assert.True(updated.HasConfigOverride);
        Assert.Equal("spec_chunk_precision_dense", updated.EffectiveConfig.ChunkingSpecId);

        // 快速切片
        var chunkRes = await _bookshelfService.ChunkBookAsync(shelf.Id, bookId);
        Assert.True(chunkRes.ChunkCount > 0);
        Assert.Equal("Success", chunkRes.ParseStatus);
        Assert.Equal("NotRequired", chunkRes.EmbeddingStatus);

        // 上传另一本书，验证单书图谱不影响他书
        var bookBBytes = Encoding.UTF8.GetBytes("# 射雕英雄传\n\n郭靖与黄蓉在大漠相遇，学习降龙十八掌。\n");
        var bookB = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(bookBBytes), "shediao.md", bookBBytes.Length);
        await _bookshelfService.ChunkBookAsync(shelf.Id, bookB.Book.Id);
        var graphB = await _bookshelfService.BuildBookGraphAsync(shelf.Id, bookB.Book.Id);
        Assert.Equal("Ready", graphB.Status);
        Assert.True(graphB.NodeCount > 0);

        // 再对书 A 生成图谱，验证书 B 的图谱节点未被清空
        var graphA = await _bookshelfService.BuildBookGraphAsync(shelf.Id, bookId);
        Assert.Equal("Ready", graphA.Status);
        Assert.True(graphA.NodeCount > 0);

        var verifyB = await _bookshelfService.VerifyBookAsync(shelf.Id, bookB.Book.Id);
        Assert.True(verifyB.GraphNodeCount > 0);
        Assert.True(verifyB.IsSearchReady);

        // 验证单书恢复书架默认配置
        var reset = await _bookshelfService.UpdateBookConfigAsync(shelf.Id, bookId, new UpdateBookConfigRequest(ResetToShelfDefault: true));
        Assert.False(reset.HasConfigOverride);
        Assert.Equal("spec_chunk_lexical_paragraph", reset.EffectiveConfig.ChunkingSpecId);
    }

    [Fact]
    public async Task SingleBook_Embed_UsesModelRouterAndReportsDegradedOnFailure()
    {
        var mockAdapter = new Mock<IEmbeddingBackendAdapter>();
        mockAdapter.Setup(a => a.EncodeBatchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> texts, string? _, CancellationToken _) =>
                texts.Select(_ => new float[] { 0.1f, 0.2f, 0.3f, 0.4f }).ToArray());

        var mockRouter = new Mock<IModelRouter>();
        mockRouter.Setup(r => r.AcquireLeaseAsync<IEmbeddingBackendAdapter>(
                It.IsAny<ModelSelection>(), It.IsAny<WorkloadContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FakeModelLease<IEmbeddingBackendAdapter>(mockAdapter.Object));

        var svc = new BookshelfService(_catalog, _storage, _kbService, configManager: _configManager, modelRouter: mockRouter.Object);
        var shelf = await svc.CreateBookshelfAsync(new CreateBookshelfRequest(
            "向量书架",
            EmbeddingSpecId: "minilm-default",
            ChunkingSpecId: "spec_chunk_default"));

        var bytes = Encoding.UTF8.GetBytes("# 向量测试\n\n这是一段用于验证单书向量化与覆盖率计算的测试正文。");
        var uploaded = await svc.UploadBookAsync(shelf.Id, new MemoryStream(bytes), "vec.md", bytes.Length);
        var chunkRes = await svc.ChunkBookAsync(shelf.Id, uploaded.Book.Id);
        Assert.Equal("Pending", chunkRes.EmbeddingStatus);

        var embedRes = await svc.EmbedBookAsync(shelf.Id, uploaded.Book.Id);
        Assert.Equal("Ready", embedRes.Status);
        Assert.Equal(chunkRes.ChunkCount, embedRes.EmbeddedChunks);

        var verify = await svc.VerifyBookAsync(shelf.Id, uploaded.Book.Id);
        Assert.Equal(1.0, verify.VectorCoverageRatio);
        Assert.True(verify.IsSearchReady);

        // 模拟模型异常时显式返回 Failed 而非静默吞异常
        mockRouter.Setup(r => r.AcquireLeaseAsync<IEmbeddingBackendAdapter>(
                It.IsAny<ModelSelection>(), It.IsAny<WorkloadContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("模拟推理服务不可用"));

        var failEmbed = await svc.EmbedBookAsync(shelf.Id, uploaded.Book.Id);
        Assert.Equal("Failed", failEmbed.Status);
        Assert.Contains("模拟推理服务不可用", failEmbed.Warning);
    }

    [Fact]
    public async Task Bookshelf_Templates_CreateWithPresetDefaults()
    {
        Assert.Contains(_bookshelfService.Templates, t => t.Id == "pure_lexical");
        Assert.Contains(_bookshelfService.Templates, t => t.Id == "standard_hybrid");
        Assert.Contains(_bookshelfService.Templates, t => t.Id == "precision_dense");
        Assert.Contains(_bookshelfService.Templates, t => t.Id == "long_book_fast");

        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(
            Name: "模板纯词法书架",
            TemplateId: "pure_lexical"));
        Assert.Equal("spec_lexical_only", shelf.EmbeddingSpecId);
        Assert.Equal("spec_chunk_lexical_paragraph", shelf.ChunkingSpecId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(Name: "无效模板", TemplateId: "no_such_template")));
    }

    [Fact]
    public async Task Bookshelf_DisabledFlag_BlocksWritesButAllowsReads()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(
            Name: "降级测试书架",
            EmbeddingSpecId: "spec_lexical_only"));

        var cfg = _configManager.Load();
        cfg.Bookshelf.Enabled = false;
        _configManager.Save(cfg);

        try
        {
            Assert.False(_bookshelfService.IsEnabled);
            // 只读仍可用
            var list = await _bookshelfService.ListBookshelvesAsync();
            Assert.Contains(list, s => s.Id == shelf.Id);
            // 写入与处理均被 BookshelfDisabledException 拦截
            await Assert.ThrowsAsync<BookshelfDisabledException>(() =>
                _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest("应被阻止")));
            var bytes = Encoding.UTF8.GetBytes("test");
            await Assert.ThrowsAsync<BookshelfDisabledException>(() =>
                _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(bytes), "a.md", bytes.Length));
            await Assert.ThrowsAsync<BookshelfDisabledException>(() =>
                _bookshelfService.DeleteBookshelfAsync(shelf.Id));
        }
        finally
        {
            cfg.Bookshelf.Enabled = true;
            _configManager.Save(cfg);
        }
    }

    [Fact]
    public async Task SingleBook_CompareBookRetrieval_ReturnsOverlapAndRank()
    {
        var shelf = await _bookshelfService.CreateBookshelfAsync(new CreateBookshelfRequest(
            Name: "对比基准书架",
            EmbeddingSpecId: "spec_lexical_only"));
        var bytes = Encoding.UTF8.GetBytes("# 对比文档\n\n对比测试正文内容。");
        var uploaded = await _bookshelfService.UploadBookAsync(shelf.Id, new MemoryStream(bytes), "cmp.md", bytes.Length);
        var bookId = uploaded.Book.Id;

        var hitBook = new KnowledgeEvidenceHit(
            new CitationRef(shelf.Id, bookId, "chunk_target_1", 1, "sha"),
            "cmp.md", "cmp.md", 1, 5, "命中片段 A", 0.9, ["lexical"], shelf.Id);
        var hitOther = new KnowledgeEvidenceHit(
            new CitationRef(shelf.Id, "other_doc", "chunk_other_1", 1, "sha2"),
            "other.md", "other.md", 1, 5, "其他书籍命中", 0.95, ["lexical"], shelf.Id);

        var mockSearch = new Mock<IKnowledgeBaseSearchService>();
        mockSearch.Setup(s => s.SearchAsync(
                It.Is<KnowledgeBaseSearchRequest>(r => r.DocumentIds != null && r.DocumentIds.Contains(bookId)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KnowledgeBaseSearchResponse("matched", "complete", "auto", [hitBook], [], ElapsedMs: 12));
        mockSearch.Setup(s => s.SearchAsync(
                It.Is<KnowledgeBaseSearchRequest>(r => r.DocumentIds == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KnowledgeBaseSearchResponse("matched", "complete", "auto", [hitOther, hitBook], [], ElapsedMs: 18));

        var svc = new BookshelfService(_catalog, _storage, _kbService, configManager: _configManager, searchService: mockSearch.Object);
        var cmp = await svc.CompareBookRetrievalAsync(shelf.Id, bookId, new BookCompareRequest("测试", TopK: 5, Mode: "auto"));

        Assert.Equal(1, cmp.BookHitCount);
        Assert.Equal(2, cmp.ShelfHitCount);
        Assert.Equal(1, cmp.OverlapChunkCount);
        Assert.Equal(2, cmp.TargetBookRankInShelf);
        Assert.Equal(12, cmp.BookElapsedMs);
        Assert.Equal(18, cmp.ShelfElapsedMs);
    }

    [Fact]
    public async Task SingleBook_EmbedsAndVerifiesBeyondFirstPage()
    {
        var mockAdapter = new Mock<IEmbeddingBackendAdapter>();
        mockAdapter.Setup(a => a.EncodeBatchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> texts, string? _, CancellationToken _) =>
                texts.Select(_ => new float[] { 0.1f, 0.2f, 0.3f, 0.4f }).ToArray());

        var mockRouter = new Mock<IModelRouter>();
        mockRouter.Setup(r => r.AcquireLeaseAsync<IEmbeddingBackendAdapter>(
                It.IsAny<ModelSelection>(), It.IsAny<WorkloadContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FakeModelLease<IEmbeddingBackendAdapter>(mockAdapter.Object));

        var svc = new BookshelfService(_catalog, _storage, _kbService, configManager: _configManager, modelRouter: mockRouter.Object);
        var shelf = await svc.CreateBookshelfAsync(new CreateBookshelfRequest(
            "向量书架",
            EmbeddingSpecId: "minilm-default",
            ChunkingSpecId: "spec_chunk_default"));

        var bytes = Encoding.UTF8.GetBytes("# 向量测试\n\n这是一段用于验证单书向量化与覆盖率计算的测试正文。");
        var uploaded = await svc.UploadBookAsync(shelf.Id, new MemoryStream(bytes), "vec.md", bytes.Length);
        var tokens = 0;
        await using (var lease = await _storage.AcquireLeaseAsync(shelf.Id, StorageAccess.ReadWrite))
        {
            for (var i = 1; i <= 201; i++)
            {
                var chunk = await lease.Store.CreateChunkAsync(uploaded.Book.Id, $"正文第{i}段");
                tokens += chunk.TokenCount;
            }
            Assert.Contains("正文第201段", await lease.Store.GetDocumentTextForGraphAsync(uploaded.Book.Id));
        }

        var embed = await svc.EmbedBookAsync(shelf.Id, uploaded.Book.Id);
        Assert.Equal("Ready", embed.Status);
        Assert.Equal(201, embed.EmbeddedChunks);
        var verify = await svc.VerifyBookAsync(shelf.Id, uploaded.Book.Id);
        Assert.Equal(201, verify.TotalChunks);
        Assert.Equal(tokens, verify.TotalTokens);
        Assert.Equal(tokens / 201, verify.AvgTokensPerChunk);
        Assert.Equal(8, verify.SampleChunks.Count);
        Assert.Equal(1.0, verify.VectorCoverageRatio);
    }

    private sealed class FakeModelLease<T> : IModelLease<T> where T : class
    {
        public T Client { get; }
        public ModelExecutionIdentity Identity => new("mock", "mock", "mock", "mock", "cpu");
        public FakeModelLease(T client) { Client = client; }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
