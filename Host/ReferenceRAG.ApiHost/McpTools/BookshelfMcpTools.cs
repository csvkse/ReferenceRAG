using System.ComponentModel;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.McpTools;

/// <summary>
/// 快速书架 MCP 工具套件（精简内聚版，共 8 个工具，归属独立 bookshelves 模块）。
/// 书内检索与证据回读直接复用 knowledge_search / read_evidence（传 knowledgeBaseIds + documentIds）。
/// </summary>
[McpServerToolType]
public class BookshelfMcpTools
{
    public const long MaxBase64Bytes = 5L * 1024 * 1024;
    private readonly IServiceProvider _serviceProvider;

    public BookshelfMcpTools(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    private static ApiKeyEntity? GetCurrentKey(IServiceProvider sp)
        => sp.GetService<IHttpContextAccessor>()?.HttpContext?.Items["CurrentApiKey"] as ApiKeyEntity;

    private static bool CanAccessShelf(ApiKeyEntity? key, string shelfId, string? shelfName = null)
    {
        if (key == null) return true;
        var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key);
        if (allowedKbs == null) return true;
        return allowedKbs.Any(k =>
            string.Equals(k, shelfId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(shelfName) && string.Equals(k, shelfName, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<(Stream Stream, string FileName, long Length, bool ShouldDispose)> OpenImportSourceAsync(
        IServiceProvider sp,
        ApiKeyEntity? key,
        string? fileName,
        string? content,
        string? localPath,
        string? sourceName,
        string? contentBase64,
        CancellationToken ct)
    {
        int provided = (content != null ? 1 : 0)
                     + (!string.IsNullOrWhiteSpace(localPath) ? 1 : 0)
                     + (!string.IsNullOrWhiteSpace(contentBase64) ? 1 : 0);

        if (provided != 1)
            throw new ArgumentException("content、localPath、contentBase64 必须且只能提供其中一个。");

        if (content != null)
        {
            var finalName = string.IsNullOrWhiteSpace(fileName) ? $"note_{Guid.NewGuid():N}"[..13] + ".md" : fileName.Trim();
            if (string.IsNullOrWhiteSpace(Path.GetExtension(finalName))) finalName += ".md";
            var bytes = Encoding.UTF8.GetBytes(content);
            return (new MemoryStream(bytes), finalName, bytes.LongLength, true);
        }

        if (!string.IsNullOrWhiteSpace(contentBase64))
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new ArgumentException("使用 contentBase64 时必须提供带扩展名的 fileName。");
            var raw = contentBase64.Trim();
            var commaIdx = raw.IndexOf(',');
            if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && commaIdx > 0)
                raw = raw[(commaIdx + 1)..];
            var bytes = Convert.FromBase64String(raw);
            if (bytes.LongLength > MaxBase64Bytes)
                throw new InvalidOperationException($"contentBase64 文件超过 MCP 5 MiB 上限；大文件请走 REST POST /api/bookshelves/{{id}}/books（multipart，支持最高 200 MiB）。");
            return (new MemoryStream(bytes), fileName.Trim(), bytes.LongLength, true);
        }

        // localPath 模式：严格经 IFileAccessPolicy + AllowedSources 沙箱校验，严禁任意文件读取
        var filePolicy = sp.GetService<IFileAccessPolicy>()
            ?? throw new UnauthorizedAccessException("服务端未启用受控文件路径访问策略，禁止通过 localPath 导入。");
        var resolved = await filePolicy.ResolveAsync(localPath!, sourceName, ct);
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"文件不存在: {localPath}");

        var allowedSources = ApiKeyPermissionMatrix.GetEffectiveAllowedSources(key);
        if (allowedSources != null)
        {
            var owner = await filePolicy.FindOwnerAsync(resolved, ct);
            if (owner == null || !allowedSources.Any(s => string.Equals(s, owner.Name, StringComparison.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException("当前 API Key 无权读取该 localPath 所在数据源。");
        }

        // 禁止直接从受保护内部书架目录回环导入
        var dataRoot = sp.GetService<ConfigManager>()?.Load()?.DataPath ?? "data";
        if (ManagedBookshelfPathGuard.IsProtectedManagedPath(dataRoot, resolved))
            throw new UnauthorizedAccessException("禁止从系统内部托管书架目录直接导入。");

        var fi = new FileInfo(resolved);
        var finalFileName = string.IsNullOrWhiteSpace(fileName) ? fi.Name : fileName.Trim();
        var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return (fs, finalFileName, fi.Length, true);
    }

    internal static Task<(Stream Stream, string FileName, long Length, bool ShouldDispose)> OpenImportSourceInternalAsync(
        IServiceProvider sp,
        ApiKeyEntity? key,
        string? fileName,
        string? content,
        string? localPath,
        string? sourceName,
        string? contentBase64,
        CancellationToken ct)
        => OpenImportSourceAsync(sp, key, fileName, content, localPath, sourceName, contentBase64, ct);

    [McpServerTool(Title = "快速书架清单")]
    [Description("列出所有快速书架及其统计摘要（书本数、切片数、向量数、图谱数、上传上限与允许格式）。")]
    public async Task<string> BookshelfList()
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfList), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var key = GetCurrentKey(scope.ServiceProvider);
            var shelves = (await service.ListBookshelvesAsync())
                .Where(s => CanAccessShelf(key, s.Id, s.Name))
                .ToList();

            return McpResult.Ok(new
            {
                success = true,
                enabled = service.IsEnabled,
                count = shelves.Count,
                maxUploadBytes = service.MaxUploadBytes,
                maxUploadMiB = Math.Round(service.MaxUploadBytes / (1024.0 * 1024.0), 1),
                allowedExtensions = service.AllowedExtensions,
                mcpBase64LimitBytes = MaxBase64Bytes,
                templates = service.Templates,
                bookshelves = shelves
            });
        }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "快速书架管理")]
    [Description("创建、更新或删除快速书架（action: create / update / delete；delete 需传 confirm=true 且密钥具备 bookshelves:delete）。")]
    public async Task<string> BookshelfManage(
        [Description("操作类型：create、update 或 delete")] string action,
        [Description("书架 ID（update / delete 必填）")] string? shelfId = null,
        [Description("书架名称（create 必填；update 可选）")] string? name = null,
        [Description("书架描述（可选）")] string? description = null,
        [Description("向量模型规格 ID（如 spec_lexical_only 或 prov_...；可选）")] string? embeddingSpecId = null,
        [Description("默认切片规格 ID（如 spec_chunk_default；可选）")] string? chunkingSpecId = null,
        [Description("启用/停用状态（update 可选）")] bool? enabled = null,
        [Description("删除确认标志，action=delete 时必须为 true")] bool confirm = false,
        [Description("预设书架模板 ID（create 可选：pure_lexical / standard_hybrid / precision_dense / long_book_fast）")] string? templateId = null)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfManage), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var key = GetCurrentKey(scope.ServiceProvider);
            var act = (action ?? string.Empty).Trim().ToLowerInvariant();

            if (act == "create")
            {
                if (string.IsNullOrWhiteSpace(name))
                    return McpResult.Fail("创建书架时 name 不能为空。", McpErrorCodes.InvalidArgument);
                var created = await service.CreateBookshelfAsync(new CreateBookshelfRequest(name, description, embeddingSpecId, chunkingSpecId, templateId));
                return McpResult.Ok(new { success = true, action = "create", bookshelf = created });
            }

            if (string.IsNullOrWhiteSpace(shelfId))
                return McpResult.Fail($"{act} 操作必须提供 shelfId。", McpErrorCodes.InvalidArgument);
            if (!CanAccessShelf(key, shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            if (act == "update")
            {
                var updated = await service.UpdateBookshelfAsync(shelfId, new UpdateBookshelfRequest(name, description, enabled, embeddingSpecId, chunkingSpecId));
                return McpResult.Ok(new { success = true, action = "update", bookshelf = updated });
            }

            if (act == "delete")
            {
                if (key != null && !ApiKeyPermissionMatrix.HasScope(key, "bookshelves:delete"))
                    return McpResult.Fail("当前 API Key 缺少 bookshelves:delete 删除权限。", McpErrorCodes.Forbidden);
                if (!confirm)
                    return McpResult.Fail("删除书架将级联删除全部文件与索引，请显式传入 confirm=true。", McpErrorCodes.InvalidArgument);
                var ok = await service.DeleteBookshelfAsync(shelfId);
                return ok
                    ? McpResult.Ok(new { success = true, action = "delete", shelfId })
                    : McpResult.Fail($"书架不存在: {shelfId}", McpErrorCodes.NotFound);
            }

            return McpResult.Fail($"不支持的 action '{action}'，仅支持 create / update / delete。", McpErrorCodes.InvalidArgument);
        }
        catch (BookshelfDisabledException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.ServiceUnavailable); }
        catch (KnowledgeBaseJobConflictException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.Conflict); }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (ArgumentException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "书架书籍清单与详情")]
    [Description("列出指定书架内的书籍列表（含解析/切片/向量/图谱状态），或传入 bookId 获取单书详情与有效配置。")]
    public async Task<string> BookshelfListBooks(
        [Description("书架 ID（必填）")] string shelfId,
        [Description("单书 ID（可选；传入则返回该书详情）")] string? bookId = null,
        [Description("按文件名或书名筛选（可选）")] string? search = null,
        [Description("页码，默认 1")] int page = 1,
        [Description("每页条数，默认 50，上限 200")] int pageSize = 50)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfListBooks), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            if (string.IsNullOrWhiteSpace(shelfId))
                return McpResult.Fail("shelfId 不能为空。", McpErrorCodes.InvalidArgument);
            if (!CanAccessShelf(GetCurrentKey(scope.ServiceProvider), shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            if (!string.IsNullOrWhiteSpace(bookId))
            {
                var book = await service.GetBookAsync(shelfId, bookId);
                return book == null
                    ? McpResult.Fail($"书籍不存在: {bookId}", McpErrorCodes.NotFound)
                    : McpResult.Ok(new { success = true, book });
            }

            var res = await service.ListBooksAsync(shelfId, page, pageSize, search);
            return McpResult.Ok(new { success = true, shelfId, res.TotalCount, res.Page, res.PageSize, books = res.Items });
        }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "添加书籍到书架")]
    [Description("向指定书架添加书籍（content / localPath / contentBase64 三选一）。同名文件默认 conflictPolicy=prompt 返回冲突建议；大文件请改用 REST multipart 上传。")]
    public async Task<string> BookshelfAddBook(
        [Description("目标书架 ID（必填）")] string shelfId,
        [Description("文件名（contentBase64 必填；content 留空则自动生成 .md 文件名；localPath 留空取原文件名）")] string? fileName = null,
        [Description("纯文本或 Markdown 正文内容（三选一）")] string? content = null,
        [Description("服务器已授权源目录内的文件路径（三选一，流式复制导入）")] string? localPath = null,
        [Description("可选源名称，用于 localPath 沙箱归属解析")] string? sourceName = null,
        [Description("小文件 Base64 内容，上限 5 MiB（三选一）")] string? contentBase64 = null,
        [Description("同名冲突策略：prompt（默认返回冲突信息）、rename（自动重命名共存）、replace（覆盖替换）")] string conflictPolicy = "prompt",
        [Description("上传后自动处理：none（默认）、chunk、chunk_embed 或 full")] string autoProcess = "none")
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfAddBook), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            if (string.IsNullOrWhiteSpace(shelfId))
                return McpResult.Fail("shelfId 不能为空。", McpErrorCodes.InvalidArgument);
            var key = GetCurrentKey(scope.ServiceProvider);
            if (!CanAccessShelf(key, shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var (stream, finalName, length, shouldDispose) = await OpenImportSourceAsync(
                scope.ServiceProvider, key, fileName, content, localPath, sourceName, contentBase64, CancellationToken.None);
            try
            {
                var result = await service.UploadBookAsync(shelfId, stream, finalName, length, conflictPolicy, autoProcess);
                return McpResult.Ok(new { success = true, result });
            }
            finally
            {
                if (shouldDispose) await stream.DisposeAsync();
            }
        }
        catch (BookshelfDisabledException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.ServiceUnavailable); }
        catch (BookshelfFileConflictException ex)
        {
            return McpResult.Ok(new
            {
                success = false,
                errorCode = McpErrorCodes.Conflict,
                code = "FileAlreadyExists",
                error = ex.Message,
                fileName = ex.FileName,
                existingBookId = ex.ExistingBookId,
                suggestedFileName = ex.SuggestedFileName
            });
        }
        catch (FileAccessDeniedException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.Forbidden); }
        catch (UnauthorizedAccessException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.Forbidden); }
        catch (KnowledgeBaseJobConflictException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.Conflict); }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (FileNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (ArgumentException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "删除书架书籍")]
    [Description("从书架中双删单本书籍（同步删除数据库索引、图谱节点与物理文件）。")]
    public async Task<string> BookshelfDeleteBook(
        [Description("书架 ID（必填）")] string shelfId,
        [Description("书籍 ID（必填）")] string bookId)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfDeleteBook), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            if (string.IsNullOrWhiteSpace(shelfId) || string.IsNullOrWhiteSpace(bookId))
                return McpResult.Fail("shelfId 与 bookId 不能为空。", McpErrorCodes.InvalidArgument);
            if (!CanAccessShelf(GetCurrentKey(scope.ServiceProvider), shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var ok = await service.DeleteBookAsync(shelfId, bookId);
            return ok
                ? McpResult.Ok(new { success = true, shelfId, bookId, deleted = true })
                : McpResult.Fail($"书籍不存在: {bookId}", McpErrorCodes.NotFound);
        }
        catch (BookshelfDisabledException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.ServiceUnavailable); }
        catch (KnowledgeBaseJobConflictException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.Conflict); }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "调整单书处理配置")]
    [Description("覆写单本书籍的切片规格、内联 Token/Overlap、OCR 页范围或图谱策略（或 resetToShelfDefault=true 恢复继承书架默认）。禁止单书切换向量模型。")]
    public async Task<string> BookshelfUpdateBookConfig(
        [Description("书架 ID（必填）")] string shelfId,
        [Description("书籍 ID（必填）")] string bookId,
        [Description("切片规格 ID（可选，如 spec_chunk_precision_dense）")] string? chunkingSpecId = null,
        [Description("内联 MaxTokens 覆写（64~8192，可选）")] int? inlineMaxTokens = null,
        [Description("内联 MinTokens 覆写（可选）")] int? inlineMinTokens = null,
        [Description("内联 OverlapTokens 覆写（可选）")] int? inlineOverlapTokens = null,
        [Description("内联策略类型覆写（可选）")] string? inlineStrategyType = null,
        [Description("是否开启扫描件 OCR（可选）")] bool? enableOcr = null,
        [Description("OCR/解析起始页（可选）")] int? startPage = null,
        [Description("OCR/解析最大页数（可选）")] int? maxPages = null,
        [Description("图谱抽取策略（auto / two_phase_fast / top_frequency，可选）")] string? graphStrategy = null,
        [Description("图谱配额档位（auto / compact / standard / rich，可选）")] string? graphTier = null,
        [Description("设为 true 则清除单书覆写、恢复继承书架默认")] bool resetToShelfDefault = false)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfUpdateBookConfig), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            if (string.IsNullOrWhiteSpace(shelfId) || string.IsNullOrWhiteSpace(bookId))
                return McpResult.Fail("shelfId 与 bookId 不能为空。", McpErrorCodes.InvalidArgument);
            if (!CanAccessShelf(GetCurrentKey(scope.ServiceProvider), shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var updated = await service.UpdateBookConfigAsync(shelfId, bookId, new UpdateBookConfigRequest(
                ChunkingSpecId: chunkingSpecId,
                InlineMaxTokens: inlineMaxTokens,
                InlineMinTokens: inlineMinTokens,
                InlineOverlapTokens: inlineOverlapTokens,
                InlineStrategyType: inlineStrategyType,
                EnableOcr: enableOcr,
                StartPage: startPage,
                MaxPages: maxPages,
                GraphStrategy: graphStrategy,
                GraphTier: graphTier,
                ResetToShelfDefault: resetToShelfDefault));
            return McpResult.Ok(new { success = true, book = updated });
        }
        catch (BookshelfDisabledException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.ServiceUnavailable); }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (ArgumentException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "单书快速处理")]
    [Description("对单本书籍执行快速切片（chunk）、向量化（embed）、知识图谱生成（graph）或一键全流程（all）。")]
    public async Task<string> BookshelfProcessBook(
        [Description("书架 ID（必填）")] string shelfId,
        [Description("书籍 ID（必填）")] string bookId,
        [Description("处理动作：chunk、embed、graph 或 all")] string action,
        [Description("chunk/all 时是否强制开启 OCR（可选）")] bool? enableOcr = null,
        [Description("chunk/all 时的起始页（可选）")] int? startPage = null,
        [Description("chunk/all 时的最大页数（可选）")] int? maxPages = null,
        [Description("graph/all 时的图谱策略（可选）")] string? graphStrategy = null,
        [Description("graph/all 时的图谱档位（可选）")] string? graphTier = null)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfProcessBook), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            if (string.IsNullOrWhiteSpace(shelfId) || string.IsNullOrWhiteSpace(bookId))
                return McpResult.Fail("shelfId 与 bookId 不能为空。", McpErrorCodes.InvalidArgument);
            if (!CanAccessShelf(GetCurrentKey(scope.ServiceProvider), shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var act = (action ?? string.Empty).Trim().ToLowerInvariant();
            switch (act)
            {
                case "chunk":
                    var ch = await service.ChunkBookAsync(shelfId, bookId, new BookChunkOptions(enableOcr, startPage, maxPages));
                    return McpResult.Ok(new { success = true, action = "chunk", chunkResult = ch });
                case "embed":
                    var em = await service.EmbedBookAsync(shelfId, bookId);
                    return McpResult.Ok(new { success = em.Status == "Ready", action = "embed", embedResult = em });
                case "graph":
                    var gr = await service.BuildBookGraphAsync(shelfId, bookId, graphStrategy, graphTier);
                    return McpResult.Ok(new { success = gr.Status == "Ready", action = "graph", graphResult = gr });
                case "all":
                    var cAll = await service.ChunkBookAsync(shelfId, bookId, new BookChunkOptions(enableOcr, startPage, maxPages));
                    BookEmbedResult? eAll = null;
                    if (cAll.ChunkCount > 0 && cAll.EmbeddingStatus != "NotRequired")
                        eAll = await service.EmbedBookAsync(shelfId, bookId);
                    BookGraphResult? gAll = null;
                    if (cAll.ChunkCount > 0)
                        gAll = await service.BuildBookGraphAsync(shelfId, bookId, graphStrategy, graphTier);
                    return McpResult.Ok(new { success = true, action = "all", chunkResult = cAll, embedResult = eAll, graphResult = gAll });
                default:
                    return McpResult.Fail($"不支持的 action '{action}'，仅支持 chunk / embed / graph / all。", McpErrorCodes.InvalidArgument);
            }
        }
        catch (BookshelfDisabledException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.ServiceUnavailable); }
        catch (KnowledgeBaseJobConflictException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.Conflict); }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (FileNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (InvalidOperationException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.InvalidArgument); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }

    [McpServerTool(Title = "单书快速验证")]
    [Description("快速验证单本书籍的处理结果，返回可检索就绪状态、切片/Token 统计、向量覆盖率、图谱节点数、预警信息与切片采样。")]
    public async Task<string> BookshelfVerifyBook(
        [Description("书架 ID（必填）")] string shelfId,
        [Description("书籍 ID（必填）")] string bookId)
    {
        using var scope = _serviceProvider.CreateScope();
        if (!McpPermissionGuard.CheckPermission(scope.ServiceProvider, nameof(BookshelfVerifyBook), out var error))
            return error ?? McpResult.Fail("权限检查失败", McpErrorCodes.Forbidden);

        try
        {
            if (string.IsNullOrWhiteSpace(shelfId) || string.IsNullOrWhiteSpace(bookId))
                return McpResult.Fail("shelfId 与 bookId 不能为空。", McpErrorCodes.InvalidArgument);
            if (!CanAccessShelf(GetCurrentKey(scope.ServiceProvider), shelfId))
                return McpResult.Fail($"无权访问书架 '{shelfId}'。", McpErrorCodes.Forbidden);

            var service = scope.ServiceProvider.GetRequiredService<IBookshelfService>();
            var verify = await service.VerifyBookAsync(shelfId, bookId);
            return McpResult.Ok(new { success = true, verify });
        }
        catch (KeyNotFoundException ex) { return McpResult.Fail(ex.Message, McpErrorCodes.NotFound); }
        catch (Exception ex) { return McpResult.FailException(ex); }
    }
}
