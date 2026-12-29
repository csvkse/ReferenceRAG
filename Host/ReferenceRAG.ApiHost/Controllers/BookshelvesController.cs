using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Features.Workflows;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.McpTools;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 快速书架模式 REST API 控制器（归属独立 bookshelves 权限模块）：
/// 基于现有知识库模型与受控内部目录，提供多书架 CRUD、受控上传/导入/删除、
/// 单书快速调整配置、切片、向量化（Embedding）、单书知识图谱与快速验证。
/// </summary>
[ApiController]
[Route("api/bookshelves")]
[RestrictKnowledgeBaseToFullSourceScope]
[RequireScope("bookshelves:read")]
public sealed class BookshelvesController : ControllerBase
{
    private const long MultipartHardCeilingBytes = 512L * 1024 * 1024;

    private readonly IBookshelfService _bookshelfService;
    private readonly IDurableWorkflowEngine _workflowEngine;
    private readonly ILogger<BookshelvesController> _logger;

    public BookshelvesController(
        IBookshelfService bookshelfService,
        IDurableWorkflowEngine workflowEngine,
        ILogger<BookshelvesController> logger)
    {
        _bookshelfService = bookshelfService ?? throw new ArgumentNullException(nameof(bookshelfService));
        _workflowEngine = workflowEngine ?? throw new ArgumentNullException(nameof(workflowEngine));
        _logger = logger;
    }

    private static string[] ResolveAutoStages(string? autoProcess) => (autoProcess ?? "").Trim().ToLowerInvariant() switch
    {
        "chunk" => ["chunk"],
        "embed" or "index" => ["chunk", "embed"],
        "full" or "all" or "graph" => ["chunk", "embed", "graph"],
        _ => []
    };

    private Task<WorkflowRunRecord> EnqueueBookPipelineAsync(string shelfId, string bookId, string[] stages, CancellationToken ct, string? strategy = null, string? tier = null)
    {
        var payload = JsonSerializer.Serialize(new { shelfId, bookId, stages, strategy, tier }, JsonSerializerOptions.Web);
        return _workflowEngine.StartRunAsync("book_pipeline", payload, 100_000, ct);
    }

    [HttpGet("meta")]
    public IActionResult GetMeta()
    {
        return Ok(new
        {
            enabled = _bookshelfService.IsEnabled,
            maxUploadBytes = _bookshelfService.MaxUploadBytes,
            maxUploadMiB = Math.Round(_bookshelfService.MaxUploadBytes / (1024.0 * 1024.0), 1),
            allowedExtensions = _bookshelfService.AllowedExtensions,
            templates = _bookshelfService.Templates
        });
    }

