using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.ApiHost.Services;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.FileSystem;

namespace ReferenceRAG.ApiHost.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequireScope("files:read")]
public sealed partial class FileSystemController : ControllerBase
{
    private const long MaxTextBytes = 5 * 1024 * 1024; // 5MB 放宽全量读取阈值，超限文件由流式滑动窗口接管
    private readonly ILogger<FileSystemController> _logger;
    private readonly IFileReaderService _fileReaderService;
    private readonly IFileSearchEngine? _fileSearchEngine;
    private readonly IFileSystemLinkProbe _linkProbe;

    [ActivatorUtilitiesConstructor]
    public FileSystemController(
        ILogger<FileSystemController> logger,
        IFileReaderService? fileReaderService = null,
        IFileSearchEngine? fileSearchEngine = null)
        : this(logger, fileReaderService, fileSearchEngine, null)
    {
    }

    internal FileSystemController(
        ILogger<FileSystemController> logger,
        IFileReaderService? fileReaderService,
        IFileSearchEngine? fileSearchEngine,
        IFileSystemLinkProbe? linkProbe)
    {
        _logger = logger;
        _fileReaderService = fileReaderService ?? new FileReaderService();
        _fileSearchEngine = fileSearchEngine;
        _linkProbe = linkProbe ?? NativeFileSystemLinkProbe.Instance;
    }

    [HttpGet("browse")]
    [HttpGet]
    public IActionResult Browse([FromQuery] string? path = null, [FromQuery] bool folderOnly = false)
    {
        string normalized;
        try
        {
            normalized = FileBrowserPath.Normalize(path);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        // Windows 虚拟根：列出所有驱动器
        if (OperatingSystem.IsWindows() && normalized == "/")
        {
            try
            {
                var drives = DriveInfo.GetDrives()
                    .Where(d =>
                    {
                        try { return d.IsReady && Directory.Exists(d.Name); }
                        catch { return false; }
                    })
                    .Select(d =>
                    {
                        var drivePath = d.Name.Replace('\\', '/');
                        var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : $" ({d.VolumeLabel})";
                        return new FileSystemEntry(
                            Name: $"{drivePath.TrimEnd('/')}{label}",
                            Path: drivePath,
                            IsDirectory: true,
                            Size: 0,
                            Modified: DateTime.MinValue
                        );
                    })
                    .ToList();

                return Ok(new FileSystemBrowseResponse(
                    Path: "/",
                    Parent: null,
                    Name: "磁盘",
                    IsRoot: true,
                    IsVirtualRoot: true,
                    Entries: drives,
                    TotalDirectories: drives.Count,
                    TotalFiles: 0,
                    TotalFilesSizeBytes: 0
                ));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取磁盘列表失败");
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"获取磁盘列表失败: {ex.Message}" });
            }
        }

        if (!Directory.Exists(normalized))
        {
            return NotFound(new { error = $"目录不存在: {normalized}" });
        }

        var entries = new List<FileSystemEntry>();
        int dirCount = 0;
        int fileCount = 0;
        long totalFilesSizeBytes = 0;

        try
        {
            var dirInfo = new DirectoryInfo(normalized);
            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                MatchCasing = MatchCasing.CaseInsensitive
            };

            // 列出子目录
            foreach (var dir in dirInfo.EnumerateDirectories("*", enumOptions))
            {
                dirCount++;
                try
                {
                    entries.Add(new FileSystemEntry(
                        Name: dir.Name,
                        Path: dir.FullName.Replace('\\', '/'),
                        IsDirectory: true,
                        Size: 0,
                        Modified: dir.LastWriteTimeUtc
                    ));
                }
                catch (UnauthorizedAccessException)
                {
                    // 单个子目录无权限访问时忽略，不阻断父目录的展示
                }
                catch (Exception)
                {
                    // 忽略异常的单个子目录
                }
            }

