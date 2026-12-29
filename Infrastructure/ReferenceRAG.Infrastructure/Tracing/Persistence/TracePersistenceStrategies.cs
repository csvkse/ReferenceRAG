using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Core.Tracing.Persistence;

public sealed class TailBasedSamplingStrategy : ITraceSamplingStrategy
{
    private readonly TraceSamplingOptions _options;

    public TailBasedSamplingStrategy(TraceSamplingOptions options)
    {
        _options = options;
    }

    public SamplingDecision ShouldPersist(TraceEnvelope envelope, TracePersistenceState state)
    {
        if (state is TracePersistenceState.CircuitOpen or TracePersistenceState.Draining or TracePersistenceState.Stopped)
            return new SamplingDecision(false, $"state:{state}");

        // Ingestion jobs: always capture errors, degraded, and slow (>=200ms); sample fast normal ingestions at 5% to prevent 30k-file DB bloat
        if (string.Equals(envelope.PipelineType, "ingestion", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(envelope.Status, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(envelope.Status, "degraded", StringComparison.OrdinalIgnoreCase)
                || envelope.Chain.TotalMs >= 200)
                return new SamplingDecision(true, "ingestion_priority");

            var ingHash = Math.Abs(StringComparer.Ordinal.GetHashCode(envelope.Chain.TraceId ?? string.Empty));
            return (ingHash % 100) < 5
                ? new SamplingDecision(true, "ingestion_sampled")
                : new SamplingDecision(false, "ingestion_sampled_out");
        }

        // Scoped AI analysis workflows are low-volume high-value runs: always persist 100% for auditability
        if (string.Equals(envelope.PipelineType, "ai_analysis", StringComparison.OrdinalIgnoreCase))
            return new SamplingDecision(true, "ai_analysis_always");

        var isError = string.Equals(envelope.Status, "error", StringComparison.OrdinalIgnoreCase);
        if (isError && _options.AlwaysCaptureErrors)
            return new SamplingDecision(true, "error");

        var isDegraded = string.Equals(envelope.Status, "degraded", StringComparison.OrdinalIgnoreCase)
                         || !string.IsNullOrWhiteSpace(envelope.DegradeReason);
        if (isDegraded && _options.AlwaysCaptureDegraded)
            return new SamplingDecision(true, "degraded");

        var summary = envelope.Chain.Summary;
        var isColdStart = summary != null && (summary.ColdStartMs > 0 || summary.IndexBuildMs > 0);
        if (isColdStart && _options.AlwaysCaptureColdStart)
            return new SamplingDecision(true, "cold_start");

        var slowThreshold = state == TracePersistenceState.Degraded
            ? _options.SlowThresholdMs * 2
            : _options.SlowThresholdMs;
        if (envelope.Chain.TotalMs >= slowThreshold)
            return new SamplingDecision(true, "slow");

        // Tighten under backpressure or degraded states: drop normal fast traces
        if (state is TracePersistenceState.Backpressure or TracePersistenceState.Degraded or TracePersistenceState.Recovering)
            return new SamplingDecision(false, $"tightened:{state}");

        if (_options.NormalSampleRate >= 1.0)
            return new SamplingDecision(true, "always");
        if (_options.NormalSampleRate <= 0.0)
            return new SamplingDecision(false, "rate_zero");

        // Deterministic hash-based sampling on TraceId for consistency
        var hash = Math.Abs(StringComparer.Ordinal.GetHashCode(envelope.Chain.TraceId ?? string.Empty));
        var bucket = (hash % 10000) / 10000.0;
        return bucket < _options.NormalSampleRate
            ? new SamplingDecision(true, "sampled")
            : new SamplingDecision(false, "sampled_out");
    }
}

public sealed class DefaultTraceSanitizationStrategy : ITraceSanitizationStrategy
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly TraceSanitizationOptions _options;

    public DefaultTraceSanitizationStrategy(TraceSanitizationOptions options)
    {
        _options = options;
    }

