using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Metadata;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Tracing;
using ReferenceRAG.Core.Tracing.Diagnostics;
using ReferenceRAG.Core.Tracing.Persistence;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage;
using Xunit;

namespace ReferenceRAG.Tests.Tracing;

public sealed class SearchTraceObservabilityTests : IDisposable
{
    private readonly string _tempDir;

    public SearchTraceObservabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"refr_obs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static SearchTraceRecord CreateRecord(
        string traceId,
        long totalMs = 50,
        string outcome = "matched",
        bool degraded = false,
        bool rerankDegraded = false,
        bool indexDegraded = false,
        string? degradationReason = null,
        string kbId = "kb_1",
        RecallFilterStats? filterStats = null,
        DateTimeOffset? recordedAt = null,
        TimingChain? chain = null)
    {
        return new SearchTraceRecord
        {
            TraceId = traceId,
            RecordedAtUtc = recordedAt ?? DateTimeOffset.UtcNow,
            EntryPoint = "kb_search",
            RequestedMode = "hybrid",
            Outcome = outcome,
            Completeness = degraded ? "partial" : "complete",
            QueryPreview = "test" + "*** (len=10)",
            QueryHash = "0123456789abcdef",
            QueryLength = 10,
            KnowledgeBaseIds = new[] { kbId },
            TotalMs = totalMs,
            HitCount = outcome == "matched" ? 3 : 0,
            Degraded = degraded,
            IndexDegraded = indexDegraded,
            RerankExecuted = !rerankDegraded,
            RerankDegraded = rerankDegraded,
            DegradationReason = degradationReason,
            AggregatedFilterStats = filterStats,
            TimingChain = chain ?? new TimingChain
            {
                TraceId = traceId,
                TotalMs = totalMs,
                Spans = new List<TimingSpan>
                {
                    new TimingSpan { Id = "s1", Name = "embed.infer", DisplayName = "Embed", Category = SpanCategory.ModelLoad, DurationMs = 10, SelfMs = 10 },
                    new TimingSpan { Id = "s2", Name = "kb.recall", DisplayName = "Recall", Category = SpanCategory.Io, DurationMs = 20, SelfMs = 20 },
                    new TimingSpan { Id = "s3", Name = "rerank.execute", DisplayName = "Rerank", Category = SpanCategory.Phase, DurationMs = 15, SelfMs = 5 },
                    new TimingSpan { Id = "s4", ParentId = "s3", Name = "rerank.infer", DisplayName = "RerankInfer", Category = SpanCategory.ModelLoad, DurationMs = 10, SelfMs = 10 }
                },
                Summary = new TimingChainSummary { PureRetrievalMs = totalMs, Verdict = "正常" }
            }
        };
    }

    [Fact]
    public async Task RingBuffer_ConcurrentWritesAndReads_RespectsCapacityAndEviction()
    {
        var ring = new SearchTraceRingBuffer(new SearchTraceRingBufferOptions { Capacity = 64, EnablePersistence = false });
        Assert.Equal(64, ring.Capacity);

        const int writerCount = 16;
        const int perWriter = 500;
        using var cts = new CancellationTokenSource();

        var readerTasks = Enumerable.Range(0, 4).Select(readerIdx => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var snap = ring.Snapshot();
                Assert.True(snap.Count <= 64);
                _ = ring.TryGet($"w{readerIdx}-499");
            }
        })).ToArray();

        var writerTasks = Enumerable.Range(0, writerCount).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < perWriter; i++)
            {
                ring.Record(CreateRecord($"w{w}-{i}", totalMs: 10 + (i % 100)));
            }
        })).ToArray();

        await Task.WhenAll(writerTasks);
        cts.Cancel();
        await Task.WhenAll(readerTasks);

        Assert.Equal(writerCount * perWriter, ring.TotalRecorded);
        Assert.Equal(writerCount * perWriter - 64, ring.TotalEvicted);
        var finalSnap = ring.Snapshot();
        Assert.Equal(64, finalSnap.Count);

        // 最新写入记录必须可被 TryGet 命中
        var latestTraceId = finalSnap[0].TraceId;
        var found = ring.TryGet(latestTraceId);
        Assert.NotNull(found);
        Assert.Equal(latestTraceId, found!.TraceId);
    }

    [Fact]
    public void RingBuffer_BuildSummary_AggregatesLatencyDegradationAndFilterPruning()
    {
        var now = DateTimeOffset.UtcNow;
        var ring = new SearchTraceRingBuffer(new SearchTraceRingBufferOptions
        {
            Capacity = 64,
            SlowQueryThresholdMs = 300,
            EnablePersistence = false
        });

        ring.Record(CreateRecord("t1", totalMs: 40, kbId: "kb_a",
            filterStats: new RecallFilterStats(10, 4, 3, 2, 1, "chunk"), recordedAt: now.AddMinutes(-5)));
        ring.Record(CreateRecord("t2", totalMs: 450, kbId: "kb_a", degraded: true, rerankDegraded: true,
            degradationReason: "model_unavailable",
            filterStats: new RecallFilterStats(10, 0, 10, 0, 0, "document"), recordedAt: now.AddMinutes(-2)));
        ring.Record(CreateRecord("t3", totalMs: 120, kbId: "kb_b", outcome: "no_match", degraded: true, indexDegraded: true,
            degradationReason: "lexical_like_fallback", recordedAt: now.AddMinutes(-90)));

        var summaryAll = ring.BuildSummary(nowUtc: now);
        Assert.Equal(3, summaryAll.MatchedCount);
        Assert.Equal(450, summaryAll.LatencyMs.Max);
        Assert.Equal(2, summaryAll.Degradation.TotalDegraded);
        Assert.Equal(1, summaryAll.Degradation.RerankDegradedCount);
        Assert.Equal(1, summaryAll.Degradation.IndexDegradedCount);
        Assert.Equal(2, summaryAll.FilterPruning.QueriesWithFilter);
        Assert.Equal(20, summaryAll.FilterPruning.TotalPreFilter);
        Assert.Equal(4, summaryAll.FilterPruning.TotalPostFilter);
        Assert.Equal(13, summaryAll.FilterPruning.TotalFilteredByDate);
        Assert.Equal(2, summaryAll.FilterPruning.TotalFilteredByCategory);
        Assert.Equal(1, summaryAll.FilterPruning.TotalFilteredBySource);
        Assert.Equal(1, summaryAll.FilterPruning.ZeroPostFilterCount);
        Assert.Single(summaryAll.SlowQueries);
        Assert.Equal("t2", summaryAll.SlowQueries[0].TraceId);

        // windowMinutes + kbId 过滤
        var summaryFiltered = ring.BuildSummary(windowMinutes: 30, kbId: "kb_a", nowUtc: now);
        Assert.Equal(2, summaryFiltered.MatchedCount);
    }

    [Fact]
    public void TraceRedactionHelper_RedactsSecretsAndCapsSpans()
    {
        var opts = new SearchTraceRingBufferOptions
        {
            QueryStorageMode = QueryStorageMode.Plain,
            MaxQueryPreviewLength = 64,
            MaxSpansPerRecord = 64
        };

        var secretQuery = "查询配置 sk-proj-test-secret-key-1234567890 " + new string('a', 450);
        var (preview, hash, len) = TraceRedactionHelper.RedactQuery(secretQuery, opts);

        Assert.NotNull(preview);
        Assert.DoesNotContain("sk-proj-test-secret-key-1234567890", preview!, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", preview!, StringComparison.Ordinal);
        Assert.True(preview!.Length <= 67); // 64 + "..."
        Assert.NotNull(hash);
        Assert.Equal(16, hash!.Length);
        Assert.Equal(secretQuery.Length, len);

        var spans = Enumerable.Range(0, 100).Select(i => new TimingSpan
        {
            Id = $"s{i}",
            Name = $"span.{i}",
            DisplayName = $"Span {i}",
            Category = SpanCategory.Cpu,
            Detail = "Bearer super-secret-token-xyz",
            Attributes = new Dictionary<string, string>
            {
                ["authorization"] = "Bearer abc",
                ["api_key"] = "sk-1234567890",
                ["normal"] = "ok"
            }
        }).ToList();

        var sanitized = TraceRedactionHelper.SanitizeTimingChain(new TimingChain
        {
            TraceId = "t-cap",
            TotalMs = 100,
            Spans = spans
        }, opts);

        Assert.Equal(64, sanitized.Spans.Count);
        Assert.DoesNotContain("super-secret-token-xyz", sanitized.Spans[0].Detail ?? "", StringComparison.Ordinal);
        Assert.Equal("***", sanitized.Spans[0].Attributes!["authorization"]);
        Assert.Equal("***", sanitized.Spans[0].Attributes!["api_key"]);
        Assert.Equal("ok", sanitized.Spans[0].Attributes!["normal"]);
    }

    [Fact]
    public async Task RecallFilterStats_ConservesCounts_OnBothSqliteAndSimdPaths()
    {
        var kbId = $"kb_prune_{Guid.NewGuid():N}";
        var dbPath = Path.Combine(_tempDir, $"{kbId}.db");
        using var store = new SqliteKnowledgeBaseStore(kbId, dbPath);
        await store.InitializeAsync();

        var vec = new float[] { 1.0f, 0.0f, 0.0f, 0.0f };
        var inWindowDate = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
        var outWindowDate = new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc);

        // 10 documents: 3 date-filtered, 2 category-filtered, 1 source-filtered, 4 matched
        var specs = new (string Id, DateTime Date, string Cat, string Src)[]
        {
            ("d1", outWindowDate, "engineering", "hn"),
            ("d2", outWindowDate, "engineering", "hn"),
            ("d3", outWindowDate, "product", "github"),
            ("d4", inWindowDate, "product", "hn"),
            ("d5", inWindowDate, "design", "hn"),
            ("d6", inWindowDate, "engineering", "github"),
            ("d7", inWindowDate, "engineering", "hn"),
            ("d8", inWindowDate, "engineering", "hn"),
            ("d9", inWindowDate, "engineering", "hn"),
            ("d10", inWindowDate, "engineering", "hn")
        };

        foreach (var (id, dt, cat, src) in specs)
        {
            var meta = new DocumentMetadata(
                DocDateUtc: dt,
                DocDateEpochMs: new DateTimeOffset(dt).ToUnixTimeMilliseconds(),
                DocDateSource: "frontmatter",
                Category: cat,
                SourceId: src,
                Title: $"Doc {id}");

            var res = await store.CommitDocumentAsync(new IndexBatch(
                KnowledgeBaseId: kbId,
                ExpectedIndexEpoch: 0,
                ExpectedDocumentVersion: 0,
                ConnectorId: "conn_1",
                SourceKey: $"{id}.md",
                Locator: $"{id}.md",
                SourceRevision: id,
                ContentHash: $"h_{id}",
                Chunks: [new ChunkData($"c_{id}", 0, $"observability pruning benchmark content {id}", 10, StartLine: 1, EndLine: 2)],
                Vectors: [vec],
                Title: meta.Title,
                Metadata: meta));
            Assert.True(res.Success);
        }

        var filter = DateRangeFilterNormalizer.Normalize("2026-12-27", "2026-12-29", "engineering", "hn");

        // 1. SQLite lexical-only path (document granularity)
        var timeline = SearchTimeline.BeginRequest(out var tlScope);
        RecallSnapshot lexicalSnap;
        try
        {
            lexicalSnap = await store.RecallAsync(new RecallRequest(
                Query: "observability",
                TopK: 10,
                QueryVector: null,
                UseLexicalTokenizer: true,
                MetadataFilter: filter));
        }
        finally
        {
            var chain = timeline.Complete();
            tlScope.Dispose();
            Assert.Contains(chain.Spans, s => s.Name == "kb.metadata.filter");
        }

        Assert.True(lexicalSnap.FilterStats.HasValue);
        var docStats = lexicalSnap.FilterStats!.Value;
        Assert.Equal("document", docStats.Granularity);
        Assert.Equal(10, docStats.PreFilterCandidates);
        Assert.Equal(3, docStats.FilteredByDate);
        Assert.Equal(2, docStats.FilteredByCategory);
        Assert.Equal(1, docStats.FilteredBySource);
        Assert.Equal(4, docStats.PostFilterCandidates);
        Assert.Equal(docStats.PreFilterCandidates,
            docStats.PostFilterCandidates + docStats.FilteredByDate + docStats.FilteredByCategory + docStats.FilteredBySource);

        // 2. SIMD vector path (chunk granularity)
        var simdSnap = await store.RecallAsync(new RecallRequest(
            Query: "observability",
            TopK: 10,
            QueryVector: vec,
            UseLexicalTokenizer: false,
            VectorOnly: true,
            MetadataFilter: filter));

        Assert.True(simdSnap.FilterStats.HasValue);
        var chunkStats = simdSnap.FilterStats!.Value;
        Assert.Equal("chunk", chunkStats.Granularity);
        Assert.Equal(10, chunkStats.PreFilterCandidates);
        Assert.Equal(3, chunkStats.FilteredByDate);
        Assert.Equal(2, chunkStats.FilteredByCategory);
        Assert.Equal(1, chunkStats.FilteredBySource);
        Assert.Equal(4, chunkStats.PostFilterCandidates);
        Assert.Equal(chunkStats.PreFilterCandidates,
            chunkStats.PostFilterCandidates + chunkStats.FilteredByDate + chunkStats.FilteredByCategory + chunkStats.FilteredBySource);

        // 3. No filter -> zero overhead / no FilterStats
        var unfilteredSnap = await store.RecallAsync(new RecallRequest(
            Query: "observability",
            TopK: 10,
            QueryVector: vec,
            UseLexicalTokenizer: false,
            VectorOnly: true,
            MetadataFilter: null));
        Assert.Null(unfilteredSnap.FilterStats);

        InMemoryTensorProjectionPool.GetOrCreate(kbId).Invalidate();
    }

    [Fact]
    public async Task SearchService_RerankMeasured_EmitsSpansUpdatesScoreTraceAndRecordsRingBuffer()
    {
        var ring = new SearchTraceRingBuffer(new SearchTraceRingBufferOptions { Capacity = 64, EnablePersistence = false });
        var rerankMock = new Mock<IRerankService>();
        rerankMock.SetupGet(x => x.ModelName).Returns("mock-bge-reranker");
        rerankMock.Setup(x => x.RerankBatchAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, IEnumerable<string>, CancellationToken>(async (_, docs, _) =>
            {
                using var infer = TimingScope.Begin("rerank.infer", SpanCategory.ModelLoad, "重排模型推理");
                var list = docs.ToList();
                infer.SetInput(list.Count);
                await Task.Delay(5);
                infer.SetOutput(list.Count);
                // Reverse scores: index 2 (PreRerankRank=3) gets highest score 0.95
                return new RerankResult
                {
                    Degraded = false,
                    Documents = new List<RerankDocument>
                    {
                        new() { Index = 0, Document = list[0], RelevanceScore = 0.20, ScoreKind = RerankScoreKind.Measured },
                        new() { Index = 1, Document = list[1], RelevanceScore = 0.50, ScoreKind = RerankScoreKind.Measured },
                        new() { Index = 2, Document = list[2], RelevanceScore = 0.95, ScoreKind = RerankScoreKind.Measured }
                    }
                };
            });

        var filterStats = new RecallFilterStats(10, 4, 3, 2, 1, "chunk");
        var service = CreateSearchServiceWithStubStore(rerankMock.Object, ring, filterStats);

        var resp = await service.SearchAsync(new KnowledgeBaseSearchRequest(
            Query: "observability rerank test",
            KnowledgeBaseIds: new[] { "kb_test" },
            Mode: "lexical",
            TopK: 5)
        {
            Caller = new SearchCaller("mcp", IsAdmin: true)
        });

        Assert.NotNull(resp.TimingChain);
        var execSpan = resp.TimingChain!.Spans.FirstOrDefault(s => s.Name == "rerank.execute");
        var inferSpan = resp.TimingChain.Spans.FirstOrDefault(s => s.Name == "rerank.infer");
        var recallSpan = resp.TimingChain.Spans.FirstOrDefault(s => s.Name == "kb.recall");

        Assert.NotNull(execSpan);
        Assert.NotNull(inferSpan);
        Assert.Equal(SpanCategory.Phase, execSpan!.Category);
        Assert.Equal(SpanCategory.ModelLoad, inferSpan!.Category);
        Assert.Equal(execSpan.Id, inferSpan.ParentId);
        Assert.Equal("ok", execSpan.Attributes!["status"]);

        // PhaseProjector must not double-count rerank.execute + rerank.infer
        var projected = PhaseProjector.Project(resp.TimingChain);
        Assert.Equal(execSpan.DurationMs, projected.RerankMs);

        // kb.recall attributes carry FilterStats
        Assert.NotNull(recallSpan?.Attributes);
        Assert.Equal("10", recallSpan!.Attributes!["preFilterCandidates"]);
        Assert.Equal("4", recallSpan.Attributes["postFilterCandidates"]);
        Assert.Equal("3", recallSpan.Attributes["filteredByDate"]);
        Assert.Equal("2", recallSpan.Attributes["filteredByCategory"]);
        Assert.Equal("1", recallSpan.Attributes["filteredBySource"]);

        // Rank 1 hit should be original index 2 (PreRerankRank=3 -> RerankRank=1 -> RankDelta=+2)
        Assert.Equal(3, resp.Hits.Count);
        var topHit = resp.Hits[0];
        Assert.Equal("chk_3", topHit.CitationRef.ChunkId);
        Assert.NotNull(topHit.ScoreTrace);
        Assert.Equal(3, topHit.ScoreTrace!.PreRerankRank);
        Assert.Equal(1, topHit.ScoreTrace.RerankRank);
        Assert.Equal(2, topHit.ScoreTrace.RankDelta);
        Assert.Equal(0.95, topHit.ScoreTrace.RerankScore);

        // RingBuffer immediately captures full trace with MCP entry point and ScoreTrace (no Excerpt)
        var recorded = ring.TryGet(resp.TraceId);
        Assert.NotNull(recorded);
        Assert.Equal("mcp", recorded!.EntryPoint);
        Assert.True(recorded.RerankExecuted);
        Assert.False(recorded.RerankDegraded);
        Assert.Equal(3, recorded.HitTraces.Count);
        Assert.Equal(2, recorded.HitTraces[0].ScoreTrace!.RankDelta);
    }

    [Fact]
    public async Task SearchService_RerankDegraded_PreservesOrderLeavesNullScoresAndMarksDegraded()
    {
        var ring = new SearchTraceRingBuffer(new SearchTraceRingBufferOptions { Capacity = 64, EnablePersistence = false });
        var rerankMock = new Mock<IRerankService>();
        rerankMock.SetupGet(x => x.ModelName).Returns("mock-degraded-reranker");
        rerankMock.Setup(x => x.RerankBatchAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RerankResult
            {
                Degraded = true,
                DegradationReason = "model_unavailable",
                Documents = new List<RerankDocument>()
            });

        var service = CreateSearchServiceWithStubStore(rerankMock.Object, ring, filterStats: null);
        var resp = await service.SearchAsync(new KnowledgeBaseSearchRequest(
            Query: "observability degraded test",
            KnowledgeBaseIds: new[] { "kb_test" },
            Mode: "lexical",
            TopK: 5));

        // Original RRF order preserved
        Assert.Equal("chk_1", resp.Hits[0].CitationRef.ChunkId);
        Assert.Null(resp.Hits[0].ScoreTrace?.RerankScore);
        Assert.Null(resp.Hits[0].ScoreTrace?.RerankRank);
        Assert.Null(resp.Hits[0].ScoreTrace?.RankDelta);

        var execSpan = resp.TimingChain!.Spans.First(s => s.Name == "rerank.execute");
        Assert.Equal("degraded", execSpan.Attributes!["status"]);
        Assert.Equal("model_unavailable", execSpan.Attributes["reason"]);

        var recorded = ring.TryGet(resp.TraceId);
        Assert.NotNull(recorded);
        Assert.True(recorded!.RerankDegraded);
        Assert.Equal(1, ring.BuildSummary().Degradation.RerankDegradedCount);
    }

    [Fact]
    public async Task ExperimentCapsRerankAndPreservesUnscoredOrder()
    {
        var ticket = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ticket)));
        var path = Path.Combine(AppContext.BaseDirectory, ".recall-experiment");
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
        using (var file = new StreamWriter(File.Open(path, FileMode.CreateNew)))
            file.WriteLine($"{digest} E2 {expiry} {new string('0',64)}");
        RecallExperiment? grant;
        try
        {
            Assert.Null(RecallExperiment.Open(new string('0',64)));
            grant = RecallExperiment.Open(ticket);
            Assert.NotNull(grant);
        }
        finally { File.Delete(path); }
        Assert.Null(RecallExperiment.Open(ticket));

        var ring = new SearchTraceRingBuffer(new SearchTraceRingBufferOptions { Capacity = 64, EnablePersistence = false });
        var model = new Mock<IRerankService>();
        int sent = 0;
        model.Setup(x => x.RerankBatchAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns<string,IEnumerable<string>,CancellationToken>((_,docs,_) =>
            {
                sent = docs.Count();
                return Task.FromResult(new RerankResult
                {
                    Documents = new List<RerankDocument>
                    {
                        new() { Index = 29, Document = "a", ScoreKind = RerankScoreKind.Measured, RelevanceScore = .8 },
                        new() { Index = 28, Document = "b", ScoreKind = RerankScoreKind.Measured, RelevanceScore = .8 },
                        new() { Index = 31, Document = "invalid", ScoreKind = RerankScoreKind.Measured, RelevanceScore = 1 }
                    }
                });
            });
        var service = CreateSearchServiceWithStubStore(model.Object, ring, null, 40);
        var req = new KnowledgeBaseSearchRequest("test", KnowledgeBaseIds: new[] { "kb_test" }, TopK: 10)
            { Caller = new SearchCaller("test", IsAdmin:true), Experiment = grant };
        var result = await service.SearchAsync(req);
        Assert.Equal(30, sent);
        Assert.Equal(10, result.Hits.Count);
        Assert.Equal(new[] {"chk_29","chk_30","chk_1"}, result.Hits.Take(3).Select(h=>h.CitationRef.ChunkId));
        var attr = result.TimingChain!.Spans.Single(x=>x.Name=="rerank.execute").Attributes!;
        Assert.Equal("28", attr["missing"]);
        var tail = attr["ranked"].Split(';').Skip(30).Select(x=>x.Split(',')[0]);
        Assert.Equal(Enumerable.Range(31,10).Select(i=>grant!.Tag($"kb_test:chk_{i}")), tail);
        var normal = await service.SearchAsync(req with {Experiment = null});
        Assert.DoesNotContain(normal.TimingChain!.Spans, x=>x.Attributes?.ContainsKey("ranked")==true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.SearchAsync(req with
            {Caller = new SearchCaller("limited", IsAdmin:false, AuthorizedKnowledgeBaseIds:new[]{"other"})}));
    }

    private static KnowledgeBaseSearchService CreateSearchServiceWithStubStore(
        IRerankService rerankService,
        ISearchTraceRingBuffer ringBuffer,
        RecallFilterStats? filterStats, int count = 3)
    {
        var kbDef = new KnowledgeBaseDefinition(
            Id: "kb_test",
            Name: "Test KB",
            Description: null,
            Enabled: true,
            DesiredConfigRevision: 1,
            EffectiveConfigRevision: 1,
            EmbeddingSpecId: "spec_lexical_only",
            CreatedAt: DateTime.UtcNow,
            UpdatedAt: DateTime.UtcNow);

        var catalogMock = new Mock<ICatalogStore>();
        catalogMock.Setup(x => x.GetKnowledgeBaseAsync("kb_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(kbDef);

        var recallItems = new[]
        {
            new RecallItem("chk_1", "doc_1", "a.md", "observability rerank test first candidate", 10.0, ScoreKind.BM25, 1, "conn_1", Channels: RecallChannel.Lexical, KnowledgeBaseId: "kb_test") { ScoreTrace = new ScoreTrace(Lexical: 10.0, LexicalRank: 1) },
            new RecallItem("chk_2", "doc_2", "b.md", "observability rerank test second candidate", 8.0, ScoreKind.BM25, 1, "conn_1", Channels: RecallChannel.Lexical, KnowledgeBaseId: "kb_test") { ScoreTrace = new ScoreTrace(Lexical: 8.0, LexicalRank: 2) },
            new RecallItem("chk_3", "doc_3", "c.md", "observability rerank test third candidate", 6.0, ScoreKind.BM25, 1, "conn_1", Channels: RecallChannel.Lexical, KnowledgeBaseId: "kb_test") { ScoreTrace = new ScoreTrace(Lexical: 6.0, LexicalRank: 3) }
        };

        if (count > 3)
            recallItems = Enumerable.Range(1,count).Select(i=>recallItems[0] with
                { ChunkId=$"chk_{i}", DocumentId=$"doc_{i}", Text=$"sample {i}", Score=100-i }).ToArray();

        var storeMock = new Mock<IKnowledgeBaseStore>();
        storeMock.Setup(x => x.RecallAsync(It.IsAny<RecallRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecallSnapshot(
                "kb_test", 1, 1, 1, recallItems,
                ExecutedChannels: RecallChannel.Lexical,
                FilterStats: filterStats));

        var leaseMock = new Mock<IStorageLease>();
        leaseMock.SetupGet(x => x.Store).Returns(storeMock.Object);
        leaseMock.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var storageMgrMock = new Mock<IKnowledgeBaseStorageManager>();
        storageMgrMock.Setup(x => x.AcquireLeaseAsync("kb_test", StorageAccess.ReadOnly, It.IsAny<CancellationToken>()))
            .ReturnsAsync(leaseMock.Object);

        return new KnowledgeBaseSearchService(
            catalog: catalogMock.Object,
            storageManager: storageMgrMock.Object,
            rerankService: rerankService,
            traceRingBuffer: ringBuffer);
    }
}
