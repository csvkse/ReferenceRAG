using ReferenceRAG.Core.Features.KnowledgeBase.Domain;

namespace ReferenceRAG.Core.Features.Search.Fusion;

/// <summary>
/// 基于名次倒数融合算法（Reciprocal Rank Fusion - RRF）的跨库候选融合策略
/// 规则：不比较各库异构余弦原始分数，统一按名次 1 / (60 + rank) 计算融合权重
/// </summary>
public sealed class RrfSearchFusionStrategy : ISearchFusionStrategy
{
    private readonly int _k;
    private readonly string? _query;
    private readonly int _preserveChannelTopN;

    public ScoreKind ScoreKind => ScoreKind.RRF;

    public RrfSearchFusionStrategy(int k = 60, string? query = null, int preserveChannelTopN = 0)
    {
        _k = k > 0 ? k : 60;
        _query = query;
        _preserveChannelTopN = Math.Max(0, preserveChannelTopN);
    }

    public IReadOnlyList<RecallItem> Fuse(IReadOnlyList<RecallSnapshot> snapshots, int topK)
    {
        if (snapshots == null || snapshots.Count == 0 || topK <= 0)
        {
            return Array.Empty<RecallItem>();
        }

        var (wBm25, wVector) = AdaptiveSearchFusionHelper.CalculateWeights(_query);
        var merged = new Dictionary<string, (double TotalScore, RecallItem Item, string KbId)>();

        foreach (var snapshot in snapshots)
        {
            if (snapshot.Items == null || snapshot.Items.Count == 0) continue;

            // 跨库 RRF 只比较同一快照内的相对名次，不比较各库异构原始分数与通道构成。
            // 自适应通道权重仅用于快照内同时存在未融合 BM25/Cosine 项时的相对配比；
            // 必须按快照内最大通道权重归一到统一尺度（0.5），否则词法独占库（计划通道只有
            // lexical，ScoreKind=BM25）在长句查询下被 wBm25=0.25 整体压半，而库内已融合快照
            // （ScoreKind=RRF）走固定 0.5，导致词法独占库候选被双通道库系统性挤出 TopK。
            double snapshotMaxWeight = 0;
            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var rawWeight = ItemRawWeight(snapshot.Items[i], wBm25, wVector);
                if (rawWeight > snapshotMaxWeight) snapshotMaxWeight = rawWeight;
            }
            var snapshotScale = snapshotMaxWeight > 0 ? 0.5 / snapshotMaxWeight : 1.0;

            for (int rank = 0; rank < snapshot.Items.Count; rank++)
            {
                var item = snapshot.Items[rank];
                var weight = ItemRawWeight(item, wBm25, wVector) * snapshotScale;
                var rrfScore = weight / (_k + rank + 1);
                item = item with { ScoreTrace = (item.ScoreTrace ?? new ScoreTrace()) with
                    { RrfRank = rank + 1, RrfWeight = weight, RrfContribution = rrfScore } };

                var key = $"{snapshot.KnowledgeBaseId}::{item.ChunkId}";
                if (merged.TryGetValue(key, out var existing))
                {
                    merged[key] = (existing.TotalScore + rrfScore,
                        existing.Item with { Channels = existing.Item.Channels | item.Channels },
                        existing.KbId);
                }
                else
                {
                    merged[key] = (rrfScore, item, snapshot.KnowledgeBaseId);
                }
            }
        }

        var ranked = merged.Values
            .OrderByDescending(v => v.TotalScore)
            .ThenByDescending(v => v.Item.Score)
            .ThenBy(v => v.Item.ChunkId)
            .ToList();

        var selected = ranked.Take(topK).ToList();

        // 跨库单路高名次保底：当多库融合且开启保底（用于喂给 Rerank）时，
        // 若某库单路 Top-N（如词法/向量前 2）因跨库稀释被挤出 topK，
        // 仅替换尾部有限槽位（不超过 topK/5 且最多 6 个），确保重排器有机会评估。
        if (_preserveChannelTopN > 0 && snapshots.Count > 1 && ranked.Count > topK)
        {
            var maxPreserve = Math.Min(6, Math.Max(1, topK / 5));
            var rescued = ranked
                .Skip(topK)
                .Where(v => IsSingleChannelLeader(v.Item.ScoreTrace, _preserveChannelTopN))
                .OrderBy(v => BestSingleChannelRank(v.Item.ScoreTrace))
                .ThenByDescending(v => v.TotalScore)
                .Take(maxPreserve)
                .ToList();

            if (rescued.Count > 0 && selected.Count > rescued.Count)
            {
                var replaceStart = selected.Count - rescued.Count;
                for (int i = 0; i < rescued.Count; i++)
                {
                    selected[replaceStart + i] = rescued[i];
                }
            }
        }

        return selected
            .Select(v => v.Item with
            {
                Score = v.TotalScore,
                ScoreKind = ScoreKind.RRF,
                // ScoreKind 被统一改写为 RRF，通道事实单独保留（并在此刻做并按位或）。
                Channels = v.Item.Channels == RecallChannel.None
                    ? (v.Item.ScoreKind == ScoreKind.Cosine ? RecallChannel.Vector : RecallChannel.Lexical)
                    : v.Item.Channels,
                KnowledgeBaseId = v.Item.KnowledgeBaseId ?? v.KbId
            })
            .ToList();
    }

    private static bool IsSingleChannelLeader(ScoreTrace? trace, int topN) =>
        trace != null && (
            (trace.LexicalRank is > 0 && trace.LexicalRank <= topN) ||
            (trace.VectorRank is > 0 && trace.VectorRank <= topN));

    private static int BestSingleChannelRank(ScoreTrace? trace)
    {
        var lex = trace?.LexicalRank is > 0 ? trace.LexicalRank.Value : int.MaxValue;
        var vec = trace?.VectorRank is > 0 ? trace.VectorRank.Value : int.MaxValue;
        return Math.Min(lex, vec);
    }

    private static double ItemRawWeight(RecallItem item, double wBm25, double wVector) =>
        item.ScoreKind == ScoreKind.BM25 ? wBm25
        : item.ScoreKind == ScoreKind.Cosine ? wVector
        : 0.5;
}

/// <summary>
/// 基于加权线性归一化的跨库候选融合策略
/// </summary>
public sealed class WeightedScoreFusionStrategy : ISearchFusionStrategy
{
    private readonly IReadOnlyDictionary<string, double>? _kbWeights;

    public ScoreKind ScoreKind => ScoreKind.Cosine;

    public WeightedScoreFusionStrategy(IReadOnlyDictionary<string, double>? kbWeights = null)
    {
        _kbWeights = kbWeights;
    }

    public IReadOnlyList<RecallItem> Fuse(IReadOnlyList<RecallSnapshot> snapshots, int topK)
    {
        if (snapshots == null || snapshots.Count == 0 || topK <= 0)
        {
            return Array.Empty<RecallItem>();
        }

        var list = new List<RecallItem>();

        foreach (var snapshot in snapshots)
        {
            if (snapshot.Items == null || snapshot.Items.Count == 0) continue;

            double weight = 1.0;
            if (_kbWeights != null && _kbWeights.TryGetValue(snapshot.KnowledgeBaseId, out var w))
            {
                weight = w;
            }

            foreach (var item in snapshot.Items)
            {
                list.Add(item with
                {
                    Score = item.Score * weight
                });
            }
        }

        return list
            .OrderByDescending(i => i.Score)
            .ThenBy(i => i.ChunkId)
            .Take(topK)
            .ToList();
    }
}
