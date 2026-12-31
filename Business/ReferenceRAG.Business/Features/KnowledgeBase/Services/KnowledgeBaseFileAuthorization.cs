using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.Security;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Infrastructure.Features.FileSystem;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

/// <summary>Maps trusted source grants to individual files owned by enabled local connectors.</summary>
internal sealed class KnowledgeBaseFileAuthorization
{
    private readonly ConfigManager _configManager;
    private readonly HashSet<string> _allowedSources;
    private readonly Dictionary<string, ConnectorDefinition> _connectors;

    public KnowledgeBaseFileAuthorization(ConfigManager configManager, IEnumerable<string> allowedSources,
        IEnumerable<ConnectorDefinition> connectors)
    {
        _configManager = configManager;
        _allowedSources = allowedSources.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _connectors = connectors.Where(c => c.Enabled).ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    public bool Allows(string connectorId, string sourceKey, string? locator)
    {
        if (!_connectors.TryGetValue(connectorId, out var connector) || string.IsNullOrWhiteSpace(sourceKey) || string.IsNullOrWhiteSpace(locator)) return false;
        try
        {
            var target = Path.GetFullPath(connector.TargetPath);
            string path;
            if (connector.Kind.Equals("singlefile", StringComparison.OrdinalIgnoreCase) ||
                connector.Kind.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(Path.GetFileName(target), sourceKey, comparison)) return false;
                path = target;
            }
            else if (connector.Kind.Equals("folder", StringComparison.OrdinalIgnoreCase) ||
                     connector.Kind.Equals("localfolder", StringComparison.OrdinalIgnoreCase))
            {
                if (Path.IsPathRooted(sourceKey)) return false;
                path = Path.GetFullPath(Path.Combine(target, sourceKey));
                var relative = Path.GetRelativePath(target, path);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return false;
            }
            else return false;

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(path, Path.GetFullPath(locator), pathComparison)) return false;

            // Most-specific configured root wins, including disabled and ungranted nested sources.
            var source = FindLexicalSource(path, _configManager.Load().Sources);
            return source != null && source.Enabled && _allowedSources.Contains(source.Name) &&
                File.Exists(path) && IsLexicalFileAllowed(path, source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static SourceFolder? FindLexicalSource(string path, IEnumerable<SourceFolder> sources)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return sources.Where(source =>
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Path));
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return path.Equals(root, comparison) || path.StartsWith(prefix, comparison);
        }).OrderByDescending(source => Path.GetFullPath(source.Path).Length).FirstOrDefault();
    }

    internal static bool IsLexicalFileAllowed(string path, SourceFolder source)
    {
        if (!IsLexicalPathAllowed(path, source)) return false;
        var check = SafePathGuard.ValidatePathWithinRoot(
            source.Path,
            path,
            SymlinkGuardMode.RejectAnyLink,
            null,
            allowMissingLeafOrSegments: false);
        return check.IsAllowed;
    }

    internal static bool IsLexicalPathAllowed(string path, SourceFolder source)
    {
        var root = Path.GetFullPath(source.Path);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length == 0 || parts.Take(parts.Length - 1).Any(p => source.ExcludeDirs?.Contains(p, StringComparer.OrdinalIgnoreCase) == true)) return false;
        var fileName = parts[^1];
        var patterns = source.FilePatterns is { Count: > 0 } ? source.FilePatterns : new List<string> { "*.md", "*.txt" };
        if (!patterns.Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, fileName, ignoreCase: true))) return false;
        if (source.ExcludeFiles?.Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, fileName, ignoreCase: true)) == true) return false;
        return true;
    }
}
