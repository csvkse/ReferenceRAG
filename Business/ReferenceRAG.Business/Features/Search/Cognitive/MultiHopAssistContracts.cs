using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Infrastructure.Features.Cognitive;

namespace ReferenceRAG.Business.Features.Search.Cognitive;

public sealed record Hop0GateContext(
    string Query,
    IReadOnlyList<RecallItem> TopCandidates,
    double HighConfidenceThreshold = 0.65,
    double LowConfidenceThreshold = 0.35);

public sealed record Hop0GateDecision(
    bool ShouldExpandHop1,
    double MaxConfidence,
    string Decision, // "noop" | "early_stop" | "expand_hop1" | "fallback" | "circuit_open"
    string? Reason = null);

public sealed record BridgeTermCandidate(string Term, double Probability);

/// <summary>
/// 多跳词法辅助决策策略接口（策略 + 适配器模式，彻底解耦检索主链路与具体模型/服务）。
/// </summary>
public interface IMultiHopAssistStrategy
{
    string Name { get; }
    bool IsAvailable { get; }

    Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct = default);

    Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query,
        IReadOnlyList<string> candidates,
        int topN,
        CancellationToken ct = default);
}

/// <summary>
/// 多跳词法辅助策略工厂（按配置或请求级参数解析适配器，内置按 Provider 隔离的熔断保护）。
/// </summary>
public interface IMultiHopAssistStrategyFactory
{
    IMultiHopAssistStrategy Resolve(string? requestedProvider = null);
    bool IsCircuitOpen(string provider, out string? reason);
    void RecordFailure(string provider, Exception ex);
    void RecordSuccess(string provider);
}

/// <summary>
/// 默认空实现：关闭多跳辅助时零开销直通。
/// </summary>
public sealed class NoOpMultiHopAssistStrategy : IMultiHopAssistStrategy
{
    public static readonly NoOpMultiHopAssistStrategy Instance = new();
    public string Name => "none";
    public bool IsAvailable => true;

    public Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct = default)
        => Task.FromResult(new Hop0GateDecision(false, 1.0, "noop"));

    public Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<BridgeTermCandidate>>(Array.Empty<BridgeTermCandidate>());
}

/// <summary>
/// 纯本地统计启发式适配器（零外部网络开销）：依据 Hop 0 候选数量与首尾分差决定是否扩跳。
/// </summary>
public sealed class StatisticalMultiHopAssistStrategy : IMultiHopAssistStrategy
{
    public string Name => "statistical";
    public bool IsAvailable => true;

    public Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct = default)
    {
        if (ctx.TopCandidates.Count == 0)
            return Task.FromResult(new Hop0GateDecision(true, 0.0, "expand_hop1", "no_hop0_candidates"));

        var topScore = ctx.TopCandidates[0].Score;
        if (ctx.TopCandidates.Count >= 3 && topScore > 0)
        {
            var thirdScore = ctx.TopCandidates[2].Score;
            var margin = (topScore - thirdScore) / Math.Max(Math.Abs(topScore), 1e-6);
            if (margin >= 0.25)
                return Task.FromResult(new Hop0GateDecision(false, Math.Min(1.0, 0.65 + margin), "early_stop", "strong_bm25_margin"));
        }

        return Task.FromResult(new Hop0GateDecision(true, 0.40, "expand_hop1", "weak_bm25_margin"));
    }

    public Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct = default)
    {
        var picked = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, topN))
            .Select((t, idx) => new BridgeTermCandidate(t, Math.Max(0.1, 0.8 - idx * 0.1)))
            .ToArray();
        return Task.FromResult<IReadOnlyList<BridgeTermCandidate>>(picked);
    }
}

/// <summary>
/// TypeSafe AI JEV (System One) 多跳词法适配器：复用现有 ISystemOneClient 实现 Hop 0 证据充分度判定与 Hop 1 桥接词剪枝。
/// </summary>
public sealed class JevMultiHopAssistAdapter : IMultiHopAssistStrategy
{
    private readonly Func<ISystemOneClient?> _clientFactory;
    private readonly ILogger<JevMultiHopAssistAdapter>? _logger;