            // 列出文件或统计文件数
            foreach (var file in dirInfo.EnumerateFiles("*", enumOptions))
            {
                fileCount++;
                long fileSize = 0;
                try
                {
                    fileSize = file.Length;
                    totalFilesSizeBytes += fileSize;
                }
                catch { }

                if (!folderOnly)
                {
                    try
                    {
                        entries.Add(new FileSystemEntry(
                            Name: file.Name,
                            Path: file.FullName.Replace('\\', '/'),
                            IsDirectory: false,
                            Size: fileSize,
                            Modified: file.LastWriteTimeUtc
                        ));
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "跳过无法读取的文件条目: {Name}", file.Name);
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"无权限读取该目录: {normalized}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取目录失败: {Path}", normalized);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"读取目录失败: {ex.Message}" });
        }

        var sortedEntries = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Ok(new FileSystemBrowseResponse(
            Path: normalized,
            Parent: FileBrowserPath.Parent(normalized),
            Name: FileBrowserPath.Name(normalized),
            IsRoot: FileBrowserPath.IsRoot(normalized),
            IsVirtualRoot: false,
            Entries: sortedEntries,
            TotalDirectories: dirCount,
            TotalFiles: fileCount,
            TotalFilesSizeBytes: totalFilesSizeBytes
        ));
    }

    [RequireScope("files:write", "Dangerous")]
    [HttpPost("mkdir")]
    public IActionResult CreateDirectory([FromBody] CreateDirectoryRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Path))
        {
            return BadRequest(new { error = "路径不能为空" });
        }

        string normalized;
        try
        {
            normalized = FileBrowserPath.Normalize(request.Path);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        if (Directory.Exists(normalized))
        {
            return Conflict(new { error = "目标目录已存在" });
        }

        if (TryBlockManagedBookshelfMutation(normalized, out var managedErr))
            return managedErr!;

        try
        {
            Directory.CreateDirectory(normalized);
            _logger.LogInformation("成功创建目录: {Path}", normalized);
            return Ok(new CreateDirectoryResponse(true, normalized, "目录创建成功"));
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"无权限在目标位置创建目录: {normalized}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建目录失败: {Path}", normalized);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"创建目录失败: {ex.Message}" });
        }
    }

    [HttpGet("read-text")]
    [HttpGet("content")]
    public async Task<IActionResult> ReadText([FromQuery] string path, [FromQuery] string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "路径不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (!TryAuthorizeSandboxPath(normalized, sourcePath, "无权限访问超出指定知识源范围的路径", out var sandboxErr))
            return sandboxErr!;

        return await ReadTextFileAsync(normalized, normalized, HttpContext?.RequestAborted ?? default);
    }

    private async Task<IActionResult> ReadTextFileAsync(string normalized, string displayPath, CancellationToken ct)
    {
        if (!System.IO.File.Exists(normalized))
            return NotFound(new { error = $"文件不存在: {displayPath}" });

        var info = new FileInfo(normalized);
        if (info.Length > MaxTextBytes)
        {
            return BadRequest(new
            {
                error = $"文件大小超过 5MB 限制（当前 {info.Length / 1024 / 1024}MB），无法以在线单次全量文本加载，请使用流式阅读器或直接下载",
                isTooLarge = true,
                suggestStream = true,
                isBinary = false
            });
        }

        try
        {
            using (var fs = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var buffer = new byte[Math.Min((int)info.Length, 8192)];
                var read = await fs.ReadAsync(buffer, ct);
                if (buffer.Take(read).Contains((byte)0))
                    return BadRequest(new { error = "检测到二进制文件，无法以文本模式预览或编辑", isTooLarge = false, isBinary = true });
            }

            var content = await System.IO.File.ReadAllTextAsync(normalized, Encoding.UTF8, ct);
            return Ok(new ReadTextResponse(
                Path: displayPath,
                Name: info.Name,
                Size: info.Length,
                Content: content,
                Modified: info.LastWriteTimeUtc
            ));
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"无权限读取该文件: {displayPath}" });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (displayPath != normalized)
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "文档当前不可读。" });
            _logger.LogError(ex, "读取文件失败: {Path}", normalized);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"读取文件失败: {ex.Message}" });
        }
    }

    [HttpGet("read-range")]
    [HttpGet("lines")]
    public async Task<IActionResult> ReadLineRange(
        [FromQuery] string path,
        [FromQuery] int startLine = 1,
        [FromQuery] int endLine = 200,
        [FromQuery] string? sourcePath = null,
        [FromQuery] string? encoding = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "路径不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (!TryAuthorizeSandboxPath(normalized, sourcePath, "无权限访问超出指定知识源范围的路径", out var sandboxErr))
            return sandboxErr!;

        if (!System.IO.File.Exists(normalized))
            return NotFound(new { error = $"文件不存在: {normalized}" });

        try
        {
            var result = await _fileReaderService.ReadLineRangeAsync(normalized, startLine, endLine, encoding: encoding, ct: HttpContext.RequestAborted);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "流式按行读取失败: {Path}", normalized);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"读取失败: {ex.Message}" });
        }
    }

    [HttpGet("metadata")]
    [HttpGet("outline")]
    public async Task<IActionResult> GetMetadata(
        [FromQuery] string path,
        [FromQuery] string? sourcePath = null,
        [FromQuery] string? encoding = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "路径不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (!TryAuthorizeSandboxPath(normalized, sourcePath, "无权限访问超出指定知识源范围的路径", out var sandboxErr))
            return sandboxErr!;

        if (!System.IO.File.Exists(normalized))
            return NotFound(new { error = $"文件不存在: {normalized}" });

        try
        {
            var result = await _fileReaderService.GetMetadataAsync(normalized, encoding: encoding, ct: HttpContext.RequestAborted);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取文件大纲元数据失败: {Path}", normalized);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"获取失败: {ex.Message}" });
        }
    }

    [HttpPost("search")]
    public async Task<IActionResult> SearchFiles([FromBody] FileSearchQuery query)
    {
        if (query == null || string.IsNullOrWhiteSpace(query.Pattern))
            return BadRequest(new { error = "搜索关键词或模式不能为空" });
        if (query.FilePath != null && query.Sources?.Count != 1)
            return BadRequest(new { error = "指定 filePath 时必须提供一个数据源。" });

        if (_fileSearchEngine == null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "文件搜索引擎未就绪" });

        // 数据源 ABAC 隔离下推
        var currentKey = HttpContext.Items["CurrentApiKey"] as ApiKeyEntity;
        var effectiveSources = ApiKeyPermissionMatrix.GetEffectiveAllowedSources(currentKey);
        if (effectiveSources != null)
        {
            if (query.Sources == null || query.Sources.Count == 0)
            {
                query.Sources = effectiveSources.ToList();
            }
            else
            {
                query.Sources = query.Sources
                    .Where(s => effectiveSources.Contains(s, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                if (query.Sources.Count == 0)
                {
                    return Ok(new FileSearchResult(
                        Success: true,
                        QueryPattern: query.Pattern,
                        IsRegex: query.IsRegex,
                        TotalMatches: 0,
                        MatchedFilesCount: 0,
                        TotalFilesScanned: 0,
                        ElapsedMilliseconds: 0,
                        Truncated: false,
                        Files: new List<FileSearchMatchGroup>()
                    ));
                }
            }
        }

        try
        {
            var result = await _fileSearchEngine.SearchAsync(query, HttpContext.RequestAborted);
            if (!result.Success && query.FilePath != null) return BadRequest(result);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件搜索异常: {Pattern}", query.Pattern);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"搜索失败: {ex.Message}" });
        }
    }

    /// <summary>
    /// 单文件全量轻量行号检索：仅返回命中行号集合，避免大文档多命中时返回整行上下文导致 JSON 膨胀与 200/500 条截断。
    /// </summary>
    [HttpPost("search-lines")]
    public async Task<IActionResult> SearchFileLines([FromBody] SingleFileLineSearchRequest req, CancellationToken ct)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.Path))
            return BadRequest(new { error = "文件路径不能为空" });
        if (string.IsNullOrWhiteSpace(req.Pattern))
            return BadRequest(new { error = "搜索关键词或模式不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(req.Path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (!TryAuthorizeSandboxPath(normalized, req.SourcePath, "无权限访问超出指定知识源范围的路径", out var sandboxErr))
            return sandboxErr!;

        return await SearchFileLinesAsync(req, normalized, displayPath: normalized, ct);
    }

    private async Task<IActionResult> SearchFileLinesAsync(SingleFileLineSearchRequest req, string normalized,
        string displayPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Pattern))
            return BadRequest(new { error = "搜索关键词或模式不能为空" });
        if (!System.IO.File.Exists(normalized))
            return NotFound(new { error = $"文件不存在: {displayPath}" });

        if (req.IsRegex)
        {
            try
            {
                _ = RegexLineSearchStrategy.CreateRegex(req.Pattern, req.CaseSensitive);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { error = $"正则表达式无效: {ex.Message}" });
            }
        }

        try
        {
            var result = await SingleFileLineSearchEngine.ExecuteAsync(
                new SingleFileLineSearchOptions(
                    FilePath: normalized,
                    Pattern: req.Pattern,
                    IsRegex: req.IsRegex,
                    CaseSensitive: req.CaseSensitive,
                    MaxMatchedLines: req.MaxMatches,
                    MaxFileSizeBytes: 100L * 1024 * 1024),
                ct);

            if (!result.Success)
                return BadRequest(new { error = displayPath == normalized ? result.ErrorMessage ?? "检索失败" : "当前文档无法完成检索。" });

            return Ok(new
            {
                success = true,
                totalMatches = result.TotalMatchedLines,
                totalOccurrences = result.TotalOccurrences,
                totalLinesScanned = result.TotalLinesScanned,
                truncated = result.Truncated,
                elapsedMs = result.ElapsedMs,
                strategyUsed = result.StrategyUsed,
                encoding = result.EncodingName,
                lineNumbers = result.LineNumbers,
                lineHitCounts = result.LineHitCounts
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (displayPath != normalized)
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "当前文档无法完成检索。" });
            _logger.LogError(ex, "单文件全量行号检索异常: {Path}, {Pattern}", normalized, req.Pattern);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"检索失败: {ex.Message}" });
        }
    }

    [HttpGet("find-files")]
    public async Task<IActionResult> FindFiles(
        [FromQuery] string? sourceName = null,
        [FromQuery] string? globPattern = "*",
        [FromQuery] int maxResults = 100)
    {
        if (_fileSearchEngine == null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "文件搜索引擎未就绪" });

        var currentKey = HttpContext.Items["CurrentApiKey"] as ApiKeyEntity;
        var effectiveSources = ApiKeyPermissionMatrix.GetEffectiveAllowedSources(currentKey);
        if (effectiveSources != null)
        {
            if (!string.IsNullOrWhiteSpace(sourceName) && !effectiveSources.Contains(sourceName, StringComparer.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = $"无权限访问数据源: {sourceName}" });
            }
        }

        try
        {
            var results = await _fileSearchEngine.FindFilesAsync(sourceName, globPattern ?? "*", maxResults,
                HttpContext.RequestAborted, effectiveSources);
            return Ok(new { success = true, count = results.Count, files = results });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "通配查找文件失败: {Pattern}", globPattern);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"查找失败: {ex.Message}" });
        }
    }

    [RequireScope("files:write", "Dangerous")]
    [HttpPost("write-text")]
    [HttpPost("content")]
    public async Task<IActionResult> WriteText([FromBody] WriteTextRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Path))
            return BadRequest(new { error = "路径不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(request.Path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (!TryAuthorizeSandboxPath(normalized, request.SourcePath, "无权限在指定知识源范围之外写入文件", out var sandboxErr))
            return sandboxErr!;

        if (TryBlockManagedBookshelfMutation(normalized, out var managedErr))
            return managedErr!;

        var contentBytes = Encoding.UTF8.GetByteCount(request.Content ?? string.Empty);
        if (contentBytes > MaxTextBytes)
            return BadRequest(new { error = $"内容大小超过 5MB 限制（当前 {contentBytes / 1024 / 1024}MB）" });

        var parent = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return BadRequest(new { error = "目标上级目录不存在，请先创建目录" });

        try
        {
            await System.IO.File.WriteAllTextAsync(normalized, request.Content ?? string.Empty, new UTF8Encoding(false));
            _logger.LogInformation("文本文件保存成功: {Path}", normalized);
            return Ok(new WriteTextResponse(true, normalized, "文件保存成功"));
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"无权限写入该文件: {normalized}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "写入文件失败: {Path}", normalized);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"写入文件失败: {ex.Message}" });
        }
    }

    [RequireScope("files:write", "Dangerous")]
    [HttpPost("action")]
    public IActionResult ExecuteAction([FromBody] FileActionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Action) || string.IsNullOrWhiteSpace(request?.SourcePath))
            return BadRequest(new { error = "动作与源路径不能为空" });

        string from;
        try { from = FileBrowserPath.Normalize(request.SourcePath); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (FileBrowserPath.IsRoot(from))
            return BadRequest(new { error = "禁止对系统根目录进行破坏性操作" });

        if (TryBlockManagedBookshelfMutation(from, out var managedFromErr))
            return managedFromErr!;

        if (!string.IsNullOrWhiteSpace(request.TargetPath))
        {
            string normActionTarget;
            try { normActionTarget = FileBrowserPath.Normalize(request.TargetPath); }
            catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
            if (TryBlockManagedBookshelfMutation(normActionTarget, out var managedTargetErr))
                return managedTargetErr!;
        }

        if (!string.IsNullOrWhiteSpace(request.SandBoxRoot))
        {
            if (!TryAuthorizeSandboxPath(from, request.SandBoxRoot, "源路径越出授权的知识源沙箱范围", out var fromErr))
                return fromErr!;

            if (!string.IsNullOrWhiteSpace(request.TargetPath))
            {
                string normTarget;
                try { normTarget = FileBrowserPath.Normalize(request.TargetPath); }
                catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

                if (!TryAuthorizeSandboxPath(normTarget, request.SandBoxRoot, "目标路径越出授权的知识源沙箱范围", out var targetErr))
                    return targetErr!;
            }
        }

        try
        {
            switch (request.Action.ToLowerInvariant())
            {
                case "delete":
                    if (System.IO.File.Exists(from))
                    {
                        System.IO.File.Delete(from);
                        _logger.LogInformation("文件删除成功: {Path}", from);
                        return Ok(new FileActionResponse(true, "delete", from, null, "文件删除成功"));
                    }
                    if (Directory.Exists(from))
                    {
                        if (!request.Recursive && Directory.EnumerateFileSystemEntries(from).Any())
                            return BadRequest(new { error = "目标目录非空，请确认后执行递归删除", isNonEmptyDir = true });

                        Directory.Delete(from, request.Recursive);
                        _logger.LogInformation("目录删除成功: {Path}", from);
                        return Ok(new FileActionResponse(true, "delete", from, null, "目录删除成功"));
                    }
                    return NotFound(new { error = $"路径不存在: {from}" });

                case "rename":
                case "move":
                    if (string.IsNullOrWhiteSpace(request.TargetPath))
                        return BadRequest(new { error = "移动或重命名操作必须指定目标路径 TargetPath" });

                    var to = FileBrowserPath.Normalize(request.TargetPath);
                    if (FileBrowserPath.IsRoot(to))
                        return BadRequest(new { error = "目标路径不能为根目录" });

                    var targetParent = Path.GetDirectoryName(to);
                    if (!string.IsNullOrEmpty(targetParent) && !Directory.Exists(targetParent))
                        Directory.CreateDirectory(targetParent);

                    if (System.IO.File.Exists(from))
                    {
                        if (System.IO.File.Exists(to))
                            return Conflict(new { error = "目标位置已存在同名文件" });
                        System.IO.File.Move(from, to);
                        _logger.LogInformation("文件重命名/移动成功: {From} -> {To}", from, to);
                        return Ok(new FileActionResponse(true, request.Action, from, to, "文件移动/重命名成功"));
                    }
                    if (Directory.Exists(from))
                    {
                        if (Directory.Exists(to))
                            return Conflict(new { error = "目标位置已存在同名目录" });
                        Directory.Move(from, to);
                        _logger.LogInformation("目录重命名/移动成功: {From} -> {To}", from, to);
                        return Ok(new FileActionResponse(true, request.Action, from, to, "目录移动/重命名成功"));
                    }
                    return NotFound(new { error = $"源路径不存在: {from}" });

                case "copy":
                    if (string.IsNullOrWhiteSpace(request.TargetPath))
                        return BadRequest(new { error = "复制操作必须指定目标路径 TargetPath" });

                    var dest = FileBrowserPath.Normalize(request.TargetPath);
                    var destParent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(destParent) && !Directory.Exists(destParent))
                        Directory.CreateDirectory(destParent);

                    if (System.IO.File.Exists(from))
                    {
                        if (System.IO.File.Exists(dest))
                            return Conflict(new { error = "目标位置已存在同名文件" });
                        System.IO.File.Copy(from, dest);
                        _logger.LogInformation("文件复制成功: {From} -> {Dest}", from, dest);
                        return Ok(new FileActionResponse(true, "copy", from, dest, "文件复制成功"));
                    }
                    if (Directory.Exists(from))
                    {
                        if (Directory.Exists(dest))
                            return Conflict(new { error = "目标位置已存在同名目录" });
                        CopyDirectoryRecursively(from, dest, _linkProbe);
                        _logger.LogInformation("目录复制成功: {From} -> {Dest}", from, dest);
                        return Ok(new FileActionResponse(true, "copy", from, dest, "目录复制成功"));
                    }
                    return NotFound(new { error = $"源路径不存在: {from}" });

                default:
                    return BadRequest(new { error = $"不支持的操作动作: {request.Action}，仅支持 delete/rename/move/copy" });
            }
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "没有权限执行该文件操作" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "执行文件操作失败: {Action} on {From}", request.Action, from);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"执行文件操作失败: {ex.Message}" });
        }
    }

    [RequireScope("files:write", "Dangerous")]
    [HttpPost("upload")]
    public async Task<IActionResult> Upload([FromQuery] string path, IFormFile? file, [FromQuery] string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "上传目标目录不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (!TryAuthorizeSandboxPath(normalized, sourcePath, "上传目标越出授权的知识源沙箱范围", out var sandboxErr))
            return sandboxErr!;

        if (TryBlockManagedBookshelfMutation(normalized, out var managedErr))
            return managedErr!;

        if (!Directory.Exists(normalized))
            return BadRequest(new { error = $"目标目录不存在: {normalized}" });

        if (file == null || file.Length == 0)
            return BadRequest(new { error = "未选择有效文件或文件内容为空" });

        var fileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(fileName))
            return BadRequest(new { error = "文件名无效" });

        var target = UniquePath(normalized, fileName);
        try
        {
            await using (var stream = System.IO.File.Create(target))
            {
                await file.CopyToAsync(stream);
            }
            _logger.LogInformation("文件上传成功: {Target}", target);
            return Ok(new UploadFileResponse(true, target, Path.GetFileName(target), file.Length, "上传成功"));
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"无权限上传到该目录: {normalized}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件上传失败: {Target}", target);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"文件上传失败: {ex.Message}" });
        }
    }

    [HttpGet("download")]
    [HttpGet("download-zip")]
    public IActionResult Download([FromQuery] string path, [FromQuery] string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "路径不能为空" });

        string normalized;
        try { normalized = FileBrowserPath.Normalize(path); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        if (FileBrowserPath.IsRoot(normalized))
            return BadRequest(new { error = "不能下载系统根目录" });

        if (!TryAuthorizeSandboxPath(normalized, sourcePath, "下载目标越出授权的知识源沙箱范围", out var sandboxErr))
            return sandboxErr!;

        if (System.IO.File.Exists(normalized))
        {
            var fileName = Path.GetFileName(normalized);
            return PhysicalFile(normalized, "application/octet-stream", fileName);
        }

        if (Directory.Exists(normalized))
        {
            var folderName = FileBrowserPath.Name(normalized);
            if (string.IsNullOrWhiteSpace(folderName) || folderName == "磁盘") folderName = "source_folder";
            var downloadName = $"{folderName}.zip";

            var tempZipPath = Path.Combine(Path.GetTempPath(), $"rrag_dl_{Guid.NewGuid():N}.zip");
            try
            {
                BuildDirectoryZip(normalized, tempZipPath, _linkProbe);
            }
            catch (Exception ex)
            {
                try { if (System.IO.File.Exists(tempZipPath)) System.IO.File.Delete(tempZipPath); } catch { }
                return BadRequest(new { error = $"打包文件夹失败: {ex.Message}" });
            }

            var stream = new FileStream(tempZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.DeleteOnClose);
            return File(stream, "application/zip", downloadName);
        }

        return NotFound(new { error = $"路径不存在: {normalized}" });
    }

    private bool TryAuthorizeSandboxPath(
        string normalizedPath,
        string? rawSandboxRoot,
        string denialMessage,
        out IActionResult? errorResult)
    {
        errorResult = null;
        if (string.IsNullOrWhiteSpace(rawSandboxRoot))
            return true;

        string normSource;
        try { normSource = FileBrowserPath.Normalize(rawSandboxRoot); }
        catch (ArgumentException ex)
        {
            errorResult = BadRequest(new { error = ex.Message });
            return false;
        }

        if (!FileBrowserPath.IsWithin(normalizedPath, normSource))
        {
            errorResult = StatusCode(StatusCodes.Status403Forbidden, new { error = denialMessage });
            return false;
        }

        var check = SafePathGuard.ValidatePathWithinRoot(
            normSource,
            normalizedPath,
            SymlinkGuardMode.ResolveAndContain,
            _linkProbe,
            allowMissingLeafOrSegments: true);
        if (!check.IsAllowed)
        {
            _logger.LogWarning(
                "[FileSystemController] 沙箱链接校验拒绝访问: Path={Path}, Kind={Kind}, Reason={Reason}",
                normalizedPath, check.DenialKind, check.DiagnosticReason);
            errorResult = StatusCode(StatusCodes.Status403Forbidden, new { error = denialMessage });
            return false;
        }

        return true;
    }

    private bool TryBlockManagedBookshelfMutation(string normalizedPath, out IActionResult? errorResult)
    {
        errorResult = null;
        var configManager = HttpContext?.RequestServices?.GetService<ConfigManager>();
        var dataRoot = configManager?.Load()?.DataPath ?? "data";
        if (ManagedBookshelfPathGuard.IsProtectedManagedPath(dataRoot, normalizedPath, _linkProbe))
        {
            _logger.LogWarning("[FileSystemController] 拒绝直接修改内部托管书架/知识库目录: {Path}", normalizedPath);
            errorResult = StatusCode(StatusCodes.Status403Forbidden,
                new { error = "该路径属于系统内部托管知识库/书架目录，只允许通过书架接口进行上传或删除操作。" });
            return true;
        }
        return false;
    }

    private static void CopyDirectoryRecursively(string sourceDir, string destinationDir, IFileSystemLinkProbe? linkProbe = null)
    {
        var probe = linkProbe ?? NativeFileSystemLinkProbe.Instance;
        var dir = new DirectoryInfo(sourceDir);
        if (!dir.Exists)
            throw new DirectoryNotFoundException($"源目录未找到: {dir.FullName}");

        if (SafePathGuard.IsLinkOrInaccessible(dir.FullName, out _, probe)) return;
        Directory.CreateDirectory(destinationDir);

        foreach (var file in dir.GetFiles())
        {
            if (SafePathGuard.IsLinkOrInaccessible(file.FullName, out _, probe)) continue;
            var targetFilePath = Path.Combine(destinationDir, file.Name);
            file.CopyTo(targetFilePath, false);
        }

        foreach (var subDir in dir.GetDirectories())
        {
            if (SafePathGuard.IsLinkOrInaccessible(subDir.FullName, out _, probe)) continue;
            var nextTargetSubDir = Path.Combine(destinationDir, subDir.Name);
            CopyDirectoryRecursively(subDir.FullName, nextTargetSubDir, probe);
        }
    }

    internal static void BuildDirectoryZip(string rootPath, string zipFilePath, IFileSystemLinkProbe? linkProbe = null)
    {
        const int maxFiles = 20000;
        const long maxTotalBytes = 2L * 1024 * 1024 * 1024; // 2GB

        int fileCount = 0;
        long totalBytes = 0;
        var probe = linkProbe ?? NativeFileSystemLinkProbe.Instance;

        using var archive = ZipFile.Open(zipFilePath, ZipArchiveMode.Create, Encoding.UTF8);
        var rootDir = new DirectoryInfo(rootPath);

        void AddDirectory(DirectoryInfo currentDir, string relativePath)
        {
            var dirEntry = probe.Inspect(currentDir.FullName);
            if (!dirEntry.IsAccessible || !dirEntry.ExistsOnDisk || !dirEntry.IsDirectory || dirEntry.IsLink) return;

            foreach (var subDir in currentDir.EnumerateDirectories())
            {
                var subEntry = probe.Inspect(subDir.FullName);
                if (!subEntry.IsAccessible || !subEntry.ExistsOnDisk || !subEntry.IsDirectory || subEntry.IsLink) continue;
                var nextRel = string.IsNullOrEmpty(relativePath) ? subDir.Name : $"{relativePath}/{subDir.Name}";
                archive.CreateEntry($"{nextRel}/");
                AddDirectory(subDir, nextRel);
            }

            foreach (var file in currentDir.EnumerateFiles())
            {
                var fileEntry = probe.Inspect(file.FullName);
                if (!fileEntry.IsAccessible || !fileEntry.ExistsOnDisk || fileEntry.IsLink) continue;
                if (++fileCount > maxFiles)
                    throw new InvalidOperationException($"文件夹内文件数量过多（超过 {maxFiles} 个），建议使用命令行打包");

                totalBytes += file.Length;
                if (totalBytes > maxTotalBytes)
                    throw new InvalidOperationException($"文件夹总大小超过安全上限（{maxTotalBytes / 1024 / 1024 / 1024}GB）");

                var entryName = string.IsNullOrEmpty(relativePath) ? file.Name : $"{relativePath}/{file.Name}";
                var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                entry.LastWriteTime = file.LastWriteTime;

                using var fs = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var entryStream = entry.Open();
                fs.CopyTo(entryStream);
            }
        }

        AddDirectory(rootDir, "");
    }

    private static string UniquePath(string dir, string fileName)
    {
        var target = FileBrowserPath.Join(dir, fileName);
        if (!System.IO.File.Exists(target) && !Directory.Exists(target))
        {
            return target;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10000; i++)
        {
            var candidate = FileBrowserPath.Join(dir, $"{stem} ({i}){ext}");
            if (!System.IO.File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return FileBrowserPath.Join(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }
}

public sealed record ReadTextResponse(
    string Path,
    string Name,
    long Size,
    string Content,
    DateTime Modified
);

public sealed record WriteTextRequest(
    string Path,
    string Content,
    string? SourcePath = null
);

public sealed record WriteTextResponse(
    bool Success,
    string Path,
    string Message
);

public sealed record FileActionRequest(
    string Action,
    string SourcePath,
    string? TargetPath = null,
    bool Recursive = false,
    string? SandBoxRoot = null
);

public sealed record FileActionResponse(
    bool Success,
    string Action,
    string SourcePath,
    string? TargetPath,
    string Message
);

public sealed record UploadFileResponse(
    bool Success,
    string Path,
    string Name,
    long Size,
    string Message
);

public sealed record FileSystemEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long Size,
    DateTime Modified
);

public sealed record FileSystemBrowseResponse(
    string Path,
    string? Parent,
    string Name,
    bool IsRoot,
    bool IsVirtualRoot,
    List<FileSystemEntry> Entries,
    int TotalDirectories = 0,
    int TotalFiles = 0,
    long TotalFilesSizeBytes = 0
);

public sealed record CreateDirectoryRequest(
    string Path
);

public sealed record CreateDirectoryResponse(
    bool Success,
    string Path,
    string Message
);

public sealed record SingleFileLineSearchRequest(
    string Path,
    string Pattern,
    bool IsRegex = false,
    bool CaseSensitive = false,
    string? SourcePath = null,
    int MaxMatches = 20000
);
