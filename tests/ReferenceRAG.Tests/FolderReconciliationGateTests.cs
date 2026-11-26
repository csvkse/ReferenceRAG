using Microsoft.Data.Sqlite;
using Moq;
using ReferenceRAG.Core.Features.KnowledgeBase.Connectors;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Jobs;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class FolderReconciliationGateTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("rag-reconciliation-").FullName;

    [Fact]
    public void LinuxMountSignature_ChangesWhenDescendantMountDisappears()
    {
        const string root = "12 1 8:1 / / rw - ext4 /dev/root rw";
        const string notes = "13 12 8:2 / /notes rw - ext4 /dev/notes rw";
        const string child = "14 13 8:3 / /notes/child\\040mount rw - ext4 /dev/child rw";
        const string sibling = "15 12 8:4 / /notes-backup rw - ext4 /dev/backup rw";
        var signature = FolderReconciliationPlan.GetLinuxMountSignature("/notes", [root, notes, child]);
        Assert.NotNull(signature);
        Assert.Equal(signature, FolderReconciliationPlan.GetLinuxMountSignature("/notes", [sibling, child, notes, root]));
        Assert.NotEqual(signature, FolderReconciliationPlan.GetLinuxMountSignature("/notes", [root, notes, sibling]));
        Assert.NotEqual(FolderReconciliationPlan.GetLinuxMountSignature("/notes/folder", [root, notes]),
            FolderReconciliationPlan.GetLinuxMountSignature("/notes/folder", [root]));
    }

    [Fact]
    public async Task DirectoryMove_PreviewIsReadOnly_AndConfirmedJobConverges()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "notes")).FullName;
        var oldFile = Path.Combine(root, "old.md");
        await File.WriteAllTextAsync(oldFile, "distinct original searchable note");
        using var catalog = new CatalogStore(Path.Combine(_temp, "catalog.db"));
        using var storage = new KnowledgeBaseStorageManager(_temp);
        var now = DateTime.UtcNow;
        await SaveKnowledgeBaseAsync(catalog, now);
        var definition = new ConnectorDefinition("conn", "kb", "Folder", root, "*.md", 1, true, now, now);
        await catalog.SaveConnectorAsync(definition);
        using var connector = new LocalFolderConnector("conn", "kb", root, "*.md");
        var worker = new KnowledgeBaseSyncWorker(catalog, storage, enableEmbedding: false);
        Assert.Equal(JobStatus.Succeeded, (await worker.ExecuteSyncAsync(NewJob(), connector)).Status);

        var newDir = Directory.CreateDirectory(Path.Combine(root, "Note")).FullName;
        var newFile = Path.Combine(newDir, "old.md");
        File.Move(oldFile, newFile);
        var preview = await worker.PreviewFolderReconciliationAsync(definition);
        Assert.Equal("old.md", Assert.Single(preview.IndexOnly));
        Assert.Equal("Note/old.md", Assert.Single(preview.DiskOnly));
        Assert.True(preview.RequiresConfirmation);
        Assert.NotNull(preview.PlanToken);

        var rejected = await worker.ExecuteSyncAsync(NewJob(), connector,
            reconciliation: new FolderReconciliationRequest(preview.PlanToken!, false));
        Assert.Equal(JobStatus.Failed, rejected.Status);
        await using (var lease = await storage.AcquireLeaseAsync("kb", StorageAccess.ReadOnly))
        {
            var documents = await lease.Store.GetDocumentsAsync(connectorId: "conn");
            Assert.Equal("old.md", Assert.Single(documents.Documents).SourceKey);
        }

        var applied = await worker.ExecuteSyncAsync(NewJob(), connector,
            reconciliation: new FolderReconciliationRequest(preview.PlanToken!, true));
        Assert.True(applied.Status == JobStatus.Succeeded, applied.ErrorMessage);
        var after = await worker.PreviewFolderReconciliationAsync(definition);
        Assert.Empty(after.IndexOnly);
        Assert.Empty(after.DiskOnly);
        Assert.Equal(1, after.MatchedCount);
        Assert.True(File.Exists(newFile));
        await using (var lease = await storage.AcquireLeaseAsync("kb", StorageAccess.ReadOnly))
        {
            var matches = await lease.Store.RecallAsync(new RecallRequest("distinct original searchable note"));
            Assert.Equal("Note/old.md", Assert.Single(matches.Items).SourceKey);
        }

        Directory.Move(root, root + "-offline");
        var offline = await worker.PreviewFolderReconciliationAsync(definition);
        Assert.False(offline.IsComplete);
        Assert.Null(offline.PlanToken);
        var stale = await worker.ExecuteSyncAsync(NewJob(), connector,
            reconciliation: new FolderReconciliationRequest(preview.PlanToken!, true));
        Assert.Equal(JobStatus.Failed, stale.Status);
        await using var remaining = await storage.AcquireLeaseAsync("kb", StorageAccess.ReadOnly);
        Assert.Equal("Note/old.md", Assert.Single((await remaining.Store.GetDocumentsAsync(connectorId: "conn")).Documents).SourceKey);
    }

    [Fact]
    public async Task NarrowingRules_PreservesIndexUnlessExplicitlyConfirmed_AndAlwaysKeepsFile()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "notes")).FullName;
        var file = Path.Combine(root, "plan.txt");
        await File.WriteAllTextAsync(file, "project requirements and deadlines");
        using var storage = new KnowledgeBaseStorageManager(_temp);
        using var catalog = new CatalogStore(Path.Combine(_temp, "catalog.db"));
        var now = DateTime.UtcNow;
        await SaveKnowledgeBaseAsync(catalog, now);
        var original = new ConnectorDefinition("conn", "kb", "LocalFolder", root, "*.txt", 1, true, now, now);
        var narrowed = original with { FilePattern = "*.md", ConfigRevision = 2 };
        await catalog.SaveConnectorAsync(original);
        var worker = new KnowledgeBaseSyncWorker(catalog, storage, enableEmbedding: false);
        using (var initial = new LocalFolderConnector("conn", "kb", root, "*.txt"))
            Assert.Equal(JobStatus.Succeeded, (await worker.ExecuteSyncAsync(NewJob(), initial)).Status);

        await catalog.SaveConnectorAsync(narrowed);
        using var current = new LocalFolderConnector("conn", "kb", root, "*.md");
        var preview = await worker.PreviewFolderReconciliationAsync(narrowed);
        Assert.Equal("plan.txt", Assert.Single(preview.ExcludedByRule));
        Assert.Empty(preview.IndexOnly);
        Assert.Equal(JobStatus.Succeeded, (await worker.ExecuteSyncAsync(NewJob(), current,
            reconciliation: new(preview.PlanToken!, false))).Status);
        Assert.Equal(1, (await worker.PreviewFolderReconciliationAsync(narrowed)).IndexCount);

        var optedIn = await worker.PreviewFolderReconciliationAsync(narrowed, includeExcluded: true);
        Assert.NotEqual(preview.PlanToken, optedIn.PlanToken);
        Assert.True(optedIn.RequiresConfirmation);
        var applied = await worker.ExecuteSyncAsync(NewJob(), current, reconciliation: new(optedIn.PlanToken!, true, true));
        Assert.True(applied.Status == JobStatus.Succeeded, applied.ErrorMessage);
        Assert.True(File.Exists(file));
        Assert.Equal(0, (await worker.PreviewFolderReconciliationAsync(narrowed)).IndexCount);
    }

    [Fact]
    public async Task ReplacementThatCannotBeParsed_LeavesOldIndexInPlace()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "notes")).FullName;
        var oldPath = Path.Combine(root, "existing.md");
        await File.WriteAllTextAsync(oldPath, "prior content remains searchable");
        var fallbackPath = Path.Combine(root, "fallback.md");
        await File.WriteAllTextAsync(fallbackPath, "fallback content remains searchable");
        using var storage = new KnowledgeBaseStorageManager(_temp);
        using var catalog = new CatalogStore(Path.Combine(_temp, "catalog.db"));
        var now = DateTime.UtcNow;
        await SaveKnowledgeBaseAsync(catalog, now);
        var definition = new ConnectorDefinition("conn", "kb", "LocalFolder", root, "*.md,*.pdf", 1, true, now, now);
        await catalog.SaveConnectorAsync(definition);
        using var connector = new LocalFolderConnector("conn", "kb", root, definition.FilePattern);
        var worker = new KnowledgeBaseSyncWorker(catalog, storage, enableEmbedding: false);
        Assert.Equal(JobStatus.Succeeded, (await worker.ExecuteSyncAsync(NewJob(), connector)).Status);
        File.Delete(oldPath);
        File.Delete(fallbackPath);
        await File.WriteAllTextAsync(Path.Combine(root, "broken.pdf"), "invalid PDF content");

        var preview = await worker.PreviewFolderReconciliationAsync(definition);
        var applied = await worker.ExecuteSyncAsync(NewJob(), connector, reconciliation: new(preview.PlanToken!, true));
        Assert.Equal(JobStatus.Failed, applied.Status);
        await using (var lease = await storage.AcquireLeaseAsync("kb", StorageAccess.ReadOnly))
            Assert.Equal(2, (await lease.Store.GetDocumentsAsync(connectorId: "conn")).TotalCount);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.PreviewFolderReconciliationAsync(definition, deferredPaths: ["existing.md"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.PreviewFolderReconciliationAsync(definition, retainedIndexPaths: ["broken.pdf"]));
        var deferred = await worker.PreviewFolderReconciliationAsync(definition, deferredPaths: ["broken.pdf"],
            retainedIndexPaths: ["fallback.md"]);
        Assert.Equal("broken.pdf", Assert.Single(deferred.DeferredPaths));
        Assert.Equal("fallback.md", Assert.Single(deferred.RetainedIndexPaths));
        Assert.NotEqual(preview.PlanToken, deferred.PlanToken);
        var stale = await worker.ExecuteSyncAsync(NewJob(), connector, reconciliation: new(preview.PlanToken!, true,
            DeferredPaths: ["broken.pdf"]));
        Assert.Equal(JobStatus.Failed, stale.Status);
        var changed = await worker.ExecuteSyncAsync(NewJob(), connector, reconciliation: new(deferred.PlanToken!, true,
            DeferredPaths: ["broken.pdf"]));
        Assert.Equal(JobStatus.Failed, changed.Status);
        var recovered = await worker.ExecuteSyncAsync(NewJob(), connector, reconciliation: new(deferred.PlanToken!, true,
            DeferredPaths: ["broken.pdf"], RetainedIndexPaths: ["fallback.md"]));
        Assert.True(recovered.Status == JobStatus.Succeeded, recovered.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(root, "broken.pdf")));
        var after = await worker.PreviewFolderReconciliationAsync(definition);
        Assert.Equal("fallback.md", Assert.Single(after.IndexOnly));
        Assert.Equal("broken.pdf", Assert.Single(after.DiskOnly));
    }

    [Fact]
    public async Task PathReappearingAfterFirstBatch_StopsCleanup_AndFreshRetryConverges()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "notes")).FullName;
        using var storage = new KnowledgeBaseStorageManager(_temp);
        var now = DateTime.UtcNow;
        var definition = new ConnectorDefinition("conn", "kb", "Folder", root, "*.md", 1, true, now, now);
        var restorePath = Path.Combine(root, "50.md");
        var restored = false;
        var catalog = new Mock<ICatalogStore>();
        catalog.Setup(s => s.GetConnectorAsync("conn", It.IsAny<CancellationToken>())).ReturnsAsync(definition);
        catalog.Setup(s => s.SaveJobAsync(It.IsAny<JobDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobDefinition job, CancellationToken _) =>
            {
                if (job.Phase == OperationPhase.Publishing && job.ProcessedUnits == 50 && !restored)
                {
                    File.WriteAllText(restorePath, "restored note stays in the knowledge base");
                    restored = true;
                }
                return job;
            });

        await using (var lease = await storage.AcquireLeaseAsync("kb", StorageAccess.ReadWrite))
        {
            for (var i = 0; i <= 50; i++)
            {
                var key = $"{i:D2}.md";
                Assert.True((await lease.Store.CommitDocumentAsync(new IndexBatch("kb", 0, 0, "conn", key,
                    Path.Combine(root, key), null, key, [new ChunkData($"chunk-{i}", 0, "prior note content", 3)]))).Success);
            }
        }

        using var connector = new LocalFolderConnector("conn", "kb", root, "*.md");
        var worker = new KnowledgeBaseSyncWorker(catalog.Object, storage, enableEmbedding: false);
        var preview = await worker.PreviewFolderReconciliationAsync(definition);
        Assert.Equal(51, preview.IndexOnly.Count);
        var interrupted = await worker.ExecuteSyncAsync(NewJob(), connector, reconciliation: new(preview.PlanToken!, true));
        Assert.Equal(JobStatus.Failed, interrupted.Status);
        Assert.Equal(50, interrupted.ProcessedUnits);
        var fresh = await worker.PreviewFolderReconciliationAsync(definition);
        Assert.Equal(1, fresh.MatchedCount);
        Assert.Empty(fresh.IndexOnly);
        var retry = await worker.ExecuteSyncAsync(NewJob(), connector, reconciliation: new(fresh.PlanToken!, true));
        Assert.True(retry.Status == JobStatus.Succeeded, retry.ErrorMessage);
        Assert.True(File.Exists(restorePath));
    }

    private static JobDefinition NewJob() => new(Guid.NewGuid().ToString("N"), JobOperation.Sync, "kb", 1,
        JobStatus.Queued, OperationPhase.None, 0, 0, null, null, DateTime.UtcNow, null);

    private static Task<KnowledgeBaseDefinition> SaveKnowledgeBaseAsync(CatalogStore catalog, DateTime now)
        => catalog.SaveKnowledgeBaseAsync(new KnowledgeBaseDefinition("kb", "Notes", null, true, 1, 1, "default", now, now));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_temp, recursive: true);
    }
}
