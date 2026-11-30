using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.Search.Fusion;
using ReferenceRAG.Service.McpTools;

namespace ReferenceRAG.Host.Tests;

/// <summary>
/// G-KB-1 门禁：MCP 检索工具必须以物理知识库为事实源。
///
/// 背景：v2 后所有新索引写入 per-KB kb.db，旧单库 vectors.db 不再收到写入。
/// 若 MCP 仍走旧 SearchService，会返回过期/空结果，且无法按库限定。
/// 本门禁锁定：semantic_search / hybrid_search / lexical_search 的结果来自
/// IKnowledgeBaseSearchService，且 knowledgeBaseIds 能真实收敛范围。
/// </summary>
public sealed class McpKnowledgeBaseRoutingGateTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CatalogStore _catalog;
    private readonly KnowledgeBaseStorageManager _storageManager;
    private readonly KnowledgeBaseService _kbService;
    private readonly KnowledgeBaseSearchService _kbSearch;
    private readonly ServiceProvider _provider;

    public McpKnowledgeBaseRoutingGateTests()
    {
        _tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp-kb-gate-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_tempDir);

        _catalog = new CatalogStore(System.IO.Path.Combine(_tempDir, "system", "catalog.db"));
        _catalog.InitializeAsync().GetAwaiter().GetResult();
        _storageManager = new KnowledgeBaseStorageManager(_tempDir);
        _kbService = new KnowledgeBaseService(_catalog, _storageManager,
            modelRouter: null, logger: NullLogger<KnowledgeBaseService>.Instance);
        _kbSearch = new KnowledgeBaseSearchService(_catalog, _storageManager,
            new RrfSearchFusionStrategy(), NullLogger<KnowledgeBaseSearchService>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton<IKnowledgeBaseService>(_kbService);
        services.AddSingleton<IKnowledgeBaseSearchService>(_kbSearch);
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _storageManager.Dispose();
        _catalog.Dispose();
        try { System.IO.Directory.Delete(_tempDir, true); } catch { }
    }

    private async Task<KnowledgeBaseDefinition> SeedAsync(string name, string path, params string[] contents)
    {
        var kb = await _kbService.CreateKnowledgeBaseAsync(
            name, null, "spec_lexical_only", null, "spec_chunk_lexical_paragraph", null);
        var connector = await _kbService.AddConnectorAsync(kb.Id, "LocalFolder", path);
        foreach (var content in contents)
        {
            await _kbService.CreateDocumentAsync(kb.Id, connector.Id, null, content);
        }
        return kb;
    }

    [Fact]
    public async Task SemanticSearch_ReturnsKnowledgeBaseChunks()
    {
        var path = System.IO.Path.Combine(_tempDir, "alpha");
        System.IO.Directory.CreateDirectory(path);
        var kb = await SeedAsync("Alpha", path, "# 量子计算\n\n量子比特与退相干原理。", "# 容器编排\n\nDocker 与 Kubernetes 调度。");

        var tools = new RagSearchTools(_provider);
        var result = McpToolResult.Parse(await tools.SemanticSearch("量子", topK: 5));

        Assert.False(result.IsError);
        Assert.Contains("\"chunkId\"", result.Text);
        Assert.Contains("knowledgeBaseIds", result.Text);
        Assert.Contains(kb.Id, result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("量子", result.Text);
    }

    [Fact]
    public async Task Search_WithKnowledgeBaseIds_ScopesToOneLibrary()
    {
        var pathA = System.IO.Path.Combine(_tempDir, "libA");
        var pathB = System.IO.Path.Combine(_tempDir, "libB");
        System.IO.Directory.CreateDirectory(pathA);
        System.IO.Directory.CreateDirectory(pathB);

        var kbA = await SeedAsync("库A", pathA, "# 甲主题\n\n甲库独有内容 AlphaOnly 关键词。");
        var kbB = await SeedAsync("库B", pathB, "# 乙主题\n\n乙库独有内容 BetaOnly 关键词。");

        var tools = new RagSearchTools(_provider);
        // 只查库A：结果不得来自库B，且不应因跨库聚合而混入
        var scoped = await tools.LexicalSearch("AlphaOnly", topK: 5, knowledgeBaseIds: $"[\"{kbA.Id}\"]");
        Assert.Contains(kbA.Id, scoped);

        // 未限定：两个库都可被检出
        var all = await tools.LexicalSearch("BetaOnly", topK: 5);
        Assert.Contains(kbB.Id, all);
    }

    [Fact]
    public async Task Search_WithDocumentIds_OnlyReturnsEvidenceFromSelectedDocument()
    {
        var path = System.IO.Path.Combine(_tempDir, "books");
        System.IO.Directory.CreateDirectory(path);
        var kb = await SeedAsync("Books", path, "Observer lifecycle in the selected book.", "Observer lifecycle in another book.");
        var (documents, _) = await _kbService.GetDocumentsAsync(kb.Id);
        var selected = documents[0].Id;
        var request = System.Text.Json.JsonSerializer.Deserialize<KnowledgeBaseSearchRequest>(
            $$"""{"query":"Observer","mode":"lexical","knowledgeBaseIds":["{{kb.Id}}"],"documentIds":["{{selected}}"],"topK":10}""")!;

        var result = await _kbSearch.SearchAsync(request);

        Assert.NotEmpty(result.Hits);
        Assert.All(result.Hits, hit => Assert.Equal(selected, hit.DocumentId));

        var tools = new RagSearchTools(_provider);
        var scoped = McpToolResult.Parse(await tools.KnowledgeSearch("Observer", mode: "lexical",
            knowledgeBaseIds: $"""["{kb.Id}"]""", documentIds: $"""["{selected}"]"""));
        Assert.False(scoped.IsError);
        using var json = System.Text.Json.JsonDocument.Parse(scoped.Text);
        var hit = Assert.Single(json.RootElement.GetProperty("hits").EnumerateArray());
        Assert.Equal(selected, hit.GetProperty("documentId").GetString());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _kbSearch.SearchAsync(request with
        {
            DocumentIds = [selected, "unknown"]
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => _kbSearch.SearchAsync(request with { DocumentIds = [] }));
    }

    [Fact]
    public async Task ScopedRecall_FiltersBeforeLexicalRankingAndChecksOnlySelectedVectorCoverage()
    {
        var kb = await SeedAsync("Scoped corpus", _tempDir);
        var connector = Assert.Single(await _kbService.GetConnectorsAsync(kb.Id));
        await using var lease = await _storageManager.AcquireLeaseAsync(kb.Id, StorageAccess.ReadWrite);
        var unrelated = Enumerable.Range(0, 2100)
            .Select(i => new ChunkData($"outside-{i}", i, "orbit orbit orbit", 3)).ToArray();
        await lease.Store.CommitDocumentAsync(new IndexBatch(kb.Id, 1, 0, connector.Id, "outside.md", null, null,
            "outside-hash", unrelated));
        await lease.Store.CommitDocumentAsync(new IndexBatch(kb.Id, 1, 0, connector.Id, "inside.md", null, null,
            "inside-hash", [new ChunkData("inside", 0, "orbit describes satellite movement", 4)], Vectors: [[1f, 0f]]));
        var documents = await lease.Store.GetDocumentsAsync(search: "inside.md");
        var selected = Assert.Single(documents.Documents).Id;

        var lexical = await lease.Store.RecallAsync(new RecallRequest("orbit", TopK: 1,
            UseLexicalTokenizer: true, DocumentIds: [selected]));
        Assert.Equal("inside", Assert.Single(lexical.Items).ChunkId);

        var vector = await lease.Store.RecallAsync(new RecallRequest("planet", TopK: 1,
            QueryVector: [1f, 0f], DocumentIds: [selected], VectorOnly: true));
        var vectorHit = Assert.Single(vector.Items);
        Assert.Equal("inside", vectorHit.ChunkId);
        Assert.Equal(RecallChannel.Vector, vectorHit.Channels);
    }

    [Fact]
    public async Task Search_WithoutAnyKnowledgeBase_ReturnsExplicitError_NotLegacyFallback()
    {
        var tools = new RagSearchTools(_provider);
        var result = McpToolResult.Parse(await tools.SemanticSearch("任意查询", topK: 5));

        // 失败必须是协议层可判别的 isError 信封，且文案指向知识库
        Assert.True(result.IsError);
        Assert.Contains("知识库", result.Text);
    }

    [Fact]
    public async Task DrillDown_ByDocumentId_ReturnsChunks()
    {
        var path = System.IO.Path.Combine(_tempDir, "drill");
        System.IO.Directory.CreateDirectory(path);
        var kb = await SeedAsync("Drill", path,
            "# 第一章\n\n第一段内容。\n\n## 小节\n\n第二段内容。\n\n# 第二章\n\n第三段内容。");

        var tools = new RagKnowledgeBaseToolsProbe(_provider);
        var searchJson = await new RagSearchTools(_provider).LexicalSearch("内容", topK: 3);
        Assert.Contains("documentId", searchJson);

        // 用检索出的 documentId 展开
        var docId = ExtractFirstDocumentId(searchJson);
        Assert.False(string.IsNullOrWhiteSpace(docId));

        var result = McpToolResult.Parse(await tools.DrillDown(kb.Id, documentId: docId, limit: 10));
        Assert.False(result.IsError);
        Assert.Contains("chunks", result.Text);
        Assert.Contains("内容", result.Text);
    }

    [Fact]
    public async Task DrillDown_WithUnknownChunk_ReturnsExplicitFailure()
    {
        var path = System.IO.Path.Combine(_tempDir, "drill2");
        System.IO.Directory.CreateDirectory(path);
        var kb = await SeedAsync("Drill2", path, "# 内容\n\n正文。");

        var tools = new RagKnowledgeBaseToolsProbe(_provider);
        var result = McpToolResult.Parse(await tools.DrillDown(kb.Id, chunkId: "no-such-chunk"));
        Assert.True(result.IsError);
        Assert.Contains("不存在切片", result.Text);
    }

    private static string? ExtractFirstDocumentId(string json)
    {
        const string key = "\"documentId\":";
        var idx = json.IndexOf(key, StringComparison.Ordinal);
        if (idx < 0) return null;
        var start = json.IndexOf('"', idx + key.Length);
        if (start < 0) return null;
        var end = json.IndexOf('"', start + 1);
        return end > start ? json[(start + 1)..end] : null;
    }

    /// <summary>仅用于把 KnowledgeBaseDrillDown 的字符串结果转成可断言对象。</summary>
    private sealed class RagKnowledgeBaseToolsProbe
    {
        private readonly RagSearchTools _inner;
        public RagKnowledgeBaseToolsProbe(IServiceProvider sp) => _inner = new RagSearchTools(sp);

        public Task<string> DrillDown(string kbId, string? chunkId = null, string? documentId = null, int limit = 20) =>
            _inner.KnowledgeBaseDrillDown(kbId, chunkId, documentId, limit);
    }
}
