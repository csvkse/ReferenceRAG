using Microsoft.Extensions.Logging.Abstractions;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Storage;

namespace ReferenceRAG.Tests;

public sealed class GraphEntitySummaryTests : IDisposable
{
    private readonly string _tempDir;

    public GraphEntitySummaryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rag_hover_summary_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* ignore cleanup lock */ }
    }

    [Fact]
    public async Task SqliteKnowledgeBaseStore_EntitySummaryAndBatch_ReturnExactCountsAndRelatedEntities()
    {
        var dbPath = Path.Combine(_tempDir, "kb.db");
        using var store = new SqliteKnowledgeBaseStore("kb-test", dbPath, NullLogger<SqliteKnowledgeBaseStore>.Instance);
        await store.InitializeAsync();

        var doc1 = new GraphNode { Id = "doc1.md", Title = "doc1.md", Type = "document" };
        var doc2 = new GraphNode { Id = "doc2.md", Title = "doc2.md", Type = "document" };
        var h1 = new GraphNode { Id = "doc1.md#ch1", Title = "第一章", Type = "heading" };
        var mountain = new GraphNode { Id = "location:大山", Title = "大山", Type = "location" };
        var dali = new GraphNode { Id = "location:大理", Title = "大理", Type = "location" };
        var duanyu = new GraphNode { Id = "person:段誉", Title = "段誉", Type = "person" };

        foreach (var node in new[] { doc1, doc2, h1, mountain, dali, duanyu })
            await store.UpsertNodeAsync(node);
        await store.UpsertEdgesAsync(new[]
        {
            new GraphEdge { FromId = "doc1.md", ToId = "location:大山", Type = "mentions" },
            new GraphEdge { FromId = "doc2.md", ToId = "location:大山", Type = "mentions" },
            new GraphEdge { FromId = "doc1.md#ch1", ToId = "location:大山", Type = "mentions" },
            new GraphEdge { FromId = "location:大山", ToId = "location:大理", Type = "related" },
            new GraphEdge { FromId = "person:段誉", ToId = "location:大山", Type = "related" }
        });

        var summary = await store.GetEntitySummaryAsync(null, "大山", relatedLimit: 6);
        Assert.NotNull(summary);
        Assert.Equal("location:大山", summary!.NodeId);
        Assert.Equal(2, summary.DocCount);
        Assert.Equal(1, summary.ChapterCount);
        Assert.Equal(2, summary.RelatedEntities.Count);
        Assert.Contains(summary.RelatedEntities, r => r.Name == "大理");
        Assert.Contains(summary.RelatedEntities, r => r.Name == "段誉");

        var batch = await store.GetEntitySummariesBatchAsync(new[] { "location:大山", "person:段誉" }, relatedLimit: 6);
        Assert.Equal(2, batch.Count);
        Assert.Equal(2, batch["location:大山"].DocCount);
        Assert.Contains(batch["person:段誉"].RelatedEntities, r => r.Name == "大山");

        var neighbors = await store.GetNeighborsAsync("location:大山", depth: 1);
        Assert.Equal(6, neighbors.Nodes.Count);
    }

    [Fact]
    public async Task SqliteGraphStore_EntitySummary_WorksWithTitleIndexAndBatchNeighbors()
    {
        var dbPath = Path.Combine(_tempDir, "legacy.db");
        using var store = new SqliteGraphStore(dbPath);

        await store.UpsertNodeAsync(new GraphNode { Id = "a.md", Title = "a.md", Type = "document" });
        await store.UpsertNodeAsync(new GraphNode { Id = "entity:大山", Title = "大山", Type = "location" });
        await store.UpsertNodeAsync(new GraphNode { Id = "entity:无量山", Title = "无量山", Type = "location" });
        await store.UpsertEdgesAsync(new[]
        {
            new GraphEdge { FromId = "a.md", ToId = "entity:大山", Type = "mentions" },
            new GraphEdge { FromId = "entity:大山", ToId = "entity:无量山", Type = "related" }
        });

        var summary = await store.GetEntitySummaryAsync("entity:大山", null, relatedLimit: 6);
        Assert.NotNull(summary);
        Assert.Equal(1, summary!.DocCount);
        Assert.Equal(0, summary.ChapterCount);
        Assert.Single(summary.RelatedEntities);
        Assert.Equal("无量山", summary.RelatedEntities[0].Name);
    }
}
