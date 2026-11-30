using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReferenceRAG.Core.Features.Security;

/// <summary>
/// 跨平台符号链接与重解析点校验策略模式
/// </summary>
public enum SymlinkGuardMode
{
    /// <summary>
    /// 严格禁止任何真实符号链接或 NTFS 目录联接点 (Junction)，用于防目录遍历成环及严格实体隔离；
    /// 对 Linux CIFS (mapposix) / 云占位符等 LinkTarget 为空的常规条目自动放行。
    /// </summary>
    RejectAnyLink = 0,

    /// <summary>
    /// 允许合法链接，但强制解析其最终实体目标 (ResolveLinkTarget) 并校验其必须落在授权根沙箱范围内；
    /// 悬空链接、成环链接或逃逸链接一律拒绝。
    /// </summary>
    ResolveAndContain = 1
}

/// <summary>
/// 底层文件系统条目探测快照
/// </summary>
public readonly record struct FileSystemLinkProbeResult(
    bool ExistsOnDisk,
    bool IsDirectory,
    string? LinkTarget,
    string? FinalTarget,
    bool IsAccessible,
    string? DenialReason = null)
{
    public bool IsLink => !string.IsNullOrEmpty(LinkTarget);
}

/// <summary>
/// 文件系统链接探测适配器接口（支持测试注入 CIFS 属性模拟替身）
/// </summary>
public interface IFileSystemLinkProbe
{
    FileSystemLinkProbeResult Inspect(string path);
}

/// <summary>
/// 基于 .NET BCL 原生跨平台 LinkTarget / ResolveLinkTarget 的物理文件系统探测器：
/// 先按 ReparsePoint 位掩码快速剪枝 99.9% 普通本地条目（零额外读链 syscall），
/// 仅当命中 ReparsePoint 时进一步读取 LinkTarget：
/// - 若 LinkTarget == null（如 Linux CIFS mapposix 普通 SMB 文件、Windows 云占位文件）视为正常条目放行；
/// - 若 LinkTarget != null（POSIX 符号链接、Windows Symlink 与 NTFS Junction）返回真实链接目标并解析最终实体。
/// </summary>
public sealed class NativeFileSystemLinkProbe : IFileSystemLinkProbe
{
    public static NativeFileSystemLinkProbe Instance { get; } = new();

    public FileSystemLinkProbeResult Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new FileSystemLinkProbeResult(false, false, null, null, false, "路径为空");
        }

        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 文件不存在时，尝试探测是否存在悬空链接句柄元数据
            var fallbackTarget = TryReadRawLinkTarget(path, isDirectory: false) ?? TryReadRawLinkTarget(path, isDirectory: true);
            if (!string.IsNullOrEmpty(fallbackTarget))
            {
                return new FileSystemLinkProbeResult(true, false, fallbackTarget, null, false, "悬空符号链接目标不存在");
            }
            return new FileSystemLinkProbeResult(false, false, null, null, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            return new FileSystemLinkProbeResult(false, false, null, null, false, ex.Message);
        }

        bool isDir = (attrs & FileAttributes.Directory) != 0;
        if ((attrs & FileAttributes.ReparsePoint) == 0)
        {
            return new FileSystemLinkProbeResult(true, isDir, null, null, true);
        }

        try
        {
            FileSystemInfo info = isDir ? new DirectoryInfo(path) : new FileInfo(path);
            string? linkTarget = info.LinkTarget;
            if (string.IsNullOrEmpty(linkTarget))
            {
                // Linux CIFS (mapposix) 普通文件及非链接重解析点：LinkTarget 严格为 null，不应误判为符号链接
                return new FileSystemLinkProbeResult(true, isDir, null, null, true);
            }

            string? finalTarget = null;
            try
            {
                finalTarget = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (string.IsNullOrEmpty(finalTarget))
                {
                    var parent = Path.GetDirectoryName(Path.GetFullPath(path));
                    finalTarget = parent != null ? Path.GetFullPath(linkTarget, parent) : Path.GetFullPath(linkTarget);
                }
                else
                {
                    finalTarget = Path.GetFullPath(finalTarget);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return new FileSystemLinkProbeResult(true, isDir, linkTarget, null, false, ex.Message);
            }

            return new FileSystemLinkProbeResult(true, isDir, linkTarget, finalTarget, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            return new FileSystemLinkProbeResult(true, isDir, null, null, false, ex.Message);
        }
    }

    private static string? TryReadRawLinkTarget(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            return string.IsNullOrEmpty(info.LinkTarget) ? null : info.LinkTarget;
        }
        catch
        {
            return null;
        }
    }
}

