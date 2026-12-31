using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Tracing;
using ReferenceRAG.Core.Tracing.Diagnostics;
using ReferenceRAG.Core.Tracing.Persistence;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 检索链路实时诊断与聚合端点（L1 内存无锁环形缓冲优先 + L2 持久化兜底）。
/// </summary>
[ApiController]
[Route("api/diagnostics/traces")]
[RequireScope("system:read")]
public sealed partial class DiagnosticsTracesController : ControllerBase
{
    private readonly ISearchTraceRingBuffer _ringBuffer;
    private readonly ITraceStorageAdapter? _traceStorage;

    [GeneratedRegex(@"^[A-Za-z0-9_\-\.]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidTraceIdPattern();

    public DiagnosticsTracesController(
        ISearchTraceRingBuffer ringBuffer,
        ITraceStorageAdapter? traceStorage = null)
    {
        _ringBuffer = ringBuffer ?? throw new ArgumentNullException(nameof(ringBuffer));
        _traceStorage = traceStorage;
    }

    /// <summary>
    /// 按 traceId 回查单次检索的完整 TimingChain、ScoreTrace（含 Rerank 排名变化）与过滤剪枝统计。
    /// </summary>
    [HttpGet("{traceId}")]
    public async Task<ActionResult<DiagnosticTraceDetailDto>> GetByTraceId(
        string traceId,
        [FromQuery] bool includePersistedFallback = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(traceId) || !ValidTraceIdPattern().IsMatch(traceId))
        {
            return BadRequest(new { error = "Invalid traceId format.", traceId });
        }

        var l1 = _ringBuffer.TryGet(traceId);
        if (l1 != null)
        {
            return Ok(new DiagnosticTraceDetailDto
            {
                Source = "ring_buffer",
                TraceId = l1.TraceId,
                RecordedAtUtc = l1.RecordedAtUtc,
                EntryPoint = l1.EntryPoint,
                RequestedMode = l1.RequestedMode,
                Outcome = l1.Outcome,
                Completeness = l1.Completeness,
                QueryPreview = l1.QueryPreview,
                QueryHash = l1.QueryHash,
                QueryLength = l1.QueryLength,
                KnowledgeBaseIds = l1.KnowledgeBaseIds,
                TotalMs = l1.TotalMs,
                HitCount = l1.HitCount,
                Degraded = l1.Degraded,
                IndexDegraded = l1.IndexDegraded,
                EarlyPruned = l1.EarlyPruned,
                RerankExecuted = l1.RerankExecuted,
                RerankDegraded = l1.RerankDegraded,
                DegradationReason = l1.DegradationReason,
                ErrorType = l1.ErrorType,
                AggregatedFilterStats = l1.AggregatedFilterStats,
                TimingChain = l1.TimingChain,
                HitTraces = l1.HitTraces
            });
        }

        if (includePersistedFallback && _traceStorage != null)
        {
            var l2 = await _traceStorage.GetByTraceIdAsync(traceId, ct);
            if (l2 != null)
            {
                var kbIds = string.IsNullOrWhiteSpace(l2.Summary.KnowledgeBaseId)
                    ? Array.Empty<string>()
                    : new[] { l2.Summary.KnowledgeBaseId };

                return Ok(new DiagnosticTraceDetailDto
                {
                    Source = "persisted_storage",
                    TraceId = l2.Summary.TraceId,
                    RecordedAtUtc = l2.Summary.CreatedAtUtc,
                    EntryPoint = string.IsNullOrWhiteSpace(l2.Summary.Endpoint) ? "persisted" : l2.Summary.Endpoint,
                    RequestedMode = l2.Summary.SearchMode,
                    Outcome = l2.Summary.Status,
                    Completeness = string.Equals(l2.Summary.Status, "ok", StringComparison.OrdinalIgnoreCase) ? "complete" : "partial",
                    QueryPreview = l2.Summary.QueryPreview,
                    QueryHash = l2.Summary.QueryHash,
                    KnowledgeBaseIds = kbIds,
                    TotalMs = l2.Summary.TotalMs,
                    HitCount = l2.Summary.ResultCount,
                    Degraded = !string.IsNullOrWhiteSpace(l2.Summary.DegradeReason)
                               || string.Equals(l2.Summary.Status, "degraded", StringComparison.OrdinalIgnoreCase),
                    DegradationReason = l2.Summary.DegradeReason,
                    ErrorType = l2.Summary.ErrorCode,
                    TimingChain = l2.TimingChain,
                    HitTraces = Array.Empty<HitScoreTraceSummary>()
                });
            }
        }

        return NotFound(new { error = "Trace not found", traceId });
    }

    /// <summary>
    /// 聚合 L1 环形缓冲内的近期检索指标：延迟分位、各阶段 P95、降级分布、过滤剪枝漏斗与慢查询 Top-N。
    /// </summary>
    [HttpGet("summary")]
    public ActionResult<SearchTraceSummaryDto> GetSummary(
        [FromQuery] int? windowMinutes = null,
        [FromQuery] long? slowThresholdMs = null,
        [FromQuery] int topSlow = 10,
        [FromQuery] string? kbId = null)
    {
        if (windowMinutes.HasValue && (windowMinutes.Value < 1 || windowMinutes.Value > 1440))
        {
            return BadRequest(new { error = "windowMinutes must be between 1 and 1440." });
        }
        if (slowThresholdMs.HasValue && (slowThresholdMs.Value < 10 || slowThresholdMs.Value > 60000))
        {
            return BadRequest(new { error = "slowThresholdMs must be between 10 and 60000." });
        }
        if (topSlow < 1 || topSlow > 50)
        {
            return BadRequest(new { error = "topSlow must be between 1 and 50." });
        }

        var summary = _ringBuffer.BuildSummary(
            windowMinutes: windowMinutes,
            slowThresholdMs: slowThresholdMs,
            topSlow: topSlow,
            kbId: kbId);
        return Ok(summary);
    }
}

public sealed record DiagnosticTraceDetailDto
{
    public required string Source { get; init; } // "ring_buffer" | "persisted_storage"
    public required string TraceId { get; init; }
    public DateTimeOffset RecordedAtUtc { get; init; }
    public required string EntryPoint { get; init; }
    public required string RequestedMode { get; init; }
    public required string Outcome { get; init; }
    public required string Completeness { get; init; }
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
    public string? ErrorType { get; init; }
    public RecallFilterStats? AggregatedFilterStats { get; init; }
    public required TimingChain TimingChain { get; init; }
    public IReadOnlyList<HitScoreTraceSummary> HitTraces { get; init; } = Array.Empty<HitScoreTraceSummary>();
}
