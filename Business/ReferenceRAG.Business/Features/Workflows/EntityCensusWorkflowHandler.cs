using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.Presets;
using ReferenceRAG.Core.Features.Rules;
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Business.Features.Workflows;

public sealed record EntityTimelineBin(
    string Range,
    int ActiveChapters,
    int Mentions);

public sealed record EntityCoOccurrence(
    string Name,
    int SharedChapters);

public sealed record EntityCensusItem(
    string Name,
    int MentionCount,
    int ChapterCount,
    double ChapterRate,
    int FirstChapterSeq,
    int LastChapterSeq,
    int PeakChapterSeq,
    string PeakRange,
    IReadOnlyList<EntityTimelineBin> TimelineBins,
    IReadOnlyList<EntityCoOccurrence> CoOccursWith);

public sealed record EntityCensusReport(
    string KnowledgeBaseId,
    string DocumentId,
    string Preset,
    string Granularity,
    int TotalChunks,
    int TotalUnits,
    int BinSize,
    bool FromCache,
    IReadOnlyList<EntityCensusItem> TopEntities);

public interface IEntityCensusService
{
    Task<EntityCensusReport> RunCensusAsync(
        string kbId,
        string docId,
        int topN = 20,
        int binSize = 200,
        string preset = "character",
        string? terms = null,
        string? customPattern = null,
        string granularity = "chapter",
        CancellationToken ct = default);
}

/// <summary>
/// 零 Token 全文档核心人物/实体普查服务（复用 kb.db 现有切片 + 严格主语降噪 + 版本级内存缓存），便于外部 Agent 毫秒级调用。
/// </summary>
public sealed class EntityCensusService : IEntityCensusService
{
    private static readonly Regex SpeakRegex = new(
        @"(?:^|[\n\r。！？？”])\s*([\u4e00-\u9fa5]{1,4})(?:忽然|突然|立刻|赶紧|连忙|微笑着|笑着|冷冷的|无奈的|疑惑的|惊讶的|兴奋的|点点头|摇摇头)?(?:道|说道|问道|笑道|喊道|叫道|答道|回道|叹道|喝道|解释道|提醒道|补充道)[：:“]",
        RegexOptions.Compiled);

    private static readonly Regex ItemRegex = new(
        @"([\u4e00-\u9fa5]{2}(?:之剑|神剑|魔剑|之刃|之盾|之翼|战甲|魔甲|装甲|戒指|指环|项链|晶石|魔晶|神石|宝珠|卷轴|神器|圣器|魔器|药水|战舰|母舰|要塞|核心|法杖|魔杖|兵符|印信|宝塔|之塔|套装|宝库))",
        RegexOptions.Compiled);

    private static readonly Regex FactionRegex = new(
        @"([\u4e00-\u9fa5]{2,3}(?:帝国|王国|公国|行会|公会|神殿|教廷|军团|联盟|家族|宗门|门派|协会|组织|城邦))",
        RegexOptions.Compiled);

    private static readonly Regex SkillRegex = new(
        @"([\u4e00-\u9fa5]{2,4}(?:魔法|禁咒|技能|光环|法术|阵法|领域|剑法|刀法|拳法|秘术|神术|诅咒|祝福))",
        RegexOptions.Compiled);

    private static readonly Regex CodeSymbolRegex = new(
        @"\b(?:class|interface|record|struct|enum|function|def)\s+([A-Za-z_][A-Za-z0-9_]{2,40})",
        RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "我","你","他","她","它","我们","你们","他们","她们","大家","众人","有人","一人","其中",
        "这个","那个","这里","那里","然后","接着","忽然","突然","但是","不过","可是","因为","所以",
        "如果","虽然","而且","并且","同时","随后","最后","于是","其实","本来","原本","现在","刚才",
        "之前","之后","此时","这时","那时","旁边","前面","后面","里面","外面","上面","下面","一边",
        "一面","一起","一下","一个","一名","一位","几个","几名","声音","系统","提示","对方","敌人",
        "玩家","士兵","骑士","法师","战士","老板","掌柜","长老","会长","团长","队长","将军","国王",
        "皇帝","陛下","大人","主人","老大","大哥","小子","家伙","女人","男人","女孩","男孩","老人",
        "老头","少女","青年","少年","小家伙","黑衣人","白衣人"
    };

