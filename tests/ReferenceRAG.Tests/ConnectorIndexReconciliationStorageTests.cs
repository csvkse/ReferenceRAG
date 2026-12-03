using Microsoft.Data.Sqlite;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Models;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class ConnectorIndexReconciliationStorageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kb-reconcile-{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(_directory, "kb.db");

    [Fact]
    public async Task SnapshotReadsOnlyConnectorDocumentIdentitiesAndStatusAtItsManifestRevision()
    {
        using var store = new SqliteKnowledgeBaseStore("kb", DatabasePath);
        await CommitAsync(store, "folder", "z.md");
        var written = await CommitAsync(store, "folder", "a.md", "EmptyDocument");
        var other = await CommitAsync(store, "other", "b.md");

        var snapshot = await store.GetConnectorIndexSnapshotAsync("folder");
        var manifest = await store.GetManifestAsync();

        Assert.Equal(manifest.IndexEpoch, snapshot.IndexEpoch);
        Assert.Equal(other.PublishedReadRevision, snapshot.ReadRevision);
        Assert.Equal(new[] { "a.md", "z.md" }, snapshot.Documents.Select(document => document.SourceKey));
        var emptyDocument = snapshot.Documents[0];
        Assert.NotEmpty(emptyDocument.DocumentId);
        Assert.Equal("root/a.md", emptyDocument.Locator);
        Assert.Equal("source-revision", emptyDocument.SourceRevision);
        Assert.Equal(written.PublishedDocumentVersion, emptyDocument.Version);
        Assert.Equal("EmptyDocument", emptyDocument.ParseStatus);
    }

    [Theory]
    [InlineData("epoch")]
    [InlineData("revision")]
    [InlineData("document-version")]
    [InlineData("document-id")]
    public async Task AnyStaleFenceLeavesEveryDocumentInTheBatchUntouched(string stale)
    {
        using var store = new SqliteKnowledgeBaseStore("kb", DatabasePath);
        await CommitAsync(store, "folder", "a.md");
        await CommitAsync(store, "folder", "b.md");
        await store.GraphStore.UpsertNodeAsync(new GraphNode { Id = "a.md", Title = "a", Type = "document" });
        var snapshot = await store.GetConnectorIndexSnapshotAsync("folder");
        var first = ToCandidate(snapshot.Documents[0]);
        var second = ToCandidate(snapshot.Documents[1]);

        if (stale == "document-version")
        {
            await CommitAsync(store, "folder", "b.md");
        }
        else if (stale == "document-id")
        {
            Assert.True(await store.DeleteDocumentAsync("folder", "b.md"));
            var replacement = await CommitAsync(store, "folder", "b.md");
            Assert.Equal(second.Version, replacement.PublishedDocumentVersion);
        }

        var before = await store.GetConnectorIndexSnapshotAsync("folder");
        var result = await store.DeleteConnectorIndexDocumentsAsync(
            "folder", before.IndexEpoch + (stale == "epoch" ? 1 : 0),
            before.ReadRevision - (stale == "revision" ? 1 : 0), [first, second]);
        var after = await store.GetConnectorIndexSnapshotAsync("folder");

        Assert.False(result.Applied);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(before.ReadRevision, result.ReadRevision);
        Assert.Equal(before.ReadRevision, after.ReadRevision);
        Assert.Equal(before.Documents.ToArray(), after.Documents.ToArray());
        // chunks + chunk_vectors + fts_chunks_lexical 各 1 行；fts_chunks 已停止双写（0 行）。
        Assert.Equal(3, await CountIndexRowsAsync(first.DocumentId));
        Assert.NotNull(await store.GraphStore.GetNodeAsync(first.SourceKey));
    }

    [Fact]
    public async Task BatchDeletesPhysicalIndexRowsAndPreservesSharedGraphUntilTheLastDocumentIsDeleted()
    {
        const string sharedKey = "shared.md";
        const string loneKey = "x_%A.md";
        string[] nodes = [sharedKey, sharedKey + "#Heading", loneKey, loneKey + "#Heading", "x_%a.md#Heading", "target.md"];
        using var store = new SqliteKnowledgeBaseStore("kb", DatabasePath);
        await CommitAsync(store, "folder", sharedKey);
        await CommitAsync(store, "folder", loneKey, withVector: false);
        await CommitAsync(store, "other", sharedKey);
        foreach (var node in nodes)
            await store.GraphStore.UpsertNodeAsync(new GraphNode { Id = node, Title = node, Type = node.Contains('#') ? "heading" : "document" });
        await store.GraphStore.UpsertEdgesAsync(
        [
            new GraphEdge { FromId = sharedKey, ToId = "target.md", Type = "wikilink" },
            new GraphEdge { FromId = "target.md", ToId = loneKey + "#Heading", Type = "wikilink" }
        ]);

        var snapshot = await store.GetConnectorIndexSnapshotAsync("folder");
        var other = Assert.Single((await store.GetConnectorIndexSnapshotAsync("other")).Documents);
        var candidates = snapshot.Documents.Select(ToCandidate).ToArray();
        var result = await store.DeleteConnectorIndexDocumentsAsync("folder", snapshot.IndexEpoch, snapshot.ReadRevision, candidates);

        Assert.True(result.Applied);
        Assert.Equal(candidates.Length, result.DeletedCount);
        var after = await store.GetConnectorIndexSnapshotAsync("folder");
        Assert.Empty(after.Documents);
        Assert.Equal(result.ReadRevision, after.ReadRevision);
        foreach (var candidate in candidates)
            Assert.Equal(0, await CountIndexRowsAsync(candidate.DocumentId));
        Assert.Equal(3, await CountIndexRowsAsync(other.DocumentId));
        Assert.NotNull(await store.GraphStore.GetNodeAsync(sharedKey));
        Assert.NotNull(await store.GraphStore.GetNodeAsync(sharedKey + "#Heading"));
        Assert.Null(await store.GraphStore.GetNodeAsync(loneKey));
        Assert.Null(await store.GraphStore.GetNodeAsync(loneKey + "#Heading"));
        Assert.NotNull(await store.GraphStore.GetNodeAsync("x_%a.md#Heading"));
        Assert.Equal(1, (await store.GraphStore.GetStatsAsync()).EdgeCount);

        var final = await store.DeleteConnectorIndexDocumentsAsync("other", snapshot.IndexEpoch, result.ReadRevision, [ToCandidate(other)]);

        Assert.True(final.Applied);
        Assert.Null(await store.GraphStore.GetNodeAsync(sharedKey));
        Assert.Null(await store.GraphStore.GetNodeAsync(sharedKey + "#Heading"));
        Assert.Equal(0, (await store.GraphStore.GetStatsAsync()).EdgeCount);
    }

    private static ConnectorIndexDeleteCandidate ToCandidate(ConnectorIndexedDocument document) =>
        new(document.DocumentId, document.SourceKey, document.Version);

    [Fact]
    public async Task ManagedCommitAndDeleteKeepSharedTopologyAndRefreshCurrentOwnerChunks()
    {
        const string key = "x_%A.md";
        using var store = new SqliteKnowledgeBaseStore("kb", DatabasePath);
        await store.GraphStore.UpsertNodeAsync(new GraphNode { Id = "x_%a.md#Original", Title = "different file", Type = "heading" });
        await CommitAsync(store, "other", key, chunkId: "owner-chunk", graph: FileGraph(key, "Original"));
        Assert.NotNull(await store.GraphStore.GetNodeAsync("x_%a.md#Original"));

        await CommitAsync(store, "folder", key, chunkId: "folder-chunk", graph: FileGraph(key, "Replacement"));
        var shared = await store.GraphStore.GetNodeAsync(key);
        Assert.NotNull(shared);
        Assert.Equal("Original", shared.Title);
        Assert.Equal(new[] { "folder-chunk", "owner-chunk" }, shared.ChunkIds.Order());
        Assert.Null(await store.GraphStore.GetNodeAsync(key + "#Replacement"));
        Assert.Equal(key + "#Original", Assert.Single((await store.GraphStore.GetNeighborsAsync(key)).Edges).ToId);

        // Retain the original topology even when the connector that supplied it is pruned first.
        var snapshot = await store.GetConnectorIndexSnapshotAsync("other");
        var deletion = await store.DeleteConnectorIndexDocumentsAsync("other", snapshot.IndexEpoch, snapshot.ReadRevision,
            [ToCandidate(Assert.Single(snapshot.Documents))]);

        Assert.True(deletion.Applied);
        shared = await store.GraphStore.GetNodeAsync(key);
        Assert.NotNull(shared);
        Assert.Equal("folder-chunk", Assert.Single(shared.ChunkIds));
        Assert.Equal(key + "#Original", Assert.Single((await store.GraphStore.GetNeighborsAsync(key)).Edges).ToId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedCommitRollsBackIndexAndGraphWhenValidationOrGraphWriteFails(bool graphWriteFails)
    {
        const string key = "file.md";
        using var store = new SqliteKnowledgeBaseStore("kb", DatabasePath);
        await CommitAsync(store, "folder", key, chunkId: "old-chunk", graph: FileGraph(key, "Original"));
        var before = await store.GetConnectorIndexSnapshotAsync("folder");
        if (graphWriteFails)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Pooling = false
            }.ToString());
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER fail_graph_write BEFORE INSERT ON graph_edges
                WHEN new.to_id = 'file.md#Replacement'
                BEGIN SELECT RAISE(ABORT, 'test graph write failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var batch = new IndexBatch("kb", before.IndexEpoch, before.Documents[0].Version, "folder", key, "root/file.md",
            "replacement-revision", "replacement-hash", [new ChunkData("replacement-chunk", 0, "replacement text", 2)],
            Graph: FileGraph(key, "Replacement"), ValidateBeforeCommit: _ => Task.FromResult(false));
        if (graphWriteFails)
        {
            var failure = await Assert.ThrowsAsync<SqliteException>(() => store.CommitDocumentAsync(batch));
            Assert.Contains("test graph write failure", failure.Message);
        }
        else
        {
            var failure = await store.CommitDocumentAsync(batch);
            Assert.False(failure.Success);
            Assert.Equal(before.ReadRevision, failure.PublishedReadRevision);
        }

        var after = await store.GetConnectorIndexSnapshotAsync("folder");
        Assert.Equal(before.ReadRevision, after.ReadRevision);
        Assert.Equal(before.Documents[0], Assert.Single(after.Documents));
        var restored = await store.GraphStore.GetNodeAsync(key);
        Assert.NotNull(restored);
        Assert.Equal("old-chunk", Assert.Single(restored.ChunkIds));
        Assert.NotNull(await store.GetChunkByIdAsync("old-chunk"));
        Assert.Null(await store.GetChunkByIdAsync("replacement-chunk"));
        Assert.Null(await store.GraphStore.GetNodeAsync(key + "#Replacement"));
        Assert.Equal(key + "#Original", Assert.Single((await store.GraphStore.GetNeighborsAsync(key)).Edges).ToId);
    }

    private static IndexFileGraph FileGraph(string key, string heading) => new(
        new GraphNode { Id = key, Title = heading, Type = "document" },
        [new GraphNode { Id = key + "#" + heading, Title = heading, Type = "heading" }],
        [new GraphEdge { FromId = key, ToId = key + "#" + heading, Type = "wikilink" }]);

    private static async Task<CommitResult> CommitAsync(
        IKnowledgeBaseStore store, string connectorId, string sourceKey, string parseStatus = "Success", bool withVector = true,
        string? chunkId = null, IndexFileGraph? graph = null)
    {
        var result = await store.CommitDocumentAsync(new IndexBatch(
            store.KnowledgeBaseId, 0, 0, connectorId, sourceKey, "root/" + sourceKey, "source-revision", "hash",
            parseStatus == "Success" ? [new ChunkData(chunkId ?? Guid.NewGuid().ToString("N"), 0, "sample text", 2)] : [],
            Vectors: withVector ? [[1f, 0f]] : null,
            ParseStatus: parseStatus, Graph: graph));
        Assert.True(result.Success, result.ErrorMessage);
        return result;
    }

    private async Task<long> CountIndexRowsAsync(string documentId)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        // fts_chunks 已停止双写（恒为 0 行），仍计入以保证它一旦被重新写入就会暴露。
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM chunks WHERE document_id = @id)
                + (SELECT COUNT(*) FROM chunk_vectors WHERE document_id = @id)
                + (SELECT COUNT(*) FROM fts_chunks WHERE document_id = @id)
                + (SELECT COUNT(*) FROM fts_chunks_lexical
                   WHERE rowid IN (SELECT rowid FROM chunks WHERE document_id = @id));
            """;
        command.Parameters.AddWithValue("@id", documentId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        using var writer = new SqliteConnection(settings.ToString());
        SqliteConnection.ClearPool(writer);
        settings.Mode = SqliteOpenMode.ReadOnly;
        using var reader = new SqliteConnection(settings.ToString());
        SqliteConnection.ClearPool(reader);
        Directory.Delete(_directory, recursive: true);
    }
}
