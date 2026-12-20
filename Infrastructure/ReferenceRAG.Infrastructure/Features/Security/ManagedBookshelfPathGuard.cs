using System.Text;
using System.Text.RegularExpressions;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;

namespace ReferenceRAG.Core.Features.Security;

/// <summary>
/// 快速书架内部托管目录守卫：
/// 1) 拦截 FileSystemController 等通用文件接口对 {dataRoot}/kbs/{kbId}/files/ 及 .staging/ 的任意篡改；
/// 2) 校验书架上传文件名安全性（扁平化、禁路径穿越、禁控制字符/Windows 保留名/隐藏文件）；
/// 3) 校验扩展名白名单与二进制魔数防伪装。
/// </summary>
public static partial class ManagedBookshelfPathGuard
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> DefaultAllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".epub", ".docx", ".txt", ".md", ".markdown", ".csv", ".rst", ".html", ".htm", ".json", ".yaml", ".yml", ".xml", ".log"
    };

    private static readonly HashSet<string> BinaryDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".epub", ".docx"
    };

    [GeneratedRegex(@"[\x00-\x1F\x7F<>:""/\\|?*]")]
    private static partial Regex IllegalFileNameCharsRegex();

    public static string GetBookshelfRoot(string dataRoot, string knowledgeBaseId)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("dataRoot 不能为空", nameof(dataRoot));
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) throw new ArgumentException("knowledgeBaseId 不能为空", nameof(knowledgeBaseId));
        return Path.GetFullPath(Path.Combine(dataRoot, "kbs", knowledgeBaseId, "files"));
    }

    public static string GetBookshelfStagingRoot(string dataRoot, string knowledgeBaseId)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("dataRoot 不能为空", nameof(dataRoot));
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) throw new ArgumentException("knowledgeBaseId 不能为空", nameof(knowledgeBaseId));
        return Path.GetFullPath(Path.Combine(dataRoot, "kbs", knowledgeBaseId, ".staging"));
    }

    /// <summary>
    /// 判断给定物理路径是否落在任意知识库的内部托管文件目录（{dataRoot}/kbs/*/files 或 .staging）内，
    /// 或是否就是包含托管文件目录的父级（例如 {dataRoot}/kbs/{kbId}、{dataRoot}/kbs 或 {dataRoot}）。
    /// 对 FileSystemController 的写/删/移/重命名操作强制拦截，防止绕过书架 API 篡改内部文件。
    /// </summary>
    public static bool IsProtectedManagedPath(string dataRoot, string candidatePath, IFileSystemLinkProbe? linkProbe = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || string.IsNullOrWhiteSpace(candidatePath))
            return false;

        try
        {
            var kbsRoot = Path.GetFullPath(Path.Combine(dataRoot, "kbs"));
            var fullCandidate = Path.GetFullPath(candidatePath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            // 先检查候选路径是否就是 kbsRoot 的祖先或自身（删除/移动整个 data/kbs 同样危险）
            var relFromCandidateToKbs = Path.GetRelativePath(fullCandidate, kbsRoot);
            if (relFromCandidateToKbs == "." || (!Path.IsPathRooted(relFromCandidateToKbs) &&
                relFromCandidateToKbs != ".." &&
                !relFromCandidateToKbs.StartsWith(".." + Path.DirectorySeparatorChar, comparison) &&
                !relFromCandidateToKbs.StartsWith(".." + Path.AltDirectorySeparatorChar, comparison)))
            {
                return true;
            }

            // 检查候选路径是否在 kbs/{kbId}/files 或 kbs/{kbId}/.staging 之内（或恰好等于 kbs/{kbId}）
            var rel = Path.GetRelativePath(kbsRoot, fullCandidate);
            if (Path.IsPathRooted(rel) || rel == ".." ||
                rel.StartsWith(".." + Path.DirectorySeparatorChar, comparison) ||
                rel.StartsWith(".." + Path.AltDirectorySeparatorChar, comparison))
            {
                return false;
            }

            var segments = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 1)
            {
                // 直接操作 {dataRoot}/kbs/{kbId} 目录本身 -> 禁止通过通用文件 API 修改
                return true;
            }

            if (segments.Length >= 2 &&
                (string.Equals(segments[1], "files", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(segments[1], ".staging", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // 保护 kb.db 及 WAL/SHM
            if (segments.Length == 2 && segments[1].StartsWith("kb.db", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 若是符号链接指向受保护目录，也拦截
            var probe = linkProbe ?? NativeFileSystemLinkProbe.Instance;
            var linkInfo = probe.Inspect(fullCandidate);
            if (linkInfo.IsLink && !string.IsNullOrWhiteSpace(linkInfo.FinalTarget) &&
                !string.Equals(Path.GetFullPath(linkInfo.FinalTarget), fullCandidate, comparison))
            {
                return IsProtectedManagedPath(dataRoot, linkInfo.FinalTarget, probe);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 规范化并校验书架上传文件名（仅允许扁平化安全文件名）。
    /// </summary>
    public static string SanitizeAndValidateFileName(string? rawFileName, IEnumerable<string>? allowedExtensions = null)
    {
        if (string.IsNullOrWhiteSpace(rawFileName))
            throw new ArgumentException("文件名不能为空。");

        // 显式拒绝路径分隔符与穿越特征（先检查原始输入，防止 ../../foo.pdf 被静默剥离成 foo.pdf）
        var trimmed = rawFileName.Trim().Normalize(NormalizationForm.FormC);
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException("文件名非法：禁止包含路径分隔符或 '..'。");
        }

        if (IllegalFileNameCharsRegex().IsMatch(trimmed))
            throw new ArgumentException("文件名包含非法字符。");

        if (trimmed.StartsWith('.'))
            throw new ArgumentException("禁止上传隐藏文件（以 '.' 开头）。");

        var baseName = Path.GetFileNameWithoutExtension(trimmed);
        if (string.IsNullOrWhiteSpace(baseName) || WindowsReservedNames.Contains(baseName.Trim()))
            throw new ArgumentException($"文件名 '{trimmed}' 为系统保留名或无有效主文件名。");

        var ext = Path.GetExtension(trimmed);
        if (string.IsNullOrWhiteSpace(ext))
            throw new ArgumentException("文件必须包含受支持的扩展名。");

        var allowed = allowedExtensions != null
            ? new HashSet<string>(allowedExtensions.Select(e => e.StartsWith('.') ? e : "." + e), StringComparer.OrdinalIgnoreCase)
            : DefaultAllowedExtensions;

        if (!allowed.Contains(ext))
            throw new ArgumentException($"不支持的文件格式 '{ext}'。当前支持：{string.Join(", ", allowed.OrderBy(x => x))}");

        if (trimmed.Length > 200)
            throw new ArgumentException("文件名长度不能超过 200 个字符。");

        return trimmed;
    }

    /// <summary>
    /// 校验文件头魔数，防止伪装扩展名（例如 .exe 改名为 .pdf / .md）。
    /// </summary>
    public static void ValidateFileMagic(string fileName, ReadOnlySpan<byte> header)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (header.Length == 0)
            throw new ArgumentException("文件内容为空。");

        if (ext == ".pdf")
        {
            // PDF 必须以 %PDF- 开头
            if (header.Length < 5 || header[0] != (byte)'%' || header[1] != (byte)'P' || header[2] != (byte)'D' || header[3] != (byte)'F' || header[4] != (byte)'-')
                throw new ArgumentException("文件头与 .pdf 格式不匹配，已拒绝上传。");
            return;
        }

        if (ext is ".epub" or ".docx")
        {
            // EPUB / DOCX 本质为 ZIP 容器（PK\x03\x04 或空归档 PK\x05\x06）
            if (header.Length < 4 || header[0] != 0x50 || header[1] != 0x4B || (header[2] != 0x03 && header[2] != 0x05))
                throw new ArgumentException($"文件头与 {ext} 容器格式不匹配，已拒绝上传。");
            return;
        }

        if (!BinaryDocumentExtensions.Contains(ext) && BinaryMagicGuard.IsKnownBinary(header))
        {
            throw new ArgumentException($"检测到二进制文件特征，拒绝作为文本格式 '{ext}' 上传。");
        }
    }

    /// <summary>
    /// 为冲突重命名策略生成唯一文件名（保留扩展名，例如 foo.pdf -> foo (1).pdf）。
    /// </summary>
    public static string GenerateUniqueFileName(string directoryPath, string safeFileName, Func<string, bool>? existsOverride = null)
    {
        var stem = Path.GetFileNameWithoutExtension(safeFileName);
        var ext = Path.GetExtension(safeFileName);
        bool Exists(string name) => existsOverride != null
            ? existsOverride(name)
            : File.Exists(Path.Combine(directoryPath, name));

        if (!Exists(safeFileName)) return safeFileName;

        for (int i = 1; i <= 9999; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!Exists(candidate)) return candidate;
        }

        return $"{stem}_{Guid.NewGuid().ToString("N")[..6]}{ext}";
    }

    /// <summary>
    /// 确认目标路径严格位于书架 files 根目录内且不包含任何符号链接。
    /// </summary>
    public static string EnsureSafeTargetPath(string bookshelfRoot, string safeFileName, IFileSystemLinkProbe? linkProbe = null)
    {
        var target = Path.GetFullPath(Path.Combine(bookshelfRoot, safeFileName));
        var check = SafePathGuard.ValidatePathWithinRoot(
            bookshelfRoot,
            target,
            SymlinkGuardMode.RejectAnyLink,
            linkProbe,
            allowMissingLeafOrSegments: true);
        if (!check.IsAllowed)
        {
            throw new UnauthorizedAccessException($"目标路径未通过安全边界校验: {check.DiagnosticReason}");
        }
        return target;
    }
}
