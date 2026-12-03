using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.ApiHost.Controllers;

public sealed partial class FileSystemController
{
    [HttpGet("document/metadata")]
    public Task<IActionResult> GetDocumentMetadata([FromQuery] string kbId, [FromQuery] string documentId,
        [FromQuery] string? encoding, CancellationToken ct) =>
        WithDocumentFileAsync(kbId, documentId, async (path, displayPath) =>
            Ok((await _fileReaderService.GetMetadataAsync(path, encoding, ct)) with { Path = displayPath }), ct);

    [HttpGet("document/read-range")]
    public Task<IActionResult> ReadDocumentRange([FromQuery] string kbId, [FromQuery] string documentId,
        [FromQuery] string? encoding, [FromQuery] int startLine = 1, [FromQuery] int endLine = 200,
        CancellationToken ct = default) =>
        WithDocumentFileAsync(kbId, documentId, async (path, displayPath) =>
            Ok((await _fileReaderService.ReadLineRangeAsync(path, startLine, endLine, encoding: encoding, ct: ct))
                with { Path = displayPath }), ct);

    [HttpGet("document/read-text")]
    public Task<IActionResult> ReadDocumentText([FromQuery] string kbId, [FromQuery] string documentId,
        CancellationToken ct) => WithDocumentFileAsync(kbId, documentId,
            (path, displayPath) => ReadTextFileAsync(path, displayPath, ct), ct);

    [HttpPost("document/search-lines")]
    public Task<IActionResult> SearchDocumentLines([FromQuery] string kbId, [FromQuery] string documentId,
        [FromBody] DocumentLineSearchRequest request, CancellationToken ct) =>
        WithDocumentFileAsync(kbId, documentId, (path, displayPath) => SearchFileLinesAsync(
            new SingleFileLineSearchRequest(path, request.Pattern, request.IsRegex, request.CaseSensitive,
                MaxMatches: request.MaxMatches), path, displayPath, ct), ct);

    [HttpGet("document/download")]
    public Task<IActionResult> DownloadDocument([FromQuery] string kbId, [FromQuery] string documentId,
        CancellationToken ct) => WithDocumentFileAsync(kbId, documentId, (path, _) =>
            Task.FromResult<IActionResult>(PhysicalFile(path, "application/octet-stream", Path.GetFileName(path))), ct);

    private async Task<IActionResult> WithDocumentFileAsync(string kbId, string documentId,
        Func<string, string, Task<IActionResult>> read, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kbId) || kbId == "__all__" || string.IsNullOrWhiteSpace(documentId))
            return BadRequest(new { error = "必须指定知识库与文档。" });

        var key = HttpContext.Items["CurrentApiKey"] as ApiKeyEntity;
        if (!ApiKeyPermissionMatrix.CanAccessKnowledgeBase(key, kbId) ||
            ApiKeyPermissionMatrix.GetEffectiveAllowedSources(key) != null)
            return StatusCode(403, new { error = "当前授权范围无法打开此文档。" });

        var storage = HttpContext.RequestServices.GetService<IKnowledgeBaseStorageManager>();
        var catalog = HttpContext.RequestServices.GetService<ICatalogStore>();
        if (storage == null || catalog == null)
            return StatusCode(503, new { error = "文档存储暂不可用。" });
        if (await catalog.GetKnowledgeBaseAsync(kbId, ct) == null || !await storage.ExistsAsync(kbId, ct))
            return NotFound(new { error = "文档已不可用。" });

        await using var lease = await storage.AcquireLeaseAsync(kbId, StorageAccess.ReadOnly, ct);
        var document = await lease.Store.GetDocumentByIdAsync(documentId, ct);
        if (document == null)
            return NotFound(new { error = "文档已不可用。" });
        var connector = await catalog.GetConnectorAsync(document.ConnectorId, ct);
        if (connector == null || !connector.Enabled || connector.KnowledgeBaseId != lease.KnowledgeBaseId)
            return NotFound(new { error = "文档来源已不可用。" });
        var localKind = DocumentSourceKind.NormalizeLocal(connector.Kind);
        if (localKind == null)
            return Conflict(new { error = "当前来源不支持阅读器定位。" });

        var sourceKey = document.SourceKey;
        if (sourceKey.Split('/').Any(segment => string.IsNullOrEmpty(segment) || segment is "." or "..") ||
            sourceKey.IndexOfAny(['\\', ':', '\0']) >= 0)
            return Conflict(new { error = "文档无法唯一定位。" });

        try
        {
            var target = FileBrowserPath.Normalize(connector.TargetPath);
            var isFolder = localKind == DocumentSourceKind.Folder;
            var root = isFolder ? target : Path.GetDirectoryName(target);
            if (root == null || (!isFolder && !string.Equals(Path.GetFileName(target), sourceKey, StringComparison.Ordinal)))
                return Conflict(new { error = "文档无法唯一定位。" });
            var path = isFolder ? FileBrowserPath.Normalize(Path.Combine(root, sourceKey)) : target;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.IsNullOrWhiteSpace(document.Locator) &&
                !string.Equals(FileBrowserPath.Normalize(document.Locator), path, comparison))
                return Conflict(new { error = "文件来源已变更，请同步知识库后重试。" });
            if (!System.IO.File.Exists(path))
                return NotFound(new { error = "文件已移动或删除。" });
            if (!FileBrowserPath.IsWithin(path, root) ||
                !SafePathGuard.ValidatePathWithinRoot(root, path, SymlinkGuardMode.ResolveAndContain, _linkProbe,
                    allowMissingLeafOrSegments: false).IsAllowed)
                return StatusCode(403, new { error = "文档无法在授权来源内读取。" });
            return await read(path, sourceKey);
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(403, new { error = "文件当前不可读。" });
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return Conflict(new { error = "文件已变更或当前不可读。" });
        }
    }
}

public sealed record DocumentLineSearchRequest(string Pattern, bool IsRegex = false,
    bool CaseSensitive = false, int MaxMatches = 20000);
