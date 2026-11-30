using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReferenceRAG.Infrastructure.Features.FileSystem;

namespace ReferenceRAG.Infrastructure.Features.Graph.Services;

public enum GraphDocumentProfile
{
    GeneralShort,
    StructuredTable,
    TechnicalMarkdown,
    NovelLongText,
    MegaCorpus
}

public enum GraphQuotaTier
{
    Auto,
    Compact,
    Standard,
    Deep
}

public sealed record GraphExtractionOptions(
    string? SourceKey = null,
    GraphQuotaTier Tier = GraphQuotaTier.Auto,
    bool EnableResidualRescan = false,
    IReadOnlyList<(string Name, string Type)>? SharedLexicon = null);

/// <summary>
/// 实体配额策略：按字数与档位自适应计算最大实体数与共现边上限，避免超长文档硬截断。
/// </summary>
public static class GraphQuotaPolicy
{
    public static GraphQuotaTier ParseTier(string? tier) => (tier ?? "auto").Trim().ToLowerInvariant() switch
    {
        "compact" or "small" => GraphQuotaTier.Compact,
        "standard" or "medium" => GraphQuotaTier.Standard,
        "deep" or "large" => GraphQuotaTier.Deep,
        _ => GraphQuotaTier.Auto
    };

    public static string ToKey(GraphQuotaTier tier) => tier switch
    {
        GraphQuotaTier.Compact => "compact",
        GraphQuotaTier.Standard => "standard",
        GraphQuotaTier.Deep => "deep",
        _ => "auto"
    };

    public static int ResolveMaxEntities(int textLength, GraphQuotaTier tier)
    {
        int autoQuota;
        if (textLength <= 160_000)
        {
            autoQuota = 80;
        }
        else
        {
            double linear = textLength / 2000.0;
            double sublinear = 80.0 + Math.Sqrt((textLength - 160_000) / 1000.0) * 22.0;
            autoQuota = (int)Math.Round(Math.Min(linear, sublinear));
        }

        return tier switch
        {
            GraphQuotaTier.Compact => Math.Clamp(autoQuota, 60, 300),
            GraphQuotaTier.Standard => Math.Clamp(autoQuota, 80, 800),
            GraphQuotaTier.Deep => Math.Clamp(Math.Max(autoQuota, (int)Math.Round(textLength / 1800.0)), 80, 2400),
            _ => Math.Clamp(autoQuota, 80, 2400)
        };
    }

    public static int ResolveMaxCooccurrences(int effectiveMaxEntities)
        => Math.Min(effectiveMaxEntities * 4, 6000);
}

/// <summary>
/// 轻量文档画像识别器（O(1) 扩展名 + 前 4KB 样本探测）。
/// </summary>
public static class GraphDocumentProfileDetector
{
    public static GraphDocumentProfile Detect(string? sourceKey, string content)
    {
        if (string.IsNullOrEmpty(content)) return GraphDocumentProfile.GeneralShort;

        string ext = string.IsNullOrWhiteSpace(sourceKey) ? string.Empty : Path.GetExtension(sourceKey).ToLowerInvariant();
        string fileName = string.IsNullOrWhiteSpace(sourceKey) ? string.Empty : Path.GetFileName(sourceKey);

        if (ext is ".csv" or ".tsv")
            return GraphDocumentProfile.StructuredTable;

        int sampleLen = Math.Min(4096, content.Length);
        string head = content.Substring(0, sampleLen);

        if (LooksLikeDelimitedTable(head))
            return GraphDocumentProfile.StructuredTable;

        if (content.Length > 2_500_000)
            return GraphDocumentProfile.MegaCorpus;

        bool isReadmeOrDoc = fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("AGENT", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("CHANGELOG", StringComparison.OrdinalIgnoreCase);

        if (isReadmeOrDoc || head.Contains("```", StringComparison.Ordinal) || head.Contains("[[", StringComparison.Ordinal))
        {
            if (content.Length <= 300_000)
                return GraphDocumentProfile.TechnicalMarkdown;
        }

        if (content.Length > 150_000)
        {
            var novelToc = new NovelChapterTocStrategy();
            int novelHits = 0;
            int lineStart = 0;
            int linesChecked = 0;
            while (lineStart < head.Length && linesChecked < 80)
            {
                int nl = head.IndexOf('\n', lineStart);
                int lineEnd = nl >= 0 ? nl : head.Length;
                string trimmed = head.Substring(lineStart, lineEnd - lineStart).Trim();
                if (trimmed.Length > 0 && novelToc.TryExtractHeading(trimmed, linesChecked + 1) != null)
                {
                    novelHits++;
                    if (novelHits >= 2) break;
                }
                linesChecked++;
                if (nl < 0) break;
                lineStart = nl + 1;
            }

            if (novelHits >= 2 || ext is ".txt" or ".epub" or ".docx")
                return GraphDocumentProfile.NovelLongText;
        }

        if (ext is ".md" or ".markdown" or ".mdown" or ".mkd")
            return GraphDocumentProfile.TechnicalMarkdown;

        return content.Length <= 300_000 ? GraphDocumentProfile.GeneralShort : GraphDocumentProfile.NovelLongText;
    }

    private static bool LooksLikeDelimitedTable(string head)
    {
        int lineStart = 0;
        int checkedLines = 0;
        int firstCommaCols = -1;
        int consistentCommaLines = 0;

        while (lineStart < head.Length && checkedLines < 15)
        {
            int nl = head.IndexOf('\n', lineStart);
            int lineEnd = nl >= 0 ? nl : head.Length;
            if (lineEnd > lineStart)
            {
                int commas = 0;
                for (int i = lineStart; i < lineEnd; i++)
                {
                    if (head[i] == ',') commas++;
                }
                if (commas >= 2)
                {
                    if (firstCommaCols < 0) firstCommaCols = commas;
                    if (commas == firstCommaCols) consistentCommaLines++;
                }
                checkedLines++;
            }
            if (nl < 0) break;
            lineStart = nl + 1;
        }

        return checkedLines >= 4 && firstCommaCols >= 2 && consistentCommaLines >= (int)(checkedLines * 0.75);
    }
}

/// <summary>
/// 结构化表格 (CSV/TSV) 专用轻量图谱抽取策略：
/// 跳过中文 HMM 分词与伪段落共现，仅提取表头与高频枚举维度值（耗时 &lt; 5ms）。
/// </summary>
public sealed class TabularEntityStrategy : IGraphEntityExtractionStrategy
{
    public string StrategyName => "tabular-schema-ner";

