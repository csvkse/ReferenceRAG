using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Core.Features.Feedback;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 文档/切片反馈打分、备注与搜索命中历史 API
/// </summary>
[ApiController]
[Route("api/feedback")]
[RequireScope("search:read")]
public sealed class FeedbackController : ControllerBase
{
    private readonly IFeedbackStorageAdapter _storage;
    private readonly IFeedbackCacheAdapter _cache;

    public FeedbackController(IFeedbackStorageAdapter storage, IFeedbackCacheAdapter cache)
    {
        _storage = storage;
        _cache = cache;
    }

    [HttpPost]
    public async Task<ActionResult<FeedbackRecord>> Upsert([FromBody] UpsertFeedbackRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.KnowledgeBaseId) || string.IsNullOrWhiteSpace(request.TargetId))
            return BadRequest(new { error = "knowledgeBaseId 和 targetId 不能为空" });

        var type = request.TargetType?.Trim().ToLowerInvariant();
        if (type is not ("kb" or "connector" or "path_prefix" or "document" or "chunk"))
            return BadRequest(new { error = "targetType 必须是 kb、connector、path_prefix、document 或 chunk" });

        var saved = await _storage.UpsertFeedbackAsync(request, ct);
        var aggs = await _storage.LoadActiveAggregatesAsync(ct);
        _cache.ReplaceAll(aggs);
        return Ok(saved);
    }

    [HttpGet]
    public async Task<ActionResult<FeedbackPageResult>> List(
        [FromQuery] string? kbId = null,
        [FromQuery] string? targetType = null,
        [FromQuery] string? label = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
        => Ok(await _storage.QueryFeedbackAsync(kbId, targetType, label, page, pageSize, ct));

    [HttpDelete("{id:long}")]
    public async Task<ActionResult> Archive(long id, CancellationToken ct)
    {
        var ok = await _storage.ArchiveFeedbackAsync(id, ct);
        if (!ok) return NotFound(new { error = "Feedback not found.", id });
        var aggs = await _storage.LoadActiveAggregatesAsync(ct);
        _cache.ReplaceAll(aggs);
        return NoContent();
    }

    [HttpGet("hit-history")]
    public async Task<ActionResult<HitHistoryPageResult>> HitHistory(
        [FromQuery] string? kbId = null,
        [FromQuery] string? documentId = null,
        [FromQuery] string? chunkId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
        => Ok(await _storage.QueryHitHistoryAsync(kbId, documentId, chunkId, page, pageSize, ct));
}