    [HttpGet("templates")]
    public ActionResult<IReadOnlyList<BookshelfTemplateDto>> GetTemplates()
        => Ok(_bookshelfService.Templates);

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<BookshelfSummaryDto>>> ListBookshelves(CancellationToken ct)
    {
        var list = await _bookshelfService.ListBookshelvesAsync(ct);
        var key = HttpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
        var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key);
        if (allowedKbs != null)
        {
            var set = new HashSet<string>(allowedKbs, StringComparer.OrdinalIgnoreCase);
            list = list.Where(s => set.Contains(s.Id) || set.Contains(s.Name)).ToList();
        }
        return Ok(list);
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPost]
    public async Task<ActionResult<BookshelfSummaryDto>> CreateBookshelf(
        [FromBody] CreateBookshelfRequest request,
        CancellationToken ct)
    {
        try
        {
            var created = await _bookshelfService.CreateBookshelfAsync(request, ct);
            return CreatedAtAction(nameof(ListBooks), new { id = created.Id }, created);
        }
        catch (BookshelfDisabledException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建快速书架失败");
            return StatusCode(500, new { message = ex.Message });
        }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPut("{id}")]
    public async Task<ActionResult<BookshelfSummaryDto>> UpdateBookshelf(
        string id,
        [FromBody] UpdateBookshelfRequest request,
        CancellationToken ct)
    {
        try
        {
            var updated = await _bookshelfService.UpdateBookshelfAsync(id, request, ct);
            return Ok(updated);
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:delete", "Dangerous")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteBookshelf(string id, CancellationToken ct)
    {
        try
        {
            var ok = await _bookshelfService.DeleteBookshelfAsync(id, ct);
            return ok ? NoContent() : NotFound(new { message = $"书架不存在: {id}" });
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
    }

    [HttpGet("{id}/books")]
    public async Task<ActionResult<BookshelfBookListResponse>> ListBooks(
        string id,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        try
        {
            var res = await _bookshelfService.ListBooksAsync(id, page, pageSize, search, ct);
            return Ok(res);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpGet("{id}/books/{bookId}")]
    public async Task<ActionResult<BookshelfBookDto>> GetBook(string id, string bookId, CancellationToken ct)
    {
        try
        {
            var book = await _bookshelfService.GetBookAsync(id, bookId, ct);
            return book == null ? NotFound(new { message = $"书籍不存在: {bookId}" }) : Ok(book);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPost("{id}/books")]
    [RequestSizeLimit(MultipartHardCeilingBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MultipartHardCeilingBytes)]
    public async Task<ActionResult<BookshelfUploadResult>> UploadBook(
        string id,
        IFormFile? file,
        [FromQuery] string conflictPolicy = "prompt",
        [FromQuery] string autoProcess = "none",
        CancellationToken ct = default)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new { message = "请选择非空文件。" });

        if (file.Length > _bookshelfService.MaxUploadBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new
            {
                message = $"文件大小超出上限（当前上限 {Math.Round(_bookshelfService.MaxUploadBytes / (1024.0 * 1024.0), 1)} MiB）。",
                maxUploadBytes = _bookshelfService.MaxUploadBytes
            });
        }

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await _bookshelfService.UploadBookAsync(
                shelfId: id,
                content: stream,
                rawFileName: file.FileName,
                contentLength: file.Length,
                conflictPolicy: conflictPolicy,
                autoProcess: "none",
                ct: ct);
            var autoStages = ResolveAutoStages(autoProcess);
            if (autoStages.Length > 0 && !string.IsNullOrWhiteSpace(result.Book?.Id))
            {
                await EnqueueBookPipelineAsync(id, result.Book.Id, autoStages, ct);
            }
            return StatusCode(StatusCodes.Status201Created, result);
        }
        catch (BookshelfDisabledException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message });
        }
        catch (BookshelfFileConflictException ex)
        {
            return Conflict(new
            {
                code = "FileAlreadyExists",
                message = ex.Message,
                fileName = ex.FileName,
                existingBookId = ex.ExistingBookId,
                suggestedFileName = ex.SuggestedFileName
            });
        }
        catch (KnowledgeBaseJobConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "书架上传文件失败: Shelf={ShelfId}, File={File}", id, file.FileName);
            return StatusCode(500, new { message = ex.Message });
        }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPost("{id}/books/import")]
    public async Task<ActionResult<BookshelfUploadResult>> ImportBook(
        string id,
        [FromBody] ImportBookRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var key = HttpContext?.Items["CurrentApiKey"] as ApiKeyEntity;
            var (stream, finalName, length, shouldDispose) = await BookshelfMcpTools.OpenImportSourceInternalAsync(
                HttpContext!.RequestServices,
                key,
                request.FileName,
                request.Content,
                request.LocalPath,
                request.SourceName,
                request.ContentBase64,
                ct);
            try
            {
                var result = await _bookshelfService.UploadBookAsync(
                    shelfId: id,
                    content: stream,
                    rawFileName: finalName,
                    contentLength: length,
                    conflictPolicy: request.ConflictPolicy ?? "prompt",
                    autoProcess: "none",
                    ct: ct);
                var autoStages = ResolveAutoStages(request.AutoProcess);
                if (autoStages.Length > 0 && !string.IsNullOrWhiteSpace(result.Book?.Id))
                {
                    await EnqueueBookPipelineAsync(id, result.Book.Id, autoStages, ct);
                }
                return StatusCode(StatusCodes.Status201Created, result);
            }
            finally
            {
                if (shouldDispose) await stream.DisposeAsync();
            }
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (BookshelfFileConflictException ex)
        {
            return Conflict(new
            {
                code = "FileAlreadyExists",
                message = ex.Message,
                fileName = ex.FileName,
                existingBookId = ex.ExistingBookId,
                suggestedFileName = ex.SuggestedFileName
            });
        }
        catch (FileAccessDeniedException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (FileNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:delete", "Dangerous")]
    [HttpDelete("{id}/books/{bookId}")]
    public async Task<IActionResult> DeleteBook(string id, string bookId, CancellationToken ct)
    {
        try
        {
            var deleted = await _bookshelfService.DeleteBookAsync(id, bookId, ct);
            return deleted ? NoContent() : NotFound(new { message = $"书籍不存在: {bookId}" });
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPut("{id}/books/{bookId}/config")]
    public async Task<ActionResult<BookshelfBookDto>> UpdateBookConfig(
        string id,
        string bookId,
        [FromBody] UpdateBookConfigRequest request,
        CancellationToken ct)
    {
        try
        {
            var updated = await _bookshelfService.UpdateBookConfigAsync(id, bookId, request, ct);
            return Ok(updated);
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPost("{id}/books/{bookId}/chunk")]
    public async Task<ActionResult<BookChunkResult>> ChunkBook(
        string id,
        string bookId,
        [FromBody] BookChunkOptions? options = null,
        [FromQuery] bool async = false,
        CancellationToken ct = default)
    {
        try
        {
            if (async)
            {
                var run = await EnqueueBookPipelineAsync(id, bookId, ["chunk"], ct);
                return Accepted($"/api/workflows/{run.RunId}", run);
            }
            var result = await _bookshelfService.ChunkBookAsync(id, bookId, options, ct);
            return Ok(result);
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (FileNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPost("{id}/books/{bookId}/embed")]
    public async Task<ActionResult<BookEmbedResult>> EmbedBook(string id, string bookId, [FromQuery] bool async = false, CancellationToken ct = default)
    {
        try
        {
            if (async)
            {
                var run = await EnqueueBookPipelineAsync(id, bookId, ["embed"], ct);
                return Accepted($"/api/workflows/{run.RunId}", run);
            }
            var result = await _bookshelfService.EmbedBookAsync(id, bookId, ct);
            return Ok(result);
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [RequireScope("bookshelves:write", "Execute")]
    [HttpPost("{id}/books/{bookId}/graph")]
    public async Task<ActionResult<BookGraphResult>> BuildBookGraph(
        string id,
        string bookId,
        [FromQuery] string? strategy = null,
        [FromQuery] string? tier = null,
        [FromQuery] bool async = false,
        CancellationToken ct = default)
    {
        try
        {
            if (async)
            {
                var run = await EnqueueBookPipelineAsync(id, bookId, ["graph"], ct, strategy, tier);
                return Accepted($"/api/workflows/{run.RunId}", run);
            }
            var result = await _bookshelfService.BuildBookGraphAsync(id, bookId, strategy, tier, ct);
            return Ok(result);
        }
        catch (BookshelfDisabledException ex) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message }); }
        catch (KnowledgeBaseJobConflictException ex) { return Conflict(new { message = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpGet("{id}/books/{bookId}/verify")]
    public async Task<ActionResult<BookVerifyResult>> VerifyBook(string id, string bookId, CancellationToken ct)
    {
        try
        {
            var result = await _bookshelfService.VerifyBookAsync(id, bookId, ct);
            return Ok(result);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpPost("{id}/books/{bookId}/compare")]
    public async Task<ActionResult<BookCompareResult>> CompareBook(
        string id,
        string bookId,
        [FromBody] BookCompareRequest request,
        CancellationToken ct)
    {
        try
        {
            var result = await _bookshelfService.CompareBookRetrievalAsync(id, bookId, request, ct);
            return Ok(result);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }
}

public sealed record ImportBookRequest(
    string? FileName = null,
    string? Content = null,
    string? LocalPath = null,
    string? SourceName = null,
    string? ContentBase64 = null,
    string? ConflictPolicy = "prompt",
    string? AutoProcess = "none");
