using System.IO.Enumeration;
using System.Security;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Connectors;

public sealed record FolderFileEntry(
    string SourceKey,
    string Locator,
    string SourceRevision,
    long Length,
    DateTime LastWriteTimeUtc);

public sealed record FolderFileSnapshot(
    string RootPath,
    IReadOnlyList<FolderFileEntry> Files,
    IReadOnlyList<FolderFileEntry> AllFiles,
    IReadOnlyList<string> Errors)
{
    public bool IsComplete => Errors.Count == 0;
}

public static class FolderFileInventory
{
    private static readonly ReferenceRAG.Core.Features.Codebase.BuiltinArtifactBlacklistStrategy ArtifactBlacklist = new();

    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = false,
        AttributesToSkip = 0
    };

    private static readonly bool IgnoreCase = OperatingSystem.IsWindows();
    private static readonly StringComparison PathComparison = IgnoreCase
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public static StringComparer SourceKeyComparer { get; } = IgnoreCase
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static IReadOnlyList<string> SplitPatterns(string? filePattern)
    {
        var patterns = filePattern?.Split([';', '|', ','],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return patterns is { Length: > 0 } ? patterns : ["*.*"];
    }

    public static FolderFileSnapshot Capture(string rootPath, string? filePattern, CancellationToken ct = default)
        => Capture(rootPath, filePattern, directory => Directory.EnumerateFileSystemEntries(directory, "*", Options), ct);

    internal static string NormalizeRoot(string rootPath)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(PathUtility.NormalizePath(rootPath)));

    internal static FolderFileSnapshot Capture(
        string rootPath,
        string? filePattern,
        Func<string, IEnumerable<string>> enumerateEntries,
        CancellationToken ct = default)
        => Capture(rootPath, filePattern, enumerateEntries, linkProbe: null, ct);

    internal static FolderFileSnapshot Capture(
        string rootPath,
        string? filePattern,
        Func<string, IEnumerable<string>> enumerateEntries,
        IFileSystemLinkProbe? linkProbe,
        CancellationToken ct = default)
    {
        var probe = linkProbe ?? NativeFileSystemLinkProbe.Instance;
        ct.ThrowIfCancellationRequested();
        var fullRoot = rootPath;
        FilePattern[] patterns;
        try
        {
            fullRoot = NormalizeRoot(rootPath);
            patterns = SplitPatterns(filePattern).Select(pattern => ParsePattern(fullRoot, pattern)).ToArray();
            EnsureRootIsRegular(fullRoot, probe);
        }
        catch (Exception ex) when (IsFilesystemError(ex))
        {
            return new(fullRoot, [], [], [$"{fullRoot}: {ex.Message}"]);
        }

        var errors = new List<string>();
        var files = new List<FolderFileEntry>();
        var allFiles = new List<FolderFileEntry>();
        var seenKeys = new HashSet<string>(SourceKeyComparer);
        var pending = new Stack<string>();
        var gitIgnore = ReferenceRAG.Core.Features.Codebase.GitIgnoreRuleStrategy.LoadFromDirectory(fullRoot);
        pending.Push(fullRoot);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                EnsureRegularDirectory(directory, probe);
                // The enumerator can fail on MoveNext after it has already returned entries.
                foreach (var path in enumerateEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!string.Equals(Path.GetDirectoryName(path), directory, PathComparison))
                            throw new IOException("枚举项不在当前目录内。");

                        var entry = probe.Inspect(path);
                        if (!entry.IsAccessible)
                            throw new IOException(entry.DenialReason ?? $"文件系统条目不可访问: {path}");
                        if (!entry.ExistsOnDisk || entry.IsLink)
                            continue;
                        if (entry.IsDirectory)
                        {
                            var relDir = Path.GetRelativePath(fullRoot, path);
                            if (!ArtifactBlacklist.ShouldIgnoreDirectory(relDir) && !gitIgnore.ShouldIgnoreDirectory(relDir))
                                pending.Push(path);
                            continue;
                        }

                        var relativePath = Path.GetRelativePath(fullRoot, path);
                        var sourceKey = relativePath.Replace(Path.DirectorySeparatorChar, '/');
                        if (gitIgnore.ShouldIgnoreFile(sourceKey, 0, ReadOnlySpan<byte>.Empty).ShouldIgnore)
                            continue;
                        if (!seenKeys.Add(sourceKey))
                            throw new IOException($"相对路径键重复: {sourceKey}");

                        var info = new FileInfo(path);
                        var length = info.Length;
                        var lastWriteTime = info.LastWriteTimeUtc;
                        var file = new FolderFileEntry(sourceKey, path, $"{lastWriteTime.Ticks}_{length}", length, lastWriteTime);
                        allFiles.Add(file);
                        if (patterns.Any(pattern => pattern.Matches(path)))
                            files.Add(file);
                    }
                    catch (Exception ex) when (IsFilesystemError(ex))
                    {
                        errors.Add($"{path}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (IsFilesystemError(ex))
            {
                errors.Add($"{directory}: {ex.Message}");
            }
        }
        ct.ThrowIfCancellationRequested();

        return new(fullRoot, files, allFiles, errors);
    }

    internal static void EnsureRootIsRegular(string fullRoot, IFileSystemLinkProbe? linkProbe = null)
    {
        // Check from the filesystem root down so we never inspect a descendant through an alias.
        var check = SafePathGuard.ValidateAncestorChainIsRegularDirectory(fullRoot, linkProbe);
        if (!check.IsAllowed)
            throw new IOException(check.DiagnosticReason ?? $"不是可访问的真实目录，或属于符号链接或重分析点: {fullRoot}");
    }

    private static void EnsureRegularDirectory(string directory, IFileSystemLinkProbe probe)
    {
        var entry = probe.Inspect(directory);
        if (!entry.IsAccessible || !entry.ExistsOnDisk || !entry.IsDirectory || entry.IsLink)
            throw new IOException($"不是可访问的真实目录，或属于符号链接或重分析点: {directory}");
    }

    private static FilePattern ParsePattern(string fullRoot, string pattern)
    {
        if (Path.IsPathRooted(pattern) || pattern.Contains('\0'))
            throw new ArgumentException($"模式必须为文件名或根目录内的相对路径: {pattern}");

        var directory = Path.GetDirectoryName(pattern);
        var expression = FileSystemName.TranslateWin32Expression(Path.GetFileName(pattern));
        if (string.IsNullOrEmpty(directory))
            return new(null, expression);

        var prefix = WithDirectorySeparator(Path.GetFullPath(directory, fullRoot));
        if (!prefix.StartsWith(WithDirectorySeparator(fullRoot), PathComparison))
            throw new ArgumentException($"模式限定的目录超出了根目录: {pattern}");

        return new(prefix, expression);
    }

    private static string WithDirectorySeparator(string path) =>
        Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

    private static bool IsFilesystemError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    private sealed record FilePattern(string? DirectoryPrefix, string Expression)
    {
        public bool Matches(string path) =>
            (DirectoryPrefix == null || path.StartsWith(DirectoryPrefix, PathComparison))
            && FileSystemName.MatchesWin32Expression(Expression, Path.GetFileName(path), IgnoreCase);
    }
}