    private static readonly HashSet<char> ForbiddenPrefixes = new("我你他她它这那有一不也在是就都还又才只把被对向和与跟给从到为以");
    private static readonly HashSet<char> NoiseChars = new("的了着在是有不一个人们这那说问道笑看听想去来上下中大小多少很太都也就还又才只把被对向和与跟给从到为以");
    private static readonly HashSet<string> AllowedShortExceptions = new(StringComparer.Ordinal)
    {
        "凌","大黑","小纯","小龙","小山","小凤","小白","大笨","小强","小敏","小雪","小月","小云","小风","小雷","小雨","小星"
    };

    private readonly IServiceProvider _sp;
    private readonly ConcurrentDictionary<string, EntityCensusReport> _cache = new(StringComparer.Ordinal);

    public EntityCensusService(IServiceProvider sp)
    {
        _sp = sp;
    }

    public async Task<EntityCensusReport> RunCensusAsync(
        string kbId,
        string docId,
        int topN = 20,
        int binSize = 200,
        string preset = "character",
        string? terms = null,
        string? customPattern = null,
        string granularity = "chapter",
        CancellationToken ct = default)
    {
        topN = Math.Clamp(topN, 1, 100);
        binSize = Math.Clamp(binSize <= 0 ? 200 : binSize, 1, 2000);
        preset = string.IsNullOrWhiteSpace(preset) ? "character" : preset.Trim().ToLowerInvariant();
        granularity = (granularity ?? "chapter").Trim().ToLowerInvariant() switch
        {
            "volume" or "chunk" or "paragraph" => granularity.Trim().ToLowerInvariant(),
            _ => "chapter"
        };
        var explicitTerms = string.IsNullOrWhiteSpace(terms)
            ? null
            : terms.Split(new[] { ',', '，', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Distinct(StringComparer.Ordinal).Take(40).ToList();

        Regex? activeRegex = null;
        bool skipChineseNoise = false;
        var registry = _sp.GetService<IPresetAndCurationRegistry>();

        if (explicitTerms == null)
        {
            if (!string.IsNullOrWhiteSpace(customPattern))
            {
                activeRegex = new Regex(customPattern, RegexOptions.None, TimeSpan.FromMilliseconds(250));
                preset = "custom";
            }
            else
            {
                var dynPreset = registry != null ? await registry.GetPresetAsync(preset, ct) : null;
                if (dynPreset != null)
                {
                    activeRegex = new Regex(dynPreset.Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(250));
                    skipChineseNoise = dynPreset.SkipChineseNoiseFilter;
                }
                else
                {
                    activeRegex = preset switch
                    {
                        "item" => ItemRegex,
                        "faction" => FactionRegex,
                        "skill" => SkillRegex,
                        "code_symbol" => CodeSymbolRegex,
                        _ => SpeakRegex
                    };
                    skipChineseNoise = preset == "code_symbol";
                }
            }
        }
        else
        {
            preset = "terms";
        }

        // Load live curation rules (merge aliases + blocklist)
        var mergeMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var blockSet = new HashSet<string>(StringComparer.Ordinal);
        if (registry != null)
        {
            var rules = await registry.ListCurationRulesAsync(kbId, ct);
            foreach (var r in rules)
            {
                if (r.RuleType == "block") blockSet.Add(r.SourceName);
                else if (r.RuleType == "merge" && !string.IsNullOrWhiteSpace(r.TargetName)) mergeMap[r.SourceName] = r.TargetName!;
            }
        }

        using var scope = _sp.CreateScope();
        var kbSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();

        var (firstPage, totalChunks) = await kbSvc.GetChunksAsync(kbId, docId, 1, 200, null, true, ct);
        var cacheKey = $"{kbId}:{docId}:{totalChunks}:{binSize}:{preset}:{granularity}:{terms ?? customPattern ?? ""}:r{mergeMap.Count}_{blockSet.Count}";
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            return cached with
            {
                FromCache = true,
                TopEntities = cached.TopEntities.Take(topN).ToList()
            };
        }

        var candCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var chapterTexts = new List<(int UnitSeq, string Text)>();
        var currentChapter = 0;
        var currentVol = 1;
        var maxChInVol = 0;
        var currentSb = new System.Text.StringBuilder();

        void FlushUnit(int seq)
        {
            if (currentSb.Length > 0)
            {
                chapterTexts.Add((seq, currentSb.ToString()));
                currentSb.Clear();
            }
        }

        var dynamicWhitelist = new HashSet<string>(AllowedShortExceptions, StringComparer.Ordinal);
        var ruleReg = _sp.GetService<IDynamicRuleRegistry>();
        if (ruleReg != null)
        {
            var wlRule = ruleReg.GetSnapshot("nlp.stopwords", kbId).FirstOrDefault(r => r.RuleId == "cn_short_whitelist" && r.Enabled);
            if (wlRule != null && !string.IsNullOrWhiteSpace(wlRule.Payload))
            {
                foreach (var w in wlRule.Payload.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    dynamicWhitelist.Add(w);
            }
        }

        void ProcessChunks(IReadOnlyList<ReferenceRAG.Core.Features.KnowledgeBase.Domain.KnowledgeBaseChunkRecord> chunks)
        {
            foreach (var c in chunks)
            {
                if (granularity == "chunk")
                {
                    chapterTexts.Add((c.Ordinal + 1, c.Text));
                }
                else if (granularity == "paragraph")
                {
                    foreach (var para in c.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (para.Length >= 8) chapterTexts.Add((chapterTexts.Count + 1, para));
                    }
                }
                else
                {
                    var heading = ChapterRangeScopeAdapter.TryExtractLineStartChapter(c.HeadingPath)
                                  ?? ChapterRangeScopeAdapter.TryExtractLineStartChapter(c.Text);
                    if (heading.HasValue)
                    {
                        if (granularity == "volume")
                        {
                            if (maxChInVol >= 20 && heading.Value.ChapterNumber <= 5)
                            {
                                FlushUnit(currentVol);
                                currentVol++;
                                maxChInVol = 0;
                            }
                            if (heading.Value.ChapterNumber > maxChInVol) maxChInVol = heading.Value.ChapterNumber;
                        }
                        else
                        {
                            FlushUnit(currentChapter);
                            currentChapter = heading.Value.ChapterNumber;
                        }
                    }
                    currentSb.Append('\n').Append(c.Text);
                }

                if (activeRegex != null)
                {
                    try
                    {
                        foreach (Match m in activeRegex.Matches(c.Text))
                        {
                            var name = (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).Trim();
                            if (blockSet.Contains(name)) continue;
                            if (mergeMap.TryGetValue(name, out var canonical)) name = canonical;
                            if (skipChineseNoise)
                            {
                                if (name.Length < 2) continue;
                            }
                            else if (!dynamicWhitelist.Contains(name) && !IsValidCandidate(name)) continue;
                            candCounts[name] = candCounts.TryGetValue(name, out var cnt) ? cnt + 1 : 1;
                        }
                    }
                    catch (RegexMatchTimeoutException) { /* skip slow chunk safely */ }
                }
            }
        }

        ProcessChunks(firstPage);
        int totalPages = (totalChunks + 199) / 200;
        for (int p = 2; p <= totalPages; p++)
        {
            var (pageChunks, _) = await kbSvc.GetChunksAsync(kbId, docId, p, 200, null, true, ct);
            if (pageChunks.Count == 0) break;
            ProcessChunks(pageChunks);
        }
        FlushUnit(granularity == "volume" ? currentVol : currentChapter);

        int totalChapters = Math.Max(1, chapterTexts.Count);
        var topCandidates = explicitTerms ?? candCounts
            .Where(kv => kv.Value >= 5)
            .OrderByDescending(kv => kv.Value)
            .Take(40)
            .Select(kv => kv.Key)
            .ToList();

        // Precompute per-chapter presence bitsets for fast co-occurrence
        var entityChapterSets = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var rawStats = new List<(string Name, int Mentions, int ChHits, int FirstSeq, int LastSeq, int PeakSeq, List<EntityTimelineBin> Bins, string PeakRange)>(topCandidates.Count);
        int binCount = (totalChapters + binSize - 1) / binSize;

        foreach (var name in topCandidates)
        {
            int mentions = 0, chHits = 0, firstSeq = 0, lastSeq = 0, peakSeq = 0, peakHits = 0;
            var binActive = new int[binCount];
            var binMentions = new int[binCount];
            var chSet = new HashSet<int>();

            for (int i = 0; i < chapterTexts.Count; i++)
            {
                var txt = chapterTexts[i].Text;
                int idx = 0, localHits = 0;
                while ((idx = txt.IndexOf(name, idx, StringComparison.Ordinal)) >= 0)
                {
                    localHits++;
                    idx += name.Length;
                }
                if (localHits > 0)
                {
                    int seq = i + 1;
                    mentions += localHits;
                    chHits++;
                    chSet.Add(seq);
                    if (firstSeq == 0) firstSeq = seq;
                    lastSeq = seq;
                    if (localHits > peakHits) { peakHits = localHits; peakSeq = seq; }
                    int bIdx = Math.Min(binCount - 1, i / binSize);
                    binActive[bIdx]++;
                    binMentions[bIdx] += localHits;
                }
            }

            entityChapterSets[name] = chSet;
            var bins = new List<EntityTimelineBin>(binCount);
            int bestBinIdx = 0;
            for (int b = 0; b < binCount; b++)
            {
                int rStart = b * binSize + 1;
                int rEnd = Math.Min(totalChapters, (b + 1) * binSize);
                bins.Add(new EntityTimelineBin($"{rStart}-{rEnd}", binActive[b], binMentions[b]));
                if (binActive[b] > binActive[bestBinIdx]) bestBinIdx = b;
            }
            var peakRange = bins.Count > 0 ? bins[bestBinIdx].Range : "—";
            rawStats.Add((name, mentions, chHits, firstSeq, lastSeq, peakSeq, bins, peakRange));
        }

        var results = new List<EntityCensusItem>(rawStats.Count);
        foreach (var st in rawStats)
        {
            var mySet = entityChapterSets[st.Name];
            var coList = new List<EntityCoOccurrence>();
            foreach (var other in rawStats)
            {
                if (other.Name == st.Name) continue;
                var otherSet = entityChapterSets[other.Name];
                int shared = 0;
                foreach (var seq in mySet) if (otherSet.Contains(seq)) shared++;
                if (shared > 0) coList.Add(new EntityCoOccurrence(other.Name, shared));
            }
            var topCo = coList.OrderByDescending(x => x.SharedChapters).Take(3).ToList();

            results.Add(new EntityCensusItem(
                Name: st.Name,
                MentionCount: st.Mentions,
                ChapterCount: st.ChHits,
                ChapterRate: Math.Round((double)st.ChHits / totalChapters, 3),
                FirstChapterSeq: st.FirstSeq,
                LastChapterSeq: st.LastSeq,
                PeakChapterSeq: st.PeakSeq,
                PeakRange: st.PeakRange,
                TimelineBins: st.Bins,
                CoOccursWith: topCo));
        }

        var ordered = results.OrderByDescending(r => r.ChapterCount).ThenByDescending(r => r.MentionCount).ToList();
        var fullReport = new EntityCensusReport(kbId, docId, preset, granularity, totalChunks, totalChapters, binSize, false, ordered);
        _cache[cacheKey] = fullReport;

        return fullReport with { TopEntities = ordered.Take(topN).ToList() };
    }

    private static bool IsValidCandidate(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || StopWords.Contains(name)) return false;
        if (AllowedShortExceptions.Contains(name)) return true;
        if (name.Length < 2) return false;
        if (ForbiddenPrefixes.Contains(name[0])) return false;
        foreach (var ch in name)
        {
            if (NoiseChars.Contains(ch)) return false;
        }
        return true;
    }
}

public sealed class EntityCensusWorkflowPayload
{
    public string KnowledgeBaseId { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public int TopN { get; set; } = 20;
    public int BinSize { get; set; } = 200;
    public string Preset { get; set; } = "character";
    public string? Terms { get; set; }
    public string? CustomPattern { get; set; }
    public string Granularity { get; set; } = "chapter";
}

/// <summary>
/// 零 Token 实体普查工作流处理器（workflowType = "entity_census"）
/// </summary>
public sealed class EntityCensusWorkflowHandler : IWorkflowHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IEntityCensusService _census;

