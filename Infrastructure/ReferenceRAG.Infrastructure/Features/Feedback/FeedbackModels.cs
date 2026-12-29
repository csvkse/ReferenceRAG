using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Core.Features.Feedback;

public enum FeedbackState
{
    Active = 0,
    StaleVersion = 1,
    Reanchored = 2,
    Archived = 3
}

public sealed record UpsertFeedbackRequest
{
    public required string KnowledgeBaseId { get; init; }
    public required string TargetType { get; init; } // "document" | "chunk"
    public required string TargetId { get; init; }   // documentId or chunkId
    public string? ChunkDigest { get; init; }
    public string ReviewerId { get; init; } = "default";
    public int Rating { get; init; }                 // -2..+2
    public string? Label { get; init; }              // excellent | good | neutral | low_quality | anomaly
    public string? AnomalyType { get; init; }        // garbled | outdated | duplicate | noise | incorrect
    public string? Note { get; init; }
}

public sealed class FeedbackRecord
{
    public long Id { get; init; }
    public string KnowledgeBaseId { get; init; } = string.Empty;
    public string TargetType { get; init; } = string.Empty;
    public string TargetId { get; init; } = string.Empty;
    public string? ChunkDigest { get; init; }
    public string ReviewerId { get; init; } = "default";
    public int Rating { get; init; }
    public string Label { get; init; } = "neutral";
    public string? AnomalyType { get; init; }
    public string? Note { get; init; }
    public string State { get; init; } = "active";
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed class FeedbackAggregate
{
    public string KnowledgeBaseId { get; init; } = string.Empty;
    public string TargetType { get; init; } = string.Empty;
    public string TargetId { get; init; } = string.Empty;
    public string? ChunkDigest { get; init; }
    public double AverageRating { get; init; }
    public int Count { get; init; }
    public string DominantLabel { get; init; } = "neutral";
    public bool HasAnomaly { get; init; }
    public string? LatestNote { get; init; }
}

public sealed record FeedbackScoreResult(
    double FinalScore,
    double Multiplier,
    string? Label,
    bool IsAnomaly,
    string? NotePreview);

public sealed record SearchHitLog
{
    public required string TraceId { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string KnowledgeBaseId { get; init; }
    public required string DocumentId { get; init; }
    public string? SourceKey { get; init; }
    public required string ChunkId { get; init; }
    public string? ChunkDigest { get; init; }
    public int Rank { get; init; }
    public double BaseScore { get; init; }
    public double FeedbackMultiplier { get; init; } = 1.0;
    public double FinalScore { get; init; }
}

public sealed class FeedbackPageResult
{
    public int Page { get; init; }
    public int PageSize { get; init; }
    public long TotalCount { get; init; }
    public List<FeedbackRecord> Items { get; init; } = new();
}

public sealed class HitHistoryPageResult
{
    public int Page { get; init; }
    public int PageSize { get; init; }
    public long TotalCount { get; init; }
    public List<SearchHitLog> Items { get; init; } = new();
}

public interface IFeedbackStorageAdapter : IDisposable
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<FeedbackRecord> UpsertFeedbackAsync(UpsertFeedbackRequest request, CancellationToken ct = default);
    Task<bool> ArchiveFeedbackAsync(long id, CancellationToken ct = default);
    Task<FeedbackPageResult> QueryFeedbackAsync(string? kbId, string? targetType, string? label, int page, int pageSize, CancellationToken ct = default);
    Task<IReadOnlyList<FeedbackAggregate>> LoadActiveAggregatesAsync(CancellationToken ct = default);
    Task WriteHitLogsBatchAsync(IReadOnlyList<SearchHitLog> batch, CancellationToken ct = default);
    Task<HitHistoryPageResult> QueryHitHistoryAsync(string? kbId, string? documentId, string? chunkId, int page, int pageSize, CancellationToken ct = default);
    Task<int> PurgeExpiredHitLogsAsync(DateTimeOffset cutoffUtc, int maxRows, CancellationToken ct = default);
    Task TryCheckpointAsync(CancellationToken ct = default);
}

public interface IFeedbackCacheAdapter
{
    bool TryGetKbFeedback(string kbId, out FeedbackAggregate? agg);
    bool TryGetConnectorFeedback(string kbId, string connectorId, out FeedbackAggregate? agg);
    bool TryGetPathPrefixFeedback(string kbId, string? sourceKey, out FeedbackAggregate? agg);
    bool TryGetDocumentFeedback(string kbId, string documentId, out FeedbackAggregate? agg);
    bool TryGetChunkFeedback(string kbId, string chunkId, string? digest, out FeedbackAggregate? agg);
    void ReplaceAll(IReadOnlyList<FeedbackAggregate> aggregates);
}

public interface IFeedbackScoringStrategy
{
    FeedbackScoreResult Evaluate(double baseScore, FeedbackAggregate? docFb, FeedbackAggregate? chunkFb);
}

public interface IHitHistoryRecorder
{
    bool TryRecordHits(IReadOnlyList<SearchHitLog> hits);
}

public sealed class BoundedTanhBoostStrategy : IFeedbackScoringStrategy
{
    public static readonly BoundedTanhBoostStrategy Default = new();

    public double DocWeight { get; }
    public double ChunkWeight { get; }
    public double MinMultiplier { get; }
    public double MaxMultiplier { get; }

