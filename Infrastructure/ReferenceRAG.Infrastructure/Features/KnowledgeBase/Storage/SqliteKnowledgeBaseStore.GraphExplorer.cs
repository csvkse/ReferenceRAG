using Microsoft.Data.Sqlite;
using ReferenceRAG.Core.Models;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Storage;

public sealed partial class SqliteKnowledgeBaseStore
{
    // Only publish canonical entity identifiers. Imported/manual path-like IDs stay internal.
    private const string PublicEntity = """
        n.type IN ('person','location','org','organization','term','concept','tag')
        AND (n.id = 'entity:' || n.type || ':' || n.title OR (n.type = 'tag' AND n.id = '#' || n.title))
        AND instr(n.title, '/') = 0 AND instr(n.title, char(92)) = 0
        """;

    private const string RelativeSourceKey = """
        length(d.source_key) > 0 AND instr(d.source_key, ':') = 0 AND instr(d.source_key, char(92)) = 0
        AND substr(d.source_key, 1, 1) <> '/' AND instr('/' || d.source_key || '/', '/../') = 0
        AND instr('/' || d.source_key || '/', '/./') = 0
        """;

    private const string UniqueDocument = """
        NOT EXISTS (SELECT 1 FROM documents other WHERE other.source_key = d.source_key AND other.id <> d.id)
        """;

    public async Task<List<GraphEntityRow>> ListGraphEntitiesAsync(string? query, string[] types, string? documentId,
        string? pathContains, string? afterTitle, string? afterId, int limit, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 5;
        var typeFilter = SetExplorerFilter(cmd, "n.type", "type", types);
        cmd.CommandText = $"""
            SELECT n.id, n.title, n.type FROM graph_nodes n
            WHERE {PublicEntity} {typeFilter}
              AND (@query IS NULL OR n.title LIKE @query ESCAPE char(92))
              AND (@afterId IS NULL OR (n.title, n.id) > (@afterTitle, @afterId))
              AND ((@documentId IS NULL AND @path IS NULL) OR EXISTS (
                  SELECT 1 FROM graph_edges e
                  JOIN graph_nodes book ON book.id=e.from_id AND book.type='document'
                  JOIN documents d ON d.source_key=book.id
                  WHERE e.to_id=n.id AND e.type='mentions'
                    AND (@documentId IS NULL OR d.id=@documentId)
                    AND (@path IS NULL OR d.source_key LIKE @path ESCAPE char(92))
                    AND {RelativeSourceKey} AND {UniqueDocument}
              ))
            ORDER BY n.title, n.id LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@query", LikePattern(query));
        cmd.Parameters.AddWithValue("@path", LikePattern(pathContains));
        BindExplorerPage(cmd, afterTitle, afterId, limit);
        cmd.Parameters.AddWithValue("@documentId", (object?)documentId ?? DBNull.Value);
        return await ReadExplorerRowsAsync(cmd, r => new GraphEntityRow(r.GetString(0), r.GetString(1), r.GetString(2)), ct);
    }

    public async Task<List<GraphAppearanceRow>?> ListGraphAppearancesAsync(string nodeId, string? afterTitle,
        string? afterId, int limit, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 5;
        if (!await BindExistingEntityAsync(cmd, nodeId, ct))
            return null;
        cmd.CommandText = $"""
            SELECT d.id, COALESCE(NULLIF(d.title, ''), book.title) AS display_title, d.connector_id, d.source_key
            FROM graph_edges e
            JOIN graph_nodes book ON book.id=e.from_id AND book.type='document'
            JOIN documents d ON d.source_key=book.id
            WHERE e.to_id=@id AND e.type='mentions' AND {RelativeSourceKey} AND {UniqueDocument}
              AND (@afterId IS NULL OR (COALESCE(NULLIF(d.title, ''), book.title), d.id) > (@afterTitle, @afterId))
            ORDER BY display_title, d.id LIMIT @limit
            """;
        BindExplorerPage(cmd, afterTitle, afterId, limit);
        return await ReadExplorerRowsAsync(cmd, r => new GraphAppearanceRow(r.GetString(0), r.GetString(1),
            r.GetString(2), r.GetString(3)), ct);
    }

    public async Task<List<GraphRelationRow>?> ListGraphRelationsAsync(string nodeId, string[] edgeTypes,
        string[] neighborTypes, GraphRelationPosition? after, int limit, CancellationToken ct = default)
    {
        await InitializeAsync(ct);
        using var conn = CreateConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 5;
        if (!await BindExistingEntityAsync(cmd, nodeId, ct))
            return null;
        var edgeFilter = SetExplorerFilter(cmd, "e.type", "edge", edgeTypes);
        var neighborFilter = SetExplorerFilter(cmd, "n.type", "neighbor", neighborTypes);
        cmd.CommandText = $"""
            WITH neighbors AS (
              SELECT e.from_id, e.to_id, e.type, e.line_number, e.origin, e.to_id AS neighbor_id
              FROM graph_edges e WHERE e.from_id=@id
              UNION ALL
              SELECT e.from_id, e.to_id, e.type, e.line_number, e.origin, e.from_id
              FROM graph_edges e WHERE e.to_id=@id AND e.from_id<>@id
            )
            SELECT e.from_id, e.to_id, e.type, n.id, n.title, n.type,
                   CASE WHEN e.type IN ('mentions','co_occurs') AND e.origin='auto' THEN e.line_number END
            FROM neighbors e JOIN graph_nodes n ON n.id=e.neighbor_id
            WHERE {PublicEntity} {edgeFilter} {neighborFilter}
              AND (@from IS NULL OR (e.from_id,e.to_id,e.type) > (@from,@to,@type))
            ORDER BY e.from_id,e.to_id,e.type LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@from", (object?)after?.FromId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@to", (object?)after?.ToId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@type", (object?)after?.Type ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@limit", limit);
        return await ReadExplorerRowsAsync(cmd, r =>
        {
            var from = r.GetString(0);
            var to = r.GetString(1);
            var direction = from == nodeId ? to == nodeId ? "self" : "out" : "in";
            return new GraphRelationRow(from, to, r.GetString(2),
                new GraphEntityRow(r.GetString(3), r.GetString(4), r.GetString(5)),
                direction, r.IsDBNull(6) ? null : r.GetInt32(6));
        }, ct);
    }

    private static async Task<bool> BindExistingEntityAsync(SqliteCommand cmd, string nodeId, CancellationToken ct)
    {
        cmd.CommandText = $"SELECT 1 FROM graph_nodes n WHERE n.id=@id AND {PublicEntity}";
        cmd.Parameters.AddWithValue("@id", nodeId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static string SetExplorerFilter(SqliteCommand cmd, string column, string prefix, string[] values)
    {
        if (values.Length == 0)
            return "";
        var parameters = new string[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            parameters[i] = $"@{prefix}{i}";
            cmd.Parameters.AddWithValue(parameters[i], values[i]);
        }
        return $"AND {column} IN ({string.Join(",", parameters)})";
    }

    private static void BindExplorerPage(SqliteCommand cmd, string? afterTitle, string? afterId, int limit)
    {
        cmd.Parameters.AddWithValue("@afterTitle", (object?)afterTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@afterId", (object?)afterId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@limit", limit);
    }

    private static object LikePattern(string? query) => query == null
        ? DBNull.Value
        : $"%{query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

    private static async Task<List<T>> ReadExplorerRowsAsync<T>(SqliteCommand cmd, Func<SqliteDataReader, T> map,
        CancellationToken ct)
    {
        using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct))
            rows.Add(map(reader));
        return rows;
    }
}
