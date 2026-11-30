using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ReferenceRAG.Infrastructure.Features.Graph.Curation;

/// <summary>
/// 冲突消解策略接口（Strategy Pattern）：
/// 统一处理 Global / KB / Document 三级作用域特化、同层 Group.Priority + Rule.Salience 裁决、
/// Cannot-Link (no_merge) 硬性否决以及 Alias 有向无环图路径压缩。
/// </summary>
public interface ICurationConflictStrategy
{
    CompiledCurationRuleSet Compile(
        string channel,
        string? kbId,
        string? documentId,
        string? providerId,
        IReadOnlyList<CurationRuleGroup> groups,
        IReadOnlyList<CurationRuleItem> rules,
        IReadOnlyList<CurationGroupBinding> bindings);
}

public sealed class SpecificityConflictStrategy : ICurationConflictStrategy
{
    private sealed record CandidateRule(
        CurationRuleGroup Group,
        CurationRuleItem Rule,
        string ScopeType,
        int ScopeRank);

    public CompiledCurationRuleSet Compile(
        string channel,
        string? kbId,
        string? documentId,
        string? providerId,
        IReadOnlyList<CurationRuleGroup> groups,
        IReadOnlyList<CurationRuleItem> rules,
        IReadOnlyList<CurationGroupBinding> bindings)
    {
        var normChannel = string.IsNullOrWhiteSpace(channel) ? CurationChannel.Graph : channel.Trim().ToLowerInvariant();
        var normKb = string.IsNullOrWhiteSpace(kbId) ? "*" : kbId.Trim();
        var normDoc = string.IsNullOrWhiteSpace(documentId) ? "*" : NormalizeDocId(documentId);
        var normProvider = string.IsNullOrWhiteSpace(providerId) ? "jieba" : providerId.Trim().ToLowerInvariant();

        var groupMap = groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
        var bindingsByGroup = bindings.GroupBy(b => b.GroupId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var diagnostics = new List<CurationRuleEvaluationDiagnostic>();
        var candidates = new List<CandidateRule>();

        foreach (var rule in rules)
        {
            if (!groupMap.TryGetValue(rule.GroupId, out var group)) continue;

            if (!group.IsEnabled || !rule.IsEnabled ||
                string.Equals(rule.Status, CurationRuleRuntimeStatus.Disabled, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    rule.Id, group.Id, group.Name, rule.RuleType, rule.Pattern,
                    CurationScopeType.Global, CurationRuleRuntimeStatus.Disabled, "分组或规则已停用"));
                continue;
            }

            if (!MatchesChannel(group.Channels, rule.Channels, normChannel)) continue;
            if (!MatchesProvider(group.TargetProviders, rule.TargetProviders, normProvider)) continue;

            var matchedScope = ResolveHighestMatchedScope(
                bindingsByGroup.GetValueOrDefault(group.Id), normKb, normDoc);
            if (matchedScope == null) continue;

            candidates.Add(new CandidateRule(group, rule, matchedScope.Value.ScopeType, matchedScope.Value.Rank));
        }

        // 1. 优先收集 Cannot-Link (no_merge) 硬性边界
        var noMergePairs = new HashSet<(string A, string B)>();
        foreach (var c in candidates.Where(x => x.Rule.RuleType.Equals(CurationRuleType.NoMerge, StringComparison.OrdinalIgnoreCase)))
        {
            var a = c.Rule.Pattern?.Trim();
            var b = c.Rule.CanonicalName?.Trim();
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            {
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, c.Rule.Pattern,
                    c.ScopeType, CurationRuleRuntimeStatus.ConflictBlocked, "no_merge 缺少对比实体"));
                continue;
            }
            noMergePairs.Add(OrderPair(a, b));
            diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, $"{a} != {b}",
                c.ScopeType, CurationRuleRuntimeStatus.Active, null));
        }

        // 按 Specificity -> Group.Priority -> Rule.Salience -> UpdatedAt 降序排列
        var ordered = candidates
            .Where(x => !x.Rule.RuleType.Equals(CurationRuleType.NoMerge, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.ScopeRank)
            .ThenByDescending(x => x.Group.Priority)
            .ThenByDescending(x => x.Rule.Salience)
            .ThenByDescending(x => x.Rule.UpdatedAt, StringComparer.Ordinal)
            .ToList();

        // 2. 处理互斥词条裁决：stopword vs whitelist / no_split
        var decidedPolarity = new Dictionary<string, CandidateRule>(StringComparer.OrdinalIgnoreCase);
        var stopwords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var whitelist = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var noSplitTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawAliases = new Dictionary<string, CandidateRule>(StringComparer.OrdinalIgnoreCase);
        var typeOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var typeOverrideOwners = new Dictionary<string, CandidateRule>(StringComparer.OrdinalIgnoreCase);
        var forceSplits = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var forceSplitOwners = new Dictionary<string, CandidateRule>(StringComparer.OrdinalIgnoreCase);
        var affixTrims = new List<(string EntityType, string Affix, bool IsPrefix)>();

        foreach (var c in ordered)
        {
            var rt = c.Rule.RuleType.ToLowerInvariant();
            var pattern = c.Rule.Pattern?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(pattern)) continue;

            if (rt is CurationRuleType.Stopword or CurationRuleType.Whitelist)
            {
                if (decidedPolarity.TryGetValue(pattern, out var winner))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.Shadowed,
                        $"被高优先级规则 [{winner.Group.Name}/{winner.Rule.RuleType}] 覆盖"));
                    continue;
                }
                decidedPolarity[pattern] = c;
                if (rt == CurationRuleType.Stopword)
                    stopwords.Add(pattern);
                else
                    whitelist[pattern] = string.IsNullOrWhiteSpace(c.Rule.EntityType) ? "term" : c.Rule.EntityType.Trim().ToLowerInvariant();

                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                    c.ScopeType, CurationRuleRuntimeStatus.Active, null));
            }
            else if (rt == CurationRuleType.NoSplit)
            {
                // 若该词已被更高优先级的 stopword 屏蔽，则标为 Shadowed
                if (decidedPolarity.TryGetValue(pattern, out var w) && w.Rule.RuleType.Equals(CurationRuleType.Stopword, StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.Shadowed, $"已被停用词规则 [{w.Group.Name}] 覆盖"));
                    continue;
                }
                if (forceSplitOwners.TryGetValue(pattern, out var fsOwner))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.Shadowed, $"与强制拆分 [{fsOwner.Group.Name}] 冲突被覆盖"));
                    continue;
                }
                noSplitTerms.Add(pattern);
                if (!string.IsNullOrWhiteSpace(c.Rule.EntityType) && !whitelist.ContainsKey(pattern))
                    whitelist[pattern] = c.Rule.EntityType.Trim().ToLowerInvariant();
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                    c.ScopeType, CurationRuleRuntimeStatus.Active, null));
            }
            else if (rt == CurationRuleType.ForceSplit)
            {
                if (noSplitTerms.Contains(pattern))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.Shadowed, "被更高优先级 no_split 规则覆盖"));
                    continue;
                }
                var parts = (c.Rule.CanonicalName ?? string.Empty)
                    .Split(new[] { ',', '+', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length < 2)
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.ConflictBlocked, "force_split 拆分目标少于 2 项"));
                    continue;
                }
                if (!forceSplitOwners.ContainsKey(pattern))
                {
                    forceSplitOwners[pattern] = c;
                    forceSplits[pattern] = parts;
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.Active, null));
                }
            }
            else if (rt == CurationRuleType.Alias)
            {
                var target = c.Rule.CanonicalName?.Trim();
                if (string.IsNullOrWhiteSpace(target) || string.Equals(pattern, target, StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.ConflictBlocked, "无效别名目标"));
                    continue;
                }
                if (noMergePairs.Contains(OrderPair(pattern, target)))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, $"{pattern} -> {target}",
                        c.ScopeType, CurationRuleRuntimeStatus.ConflictBlocked, "命中 no_merge (Cannot-Link) 硬性防合并约束"));
                    continue;
                }
                if (rawAliases.TryGetValue(pattern, out var prevAlias))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, $"{pattern} -> {target}",
                        c.ScopeType, CurationRuleRuntimeStatus.Shadowed, $"已被 [{prevAlias.Group.Name}] 别名映射覆盖"));
                    continue;
                }
                rawAliases[pattern] = c;
            }
            else if (rt == CurationRuleType.TypeFix)
            {
                var targetType = c.Rule.EntityType?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(targetType)) continue;
                if (typeOverrideOwners.TryGetValue(pattern, out var prevType))
                {
                    diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                        c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                        c.ScopeType, CurationRuleRuntimeStatus.Shadowed, $"已被 [{prevType.Group.Name}] 类型修正覆盖"));
                    continue;
                }
                typeOverrideOwners[pattern] = c;
                typeOverrides[pattern] = targetType;
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                    c.ScopeType, CurationRuleRuntimeStatus.Active, null));
            }
            else if (rt == CurationRuleType.AffixTrim)
            {
                var eType = string.IsNullOrWhiteSpace(c.Rule.EntityType) ? "person" : c.Rule.EntityType.Trim().ToLowerInvariant();
                var isPrefix = string.Equals(c.Rule.CanonicalName, "prefix", StringComparison.OrdinalIgnoreCase);
                affixTrims.Add((eType, pattern, isPrefix));
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    c.Rule.Id, c.Group.Id, c.Group.Name, c.Rule.RuleType, pattern,
                    c.ScopeType, CurationRuleRuntimeStatus.Active, null));
            }
        }

        // 3. 别名 DAG 路径压缩与环路检测 + Cannot-Link 传递守卫
        var resolvedAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in rawAliases)
        {
            var start = kv.Key;
            var owner = kv.Value;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start };
            var cur = owner.Rule.CanonicalName!.Trim();
            bool blocked = false;
            string? blockReason = null;

            while (rawAliases.TryGetValue(cur, out var nextOwner))
            {
                var next = nextOwner.Rule.CanonicalName!.Trim();
                if (!visited.Add(cur))
                {
                    blocked = true;
                    blockReason = $"检测到别名环形依赖 ({string.Join(" -> ", visited)} -> {cur})";
                    break;
                }
                if (noMergePairs.Contains(OrderPair(start, next)))
                {
                    blocked = true;
                    blockReason = $"传递合并 ({start} -> {next}) 违反 no_merge 约束";
                    break;
                }
                cur = next;
            }

            if (blocked)
            {
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    owner.Rule.Id, owner.Group.Id, owner.Group.Name, owner.Rule.RuleType,
                    $"{start} -> {owner.Rule.CanonicalName}", owner.ScopeType,
                    CurationRuleRuntimeStatus.ConflictBlocked, blockReason));
            }
            else
            {
                resolvedAliases[start] = cur;
                diagnostics.Add(new CurationRuleEvaluationDiagnostic(
                    owner.Rule.Id, owner.Group.Id, owner.Group.Name, owner.Rule.RuleType,
                    $"{start} -> {cur}", owner.ScopeType,
                    CurationRuleRuntimeStatus.Active, null));
            }
        }

        // 4. 构建双向等价簇（供 FTS5 查询端双向召回）
        var clusters = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in resolvedAliases)
        {
            if (!clusters.TryGetValue(kv.Value, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { kv.Value };
                clusters[kv.Value] = set;
            }
            set.Add(kv.Key);
        }
        var equivalenceClusters = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var clusterSet in clusters.Values)
        {
            var list = clusterSet.ToList();
            foreach (var member in list)
            {
                equivalenceClusters[member] = list;
            }
        }

        var digest = ComputeDigest(normChannel, normKb, normDoc, normProvider, stopwords, whitelist, resolvedAliases, typeOverrides, noSplitTerms, noMergePairs, forceSplits);
        return new CompiledCurationRuleSet(
            normChannel, normKb, normDoc, normProvider, digest,
            stopwords, whitelist, resolvedAliases, equivalenceClusters,
            typeOverrides, noSplitTerms, noMergePairs, forceSplits, affixTrims, diagnostics);
    }

    private static bool MatchesChannel(IReadOnlyList<string> groupChannels, IReadOnlyList<string> ruleChannels, string targetChannel)
    {
        var gSet = groupChannels is { Count: > 0 } ? groupChannels : CurationChannel.All;
        if (!gSet.Any(c => string.Equals(c, targetChannel, StringComparison.OrdinalIgnoreCase) || c == "*"))
            return false;

        if (ruleChannels is not { Count: > 0 } || ruleChannels.Any(c => string.Equals(c, "inherit", StringComparison.OrdinalIgnoreCase) || c == "*"))
            return true;

        return ruleChannels.Any(c => string.Equals(c, targetChannel, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesProvider(IReadOnlyList<string> groupProviders, IReadOnlyList<string> ruleProviders, string targetProvider)
    {
        bool groupAll = groupProviders is not { Count: > 0 } || groupProviders.Any(p => p.Equals("all", StringComparison.OrdinalIgnoreCase) || p == "*");
        if (!groupAll && !groupProviders.Any(p => p.Equals(targetProvider, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (ruleProviders is not { Count: > 0 } || ruleProviders.Any(p => p.Equals("inherit", StringComparison.OrdinalIgnoreCase) || p.Equals("all", StringComparison.OrdinalIgnoreCase) || p == "*"))
            return true;

        return ruleProviders.Any(p => p.Equals(targetProvider, StringComparison.OrdinalIgnoreCase));
    }

    private static (string ScopeType, int Rank)? ResolveHighestMatchedScope(
        List<CurationGroupBinding>? groupBindings, string normKb, string normDoc)
    {
        if (groupBindings == null || groupBindings.Count == 0) return null;
        (string ScopeType, int Rank)? best = null;
        foreach (var b in groupBindings)
        {
            if (string.Equals(b.ScopeType, CurationScopeType.Document, StringComparison.OrdinalIgnoreCase))
            {
                if (normDoc != "*" &&
                    NormalizeDocId(b.DocumentId ?? string.Empty).Equals(normDoc, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(b.KbId) || normKb == "*" || b.KbId.Equals(normKb, StringComparison.OrdinalIgnoreCase)))
                {
                    return (CurationScopeType.Document, 300);
                }
            }
            else if (string.Equals(b.ScopeType, CurationScopeType.KnowledgeBase, StringComparison.OrdinalIgnoreCase))
            {
                if (normKb != "*" && string.Equals(b.KbId, normKb, StringComparison.OrdinalIgnoreCase))
                {
                    if (best == null || best.Value.Rank < 200)
                        best = (CurationScopeType.KnowledgeBase, 200);
                }
            }
            else if (string.Equals(b.ScopeType, CurationScopeType.Global, StringComparison.OrdinalIgnoreCase))
            {
                best ??= (CurationScopeType.Global, 100);
            }
        }
        return best;
    }

    public static string NormalizeDocId(string path) => path.Replace('\\', '/').TrimStart('/');

    private static (string A, string B) OrderPair(string a, string b)
    {
        var na = a.Trim().ToLowerInvariant();
        var nb = b.Trim().ToLowerInvariant();
        return string.CompareOrdinal(na, nb) <= 0 ? (na, nb) : (nb, na);
    }

    private static string ComputeDigest(
        string channel, string kbId, string docId, string providerId,
        HashSet<string> stopwords, Dictionary<string, string> whitelist,
        Dictionary<string, string> aliases, Dictionary<string, string> typeOverrides,
        HashSet<string> noSplit, HashSet<(string A, string B)> noMerge,
        Dictionary<string, IReadOnlyList<string>> forceSplits)
    {
        var sb = new StringBuilder();
        sb.Append(channel).Append('|').Append(kbId).Append('|').Append(docId).Append('|').Append(providerId);
        foreach (var s in stopwords.OrderBy(x => x, StringComparer.Ordinal)) sb.Append(";S:").Append(s);
        foreach (var w in whitelist.OrderBy(x => x.Key, StringComparer.Ordinal)) sb.Append(";W:").Append(w.Key).Append('=').Append(w.Value);
        foreach (var a in aliases.OrderBy(x => x.Key, StringComparer.Ordinal)) sb.Append(";A:").Append(a.Key).Append('>').Append(a.Value);
        foreach (var t in typeOverrides.OrderBy(x => x.Key, StringComparer.Ordinal)) sb.Append(";T:").Append(t.Key).Append('=').Append(t.Value);
        foreach (var n in noSplit.OrderBy(x => x, StringComparer.Ordinal)) sb.Append(";N:").Append(n);
        foreach (var m in noMerge.OrderBy(x => x.A, StringComparer.Ordinal)) sb.Append(";M:").Append(m.A).Append('!').Append(m.B);
        foreach (var f in forceSplits.OrderBy(x => x.Key, StringComparer.Ordinal)) sb.Append(";F:").Append(f.Key);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
