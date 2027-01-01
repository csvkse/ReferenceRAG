using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace ReferenceRAG.Core.Tracing.Diagnostics;

public interface ISearchTraceRingBuffer
{
    SearchTraceRingBufferOptions Options { get; }
    int Capacity { get; }
    long TotalRecorded { get; }
    long TotalEvicted { get; }

    void Record(SearchTraceRecord record);
    SearchTraceRecord? TryGet(string traceId);
    IReadOnlyList<SearchTraceRecord> Snapshot();
    SearchTraceSummaryDto BuildSummary(
        int? windowMinutes = null,
        long? slowThresholdMs = null,
        int topSlow = 10,
        string? kbId = null,
        DateTimeOffset? nowUtc = null);
}

/// <summary>
/// 零外部依赖并发有界无锁环形缓冲（默认 1024 槽位，热路径写入仅 1 次 Interlocked.Increment + 1 次 Interlocked.Exchange）。
/// </summary>
public sealed class SearchTraceRingBuffer : ISearchTraceRingBuffer
{
    private readonly SearchTraceRecord?[] _slots;
    private readonly int _mask;
    private long _writeSeq = -1;
    private long _totalRecorded;
    private long _totalEvicted;
    private readonly string? _persistPath;
    private readonly object _persistLock = new();
    private const long MaxPersistFileBytes = 10 * 1024 * 1024;
    private static readonly JsonSerializerOptions PersistJsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false
    };

    public SearchTraceRingBufferOptions Options { get; }
    public int Capacity => _slots.Length;
    public long TotalRecorded => Volatile.Read(ref _totalRecorded);
    public long TotalEvicted => Volatile.Read(ref _totalEvicted);

    public SearchTraceRingBuffer(SearchTraceRingBufferOptions? options = null)
    {
        Options = options ?? new SearchTraceRingBufferOptions();
        var cap = NormalizePowerOfTwo(Math.Clamp(Options.Capacity, 64, 4096));
        _slots = new SearchTraceRecord?[cap];
        _mask = cap - 1;
        if (Options.EnablePersistence)
        {
            _persistPath = ResolvePersistPath();
            TryLoadPersistedTraces();
        }
    }

    /// <summary>
    /// 热路径无锁写入：O(1)，无 lock，无字典扩容竞争；慢查询/降级/异常记录异步滚动落盘。
    /// </summary>
    public void Record(SearchTraceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!Options.Enabled) return;

        var seq = Interlocked.Increment(ref _writeSeq);
        var idx = (int)(seq & _mask);
        var prev = Interlocked.Exchange(ref _slots[idx], record);
        Interlocked.Increment(ref _totalRecorded);
        if (prev != null)
        {
            Interlocked.Increment(ref _totalEvicted);
        }

        if (_persistPath != null && (record.TotalMs >= Options.SlowQueryThresholdMs || record.Degraded || record.ErrorType != null))
        {
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (self, rec) = ((SearchTraceRingBuffer, SearchTraceRecord))state!;
                self.TryPersistTrace(rec);
            }, (this, record));
        }
    }

    /// <summary>
    /// 按 traceId 逆序精确回查（最近请求通常在尾部几槽即命中，1024 槽位全扫 &lt; 15μs）。
    /// </summary>
    public SearchTraceRecord? TryGet(string traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return null;
        var head = Volatile.Read(ref _writeSeq);
        if (head < 0) return null;

        var count = (int)Math.Min(head + 1, _slots.Length);
        for (int i = 0; i < count; i++)
        {
            var idx = (int)((head - i) & _mask);
            var rec = Volatile.Read(ref _slots[idx]);
            if (rec != null && string.Equals(rec.TraceId, traceId, StringComparison.Ordinal))
            {
                return rec;
            }
        }
        return null;
    }

    /// <summary>
    /// 捕获当前环形缓冲的弱一致性快照（按最近写入逆序，不阻塞热路径写入）。
    /// </summary>
    public IReadOnlyList<SearchTraceRecord> Snapshot()
    {
        var head = Volatile.Read(ref _writeSeq);
        if (head < 0) return Array.Empty<SearchTraceRecord>();

        var count = (int)Math.Min(head + 1, _slots.Length);
        var list = new List<SearchTraceRecord>(count);
        for (int i = 0; i < count; i++)
        {
            var idx = (int)((head - i) & _mask);
            var rec = Volatile.Read(ref _slots[idx]);
            if (rec != null) list.Add(rec);
        }
        return list;
    }

    public SearchTraceSummaryDto BuildSummary(
        int? windowMinutes = null,
        long? slowThresholdMs = null,
        int topSlow = 10,
        string? kbId = null,
        DateTimeOffset? nowUtc = null)
    {
        var all = Snapshot();
        var effectiveThreshold = Math.Clamp(slowThresholdMs ?? Options.SlowQueryThresholdMs, 10, 60000);
        var effectiveTopSlow = Math.Clamp(topSlow, 1, 50);
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        DateTimeOffset? cutoff = windowMinutes.HasValue
            ? now.AddMinutes(-Math.Clamp(windowMinutes.Value, 1, 1440))
            : null;

        var filtered = new List<SearchTraceRecord>(all.Count);
        foreach (var rec in all)
        {
            if (cutoff.HasValue && rec.RecordedAtUtc < cutoff.Value) continue;
            if (!string.IsNullOrWhiteSpace(kbId)
                && !rec.KnowledgeBaseIds.Any(id => string.Equals(id, kbId, StringComparison.OrdinalIgnoreCase)))
                continue;
            filtered.Add(rec);
        }

        var totalLatencies = new long[filtered.Count];
        var embedLatencies = new List<long>(filtered.Count);
        var recallLatencies = new List<long>(filtered.Count);
        var fusionLatencies = new List<long>(filtered.Count);
        var rerankLatencies = new List<long>(filtered.Count);
        var assemblyLatencies = new List<long>(filtered.Count);

        var outcomes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var reasonCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var kbLatencies = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var kbDegradedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int embedErr = 0, recallErr = 0, fusionErr = 0, rerankErr = 0, assemblyErr = 0;

        int totalDegraded = 0;
        int rerankDegradedCount = 0;
        int indexDegradedCount = 0;

        int queriesWithFilter = 0;
        long totalPreFilter = 0;
        long totalPostFilter = 0;
        long totalFilteredByDate = 0;
        long totalFilteredByCategory = 0;
        long totalFilteredBySource = 0;
        int zeroPostFilterCount = 0;

        long sumMs = 0;
        var slowCandidates = new List<SearchTraceRecord>();

        for (int i = 0; i < filtered.Count; i++)
        {
            var r = filtered[i];
            totalLatencies[i] = r.TotalMs;
            sumMs += r.TotalMs;

            outcomes[r.Outcome] = outcomes.TryGetValue(r.Outcome, out var oc) ? oc + 1 : 1;

            if (r.Degraded)
            {
                totalDegraded++;
                if (r.DegradationCauses is { Count: > 0 })
                {
                    foreach (var cause in r.DegradationCauses)
                    {
                        var label = $"[{cause.Phase}] {cause.Code}: {cause.Message}";
                        reasonCounts[label] = reasonCounts.TryGetValue(label, out var rc) ? rc + 1 : 1;
                    }
                }
                else
                {
                    var reason = string.IsNullOrWhiteSpace(r.DegradationReason) ? "unknown" : r.DegradationReason;
                    reasonCounts[reason] = reasonCounts.TryGetValue(reason, out var rc) ? rc + 1 : 1;
                }
            }
            if (r.RerankDegraded) rerankDegradedCount++;
            if (r.IndexDegraded) indexDegradedCount++;

            if (r.AggregatedFilterStats is { HasAnyFilterActivity: true } fs)
            {
                queriesWithFilter++;
                totalPreFilter += fs.PreFilterCandidates;
                totalPostFilter += fs.PostFilterCandidates;
                totalFilteredByDate += fs.FilteredByDate;
                totalFilteredByCategory += fs.FilteredByCategory;
                totalFilteredBySource += fs.FilteredBySource;
                if (fs.PostFilterCandidates == 0) zeroPostFilterCount++;
            }

            if (r.TotalMs >= effectiveThreshold)
            {
                slowCandidates.Add(r);
            }

            if (r.TimingChain?.Spans is { Count: > 0 } spans)
            {
                long embedMs = 0, recallMs = 0, fusionMs = 0, rerankMs = 0, assemblyMs = 0;
                bool hasRerankExec = false;
                long rerankFallbackMs = 0;
                bool sawEmbedErr = false, sawRecallErr = false, sawFusionErr = false, sawRerankErr = false, sawAssemblyErr = false;

                foreach (var s in spans)
                {
                    var isSpanErr = s.Attributes != null && (
                        (s.Attributes.TryGetValue("status", out var st) && (string.Equals(st, "error", StringComparison.OrdinalIgnoreCase) || string.Equals(st, "degraded", StringComparison.OrdinalIgnoreCase)))
                        || (s.Attributes.TryGetValue("reason", out var rs) && (rs.Contains("failed", StringComparison.OrdinalIgnoreCase) || rs.Contains("error", StringComparison.OrdinalIgnoreCase) || rs.Contains("circuit_open", StringComparison.OrdinalIgnoreCase))));

                    if (s.Name.StartsWith("embed.infer", StringComparison.Ordinal)) { embedMs += s.DurationMs; if (isSpanErr) sawEmbedErr = true; }
                    else if (string.Equals(s.Name, "kb.recall", StringComparison.Ordinal))
                    {
                        recallMs = Math.Max(recallMs, s.DurationMs);
                        if (isSpanErr) sawRecallErr = true;
                        if (s.Attributes != null && s.Attributes.TryGetValue("kbId", out var spanKbId) && !string.IsNullOrWhiteSpace(spanKbId))
                        {
                            if (!kbLatencies.TryGetValue(spanKbId, out var klist))
                            {
                                klist = new List<long>();
                                kbLatencies[spanKbId] = klist;
                            }
                            klist.Add(s.DurationMs);
                            if (isSpanErr || (s.Attributes.TryGetValue("reason", out var kbr) && !string.IsNullOrWhiteSpace(kbr)))
                            {
                                kbDegradedCounts[spanKbId] = kbDegradedCounts.TryGetValue(spanKbId, out var kdc) ? kdc + 1 : 1;
                            }
                        }
                    }
                    else if (s.Name.StartsWith("fusion.", StringComparison.Ordinal)) { fusionMs += s.DurationMs; if (isSpanErr) sawFusionErr = true; }
                    else if (string.Equals(s.Name, "rerank.execute", StringComparison.Ordinal)) { hasRerankExec = true; rerankMs += s.DurationMs; if (isSpanErr) sawRerankErr = true; }
                    else if (s.Name.StartsWith("rerank.", StringComparison.Ordinal)) { rerankFallbackMs += s.DurationMs; if (isSpanErr) sawRerankErr = true; }
                    else if (string.Equals(s.Name, "kb.assembly", StringComparison.Ordinal)) { assemblyMs += s.DurationMs; if (isSpanErr) sawAssemblyErr = true; }
                }

                if (embedMs > 0) embedLatencies.Add(embedMs);
                if (recallMs > 0) recallLatencies.Add(recallMs);
                if (fusionMs > 0) fusionLatencies.Add(fusionMs);
                var effRerankMs = hasRerankExec ? rerankMs : rerankFallbackMs;
                if (effRerankMs > 0) rerankLatencies.Add(effRerankMs);
                if (assemblyMs > 0) assemblyLatencies.Add(assemblyMs);
                if (sawEmbedErr) embedErr++;
                if (sawRecallErr) recallErr++;
                if (sawFusionErr) fusionErr++;
                if (sawRerankErr) rerankErr++;
                if (sawAssemblyErr) assemblyErr++;
            }
        }

        Array.Sort(totalLatencies);

        var latencyDto = filtered.Count == 0
            ? new LatencySummaryDto()
            : new LatencySummaryDto
            {
                Avg = Math.Round((double)sumMs / filtered.Count, 2),
                P50 = Percentile(totalLatencies, 0.50),
                P95 = Percentile(totalLatencies, 0.95),
                P99 = Percentile(totalLatencies, 0.99),
                Max = totalLatencies[^1]
            };

        var phaseP95 = new PhaseP95SummaryDto
        {
            Embed = Percentile(embedLatencies, 0.95),
            KbRecall = Percentile(recallLatencies, 0.95),
            Fusion = Percentile(fusionLatencies, 0.95),
            Rerank = Percentile(rerankLatencies, 0.95),
            Assembly = Percentile(assemblyLatencies, 0.95)
        };

        var phaseStats = new Dictionary<string, PhaseDetailStatsDto>(StringComparer.OrdinalIgnoreCase)
        {
            ["embed"] = new PhaseDetailStatsDto(embedLatencies.Count, embedErr, Percentile(embedLatencies, 0.50), phaseP95.Embed),
            ["kb.recall"] = new PhaseDetailStatsDto(recallLatencies.Count, recallErr, Percentile(recallLatencies, 0.50), phaseP95.KbRecall),
            ["fusion"] = new PhaseDetailStatsDto(fusionLatencies.Count, fusionErr, Percentile(fusionLatencies, 0.50), phaseP95.Fusion),
            ["rerank"] = new PhaseDetailStatsDto(rerankLatencies.Count, rerankErr, Percentile(rerankLatencies, 0.50), phaseP95.Rerank),
            ["assembly"] = new PhaseDetailStatsDto(assemblyLatencies.Count, assemblyErr, Percentile(assemblyLatencies, 0.50), phaseP95.Assembly)
        };

        var kbStats = kbLatencies
            .Select(kv => new KbTraceStatsDto(
                kv.Key,
                kv.Value.Count,
                kbDegradedCounts.TryGetValue(kv.Key, out var dc) ? dc : 0,
                Percentile(kv.Value, 0.50),
                Percentile(kv.Value, 0.95)))
            .OrderByDescending(k => k.P95Ms)
            .ThenByDescending(k => k.QueryCount)
            .Take(20)
            .ToArray();

        var byReason = reasonCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .Select(kv => new ReasonCountDto(kv.Key, kv.Value))
            .ToArray();

        var slowQueries = slowCandidates
            .OrderByDescending(x => x.TotalMs)
            .Take(effectiveTopSlow)
            .Select(x => new SlowQuerySummaryDto
            {
                TraceId = x.TraceId,
                RecordedAtUtc = x.RecordedAtUtc,
                TotalMs = x.TotalMs,
                Verdict = x.TimingChain?.Summary?.Verdict,
                RequestedMode = x.RequestedMode,
                Degraded = x.Degraded,
                QueryPreview = x.QueryPreview,
                HitCount = x.HitCount
            })
            .ToArray();

        return new SearchTraceSummaryDto
        {
            BufferCapacity = Capacity,
            BufferedCount = all.Count,
            TotalRecordedSinceBoot = TotalRecorded,
            TotalEvictedSinceBoot = TotalEvicted,
            MatchedCount = filtered.Count,
            WindowMinutes = windowMinutes,
            SlowThresholdMs = effectiveThreshold,
            LatencyMs = latencyDto,
            PhaseP95Ms = phaseP95,
            PhaseStats = phaseStats,
            KbStats = kbStats,
            Outcomes = outcomes,
            Degradation = new DegradationSummaryDto
            {
                TotalDegraded = totalDegraded,
                DegradedRate = filtered.Count == 0 ? 0.0 : Math.Round((double)totalDegraded / filtered.Count, 4),
                RerankDegradedCount = rerankDegradedCount,
                IndexDegradedCount = indexDegradedCount,
                ByReason = byReason
            },
            FilterPruning = new FilterPruningSummaryDto
            {
                QueriesWithFilter = queriesWithFilter,
                TotalPreFilter = totalPreFilter,
                TotalPostFilter = totalPostFilter,
                TotalFilteredByDate = totalFilteredByDate,
                TotalFilteredByCategory = totalFilteredByCategory,
                TotalFilteredBySource = totalFilteredBySource,
                ZeroPostFilterCount = zeroPostFilterCount
            },
            SlowQueries = slowQueries
        };
    }

    private static int NormalizePowerOfTwo(int value)
    {
        int p = 64;
        while (p < value && p < 4096) p <<= 1;
        return p;
    }

    private static long Percentile(long[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }

    private static long Percentile(List<long> values, double p)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        var idx = (int)Math.Ceiling(p * values.Count) - 1;
        return values[Math.Clamp(idx, 0, values.Count - 1)];
    }

    private static string? ResolvePersistPath()
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "data", "logs");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "slow-traces.jsonl");
        }
        catch
        {
            return null;
        }
    }

    private void TryLoadPersistedTraces()
    {
        if (string.IsNullOrEmpty(_persistPath) || !File.Exists(_persistPath)) return;
        try
        {
            var lines = File.ReadLines(_persistPath).TakeLast(Math.Min(256, _slots.Length)).ToList();
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var rec = JsonSerializer.Deserialize<SearchTraceRecord>(line, PersistJsonOptions);
                    if (rec == null) continue;
                    var seq = Interlocked.Increment(ref _writeSeq);
                    var idx = (int)(seq & _mask);
                    Interlocked.Exchange(ref _slots[idx], rec);
                }
                catch
                {
                    // 忽略损坏单行
                }
            }
        }
        catch
        {
            // 启动回放失败不阻塞服务
        }
    }

    private void TryPersistTrace(SearchTraceRecord record)
    {
        if (string.IsNullOrEmpty(_persistPath)) return;
        try
        {
            var json = JsonSerializer.Serialize(record, PersistJsonOptions);
            lock (_persistLock)
            {
                var fi = new FileInfo(_persistPath);
                if (fi.Exists && fi.Length > MaxPersistFileBytes)
                {
                    var backup = _persistPath + ".prev";
                    File.Move(_persistPath, backup, overwrite: true);
                }
                File.AppendAllText(_persistPath, json + Environment.NewLine);
            }
        }
        catch
        {
            // 异步落盘失败静默忽略，不影响检索主链路
        }
    }
}
