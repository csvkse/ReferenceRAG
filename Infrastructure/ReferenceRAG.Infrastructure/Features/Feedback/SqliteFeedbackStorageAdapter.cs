using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace ReferenceRAG.Core.Features.Feedback;

public sealed class SqliteFeedbackStorageAdapter : IFeedbackStorageAdapter
{
    private readonly string _dbPath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SqliteConnection? _connection;
    private bool _disposed;

    public SqliteFeedbackStorageAdapter(string dbPath)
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
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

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

                CREATE TABLE IF NOT EXISTS content_feedback (
                    id              INTEGER PRIMARY KEY AUTOINCREMENT,
                    kb_id           TEXT    NOT NULL,
                    target_type     TEXT    NOT NULL,
                    target_id       TEXT    NOT NULL,
                    chunk_digest    TEXT    NULL,
                    reviewer_id     TEXT    NOT NULL DEFAULT 'default',
                    rating          INTEGER NOT NULL,
                    label           TEXT    NOT NULL,
                    anomaly_type    TEXT    NULL,
                    note            TEXT    NULL,
                    state           TEXT    NOT NULL DEFAULT 'active',
                    created_at_utc  INTEGER NOT NULL,
                    updated_at_utc  INTEGER NOT NULL,
                    UNIQUE(kb_id, target_type, target_id, reviewer_id)
                );

                CREATE INDEX IF NOT EXISTS idx_fb_kb_state ON content_feedback(kb_id, state);
                CREATE INDEX IF NOT EXISTS idx_fb_digest   ON content_feedback(kb_id, chunk_digest);

                CREATE TABLE IF NOT EXISTS search_hit_logs (
                    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                    trace_id            TEXT    NOT NULL,
                    created_at_utc      INTEGER NOT NULL,
                    kb_id               TEXT    NOT NULL,
                    document_id         TEXT    NOT NULL,
                    source_key          TEXT    NULL,
                    chunk_id            TEXT    NOT NULL,
                    chunk_digest        TEXT    NULL,
                    rank                INTEGER NOT NULL,
                    base_score          REAL    NOT NULL,
                    feedback_multiplier REAL    NOT NULL DEFAULT 1.0,
                    final_score         REAL    NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_hit_created ON search_hit_logs(created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_hit_kb_doc  ON search_hit_logs(kb_id, document_id, created_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_hit_chunk   ON search_hit_logs(kb_id, chunk_id, created_at_utc DESC);
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<FeedbackRecord> UpsertFeedbackAsync(UpsertFeedbackRequest request, CancellationToken ct = default)
    {
        var rating = Math.Clamp(request.Rating, -2, 2);
        var label = !string.IsNullOrWhiteSpace(request.Label)
            ? request.Label.Trim().ToLowerInvariant()
            : rating switch { >= 2 => "excellent", 1 => "good", -1 => "low_quality", <= -2 => "anomaly", _ => "neutral" };
        var note = request.Note != null && request.Note.Length > 500 ? request.Note[..500] : request.Note;
        var reviewer = string.IsNullOrWhiteSpace(request.ReviewerId) ? "default" : request.ReviewerId.Trim();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO content_feedback (
                    kb_id, target_type, target_id, chunk_digest, reviewer_id,
                    rating, label, anomaly_type, note, state, created_at_utc, updated_at_utc
                ) VALUES (
                    $kb, $type, $tid, $digest, $rev,
                    $rating, $label, $anom, $note, 'active', $now, $now
                )
                ON CONFLICT(kb_id, target_type, target_id, reviewer_id) DO UPDATE SET
                    chunk_digest = COALESCE(excluded.chunk_digest, content_feedback.chunk_digest),
                    rating = excluded.rating,
                    label = excluded.label,
                    anomaly_type = excluded.anomaly_type,
                    note = excluded.note,
                    state = 'active',
                    updated_at_utc = excluded.updated_at_utc
                RETURNING id, created_at_utc, updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$kb", request.KnowledgeBaseId);
            cmd.Parameters.AddWithValue("$type", request.TargetType.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$tid", request.TargetId);
            cmd.Parameters.AddWithValue("$digest", (object?)request.ChunkDigest ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rev", reviewer);
            cmd.Parameters.AddWithValue("$rating", rating);
            cmd.Parameters.AddWithValue("$label", label);
            cmd.Parameters.AddWithValue("$anom", (object?)request.AnomalyType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", nowMs);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new FeedbackRecord
            {
                Id = reader.GetInt64(0),
                KnowledgeBaseId = request.KnowledgeBaseId,
                TargetType = request.TargetType.Trim().ToLowerInvariant(),
                TargetId = request.TargetId,
                ChunkDigest = request.ChunkDigest,
                ReviewerId = reviewer,
                Rating = rating,
                Label = label,
                AnomalyType = request.AnomalyType,
                Note = note,
                State = "active",
                CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))
            };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> ArchiveFeedbackAsync(long id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = "UPDATE content_feedback SET state = 'archived', updated_at_utc = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", id);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<FeedbackPageResult> QueryFeedbackAsync(
        string? kbId, string? targetType, string? label, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;

        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            var where = new StringBuilder("WHERE state = 'active'");
            using var countCmd = _connection!.CreateCommand();
            using var listCmd = _connection.CreateCommand();
            void Add(string n, object v) { countCmd.Parameters.AddWithValue(n, v); listCmd.Parameters.AddWithValue(n, v); }

            if (!string.IsNullOrWhiteSpace(kbId)) { where.Append(" AND kb_id = $kb"); Add("$kb", kbId); }
            if (!string.IsNullOrWhiteSpace(targetType)) { where.Append(" AND target_type = $type"); Add("$type", targetType.ToLowerInvariant()); }
            if (!string.IsNullOrWhiteSpace(label)) { where.Append(" AND label = $label"); Add("$label", label.ToLowerInvariant()); }

            countCmd.CommandText = $"SELECT COUNT(*) FROM content_feedback {where};";
            var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));

            listCmd.CommandText = $"""
                SELECT id, kb_id, target_type, target_id, chunk_digest, reviewer_id,
                       rating, label, anomaly_type, note, state, created_at_utc, updated_at_utc
                FROM content_feedback {where}
                ORDER BY updated_at_utc DESC
                LIMIT $limit OFFSET $offset;
                """;
            listCmd.Parameters.AddWithValue("$limit", pageSize);
            listCmd.Parameters.AddWithValue("$offset", offset);

            var items = new List<FeedbackRecord>();
            using var r = await listCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                items.Add(new FeedbackRecord
                {
                    Id = r.GetInt64(0),
                    KnowledgeBaseId = r.GetString(1),
                    TargetType = r.GetString(2),
                    TargetId = r.GetString(3),
                    ChunkDigest = r.IsDBNull(4) ? null : r.GetString(4),
                    ReviewerId = r.GetString(5),
                    Rating = r.GetInt32(6),
                    Label = r.GetString(7),
                    AnomalyType = r.IsDBNull(8) ? null : r.GetString(8),
                    Note = r.IsDBNull(9) ? null : r.GetString(9),
                    State = r.GetString(10),
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(11)),
                    UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12))
                });
            }

