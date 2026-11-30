using System;
using System.Collections.Generic;

namespace ReferenceRAG.Infrastructure.Features.Graph.Curation;

public static class CurationRuleType
{
    public const string Stopword = "stopword";
    public const string Whitelist = "whitelist";
    public const string Alias = "alias";
    public const string TypeFix = "type_fix";
    public const string NoSplit = "no_split";
    public const string NoMerge = "no_merge";
    public const string ForceSplit = "force_split";
    public const string AffixTrim = "affix_trim";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Stopword, Whitelist, Alias, TypeFix, NoSplit, NoMerge, ForceSplit, AffixTrim
    };

    public static string[] DefaultChannelsFor(string ruleType) => ruleType.ToLowerInvariant() switch
    {
        Stopword or TypeFix or NoMerge or AffixTrim => new[] { CurationChannel.Graph, CurationChannel.Reader, CurationChannel.Query },
        _ => new[] { CurationChannel.Fts, CurationChannel.Graph, CurationChannel.Reader, CurationChannel.Query }
    };
}

public static class CurationChannel
{
    public const string Fts = "fts";
    public const string Graph = "graph";
    public const string Reader = "reader";
    public const string Query = "query";

    public static readonly IReadOnlyList<string> All = new[] { Fts, Graph, Reader, Query };
}

public static class CurationScopeType
{
    public const string Global = "global";
    public const string KnowledgeBase = "kb";
    public const string Document = "document";
}

public static class CurationRuleRuntimeStatus
{
    public const string Active = "active";
    public const string Shadowed = "shadowed";
    public const string ConflictBlocked = "conflict_blocked";
    public const string Disabled = "disabled";
}

public sealed record CurationRuleGroup(
    string Id,
    string Name,
    string Description,
    int Priority,
    IReadOnlyList<string> Channels,
    IReadOnlyList<string> TargetProviders,
    bool IsEnabled,
    string CreatedAt,
    string UpdatedAt);

public sealed record CurationRuleItem(
    string Id,
    string GroupId,
    string RuleType,
    string Pattern,
    string? CanonicalName,
    string? EntityType,
    IReadOnlyList<string> Channels,
    IReadOnlyList<string> TargetProviders,
    int Salience,
    bool IsEnabled,
    string Source,
    string Status,
    string UpdatedAt);

public sealed record CurationGroupBinding(
    string Id,
    string GroupId,
    string ScopeType,
    string? KbId,
    string? DocumentId,
    string CreatedAt);

public sealed record NerChannelProviderBinding(
    string Id,
    string Channel,
    string? KbId,
    string ProviderId,
    string? FallbackProviderId,
    string ConfigJson,
    bool IsEnabled,
    string UpdatedAt);

public sealed record CurationRuleEvaluationDiagnostic(
    string RuleId,
    string GroupId,
    string GroupName,
    string RuleType,
    string Pattern,
    string ScopeType,
    string EffectiveStatus,
    string? Reason);

public sealed class CompiledCurationRuleSet
{
    public static readonly CompiledCurationRuleSet Empty = new(
        Channel: CurationChannel.Graph,
        KbId: "*",
        DocumentId: "*",
        ProviderId: "jieba",
        Digest: "empty",
        Stopwords: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        Whitelist: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        Aliases: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        EquivalenceClusters: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        TypeOverrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        NoSplitTerms: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        NoMergePairs: new HashSet<(string A, string B)>(),
        ForceSplits: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        AffixTrims: Array.Empty<(string EntityType, string Affix, bool IsPrefix)>(),
        Diagnostics: Array.Empty<CurationRuleEvaluationDiagnostic>());

    public CompiledCurationRuleSet(
        string Channel,
        string KbId,
        string DocumentId,
        string ProviderId,
        string Digest,
        IReadOnlySet<string> Stopwords,
        IReadOnlyDictionary<string, string> Whitelist,
        IReadOnlyDictionary<string, string> Aliases,
        IReadOnlyDictionary<string, IReadOnlyList<string>> EquivalenceClusters,
        IReadOnlyDictionary<string, string> TypeOverrides,
        IReadOnlySet<string> NoSplitTerms,
        IReadOnlySet<(string A, string B)> NoMergePairs,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ForceSplits,
        IReadOnlyList<(string EntityType, string Affix, bool IsPrefix)> AffixTrims,
        IReadOnlyList<CurationRuleEvaluationDiagnostic> Diagnostics)
    {
        this.Channel = Channel;
        this.KbId = KbId;
        this.DocumentId = DocumentId;
        this.ProviderId = ProviderId;
        this.Digest = Digest;
        this.Stopwords = Stopwords;
        this.Whitelist = Whitelist;
        this.Aliases = Aliases;
        this.EquivalenceClusters = EquivalenceClusters;
        this.TypeOverrides = TypeOverrides;
        this.NoSplitTerms = NoSplitTerms;
        this.NoMergePairs = NoMergePairs;
        this.ForceSplits = ForceSplits;
        this.AffixTrims = AffixTrims;
        this.Diagnostics = Diagnostics;
    }

    public string Channel { get; }
    public string KbId { get; }
    public string DocumentId { get; }
    public string ProviderId { get; }
    public string Digest { get; }
    public IReadOnlySet<string> Stopwords { get; }
    public IReadOnlyDictionary<string, string> Whitelist { get; }
    public IReadOnlyDictionary<string, string> Aliases { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> EquivalenceClusters { get; }
    public IReadOnlyDictionary<string, string> TypeOverrides { get; }
    public IReadOnlySet<string> NoSplitTerms { get; }
    public IReadOnlySet<(string A, string B)> NoMergePairs { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ForceSplits { get; }
    public IReadOnlyList<(string EntityType, string Affix, bool IsPrefix)> AffixTrims { get; }
    public IReadOnlyList<CurationRuleEvaluationDiagnostic> Diagnostics { get; }

    public bool IsNoMergePair(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var na = a.Trim().ToLowerInvariant();
        var nb = b.Trim().ToLowerInvariant();
        return string.CompareOrdinal(na, nb) <= 0
            ? NoMergePairs.Contains((na, nb))
            : NoMergePairs.Contains((nb, na));
    }
}
