using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Storage;

/// <summary>
/// 全局元数据与控制目录实现（使用 SQLite，保存在 data/system/catalog.db）
/// </summary>
public sealed class CatalogStore : ICatalogStore, IDisposable
{
    private readonly string _dbPath;
    private readonly ILogger<CatalogStore>? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;
    private bool _disposed;

    public CatalogStore(string dbPath, ILogger<CatalogStore>? logger = null)
    {
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _logger = logger;
    }

    private SqliteConnection CreateConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(builder.ConnectionString);
        conn.Open();
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _gate.WaitAsync(ct);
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

                CREATE TABLE IF NOT EXISTS knowledge_bases (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    desired_config_revision INTEGER NOT NULL DEFAULT 1,
                    effective_config_revision INTEGER NOT NULL DEFAULT 0,
                    embedding_spec_id TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    chunking_spec_id TEXT NOT NULL DEFAULT 'spec_chunk_default',
                    kb_kind TEXT NOT NULL DEFAULT 'Standard'
                );

                CREATE TABLE IF NOT EXISTS chunking_specs (
                    id TEXT PRIMARY KEY,
                    mode TEXT NOT NULL DEFAULT 'Adaptive',
                    strategy_type TEXT NOT NULL DEFAULT 'Balanced',
                    adaptive_level TEXT NOT NULL DEFAULT 'Level2',
                    max_tokens INTEGER NOT NULL DEFAULT 512,
                    min_tokens INTEGER NOT NULL DEFAULT 50,
                    overlap_tokens INTEGER NOT NULL DEFAULT 50,
                    target_window_utilization_percent INTEGER NOT NULL DEFAULT 70,
                    preserve_code_blocks INTEGER NOT NULL DEFAULT 1,
                    preserve_tables INTEGER NOT NULL DEFAULT 1,
                    preserve_headings INTEGER NOT NULL DEFAULT 1,
                    display_name TEXT NOT NULL DEFAULT '',
                    description TEXT NOT NULL DEFAULT '',
                    is_builtin INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                INSERT OR IGNORE INTO chunking_specs (id, mode, strategy_type, adaptive_level, max_tokens, min_tokens, overlap_tokens, target_window_utilization_percent, preserve_code_blocks, preserve_tables, preserve_headings, display_name, description, is_builtin, created_at)
                VALUES 
                    ('spec_chunk_default', 'Adaptive', 'Balanced', 'Level2', 512, 50, 50, 70, 1, 1, 1, '通用平衡 (Balanced)', '兼顾精准命中与上下文完整度，适合绝大多数常规知识库', 1, datetime('now')),
                    ('spec_chunk_code_first', 'Adaptive', 'CodeFirst', 'Level2', 1024, 60, 80, 75, 1, 1, 1, '代码优先·含重叠 (CodeFirst)', '大窗口保护完整代码块与 Markdown 结构，含 80 tokens 重叠', 1, datetime('now')),
                    ('spec_chunk_precision_dense', 'Adaptive', 'PrecisionDense', 'Level2', 256, 30, 30, 80, 1, 1, 1, '高密度事实问答 (PrecisionDense)', '细粒度切片与高局部关键词密度，适合短问短答', 1, datetime('now')),
                    ('spec_chunk_narrative', 'Adaptive', 'DeepNarrative', 'Level2', 1500, 100, 150, 70, 1, 1, 1, '长篇叙事自适应 (DeepNarrative)', '大段落连续上下文与剧情连贯保护，适合长篇小说与长文', 1, datetime('now')),
                    ('spec_chunk_lexical_paragraph', 'Adaptive', 'DiscourseParagraph', 'Level2', 800, 80, 0, 80, 1, 1, 1, '段落自然凝聚 (DiscourseParagraph)', '按自然段边界聚合到 800 tokens，零重叠无冗余（纯词法推荐）', 1, datetime('now')),
                    ('spec_chunk_lexical_dense', 'Adaptive', 'SlidingWindow', 'Level2', 400, 50, 40, 75, 1, 1, 1, '紧凑滑动窗口 (SlidingWindow)', '400 tokens 紧凑窗口配合 40 tokens 重叠，适合笔记与中等文档', 1, datetime('now')),
                    ('spec_chunk_lexical_code', 'Adaptive', 'CodeFirst', 'Level2', 1200, 100, 0, 85, 1, 1, 1, '代码优先·无重叠 (CodeFirst)', '1200 tokens 大窗口保护代码结构且零重叠，降低纯词法存储膨胀', 1, datetime('now'));

                CREATE TABLE IF NOT EXISTS connectors (
                    id TEXT PRIMARY KEY,
                    knowledge_base_id TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    target_path TEXT NOT NULL,
                    file_pattern TEXT,
                    config_revision INTEGER NOT NULL DEFAULT 1,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    is_managed INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(knowledge_base_id) REFERENCES knowledge_bases(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS jobs (
                    id TEXT PRIMARY KEY,
                    operation TEXT NOT NULL,
                    knowledge_base_id TEXT NOT NULL,
                    expected_index_epoch INTEGER NOT NULL DEFAULT 1,
                    status TEXT NOT NULL,
                    phase TEXT NOT NULL,
                    total_units INTEGER NOT NULL DEFAULT 0,
                    processed_units INTEGER NOT NULL DEFAULT 0,
                    idempotency_key TEXT,
                    error_message TEXT,
                    created_at TEXT NOT NULL,
                    finished_at TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_jobs_kb_id ON jobs(knowledge_base_id);
                CREATE INDEX IF NOT EXISTS idx_jobs_idempotency ON jobs(idempotency_key);

                CREATE TABLE IF NOT EXISTS job_attempts (
                    id TEXT PRIMARY KEY,
                    job_id TEXT NOT NULL,
                    attempt_number INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    checkpoint_data TEXT,
                    error_message TEXT,
                    started_at TEXT NOT NULL,
                    completed_at TEXT,
                    FOREIGN KEY(job_id) REFERENCES jobs(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS embedding_specs (
                    id TEXT PRIMARY KEY,
                    model_name TEXT NOT NULL,
                    dimension INTEGER NOT NULL,
                    metric TEXT NOT NULL,
                    query_prefix TEXT,
                    document_prefix TEXT,
                    max_tokens INTEGER NOT NULL DEFAULT 512,
                    enable_dual_channel INTEGER NOT NULL DEFAULT 0,
                    ingestion_backend TEXT,
                    ingestion_base_url TEXT,
                    ingestion_api_key TEXT,
                    search_backend TEXT,
                    created_at TEXT NOT NULL
                );

                INSERT OR IGNORE INTO embedding_specs (id, model_name, dimension, metric, query_prefix, document_prefix, max_tokens, created_at)
                VALUES 
                    ('bge-m3-default', 'BAAI/bge-m3', 1024, 'cosine', 'query: ', '', 8192, datetime('now')),
                    ('bge-small-zh-default', 'bge-small-zh-v1.5', 512, 'cosine', '', '', 512, datetime('now')),
                    ('openai-small-default', 'text-embedding-3-small', 1536, 'cosine', '', '', 8191, datetime('now')),
                    ('minilm-default', 'all-MiniLM-L6-v2', 384, 'cosine', '', '', 512, datetime('now')),
                    ('spec_lexical_only', 'Pure Lexical (FTS5 BM25)', 0, 'bm25', '', '', 2048, datetime('now'));

                CREATE TABLE IF NOT EXISTS component_configs (
                    component_key TEXT PRIMARY KEY,
                    config_json TEXT NOT NULL,
                    version INTEGER NOT NULL DEFAULT 1,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS connector_migrations (
                    migration_id TEXT PRIMARY KEY,
                    completed_at TEXT NOT NULL
                );
            ";
            await cmd.ExecuteNonQueryAsync(ct);

            try
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = "ALTER TABLE knowledge_bases ADD COLUMN chunking_spec_id TEXT NOT NULL DEFAULT 'spec_chunk_default';";
                await alterCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { /* column exists */ }

            try
            {
                using var alterKindCmd = conn.CreateCommand();
                alterKindCmd.CommandText = "ALTER TABLE knowledge_bases ADD COLUMN kb_kind TEXT NOT NULL DEFAULT 'Standard';";
                await alterKindCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { /* column exists */ }

            try
            {
                using var alterManagedCmd = conn.CreateCommand();
                alterManagedCmd.CommandText = "ALTER TABLE connectors ADD COLUMN is_managed INTEGER NOT NULL DEFAULT 0;";
                await alterManagedCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { /* column exists */ }

            foreach (var colSql in new[]
            {
                "ALTER TABLE chunking_specs ADD COLUMN display_name TEXT NOT NULL DEFAULT '';",
                "ALTER TABLE chunking_specs ADD COLUMN description TEXT NOT NULL DEFAULT '';",
                "ALTER TABLE chunking_specs ADD COLUMN is_builtin INTEGER NOT NULL DEFAULT 0;"
            })
            {
                try
                {
                    using var alterSpecCmd = conn.CreateCommand();
                    alterSpecCmd.CommandText = colSql;
                    await alterSpecCmd.ExecuteNonQueryAsync(ct);
                }
                catch (SqliteException) { /* column exists */ }
            }

            // 回填内置预设的展示元数据（幂等）
            using (var seedMetaCmd = conn.CreateCommand())
            {
                seedMetaCmd.CommandText = @"
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '通用平衡 (Balanced)', description = '兼顾精准命中与上下文完整度，适合绝大多数常规知识库' WHERE id = 'spec_chunk_default' AND (display_name = '' OR is_builtin = 0);
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '代码优先·含重叠 (CodeFirst)', description = '大窗口保护完整代码块与 Markdown 结构，含 80 tokens 重叠' WHERE id = 'spec_chunk_code_first' AND (display_name = '' OR is_builtin = 0);
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '高密度事实问答 (PrecisionDense)', description = '细粒度切片与高局部关键词密度，适合短问短答' WHERE id = 'spec_chunk_precision_dense' AND (display_name = '' OR is_builtin = 0);
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '长篇叙事自适应 (DeepNarrative)', description = '大段落连续上下文与剧情连贯保护，适合长篇小说与长文' WHERE id = 'spec_chunk_narrative' AND (display_name = '' OR is_builtin = 0);
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '段落自然凝聚 (DiscourseParagraph)', description = '按自然段边界聚合到 800 tokens，零重叠无冗余（纯词法推荐）' WHERE id = 'spec_chunk_lexical_paragraph' AND (display_name = '' OR is_builtin = 0);
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '紧凑滑动窗口 (SlidingWindow)', description = '400 tokens 紧凑窗口配合 40 tokens 重叠，适合笔记与中等文档' WHERE id = 'spec_chunk_lexical_dense' AND (display_name = '' OR is_builtin = 0);
                    UPDATE chunking_specs SET is_builtin = 1, display_name = '代码优先·无重叠 (CodeFirst)', description = '1200 tokens 大窗口保护代码结构且零重叠，降低纯词法存储膨胀' WHERE id = 'spec_chunk_lexical_code' AND (display_name = '' OR is_builtin = 0);
                ";
                await seedMetaCmd.ExecuteNonQueryAsync(ct);
            }

            // 连接器路径唯一性：允许同一物理路径挂到多个知识库，但同一知识库内路径唯一。
            // path_key = 统一斜杠 + 去尾斜杠 + 小写，作为去重键。
            try
            {
                using var addPathKeyCmd = conn.CreateCommand();
                addPathKeyCmd.CommandText = "ALTER TABLE connectors ADD COLUMN path_key TEXT;";
                await addPathKeyCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException) { /* column exists */ }

            try
            {
                using var connectorIndexCmd = conn.CreateCommand();
                connectorIndexCmd.CommandText = @"
                    UPDATE connectors
                    SET path_key = lower(rtrim(replace(target_path, '\', '/'), '/'))
                    WHERE path_key IS NULL OR path_key = '';

                    DELETE FROM connectors
                    WHERE rowid NOT IN (
                        SELECT MIN(rowid) FROM connectors GROUP BY knowledge_base_id, path_key
                    );

                    CREATE UNIQUE INDEX IF NOT EXISTS ux_connectors_kb_path
                        ON connectors(knowledge_base_id, path_key);

                    CREATE INDEX IF NOT EXISTS ix_connectors_path_key
                        ON connectors(path_key);
                ";
                await connectorIndexCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException ex)
            {
                _logger?.LogWarning(ex, "[CatalogStore] 连接器路径唯一索引创建失败，可能存在重复连接器");
            }

            _initialized = true;
            _logger?.LogInformation("[CatalogStore] catalog.db 数据库架构初始化成功: {DbPath}", _dbPath);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<KnowledgeBaseDefinition?> GetKnowledgeBaseAsync(string id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, name, description, enabled, desired_config_revision,
                   effective_config_revision, embedding_spec_id, created_at, updated_at, chunking_spec_id, kb_kind
            FROM knowledge_bases
            WHERE id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return ReadKnowledgeBase(reader);
        }
        return null;
    }

    public async Task<IReadOnlyList<KnowledgeBaseDefinition>> ListKnowledgeBasesAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var list = new List<KnowledgeBaseDefinition>();
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, name, description, enabled, desired_config_revision,
                   effective_config_revision, embedding_spec_id, created_at, updated_at, chunking_spec_id, kb_kind
            FROM knowledge_bases
            ORDER BY created_at DESC;
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(ReadKnowledgeBase(reader));
        }
        return list;
    }

    public async Task<KnowledgeBaseDefinition> SaveKnowledgeBaseAsync(KnowledgeBaseDefinition kb, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO knowledge_bases (
                    id, name, description, enabled, desired_config_revision,
                    effective_config_revision, embedding_spec_id, created_at, updated_at, chunking_spec_id, kb_kind
                )
                VALUES (
                    @id, @name, @description, @enabled, @desired_rev,
                    @effective_rev, @spec_id, @created_at, @updated_at, @chunking_spec_id, @kb_kind
                )
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    description = excluded.description,
                    enabled = excluded.enabled,
                    desired_config_revision = excluded.desired_config_revision,
                    effective_config_revision = excluded.effective_config_revision,
                    embedding_spec_id = excluded.embedding_spec_id,
                    updated_at = excluded.updated_at,
                    chunking_spec_id = excluded.chunking_spec_id,
                    kb_kind = excluded.kb_kind;
            ";
            cmd.Parameters.AddWithValue("@id", kb.Id);
            cmd.Parameters.AddWithValue("@name", kb.Name);
            cmd.Parameters.AddWithValue("@description", (object?)kb.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@enabled", kb.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@desired_rev", kb.DesiredConfigRevision);
            cmd.Parameters.AddWithValue("@effective_rev", kb.EffectiveConfigRevision);
            cmd.Parameters.AddWithValue("@spec_id", kb.EmbeddingSpecId);
            cmd.Parameters.AddWithValue("@created_at", kb.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@updated_at", kb.UpdatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@chunking_spec_id", string.IsNullOrWhiteSpace(kb.ChunkingSpecId) ? "spec_chunk_default" : kb.ChunkingSpecId);
            cmd.Parameters.AddWithValue("@kb_kind", string.IsNullOrWhiteSpace(kb.Kind) ? "Standard" : kb.Kind);

            await cmd.ExecuteNonQueryAsync(ct);
            return kb;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteKnowledgeBaseAsync(string id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM knowledge_bases WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ConnectorDefinition> SaveConnectorAsync(ConnectorDefinition connector, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO connectors (
                    id, knowledge_base_id, kind, target_path, path_key, file_pattern,
                    config_revision, enabled, created_at, updated_at, is_managed
                )
                VALUES (
                    @id, @kb_id, @kind, @target_path, @path_key, @file_pattern,
                    @config_rev, @enabled, @created_at, @updated_at, @is_managed
                )
                ON CONFLICT(id) DO UPDATE SET
                    kind = excluded.kind,
                    target_path = excluded.target_path,
                    path_key = excluded.path_key,
                    file_pattern = excluded.file_pattern,
                    config_revision = excluded.config_revision,
                    enabled = excluded.enabled,
                    updated_at = excluded.updated_at,
                    is_managed = excluded.is_managed;
            ";
            cmd.Parameters.AddWithValue("@id", connector.Id);
            cmd.Parameters.AddWithValue("@kb_id", connector.KnowledgeBaseId);
            cmd.Parameters.AddWithValue("@kind", connector.Kind);
            cmd.Parameters.AddWithValue("@target_path", connector.TargetPath);
            cmd.Parameters.AddWithValue("@path_key", NormalizePathKey(connector.TargetPath));
            cmd.Parameters.AddWithValue("@file_pattern", (object?)connector.FilePattern ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@config_rev", connector.ConfigRevision);
            cmd.Parameters.AddWithValue("@enabled", connector.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@created_at", connector.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@updated_at", connector.UpdatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@is_managed", connector.IsManaged ? 1 : 0);

            await cmd.ExecuteNonQueryAsync(ct);
            return connector;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 路径去重键：统一斜杠、去尾斜杠、小写。与迁移 SQL 中的表达式保持一致。
    /// </summary>
    private static string NormalizePathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
    }

    public async Task<ConnectorDefinition?> GetConnectorAsync(string connectorId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, knowledge_base_id, kind, target_path, file_pattern,
                   config_revision, enabled, created_at, updated_at, is_managed
            FROM connectors
            WHERE id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", connectorId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return ReadConnector(reader);
        }
        return null;
    }

    public async Task<IReadOnlyList<ConnectorDefinition>> GetConnectorsByKnowledgeBaseAsync(string kbId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var list = new List<ConnectorDefinition>();
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, knowledge_base_id, kind, target_path, file_pattern,
                   config_revision, enabled, created_at, updated_at, is_managed
            FROM connectors
            WHERE knowledge_base_id = @kb_id
            ORDER BY created_at ASC;
        ";
        cmd.Parameters.AddWithValue("@kb_id", kbId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(ReadConnector(reader));
        }
        return list;
    }

    public async Task<bool> DeleteConnectorAsync(string connectorId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM connectors WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", connectorId);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LegacySourceMigrationResult> ApplyLegacySourceMigrationOnceAsync(
        IReadOnlyList<LegacySourceConnectorInput> sources,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var transaction = conn.BeginTransaction(deferred: false);

            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = transaction;
                checkCmd.CommandText = "SELECT 1 FROM connector_migrations WHERE migration_id = 'legacy-sources-to-connectors-v1' LIMIT 1;";
                if (await checkCmd.ExecuteScalarAsync(ct) != null)
                {
                    return new LegacySourceMigrationResult(true, null, 0);
                }
            }

            string? knowledgeBaseId;
            using (var findKbCmd = conn.CreateCommand())
            {
                findKbCmd.Transaction = transaction;
                findKbCmd.CommandText = "SELECT id FROM knowledge_bases ORDER BY enabled DESC, created_at ASC LIMIT 1;";
                knowledgeBaseId = (string?)await findKbCmd.ExecuteScalarAsync(ct);
            }

            if (knowledgeBaseId == null && sources.Count > 0)
            {
                knowledgeBaseId = Guid.NewGuid().ToString("N")[..16];
                var now = DateTime.UtcNow.ToString("O");
                using var createKbCmd = conn.CreateCommand();
                createKbCmd.Transaction = transaction;
                createKbCmd.CommandText = @"
                    INSERT INTO knowledge_bases (
                        id, name, description, enabled, desired_config_revision,
                        effective_config_revision, embedding_spec_id, created_at, updated_at
                    ) VALUES (
                        @id, '默认知识库', '从旧版本全局数据源迁移', 1, 1, 1,
                        'default-spec', @created_at, @updated_at
                    );";
                createKbCmd.Parameters.AddWithValue("@id", knowledgeBaseId);
                createKbCmd.Parameters.AddWithValue("@created_at", now);
                createKbCmd.Parameters.AddWithValue("@updated_at", now);
                await createKbCmd.ExecuteNonQueryAsync(ct);
                _logger?.LogInformation("[CatalogStore] 为旧源迁移创建默认知识库: {KbId}", knowledgeBaseId);
            }

            var addedConnectorCount = 0;
            if (knowledgeBaseId != null)
            {
                foreach (var source in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(source.TargetPath)) continue;

                    var now = DateTime.UtcNow.ToString("O");
                    using var insertCmd = conn.CreateCommand();
                    insertCmd.Transaction = transaction;
                    insertCmd.CommandText = @"
                        INSERT INTO connectors (
                            id, knowledge_base_id, kind, target_path, path_key, file_pattern,
                            config_revision, enabled, created_at, updated_at
                        ) VALUES (
                            @id, @kb_id, 'LocalFolder', @target_path, @path_key, @file_pattern,
                            1, @enabled, @created_at, @updated_at
                        ) ON CONFLICT(knowledge_base_id, path_key) DO NOTHING;";
                    insertCmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N")[..16]);
                    insertCmd.Parameters.AddWithValue("@kb_id", knowledgeBaseId);
                    insertCmd.Parameters.AddWithValue("@target_path", source.TargetPath);
                    insertCmd.Parameters.AddWithValue("@path_key", NormalizePathKey(source.TargetPath));
                    insertCmd.Parameters.AddWithValue("@file_pattern", (object?)source.FilePattern ?? DBNull.Value);
                    insertCmd.Parameters.AddWithValue("@enabled", source.Enabled ? 1 : 0);
                    insertCmd.Parameters.AddWithValue("@created_at", now);
                    insertCmd.Parameters.AddWithValue("@updated_at", now);
                    addedConnectorCount += await insertCmd.ExecuteNonQueryAsync(ct);
                }
            }

            using (var markCmd = conn.CreateCommand())
            {
                markCmd.Transaction = transaction;
                markCmd.CommandText = "INSERT INTO connector_migrations (migration_id, completed_at) VALUES ('legacy-sources-to-connectors-v1', @completed_at);";
                markCmd.Parameters.AddWithValue("@completed_at", DateTime.UtcNow.ToString("O"));
                await markCmd.ExecuteNonQueryAsync(ct);
            }

            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return new LegacySourceMigrationResult(false, knowledgeBaseId, addedConnectorCount);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JobDefinition> SaveJobAsync(JobDefinition job, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO jobs (
                    id, operation, knowledge_base_id, expected_index_epoch,
                    status, phase, total_units, processed_units,
                    idempotency_key, error_message, created_at, finished_at
                )
                VALUES (
                    @id, @op, @kb_id, @epoch,
                    @status, @phase, @total, @processed,
                    @idempotency, @error, @created_at, @finished_at
                )
                ON CONFLICT(id) DO UPDATE SET
                    status = CASE 
                        WHEN jobs.status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') THEN jobs.status 
                        ELSE excluded.status 
                    END,
                    phase = CASE 
                        WHEN jobs.status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') THEN jobs.phase 
                        ELSE excluded.phase 
                    END,
                    total_units = CASE 
                        WHEN jobs.status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') THEN jobs.total_units 
                        ELSE excluded.total_units 
                    END,
                    processed_units = CASE 
                        WHEN jobs.status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') THEN jobs.processed_units 
                        ELSE excluded.processed_units 
                    END,
                    error_message = CASE 
                        WHEN jobs.status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') THEN jobs.error_message 
                        ELSE excluded.error_message 
                    END,
                    finished_at = CASE 
                        WHEN jobs.status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') THEN jobs.finished_at 
                        ELSE excluded.finished_at 
                    END;
            ";
            cmd.Parameters.AddWithValue("@id", job.Id);
            cmd.Parameters.AddWithValue("@op", job.Operation);
            cmd.Parameters.AddWithValue("@kb_id", job.KnowledgeBaseId);
            cmd.Parameters.AddWithValue("@epoch", job.ExpectedIndexEpoch);
            cmd.Parameters.AddWithValue("@status", job.Status.ToString());
            cmd.Parameters.AddWithValue("@phase", job.Phase.ToString());
            cmd.Parameters.AddWithValue("@total", job.TotalUnits);
            cmd.Parameters.AddWithValue("@processed", job.ProcessedUnits);
            cmd.Parameters.AddWithValue("@idempotency", (object?)job.IdempotencyKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@error", (object?)job.ErrorMessage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@created_at", job.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@finished_at", (object?)job.FinishedAt?.ToString("O") ?? DBNull.Value);

            await cmd.ExecuteNonQueryAsync(ct);

            using var readCmd = conn.CreateCommand();
            readCmd.CommandText = @"
                SELECT id, operation, knowledge_base_id, expected_index_epoch,
                       status, phase, total_units, processed_units,
                       idempotency_key, error_message, created_at, finished_at
                FROM jobs
                WHERE id = @id;
            ";
            readCmd.Parameters.AddWithValue("@id", job.Id);
            using var reader = await readCmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                return ReadJob(reader);
            }
            return job;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JobDefinition?> GetJobAsync(string jobId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, operation, knowledge_base_id, expected_index_epoch,
                   status, phase, total_units, processed_units,
                   idempotency_key, error_message, created_at, finished_at
            FROM jobs
            WHERE id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", jobId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return ReadJob(reader);
        }
        return null;
    }

    public async Task<IReadOnlyList<JobDefinition>> ListJobsAsync(string? kbId = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var list = new List<JobDefinition>();
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrEmpty(kbId))
        {
            cmd.CommandText = @"
                SELECT id, operation, knowledge_base_id, expected_index_epoch,
                       status, phase, total_units, processed_units,
                       idempotency_key, error_message, created_at, finished_at
                FROM jobs
                ORDER BY created_at DESC;
            ";
        }
        else
        {
            cmd.CommandText = @"
                SELECT id, operation, knowledge_base_id, expected_index_epoch,
                       status, phase, total_units, processed_units,
                       idempotency_key, error_message, created_at, finished_at
                FROM jobs
                WHERE knowledge_base_id = @kb_id
                ORDER BY created_at DESC;
            ";
            cmd.Parameters.AddWithValue("@kb_id", kbId);
        }
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(ReadJob(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<JobDefinition>> GetActiveJobsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        var list = new List<JobDefinition>();
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, operation, knowledge_base_id, expected_index_epoch,
                   status, phase, total_units, processed_units,
                   idempotency_key, error_message, created_at, finished_at
            FROM jobs
            WHERE status IN ('Queued', 'Running', 'Cancelling')
            ORDER BY created_at DESC;
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(ReadJob(reader));
        }
        return list;
    }

    public async Task<bool> DeleteJobAsync(string jobId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM job_attempts WHERE job_id = @id; DELETE FROM jobs WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", jobId);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> PruneJobsAsync(string? kbId = null, TimeSpan? olderThan = null, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            var cutoff = (DateTime.UtcNow - (olderThan ?? TimeSpan.FromDays(7))).ToString("O");
            var whereKb = !string.IsNullOrEmpty(kbId) ? " AND knowledge_base_id = @kb_id" : "";
            cmd.CommandText = $@"
                DELETE FROM job_attempts WHERE job_id IN (
                    SELECT id FROM jobs WHERE status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') AND created_at < @cutoff{whereKb}
                );
                DELETE FROM jobs WHERE status IN ('Succeeded', 'PartiallySucceeded', 'Failed', 'Cancelled') AND created_at < @cutoff{whereKb};
            ";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            if (!string.IsNullOrEmpty(kbId))
            {
                cmd.Parameters.AddWithValue("@kb_id", kbId);
            }
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static KnowledgeBaseDefinition ReadKnowledgeBase(SqliteDataReader reader)
    {
        return new KnowledgeBaseDefinition(
            Id: reader.GetString(0),
            Name: reader.GetString(1),
            Description: reader.IsDBNull(2) ? null : reader.GetString(2),
            Enabled: reader.GetInt32(3) == 1,
            DesiredConfigRevision: reader.GetInt64(4),
            EffectiveConfigRevision: reader.GetInt64(5),
            EmbeddingSpecId: reader.GetString(6),
            CreatedAt: DateTime.Parse(reader.GetString(7)),
            UpdatedAt: DateTime.Parse(reader.GetString(8)),
            ChunkingSpecId: reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetString(9) : "spec_chunk_default",
            Kind: reader.FieldCount > 10 && !reader.IsDBNull(10) ? reader.GetString(10) : "Standard"
        );
    }

    private static ConnectorDefinition ReadConnector(SqliteDataReader reader)
    {
        return new ConnectorDefinition(
            Id: reader.GetString(0),
            KnowledgeBaseId: reader.GetString(1),
            Kind: reader.GetString(2),
            TargetPath: reader.GetString(3),
            FilePattern: reader.IsDBNull(4) ? null : reader.GetString(4),
            ConfigRevision: reader.GetInt64(5),
            Enabled: reader.GetInt32(6) == 1,
            CreatedAt: DateTime.Parse(reader.GetString(7)),
            UpdatedAt: DateTime.Parse(reader.GetString(8)),
            IsManaged: reader.FieldCount > 9 && !reader.IsDBNull(9) && reader.GetInt32(9) == 1
        );
    }

    private static JobDefinition ReadJob(SqliteDataReader reader)
    {
        Enum.TryParse<JobStatus>(reader.GetString(4), out var status);
        Enum.TryParse<OperationPhase>(reader.GetString(5), out var phase);
        return new JobDefinition(
            Id: reader.GetString(0),
            Operation: reader.GetString(1),
            KnowledgeBaseId: reader.GetString(2),
            ExpectedIndexEpoch: reader.GetInt64(3),
            Status: status,
            Phase: phase,
            TotalUnits: reader.GetInt32(6),
            ProcessedUnits: reader.GetInt32(7),
            IdempotencyKey: reader.IsDBNull(8) ? null : reader.GetString(8),
            ErrorMessage: reader.IsDBNull(9) ? null : reader.GetString(9),
            CreatedAt: DateTime.Parse(reader.GetString(10)),
            FinishedAt: reader.IsDBNull(11) ? null : DateTime.Parse(reader.GetString(11))
        );
    }

    public async Task SaveEmbeddingSpecAsync(EmbeddingSpec spec, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO embedding_specs (
                    id, model_name, dimension, metric, query_prefix, document_prefix, max_tokens,
                    enable_dual_channel, ingestion_backend, ingestion_base_url, ingestion_api_key, search_backend, created_at)
                VALUES (
                    @id, @model_name, @dimension, @metric, @query_prefix, @document_prefix, @max_tokens,
                    @enable_dual_channel, @ingestion_backend, @ingestion_base_url, @ingestion_api_key, @search_backend, @created_at)
                ON CONFLICT(id) DO UPDATE SET
                    model_name = excluded.model_name,
                    dimension = excluded.dimension,
                    metric = excluded.metric,
                    query_prefix = excluded.query_prefix,
                    document_prefix = excluded.document_prefix,
                    max_tokens = excluded.max_tokens,
                    enable_dual_channel = excluded.enable_dual_channel,
                    ingestion_backend = excluded.ingestion_backend,
                    ingestion_base_url = excluded.ingestion_base_url,
                    ingestion_api_key = excluded.ingestion_api_key,
                    search_backend = excluded.search_backend;
            ";
            cmd.Parameters.AddWithValue("@id", spec.Id);
            cmd.Parameters.AddWithValue("@model_name", spec.ModelName);
            cmd.Parameters.AddWithValue("@dimension", spec.Dimension);
            cmd.Parameters.AddWithValue("@metric", spec.Metric);
            cmd.Parameters.AddWithValue("@query_prefix", (object?)spec.QueryPrefix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@document_prefix", (object?)spec.DocumentPrefix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@max_tokens", spec.MaxTokens);
            cmd.Parameters.AddWithValue("@enable_dual_channel", spec.EnableDualChannel ? 1 : 0);
            cmd.Parameters.AddWithValue("@ingestion_backend", (object?)spec.IngestionBackend ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ingestion_base_url", (object?)spec.IngestionBaseUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ingestion_api_key", (object?)spec.IngestionApiKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@search_backend", (object?)spec.SearchBackend ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@created_at", DateTime.UtcNow.ToString("O"));

            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<EmbeddingSpec?> GetEmbeddingSpecAsync(string id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, model_name, dimension, metric, query_prefix, document_prefix, max_tokens,
                   enable_dual_channel, ingestion_backend, ingestion_base_url, ingestion_api_key, search_backend
            FROM embedding_specs
            WHERE id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            return new EmbeddingSpec(
                Id: reader.GetString(0),
                ModelName: reader.GetString(1),
                Dimension: reader.GetInt32(2),
                Metric: reader.GetString(3),
                QueryPrefix: reader.IsDBNull(4) ? null : reader.GetString(4),
                DocumentPrefix: reader.IsDBNull(5) ? null : reader.GetString(5),
                MaxTokens: reader.GetInt32(6),
                EnableDualChannel: !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                IngestionBackend: reader.IsDBNull(8) ? null : reader.GetString(8),
                IngestionBaseUrl: reader.IsDBNull(9) ? null : reader.GetString(9),
                IngestionApiKey: reader.IsDBNull(10) ? null : reader.GetString(10),
                SearchBackend: reader.IsDBNull(11) ? null : reader.GetString(11)
            );
        }
        return null;
    }

    public async Task<IReadOnlyList<EmbeddingSpec>> ListEmbeddingSpecsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, model_name, dimension, metric, query_prefix, document_prefix, max_tokens,
                   enable_dual_channel, ingestion_backend, ingestion_base_url, ingestion_api_key, search_backend
            FROM embedding_specs
            ORDER BY id ASC;
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<EmbeddingSpec>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new EmbeddingSpec(
                Id: reader.GetString(0),
                ModelName: reader.GetString(1),
                Dimension: reader.GetInt32(2),
                Metric: reader.GetString(3),
                QueryPrefix: reader.IsDBNull(4) ? null : reader.GetString(4),
                DocumentPrefix: reader.IsDBNull(5) ? null : reader.GetString(5),
                MaxTokens: reader.GetInt32(6),
                EnableDualChannel: !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                IngestionBackend: reader.IsDBNull(8) ? null : reader.GetString(8),
                IngestionBaseUrl: reader.IsDBNull(9) ? null : reader.GetString(9),
                IngestionApiKey: reader.IsDBNull(10) ? null : reader.GetString(10),
                SearchBackend: reader.IsDBNull(11) ? null : reader.GetString(11)
            ));
        }
        return list;
    }

    public async Task<bool> DeleteEmbeddingSpecAsync(string specId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM embedding_specs WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", specId);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveChunkingSpecAsync(ChunkingSpec spec, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO chunking_specs (
                    id, mode, strategy_type, adaptive_level, max_tokens, min_tokens,
                    overlap_tokens, target_window_utilization_percent, preserve_code_blocks,
                    preserve_tables, preserve_headings, display_name, description, is_builtin, created_at
                )
                VALUES (
                    @id, @mode, @strategy_type, @adaptive_level, @max_tokens, @min_tokens,
                    @overlap_tokens, @util_pct, @code_blocks, @tables, @headings,
                    @display_name, @description, @is_builtin, datetime('now')
                )
                ON CONFLICT(id) DO UPDATE SET
                    mode = excluded.mode,
                    strategy_type = excluded.strategy_type,
                    adaptive_level = excluded.adaptive_level,
                    max_tokens = excluded.max_tokens,
                    min_tokens = excluded.min_tokens,
                    overlap_tokens = excluded.overlap_tokens,
                    target_window_utilization_percent = excluded.target_window_utilization_percent,
                    preserve_code_blocks = excluded.preserve_code_blocks,
                    preserve_tables = excluded.preserve_tables,
                    preserve_headings = excluded.preserve_headings,
                    display_name = CASE WHEN excluded.display_name <> '' THEN excluded.display_name ELSE chunking_specs.display_name END,
                    description = CASE WHEN excluded.description <> '' THEN excluded.description ELSE chunking_specs.description END;
            ";
            cmd.Parameters.AddWithValue("@id", spec.Id);
            cmd.Parameters.AddWithValue("@mode", spec.Mode);
            cmd.Parameters.AddWithValue("@strategy_type", spec.StrategyType);
            cmd.Parameters.AddWithValue("@adaptive_level", spec.AdaptiveLevel);
            cmd.Parameters.AddWithValue("@max_tokens", spec.MaxTokens);
            cmd.Parameters.AddWithValue("@min_tokens", spec.MinTokens);
            cmd.Parameters.AddWithValue("@overlap_tokens", spec.OverlapTokens);
            cmd.Parameters.AddWithValue("@util_pct", spec.TargetWindowUtilizationPercent);
            cmd.Parameters.AddWithValue("@code_blocks", spec.PreserveCodeBlocks ? 1 : 0);
            cmd.Parameters.AddWithValue("@tables", spec.PreserveTables ? 1 : 0);
            cmd.Parameters.AddWithValue("@headings", spec.PreserveHeadings ? 1 : 0);
            cmd.Parameters.AddWithValue("@display_name", spec.DisplayName ?? string.Empty);
            cmd.Parameters.AddWithValue("@description", spec.Description ?? string.Empty);
            cmd.Parameters.AddWithValue("@is_builtin", spec.IsBuiltin ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ChunkingSpec ReadChunkingSpec(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Mode: reader.GetString(1),
        StrategyType: reader.GetString(2),
        AdaptiveLevel: reader.GetString(3),
        MaxTokens: reader.GetInt32(4),
        MinTokens: reader.GetInt32(5),
        OverlapTokens: reader.GetInt32(6),
        TargetWindowUtilizationPercent: reader.GetInt32(7),
        PreserveCodeBlocks: reader.GetInt32(8) == 1,
        PreserveTables: reader.GetInt32(9) == 1,
        PreserveHeadings: reader.GetInt32(10) == 1,
        DisplayName: reader.IsDBNull(11) ? string.Empty : reader.GetString(11),
        Description: reader.IsDBNull(12) ? string.Empty : reader.GetString(12),
        IsBuiltin: !reader.IsDBNull(13) && reader.GetInt32(13) == 1);

    public async Task<ChunkingSpec?> GetChunkingSpecAsync(string id, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, mode, strategy_type, adaptive_level, max_tokens, min_tokens,
                   overlap_tokens, target_window_utilization_percent, preserve_code_blocks,
                   preserve_tables, preserve_headings, display_name, description, is_builtin
            FROM chunking_specs
            WHERE id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadChunkingSpec(reader) : null;
    }

    public async Task<IReadOnlyList<ChunkingSpec>> ListChunkingSpecsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, mode, strategy_type, adaptive_level, max_tokens, min_tokens,
                   overlap_tokens, target_window_utilization_percent, preserve_code_blocks,
                   preserve_tables, preserve_headings, display_name, description, is_builtin
            FROM chunking_specs
            ORDER BY is_builtin DESC, max_tokens ASC, id ASC;
        ";
        using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<ChunkingSpec>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(ReadChunkingSpec(reader));
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<string, int>> GetChunkingSpecReferenceCountsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT chunking_spec_id, COUNT(*)
            FROM knowledge_bases
            GROUP BY chunking_spec_id;
        ";
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0))
                counts[reader.GetString(0)] = reader.GetInt32(1);
        }
        return counts;
    }

    private const string ChunkingDefaultsComponentKey = "chunking.defaults";

    public async Task<ChunkingSpecDefaults> GetChunkingDefaultsAsync(CancellationToken ct = default)
    {
        var json = await GetComponentConfigAsync(ChunkingDefaultsComponentKey, ct);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<ChunkingSpecDefaults>(json);
                if (parsed != null)
                {
                    return new ChunkingSpecDefaults(
                        string.IsNullOrWhiteSpace(parsed.DefaultDenseSpecId) ? "spec_chunk_default" : parsed.DefaultDenseSpecId,
                        string.IsNullOrWhiteSpace(parsed.DefaultLexicalSpecId) ? "spec_chunk_lexical_paragraph" : parsed.DefaultLexicalSpecId);
                }
            }
            catch { /* fallback to built-in defaults */ }
        }
        return new ChunkingSpecDefaults();
    }

    public Task SaveChunkingDefaultsAsync(ChunkingSpecDefaults defaults, CancellationToken ct = default)
    {
        var normalized = new ChunkingSpecDefaults(
            string.IsNullOrWhiteSpace(defaults.DefaultDenseSpecId) ? "spec_chunk_default" : defaults.DefaultDenseSpecId.Trim(),
            string.IsNullOrWhiteSpace(defaults.DefaultLexicalSpecId) ? "spec_chunk_lexical_paragraph" : defaults.DefaultLexicalSpecId.Trim());
        return SaveComponentConfigAsync(ChunkingDefaultsComponentKey, System.Text.Json.JsonSerializer.Serialize(normalized), ct);
    }

    public async Task<bool> DeleteChunkingSpecAsync(string specId, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM chunking_specs WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", specId);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetComponentConfigAsync(string componentKey, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT config_json FROM component_configs WHERE component_key = @key;";
        cmd.Parameters.AddWithValue("@key", componentKey);

        var res = await cmd.ExecuteScalarAsync(ct);
        return res != null && res != DBNull.Value ? res.ToString() : null;
    }

    public async Task SaveComponentConfigAsync(string componentKey, string configJson, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO component_configs (component_key, config_json, version, updated_at)
                VALUES (@key, @json, 1, datetime('now'))
                ON CONFLICT(component_key) DO UPDATE SET
                    config_json = excluded.config_json,
                    version = version + 1,
                    updated_at = excluded.updated_at;
            ";
            cmd.Parameters.AddWithValue("@key", componentKey);
            cmd.Parameters.AddWithValue("@json", configJson);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllComponentConfigsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT component_key, config_json FROM component_configs ORDER BY component_key ASC;";

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            dict[reader.GetString(0)] = reader.GetString(1);
        }
        return dict;
    }

    public async Task<bool> DeleteComponentConfigAsync(string componentKey, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM component_configs WHERE component_key = @key;";
            cmd.Parameters.AddWithValue("@key", componentKey);
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            return affected > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _gate.Dispose();
        _disposed = true;
    }
}
