using System;
using System.Collections.Generic;

namespace ReferenceRAG.Core.Features.Graph.Resolution;

public enum EntityResolutionState
{
    RawCandidate = 0,
    Normalized = 1,
    AutoMerged = 2,
    PendingReview = 3,
    Canonical = 4,
    Rejected = 5
}

public sealed record EntityCandidate(
    string SurfaceForm,
    string EntityType,
    int Frequency = 1,
    string? CanonicalForm = null,
    string? RejectionReason = null);

public sealed class NormalizationContext
{
    public IReadOnlyDictionary<string, int> CorpusEntityFrequencies { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> AliasMap { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> Stopwords { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public interface IEntityNormalizationAdapter
{
    int Order { get; }
    EntityCandidate Normalize(EntityCandidate candidate, NormalizationContext ctx);
}

/// <summary>
/// Filters single-char noise, stopwords, and trailing verb/particle glue (e.g. "紫日说" -> "紫日").
/// </summary>
public sealed class BoundaryNoiseFilterAdapter : IEntityNormalizationAdapter
{
    private static readonly char[] TrailingGlueChars = ['说', '道', '问', '笑', '喊', '叫', '的', '地', '得', '了', '着', '过'];
    private static readonly HashSet<string> BuiltinGenericNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "系统", "玩家", "任务", "属性", "技能", "装备", "自己", "我们", "他们", "这里", "那里", "什么", "怎么", "一个"
    };

    public int Order => 10;

    public EntityCandidate Normalize(EntityCandidate candidate, NormalizationContext ctx)
    {
        if (candidate.RejectionReason != null) return candidate;
        var form = (candidate.CanonicalForm ?? candidate.SurfaceForm).Trim();
        if (form.Length < 2)
            return candidate with { RejectionReason = "too_short" };

        if (form.Length >= 3 && Array.IndexOf(TrailingGlueChars, form[^1]) >= 0)
        {
            var trimmed = form[..^1];
            if (ctx.CorpusEntityFrequencies.TryGetValue(trimmed, out var stemFreq) && stemFreq >= 2)
                form = trimmed;
        }

        if (BuiltinGenericNoise.Contains(form) || ctx.Stopwords.Contains(form))
            return candidate with { CanonicalForm = form, RejectionReason = "stopword_or_generic_noise" };

        return candidate with { CanonicalForm = form };
    }
}

/// <summary>
/// Safe prefix/suffix title stripper with existence guard:
/// only strips "玩家紫日" -> "紫日" if "紫日" independently appears >= 2 times in the corpus,
/// preventing false stripping of real names like "老舍" or "小龙女".
/// </summary>
public sealed class AffixStripAdapter : IEntityNormalizationAdapter
{
    private static readonly string[] Prefixes = ["玩家", "老", "小", "大", "阿"];
    private static readonly string[] Suffixes = ["大人", "老爷", "夫人", "小姐", "先生", "教授", "博士", "前辈", "师兄", "师姐", "局长", "队长", "首领"];

    public int Order => 20;

    public EntityCandidate Normalize(EntityCandidate candidate, NormalizationContext ctx)
    {
        if (candidate.RejectionReason != null) return candidate;
        var form = candidate.CanonicalForm ?? candidate.SurfaceForm;

        foreach (var p in Prefixes)
        {
            if (form.Length > p.Length + 1 && form.StartsWith(p, StringComparison.Ordinal))
            {
                var stem = form[p.Length..];
                if (ctx.CorpusEntityFrequencies.TryGetValue(stem, out var freq) && freq >= 2)
                {
                    form = stem;
                    break;
                }
            }
        }

        foreach (var s in Suffixes)
        {
            if (form.Length > s.Length + 1 && form.EndsWith(s, StringComparison.Ordinal))
            {
                var stem = form[..^s.Length];
                if (ctx.CorpusEntityFrequencies.TryGetValue(stem, out var freq) && freq >= 2)
                {
                    form = stem;
                    break;
                }
            }
        }

        return candidate with { CanonicalForm = form };
    }
}

/// <summary>
/// Explicit alias-to-canonical mapper (e.g. "凌风" -> "紫日").
/// </summary>
public sealed class AliasDictionaryAdapter : IEntityNormalizationAdapter
{
    public int Order => 30;

    public EntityCandidate Normalize(EntityCandidate candidate, NormalizationContext ctx)
    {
        if (candidate.RejectionReason != null) return candidate;
        var form = candidate.CanonicalForm ?? candidate.SurfaceForm;
        if (ctx.AliasMap.TryGetValue(form, out var canonical) && !string.IsNullOrWhiteSpace(canonical))
            return candidate with { CanonicalForm = canonical.Trim() };
        return candidate;
    }
}

public interface ISupernodePruningStrategy
{
    bool ShouldPruneNode(int docFrequency, int totalDocs, int degree);
    bool ShouldPruneEdge(int cooccurCount, double pmi);
}

public sealed class PmiAndDegreePruningStrategy : ISupernodePruningStrategy
{
    public static readonly PmiAndDegreePruningStrategy Default = new();

    public bool ShouldPruneNode(int docFrequency, int totalDocs, int degree)
    {
        if (totalDocs >= 20 && (double)docFrequency / totalDocs > 0.75) return true;
        if (degree > 500 && totalDocs >= 50 && (double)docFrequency / totalDocs > 0.50) return true;
        return false;
    }

    public bool ShouldPruneEdge(int cooccurCount, double pmi)
        => cooccurCount < 2 && pmi < 1.0;
}

public sealed class EntityResolutionPipeline
{
    private readonly IReadOnlyList<IEntityNormalizationAdapter> _adapters;

    public EntityResolutionPipeline(params IEntityNormalizationAdapter[] adapters)
    {
        var list = new List<IEntityNormalizationAdapter>(adapters);
        list.Sort((a, b) => a.Order.CompareTo(b.Order));
        _adapters = list;
    }

    public static EntityResolutionPipeline CreateDefault() => new(
        new BoundaryNoiseFilterAdapter(),
        new AffixStripAdapter(),
        new AliasDictionaryAdapter());

    public (EntityCandidate Result, EntityResolutionState State) Resolve(EntityCandidate raw, NormalizationContext ctx)
    {
        var cur = raw;
        foreach (var adapter in _adapters)
        {
            cur = adapter.Normalize(cur, ctx);
            if (cur.RejectionReason != null)
                return (cur, EntityResolutionState.Rejected);
        }

        var canonical = cur.CanonicalForm ?? cur.SurfaceForm;
        var merged = !string.Equals(canonical, raw.SurfaceForm, StringComparison.Ordinal);
        return (cur with { CanonicalForm = canonical }, merged ? EntityResolutionState.AutoMerged : EntityResolutionState.Canonical);
    }
}