    public BoundedTanhBoostStrategy(
        double docWeight = 0.35,
        double chunkWeight = 0.65,
        double minMultiplier = 0.55,
        double maxMultiplier = 1.35)
    {
        DocWeight = docWeight;
        ChunkWeight = chunkWeight;
        MinMultiplier = minMultiplier;
        MaxMultiplier = maxMultiplier;
    }

    public FeedbackScoreResult Evaluate(double baseScore, FeedbackAggregate? docFb, FeedbackAggregate? chunkFb)
        => EvaluateHierarchical(baseScore, null, null, null, docFb, chunkFb);

    public FeedbackScoreResult EvaluateHierarchical(
        double baseScore,
        FeedbackAggregate? kbFb,
        FeedbackAggregate? connectorFb,
        FeedbackAggregate? pathFb,
        FeedbackAggregate? docFb,
        FeedbackAggregate? chunkFb)
    {
        if (kbFb == null && connectorFb == null && pathFb == null && docFb == null && chunkFb == null)
            return new FeedbackScoreResult(baseScore, 1.0, null, false, null);

        static double Weighted(FeedbackAggregate? fb, double w)
            => fb != null ? w * fb.AverageRating * ((double)fb.Count / (fb.Count + 1.0)) : 0.0;

        double effective = Weighted(kbFb, 0.05)
                         + Weighted(connectorFb, 0.10)
                         + Weighted(pathFb, 0.15)
                         + Weighted(docFb, 0.25)
                         + Weighted(chunkFb, 0.45);

        double rawMult = 1.0 + 0.35 * Math.Tanh(0.6 * effective);
        double mult = Math.Clamp(rawMult, MinMultiplier, MaxMultiplier);

        bool isAnomaly = (chunkFb?.HasAnomaly ?? false)
                      || (docFb?.HasAnomaly ?? false)
                      || (pathFb?.HasAnomaly ?? false)
                      || (connectorFb?.HasAnomaly ?? false)
                      || (kbFb?.HasAnomaly ?? false);
        if (isAnomaly && mult > 0.75) mult = 0.75;

        var label = chunkFb?.DominantLabel ?? docFb?.DominantLabel ?? pathFb?.DominantLabel ?? connectorFb?.DominantLabel ?? kbFb?.DominantLabel;
        var note = chunkFb?.LatestNote ?? docFb?.LatestNote ?? pathFb?.LatestNote ?? connectorFb?.LatestNote ?? kbFb?.LatestNote;
        if (note != null && note.Length > 120) note = note[..120] + "...";

        return new FeedbackScoreResult(baseScore * mult, Math.Round(mult, 4), label, isAnomaly, note);
    }
}

public sealed class InMemoryFeedbackCacheAdapter : IFeedbackCacheAdapter
{
    private volatile ConcurrentDictionary<string, FeedbackAggregate> _byTarget = new(StringComparer.Ordinal);
    private volatile ConcurrentDictionary<string, FeedbackAggregate> _byDigest = new(StringComparer.Ordinal);

    public bool TryGetKbFeedback(string kbId, out FeedbackAggregate? agg)
        => _byTarget.TryGetValue($"kb:{kbId}:{kbId}", out agg);

    public bool TryGetConnectorFeedback(string kbId, string connectorId, out FeedbackAggregate? agg)
        => _byTarget.TryGetValue($"connector:{kbId}:{connectorId}", out agg);

    public bool TryGetPathPrefixFeedback(string kbId, string? sourceKey, out FeedbackAggregate? agg)
    {
        agg = null;
        if (string.IsNullOrWhiteSpace(sourceKey)) return false;
        var norm = sourceKey.Replace('\\', '/').Trim('/');
        // Longest prefix match walking directory segments (O(depth))
        int idx = norm.Length;
        while (idx > 0)
        {
            var candidate = norm[..idx];
            if (_byTarget.TryGetValue($"path_prefix:{kbId}:{candidate}", out agg))
                return true;
            idx = norm.LastIndexOf('/', idx - 1);
        }
        return false;
    }

    public bool TryGetDocumentFeedback(string kbId, string documentId, out FeedbackAggregate? agg)
        => _byTarget.TryGetValue($"document:{kbId}:{documentId}", out agg);

    public bool TryGetChunkFeedback(string kbId, string chunkId, string? digest, out FeedbackAggregate? agg)
    {
        if (_byTarget.TryGetValue($"chunk:{kbId}:{chunkId}", out agg))
            return true;
        if (!string.IsNullOrEmpty(digest) && _byDigest.TryGetValue($"digest:{kbId}:{digest}", out agg))
            return true;
        agg = null;
        return false;
    }

    public void ReplaceAll(IReadOnlyList<FeedbackAggregate> aggregates)
    {
        var nextTarget = new ConcurrentDictionary<string, FeedbackAggregate>(StringComparer.Ordinal);
        var nextDigest = new ConcurrentDictionary<string, FeedbackAggregate>(StringComparer.Ordinal);
        foreach (var a in aggregates)
        {
            var t = (a.TargetType ?? string.Empty).Trim().ToLowerInvariant();
            var tid = t == "path_prefix" ? a.TargetId.Replace('\\', '/').Trim('/') : a.TargetId;
            nextTarget[$"{t}:{a.KnowledgeBaseId}:{tid}"] = a;
            if (t == "chunk" && !string.IsNullOrWhiteSpace(a.ChunkDigest))
                nextDigest[$"digest:{a.KnowledgeBaseId}:{a.ChunkDigest}"] = a;
        }
        _byTarget = nextTarget;
        _byDigest = nextDigest;
    }
}
