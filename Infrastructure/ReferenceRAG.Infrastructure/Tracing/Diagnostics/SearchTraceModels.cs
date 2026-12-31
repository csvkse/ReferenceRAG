using System;
using System.Collections.Generic;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;

namespace ReferenceRAG.Core.Tracing.Diagnostics;

/// <summary>
/// L1 环形缓冲中单次检索的不可变脱敏追踪记录（不含文档正文 Excerpt）。
/// </summary>
public sealed record SearchTraceRecord
{
    public required string TraceId { get; init; }
    public DateTimeOffset RecordedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string EntryPoint { get; init; } // "kb_search" | "mcp" | "chat" | "workflow"
    public required string RequestedMode { get; init; }
    public required string Outcome { get; init; }     // "matched" | "no_match" | "insufficient_evidence" | "error"
    public required string Completeness { get; init; }// "complete" | "partial" | "error"
    public string? QueryPreview { get; init; }
    public string? QueryHash { get; init; }
    public int QueryLength { get; init; }
    public IReadOnlyList<string> KnowledgeBaseIds { get; init; } = Array.Empty<string>();
    public long TotalMs { get; init; }
    public int HitCount { get; init; }
    public bool Degraded { get; init; }
    public bool IndexDegraded { get; init; }
    public bool EarlyPruned { get; init; }
    public bool RerankExecuted { get; init; }
    public bool RerankDegraded { get; init; }
    public string? DegradationReason { get; init; }
    public IReadOnlyList<DegradationCauseDto> DegradationCauses { get; init; } = Array.Empty<DegradationCauseDto>();
    public string? ErrorType { get; init; }
    public RecallFilterStats? AggregatedFilterStats { get; init; }
    public required TimingChain TimingChain { get; init; }
    public IReadOnlyList<HitScoreTraceSummary> HitTraces { get; init; } = Array.Empty<HitScoreTraceSummary>();
    public IReadOnlyList<CandidateTraceSummary> CandidateTraces { get; init; } = Array.Empty<CandidateTraceSummary>();
}

/// <summary>结构化单条降级原因，避免多因降级时被首因覆盖。</summary>
public sealed record DegradationCauseDto(
    string Phase,
    string Code,
    string Message,
    string? KnowledgeBaseId = null,
    string? SpecId = null);

/// <summary>脱敏的中间候选流转与淘汰轨迹（仅含标识、各阶段名次与淘汰原因）。</summary>
public sealed record CandidateTraceSummary(
    string KnowledgeBaseId,
    string ChunkId,
    int? PostFusionRank,
    int? PostRerankRank,
    string? DroppedBy);

/// <summary>
/// 单条命中的精简评分轨迹（仅保留标识、分数与 ScoreTrace，严禁携带文档正文 Excerpt）。
/// </summary>
public sealed record HitScoreTraceSummary(
    int Rank,
    string KnowledgeBaseId,
    string DocumentId,
    string ChunkId,
    double FinalScore,
    IReadOnlyList<string> Channels,
    ScoreTrace? ScoreTrace);

public sealed record SearchTraceSummaryDto
{
    public int BufferCapacity { get; init; }
    public int BufferedCount { get; init; }
    public long TotalRecordedSinceBoot { get; init; }
    public long TotalEvictedSinceBoot { get; init; }
    public int MatchedCount { get; init; }
    public int? WindowMinutes { get; init; }
    public long SlowThresholdMs { get; init; }
    public LatencySummaryDto LatencyMs { get; init; } = new();
    public PhaseP95SummaryDto PhaseP95Ms { get; init; } = new();
    public IReadOnlyDictionary<string, PhaseDetailStatsDto> PhaseStats { get; init; } = new Dictionary<string, PhaseDetailStatsDto>();
    public IReadOnlyList<KbTraceStatsDto> KbStats { get; init; } = Array.Empty<KbTraceStatsDto>();
    public IReadOnlyDictionary<string, int> Outcomes { get; init; } = new Dictionary<string, int>();
    public DegradationSummaryDto Degradation { get; init; } = new();
    public FilterPruningSummaryDto FilterPruning { get; init; } = new();
    public IReadOnlyList<SlowQuerySummaryDto> SlowQueries { get; init; } = Array.Empty<SlowQuerySummaryDto>();
}

public sealed record LatencySummaryDto
{
    public double Avg { get; init; }
    public long P50 { get; init; }
    public long P95 { get; init; }
    public long P99 { get; init; }
    public long Max { get; init; }
}

public sealed record PhaseP95SummaryDto
{
    public long Embed { get; init; }
    public long KbRecall { get; init; }
    public long Fusion { get; init; }
    public long Rerank { get; init; }
    public long Assembly { get; init; }
}

public sealed record PhaseDetailStatsDto(int Count, int ErrorCount, long P50, long P95);

public sealed record KbTraceStatsDto(
    string KnowledgeBaseId,
    int QueryCount,
    int DegradedCount,
    long P50Ms,
    long P95Ms);

public sealed record DegradationSummaryDto
{
    public int TotalDegraded { get; init; }
    public double DegradedRate { get; init; }
    public int RerankDegradedCount { get; init; }
    public int IndexDegradedCount { get; init; }
    public IReadOnlyList<ReasonCountDto> ByReason { get; init; } = Array.Empty<ReasonCountDto>();
}

public sealed record ReasonCountDto(string Reason, int Count);

public sealed record FilterPruningSummaryDto
{
    public int QueriesWithFilter { get; init; }
    public long TotalPreFilter { get; init; }
    public long TotalPostFilter { get; init; }
    public long TotalFilteredByDate { get; init; }
    public long TotalFilteredByCategory { get; init; }
    public long TotalFilteredBySource { get; init; }
    public int ZeroPostFilterCount { get; init; }
}

public sealed record SlowQuerySummaryDto
{
    public required string TraceId { get; init; }
    public DateTimeOffset RecordedAtUtc { get; init; }
    public long TotalMs { get; init; }
    public string? Verdict { get; init; }
    public required string RequestedMode { get; init; }
    public bool Degraded { get; init; }
    public string? QueryPreview { get; init; }
    public int HitCount { get; init; }
}
