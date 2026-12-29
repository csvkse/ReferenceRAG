using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReferenceRAG.Core.Features.Feedback;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.Rules;

namespace ReferenceRAG.Core.Features.KnowledgeBase.Metadata;

public sealed record FlatDocMeta(
    string KnowledgeBaseId,
    string? ConnectorId,
    string DocumentId,
    string SourceKey,
    int ChunkCount,
    long FileSizeBytes);

public sealed class FeedbackBadgeDto
{
    public double AverageRating { get; init; }
    public int Count { get; init; }
    public string Label { get; init; } = "neutral";
    public bool HasAnomaly { get; init; }
    public string? Note { get; init; }
}

public sealed class EffectiveFeedbackDto
{
    public double Multiplier { get; init; } = 1.0;
    public string? InheritedFrom { get; init; }
    public string? Label { get; init; }
    public bool IsAnomaly { get; init; }
}

public sealed class SubtreeFeedbackDto
{
    public int ExcellentCount { get; set; }
    public int AnomalyCount { get; set; }
    public int AnnotatedCount { get; set; }
}

public sealed class MetadataTreeNode
{
    public string NodeType { get; init; } = "directory"; // kb | directory | file
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string KnowledgeBaseId { get; init; } = string.Empty;
    public string? DocumentId { get; set; }
    public string? ContentProfile { get; set; }
    public int DocCount { get; set; }
    public int ChunkCount { get; set; }
    public long EstimatedBytes { get; set; }
    public Dictionary<string, int> Profiles { get; } = new(StringComparer.Ordinal);
    public FeedbackBadgeDto? OwnFeedback { get; set; }
    public EffectiveFeedbackDto EffectiveFeedback { get; set; } = new();
    public SubtreeFeedbackDto SubtreeFeedback { get; } = new();
    public int TotalChildren { get; set; }
    public bool HasMoreChildren { get; set; }
    public bool IsProjectRoot { get; set; }
    public string? ProjectStack { get; set; }
    public string? MarkerFile { get; set; }
    public int NestedProjectCount { get; set; }
    public List<MetadataTreeNode> Children { get; } = new();
}

public sealed class MetadataTreeResponse
{
    public string State { get; init; } = "Completed";
    public int MaxDepth { get; init; }
    public int MaxNodes { get; init; }
    public int ReturnedNodes { get; init; }
    public bool Truncated { get; init; }
    public List<MetadataTreeNode> Roots { get; init; } = new();
}

/// <summary>
/// Single-pass in-memory directory Trie aggregator with strict depth/node budget guard
/// and 5-tier hierarchical feedback inheritance + subtree anomaly/excellent bubbling.
/// </summary>
public static class MetadataTreeBuilder
{
    private sealed class TrieNode
    {
        public string Name = string.Empty;
        public string Path = string.Empty;
        public bool IsFile;
        public string? DocumentId;
        public string? Profile;
        public int DocCount;
        public int ChunkCount;
        public long Bytes;
        public bool IsProjectRoot;
        public string? ProjectStack;
        public string? MarkerFile;
        public int MarkerPriority = int.MaxValue;
        public int NestedProjectCount;
        public readonly Dictionary<string, int> Profiles = new(StringComparer.Ordinal);
        public readonly Dictionary<string, TrieNode> Children = new(StringComparer.OrdinalIgnoreCase);
    }

