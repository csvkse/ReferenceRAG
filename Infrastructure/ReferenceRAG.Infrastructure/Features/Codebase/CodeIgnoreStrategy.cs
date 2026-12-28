using System;
using System.Collections.Generic;
using System.IO;

namespace ReferenceRAG.Core.Features.Codebase;

public readonly record struct IgnoreDecision(bool ShouldIgnore, string? Reason = null);

public interface ICodeIgnoreStrategy
{
    bool ShouldIgnoreDirectory(string relativePath);
    IgnoreDecision ShouldIgnoreFile(string relativePath, long sizeBytes, ReadOnlySpan<byte> headBytes);
}

public sealed class BuiltinArtifactBlacklistStrategy : ICodeIgnoreStrategy
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".vs", ".vscode", ".idea",
        "node_modules", "bin", "obj", "dist", "build", "out", "target",
        "__pycache__", ".pytest_cache", ".mypy_cache", ".venv", "venv",
        "coverage", ".next", ".nuxt", ".turbo", "packages", "TestResults", "_gsdata_"
    };

    private static readonly HashSet<string> IgnoredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb",
        "composer.lock", "Cargo.lock", "poetry.lock", "Pipfile.lock"
    };

    public bool ShouldIgnoreDirectory(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (IgnoredDirs.Contains(part)) return true;
        }
        return false;
    }

    public IgnoreDecision ShouldIgnoreFile(string relativePath, long sizeBytes, ReadOnlySpan<byte> headBytes)
    {
        if (ShouldIgnoreDirectory(Path.GetDirectoryName(relativePath) ?? string.Empty))
            return new IgnoreDecision(true, "ignored_artifact_directory");

        var fileName = Path.GetFileName(relativePath);
        if (IgnoredFiles.Contains(fileName))
            return new IgnoreDecision(true, "ignored_lock_file");

        if (fileName.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".map", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase))
        {
            return new IgnoreDecision(true, "ignored_generated_or_minified");
        }

        return new IgnoreDecision(false);
    }
}

public sealed class MinifiedAndBinaryGuardStrategy : ICodeIgnoreStrategy
{
    private readonly long _maxSourceBytes;
    private readonly int _maxAvgLineLength;

    public MinifiedAndBinaryGuardStrategy(long maxSourceBytes = 2L * 1024 * 1024, int maxAvgLineLength = 500)
    {
        _maxSourceBytes = Math.Max(64 * 1024, maxSourceBytes);
        _maxAvgLineLength = Math.Max(120, maxAvgLineLength);
    }

    public bool ShouldIgnoreDirectory(string relativePath) => false;

    public IgnoreDecision ShouldIgnoreFile(string relativePath, long sizeBytes, ReadOnlySpan<byte> headBytes)
    {
        if (sizeBytes > _maxSourceBytes)
            return new IgnoreDecision(true, $"source_file_too_large:{sizeBytes}>{_maxSourceBytes}");

        if (headBytes.Length >= 512)
        {
            var sampleLen = Math.Min(headBytes.Length, 4096);
            var sample = headBytes.Slice(0, sampleLen);
            int newlines = 0;
            for (int i = 0; i < sample.Length; i++)
            {
                if (sample[i] == (byte)'\n') newlines++;
            }

            double avgLineLen = (double)sampleLen / Math.Max(1, newlines);
            if (avgLineLen > _maxAvgLineLength)
                return new IgnoreDecision(true, $"minified_single_line_detected:avg={Math.Round(avgLineLen)}");
        }

        return new IgnoreDecision(false);
    }
}

/// <summary>
/// Pure-managed .gitignore rule matcher supporting comments, directory-only rules (foo/),
/// rooted paths (/dist), globs (*.log, **/*.min.js), and negation (!keep.md).
/// </summary>
public sealed class GitIgnoreRuleStrategy : ICodeIgnoreStrategy
{
    private readonly record struct Rule(bool Negated, bool DirectoryOnly, bool Rooted, System.Text.RegularExpressions.Regex Regex);
    private readonly List<Rule> _rules = new();

    public static GitIgnoreRuleStrategy LoadFromDirectory(string rootDir)
    {
        var strategy = new GitIgnoreRuleStrategy();
        var gitignorePath = Path.Combine(rootDir, ".gitignore");
        if (File.Exists(gitignorePath))
        {
            try
            {
                strategy.AddLines(File.ReadAllLines(gitignorePath));
            }
            catch
            {
                // Non-fatal: unreadable .gitignore falls back to builtin blacklist
            }
        }
        return strategy;
    }

    public void AddLines(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            bool negated = false;
            if (line.StartsWith('!'))
            {
                negated = true;
                line = line[1..].Trim();
                if (line.Length == 0) continue;
            }

            bool dirOnly = line.EndsWith('/');
            if (dirOnly) line = line.TrimEnd('/');

            bool rooted = line.StartsWith('/');
            if (rooted) line = line.TrimStart('/');
            if (line.Length == 0) continue;

            var regex = CompileGlob(line, rooted);
            _rules.Add(new Rule(negated, dirOnly, rooted, regex));
        }
    }

    public bool ShouldIgnoreDirectory(string relativePath) => Evaluate(relativePath, isDirectory: true);

    public IgnoreDecision ShouldIgnoreFile(string relativePath, long sizeBytes, ReadOnlySpan<byte> headBytes)
        => Evaluate(relativePath, isDirectory: false)
            ? new IgnoreDecision(true, "ignored_by_gitignore")
            : new IgnoreDecision(false);

    private bool Evaluate(string relativePath, bool isDirectory)
    {
        if (_rules.Count == 0 || string.IsNullOrWhiteSpace(relativePath)) return false;
        var norm = relativePath.Replace('\\', '/').Trim('/');
        bool ignored = false;
        foreach (var r in _rules)
        {
            if (r.DirectoryOnly && !isDirectory) continue;
            if (r.Regex.IsMatch(norm))
                ignored = !r.Negated;
        }
        return ignored;
    }

    private static System.Text.RegularExpressions.Regex CompileGlob(string pattern, bool rooted)
    {
        var sb = new System.Text.StringBuilder(pattern.Length * 2 + 16);
        sb.Append(rooted || pattern.Contains('/') ? "^" : "(^|/)");
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                sb.Append(".*");
                i++;
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
        }
        sb.Append("($|/)");
        return new System.Text.RegularExpressions.Regex(
            sb.ToString(),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    }
}

public sealed class CompositeCodeIgnoreStrategy : ICodeIgnoreStrategy
{
    private readonly IReadOnlyList<ICodeIgnoreStrategy> _strategies;

    public CompositeCodeIgnoreStrategy(params ICodeIgnoreStrategy[] strategies)
    {
        _strategies = strategies;
    }

    public static CompositeCodeIgnoreStrategy CreateDefault() => new(
        new BuiltinArtifactBlacklistStrategy(),
        new MinifiedAndBinaryGuardStrategy());

    public bool ShouldIgnoreDirectory(string relativePath)
    {
        foreach (var s in _strategies)
            if (s.ShouldIgnoreDirectory(relativePath)) return true;
        return false;
    }

    public IgnoreDecision ShouldIgnoreFile(string relativePath, long sizeBytes, ReadOnlySpan<byte> headBytes)
    {
        foreach (var s in _strategies)
        {
            var d = s.ShouldIgnoreFile(relativePath, sizeBytes, headBytes);
            if (d.ShouldIgnore) return d;
        }
        return new IgnoreDecision(false);
    }
}
