using System.Globalization;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Metadata;
using ReferenceRAG.Infrastructure.Features.Graph.Services;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage;
using ReferenceRAG.Infrastructure.Features.Search.Lexical;
using ReferenceRAG.Core.Features.Search.Lexical;
using ReferenceRAG.Infrastructure.Features.Search.Fusion;
using JiebaNet.Segmenter;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Tracing;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Storage;

/// <summary>
/// 单个知识库存储实现（管理对应 data/kbs/{kbId}/kb.db 文件）
/// </summary>
public sealed partial class SqliteKnowledgeBaseStore : IKnowledgeBaseStore, IGraphStore, IDisposable
{
    public string KnowledgeBaseId { get; }
    public IGraphStore GraphStore => this;
    public static ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledRuleCache? GlobalRuleCache { get; set; }
    private readonly string _dbPath;
    private readonly ILogger<SqliteKnowledgeBaseStore>? _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _initialized;
    private bool _disposed;
    private static readonly JiebaSegmenter LexicalSegmenter = new();

    // ── 词法查询统计缓存 ────────────────────────────────────────────────────
    // corpusSize = COUNT(*) chunks（57k 行约 18ms），df 走「带上限的 COUNT」逐词统计（11 词约 20ms）。
    // 两者都只在 read_revision 变化（内容代次推进）时失效，热路径零成本。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Revision, int Total)> CorpusSizeCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> TermDfCache = new();
    private const int TermDfCacheCapacity = 50_000;

    public SqliteKnowledgeBaseStore(string knowledgeBaseId, string dbPath, ILogger<SqliteKnowledgeBaseStore>? logger = null)
    {
        KnowledgeBaseId = knowledgeBaseId ?? throw new ArgumentNullException(nameof(knowledgeBaseId));
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _logger = logger;
    }

