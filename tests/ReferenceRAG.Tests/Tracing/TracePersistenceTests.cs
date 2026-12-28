using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Tracing;
using ReferenceRAG.Core.Tracing.Persistence;
using Xunit;

namespace ReferenceRAG.Tests.Tracing;

public sealed class TracePersistenceTests
{
    private static TimingChain CreateSampleChain(string traceId, long totalMs, bool coldStart = false, int spanCount = 3)
    {
        var spans = new List<TimingSpan>();
        for (var i = 0; i < spanCount; i++)
        {
            spans.Add(new TimingSpan
            {
                Id = $"s{i + 1:D2}",
                Name = $"phase.{i}",
                DisplayName = $"Phase {i}",
                Category = i == 0 && coldStart ? SpanCategory.ModelLoad : SpanCategory.Cpu,
                StartMs = i * 10,
                DurationMs = 10,
                SelfMs = 10,
                ColdStart = i == 0 && coldStart,
                Detail = $"detail-{i}"
            });
        }

        return new TimingChain
        {
            TraceId = traceId,
            TotalMs = totalMs,
            UnattributedMs = 0,
            Spans = spans,
            Summary = new TimingChainSummary
            {
                ColdStartMs = coldStart ? 10 : 0,
                PureRetrievalMs = totalMs,
                Verdict = coldStart ? "冷启动" : "正常"
            }
        };
    }

    [Fact]
    public void StateMachine_OpensCircuitAfterThreshold_AndRecoversAfterCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        var opts = new TracePersistenceOptions
        {
            CircuitFailureThreshold = 3,
            CircuitBaseCooldownSeconds = 30,
            CircuitMaxCooldownSeconds = 300
        };
        var fsm = new TracePersistenceStateMachine(opts, () => now);

        Assert.Equal(TracePersistenceState.Initializing, fsm.CurrentState);
        fsm.MarkInitialized();
        Assert.Equal(TracePersistenceState.Healthy, fsm.CurrentState);

        fsm.OnFlushFailure(new IOException("disk busy 1"));
        Assert.Equal(TracePersistenceState.Degraded, fsm.CurrentState);
        fsm.OnFlushFailure(new IOException("disk busy 2"));
        Assert.Equal(TracePersistenceState.Degraded, fsm.CurrentState);
        fsm.OnFlushFailure(new IOException("disk busy 3"));
        Assert.Equal(TracePersistenceState.CircuitOpen, fsm.CurrentState);

        // Before cooldown
        Assert.False(fsm.TryTransitionToRecovering());
        Assert.Equal(TracePersistenceState.CircuitOpen, fsm.CurrentState);

        // After 30s cooldown
        now = now.AddSeconds(31);
        Assert.True(fsm.TryTransitionToRecovering());
        Assert.Equal(TracePersistenceState.Recovering, fsm.CurrentState);

        // Probe succeeds -> Healthy
        fsm.OnFlushSuccess(10, 0.1);
        Assert.Equal(TracePersistenceState.Healthy, fsm.CurrentState);
    }

    [Fact]
    public void TailBasedSampling_AlwaysCapturesErrorsDegradedSlowAndTightensOnBackpressure()
    {
        var strategy = new TailBasedSamplingStrategy(new TraceSamplingOptions
        {
            SlowThresholdMs = 800,
            NormalSampleRate = 1.0,
            AlwaysCaptureErrors = true,
            AlwaysCaptureDegraded = true,
            AlwaysCaptureColdStart = true
        });

        var errEnv = new TraceEnvelope
        {
            Chain = CreateSampleChain("t-err", 50),
            Endpoint = "/api/ai/query",
            Status = "error"
        };
        Assert.True(strategy.ShouldPersist(errEnv, TracePersistenceState.Backpressure).ShouldPersist);

        var fastEnv = new TraceEnvelope
        {
            Chain = CreateSampleChain("t-fast", 40),
            Endpoint = "/api/ai/query",
            Status = "ok"
        };
        Assert.True(strategy.ShouldPersist(fastEnv, TracePersistenceState.Healthy).ShouldPersist);
        Assert.False(strategy.ShouldPersist(fastEnv, TracePersistenceState.Backpressure).ShouldPersist);
        Assert.False(strategy.ShouldPersist(fastEnv, TracePersistenceState.CircuitOpen).ShouldPersist);
    }

    [Fact]
    public void Sanitization_MasksQuery_CapsSpans_AndCompressesLargePayloads()
    {
        var strategy = new DefaultTraceSanitizationStrategy(new TraceSanitizationOptions
        {
            QueryStorageMode = QueryStorageMode.Masked,
            MaxSpans = 5,
            MaxDetailLength = 32,
            GzipThresholdBytes = 256
        });

        var env = new TraceEnvelope
        {
            Chain = CreateSampleChain("t-large", 1200, spanCount: 12),
            Endpoint = "/api/ai/query",
            QueryText = "敏感商业机密检索词"
        };

        var record = strategy.Sanitize(env);
        Assert.True(record.IsTruncated);
        Assert.Equal(12, record.SpanCount);
        Assert.StartsWith("敏感商业***", record.QueryPreview);
        Assert.NotNull(record.QueryHash);
        Assert.Equal("gzip+json", record.PayloadEncoding);
    }

    [Fact]
    public async Task SqliteAdapter_RoundTrips_BatchWrite_Query_Detail_AndPurge()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"lwt-trace-test-{Guid.NewGuid():N}.db");
        try
        {
            using var adapter = new SqliteTraceStorageAdapter(tempDb);
            await adapter.InitializeAsync();

            var san = new DefaultTraceSanitizationStrategy(new TraceSanitizationOptions
            {
                GzipThresholdBytes = 128
            });

            var r1 = san.Sanitize(new TraceEnvelope
            {
                Chain = CreateSampleChain("trace-001", 150),
                Endpoint = "/api/ai/query",
                KnowledgeBaseId = "kb-1",
                Status = "ok",
                QueryText = "青云探测器",
                ResultCount = 5,
                MaxHop = 2
            });
            var r2 = san.Sanitize(new TraceEnvelope
            {
                Chain = CreateSampleChain("trace-002", 1450, coldStart: true),
                Endpoint = "/api/ai/query",
                KnowledgeBaseId = "kb-1",
                Status = "degraded",
                DegradeReason = "vector_coverage_incomplete",
                QueryText = "星海",
                ResultCount = 2,
                MaxHop = 1
            });

            await adapter.WriteBatchAsync(new[] { r1, r2 });

            var page = await adapter.QueryAsync(new TraceQueryFilter { Status = "degraded", Page = 1, PageSize = 10 });
            Assert.Equal(1, page.TotalCount);
            Assert.Equal("trace-002", page.Items[0].TraceId);
            Assert.Equal("vector_coverage_incomplete", page.Items[0].DegradeReason);

            var detail = await adapter.GetByTraceIdAsync("trace-001");
            Assert.NotNull(detail);
            Assert.Equal(3, detail!.TimingChain.Spans.Count);
            Assert.Equal(2, detail.Summary.MaxHop);

            var deleted = await adapter.PurgeAllAsync();
            Assert.Equal(2, deleted);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
            try { File.Delete(tempDb + "-wal"); } catch { }
            try { File.Delete(tempDb + "-shm"); } catch { }
        }
    }
}
