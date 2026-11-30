using Microsoft.Data.Sqlite;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using System.Text.Json;

namespace ReferenceRAG.Storage;

public class SqliteGraphStore : IGraphStore, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _lock;
    private readonly bool _ownsResources;
    private bool _disposed;

    /// <summary>生产用：接受共享连接，与其他 Store 共用同一连接和锁。</summary>
    public SqliteGraphStore(SharedSqliteConnection sharedDb)
    {
        _connection = sharedDb.Connection;
        _lock = sharedDb.Lock;
        _ownsResources = false;
        EnsureTables();
    }

    /// <summary>兼容构造函数（测试 / 独立使用）。</summary>
    public SqliteGraphStore(string dbPath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        _lock = new SemaphoreSlim(1, 1);
        _ownsResources = true;
        EnsureTables();
    }

    private void EnsureTables()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS graph_nodes (
                id       TEXT PRIMARY KEY,
                title    TEXT NOT NULL DEFAULT '',
                type     TEXT NOT NULL DEFAULT 'document',
                chunk_ids TEXT NOT NULL DEFAULT '[]',
                metadata  TEXT NOT NULL DEFAULT '{}',
                origin    TEXT NOT NULL DEFAULT 'auto'
            );
            CREATE TABLE IF NOT EXISTS graph_edges (
                from_id     TEXT NOT NULL,
                to_id       TEXT NOT NULL,
                type        TEXT NOT NULL DEFAULT 'wikilink',
                line_number INTEGER NOT NULL DEFAULT 0,
                origin      TEXT NOT NULL DEFAULT 'auto',
                PRIMARY KEY (from_id, to_id, type)
            );
            CREATE INDEX IF NOT EXISTS idx_edges_from ON graph_edges(from_id);
            CREATE INDEX IF NOT EXISTS idx_edges_to   ON graph_edges(to_id);
            """;
        cmd.ExecuteNonQuery();

        EnsureOriginColumn(_connection, "graph_nodes");
        EnsureOriginColumn(_connection, "graph_edges");
    }

    internal static void EnsureOriginColumn(SqliteConnection conn, string tableName)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({tableName});";
        bool hasOrigin = false;
        using (var r = check.ExecuteReader())
        {
            while (r.Read())
            {
                if (string.Equals(r.GetString(1), "origin", StringComparison.OrdinalIgnoreCase))
                {
                    hasOrigin = true;
                    break;
                }
            }
        }
        if (!hasOrigin)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN origin TEXT NOT NULL DEFAULT 'auto';";
            alter.ExecuteNonQuery();
        }
    }

    public async Task UpsertNodeAsync(GraphNode node, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var origin = node.Metadata.TryGetValue("origin", out var o) &&
                         string.Equals(o, "manual", StringComparison.OrdinalIgnoreCase)
                ? "manual"
                : "auto";
            using var cmd = _connection.CreateCommand();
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
            cmd.ExecuteNonQuery();
        }
        finally { _lock.Release(); }
    }

    public async Task UpsertEdgesAsync(IEnumerable<GraphEdge> edges, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO graph_edges (from_id, to_id, type, line_number, origin)
                VALUES (@from, @to, @type, @line, @origin)
                ON CONFLICT(from_id, to_id, type) DO UPDATE SET
                    line_number = excluded.line_number,
                    origin      = CASE WHEN excluded.origin = 'manual' THEN 'manual' ELSE graph_edges.origin END
                """;
            var pFrom = cmd.Parameters.Add("@from", SqliteType.Text);
            var pTo   = cmd.Parameters.Add("@to",   SqliteType.Text);
            var pType = cmd.Parameters.Add("@type", SqliteType.Text);
            var pLine = cmd.Parameters.Add("@line", SqliteType.Integer);
            var pOrigin = cmd.Parameters.Add("@origin", SqliteType.Text);

            foreach (var e in edges)
            {
                pFrom.Value = e.FromId;
                pTo.Value   = e.ToId;
                pType.Value = e.Type;
                pLine.Value = e.LineNumber;
                pOrigin.Value = string.Equals(e.Origin, "manual", StringComparison.OrdinalIgnoreCase) ? "manual" : "auto";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteNodeAsync(string nodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM graph_nodes WHERE id = @id;
                DELETE FROM graph_edges WHERE from_id = @id OR to_id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", nodeId);
            cmd.ExecuteNonQuery();
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteOutgoingEdgesAsync(string nodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_edges WHERE from_id = @id";
            cmd.Parameters.AddWithValue("@id", nodeId);
            cmd.ExecuteNonQuery();
        }
        finally { _lock.Release(); }
    }

    public async Task<bool> DeleteEdgeAsync(string fromId, string toId, string type, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_edges WHERE from_id = @from AND to_id = @to AND type = @type;";
            cmd.Parameters.AddWithValue("@from", fromId);
            cmd.Parameters.AddWithValue("@to", toId);
            cmd.Parameters.AddWithValue("@type", type);
            var affected = cmd.ExecuteNonQuery();
            return affected > 0;
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteHeadingNodesAsync(string fileNodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            // fileNodeId 可能含路径（含 _ 或 %），LIKE 需转义通配符，避免误删其它节点
            var prefix = EscapeLikePattern(fileNodeId) + "#%";
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                DELETE FROM graph_edges WHERE from_id LIKE @p ESCAPE '\' OR to_id LIKE @p ESCAPE '\';
                DELETE FROM graph_nodes WHERE id LIKE @p ESCAPE '\';
            ";
            cmd.Parameters.AddWithValue("@p", prefix);
            cmd.ExecuteNonQuery();
        }
        finally { _lock.Release(); }
    }

    public async Task UpsertFileGraphAsync(
        string fileNodeId,
        GraphNode fileNode,
        IEnumerable<GraphNode> extraNodes,
        IEnumerable<GraphEdge> edges,
        CancellationToken ct = default)
    {
        var nodeList = extraNodes.ToList();
        var edgeList = edges.ToList();
        // fileNodeId 可能含 _ / %，LIKE 通配符转义后再拼接前缀（尾部 % 保留为前缀通配）
        var prefix   = EscapeLikePattern(fileNodeId) + "#%";

        await _lock.WaitAsync(ct);
        try
        {
            using var tx = _connection.BeginTransaction();

            // ── 清理旧数据 ──
            void Exec(string sql, Action<SqliteCommand>? bind = null)
            {
                using var c = _connection.CreateCommand();
                c.CommandText = sql;
                c.Transaction = tx;
                bind?.Invoke(c);
                c.ExecuteNonQuery();
            }

            Exec("DELETE FROM graph_edges WHERE from_id = @id",
                c => c.Parameters.AddWithValue("@id", fileNodeId));
            Exec("DELETE FROM graph_edges WHERE from_id LIKE @p ESCAPE '\\' OR to_id LIKE @p ESCAPE '\\'",
                c => c.Parameters.AddWithValue("@p", prefix));
            Exec("DELETE FROM graph_nodes WHERE id LIKE @p ESCAPE '\\'",
                c => c.Parameters.AddWithValue("@p", prefix));

            // ── 写节点（复用单条 Prepared Command，消除大文档循环内 CreateCommand 开销）──
            const string upsertNodeSql = """
                INSERT INTO graph_nodes (id, title, type, chunk_ids, metadata)
                VALUES (@id, @title, @type, @chunkIds, @metadata)
                ON CONFLICT(id) DO UPDATE SET
                    title     = excluded.title,
                    type      = excluded.type,
                    chunk_ids = excluded.chunk_ids,
                    metadata  = excluded.metadata
                """;

            using (var nc = _connection.CreateCommand())
            {
                nc.CommandText = upsertNodeSql;
                nc.Transaction = tx;
                var pId = nc.Parameters.Add("@id", SqliteType.Text);
                var pTitle = nc.Parameters.Add("@title", SqliteType.Text);
                var pType = nc.Parameters.Add("@type", SqliteType.Text);
                var pChunks = nc.Parameters.Add("@chunkIds", SqliteType.Text);
                var pMeta = nc.Parameters.Add("@metadata", SqliteType.Text);

                void BindAndExec(GraphNode node)
                {
                    pId.Value = node.Id;
                    pTitle.Value = node.Title;
                    pType.Value = node.Type;
                    pChunks.Value = JsonSerializer.Serialize(node.ChunkIds);
                    pMeta.Value = JsonSerializer.Serialize(node.Metadata);
                    nc.ExecuteNonQuery();
                }

                BindAndExec(fileNode);
                foreach (var n in nodeList) BindAndExec(n);
            }

            // ── 写边 ──
            if (edgeList.Count > 0)
            {
                const string upsertEdgeSql = """
                    INSERT INTO graph_edges (from_id, to_id, type, line_number)
                    VALUES (@from, @to, @type, @line)
                    ON CONFLICT(from_id, to_id, type) DO UPDATE SET line_number = excluded.line_number
                    """;
                using var ec = _connection.CreateCommand();
                ec.CommandText = upsertEdgeSql;
                ec.Transaction = tx;
                var pFrom = ec.Parameters.Add("@from", SqliteType.Text);
                var pTo   = ec.Parameters.Add("@to",   SqliteType.Text);
                var pType = ec.Parameters.Add("@type", SqliteType.Text);
                var pLine = ec.Parameters.Add("@line", SqliteType.Integer);
                foreach (var e in edgeList)
                {
                    pFrom.Value = e.FromId;
                    pTo.Value   = e.ToId;
                    pType.Value = e.Type;
                    pLine.Value = e.LineNumber;
                    ec.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
        catch { throw; }
        finally { _lock.Release(); }
    }

    public async Task<GraphNode?> GetNodeAsync(string nodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT id, title, type, chunk_ids, metadata FROM graph_nodes WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", nodeId);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadNode(reader) : null;
        }
        finally { _lock.Release(); }
    }

    public async Task<GraphTraversalResult> GetNeighborsAsync(
        string nodeId, int depth = 1, string[]? edgeTypes = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            depth = Math.Clamp(depth, 1, 3);
            var result = new GraphTraversalResult { RootId = nodeId, Depth = depth };
            var visited = new HashSet<string>();
            var queue = new Queue<(string id, int remainingDepth)>();
            queue.Enqueue((nodeId, depth));

            while (queue.Count > 0)
            {
                var (current, remaining) = queue.Dequeue();
                if (!visited.Add(current)) continue;

                var node = GetNodeInternal(current);
                if (node != null) result.Nodes.Add(node);

                if (remaining <= 0) continue;

                var edges = GetEdgesInternal(current, edgeTypes);
                foreach (var e in edges)
                {
                    result.Edges.Add(e);
                    var neighbor = e.FromId == current ? e.ToId : e.FromId;
                    if (!visited.Contains(neighbor))
                        queue.Enqueue((neighbor, remaining - 1));
                }
            }
            return result;
        }
        finally { _lock.Release(); }
    }

    public async Task<List<GraphNode>> SearchNodesAsync(string query, int limit = 10, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var nodes = new List<GraphNode>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT id, title, type, chunk_ids, metadata FROM graph_nodes
                WHERE title LIKE @q
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@q", $"%{query}%");
            cmd.Parameters.AddWithValue("@limit", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) nodes.Add(ReadNode(r));
            return nodes;
        }
        finally { _lock.Release(); }
    }

    public async Task<GraphStats> GetStatsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                  (SELECT COUNT(*)                            FROM graph_nodes)                    AS node_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'document')                      AS doc_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'tag')                           AS tag_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'heading')                       AS heading_count,
                  (SELECT COUNT(*) FROM graph_nodes WHERE type = 'external')                      AS external_count,
                  (SELECT COUNT(*)                            FROM graph_edges)                   AS edge_count
                """;
            using var r = cmd.ExecuteReader();
            r.Read();
            return new GraphStats
            {
                NodeCount    = r.GetInt32(0),
                DocCount     = r.GetInt32(1),
                TagCount     = r.GetInt32(2),
                HeadingCount = r.GetInt32(3),
                ExternalCount = r.GetInt32(4),
                EdgeCount    = r.GetInt32(5)
            };
        }
        finally { _lock.Release(); }
    }

    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM graph_edges; DELETE FROM graph_nodes;";
            cmd.ExecuteNonQuery();
        }
        finally { _lock.Release(); }
    }

    public async Task ClearAutoGeneratedAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            ClearAutoGeneratedOnConnection(_connection);
        }
        finally { _lock.Release(); }
    }

    internal static void ClearAutoGeneratedOnConnection(SqliteConnection conn)
    {
        EnsureOriginColumn(conn, "graph_nodes");
        EnsureOriginColumn(conn, "graph_edges");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM graph_edges WHERE origin != 'manual'; DELETE FROM graph_nodes WHERE origin != 'manual';";
        cmd.ExecuteNonQuery();
    }

    public async Task<int> ApplyCurationRulesInPlaceAsync(
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet rules,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            return ApplyCurationRulesOnConnection(_connection, rules);
        }
        finally { _lock.Release(); }
    }

    internal static int ApplyCurationRulesOnConnection(
        SqliteConnection conn,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet rules)
    {
        EnsureOriginColumn(conn, "graph_nodes");
        EnsureOriginColumn(conn, "graph_edges");
        int affected = 0;
        using var tx = conn.BeginTransaction();

        // 1. 删除停用词对应的自动实体节点及其边
        foreach (var sw in rules.Stopwords)
        {
            using var delE = conn.CreateCommand();
            delE.Transaction = tx;
            delE.CommandText = "DELETE FROM graph_edges WHERE origin != 'manual' AND (from_id IN (SELECT id FROM graph_nodes WHERE title = @t AND origin != 'manual' AND type != 'document') OR to_id IN (SELECT id FROM graph_nodes WHERE title = @t AND origin != 'manual' AND type != 'document'))";
            delE.Parameters.AddWithValue("@t", sw);
            affected += delE.ExecuteNonQuery();

            using var delN = conn.CreateCommand();
            delN.Transaction = tx;
            delN.CommandText = "DELETE FROM graph_nodes WHERE title = @t AND origin != 'manual' AND type != 'document'";
            delN.Parameters.AddWithValue("@t", sw);
            affected += delN.ExecuteNonQuery();
        }

        // 2. 类型修正
        foreach (var kv in rules.TypeOverrides)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE graph_nodes SET type = @type WHERE title = @t AND type != 'document' AND type != 'heading'";
            upd.Parameters.AddWithValue("@type", kv.Value);
            upd.Parameters.AddWithValue("@t", kv.Key);
            affected += upd.ExecuteNonQuery();
        }

        // 3. 别名归并：把 alias 节点边重指向标准节点，并删除旧 alias 节点
        foreach (var kv in rules.Aliases)
        {
            string aliasTitle = kv.Key;
            string canonicalTitle = kv.Value;

            string? targetId = null;
            using (var findTarget = conn.CreateCommand())
            {
                findTarget.Transaction = tx;
                findTarget.CommandText = "SELECT id FROM graph_nodes WHERE title = @t AND type != 'document' LIMIT 1";
                findTarget.Parameters.AddWithValue("@t", canonicalTitle);
                using var r = findTarget.ExecuteReader();
                if (r.Read()) targetId = r.GetString(0);
            }

            var aliasIds = new List<(string Id, string Type)>();
            using (var findAlias = conn.CreateCommand())
            {
                findAlias.Transaction = tx;
                findAlias.CommandText = "SELECT id, type FROM graph_nodes WHERE title = @t AND type != 'document'";
                findAlias.Parameters.AddWithValue("@t", aliasTitle);
                using var r = findAlias.ExecuteReader();
                while (r.Read()) aliasIds.Add((r.GetString(0), r.GetString(1)));
            }

            if (aliasIds.Count == 0) continue;

            if (targetId == null)
            {
                var inferredType = rules.Whitelist.GetValueOrDefault(canonicalTitle) ?? aliasIds[0].Type;
                targetId = $"entity:{inferredType}:{canonicalTitle}";
                using var insTarget = conn.CreateCommand();
                insTarget.Transaction = tx;
                insTarget.CommandText = "INSERT OR IGNORE INTO graph_nodes (id, title, type, chunk_ids, metadata, origin) VALUES (@id, @title, @type, '[]', '{}', 'auto')";
                insTarget.Parameters.AddWithValue("@id", targetId);
                insTarget.Parameters.AddWithValue("@title", canonicalTitle);
                insTarget.Parameters.AddWithValue("@type", inferredType);
                insTarget.ExecuteNonQuery();
            }

            foreach (var (aid, _) in aliasIds)
            {
                if (string.Equals(aid, targetId, StringComparison.Ordinal)) continue;

                using var mvOut = conn.CreateCommand();
                mvOut.Transaction = tx;
                mvOut.CommandText = """
                    INSERT OR IGNORE INTO graph_edges (from_id, to_id, type, line_number, origin)
                    SELECT @tid, to_id, type, line_number, origin FROM graph_edges WHERE from_id = @aid AND to_id != @tid;
                    INSERT OR IGNORE INTO graph_edges (from_id, to_id, type, line_number, origin)
                    SELECT from_id, @tid, type, line_number, origin FROM graph_edges WHERE to_id = @aid AND from_id != @tid;
                    DELETE FROM graph_edges WHERE from_id = @aid OR to_id = @aid;
                    DELETE FROM graph_nodes WHERE id = @aid AND origin != 'manual';
                    """;
                mvOut.Parameters.AddWithValue("@tid", targetId);
                mvOut.Parameters.AddWithValue("@aid", aid);
                affected += mvOut.ExecuteNonQuery();
            }
        }

        // 4. 白名单实体补建
        foreach (var kv in rules.Whitelist)
        {
            var id = $"entity:{kv.Value}:{kv.Key}";
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO graph_nodes (id, title, type, chunk_ids, metadata, origin)
                VALUES (@id, @title, @type, '[]', '{}', 'manual')
                ON CONFLICT(id) DO NOTHING
                """;
            ins.Parameters.AddWithValue("@id", id);
            ins.Parameters.AddWithValue("@title", kv.Key);
            ins.Parameters.AddWithValue("@type", kv.Value);
            affected += ins.ExecuteNonQuery();
        }

        tx.Commit();
        return affected;
    }

    public async Task ReplayManualOverridesAsync(
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet rules,
        CancellationToken ct = default)
    {
        await ApplyCurationRulesInPlaceAsync(rules, ct);
        await _lock.WaitAsync(ct);
        try
        {
            CleanupDanglingManualEdgesOnConnection(_connection);
        }
        finally { _lock.Release(); }
    }

    internal static void CleanupDanglingManualEdgesOnConnection(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        // 清理因文档被删除而产生的悬空手工边（仅当端点已彻底不存在时）
        cmd.CommandText = """
            DELETE FROM graph_edges
            WHERE origin = 'manual'
              AND (from_id NOT IN (SELECT id FROM graph_nodes) OR to_id NOT IN (SELECT id FROM graph_nodes));
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<int> CleanupOrphanNodesAsync(IEnumerable<string> validFileNodeIds, CancellationToken ct = default)
    {
        var validSet = validFileNodeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        await _lock.WaitAsync(ct);
        try
        {
            var orphanIds = new List<string>();

            // 1. document 节点：归一化路径不在 validFileNodeIds 中
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM graph_nodes WHERE type = 'document'";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    if (!validSet.Contains(id)) orphanIds.Add(id);
                }
            }

            // 2. heading 节点：前缀 document 已成孤儿
            var orphanDocSet = orphanIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT id FROM graph_nodes
                    WHERE type = 'heading'
                      AND instr(id, '#') > 0
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    var prefix = id[..id.IndexOf('#')];
                    if (orphanDocSet.Contains(prefix)) orphanIds.Add(id);
                }
            }

            using var tx = _connection.BeginTransaction();
            try
            {
                if (orphanIds.Count > 0)
                {
                    using var edgeCmd = _connection.CreateCommand();
                    edgeCmd.Transaction = tx;
                    edgeCmd.CommandText = "DELETE FROM graph_edges WHERE from_id = @id OR to_id = @id";
                    var ep = edgeCmd.Parameters.Add("@id", SqliteType.Text);

                    using var nodeCmd = _connection.CreateCommand();
                    nodeCmd.Transaction = tx;
                    nodeCmd.CommandText = "DELETE FROM graph_nodes WHERE id = @id";
                    var np = nodeCmd.Parameters.Add("@id", SqliteType.Text);

                    foreach (var id in orphanIds)
                    {
                        ep.Value = id; edgeCmd.ExecuteNonQuery();
                        np.Value = id; nodeCmd.ExecuteNonQuery();
                    }
                }

                // 3. 清理度数为 0 的孤立 tag 和 external 节点
                int cleanedTagsAndExternals = 0;
                using (var cleanCmd = _connection.CreateCommand())
                {
                    cleanCmd.Transaction = tx;
                    cleanCmd.CommandText = """
                        DELETE FROM graph_nodes
                        WHERE type IN ('tag', 'external')
                          AND id NOT IN (SELECT from_id FROM graph_edges)
                          AND id NOT IN (SELECT to_id FROM graph_edges)
                        """;
                    cleanedTagsAndExternals = cleanCmd.ExecuteNonQuery();
                }

                tx.Commit();
                return orphanIds.Count + cleanedTagsAndExternals;
            }
            catch { tx.Rollback(); throw; }
        }
        finally { _lock.Release(); }
    }

    // 内部方法（调用方已持锁）
    private GraphNode? GetNodeInternal(string nodeId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, title, type, chunk_ids, metadata FROM graph_nodes WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", nodeId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadNode(r) : null;
    }

    private List<GraphEdge> GetEdgesInternal(string nodeId, string[]? edgeTypes)
    {
        var edges = new List<GraphEdge>();
        var typeFilter = edgeTypes?.Length > 0
            ? $"AND type IN ({string.Join(",", edgeTypes.Select((_, i) => $"@t{i}"))})"
            : "";

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT from_id, to_id, type, line_number FROM graph_edges
            WHERE (from_id = @id OR to_id = @id) {typeFilter}
            """;
        cmd.Parameters.AddWithValue("@id", nodeId);
        if (edgeTypes != null)
            for (int i = 0; i < edgeTypes.Length; i++)
                cmd.Parameters.AddWithValue($"@t{i}", edgeTypes[i]);

        using var r = cmd.ExecuteReader();
        while (r.Read())
            edges.Add(new GraphEdge
            {
                FromId = r.GetString(0),
                ToId   = r.GetString(1),
                Type   = r.GetString(2),
                LineNumber = r.GetInt32(3)
            });
        return edges;
    }

    private static GraphNode ReadNode(SqliteDataReader r) => new()
    {
        Id       = r.GetString(0),
        Title    = r.GetString(1),
        Type     = r.GetString(2),
        ChunkIds = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? new(),
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(4)) ?? new()
    };

    /// <summary>
    /// 转义 LIKE 通配符（% _ \），配合 ESCAPE '\' 使用。
    /// 节点 ID 内含路径（含 _ / %）时必须转义，否则前缀匹配会误删其它节点。
    /// </summary>
    private static string EscapeLikePattern(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_");
    }

    public async Task<Dictionary<string, string>> GetDocumentHashesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { return GetDocumentHashesInternal(_connection); }
        finally { _lock.Release(); }
    }

    internal static Dictionary<string, string> GetDocumentHashesInternal(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, metadata FROM graph_nodes WHERE type = 'document'";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            var metaJson = r.IsDBNull(1) ? "{}" : r.GetString(1);
            var meta = JsonSerializer.Deserialize<Dictionary<string, string>>(metaJson);
            if (meta != null && meta.TryGetValue("contentHash", out var hash) && !string.IsNullOrEmpty(hash))
            {
                map[id] = hash;
            }
        }
        return map;
    }

    public async Task UpsertBatchFileGraphsAsync(IReadOnlyList<FileGraphUpsertItem> batch, CancellationToken ct = default)
    {
        if (batch == null || batch.Count == 0) return;
        await _lock.WaitAsync(ct);
        try { UpsertBatchFileGraphsInternal(_connection, batch); }
        finally { _lock.Release(); }
    }

    internal static void UpsertBatchFileGraphsInternal(SqliteConnection conn, IReadOnlyList<FileGraphUpsertItem> batch)
    {
        if (batch == null || batch.Count == 0) return;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -65536;";
            pragma.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();

        using var delOutCmd = conn.CreateCommand();
        delOutCmd.Transaction = tx;
        delOutCmd.CommandText = "DELETE FROM graph_edges WHERE from_id = @id";
        var pDelOutId = delOutCmd.Parameters.Add("@id", SqliteType.Text);

        using var delSubEdgeCmd = conn.CreateCommand();
        delSubEdgeCmd.Transaction = tx;
        delSubEdgeCmd.CommandText = "DELETE FROM graph_edges WHERE from_id LIKE @p ESCAPE '\\' OR to_id LIKE @p ESCAPE '\\'";
        var pDelSubEdge = delSubEdgeCmd.Parameters.Add("@p", SqliteType.Text);

        using var delSubNodeCmd = conn.CreateCommand();
        delSubNodeCmd.Transaction = tx;
        delSubNodeCmd.CommandText = "DELETE FROM graph_nodes WHERE id LIKE @p ESCAPE '\\'";
        var pDelSubNode = delSubNodeCmd.Parameters.Add("@p", SqliteType.Text);

        using var nc = conn.CreateCommand();
        nc.Transaction = tx;
        nc.CommandText = """
            INSERT INTO graph_nodes (id, title, type, chunk_ids, metadata)
            VALUES (@id, @title, @type, @chunkIds, @metadata)
            ON CONFLICT(id) DO UPDATE SET
                title     = excluded.title,
                type      = excluded.type,
                chunk_ids = excluded.chunk_ids,
                metadata  = excluded.metadata
            """;
        var pId = nc.Parameters.Add("@id", SqliteType.Text);
        var pTitle = nc.Parameters.Add("@title", SqliteType.Text);
        var pType = nc.Parameters.Add("@type", SqliteType.Text);
        var pChunks = nc.Parameters.Add("@chunkIds", SqliteType.Text);
        var pMeta = nc.Parameters.Add("@metadata", SqliteType.Text);

        using var ec = conn.CreateCommand();
        ec.Transaction = tx;
        ec.CommandText = """
            INSERT INTO graph_edges (from_id, to_id, type, line_number)
            VALUES (@from, @to, @type, @line)
            ON CONFLICT(from_id, to_id, type) DO UPDATE SET line_number = excluded.line_number
            """;
        var pFrom = ec.Parameters.Add("@from", SqliteType.Text);
        var pTo = ec.Parameters.Add("@to", SqliteType.Text);
        var pEType = ec.Parameters.Add("@type", SqliteType.Text);
        var pLine = ec.Parameters.Add("@line", SqliteType.Integer);

        foreach (var item in batch)
        {
            if (!item.SkipDelete)
            {
                var prefix = EscapeLikePattern(item.FileNodeId) + "#%";
                pDelOutId.Value = item.FileNodeId;
                delOutCmd.ExecuteNonQuery();

                pDelSubEdge.Value = prefix;
                delSubEdgeCmd.ExecuteNonQuery();

                pDelSubNode.Value = prefix;
                delSubNodeCmd.ExecuteNonQuery();
            }

            void BindNode(GraphNode node)
            {
                pId.Value = node.Id;
                pTitle.Value = node.Title;
                pType.Value = node.Type;
                pChunks.Value = JsonSerializer.Serialize(node.ChunkIds);
                pMeta.Value = JsonSerializer.Serialize(node.Metadata);
                nc.ExecuteNonQuery();
            }

            BindNode(item.FileNode);
            foreach (var n in item.ExtraNodes) BindNode(n);

            foreach (var e in item.Edges)
            {
                pFrom.Value = e.FromId;
                pTo.Value = e.ToId;
                pEType.Value = e.Type;
                pLine.Value = e.LineNumber;
                ec.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    public async Task<GraphViewResult> GetGraphViewAsync(GraphViewFilter filter, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { return GetGraphViewInternal(_connection, filter); }
        finally { _lock.Release(); }
    }

    internal static GraphViewResult GetGraphViewInternal(SqliteConnection conn, GraphViewFilter filter)
    {
        int maxNodes = Math.Clamp(filter.MaxNodes, 50, 15000);
        var allowedTypes = filter.Types?.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var allNodes = new Dictionary<string, (string Title, string Type)>(StringComparer.Ordinal);
        using (var nCmd = conn.CreateCommand())
        {
            nCmd.CommandText = "SELECT id, title, type FROM graph_nodes";
            using var r = nCmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                var title = r.GetString(1);
                var type = r.GetString(2);
                if (!filter.IncludeHeadings && string.Equals(type, "heading", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (allowedTypes != null && allowedTypes.Count > 0 && !allowedTypes.Contains(type))
                    continue;
                allNodes[id] = (title, type);
            }
        }

        var allEdges = new List<GraphEdge>();
        var degreeMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var weightMap = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var eCmd = conn.CreateCommand())
        {
            eCmd.CommandText = "SELECT from_id, to_id, type, line_number FROM graph_edges";
            using var r = eCmd.ExecuteReader();
            while (r.Read())
            {
                var fromId = r.GetString(0);
                var toId = r.GetString(1);
                var edgeType = r.GetString(2);
                if (!filter.IncludeHeadings && string.Equals(edgeType, "has_heading", StringComparison.OrdinalIgnoreCase))
                    continue;
                int lineOrWeight = Math.Max(1, r.GetInt32(3));
                degreeMap[fromId] = degreeMap.GetValueOrDefault(fromId) + 1;
                degreeMap[toId] = degreeMap.GetValueOrDefault(toId) + 1;
                if (string.Equals(edgeType, "mentions", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(edgeType, "co_occurs", StringComparison.OrdinalIgnoreCase))
                {
                    weightMap[fromId] = weightMap.GetValueOrDefault(fromId) + lineOrWeight;
                    weightMap[toId] = weightMap.GetValueOrDefault(toId) + lineOrWeight;
                }
                else
                {
                    weightMap[fromId] = weightMap.GetValueOrDefault(fromId) + 1;
                    weightMap[toId] = weightMap.GetValueOrDefault(toId) + 1;
                }
                if (!allNodes.ContainsKey(fromId) || !allNodes.ContainsKey(toId)) continue;
                allEdges.Add(new GraphEdge
                {
                    FromId = fromId,
                    ToId = toId,
                    Type = edgeType,
                    LineNumber = lineOrWeight
                });
            }
        }

        HashSet<string>? focusIds = null;
        if (!string.IsNullOrWhiteSpace(filter.DocumentId) || !string.IsNullOrWhiteSpace(filter.PathPrefix))
        {
            var seeds = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(filter.DocumentId) && allNodes.ContainsKey(filter.DocumentId))
            {
                seeds.Add(filter.DocumentId);
            }
            if (!string.IsNullOrWhiteSpace(filter.PathPrefix))
            {
                foreach (var kv in allNodes)
                {
                    if (string.Equals(kv.Value.Type, "document", StringComparison.OrdinalIgnoreCase) &&
                        kv.Key.Contains(filter.PathPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        seeds.Add(kv.Key);
                    }
                }
            }

            focusIds = new HashSet<string>(seeds, StringComparer.Ordinal);
            if (filter.IncludeHeadings)
            {
                // 多级目录（文档 -> 卷 -> 章）时先沿 has_heading 展开全部子章节
                bool added;
                do
                {
                    added = false;
                    foreach (var e in allEdges)
                    {
                        if (string.Equals(e.Type, "has_heading", StringComparison.OrdinalIgnoreCase) &&
                            focusIds.Contains(e.FromId) &&
                            focusIds.Add(e.ToId))
                        {
                            added = true;
                        }
                    }
                } while (added);
            }

            var hopSeeds = new HashSet<string>(focusIds, StringComparer.Ordinal);
            foreach (var e in allEdges)
            {
                if (hopSeeds.Contains(e.FromId)) focusIds.Add(e.ToId);
                else if (hopSeeds.Contains(e.ToId)) focusIds.Add(e.FromId);
            }
        }

        var candidates = allNodes
            .Where(kv => focusIds == null || focusIds.Contains(kv.Key))
            .Select(kv => new GraphViewNode(
                kv.Key,
                kv.Value.Title,
                kv.Value.Type,
                degreeMap.GetValueOrDefault(kv.Key),
                weightMap.GetValueOrDefault(kv.Key)))
            .Where(n => filter.IncludeOrphans || n.Degree > 0 || (focusIds != null && n.Id == filter.DocumentId))
            .OrderByDescending(n => n.Id == filter.DocumentId ? int.MaxValue : n.Degree)
            .ThenBy(n => n.Title, StringComparer.Ordinal)
            .ToList();

        int totalMatching = candidates.Count;
        bool truncated = totalMatching > maxNodes;
        List<GraphViewNode> selectedNodes;
        if (!truncated)
        {
            selectedNodes = candidates;
        }
        else if (filter.IncludeHeadings)
        {
            // 开启章节显示时保留章节配额，避免低度数章节节点被高频实体全部挤出 Top-N
            int headingQuota = focusIds != null ? maxNodes / 2 : Math.Max(40, maxNodes / 4);
            var headingNodes = candidates
                .Where(n => string.Equals(n.Type, "heading", StringComparison.OrdinalIgnoreCase))
                .Take(headingQuota)
                .ToList();
            int remaining = Math.Max(0, maxNodes - headingNodes.Count);
            selectedNodes = candidates
                .Where(n => !string.Equals(n.Type, "heading", StringComparison.OrdinalIgnoreCase))
                .Take(remaining)
                .Concat(headingNodes)
                .ToList();
        }
        else
        {
            selectedNodes = candidates.Take(maxNodes).ToList();
        }
        var selectedSet = selectedNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);

        var selectedEdges = allEdges
            .Where(e => selectedSet.Contains(e.FromId) && selectedSet.Contains(e.ToId))
            .ToList();

        return new GraphViewResult(selectedNodes, selectedEdges, totalMatching, truncated);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_ownsResources)
        {
            _lock.Dispose();
            _connection.Dispose();
        }
        _disposed = true;
    }
}
