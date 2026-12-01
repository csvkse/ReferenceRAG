using Microsoft.Data.Sqlite;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;

namespace ReferenceRAG.Infrastructure.Features.Graph.Services;

/// <summary>
/// 图谱存储只读查询共享辅助类：消除 N+1 节点读取并统一实体轻量聚合查询。
/// </summary>
internal static class GraphStoreQueryHelper
{
    private const int BatchSize = 400;

    internal static List<GraphNode> GetNodesBatch(
        IEnumerable<string> ids,
        SqliteConnection conn,
        Func<SqliteDataReader, GraphNode> readNode)
    {
        var idList = ids.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var results = new List<GraphNode>(idList.Count);
        if (idList.Count == 0) return results;

        for (int offset = 0; offset < idList.Count; offset += BatchSize)
        {
            int count = Math.Min(BatchSize, idList.Count - offset);
            using var cmd = conn.CreateCommand();
            var paramNames = new string[count];
            for (int i = 0; i < count; i++)
            {
                paramNames[i] = $"@p{i}";
                cmd.Parameters.AddWithValue(paramNames[i], idList[offset + i]);
            }
            cmd.CommandText = $"SELECT id, title, type, chunk_ids, metadata FROM graph_nodes WHERE id IN ({string.Join(",", paramNames)})";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(readNode(reader));
            }
        }
        return results;
    }

    internal static GraphTraversalResult GetNeighbors(
        string nodeId,
        int depth,
        string[]? edgeTypes,
        SqliteConnection conn,
        Func<SqliteDataReader, GraphNode> readNode)
    {
        depth = Math.Clamp(depth, 1, 3);
        var result = new GraphTraversalResult { RootId = nodeId, Depth = depth };
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var edgeSet = new HashSet<(string from, string to, string type)>();
        var frontier = new List<string> { nodeId };

        for (int level = 0; level <= depth && frontier.Count > 0; level++)
        {
            var levelIds = frontier.Where(visited.Add).ToList();
            if (levelIds.Count == 0) break;

            var nodes = GetNodesBatch(levelIds, conn, readNode);
            result.Nodes.AddRange(nodes);

            if (level == depth) break;

            var nextFrontier = new List<string>();
            foreach (var current in levelIds)
            {
                var edges = GetEdgesInternal(current, edgeTypes, conn);
                foreach (var e in edges)
                {
                    if (edgeSet.Add((e.FromId, e.ToId, e.Type)))
                        result.Edges.Add(e);
                    var neighbor = e.FromId == current ? e.ToId : e.FromId;
                    if (!visited.Contains(neighbor))
                        nextFrontier.Add(neighbor);
                }
            }
            frontier = nextFrontier;
        }

        return result;
    }

    internal static List<GraphNode> SearchNodes(
        string query,
        int limit,
        bool includeIdLike,
        SqliteConnection conn,
        Func<SqliteDataReader, GraphNode> readNode)
    {
        var nodes = new List<GraphNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 优先走 idx_graph_nodes_title 索引精确匹配，命中即减少全表扫描开销
        using (var exactCmd = conn.CreateCommand())
        {
            exactCmd.CommandText = """
                SELECT id, title, type, chunk_ids, metadata FROM graph_nodes
                WHERE title = @exact
                LIMIT @limit
                """;
            exactCmd.Parameters.AddWithValue("@exact", query);
            exactCmd.Parameters.AddWithValue("@limit", limit);
            using var r = exactCmd.ExecuteReader();
            while (r.Read())
            {
                var n = readNode(r);
                if (seen.Add(n.Id)) nodes.Add(n);
            }
        }

        if (nodes.Count >= limit) return nodes;

        using (var likeCmd = conn.CreateCommand())
        {
            likeCmd.CommandText = includeIdLike
                ? """
                  SELECT id, title, type, chunk_ids, metadata FROM graph_nodes
                  WHERE title LIKE @q OR id LIKE @q
                  LIMIT @limit
                  """
                : """
                  SELECT id, title, type, chunk_ids, metadata FROM graph_nodes
                  WHERE title LIKE @q
                  LIMIT @limit
                  """;
            likeCmd.Parameters.AddWithValue("@q", $"%{query}%");
            likeCmd.Parameters.AddWithValue("@limit", limit + seen.Count);
            using var r = likeCmd.ExecuteReader();
            while (r.Read() && nodes.Count < limit)
            {
                var n = readNode(r);
                if (seen.Add(n.Id)) nodes.Add(n);
            }
        }

        return nodes;
    }

    internal static GraphEntitySummary? GetEntitySummary(
        string? nodeId,
        string? name,
        int relatedLimit,
        SqliteConnection conn)
    {
        relatedLimit = Math.Clamp(relatedLimit, 1, 20);
        (string id, string title, string type)? target = null;

        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, title, type FROM graph_nodes WHERE id = @id LIMIT 1";
            cmd.Parameters.AddWithValue("@id", nodeId);
            using var r = cmd.ExecuteReader();
            if (r.Read()) target = (r.GetString(0), r.GetString(1), r.GetString(2));
        }

        if (target == null && !string.IsNullOrWhiteSpace(name))
        {
            using var exactCmd = conn.CreateCommand();
            exactCmd.CommandText = """
                SELECT id, title, type FROM graph_nodes
                WHERE title = @name AND LOWER(type) NOT IN ('document', 'heading')
                LIMIT 1
                """;
            exactCmd.Parameters.AddWithValue("@name", name);
            using var r = exactCmd.ExecuteReader();
            if (r.Read()) target = (r.GetString(0), r.GetString(1), r.GetString(2));
        }

        if (target == null && !string.IsNullOrWhiteSpace(name))
        {
            using var likeCmd = conn.CreateCommand();
            likeCmd.CommandText = """
                SELECT id, title, type FROM graph_nodes
                WHERE title LIKE @q AND LOWER(type) NOT IN ('document', 'heading')
                LIMIT 1
                """;
            likeCmd.Parameters.AddWithValue("@q", $"%{name}%");
            using var r = likeCmd.ExecuteReader();
            if (r.Read()) target = (r.GetString(0), r.GetString(1), r.GetString(2));
        }

        if (target == null) return null;

        var map = GetEntitySummariesBatch(new[] { target.Value.id }, relatedLimit, conn);
        if (map.TryGetValue(target.Value.id, out var summary))
            return summary;

        return new GraphEntitySummary(
            target.Value.id,
            target.Value.title,
            target.Value.type,
            0,
            0,
            Array.Empty<GraphRelatedEntitySummary>());
    }

    internal static Dictionary<string, GraphEntitySummary> GetEntitySummariesBatch(
        IEnumerable<string> nodeIds,
        int relatedLimit,
        SqliteConnection conn)
    {
        relatedLimit = Math.Clamp(relatedLimit, 1, 20);
        var idList = nodeIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, GraphEntitySummary>(StringComparer.Ordinal);
        if (idList.Count == 0) return result;

        for (int offset = 0; offset < idList.Count; offset += BatchSize)
        {
            int count = Math.Min(BatchSize, idList.Count - offset);
            var batch = idList.GetRange(offset, count);

            var metaMap = new Dictionary<string, (string Title, string Type)>(StringComparer.Ordinal);
            var countsMap = new Dictionary<string, (int Docs, int Chapters)>(StringComparer.Ordinal);
            var relatedMap = new Dictionary<string, List<GraphRelatedEntitySummary>>(StringComparer.Ordinal);
            var seenRelNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            // 1. 批量读取目标节点基础信息
            using (var metaCmd = conn.CreateCommand())
            {
                var pNames = BindIdParams(metaCmd, batch);
                metaCmd.CommandText = $"SELECT id, title, type FROM graph_nodes WHERE id IN ({pNames})";
                using var r = metaCmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    metaMap[id] = (r.GetString(1), r.GetString(2));
                }
            }

            if (metaMap.Count == 0) continue;

            // 2. 单次 SQL 聚合统计关联 document / heading 数量（不反序列化邻接节点内容）
            using (var cntCmd = conn.CreateCommand())
            {
                var pNames = BindIdParams(cntCmd, batch);
                cntCmd.CommandText = $"""
                    SELECT src_id, n_type, COUNT(DISTINCT nb_id) FROM (
                        SELECT e.from_id AS src_id, n.id AS nb_id, LOWER(n.type) AS n_type
                        FROM graph_edges e
                        JOIN graph_nodes n ON n.id = e.to_id
                        WHERE e.from_id IN ({pNames}) AND e.to_id != e.from_id AND LOWER(n.type) IN ('document', 'heading')
                        UNION ALL
                        SELECT e.to_id AS src_id, n.id AS nb_id, LOWER(n.type) AS n_type
                        FROM graph_edges e
                        JOIN graph_nodes n ON n.id = e.from_id
                        WHERE e.to_id IN ({pNames}) AND e.from_id != e.to_id AND LOWER(n.type) IN ('document', 'heading')
                    )
                    GROUP BY src_id, n_type
                    """;
                using var r = cntCmd.ExecuteReader();
                while (r.Read())
                {
                    var srcId = r.GetString(0);
                    var nType = r.GetString(1);
                    var cnt = r.GetInt32(2);
                    var prev = countsMap.GetValueOrDefault(srcId);
                    countsMap[srcId] = nType == "document"
                        ? (prev.Docs + cnt, prev.Chapters)
                        : (prev.Docs, prev.Chapters + cnt);
                }
            }

            // 3. 单次 SQL 抓取邻接实体候选，按 src_id 截断至 relatedLimit
            using (var relCmd = conn.CreateCommand())
            {
                var pNames = BindIdParams(relCmd, batch);
                relCmd.CommandText = $"""
                    SELECT DISTINCT src_id, nb_title, nb_type FROM (
                        SELECT e.from_id AS src_id, n.title AS nb_title, LOWER(n.type) AS nb_type
                        FROM graph_edges e
                        JOIN graph_nodes n ON n.id = e.to_id
                        WHERE e.from_id IN ({pNames}) AND e.to_id != e.from_id
                          AND LOWER(n.type) IN ('person', 'location', 'org', 'organization', 'term', 'concept')
                        UNION ALL
                        SELECT e.to_id AS src_id, n.title AS nb_title, LOWER(n.type) AS nb_type
                        FROM graph_edges e
                        JOIN graph_nodes n ON n.id = e.from_id
                        WHERE e.to_id IN ({pNames}) AND e.from_id != e.to_id
                          AND LOWER(n.type) IN ('person', 'location', 'org', 'organization', 'term', 'concept')
                    )
                    """;
                using var r = relCmd.ExecuteReader();
                while (r.Read())
                {
                    var srcId = r.GetString(0);
                    var nbTitle = r.GetString(1);
                    var nbType = r.GetString(2);
                    if (string.IsNullOrWhiteSpace(nbTitle)) continue;
                    if (metaMap.TryGetValue(srcId, out var srcMeta) &&
                        string.Equals(srcMeta.Title, nbTitle, StringComparison.Ordinal))
                        continue;

                    if (!seenRelNames.TryGetValue(srcId, out var seen))
                    {
                        seen = new HashSet<string>(StringComparer.Ordinal);
                        seenRelNames[srcId] = seen;
                    }
                    if (!seen.Add(nbTitle)) continue;

                    if (!relatedMap.TryGetValue(srcId, out var list))
                    {
                        list = new List<GraphRelatedEntitySummary>(relatedLimit);
                        relatedMap[srcId] = list;
                    }
                    if (list.Count < relatedLimit)
                    {
                        list.Add(new GraphRelatedEntitySummary(nbTitle, nbType));
                    }
                }
            }

            foreach (var (id, meta) in metaMap)
            {
                var cnt = countsMap.GetValueOrDefault(id);
                var rels = relatedMap.TryGetValue(id, out var list)
                    ? (IReadOnlyList<GraphRelatedEntitySummary>)list
                    : Array.Empty<GraphRelatedEntitySummary>();
                result[id] = new GraphEntitySummary(id, meta.Title, meta.Type, cnt.Docs, cnt.Chapters, rels);
            }
        }

        return result;
    }

    private static string BindIdParams(SqliteCommand cmd, List<string> batch)
    {
        var names = new string[batch.Count];
        for (int i = 0; i < batch.Count; i++)
        {
            names[i] = $"@p{i}";
            cmd.Parameters.AddWithValue(names[i], batch[i]);
        }
        return string.Join(",", names);
    }

    private static List<GraphEdge> GetEdgesInternal(string id, string[]? types, SqliteConnection conn)
    {
        var edges = new List<GraphEdge>();
        using var cmd = conn.CreateCommand();
        if (types == null || types.Length == 0)
        {
            cmd.CommandText = "SELECT from_id, to_id, type, line_number FROM graph_edges WHERE from_id = @id OR to_id = @id";
        }
        else
        {
            var inClause = string.Join(",", types.Select((_, i) => $"@t{i}"));
            cmd.CommandText = $"SELECT from_id, to_id, type, line_number FROM graph_edges WHERE (from_id = @id OR to_id = @id) AND type IN ({inClause})";
            for (int i = 0; i < types.Length; i++)
                cmd.Parameters.AddWithValue($"@t{i}", types[i]);
        }
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            edges.Add(new GraphEdge
            {
                FromId = reader.GetString(0),
                ToId = reader.GetString(1),
                Type = reader.GetString(2),
                LineNumber = reader.GetInt32(3)
            });
        }
        return edges;
    }
}
