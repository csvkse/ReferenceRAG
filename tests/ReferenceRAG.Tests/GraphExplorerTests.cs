using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Models;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class GraphExplorerTests
{
    [Fact]
    public async Task Entity_filters_and_paging_preserve_literal_matches()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"graph-explorer-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteKnowledgeBaseStore("test", dbPath, NullLogger<SqliteKnowledgeBaseStore>.Instance);
            await store.InitializeAsync();
            foreach (var (name, type) in new[] { ("A_人物", "person"), ("B_人物", "person"), ("B人物", "person"), ("C_人物", "term") })
                await store.GraphStore.UpsertNodeAsync(new GraphNode { Id = $"entity:{type}:{name}", Title = name, Type = type });

            var first = await store.ListGraphEntitiesAsync("_", ["person"], null, null, null, null, 1);
            var second = await store.ListGraphEntitiesAsync("_", ["person"], null, null, first[0].Title, first[0].NodeId, 1);

            Assert.Equal("A_人物", Assert.Single(first).Title);
            Assert.Equal("B_人物", Assert.Single(second).Title);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Delete(dbPath + suffix);
        }
    }

    [Fact]
    public async Task Appearances_require_unique_document_keys_and_matching_filter_witnesses()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"graph-explorer-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteKnowledgeBaseStore("test", dbPath, NullLogger<SqliteKnowledgeBaseStore>.Instance);
            await store.InitializeAsync();
            var node = new GraphNode { Id = "entity:person:王", Title = "王", Type = "person" };
            await store.GraphStore.UpsertNodeAsync(node);
            foreach (var (connector, key) in new[] { ("a", "a/book.txt"), ("a", "b/book.txt"), ("a", "same.txt"), ("b", "same.txt") })
            {
                var result = await store.CommitDocumentAsync(new IndexBatch("test", 1, 0, connector, key, null,
                    null, key, [new ChunkData($"{connector}-{key}", 0, "sample", 1)]));
                Assert.True(result.Success, result.ErrorMessage);
                await store.GraphStore.UpsertNodeAsync(new GraphNode { Id = key, Title = "书", Type = "document" });
                await store.GraphStore.UpsertEdgesAsync([new GraphEdge { FromId = key, ToId = node.Id, Type = "mentions" }]);
            }

            var appearanceList = await store.ListGraphAppearancesAsync(node.Id, null, null, 25);
            Assert.NotNull(appearanceList);
            Assert.Equal(2, appearanceList.Count);
            var unique = Assert.Single(appearanceList, row => row.RelativePath == "a/book.txt");
            Assert.Single(await store.ListGraphEntitiesAsync(null, [], unique.DocumentId, "a/", null, null, 25));
            Assert.Empty(await store.ListGraphEntitiesAsync(null, [], unique.DocumentId, "b/", null, null, 25));

            var neighbor = new GraphNode { Id = "entity:term:地点", Title = "地点", Type = "term" };
            await store.GraphStore.UpsertNodeAsync(neighbor);
            await store.GraphStore.UpsertEdgesAsync([
                new GraphEdge { FromId = node.Id, ToId = neighbor.Id, Type = "co_occurs", LineNumber = 6 },
                new GraphEdge { FromId = neighbor.Id, ToId = node.Id, Type = "related", Origin = "manual" }
            ]);
            var outgoing = Assert.Single((await store.ListGraphRelationsAsync(node.Id, ["co_occurs"], ["term"], null, 25))!);
            Assert.Equal("out", outgoing.Direction);
            Assert.Equal(6, outgoing.Weight);
            var incoming = Assert.Single((await store.ListGraphRelationsAsync(node.Id, ["related"], [], null, 25))!);
            Assert.Equal("in", incoming.Direction);
            Assert.Null(incoming.Weight);

            var head = Assert.Single((await store.ListGraphRelationsAsync(node.Id, [], [], null, 1))!);
            var position = new GraphRelationPosition(head.FromId, head.ToId, head.Type);
            var tail = Assert.Single((await store.ListGraphRelationsAsync(node.Id, [], [], position, 1))!);
            Assert.Equal(new[] { "co_occurs", "related" }, new[] { head.Type, tail.Type });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Delete(dbPath + suffix);
        }
    }
}