    public string WorkflowType => "entity_census";

    public EntityCensusWorkflowHandler(IEntityCensusService census)
    {
        _census = census;
    }

    public Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<EntityCensusWorkflowPayload>(run.PayloadJson, JsonOpts)
                      ?? new EntityCensusWorkflowPayload();
        if (string.IsNullOrWhiteSpace(payload.KnowledgeBaseId) || string.IsNullOrWhiteSpace(payload.DocumentId))
            return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(Array.Empty<WorkflowStepRecord>());

        var step = new WorkflowStepRecord
        {
            RunId = run.RunId,
            StepIndex = 0,
            Stage = "census",
            UnitLabel = $"census:{payload.KnowledgeBaseId}/{payload.DocumentId}",
            ContentHash = string.Empty,
            InputJson = run.PayloadJson
        };
        return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(new[] { step });
    }

    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<EntityCensusWorkflowPayload>(step.InputJson, JsonOpts)
                      ?? new EntityCensusWorkflowPayload();
        var report = await _census.RunCensusAsync(payload.KnowledgeBaseId, payload.DocumentId, payload.TopN, payload.BinSize, payload.Preset, payload.Terms, payload.CustomPattern, payload.Granularity, ct);
        return new WorkflowStepResult(true, JsonSerializer.Serialize(report, JsonOpts), 0);
    }

    public Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
        => Task.FromResult(steps.FirstOrDefault()?.OutputJson);
}
