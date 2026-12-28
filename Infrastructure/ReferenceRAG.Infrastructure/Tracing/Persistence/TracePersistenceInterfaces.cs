using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Core.Tracing.Persistence;

public readonly record struct SamplingDecision(bool ShouldPersist, string Reason);

public interface ITraceRecorder
{
    /// <summary>
    /// Non-blocking hot-path handoff. Never throws and never awaits disk I/O.
    /// </summary>
    bool TryRecord(TraceEnvelope envelope);

    TracePersistenceHealth GetHealthSnapshot();
}

public interface ITraceSamplingStrategy
{
    SamplingDecision ShouldPersist(TraceEnvelope envelope, TracePersistenceState state);
}

public interface ITraceSanitizationStrategy
{
    SanitizedTraceRecord Sanitize(TraceEnvelope envelope);
}

public interface ITraceStorageAdapter : IDisposable
{
    string Name { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task WriteBatchAsync(IReadOnlyList<SanitizedTraceRecord> batch, CancellationToken ct = default);
    Task<TracePageResult> QueryAsync(TraceQueryFilter filter, CancellationToken ct = default);
    Task<TraceDetailResult?> GetByTraceIdAsync(string traceId, CancellationToken ct = default);
    Task<int> PurgeExpiredAsync(DateTimeOffset cutoffUtc, int maxRows, CancellationToken ct = default);
    Task<int> PurgeOldestAsync(int maxRows, CancellationToken ct = default);
    Task<int> PurgeAllAsync(CancellationToken ct = default);
    Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default);
    Task TryCheckpointAsync(CancellationToken ct = default);
}

public interface ITraceRetentionStrategy
{
    Task<int> ExecuteCleanupAsync(ITraceStorageAdapter adapter, CancellationToken ct = default);
}
