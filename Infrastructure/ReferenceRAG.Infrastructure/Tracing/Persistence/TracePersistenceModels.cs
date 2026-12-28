using System;
using System.Collections.Generic;

namespace ReferenceRAG.Core.Tracing.Persistence;

public enum TracePersistenceState
{
    Initializing = 0,
    Healthy = 1,
    Backpressure = 2,
    Degraded = 3,
    CircuitOpen = 4,
    Recovering = 5,
    Draining = 6,
    Stopped = 7
}

public enum QueryStorageMode
{
    Plain = 0,
    Masked = 1,
    Sha256Only = 2
}

public sealed class TracePersistenceOptions
{
    public bool Enabled { get; set; } = true;
    public string Adapter { get; set; } = "Sqlite";
    public string? FallbackAdapter { get; set; } = "JsonlFile";
    public string? DatabasePath { get; set; }
    public string? FallbackDirectory { get; set; }
    public int QueueCapacity { get; set; } = 1024;
    public int BatchSize { get; set; } = 64;
    public int FlushIntervalMs { get; set; } = 500;
    public int DrainTimeoutMs { get; set; } = 3000;
    public int SlowFlushThresholdMs { get; set; } = 500;
    public int CircuitFailureThreshold { get; set; } = 5;
    public int CircuitBaseCooldownSeconds { get; set; } = 30;
    public int CircuitMaxCooldownSeconds { get; set; } = 300;
    public TraceSamplingOptions Sampling { get; set; } = new();
    public TraceSanitizationOptions Sanitization { get; set; } = new();
    public TraceRetentionOptions Retention { get; set; } = new();
}

public sealed class TraceSamplingOptions
{
    public long SlowThresholdMs { get; set; } = 300;
    public double NormalSampleRate { get; set; } = 0.2;
    public bool AlwaysCaptureErrors { get; set; } = true;
    public bool AlwaysCaptureDegraded { get; set; } = true;
    public bool AlwaysCaptureColdStart { get; set; } = true;
}

public sealed class TraceSanitizationOptions
{
    public QueryStorageMode QueryStorageMode { get; set; } = QueryStorageMode.Masked;
    public int MaxSpans { get; set; } = 128;
    public int MaxDetailLength { get; set; } = 512;
    public int GzipThresholdBytes { get; set; } = 8192;
}

public sealed class TraceRetentionOptions
{
    public int RetentionDays { get; set; } = 14;
    public int MaxDatabaseSizeMb { get; set; } = 256;
    public int PurgeBatchSize { get; set; } = 500;
    public int CleanupIntervalMinutes { get; set; } = 30;
}