    public (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2)
    {
        var res = ExtractWithOptions(text, new GraphExtractionOptions(), minFrequency);
        return (res.Entities, res.Cooccurrences);
    }

    public EntityExtractionOutput ExtractWithOptions(
        string text,
        GraphExtractionOptions options,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Empty();

        char sep = text.AsSpan(0, Math.Min(1024, text.Length)).Contains('\t') ? '\t' : ',';
        var counts = new Dictionary<string, (string Type, int Freq)>(StringComparer.Ordinal);
        int lineStart = 0;
        int row = 0;

        while (lineStart < text.Length && row < 5000)
        {
            int nl = text.IndexOf('\n', lineStart);
            int lineEnd = nl >= 0 ? nl : text.Length;
            string line = text.Substring(lineStart, lineEnd - lineStart).Trim();
            if (line.Length > 0)
            {
                var cols = line.Split(sep);
                for (int c = 0; c < cols.Length && c < 24; c++)
                {
                    string val = cols[c].Trim().Trim('"', '\'');
                    if (val.Length < 2 || val.Length > 28) continue;
                    if (double.TryParse(val, out _)) continue;

                    if (row == 0)
                    {
                        counts[val] = ("term", 10);
                    }
                    else if (counts.TryGetValue(val, out var existing))
                    {
                        counts[val] = (existing.Type, existing.Freq + 1);
                    }
                    else
                    {
                        counts[val] = ("term", 1);
                    }
                }
                row++;
            }
            if (nl < 0) break;
            lineStart = nl + 1;
        }

        int cap = Math.Min(120, GraphQuotaPolicy.ResolveMaxEntities(text.Length, options.Tier));
        var entities = counts
            .Where(kv => kv.Value.Freq >= Math.Max(2, minFrequency))
            .OrderByDescending(kv => kv.Value.Freq)
            .Take(cap)
            .Select(kv => new EntityNerExtractor.ExtractedEntity(kv.Key, kv.Value.Type, kv.Value.Freq))
            .ToList();

        return new EntityExtractionOutput(
            entities,
            Array.Empty<EntityNerExtractor.EntityCooccurrence>(),
            new Dictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>>());
    }

    private static EntityExtractionOutput Empty() => new(
        Array.Empty<EntityNerExtractor.ExtractedEntity>(),
        Array.Empty<EntityNerExtractor.EntityCooccurrence>(),
        new Dictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>>());
}

/// <summary>
/// 纯结构与双链策略（跳过 NER）：仅保留文档、章节树、[[wikilink]] 与 #tag。
/// </summary>
public sealed class StructureOnlyEntityStrategy : IGraphEntityExtractionStrategy
{
    public string StrategyName => "structure-only";

    public (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2)
        => (Array.Empty<EntityNerExtractor.ExtractedEntity>(), Array.Empty<EntityNerExtractor.EntityCooccurrence>());
}
