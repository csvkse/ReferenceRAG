using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using JiebaNet.Segmenter.PosSeg;

namespace ReferenceRAG.Infrastructure.Features.Graph.Services;

public sealed record EntityExtractionOutput(
    IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities,
    IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences,
    IReadOnlyDictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>> ChapterEntities);

/// <summary>
/// 命名实体抽取策略接口（Strategy Pattern）：
/// 支持标准 JiebaEntityExtractionStrategy 与超长文档两阶段极速 TwoPhaseFastEntityStrategy。
/// </summary>
public interface IGraphEntityExtractionStrategy
{
    string StrategyName { get; }
    (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2);

    EntityExtractionOutput ExtractDetailed(
        string text,
        int maxEntities = 0,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
    {
        var (entities, cooccurrences) = Extract(text, maxEntities, minFrequency);
        return new EntityExtractionOutput(
            entities,
            cooccurrences,
            new Dictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>>());
    }

    EntityExtractionOutput ExtractWithOptions(
        string text,
        GraphExtractionOptions options,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
    {
        int maxEntities = GraphQuotaPolicy.ResolveMaxEntities(text.Length, options.Tier);
        return ExtractDetailed(text, maxEntities, minFrequency, maxInnerWorkers, chapterStarts);
    }
}

public sealed class JiebaEntityExtractionStrategy : IGraphEntityExtractionStrategy
{
    private readonly EntityNerExtractor _extractor;
    public string StrategyName => "jieba-pos-ner";

    public JiebaEntityExtractionStrategy(EntityNerExtractor? extractor = null)
    {
        _extractor = extractor ?? new EntityNerExtractor();
    }

    public (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2)
        => _extractor.Extract(text, maxEntities, minFrequency);

    public EntityExtractionOutput ExtractDetailed(
        string text,
        int maxEntities = 0,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
        => _extractor.ExtractDetailed(text, maxEntities, minFrequency, maxInnerWorkers, chapterStarts);
}

/// <summary>
/// 均衡混合实体抽取策略（推荐默认）：
/// - <= 300KB 文档：全量 PosSegmenter 零丢失精抽；
/// - > 300KB 长文档：按章节分层抽样发现实体 + Aho-Corasick 最长非重叠匹配单遍统计，消除章节盲区与短词重复计数。
/// </summary>
/// <summary>
/// 文本采样策略接口（Strategy Pattern）：从长文本段落中筛选用于阶段 A 实体发现的代表性段落。
/// </summary>
public interface ITextSamplingStrategy
{
    string Name { get; }
    List<(string Slice, int StartOffset)> Sample(
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int[]? chapterStarts);
}

/// <summary>
/// 极速均匀稀疏采样策略（用于 fast 档）：全篇每 11 段取 1 段（约 9%），极限压缩分词耗时。
/// </summary>
public sealed class UniformSparseSamplingStrategy : ITextSamplingStrategy
{
    private readonly int _stride;
    public string Name => "uniform-sparse";

    public UniformSparseSamplingStrategy(int stride = 11)
    {
        _stride = Math.Max(2, stride);
    }

    public List<(string Slice, int StartOffset)> Sample(
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int[]? chapterStarts)
    {
        if (slices.Count <= 90) return slices as List<(string Slice, int StartOffset)> ?? slices.ToList();
        var selected = new List<(string Slice, int StartOffset)>(slices.Count / _stride + 4);
        for (int i = 0; i < slices.Count; i += _stride)
        {
            selected.Add(slices[i]);
        }
        return selected;
    }
}

/// <summary>
/// 实体线索密度 + 章节分层采样策略（用于 balanced 档）：
/// 使用 .NET SearchValues SIMD 快速评估每段实体线索密度，每章保底前 2 段并优先抽取高密度段落（共约 20%）。
/// </summary>
public sealed class DensityStratifiedSamplingStrategy : ITextSamplingStrategy
{
    private static readonly SearchValues<char> ClueChars =
        SearchValues.Create("山谷派教寺宫帮门堂楼阁府院庄城省市县区村镇国司社局部师长老主");

    public string Name => "density-stratified";

    public List<(string Slice, int StartOffset)> Sample(
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int[]? chapterStarts)
    {
        if (slices.Count <= 120) return slices as List<(string Slice, int StartOffset)> ?? slices.ToList();

        var scored = new (int Index, int Chapter, int Score)[slices.Count];
        for (int i = 0; i < slices.Count; i++)
        {
            string s = slices[i].Slice;
            int ch = EntityNerExtractor.ResolveChapterIndex(chapterStarts, slices[i].StartOffset);
            int score = ScoreSlice(s);
            scored[i] = (i, ch, score);
        }

        // 无章节划分时，按整体高密度 Top 20% + 均匀兜底
        var picked = new HashSet<int>();
        if (chapterStarts == null || chapterStarts.Length <= 1)
        {
            int target = Math.Max(60, slices.Count / 5);
            foreach (var item in scored.OrderByDescending(x => x.Score).Take(target))
                picked.Add(item.Index);
        }
        else
        {
            foreach (var group in scored.GroupBy(x => x.Chapter))
            {
                var list = group.ToList();
                int headKeep = Math.Min(2, list.Count);
                for (int k = 0; k < headKeep; k++) picked.Add(list[k].Index);

                int quota = Math.Max(4, (int)Math.Ceiling(list.Count * 0.20));
                foreach (var item in list.Skip(headKeep).OrderByDescending(x => x.Score))
                {
                    if (picked.Count(idx => scored[idx].Chapter == group.Key) >= quota) break;
                    picked.Add(item.Index);
                }
            }
        }

        var result = new List<(string Slice, int StartOffset)>(picked.Count);
        for (int i = 0; i < slices.Count; i++)
        {
            if (picked.Contains(i)) result.Add(slices[i]);
        }
        return result;
    }

    private static int ScoreSlice(string s)
    {
        int score = 0;
        if (s.Length >= 40 && s.Length <= 600) score += 2;
        else if (s.Length > 600) score += 3;

        ReadOnlySpan<char> span = s.AsSpan();
        int pos = 0;
        int clueHits = 0;
        while (pos < span.Length && clueHits < 4)
        {
            int found = span[pos..].IndexOfAny(ClueChars);
            if (found < 0) break;
            clueHits++;
            pos += found + 1;
        }
        score += clueHits * 2;

        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] >= 'A' && s[i] <= 'Z')
            {
                score += 2;
                break;
            }
        }
        return score;
    }
}