/// <summary>
/// Immutable snapshot handed off from the search hot path to the background persistence channel.
/// </summary>
public sealed record TraceEnvelope
{
    public required TimingChain Chain { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public string PipelineType { get; init; } = "search"; // search | ingestion
    public required string Endpoint { get; init; }
    public string? KnowledgeBaseId { get; init; }
    public string? DocumentId { get; init; }
    public string? ScopeKind { get; init; } // all | kb | single_doc | multi_doc | path_prefix
    public string SearchMode { get; init; } = "unknown";
    public string Status { get; init; } = "ok"; // ok | degraded | error
    public string? DegradeReason { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? QueryText { get; init; }
    public int ResultCount { get; init; }
    public int MaxHop { get; init; } = 1;
}

public sealed class SanitizedTraceRecord
{
    public required string TraceId { get; init; }
    public long CreatedAtUtcMs { get; init; }
    public string PipelineType { get; init; } = "search";
    public required string Endpoint { get; init; }
    public string? KnowledgeBaseId { get; init; }
    public string? DocumentId { get; init; }
    public string? ScopeKind { get; init; }
    public required string SearchMode { get; init; }
    public required string Status { get; init; }
    public string? DegradeReason { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? QueryPreview { get; init; }
    public string? QueryHash { get; init; }
    public long TotalMs { get; init; }
    public long PureRetrievalMs { get; init; }
    public long ModelLoadMs { get; init; }
    public long ColdStartMs { get; init; }
    public long IndexBuildMs { get; init; }
    public long LockWaitMs { get; init; }
    public long IoMs { get; init; }
    public long CpuMs { get; init; }
    public long UnattributedMs { get; init; }
    public string? Verdict { get; init; }
    public int ResultCount { get; init; }
    public int MaxHop { get; init; }
    public int SpanCount { get; init; }
    public bool IsTruncated { get; init; }
    public required string PayloadEncoding { get; init; } // json | gzip+json
    public required byte[] SpansPayload { get; init; }
    public int SchemaVersion { get; init; } = 1;
}

public sealed class TracePersistenceHealth
{
    public bool Enabled { get; init; }
    public string Adapter { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public int QueueCount { get; init; }
    public int QueueCapacity { get; init; }
    public long TotalEnqueued { get; init; }
    public long TotalPersisted { get; init; }
    public long TotalSampledOut { get; init; }
    public long TotalDroppedQueueFull { get; init; }
    public long TotalDroppedCircuitOpen { get; init; }
    public long TotalFlushFailures { get; init; }
    public long TotalFallbackWrites { get; init; }
    public long LastFlushDurationMs { get; init; }
    public string? LastError { get; init; }
    public double DatabaseSizeMb { get; init; }
}

public sealed class TraceQueryFilter
{
    public string? PipelineType { get; init; }
    public string? KnowledgeBaseId { get; init; }
    public string? DocumentId { get; init; }
    public string? ScopeKind { get; init; }
    public string? Status { get; init; }
    public string? Verdict { get; init; }
    public long? MinTotalMs { get; init; }
    public string? QueryHash { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

public sealed class TraceSummaryDto
{
    public string TraceId { get; init; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; init; }
    public string PipelineType { get; init; } = "search";
    public string Endpoint { get; init; } = string.Empty;
    public string? KnowledgeBaseId { get; init; }
    public string? DocumentId { get; init; }
    public string? ScopeKind { get; init; }
    public string SearchMode { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? DegradeReason { get; init; }
    public string? ErrorCode { get; init; }
    public string? QueryPreview { get; init; }
    public string? QueryHash { get; init; }
    public long TotalMs { get; init; }
    public long PureRetrievalMs { get; init; }
    public long ModelLoadMs { get; init; }
    public long ColdStartMs { get; init; }
    public long IndexBuildMs { get; init; }
    public long LockWaitMs { get; init; }
    public long IoMs { get; init; }
    public long CpuMs { get; init; }
    public long UnattributedMs { get; init; }
    public string? Verdict { get; init; }
    public int ResultCount { get; init; }
    public int MaxHop { get; init; }
    public int SpanCount { get; init; }
    public bool IsTruncated { get; init; }
}

public sealed class TracePageResult
{
    public int Page { get; init; }
    public int PageSize { get; init; }
    public long TotalCount { get; init; }
    public List<TraceSummaryDto> Items { get; init; } = new();
}

public sealed class TraceDetailResult
{
    public TraceSummaryDto Summary { get; init; } = new();
    public string? ErrorMessage { get; init; }
    public TimingChain TimingChain { get; init; } = new();
}

public sealed class TraceCompareResult
{
    public TraceSummaryDto Left { get; init; } = new();
    public TraceSummaryDto Right { get; init; } = new();
    public long TotalMsDiff { get; init; }
    public long PureRetrievalMsDiff { get; init; }
    public long ModelLoadMsDiff { get; init; }
    public long IoMsDiff { get; init; }
    public long CpuMsDiff { get; init; }
    public long LockWaitMsDiff { get; init; }
    public List<PhaseDiffDto> SpanDiffs { get; init; } = new();
}

public sealed class PhaseDiffDto
{
    public string Name { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public long LeftMs { get; init; }
    public long RightMs { get; init; }
    public long DiffMs { get; init; }
}
