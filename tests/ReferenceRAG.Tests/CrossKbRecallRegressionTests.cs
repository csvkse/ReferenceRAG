using System.Collections.Generic;
using System.Linq;
using Xunit;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.Search.Fusion;

namespace ReferenceRAG.Tests;

/// <summary>
/// 跨知识库原文召回配对回归：
/// 历史种子 20261231 五库 exact_span 中，仅词法通道完成的库（vector_coverage_incomplete）
/// 在 single_kb 命中，但在 cross_kb 被双通道库融合结果挤出 TopK。
/// 根因：RrfSearchFusionStrategy 用查询自适应通道权重（长句 wBm25=0.25 / wVector=0.75）
/// 直接跨快照比较，而双通道库库内融合后 ScoreKind=RRF 走固定 0.5，且词法独占库的
/// BM25 项被 0.25 整体压低，使任何双通道候选（>=0.5/(k+rank)）都排在词法独占库第一名前。
/// </summary>
public class CrossKbRecallRegressionTests
{
    // 复现历史配置：28 字符左右的原文精确片段（非口语、>15 字符），触发 (0.25, 0.75) 权重。
    private const string LongExactSpanQuery = "在分布式存储系统中每个分片按一致性哈希映射到物理节点并维护三份副本以保证可用性";

    private static RecallSnapshot LexicalOnlySnapshot(string kbId, int count)
    {
        var items = Enumerable.Range(0, count)
            .Select(i => new RecallItem(
                ChunkId: $"lex-{kbId}-{i}",
                DocumentId: $"doc-{kbId}",
                SourceKey: $"{kbId}.md",
                Text: $"exact span text {i}",
                Score: 10.0 - i,
                ScoreKind: ScoreKind.BM25,
                DocumentVersion: 1,
                Channels: RecallChannel.Lexical))
            .ToList();
        return new RecallSnapshot(kbId, 1, 1, 1, items,
            ExecutedChannels: RecallChannel.Lexical,
            VectorCoverageIncomplete: true);
    }

    private static RecallSnapshot FusedDualChannelSnapshot(string kbId, int count, int startRankChunkOffset = 0)
    {
        var items = Enumerable.Range(0, count)
            .Select(i => new RecallItem(
                ChunkId: $"dual-{kbId}-{i + startRankChunkOffset:00}",
                DocumentId: $"doc-{kbId}",
                SourceKey: $"{kbId}.md",
                Text: $"dual channel fused text {i}",
                Score: 0.9 - i * 0.01,
                ScoreKind: ScoreKind.RRF,
                DocumentVersion: 1,
                Channels: RecallChannel.Lexical | RecallChannel.Vector))
            .ToList();
        return new RecallSnapshot(kbId, 1, 1, 1, items,
            ExecutedChannels: RecallChannel.Lexical | RecallChannel.Vector);
    }

    [Fact]
    public void CrossKbFusion_LexicalOnlyKb_IsNotEvictedByDualChannelKbs_ForLongExactSpanQuery()
    {
        // 1 个词法独占库（与历史 195e/4ae3 同构）+ 3 个双通道融合库（与历史 b14c/ea10/f030 同构）
        var snapshots = new List<RecallSnapshot>
        {
            LexicalOnlySnapshot("lexkb", 6),
            FusedDualChannelSnapshot("dualkb1", 10),
            FusedDualChannelSnapshot("dualkb2", 10),
            FusedDualChannelSnapshot("dualkb3", 10),
        };

        var fused = new RrfSearchFusionStrategy(k: 60, query: LongExactSpanQuery).Fuse(snapshots, topK: 10);

        var topKbIds = fused.Select(f => f.KnowledgeBaseId).Distinct().ToList();
        Assert.Contains("lexkb", topKbIds);
        var lexRank = fused.ToList().FindIndex(f => f.DocumentId == "doc-lexkb");
        Assert.InRange(lexRank, 0, 4);
    }

    [Fact]
    public void CrossKbFusion_MonoChannelSnapshots_GetEqualPerRankContribution()
    {
        // 词法独占库与库内融合库（都是单路快照）在跨库 RRF 中应同权：同库内名次贡献一致。
        var snapshots = new List<RecallSnapshot>
        {
            LexicalOnlySnapshot("lexkb", 3),
            FusedDualChannelSnapshot("dualkb", 3),
        };

        var fused = new RrfSearchFusionStrategy(k: 60, query: LongExactSpanQuery).Fuse(snapshots, topK: 10);

        var lexTop = fused.Single(f => f.ChunkId == "lex-lexkb-0");
        var dualTop = fused.Single(f => f.ChunkId == "dual-dualkb-00");
        Assert.Equal(dualTop.Score, lexTop.Score, 12);
    }

    [Fact]
    public void CrossKbFusion_LexicalOnlyKb_IsNotEvicted_ForColloquialQuery()
    {
        var colloquial = "为什么这个分布式存储系统里头每个分片到底是怎么映射到物理节点上的呀";
        var snapshots = new List<RecallSnapshot>
        {
            LexicalOnlySnapshot("lexkb", 6),
            FusedDualChannelSnapshot("dualkb1", 10),
            FusedDualChannelSnapshot("dualkb2", 10),
            FusedDualChannelSnapshot("dualkb3", 10),
        };

        var fused = new RrfSearchFusionStrategy(k: 60, query: colloquial).Fuse(snapshots, topK: 10);

        Assert.Contains(fused, f => f.DocumentId == "doc-lexkb");
    }

    [Fact]
    public void CrossKbFusion_WithinSnapshotChannelWeighting_IsPreservedAfterNormalization()
    {
        // 同一快照内同时存在未融合的 BM25 与 Cosine 项时，保留相对通道权重（只做全局尺度归一）。
        var mixed = new RecallSnapshot("mixedkb", 1, 1, 1, new List<RecallItem>
        {
            new("lex-0", "d1", "s.md", "t", 10, ScoreKind.BM25, 1, Channels: RecallChannel.Lexical),
            new("vec-0", "d1", "s.md", "t", 0.9, ScoreKind.Cosine, 1, Channels: RecallChannel.Vector),
            new("vec-1", "d1", "s.md", "t", 0.8, ScoreKind.Cosine, 1, Channels: RecallChannel.Vector),
        }, ExecutedChannels: RecallChannel.Lexical | RecallChannel.Vector);

        var fused = new RrfSearchFusionStrategy(k: 60, query: LongExactSpanQuery).Fuse(new[] { mixed }, topK: 10);
        var lex = fused.Single(f => f.ChunkId == "lex-0");
        var vec = fused.Single(f => f.ChunkId == "vec-0");

        // (wBm25, wVector) = (0.42, 0.58)，归一后保持权重比并计入名次折扣。
        Assert.True(vec.Score > lex.Score);
        Assert.Equal((0.58 / 0.42) * 61 / 62, vec.Score / lex.Score, 6);
    }
}
