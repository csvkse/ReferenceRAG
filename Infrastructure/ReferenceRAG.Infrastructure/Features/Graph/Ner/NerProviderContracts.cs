using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using ReferenceRAG.Infrastructure.Features.Graph.Curation;

namespace ReferenceRAG.Infrastructure.Features.Graph.Ner;

public interface INerChatClientAccessor
{
    IChatClient? GetCurrentChatClient();
}

public sealed class DelegateNerChatClientAccessor : INerChatClientAccessor
{
    private readonly Func<IChatClient?> _getter;
    public DelegateNerChatClientAccessor(Func<IChatClient?> getter) => _getter = getter;
    public IChatClient? GetCurrentChatClient() => _getter();
}

public enum NerProviderLifecycleState
{
    Uninitialized,
    Loading,
    Ready,
    Degraded,
    Unavailable,
    Unloaded
}

public sealed record NerSpanResult(
    string Name,
    string Type,
    int StartOffset,
    int EndOffset,
    double Confidence = 1.0);

public sealed record NerProviderCapabilities(
    int MaxCharsPerChunk,
    int OverlapChars,
    bool SupportsBatch,
    bool SupportsConfidence);

public sealed record NerExtractRequest(
    string Text,
    string Channel = CurationChannel.Graph,
    string? KbId = null,
    string? DocumentId = null,
    CompiledCurationRuleSet? Rules = null);

public interface INerLabelAdapter
{
    string NormalizeType(string rawLabel);
}

public sealed class DefaultNerLabelAdapter : INerLabelAdapter
{
    public static readonly DefaultNerLabelAdapter Instance = new();

    public string NormalizeType(string rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel)) return "term";
        var s = rawLabel.Trim().ToUpperInvariant();
        if (s.StartsWith("B-") || s.StartsWith("I-") || s.StartsWith("E-") || s.StartsWith("S-"))
            s = s[2..];

        return s switch
        {
            "NR" or "PER" or "PERSON" or "NH" or "人名" or "人物" => "person",
            "NS" or "LOC" or "LOCATION" or "GPE" or "FAC" or "地名" or "地点" => "location",
            "NT" or "ORG" or "ORGANIZATION" or "NI" or "机构" or "组织" or "门派" => "org",
            _ => "term"
        };
    }
}

public interface INerProvider
{
    string ProviderId { get; }
    string DisplayName { get; }
    NerProviderCapabilities Capabilities { get; }
    NerProviderLifecycleState State { get; }
    string? LastError { get; }
    Task<IReadOnlyList<NerSpanResult>> ExtractAsync(NerExtractRequest request, CancellationToken ct = default);

    async Task<bool> WarmUpAsync(CancellationToken ct = default)
    {
        if (State == NerProviderLifecycleState.Ready) return true;
        if (State == NerProviderLifecycleState.Unavailable) return false;
        await ExtractAsync(new NerExtractRequest("北京清华大学张三", CurationChannel.Graph), ct);
        return State == NerProviderLifecycleState.Ready;
    }
}

/// <summary>
/// 模板方法基类（Template Method）：统一长文本重叠滑窗切分、全局字符偏移还原与重叠区间去重。
/// </summary>
public abstract class SlidingWindowNerProviderBase : INerProvider
{
    public abstract string ProviderId { get; }
    public abstract string DisplayName { get; }
    public abstract NerProviderCapabilities Capabilities { get; }
    public virtual NerProviderLifecycleState State { get; protected set; } = NerProviderLifecycleState.Uninitialized;
    public virtual string? LastError { get; protected set; }

    protected abstract Task<IReadOnlyList<NerSpanResult>> ExtractChunkAsync(string chunk, CancellationToken ct);

    public async Task<IReadOnlyList<NerSpanResult>> ExtractAsync(NerExtractRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(request.Text))
            return Array.Empty<NerSpanResult>();

        int maxChunk = Math.Max(200, Capabilities.MaxCharsPerChunk);
        if (request.Text.Length <= maxChunk)
            return await ExtractChunkAsync(request.Text, ct);

        int overlap = Math.Clamp(Capabilities.OverlapChars, 0, maxChunk / 3);
        int step = Math.Max(1, maxChunk - overlap);
        var merged = new List<NerSpanResult>();

        for (int start = 0; start < request.Text.Length; start += step)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(maxChunk, request.Text.Length - start);
            var slice = request.Text.Substring(start, len);
            var localSpans = await ExtractChunkAsync(slice, ct);
            foreach (var sp in localSpans)
            {
                merged.Add(sp with
                {
                    StartOffset = start + sp.StartOffset,
                    EndOffset = start + sp.EndOffset
                });
            }
            if (start + len >= request.Text.Length) break;
        }

        return DeduplicateOverlappingSpans(merged);
    }

    private static IReadOnlyList<NerSpanResult> DeduplicateOverlappingSpans(List<NerSpanResult> spans)
    {
        if (spans.Count <= 1) return spans;
        var sorted = spans
            .OrderBy(s => s.StartOffset)
            .ThenByDescending(s => s.Confidence)
            .ThenByDescending(s => s.EndOffset - s.StartOffset)
            .ToList();

        var result = new List<NerSpanResult>(sorted.Count);
        int lastEnd = -1;
        foreach (var s in sorted)
        {
            if (s.StartOffset < lastEnd) continue;
            result.Add(s);
            lastEnd = s.EndOffset;
        }
        return result;
    }
}
