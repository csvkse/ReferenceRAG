using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Infrastructure.Features.KnowledgeBase.Chunking;
using ReferenceRAG.Infrastructure.Features.Search.Fusion;
using Xunit;

namespace ReferenceRAG.Tests;

public class SearchCandidateBudgetTests
{
    [Theory]
    [InlineData(1, true, 40, 40, 40)]
    [InlineData(10, true, 50, 40, 40)]
    [InlineData(50, true, 120, 40, 40)]
    [InlineData(50, false, 120, 50, 0)]
    public void DefaultUsesE3WhenRerankEnabled(int k, bool enabled, int c, int f, int r)
    {
        var b = SearchCandidateBudget.Resolve(k, "auto", enabled, null);
        Assert.Equal((c,f,r), (b.Recall,b.Fusion,b.Rerank));
    }

    [Theory]
    [InlineData("E0",50,30,30)]
    [InlineData("E1",120,30,30)]
    [InlineData("E2",50,40,30)]
    [InlineData("E3",50,40,40)]
    [InlineData("E4",120,40,40)]
    public void OnlyAutoTenWithReranking(string arm, int c, int f, int r)
    {
        var b = SearchCandidateBudget.Resolve(10,"auto",true,arm);
        Assert.Equal((c,f,r), (b.Recall,b.Fusion,b.Rerank));
        Assert.Equal(50, SearchCandidateBudget.Resolve(10,"semantic",true,arm).Recall);
        Assert.Equal(0, SearchCandidateBudget.Resolve(10,"auto",false,arm).Rerank);
        Assert.Equal(40, SearchCandidateBudget.Resolve(1,"auto",true,arm).Recall);
        Assert.Equal(40, SearchCandidateBudget.Resolve(10,"auto",true,"invalid").Fusion);
    }

    [Fact]
    public void CrossKbFusion_PreservesSingleChannelTop2LeaderIntoRerankPool()
    {
        // Construct 3 KBs with 20 items each; target in kb3 is at snapshot rank 18 (pushed outside topK=15),
        // but has LexicalRank = 1. With preserveChannelTopN = 2, it must be rescued into the top 15 pool.
        static RecallItem MakeItem(string kb, int i, int? lexRank = null) => new(
            ChunkId: $"{kb}_c{i}",
            DocumentId: $"{kb}_d{i}",
            Text: $"text {kb} {i}",
            Score: 1.0 / (i + 1),
            ScoreKind: ScoreKind.RRF,
            KnowledgeBaseId: kb,
            ScoreTrace: new ScoreTrace { LexicalRank = lexRank });

        var kb1 = new RecallSnapshot("kb1", 1, Enumerable.Range(1, 20).Select(i => MakeItem("kb1", i)).ToList());
        var kb2 = new RecallSnapshot("kb2", 1, Enumerable.Range(1, 20).Select(i => MakeItem("kb2", i)).ToList());
        var kb3Items = Enumerable.Range(1, 20).Select(i => MakeItem("kb3", i, i == 18 ? 1 : null)).ToList();
        var kb3 = new RecallSnapshot("kb3", 1, kb3Items);

        var withoutGuard = new RrfSearchFusionStrategy(k: 60, preserveChannelTopN: 0).Fuse([kb1, kb2, kb3], topK: 15);
        Assert.DoesNotContain(withoutGuard, x => x.ChunkId == "kb3_c18");

        var withGuard = new RrfSearchFusionStrategy(k: 60, preserveChannelTopN: 2).Fuse([kb1, kb2, kb3], topK: 15);
        Assert.Equal(15, withGuard.Count);
        Assert.Contains(withGuard, x => x.ChunkId == "kb3_c18");
    }

    [Fact]
    public void ZeroCostContextEnricher_EnrichesEmbeddingTextWithoutMutatingRawText()
    {
        var fullText = "《伊川易传》\n卷二\n复卦\n一阳复生于下，阴极而阳生。";
        var chunks = new List<ChunkData>
        {
            new("c1", 0, "一阳复生于下，阴极而阳生。", 12, StartLine: 4, EndLine: 4)
        };
        var enriched = DocumentContextEnrichmentPipeline.EnrichChunks(
            chunks,
            new DocumentStructureInput("yichuan.txt", "伊川易传", fullText));

        Assert.Single(enriched);
        Assert.Equal("一阳复生于下，阴极而阳生。", enriched[0].Text);
        Assert.NotNull(enriched[0].EmbeddingText);
        Assert.Contains("伊川易传", enriched[0].EmbeddingText!);
        Assert.EndsWith("一阳复生于下，阴极而阳生。", enriched[0].EmbeddingText!);
    }
}
