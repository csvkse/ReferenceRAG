using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.Annotations;

public sealed record CreateAnnotationRequest
{
    public required string KnowledgeBaseId { get; init; }
    public required string AnchorDomain { get; init; }  // file_text | chunk | graph_node | graph_edge | bm25_term
    public required string Granularity { get; init; }   // chapter | paragraph | sentence | line | word | char | chunk | node | edge | term
    public required string TargetId { get; init; }
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public int? StartChar { get; init; }
    public int? EndChar { get; init; }
    public string? QuotePrefix { get; init; }
    public string? QuoteExact { get; init; }
    public string? QuoteSuffix { get; init; }
    public string? DocContentHash { get; init; }
    public int Rating { get; init; }                    // -2..+2
    public string Label { get; init; } = "note";
    public string? Note { get; init; }
    public List<string>? Tags { get; init; }
    public bool PromoteToSearch { get; init; }
    public string ReviewerId { get; init; } = "default";
}

public sealed class AnnotationRecord
{
    public long Id { get; init; }
    public string KnowledgeBaseId { get; init; } = string.Empty;
    public string AnchorDomain { get; init; } = string.Empty;
    public string Granularity { get; init; } = string.Empty;
    public string TargetId { get; init; } = string.Empty;
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public int? StartChar { get; init; }
    public int? EndChar { get; init; }
    public string? QuotePrefix { get; init; }
    public string? QuoteExact { get; init; }
    public string? QuoteSuffix { get; init; }
    public int Rating { get; init; }
    public string Label { get; init; } = "note";
    public string? Note { get; init; }
    public List<string> Tags { get; init; } = new();
    public bool PromoteToSearch { get; init; }
    public string AnchorState { get; init; } = "exact";
    public string ReviewerId { get; init; } = "default";
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record CreateAnnotationLinkRequest
{
    public long SourceAnnotationId { get; init; }
    public long TargetAnnotationId { get; init; }
    public required string RelationType { get; init; } // supports | contradicts | refines | cites | maps_to
    public string? Note { get; init; }
}

public sealed class AnnotationLinkRecord
{
    public long Id { get; init; }
    public long SourceAnnotationId { get; init; }
    public long TargetAnnotationId { get; init; }
    public string RelationType { get; init; } = string.Empty;
    public string? Note { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed class AnnotationPageResult
{
    public int Page { get; init; }
    public int PageSize { get; init; }
    public long TotalCount { get; init; }
    public List<AnnotationRecord> Items { get; init; } = new();
}

public sealed class AnnotationGraphResult
{
    public long RootId { get; init; }
    public int MaxHops { get; init; }
    public bool Truncated { get; init; }
    public List<AnnotationRecord> Nodes { get; init; } = new();
    public List<AnnotationLinkRecord> Links { get; init; } = new();
}

public interface IAnnotationStorageAdapter : IDisposable
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<AnnotationRecord> CreateAsync(CreateAnnotationRequest req, CancellationToken ct = default);
    Task<bool> EditAsync(long id, long expected, string note, int rating, CancellationToken ct);
    Task<bool> ArchiveAsync(long id, CancellationToken ct = default);
    Task<AnnotationPageResult> QueryAsync(string? kbId, string? domain, string? granularity, string? targetId, int? fromLine, int? toLine, string? tag, int page, int pageSize, CancellationToken ct = default);
    Task<AnnotationLinkRecord> CreateLinkAsync(CreateAnnotationLinkRequest req, CancellationToken ct = default);
    Task<AnnotationGraphResult> GetGraphAsync(long rootId, int maxHops, int maxNodes, CancellationToken ct = default);
}

public sealed class SqliteAnnotationStorageAdapter : IAnnotationStorageAdapter
{
    private readonly string _dbPath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SqliteConnection? _conn;
    private bool _disposed;

    public SqliteAnnotationStorageAdapter(string dbPath) => _dbPath = dbPath;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_conn != null) return;
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            _conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ConnectionString);
            await _conn.OpenAsync(ct);

            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 1500;