    public string Name => "jev";
    public bool IsAvailable
    {
        get
        {
            try { return _clientFactory()?.IsConfigured == true; }
            catch { return false; }
        }
    }

    public JevMultiHopAssistAdapter(
        Func<ISystemOneClient?> clientFactory,
        ILogger<JevMultiHopAssistAdapter>? logger = null)
    {
        _clientFactory = clientFactory;
        _logger = logger;
    }

    public async Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct = default)
    {
        var client = _clientFactory();
        if (client == null || !client.IsConfigured)
            return new Hop0GateDecision(false, 0.0, "fallback", "jev_not_configured");

        if (ctx.TopCandidates.Count == 0)
            return new Hop0GateDecision(true, 0.0, "expand_hop1", "no_hop0_candidates");

        var evalItems = ctx.TopCandidates.Take(3).ToList();
        var state = $"用户问题: {ctx.Query}\n\n" + string.Join("\n\n", evalItems.Select((item, i) =>
        {
            var snippet = item.Text.Length > 260 ? item.Text[..260] : item.Text;
            return $"[候选{i + 1}] {snippet}";
        }));

        var questions = new Dictionary<string, SystemOneQuestion>
        {
            ["evidence_sufficient"] = SystemOneQuestion.Noul(
                "以上候选片段中是否已经包含能够直接回答用户问题的核心证据？")
        };

        var resp = await client.EvaluateAsync(state, questions, ct);
        var noul = resp?.Answers?.TryGetValue("evidence_sufficient", out var ans) == true
            ? (ans.Noul ?? 0.5)
            : 0.5;

        if (noul >= ctx.HighConfidenceThreshold)
            return new Hop0GateDecision(false, noul, "early_stop", $"jev_noul={noul:F2}");

        return new Hop0GateDecision(true, noul, "expand_hop1", $"jev_noul={noul:F2}");
    }

    public async Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct = default)
    {
        var distinct = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
        if (distinct.Count == 0) return Array.Empty<BridgeTermCandidate>();

        var client = _clientFactory();
        if (client == null || !client.IsConfigured)
            return distinct.Take(topN).Select(t => new BridgeTermCandidate(t, 0.5)).ToArray();

        try
        {
            var state = $"用户问题: {query}\n候选扩展词: {string.Join(", ", distinct)}";
            var questions = new Dictionary<string, SystemOneQuestion>
            {
                ["best_bridge"] = SystemOneQuestion.Choice(
                    "哪个候选扩展词最有助于补充检索与用户问题直接相关的核心原文？",
                    distinct.ToDictionary(t => t, t => t))
            };
            var resp = await client.EvaluateAsync(state, questions, ct);
            if (resp?.Answers?.TryGetValue("best_bridge", out var ans) == true && ans.Probabilities is { Count: > 0 })
            {
                return ans.Probabilities
                    .OrderByDescending(kv => kv.Value)
                    .Take(Math.Max(1, topN))
                    .Select(kv => new BridgeTermCandidate(kv.Key, kv.Value))
                    .ToArray();
            }
            if (resp?.Answers?.TryGetValue("best_bridge", out var ans2) == true && !string.IsNullOrWhiteSpace(ans2.Choice))
            {
                return new[] { new BridgeTermCandidate(ans2.Choice, ans2.Confidence ?? 0.7) };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "[JevMultiHopAssistAdapter] 桥接词剪枝异常，回退默认顺序");
        }

        return distinct.Take(Math.Max(1, topN)).Select(t => new BridgeTermCandidate(t, 0.5)).ToArray();
    }
}

/// <summary>
/// Cross-Encoder 重排模型适配器：复用现有 IRerankService 做 Hop 0 充分度判定与 Hop 1 桥接词排序。
/// </summary>
public sealed class CrossEncoderMultiHopAssistAdapter : IMultiHopAssistStrategy
{
    private readonly Func<IRerankService?> _rerankFactory;
    private readonly ILogger<CrossEncoderMultiHopAssistAdapter>? _logger;

