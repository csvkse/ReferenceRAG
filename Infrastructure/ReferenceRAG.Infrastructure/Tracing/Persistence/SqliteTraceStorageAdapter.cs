using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace ReferenceRAG.Core.Tracing.Persistence;

public sealed class SqliteTraceStorageAdapter : ITraceStorageAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _dbPath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SqliteConnection? _connection;
    private bool _disposed;

    public string Name => "Sqlite";

    public SqliteTraceStorageAdapter(string dbPath)
    {
        _dbPath = dbPath;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_connection != null) return;

            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };

            _connection = new SqliteConnection(builder.ConnectionString);
            await _connection.OpenAsync(ct);

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 1500;
                PRAGMA auto_vacuum = INCREMENTAL;
                PRAGMA temp_store = MEMORY;

                CREATE TABLE IF NOT EXISTS search_traces (
                    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                    trace_id            TEXT    NOT NULL UNIQUE,
                    created_at_utc      INTEGER NOT NULL,
                    endpoint            TEXT    NOT NULL,
                    kb_id               TEXT    NULL,
                    search_mode         TEXT    NOT NULL,
                    status              TEXT    NOT NULL,
                    degrade_reason      TEXT    NULL,
                    error_code          TEXT    NULL,
                    error_message       TEXT    NULL,
                    query_preview       TEXT    NULL,
                    query_hash          TEXT    NULL,
                    total_ms            INTEGER NOT NULL,
                    pure_retrieval_ms   INTEGER NOT NULL,
                    model_load_ms       INTEGER NOT NULL,
                    cold_start_ms       INTEGER NOT NULL,
                    index_build_ms      INTEGER NOT NULL,
                    lock_wait_ms        INTEGER NOT NULL,
                    io_ms               INTEGER NOT NULL,
                    cpu_ms              INTEGER NOT NULL,
                    unattributed_ms     INTEGER NOT NULL,
                    verdict             TEXT    NULL,
                    result_count        INTEGER NOT NULL DEFAULT 0,
                    max_hop             INTEGER NOT NULL DEFAULT 1,
                    span_count          INTEGER NOT NULL DEFAULT 0,
                    is_truncated        INTEGER NOT NULL DEFAULT 0,
                    payload_encoding    TEXT    NOT NULL DEFAULT 'json',
                    spans_payload       BLOB    NOT NULL,
                    schema_version      INTEGER NOT NULL DEFAULT 1,
                    pipeline_type       TEXT    NOT NULL DEFAULT 'search',
                    document_id         TEXT    NULL,
                    scope_kind          TEXT    NULL
                );

                CREATE INDEX IF NOT EXISTS idx_traces_created_at  ON search_traces(created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_traces_status_time ON search_traces(status, created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_traces_total_ms    ON search_traces(total_ms DESC, created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_traces_kb_time     ON search_traces(kb_id, created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_traces_query_hash  ON search_traces(query_hash, created_at_utc DESC);
                """;
            await cmd.ExecuteNonQueryAsync(ct);

            await EnsureColumnAsync("pipeline_type", "TEXT NOT NULL DEFAULT 'search'", ct);
            await EnsureColumnAsync("document_id", "TEXT NULL", ct);
            await EnsureColumnAsync("scope_kind", "TEXT NULL", ct);

            using var idxCmd = _connection.CreateCommand();
            idxCmd.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_traces_pipeline_time ON search_traces(pipeline_type, created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_traces_doc_time      ON search_traces(document_id, created_at_utc DESC);
                """;
            await idxCmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task WriteBatchAsync(IReadOnlyList<SanitizedTraceRecord> batch, CancellationToken ct = default)
    {
        if (batch.Count == 0) return;

        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var tx = _connection!.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO search_traces (
                    trace_id, created_at_utc, endpoint, kb_id, search_mode, status,
                    degrade_reason, error_code, error_message, query_preview, query_hash,
                    total_ms, pure_retrieval_ms, model_load_ms, cold_start_ms, index_build_ms,
                    lock_wait_ms, io_ms, cpu_ms, unattributed_ms, verdict,
                    result_count, max_hop, span_count, is_truncated,
                    payload_encoding, spans_payload, schema_version,
                    pipeline_type, document_id, scope_kind
                ) VALUES (
                    $trace_id, $created_at_utc, $endpoint, $kb_id, $search_mode, $status,
                    $degrade_reason, $error_code, $error_message, $query_preview, $query_hash,
                    $total_ms, $pure_retrieval_ms, $model_load_ms, $cold_start_ms, $index_build_ms,
                    $lock_wait_ms, $io_ms, $cpu_ms, $unattributed_ms, $verdict,
                    $result_count, $max_hop, $span_count, $is_truncated,
                    $payload_encoding, $spans_payload, $schema_version,
                    $pipeline_type, $document_id, $scope_kind
                );
                """;

            var pTraceId = cmd.Parameters.Add("$trace_id", SqliteType.Text);
            var pCreated = cmd.Parameters.Add("$created_at_utc", SqliteType.Integer);
            var pEndpoint = cmd.Parameters.Add("$endpoint", SqliteType.Text);
            var pKbId = cmd.Parameters.Add("$kb_id", SqliteType.Text);
            var pMode = cmd.Parameters.Add("$search_mode", SqliteType.Text);
            var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
            var pDegrade = cmd.Parameters.Add("$degrade_reason", SqliteType.Text);
            var pErrCode = cmd.Parameters.Add("$error_code", SqliteType.Text);
            var pErrMsg = cmd.Parameters.Add("$error_message", SqliteType.Text);
            var pPreview = cmd.Parameters.Add("$query_preview", SqliteType.Text);
            var pHash = cmd.Parameters.Add("$query_hash", SqliteType.Text);
            var pTotal = cmd.Parameters.Add("$total_ms", SqliteType.Integer);
            var pPure = cmd.Parameters.Add("$pure_retrieval_ms", SqliteType.Integer);
            var pModel = cmd.Parameters.Add("$model_load_ms", SqliteType.Integer);
            var pCold = cmd.Parameters.Add("$cold_start_ms", SqliteType.Integer);
            var pIdx = cmd.Parameters.Add("$index_build_ms", SqliteType.Integer);
            var pLock = cmd.Parameters.Add("$lock_wait_ms", SqliteType.Integer);
            var pIo = cmd.Parameters.Add("$io_ms", SqliteType.Integer);
            var pCpu = cmd.Parameters.Add("$cpu_ms", SqliteType.Integer);
            var pUnattr = cmd.Parameters.Add("$unattributed_ms", SqliteType.Integer);
            var pVerdict = cmd.Parameters.Add("$verdict", SqliteType.Text);
            var pResCount = cmd.Parameters.Add("$result_count", SqliteType.Integer);
            var pMaxHop = cmd.Parameters.Add("$max_hop", SqliteType.Integer);
            var pSpanCount = cmd.Parameters.Add("$span_count", SqliteType.Integer);
            var pTrunc = cmd.Parameters.Add("$is_truncated", SqliteType.Integer);
            var pEnc = cmd.Parameters.Add("$payload_encoding", SqliteType.Text);
            var pPayload = cmd.Parameters.Add("$spans_payload", SqliteType.Blob);
            var pVer = cmd.Parameters.Add("$schema_version", SqliteType.Integer);
            var pPipe = cmd.Parameters.Add("$pipeline_type", SqliteType.Text);
            var pDoc = cmd.Parameters.Add("$document_id", SqliteType.Text);
            var pScope = cmd.Parameters.Add("$scope_kind", SqliteType.Text);

            foreach (var r in batch)
            {
                pTraceId.Value = r.TraceId;
                pCreated.Value = r.CreatedAtUtcMs;
                pEndpoint.Value = r.Endpoint;
                pKbId.Value = (object?)r.KnowledgeBaseId ?? DBNull.Value;
                pMode.Value = r.SearchMode;
                pStatus.Value = r.Status;
                pDegrade.Value = (object?)r.DegradeReason ?? DBNull.Value;
                pErrCode.Value = (object?)r.ErrorCode ?? DBNull.Value;
                pErrMsg.Value = (object?)r.ErrorMessage ?? DBNull.Value;
                pPreview.Value = (object?)r.QueryPreview ?? DBNull.Value;
                pHash.Value = (object?)r.QueryHash ?? DBNull.Value;
                pTotal.Value = r.TotalMs;
                pPure.Value = r.PureRetrievalMs;
                pModel.Value = r.ModelLoadMs;
                pCold.Value = r.ColdStartMs;
                pIdx.Value = r.IndexBuildMs;
                pLock.Value = r.LockWaitMs;
                pIo.Value = r.IoMs;
                pCpu.Value = r.CpuMs;
                pUnattr.Value = r.UnattributedMs;
                pVerdict.Value = (object?)r.Verdict ?? DBNull.Value;
                pResCount.Value = r.ResultCount;
                pMaxHop.Value = r.MaxHop;
                pSpanCount.Value = r.SpanCount;
                pTrunc.Value = r.IsTruncated ? 1 : 0;
                pEnc.Value = r.PayloadEncoding;
                pPayload.Value = r.SpansPayload;
                pVer.Value = r.SchemaVersion;
                pPipe.Value = r.PipelineType;
                pDoc.Value = (object?)r.DocumentId ?? DBNull.Value;
                pScope.Value = (object?)r.ScopeKind ?? DBNull.Value;

                await cmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<TracePageResult> QueryAsync(TraceQueryFilter filter, CancellationToken ct = default)
    {
        var page = Math.Max(1, filter.Page);
        var pageSize = Math.Clamp(filter.PageSize, 1, 100);
        var offset = (page - 1) * pageSize;

        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            var where = new StringBuilder("WHERE 1=1");
            using var countCmd = _connection!.CreateCommand();
            using var listCmd = _connection.CreateCommand();

            void AddParam(string name, object value)
            {
                countCmd.Parameters.AddWithValue(name, value);
                listCmd.Parameters.AddWithValue(name, value);
            }

            if (!string.IsNullOrWhiteSpace(filter.PipelineType))
            {
                where.Append(" AND pipeline_type = $pipeline_type");
                AddParam("$pipeline_type", filter.PipelineType);
            }
            if (!string.IsNullOrWhiteSpace(filter.KnowledgeBaseId))
            {
                where.Append(" AND kb_id = $kb_id");
                AddParam("$kb_id", filter.KnowledgeBaseId);
            }
            if (!string.IsNullOrWhiteSpace(filter.DocumentId))
            {
                where.Append(" AND document_id = $document_id");
                AddParam("$document_id", filter.DocumentId);
            }
            if (!string.IsNullOrWhiteSpace(filter.ScopeKind))
            {
                where.Append(" AND scope_kind = $scope_kind");
                AddParam("$scope_kind", filter.ScopeKind);
            }
            if (!string.IsNullOrWhiteSpace(filter.Status))
            {
                where.Append(" AND status = $status");
                AddParam("$status", filter.Status);
            }
            if (!string.IsNullOrWhiteSpace(filter.Verdict))
            {
                where.Append(" AND verdict = $verdict");
                AddParam("$verdict", filter.Verdict);
            }
            if (filter.MinTotalMs.HasValue)
            {
                where.Append(" AND total_ms >= $min_total_ms");
                AddParam("$min_total_ms", filter.MinTotalMs.Value);
            }
            if (!string.IsNullOrWhiteSpace(filter.QueryHash))
            {
                where.Append(" AND query_hash = $query_hash");
                AddParam("$query_hash", filter.QueryHash);
            }
            if (filter.FromUtc.HasValue)
            {
                where.Append(" AND created_at_utc >= $from_utc");
                AddParam("$from_utc", filter.FromUtc.Value.ToUnixTimeMilliseconds());
            }
            if (filter.ToUtc.HasValue)
            {
                where.Append(" AND created_at_utc <= $to_utc");
                AddParam("$to_utc", filter.ToUtc.Value.ToUnixTimeMilliseconds());
            }

            countCmd.CommandText = $"SELECT COUNT(*) FROM search_traces {where};";
            var totalCount = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));

            listCmd.CommandText = $"""
                SELECT trace_id, created_at_utc, endpoint, kb_id, search_mode, status,
                       degrade_reason, error_code, query_preview, query_hash,
                       total_ms, pure_retrieval_ms, model_load_ms, cold_start_ms, index_build_ms,
                       lock_wait_ms, io_ms, cpu_ms, unattributed_ms, verdict,
                       result_count, max_hop, span_count, is_truncated,
                       pipeline_type, document_id, scope_kind
                FROM search_traces
                {where}
                ORDER BY created_at_utc DESC
                LIMIT $limit OFFSET $offset;
                """;
            listCmd.Parameters.AddWithValue("$limit", pageSize);
            listCmd.Parameters.AddWithValue("$offset", offset);

            var items = new List<TraceSummaryDto>();
            using var reader = await listCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(ReadSummary(reader));
            }

            return new TracePageResult
            {
                Page = page,
                PageSize = pageSize,
                TotalCount = totalCount,
                Items = items
            };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<TraceDetailResult?> GetByTraceIdAsync(string traceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return null;

        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                SELECT trace_id, created_at_utc, endpoint, kb_id, search_mode, status,
                       degrade_reason, error_code, query_preview, query_hash,
                       total_ms, pure_retrieval_ms, model_load_ms, cold_start_ms, index_build_ms,
                       lock_wait_ms, io_ms, cpu_ms, unattributed_ms, verdict,
                       result_count, max_hop, span_count, is_truncated,
                       pipeline_type, document_id, scope_kind,
                       error_message, payload_encoding, spans_payload
                FROM search_traces
                WHERE trace_id = $trace_id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$trace_id", traceId);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;

            var summary = ReadSummary(reader);
            var errorMessage = reader.IsDBNull(27) ? null : reader.GetString(27);
            var encoding = reader.GetString(28);
            var payload = (byte[])reader.GetValue(29);
            var spans = DecodeSpans(payload, encoding);

            return new TraceDetailResult
            {
                Summary = summary,
                ErrorMessage = errorMessage,
                TimingChain = new TimingChain
                {
                    TraceId = summary.TraceId,
                    TotalMs = summary.TotalMs,
                    UnattributedMs = summary.UnattributedMs,
                    Spans = spans,
                    Summary = new TimingChainSummary
                    {
                        ColdStartMs = summary.ColdStartMs,
                        IndexBuildMs = summary.IndexBuildMs,
                        LockWaitMs = summary.LockWaitMs,
                        IoMs = summary.IoMs,
                        CpuMs = summary.CpuMs,
                        ModelLoadMs = summary.ModelLoadMs,
                        PureRetrievalMs = summary.PureRetrievalMs,
                        Verdict = summary.Verdict
                    }
                }
            };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> PurgeExpiredAsync(DateTimeOffset cutoffUtc, int maxRows, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                DELETE FROM search_traces
                WHERE id IN (
                    SELECT id FROM search_traces
                    WHERE created_at_utc < $cutoff
                    ORDER BY created_at_utc ASC
                    LIMIT $limit
                );
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoffUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$limit", Math.Max(1, maxRows));
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> PurgeOldestAsync(int maxRows, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                DELETE FROM search_traces
                WHERE id IN (
                    SELECT id FROM search_traces
                    ORDER BY created_at_utc ASC
                    LIMIT $limit
                );
                """;
            cmd.Parameters.AddWithValue("$limit", Math.Max(1, maxRows));
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> PurgeAllAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = "DELETE FROM search_traces;";
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default)
    {
        long total = 0;
        if (File.Exists(_dbPath)) total += new FileInfo(_dbPath).Length;
        var wal = _dbPath + "-wal";
        if (File.Exists(wal)) total += new FileInfo(wal).Length;
        return Task.FromResult(total);
    }

    public async Task TryCheckpointAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_connection == null) return;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE); PRAGMA incremental_vacuum(200);";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            // Non-fatal maintenance operation
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task EnsureColumnAsync(string columnName, string columnDef, CancellationToken ct)
    {
        using var check = _connection!.CreateCommand();
        check.CommandText = "PRAGMA table_info(search_traces);";
        using var reader = await check.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return;
        }

        using var alter = _connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE search_traces ADD COLUMN {columnName} {columnDef};";
        await alter.ExecuteNonQueryAsync(ct);
    }

    private void EnsureOpen()
    {
        if (_connection == null)
            throw new InvalidOperationException("SqliteTraceStorageAdapter has not been initialized.");
    }

    private static TraceSummaryDto ReadSummary(SqliteDataReader r) => new()
    {
        TraceId = r.GetString(0),
        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
        Endpoint = r.GetString(2),
        KnowledgeBaseId = r.IsDBNull(3) ? null : r.GetString(3),
        SearchMode = r.GetString(4),
        Status = r.GetString(5),
        DegradeReason = r.IsDBNull(6) ? null : r.GetString(6),
        ErrorCode = r.IsDBNull(7) ? null : r.GetString(7),
        QueryPreview = r.IsDBNull(8) ? null : r.GetString(8),
        QueryHash = r.IsDBNull(9) ? null : r.GetString(9),
        TotalMs = r.GetInt64(10),
        PureRetrievalMs = r.GetInt64(11),
        ModelLoadMs = r.GetInt64(12),
        ColdStartMs = r.GetInt64(13),
        IndexBuildMs = r.GetInt64(14),
        LockWaitMs = r.GetInt64(15),
        IoMs = r.GetInt64(16),
        CpuMs = r.GetInt64(17),
        UnattributedMs = r.GetInt64(18),
        Verdict = r.IsDBNull(19) ? null : r.GetString(19),
        ResultCount = r.GetInt32(20),
        MaxHop = r.GetInt32(21),
        SpanCount = r.GetInt32(22),
        IsTruncated = r.GetInt32(23) != 0,
        PipelineType = r.IsDBNull(24) ? "search" : r.GetString(24),
        DocumentId = r.IsDBNull(25) ? null : r.GetString(25),
        ScopeKind = r.IsDBNull(26) ? null : r.GetString(26)
    };

    private static List<TimingSpan> DecodeSpans(byte[] payload, string encoding)
    {
        byte[] jsonBytes;
        if (string.Equals(encoding, "gzip+json", StringComparison.OrdinalIgnoreCase))
        {
            using var input = new MemoryStream(payload);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gz.CopyTo(output);
            jsonBytes = output.ToArray();
        }
        else
        {
            jsonBytes = payload;
        }

        return JsonSerializer.Deserialize<List<TimingSpan>>(jsonBytes, JsonOptions) ?? new List<TimingSpan>();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connection?.Close();
        _connection?.Dispose();
        _lock.Dispose();
    }
}
