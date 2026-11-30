using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.McpTools;

namespace ReferenceRAG.ApiHost.Services;

internal static class OcrImageInput
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxDocumentBytes = 50 * 1024 * 1024;

    public static byte[] DecodeBase64(string input, bool allowPdf = false)
    {
        var maxAllowed = allowPdf ? MaxDocumentBytes : MaxBytes;
        if (input.Length > (maxAllowed + 2) / 3 * 4 + 128)
            throw new InvalidDataException($"输入数据超过 {maxAllowed / (1024 * 1024)} MB。");
        var comma = input.IndexOf(',');
        if (input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            input = input[(comma + 1)..];
        return Validate(Convert.FromBase64String(input), allowPdf);
    }

    public static byte[] Validate(byte[] bytes, bool allowPdf = false)
    {
        var maxAllowed = allowPdf ? MaxDocumentBytes : MaxBytes;
        if (bytes.Length > maxAllowed)
            throw new InvalidDataException($"输入文件超过 {maxAllowed / (1024 * 1024)} MB。");

        bool valid = allowPdf
            ? (BinaryMagicGuard.IsImage(bytes) || BinaryMagicGuard.IsPdf(bytes))
            : BinaryMagicGuard.IsImage(bytes);

        if (!valid)
            throw new InvalidDataException(allowPdf
                ? "请提供有效的图像（PNG/JPEG/BMP/GIF/WebP/TIFF）或 PDF 文档。"
                : "请提供有效的 PNG、JPEG、BMP、GIF、WebP 或 TIFF 图像。");
        return bytes;
    }

    public static Task<byte[]> ReadPathAsync(ISourceCatalog catalog, ApiKeyEntity? key, string path, CancellationToken ct)
        => ReadPathAsync(catalog, key, path, extraAllowedRoots: null, allowPdf: false, ct);

    public static async Task<byte[]> ReadPathAsync(
        ISourceCatalog catalog,
        ApiKeyEntity? key,
        string path,
        IReadOnlyList<string>? extraAllowedRoots,
        bool allowPdf,
        CancellationToken ct,
        IFileSystemLinkProbe? linkProbe = null,
        ILogger? logger = null)
    {
        const string denied = "图像路径不在当前调用者可访问的数据源或授权目录内。";
        if (!Path.IsPathFullyQualified(path)) throw new FileAccessDeniedException(denied);
        var absolute = Path.GetFullPath(path);

        string? matchedRoot = null;
        var owner = (await catalog.ListAsync(ct)).Where(source => IsInside(source.Path, absolute))
            .OrderByDescending(source => Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Path)).Length).FirstOrDefault();

        if (owner != null)
        {
            var allowedSources = ApiKeyPermissionMatrix.GetEffectiveAllowedSources(key);
            var allowedKbs = ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(key);
            if (!owner.Enabled ||
                (allowedSources != null && !allowedSources.Contains(owner.AuthorizationName ?? owner.Name, StringComparer.OrdinalIgnoreCase)) ||
                (allowedKbs != null && (owner.KnowledgeBaseId == null || !allowedKbs.Contains(owner.KnowledgeBaseId, StringComparer.OrdinalIgnoreCase))))
            {
                logger?.LogWarning("[OcrImageInput] 数据源或知识库作用域拒绝访问: Path={Path}, Owner={Owner}", absolute, owner.Name);
                throw new FileAccessDeniedException(denied);
            }
            matchedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(owner.Path));
        }
        else if (extraAllowedRoots is { Count: > 0 })
        {
            // 仅当显式配置了外部图片白名单目录且当前密钥未做自定义数据源隔离限制时，才允许访问外部白名单目录
            bool isScopeUnrestricted = key == null || string.Equals(key.SourceScopeMode, "all", StringComparison.OrdinalIgnoreCase);
            if (!isScopeUnrestricted)
            {
                logger?.LogWarning("[OcrImageInput] 非全量范围 API Key 禁止读取外部图片白名单目录: Path={Path}", absolute);
                throw new FileAccessDeniedException(denied);
            }

            matchedRoot = extraAllowedRoots
                .Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r) && IsInside(r, absolute))
                .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))
                .OrderByDescending(r => r.Length)
                .FirstOrDefault();
        }

        if (matchedRoot == null)
        {
            logger?.LogWarning("[OcrImageInput] 路径不在任何已注册数据源或授权白名单目录内: Path={Path}", absolute);
            throw new FileAccessDeniedException(denied);
        }

        var pathCheck = SafePathGuard.ValidatePathWithinRoot(
            matchedRoot,
            absolute,
            SymlinkGuardMode.ResolveAndContain,
            linkProbe,
            allowMissingLeafOrSegments: true);

        if (!pathCheck.IsAllowed)
        {
            logger?.LogWarning(
                "[OcrImageInput] 安全路径守卫拒绝访问: Path={Path}, Kind={Kind}, Reason={Reason}",
                absolute, pathCheck.DenialKind, pathCheck.DiagnosticReason);
            throw new FileAccessDeniedException(denied);
        }

        var physicalPath = pathCheck.ResolvedPhysicalPath ?? absolute;
        if (!File.Exists(physicalPath))
            throw new FileNotFoundException("图像文件不存在。", physicalPath);

        using var safeHandle = File.OpenHandle(physicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var stream = new FileStream(safeHandle, FileAccess.Read);
        return await ReadStreamAsync(stream, allowPdf, ct);
    }

    public static Task<byte[]> ReadStreamAsync(Stream input, CancellationToken ct)
        => ReadStreamAsync(input, allowPdf: false, ct);

    public static async Task<byte[]> ReadStreamAsync(Stream input, bool allowPdf, CancellationToken ct)
    {
        var maxAllowed = allowPdf ? MaxDocumentBytes : MaxBytes;
        if (input.CanSeek && input.Length > maxAllowed)
            throw new InvalidDataException($"输入文件超过 {maxAllowed / (1024 * 1024)} MB。");
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + read > maxAllowed)
                throw new InvalidDataException($"输入文件超过 {maxAllowed / (1024 * 1024)} MB。");
            output.Write(buffer, 0, read);
        }
        return Validate(output.ToArray(), allowPdf);
    }

    private static bool IsInside(string root, string file)
    {
        if (!Path.IsPathFullyQualified(root)) return false;
        var relative = Path.GetRelativePath(root, file);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
