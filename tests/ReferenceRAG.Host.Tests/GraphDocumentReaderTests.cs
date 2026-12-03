using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReferenceRAG.ApiHost.Controllers;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Service.Controllers;
using Xunit;

namespace ReferenceRAG.Host.Tests;

public sealed class GraphDocumentReaderTests
{
    [Fact]
    public async Task Opens_exact_connector_for_same_name_and_rechecks_access()
    {
        var root = Path.Combine(Path.GetTempPath(), $"graph-reader-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var catalog = new CatalogStore(Path.Combine(root, "catalog.db"));
            using var storage = new KnowledgeBaseStorageManager(root);
            await catalog.InitializeAsync();
            var now = DateTime.UtcNow;
            await catalog.SaveKnowledgeBaseAsync(new KnowledgeBaseDefinition("books", "Books", null, true, 1, 1, "default", now, now));
            const string entityId = "entity:person:Example";
            await using (var lease = await storage.AcquireLeaseAsync("books", StorageAccess.ReadWrite))
            {
                await lease.Store.GraphStore.UpsertNodeAsync(new GraphNode { Id = entityId, Title = "Example", Type = "person" });
                foreach (var (source, kind) in new[] { ("first", "Folder"), ("second", "LocalFolder") })
                {
                    var folder = Path.Combine(root, source);
                    Directory.CreateDirectory(Path.Combine(folder, source));
                    await catalog.SaveConnectorAsync(new ConnectorDefinition(source, "books", kind, folder, "*.txt", 1, true, now, now));
                    foreach (var key in new[] { "same.txt", $"{source}/same.txt" })
                    {
                        var path = Path.Combine(folder, key);
                        await File.WriteAllTextAsync(path, $"content from {source}");
                        var commit = await lease.Store.CommitDocumentAsync(new IndexBatch("books", 1, 0,
                            source, key, path, null, "Same title", [new ChunkData($"{source}:{key}", 0, source, 1)]));
                        Assert.True(commit.Success, commit.ErrorMessage);
                        await lease.Store.GraphStore.UpsertNodeAsync(new GraphNode { Id = key, Title = "Same title", Type = "document" });
                        await lease.Store.GraphStore.UpsertEdgesAsync([new GraphEdge { FromId = key, ToId = entityId, Type = "mentions" }]);
                    }
                }
            }

            await using var services = new ServiceCollection()
                .AddSingleton<ICatalogStore>(catalog)
                .AddSingleton<IKnowledgeBaseStorageManager>(storage)
                .BuildServiceProvider();
            var controller = new FileSystemController(NullLogger<FileSystemController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } }
            };
            await using var readLease = await storage.AcquireLeaseAsync("books");
            var (docs, _) = await readLease.Store.GetDocumentsAsync();
            var graph = new GraphController(readLease.Store.GraphStore, null!, null!, NullLogger<GraphController>.Instance,
                kbStorageManager: storage, catalogStore: catalog)
            {
                ControllerContext = controller.ControllerContext
            };
            var appearanceResult = Assert.IsType<OkObjectResult>(await graph.GetExplorerAppearances("books", entityId, null));
            var appearances = JsonSerializer.SerializeToElement(appearanceResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("items");
            Assert.Equal(2, appearances.GetArrayLength());
            foreach (var row in appearances.EnumerateArray())
            {
                var document = Assert.Single(docs, doc => doc.Id == row.GetProperty("documentId").GetString());
                Assert.Equal($"{document.ConnectorId}/same.txt", row.GetProperty("relativePath").GetString());
                Assert.Equal("Folder", row.GetProperty("sourceLabel").GetString());
                Assert.True(row.GetProperty("readerAvailable").GetBoolean());
            }
            foreach (var doc in docs)
            {
                var response = Assert.IsType<OkObjectResult>(await controller.ReadDocumentText("books", doc.Id, default));
                var payload = Assert.IsType<ReadTextResponse>(response.Value);
                Assert.Equal($"content from {doc.ConnectorId}", payload.Content);
                Assert.Equal(doc.SourceKey, payload.Path);
                var metadata = Assert.IsType<FileMetadataResult>(Assert.IsType<OkObjectResult>(
                    await controller.GetDocumentMetadata("books", doc.Id, null, default)).Value);
                Assert.Equal(doc.SourceKey, metadata.Path);
                var lines = Assert.IsType<FileLineRangeResult>(Assert.IsType<OkObjectResult>(
                    await controller.ReadDocumentRange("books", doc.Id, null, 1, 1)).Value);
                Assert.Equal(doc.SourceKey, lines.Path);
                Assert.Equal(payload.Content, Assert.Single(lines.Lines));
            }
            var selected = Assert.Single(docs, doc => doc.ConnectorId == "second" && doc.SourceKey == "same.txt");
            controller.HttpContext.Items["CurrentApiKey"] = new ApiKeyEntity
            {
                SourceScopeMode = "custom",
                AllowedKnowledgeBaseIds = "[\"different\"]"
            };
            Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.ReadDocumentText("books", selected.Id, default)).StatusCode);
            controller.HttpContext.Items["CurrentApiKey"] = new ApiKeyEntity
            {
                SourceScopeMode = "custom",
                AllowedSources = "[\"first\"]"
            };
            Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.ReadDocumentText("books", selected.Id, default)).StatusCode);
            controller.HttpContext.Items.Remove("CurrentApiKey");
            File.Delete(Path.Combine(root, "second", "same.txt"));
            Assert.IsType<NotFoundObjectResult>(await controller.ReadDocumentText("books", selected.Id, default));
        }
        finally
        {
            foreach (var mode in new[] { SqliteOpenMode.ReadOnly, SqliteOpenMode.ReadWriteCreate })
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(root, "kbs", "books", "kb.db"),
                    Mode = mode,
                    Pooling = true
                }.ConnectionString);
                SqliteConnection.ClearPool(connection);
            }
            Directory.Delete(root, recursive: true);
        }
    }
}