public enum SafePathDenialKind
{
    None = 0,
    OutOfRoot = 1,
    LinkDenied = 2,
    LinkEscaped = 3,
    Inaccessible = 4,
    NotDirectory = 5
}

public readonly record struct SafePathValidationResult(
    bool IsAllowed,
    SafePathDenialKind DenialKind,
    string? NormalizedTarget,
    string? ResolvedPhysicalPath,
    string? DiagnosticReason);

/// <summary>
/// 全仓统一的跨平台安全路径与符号链接守卫（单一事实来源）：
/// 统一替代各模块散落的 FileAttributes.ReparsePoint 检查，兼顾 Linux CIFS 兼容与防符号链接逃逸/Windows Junction 拦截。
/// </summary>
public static class SafePathGuard
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// 校验目标路径是否在指定根目录下，且沿途各分量满足指定的链接安全策略。
    /// </summary>
    public static SafePathValidationResult ValidatePathWithinRoot(
        string rootPath,
        string targetPath,
        SymlinkGuardMode mode = SymlinkGuardMode.ResolveAndContain,
        IFileSystemLinkProbe? probe = null,
        IReadOnlyCollection<string>? additionalContainedRoots = null,
        bool allowMissingLeafOrSegments = true)
    {
        probe ??= NativeFileSystemLinkProbe.Instance;

        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(targetPath) ||
            !Path.IsPathFullyQualified(rootPath) || !Path.IsPathFullyQualified(targetPath))
        {
            return new SafePathValidationResult(false, SafePathDenialKind.OutOfRoot, null, null, "根路径或目标路径未完全限定");
        }

        string normRoot;
        string normTarget;
        try
        {
            normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            normTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new SafePathValidationResult(false, SafePathDenialKind.OutOfRoot, null, null, ex.Message);
        }

        if (!IsWithin(normTarget, normRoot))
        {
            return new SafePathValidationResult(false, SafePathDenialKind.OutOfRoot, normTarget, null,
                $"路径超出根目录边界: {normTarget} !<= {normRoot}");
        }

        var allowedRoots = new List<string> { normRoot };
        if (additionalContainedRoots != null)
        {
            foreach (var r in additionalContainedRoots)
            {
                if (!string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r))
                {
                    allowedRoots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)));
                }
            }
        }

        var rootProbe = probe.Inspect(normRoot);
        if (!rootProbe.IsAccessible)
        {
            return new SafePathValidationResult(false, SafePathDenialKind.Inaccessible, normTarget, null,
                rootProbe.DenialReason ?? $"根目录不可访问: {normRoot}");
        }

        if (rootProbe.IsLink)
        {
            if (mode == SymlinkGuardMode.RejectAnyLink)
            {
                return new SafePathValidationResult(false, SafePathDenialKind.LinkDenied, normTarget, null,
                    $"根目录属于符号链接或目录联接点: {normRoot}");
            }

            // 管理员显式配置的根目录本身若是受控系统链接，记录其物理规范根供同源内部链接判定
            if (!string.IsNullOrEmpty(rootProbe.FinalTarget))
            {
                allowedRoots.Add(Path.TrimEndingDirectorySeparator(rootProbe.FinalTarget));
            }
        }

        var relative = Path.GetRelativePath(normRoot, normTarget);
        if (relative == ".")
        {
            return new SafePathValidationResult(true, SafePathDenialKind.None, normTarget, rootProbe.FinalTarget ?? normTarget, null);
        }

        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = normRoot;
        string? resolvedPath = normTarget;

        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var entry = probe.Inspect(current);

            if (!entry.IsAccessible)
            {
                return new SafePathValidationResult(false, SafePathDenialKind.Inaccessible, normTarget, null,
                    entry.DenialReason ?? $"路径分量不可访问或为悬空/循环链接: {current}");
            }

            if (!entry.ExistsOnDisk)
            {
                if (!allowMissingLeafOrSegments)
                {
                    return new SafePathValidationResult(false, SafePathDenialKind.Inaccessible, normTarget, null,
                        $"路径分量不存在: {current}");
                }
                break;
            }

            if (entry.IsLink)
            {
                if (mode == SymlinkGuardMode.RejectAnyLink)
                {
                    return new SafePathValidationResult(false, SafePathDenialKind.LinkDenied, normTarget, null,
                        $"路径分量命中符号链接或重分析别名: {current} -> {entry.LinkTarget}");
                }

                if (string.IsNullOrEmpty(entry.FinalTarget))
                {
                    return new SafePathValidationResult(false, SafePathDenialKind.LinkEscaped, normTarget, null,
                        $"无法解析链接物理目标: {current}");
                }

                var finalNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.FinalTarget));
                if (!allowedRoots.Any(root => IsWithin(finalNorm, root)))
                {
                    return new SafePathValidationResult(false, SafePathDenialKind.LinkEscaped, normTarget, finalNorm,
                        $"符号链接目标逃逸授权边界: {current} -> {finalNorm}");
                }

                // 验证链接目标本身不是悬空目标或不可读循环链接
                var targetProbe = probe.Inspect(finalNorm);
                if (!targetProbe.IsAccessible || (entry.ExistsOnDisk && !targetProbe.ExistsOnDisk))
                {
                    return new SafePathValidationResult(false, SafePathDenialKind.Inaccessible, normTarget, finalNorm,
                        $"符号链接最终目标不可访问或为悬空目标: {finalNorm}");
                }

                if (i == segments.Length - 1)
                {
                    resolvedPath = finalNorm;
                }
                else
                {
                    current = finalNorm;
                    resolvedPath = i + 1 < segments.Length
                        ? Path.Combine(new[] { finalNorm }.Concat(segments.Skip(i + 1)).ToArray())
                        : finalNorm;
                }
            }
        }

        return new SafePathValidationResult(true, SafePathDenialKind.None, normTarget, resolvedPath, null);
    }

    /// <summary>
    /// 从文件系统根向上检查至给定目录本身（用于 Inventory/Reconciliation），确保整个祖先链无任何符号链接/NTFS Junction。
    /// </summary>
    public static SafePathValidationResult ValidateAncestorChainIsRegularDirectory(
        string directoryPath,
        IFileSystemLinkProbe? probe = null)
    {
        probe ??= NativeFileSystemLinkProbe.Instance;

        var ancestors = new Stack<string>();
        for (string? dir = Path.GetFullPath(directoryPath); dir != null; dir = Path.GetDirectoryName(dir))
        {
            ancestors.Push(dir);
        }

        while (ancestors.TryPop(out var current))
        {
            var entry = probe.Inspect(current);
            if (!entry.IsAccessible || !entry.ExistsOnDisk || !entry.IsDirectory || entry.IsLink)
            {
                var kind = entry.IsLink ? SafePathDenialKind.LinkDenied
                    : (!entry.IsDirectory && entry.ExistsOnDisk ? SafePathDenialKind.NotDirectory : SafePathDenialKind.Inaccessible);
                return new SafePathValidationResult(false, kind, directoryPath, null,
                    $"不是可访问的真实目录，或属于符号链接或重分析点: {current}");
            }
        }

        return new SafePathValidationResult(true, SafePathDenialKind.None, Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)), null, null);
    }

    /// <summary>
    /// 判定单条目是否为不可信任的真实符号链接/Junction 或不可访问状态（放行 LinkTarget == null 的 CIFS 常规条目）。
    /// </summary>
    public static bool IsLinkOrInaccessible(string path, out bool isDirectory, IFileSystemLinkProbe? probe = null)
    {
        var result = (probe ?? NativeFileSystemLinkProbe.Instance).Inspect(path);
        isDirectory = result.IsDirectory;
        return !result.IsAccessible || result.IsLink;
    }

    public static bool IsWithin(string candidatePath, string rootPath)
    {
        if (!Path.IsPathFullyQualified(candidatePath) || !Path.IsPathFullyQualified(rootPath))
            return false;

        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var normCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));

        if (string.Equals(normCandidate, normRoot, PathComparison))
            return true;

        var relative = Path.GetRelativePath(normRoot, normCandidate);
        return !Path.IsPathRooted(relative)
               && relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}