public sealed class BalancedHybridEntityStrategy : IGraphEntityExtractionStrategy
{
    private readonly EntityNerExtractor _extractor;
    private readonly ITextSamplingStrategy _sampler = new DensityStratifiedSamplingStrategy();
    public string StrategyName => "balanced-hybrid-ner";

    public BalancedHybridEntityStrategy(EntityNerExtractor? extractor = null)
    {
        _extractor = extractor ?? new EntityNerExtractor();
    }

    public (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2)
    {
        var res = ExtractDetailed(text, maxEntities, minFrequency);
        return (res.Entities, res.Cooccurrences);
    }

    public EntityExtractionOutput ExtractDetailed(
        string text,
        int maxEntities = 0,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
        => _extractor.ExtractTwoPhaseFast(
            text,
            maxEntities,
            minFrequency,
            maxInnerWorkers,
            chapterStarts,
            fullThresholdChars: 300_000,
            samplingStrategy: _sampler,
            maxCandidates: 1200,
            longestMatch: true);
    public EntityExtractionOutput ExtractWithOptions(
        string text,
        GraphExtractionOptions options,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
    {
        int maxEntities = GraphQuotaPolicy.ResolveMaxEntities(text.Length, options.Tier);
        return _extractor.ExtractTwoPhaseFast(
            text,
            maxEntities,
            minFrequency,
            maxInnerWorkers,
            chapterStarts,
            fullThresholdChars: 300_000,
            samplingStrategy: _sampler,
            maxCandidates: Math.Max(1200, maxEntities * 2),
            longestMatch: true,
            enableResidualRescan: options.EnableResidualRescan,
            sharedLexicon: options.SharedLexicon);
    }
}

/// <summary>
/// 均衡增强实体抽取策略（密度分层 + 跨文档词典预热 + 零命中长段残差补抽）。
/// </summary>
public sealed class BalancedPlusEntityStrategy : IGraphEntityExtractionStrategy
{
    private readonly EntityNerExtractor _extractor;
    private readonly ITextSamplingStrategy _sampler = new DensityStratifiedSamplingStrategy();
    public string StrategyName => "balanced-plus-ner";

    public BalancedPlusEntityStrategy(EntityNerExtractor? extractor = null)
    {
        _extractor = extractor ?? new EntityNerExtractor();
    }

    public (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2)
    {
        var res = ExtractDetailed(text, maxEntities, minFrequency);
        return (res.Entities, res.Cooccurrences);
    }

    public EntityExtractionOutput ExtractDetailed(
        string text,
        int maxEntities = 0,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
        => ExtractWithOptions(text, new GraphExtractionOptions(Tier: GraphQuotaTier.Auto, EnableResidualRescan: true), minFrequency, maxInnerWorkers, chapterStarts);

    public EntityExtractionOutput ExtractWithOptions(
        string text,
        GraphExtractionOptions options,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
    {
        int maxEntities = GraphQuotaPolicy.ResolveMaxEntities(text.Length, options.Tier);
        return _extractor.ExtractTwoPhaseFast(
            text,
            maxEntities,
            minFrequency,
            maxInnerWorkers,
            chapterStarts,
            fullThresholdChars: 300_000,
            samplingStrategy: _sampler,
            maxCandidates: Math.Max(1200, maxEntities * 2),
            longestMatch: true,
            enableResidualRescan: true,
            sharedLexicon: options.SharedLexicon);
    }
}

/// <summary>
/// 自适应构图策略（Auto）：依据文档格式/画像（MD/README/CSV/小说/超巨型语料）自动匹配最优子策略。
/// </summary>
public sealed class AutoAdaptiveEntityStrategy : IGraphEntityExtractionStrategy
{
    private readonly JiebaEntityExtractionStrategy _exact = new();
    private readonly BalancedPlusEntityStrategy _balancedPlus = new();
    private readonly BalancedHybridEntityStrategy _balanced = new();
    private readonly TabularEntityStrategy _tabular = new();
    public string StrategyName => "auto-adaptive-ner";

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
        var profile = GraphDocumentProfileDetector.Detect(options.SourceKey, text);
        return profile switch
        {
            GraphDocumentProfile.StructuredTable => _tabular.ExtractWithOptions(text, options, minFrequency, maxInnerWorkers, chapterStarts),
            GraphDocumentProfile.GeneralShort or GraphDocumentProfile.TechnicalMarkdown =>
                text.Length <= 300_000
                    ? ((IGraphEntityExtractionStrategy)_exact).ExtractWithOptions(text, options, minFrequency, maxInnerWorkers, chapterStarts)
                    : _balancedPlus.ExtractWithOptions(text, options, minFrequency, maxInnerWorkers, chapterStarts),
            GraphDocumentProfile.NovelLongText => _balancedPlus.ExtractWithOptions(text, options, minFrequency, maxInnerWorkers, chapterStarts),
            GraphDocumentProfile.MegaCorpus => _balanced.ExtractWithOptions(text, options, minFrequency, maxInnerWorkers, chapterStarts),
            _ => _balancedPlus.ExtractWithOptions(text, options, minFrequency, maxInnerWorkers, chapterStarts)
        };
    }
}

/// <summary>
/// 图谱实体抽取策略工厂（Factory Pattern）：统一适配语义名与短键配置。
/// </summary>
public static class GraphEntityStrategyFactory
{
    public static IGraphEntityExtractionStrategy Resolve(string? strategy)
    {
        return (strategy ?? "auto").Trim().ToLowerInvariant() switch
        {
            "exact" or "full" or "full_ner" or "jieba" => new JiebaEntityExtractionStrategy(),
            "balanced_plus" or "hybrid_rescan" or "plus" => new BalancedPlusEntityStrategy(),
            "balanced" or "density_ac" => new BalancedHybridEntityStrategy(),
            "fast" or "sparse_ac" or "ac" or "ultrafast" => new TwoPhaseFastEntityStrategy(),
            "structure_only" or "structure" or "none" => new StructureOnlyEntityStrategy(),
            _ => new AutoAdaptiveEntityStrategy()
        };
    }
}

/// <summary>
/// 两阶段极速实体抽取策略（用于 fast 档：~9% 均匀稀疏采样 + 550 候选词 + AC 最长匹配）：
/// </summary>
public sealed class TwoPhaseFastEntityStrategy : IGraphEntityExtractionStrategy
{
    private readonly EntityNerExtractor _extractor;
    private readonly ITextSamplingStrategy _sampler = new UniformSparseSamplingStrategy(11);
    public string StrategyName => "two-phase-ac-ner";

    public TwoPhaseFastEntityStrategy(EntityNerExtractor? extractor = null)
    {
        _extractor = extractor ?? new EntityNerExtractor();
    }

    public (IReadOnlyList<EntityNerExtractor.ExtractedEntity> Entities, IReadOnlyList<EntityNerExtractor.EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 0,
        int minFrequency = 2)
    {
        var res = ExtractDetailed(text, maxEntities, minFrequency);
        return (res.Entities, res.Cooccurrences);
    }

    public EntityExtractionOutput ExtractDetailed(
        string text,
        int maxEntities = 0,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
        => _extractor.ExtractTwoPhaseFast(
            text,
            maxEntities,
            minFrequency,
            maxInnerWorkers,
            chapterStarts,
            fullThresholdChars: 100_000,
            samplingStrategy: _sampler,
            maxCandidates: 550,
            longestMatch: true);
}

/// <summary>
/// 基于 jieba.NET 词性标注 + 领域正则的轻量级命名实体识别 (NER) 与共现抽取器。
/// 识别人名 (person: nr/nrfg/nrt)、地名 (location: ns)、机构/门派 (org: nt)、专名/技术术语 (term: nz/PascalCase)。
/// </summary>
public sealed partial class EntityNerExtractor
{
    public sealed record ExtractedEntity(string Name, string Type, int Frequency);
    public sealed record EntityCooccurrence(string SourceName, string SourceType, string TargetName, string TargetType, int Weight);

    [GeneratedRegex(@"\b(?:[A-Z][a-z0-9]+){2,}\b")]
    private static partial Regex PascalCaseTermRegex();

    private static readonly Lazy<PosSegmenter?> _segmenter = new(() =>
    {
        try
        {
            return new PosSegmenter();
        }
        catch
        {
            return null;
        }
    });

    private static readonly HashSet<string> StopEntities = new(StringComparer.Ordinal)
    {
        "自己", "什么", "怎么", "时候", "地方", "这里", "那里", "哪里", "大家", "我们", "你们", "他们", "她们",
        "众人", "姑娘", "公子", "先生", "小姐", "少爷", "老爷", "夫人", "大人", "师父", "师兄", "师弟",
        "师姐", "师妹", "师哥", "弟子", "长老", "帮主", "教主", "掌门", "皇帝", "皇上", "陛下", "将军",
        "大王", "二人", "三人", "一人", "两人", "国剑士", "吴士", "剑士", "宝剑", "利剑", "长剑", "短剑", "胡子", "山羊",
        "如此", "这般", "那样", "这样", "不知", "只见", "说道", "问道", "笑道", "心想", "暗想", "突然",
        "忽然", "立刻", "马上", "已经", "虽然", "但是", "不过", "只是", "因为", "所以", "如果",
        "中国", "世界", "天下", "朝廷", "江湖", "入门", "出口", "入口", "基础", "默认", "常见", "主要",
        "今日", "明日", "昨日", "今年", "明年", "去年", "现在", "如今", "此时", "当时", "刚才", "以后", "以前",
        "之中", "之上", "之下", "之内", "之外", "左右", "前后", "上下", "东西", "南北",
        "哥哥", "相公", "伯祖", "马背上", "马鞍", "遵命", "连珠", "张开", "英雄豪杰",
        "文档", "文件", "系统", "代码", "服务", "配置", "数据", "模型", "接口", "方法", "参数", "结果",
        "问题", "方案", "功能", "测试", "环境", "目录", "路径", "内容", "信息", "状态", "类型", "名称", "列表"
    };

    public static string? MapPosFlagToEntityType(string flag) => flag switch
    {
        "nr" or "nrfg" or "nrt" => "person",
        "ns" => "location",
        "nt" => "org",
        "nz" => "term",
        _ => null
    };

    public static int ResolveAdaptiveMaxEntities(int textLength)
        => Math.Clamp(textLength / 2000, 80, 800);

    public static int ResolveAdaptiveMaxHeadings(int lineCount)
        => Math.Clamp(lineCount / 15, 500, 10000);

    private static bool HasAsciiUpper(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c >= 'A' && c <= 'Z') return true;
        }
        return false;
    }

    private static List<(string Slice, int StartOffset)> CollectSlices(string text, int windowSize = 4000, int overlap = 120)
    {
        var slices = new List<(string Slice, int StartOffset)>();
        int start = 0;
        while (start < text.Length)
        {
            int nl = text.IndexOf('\n', start);
            int end = nl >= 0 ? nl : text.Length;
            int len = end - start;
            if (len >= 4)
            {
                // Trim leading/trailing whitespace without allocating whole Split('\n') array
                int s = start;
                int e = end - 1;
                while (s <= e && char.IsWhiteSpace(text[s])) s++;
                while (e >= s && char.IsWhiteSpace(text[e])) e--;
                int trimmedLen = e - s + 1;
                if (trimmedLen >= 4)
                {
                    if (trimmedLen <= windowSize)
                    {
                        slices.Add((text.Substring(s, trimmedLen), s));
                    }
                    else
                    {
                        int offset = 0;
                        while (offset < trimmedLen)
                        {
                            int chunkLen = Math.Min(windowSize, trimmedLen - offset);
                            slices.Add((text.Substring(s + offset, chunkLen), s + offset));
                            if (offset + chunkLen >= trimmedLen) break;
                            offset += Math.Max(1, windowSize - overlap);
                        }
                    }
                }
            }
            if (nl < 0) break;
            start = nl + 1;
        }
        return slices;
    }

    internal static int ResolveChapterIndex(int[]? chapterStarts, int offset)
    {
        if (chapterStarts == null || chapterStarts.Length == 0) return -1;
        int idx = Array.BinarySearch(chapterStarts, offset);
        if (idx < 0) idx = (~idx) - 1;
        return idx;
    }

    private static (
        Dictionary<(string Name, string Type), int> Counts,
        List<List<(string Name, string Type)>> ParagraphEntities,
        Dictionary<int, Dictionary<(string Name, string Type), int>>? ChapterCounts) ProcessSliceBatch(
        PosSegmenter seg,
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int fromIdx,
        int toIdx,
        int[]? chapterStarts)
    {
        var counts = new Dictionary<(string Name, string Type), int>();
        var paragraphEntities = new List<List<(string Name, string Type)>>();
        var chapterCounts = chapterStarts is { Length: > 0 }
            ? new Dictionary<int, Dictionary<(string Name, string Type), int>>()
            : null;

        for (int idx = fromIdx; idx < toIdx; idx++)
        {
            var (slice, startOffset) = slices[idx];
            var inPara = new HashSet<(string Name, string Type)>();
            int chIdx = chapterCounts != null ? ResolveChapterIndex(chapterStarts, startOffset) : -1;
            Dictionary<(string Name, string Type), int>? chMap = null;
            if (chIdx >= 0 && chapterCounts != null && !chapterCounts.TryGetValue(chIdx, out chMap))
            {
                chMap = new Dictionary<(string Name, string Type), int>();
                chapterCounts[chIdx] = chMap;
            }

            foreach (var pair in seg.Cut(slice))
            {
                var entityType = MapPosFlagToEntityType(pair.Flag);
                if (entityType == null) continue;

                var word = pair.Word?.Trim();
                if (string.IsNullOrEmpty(word) || word.Length < 2 || word.Length > 12) continue;
                if (StopEntities.Contains(word)) continue;
                if (word.All(c => char.IsDigit(c) || char.IsPunctuation(c) || char.IsWhiteSpace(c))) continue;

                var key = (word, entityType);
                counts[key] = counts.GetValueOrDefault(key) + 1;
                inPara.Add(key);
                if (chMap != null) chMap[key] = chMap.GetValueOrDefault(key) + 1;
            }

            // 仅当段落包含 ASCII 大写字母时才运行 PascalCase 正则，纯中文段落零正则开销
            if (HasAsciiUpper(slice))
            {
                foreach (Match m in PascalCaseTermRegex().Matches(slice))
                {
                    var term = m.Value;
                    if (term.Length < 4 || term.Length > 32) continue;
                    var key = (term, "term");
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    inPara.Add(key);
                    if (chMap != null) chMap[key] = chMap.GetValueOrDefault(key) + 1;
                }
            }

            if (inPara.Count >= 2)
            {
                paragraphEntities.Add(inPara.ToList());
            }
        }

        return (counts, paragraphEntities, chapterCounts);
    }

    /// <summary>
    /// 从文本中抽取高频核心实体，并可选计算段落共现关系。
    /// maxEntities <= 0 时自动按文档字符规模自适应配额（80~500），避免超长小说实体缺失。
    /// 对超长文本（>200KB）自动启用分块并行 NER，消除单本巨著长尾阻塞。
    /// </summary>
    public (IReadOnlyList<ExtractedEntity> Entities, IReadOnlyList<EntityCooccurrence> Cooccurrences) Extract(
        string text,
        int maxEntities = 80,
        int minFrequency = 2)
    {
        var res = ExtractDetailed(text, maxEntities, minFrequency, maxInnerWorkers: 4, chapterStarts: null);
        return (res.Entities, res.Cooccurrences);
    }

    public EntityExtractionOutput ExtractDetailed(
        string text,
        int maxEntities = 80,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return EmptyOutput();

        var seg = _segmenter.Value;
        if (seg == null)
            return EmptyOutput();

        int effectiveMaxEntities = maxEntities <= 0
            ? ResolveAdaptiveMaxEntities(text.Length)
            : maxEntities;
        int effectiveMinFreq = text.Length < 800 ? 1 : (text.Length > 10000 ? Math.Max(3, minFrequency) : Math.Max(1, minFrequency));

        var slices = CollectSlices(text);
        if (slices.Count == 0)
            return EmptyOutput();

        Dictionary<(string Name, string Type), int> counts;
        List<List<(string Name, string Type)>> paragraphEntities;
        Dictionary<int, Dictionary<(string Name, string Type), int>>? chapterCounts;

        int workers = Math.Clamp(maxInnerWorkers, 1, 6);
        if (workers > 1 && text.Length > 200_000 && slices.Count >= 64)
        {
            var batchRanges = BuildBatchRanges(slices.Count, workers);
            var partialResults = new (
                Dictionary<(string Name, string Type), int> Counts,
                List<List<(string Name, string Type)>> ParagraphEntities,
                Dictionary<int, Dictionary<(string Name, string Type), int>>? ChapterCounts)[batchRanges.Count];

            System.Threading.Tasks.Parallel.For(0, batchRanges.Count, bIdx =>
            {
                var range = batchRanges[bIdx];
                partialResults[bIdx] = ProcessSliceBatch(seg, slices, range.From, range.To, chapterStarts);
            });

            MergePartials(partialResults, chapterStarts != null, out counts, out paragraphEntities, out chapterCounts);
        }
        else
        {
            (counts, paragraphEntities, chapterCounts) = ProcessSliceBatch(seg, slices, 0, slices.Count, chapterStarts);
        }

        return FinalizeExtractionOutput(counts, paragraphEntities, chapterCounts, effectiveMaxEntities, effectiveMinFreq);
    }

    public EntityExtractionOutput ExtractTwoPhaseFast(
        string text,
        int maxEntities = 0,
        int minFrequency = 2,
        int maxInnerWorkers = 4,
        int[]? chapterStarts = null,
        int fullThresholdChars = 100_000,
        ITextSamplingStrategy? samplingStrategy = null,
        int maxCandidates = 1000,
        bool longestMatch = true,
        bool enableResidualRescan = false,
        IReadOnlyList<(string Name, string Type)>? sharedLexicon = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return EmptyOutput();

        // 短/中文档直接走全量 Jieba，保证零漏召回
        if (text.Length <= fullThresholdChars)
            return ExtractDetailed(text, maxEntities, minFrequency, maxInnerWorkers, chapterStarts);

        var seg = _segmenter.Value;
        if (seg == null)
            return EmptyOutput();

        int effectiveMaxEntities = maxEntities <= 0
            ? GraphQuotaPolicy.ResolveMaxEntities(text.Length, GraphQuotaTier.Auto)
            : maxEntities;
        int effectiveMinFreq = Math.Max(3, minFrequency);
        int effectiveMaxCandidates = Math.Max(maxCandidates, effectiveMaxEntities * 2);

        var slices = CollectSlices(text);
        if (slices.Count == 0)
            return EmptyOutput();

        // 阶段 A：通过策略化采样器（ITextSamplingStrategy）筛选段落并用 PosSegmenter 发现候选实体
        var sampler = samplingStrategy ?? new UniformSparseSamplingStrategy(11);
        var sampleSlices = sampler.Sample(slices, chapterStarts);
        int workers = Math.Clamp(maxInnerWorkers, 1, 6);
        Dictionary<(string Name, string Type), int> sampleCounts;

        if (workers > 1 && sampleSlices.Count >= 64)
        {
            var sampleRanges = BuildBatchRanges(sampleSlices.Count, workers);
            var samplePartials = new (
                Dictionary<(string Name, string Type), int> Counts,
                List<List<(string Name, string Type)>> ParagraphEntities,
                Dictionary<int, Dictionary<(string Name, string Type), int>>? ChapterCounts)[sampleRanges.Count];

            System.Threading.Tasks.Parallel.For(0, sampleRanges.Count, bIdx =>
            {
                var r = sampleRanges[bIdx];
                samplePartials[bIdx] = ProcessSliceBatch(seg, sampleSlices, r.From, r.To, null);
            });
            MergePartials(samplePartials, false, out sampleCounts, out _, out _);
        }
        else
        {
            (sampleCounts, _, _) = ProcessSliceBatch(seg, sampleSlices, 0, sampleSlices.Count, null);
        }

        // 合并跨文档共享词典（Lexicon Bootstrapping）与抽样候选词
        var candidateMap = new Dictionary<string, (string Type, int Score)>(StringComparer.Ordinal);
        foreach (var g in sampleCounts.GroupBy(kv => kv.Key.Name, StringComparer.Ordinal))
        {
            var best = g.OrderByDescending(x => x.Value).First();
            candidateMap[best.Key.Name] = (best.Key.Type, g.Sum(x => x.Value));
        }

        if (sharedLexicon != null)
        {
            for (int i = 0; i < sharedLexicon.Count; i++)
            {
                var (lexName, lexType) = sharedLexicon[i];
                if (string.IsNullOrEmpty(lexName) || lexName.Length < 2 || StopEntities.Contains(lexName)) continue;
                if (!candidateMap.ContainsKey(lexName))
                {
                    candidateMap[lexName] = (lexType, 1);
                }
            }
        }

        var candidates = candidateMap
            .OrderByDescending(kv => kv.Value.Score)
            .Take(effectiveMaxCandidates)
            .Select(kv => (Name: kv.Key, kv.Value.Type))
            .ToList();

        if (candidates.Count == 0)
            return EmptyOutput();

        var patternNames = new string[candidates.Count];
        var patternKeys = new (string Name, string Type)[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            patternNames[i] = candidates[i].Name;
            patternKeys[i] = (candidates[i].Name, candidates[i].Type);
        }

        var matcher = new AhoCorasickMatcher(patternNames);

        // 阶段 B：单遍 O(N) Aho-Corasick 全文扫描（同步产出频次、共现、章节归属与零命中长段索引）
        Dictionary<(string Name, string Type), int> counts;
        List<List<(string Name, string Type)>> paragraphEntities;
        Dictionary<int, Dictionary<(string Name, string Type), int>>? chapterCounts;
        List<int>? zeroHitLongIndices = enableResidualRescan ? new List<int>() : null;

        if (workers > 1 && slices.Count >= 64)
        {
            var ranges = BuildBatchRanges(slices.Count, workers);
            var partials = new (
                Dictionary<(string Name, string Type), int> Counts,
                List<List<(string Name, string Type)>> ParagraphEntities,
                Dictionary<int, Dictionary<(string Name, string Type), int>>? ChapterCounts)[ranges.Count];
            var zeroHitsPerBatch = enableResidualRescan ? new List<int>[ranges.Count] : null;

            System.Threading.Tasks.Parallel.For(0, ranges.Count, bIdx =>
            {
                var r = ranges[bIdx];
                var zh = enableResidualRescan ? new List<int>() : null;
                partials[bIdx] = ScanSlicesWithAc(matcher, patternKeys, slices, r.From, r.To, chapterStarts, longestMatch, zh);
                if (zeroHitsPerBatch != null && zh != null) zeroHitsPerBatch[bIdx] = zh;
            });
            MergePartials(partials, chapterStarts != null, out counts, out paragraphEntities, out chapterCounts);
            if (zeroHitLongIndices != null && zeroHitsPerBatch != null)
            {
                foreach (var list in zeroHitsPerBatch)
                {
                    if (list != null) zeroHitLongIndices.AddRange(list);
                }
            }
        }
        else
        {
            (counts, paragraphEntities, chapterCounts) = ScanSlicesWithAc(matcher, patternKeys, slices, 0, slices.Count, chapterStarts, longestMatch, zeroHitLongIndices);
        }

        // 阶段 C（可选残差补抽）：仅对 zero-hit 长段（上限 15%）补跑一次 PosSegmenter 捕获孤立章节人物
        if (enableResidualRescan && zeroHitLongIndices != null && zeroHitLongIndices.Count > 0)
        {
            int maxRescan = Math.Max(8, (int)(slices.Count * 0.15));
            var rescanSlices = new List<(string Slice, int StartOffset)>(Math.Min(maxRescan, zeroHitLongIndices.Count));
            int step = zeroHitLongIndices.Count > maxRescan ? Math.Max(1, zeroHitLongIndices.Count / maxRescan) : 1;
            for (int i = 0; i < zeroHitLongIndices.Count && rescanSlices.Count < maxRescan; i += step)
            {
                rescanSlices.Add(slices[zeroHitLongIndices[i]]);
            }

            if (rescanSlices.Count > 0)
            {
                var (rCounts, rPara, rChap) = ProcessSliceBatch(seg, rescanSlices, 0, rescanSlices.Count, chapterStarts);
                MergePartials(new[] { (rCounts, rPara, rChap) }, chapterStarts != null, out var mCounts, out var mPara, out var mChap);
                foreach (var kv in mCounts) counts[kv.Key] = counts.GetValueOrDefault(kv.Key) + kv.Value;
                paragraphEntities.AddRange(mPara);
                if (chapterCounts != null && mChap != null)
                {
                    foreach (var chKv in mChap)
                    {
                        if (!chapterCounts.TryGetValue(chKv.Key, out var dst))
                        {
                            dst = new Dictionary<(string Name, string Type), int>();
                            chapterCounts[chKv.Key] = dst;
                        }
                        foreach (var eKv in chKv.Value) dst[eKv.Key] = dst.GetValueOrDefault(eKv.Key) + eKv.Value;
                    }
                }
            }
        }

        return FinalizeExtractionOutput(counts, paragraphEntities, chapterCounts, effectiveMaxEntities, effectiveMinFreq);
    }

    private static List<(string Slice, int StartOffset)> SelectChapterStratifiedSlices(
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int[]? chapterStarts)
    {
        if (chapterStarts == null || chapterStarts.Length <= 1 || slices.Count <= 120)
            return SelectSampleSlices(slices);

        var selected = new List<(string Slice, int StartOffset)>(Math.Max(160, slices.Count / 3));
        int prevChapter = -2;
        int inChapterCount = 0;

        for (int i = 0; i < slices.Count; i++)
        {
            int ch = ResolveChapterIndex(chapterStarts, slices[i].StartOffset);
            if (ch != prevChapter)
            {
                prevChapter = ch;
                inChapterCount = 0;
            }
            inChapterCount++;

            // 每章前 4 段必采，之后每隔 5 段采 1 段，消除中后段单章人物盲区
            if (inChapterCount <= 4 || (inChapterCount % 5 == 0))
            {
                selected.Add(slices[i]);
            }
        }
        return selected;
    }

    private static List<(string Slice, int StartOffset)> SelectSampleSlices(IReadOnlyList<(string Slice, int StartOffset)> slices)
    {
        int n = slices.Count;
        if (n <= 120) return slices as List<(string Slice, int StartOffset)> ?? slices.ToList();

        var selected = new List<(string Slice, int StartOffset)>(Math.Max(96, n / 6));
        int headEnd = (int)(n * 0.06);
        int tailStart = (int)(n * 0.95);

        for (int i = 0; i < headEnd; i++) selected.Add(slices[i]);
        // 中段 6% ~ 95% 均匀抽取约 9%（总计约 15% 极限速度档）
        int midStep = 10;
        for (int i = headEnd; i < tailStart; i += midStep) selected.Add(slices[i]);
        for (int i = tailStart; i < n; i++) selected.Add(slices[i]);
        return selected;
    }

    private static (
        Dictionary<(string Name, string Type), int> Counts,
        List<List<(string Name, string Type)>> ParagraphEntities,
        Dictionary<int, Dictionary<(string Name, string Type), int>>? ChapterCounts) ScanSlicesWithAc(
        AhoCorasickMatcher matcher,
        (string Name, string Type)[] patternKeys,
        IReadOnlyList<(string Slice, int StartOffset)> slices,
        int fromIdx,
        int toIdx,
        int[]? chapterStarts,
        bool longestMatch,
        List<int>? zeroHitLongIndices = null)
    {
        var counts = new Dictionary<(string Name, string Type), int>(patternKeys.Length);
        var paragraphEntities = new List<List<(string Name, string Type)>>();
        var chapterCounts = chapterStarts is { Length: > 0 }
            ? new Dictionary<int, Dictionary<(string Name, string Type), int>>()
            : null;
        var scratch = longestMatch ? new List<(int Start, int Length, int Pid)>(32) : null;

        for (int idx = fromIdx; idx < toIdx; idx++)
        {
            var (slice, startOffset) = slices[idx];
            var inPara = new HashSet<(string Name, string Type)>();
            int chIdx = chapterCounts != null ? ResolveChapterIndex(chapterStarts, startOffset) : -1;
            Dictionary<(string Name, string Type), int>? chMap = null;
            if (chIdx >= 0 && chapterCounts != null && !chapterCounts.TryGetValue(chIdx, out chMap))
            {
                chMap = new Dictionary<(string Name, string Type), int>();
                chapterCounts[chIdx] = chMap;
            }

            int hitCount = 0;
            if (longestMatch && scratch != null)
            {
                matcher.ScanLongest(slice.AsSpan(), scratch, pid =>
                {
                    hitCount++;
                    var key = patternKeys[pid];
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    inPara.Add(key);
                    if (chMap != null) chMap[key] = chMap.GetValueOrDefault(key) + 1;
                });
            }
            else
            {
                matcher.Scan(slice.AsSpan(), (pid, _) =>
                {
                    hitCount++;
                    var key = patternKeys[pid];
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    inPara.Add(key);
                    if (chMap != null) chMap[key] = chMap.GetValueOrDefault(key) + 1;
                });
            }

            if (zeroHitLongIndices != null && hitCount == 0 && slice.Length >= 180)
            {
                zeroHitLongIndices.Add(idx);
            }

            if (inPara.Count >= 2)
            {
                paragraphEntities.Add(inPara.ToList());
            }
        }

        return (counts, paragraphEntities, chapterCounts);
    }

    private static List<(int From, int To)> BuildBatchRanges(int count, int workers)
    {
        int batchSize = Math.Max(16, (count + workers - 1) / workers);
        var ranges = new List<(int From, int To)>(workers + 1);
        for (int i = 0; i < count; i += batchSize)
            ranges.Add((i, Math.Min(count, i + batchSize)));
        return ranges;
    }

    private static void MergePartials(
        (Dictionary<(string Name, string Type), int> Counts,
            List<List<(string Name, string Type)>> ParagraphEntities,
            Dictionary<int, Dictionary<(string Name, string Type), int>>? ChapterCounts)[] partials,
        bool hasChapters,
        out Dictionary<(string Name, string Type), int> counts,
        out List<List<(string Name, string Type)>> paragraphEntities,
        out Dictionary<int, Dictionary<(string Name, string Type), int>>? chapterCounts)
    {
        counts = new Dictionary<(string Name, string Type), int>();
        paragraphEntities = new List<List<(string Name, string Type)>>();
        chapterCounts = hasChapters ? new Dictionary<int, Dictionary<(string Name, string Type), int>>() : null;

        foreach (var part in partials)
        {
            foreach (var kv in part.Counts)
                counts[kv.Key] = counts.GetValueOrDefault(kv.Key) + kv.Value;

            paragraphEntities.AddRange(part.ParagraphEntities);

            if (chapterCounts != null && part.ChapterCounts != null)
            {
                foreach (var chKv in part.ChapterCounts)
                {
                    if (!chapterCounts.TryGetValue(chKv.Key, out var dstMap))
                    {
                        dstMap = new Dictionary<(string Name, string Type), int>();
                        chapterCounts[chKv.Key] = dstMap;
                    }
                    foreach (var entKv in chKv.Value)
                        dstMap[entKv.Key] = dstMap.GetValueOrDefault(entKv.Key) + entKv.Value;
                }
            }
        }
    }

    private static EntityExtractionOutput FinalizeExtractionOutput(
        Dictionary<(string Name, string Type), int> counts,
        List<List<(string Name, string Type)>> paragraphEntities,
        Dictionary<int, Dictionary<(string Name, string Type), int>>? chapterCounts,
        int effectiveMaxEntities,
        int effectiveMinFreq)
    {
        // 同一词若被标为多种词性，保留频次最高的类型
        var merged = counts
            .GroupBy(kv => kv.Key.Name, StringComparer.Ordinal)
            .Select(g =>
            {
                var best = g.OrderByDescending(x => x.Value).First();
                return new ExtractedEntity(best.Key.Name, best.Key.Type, g.Sum(x => x.Value));
            })
            .Where(e => e.Frequency >= effectiveMinFreq)
            .OrderByDescending(e => e.Frequency)
            .Take(effectiveMaxEntities)
            .ToList();

        var topSet = merged.ToDictionary(e => e.Name, e => e.Type, StringComparer.Ordinal);
        var edgeWeights = new Dictionary<(string A, string B), int>();

        foreach (var paraEnts in paragraphEntities)
        {
            var valid = paraEnts
                .Where(e => topSet.ContainsKey(e.Name))
                .Select(e => e.Name)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            for (int i = 0; i < valid.Count; i++)
            {
                for (int j = i + 1; j < valid.Count; j++)
                {
                    var pairKey = (valid[i], valid[j]);
                    edgeWeights[pairKey] = edgeWeights.GetValueOrDefault(pairKey) + 1;
                }
            }
        }

        var cooccurrences = edgeWeights
            .OrderByDescending(kv => kv.Value)
            .Take(GraphQuotaPolicy.ResolveMaxCooccurrences(effectiveMaxEntities))
            .Select(kv => new EntityCooccurrence(
                kv.Key.A,
                topSet[kv.Key.A],
                kv.Key.B,
                topSet[kv.Key.B],
                kv.Value))
            .ToList();

        var chapterOut = new Dictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>>();
        if (chapterCounts != null)
        {
            const int maxPerChapter = 12;
            foreach (var chKv in chapterCounts)
            {
                var list = chKv.Value
                    .Where(kv => topSet.TryGetValue(kv.Key.Name, out var canonicalType) && kv.Key.Type == canonicalType)
                    .OrderByDescending(kv => kv.Value)
                    .Take(maxPerChapter)
                    .Select(kv => (kv.Key.Name, kv.Key.Type, kv.Value))
                    .ToList();
                if (list.Count > 0)
                    chapterOut[chKv.Key] = list;
            }
        }

        return new EntityExtractionOutput(merged, cooccurrences, chapterOut);
    }

    public static EntityExtractionOutput ApplyCurationRules(
        EntityExtractionOutput raw,
        ReferenceRAG.Infrastructure.Features.Graph.Curation.CompiledCurationRuleSet? rules)
    {
        if (rules == null || (
            rules.Stopwords.Count == 0 && rules.Aliases.Count == 0 &&
            rules.TypeOverrides.Count == 0 && rules.Whitelist.Count == 0 &&
            rules.ForceSplits.Count == 0 && rules.AffixTrims.Count == 0))
        {
            return raw;
        }

        string ResolveName(string name, string type, out string resolvedType, out bool drop)
        {
            drop = false;
            var cur = name.Trim();
            foreach (var (eType, affix, isPrefix) in rules.AffixTrims)
            {
                if (!string.Equals(type, eType, StringComparison.OrdinalIgnoreCase)) continue;
                if (!isPrefix && cur.Length > affix.Length + 1 && cur.EndsWith(affix, StringComparison.Ordinal))
                {
                    cur = cur[..^affix.Length];
                    break;
                }
                if (isPrefix && cur.Length > affix.Length + 1 && cur.StartsWith(affix, StringComparison.Ordinal))
                {
                    cur = cur[affix.Length..];
                    break;
                }
            }
            if (cur.Length < 2 || rules.Stopwords.Contains(cur))
            {
                drop = true;
                resolvedType = type;
                return cur;
            }
            if (rules.Aliases.TryGetValue(cur, out var canon) && !rules.IsNoMergePair(cur, canon))
                cur = canon;
            if (rules.Stopwords.Contains(cur))
            {
                drop = true;
                resolvedType = type;
                return cur;
            }
            resolvedType = rules.TypeOverrides.GetValueOrDefault(cur) ?? type;
            return cur;
        }

        var entityAgg = new Dictionary<string, (string Type, int Freq)>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in raw.Entities)
        {
            if (rules.ForceSplits.TryGetValue(e.Name, out var parts))
            {
                foreach (var p in parts)
                {
                    var fn = ResolveName(p, e.Type, out var ft, out var drop);
                    if (drop) continue;
                    entityAgg[fn] = entityAgg.TryGetValue(fn, out var prev) ? (prev.Type, prev.Freq + e.Frequency) : (ft, e.Frequency);
                }
                continue;
            }
            var finalName = ResolveName(e.Name, e.Type, out var finalType, out var dropped);
            if (dropped) continue;
            entityAgg[finalName] = entityAgg.TryGetValue(finalName, out var existing)
                ? (existing.Type, existing.Freq + e.Frequency)
                : (finalType, e.Frequency);
        }
        foreach (var wl in rules.Whitelist)
        {
            if (!rules.Stopwords.Contains(wl.Key) && !entityAgg.ContainsKey(wl.Key))
                entityAgg[wl.Key] = (wl.Value, 1);
        }

        var finalEntities = entityAgg
            .Select(kv => new ExtractedEntity(kv.Key, kv.Value.Type, kv.Value.Freq))
            .OrderByDescending(e => e.Frequency)
            .ToList();
        var typeLookup = finalEntities.ToDictionary(e => e.Name, e => e.Type, StringComparer.OrdinalIgnoreCase);

        var edgeAgg = new Dictionary<(string A, string B), int>();
        foreach (var co in raw.Cooccurrences)
        {
            var a = ResolveName(co.SourceName, co.SourceType, out _, out var da);
            var b = ResolveName(co.TargetName, co.TargetType, out _, out var db);
            if (da || db || string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) continue;
            if (!typeLookup.ContainsKey(a) || !typeLookup.ContainsKey(b)) continue;
            var key = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
            edgeAgg[key] = edgeAgg.GetValueOrDefault(key) + co.Weight;
        }
        var finalCo = edgeAgg
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new EntityCooccurrence(kv.Key.A, typeLookup[kv.Key.A], kv.Key.B, typeLookup[kv.Key.B], kv.Value))
            .ToList();

        var finalChapters = new Dictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>>();
        foreach (var ch in raw.ChapterEntities)
        {
            var chAgg = new Dictionary<string, (string Type, int Weight)>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ch.Value)
            {
                var fn = ResolveName(item.Name, item.Type, out var ft, out var drop);
                if (drop) continue;
                chAgg[fn] = chAgg.TryGetValue(fn, out var prev) ? (prev.Type, prev.Weight + item.Weight) : (ft, item.Weight);
            }
            if (chAgg.Count > 0)
                finalChapters[ch.Key] = chAgg.Select(kv => (kv.Key, kv.Value.Type, kv.Value.Weight)).OrderByDescending(x => x.Weight).ToList();
        }

        return new EntityExtractionOutput(finalEntities, finalCo, finalChapters);
    }

    private static EntityExtractionOutput EmptyOutput() => new(
        Array.Empty<ExtractedEntity>(),
        Array.Empty<EntityCooccurrence>(),
        new Dictionary<int, IReadOnlyList<(string Name, string Type, int Weight)>>());
}