    public string Name => "cross_encoder";
    public bool IsAvailable => _rerankFactory() != null;

    public CrossEncoderMultiHopAssistAdapter(
        Func<IRerankService?> rerankFactory,
        ILogger<CrossEncoderMultiHopAssistAdapter>? logger = null)
    {
        _rerankFactory = rerankFactory;
        _logger = logger;
    }

    public async Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct = default)
    {
        var rerank = _rerankFactory();
        if (rerank == null)
            return new Hop0GateDecision(false, 0.0, "fallback", "rerank_not_configured");
        if (ctx.TopCandidates.Count == 0)
            return new Hop0GateDecision(true, 0.0, "expand_hop1", "no_hop0_candidates");

        var texts = ctx.TopCandidates.Take(3).Select(c => c.Text.Length > 300 ? c.Text[..300] : c.Text).ToList();
        var res = await rerank.RerankBatchAsync(ctx.Query, texts, ct);
        if (res.Degraded || res.Documents.Count == 0)
            return new Hop0GateDecision(false, 0.0, "fallback", res.DegradationReason ?? "rerank_degraded");

        var maxScore = res.Documents.Max(d => d.RelevanceScore ?? 0.0);
        if (maxScore >= ctx.HighConfidenceThreshold)
            return new Hop0GateDecision(false, maxScore, "early_stop", $"ce_score={maxScore:F2}");
        return new Hop0GateDecision(true, maxScore, "expand_hop1", $"ce_score={maxScore:F2}");
    }

    public async Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct = default)
    {
        var distinct = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
        if (distinct.Count == 0) return Array.Empty<BridgeTermCandidate>();

        var rerank = _rerankFactory();
        if (rerank == null) return distinct.Take(topN).Select(t => new BridgeTermCandidate(t, 0.5)).ToArray();

        try
        {
            var res = await rerank.RerankBatchAsync(query, distinct, ct);
            if (!res.Degraded && res.Documents.Count > 0)
            {
                return res.Documents
                    .Where(d => d.Index >= 0 && d.Index < distinct.Count)
                    .OrderByDescending(d => d.RelevanceScore ?? 0.0)
                    .Take(Math.Max(1, topN))
                    .Select(d => new BridgeTermCandidate(distinct[d.Index], d.RelevanceScore ?? 0.5))
                    .ToArray();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "[CrossEncoderMultiHopAssistAdapter] 桥接词重排异常，回退默认顺序");
        }
        return distinct.Take(Math.Max(1, topN)).Select(t => new BridgeTermCandidate(t, 0.5)).ToArray();
    }
}

