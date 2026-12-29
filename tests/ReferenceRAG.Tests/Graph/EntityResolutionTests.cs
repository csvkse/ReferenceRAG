using System.Collections.Generic;
using ReferenceRAG.Core.Features.Graph.Resolution;
using Xunit;

namespace ReferenceRAG.Tests.Graph;

public sealed class EntityResolutionTests
{
    [Fact]
    public void AffixStrip_WithExistenceGuard_StripsTitleButProtectsRealNames()
    {
        var ctx = new NormalizationContext
        {
            CorpusEntityFrequencies = new Dictionary<string, int>
            {
                ["紫日"] = 120,
                ["老舍"] = 15
                // Note: "舍" is NOT a frequent standalone entity
            }
        };
        var pipeline = EntityResolutionPipeline.CreateDefault();

        var (r1, s1) = pipeline.Resolve(new EntityCandidate("玩家紫日", "Person"), ctx);
        Assert.Equal(EntityResolutionState.AutoMerged, s1);
        Assert.Equal("紫日", r1.CanonicalForm);

        var (r2, s2) = pipeline.Resolve(new EntityCandidate("紫日大人", "Person"), ctx);
        Assert.Equal(EntityResolutionState.AutoMerged, s2);
        Assert.Equal("紫日", r2.CanonicalForm);

        var (r3, s3) = pipeline.Resolve(new EntityCandidate("老舍", "Person"), ctx);
        Assert.Equal(EntityResolutionState.Canonical, s3);
        Assert.Equal("老舍", r3.CanonicalForm);
    }

    [Fact]
    public void BoundaryNoise_AndAliasMap_ResolveCleanly()
    {
        var ctx = new NormalizationContext
        {
            CorpusEntityFrequencies = new Dictionary<string, int> { ["紫日"] = 50 },
            AliasMap = new Dictionary<string, string> { ["凌风"] = "紫日" }
        };
        var pipeline = EntityResolutionPipeline.CreateDefault();

        var (rVerb, sVerb) = pipeline.Resolve(new EntityCandidate("紫日说", "Person"), ctx);
        Assert.Equal(EntityResolutionState.AutoMerged, sVerb);
        Assert.Equal("紫日", rVerb.CanonicalForm);

        var (rAlias, sAlias) = pipeline.Resolve(new EntityCandidate("凌风", "Person"), ctx);
        Assert.Equal(EntityResolutionState.AutoMerged, sAlias);
        Assert.Equal("紫日", rAlias.CanonicalForm);

        var (_, sNoise) = pipeline.Resolve(new EntityCandidate("系统", "Concept"), ctx);
        Assert.Equal(EntityResolutionState.Rejected, sNoise);
    }
}
