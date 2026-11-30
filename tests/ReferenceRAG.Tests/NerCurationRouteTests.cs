using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;
using ReferenceRAG.Infrastructure.Features.Graph.Ner;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class NerCurationRouteTests : IDisposable
{
    private readonly string _dbPath;

    public NerCurationRouteTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"ner-route-test-{Guid.NewGuid():N}.db");
    }

    public void Dispose()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    [Fact]
    public async Task ChannelProviderCrud_AndFallbackResolution_WorkEndToEnd()
    {
        var store = new SqliteCurationStore(_dbPath);

        var kbBinding = await store.UpsertChannelProviderAsync(new NerChannelProviderBinding(
            Id: "npb_graph_kb1",
            Channel: CurationChannel.Graph,
            KbId: "kb1",
            ProviderId: "llm",
            FallbackProviderId: "jieba",
            ConfigJson: "{}",
            IsEnabled: true,
            UpdatedAt: DateTime.UtcNow.ToString("O")));

        var list = await store.GetChannelProvidersAsync();
        Assert.Contains(list, b => b.Id == kbBinding.Id && b.KbId == "kb1" && b.ProviderId == "llm");

        // Update in-place
        await store.UpsertChannelProviderAsync(kbBinding with { ProviderId = "jieba", IsEnabled = false });
        list = await store.GetChannelProvidersAsync();
        var updated = list.First(b => b.Id == kbBinding.Id);
        Assert.Equal("jieba", updated.ProviderId);
        Assert.False(updated.IsEnabled);

        // Delete KB binding and confirm registry safely falls back to global/jieba
        var deleted = await store.DeleteChannelProviderAsync(kbBinding.Id);
        Assert.True(deleted);
        list = await store.GetChannelProvidersAsync();
        Assert.DoesNotContain(list, b => b.Id == kbBinding.Id);

        var cache = new CompiledRuleCache(store);
        var registry = new NerProviderRegistry(store, cache);
        var resolved = await registry.ResolveForChannelAsync(CurationChannel.Graph, "kb1");
        Assert.Equal("jieba", resolved.ProviderId);
    }
}
