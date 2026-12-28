using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Core.Tracing.Persistence;

/// <summary>
/// Lightweight daily-rolling NDJSON adapter used as a fallback when SQLite is degraded
/// or for offline archival export.
/// </summary>
public sealed class JsonlFileTraceStorageAdapter : ITraceStorageAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _directory;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string Name => "JsonlFile";

    public JsonlFileTraceStorageAdapter(string directory)
    {
        _directory = directory;
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(_directory);
        return Task.CompletedTask;
    }

    public async Task WriteBatchAsync(IReadOnlyList<SanitizedTraceRecord> batch, CancellationToken ct = default)
    {
        if (batch.Count == 0) return;

        await _lock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_directory);
            var fileName = $"search-traces-{DateTimeOffset.UtcNow:yyyy-MM-dd}.jsonl";
            var path = Path.Combine(_directory, fileName);

            var sb = new StringBuilder(batch.Count * 512);
            foreach (var r in batch)
            {
                var lineObj = new
                {
                    r.TraceId,
                    r.CreatedAtUtcMs,
                    r.Endpoint,
                    r.KnowledgeBaseId,
                    r.SearchMode,
                    r.Status,
                    r.DegradeReason,
                    r.ErrorCode,
                    r.QueryPreview,
                    r.QueryHash,
                    r.TotalMs,
                    r.PureRetrievalMs,
                    r.ModelLoadMs,
                    r.Verdict,
                    r.ResultCount,
                    r.MaxHop,
                    r.SpanCount,
                    r.IsTruncated,
                    r.PayloadEncoding,
                    SpansBase64 = Convert.ToBase64String(r.SpansPayload)
                };
                sb.AppendLine(JsonSerializer.Serialize(lineObj, JsonOptions));
            }

            await File.AppendAllTextAsync(path, sb.ToString(), Encoding.UTF8, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<TracePageResult> QueryAsync(TraceQueryFilter filter, CancellationToken ct = default)
        => Task.FromResult(new TracePageResult { Page = filter.Page, PageSize = filter.PageSize, TotalCount = 0 });

    public Task<TraceDetailResult?> GetByTraceIdAsync(string traceId, CancellationToken ct = default)
        => Task.FromResult<TraceDetailResult?>(null);

    public Task<int> PurgeExpiredAsync(DateTimeOffset cutoffUtc, int maxRows, CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory)) return Task.FromResult(0);
        var deleted = 0;
        foreach (var file in Directory.GetFiles(_directory, "search-traces-*.jsonl"))
        {
            var info = new FileInfo(file);
            if (info.LastWriteTimeUtc < cutoffUtc.UtcDateTime)
            {
                try { info.Delete(); deleted++; } catch { }
            }
        }
        return Task.FromResult(deleted);
    }

    public Task<int> PurgeOldestAsync(int maxRows, CancellationToken ct = default) => Task.FromResult(0);

    public Task<int> PurgeAllAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory)) return Task.FromResult(0);
        var deleted = 0;
        foreach (var file in Directory.GetFiles(_directory, "search-traces-*.jsonl"))
        {
            try { File.Delete(file); deleted++; } catch { }
        }
        return Task.FromResult(deleted);
    }

    public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory)) return Task.FromResult(0L);
        long total = 0;
        foreach (var file in Directory.GetFiles(_directory, "search-traces-*.jsonl"))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return Task.FromResult(total);
    }

    public Task TryCheckpointAsync(CancellationToken ct = default) => Task.CompletedTask;

    public void Dispose() => _lock.Dispose();
}