    public static MetadataTreeNode BuildKbTree(
        string kbId,
        string kbName,
        IReadOnlyList<FlatDocMeta> docs,
        IFeedbackCacheAdapter? feedbackCache,
        string? pathPrefix,
        string? filePath,
        string? contentProfileFilter,
        int maxDepth,
        int maxNodes,
        out int nodeCount,
        out bool truncated,
        IReadOnlyList<DynamicRuleRecord>? projectMarkerRules = null)
    {
        var normPrefix = NormalizePath(pathPrefix);
        var normFile = NormalizePath(filePath);

        var rootTrie = new TrieNode { Name = kbName, Path = normPrefix };

        foreach (var d in docs)
        {
            var normKey = NormalizePath(d.SourceKey);
            if (!string.IsNullOrEmpty(normFile))
            {
                if (!string.Equals(normKey, normFile, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            else if (!string.IsNullOrEmpty(normPrefix))
            {
                if (!normKey.Equals(normPrefix, StringComparison.OrdinalIgnoreCase)
                    && !normKey.StartsWith(normPrefix + "/", StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            var profile = DefaultDocumentProfileClassifier.Default.Classify(normKey, d.FileSizeBytes).ToString();
            if (!string.IsNullOrWhiteSpace(contentProfileFilter)
                && !string.Equals(profile, contentProfileFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            var rel = string.IsNullOrEmpty(normPrefix)
                ? normKey
                : (normKey.Length > normPrefix.Length ? normKey[(normPrefix.Length + 1)..] : Path.GetFileName(normKey));

            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var cur = rootTrie;
            Accumulate(cur, d.ChunkCount, d.FileSizeBytes, profile);

            var accPath = normPrefix;
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                accPath = string.IsNullOrEmpty(accPath) ? part : $"{accPath}/{part}";
                if (!cur.Children.TryGetValue(part, out var next))
                {
                    next = new TrieNode
                    {
                        Name = part,
                        Path = accPath,
                        IsFile = i == parts.Length - 1
                    };
                    cur.Children[part] = next;
                }
                Accumulate(next, d.ChunkCount, d.FileSizeBytes, profile);
                if (i == parts.Length - 1)
                {
                    next.IsFile = true;
                    next.DocumentId = d.DocumentId;
                    next.Profile = profile;
                    var marker = TryDetectProjectMarker(part, projectMarkerRules);
                    if (marker.HasValue && marker.Value.Priority < cur.MarkerPriority)
                    {
                        cur.IsProjectRoot = true;
                        cur.ProjectStack = marker.Value.Stack;
                        cur.MarkerFile = part;
                        cur.MarkerPriority = marker.Value.Priority;
                    }
                }
                cur = next;
            }
        }

        ComputeNestedProjectCounts(rootTrie);

        int emitted = 0;
        bool wasTruncated = false;

        FeedbackAggregate? kbFb = null;
        feedbackCache?.TryGetKbFeedback(kbId, out kbFb);

        MetadataTreeNode Project(TrieNode node, int depth, FeedbackAggregate? inheritedPathFb, string? inheritedFrom)
        {
            emitted++;
            var nodeType = depth == 0 ? "kb" : (node.IsFile ? "file" : "directory");
            var dto = new MetadataTreeNode
            {
                NodeType = nodeType,
                Id = depth == 0 ? kbId : node.Path,
                Name = node.Name,
                KnowledgeBaseId = kbId,
                DocumentId = node.DocumentId,
                ContentProfile = node.Profile,
                DocCount = node.DocCount,
                ChunkCount = node.ChunkCount,
                EstimatedBytes = node.Bytes,
                TotalChildren = node.Children.Count,
                IsProjectRoot = node.IsProjectRoot,
                ProjectStack = node.ProjectStack,
                MarkerFile = node.MarkerFile,
                NestedProjectCount = node.NestedProjectCount
            };
            foreach (var kv in node.Profiles) dto.Profiles[kv.Key] = kv.Value;

            // Resolve own & effective feedback
            FeedbackAggregate? own = null;
            FeedbackAggregate? currentPathFb = inheritedPathFb;
            string? currentFrom = inheritedFrom;

            if (depth == 0)
            {
                own = kbFb;
                if (kbFb != null) currentFrom = "kb";
            }
            else if (node.IsFile && !string.IsNullOrEmpty(node.DocumentId))
            {
                feedbackCache?.TryGetDocumentFeedback(kbId, node.DocumentId, out own);
            }
            else
            {
                feedbackCache?.TryGetPathPrefixFeedback(kbId, node.Path, out own);
                if (own != null)
                {
                    currentPathFb = own;
                    currentFrom = "path_prefix";
                }
            }

            if (own != null)
            {
                dto.OwnFeedback = new FeedbackBadgeDto
                {
                    AverageRating = Math.Round(own.AverageRating, 2),
                    Count = own.Count,
                    Label = own.DominantLabel,
                    HasAnomaly = own.HasAnomaly,
                    Note = own.LatestNote
                };
                dto.SubtreeFeedback.AnnotatedCount++;
                if (string.Equals(own.DominantLabel, "excellent", StringComparison.OrdinalIgnoreCase))
                    dto.SubtreeFeedback.ExcellentCount++;
                if (own.HasAnomaly)
                    dto.SubtreeFeedback.AnomalyCount++;
            }

            var eval = BoundedTanhBoostStrategy.Default.EvaluateHierarchical(
                1.0, kbFb, null, currentPathFb, node.IsFile ? own : null, null);
            dto.EffectiveFeedback = new EffectiveFeedbackDto
            {
                Multiplier = eval.Multiplier,
                InheritedFrom = own != null ? nodeType : currentFrom,
                Label = eval.Label,
                IsAnomaly = eval.IsAnomaly
            };

            if (depth >= maxDepth)
            {
                if (node.Children.Count > 0) dto.HasMoreChildren = true;
                return dto;
            }

            var orderedChildren = node.Children.Values
                .OrderByDescending(c => !c.IsFile)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var child in orderedChildren)
            {
                if (emitted >= maxNodes)
                {
                    dto.HasMoreChildren = true;
                    wasTruncated = true;
                    break;
                }
                var childDto = Project(child, depth + 1, currentPathFb, currentFrom);
                dto.Children.Add(childDto);
                dto.SubtreeFeedback.AnnotatedCount += childDto.SubtreeFeedback.AnnotatedCount;
                dto.SubtreeFeedback.ExcellentCount += childDto.SubtreeFeedback.ExcellentCount;
                dto.SubtreeFeedback.AnomalyCount += childDto.SubtreeFeedback.AnomalyCount;
            }

            return dto;
        }

        var rootDto = Project(rootTrie, 0, null, null);
        nodeCount = emitted;
        truncated = wasTruncated;
        return rootDto;
    }

    private static (string Stack, string Marker, int Priority)? TryDetectProjectMarker(
        string fileName,
        IReadOnlyList<DynamicRuleRecord>? dynamicRules)
    {
        var lower = fileName.ToLowerInvariant();
        if (dynamicRules != null && dynamicRules.Count > 0)
        {
            foreach (var r in dynamicRules)
            {
                if (!r.Enabled || string.IsNullOrWhiteSpace(r.Payload)) continue;
                foreach (var pat in r.Payload.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var p = pat.ToLowerInvariant();
                    bool match = p.StartsWith('*') ? lower.EndsWith(p[1..], StringComparison.Ordinal)
                               : p.EndsWith('*') ? lower.StartsWith(p[..^1], StringComparison.Ordinal)
                               : string.Equals(lower, p, StringComparison.Ordinal);
                    if (match) return (r.DisplayName, fileName, r.Priority);
                }
            }
            return null;
        }

        // Built-in fallback when registry is not provided
        if (lower.EndsWith(".sln") || lower.EndsWith(".slnx") || lower.EndsWith(".csproj")) return ("C#/.NET", fileName, 10);
        if (lower == "package.json") return ("Node/JS/TS", fileName, 15);
        if (lower == "go.mod") return ("Go", fileName, 15);
        if (lower == "pyproject.toml" || lower == "requirements.txt") return ("Python", fileName, 15);
        if (lower == "pom.xml" || lower == "build.gradle") return ("Java", fileName, 15);
        if (lower == "cargo.toml") return ("Rust", fileName, 15);
        if (lower == "cmakelists.txt") return ("C/C++", fileName, 15);
        if (lower == "program.cs" || lower == "startup.cs") return ("C#/.NET", fileName, 60);
        if (lower.StartsWith("vite.config.") || lower.StartsWith("vue.config.") || lower.StartsWith("nuxt.config.") || lower.StartsWith("next.config.") || lower == "app.vue") return ("Vue/Web", fileName, 60);
        if (lower == "main.go") return ("Go", fileName, 60);
        if (lower == "main.py" || lower == "manage.py" || lower == "app.py") return ("Python", fileName, 60);
        return null;
    }

    private static int ComputeNestedProjectCounts(TrieNode node)
    {
        int nested = 0;
        foreach (var child in node.Children.Values)
        {
            if (child.IsFile) continue;
            nested += ComputeNestedProjectCounts(child);
            if (child.IsProjectRoot) nested++;
        }
        node.NestedProjectCount = nested;
        return nested;
    }

    private static void Accumulate(TrieNode node, int chunks, long bytes, string profile)
    {
        node.DocCount++;
        node.ChunkCount += chunks;
        node.Bytes += bytes;
        node.Profiles[profile] = node.Profiles.TryGetValue(profile, out var c) ? c + 1 : 1;
    }

    private static string NormalizePath(string? p)
        => string.IsNullOrWhiteSpace(p) ? string.Empty : p.Replace('\\', '/').Trim('/');
}