            return new FeedbackPageResult { Page = page, PageSize = pageSize, TotalCount = total, Items = items };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<FeedbackAggregate>> LoadActiveAggregatesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                SELECT kb_id, target_type, target_id,
                       MAX(chunk_digest),
                       AVG(CAST(rating AS REAL)),
                       COUNT(*),
                       MAX(CASE WHEN label = 'anomaly' OR rating <= -2 THEN 1 ELSE 0 END),
                       MAX(note),
                       MAX(label)
                FROM content_feedback
                WHERE state = 'active'
                GROUP BY kb_id, target_type, target_id;
                """;
            var list = new List<FeedbackAggregate>();
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var avg = r.GetDouble(4);
                var hasAnomaly = r.GetInt32(6) != 0;
                list.Add(new FeedbackAggregate
                {
                    KnowledgeBaseId = r.GetString(0),
                    TargetType = r.GetString(1),
                    TargetId = r.GetString(2),
                    ChunkDigest = r.IsDBNull(3) ? null : r.GetString(3),
                    AverageRating = avg,
                    Count = r.GetInt32(5),
                    HasAnomaly = hasAnomaly,
                    LatestNote = r.IsDBNull(7) ? null : r.GetString(7),
                    DominantLabel = hasAnomaly ? "anomaly" : (avg >= 1.5 ? "excellent" : avg >= 0.5 ? "good" : avg <= -0.5 ? "low_quality" : "neutral")
                });
            }
            return list;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task WriteHitLogsBatchAsync(IReadOnlyList<SearchHitLog> batch, CancellationToken ct = default)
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
                INSERT INTO search_hit_logs (
                    trace_id, created_at_utc, kb_id, document_id, source_key,
                    chunk_id, chunk_digest, rank, base_score, feedback_multiplier, final_score
                ) VALUES (
                    $tid, $ts, $kb, $doc, $src,
                    $cid, $dig, $rank, $base, $mult, $fin
                );
                """;
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);
            var pKb = cmd.Parameters.Add("$kb", SqliteType.Text);
            var pDoc = cmd.Parameters.Add("$doc", SqliteType.Text);
            var pSrc = cmd.Parameters.Add("$src", SqliteType.Text);
            var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
            var pDig = cmd.Parameters.Add("$dig", SqliteType.Text);
            var pRank = cmd.Parameters.Add("$rank", SqliteType.Integer);
            var pBase = cmd.Parameters.Add("$base", SqliteType.Real);
            var pMult = cmd.Parameters.Add("$mult", SqliteType.Real);
            var pFin = cmd.Parameters.Add("$fin", SqliteType.Real);

            foreach (var h in batch)
            {
                pTid.Value = h.TraceId;
                pTs.Value = h.CreatedAtUtc.ToUnixTimeMilliseconds();
                pKb.Value = h.KnowledgeBaseId;
                pDoc.Value = h.DocumentId;
                pSrc.Value = (object?)h.SourceKey ?? DBNull.Value;
                pCid.Value = h.ChunkId;
                pDig.Value = (object?)h.ChunkDigest ?? DBNull.Value;
                pRank.Value = h.Rank;
                pBase.Value = h.BaseScore;
                pMult.Value = h.FeedbackMultiplier;
                pFin.Value = h.FinalScore;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            tx.Commit();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<HitHistoryPageResult> QueryHitHistoryAsync(
        string? kbId, string? documentId, string? chunkId, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;

        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            var where = new StringBuilder("WHERE 1=1");
            using var countCmd = _connection!.CreateCommand();
            using var listCmd = _connection.CreateCommand();
            void Add(string n, object v) { countCmd.Parameters.AddWithValue(n, v); listCmd.Parameters.AddWithValue(n, v); }

            if (!string.IsNullOrWhiteSpace(kbId)) { where.Append(" AND kb_id = $kb"); Add("$kb", kbId); }
            if (!string.IsNullOrWhiteSpace(documentId)) { where.Append(" AND document_id = $doc"); Add("$doc", documentId); }
            if (!string.IsNullOrWhiteSpace(chunkId)) { where.Append(" AND chunk_id = $cid"); Add("$cid", chunkId); }

            countCmd.CommandText = $"SELECT COUNT(*) FROM search_hit_logs {where};";
            var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));

            listCmd.CommandText = $"""
                SELECT trace_id, created_at_utc, kb_id, document_id, source_key,
                       chunk_id, chunk_digest, rank, base_score, feedback_multiplier, final_score
                FROM search_hit_logs {where}
                ORDER BY created_at_utc DESC, rank ASC
                LIMIT $limit OFFSET $offset;
                """;
            listCmd.Parameters.AddWithValue("$limit", pageSize);
            listCmd.Parameters.AddWithValue("$offset", offset);

            var items = new List<SearchHitLog>();
            using var r = await listCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                items.Add(new SearchHitLog
                {
                    TraceId = r.GetString(0),
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
                    KnowledgeBaseId = r.GetString(2),
                    DocumentId = r.GetString(3),
                    SourceKey = r.IsDBNull(4) ? null : r.GetString(4),
                    ChunkId = r.GetString(5),
                    ChunkDigest = r.IsDBNull(6) ? null : r.GetString(6),
                    Rank = r.GetInt32(7),
                    BaseScore = r.GetDouble(8),
                    FeedbackMultiplier = r.GetDouble(9),
                    FinalScore = r.GetDouble(10)
                });
            }

            return new HitHistoryPageResult { Page = page, PageSize = pageSize, TotalCount = total, Items = items };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> PurgeExpiredHitLogsAsync(DateTimeOffset cutoffUtc, int maxRows, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureOpen();
            using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                DELETE FROM search_hit_logs
                WHERE id IN (
                    SELECT id FROM search_hit_logs WHERE created_at_utc < $cutoff ORDER BY created_at_utc ASC LIMIT $limit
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

    public async Task TryCheckpointAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_connection == null) return;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch { }
        finally { _lock.Release(); }
    }

    private void EnsureOpen()
    {
        if (_connection == null) throw new InvalidOperationException("SqliteFeedbackStorageAdapter not initialized.");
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
