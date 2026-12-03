using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

public partial class GraphController
{
    private static readonly string[] ExplorerEntityTypes = ["person", "location", "org", "organization", "term", "concept", "tag"];

    [HttpGet("explorer/entities")]
    public async Task<IActionResult> GetExplorerEntities([FromQuery] string kbId, [FromQuery] string? q,
        [FromQuery] string? types, [FromQuery] string? documentId, [FromQuery] string? pathContains,
        [FromQuery] string? cursor, [FromQuery] int limit = 25, CancellationToken ct = default)
    {
        q = NormalizeExplorerFilter(q);
        pathContains = NormalizeExplorerFilter(pathContains);
        var typeList = SplitExplorerTypes(types);
        var key = ExplorerCursorKey(nameof(GetExplorerEntities), kbId, q, types, documentId, pathContains);
        if (q?.Length > 128 || pathContains?.Length > 256 || documentId?.Length > 256 ||
            !typeList.All(ExplorerEntityTypes.Contains) || !TryReadExplorerCursor(cursor, key, 2, out var position))
            return BadRequest(new { error = "实体筛选条件或分页位置无效。" });

        return await WithExplorerStoreAsync(kbId, async store =>
        {
            limit = Math.Clamp(limit, 1, 100);
            if (documentId != null && await store.GetDocumentByIdAsync(documentId, ct) == null)
                return NotFound(new { error = "文档已不存在。" });
            var rows = await store.ListGraphEntitiesAsync(q, typeList, documentId, pathContains,
                position?[0], position?[1], limit + 1, ct);
            return ExplorerPage(rows, limit, key, row => [row.Title, row.NodeId]);
        }, ct);
    }

    [HttpGet("explorer/appearances")]
    public async Task<IActionResult> GetExplorerAppearances([FromQuery] string kbId, [FromQuery] string nodeId,
        [FromQuery] string? cursor, [FromQuery] int limit = 25, CancellationToken ct = default)
    {
        var key = ExplorerCursorKey(nameof(GetExplorerAppearances), kbId, nodeId);
        if (string.IsNullOrWhiteSpace(nodeId) || nodeId.Length > 512 ||
            !TryReadExplorerCursor(cursor, key, 2, out var position))
            return BadRequest(new { error = "实体或分页位置无效。" });

        return await WithExplorerStoreAsync(kbId, async store =>
        {
            limit = Math.Clamp(limit, 1, 100);
            var rows = await store.ListGraphAppearancesAsync(nodeId, position?[0], position?[1], limit + 1, ct);
            if (rows == null)
                return NotFound(new { error = "实体已不存在。" });

            var connectors = (await _catalogStore!.GetConnectorsByKnowledgeBaseAsync(kbId, ct))
                .ToDictionary(connector => connector.Id, StringComparer.Ordinal);
            var fileAllowed = CurrentApiKey is not { } apiKey || ApiKeyPermissionMatrix.HasScope(apiKey, "files:read");
            return ExplorerPage(rows.Select(row =>
            {
                var connector = connectors.GetValueOrDefault(row.ConnectorId);
                var localKind = DocumentSourceKind.NormalizeLocal(connector?.Kind);
                return new ExplorerAppearance(row.DocumentId, row.Title, localKind ?? connector?.Kind, row.RelativePath,
                    fileAllowed && connector?.Enabled == true && localKind != null);
            }).ToList(), limit, key, row => [row.Title, row.DocumentId]);
        }, ct);
    }

    [HttpGet("explorer/relations")]
    public async Task<IActionResult> GetExplorerRelations([FromQuery] string kbId, [FromQuery] string nodeId,
        [FromQuery] string? edgeTypes, [FromQuery] string? neighborTypes, [FromQuery] string? cursor,
        [FromQuery] int limit = 25, CancellationToken ct = default)
    {
        var edges = SplitExplorerTypes(edgeTypes);
        var neighbors = SplitExplorerTypes(neighborTypes);
        var key = ExplorerCursorKey(nameof(GetExplorerRelations), kbId, nodeId, edgeTypes, neighborTypes);
        if (string.IsNullOrWhiteSpace(nodeId) || nodeId.Length > 512 || edges.Length > 12 ||
            edges.Any(value => value.Length > 40) || !neighbors.All(ExplorerEntityTypes.Contains) ||
            !TryReadExplorerCursor(cursor, key, 3, out var position))
            return BadRequest(new { error = "关系筛选条件或分页位置无效。" });

        return await WithExplorerStoreAsync(kbId, async store =>
        {
            limit = Math.Clamp(limit, 1, 100);
            var after = position == null ? null : new GraphRelationPosition(position[0], position[1], position[2]);
            var rows = await store.ListGraphRelationsAsync(nodeId, edges, neighbors, after, limit + 1, ct);
            return rows == null
                ? NotFound(new { error = "实体已不存在。" })
                : ExplorerPage(rows, limit, key, row => [row.FromId, row.ToId, row.Type]);
        }, ct);
    }

    private async Task<IActionResult> WithExplorerStoreAsync(string kbId,
        Func<IKnowledgeBaseStore, Task<IActionResult>> query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kbId) || kbId.Trim().Equals("__all__", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "请选择具体的知识库。" });
        if (ApiKeyPermissionMatrix.GetEffectiveAllowedSources(CurrentApiKey) != null)
            return StatusCode(403, new { error = "当前来源授权范围不支持图谱探索。" });
        if (_catalogStore == null || _kbStorageManager == null)
            return StatusCode(503, new { error = "图谱探索存储暂不可用。" });
        var (scope, error) = await ResolveAuthorizedReadScopeAsync(kbId);
        if (error != null)
            return error;
        if (scope?.Ids is not [var id] || !await _kbStorageManager.ExistsAsync(id))
            return NotFound(new { error = "知识库图谱未就绪。" });
        await using var lease = await _kbStorageManager.AcquireLeaseAsync(id, StorageAccess.ReadOnly, ct);
        return await query(lease.Store);
    }

    private IActionResult ExplorerPage<T>(List<T> rows, int limit, string key, Func<T, string[]> position)
    {
        var nextCursor = rows.Count > limit
            ? WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new ExplorerCursor(key, position(rows[limit - 1]))))
            : null;
        if (nextCursor != null)
            rows.RemoveAt(limit);
        return Ok(new { items = rows, nextCursor });
    }

    private static string? NormalizeExplorerFilter(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string[] SplitExplorerTypes(string? types) =>
        types?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray() ?? [];

    private static string ExplorerCursorKey(params string?[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    private static bool TryReadExplorerCursor(string? cursor, string key, int count, out string[]? position)
    {
        position = null;
        if (string.IsNullOrEmpty(cursor))
            return true;
        if (cursor.Length > 8192)
            return false;
        try
        {
            var decoded = JsonSerializer.Deserialize<ExplorerCursor>(WebEncoders.Base64UrlDecode(cursor));
            if (decoded?.Key != key || decoded.Position?.Length != count || decoded.Position.Any(string.IsNullOrEmpty))
                return false;
            position = decoded.Position;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    private sealed record ExplorerCursor(string Key, string[] Position);
    private sealed record ExplorerAppearance(string DocumentId, string Title, string? SourceLabel, string RelativePath, bool ReaderAvailable);
}
