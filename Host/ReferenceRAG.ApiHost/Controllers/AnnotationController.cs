using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Core.Features.Annotations;
using ReferenceRAG.Core.Features.Feedback;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// L2 细粒度标注（章节/段/句/行/词/字/切片/图谱/BM25）与高维关联图谱 API
/// </summary>
[ApiController]
[WorkflowBoundary]
[Route("api/annotations")]
[RequireScope("search:read")]
public sealed class AnnotationController : ControllerBase
{
    private readonly IAnnotationStorageAdapter _storage;
    private readonly IFeedbackStorageAdapter? _feedbackStorage;
    private readonly IFeedbackCacheAdapter? _feedbackCache;

    public AnnotationController(
        IAnnotationStorageAdapter storage,
        IFeedbackStorageAdapter? feedbackStorage = null,
        IFeedbackCacheAdapter? feedbackCache = null)
    {
        _storage = storage;
        _feedbackStorage = feedbackStorage;
        _feedbackCache = feedbackCache;
    }

    [HttpPost]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<AnnotationRecord>> Create([FromBody] CreateAnnotationRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.KnowledgeBaseId) || string.IsNullOrWhiteSpace(request.TargetId))
            return BadRequest(new { error = "knowledgeBaseId 和 targetId 不能为空" });

        if (request.ReviewerId?.StartsWith("workflow:", System.StringComparison.OrdinalIgnoreCase) == true)
            return BadRequest();
        var created = await _storage.CreateAsync(request, ct);

        // 单向投影桥：若显式勾选 promoteToSearch 且目标为 file_text/chunk，则同步汇总至 L1 搜索反馈缓存
        if (request.PromoteToSearch && _feedbackStorage != null && _feedbackCache != null
            && request.AnchorDomain.Trim().ToLowerInvariant() is "file_text" or "chunk")
        {
            var l1Type = request.AnchorDomain.Trim().ToLowerInvariant() == "chunk" ? "chunk" : "document";
            await _feedbackStorage.UpsertFeedbackAsync(new UpsertFeedbackRequest
            {
                KnowledgeBaseId = request.KnowledgeBaseId,
                TargetType = l1Type,
                TargetId = request.TargetId,
                ReviewerId = $"ann:{request.ReviewerId}",
                Rating = request.Rating,
                Label = request.Label,
                Note = request.Note
            }, ct);
            var aggs = await _feedbackStorage.LoadActiveAggregatesAsync(ct);
            _feedbackCache.ReplaceAll(aggs);
        }

        return Created($"/api/annotations/{created.Id}", created);
    }

    [HttpGet]
    public async Task<ActionResult<AnnotationPageResult>> Query(
        [FromQuery] string? kbId = null,
        [FromQuery] string? domain = null,
        [FromQuery] string? granularity = null,
        [FromQuery] string? targetId = null,
        [FromQuery] int? fromLine = null,
        [FromQuery] int? toLine = null,
        [FromQuery] string? tag = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
        => Ok(await _storage.QueryAsync(kbId, domain, granularity, targetId, fromLine, toLine, tag, page, pageSize, ct));

    public sealed record EditNote(string Note, int Rating, long Expected);

    [HttpPut("{id:long}")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult> Edit(long id, EditNote input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Note) || input.Rating is < -2 or > 2) return BadRequest();
        return await _storage.EditAsync(id, input.Expected, input.Note, input.Rating, ct)
            ? NoContent() : Conflict(new { error = "笔记已变化或关联了检索反馈" });
    }

    [HttpDelete("{id:long}")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult> Archive(long id, CancellationToken ct)
        => await _storage.ArchiveAsync(id, ct) ? NoContent() : NotFound(new { error = "Annotation not found.", id });

    [HttpPost("links")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<AnnotationLinkRecord>> CreateLink([FromBody] CreateAnnotationLinkRequest request, CancellationToken ct)
    {
        if (request.SourceAnnotationId <= 0 || request.TargetAnnotationId <= 0 || string.IsNullOrWhiteSpace(request.RelationType))
            return BadRequest(new { error = "sourceAnnotationId、targetAnnotationId 和 relationType 不能为空" });
        return Ok(await _storage.CreateLinkAsync(request, ct));
    }

    [HttpGet("{id:long}/graph")]
    public async Task<ActionResult<AnnotationGraphResult>> GetGraph(
        long id,
        [FromQuery] int maxHops = 2,
        [FromQuery] int maxNodes = 50,
        CancellationToken ct = default)
        => Ok(await _storage.GetGraphAsync(id, maxHops, maxNodes, ct));
}
