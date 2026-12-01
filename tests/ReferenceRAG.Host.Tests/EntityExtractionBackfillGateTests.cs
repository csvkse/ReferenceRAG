using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Services.Graph;
using ReferenceRAG.Infrastructure.Features.Graph.Services;
using Xunit;

namespace ReferenceRAG.Host.Tests;

public sealed class EntityExtractionBackfillGateTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ReferenceRAG.slnx")) ||
                Directory.Exists(Path.Combine(dir.FullName, "Host")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public async Task Gate_SqliteChunkGraphSourceAdapter_ExtractsEntitiesWithoutDiskReadsAndTransitionsState()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "refrg_ent_gate_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "kb.db");
            using var store = new SqliteKnowledgeBaseStore("kb_ent_gate", dbPath);
            await store.InitializeAsync();

            // 1. 空库状态应为 Empty
            var emptyStatus = await store.GetEntityExtractionStatusAsync();
            Assert.Equal(EntityExtractionStatus.Empty, emptyStatus.Status);

            // 2. 写入一篇含明确人物/地点实体的文档（无任何磁盘源文件）
            await store.CreateDocumentAsync(
                "conn_1",
                "virtual/non_existent_on_disk.txt",
                "太极宗师",
                "张三丰在武当山紫霄宫创立了太极拳，弟子宋远桥与俞莲舟在湖北襄阳弘扬武当派。");

            var pendingStatus = await store.GetEntityExtractionStatusAsync();
            Assert.Equal(EntityExtractionStatus.Pending, pendingStatus.Status);
            Assert.Equal(1, pendingStatus.DocumentCount);

            // 3. 通过 SqliteChunkGraphSourceAdapter 直接复用 kb.db 分块跑 GraphBuildPipeline（0 磁盘读取）
            var adapter = new SqliteChunkGraphSourceAdapter(store);
            var items = await adapter.EnumerateAsync();
            Assert.Single(items);
            Assert.NotNull(items[0].ReadExtractedTextAsync);

            var strategy = GraphEntityStrategyFactory.Resolve("auto");
            var pipeline = new GraphBuildPipeline(
                DocumentExtractorRouter.CreateDefault(),
                new WikiLinkExtractor(),
                strategy);
            var sm = new GraphBuildStateMachine();
            sm.BeginScan("kb_ent_gate");

            await pipeline.ExecuteAsync(
                items,
                store.GraphStore,
                sm,
                existingHashes: await store.GraphStore.GetDocumentHashesAsync());

            await store.MarkEntityExtractionCompletedAsync(pendingStatus.ContentGeneration);

            var readyStatus = await store.GetEntityExtractionStatusAsync();
            Assert.Equal(EntityExtractionStatus.Ready, readyStatus.Status);
            Assert.True(readyStatus.EntityNodeCount > 0, "Expected NER entities to be extracted from chunks");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Gate_SyncWorkerSignalsEntityBackfillAndWorkerIsRegistered()
    {
        var root = FindRepoRoot();
        var workerPath = Path.Combine(
            root,
            "Infrastructure", "ReferenceRAG.Infrastructure", "Features", "KnowledgeBase", "Jobs", "KnowledgeBaseSyncWorker.cs");
        var workerSource = File.ReadAllText(workerPath);
        Assert.Contains("EntityExtractionBackfillSignal.Request", workerSource);

        var extPath = Path.Combine(
            root,
            "Business", "ReferenceRAG.Business", "Features", "KnowledgeBase", "KnowledgeBaseBusinessExtensions.cs");
        var extSource = File.ReadAllText(extPath);
        Assert.Contains("AddHostedService<EntityExtractionBackfillWorker>", extSource);
    }

    [Fact]
    public void Gate_EntityBackfillScheduler_OrdersSmallestWorkloadFirst_SJF()
    {
        var workloads = new[]
        {
            new ReferenceRAG.Business.Features.KnowledgeBase.Services.EntityBackfillWorkload("kb_novel", 1042, 50_000_000),
            new ReferenceRAG.Business.Features.KnowledgeBase.Services.EntityBackfillWorkload("kb_notes", 6781, 2_000_000),
            new ReferenceRAG.Business.Features.KnowledgeBase.Services.EntityBackfillWorkload("kb_default", 165, 300_000),
        };

        var ordered = ReferenceRAG.Business.Features.KnowledgeBase.Services.EntityExtractionBackfillWorker.OrderPendingWorkloads(workloads);
        Assert.Equal("kb_default", ordered[0].KnowledgeBaseId);
        Assert.Equal("kb_notes", ordered[1].KnowledgeBaseId);
        Assert.Equal("kb_novel", ordered[2].KnowledgeBaseId);
    }

    [Fact]
    public async Task Gate_EntityBackfillScheduler_PreemptsWhenSyncJobIsActive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "refrg_preempt_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var catalog = new CatalogStore(Path.Combine(tempDir, "catalog.db"));
            await catalog.InitializeAsync();

            await catalog.SaveJobAsync(new JobDefinition(
                Id: "job_sync_1",
                Operation: "sync",
                KnowledgeBaseId: "kb_busy",
                ExpectedIndexEpoch: 1,
                Status: JobStatus.Running,
                Phase: OperationPhase.Chunking,
                TotalUnits: 100,
                ProcessedUnits: 10,
                IdempotencyKey: "k1",
                ErrorMessage: null,
                CreatedAt: DateTime.UtcNow,
                FinishedAt: null));

            Assert.True(await ReferenceRAG.Business.Features.KnowledgeBase.Services.EntityExtractionBackfillWorker.HasActiveSyncJobAsync(catalog, "kb_busy"));
            Assert.False(await ReferenceRAG.Business.Features.KnowledgeBase.Services.EntityExtractionBackfillWorker.HasActiveSyncJobAsync(catalog, "kb_idle"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