/// <summary>
/// 轻量 OpenAI 兼容小模型适配器：基于问题直接生成古文/同义扩展词，突破零字面重合瓶颈。
/// </summary>
public sealed class SmallLlmMultiHopAssistAdapter : IMultiHopAssistStrategy
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly Func<(string BaseUrl, string ApiKey, string Model)?> _endpointFactory;
    private readonly ILogger<SmallLlmMultiHopAssistAdapter>? _logger;

    public string Name => "llm_small";
    public bool IsAvailable
    {
        get
        {
            var ep = _endpointFactory();
            return ep != null && !string.IsNullOrWhiteSpace(ep.Value.BaseUrl) && !string.IsNullOrWhiteSpace(ep.Value.ApiKey);
        }
    }

    public SmallLlmMultiHopAssistAdapter(
        Func<(string BaseUrl, string ApiKey, string Model)?> endpointFactory,
        ILogger<SmallLlmMultiHopAssistAdapter>? logger = null)
    {
        _endpointFactory = endpointFactory;
        _logger = logger;
    }

    public Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct = default)
    {
        // 小模型适配器直接在 Hop 1 做同义词/概念词扩展，Hop 0 仅在无强词法命中时放行
        if (ctx.TopCandidates.Count == 0)
            return Task.FromResult(new Hop0GateDecision(true, 0.0, "expand_hop1", "no_hop0_candidates"));
        return Task.FromResult(new Hop0GateDecision(true, 0.45, "expand_hop1", "llm_query_expansion"));
    }

    public async Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct = default)
    {
        var ep = _endpointFactory();
        if (ep == null || string.IsNullOrWhiteSpace(ep.Value.ApiKey))
            return candidates.Take(topN).Select(t => new BridgeTermCandidate(t, 0.5)).ToArray();

        try
        {
            var url = ep.Value.BaseUrl.TrimEnd('/') + "/chat/completions";
            var payload = JsonSerializer.Serialize(new
            {
                model = ep.Value.Model,
                temperature = 0.1,
                max_tokens = 48,
                messages = new[]
                {
                    new { role = "system", content = "你是检索扩展助手。根据用户问题，输出2-3个最可能出现在中文典籍或技术原文中的核心同义词/古文术语/专有名词，用空格分隔，只输出词语本身，不要解释。" },
                    new { role = "user", content = query }
                }
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.Value.ApiKey);
            using var resp = await SharedHttp.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
                var terms = content.Split(new[] { ' ', '，', ',', '、', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(t => t.Length >= 2 && t.Length <= 10)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(Math.Max(1, topN + 1))
                    .Select((t, i) => new BridgeTermCandidate(t, Math.Max(0.2, 0.9 - i * 0.1)))
                    .ToArray();
                if (terms.Length > 0) return terms;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "[SmallLlmMultiHopAssistAdapter] 小模型扩展异常，回退默认顺序");
        }
        return candidates.Take(Math.Max(1, topN)).Select(t => new BridgeTermCandidate(t, 0.5)).ToArray();
    }
}

/// <summary>
/// 默认策略工厂：集中管理适配器注册与按 Provider 隔离的熔断冷却。
/// </summary>
public sealed class MultiHopAssistStrategyFactory : IMultiHopAssistStrategyFactory
{
    private readonly Dictionary<string, IMultiHopAssistStrategy> _strategies;
    private static readonly ConcurrentDictionary<string, (DateTimeOffset OpenUntilUtc, string Reason)> _breakers =
        new(StringComparer.OrdinalIgnoreCase);

    public MultiHopAssistStrategyFactory(IEnumerable<IMultiHopAssistStrategy> strategies)
    {
        _strategies = new Dictionary<string, IMultiHopAssistStrategy>(StringComparer.OrdinalIgnoreCase)
        {
            ["none"] = NoOpMultiHopAssistStrategy.Instance
        };
        foreach (var s in strategies)
        {
            _strategies[s.Name] = s;
        }
    }

    public IMultiHopAssistStrategy Resolve(string? requestedProvider = null)
    {
        var key = string.IsNullOrWhiteSpace(requestedProvider) ? "none" : requestedProvider.Trim().ToLowerInvariant();
        if (key == "none") return NoOpMultiHopAssistStrategy.Instance;
        if (IsCircuitOpen(key, out _)) return NoOpMultiHopAssistStrategy.Instance;
        if (_strategies.TryGetValue(key, out var strategy) && strategy.IsAvailable)
            return strategy;
        return NoOpMultiHopAssistStrategy.Instance;
    }

    public bool IsCircuitOpen(string provider, out string? reason)
    {
        reason = null;
        if (_breakers.TryGetValue(provider, out var cb))
        {
            if (DateTimeOffset.UtcNow < cb.OpenUntilUtc)
            {
                reason = cb.Reason;
                return true;
            }
            _breakers.TryRemove(provider, out _);
        }
        return false;
    }

    public void RecordFailure(string provider, Exception ex)
    {
        var msg = ex.Message ?? ex.GetType().Name;
        var isHard = msg.Contains("401", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("403", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("451", StringComparison.OrdinalIgnoreCase);
        var cooldown = isHard ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(60);
        _breakers[provider] = (DateTimeOffset.UtcNow.Add(cooldown), msg);
    }

    public void RecordSuccess(string provider)
    {
        _breakers.TryRemove(provider, out _);
    }
}