    private SqliteConnection CreateConnection(bool readOnly = false)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        var conn = new SqliteConnection(builder.ConnectionString);
        conn.Open();
        using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA mmap_size = 268435456;
                PRAGMA cache_size = -32000;
                PRAGMA temp_store = MEMORY;
            ";
            pragmaCmd.ExecuteNonQuery();
        }
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _writeGate.WaitAsync(ct);
        try
        {
            if (_initialized) return;

            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS kb_manifest (
                    kb_id TEXT PRIMARY KEY,
                    index_epoch INTEGER NOT NULL DEFAULT 1,
                    read_revision INTEGER NOT NULL DEFAULT 1,
                    content_generation INTEGER NOT NULL DEFAULT 1,
                    vector_generation INTEGER NOT NULL DEFAULT 1,
                    active_spec_hash TEXT,
                    target_spec_hash TEXT,
                    previous_spec_hash TEXT,
                    cohort_set_revision INTEGER NOT NULL DEFAULT 1,
                    active_vector_count INTEGER NOT NULL DEFAULT 0,
                    lexical_generation INTEGER NOT NULL DEFAULT 0,
                    lexical_indexed_rowid INTEGER NOT NULL DEFAULT 0,
                    entity_generation INTEGER NOT NULL DEFAULT 0,
                    tokenizer_version TEXT,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS documents (
                    id TEXT PRIMARY KEY,
                    connector_id TEXT NOT NULL,
                    source_key TEXT NOT NULL,
                    locator TEXT,
                    source_revision TEXT,
                    content_hash TEXT NOT NULL,
                    document_version INTEGER NOT NULL DEFAULT 1,
                    parse_status TEXT,
                    title TEXT,
                    diagnostic_message TEXT,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    UNIQUE(connector_id, source_key)
                );
                CREATE INDEX IF NOT EXISTS idx_docs_conn ON documents(connector_id);

                CREATE TABLE IF NOT EXISTS chunks (
                    id TEXT PRIMARY KEY,
                    document_id TEXT NOT NULL,
                    document_version INTEGER NOT NULL,
                    ordinal INTEGER NOT NULL,
                    text TEXT NOT NULL,
                    text_blob BLOB,
                    token_count INTEGER NOT NULL,
                    embedding_text TEXT,
                    start_line INTEGER NOT NULL DEFAULT 0,
                    end_line INTEGER NOT NULL DEFAULT 0,
                    heading_path TEXT,
                    FOREIGN KEY(document_id) REFERENCES documents(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_chunks_doc_id ON chunks(document_id);

                CREATE TABLE IF NOT EXISTS chunk_vectors (
                    chunk_id TEXT PRIMARY KEY,
                    document_id TEXT NOT NULL,
                    vector_blob BLOB NOT NULL,
                    dimension INTEGER NOT NULL,
                    producer_cohort TEXT,
                    FOREIGN KEY(document_id) REFERENCES documents(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_chunk_vectors_doc ON chunk_vectors(document_id);

                -- 词法倒排索引：与 chunks 配合使用，已移除停写冗余旧表 fts_chunks，避免双写与双倍存储放大。
                -- detail 必须保持 full：contentless 配合 detail=column 时 bm25() 恒为 0（排序信号全失），
                -- 且 NEAR 与短语查询会直接报 detail!=full 不支持，被降级 catch 吞成空结果。
                CREATE VIRTUAL TABLE IF NOT EXISTS fts_chunks_lexical USING fts5(
                    title,
                    heading,
                    text,
                    content='',
                    contentless_delete=1
                );

                -- 更激进的自动段合并（默认 4）：本表按 200 块/批写入，默认值来不及合并，
                -- 段数上千后，查询一个不存在的词要在每个 segment 各查一次 term 索引（实测 230ms）。
                -- 注意语法：FTS5 的配置命令必须写成 (表名, rank) VALUES('键', 值)，
                -- 写成 VALUES('automerge=8') 会报 SQL logic error。
                INSERT INTO fts_chunks_lexical(fts_chunks_lexical, rank) VALUES('automerge', 8);
                INSERT INTO fts_chunks_lexical(fts_chunks_lexical, rank) VALUES('crisismerge', 32);

                CREATE TABLE IF NOT EXISTS graph_nodes (
                    id        TEXT PRIMARY KEY,
                    title     TEXT NOT NULL DEFAULT '',
                    type      TEXT NOT NULL DEFAULT 'document',
                    chunk_ids TEXT NOT NULL DEFAULT '[]',
                    metadata  TEXT NOT NULL DEFAULT '{}'
                );
                CREATE TABLE IF NOT EXISTS graph_edges (
                    from_id     TEXT NOT NULL,
                    to_id       TEXT NOT NULL,
                    type        TEXT NOT NULL DEFAULT 'wikilink',
                    line_number INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (from_id, to_id, type)
                );
                CREATE INDEX IF NOT EXISTS idx_graph_edges_from ON graph_edges(from_id);
                CREATE INDEX IF NOT EXISTS idx_graph_edges_to   ON graph_edges(to_id);
                CREATE INDEX IF NOT EXISTS idx_graph_nodes_title ON graph_nodes(title);
            ";
            await cmd.ExecuteNonQueryAsync(ct);

            // 检查初始 Manifest
            cmd.CommandText = "SELECT COUNT(*) FROM kb_manifest WHERE kb_id = @id;";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
            var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            if (count == 0)
            {
                cmd.CommandText = @"
                    INSERT INTO kb_manifest (
                        kb_id, index_epoch, read_revision, content_generation,
                        vector_generation, cohort_set_revision, active_vector_count, updated_at
                    ) VALUES (
                        @id, 1, 1, 1, 1, 1, 0, @now
                    );
                ";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            const int currentSchemaVersion = 2;
            int currentUserVersion = 0;
            using (var uvCmd = conn.CreateCommand())
            {
                uvCmd.CommandText = "PRAGMA user_version;";
                currentUserVersion = Convert.ToInt32(await uvCmd.ExecuteScalarAsync(ct));
            }
            if (currentUserVersion < currentSchemaVersion)
            {
            // 升级与兼容性探测：为历史已有数据库平滑补全 start_line, end_line, heading_path 字段
            try {
                using var alterLine1 = conn.CreateCommand();
                alterLine1.CommandText = "ALTER TABLE chunks ADD COLUMN start_line INTEGER NOT NULL DEFAULT 0;";
                await alterLine1.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            try {
                using var alterLine2 = conn.CreateCommand();
                alterLine2.CommandText = "ALTER TABLE chunks ADD COLUMN end_line INTEGER NOT NULL DEFAULT 0;";
                await alterLine2.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            try {
                using var alterHeading = conn.CreateCommand();
                alterHeading.CommandText = "ALTER TABLE chunks ADD COLUMN heading_path TEXT;";
                await alterHeading.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            // 确保 documents 表包含 parse_status 与 diagnostic_message 字段
            try {
                using var alterStatus = conn.CreateCommand();
                alterStatus.CommandText = "ALTER TABLE documents ADD COLUMN parse_status TEXT;";
                await alterStatus.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            try {
                using var alterDiag = conn.CreateCommand();
                alterDiag.CommandText = "ALTER TABLE documents ADD COLUMN diagnostic_message TEXT;";
                await alterDiag.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            foreach (var colSql in new[]
            {
                "ALTER TABLE documents ADD COLUMN chunking_spec_id TEXT;",
                "ALTER TABLE documents ADD COLUMN book_config_json TEXT;",
                "ALTER TABLE documents ADD COLUMN embedding_status TEXT;",
                "ALTER TABLE documents ADD COLUMN graph_status TEXT;",
                "ALTER TABLE documents ADD COLUMN file_size_bytes INTEGER NOT NULL DEFAULT 0;",
                "ALTER TABLE documents ADD COLUMN doc_date_utc TEXT;",
                "ALTER TABLE documents ADD COLUMN doc_date_epoch_ms INTEGER;",
                "ALTER TABLE documents ADD COLUMN doc_date_source TEXT;",
                "ALTER TABLE documents ADD COLUMN category TEXT;",
                "ALTER TABLE documents ADD COLUMN source_id TEXT;",
                "ALTER TABLE documents ADD COLUMN metadata_version INTEGER NOT NULL DEFAULT 0;"
            })
            {
                try
                {
                    using var alterBookCol = conn.CreateCommand();
                    alterBookCol.CommandText = colSql;
                    await alterBookCol.ExecuteNonQueryAsync(ct);
                }
                catch (SqliteException) { }
            }

            foreach (var idxSql in new[]
            {
                "CREATE INDEX IF NOT EXISTS idx_docs_date_epoch ON documents(doc_date_epoch_ms) WHERE doc_date_epoch_ms IS NOT NULL;",
                "CREATE INDEX IF NOT EXISTS idx_docs_cat_date ON documents(category COLLATE NOCASE, doc_date_epoch_ms);",
                "CREATE INDEX IF NOT EXISTS idx_docs_srcid_date ON documents(source_id COLLATE NOCASE, doc_date_epoch_ms);",
                "CREATE INDEX IF NOT EXISTS idx_docs_meta_ver ON documents(metadata_version);"
            })
            {
                try
                {
                    using var idxMetaCmd = conn.CreateCommand();
                    idxMetaCmd.CommandText = idxSql;
                    await idxMetaCmd.ExecuteNonQueryAsync(ct);
                }
                catch (SqliteException) { }
            }

            try {
                using var alterEntityGen = conn.CreateCommand();
                alterEntityGen.CommandText = "ALTER TABLE kb_manifest ADD COLUMN entity_generation INTEGER NOT NULL DEFAULT 0;";
                await alterEntityGen.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            try {
                using var alterTextBlob = conn.CreateCommand();
                alterTextBlob.CommandText = "ALTER TABLE chunks ADD COLUMN text_blob BLOB;";
                await alterTextBlob.ExecuteNonQueryAsync(ct);
            } catch (SqliteException) { }

            using (var ensureTitle = conn.CreateCommand())
            {
                ensureTitle.CommandText = "SELECT 1 FROM pragma_table_info('documents') WHERE name = 'title'";
                if (await ensureTitle.ExecuteScalarAsync(ct) == null)
                {
                    ensureTitle.CommandText = "ALTER TABLE documents ADD COLUMN title TEXT";
                    await ensureTitle.ExecuteNonQueryAsync(ct);
                }
            }

            // 确保 chunks 表包含 enabled 字段与索引
            try
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = "ALTER TABLE chunks ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1;";
                await alterCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { }
            try
            {
                using var idxCmd = conn.CreateCommand();
                idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS idx_chunks_enabled ON chunks(enabled);";
                await idxCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { }

            // 词法索引代次与断点续传检查点（历史库平滑补列）
            try
            {
                using var alterLexGen = conn.CreateCommand();
                alterLexGen.CommandText = "ALTER TABLE kb_manifest ADD COLUMN lexical_generation INTEGER NOT NULL DEFAULT 0;";
                await alterLexGen.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { }
            try
            {
                using var alterLexRow = conn.CreateCommand();
                alterLexRow.CommandText = "ALTER TABLE kb_manifest ADD COLUMN lexical_indexed_rowid INTEGER NOT NULL DEFAULT 0;";
                await alterLexRow.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { }
            try
            {
                using var alterTokVer = conn.CreateCommand();
                alterTokVer.CommandText = "ALTER TABLE kb_manifest ADD COLUMN tokenizer_version TEXT;";
                await alterTokVer.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { }
            try
            {
                using var alterPrevSpec = conn.CreateCommand();
                alterPrevSpec.CommandText = "ALTER TABLE kb_manifest ADD COLUMN previous_spec_hash TEXT;";
                await alterPrevSpec.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { }

                using var setUvCmd = conn.CreateCommand();
                setUvCmd.CommandText = $"PRAGMA user_version = {currentSchemaVersion};";
                await setUvCmd.ExecuteNonQueryAsync(ct);
            }

            await EnsureContentlessLexicalSchemaAsync(conn, ct);

            // 历史影子表才有生成时间和版本，初始化时仅校正比全部有效向量更早的状态。
            using var columns = conn.CreateCommand();
            columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('chunk_vectors') WHERE name IN ('source_version', 'created_at');";
            if (Convert.ToInt32(await columns.ExecuteScalarAsync(ct)) == 2)
            {
                using var repair = conn.BeginTransaction();
                await RefreshBookEmbeddingStatusAsync(conn, repair, ct, historical: true);
                repair.Commit();
            }

            _initialized = true;
            _logger?.LogInformation("[SqliteKnowledgeBaseStore] kb.db 初始化完成: {KbId} ({DbPath})", KnowledgeBaseId, _dbPath);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IndexManifest> GetManifestAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT kb_id, index_epoch, read_revision, content_generation,
                   vector_generation, active_spec_hash, target_spec_hash,
                   cohort_set_revision, active_vector_count, updated_at, previous_spec_hash
            FROM kb_manifest
            WHERE kb_id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new IndexManifest(
                KnowledgeBaseId: reader.GetString(0),
                IndexEpoch: reader.GetInt64(1),
                ReadRevision: reader.GetInt64(2),
                ContentGeneration: reader.GetInt64(3),
                VectorGeneration: reader.GetInt64(4),
                ActiveEmbeddingSpecHash: reader.IsDBNull(5) ? null : reader.GetString(5),
                TargetEmbeddingSpecHash: reader.IsDBNull(6) ? null : reader.GetString(6),
                CorpusCohortSetRevision: reader.GetInt64(7),
                ActiveVectorCount: reader.GetInt32(8),
                UpdatedAt: DateTime.Parse(reader.GetString(9)),
                PreviousEmbeddingSpecHash: reader.IsDBNull(10) ? null : reader.GetString(10)
            );
        }

        return new IndexManifest(KnowledgeBaseId, 1, 1, 1, 1, null, null, 1, 0, DateTime.UtcNow);
    }

    public async Task<(int Documents, int Chunks, int VectorizedChunks)> GetSearchIndexCountsAsync(
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);
        using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM documents),
                   (SELECT COUNT(*) FROM chunks WHERE enabled = 1),
                   (SELECT COUNT(*) FROM chunk_vectors v CROSS JOIN chunks c
                    WHERE c.id = v.chunk_id AND c.enabled = 1)
            """;
        using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    public async Task<KnowledgeBaseLexicalStats> GetLexicalStatsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();

        int totalChunks = 0;
        long totalLength = 0;
        using (var cmd = conn.CreateCommand())
        {
            // Brotli 压缩块把明文写入 text_blob 并清空 text，LENGTH(text) 会低估文档长度；
            // 明文部分先由 SQL 汇总，压缩部分在下方按块解码后累加原始字符数。
            cmd.CommandText = @"
                SELECT COUNT(*),
                       COALESCE(SUM(CASE WHEN text_blob IS NULL THEN LENGTH(text) ELSE 0 END), 0)
                FROM chunks WHERE enabled = 1;";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                totalChunks = reader.GetInt32(0);
                totalLength = reader.GetInt64(1);
            }
        }

        if (totalChunks > 0)
        {
            using var blobCmd = conn.CreateCommand();
            blobCmd.CommandText = "SELECT text_blob FROM chunks WHERE enabled = 1 AND text_blob IS NOT NULL;";
            using var blobReader = await blobCmd.ExecuteReaderAsync(ct);
            while (await blobReader.ReadAsync(ct))
            {
                totalLength += ChunkTextCodec.Decode(string.Empty, (byte[])blobReader.GetValue(0)).Length;
            }
        }

        double avgLength = totalChunks > 0 ? (double)totalLength / totalChunks : 200.0;

        int totalDocs = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM documents;";
            var scalar = await cmd.ExecuteScalarAsync(ct);
            if (scalar != null && scalar != DBNull.Value)
            {
                totalDocs = Convert.ToInt32(scalar);
            }
        }

        int vocabSize = totalChunks == 0 ? 0 : Math.Min((int)(totalChunks * 38), 250000);

        return new KnowledgeBaseLexicalStats(
            TotalChunks: totalChunks,
            TotalDocuments: totalDocs,
            TotalVocabularySize: vocabSize,
            AverageDocumentLength: Math.Round(avgLength, 2)
        );
    }

    /// <summary>
    /// 确保词法索引就绪。⚠️ 仅供后台任务 / 索引期调用；查询读路径必须使用 <see cref="GetLexicalIndexStatusAsync"/>，
    /// 严禁在读路径上执行 DDL 或全量分词（历史事故：首次词法查询被阻塞 16 秒）。
    /// </summary>
    public async Task EnsureLexicalIndexAsync(CancellationToken ct = default)
    {
        await BackfillLexicalIndexAsync(500, null, ct);
    }

    /// <summary>
    /// O(1) 裁决词法索引状态：只读连接、无 DDL、无写栅栏，可安全运行在查询请求线程。
    /// 快路径仅读 kb_manifest 一行；仅在"代次不一致/表缺失"时才做一次 COUNT 以给出补齐进度。
    /// </summary>
    public async Task<LexicalIndexStatusInfo> GetLexicalIndexStatusAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var span = TimingScope.Begin("kb.lexical-index.status", SpanCategory.SubPhase, "词法索引状态裁决");
        using var conn = CreateConnection(readOnly: true);

        long contentGen = 0, lexGen = 0, rowId = 0;
        string? tokenizerVersion = null;
        using (var m = conn.CreateCommand())
        {
            m.CommandText = "SELECT content_generation, lexical_generation, lexical_indexed_rowid, tokenizer_version FROM kb_manifest WHERE kb_id=@id";
            m.Parameters.AddWithValue("@id", KnowledgeBaseId);
            using var r = await m.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                contentGen = r.GetInt64(0);
                lexGen = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                rowId = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                tokenizerVersion = r.IsDBNull(3) ? null : r.GetString(3);
            }
        }

        bool tableExists;
        using (var t = conn.CreateCommand())
        {
            t.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='fts_chunks_lexical'";
            tableExists = await t.ExecuteScalarAsync(ct) != null;
        }

        // 快路径：表存在 + 代次对齐 + 有检查点 → 就绪，无需 COUNT
        if (tableExists && lexGen > 0 && lexGen == contentGen && rowId > 0)
        {
            span.SetDetail("Ready (fast-path)");
            return new LexicalIndexStatusInfo(LexicalIndexStatus.Ready, -1, -1, contentGen, lexGen, tokenizerVersion, rowId);
        }

        int chunks;
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT COUNT(*) FROM chunks";
            chunks = Convert.ToInt32(await c.ExecuteScalarAsync(ct) ?? 0);
        }

        if (!tableExists)
        {
            span.SetDetail(chunks == 0 ? "Empty (无表/无分块)" : "Absent (表缺失)");
            return new LexicalIndexStatusInfo(
                chunks == 0 ? LexicalIndexStatus.Empty : LexicalIndexStatus.Absent,
                chunks, 0, contentGen, lexGen, tokenizerVersion, rowId);
        }

        int indexed;
        using (var i = conn.CreateCommand())
        {
            i.CommandText = "SELECT COUNT(*) FROM fts_chunks_lexical";
            indexed = Convert.ToInt32(await i.ExecuteScalarAsync(ct) ?? 0);
        }

        var status = chunks == 0
            ? LexicalIndexStatus.Empty
            : indexed == 0
                ? LexicalIndexStatus.Absent
                : indexed < chunks
                    ? LexicalIndexStatus.Stale
                    : (lexGen == contentGen ? LexicalIndexStatus.Ready : LexicalIndexStatus.Stale);

        span.SetDetail($"{status} (chunks={chunks}, indexed={indexed}, gen={lexGen}/{contentGen})");
        span.SetOutput(indexed);
        return new LexicalIndexStatusInfo(status, chunks, indexed, contentGen, lexGen, tokenizerVersion, rowId);
    }

    /// <summary>
    /// 后台分批补齐词法倒排索引：每批独立事务 + 检查点持久化（可断点续传）+ 并行分词。
    /// 每批仅短暂持有写栅栏，不会长时间阻塞写入；查询读路径不调用本方法。
    /// </summary>
    public async Task<LexicalIndexBackfillResult> BackfillLexicalIndexAsync(
        int batchSize = 500,
        IProgress<LexicalIndexProgress>? progress = null,
        CancellationToken ct = default,
        bool force = false)
    {
        await InitializeAsync(ct);
        var sw = Stopwatch.StartNew();
        using var span = TimingScope.Begin("kb.lexical-index.backfill", SpanCategory.Io, "词法索引补齐");
        span.MarkColdStart();

        await EnsureLexicalTableAsync(ct);

        int total;
        long checkpoint;
        using (var conn = CreateConnection(readOnly: true))
        {
            using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT COUNT(*) FROM chunks";
                total = Convert.ToInt32(await c.ExecuteScalarAsync(ct) ?? 0);
            }
            using (var m = conn.CreateCommand())
            {
                m.CommandText = "SELECT lexical_indexed_rowid FROM kb_manifest WHERE kb_id=@id";
                m.Parameters.AddWithValue("@id", KnowledgeBaseId);
                checkpoint = Convert.ToInt64(await m.ExecuteScalarAsync(ct) ?? 0L);
            }
        }

        // 运维强制重建：忽略检查点与快路径，先清空再全量重建（用于清理历史重复行 / 强制重分词）
        if (force)
        {
            await ClearLexicalIndexAsync(ct);
            checkpoint = 0;
            span.SetDetail("force=true，已清空词法表并从零重建");
        }

        int processed = 0, batchNo = 0;

        if (!force && total == 0)
        {
            return new LexicalIndexBackfillResult(
                KnowledgeBaseId, 0, 0, sw.ElapsedMilliseconds, true, false, "知识库暂无切片，无需补齐");
        }

        // ── 升级兼容快路径 ────────────────────────────────────────────────
        // 历史库可能早已存在完整词法索引，只是 manifest 的 lexical_generation 列是本次新增的（初值 0）。
        // 这种情况下若直接按 checkpoint=0 重建，会对 5w+ 块重复分词，并因 FTS5 无唯一约束产生重复行。
        // 因此先做一次轻量核对：fts 行数与 distinct chunk_id 数都覆盖 chunks 时，仅对齐代次即可。
        if (!force && total > 0 && checkpoint <= 0)
        {
            int indexedRows, distinctIds;
            using (var conn = CreateConnection(readOnly: true))
            using (var i = conn.CreateCommand())
            {
                i.CommandText = "SELECT COUNT(*), COUNT(*) FROM fts_chunks_lexical";
                using var r = await i.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    indexedRows = r.GetInt32(0);
                    distinctIds = r.GetInt32(1);
                }
                else
                {
                    indexedRows = distinctIds = 0;
                }
            }

            if (distinctIds >= total)
            {
                await MarkLexicalGenerationAsync(ct);

                // 升级/并发补齐留下的重复行必须在这里顺手清掉：df 虚高会让 bm25 打分失真，
                // 倒排表翻倍会让查询耗时翻倍。这一步是幂等的，重复执行无副作用。
                var repaired = 0;
                if (indexedRows > distinctIds)
                {
                    repaired = await RepairLexicalIndexAsync(ct);
                }

                span.SetDetail($"快路径：索引已完整（{indexedRows} 行 / {distinctIds} 块），仅对齐代次" +
                               (repaired > 0 ? $"，自愈清理 {repaired} 行" : string.Empty));
                _logger?.LogInformation(
                    "[SqliteKnowledgeBaseStore] 词法索引已完整，跳过重建仅对齐代次: {KbId}，{Indexed}/{Total} 块，清理重复 {Repaired} 行，耗时 {Elapsed}ms",
                    KnowledgeBaseId, distinctIds, total, repaired, sw.ElapsedMilliseconds);
                return new LexicalIndexBackfillResult(
                    KnowledgeBaseId, 0, total, sw.ElapsedMilliseconds, true, false,
                    $"索引已完整（{distinctIds}/{total}），仅对齐代次");
            }

            // 索引不完整：从零重建前必须清空历史残留，避免重复行污染检索结果
            await ClearLexicalIndexAsync(ct);
        }

        try
        {
            int casConflicts = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rows = await ReadChunkBatchAsync(checkpoint, Math.Clamp(batchSize, 50, 2000), ct);
                if (rows.Count == 0) break;

                var tokenized = TokenizeBatch(rows);
                var written = await WriteLexicalBatchAsync(rows, tokenized, checkpoint, ct);
                if (!written)
                {
                    // 另一个写者已推进检查点：本批作废，从最新检查点续跑（绝不重复插入）。
                    var latest = await ReadLexicalCheckpointAsync(ct);
                    casConflicts++;
                    _logger?.LogInformation(
                        "[SqliteKnowledgeBaseStore] 词法补齐检查点冲突（{KbId}）：本批已回滚，检查点 {From} → {To}",
                        KnowledgeBaseId, checkpoint, latest);
                    if (latest > checkpoint)
                    {
                        checkpoint = latest;
                        continue;
                    }
                    if (casConflicts >= 5)
                    {
                        span.SetDetail($"检查点竞争 {casConflicts} 次，让出本次补齐");
                        break;
                    }
                    continue;
                }

                checkpoint = rows[^1].RowId;
                processed += rows.Count;
                batchNo++;
                progress?.Report(new LexicalIndexProgress(KnowledgeBaseId, processed, total, batchNo, "分词与写入"));
            }

            // 完成后对齐代次（内容未变更时即等价于"索引与内容一致"）
            await MarkLexicalGenerationAsync(ct);

            // 自愈：仅当本次确实写入了新批次、或强制重建、或检测到行数不一致时才核对修复与优化
            bool repairedAny = false;
            if (processed > 0 || force)
            {
                var (rows_, distinct) = await GetLexicalRowCountsAsync(ct);
                if (rows_ != distinct || rows_ != total)
                {
                    var removed = await RepairLexicalIndexAsync(ct);
                    repairedAny = removed > 0;
                    span.SetDetail($"补齐 {processed}/{total} 块，{batchNo} 批；自愈清理 {removed} 行（{rows_}→{rows_ - removed}）");
                }
                else
                {
                    span.SetDetail($"补齐 {processed}/{total} 块，{batchNo} 批");
                }

                // 段合并：仅在真正发生批量补齐或强制重建时执行一次 FTS5 optimize，空操作禁止触发！
                await OptimizeLexicalIndexAsync(ct);
            }
            else
            {
                span.SetDetail($"快路径跳过：检查点 {checkpoint} 已覆盖全部 {total} 块（0 写入，跳过 optimize）");
            }

            span.SetOutput(processed);
            _logger?.LogInformation(
                "[SqliteKnowledgeBaseStore] 词法索引补齐完成: {KbId}，{Processed}/{Total} 块，{Batches} 批，耗时 {Elapsed}ms",
                KnowledgeBaseId, processed, total, batchNo, sw.ElapsedMilliseconds);

            return new LexicalIndexBackfillResult(KnowledgeBaseId, processed, total, sw.ElapsedMilliseconds, true, false);
        }
        catch (OperationCanceledException)
        {
            span.SetDetail($"已取消（检查点 {checkpoint}，已处理 {processed}/{total}）");
            throw;
        }
        catch (Exception ex)
        {
            span.Fail(ex);
            _logger?.LogError(ex, "[SqliteKnowledgeBaseStore] 词法索引补齐失败: {KbId}", KnowledgeBaseId);
            return new LexicalIndexBackfillResult(KnowledgeBaseId, processed, total, sw.ElapsedMilliseconds, false, false, ex.Message);
        }
    }

    /// <summary>建表（DDL 仅在写栅栏内短时执行，幂等）。</summary>
    private async Task EnsureLexicalTableAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            await EnsureContentlessLexicalSchemaAsync(conn, ct);
        }
        finally { _writeGate.Release(); }
    }

    private async Task EnsureContentlessLexicalSchemaAsync(SqliteConnection conn, CancellationToken ct)
    {
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='fts_chunks_lexical';";
            var existingSql = (await check.ExecuteScalarAsync(ct)) as string;
            if (!string.IsNullOrEmpty(existingSql)
                && (!existingSql.Contains("content=''", StringComparison.OrdinalIgnoreCase)
                    || !existingSql.Contains("contentless_delete=1", StringComparison.OrdinalIgnoreCase)
                    || existingSql.Contains("detail=column", StringComparison.OrdinalIgnoreCase)))
            {
                _logger?.LogInformation("[SqliteKnowledgeBaseStore] 检测到旧版 fts_chunks_lexical Schema，自动重建为 rowid 关联无内容 FTS5: {KbId}", KnowledgeBaseId);
                using var drop = conn.CreateCommand();
                drop.CommandText = @"
                    DROP TABLE IF EXISTS fts_chunks_lexical;
                    UPDATE kb_manifest SET lexical_generation = 0, lexical_indexed_rowid = 0, tokenizer_version = NULL;";
                await drop.ExecuteNonQueryAsync(ct);
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE VIRTUAL TABLE IF NOT EXISTS fts_chunks_lexical USING fts5(
                title,
                heading,
                text,
                content='',
                contentless_delete=1
            );
            INSERT INTO fts_chunks_lexical(fts_chunks_lexical, rank) VALUES('automerge', 8);
            INSERT INTO fts_chunks_lexical(fts_chunks_lexical, rank) VALUES('crisismerge', 32);";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<(long RowId, string ChunkId, string DocumentId, string SourceKey, string Text)>> ReadChunkBatchAsync(
        long afterRowId, int limit, CancellationToken ct)
    {
        var rows = new List<(long, string, string, string, string)>(limit);
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.rowid, c.id, c.document_id, d.source_key, c.text, c.text_blob
            FROM chunks c JOIN documents d ON d.id = c.document_id
            WHERE c.rowid > @last ORDER BY c.rowid LIMIT @lim";
        cmd.Parameters.AddWithValue("@last", afterRowId);
        cmd.Parameters.AddWithValue("@lim", limit);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var rawText = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
            var blob = reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5);
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), ChunkTextCodec.Decode(rawText, blob)));
        }
        return rows;
    }

    private ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? TryGetCurationRules(
        string channel,
        string? docId = null)
    {
        var cache = GlobalRuleCache;
        if (cache == null) return null;
        return cache.GetCompiledAsync(channel, KnowledgeBaseId, docId, "jieba", CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    /// <summary>并行分词（jieba 只读字典，线程安全），显著降低全量构建的 CPU 墙钟时间。</summary>
    private static (string Title, string Heading, string Text)[] TokenizeBatch(
        List<(long RowId, string ChunkId, string DocumentId, string SourceKey, string Text)> rows,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? ftsRules = null)
    {
        var result = new (string, string, string)[rows.Count];
        var dop = Math.Clamp(Environment.ProcessorCount, 1, 4);
        if (dop <= 1)
        {
            for (int i = 0; i < rows.Count; i++)
                result[i] = TokenizeRow(rows[i].SourceKey, rows[i].Text, ftsRules);
            return result;
        }

        Parallel.For(0, rows.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, i =>
        {
            result[i] = TokenizeRow(rows[i].SourceKey, rows[i].Text, ftsRules);
        });
        return result;
    }

    private static (string Title, string Heading, string Text) TokenizeRow(
        string sourceKey,
        string text,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? rules = null)
        => (TokenizeLexical(ExtractTitle(sourceKey, text), rules), TokenizeLexical(ExtractHeading(text), rules), TokenizeLexical(text, rules));

    /// <summary>清空词法索引（仅用于从零重建前的清理，避免 FTS5 无唯一约束导致的重复行）。</summary>
    private async Task ClearLexicalIndexAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM fts_chunks_lexical";
                await del.ExecuteNonQueryAsync(ct);
            }
            using (var reset = conn.CreateCommand())
            {
                reset.Transaction = tx;
                reset.CommandText = "UPDATE kb_manifest SET lexical_indexed_rowid = 0, lexical_generation = 0 WHERE kb_id = @id";
                reset.Parameters.AddWithValue("@id", KnowledgeBaseId);
                await reset.ExecuteNonQueryAsync(ct);
            }
            tx.Commit();
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>
    /// 写入一批词法行。返回 <c>false</c> 表示检查点已被另一个写者推进（CAS 失败），本批已回滚。
    ///
    /// 为什么需要 CAS：<c>_writeGate</c> 是**实例级**信号量，而 <c>SqliteKnowledgeBaseStore</c>
    /// 按租约创建、可同时存在多个实例（后台 Worker + 手动触发 + 对账作业）。
    /// 两个实例从同一检查点出发、各自插入同一批 500 行，就会得到 rowid 相差 500 的重复行
    /// （生产库实测 107,966 行 / 57,733 块 = 1.87 倍膨胀，df 甚至超过语料规模）。
    /// FTS5 没有唯一约束，重复行会让倒排表翻倍，是首查 18s 的第二个乘数。
    /// </summary>
    private async Task<bool> WriteLexicalBatchAsync(
        List<(long RowId, string ChunkId, string DocumentId, string SourceKey, string Text)> rows,
        (string Title, string Heading, string Text)[] tokenized,
        long expectedCheckpoint,
        CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            // 先做检查点 CAS：只有"我读到的检查点仍是当前值"才允许写入，跨实例互斥且零新增表。
            int claimed;
            using (var cp = conn.CreateCommand())
            {
                cp.Transaction = tx;
                cp.CommandText = @"UPDATE kb_manifest
                    SET lexical_indexed_rowid=@row, tokenizer_version=@ver, updated_at=@now
                    WHERE kb_id=@id AND lexical_indexed_rowid=@expected";
                cp.Parameters.AddWithValue("@row", rows[^1].RowId);
                cp.Parameters.AddWithValue("@ver", LexicalTokenizerVersion);
                cp.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
                cp.Parameters.AddWithValue("@id", KnowledgeBaseId);
                cp.Parameters.AddWithValue("@expected", expectedCheckpoint);
                claimed = await cp.ExecuteNonQueryAsync(ct);
            }

            if (claimed == 0)
            {
                tx.Rollback();
                return false;
            }

            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO fts_chunks_lexical(rowid, title, heading, text) VALUES(@r,@t,@h,@x)";
                var pr = insert.Parameters.Add("@r", SqliteType.Integer);
                var pt = insert.Parameters.Add("@t", SqliteType.Text);
                var ph = insert.Parameters.Add("@h", SqliteType.Text);
                var px = insert.Parameters.Add("@x", SqliteType.Text);
                for (int i = 0; i < rows.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    pr.Value = rows[i].RowId;
                    pt.Value = tokenized[i].Title;
                    ph.Value = tokenized[i].Heading;
                    px.Value = tokenized[i].Text;
                    await insert.ExecuteNonQueryAsync(ct);
                }
            }
            tx.Commit();
            return true;
        }
        finally { _writeGate.Release(); }
    }

    private async Task<long> ReadLexicalCheckpointAsync(CancellationToken ct)
    {
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT lexical_indexed_rowid FROM kb_manifest WHERE kb_id=@id";
        cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L);
    }

    private async Task MarkLexicalGenerationAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"UPDATE kb_manifest
                    SET lexical_generation = content_generation,
                        lexical_indexed_rowid = COALESCE((SELECT MAX(rowid) FROM chunks), 0),
                        tokenizer_version = @ver,
                        updated_at = @now
                    WHERE kb_id = @id";
                cmd.Parameters.AddWithValue("@ver", LexicalTokenizerVersion);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
                cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>分词器版本号：写入 manifest，版本漂移时触发后台重建，防止索引/查询词项不一致。</summary>
    private const string LexicalTokenizerVersion = "jieba-0.42.2/search-v3-rowid-contentless";

    private static object NormalizeStoredEmbeddingText(string text, string? embeddingText) =>
        string.IsNullOrWhiteSpace(embeddingText) || string.Equals(text, embeddingText, StringComparison.Ordinal)
            ? DBNull.Value
            : embeddingText;

    private async Task<(int Rows, int Distinct)> GetLexicalRowCountsAsync(CancellationToken ct)
    {
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COUNT(*) FROM fts_chunks_lexical";
        using var r = await cmd.ExecuteReaderAsync(ct);
        if (await r.ReadAsync(ct))
        {
            return (r.GetInt32(0), r.GetInt32(1));
        }
        return (0, 0);
    }

    /// <summary>
    /// 清理词法索引中的重复行与孤儿行（FTS5 无唯一约束，历史并发补齐/断点续传会留下重复行）。
    /// 仅在后台补齐收尾与运维端点调用，**绝不在读路径执行**。
    /// 重复行不是"脏数据"这么简单：倒排表长度翻倍会让 df 虚高、bm25 打分失真、查询耗时翻倍。
    /// </summary>
    public async Task<int> RepairLexicalIndexAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var span = TimingScope.Begin("kb.lexical-index.repair", SpanCategory.Io, "词法索引去重");
        var sw = Stopwatch.StartNew();
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            int removed = 0;

            // rowid 关联模式下 rowid 本身唯一，无需按 chunk_id 去重；直接清理孤儿行即可。
            // 孤儿行：chunks 已被删除但词法表还留着（文档删除/重分块的历史残留）
            using (var orphan = conn.CreateCommand())
            {
                orphan.Transaction = tx;
                orphan.CommandText = "DELETE FROM fts_chunks_lexical WHERE rowid NOT IN (SELECT rowid FROM chunks)";
                removed += await orphan.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();

            if (removed > 0)
            {
                _logger?.LogInformation(
                    "[SqliteKnowledgeBaseStore] 词法索引去重完成: {KbId}，清理 {Removed} 行，耗时 {Elapsed}ms",
                    KnowledgeBaseId, removed, sw.ElapsedMilliseconds);
            }
            span.SetOutput(removed);
            span.SetDetail($"清理 {removed} 行重复/孤儿");
            return removed;
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>
    /// 合并 FTS5 段（<c>optimize</c>）。
    /// <para>
    /// <b>为什么必须做：</b>FTS5 每次写入事务产生一个 segment。57k 块按 200 块/批写入 =
    /// 数百个 segment，每个 segment 都有自己的 term 索引。查询一个**不存在**的词时，
    /// 要在每个 segment 的 term B-tree 里各查一次——实测 881MB 库上
    /// 「zzzzzzqqq」239ms、「量子」223ms，而「纠缠」（有命中）只要 4ms。
    /// </para>
    /// <para>
    /// 这不是查询退化，是**索引碎片化**。合并成单个 segment 后 term 查找变成一次 B-tree 查找。
    /// 只在后台补齐收尾与运维端点调用，读路径绝不触发（optimize 会重写整个倒排表）。
    /// </para>
    /// </summary>
    public async Task<bool> OptimizeLexicalIndexAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var span = TimingScope.Begin("kb.lexical-index.optimize", SpanCategory.Io, "FTS5 段合并");
        var sw = Stopwatch.StartNew();
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO fts_chunks_lexical(fts_chunks_lexical) VALUES('optimize')";
            await cmd.ExecuteNonQueryAsync(ct);
            span.SetDetail($"段合并完成 {sw.ElapsedMilliseconds}ms");
            _logger?.LogInformation(
                "[SqliteKnowledgeBaseStore] 词法索引段合并完成: {KbId}，耗时 {Elapsed}ms",
                KnowledgeBaseId, sw.ElapsedMilliseconds);
            return true;
        }
        catch (SqliteException ex)
        {
            span.Fail(ex);
            _logger?.LogWarning(ex, "[SqliteKnowledgeBaseStore] 词法索引段合并失败: {KbId}", KnowledgeBaseId);
            return false;
        }
        finally { _writeGate.Release(); }
    }

    private static async Task<bool> HasLegacyFtsTableAsync(SqliteConnection conn, SqliteTransaction? tx, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='fts_chunks' LIMIT 1;";
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    private static async Task<bool> HasLexicalIndexAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='fts_chunks_lexical'";
        var sql = (string?)await cmd.ExecuteScalarAsync(ct);
        if (sql == null) return false;
        // Clean-Break: 必须包含 title 与 heading 列，若为旧版 3 列结构则视为缺失（由后台补齐重建）
        if (!sql.Contains("title", StringComparison.OrdinalIgnoreCase) || !sql.Contains("heading", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static string ExtractTitle(string sourceKey, string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            var lines = text.Split('\n', 5);
            foreach (var l in lines)
            {
                var trimmed = l.Trim();
                if (trimmed.StartsWith("# ") && trimmed.Length > 2)
                    return trimmed.Substring(2).Trim();
            }
        }
        if (!string.IsNullOrWhiteSpace(sourceKey))
        {
            try
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(sourceKey);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch { }
            return sourceKey;
        }
        return string.Empty;
    }

    private static string ExtractHeading(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lines = text.Split('\n');
        foreach (var l in lines)
        {
            var trimmed = l.Trim();
            if ((trimmed.StartsWith("## ") || trimmed.StartsWith("### ")) && trimmed.Length > 3)
                return trimmed.TrimStart('#', ' ');
        }
        return string.Empty;
    }

    private static string TokenizeLexical(
        string text,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? rules = null)
    {
        var baseTokens = LexicalSegmenter.CutForSearch(text).ToList();
        var expanded = new List<string>(baseTokens.Count + 8);
        foreach (var tok in baseTokens)
        {
            expanded.Add(tok);
            ReferenceRAG.Core.Features.Codebase.CamelSnakeIdentifierTokenizerStrategy.Default.ExpandIdentifiers(tok, expanded);
        }
        if (rules == null) return string.Join(' ', expanded);

        var outTokens = new List<string>(expanded.Count + 4);
        foreach (var tok in expanded)
        {
            if (rules.Stopwords.Contains(tok)) continue;
            if (rules.ForceSplits.TryGetValue(tok, out var parts))
                outTokens.AddRange(parts);
            else
                outTokens.Add(tok);
        }

        var atomic = rules.NoSplitTerms.Concat(rules.Whitelist.Keys)
            .Where(t => !string.IsNullOrWhiteSpace(t) && t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (atomic.Length > 0)
        {
            var matcher = new ReferenceRAG.Infrastructure.Features.Graph.Services.AhoCorasickMatcher(atomic);
            foreach (var (patIdx, start, end) in matcher.MatchLongestNonOverlapping(text))
            {
                if (ReferenceRAG.Infrastructure.Features.Graph.Ner.CurationRuleNerDecorator.HasValidAsciiBoundary(text, start, end))
                    outTokens.Add(atomic[patIdx]);
            }
        }
        return string.Join(' ', outTokens);
    }

    private static string SanitizeLexicalQuery(
        string query,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? rules = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;
        if (query.Length > 4096) throw new ArgumentOutOfRangeException(nameof(query));
        var expansionTerms = ReferenceRAG.Core.Features.Search.PhoneticQueryExpander.GetExpansionTerms(query).ToList();
        var cutTokens = LexicalSegmenter.CutForSearch(query).ToList();

        if (rules != null)
        {
            foreach (var tok in cutTokens.Concat(new[] { query.Trim() }))
            {
                if (rules.EquivalenceClusters.TryGetValue(tok, out var cluster))
                    expansionTerms.AddRange(cluster);
                if (rules.NoSplitTerms.Contains(tok) || rules.Whitelist.ContainsKey(tok))
                    expansionTerms.Add(tok);
            }
        }

        var tokens = cutTokens
            .Concat(expansionTerms)
            .Select(t => t.Trim())
            .Where(t => (rules == null || !rules.Stopwords.Contains(t)) && t.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64);
        return string.Join(" OR ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\""));
    }

    /// <summary>按原句顺序抽取词元（含音近/同义词扩展），供查询规划器做 df 剪枝与相邻 NEAR。</summary>
    private static IReadOnlyList<string> ExtractLexicalTerms(
        string? query,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? rules = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<string>();
        if (query.Length > 4096) throw new ArgumentOutOfRangeException(nameof(query));
        var expansionTerms = ReferenceRAG.Core.Features.Search.PhoneticQueryExpander.GetExpansionTerms(query).ToList();
        var cutTokens = LexicalSegmenter.CutForSearch(query).ToList();
        if (rules != null)
        {
            foreach (var tok in cutTokens.Concat(new[] { query.Trim() }))
            {
                if (rules.EquivalenceClusters.TryGetValue(tok, out var cluster))
                    expansionTerms.AddRange(cluster);
                if (rules.NoSplitTerms.Contains(tok) || rules.Whitelist.ContainsKey(tok))
                    expansionTerms.Add(tok);
            }
        }
        return cutTokens
            .Concat(expansionTerms)
            .Select(t => t.Trim())
            .Where(t => (rules == null || !rules.Stopwords.Contains(t)) && t.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
    }

    private string StatsCacheKey(long revision) => $"{_dbPath}\u0001{revision}";

    private async Task<int> GetCorpusSizeAsync(SqliteConnection conn, SqliteTransaction tx, long readRevision, CancellationToken ct)
    {
        var key = StatsCacheKey(readRevision);
        if (CorpusSizeCache.TryGetValue(key, out var cached) && cached.Revision == readRevision)
        {
            return cached.Total;
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM chunks";
        var total = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
        if (CorpusSizeCache.Count > 1024) CorpusSizeCache.Clear();
        CorpusSizeCache[key] = (readRevision, total);
        return total;
    }

    /// <summary>
    /// 读取词项的文档频率（df）。
    /// <para>
    /// <b>为什么不用 <c>fts5vocab</c>：</b>该虚表不支持按 term 索引查找，任何 <c>WHERE term IN (...)</c>
    /// 都是对「词 × 文档」全表的线性扫描。57k 块 / ~1.7M 条 (term,doc) 记录实测 1,060ms，
    /// 全部落在首查的请求线程上——修好 MATCH 之后它反而成了新的首查瓶颈。
    /// </para>
    /// <para>
    /// <b>现在改用带上限的 COUNT：</b><c>SELECT COUNT(*) FROM (SELECT 1 ... MATCH @t LIMIT @cap)</c>。
    /// 命中上限即停止扫描，因此单个词元的代价被 <c>O(min(df, cap))</c> 约束：稀有词读全部 postings（本来就少），
    /// 高频虚词读到阈值就停。上限取「常见词判定阈值 + 1」，所以上限值本身已足以完成"该剪/不该剪"的裁决；
    /// 且封顶值只会**高估** df，使候选预算更保守（偏向多剪），不会破坏正确性。
    /// </para>
    /// 不可用时返回空统计，规划器会自动退回"全词 OR"（行为与历史版本一致，不抛错）。
    /// </summary>
    private async Task<Dictionary<string, int>> LoadTermDocumentFrequenciesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<string> terms,
        long readRevision,
        int corpusSize,
        CancellationToken ct)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keyPrefix = StatsCacheKey(readRevision);
        var missing = new List<string>();
        foreach (var term in terms)
        {
            if (TermDfCache.TryGetValue($"{keyPrefix}\u0001{term}", out var cachedDf))
            {
                result[term] = cachedDf;
            }
            else
            {
                missing.Add(term);
            }
        }
        if (missing.Count == 0) return result;

        // 上限 = 常见词阈值 + 1：达到该值即可判定"这是虚词/高频词"，继续精确统计没有意义。
        var cap = Math.Max(
            64,
            (int)Math.Ceiling(corpusSize * LexicalQueryPlannerOptions.Default.CommonTermCutoff) + 1);

        try
        {
            foreach (var term in missing.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var q = conn.CreateCommand();
                q.Transaction = tx;
                q.CommandText =
                    "SELECT COUNT(*) FROM (SELECT 1 FROM fts_chunks_lexical " +
                    "WHERE fts_chunks_lexical MATCH @match LIMIT @cap)";
                q.Parameters.AddWithValue("@match", LexicalQueryPlanner.QuotePhrase(term));
                q.Parameters.AddWithValue("@cap", cap);
                var df = Convert.ToInt32(await q.ExecuteScalarAsync(ct) ?? 0);
                result[term] = df;
                if (TermDfCache.Count > TermDfCacheCapacity) TermDfCache.Clear();
                TermDfCache[$"{keyPrefix}\u0001{term}"] = df;
            }
        }
        catch (SqliteException ex)
        {
            _logger?.LogDebug(ex, "[SqliteKnowledgeBaseStore] 词频统计不可用，词法查询退回无统计模式");
        }
        return result;
    }

    /// <summary>
    /// 生成词法 MATCH 表达式（统计驱动）。这是 18s 首查的直接修复点：
    /// 旧实现对 ≤15 字查询直接拼 <c>"他" OR "的" OR "她" ...</c>，命中率 &gt;100% 语料，
    /// bm25 必须对全库打分，冷缓存下退化为 16.7s。
    /// </summary>
    private async Task<LexicalQueryPlan> BuildLexicalQueryPlanAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string query,
        long readRevision,
        CancellationToken ct)
    {
        using var span = TimingScope.Begin("kb.lexical.plan", SpanCategory.SubPhase, "词法查询规划");
        var queryRules = TryGetCurationRules(ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Query);
        var terms = ExtractLexicalTerms(query, queryRules);
        var corpusSize = await GetCorpusSizeAsync(conn, tx, readRevision, ct);
        var df = await LoadTermDocumentFrequenciesAsync(conn, tx, terms, readRevision, corpusSize, ct);
        var plan = LexicalQueryPlanner.Plan(query, terms, df, corpusSize);
        span.SetInput(terms.Count);
        span.SetOutput(plan.AnchorTerms.Count);
        span.SetDetail(plan.Describe());
        return plan;
    }

    private static async Task PopulateLexicalIndexAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        long lastRowId = 0;
        while (true)
        {
            var rows = new List<(long RowId, string ChunkId, string DocumentId, string SourceKey, string Text)>();
            using (var select = conn.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = @"
                    SELECT c.rowid, c.id, c.document_id, d.source_key, c.text, c.text_blob
                    FROM chunks c 
                    JOIN documents d ON d.id = c.document_id
                    WHERE c.rowid > @last 
                    ORDER BY c.rowid LIMIT 500";
                select.Parameters.AddWithValue("@last", lastRowId);
                using var reader = await select.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var rawText = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                    var blob = reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5);
                    rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), ChunkTextCodec.Decode(rawText, blob)));
                }
            }
            if (rows.Count == 0) break;
            var tokenized = TokenizeBatch(rows);
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO fts_chunks_lexical(rowid, title, heading, text) VALUES(@rowid, @title, @heading, @text)";
            var rowIdParam = insert.Parameters.Add("@rowid", SqliteType.Integer);
            var titleParam = insert.Parameters.Add("@title", SqliteType.Text);
            var headingParam = insert.Parameters.Add("@heading", SqliteType.Text);
            var text = insert.Parameters.Add("@text", SqliteType.Text);
            for (int i = 0; i < rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                rowIdParam.Value = rows[i].RowId;
                titleParam.Value = tokenized[i].Title;
                headingParam.Value = tokenized[i].Heading;
                text.Value = tokenized[i].Text;
                await insert.ExecuteNonQueryAsync(ct);
            }
            lastRowId = rows[^1].RowId;
        }
    }

    public async Task<CommitResult> CommitDocumentAsync(IndexBatch batch, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            // 1. 校验写入栅栏 IndexEpoch
            var currentManifest = await GetManifestInternalAsync(conn, tx, ct);
            if (batch.ExpectedIndexEpoch != 0 && batch.ExpectedIndexEpoch != currentManifest.IndexEpoch)
            {
                return new CommitResult(
                    false, 0, currentManifest.ReadRevision,
                    $"写入栅栏过期: 期望代次 Epoch {batch.ExpectedIndexEpoch} != 当前代次 Epoch {currentManifest.IndexEpoch}");
            }

            // 2. 查询当前文档版本
            if (batch.ExpectedReadRevision is long expectedRevision && currentManifest.ReadRevision != expectedRevision)
                return new CommitResult(false, 0, currentManifest.ReadRevision, "索引读取修订已变更，请重新预览。");

            long nextDocVersion = 1;
            string docId;
            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = "SELECT id, document_version FROM documents WHERE connector_id = @c_id AND source_key = @s_key;";
                checkCmd.Parameters.AddWithValue("@c_id", batch.ConnectorId);
                checkCmd.Parameters.AddWithValue("@s_key", batch.SourceKey);
                using var r = await checkCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    docId = r.GetString(0);
                    var existingVer = r.GetInt64(1);
                    if (batch.ExpectedDocumentVersion != 0 && batch.ExpectedDocumentVersion != existingVer)
                    {
                        return new CommitResult(
                            false, existingVer, currentManifest.ReadRevision,
                            $"乐观并发冲突: 期望版本 {batch.ExpectedDocumentVersion} != 当前版本 {existingVer}");
                    }
                    nextDocVersion = existingVer + 1;
                }
                else
                {
                    docId = Guid.NewGuid().ToString("N");
                }
            }

            var now = DateTime.UtcNow.ToString("O");

            // 3. Upsert documents
            var docMeta = batch.Metadata;
            using (var upsertCmd = conn.CreateCommand())
            {
                upsertCmd.Transaction = tx;
                upsertCmd.CommandText = @"
                    INSERT INTO documents (
                        id, connector_id, source_key, locator, source_revision,
                        content_hash, document_version, parse_status, diagnostic_message, title,
                        doc_date_utc, doc_date_epoch_ms, doc_date_source, category, source_id, metadata_version,
                        created_at, updated_at
                    ) VALUES (
                        @id, @c_id, @s_key, @locator, @s_rev,
                        @hash, @ver, @parse_status, @diag_msg, @title,
                        @doc_date_utc, @doc_date_epoch_ms, @doc_date_source, @category, @source_id, @metadata_version,
                        @now, @now
                    )
                    ON CONFLICT(connector_id, source_key) DO UPDATE SET
                        locator = excluded.locator,
                        source_revision = excluded.source_revision,
                        content_hash = excluded.content_hash,
                        document_version = excluded.document_version,
                        parse_status = excluded.parse_status,
                        diagnostic_message = excluded.diagnostic_message,
                        title = excluded.title,
                        doc_date_utc = excluded.doc_date_utc,
                        doc_date_epoch_ms = excluded.doc_date_epoch_ms,
                        doc_date_source = excluded.doc_date_source,
                        category = excluded.category,
                        source_id = excluded.source_id,
                        metadata_version = excluded.metadata_version,
                        updated_at = excluded.updated_at;
                ";
                upsertCmd.Parameters.AddWithValue("@id", docId);
                upsertCmd.Parameters.AddWithValue("@c_id", batch.ConnectorId);
                upsertCmd.Parameters.AddWithValue("@s_key", batch.SourceKey);
                upsertCmd.Parameters.AddWithValue("@locator", (object?)batch.Locator ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@s_rev", (object?)batch.SourceRevision ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@hash", batch.ContentHash);
                upsertCmd.Parameters.AddWithValue("@ver", nextDocVersion);
                upsertCmd.Parameters.AddWithValue("@parse_status", (object?)batch.ParseStatus ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@diag_msg", (object?)batch.DiagnosticMessage ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@title", (object?)(batch.Title ?? docMeta?.Title) ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@doc_date_utc", docMeta?.DocDateUtc.HasValue == true ? docMeta.DocDateUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@doc_date_epoch_ms", docMeta?.DocDateEpochMs.HasValue == true ? docMeta.DocDateEpochMs.Value : DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@doc_date_source", (object?)docMeta?.DocDateSource ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@category", (object?)docMeta?.Category ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@source_id", (object?)docMeta?.SourceId ?? DBNull.Value);
                upsertCmd.Parameters.AddWithValue("@metadata_version", docMeta?.MetadataVersion ?? 0);
                upsertCmd.Parameters.AddWithValue("@now", now);
                await upsertCmd.ExecuteNonQueryAsync(ct);
            }

            // 4. 清除文档历史分块、FTS 与向量（contentless FTS5 依赖 chunks.rowid，必须在 DELETE FROM chunks 之前删除）
            {
                using var cleanLexical = conn.CreateCommand();
                cleanLexical.Transaction = tx;
                cleanLexical.CommandText = "DELETE FROM fts_chunks_lexical WHERE rowid IN (SELECT rowid FROM chunks WHERE document_id = @id);";
                cleanLexical.Parameters.AddWithValue("@id", docId);
                await cleanLexical.ExecuteNonQueryAsync(ct);
            }
            if (await HasLegacyFtsTableAsync(conn, tx, ct))
            {
                using var cleanLegacyFts = conn.CreateCommand();
                cleanLegacyFts.Transaction = tx;
                cleanLegacyFts.CommandText = "DELETE FROM fts_chunks WHERE document_id = @doc_id;";
                cleanLegacyFts.Parameters.AddWithValue("@doc_id", docId);
                await cleanLegacyFts.ExecuteNonQueryAsync(ct);
            }
            using (var cleanCmd = conn.CreateCommand())
            {
                cleanCmd.Transaction = tx;
                cleanCmd.CommandText = @"
                    DELETE FROM chunk_vectors WHERE document_id = @doc_id;
                    DELETE FROM chunks WHERE document_id = @doc_id;
                ";
                cleanCmd.Parameters.AddWithValue("@doc_id", docId);
                await cleanCmd.ExecuteNonQueryAsync(ct);
            }
            await InvalidateShadowRowsAsync(conn, tx, chunkId: null, documentId: docId, connectorId: null, ct);

            // 5. 插入新 Chunks、FTS 与可选向量
            for (int i = 0; i < batch.Chunks.Count; i++)
            {
                var chunk = batch.Chunks[i];
                var (storedText, storedBlob) = ChunkTextCodec.Encode(chunk.Text);
                long chunkRowId;
                using (var insertChunkCmd = conn.CreateCommand())
                {
                    insertChunkCmd.Transaction = tx;
                    insertChunkCmd.CommandText = @"
                        INSERT INTO chunks (
                            id, document_id, document_version, ordinal,
                            text, text_blob, token_count, embedding_text,
                            start_line, end_line, heading_path
                        ) VALUES (
                            @id, @doc_id, @ver, @ordinal,
                            @text, @text_blob, @tokens, @emb_text,
                            @start_line, @end_line, @heading_path
                        )
                        RETURNING rowid;
                    ";
                    insertChunkCmd.Parameters.AddWithValue("@id", chunk.ChunkId);
                    insertChunkCmd.Parameters.AddWithValue("@doc_id", docId);
                    insertChunkCmd.Parameters.AddWithValue("@ver", nextDocVersion);
                    insertChunkCmd.Parameters.AddWithValue("@ordinal", chunk.Ordinal);
                    insertChunkCmd.Parameters.AddWithValue("@text", storedText);
                    insertChunkCmd.Parameters.AddWithValue("@text_blob", (object?)storedBlob ?? DBNull.Value);
                    insertChunkCmd.Parameters.AddWithValue("@tokens", chunk.TokenCount);
                    insertChunkCmd.Parameters.AddWithValue("@emb_text", NormalizeStoredEmbeddingText(chunk.Text, chunk.EmbeddingText));
                    insertChunkCmd.Parameters.AddWithValue("@start_line", chunk.StartLine);
                    insertChunkCmd.Parameters.AddWithValue("@end_line", chunk.EndLine);
                    insertChunkCmd.Parameters.AddWithValue("@heading_path", (object?)chunk.HeadingPath ?? DBNull.Value);
                    chunkRowId = Convert.ToInt64(await insertChunkCmd.ExecuteScalarAsync(ct));
                }

                {
                    var title = ExtractTitle(batch.SourceKey, chunk.Text);
                    var heading = !string.IsNullOrWhiteSpace(chunk.HeadingPath)
                        ? chunk.HeadingPath
                        : ExtractHeading(chunk.Text);
                    using var lexical = conn.CreateCommand();
                    lexical.Transaction = tx;
                    lexical.CommandText = "INSERT INTO fts_chunks_lexical(rowid, title, heading, text) VALUES(@rowid, @title, @heading, @text);";
                    lexical.Parameters.AddWithValue("@rowid", chunkRowId);
                    var ftsRules = TryGetCurationRules(ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Fts, docId);
                    lexical.Parameters.AddWithValue("@title", TokenizeLexical(title, ftsRules));
                    lexical.Parameters.AddWithValue("@heading", TokenizeLexical(heading, ftsRules));
                    lexical.Parameters.AddWithValue("@text", TokenizeLexical(chunk.Text, ftsRules));
                    await lexical.ExecuteNonQueryAsync(ct);
                }

                if (batch.Vectors != null && i < batch.Vectors.Count && batch.Vectors[i] != null)
                {
                    var vec = batch.Vectors[i];
                    var blob = FloatsToBytes(vec);
                    using var insertVecCmd = conn.CreateCommand();
                    insertVecCmd.Transaction = tx;
                    insertVecCmd.CommandText = @"
                        INSERT INTO chunk_vectors (chunk_id, document_id, vector_blob, dimension, producer_cohort)
                        VALUES (@chunk_id, @doc_id, @blob, @dim, @cohort);
                    ";
                    insertVecCmd.Parameters.AddWithValue("@chunk_id", chunk.ChunkId);
                    insertVecCmd.Parameters.AddWithValue("@doc_id", docId);
                    insertVecCmd.Parameters.AddWithValue("@blob", blob);
                    insertVecCmd.Parameters.AddWithValue("@dim", vec.Length);
                    insertVecCmd.Parameters.AddWithValue("@cohort", (object?)batch.ProducerCohort ?? DBNull.Value);
                    await insertVecCmd.ExecuteNonQueryAsync(ct);
                }
            }

            // 6. 递增 ReadRevision 并更新 Manifest
            var nextReadRevision = currentManifest.ReadRevision + 1;
            using (var manifestCmd = conn.CreateCommand())
            {
                manifestCmd.Transaction = tx;
                manifestCmd.CommandText = @"
                    UPDATE kb_manifest
                    SET read_revision = @read_rev,
                        updated_at = @now
                    WHERE kb_id = @id;
                ";
                manifestCmd.Parameters.AddWithValue("@read_rev", nextReadRevision);
                manifestCmd.Parameters.AddWithValue("@now", now);
                manifestCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
                await manifestCmd.ExecuteNonQueryAsync(ct);
            }

            // 同步维护词法索引代次：本次写入已双写 fts_chunks_lexical，故词法索引与内容一致。
            using (var lexGen = conn.CreateCommand())
            {
                lexGen.Transaction = tx;
                lexGen.CommandText = @"UPDATE kb_manifest
                    SET lexical_generation = content_generation,
                        lexical_indexed_rowid = COALESCE((SELECT MAX(rowid) FROM chunks), 0),
                        tokenizer_version = @ver
                    WHERE kb_id = @id";
                lexGen.Parameters.AddWithValue("@ver", LexicalTokenizerVersion);
                lexGen.Parameters.AddWithValue("@id", KnowledgeBaseId);
                await lexGen.ExecuteNonQueryAsync(ct);
            }

            if (batch.Graph is { } graph)
            {
                if (await HasFileGraphOwnerAsync(conn, tx, batch.SourceKey, batch.ConnectorId, ct))
                    await UpsertGraphNodeRowsAsync(conn, tx, graph.Node, preserveExisting: true, ct);
                else
                    await UpsertFileGraphRowsAsync(conn, tx, batch.SourceKey, graph, ct);

                await RefreshFileGraphChunksAsync(conn, tx, batch.SourceKey, ct);
            }

            if (batch.ValidateBeforeCommit != null && !await batch.ValidateBeforeCommit(ct))
                return new CommitResult(false, nextDocVersion - 1, currentManifest.ReadRevision, "源文件或连接器已变更，请重新预览。");
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            InMemoryTensorProjectionPool.GetOrCreate(KnowledgeBaseId).Invalidate();
            return new CommitResult(true, nextDocVersion, nextReadRevision);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> HasAuthorizedDocumentsAsync(Func<string, string, string?, bool> authorizeDocument, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorizeDocument);
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT connector_id,source_key,locator FROM documents";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (authorizeDocument(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2))) return true;
        }
        return false;
    }

        private async Task EnsureTensorProjectionPoolLoadedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long vectorGeneration,
        CancellationToken ct)
    {
        var pool = InMemoryTensorProjectionPool.GetOrCreate(KnowledgeBaseId);
        if (pool.CurrentGeneration == vectorGeneration && pool.IsLoaded)
        {
            return;
        }

        var items = new List<(string ChunkId, string DocumentId, string SourceKey, string Text, float[] Vector, long DocVersion, string ConnectorId, string? Locator, int StartLine, int EndLine, string? HeadingPath, long? DocDateEpochMs, DateTime? DocDateUtc, string? DocDateSource, string? Category, string? SourceId)>();
        int dimension = 0;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT v.chunk_id, v.document_id, d.source_key, c.text,
                   v.vector_blob, c.document_version, d.connector_id, d.locator, v.dimension,
                   c.start_line, c.end_line, c.heading_path, c.text_blob,
                   d.doc_date_epoch_ms, d.doc_date_utc, d.doc_date_source, d.category, d.source_id
            FROM chunk_vectors v
            JOIN chunks c ON c.id = v.chunk_id
            JOIN documents d ON d.id = c.document_id
            WHERE c.enabled = 1";

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var chunkId = reader.GetString(0);
            var docId = reader.GetString(1);
            var sourceKey = reader.GetString(2);
            var text = ChunkTextCodec.Decode(
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                reader.IsDBNull(12) ? null : (byte[])reader.GetValue(12));
            var blob = (byte[])reader.GetValue(4);
            var docVer = reader.GetInt64(5);
            var connId = reader.GetString(6);
            var locator = reader.IsDBNull(7) ? null : reader.GetString(7);
            var dim = reader.GetInt32(8);
            if (dimension == 0) dimension = dim;
            var startLine = reader.IsDBNull(9) ? 0 : reader.GetInt32(9);
            var endLine = reader.IsDBNull(10) ? 0 : reader.GetInt32(10);
            var headingPath = reader.IsDBNull(11) ? null : reader.GetString(11);
            long? docDateEpochMs = reader.IsDBNull(13) ? null : reader.GetInt64(13);
            DateTime? docDateUtc = ParseStoredUtcDate(reader, 14);
            var docDateSource = reader.IsDBNull(15) ? null : reader.GetString(15);
            var category = reader.IsDBNull(16) ? null : reader.GetString(16);
            var sourceId = reader.IsDBNull(17) ? null : reader.GetString(17);

            var vectorArray = BytesToFloats(blob);
            items.Add((chunkId, docId, sourceKey, text, vectorArray, docVer, connId, locator, startLine, endLine, headingPath, docDateEpochMs, docDateUtc, docDateSource, category, sourceId));
        }

        pool.SwapSnapshot(vectorGeneration, dimension, items);
    }

    private static DateTime? ParseStoredUtcDate(SqliteDataReader reader, int ordinal)
    {
        if (ordinal >= reader.FieldCount || reader.IsDBNull(ordinal)) return null;
        var raw = reader.GetString(ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime
            : null;
    }

    private static DocumentMetadataFilter ResolveEffectiveMetadataFilter(RecallRequest request)
    {
        if (request.MetadataFilter != null && !request.MetadataFilter.IsEmpty)
            return request.MetadataFilter;

        if (request.MetadataFilters == null || request.MetadataFilters.Count == 0)
            return DocumentMetadataFilter.Empty;

        string? GetValue(params string[] keys)
        {
            foreach (var k in keys)
            {
                if (request.MetadataFilters.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v))
                    return v;
                foreach (var kv in request.MetadataFilters)
                {
                    if (string.Equals(kv.Key, k, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                        return kv.Value;
                }
            }
            return null;
        }

        var dateFrom = GetValue("dateFrom", "date_from");
        var dateTo = GetValue("dateTo", "date_to");
        var category = GetValue("category");
        var sourceId = GetValue("sourceId", "source_id");
        if (dateFrom == null && dateTo == null && category == null && sourceId == null)
            return DocumentMetadataFilter.Empty;

        return DateRangeFilterNormalizer.Normalize(dateFrom, dateTo, category, sourceId);
    }

    private static (string Clause, List<SqliteParameter> Parameters) BuildMetadataFilter(DocumentMetadataFilter? filter)
    {
        if (filter == null || filter.IsEmpty)
            return (string.Empty, new List<SqliteParameter>());

        var clauses = new List<string>();
        var parameters = new List<SqliteParameter>();

        if (filter.DateFromEpochMs is long fromMs)
        {
            clauses.Add("d.doc_date_epoch_ms IS NOT NULL AND d.doc_date_epoch_ms >= @meta_date_from");
            parameters.Add(new SqliteParameter("@meta_date_from", fromMs));
        }

        if (filter.DateToEpochMs is long toMs)
        {
            clauses.Add("d.doc_date_epoch_ms IS NOT NULL AND d.doc_date_epoch_ms <= @meta_date_to");
            parameters.Add(new SqliteParameter("@meta_date_to", toMs));
        }

        if (!string.IsNullOrWhiteSpace(filter.Category))
        {
            clauses.Add("d.category = @meta_category COLLATE NOCASE");
            parameters.Add(new SqliteParameter("@meta_category", filter.Category.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(filter.SourceId))
        {
            clauses.Add("d.source_id = @meta_source_id COLLATE NOCASE");
            parameters.Add(new SqliteParameter("@meta_source_id", filter.SourceId.Trim()));
        }

        if (clauses.Count == 0)
            return (string.Empty, parameters);

        return (" AND " + string.Join(" AND ", clauses) + " ", parameters);
    }

    private static (string Clause, List<SqliteParameter> Parameters) BuildFolderFilter(IReadOnlyList<string>? folders,
        string parameterPrefix = "fld", bool allowConnectorMatch = true)
    {
        if (folders == null || folders.Count == 0)
            return (string.Empty, new List<SqliteParameter>());

        var validFolders = folders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validFolders.Count == 0)
            return (" AND 1=0 ", new List<SqliteParameter>());

        var clauses = new List<string>();
        var parameters = new List<SqliteParameter>();

        for (int i = 0; i < validFolders.Count; i++)
        {
            var folder = validFolders[i];
            var normSlash = folder.Replace('\\', '/').TrimEnd('/');
            var normBackslash = folder.Replace('/', '\\').TrimEnd('\\');

            var pName = $"@{parameterPrefix}_{i}";
            var pPreSlash = $"@{parameterPrefix}_ps_{i}";
            var pBackslash = $"@{parameterPrefix}_bs_{i}";
            var pPreBackslash = $"@{parameterPrefix}_pbs_{i}";
            var connectorMatch = allowConnectorMatch ? $"OR d.connector_id = {pName}" : "";

            clauses.Add($@"(
                d.source_key = {pName} OR d.source_key LIKE {pPreSlash} ESCAPE '\'
                OR d.locator = {pName} OR d.locator LIKE {pPreSlash} ESCAPE '\'
                OR d.locator = {pBackslash} OR d.locator LIKE {pPreBackslash} ESCAPE '\'
                {connectorMatch}
            )");

            parameters.Add(new SqliteParameter(pName, normSlash));
            parameters.Add(new SqliteParameter(pPreSlash, EscapeLikePattern(normSlash + "/") + "%"));
            parameters.Add(new SqliteParameter(pBackslash, normBackslash));
            parameters.Add(new SqliteParameter(pPreBackslash, EscapeLikePattern(normBackslash + "\\") + "%"));
        }

        return (" AND (" + string.Join(" OR ", clauses) + ") ", parameters);
    }

    /// <summary>
    /// 词法索引未就绪时的降级召回：对查询词项做 LIKE 扫描（毫秒级），保证补齐期间仍可用、可解释、可取消。
    /// </summary>
    private async Task<List<RecallItem>> ExecuteLikeFallbackAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        RecallRequest request,
        string scopeClause,
        string folderClause,
        IReadOnlyList<SqliteParameter> folderParams,
        HashSet<string> seenChunkIds,
        CancellationToken ct)
    {
        var results = new List<RecallItem>();
        if (string.IsNullOrWhiteSpace(request.Query)) return results;

        var tokens = LexicalSegmenter.CutForSearch(request.Query)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 2 && t.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
        if (tokens.Count == 0)
        {
            var raw = request.Query.Trim();
            if (raw.Length == 0) return results;
            tokens.Add(raw);
        }

        var likeClause = string.Join(" OR ", tokens.Select((_, i) => $"c.text LIKE @kw{i}"));
        var hitsExpr = string.Join(" + ", tokens.Select((_, i) => $"(c.text LIKE @kw{i})"));

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            SELECT c.id, c.document_id, d.source_key, c.text, c.document_version, d.connector_id, d.locator,
                   c.start_line, c.end_line, c.heading_path, ({hitsExpr}) AS hits,
                   d.doc_date_utc, d.doc_date_source, d.category, d.source_id
            FROM chunks c JOIN documents d ON d.id = c.document_id
            WHERE c.enabled = 1 AND (@connector IS NULL OR d.connector_id=@connector) {scopeClause} {folderClause}
              AND ({likeClause})
            ORDER BY hits DESC, c.rowid ASC
            LIMIT @lim";
        cmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(request.TopK * 3, 10, 200));
        for (int i = 0; i < tokens.Count; i++)
        {
            cmd.Parameters.AddWithValue($"@kw{i}", $"%{tokens[i]}%");
        }
        foreach (var p in folderParams)
        {
            cmd.Parameters.AddWithValue(p.ParameterName, p.Value);
        }

        try
        {
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var chunkId = reader.GetString(0);
                if (!seenChunkIds.Add(chunkId)) continue;
                var hits = reader.IsDBNull(10) ? 1 : reader.GetInt32(10);
                results.Add(new RecallItem(
                    ChunkId: chunkId,
                    DocumentId: reader.GetString(1),
                    SourceKey: reader.GetString(2),
                    Text: reader.GetString(3),
                    Score: 0.30 + 0.10 * Math.Min(hits, 4),   // 归一化到 [0.4, 0.7]，避免压过真正的 BM25 召回
                    ScoreKind: ScoreKind.BM25,
                    DocumentVersion: reader.GetInt64(4),
                    ConnectorId: reader.GetString(5),
                    Locator: reader.IsDBNull(6) ? null : reader.GetString(6),
                    StartLine: reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                    EndLine: reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
                    HeadingPath: reader.IsDBNull(9) ? null : reader.GetString(9),
                    Channels: RecallChannel.Lexical,
                    DocDateUtc: ParseStoredUtcDate(reader, 11),
                    DocDateSource: reader.IsDBNull(12) ? null : reader.GetString(12),
                    Category: reader.IsDBNull(13) ? null : reader.GetString(13),
                    SourceId: reader.IsDBNull(14) ? null : reader.GetString(14)));
            }
        }
        catch (SqliteException ex)
        {
            _logger?.LogDebug(ex, "[SqliteKnowledgeBaseStore] 词法降级扫描失败: {Query}", request.Query);
        }
        return results;
    }

    private async Task<List<RecallItem>> ExecuteLexicalQueryInternalAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string ftsQuery,
        RecallRequest request,
        string scopeClause,
        string folderClause,
        IReadOnlyList<SqliteParameter> folderParams,
        HashSet<string> seenChunkIds,
        CancellationToken ct,
        LexicalQueryPlan? plan = null,
        bool isFloorTier = false,
        bool usePreFilteredDocScope = false)
    {
        using var span = TimingScope.Begin("kb.fts.match", SpanCategory.Io, "FTS5 匹配");
        span.AddAttribute("kb", KnowledgeBaseId);
        span.AddAttribute("table", table);
        var resultList = new List<RecallItem>();
        try
        {
            var scoreExpr = table == "fts_chunks_lexical"
                ? "bm25(fts_chunks_lexical, 5.0, 2.5, 1.0)"
                : $"bm25({table})";
            var topK = Math.Clamp(request.TopK, 1, 100);

            // ── 候选优先（two-phase）────────────────────────────────────────
            // 旧 SQL 是「FTS 全命中 → JOIN chunks(214MB) → 临时 B 树排序 → LIMIT 10」，
            // JOIN 与 bm25 都发生在 LIMIT 之前，候选集多大就要读多少正文页。
            // 现在先在 FTS 内部只取「前 N 个候选的 chunk_id + 分数」，再回填正文：
            // 冷缓存下被读的页数从 O(命中数) 降到 O(候选数)，这是 18s → 亚秒的关键一步。
            // 目录/授权过滤放在外层，若过滤后不足 topK，则指数放大候选窗口重试（保证结果正确性）。
            //
            // 候选窗口受查询计划的**绝对预算**约束（P0-1）：比例预算会随语料线性放大，
            // 绝对上限（5000）把最坏情况钉死。窗口上限同时受 2000 的 IO 约束。
            var budget = plan is { CandidateBudget: > 0 } ? plan.CandidateBudget : 2000;
            // 下限 80 是两阶段召回的最小窗口：若把窗口压到 topK 附近，
            // 一旦外层 connector / 目录授权过滤掉几个候选，就再也补不回来（窗口重试的上限也被压死）。
            var maxCandidates = Math.Max(Math.Max(topK, 80), Math.Min(2000, budget));
            var candidateWindow = Math.Min(maxCandidates, Math.Clamp(topK * 8, 80, 2000));

            // 退化查询（估算命中 > 预算）：bm25 排序必须对全部命中行打分，LIMIT 完全无效。
            // 有界预取 SQL（rowid IN 子查询）实测反而慢 110 倍（FTS5 虚表不支持下推），
            // 所以这里换成「流式取 chunk_id → 批量回表 → 覆盖率重排」，见 CollectByBoundedPrefetchAsync。
            var documentScoped = request.DocumentIds != null || usePreFilteredDocScope;
            var boundedPrefetch = !documentScoped && plan is { BudgetExceeded: true } && table == "fts_chunks_lexical";
            span.AddAttribute("bounded", boundedPrefetch ? "prefetch" : "bm25");

            var collected = new List<RecallItem>(topK);
            var attempts = 0;
            var rawRows = 0;

            for (int attempt = 0; ; attempt++)
            {
                attempts = attempt + 1;
                collected.Clear();
                var localSeen = new HashSet<string>(StringComparer.Ordinal);

                if (boundedPrefetch)
                {
                    collected.AddRange(await CollectByBoundedPrefetchAsync(
                        conn, tx, table, ftsQuery, request, scopeClause, folderClause,
                        folderParams, seenChunkIds, localSeen, candidateWindow, ct));
                }
                else
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    var joinCond = table == "fts_chunks_lexical"
                        ? $"c.rowid = {table}.rowid"
                        : $"c.id = {table}.chunk_id";
                    cmd.CommandText = documentScoped
                        ? $@"SELECT c.id, c.document_id, d.source_key, c.text,
                                    c.document_version, d.connector_id, d.locator,
                                    c.start_line, c.end_line, c.heading_path, {scoreExpr} AS score, c.text_blob,
                                    d.doc_date_utc, d.doc_date_source, d.category, d.source_id
                             FROM {table}
                             JOIN chunks c ON {joinCond}
                             JOIN documents d ON d.id = c.document_id
                             WHERE {table} MATCH @match AND c.enabled = 1 {scopeClause} {folderClause}
                             ORDER BY score, c.id LIMIT @topK"
                        : BuildLexicalRecallSql(scoreExpr, table, scopeClause, folderClause);
                    cmd.Parameters.AddWithValue("@match", ftsQuery);
                    cmd.Parameters.AddWithValue("@topK", topK);
                    if (!documentScoped)
                    {
                        cmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@candidates", candidateWindow);
                    }
                    foreach (var p in folderParams)
                    {
                        cmd.Parameters.AddWithValue(p.ParameterName, p.Value);
                    }

                    using var reader = await cmd.ExecuteReaderAsync(ct);
                    span.SetDetail(ftsQuery);
                    while (await reader.ReadAsync(ct))
                    {
                        rawRows++;
                        var chunkId = reader.GetString(0);
                        // 跨查询去重（seenChunkIds）在窗口重试全部成功后才提交，避免半成品污染后续查询
                        if (seenChunkIds.Contains(chunkId) || !localSeen.Add(chunkId)) continue;

                        var bm25Raw = reader.GetDouble(10);
                        var score = request.UseLexicalTokenizer ? Math.Abs(bm25Raw) : 1.0 / (1.0 + Math.Max(0, bm25Raw));

                        collected.Add(ReadRecallItem(reader, score, ScoreKind.BM25, metaStartOrdinal: 12));
                    }
                }

                if (documentScoped || collected.Count >= topK || candidateWindow >= maxCandidates || attempt >= 2) break;
                candidateWindow = Math.Min(maxCandidates, candidateWindow * 4);
            }

            // ── 覆盖率重排（P0-3）──────────────────────────────────────────
            // 为什么需要：bm25 对"查询词命中数"完全不敏感。命中 9/10 个词的长文档
            // 可能因为长度归一化而排在一个只命中 2/10 个词的短文档之后。
            // 只在词数足够（锚点 >= 3）时启用——短查询的覆盖率没有区分度，只会打乱 bm25 顺序。
            ApplyCoverageRerank(collected, plan);

            // 地板层结果必须能被上层识别：它与精确命中在界面上长得一模一样，
            // 不标记就等于把"宽松兜底"伪装成"精确匹配"（上一轮遗留的 P1）。
            if (isFloorTier && collected.Count > 0)
            {
                for (int i = 0; i < collected.Count; i++)
                {
                    collected[i] = collected[i] with { IsFloor = true };
                }
            }

            foreach (var item in collected) seenChunkIds.Add(item.ChunkId);
            resultList.AddRange(collected);
            span.AddAttribute("candidates", candidateWindow.ToString());
            span.AddAttribute("attempts", attempts.ToString());
            span.AddAttribute("raw", rawRows.ToString());
            if (isFloorTier) span.AddAttribute("floor", "1");
        }
        catch (SqliteException ex) when (request.DocumentIds == null)
        {
            _logger?.LogDebug(ex, "[SqliteKnowledgeBaseStore] FTS 查询回退: {Query}", ftsQuery);
        }
        span.SetOutput(resultList.Count);
        return resultList;
    }

    /// <summary>
    /// 构造词法召回的两阶段 SQL（FTS 先取候选 → 再回表取正文）。
    /// <para>
    /// <b>列序契约</b>：0~9 是公共列，第 10 列才是 score。两条召回路径（bm25 / 有界预取）必须
    /// 保持一致，否则 <c>ConnectorId</c>、<c>StartLine</c> 会静默错位——授权过滤读到
    /// <c>document_version</c>，行号读到 <c>locator</c>。
    /// </para>
    /// <para>
    /// <b>⚠️ f 与 chunks 之间必须是 CROSS JOIN（顺序约束），不能写普通 JOIN。</b>
    /// SQLite 3.53 的规划器会把 chunks 选成外层驱动表（<c>SEARCH c USING INDEX
    /// idx_chunks_enabled</c>），于是每条语句都要把整个 chunks 表扫一遍再逐行回探 FTS 协程：
    /// 5.7 万块语料实测 0 命中的查询也要 <b>105ms</b>，且与 LIMIT 无关（LIMIT 80/320/1280 都一样）。
    /// 同一条 SQL 在 SQLite 3.40 上只要 0.03ms，因为它选了 <c>MATERIALIZE f → SCAN f → SEARCH c</c>。
    /// 这是规划器版本差异造成的**静默性能反转**：两阶段召回的收益被外层全表扫描吃掉，
    /// 而且不看执行计划根本发现不了（结果完全正确，只是慢）。
    /// CROSS JOIN 把 f 钉在外层，才让「先取候选、再回表」真正生效。
    /// </para>
    /// </summary>
    internal static string BuildLexicalRecallSql(
        string scoreExpr, string table, string scopeClause, string folderClause)
    {
        var isLexical = table == "fts_chunks_lexical";
        var keyCol = isLexical ? "rowid AS fts_rowid" : "chunk_id";
        var joinCond = isLexical ? "c.rowid = f.fts_rowid" : "c.id = f.chunk_id";
        return $@"
                        SELECT c.id, c.document_id, d.source_key, c.text,
                               c.document_version, d.connector_id, d.locator,
                               c.start_line, c.end_line, c.heading_path,
                               f.score, c.text_blob,
                               d.doc_date_utc, d.doc_date_source, d.category, d.source_id
                        FROM (
                            SELECT {keyCol}, {scoreExpr} AS score
                            FROM {table}
                            WHERE {table} MATCH @match
                            ORDER BY score ASC
                            LIMIT @candidates
                        ) f
                        CROSS JOIN chunks c ON {joinCond}
                        JOIN documents d ON d.id = c.document_id
                        WHERE c.enabled = 1 AND (@connector IS NULL OR d.connector_id=@connector) {scopeClause} {folderClause}
                        ORDER BY f.score ASC
                        LIMIT @topK;
                    ";
    }

    /// <summary>
    /// 退化查询的有界预取：FTS5 的 <c>bm25()</c> 必须对**全部命中行**打分再排序，
    /// <c>LIMIT</c> 只减少回表、不减少打分（200k 语料实测 LIMIT 10 = 369ms，LIMIT 100000 = 413ms）。
    /// 而「<c>rowid IN (SELECT ... LIMIT n)</c>」这种写法无法下推到 FTS5 虚表，
    /// 实测反而从 9.53ms 恶化到 1054.91ms（110 倍）。
    /// <para>
    /// 因此退化查询唯一可行的降本方式是**放弃 bm25 排序**：
    /// 流式取前 N 个 chunk_id（不排序，2000 个 1.02ms）→ <c>json_each</c> 批量回表 → 覆盖率重排。
    /// 代价是顺序不再由 bm25 决定；但对"锚点全是虚词/命中超预算"的退化查询，
    /// bm25 顺序本来就没有区分度，覆盖率反而是更好的排序依据。
    /// </para>
    /// </summary>
    private async Task<List<RecallItem>> CollectByBoundedPrefetchAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string ftsQuery,
        RecallRequest request,
        string scopeClause,
        string folderClause,
        IReadOnlyList<SqliteParameter> folderParams,
        HashSet<string> seenChunkIds,
        HashSet<string> localSeen,
        int window,
        CancellationToken ct)
    {
        var items = new List<RecallItem>(Math.Min(window, 256));
        var isLexical = table == "fts_chunks_lexical";
        var rowIds = isLexical ? new List<long>(Math.Min(window, 256)) : null;
        var ids = isLexical ? null : new List<string>(Math.Min(window, 256));

        using (var probe = conn.CreateCommand())
        {
            probe.Transaction = tx;
            probe.CommandText = isLexical
                ? $"SELECT rowid FROM {table} WHERE {table} MATCH @match LIMIT @lim"
                : $"SELECT chunk_id FROM {table} WHERE {table} MATCH @match LIMIT @lim";
            probe.Parameters.AddWithValue("@match", ftsQuery);
            probe.Parameters.AddWithValue("@lim", window);
            using var reader = await probe.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0)) continue;
                if (isLexical)
                {
                    rowIds!.Add(reader.GetInt64(0));
                }
                else
                {
                    var id = reader.GetString(0);
                    if (seenChunkIds.Contains(id) || !localSeen.Add(id)) continue;
                    ids!.Add(id);
                }
            }
        }

        var count = isLexical ? rowIds!.Count : ids!.Count;
        if (count == 0) return items;

        // ⚠️ 必须用参数化 IN，不能用 `id IN (SELECT value FROM json_each(@ids))`：
        // 后者 SQLite 无法把它下推成 chunks.id 的主键查找，退化为全表扫描 57k 行，
        // 实测 80 个候选回表要 134ms（比 bm25 全量打分还慢）。
        var idNames = new string[count];
        for (int i = 0; i < count; i++) idNames[i] = $"@id{i}";

        var keyExpr = isLexical ? "c.rowid" : "c.id";
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            SELECT c.id, c.document_id, d.source_key, c.text,
                   c.document_version, d.connector_id, d.locator,
                   c.start_line, c.end_line, c.heading_path, c.text_blob,
                   d.doc_date_utc, d.doc_date_source, d.category, d.source_id
            FROM chunks c
            JOIN documents d ON d.id = c.document_id
            WHERE c.enabled = 1
              AND {keyExpr} IN ({string.Join(",", idNames)})
              AND (@connector IS NULL OR d.connector_id=@connector) {scopeClause} {folderClause}";
        for (int i = 0; i < count; i++)
        {
            cmd.Parameters.AddWithValue(idNames[i], isLexical ? (object)rowIds![i] : ids![i]);
        }
        cmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
        foreach (var p in folderParams)
        {
            cmd.Parameters.AddWithValue(p.ParameterName, p.Value);
        }

        using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            if (isLexical)
            {
                var chunkId = rows.GetString(0);
                if (seenChunkIds.Contains(chunkId) || !localSeen.Add(chunkId)) continue;
            }
            // 预取路径没有 bm25 分数：Score 先置 0，随后由覆盖率重排覆盖为 coverage。
            items.Add(ReadRecallItem(rows, 0.0, ScoreKind.BM25, metaStartOrdinal: 11));
        }
        return items;
    }

    /// <summary>
    /// 从「chunk JOIN documents」结果行构造 RecallItem（两条召回路径共用）。
    /// <para>
    /// <b>列序契约</b>：0=chunk_id, 1=document_id, 2=source_key, 3=text, 4=document_version,
    /// 5=connector_id, 6=locator, 7=start_line, 8=end_line, 9=heading_path。
    /// bm25 路径把 score 放在第 10 列；有界预取路径没有 score，由覆盖率补齐。
    /// 任何一条 SQL 改列序都必须同步这里，否则 ConnectorId / StartLine 会静默错位。
    /// </para>
    /// </summary>
    private static string DecodeChunkTextIfCompressed(SqliteDataReader reader, int textOrdinal)
    {
        var text = reader.IsDBNull(textOrdinal) ? string.Empty : reader.GetString(textOrdinal);
        if (!string.IsNullOrEmpty(text)) return text;
        for (int i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), "text_blob", StringComparison.OrdinalIgnoreCase))
            {
                var blob = reader.IsDBNull(i) ? null : (byte[])reader.GetValue(i);
                return ChunkTextCodec.Decode(text, blob);
            }
        }
        return text;
    }

    private static RecallItem ReadRecallItem(SqliteDataReader reader, double score, ScoreKind kind, int metaStartOrdinal = -1)
    {
        DateTime? docDateUtc = null;
        string? docDateSource = null;
        string? category = null;
        string? sourceId = null;
        if (metaStartOrdinal >= 0 && reader.FieldCount >= metaStartOrdinal + 4)
        {
            docDateUtc = ParseStoredUtcDate(reader, metaStartOrdinal);
            docDateSource = reader.IsDBNull(metaStartOrdinal + 1) ? null : reader.GetString(metaStartOrdinal + 1);
            category = reader.IsDBNull(metaStartOrdinal + 2) ? null : reader.GetString(metaStartOrdinal + 2);
            sourceId = reader.IsDBNull(metaStartOrdinal + 3) ? null : reader.GetString(metaStartOrdinal + 3);
        }

        return new(
            ChunkId: reader.GetString(0),
            DocumentId: reader.GetString(1),
            SourceKey: reader.GetString(2),
            Text: DecodeChunkTextIfCompressed(reader, 3),
            Score: score,
            ScoreKind: kind,
            DocumentVersion: reader.GetInt64(4),
            ConnectorId: reader.GetString(5),
            Locator: reader.IsDBNull(6) ? null : reader.GetString(6),
            StartLine: reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
            EndLine: reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
            HeadingPath: reader.IsDBNull(9) ? null : reader.GetString(9),
            DocDateUtc: docDateUtc,
            DocDateSource: docDateSource,
            Category: category,
            SourceId: sourceId);
    }

    /// <summary>
    /// 覆盖率重排：<c>(coverage desc, score desc)</c>。
    /// coverage = 命中锚点数 / 锚点总数。锚点数 &lt; 3 时不计算（没有区分度）。
    /// </summary>
    private void ApplyCoverageRerank(List<RecallItem> items, LexicalQueryPlan? plan)
    {
        if (items.Count == 0 || plan == null) return;
        var basis = plan.CoverageBasis;
        if (basis.Count < 3) return;

        var distinct = basis.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < items.Count; i++)
        {
            var text = items[i].Text;
            int hits = 0;
            foreach (var term in distinct)
            {
                if (text.Contains(term, StringComparison.OrdinalIgnoreCase)) hits++;
            }
            var coverage = (double)hits / distinct.Count;
            // 预取路径的 Score 是占位 0，用覆盖率补齐，保证融合/排序有可用的信号。
            var score = items[i].Score > 0 ? items[i].Score : coverage;
            items[i] = items[i] with { Coverage = coverage, Score = score };
        }

        items.Sort((a, b) =>
        {
            var byCoverage = (b.Coverage ?? 0).CompareTo(a.Coverage ?? 0);
            return byCoverage != 0 ? byCoverage : b.Score.CompareTo(a.Score);
        });
    }

    public async Task<RecallSnapshot> RecallAsync(RecallRequest request, CancellationToken ct = default)
    {
        await InitializeAsync(ct);

        // ⚠️ 读路径禁止构建索引：这里只做 O(1) 状态裁决。
        // 历史实现调用 EnsureLexicalIndexAsync()，导致首次词法查询在请求线程内全量分词建索引（实测 16 秒）。
        var lexicalStatus = await GetLexicalIndexStatusAsync(ct);
        bool lexicalReady = lexicalStatus.Status is LexicalIndexStatus.Ready or LexicalIndexStatus.Empty;
        if (!lexicalReady)
        {
            // 只投递补齐意图，交给后台 Worker；请求线程绝不构建索引。
            LexicalIndexBackfillSignal.Request(KnowledgeBaseId);
        }

        var bm25Items = new List<RecallItem>();
        var vectorItems = new List<RecallItem>();

        using var conn = CreateConnection();
        using var tx = conn.BeginTransaction(deferred: true);
        long readRevision, contentGeneration, vectorGeneration;
        using (var manifestCmd = conn.CreateCommand())
        {
            manifestCmd.Transaction = tx;
            manifestCmd.CommandText = "SELECT read_revision,content_generation,vector_generation FROM kb_manifest WHERE kb_id=@id";
            manifestCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
            using var manifestReader = await manifestCmd.ExecuteReaderAsync(ct);
            if (!await manifestReader.ReadAsync(ct)) throw new InvalidOperationException("知识库索引清单不存在。");
            readRevision = manifestReader.GetInt64(0);
            contentGeneration = manifestReader.GetInt64(1);
            vectorGeneration = manifestReader.GetInt64(2);
        }

        var effectiveFolders = request.Folders;
        if ((effectiveFolders == null || effectiveFolders.Count == 0) && request.MetadataFilters != null)
        {
            if (request.MetadataFilters.TryGetValue("folders", out var flds) && !string.IsNullOrWhiteSpace(flds))
                effectiveFolders = flds.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            else if (request.MetadataFilters.TryGetValue("folder", out var fld) && !string.IsNullOrWhiteSpace(fld))
                effectiveFolders = [fld];
            else if (request.MetadataFilters.TryGetValue("path", out var pth) && !string.IsNullOrWhiteSpace(pth))
                effectiveFolders = [pth];
        }

        var (folderClause, folderParams) = BuildFolderFilter(effectiveFolders);
        var effectiveMetaFilter = ResolveEffectiveMetadataFilter(request);
        var (metaClause, metaParams) = BuildMetadataFilter(effectiveMetaFilter);

        var scopeClause = "";
        var vectorScope = "";
        bool usePreFilteredDocScope = false;
        Func<string, string, string?, bool>? effectiveSimdAuth = null;
        if (request.DocumentIds is { } documentIds)
        {
            var ids = documentIds.Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length == 0) throw new ArgumentException("documentIds 不能为空。");
            var markers = ids.Select((_, i) => $"@scope_doc_{i}").ToArray();
            var idParams = string.Join(",", markers);
            scopeClause = $" AND c.document_id IN ({idParams})";
            vectorScope = $" AND v.document_id IN ({idParams})";
            if (!string.IsNullOrWhiteSpace(request.PathPrefix))
            {
                var (pathClause, pathParams) = BuildFolderFilter([request.PathPrefix], "prefix", allowConnectorMatch: false);
                folderClause += pathClause;
                folderParams.AddRange(pathParams);
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $@"SELECT d.connector_id, d.source_key, d.locator FROM documents d
                                 WHERE d.id IN ({idParams})
                                   AND (@connector IS NULL OR d.connector_id = @connector) {folderClause}";
            cmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
            foreach (var p in folderParams) cmd.Parameters.AddWithValue(p.ParameterName, p.Value);
            for (var i = 0; i < ids.Length; i++) cmd.Parameters.AddWithValue(markers[i], ids[i]);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            var authorizedCount = 0;
            while (await reader.ReadAsync(ct))
            {
                if (request.AuthorizeDocument?.Invoke(reader.GetString(0), reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2)) == false)
                    break;
                authorizedCount++;
            }
            if (authorizedCount != ids.Length) throw new UnauthorizedAccessException("指定的文档范围不可用。");

            // The document IDs were resolved against folder and connector filters in this snapshot.
            folderClause = metaClause;
            folderParams = markers.Select((marker, i) => new SqliteParameter(marker, ids[i])).ToList();
            folderParams.AddRange(metaParams);
        }
        else if (effectiveFolders != null && effectiveFolders.Count > 0)
        {
            var validFolders = effectiveFolders.Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f.Replace('\\', '/').TrimEnd('/')).ToList();
            if (validFolders.Count == 0)
            {
                effectiveSimdAuth = (_, _, _) => false;
            }
            else
            {
                effectiveSimdAuth = (connId, srcKey, loc) =>
                {
                    var sk = srcKey?.Replace('\\', '/');
                    var lp = loc?.Replace('\\', '/');
                    foreach (var fld in validFolders)
                    {
                        if (string.Equals(connId, fld, StringComparison.OrdinalIgnoreCase)) return true;
                        if (!string.IsNullOrEmpty(sk) && (string.Equals(sk, fld, StringComparison.OrdinalIgnoreCase) || sk.StartsWith(fld + "/", StringComparison.OrdinalIgnoreCase))) return true;
                        if (!string.IsNullOrEmpty(lp) && (string.Equals(lp, fld, StringComparison.OrdinalIgnoreCase) || lp.StartsWith(fld + "/", StringComparison.OrdinalIgnoreCase))) return true;
                    }
                    return false;
                };
            }
        }

        if (request.DocumentIds == null && request.AuthorizeDocument != null)
        {
            var baseAuth = request.AuthorizeDocument;
            var prevFolderAuth = effectiveSimdAuth;
            effectiveSimdAuth = prevFolderAuth == null
                ? baseAuth
                : (c, s, l) => baseAuth(c, s, l) && prevFolderAuth(c, s, l);

            using (var create = conn.CreateCommand())
            {
                create.Transaction = tx;
                create.CommandText = "CREATE TEMP TABLE authorized_kb_documents(id TEXT PRIMARY KEY) WITHOUT ROWID";
                await create.ExecuteNonQueryAsync(ct);
            }
            var authorized = new List<string>();
            using (var select = conn.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = "SELECT id,connector_id,source_key,locator FROM documents";
                using var reader = await select.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (request.AuthorizeDocument(reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)))
                        authorized.Add(reader.GetString(0));
                }
            }
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO authorized_kb_documents(id) VALUES(@id)";
                var id = insert.Parameters.Add("@id", SqliteType.Text);
                foreach (var documentId in authorized)
                {
                    ct.ThrowIfCancellationRequested();
                    id.Value = documentId;
                    await insert.ExecuteNonQueryAsync(ct);
                }
            }
            scopeClause = " AND EXISTS (SELECT 1 FROM authorized_kb_documents a WHERE a.id=d.id)";
        }

        RecallFilterStats? docFilterStats = null;
        RecallFilterStats? simdFilterStats = null;

        if (request.DocumentIds == null && !effectiveMetaFilter.IsEmpty)
        {
            var baseFolderClause = folderClause;
            var baseFolderParams = folderParams.ToList();

            // 单次条件聚合统计文档级过滤剪枝漏斗（互斥短路顺序与 SIMD 路径一致：Date -> Category -> Source）
            using (var filterSpan = TimingScope.Begin("kb.metadata.filter", SpanCategory.SubPhase, "元数据前置过滤统计"))
            {
                var hasDate = (effectiveMetaFilter.DateFromEpochMs.HasValue || effectiveMetaFilter.DateToEpochMs.HasValue) ? 1 : 0;
                var catVal = string.IsNullOrWhiteSpace(effectiveMetaFilter.Category) ? null : effectiveMetaFilter.Category.Trim();
                var srcVal = string.IsNullOrWhiteSpace(effectiveMetaFilter.SourceId) ? null : effectiveMetaFilter.SourceId.Trim();

                using var statsCmd = conn.CreateCommand();
                statsCmd.Transaction = tx;
                statsCmd.CommandText = $@"SELECT
                    COUNT(*) AS pre_cnt,
                    COALESCE(SUM(CASE WHEN (@has_date = 1) AND (d.doc_date_epoch_ms IS NULL
                        OR (@date_from IS NOT NULL AND d.doc_date_epoch_ms < @date_from)
                        OR (@date_to IS NOT NULL AND d.doc_date_epoch_ms > @date_to)) THEN 1 ELSE 0 END), 0) AS by_date,
                    COALESCE(SUM(CASE WHEN NOT ((@has_date = 1) AND (d.doc_date_epoch_ms IS NULL
                        OR (@date_from IS NOT NULL AND d.doc_date_epoch_ms < @date_from)
                        OR (@date_to IS NOT NULL AND d.doc_date_epoch_ms > @date_to)))
                        AND (@cat IS NOT NULL AND (d.category IS NULL OR LOWER(d.category) != LOWER(@cat))) THEN 1 ELSE 0 END), 0) AS by_category,
                    COALESCE(SUM(CASE WHEN NOT ((@has_date = 1) AND (d.doc_date_epoch_ms IS NULL
                        OR (@date_from IS NOT NULL AND d.doc_date_epoch_ms < @date_from)
                        OR (@date_to IS NOT NULL AND d.doc_date_epoch_ms > @date_to)))
                        AND NOT (@cat IS NOT NULL AND (d.category IS NULL OR LOWER(d.category) != LOWER(@cat)))
                        AND (@src IS NOT NULL AND (d.source_id IS NULL OR LOWER(d.source_id) != LOWER(@src))) THEN 1 ELSE 0 END), 0) AS by_source
                    FROM documents d
                    WHERE (@connector IS NULL OR d.connector_id = @connector) {scopeClause} {baseFolderClause}";
                statsCmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
                statsCmd.Parameters.AddWithValue("@has_date", hasDate);
                statsCmd.Parameters.AddWithValue("@date_from", (object?)effectiveMetaFilter.DateFromEpochMs ?? DBNull.Value);
                statsCmd.Parameters.AddWithValue("@date_to", (object?)effectiveMetaFilter.DateToEpochMs ?? DBNull.Value);
                statsCmd.Parameters.AddWithValue("@cat", (object?)catVal ?? DBNull.Value);
                statsCmd.Parameters.AddWithValue("@src", (object?)srcVal ?? DBNull.Value);
                foreach (var p in baseFolderParams)
                    statsCmd.Parameters.AddWithValue(p.ParameterName, p.Value);

                using var statsReader = await statsCmd.ExecuteReaderAsync(ct);
                if (await statsReader.ReadAsync(ct))
                {
                    var preCnt = statsReader.GetInt32(0);
                    var byDate = statsReader.GetInt32(1);
                    var byCat = statsReader.GetInt32(2);
                    var bySrc = statsReader.GetInt32(3);
                    var postCnt = Math.Max(0, preCnt - byDate - byCat - bySrc);
                    docFilterStats = new RecallFilterStats(
                        PreFilterCandidates: preCnt,
                        PostFilterCandidates: postCnt,
                        FilteredByDate: byDate,
                        FilteredByCategory: byCat,
                        FilteredBySource: bySrc,
                        Granularity: "document",
                        IsExact: true);
                    filterSpan.SetInput(preCnt);
                    filterSpan.SetOutput(postCnt);
                    filterSpan.AddAttribute("preFilterCandidates", preCnt.ToString());
                    filterSpan.AddAttribute("postFilterCandidates", postCnt.ToString());
                    filterSpan.AddAttribute("filteredByDate", byDate.ToString());
                    filterSpan.AddAttribute("filteredByCategory", byCat.ToString());
                    filterSpan.AddAttribute("filteredBySource", bySrc.ToString());
                    filterSpan.AddAttribute("filterGranularity", "document");
                }
            }

            folderClause += metaClause;
            folderParams.AddRange(metaParams);

            if (docFilterStats is { PostFilterCandidates: 0 })
            {
                return new RecallSnapshot(
                    KnowledgeBaseId, readRevision, contentGeneration, vectorGeneration,
                    Array.Empty<RecallItem>(),
                    Degraded: !lexicalReady,
                    DegradationReason: lexicalReady ? null : $"词法索引补齐中 ({lexicalStatus.ProgressPercent}%)，已降级为关键词扫描召回",
                    ExecutedChannels: RecallChannel.None,
                    FilterStats: docFilterStats);
            }

            // 选择性自适应下推：探测匹配元数据过滤的文档基数
            // - 0 篇：直接短路返回空快照（0ms FTS/SIMD 零开销）
            // - <= 256 篇（窄日期窗口/高选择性）：写入 TEMP TABLE 走文档集预过滤通道，彻底消除两阶段 LIMIT 候选饥饿
            // - > 256 篇（宽窗口）：沿用两阶段 CROSS JOIN + 外层 metadata WHERE 子句
            var matchedDocIds = new List<string>(257);
            using (var probeCmd = conn.CreateCommand())
            {
                probeCmd.Transaction = tx;
                probeCmd.CommandText = $@"SELECT d.id FROM documents d
                    WHERE (@connector IS NULL OR d.connector_id = @connector) {scopeClause} {folderClause}
                    LIMIT 257";
                probeCmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
                foreach (var p in folderParams)
                    probeCmd.Parameters.AddWithValue(p.ParameterName, p.Value);

                using var probeReader = await probeCmd.ExecuteReaderAsync(ct);
                while (await probeReader.ReadAsync(ct))
                {
                    matchedDocIds.Add(probeReader.GetString(0));
                }
            }

            if (matchedDocIds.Count == 0)
            {
                return new RecallSnapshot(
                    KnowledgeBaseId, readRevision, contentGeneration, vectorGeneration,
                    Array.Empty<RecallItem>(),
                    Degraded: !lexicalReady,
                    DegradationReason: lexicalReady ? null : $"词法索引补齐中 ({lexicalStatus.ProgressPercent}%)，已降级为关键词扫描召回",
                    ExecutedChannels: RecallChannel.None,
                    FilterStats: docFilterStats);
            }

            if (matchedDocIds.Count <= 256)
            {
                using (var createFiltered = conn.CreateCommand())
                {
                    createFiltered.Transaction = tx;
                    createFiltered.CommandText = "CREATE TEMP TABLE IF NOT EXISTS filtered_kb_documents(id TEXT PRIMARY KEY) WITHOUT ROWID; DELETE FROM filtered_kb_documents;";
                    await createFiltered.ExecuteNonQueryAsync(ct);
                }
                using (var insertFiltered = conn.CreateCommand())
                {
                    insertFiltered.Transaction = tx;
                    insertFiltered.CommandText = "INSERT INTO filtered_kb_documents(id) VALUES(@id)";
                    var idParam = insertFiltered.Parameters.Add("@id", SqliteType.Text);
                    foreach (var docId in matchedDocIds)
                    {
                        idParam.Value = docId;
                        await insertFiltered.ExecuteNonQueryAsync(ct);
                    }
                }
                scopeClause += " AND c.document_id IN (SELECT id FROM filtered_kb_documents)";
                usePreFilteredDocScope = true;
            }
        }
        bool hasVectorCoverage = true;
        bool isDegraded = !lexicalReady;
        string? degradeReason = lexicalReady
            ? null
            : $"词法索引补齐中 ({lexicalStatus.ProgressPercent}%)，已降级为关键词扫描召回";
        if (request.QueryVector is { Length: > 0 })
        {
            using var coverage = conn.CreateCommand();
            coverage.Transaction = tx;
            coverage.CommandText = @"SELECT 1 FROM chunks c
                JOIN documents d ON d.id=c.document_id LEFT JOIN chunk_vectors v ON v.chunk_id=c.id
                WHERE c.enabled = 1 AND v.chunk_id IS NULL AND (@connector IS NULL OR d.connector_id=@connector)" + scopeClause + folderClause + " LIMIT 1";
            coverage.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
            foreach (var p in folderParams)
            {
                coverage.Parameters.AddWithValue(p.ParameterName, p.Value);
            }
            if (await coverage.ExecuteScalarAsync(ct) != null)
            {
                if (!request.AllowDegrade)
                {
                    throw new IncompleteVectorCoverageException();
                }
                hasVectorCoverage = false;
                isDegraded = true;
                degradeReason = "知识库向量索引未完全覆盖，自动降级为全量纯词法检索";
                _logger?.LogInformation("[SqliteKnowledgeBaseStore] 知识库 {KbId} 向量未完全覆盖，自动平滑降级为纯词法检索", KnowledgeBaseId);
            }
        }

        // 1. BM25 全文召回 (统计驱动的词法规划 + BM25F 多列打分)
        var isLongQuery = request.Query != null && request.Query.Length > 15;
        var hasLexicalTable = await HasLexicalIndexAsync(conn, tx, ct);
        var useLexicalTable = hasLexicalTable || request.UseLexicalTokenizer || isDegraded || !hasVectorCoverage || request.QueryVector is not { Length: > 0 };
        var table = useLexicalTable ? "fts_chunks_lexical" : "fts_chunks";
        var useLexicalRecall = !request.VectorOnly || !hasVectorCoverage || request.QueryVector is not { Length: > 0 };

        // 长句仍复用 LongQueryRefiner 的蒸馏词与 PRF 能力，但**表达式不再直接取它的 Tier1/2/3 字符串**：
        // 那三层里包含「的/她/他/手」这类 df 高达 70%~180% 的虚词，OR 之后 MATCH 命中全库，
        // FTS5 必须对全部命中行算 bm25 再排序（LIMIT 失效），冷缓存下单条查询 16.7s。
        var queryRules = TryGetCurationRules(ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Query);
        var longQueryPlan = useLexicalRecall && isLongQuery && useLexicalTable
            ? ReferenceRAG.Core.Features.Search.Lexical.LongQueryRefiner.Default.PlanQuery(request.Query, queryRules)
            : null;

        var queriesToTry = new List<string>();
        LexicalQueryPlan? lexicalQueryPlan = null;
        if (useLexicalRecall && useLexicalTable && lexicalReady)
        {
            lexicalQueryPlan = await BuildLexicalQueryPlanAsync(conn, tx, request.Query ?? string.Empty, readRevision, ct);
            queriesToTry.AddRange(lexicalQueryPlan.Queries);

            // 长句优化：当锚点词 >= 6 且存在宽泛 OR 地板层时，在地板层前插入 Top-4 高 IDF 核心锚点组合，
            // 避免 12 词全 AND 归零后直接跌落到全量 12 词 OR 造成冷缓存 IO 尖刺。
            if (lexicalQueryPlan.AnchorTerms.Count >= 6 && queriesToTry.Count >= 2)
            {
                static string Q(string t) => $"\"{t.Replace("\"", "\"\"")}\"";
                var a = lexicalQueryPlan.AnchorTerms;
                var midTier = $"({Q(a[0])} OR {Q(a[1])}) AND ({Q(a[2])} OR {Q(a[3])})";
                queriesToTry.Insert(queriesToTry.Count - 1, midTier);
            }
        }
        else if (useLexicalRecall)
        {
            var fallback = SanitizeFtsQuery(request.Query);
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                // SAG-Wiki 专有名词短语与双引号锁定增强（非词法表路径保持原行为）
                var enhanced = NamePhraseExtractor.BuildEnhancedFtsQuery(request.Query, fallback);
                if (!string.Equals(enhanced, fallback, StringComparison.Ordinal))
                {
                    queriesToTry.Add(enhanced);
                }
                queriesToTry.Add(fallback);
            }
        }

        var seenChunkIds = new HashSet<string>(StringComparer.Ordinal);
        var usedRecallFloorHit = false;
        var usedLikeFallback = false;
        if (useLexicalRecall && useLexicalTable && !lexicalReady)
        {
            // 降级通道：词法倒排索引尚未补齐时，用关键词 LIKE 扫描兜底（毫秒级，绝不阻塞在分词建索引上）
            usedLikeFallback = true;
            using var fb = TimingScope.Begin("kb.lexical.like-fallback", SpanCategory.Io, "关键词扫描兜底");
            var fallbackItems = await ExecuteLikeFallbackAsync(conn, tx, request, scopeClause, folderClause, folderParams, seenChunkIds, ct);
            bm25Items.AddRange(fallbackItems);
            fb.SetOutput(fallbackItems.Count);
        }
        else
        {
            for (int qi = 0; qi < queriesToTry.Count; qi++)
            {
                if (bm25Items.Count >= request.TopK) break;
                // 地板层永远是阶梯的最后一级：前面所有层都不足 topK 时才会执行到这里。
                var isFloorTier = lexicalQueryPlan is { UsedRecallFloor: true } && qi == queriesToTry.Count - 1;
                var retrieved = await ExecuteLexicalQueryInternalAsync(
                    conn, tx, table, queriesToTry[qi], request, scopeClause, folderClause,
                    folderParams, seenChunkIds, ct, lexicalQueryPlan, isFloorTier, usePreFilteredDocScope);
                if (isFloorTier && retrieved.Count > 0) usedRecallFloorHit = true;
                bm25Items.AddRange(retrieved);
            }
        }

        static RecallItem TraceLexical(RecallItem item, int rank, int hop) =>
            item with { ScoreTrace = new ScoreTrace(Lexical: item.Score, LexicalRank: rank, Hop: hop) };

        for (int j = 0; j < bm25Items.Count; j++)
            bm25Items[j] = TraceLexical(bm25Items[j], j + 1, 1);

        // 1.1 级联早停状态机裁决 (Cascade Early-Pruning State Machine)
        // 命中 like-fallback 降级时直接短路跳过，避免在 Stale 索引上浪费早停与无效二跳开销
        if (!usedLikeFallback && request.Query != null && bm25Items.Count > 0 && (request.DocumentIds == null || request.QueryVector is not { Length: > 0 }))
        {
            using var decision = TimingScope.Begin("kb.lexical.early-exit", SpanCategory.SubPhase, "首轮召回与早停判断");
            decision.SetInput(bm25Items.Count);
            decision.AddAttribute("hop", "1");
            var (shouldEarlyExit, earlyExitReason) = CascadeEarlyPruningStateMachine.CheckEarlyExit(request.Query, bm25Items);
            decision.AddAttribute("status", shouldEarlyExit ? "early_exit" : "continue");
            decision.AddAttribute("reason", earlyExitReason);
            if (shouldEarlyExit)
            {
                _logger?.LogInformation("[SqliteKnowledgeBaseStore] 触发词法级联早停: {Reason}，短路跳过向量检索与融合", earlyExitReason);
                return new RecallSnapshot(
                    KnowledgeBaseId, readRevision, contentGeneration, vectorGeneration,
                    bm25Items.Take(request.TopK).ToList(),
                    Degraded: isDegraded, DegradationReason: degradeReason, EarlyPruned: true,
                    UsedRecallFloor: usedRecallFloorHit,
                    ExecutedChannels: RecallChannel.Lexical,
                    VectorCoverageIncomplete: !hasVectorCoverage);
            }
        }

        // 1.2 上下文共现多跳扩展与公平交错 (Context-IDF Expansion & Interleave)
        if (!usedLikeFallback && request.Query != null && bm25Items.Count > 0 && bm25Items.Count < request.TopK)
        {
            using var expansion = TimingScope.Begin("kb.lexical.expand", SpanCategory.Phase, "Context-IDF 共现扩展");
            expansion.SetInput(bm25Items.Count);
            var expansions = ContextIdfTermSelector.SelectExpansionTerms(request.Query, bm25Items, limit: 2);
            expansion.AddAttribute("termCount", expansions.Count.ToString());
            if (expansions.Count == 0) expansion.AddAttribute("reason", "no_terms");
            if (expansions.Count > 0)
            {
                var hopLists = new List<IReadOnlyList<RecallItem>> { bm25Items };
                foreach (var exp in expansions)
                {
                    var hopQuery = exp.IsNamePhrase ? $"\"{exp.Term.Replace("\"", "\"\"")}\"" : TokenizeLexical(exp.Term);
                    if (string.IsNullOrWhiteSpace(hopQuery)) continue;
                    using var hop = TimingScope.Begin("kb.lexical.hop", SpanCategory.Io, "第二跳召回");
                    hop.AddAttribute("hop", "2");
                    hop.AddAttribute("source", "context_idf");
                    hop.SetDetail(exp.Term);
                    var hopRetrieved = await ExecuteLexicalQueryInternalAsync(conn, tx, table, hopQuery, request, scopeClause, folderClause, folderParams, seenChunkIds, ct, usePreFilteredDocScope: usePreFilteredDocScope);
                    hop.SetOutput(hopRetrieved.Count);
                    if (hopRetrieved.Count > 0)
                    {
                        hopLists.Add(hopRetrieved.Select((item, j) => TraceLexical(item, j + 1, 2)).ToList());
                    }
                }
                using var merge = TimingScope.Begin("kb.lexical.interleave", SpanCategory.Cpu, "多跳候选交错");
                merge.SetInput(hopLists.Sum(list => list.Count));
                bm25Items = InterleaveAlgorithm.Interleave(hopLists, request.TopK * 2).ToList();
                merge.SetOutput(bm25Items.Count);
            }
            expansion.SetOutput(bm25Items.Count);
        }
        else if (useLexicalRecall)
        {
            using var skipped = TimingScope.Begin("kb.lexical.expand", SpanCategory.SubPhase, "跳过共现扩展");
            skipped.AddAttribute("status", "skipped");
            skipped.AddAttribute("reason", usedLikeFallback ? "like_fallback" : (bm25Items.Count == 0 ? "no_hits" : "candidate_limit"));
        }

        // PRF 统计伪相关反馈重排
        if (longQueryPlan != null && bm25Items.Count > 0 && request.Query != null && request.Query.Length > 20)
        {
            using var prf = TimingScope.Begin("kb.lexical.prf", SpanCategory.Cpu, "统计伪相关反馈");
            prf.SetInput(bm25Items.Count);
            var prfTerms = ReferenceRAG.Core.Features.Search.Lexical.StatisticalPrfOperator.MineExpansionTerms(
                bm25Items.Select(i => i.Text), longQueryPlan.DistilledTerms, 3);
            prf.AddAttribute("termCount", prfTerms.Count.ToString());
            prf.SetOutput(bm25Items.Count);
            prf.SetDetail(string.Join(", ", prfTerms));
            if (prfTerms.Count > 0)
            {
                for (int i = 0; i < bm25Items.Count; i++)
                {
                    var item = bm25Items[i];
                    int hits = prfTerms.Count(t => item.Text.Contains(t, StringComparison.OrdinalIgnoreCase));
                    if (hits > 0)
                    {
                        bm25Items[i] = item with { Score = item.Score + hits * 0.5 };
                    }
                }
                bm25Items = bm25Items.OrderByDescending(x => x.Score).ToList();
            }
        }

        // 2. 向量相似度召回 (优先尝试连续内存硬件 SIMD 投影池加速)
        var useVectorRecall = hasVectorCoverage && request.QueryVector is { Length: > 0 };
        if (useVectorRecall && request.QueryVector is { } queryVector)
        {
            using var dense = TimingScope.Begin("kb.vector.search", SpanCategory.Io, "库内向量召回");
            dense.AddAttribute("dimension", queryVector.Length.ToString());
            try
            {
                var simdItems = new List<RecallItem>();
                bool simdScanned = false;
                if (request.DocumentIds == null)
                {
                    await EnsureTensorProjectionPoolLoadedAsync(conn, tx, vectorGeneration, ct);
                    var pool = InMemoryTensorProjectionPool.GetOrCreate(KnowledgeBaseId);
                    simdScanned = pool.TryScanSimd(
                        queryVector.AsSpan(),
                        request.ConnectorId,
                        effectiveSimdAuth,
                        request.TopK,
                        out simdItems,
                        out var scanStats,
                        effectiveMetaFilter.IsEmpty ? null : effectiveMetaFilter);
                    if (simdScanned && scanStats.HasAnyFilterActivity)
                    {
                        simdFilterStats = scanStats;
                        dense.AddAttribute("preFilterCandidates", scanStats.PreFilterCandidates.ToString());
                        dense.AddAttribute("postFilterCandidates", scanStats.PostFilterCandidates.ToString());
                        dense.AddAttribute("filteredByDate", scanStats.FilteredByDate.ToString());
                        dense.AddAttribute("filteredByCategory", scanStats.FilteredByCategory.ToString());
                        dense.AddAttribute("filteredBySource", scanStats.FilteredBySource.ToString());
                        dense.AddAttribute("filterGranularity", scanStats.Granularity);
                    }
                }
                if (simdScanned)
                {
                    vectorItems = simdItems;
                }
                else
                {
                    using var vecCmd = conn.CreateCommand();
                    vecCmd.Transaction = tx;
                    vecCmd.CommandText = @"
                        SELECT v.chunk_id, v.document_id, d.source_key, c.text,
                               v.vector_blob, c.document_version, d.connector_id, d.locator,
                               c.start_line, c.end_line, c.heading_path, c.text_blob,
                               d.doc_date_utc, d.doc_date_source, d.category, d.source_id
                        FROM chunk_vectors v
                        JOIN chunks c ON c.id = v.chunk_id
                        JOIN documents d ON d.id = c.document_id
                        WHERE c.enabled = 1 AND (@connector IS NULL OR d.connector_id=@connector)" + scopeClause + folderClause + vectorScope;
                    vecCmd.Parameters.AddWithValue("@connector", (object?)request.ConnectorId ?? DBNull.Value);
                    foreach (var p in folderParams)
                    {
                        vecCmd.Parameters.AddWithValue(p.ParameterName, p.Value);
                    }
                    using var reader = await vecCmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        var chunkId = reader.GetString(0);
                        var docId = reader.GetString(1);
                        var sourceKey = reader.GetString(2);
                        var rawText = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                        var textBlob = reader.IsDBNull(11) ? null : (byte[])reader.GetValue(11);
                        var text = ChunkTextCodec.Decode(rawText, textBlob);
                        var blob = (byte[])reader.GetValue(4);
                        var docVer = reader.GetInt64(5);
                        var connId = reader.GetString(6);
                        var startLine = reader.IsDBNull(8) ? 0 : reader.GetInt32(8);
                        var endLine = reader.IsDBNull(9) ? 0 : reader.GetInt32(9);
                        var headingPath = reader.IsDBNull(10) ? null : reader.GetString(10);
                        var docDateUtc = ParseStoredUtcDate(reader, 12);
                        var docDateSource = reader.IsDBNull(13) ? null : reader.GetString(13);
                        var category = reader.IsDBNull(14) ? null : reader.GetString(14);
                        var sourceId = reader.IsDBNull(15) ? null : reader.GetString(15);

                        var docVec = BytesToFloats(blob);
                        if (queryVector.Length != docVec.Length)
                        {
                            _logger?.LogWarning(
                                "[SqliteKnowledgeBaseStore] 向量维度不匹配，跳过文档向量评分: KbId={KbId}, ChunkId={ChunkId}, QueryDim={QueryDim}, DocDim={DocDim}",
                                KnowledgeBaseId, chunkId, queryVector.Length, docVec.Length);
                            continue;
                        }
                        var sim = CosineSimilarity(queryVector.AsSpan(), docVec.AsSpan());
                        if (sim > 0.0)
                        {
                            vectorItems.Add(new RecallItem(
                                ChunkId: chunkId,
                                DocumentId: docId,
                                SourceKey: sourceKey,
                                Text: text,
                                Score: sim,
                                ScoreKind: ScoreKind.Cosine,
                                DocumentVersion: docVer,
                                ConnectorId: connId,
                                Locator: reader.IsDBNull(7) ? null : reader.GetString(7),
                                StartLine: startLine,
                                EndLine: endLine,
                                HeadingPath: headingPath,
                                Channels: RecallChannel.Vector,
                                DocDateUtc: docDateUtc,
                                DocDateSource: docDateSource,
                                Category: category,
                                SourceId: sourceId
                            ));
                        }
                    }

                    vectorItems = vectorItems.OrderByDescending(v => v.Score).Take(request.TopK).ToList();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                dense.Fail(ex);
                _logger?.LogWarning(ex, "[SqliteKnowledgeBaseStore] 向量相似度查询异常");
                throw;
            }
            dense.SetOutput(vectorItems.Count);
            for (int j = 0; j < vectorItems.Count; j++)
                vectorItems[j] = vectorItems[j] with { ScoreTrace = new ScoreTrace(Vector: vectorItems[j].Score, VectorRank: j + 1) };
        }

        // 3. 多路融合裁决 (自适应动态意图权重与 Z-Score 正态标准化融合)
        IReadOnlyList<RecallItem> finalItems;
        if (vectorItems.Count > 0 && bm25Items.Count > 0)
        {
            using var fusion = TimingScope.Begin("kb.fusion.zscore", SpanCategory.Cpu, "库内自适应融合");
            fusion.SetInput(bm25Items.Count + vectorItems.Count);
            finalItems = AdaptiveQueryAwareFusion.FuseWithZScore(bm25Items, vectorItems, request.Query, request.TopK);
            fusion.SetOutput(finalItems.Count);
        }
        else if (vectorItems.Count > 0)
        {
            finalItems = vectorItems;
        }
        else
        {
            finalItems = bm25Items;
        }

        return new RecallSnapshot(
            KnowledgeBaseId, readRevision, contentGeneration, vectorGeneration, finalItems,
            Degraded: isDegraded, DegradationReason: degradeReason,
            UsedRecallFloor: usedRecallFloorHit,
            ExecutedChannels: (useLexicalRecall ? RecallChannel.Lexical : RecallChannel.None)
                | (useVectorRecall ? RecallChannel.Vector : RecallChannel.None),
            VectorCoverageIncomplete: !hasVectorCoverage,
            FilterStats: simdFilterStats ?? docFilterStats);

    }

    private static readonly byte[] Fp16Magic = [(byte)'F', (byte)'P', (byte)'1', (byte)'6'];

    public static byte[] FloatsToBytes(float[] floats)
    {
        // FP16 (System.Half) 标量量化：每维 2 字节（较 float32 节省 50% 向量存储与 I/O）
        var bytes = new byte[4 + floats.Length * 2];
        Fp16Magic.CopyTo(bytes, 0);
        var halfSpan = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan(4));
        for (int i = 0; i < floats.Length; i++)
        {
            halfSpan[i] = (Half)floats[i];
        }
        return bytes;
    }

    public static float[] BytesToFloats(byte[] bytes)
    {
        if (bytes.Length >= 4 &&
            bytes[0] == Fp16Magic[0] &&
            bytes[1] == Fp16Magic[1] &&
            bytes[2] == Fp16Magic[2] &&
            bytes[3] == Fp16Magic[3])
        {
            var halfSpan = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan(4));
            var floats = new float[halfSpan.Length];
            for (int i = 0; i < halfSpan.Length; i++)
            {
                floats[i] = (float)halfSpan[i];
            }
            return floats;
        }

        var legacy = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, legacy, 0, bytes.Length);
        return legacy;
    }

    public static double CosineSimilarity(float[] v1, float[] v2)
    {
        if (v1 == null || v2 == null || v1.Length != v2.Length || v1.Length == 0) return 0.0;
        return TensorPrimitives.CosineSimilarity(v1, v2);
    }

    public static double CosineSimilarity(ReadOnlySpan<float> v1, ReadOnlySpan<float> v2)
    {
        if (v1.Length != v2.Length || v1.Length == 0) return 0.0;
        return TensorPrimitives.CosineSimilarity(v1, v2);
    }

    public async Task<bool> DeleteDocumentAsync(string connectorId, string sourceKey, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            string? docId = null;
            using (var findCmd = conn.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = "SELECT id FROM documents WHERE connector_id = @c_id AND source_key = @s_key;";
                findCmd.Parameters.AddWithValue("@c_id", connectorId);
                findCmd.Parameters.AddWithValue("@s_key", sourceKey);
                docId = (string?)await findCmd.ExecuteScalarAsync(ct);
            }

            if (docId == null) return false;

            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);
            await DeleteDocumentRowsAsync(conn, tx, docId, hasLexical, ct);
            await AdvanceDeletedDocumentRevisionAsync(conn, tx, advanceVectorGeneration: false, ct);

            tx.Commit();
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<ConnectorIndexSnapshot> GetConnectorIndexSnapshotAsync(string connectorId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = CreateConnection(readOnly: true);
        using var tx = conn.BeginTransaction(deferred: true);
        var (indexEpoch, readRevision) = await GetIndexFenceAsync(conn, tx, ct);
        var documents = new List<ConnectorIndexedDocument>();

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id, source_key, locator, source_revision, document_version, parse_status
            FROM documents
            WHERE connector_id = @connector
            ORDER BY source_key;
            """;
        cmd.Parameters.AddWithValue("@connector", connectorId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            documents.Add(new ConnectorIndexedDocument(
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return new ConnectorIndexSnapshot(indexEpoch, readRevision, documents.AsReadOnly());
    }

    public async Task<ConnectorIndexDeleteResult> DeleteConnectorIndexDocumentsAsync(
        string connectorId,
        long expectedIndexEpoch,
        long expectedReadRevision,
        IReadOnlyList<ConnectorIndexDeleteCandidate> candidates,
        CancellationToken ct = default,
        Func<CancellationToken, Task<bool>>? validateBeforeCommit = null)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(candidates.Count, 100, nameof(candidates));
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var (indexEpoch, readRevision) = await GetIndexFenceAsync(conn, tx, ct);
            if (expectedIndexEpoch != indexEpoch || expectedReadRevision != readRevision)
                return new ConnectorIndexDeleteResult(false, 0, readRevision);
            if (candidates.Count == 0)
                return new ConnectorIndexDeleteResult(true, 0, readRevision);

            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = """
                SELECT 1 FROM documents
                WHERE id = @id AND connector_id = @connector AND source_key = @key AND document_version = @version;
                """;
            check.Parameters.AddWithValue("@connector", connectorId);
            var id = check.Parameters.Add("@id", SqliteType.Text);
            var key = check.Parameters.Add("@key", SqliteType.Text);
            var version = check.Parameters.Add("@version", SqliteType.Integer);
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);

            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                id.Value = candidate.DocumentId;
                key.Value = candidate.SourceKey;
                version.Value = candidate.Version;
                if (await check.ExecuteScalarAsync(ct) == null)
                    return new ConnectorIndexDeleteResult(false, 0, readRevision);

                await DeleteDocumentRowsAsync(conn, tx, candidate.DocumentId, hasLexical, ct);
                await DeleteUnownedFileGraphAsync(conn, tx, candidate.SourceKey, ct);
            }

            // 向量代次使旧读事务载入的内存投影在后续召回时自动失效。
            await AdvanceDeletedDocumentRevisionAsync(conn, tx, advanceVectorGeneration: true, ct);
            if (validateBeforeCommit != null && !await validateBeforeCommit(ct))
                return new ConnectorIndexDeleteResult(false, 0, readRevision);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return new ConnectorIndexDeleteResult(true, candidates.Count, readRevision + 1);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<(long IndexEpoch, long ReadRevision)> GetIndexFenceAsync(
        SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT index_epoch, read_revision FROM kb_manifest WHERE kb_id = @kb_id;";
        cmd.Parameters.AddWithValue("@kb_id", KnowledgeBaseId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("知识库索引清单不存在。");
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task DeleteDocumentRowsAsync(
        SqliteConnection conn, SqliteTransaction tx, string docId, bool hasLexical, CancellationToken ct)
    {
        await InvalidateShadowRowsAsync(conn, tx, chunkId: null, documentId: docId, connectorId: null, ct);

        if (hasLexical)
        {
            using var lexicalDelete = conn.CreateCommand();
            lexicalDelete.Transaction = tx;
            lexicalDelete.CommandText = "DELETE FROM fts_chunks_lexical WHERE rowid IN (SELECT rowid FROM chunks WHERE document_id = @doc_id);";
            lexicalDelete.Parameters.AddWithValue("@doc_id", docId);
            await lexicalDelete.ExecuteNonQueryAsync(ct);
        }

        if (await HasLegacyFtsTableAsync(conn, tx, ct))
        {
            using var legacyDelete = conn.CreateCommand();
            legacyDelete.Transaction = tx;
            legacyDelete.CommandText = "DELETE FROM fts_chunks WHERE document_id = @doc_id;";
            legacyDelete.Parameters.AddWithValue("@doc_id", docId);
            await legacyDelete.ExecuteNonQueryAsync(ct);
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM chunk_vectors WHERE document_id = @doc_id;
            DELETE FROM chunks WHERE document_id = @doc_id;
            DELETE FROM documents WHERE id = @doc_id;
            """;
        cmd.Parameters.AddWithValue("@doc_id", docId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task AdvanceDeletedDocumentRevisionAsync(
        SqliteConnection conn, SqliteTransaction tx, bool advanceVectorGeneration, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE kb_manifest
            SET read_revision = read_revision + 1,
                vector_generation = vector_generation + @vector_delta,
                updated_at = @now
            WHERE kb_id = @kb_id;
            """;
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("@kb_id", KnowledgeBaseId);
        cmd.Parameters.AddWithValue("@vector_delta", advanceVectorGeneration ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteUnownedFileGraphAsync(
        SqliteConnection conn, SqliteTransaction tx, string sourceKey, CancellationToken ct)
    {
        if (await HasFileGraphOwnerAsync(conn, tx, sourceKey, excludingConnector: null, ct))
            await RefreshFileGraphChunksAsync(conn, tx, sourceKey, ct);
        else
            await DeleteFileGraphRowsAsync(conn, tx, sourceKey, deleteFileNode: true, ct);
    }

    private static async Task<bool> HasFileGraphOwnerAsync(
        SqliteConnection conn, SqliteTransaction tx, string sourceKey, string? excludingConnector, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM documents
            WHERE source_key = @key AND (@connector IS NULL OR connector_id <> @connector)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@key", sourceKey);
        cmd.Parameters.AddWithValue("@connector", (object?)excludingConnector ?? DBNull.Value);
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    private static async Task RefreshFileGraphChunksAsync(
        SqliteConnection conn, SqliteTransaction tx, string sourceKey, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE graph_nodes SET chunk_ids = (
                SELECT json_group_array(id) FROM (
                    SELECT c.id FROM chunks c JOIN documents d ON d.id = c.document_id
                    WHERE d.source_key = @key ORDER BY d.connector_id, c.ordinal, c.id
                )
            ) WHERE id = @key;
            """;
        cmd.Parameters.AddWithValue("@key", sourceKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteFileGraphRowsAsync(
        SqliteConnection conn, SqliteTransaction tx, string sourceKey, bool deleteFileNode, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            WITH removed_headings(id) AS (
                SELECT id FROM graph_nodes
                WHERE type = 'heading' AND id >= @heading_start AND id < @heading_end
            )
            DELETE FROM graph_edges
            WHERE from_id = @key OR (@deleteFileNode AND to_id = @key)
                OR from_id IN (SELECT id FROM removed_headings) OR to_id IN (SELECT id FROM removed_headings);
            DELETE FROM graph_nodes
            WHERE (@deleteFileNode AND id = @key) OR (type = 'heading' AND id >= @heading_start AND id < @heading_end);
            """;
        cmd.Parameters.AddWithValue("@key", sourceKey);
        cmd.Parameters.AddWithValue("@deleteFileNode", deleteFileNode);
        // 节点 ID 按二进制排序，“#” 的下一个字符是 “$”。范围查询只匹配该文件的标题前缀。
        cmd.Parameters.AddWithValue("@heading_start", sourceKey + "#");
        cmd.Parameters.AddWithValue("@heading_end", sourceKey + "$");
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IndexManifest> GetManifestInternalAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT kb_id, index_epoch, read_revision, content_generation,
                   vector_generation, active_spec_hash, target_spec_hash,
                   cohort_set_revision, active_vector_count, updated_at, previous_spec_hash
            FROM kb_manifest LIMIT 1;
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new IndexManifest(
                KnowledgeBaseId: reader.GetString(0),
                IndexEpoch: reader.GetInt64(1),
                ReadRevision: reader.GetInt64(2),
                ContentGeneration: reader.GetInt64(3),
                VectorGeneration: reader.GetInt64(4),
                ActiveEmbeddingSpecHash: reader.IsDBNull(5) ? null : reader.GetString(5),
                TargetEmbeddingSpecHash: reader.IsDBNull(6) ? null : reader.GetString(6),
                CorpusCohortSetRevision: reader.GetInt64(7),
                ActiveVectorCount: reader.GetInt32(8),
                UpdatedAt: DateTime.Parse(reader.GetString(9)),
                PreviousEmbeddingSpecHash: reader.IsDBNull(10) ? null : reader.GetString(10)
            );
        }
        return new IndexManifest("default", 1, 1, 1, 1, null, null, 1, 0, DateTime.UtcNow);
    }

    private static string SanitizeFtsQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;
        var words = query.Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '!', '?', '"', '\''],
            StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return string.Empty;
        return string.Join(" OR ", words.Select(w => $"\"{w.Replace("\"", "\"\"")}\""));
    }

    public async Task<long> RebuildFtsIndexAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);
            if (hasLexical)
            {
                using var clearLexical = conn.CreateCommand();
                clearLexical.Transaction = tx;
                clearLexical.CommandText = "DELETE FROM fts_chunks_lexical";
                await clearLexical.ExecuteNonQueryAsync(ct);
                await PopulateLexicalIndexAsync(conn, tx, ct);
            }

            using (var clearCmd = conn.CreateCommand())
            {
                clearCmd.Transaction = tx;
                clearCmd.CommandText = "DELETE FROM fts_chunks;";
                await clearCmd.ExecuteNonQueryAsync(ct);
            }

            using (var populateCmd = conn.CreateCommand())
            {
                populateCmd.Transaction = tx;
                populateCmd.CommandText = @"
                    INSERT INTO fts_chunks(chunk_id, document_id, text)
                    SELECT id, document_id, text FROM chunks;
                    
                    UPDATE kb_manifest
                    SET read_revision = read_revision + 1,
                        lexical_generation = content_generation,
                        lexical_indexed_rowid = COALESCE((SELECT MAX(rowid) FROM chunks), 0),
                        tokenizer_version = @ver,
                        updated_at = @now
                    WHERE kb_id = @kb_id;
                    
                    SELECT read_revision FROM kb_manifest WHERE kb_id = @kb_id;
                ";
                populateCmd.Parameters.AddWithValue("@ver", LexicalTokenizerVersion);
                populateCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
                populateCmd.Parameters.AddWithValue("@kb_id", KnowledgeBaseId);
                var newRevision = (long)(await populateCmd.ExecuteScalarAsync(ct) ?? 0L);
                tx.Commit();
                return newRevision;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<ChunkData>> GetChunksMissingVectorsAsync(int limit = 100, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id, c.ordinal, c.text, c.token_count
            FROM chunks c
            LEFT JOIN chunk_vectors v ON c.id = v.chunk_id
            WHERE v.chunk_id IS NULL
            ORDER BY c.document_id, c.ordinal, c.id
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<ChunkData>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ChunkData(
                ChunkId: reader.GetString(0),
                Ordinal: reader.GetInt32(1),
                Text: reader.GetString(2),
                TokenCount: reader.GetInt32(3)
            ));
        }
        return list;
    }

    public Task CloseAsync(CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _writeGate.Dispose();
        _disposed = true;
    }

    // ==================== IGraphStore 物理单库图谱实现 ====================

    private static GraphNode ReadNode(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Title = r.GetString(1),
        Type = r.GetString(2),
        ChunkIds = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? new(),
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(4)) ?? new()
    };

    private static string EscapeLikePattern(string pattern)
        => pattern.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    public async Task UpsertNodeAsync(GraphNode node, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.EnsureOriginColumn(conn, "graph_nodes");
            var origin = node.Metadata.TryGetValue("origin", out var o) &&
                         string.Equals(o, "manual", StringComparison.OrdinalIgnoreCase)
                ? "manual"
                : "auto";
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO graph_nodes (id, title, type, chunk_ids, metadata, origin)
                VALUES (@id, @title, @type, @chunkIds, @metadata, @origin)
                ON CONFLICT(id) DO UPDATE SET
                    title     = excluded.title,
                    type      = excluded.type,
                    chunk_ids = excluded.chunk_ids,
                    metadata  = excluded.metadata,
                    origin    = CASE WHEN excluded.origin = 'manual' THEN 'manual' ELSE graph_nodes.origin END
                """;
            cmd.Parameters.AddWithValue("@id", node.Id);
            cmd.Parameters.AddWithValue("@title", node.Title);
            cmd.Parameters.AddWithValue("@type", node.Type);
            cmd.Parameters.AddWithValue("@chunkIds", JsonSerializer.Serialize(node.ChunkIds));
            cmd.Parameters.AddWithValue("@metadata", JsonSerializer.Serialize(node.Metadata));
            cmd.Parameters.AddWithValue("@origin", origin);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeGate.Release(); }
    }

    public async Task UpsertEdgesAsync(IEnumerable<GraphEdge> edges, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.EnsureOriginColumn(conn, "graph_edges");
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO graph_edges (from_id, to_id, type, line_number, origin)
                VALUES (@from, @to, @type, @line, @origin)
                ON CONFLICT(from_id, to_id, type) DO UPDATE SET
                    line_number = excluded.line_number,
                    origin      = CASE WHEN excluded.origin = 'manual' THEN 'manual' ELSE graph_edges.origin END
                """;
            var pFrom = cmd.Parameters.Add("@from", SqliteType.Text);
            var pTo = cmd.Parameters.Add("@to", SqliteType.Text);
            var pType = cmd.Parameters.Add("@type", SqliteType.Text);
            var pLine = cmd.Parameters.Add("@line", SqliteType.Integer);
            var pOrigin = cmd.Parameters.Add("@origin", SqliteType.Text);

            foreach (var e in edges)
            {
                pFrom.Value = e.FromId;
                pTo.Value = e.ToId;
                pType.Value = e.Type;
                pLine.Value = e.LineNumber;
                pOrigin.Value = string.Equals(e.Origin, "manual", StringComparison.OrdinalIgnoreCase) ? "manual" : "auto";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            tx.Commit();
        }
        finally { _writeGate.Release(); }
    }

    public async Task DeleteNodeAsync(string nodeId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM graph_nodes WHERE id = @id;
                DELETE FROM graph_edges WHERE from_id = @id OR to_id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", nodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeGate.Release(); }
    }

    public async Task DeleteOutgoingEdgesAsync(string nodeId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_edges WHERE from_id = @id";
            cmd.Parameters.AddWithValue("@id", nodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeGate.Release(); }
    }

    public async Task DeleteHeadingNodesAsync(string fileNodeId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var prefix = EscapeLikePattern(fileNodeId) + "#%";
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                DELETE FROM graph_edges WHERE from_id LIKE @p ESCAPE '\' OR to_id LIKE @p ESCAPE '\';
                DELETE FROM graph_nodes WHERE id LIKE @p ESCAPE '\';
            ";
            cmd.Parameters.AddWithValue("@p", prefix);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeGate.Release(); }
    }

    public async Task UpsertFileGraphAsync(
        string fileNodeId,
        GraphNode fileNode,
        IEnumerable<GraphNode> extraNodes,
        IEnumerable<GraphEdge> edges,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var graph = new IndexFileGraph(fileNode, extraNodes.ToArray(), edges.ToArray());

        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            await UpsertFileGraphRowsAsync(conn, tx, fileNodeId, graph, ct);
            tx.Commit();
        }
        finally { _writeGate.Release(); }
    }

    private static async Task UpsertFileGraphRowsAsync(
        SqliteConnection conn, SqliteTransaction tx, string fileNodeId, IndexFileGraph graph, CancellationToken ct)
    {
        await DeleteFileGraphRowsAsync(conn, tx, fileNodeId, deleteFileNode: false, ct);
        await UpsertGraphNodeRowsAsync(conn, tx, graph.Node, preserveExisting: false, ct);
        foreach (var node in graph.ExtraNodes)
            await UpsertGraphNodeRowsAsync(conn, tx, node, preserveExisting: false, ct);

        if (graph.Edges.Count == 0) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO graph_edges (from_id, to_id, type, line_number)
            VALUES (@from, @to, @type, @line)
            ON CONFLICT(from_id, to_id, type) DO UPDATE SET line_number = excluded.line_number
            """;
        var from = cmd.Parameters.Add("@from", SqliteType.Text);
        var to = cmd.Parameters.Add("@to", SqliteType.Text);
        var type = cmd.Parameters.Add("@type", SqliteType.Text);
        var line = cmd.Parameters.Add("@line", SqliteType.Integer);
        foreach (var edge in graph.Edges)
        {
            from.Value = edge.FromId;
            to.Value = edge.ToId;
            type.Value = edge.Type;
            line.Value = edge.LineNumber;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task UpsertGraphNodeRowsAsync(
        SqliteConnection conn, SqliteTransaction tx, GraphNode node, bool preserveExisting, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO graph_nodes (id, title, type, chunk_ids, metadata)
            VALUES (@id, @title, @type, @chunkIds, @metadata)
            ON CONFLICT(id) DO UPDATE SET
                title     = excluded.title,
                type      = excluded.type,
                chunk_ids = excluded.chunk_ids,
                metadata  = excluded.metadata
            WHERE NOT @preserveExisting;
            """;
        cmd.Parameters.AddWithValue("@id", node.Id);
        cmd.Parameters.AddWithValue("@title", node.Title);
        cmd.Parameters.AddWithValue("@type", node.Type);
        cmd.Parameters.AddWithValue("@chunkIds", JsonSerializer.Serialize(node.ChunkIds));
        cmd.Parameters.AddWithValue("@metadata", JsonSerializer.Serialize(node.Metadata));
        cmd.Parameters.AddWithValue("@preserveExisting", preserveExisting);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<GraphNode?> GetNodeAsync(string nodeId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, title, type, chunk_ids, metadata FROM graph_nodes WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", nodeId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? ReadNode(reader) : null;
        }
        finally { _writeGate.Release(); }
    }

    public async Task<GraphTraversalResult> GetNeighborsAsync(
        string nodeId, int depth = 1, string[]? edgeTypes = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            return GraphStoreQueryHelper.GetNeighbors(nodeId, depth, edgeTypes, conn, ReadNode);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<List<GraphNode>> SearchNodesAsync(string query, int limit = 10, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            return GraphStoreQueryHelper.SearchNodes(query, limit, includeIdLike: true, conn, ReadNode);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<GraphEntitySummary?> GetEntitySummaryAsync(
        string? nodeId, string? name, int relatedLimit = 6, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            return GraphStoreQueryHelper.GetEntitySummary(nodeId, name, relatedLimit, conn);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<Dictionary<string, GraphEntitySummary>> GetEntitySummariesBatchAsync(
        IEnumerable<string> nodeIds, int relatedLimit = 6, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            return GraphStoreQueryHelper.GetEntitySummariesBatch(nodeIds, relatedLimit, conn);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<GraphStats> GetStatsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                  (SELECT COUNT(*) FROM graph_nodes) AS node_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'document') AS doc_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'tag') AS tag_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'heading') AS heading_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'external') AS external_count,
                  (SELECT COUNT(*) FROM graph_edges) AS edge_count
                """;
            using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                return new GraphStats
                {
                    NodeCount = r.GetInt32(0),
                    DocCount = r.GetInt32(1),
                    TagCount = r.GetInt32(2),
                    HeadingCount = r.GetInt32(3),
                    ExternalCount = r.GetInt32(4),
                    EdgeCount = r.GetInt32(5)
                };
            }
            return new GraphStats();
        }
        finally { _writeGate.Release(); }
    }

    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_edges; DELETE FROM graph_nodes;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeGate.Release(); }
    }

    public async Task ClearAutoGeneratedAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.ClearAutoGeneratedOnConnection(conn);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<int> ApplyCurationRulesInPlaceAsync(
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet rules,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            return ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.ApplyCurationRulesOnConnection(conn, rules);
        }
        finally { _writeGate.Release(); }
    }

    public async Task ReplayManualOverridesAsync(
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet rules,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.ApplyCurationRulesOnConnection(conn, rules);
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.CleanupDanglingManualEdgesOnConnection(conn);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<int> CleanupOrphanNodesAsync(IEnumerable<string> validFileNodeIds, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var validSet = validFileNodeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            var orphanIds = new List<string>();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM graph_nodes WHERE type = 'document'";
                using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var id = r.GetString(0);
                    if (!validSet.Contains(id)) orphanIds.Add(id);
                }
            }

            if (orphanIds.Count == 0) return 0;

            using var tx = conn.BeginTransaction();
            foreach (var id in orphanIds)
            {
                using var c1 = conn.CreateCommand();
                c1.Transaction = tx;
                c1.CommandText = "DELETE FROM graph_nodes WHERE id = @id";
                c1.Parameters.AddWithValue("@id", id);
                await c1.ExecuteNonQueryAsync(ct);

                using var c2 = conn.CreateCommand();
                c2.Transaction = tx;
                c2.CommandText = "DELETE FROM graph_edges WHERE from_id = @id OR to_id = @id";
                c2.Parameters.AddWithValue("@id", id);
                await c2.ExecuteNonQueryAsync(ct);
            }
            tx.Commit();
            return orphanIds.Count;
        }
        finally { _writeGate.Release(); }
    }

    public async Task<Dictionary<string, string>> GetDocumentHashesAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        return ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.GetDocumentHashesInternal(conn);
    }

    public async Task UpsertBatchFileGraphsAsync(IReadOnlyList<FileGraphUpsertItem> batch, CancellationToken ct = default)
    {
        if (batch == null || batch.Count == 0) return;
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.UpsertBatchFileGraphsInternal(conn, batch);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<GraphViewResult> GetGraphViewAsync(GraphViewFilter filter, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        return ReferenceRAG.Infrastructure.Features.KnowledgeBase.Storage.SqliteGraphSqlHelper.GetGraphViewInternal(conn, filter);
    }

    // ==================== 图谱边删除实现 ====================
    public async Task<bool> DeleteEdgeAsync(string fromId, string toId, string type, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_edges WHERE from_id = @from AND to_id = @to AND type = @type;";
            cmd.Parameters.AddWithValue("@from", fromId);
            cmd.Parameters.AddWithValue("@to", toId);
            cmd.Parameters.AddWithValue("@type", type);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== 文档增删改查实现 ====================
    public async Task<(IReadOnlyList<KnowledgeBaseDocumentRecord> Documents, int TotalCount)> GetDocumentsAsync(
        int page = 1,
        int pageSize = 50,
        string? search = null,
        string? connectorId = null,
        CancellationToken ct = default,
        string? name = null,
        DocumentNameMatch nameMatch = DocumentNameMatch.Contains,
        Func<string, string, string?, bool>? authorizeDocument = null,
        DocumentMetadataFilter? metadataFilter = null)
    {
        await InitializeAsync(ct);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var offset = (page - 1L) * pageSize;

        using var conn = CreateConnection();
        using var tx = conn.BeginTransaction(deferred: true);
        var whereClauses = new List<string>();
        if (authorizeDocument != null)
        {
            conn.CreateFunction("document_allowed", authorizeDocument);
            whereClauses.Add("document_allowed(d.connector_id, d.source_key, d.locator)");
        }
        var order = "d.updated_at DESC, d.id";
        var matchedField = "NULL";
        if (!string.IsNullOrWhiteSpace(name))
        {
            var needle = name.Trim().Normalize();
            conn.CreateFunction<string, string?, int>("document_name_rank", (sourceKey, title) =>
            {
                var fileName = KnowledgeBaseDocumentRecord.GetFileName(sourceKey).Normalize();
                var displayName = Path.GetFileNameWithoutExtension(fileName);
                var titleKey = title?.Normalize();
                const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
                if (fileName.Equals(needle, comparison) || displayName.Equals(needle, comparison)) return 0;
                if (titleKey?.Equals(needle, comparison) == true) return 1;
                if (nameMatch == DocumentNameMatch.Exact) return -1;
                if (fileName.StartsWith(needle, comparison)) return 2;
                if (titleKey?.StartsWith(needle, comparison) == true) return 3;
                if (nameMatch != DocumentNameMatch.Contains) return -1;
                if (fileName.Contains(needle, comparison)) return 4;
                return titleKey?.Contains(needle, comparison) == true ? 5 : -1;
            }, isDeterministic: true);
            const string rank = "document_name_rank(d.source_key, d.title)";
            whereClauses.Add($"{rank} >= 0");
            order = $"{rank}, d.source_key, d.connector_id, d.id";
            matchedField = $"CASE WHEN {rank} % 2 = 0 THEN 'fileName' ELSE 'title' END";
        }
        if (!string.IsNullOrWhiteSpace(connectorId))
            whereClauses.Add("d.connector_id = @connectorId");
        if (!string.IsNullOrWhiteSpace(search))
            // ESCAPE 必须显式声明：否则 % 与 _ 会被当作通配符，
            // 一个"过滤条件"退化成"匹配全库"（source_key 无索引，全表 LIKE 也是 DoS 面）。
            whereClauses.Add("(d.source_key LIKE @search ESCAPE '\\' OR d.locator LIKE @search ESCAPE '\\')");

        var (docMetaClause, docMetaParams) = BuildMetadataFilter(metadataFilter);
        if (!string.IsNullOrWhiteSpace(docMetaClause))
        {
            whereClauses.Add(docMetaClause.Trim().StartsWith("AND ", StringComparison.OrdinalIgnoreCase)
                ? docMetaClause.Trim()[4..]
                : docMetaClause.Trim());
        }

        var whereSql = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";
        var searchPattern = string.IsNullOrWhiteSpace(search) ? null : $"%{EscapeLikePattern(search)}%";

        int totalCount = 0;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = $"SELECT COUNT(*) FROM documents d {whereSql};";
            if (!string.IsNullOrWhiteSpace(connectorId)) countCmd.Parameters.AddWithValue("@connectorId", connectorId);
            if (searchPattern != null) countCmd.Parameters.AddWithValue("@search", searchPattern);
            foreach (var p in docMetaParams) countCmd.Parameters.AddWithValue(p.ParameterName, p.Value);
            totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
        }

        var list = new List<KnowledgeBaseDocumentRecord>();
        using (var queryCmd = conn.CreateCommand())
        {
            queryCmd.Transaction = tx;
            queryCmd.CommandText = $@"
                SELECT d.id, d.connector_id, d.source_key, d.locator, d.source_revision,
                       d.content_hash, d.document_version,
                       (SELECT COUNT(*) FROM chunks c WHERE c.document_id = d.id) AS chunk_count,
                       d.created_at, d.updated_at,
                       d.parse_status, d.diagnostic_message, d.title, {matchedField},
                       d.chunking_spec_id, d.book_config_json, d.embedding_status, d.graph_status, d.file_size_bytes,
                       d.doc_date_utc, d.doc_date_source, d.category, d.source_id
                FROM documents d
                {whereSql}
                ORDER BY {order}
                LIMIT @limit OFFSET @offset;
            ";
            if (!string.IsNullOrWhiteSpace(connectorId)) queryCmd.Parameters.AddWithValue("@connectorId", connectorId);
            if (searchPattern != null) queryCmd.Parameters.AddWithValue("@search", searchPattern);
            foreach (var p in docMetaParams) queryCmd.Parameters.AddWithValue(p.ParameterName, p.Value);
            queryCmd.Parameters.AddWithValue("@limit", pageSize);
            queryCmd.Parameters.AddWithValue("@offset", offset);

            using var reader = await queryCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new KnowledgeBaseDocumentRecord(
                    Id: reader.GetString(0),
                    ConnectorId: reader.GetString(1),
                    SourceKey: reader.GetString(2),
                    Locator: reader.IsDBNull(3) ? null : reader.GetString(3),
                    SourceRevision: reader.IsDBNull(4) ? null : reader.GetString(4),
                    ContentHash: reader.GetString(5),
                    DocumentVersion: reader.GetInt64(6),
                    ChunkCount: reader.GetInt32(7),
                    CreatedAt: DateTime.Parse(reader.GetString(8)),
                    UpdatedAt: DateTime.Parse(reader.GetString(9)),
                    ParseStatus: reader.IsDBNull(10) ? null : reader.GetString(10),
                    DiagnosticMessage: reader.IsDBNull(11) ? null : reader.GetString(11),
                    Title: reader.IsDBNull(12) ? null : reader.GetString(12),
                    NameMatchField: reader.IsDBNull(13) ? null : reader.GetString(13),
                    ChunkingSpecId: reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : null,
                    BookConfigJson: reader.FieldCount > 15 && !reader.IsDBNull(15) ? reader.GetString(15) : null,
                    EmbeddingStatus: reader.FieldCount > 16 && !reader.IsDBNull(16) ? reader.GetString(16) : null,
                    GraphStatus: reader.FieldCount > 17 && !reader.IsDBNull(17) ? reader.GetString(17) : null,
                    FileSizeBytes: reader.FieldCount > 18 && !reader.IsDBNull(18) ? reader.GetInt64(18) : 0,
                    DocDateUtc: reader.FieldCount > 19 ? ParseStoredUtcDate(reader, 19) : null,
                    DocDateSource: reader.FieldCount > 20 && !reader.IsDBNull(20) ? reader.GetString(20) : null,
                    Category: reader.FieldCount > 21 && !reader.IsDBNull(21) ? reader.GetString(21) : null,
                    SourceId: reader.FieldCount > 22 && !reader.IsDBNull(22) ? reader.GetString(22) : null
                ));
            }
        }
        return (list, totalCount);
    }

    public async Task<KnowledgeBaseDocumentRecord?> GetDocumentByIdAsync(string documentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT d.id, d.connector_id, d.source_key, d.locator, d.source_revision,
                   d.content_hash, d.document_version,
                   (SELECT COUNT(*) FROM chunks c WHERE c.document_id = d.id) AS chunk_count,
                   d.created_at, d.updated_at,
                   d.parse_status, d.diagnostic_message, d.title,
                   d.chunking_spec_id, d.book_config_json, d.embedding_status, d.graph_status, d.file_size_bytes
            FROM documents d
            WHERE d.id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", documentId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new KnowledgeBaseDocumentRecord(
                Id: reader.GetString(0),
                ConnectorId: reader.GetString(1),
                SourceKey: reader.GetString(2),
                Locator: reader.IsDBNull(3) ? null : reader.GetString(3),
                SourceRevision: reader.IsDBNull(4) ? null : reader.GetString(4),
                ContentHash: reader.GetString(5),
                DocumentVersion: reader.GetInt64(6),
                ChunkCount: reader.GetInt32(7),
                CreatedAt: DateTime.Parse(reader.GetString(8)),
                UpdatedAt: DateTime.Parse(reader.GetString(9)),
                ParseStatus: reader.IsDBNull(10) ? null : reader.GetString(10),
                DiagnosticMessage: reader.IsDBNull(11) ? null : reader.GetString(11),
                Title: reader.IsDBNull(12) ? null : reader.GetString(12),
                ChunkingSpecId: reader.FieldCount > 13 && !reader.IsDBNull(13) ? reader.GetString(13) : null,
                BookConfigJson: reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : null,
                EmbeddingStatus: reader.FieldCount > 15 && !reader.IsDBNull(15) ? reader.GetString(15) : null,
                GraphStatus: reader.FieldCount > 16 && !reader.IsDBNull(16) ? reader.GetString(16) : null,
                FileSizeBytes: reader.FieldCount > 17 && !reader.IsDBNull(17) ? reader.GetInt64(17) : 0
            );
        }
        return null;
    }

    public async Task<bool> DeleteDocumentByIdAsync(string documentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);

            await InvalidateShadowRowsAsync(conn, tx, chunkId: null, documentId: documentId, connectorId: null, ct);

            if (hasLexical)
            {
                using var cleanLex = conn.CreateCommand();
                cleanLex.Transaction = tx;
                cleanLex.CommandText = "DELETE FROM fts_chunks_lexical WHERE rowid IN (SELECT rowid FROM chunks WHERE document_id = @doc_id);";
                cleanLex.Parameters.AddWithValue("@doc_id", documentId);
                await cleanLex.ExecuteNonQueryAsync(ct);
            }

            if (await HasLegacyFtsTableAsync(conn, tx, ct))
            {
                using var cleanLegacyFts = conn.CreateCommand();
                cleanLegacyFts.Transaction = tx;
                cleanLegacyFts.CommandText = "DELETE FROM fts_chunks WHERE document_id = @doc_id;";
                cleanLegacyFts.Parameters.AddWithValue("@doc_id", documentId);
                await cleanLegacyFts.ExecuteNonQueryAsync(ct);
            }

            using var cleanCmd = conn.CreateCommand();
            cleanCmd.Transaction = tx;
            cleanCmd.CommandText = @"
                DELETE FROM chunk_vectors WHERE document_id = @doc_id;
                DELETE FROM chunks WHERE document_id = @doc_id;
                DELETE FROM documents WHERE id = @doc_id;
            ";
            cleanCmd.Parameters.AddWithValue("@doc_id", documentId);
            var affected = await cleanCmd.ExecuteNonQueryAsync(ct);

            using var bumpCmd = conn.CreateCommand();
            bumpCmd.Transaction = tx;
            bumpCmd.CommandText = @"
                UPDATE kb_manifest
                SET read_revision = read_revision + 1,
                    content_generation = content_generation + 1,
                    vector_generation = vector_generation + 1,
                    updated_at = @now
                WHERE kb_id = @id;
            ";
            bumpCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            bumpCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
            await bumpCmd.ExecuteNonQueryAsync(ct);

            tx.Commit();
            return affected > 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> PurgeConnectorDataAsync(string connectorId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);

            if (hasLexical)
            {
                using var cleanLex = conn.CreateCommand();
                cleanLex.Transaction = tx;
                cleanLex.CommandText = "DELETE FROM fts_chunks_lexical WHERE rowid IN (SELECT c.rowid FROM chunks c JOIN documents d ON d.id = c.document_id WHERE d.connector_id = @c_id);";
                cleanLex.Parameters.AddWithValue("@c_id", connectorId);
                await cleanLex.ExecuteNonQueryAsync(ct);
            }

            if (await HasLegacyFtsTableAsync(conn, tx, ct))
            {
                using var cleanLegacyFts = conn.CreateCommand();
                cleanLegacyFts.Transaction = tx;
                cleanLegacyFts.CommandText = "DELETE FROM fts_chunks WHERE document_id IN (SELECT id FROM documents WHERE connector_id = @c_id);";
                cleanLegacyFts.Parameters.AddWithValue("@c_id", connectorId);
                await cleanLegacyFts.ExecuteNonQueryAsync(ct);
            }

            using var cleanCmd = conn.CreateCommand();
            cleanCmd.Transaction = tx;
            cleanCmd.CommandText = @"
                DELETE FROM chunk_vectors WHERE document_id IN (SELECT id FROM documents WHERE connector_id = @c_id);
                DELETE FROM chunks WHERE document_id IN (SELECT id FROM documents WHERE connector_id = @c_id);
                DELETE FROM documents WHERE connector_id = @c_id;
            ";
            cleanCmd.Parameters.AddWithValue("@c_id", connectorId);
            await InvalidateShadowRowsAsync(conn, tx, chunkId: null, documentId: null, connectorId: connectorId, ct);
            var affected = await cleanCmd.ExecuteNonQueryAsync(ct);

            // 递增知识库版本代次与写入代次栅栏
            using var bumpCmd = conn.CreateCommand();
            bumpCmd.Transaction = tx;
            bumpCmd.CommandText = @"
                UPDATE kb_manifest
                SET read_revision = read_revision + 1,
                    index_epoch = index_epoch + 1,
                    content_generation = content_generation + 1,
                    vector_generation = vector_generation + 1,
                    updated_at = @now
                WHERE kb_id = @id;
            ";
            bumpCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            bumpCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
            await bumpCmd.ExecuteNonQueryAsync(ct);

            tx.Commit();
            return affected;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<(int DocumentCount, int ChunkCount)> GetConnectorStatsAsync(string connectorId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT 
                (SELECT COUNT(1) FROM documents WHERE connector_id = @c_id) AS doc_count,
                (SELECT COUNT(1) FROM chunks WHERE document_id IN (SELECT id FROM documents WHERE connector_id = @c_id)) AS chunk_count;
        ";
        cmd.Parameters.AddWithValue("@c_id", connectorId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var docCount = reader.GetInt32(0);
            var chunkCount = reader.GetInt32(1);
            return (docCount, chunkCount);
        }
        return (0, 0);
    }

    /// <summary>
    /// 获取当前知识库所有连接器与其下文档的路径树信息
    /// </summary>
    public async Task<IReadOnlyList<SourcePathInfo>> GetPathsAsync(
        IReadOnlyList<ConnectorDefinition> connectors,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var result = new List<SourcePathInfo>();
        using var conn = CreateConnection();
        await conn.OpenAsync(ct);

        var processedConnIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var connector in connectors.Where(c => c.Enabled))
        {
            processedConnIds.Add(connector.Id);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_key, locator FROM documents WHERE connector_id = @connId";
            cmd.Parameters.AddWithValue("@connId", connector.Id);

            var foldersSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var sourceKey = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(sourceKey))
                {
                    var parts = sourceKey.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var current = "";
                    for (int p = 0; p < parts.Length - 1; p++)
                    {
                        current = string.IsNullOrEmpty(current) ? parts[p] : current + "/" + parts[p];
                        foldersSet.Add(current);
                    }
                }
            }

            var displayName = Path.GetFileName(connector.TargetPath.TrimEnd('/', '\\'));
            if (string.IsNullOrWhiteSpace(displayName)) displayName = connector.TargetPath;

            result.Add(new SourcePathInfo
            {
                Name = displayName,
                RootPath = connector.TargetPath,
                Folders = foldersSet.OrderBy(x => x).ToList()
            });
        }

        // 补充 documents 表中存在但未在 connectors 清单中的连接器数据（若有历史遗留）
        using (var extraCmd = conn.CreateCommand())
        {
            extraCmd.CommandText = "SELECT DISTINCT connector_id FROM documents";
            using var extraReader = await extraCmd.ExecuteReaderAsync(ct);
            var otherConnIds = new List<string>();
            while (await extraReader.ReadAsync(ct))
            {
                var cId = extraReader.GetString(0);
                if (!processedConnIds.Contains(cId))
                {
                    otherConnIds.Add(cId);
                }
            }

            foreach (var otherId in otherConnIds)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT source_key, locator FROM documents WHERE connector_id = @connId";
                cmd.Parameters.AddWithValue("@connId", otherId);
                var foldersSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string? sampleLocator = null;
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var sourceKey = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (sampleLocator == null && !reader.IsDBNull(1)) sampleLocator = reader.GetString(1);
                    if (!string.IsNullOrWhiteSpace(sourceKey))
                    {
                        var parts = sourceKey.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                        var current = "";
                        for (int p = 0; p < parts.Length - 1; p++)
                        {
                            current = string.IsNullOrEmpty(current) ? parts[p] : current + "/" + parts[p];
                            foldersSet.Add(current);
                        }
                    }
                }

                result.Add(new SourcePathInfo
                {
                    Name = otherId,
                    RootPath = sampleLocator != null ? (Path.GetDirectoryName(sampleLocator) ?? otherId) : otherId,
                    Folders = foldersSet.OrderBy(x => x).ToList()
                });
            }
        }

        return result;
    }

    public async Task<KnowledgeBaseDocumentRecord> CreateDocumentAsync(
        string connectorId,
        string sourceKey,
        string? title,
        string content,
        ChunkingSpec? chunkingSpec = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);
            var now = DateTime.UtcNow.ToString("O");
            var docId = Guid.NewGuid().ToString("N");
            var docKey = string.IsNullOrWhiteSpace(sourceKey) ? (string.IsNullOrWhiteSpace(title) ? $"doc_{docId[..8]}.md" : title) : sourceKey;

            // 1. 插入文档记录
            using (var insertDoc = conn.CreateCommand())
            {
                insertDoc.Transaction = tx;
                insertDoc.CommandText = @"
                    INSERT INTO documents (
                        id, connector_id, source_key, locator, content_hash, title,
                        document_version, created_at, updated_at
                    ) VALUES (
                        @id, @c_id, @s_key, @locator, @hash, @title,
                        1, @now, @now
                    );
                ";
                insertDoc.Parameters.AddWithValue("@id", docId);
                insertDoc.Parameters.AddWithValue("@c_id", connectorId);
                insertDoc.Parameters.AddWithValue("@s_key", docKey);
                insertDoc.Parameters.AddWithValue("@locator", $"manual://{connectorId}/{docId}");
                insertDoc.Parameters.AddWithValue("@hash", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))));
                insertDoc.Parameters.AddWithValue("@now", now);
                insertDoc.Parameters.AddWithValue("@title", (object?)title ?? DBNull.Value);
                await insertDoc.ExecuteNonQueryAsync(ct);
            }

            // 2. 自适应分块解析与分块生成，提取行号与标题路径
            var rawLines = content.Replace("\r\n", "\n").Split('\n');
            string? currentHeading = null;
            var chunkList = new List<(string Text, int StartLine, int EndLine, string? HeadingPath)>();

            var currentChunkBuilder = new System.Text.StringBuilder();
            int chunkStartLine = 1;

            // 根据知识库 ChunkingSpec 自适应参数进行切分
            int maxChars = chunkingSpec != null ? Math.Max(128, chunkingSpec.MaxTokens * 2) : 600;
            int minChars = chunkingSpec != null ? Math.Min(30, chunkingSpec.MinTokens) : 0;
            bool preserveCode = chunkingSpec?.PreserveCodeBlocks ?? true;
            bool insideCodeFence = false;

            for (int lineIdx = 0; lineIdx < rawLines.Length; lineIdx++)
            {
                var line = rawLines[lineIdx];
                int lineNum = lineIdx + 1;

                if (preserveCode && line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    insideCodeFence = !insideCodeFence;
                }

                if (!insideCodeFence && line.TrimStart().StartsWith('#'))
                {
                    currentHeading = line.TrimStart('#', ' ').Trim();
                }

                if (currentChunkBuilder.Length == 0)
                {
                    chunkStartLine = lineNum;
                }

                currentChunkBuilder.AppendLine(line);

                bool isSplitBoundary = !insideCodeFence && (
                    (string.IsNullOrWhiteSpace(line) && currentChunkBuilder.Length >= minChars) ||
                    currentChunkBuilder.Length >= maxChars
                );

                if (isSplitBoundary)
                {
                    var chunkText = currentChunkBuilder.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(chunkText))
                    {
                        chunkList.Add((chunkText, chunkStartLine, lineNum, currentHeading));
                    }
                    currentChunkBuilder.Clear();
                }
            }

            if (currentChunkBuilder.Length > 0)
            {
                var chunkText = currentChunkBuilder.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(chunkText))
                {
                    chunkList.Add((chunkText, chunkStartLine, rawLines.Length, currentHeading));
                }
            }

            if (chunkList.Count == 0 && !string.IsNullOrWhiteSpace(content))
            {
                chunkList.Add((content.Trim(), 1, rawLines.Length, title));
            }

            int ordinal = 1;
            foreach (var (chunkText, sLine, eLine, hPath) in chunkList)
            {
                var chunkId = Guid.NewGuid().ToString("N");
                var (storedText, storedBlob) = ChunkTextCodec.Encode(chunkText);
                long chunkRowId;
                using (var insertChunk = conn.CreateCommand())
                {
                    insertChunk.Transaction = tx;
                    insertChunk.CommandText = @"
                        INSERT INTO chunks (id, document_id, document_version, ordinal, text, text_blob, token_count, enabled, start_line, end_line, heading_path)
                        VALUES (@id, @doc_id, 1, @ord, @text, @text_blob, @tokens, 1, @s_line, @e_line, @h_path)
                        RETURNING rowid;
                    ";
                    insertChunk.Parameters.AddWithValue("@id", chunkId);
                    insertChunk.Parameters.AddWithValue("@doc_id", docId);
                    insertChunk.Parameters.AddWithValue("@ord", ordinal++);
                    insertChunk.Parameters.AddWithValue("@text", storedText);
                    insertChunk.Parameters.AddWithValue("@text_blob", (object?)storedBlob ?? DBNull.Value);
                    insertChunk.Parameters.AddWithValue("@tokens", chunkText.Length);
                    insertChunk.Parameters.AddWithValue("@s_line", sLine);
                    insertChunk.Parameters.AddWithValue("@e_line", eLine);
                    insertChunk.Parameters.AddWithValue("@h_path", (object?)hPath ?? DBNull.Value);
                    chunkRowId = Convert.ToInt64(await insertChunk.ExecuteScalarAsync(ct));
                }

                if (hasLexical)
                {
                    var docTitle = ExtractTitle(title, chunkText);
                    var heading = hPath ?? ExtractHeading(chunkText);
                    using var insertLex = conn.CreateCommand();
                    insertLex.Transaction = tx;
                    insertLex.CommandText = "INSERT INTO fts_chunks_lexical(rowid, title, heading, text) VALUES(@rowid, @title, @heading, @text);";
                    insertLex.Parameters.AddWithValue("@rowid", chunkRowId);
                    var ftsRules = TryGetCurationRules(ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Fts, docId);
                    insertLex.Parameters.AddWithValue("@title", TokenizeLexical(docTitle, ftsRules));
                    insertLex.Parameters.AddWithValue("@heading", TokenizeLexical(heading, ftsRules));
                    insertLex.Parameters.AddWithValue("@text", TokenizeLexical(chunkText, ftsRules));
                    await insertLex.ExecuteNonQueryAsync(ct);
                }
            }

            // 3. 递增版本
            using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = @"
                    UPDATE kb_manifest
                    SET read_revision = read_revision + 1,
                        content_generation = content_generation + 1,
                        updated_at = @now
                    WHERE kb_id = @id;
                ";
                bumpCmd.Parameters.AddWithValue("@now", now);
                bumpCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
                await bumpCmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();

            return new KnowledgeBaseDocumentRecord(
                Id: docId,
                ConnectorId: connectorId,
                SourceKey: docKey,
                Locator: $"manual://{connectorId}/{docId}",
                SourceRevision: null,
                ContentHash: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))),
                DocumentVersion: 1,
                ChunkCount: ordinal - 1,
                CreatedAt: DateTime.UtcNow,
                UpdatedAt: DateTime.UtcNow,
                ParseStatus: "Success",
                DiagnosticMessage: null,
                Title: title
            );
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== 切片增删改查实现 (HITL) ====================
    public async Task<(IReadOnlyList<KnowledgeBaseChunkRecord> Chunks, int TotalCount)> GetChunksAsync(
        string? documentId = null,
        int page = 1,
        int pageSize = 50,
        string? search = null,
        bool? enabledOnly = null,
        CancellationToken ct = default,
        Func<string, string, string?, bool>? authorizeDocument = null)
    {
        await InitializeAsync(ct);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var offset = (page - 1L) * pageSize;

        using var conn = CreateConnection();
        using var tx = conn.BeginTransaction(deferred: true);
        var whereClauses = new List<string>();
        if (authorizeDocument != null)
        {
            conn.CreateFunction("document_allowed", authorizeDocument);
            whereClauses.Add("document_allowed(d.connector_id, d.source_key, d.locator)");
        }
        if (!string.IsNullOrWhiteSpace(documentId))
            whereClauses.Add("c.document_id = @documentId");
        if (!string.IsNullOrWhiteSpace(search))
            whereClauses.Add("c.text LIKE @search ESCAPE '\\'");
        if (enabledOnly == true)
            whereClauses.Add("c.enabled = 1");

        var whereSql = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";

        int totalCount = 0;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            var join = authorizeDocument == null ? "" : "JOIN documents d ON d.id = c.document_id";
            countCmd.CommandText = $"SELECT COUNT(*) FROM chunks c {join} {whereSql};";
            if (!string.IsNullOrWhiteSpace(documentId)) countCmd.Parameters.AddWithValue("@documentId", documentId);
            if (!string.IsNullOrWhiteSpace(search)) countCmd.Parameters.AddWithValue("@search", $"%{EscapeLikePattern(search)}%");
            totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
        }

        var list = new List<KnowledgeBaseChunkRecord>();
        using (var queryCmd = conn.CreateCommand())
        {
            queryCmd.Transaction = tx;
            queryCmd.CommandText = $@"
                SELECT c.id, c.document_id, c.document_version, c.ordinal, c.text,
                       c.token_count, c.embedding_text,
                       (CASE WHEN v.chunk_id IS NOT NULL THEN 1 ELSE 0 END) AS has_vector,
                       c.enabled, d.source_key,
                       c.start_line, c.end_line, c.heading_path, c.text_blob
                FROM chunks c
                LEFT JOIN chunk_vectors v ON v.chunk_id = c.id
                LEFT JOIN documents d ON d.id = c.document_id
                {whereSql}
                ORDER BY c.document_id ASC, c.ordinal ASC
                LIMIT @limit OFFSET @offset;
            ";
            if (!string.IsNullOrWhiteSpace(documentId)) queryCmd.Parameters.AddWithValue("@documentId", documentId);
            if (!string.IsNullOrWhiteSpace(search)) queryCmd.Parameters.AddWithValue("@search", $"%{EscapeLikePattern(search)}%");
            queryCmd.Parameters.AddWithValue("@limit", pageSize);
            queryCmd.Parameters.AddWithValue("@offset", offset);

            using var reader = await queryCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var rawText = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                var textBlob = reader.IsDBNull(13) ? null : (byte[])reader.GetValue(13);
                list.Add(new KnowledgeBaseChunkRecord(
                    Id: reader.GetString(0),
                    DocumentId: reader.GetString(1),
                    DocumentVersion: reader.GetInt64(2),
                    Ordinal: reader.GetInt32(3),
                    Text: ChunkTextCodec.Decode(rawText, textBlob),
                    TokenCount: reader.GetInt32(5),
                    EmbeddingText: reader.IsDBNull(6) ? null : reader.GetString(6),
                    HasVector: reader.GetInt32(7) == 1,
                    Enabled: reader.GetInt32(8) == 1,
                    DocumentSourceKey: reader.IsDBNull(9) ? null : reader.GetString(9),
                    StartLine: reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                    EndLine: reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                    HeadingPath: reader.IsDBNull(12) ? null : reader.GetString(12)
                ));
            }
        }
        return (list, totalCount);
    }

    public async Task<KnowledgeBaseChunkRecord?> GetChunkByIdAsync(string chunkId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var queryCmd = conn.CreateCommand();
        queryCmd.CommandText = @"
            SELECT c.id, c.document_id, c.document_version, c.ordinal, c.text,
                   c.token_count, c.embedding_text,
                   (CASE WHEN v.chunk_id IS NOT NULL THEN 1 ELSE 0 END) AS has_vector,
                   c.enabled, d.source_key,
                   c.start_line, c.end_line, c.heading_path, c.text_blob
            FROM chunks c
            LEFT JOIN chunk_vectors v ON v.chunk_id = c.id
            LEFT JOIN documents d ON d.id = c.document_id
            WHERE c.id = @id;
        ";
        queryCmd.Parameters.AddWithValue("@id", chunkId);
        using var reader = await queryCmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var rawText = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
            var textBlob = reader.IsDBNull(13) ? null : (byte[])reader.GetValue(13);
            return new KnowledgeBaseChunkRecord(
                Id: reader.GetString(0),
                DocumentId: reader.GetString(1),
                DocumentVersion: reader.GetInt64(2),
                Ordinal: reader.GetInt32(3),
                Text: ChunkTextCodec.Decode(rawText, textBlob),
                TokenCount: reader.GetInt32(5),
                EmbeddingText: reader.IsDBNull(6) ? null : reader.GetString(6),
                HasVector: reader.GetInt32(7) == 1,
                Enabled: reader.GetInt32(8) == 1,
                DocumentSourceKey: reader.IsDBNull(9) ? null : reader.GetString(9),
                StartLine: reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                EndLine: reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                HeadingPath: reader.IsDBNull(12) ? null : reader.GetString(12)
            );
        }
        return null;
    }

    public async Task<KnowledgeBaseChunkRecord> CreateChunkAsync(
        string? documentId,
        string text,
        string? embeddingText = null,
        float[]? vector = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);
            var now = DateTime.UtcNow.ToString("O");

            // 若 documentId 为空，确保 __manual__ 虚拟文档存在
            if (string.IsNullOrWhiteSpace(documentId))
            {
                documentId = "__manual__";
                using var ensureDoc = conn.CreateCommand();
                ensureDoc.Transaction = tx;
                ensureDoc.CommandText = @"
                    INSERT INTO documents (id, connector_id, source_key, locator, content_hash, document_version, created_at, updated_at)
                    VALUES ('__manual__', '__manual__', '手动添加分段', 'manual://chunks', 'manual_seed', 1, @now, @now)
                    ON CONFLICT(connector_id, source_key) DO UPDATE SET updated_at = @now;
                ";
                ensureDoc.Parameters.AddWithValue("@now", now);
                await ensureDoc.ExecuteNonQueryAsync(ct);
            }

            // 获取下一个 ordinal
            int nextOrdinal = 1;
            using (var ordCmd = conn.CreateCommand())
            {
                ordCmd.Transaction = tx;
                ordCmd.CommandText = "SELECT COALESCE(MAX(ordinal), 0) + 1 FROM chunks WHERE document_id = @doc_id;";
                ordCmd.Parameters.AddWithValue("@doc_id", documentId);
                nextOrdinal = Convert.ToInt32(await ordCmd.ExecuteScalarAsync(ct));
            }

            var chunkId = Guid.NewGuid().ToString("N");
            var tokenCount = text.Length;

            var (storedText, storedBlob) = ChunkTextCodec.Encode(text);
            long chunkRowId;
            using (var insertChunk = conn.CreateCommand())
            {
                insertChunk.Transaction = tx;
                insertChunk.CommandText = @"
                    INSERT INTO chunks (id, document_id, document_version, ordinal, text, text_blob, token_count, embedding_text, enabled)
                    VALUES (@id, @doc_id, 1, @ordinal, @text, @text_blob, @tokens, @emb_text, 1)
                    RETURNING rowid;
                ";
                insertChunk.Parameters.AddWithValue("@id", chunkId);
                insertChunk.Parameters.AddWithValue("@doc_id", documentId);
                insertChunk.Parameters.AddWithValue("@ordinal", nextOrdinal);
                insertChunk.Parameters.AddWithValue("@text", storedText);
                insertChunk.Parameters.AddWithValue("@text_blob", (object?)storedBlob ?? DBNull.Value);
                insertChunk.Parameters.AddWithValue("@tokens", tokenCount);
                insertChunk.Parameters.AddWithValue("@emb_text", NormalizeStoredEmbeddingText(text, embeddingText));
                chunkRowId = Convert.ToInt64(await insertChunk.ExecuteScalarAsync(ct));
            }

            if (hasLexical)
            {
                var title = ExtractTitle(string.Empty, text);
                var heading = ExtractHeading(text);
                using var insertLex = conn.CreateCommand();
                insertLex.Transaction = tx;
                insertLex.CommandText = "INSERT INTO fts_chunks_lexical(rowid, title, heading, text) VALUES(@rowid, @title, @heading, @text);";
                insertLex.Parameters.AddWithValue("@rowid", chunkRowId);
                var ftsRules = TryGetCurationRules(ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Fts, documentId);
                insertLex.Parameters.AddWithValue("@title", TokenizeLexical(title, ftsRules));
                insertLex.Parameters.AddWithValue("@heading", TokenizeLexical(heading, ftsRules));
                insertLex.Parameters.AddWithValue("@text", TokenizeLexical(text, ftsRules));
                await insertLex.ExecuteNonQueryAsync(ct);
            }

            bool hasVector = false;
            if (vector != null && vector.Length > 0)
            {
                using var insertVec = conn.CreateCommand();
                insertVec.Transaction = tx;
                insertVec.CommandText = @"
                    INSERT INTO chunk_vectors (chunk_id, document_id, vector_blob, dimension, producer_cohort)
                    VALUES (@chunk_id, @doc_id, @blob, @dim, 'manual');
                ";
                insertVec.Parameters.AddWithValue("@chunk_id", chunkId);
                insertVec.Parameters.AddWithValue("@doc_id", documentId);
                insertVec.Parameters.AddWithValue("@blob", FloatsToBytes(vector));
                insertVec.Parameters.AddWithValue("@dim", vector.Length);
                await insertVec.ExecuteNonQueryAsync(ct);
                hasVector = true;
            }

            // 更新 manifest
            using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = @"
                    UPDATE kb_manifest
                    SET read_revision = read_revision + 1,
                        content_generation = content_generation + 1,
                        vector_generation = vector_generation + 1,
                        updated_at = @now
                    WHERE kb_id = @id;
                ";
                bumpCmd.Parameters.AddWithValue("@now", now);
                bumpCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
                await bumpCmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();

            return new KnowledgeBaseChunkRecord(
                Id: chunkId,
                DocumentId: documentId,
                DocumentVersion: 1,
                Ordinal: nextOrdinal,
                Text: text,
                TokenCount: tokenCount,
                EmbeddingText: embeddingText,
                HasVector: hasVector,
                Enabled: true,
                DocumentSourceKey: documentId == "__manual__" ? "手动添加分段" : null
            );
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<KnowledgeBaseChunkRecord?> UpdateChunkAtomicAsync(
        string chunkId,
        string newText,
        string? embeddingText = null,
        float[]? newVector = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);
            var now = DateTime.UtcNow.ToString("O");

            // 查询原切片记录
            string docId;
            long docVer;
            int ordinal;
            bool enabled;
            using (var qCmd = conn.CreateCommand())
            {
                qCmd.Transaction = tx;
                qCmd.CommandText = "SELECT document_id, document_version, ordinal, enabled FROM chunks WHERE id = @id;";
                qCmd.Parameters.AddWithValue("@id", chunkId);
                using var r = await qCmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return null;
                docId = r.GetString(0);
                docVer = r.GetInt64(1);
                ordinal = r.GetInt32(2);
                enabled = r.GetInt32(3) == 1;
            }

            await InvalidateShadowRowsAsync(conn, tx, chunkId: chunkId, documentId: null, connectorId: null, ct);

            var tokenCount = newText.Length;

            // 1. 更新 chunks
            long chunkRowId;
            using (var uCmd = conn.CreateCommand())
            {
                var (storedText, storedBlob) = ChunkTextCodec.Encode(newText);
                uCmd.Transaction = tx;
                uCmd.CommandText = @"
                    UPDATE chunks
                    SET text = @text,
                        text_blob = @text_blob,
                        token_count = @tokens,
                        embedding_text = @emb_text
                    WHERE id = @id
                    RETURNING rowid;
                ";
                uCmd.Parameters.AddWithValue("@text", storedText);
                uCmd.Parameters.AddWithValue("@text_blob", (object?)storedBlob ?? DBNull.Value);
                uCmd.Parameters.AddWithValue("@tokens", tokenCount);
                uCmd.Parameters.AddWithValue("@emb_text", NormalizeStoredEmbeddingText(newText, embeddingText));
                uCmd.Parameters.AddWithValue("@id", chunkId);
                chunkRowId = Convert.ToInt64(await uCmd.ExecuteScalarAsync(ct));
            }

            // 2. 更新词法 FTS（已停写冗余 fts_chunks，仅保留清理以兼容旧库）
            if (await HasLegacyFtsTableAsync(conn, tx, ct))
            {
                using var cleanFts = conn.CreateCommand();
                cleanFts.Transaction = tx;
                cleanFts.CommandText = "DELETE FROM fts_chunks WHERE chunk_id = @id;";
                cleanFts.Parameters.AddWithValue("@id", chunkId);
                await cleanFts.ExecuteNonQueryAsync(ct);
            }

            if (hasLexical)
            {
                var title = ExtractTitle(string.Empty, newText);
                var heading = ExtractHeading(newText);
                using var cleanLex = conn.CreateCommand();
                cleanLex.Transaction = tx;
                cleanLex.CommandText = @"
                    DELETE FROM fts_chunks_lexical WHERE rowid = @rowid;
                    INSERT INTO fts_chunks_lexical (rowid, title, heading, text) VALUES (@rowid, @title, @heading, @text);
                ";
                cleanLex.Parameters.AddWithValue("@rowid", chunkRowId);
                var ftsRules = TryGetCurationRules(ReferenceRAG.Infrastructure.Features.Graph.Curation.CurationChannel.Fts, docId);
                cleanLex.Parameters.AddWithValue("@title", TokenizeLexical(title, ftsRules));
                cleanLex.Parameters.AddWithValue("@heading", TokenizeLexical(heading, ftsRules));
                cleanLex.Parameters.AddWithValue("@text", TokenizeLexical(newText, ftsRules));
                await cleanLex.ExecuteNonQueryAsync(ct);
            }

            // 3. 更新向量
            bool hasVector = false;
            if (newVector != null && newVector.Length > 0)
            {
                using var upsertVec = conn.CreateCommand();
                upsertVec.Transaction = tx;
                upsertVec.CommandText = @"
                    INSERT INTO chunk_vectors (chunk_id, document_id, vector_blob, dimension, producer_cohort)
                    VALUES (@chunk_id, @doc_id, @blob, @dim, 'hitl_edit')
                    ON CONFLICT(chunk_id) DO UPDATE SET
                        vector_blob = excluded.vector_blob,
                        dimension = excluded.dimension,
                        producer_cohort = excluded.producer_cohort;
                ";
                upsertVec.Parameters.AddWithValue("@chunk_id", chunkId);
                upsertVec.Parameters.AddWithValue("@doc_id", docId);
                upsertVec.Parameters.AddWithValue("@blob", FloatsToBytes(newVector));
                upsertVec.Parameters.AddWithValue("@dim", newVector.Length);
                await upsertVec.ExecuteNonQueryAsync(ct);
                hasVector = true;
            }
            else
            {
                // 检查是否已有向量
                using var checkVec = conn.CreateCommand();
                checkVec.Transaction = tx;
                checkVec.CommandText = "SELECT COUNT(*) FROM chunk_vectors WHERE chunk_id = @id;";
                checkVec.Parameters.AddWithValue("@id", chunkId);
                hasVector = Convert.ToInt64(await checkVec.ExecuteScalarAsync(ct)) > 0;
            }

            // 4. 更新 manifest 与 documents
            using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = @"
                    UPDATE kb_manifest
                    SET read_revision = read_revision + 1,
                        content_generation = content_generation + 1,
                        vector_generation = vector_generation + 1,
                        updated_at = @now
                    WHERE kb_id = @id;
                    UPDATE documents SET updated_at = @now WHERE id = @doc_id;
                ";
                bumpCmd.Parameters.AddWithValue("@now", now);
                bumpCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
                bumpCmd.Parameters.AddWithValue("@doc_id", docId);
                await bumpCmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();

            return new KnowledgeBaseChunkRecord(
                Id: chunkId,
                DocumentId: docId,
                DocumentVersion: docVer,
                Ordinal: ordinal,
                Text: newText,
                TokenCount: tokenCount,
                EmbeddingText: embeddingText,
                HasVector: hasVector,
                Enabled: enabled,
                DocumentSourceKey: null
            );
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> ToggleChunkAsync(string chunkId, bool enabled, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE chunks SET enabled = @enabled WHERE id = @id;
                UPDATE kb_manifest SET read_revision = read_revision + 1, updated_at = @now WHERE kb_id = @kbId;
            ";
            cmd.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", chunkId);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@kbId", KnowledgeBaseId);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            await InvalidateShadowRowsAsync(conn, tx: null, chunkId: chunkId, documentId: null, connectorId: null, ct);
            return affected > 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> DeleteChunkByIdAsync(string chunkId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            var hasLexical = await HasLexicalIndexAsync(conn, tx, ct);

            await InvalidateShadowRowsAsync(conn, tx, chunkId: chunkId, documentId: null, connectorId: null, ct);

            if (hasLexical)
            {
                using var cleanLex = conn.CreateCommand();
                cleanLex.Transaction = tx;
                cleanLex.CommandText = "DELETE FROM fts_chunks_lexical WHERE rowid = (SELECT rowid FROM chunks WHERE id = @id);";
                cleanLex.Parameters.AddWithValue("@id", chunkId);
                await cleanLex.ExecuteNonQueryAsync(ct);
            }

            if (await HasLegacyFtsTableAsync(conn, tx, ct))
            {
                using var cleanLegacyFts = conn.CreateCommand();
                cleanLegacyFts.Transaction = tx;
                cleanLegacyFts.CommandText = "DELETE FROM fts_chunks WHERE chunk_id = @id;";
                cleanLegacyFts.Parameters.AddWithValue("@id", chunkId);
                await cleanLegacyFts.ExecuteNonQueryAsync(ct);
            }

            using var cleanCmd = conn.CreateCommand();
            cleanCmd.Transaction = tx;
            cleanCmd.CommandText = @"
                DELETE FROM chunk_vectors WHERE chunk_id = @id;
                DELETE FROM chunks WHERE id = @id;
            ";
            cleanCmd.Parameters.AddWithValue("@id", chunkId);
            var affected = await cleanCmd.ExecuteNonQueryAsync(ct);

            using var bumpCmd = conn.CreateCommand();
            bumpCmd.Transaction = tx;
            bumpCmd.CommandText = @"
                UPDATE kb_manifest
                SET read_revision = read_revision + 1,
                    content_generation = content_generation + 1,
                    vector_generation = vector_generation + 1,
                    updated_at = @now
                WHERE kb_id = @kb_id;
            ";
            bumpCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            bumpCmd.Parameters.AddWithValue("@kb_id", KnowledgeBaseId);
            await bumpCmd.ExecuteNonQueryAsync(ct);

            tx.Commit();
            return affected > 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// 蓝绿影子重构索引：读路径全程服务旧代；影子表按 chunk_id + source_version 续跑；
    /// 运行期写路径自动失效影子行（脏标记），切换前在写栅栏内追平脏切片后单事务换表；
    /// 保留上一代 chunk_vectors_old 供回滚；SIMD 池提交后惰性按代次刷新。
    /// </summary>
    public async Task<ShadowReindexResult> ExecuteShadowModelReindexAsync(
        Func<IReadOnlyList<string>, Task<IReadOnlyList<float[]>>> vectorProvider,
        string newSpecHash,
        int newDimension,
        IProgress<ShadowReindexProgress>? progress = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);

        const int batchSize = 32;
        int totalChunks;
        int resumedChunks;
        var pending = new List<(string ChunkId, string DocumentId, string Text, long DocVersion)>();

        // 1. 准备影子表：崩溃残留且 cohort/维度完全匹配时续跑，否则重建
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            var reusable = false;
            if (await ShadowTableExistsAsync(conn, null, ct))
            {
                using var matchCmd = conn.CreateCommand();
                matchCmd.CommandText = @"
                    SELECT COUNT(1) FROM chunk_vectors_shadow
                    WHERE producer_cohort IS NOT @cohort
                       OR (@dim > 0 AND dimension != @dim);
                ";
                matchCmd.Parameters.AddWithValue("@cohort", newSpecHash);
                matchCmd.Parameters.AddWithValue("@dim", newDimension);
                reusable = Convert.ToInt64(await matchCmd.ExecuteScalarAsync(ct)) == 0;
            }

            using var prepCmd = conn.CreateCommand();
            if (reusable)
            {
                _logger?.LogInformation("[SqliteKnowledgeBaseStore] 检测到匹配的影子表残留，启用断点续跑: {KbId} (Spec={Spec})", KnowledgeBaseId, newSpecHash);
            }
            else
            {
                prepCmd.CommandText = @"
                    DROP TABLE IF EXISTS chunk_vectors_shadow;
                    CREATE TABLE chunk_vectors_shadow (
                        chunk_id TEXT PRIMARY KEY,
                        document_id TEXT NOT NULL,
                        dimension INTEGER NOT NULL,
                        vector_blob BLOB NOT NULL,
                        producer_cohort TEXT,
                        source_version INTEGER NOT NULL DEFAULT 0,
                        created_at TEXT NOT NULL,
                        FOREIGN KEY(document_id) REFERENCES documents(id) ON DELETE CASCADE
                    );
                    CREATE INDEX idx_chunk_vectors_shadow_doc ON chunk_vectors_shadow(document_id);
                ";
                await prepCmd.ExecuteNonQueryAsync(ct);
            }

            using var totalCmd = conn.CreateCommand();
            totalCmd.CommandText = "SELECT COUNT(1) FROM chunks WHERE enabled = 1;";
            totalChunks = Convert.ToInt32(await totalCmd.ExecuteScalarAsync(ct));

            pending = await QueryShadowPendingChunksAsync(conn, null, ct);
            resumedChunks = totalChunks - pending.Count;
        }
        finally
        {
            _writeGate.Release();
        }

        // 2. 分批编码待处理切片并写入影子表（批间允许并发读写）
        var processed = resumedChunks;
        progress?.Report(new ShadowReindexProgress(processed, totalChunks));
        for (int i = 0; i < pending.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = pending.Skip(i).Take(batchSize).ToList();
            var vectors = await vectorProvider(batch.Select(b => b.Text).ToList());
            ValidateVectorBatch(vectors, batch.Count, newDimension);
            await UpsertShadowBatchAsync(batch, vectors, newSpecHash, ct);
            processed += batch.Count;
            progress?.Report(new ShadowReindexProgress(processed, totalChunks));
        }

        // 3. 追平运行期脏写入 → 写栅栏内原子换表（线性化切换点）
        progress?.Report(new ShadowReindexProgress(totalChunks, totalChunks));
        const int maxCatchUpRounds = 64;
        long newVectorGen = 1;
        for (int round = 0; ; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (round >= maxCatchUpRounds)
            {
                throw new InvalidOperationException("影子索引追平未收敛：入库写入速率持续高于编码速率，请在低峰期重试重构。");
            }

            List<(string ChunkId, string DocumentId, string Text, long DocVersion)> dirty;
            await _writeGate.WaitAsync(ct);
            try
            {
                using var conn = CreateConnection();
                dirty = await QueryShadowPendingChunksAsync(conn, null, ct);
                if (dirty.Count == 0)
                {
                    newVectorGen = await SwapShadowTableAsync(conn, newSpecHash, ct);
                    break;
                }
            }
            finally
            {
                _writeGate.Release();
            }

            for (int i = 0; i < dirty.Count; i += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var batch = dirty.Skip(i).Take(batchSize).ToList();
                var vectors = await vectorProvider(batch.Select(b => b.Text).ToList());
                ValidateVectorBatch(vectors, batch.Count, newDimension);
                await UpsertShadowBatchAsync(batch, vectors, newSpecHash, ct);
            }
        }

        return new ShadowReindexResult(totalChunks, totalChunks, newVectorGen, resumedChunks);
    }

    /// <summary>
    /// 每批切前验收：数量对齐 + 维度一致 + 有限值 + 非零（拒绝模拟/兜底假向量写入）。
    /// </summary>
    private static void ValidateVectorBatch(IReadOnlyList<float[]> vectors, int expectedCount, int expectedDimension)
    {
        if (vectors.Count != expectedCount)
        {
            throw new InvalidOperationException($"影子索引生成异常: 期望 {expectedCount} 个向量，实际返回 {vectors.Count} 个。");
        }

        for (int i = 0; i < vectors.Count; i++)
        {
            var vec = vectors[i];
            if (expectedDimension > 0 && vec.Length != expectedDimension)
            {
                throw new InvalidOperationException($"影子索引维度门禁失败: 第 {i} 个向量维度 {vec.Length} != 目标规格维度 {expectedDimension}。拒绝切换，请检查目标模型是否就绪。");
            }

            var norm = 0.0;
            for (int j = 0; j < vec.Length; j++)
            {
                if (!float.IsFinite(vec[j]))
                {
                    throw new InvalidOperationException($"影子索引数值门禁失败: 第 {i} 个向量含 NaN/Infinity。拒绝切换。");
                }
                norm += (double)vec[j] * vec[j];
            }
            if (norm <= 1e-12)
            {
                throw new InvalidOperationException($"影子索引零向量门禁失败: 第 {i} 个向量为全零（模型未就绪或兜底假向量）。拒绝切换。");
            }
        }
    }

    private static async Task<List<(string ChunkId, string DocumentId, string Text, long DocVersion)>> QueryShadowPendingChunksAsync(
        SqliteConnection conn, SqliteTransaction? tx, CancellationToken ct)
    {
        var list = new List<(string, string, string, long)>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT c.id, c.document_id, c.embedding_text, c.document_version, c.text, c.text_blob
            FROM chunks c
            LEFT JOIN chunk_vectors_shadow s
                ON s.chunk_id = c.id AND s.source_version = c.document_version
            WHERE c.enabled = 1 AND s.chunk_id IS NULL
            ORDER BY c.ordinal ASC;
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var text = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (string.IsNullOrWhiteSpace(text))
                text = ChunkTextCodec.Decode(reader.GetString(4), reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5));
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException($"切片 {reader.GetString(0)} 缺少有效向量输入，已停止索引切换。");
            list.Add((reader.GetString(0), reader.GetString(1), text, reader.GetInt64(3)));
        }
        return list;
    }

    private async Task UpsertShadowBatchAsync(
        List<(string ChunkId, string DocumentId, string Text, long DocVersion)> batch,
        IReadOnlyList<float[]> vectors,
        string specHash,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow.ToString("O");
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = @"
                INSERT INTO chunk_vectors_shadow (chunk_id, document_id, dimension, vector_blob, producer_cohort, source_version, created_at)
                VALUES (@chunk_id, @doc_id, @dimension, @vector_blob, @cohort, @source_version, @created_at)
                ON CONFLICT(chunk_id) DO UPDATE SET
                    document_id = excluded.document_id,
                    dimension = excluded.dimension,
                    vector_blob = excluded.vector_blob,
                    producer_cohort = excluded.producer_cohort,
                    source_version = excluded.source_version,
                    created_at = excluded.created_at;
            ";
            var pChunkId = insertCmd.Parameters.Add("@chunk_id", SqliteType.Text);
            var pDocId = insertCmd.Parameters.Add("@doc_id", SqliteType.Text);
            var pDim = insertCmd.Parameters.Add("@dimension", SqliteType.Integer);
            var pBlob = insertCmd.Parameters.Add("@vector_blob", SqliteType.Blob);
            var pCohort = insertCmd.Parameters.Add("@cohort", SqliteType.Text);
            var pVersion = insertCmd.Parameters.Add("@source_version", SqliteType.Integer);
            var pCreated = insertCmd.Parameters.Add("@created_at", SqliteType.Text);

            for (int j = 0; j < batch.Count; j++)
            {
                var vec = vectors[j];
                pChunkId.Value = batch[j].ChunkId;
                pDocId.Value = batch[j].DocumentId;
                pDim.Value = vec.Length;
                pBlob.Value = MemoryMarshal.Cast<float, byte>(vec.AsSpan()).ToArray();
                pCohort.Value = specHash;
                pVersion.Value = batch[j].DocVersion;
                pCreated.Value = now;
                await insertCmd.ExecuteNonQueryAsync(ct);
            }
            tx.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // 与向量表切换同一事务提交，避免书架沿用上一代的处理状态。诊断列也承载解析和图谱消息。
    private static async Task RefreshBookEmbeddingStatusAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct, bool historical = false)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('chunk_vectors') WHERE name = 'source_version';";
        var versionMatch = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0
            ? "AND (v.source_version = 0 OR v.source_version = c.document_version)"
            : "";
        var filter = historical ? "b.embedding_status IN ('Pending', 'Failed', 'Degraded')" : "b.embedding_status IS NOT NULL";
        var complete = historical
            ? "HAVING COUNT(c.id) > 0 AND COUNT(c.id) = COUNT(v.chunk_id) AND MIN(v.created_at) > b.updated_at AND MIN(v.source_version = c.document_version) = 1"
            : "";
        cmd.CommandText = $@"
            UPDATE documents AS d
            SET embedding_status = CASE
                    WHEN coverage.total = 0 THEN 'None'
                    WHEN coverage.embedded = coverage.total THEN 'Ready'
                    WHEN coverage.embedded > 0 THEN 'Degraded'
                    ELSE 'Pending' END,
                diagnostic_message = CASE
                    WHEN d.diagnostic_message LIKE '向量化失败:%'
                      OR d.diagnostic_message = '未配置可用模型路由器或适配器解析器' THEN NULL
                    ELSE d.diagnostic_message END
            FROM (
                SELECT b.id, COUNT(c.id) AS total, COUNT(v.chunk_id) AS embedded
                FROM documents b
                LEFT JOIN chunks c ON c.document_id = b.id AND c.enabled = 1
                LEFT JOIN chunk_vectors v ON v.chunk_id = c.id AND v.document_id = b.id {versionMatch}
                WHERE {filter}
                GROUP BY b.id
                {complete}
            ) AS coverage
            WHERE d.id = coverage.id;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// 写栅栏内单事务换表：保留上一代 chunk_vectors_old，记录 previous_spec_hash，
    /// 提交后仅失效内存池（读路径按 vectorGeneration 惰性重载，不在事务外做致命操作）。
    /// </summary>
    private async Task<long> SwapShadowTableAsync(SqliteConnection conn, string newSpecHash, CancellationToken ct)
    {
        using var tx = conn.BeginTransaction();
        using var swapCmd = conn.CreateCommand();
        swapCmd.Transaction = tx;
        swapCmd.CommandText = @"
            DROP TABLE IF EXISTS chunk_vectors_old;
            ALTER TABLE chunk_vectors RENAME TO chunk_vectors_old;
            ALTER TABLE chunk_vectors_shadow RENAME TO chunk_vectors;
            DROP INDEX IF EXISTS idx_chunk_vectors_doc;
            DROP INDEX IF EXISTS idx_chunk_vectors_shadow_doc;
            CREATE INDEX idx_chunk_vectors_doc ON chunk_vectors(document_id);

            UPDATE kb_manifest
            SET index_epoch = index_epoch + 1,
                vector_generation = vector_generation + 1,
                read_revision = read_revision + 1,
                previous_spec_hash = active_spec_hash,
                active_spec_hash = @specHash,
                target_spec_hash = @specHash,
                active_vector_count = (SELECT COUNT(1) FROM chunk_vectors),
                updated_at = @now
            WHERE kb_id = @id;

            SELECT vector_generation FROM kb_manifest WHERE kb_id = @id;
        ";
        swapCmd.Parameters.AddWithValue("@specHash", newSpecHash);
        swapCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        swapCmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
        var scalar = await swapCmd.ExecuteScalarAsync(ct);
        var newVectorGen = scalar != null && scalar != DBNull.Value ? Convert.ToInt64(scalar) : 1;
        await RefreshBookEmbeddingStatusAsync(conn, tx, ct);
        tx.Commit();

        InMemoryTensorProjectionPool.GetOrCreate(KnowledgeBaseId).Invalidate();
        _logger?.LogInformation("[SqliteKnowledgeBaseStore] 影子表原子切换完成: {KbId} → Generation {Gen} (Spec={Spec})，上一代已保留供回滚", KnowledgeBaseId, newVectorGen, newSpecHash);
        return newVectorGen;
    }

    private static async Task<bool> ShadowTableExistsAsync(SqliteConnection conn, SqliteTransaction? tx, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='chunk_vectors_shadow';";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    /// <summary>
    /// 影子一致性维护（双写脏标记）：写路径变更切片后删除对应影子行，
    /// 缺失的影子行即「待目标模型重编码」，由切换前追平循环收敛。
    /// 影子表不存在（无重构运行）时零开销直通。
    /// </summary>
    private static async Task InvalidateShadowRowsAsync(
        SqliteConnection conn, SqliteTransaction? tx,
        string? chunkId, string? documentId, string? connectorId,
        CancellationToken ct)
    {
        if (!await ShadowTableExistsAsync(conn, tx, ct)) return;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (chunkId != null)
        {
            cmd.CommandText = "DELETE FROM chunk_vectors_shadow WHERE chunk_id = @id;";
            cmd.Parameters.AddWithValue("@id", chunkId);
        }
        else if (documentId != null)
        {
            cmd.CommandText = "DELETE FROM chunk_vectors_shadow WHERE document_id = @id;";
            cmd.Parameters.AddWithValue("@id", documentId);
        }
        else
        {
            cmd.CommandText = "DELETE FROM chunk_vectors_shadow WHERE document_id IN (SELECT id FROM documents WHERE connector_id = @id);";
            cmd.Parameters.AddWithValue("@id", connectorId!);
        }
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DropShadowVectorTableAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE IF EXISTS chunk_vectors_shadow;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string?> RollbackVectorGenerationAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using (var existCmd = conn.CreateCommand())
            {
                existCmd.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='chunk_vectors_old';";
                if (Convert.ToInt64(await existCmd.ExecuteScalarAsync(ct)) == 0) return null;
            }

            var manifest = await GetManifestInternalAsync(conn, null, ct);
            var previousSpec = manifest.PreviousEmbeddingSpecHash;
            if (string.IsNullOrEmpty(previousSpec))
            {
                using var cohortCmd = conn.CreateCommand();
                cohortCmd.CommandText = @"
                    SELECT producer_cohort FROM chunk_vectors_old
                    WHERE producer_cohort IS NOT NULL AND producer_cohort NOT IN ('manual', 'hitl_edit')
                    LIMIT 1;
                ";
                previousSpec = (string?)await cohortCmd.ExecuteScalarAsync(ct);
            }
            if (string.IsNullOrEmpty(previousSpec)) previousSpec = "spec_lexical_only";

            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                DROP TABLE IF EXISTS chunk_vectors;
                ALTER TABLE chunk_vectors_old RENAME TO chunk_vectors;
                DROP TABLE IF EXISTS chunk_vectors_shadow;
                CREATE INDEX IF NOT EXISTS idx_chunk_vectors_doc ON chunk_vectors(document_id);

                UPDATE kb_manifest
                SET index_epoch = index_epoch + 1,
                    vector_generation = vector_generation + 1,
                    read_revision = read_revision + 1,
                    active_spec_hash = @prev,
                    target_spec_hash = @prev,
                    previous_spec_hash = NULL,
                    active_vector_count = (SELECT COUNT(1) FROM chunk_vectors),
                    updated_at = @now
                WHERE kb_id = @id;
            ";
            cmd.Parameters.AddWithValue("@prev", previousSpec);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
            await cmd.ExecuteNonQueryAsync(ct);
            await RefreshBookEmbeddingStatusAsync(conn, tx, ct);
            tx.Commit();

            InMemoryTensorProjectionPool.GetOrCreate(KnowledgeBaseId).Invalidate();
            _logger?.LogInformation("[SqliteKnowledgeBaseStore] 向量代次回滚完成: {KbId} → Spec {Spec}", KnowledgeBaseId, previousSpec);
            return previousSpec;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<VectorGenerationInfo> GetVectorGenerationInfoAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);

        var manifest = await GetManifestInternalAsync(conn, null, ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT
                (SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='chunk_vectors_old'),
                (SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='chunk_vectors_shadow'),
                (SELECT COUNT(1) FROM chunk_vectors);
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var hasOld = reader.GetInt64(0) > 0;
        var hasShadow = reader.GetInt64(1) > 0;
        var activeCount = reader.GetInt32(2);
        await reader.CloseAsync();

        var shadowRows = 0;
        if (hasShadow)
        {
            using var shadowCmd = conn.CreateCommand();
            shadowCmd.CommandText = "SELECT COUNT(1) FROM chunk_vectors_shadow;";
            shadowRows = Convert.ToInt32(await shadowCmd.ExecuteScalarAsync(ct));
        }

        return new VectorGenerationInfo(
            ActiveSpecId: manifest.ActiveEmbeddingSpecHash,
            PreviousSpecId: hasOld ? manifest.PreviousEmbeddingSpecHash : null,
            CanRollback: hasOld,
            ActiveVectorCount: activeCount,
            ShadowExists: hasShadow,
            ShadowRowCount: shadowRows);
    }

    public async Task<EntityExtractionStatusInfo> GetEntityExtractionStatusAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();

        long contentGen = 0;
        long entityGen = 0;
        using (var m = conn.CreateCommand())
        {
            m.CommandText = "SELECT content_generation, entity_generation FROM kb_manifest WHERE kb_id = @id;";
            m.Parameters.AddWithValue("@id", KnowledgeBaseId);
            using var r = await m.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                contentGen = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                entityGen = r.IsDBNull(1) ? 0 : r.GetInt64(1);
            }
        }

        int docCount = 0;
        int entityNodeCount = 0;
        long estimatedTokens = 0;
        using (var c = conn.CreateCommand())
        {
            c.CommandText = @"
                SELECT
                    (SELECT COUNT(1) FROM documents),
                    (SELECT COUNT(1) FROM graph_nodes WHERE type NOT IN ('document', 'tag', 'heading', 'external')),
                    (SELECT COALESCE(SUM(token_count), 0) FROM chunks WHERE enabled = 1);";
            using var r = await c.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                docCount = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                entityNodeCount = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                estimatedTokens = r.IsDBNull(2) ? 0 : r.GetInt64(2);
            }
        }

        var status = docCount == 0
            ? EntityExtractionStatus.Empty
            : (entityGen > 0 && entityGen >= contentGen
                ? EntityExtractionStatus.Ready
                : EntityExtractionStatus.Pending);

        return new EntityExtractionStatusInfo(status, contentGen, entityGen, docCount, entityNodeCount, estimatedTokens);
    }

    public async Task MarkEntityExtractionCompletedAsync(long contentGeneration, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE kb_manifest
                SET entity_generation = MAX(entity_generation, @gen),
                    updated_at = @now
                WHERE kb_id = @id;";
            cmd.Parameters.AddWithValue("@gen", contentGeneration);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@id", KnowledgeBaseId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<(string SourceKey, string TextContent)>> GetDocumentTextsForGraphAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT d.source_key, c.text, c.text_blob
            FROM documents d
            INNER JOIN chunks c ON c.document_id = d.id
            WHERE c.enabled = 1
              AND (d.parse_status IS NULL OR d.parse_status = '' OR d.parse_status = 'Success')
            ORDER BY d.source_key, c.ordinal;";

        var result = new List<(string SourceKey, string TextContent)>();
        string? currentKey = null;
        var sb = new System.Text.StringBuilder();

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var key = reader.GetString(0);
            var rawText = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var textBlob = reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2);
            var chunkText = ChunkTextCodec.Decode(rawText, textBlob);
            if (currentKey == null)
            {
                currentKey = key;
            }
            else if (!string.Equals(currentKey, key, StringComparison.Ordinal))
            {
                if (sb.Length > 0)
                {
                    result.Add((currentKey, sb.ToString()));
                    sb.Clear();
                }
                currentKey = key;
            }

            if (!string.IsNullOrWhiteSpace(chunkText))
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(chunkText);
            }
        }

        if (currentKey != null && sb.Length > 0)
        {
            result.Add((currentKey, sb.ToString()));
        }

        return result;
    }

    // ==================== 快速书架 / 单书扩展存储实现 ====================
    public async Task<KnowledgeBaseDocumentRecord> RegisterUploadedDocumentAsync(
        string connectorId,
        string sourceKey,
        string locator,
        string contentHash,
        long fileSizeBytes,
        string? sourceRevision = null,
        string? title = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            var now = DateTime.UtcNow;
            var nowStr = now.ToString("O");
            var finalTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(sourceKey) : title;

            string? existingId = null;
            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = "SELECT id FROM documents WHERE connector_id = @conn_id AND source_key = @key LIMIT 1;";
                checkCmd.Parameters.AddWithValue("@conn_id", connectorId);
                checkCmd.Parameters.AddWithValue("@key", sourceKey);
                existingId = (await checkCmd.ExecuteScalarAsync(ct)) as string;
            }

            var docId = existingId ?? $"doc_{Guid.NewGuid():N}"[..16];
            if (existingId == null)
            {
                using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = tx;
                insertCmd.CommandText = @"
                    INSERT INTO documents (
                        id, connector_id, source_key, locator, source_revision, content_hash,
                        document_version, parse_status, title, diagnostic_message,
                        embedding_status, graph_status, file_size_bytes, created_at, updated_at
                    ) VALUES (
                        @id, @conn_id, @key, @locator, @rev, @hash,
                        1, 'Uploaded', @title, NULL,
                        'None', 'None', @size, @now, @now
                    );";
                insertCmd.Parameters.AddWithValue("@id", docId);
                insertCmd.Parameters.AddWithValue("@conn_id", connectorId);
                insertCmd.Parameters.AddWithValue("@key", sourceKey);
                insertCmd.Parameters.AddWithValue("@locator", locator);
                insertCmd.Parameters.AddWithValue("@rev", (object?)sourceRevision ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("@hash", contentHash);
                insertCmd.Parameters.AddWithValue("@title", finalTitle);
                insertCmd.Parameters.AddWithValue("@size", fileSizeBytes);
                insertCmd.Parameters.AddWithValue("@now", nowStr);
                await insertCmd.ExecuteNonQueryAsync(ct);
            }
            else
            {
                using var updateCmd = conn.CreateCommand();
                updateCmd.Transaction = tx;
                updateCmd.CommandText = @"
                    UPDATE documents
                    SET locator = @locator,
                        source_revision = @rev,
                        content_hash = @hash,
                        title = @title,
                        parse_status = 'Uploaded',
                        diagnostic_message = NULL,
                        embedding_status = 'None',
                        graph_status = 'None',
                        file_size_bytes = @size,
                        document_version = document_version + 1,
                        updated_at = @now
                    WHERE id = @id;";
                updateCmd.Parameters.AddWithValue("@id", docId);
                updateCmd.Parameters.AddWithValue("@locator", locator);
                updateCmd.Parameters.AddWithValue("@rev", (object?)sourceRevision ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("@hash", contentHash);
                updateCmd.Parameters.AddWithValue("@title", finalTitle);
                updateCmd.Parameters.AddWithValue("@size", fileSizeBytes);
                updateCmd.Parameters.AddWithValue("@now", nowStr);
                await updateCmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();

            return new KnowledgeBaseDocumentRecord(
                Id: docId,
                ConnectorId: connectorId,
                SourceKey: sourceKey,
                Locator: locator,
                SourceRevision: sourceRevision,
                ContentHash: contentHash,
                DocumentVersion: 1,
                ChunkCount: 0,
                CreatedAt: now,
                UpdatedAt: now,
                ParseStatus: "Uploaded",
                Title: finalTitle,
                EmbeddingStatus: "None",
                GraphStatus: "None",
                FileSizeBytes: fileSizeBytes);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateDocumentBookConfigAsync(
        string documentId,
        string? chunkingSpecId,
        string? bookConfigJson,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE documents
                SET chunking_spec_id = @chunk_spec,
                    book_config_json = @cfg_json,
                    updated_at = @now
                WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", documentId);
            cmd.Parameters.AddWithValue("@chunk_spec", string.IsNullOrWhiteSpace(chunkingSpecId) ? DBNull.Value : chunkingSpecId);
            cmd.Parameters.AddWithValue("@cfg_json", string.IsNullOrWhiteSpace(bookConfigJson) ? DBNull.Value : bookConfigJson);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateDocumentProcessingStatusAsync(
        string documentId,
        string? embeddingStatus = null,
        string? graphStatus = null,
        string? diagnosticMessage = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            var sets = new List<string> { "updated_at = @now" };
            cmd.Parameters.AddWithValue("@id", documentId);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));

            if (embeddingStatus != null)
            {
                sets.Add("embedding_status = @emb_status");
                cmd.Parameters.AddWithValue("@emb_status", embeddingStatus);
            }
            if (graphStatus != null)
            {
                sets.Add("graph_status = @graph_status");
                cmd.Parameters.AddWithValue("@graph_status", graphStatus);
            }
            if (diagnosticMessage != null)
            {
                sets.Add("diagnostic_message = @diag");
                cmd.Parameters.AddWithValue("@diag", diagnosticMessage);
            }

            cmd.CommandText = $"UPDATE documents SET {string.Join(", ", sets)} WHERE id = @id;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> ReplaceDocumentVectorsAsync(
        string documentId,
        IReadOnlyList<(string ChunkId, float[] Vector)> vectors,
        string? producerCohort = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM chunk_vectors WHERE document_id = @doc_id;";
                delCmd.Parameters.AddWithValue("@doc_id", documentId);
                await delCmd.ExecuteNonQueryAsync(ct);
            }

            int inserted = 0;
            using (var insCmd = conn.CreateCommand())
            {
                insCmd.Transaction = tx;
                insCmd.CommandText = @"
                    INSERT INTO chunk_vectors (chunk_id, document_id, vector_blob, dimension, producer_cohort)
                    VALUES (@chunk_id, @doc_id, @blob, @dim, @cohort);";
                var pChunkId = insCmd.Parameters.Add("@chunk_id", SqliteType.Text);
                var pDocId = insCmd.Parameters.Add("@doc_id", SqliteType.Text);
                var pBlob = insCmd.Parameters.Add("@blob", SqliteType.Blob);
                var pDim = insCmd.Parameters.Add("@dim", SqliteType.Integer);
                var pCohort = insCmd.Parameters.Add("@cohort", SqliteType.Text);

                pDocId.Value = documentId;
                pCohort.Value = (object?)producerCohort ?? DBNull.Value;

                foreach (var (chunkId, vec) in vectors)
                {
                    if (vec == null || vec.Length == 0) continue;
                    pChunkId.Value = chunkId;
                    pBlob.Value = FloatsToBytes(vec);
                    pDim.Value = vec.Length;
                    await insCmd.ExecuteNonQueryAsync(ct);
                    inserted++;
                }
            }

            using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = @"
                    UPDATE kb_manifest
                    SET read_revision = read_revision + 1,
                        vector_generation = vector_generation + 1,
                        active_vector_count = (SELECT COUNT(*) FROM chunk_vectors),
                        updated_at = @now
                    WHERE kb_id = @kb_id;";
                bumpCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
                bumpCmd.Parameters.AddWithValue("@kb_id", KnowledgeBaseId);
                await bumpCmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();
            return inserted;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> ClearDocumentVectorsAsync(string documentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _writeGate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();
            int removed;
            using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM chunk_vectors WHERE document_id = @doc_id;";
                delCmd.Parameters.AddWithValue("@doc_id", documentId);
                removed = await delCmd.ExecuteNonQueryAsync(ct);
            }

            using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = @"
                    UPDATE kb_manifest
                    SET read_revision = read_revision + 1,
                        vector_generation = vector_generation + 1,
                        active_vector_count = (SELECT COUNT(*) FROM chunk_vectors),
                        updated_at = @now
                    WHERE kb_id = @kb_id;";
                bumpCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
                bumpCmd.Parameters.AddWithValue("@kb_id", KnowledgeBaseId);
                await bumpCmd.ExecuteNonQueryAsync(ct);
            }

            tx.Commit();
            return removed;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> GetDocumentVectorCountAsync(string documentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM chunk_vectors WHERE document_id = @doc_id;";
        cmd.Parameters.AddWithValue("@doc_id", documentId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task<IReadOnlyDictionary<string, (int VectorCount, int GraphNodeCount)>> GetDocumentReadinessStatsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var vecMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var sourceKeyToDocId = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new Dictionary<string, (int VectorCount, int GraphNodeCount)>(StringComparer.Ordinal);

        using var conn = CreateConnection(readOnly: true);
        using (var docCmd = conn.CreateCommand())
        {
            docCmd.CommandText = "SELECT id, source_key FROM documents;";
            using var reader = await docCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var docId = reader.GetString(0);
                var key = reader.GetString(1);
                sourceKeyToDocId[key] = docId;
                result[docId] = (0, 0);
            }
        }

        using (var vecCmd = conn.CreateCommand())
        {
            vecCmd.CommandText = "SELECT document_id, COUNT(*) FROM chunk_vectors GROUP BY document_id;";
            using var reader = await vecCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                vecMap[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        var graphMap = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var graphCmd = conn.CreateCommand())
        {
            graphCmd.CommandText = "SELECT from_id, COUNT(DISTINCT to_id) FROM graph_edges GROUP BY from_id;";
            using var reader = await graphCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var fromId = reader.GetString(0);
                if (sourceKeyToDocId.TryGetValue(fromId, out var docId))
                {
                    graphMap[docId] = reader.GetInt32(1);
                }
            }
        }

        foreach (var docId in result.Keys.ToList())
        {
            vecMap.TryGetValue(docId, out var vc);
            graphMap.TryGetValue(docId, out var gc);
            result[docId] = (vc, gc);
        }

        return result;
    }

    public async Task<string?> GetDocumentTextForGraphAsync(string documentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.text, c.text_blob
            FROM chunks c
            WHERE c.document_id = @doc_id
              AND c.enabled = 1
            ORDER BY c.ordinal;";
        cmd.Parameters.AddWithValue("@doc_id", documentId);

        var sb = new System.Text.StringBuilder();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var rawText = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var textBlob = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
            var chunkText = ChunkTextCodec.Decode(rawText, textBlob);
            if (!string.IsNullOrWhiteSpace(chunkText))
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(chunkText);
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }
}