    public SanitizedTraceRecord Sanitize(TraceEnvelope envelope)
    {
        var chain = envelope.Chain;
        var maxSpans = Math.Max(1, _options.MaxSpans);
        var maxDetail = Math.Max(32, _options.MaxDetailLength);

        var isTruncated = chain.Spans.Count > maxSpans;
        var sanitizedSpans = new List<TimingSpan>(Math.Min(chain.Spans.Count, maxSpans));
        var count = Math.Min(chain.Spans.Count, maxSpans);

        for (var i = 0; i < count; i++)
        {
            var s = chain.Spans[i];
            var detail = s.Detail;
            if (!string.IsNullOrEmpty(detail) && detail.Length > maxDetail)
            {
                detail = detail[..maxDetail] + "...";
                isTruncated = true;
            }

            sanitizedSpans.Add(new TimingSpan
            {
                Id = s.Id,
                ParentId = s.ParentId,
                Name = s.Name,
                DisplayName = s.DisplayName,
                Category = s.Category,
                StartMs = s.StartMs,
                DurationMs = s.DurationMs,
                SelfMs = s.SelfMs,
                WaitMs = s.WaitMs,
                ColdStart = s.ColdStart,
                InputCount = s.InputCount,
                OutputCount = s.OutputCount,
                Detail = detail,
                Attributes = SanitizeAttributes(s.Attributes, maxDetail)
            });
        }

        var rawJson = JsonSerializer.SerializeToUtf8Bytes(sanitizedSpans, JsonOptions);
        string encoding;
        byte[] payload;

        if (rawJson.Length >= _options.GzipThresholdBytes)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(rawJson, 0, rawJson.Length);
            }
            payload = ms.ToArray();
            encoding = "gzip+json";
        }
        else
        {
            payload = rawJson;
            encoding = "json";
        }

        var (preview, queryHash) = MaskQuery(envelope.QueryText, _options.QueryStorageMode);
        var summary = chain.Summary;

        return new SanitizedTraceRecord
        {
            TraceId = string.IsNullOrWhiteSpace(chain.TraceId) ? Guid.NewGuid().ToString("N") : chain.TraceId,
            CreatedAtUtcMs = envelope.CreatedAtUtc.ToUnixTimeMilliseconds(),
            PipelineType = string.IsNullOrWhiteSpace(envelope.PipelineType) ? "search" : envelope.PipelineType,
            Endpoint = envelope.Endpoint,
            KnowledgeBaseId = envelope.KnowledgeBaseId,
            DocumentId = envelope.DocumentId,
            ScopeKind = envelope.ScopeKind,
            SearchMode = envelope.SearchMode,
            Status = envelope.Status,
            DegradeReason = envelope.DegradeReason,
            ErrorCode = envelope.ErrorCode,
            ErrorMessage = Truncate(envelope.ErrorMessage, 512),
            QueryPreview = preview,
            QueryHash = queryHash,
            TotalMs = chain.TotalMs,
            PureRetrievalMs = summary?.PureRetrievalMs ?? 0,
            ModelLoadMs = summary?.ModelLoadMs ?? 0,
            ColdStartMs = summary?.ColdStartMs ?? 0,
            IndexBuildMs = summary?.IndexBuildMs ?? 0,
            LockWaitMs = summary?.LockWaitMs ?? 0,
            IoMs = summary?.IoMs ?? 0,
            CpuMs = summary?.CpuMs ?? 0,
            UnattributedMs = chain.UnattributedMs,
            Verdict = summary?.Verdict,
            ResultCount = envelope.ResultCount,
            MaxHop = envelope.MaxHop,
            SpanCount = chain.Spans.Count,
            IsTruncated = isTruncated,
            PayloadEncoding = encoding,
            SpansPayload = payload,
            SchemaVersion = 1
        };
    }

    private static Dictionary<string, string>? SanitizeAttributes(Dictionary<string, string>? attrs, int maxLen)
    {
        if (attrs == null || attrs.Count == 0) return null;
        var result = new Dictionary<string, string>(attrs.Count, StringComparer.Ordinal);
        foreach (var kv in attrs)
        {
            if (kv.Key.Contains("token", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Contains("key", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                result[kv.Key] = "***";
                continue;
            }
            result[kv.Key] = Truncate(kv.Value, maxLen) ?? string.Empty;
        }
        return result;
    }

    private static (string? Preview, string? Hash) MaskQuery(string? query, QueryStorageMode mode)
    {
        if (string.IsNullOrWhiteSpace(query)) return (null, null);
        var trimmed = query.Trim();
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        var hash = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();

        return mode switch
        {
            QueryStorageMode.Plain => (Truncate(trimmed, 128), hash),
            QueryStorageMode.Sha256Only => ($"sha256:{hash} (len={trimmed.Length})", hash),
            _ => (trimmed.Length <= 4 ? $"{trimmed}***" : $"{trimmed[..4]}*** (len={trimmed.Length})", hash)
        };
    }

    private static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLen) return value;
        return value[..maxLen] + "...";
    }
}

public sealed class DefaultTraceRetentionStrategy : ITraceRetentionStrategy
{
    private readonly TraceRetentionOptions _options;

    public DefaultTraceRetentionStrategy(TraceRetentionOptions options)
    {
        _options = options;
    }

    public async Task<int> ExecuteCleanupAsync(ITraceStorageAdapter adapter, CancellationToken ct = default)
    {
        var totalPurged = 0;
        var batchSize = Math.Max(50, _options.PurgeBatchSize);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, _options.RetentionDays));

        // 1. Chunked TTL purge (at most 10 batches per cycle to avoid long I/O bursts)
        for (var i = 0; i < 10 && !ct.IsCancellationRequested; i++)
        {
            var deleted = await adapter.PurgeExpiredAsync(cutoff, batchSize, ct);
            totalPurged += deleted;
            if (deleted < batchSize) break;
            await Task.Delay(50, ct);
        }

        // 2. Quota enforcement
        var maxBytes = (long)Math.Max(16, _options.MaxDatabaseSizeMb) * 1024L * 1024L;
        for (var i = 0; i < 5 && !ct.IsCancellationRequested; i++)
        {
            var size = await adapter.GetDatabaseSizeBytesAsync(ct);
            if (size <= maxBytes) break;
            var deleted = await adapter.PurgeOldestAsync(batchSize, ct);
            totalPurged += deleted;
            if (deleted == 0) break;
            await Task.Delay(50, ct);
        }

        await adapter.TryCheckpointAsync(ct);
        return totalPurged;
    }
}