                CREATE TABLE IF NOT EXISTS annotations (
                    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                    kb_id               TEXT    NOT NULL,
                    anchor_domain       TEXT    NOT NULL,
                    granularity         TEXT    NOT NULL,
                    target_id           TEXT    NOT NULL,
                    start_line          INTEGER NULL,
                    end_line            INTEGER NULL,
                    start_char          INTEGER NULL,
                    end_char            INTEGER NULL,
                    quote_prefix        TEXT    NULL,
                    quote_exact         TEXT    NULL,
                    quote_suffix        TEXT    NULL,
                    doc_content_hash    TEXT    NULL,
                    rating              INTEGER NOT NULL DEFAULT 0,
                    label               TEXT    NOT NULL DEFAULT 'note',
                    note                TEXT    NULL,
                    tags_json           TEXT    NULL,
                    promote_to_search   INTEGER NOT NULL DEFAULT 0,
                    anchor_state        TEXT    NOT NULL DEFAULT 'exact',
                    reviewer_id         TEXT    NOT NULL DEFAULT 'default',
                    created_at_utc      INTEGER NOT NULL,
                    updated_at_utc      INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_ann_doc_lines ON annotations(kb_id, target_id, start_line, end_line);
                CREATE UNIQUE INDEX IF NOT EXISTS idx_ann_workflow ON annotations(reviewer_id)
                    WHERE reviewer_id GLOB 'workflow:*' AND label='summary';
                CREATE INDEX IF NOT EXISTS idx_ann_domain    ON annotations(kb_id, anchor_domain, granularity);

                CREATE TABLE IF NOT EXISTS annotation_links (
                    id                   INTEGER PRIMARY KEY AUTOINCREMENT,
                    source_annotation_id INTEGER NOT NULL,
                    target_annotation_id INTEGER NOT NULL,
                    relation_type        TEXT    NOT NULL,
                    note                 TEXT    NULL,
                    created_at_utc       INTEGER NOT NULL,
                    UNIQUE(source_annotation_id, target_annotation_id, relation_type)
                );

                CREATE INDEX IF NOT EXISTS idx_link_src ON annotation_links(source_annotation_id);
                CREATE INDEX IF NOT EXISTS idx_link_dst ON annotation_links(target_annotation_id);
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<AnnotationRecord> CreateAsync(CreateAnnotationRequest req, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rating = Math.Clamp(req.Rating, -2, 2);
        var tagsJson = req.Tags is { Count: > 0 } ? JsonSerializer.Serialize(req.Tags) : null;
        var exact = req.QuoteExact != null && req.QuoteExact.Length > 512 ? req.QuoteExact[..512] : req.QuoteExact;

        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO annotations (
                    kb_id, anchor_domain, granularity, target_id,
                    start_line, end_line, start_char, end_char,
                    quote_prefix, quote_exact, quote_suffix, doc_content_hash,
                    rating, label, note, tags_json, promote_to_search, anchor_state,
                    reviewer_id, created_at_utc, updated_at_utc
                ) VALUES (
                    $kb, $dom, $gran, $tid,
                    $sl, $el, $sc, $ec,
                    $qp, $qe, $qs, $hash,
                    $rat, $lbl, $note, $tags, $prom, 'exact',
                    $rev, $now, $now
                ) ON CONFLICT(reviewer_id) WHERE reviewer_id GLOB 'workflow:*' AND label='summary'
                DO UPDATE SET reviewer_id=excluded.reviewer_id RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$kb", req.KnowledgeBaseId);
            cmd.Parameters.AddWithValue("$dom", req.AnchorDomain.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$gran", req.Granularity.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$tid", req.TargetId);
            cmd.Parameters.AddWithValue("$sl", (object?)req.StartLine ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$el", (object?)req.EndLine ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sc", (object?)req.StartChar ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ec", (object?)req.EndChar ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$qp", (object?)req.QuotePrefix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$qe", (object?)exact ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$qs", (object?)req.QuoteSuffix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hash", (object?)req.DocContentHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rat", rating);
            cmd.Parameters.AddWithValue("$lbl", string.IsNullOrWhiteSpace(req.Label) ? "note" : req.Label.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$note", (object?)req.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tags", (object?)tagsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$prom", req.PromoteToSearch ? 1 : 0);
            cmd.Parameters.AddWithValue("$rev", string.IsNullOrWhiteSpace(req.ReviewerId) ? "default" : req.ReviewerId);
            cmd.Parameters.AddWithValue("$now", now);

            var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            return new AnnotationRecord
            {
                Id = id,
                KnowledgeBaseId = req.KnowledgeBaseId,
                AnchorDomain = req.AnchorDomain.Trim().ToLowerInvariant(),
                Granularity = req.Granularity.Trim().ToLowerInvariant(),
                TargetId = req.TargetId,
                StartLine = req.StartLine,
                EndLine = req.EndLine,
                StartChar = req.StartChar,
                EndChar = req.EndChar,
                QuotePrefix = req.QuotePrefix,
                QuoteExact = exact,
                QuoteSuffix = req.QuoteSuffix,
                Rating = rating,
                Label = string.IsNullOrWhiteSpace(req.Label) ? "note" : req.Label.Trim().ToLowerInvariant(),
                Note = req.Note,
                Tags = req.Tags ?? new List<string>(),
                PromoteToSearch = req.PromoteToSearch,
                AnchorState = "exact",
                ReviewerId = string.IsNullOrWhiteSpace(req.ReviewerId) ? "default" : req.ReviewerId,
                CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(now),
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(now)
            };
        }
        finally { _lock.Release(); }
    }

    public async Task<bool> EditAsync(long id, long expected, string note, int rating, CancellationToken ct)
    {
        await InitializeAsync(ct);
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                UPDATE annotations SET note=$note, rating=$rating, updated_at_utc=MAX($now,updated_at_utc+1)
                WHERE id=$id AND updated_at_utc=$expected AND anchor_state!='archived' AND promote_to_search=0
                """;
            cmd.Parameters.AddWithValue("$expected", expected);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$note", note);
            cmd.Parameters.AddWithValue("$rating", rating);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return await cmd.ExecuteNonQueryAsync(ct) == 1;
        }
        finally { _lock.Release(); }
    }

    public async Task<bool> ArchiveAsync(long id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE annotations SET anchor_state = 'archived', updated_at_utc = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", id);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _lock.Release(); }
    }

    public async Task<AnnotationPageResult> QueryAsync(
        string? kbId, string? domain, string? granularity, string? targetId,
        int? fromLine, int? toLine, string? tag, int page, int pageSize, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;

        await _lock.WaitAsync(ct);
        try
        {
            var where = new StringBuilder("WHERE anchor_state != 'archived'");
            using var countCmd = _conn!.CreateCommand();
            using var listCmd = _conn.CreateCommand();
            void Add(string n, object v) { countCmd.Parameters.AddWithValue(n, v); listCmd.Parameters.AddWithValue(n, v); }

            if (!string.IsNullOrWhiteSpace(kbId)) { where.Append(" AND kb_id = $kb"); Add("$kb", kbId); }
            if (!string.IsNullOrWhiteSpace(domain)) { where.Append(" AND anchor_domain = $dom"); Add("$dom", domain.ToLowerInvariant()); }
            if (!string.IsNullOrWhiteSpace(granularity)) { where.Append(" AND granularity = $gran"); Add("$gran", granularity.ToLowerInvariant()); }
            if (!string.IsNullOrWhiteSpace(targetId)) { where.Append(" AND target_id = $tid"); Add("$tid", targetId); }
            if (fromLine.HasValue) { where.Append(" AND COALESCE(end_line, start_line, 0) >= $fl"); Add("$fl", fromLine.Value); }
            if (toLine.HasValue) { where.Append(" AND COALESCE(start_line, end_line, 0) <= $tl"); Add("$tl", toLine.Value); }
            if (!string.IsNullOrWhiteSpace(tag)) { where.Append(" AND tags_json LIKE $tag"); Add("$tag", $"%\"{tag}\"%"); }

            countCmd.CommandText = $"SELECT COUNT(*) FROM annotations {where};";
            var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));

            listCmd.CommandText = $"""
                SELECT id, kb_id, anchor_domain, granularity, target_id,
                       start_line, end_line, start_char, end_char,
                       quote_prefix, quote_exact, quote_suffix,
                       rating, label, note, tags_json, promote_to_search, anchor_state,
                       reviewer_id, created_at_utc, updated_at_utc
                FROM annotations {where}
                ORDER BY updated_at_utc DESC
                LIMIT $limit OFFSET $offset;
                """;
            listCmd.Parameters.AddWithValue("$limit", pageSize);
            listCmd.Parameters.AddWithValue("$offset", offset);

            var items = new List<AnnotationRecord>();
            using var r = await listCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) items.Add(ReadAnnotation(r));
            return new AnnotationPageResult { Page = page, PageSize = pageSize, TotalCount = total, Items = items };
        }
        finally { _lock.Release(); }
    }

    public async Task<AnnotationLinkRecord> CreateLinkAsync(CreateAnnotationLinkRequest req, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rel = req.RelationType.Trim().ToLowerInvariant();
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO annotation_links (source_annotation_id, target_annotation_id, relation_type, note, created_at_utc)
                VALUES ($src, $dst, $rel, $note, $now)
                ON CONFLICT(source_annotation_id, target_annotation_id, relation_type) DO UPDATE SET note = excluded.note
                RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$src", req.SourceAnnotationId);
            cmd.Parameters.AddWithValue("$dst", req.TargetAnnotationId);
            cmd.Parameters.AddWithValue("$rel", rel);
            cmd.Parameters.AddWithValue("$note", (object?)req.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            return new AnnotationLinkRecord
            {
                Id = id,
                SourceAnnotationId = req.SourceAnnotationId,
                TargetAnnotationId = req.TargetAnnotationId,
                RelationType = rel,
                Note = req.Note,
                CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(now)
            };
        }
        finally { _lock.Release(); }
    }

    public async Task<AnnotationGraphResult> GetGraphAsync(long rootId, int maxHops, int maxNodes, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        maxHops = Math.Clamp(maxHops, 1, 3);
        maxNodes = Math.Clamp(maxNodes, 10, 100);

        await _lock.WaitAsync(ct);
        try
        {
            var visited = new HashSet<long> { rootId };
            var frontier = new List<long> { rootId };
            var links = new Dictionary<long, AnnotationLinkRecord>();
            bool truncated = false;

            for (int hop = 0; hop < maxHops && frontier.Count > 0 && !truncated; hop++)
            {
                var nextFrontier = new List<long>();
                var idList = string.Join(",", frontier);
                using var cmd = _conn!.CreateCommand();
                cmd.CommandText = $"SELECT id, source_annotation_id, target_annotation_id, relation_type, note, created_at_utc FROM annotation_links WHERE source_annotation_id IN ({idList}) OR target_annotation_id IN ({idList});";
                using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var link = new AnnotationLinkRecord
                    {
                        Id = r.GetInt64(0),
                        SourceAnnotationId = r.GetInt64(1),
                        TargetAnnotationId = r.GetInt64(2),
                        RelationType = r.GetString(3),
                        Note = r.IsDBNull(4) ? null : r.GetString(4),
                        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5))
                    };
                    links[link.Id] = link;
                    foreach (var nid in new[] { link.SourceAnnotationId, link.TargetAnnotationId })
                    {
                        if (visited.Count >= maxNodes) { truncated = true; break; }
                        if (visited.Add(nid)) nextFrontier.Add(nid);
                    }
                }
                frontier = nextFrontier;
            }

            var nodes = new List<AnnotationRecord>();
            if (visited.Count > 0)
            {
                using var nCmd = _conn!.CreateCommand();
                nCmd.CommandText = $"""
                    SELECT id, kb_id, anchor_domain, granularity, target_id,
                           start_line, end_line, start_char, end_char,
                           quote_prefix, quote_exact, quote_suffix,
                           rating, label, note, tags_json, promote_to_search, anchor_state,
                           reviewer_id, created_at_utc, updated_at_utc
                    FROM annotations WHERE id IN ({string.Join(",", visited)}) AND anchor_state != 'archived';
                    """;
                using var r = await nCmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) nodes.Add(ReadAnnotation(r));
            }

            return new AnnotationGraphResult
            {
                RootId = rootId,
                MaxHops = maxHops,
                Truncated = truncated,
                Nodes = nodes,
                Links = new List<AnnotationLinkRecord>(links.Values)
            };
        }
        finally { _lock.Release(); }
    }

    private static AnnotationRecord ReadAnnotation(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        KnowledgeBaseId = r.GetString(1),
        AnchorDomain = r.GetString(2),
        Granularity = r.GetString(3),
        TargetId = r.GetString(4),
        StartLine = r.IsDBNull(5) ? null : r.GetInt32(5),
        EndLine = r.IsDBNull(6) ? null : r.GetInt32(6),
        StartChar = r.IsDBNull(7) ? null : r.GetInt32(7),
        EndChar = r.IsDBNull(8) ? null : r.GetInt32(8),
        QuotePrefix = r.IsDBNull(9) ? null : r.GetString(9),
        QuoteExact = r.IsDBNull(10) ? null : r.GetString(10),
        QuoteSuffix = r.IsDBNull(11) ? null : r.GetString(11),
        Rating = r.GetInt32(12),
        Label = r.GetString(13),
        Note = r.IsDBNull(14) ? null : r.GetString(14),
        Tags = r.IsDBNull(15) ? new List<string>() : (JsonSerializer.Deserialize<List<string>>(r.GetString(15)) ?? new List<string>()),
        PromoteToSearch = r.GetInt32(16) != 0,
        AnchorState = r.GetString(17),
        ReviewerId = r.GetString(18),
        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(19)),
        UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(20))
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _conn?.Close();
        _conn?.Dispose();
        _lock.Dispose();
    }
}

public static class AnnotationExtensions
{
    public static IServiceCollection AddFineGrainedAnnotations(this IServiceCollection services)
    {
        services.AddSingleton<IAnnotationStorageAdapter>(sp =>
        {
            var cfg = sp.GetService<ConfigManager>()?.Load();
            var dataPath = string.IsNullOrWhiteSpace(cfg?.DataPath) ? "data" : cfg.DataPath;
            return new SqliteAnnotationStorageAdapter(Path.Combine(dataPath, "system", "annotations.db"));
        });
        return services;
    }
}
