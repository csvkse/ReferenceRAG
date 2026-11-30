using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Infrastructure.Features.Graph.Curation;

public interface ICurationStore
{
    Task<IReadOnlyList<CurationRuleGroup>> GetGroupsAsync(CancellationToken ct = default);
    Task<CurationRuleGroup> UpsertGroupAsync(CurationRuleGroup group, CancellationToken ct = default);
    Task<bool> DeleteGroupAsync(string groupId, CancellationToken ct = default);

    Task<IReadOnlyList<CurationRuleItem>> GetRulesAsync(string? groupId = null, CancellationToken ct = default);
    Task<CurationRuleItem> UpsertRuleAsync(CurationRuleItem rule, CancellationToken ct = default);
    Task<int> UpsertRulesBatchAsync(IEnumerable<CurationRuleItem> rules, CancellationToken ct = default);
    Task<int> DeleteRulesBatchAsync(IEnumerable<string> ruleIds, CancellationToken ct = default);
    Task<int> MoveRulesToGroupAsync(IEnumerable<string> ruleIds, string targetGroupId, CancellationToken ct = default);

    Task<IReadOnlyList<CurationGroupBinding>> GetBindingsAsync(string? groupId = null, CancellationToken ct = default);
    Task ReplaceGroupBindingsAsync(string groupId, IEnumerable<CurationGroupBinding> bindings, CancellationToken ct = default);

    Task<IReadOnlyList<NerChannelProviderBinding>> GetChannelProvidersAsync(CancellationToken ct = default);
    Task<NerChannelProviderBinding> UpsertChannelProviderAsync(NerChannelProviderBinding binding, CancellationToken ct = default);
    Task<bool> DeleteChannelProviderAsync(string id, CancellationToken ct = default);
}

/// <summary>
/// 规则编译快照缓存（享元模式 Flyweight + 单飞模式 Single-Flight）：
/// - 若目标文档没有任何文档级绑定，直接复用 (channel, kbId, "*", providerId) 库级快照，避免内存膨胀；
/// - 使用 SemaphoreSlim 防止并发冷启动或缓存失效瞬间重复编译。
/// </summary>
public sealed class CompiledRuleCache
{
    private readonly ICurationStore _store;
    private readonly ICurationConflictStrategy _conflictStrategy;
    private readonly ConcurrentDictionary<string, CompiledCurationRuleSet> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _compileGate = new(1, 1);

    private IReadOnlyList<CurationRuleGroup>? _groups;
    private IReadOnlyList<CurationRuleItem>? _rules;
    private IReadOnlyList<CurationGroupBinding>? _bindings;
    private HashSet<string>? _docsWithExplicitBindings;

    public CompiledRuleCache(ICurationStore store, ICurationConflictStrategy? conflictStrategy = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _conflictStrategy = conflictStrategy ?? new SpecificityConflictStrategy();
    }

    public void Invalidate(string? kbId = null)
    {
        _groups = null;
        _rules = null;
        _bindings = null;
        _docsWithExplicitBindings = null;
        if (string.IsNullOrWhiteSpace(kbId))
        {
            _cache.Clear();
            return;
        }
        var marker = $"|{kbId.Trim()}|";
        foreach (var k in _cache.Keys)
        {
            if (k.Contains(marker, StringComparison.OrdinalIgnoreCase) || k.Contains("|*|", StringComparison.Ordinal))
                _cache.TryRemove(k, out _);
        }
    }

    public async Task<CompiledCurationRuleSet> GetCompiledAsync(
        string channel,
        string? kbId = null,
        string? documentId = null,
        string? providerId = null,
        CancellationToken ct = default)
    {
        var normChannel = string.IsNullOrWhiteSpace(channel) ? CurationChannel.Graph : channel.Trim().ToLowerInvariant();
        var normKb = string.IsNullOrWhiteSpace(kbId) ? "*" : kbId.Trim();
        var normDoc = string.IsNullOrWhiteSpace(documentId) ? "*" : SpecificityConflictStrategy.NormalizeDocId(documentId);
        var normProvider = string.IsNullOrWhiteSpace(providerId) ? "jieba" : providerId.Trim().ToLowerInvariant();

        // 快速路径：若已有快照加载，先查享元归一化键
        if (_docsWithExplicitBindings != null && normDoc != "*" && !_docsWithExplicitBindings.Contains(normDoc))
            normDoc = "*";

        var key = $"{normChannel}|{normKb}|{normDoc}|{normProvider}";
        if (_cache.TryGetValue(key, out var hit))
            return hit;

        await _compileGate.WaitAsync(ct);
        try
        {
            if (_groups == null || _rules == null || _bindings == null || _docsWithExplicitBindings == null)
            {
                _groups = await _store.GetGroupsAsync(ct);
                _rules = await _store.GetRulesAsync(null, ct);
                _bindings = await _store.GetBindingsAsync(null, ct);
                _docsWithExplicitBindings = _bindings
                    .Where(b => string.Equals(b.ScopeType, CurationScopeType.Document, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(b.DocumentId))
                    .Select(b => SpecificityConflictStrategy.NormalizeDocId(b.DocumentId!))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            if (normDoc != "*" && !_docsWithExplicitBindings.Contains(normDoc))
                normDoc = "*";

            key = $"{normChannel}|{normKb}|{normDoc}|{normProvider}";
            if (_cache.TryGetValue(key, out hit))
                return hit;

            var compiled = _conflictStrategy.Compile(
                normChannel, normKb, normDoc, normProvider,
                _groups, _rules, _bindings);
            _cache[key] = compiled;
            return compiled;
        }
        finally
        {
            _compileGate.Release();
        }
    }
}
