using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using Xunit;

namespace ReferenceRAG.Host.Tests;

public sealed class SyncAndLexicalStatusGateTests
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
    public void Gate_SyncWorkerMustNotCallEnsureLexicalIndexInsideDocumentLoop()
    {
        var root = FindRepoRoot();
        var workerPath = Path.Combine(
            root,
            "Infrastructure", "ReferenceRAG.Infrastructure", "Features", "KnowledgeBase", "Jobs", "KnowledgeBaseSyncWorker.cs");
        var source = File.ReadAllText(workerPath);

        int loopIdx = source.IndexOf("foreach (var change in changes)", StringComparison.Ordinal);
        int publishIdx = source.IndexOf("await stateMachine.TransitionToAsync(OperationPhase.Publishing", StringComparison.Ordinal);
        Assert.True(loopIdx > 0 && publishIdx > loopIdx, "Could not locate foreach(changes) and Publishing phase");

        var loopBody = source[loopIdx..publishIdx];
        Assert.DoesNotContain("EnsureLexicalIndexAsync", loopBody);
        Assert.DoesNotContain("BackfillLexicalIndexAsync", loopBody);
        Assert.DoesNotContain("OptimizeLexicalIndexAsync", loopBody);
    }

    [Fact]
    public async Task Gate_BackfillLexicalIndex_NoOpDoesNotRewriteOrThrowWhenEmptyOrReady()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "refrg_lex_gate_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "kb.db");
            using var store = new SqliteKnowledgeBaseStore("kb_gate", dbPath);
            await store.InitializeAsync();

            var emptyRes = await store.BackfillLexicalIndexAsync();
            Assert.True(emptyRes.Completed);
            Assert.Equal(0, emptyRes.Indexed);

            await store.CreateDocumentAsync("conn_1", "sample.txt", "示例", "张三丰在武当山创立了太极拳。");

            var firstRes = await store.BackfillLexicalIndexAsync();
            Assert.True(firstRes.Completed);

            var secondRes = await store.BackfillLexicalIndexAsync();
            Assert.True(secondRes.Completed);
            Assert.Equal(0, secondRes.Indexed);
            Assert.False(secondRes.Rebuilt);
            Assert.True(secondRes.DurationMs < 2000, $"Expected O(1) no-op backfill, took {secondRes.DurationMs}ms");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Gate_AIQueryControllerStatusAggregatesMultiKbLexicalIndexes()
    {
        var root = FindRepoRoot();
        var controllerPath = Path.Combine(root, "Host", "ReferenceRAG.ApiHost", "Controllers", "AIQueryController.cs");
        var source = File.ReadAllText(controllerPath);

        int getStatusIdx = source.IndexOf("public async Task<ActionResult<SearchStatusResponse>> GetSearchStatus()", StringComparison.Ordinal);
        Assert.True(getStatusIdx >= 0, "Could not locate AIQueryController.GetSearchStatus()");
        var body = source[getStatusIdx..];

        Assert.Contains("IKnowledgeBaseStorageManager", body);
        Assert.Contains("GetLexicalIndexStatusAsync", body);
        Assert.Contains("Bm25HasIndex = true", body);
    }

    [Fact]
    public async Task Gate_ContentlessLexicalFts5_DeduplicatesEmbeddingTextAndSearchesCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "refrg_fts_opt_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "kb.db");
            using var store = new SqliteKnowledgeBaseStore("kb_fts_opt", dbPath);
            await store.InitializeAsync();

            var sampleText = "张三丰在武当山创立了太极拳，太极拳讲究以柔克刚。";
            var doc = await store.CreateDocumentAsync("conn_1", "wudang.txt", "武当太极", sampleText);

            // 1. 验证已停写冗余旧表 fts_chunks（0 行）且 fts_chunks_lexical 正常写入
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM fts_chunks;";
                Assert.Equal(0, Convert.ToInt64(await cmd.ExecuteScalarAsync()));

                cmd.CommandText = "SELECT COUNT(*) FROM fts_chunks_lexical;";
                Assert.True(Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0);

                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='fts_chunks_lexical_content';";
                Assert.Equal(0, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            }

            // 2. 验证 CreateChunkAsync 在 embeddingText == text 时存 NULL
            await store.CreateChunkAsync(doc.Id, sampleText, sampleText);
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM chunks WHERE embedding_text IS NOT NULL;";
                Assert.Equal(0, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            }

            // 3. 验证 BM25 词法检索仍能精确命中并回表返回原文
            var searchRes = await store.RecallAsync(new RecallRequest(
                Query: "张三丰 太极拳",
                TopK: 5,
                UseLexicalTokenizer: true));
            Assert.NotEmpty(searchRes.Items);
            Assert.Contains("张三丰", searchRes.Items[0].Text);

            // 4. 验证按文档删除后词法索引同步清理
            await store.DeleteDocumentByIdAsync(doc.Id);
            var afterDel = await store.RecallAsync(new RecallRequest(
                Query: "张三丰 太极拳",
                TopK: 5,
                UseLexicalTokenizer: true));
            Assert.Empty(afterDel.Items);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Gate_BrotliChunkCompressionAndFp16VectorQuantization_RoundTripAccurately()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "refrg_codec_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "kb.db");
            using var store = new SqliteKnowledgeBaseStore("kb_codec", dbPath);
            await store.InitializeAsync();

            var longText = string.Join(" ", Enumerable.Repeat("张三丰在武当山紫霄宫创立了太极拳，讲究以柔克刚、四两拨千斤。", 20));
            Assert.True(longText.Length > ChunkTextCodec.CompressionThresholdChars);

            var doc = await store.CreateDocumentAsync("conn_1", "long_novel.txt", "武当长篇", longText);
            var (chunks, total) = await store.GetChunksAsync(doc.Id, 1, 50);
            Assert.True(total >= 1);
            Assert.Contains("张三丰", chunks[0].Text);

            // 验证 chunks 表确实写入了 text_blob 压缩列且清空了明文 text
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM chunks WHERE text_blob IS NOT NULL AND LENGTH(text) = 0;";
                Assert.True(Convert.ToInt64(await cmd.ExecuteScalarAsync()) >= 1);
            }

            // 验证 FP16 向量量化往返精度与 50% 体积缩减
            var rawVec = new float[] { 0.5f, -0.25f, 0.75f, 0.125f };
            var fp16Bytes = SqliteKnowledgeBaseStore.FloatsToBytes(rawVec);
            Assert.Equal(4 + rawVec.Length * 2, fp16Bytes.Length);
            var decoded = SqliteKnowledgeBaseStore.BytesToFloats(fp16Bytes);
            for (int i = 0; i < rawVec.Length; i++)
            {
                Assert.InRange(Math.Abs(rawVec[i] - decoded[i]), 0f, 0.002f);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Gate_PartitionedKbJobQueue_SchedulesDistinctKbsConcurrentlyAndSerializesSameKb()
    {
        var queue = new ReferenceRAG.Business.Features.KnowledgeBase.Services.KnowledgeBaseJobQueue();
        var connA = new ConnectorDefinition("c1", "kb_alpha", "Folder", ".", "*.txt", 1, true, DateTime.UtcNow, DateTime.UtcNow);
        var connB = new ConnectorDefinition("c2", "kb_beta", "Folder", ".", "*.txt", 1, true, DateTime.UtcNow, DateTime.UtcNow);

        var jobA1 = new JobDefinition("jA1", "sync", "kb_alpha", 1, JobStatus.Queued, OperationPhase.None, 0, 0, "kb_alpha:c1:1", null, DateTime.UtcNow, null);
        var jobA2 = new JobDefinition("jA2", "sync", "kb_alpha", 1, JobStatus.Queued, OperationPhase.None, 0, 0, "kb_alpha:c1:2", null, DateTime.UtcNow, null);
        var jobB1 = new JobDefinition("jB1", "sync", "kb_beta", 1, JobStatus.Queued, OperationPhase.None, 0, 0, "kb_beta:c2:1", null, DateTime.UtcNow, null);

        await queue.EnqueueAsync(ReferenceRAG.Business.Features.KnowledgeBase.Services.KnowledgeBaseJobRequest.ForSync(jobA1, connA, new()));
        await queue.EnqueueAsync(ReferenceRAG.Business.Features.KnowledgeBase.Services.KnowledgeBaseJobRequest.ForSync(jobA2, connA, new()));
        await queue.EnqueueAsync(ReferenceRAG.Business.Features.KnowledgeBase.Services.KnowledgeBaseJobRequest.ForSync(jobB1, connB, new()));

        // 不同知识库各自成为独立活跃分区，可被跨库并行消费
        var p1 = await queue.DequeueActivePartitionAsync();
        var p2 = await queue.DequeueActivePartitionAsync();
        Assert.Equal(new[] { "kb_alpha", "kb_beta" }, new[] { p1, p2 }.OrderBy(x => x).ToArray());

        // 同库严格 FIFO 串行出队
        Assert.True(queue.TryDequeueForPartition("kb_alpha", out var firstA));
        Assert.Equal("jA1", firstA!.Job.Id);
        Assert.True(queue.TryDequeueForPartition("kb_alpha", out var secondA));
        Assert.Equal("jA2", secondA!.Job.Id);
        Assert.False(queue.TryDequeueForPartition("kb_alpha", out _));
    }

    [Fact]
    public void Gate_SyncWorkerUsesFastSourceRevisionSkipAndRecoverySupportsResume()
    {
        var root = FindRepoRoot();
        var workerSource = File.ReadAllText(Path.Combine(
            root, "Infrastructure", "ReferenceRAG.Infrastructure", "Features", "KnowledgeBase", "Jobs", "KnowledgeBaseSyncWorker.cs"));
        int skipIdx = workerSource.IndexOf("existingRevisions.TryGetValue(change.SourceKey", StringComparison.Ordinal);
        int openIdx = workerSource.IndexOf("connector.OpenReadAsync(change", StringComparison.Ordinal);
        Assert.True(skipIdx > 0 && openIdx > skipIdx, "Fast source_revision skip must precede OpenReadAsync");

        var recoverySource = File.ReadAllText(Path.Combine(
            root, "Business", "ReferenceRAG.Business", "Features", "KnowledgeBase", "Services", "JobRecoveryService.cs"));
        Assert.Contains("TriggerSyncJobAsync", recoverySource);
    }

    [Fact]
    public async Task Gate_UnifiedChunkingSpecsAndDefaults_EnforceMetadataAndDeleteGuards()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "refrg_chunk_spec_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var catalog = new ReferenceRAG.Core.Features.KnowledgeBase.Storage.CatalogStore(
                Path.Combine(tempDir, "catalog.db"));
            await catalog.InitializeAsync();

            var specs = await catalog.ListChunkingSpecsAsync();
            Assert.True(specs.Count >= 7);
            Assert.All(specs.Where(s => s.IsBuiltin), s =>
            {
                Assert.False(string.IsNullOrWhiteSpace(s.DisplayName));
                Assert.False(string.IsNullOrWhiteSpace(s.Description));
            });

            var defaults = await catalog.GetChunkingDefaultsAsync();
            Assert.Equal("spec_chunk_default", defaults.DefaultDenseSpecId);
            Assert.Equal("spec_chunk_lexical_paragraph", defaults.DefaultLexicalSpecId);

            await catalog.SaveChunkingDefaultsAsync(new ChunkingSpecDefaults("spec_chunk_code_first", "spec_chunk_narrative"));
            var updatedDefaults = await catalog.GetChunkingDefaultsAsync();
            Assert.Equal("spec_chunk_code_first", updatedDefaults.DefaultDenseSpecId);
            Assert.Equal("spec_chunk_narrative", updatedDefaults.DefaultLexicalSpecId);

            // 自定义规格 CRUD
            var custom = new ChunkingSpec(
                Id: "spec_chunk_custom_test",
                Mode: "Adaptive",
                StrategyType: "DeepNarrative",
                AdaptiveLevel: "Level2",
                MaxTokens: 1200,
                MinTokens: 100,
                OverlapTokens: 0,
                TargetWindowUtilizationPercent: 80,
                PreserveCodeBlocks: true,
                PreserveTables: true,
                PreserveHeadings: true,
                DisplayName: "自定义测试规格",
                Description: "用于单测验证",
                IsBuiltin: false);
            await catalog.SaveChunkingSpecAsync(custom);
            var loaded = await catalog.GetChunkingSpecAsync("spec_chunk_custom_test");
            Assert.NotNull(loaded);
            Assert.Equal("自定义测试规格", loaded!.DisplayName);
            Assert.False(loaded.IsBuiltin);
            Assert.True(await catalog.DeleteChunkingSpecAsync("spec_chunk_custom_test"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Gate_TextEncodingAdapter_ToleratesSingleBadUtf8Byte_DetectsGbkBig5_AndBlocksGarbledIngest()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        // ENC-1: UTF-8 中文长文本混入 2 个非法字节，不得整篇误回退为 GB18030
        var cleanChinese = string.Concat(Enumerable.Repeat("这是一个正常的中文小说章节正文，讲述江湖侠客的恩怨情仇与武林风云。", 20));
        var utf8Bytes = System.Text.Encoding.UTF8.GetBytes(cleanChinese);
        var corruptedUtf8 = new byte[utf8Bytes.Length + 2];
        Array.Copy(utf8Bytes, corruptedUtf8, utf8Bytes.Length);
        corruptedUtf8[10] = 0xFF;
        corruptedUtf8[^1] = 0x80;

        var res1 = ReferenceRAG.Infrastructure.Features.Storage.Services.TextEncodingAdapter.DetectAndDecodeWithDiagnostics(corruptedUtf8);
        Assert.Equal("UTF-8", res1.Detection.EncodingName);
        Assert.Contains("这是一个正常的中文小说", res1.Text);

        // ENC-2: 无 BOM GB18030 与 Big5 文本识别
        var gbkBytes = System.Text.Encoding.GetEncoding("GB18030").GetBytes(cleanChinese);
        var resGbk = ReferenceRAG.Infrastructure.Features.Storage.Services.TextEncodingAdapter.DetectAndDecodeWithDiagnostics(gbkBytes);
        Assert.Equal("GB18030", resGbk.Detection.EncodingName);
        Assert.Contains("江湖侠客", resGbk.Text);

        var tradChinese = string.Concat(Enumerable.Repeat("這是一個繁體中文武俠小說章節正文，講述江湖俠客的恩怨情仇與武林風雲。", 20));
        var big5Bytes = System.Text.Encoding.GetEncoding("Big5").GetBytes(tradChinese);
        var resBig5 = ReferenceRAG.Infrastructure.Features.Storage.Services.TextEncodingAdapter.DetectAndDecodeWithDiagnostics(big5Bytes);
        Assert.Equal("Big5", resBig5.Detection.EncodingName);
        Assert.Contains("繁體中文武俠小說", resBig5.Text);

        // ENC-3: 双重乱码（UTF-8 被误当 GB18030 再次存成 UTF-8）自动逆向修复
        var gbkMisread = System.Text.Encoding.GetEncoding("GB18030").GetString(utf8Bytes);
        var doubleEncodedBytes = System.Text.Encoding.UTF8.GetBytes(gbkMisread);
        var resMojibake = ReferenceRAG.Infrastructure.Features.Storage.Services.TextEncodingAdapter.DetectAndDecodeWithDiagnostics(doubleEncodedBytes);
        Assert.Equal(ReferenceRAG.Infrastructure.Features.Storage.Services.TextHealthStatus.Repaired, resMojibake.Detection.HealthStatus);
        Assert.Contains("江湖侠客", resMojibake.Text);

        // ENC-4: 严重损坏乱码进入 PlainTextDocumentExtractor 时触发 QualityRejected 门禁
        var randomGarbled = new byte[512];
        new Random(42).NextBytes(randomGarbled);
        for (int i = 0; i < randomGarbled.Length; i++)
        {
            if (randomGarbled[i] < 0x20) randomGarbled[i] = (byte)'?';
        }
        var extractor = new ReferenceRAG.Core.Features.DocumentExtraction.Extractors.PlainTextDocumentExtractor();
        using var ms = new MemoryStream(randomGarbled);
        var extractRes = await extractor.ExtractAsync(ms, "garbled.txt");
        Assert.Equal(ReferenceRAG.Core.Features.DocumentExtraction.Domain.DocumentParseStatus.QualityRejected, extractRes.Status);
    }
}
