using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Core.Features.Rules;
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Business.Features.Workflows;

public sealed record ConceptLifecycleItem(
    string Term,
    string LifecycleState, // Absent, UnresolvedEarly, ResolvedLate, LateEmerging, Continuous
    int ChapterCount,
    int MentionCount,
    int FirstChapterSeq,
    int LastChapterSeq,
    string PeakRange,
    string Curve);

public sealed record ForeshadowCheckRequest(
    string? Terms = null,
    string? RuleNamespace = null,
    string? RuleId = null,
    int BinSize = 500,
    bool SaveAsRule = false,
    string? SaveRuleId = null);

public sealed record ForeshadowCheckReport(
    string KnowledgeBaseId,
    string DocumentId,
    int TotalChapters,
    string? SavedRuleKey,
    IReadOnlyList<ConceptLifecycleItem> Items);

public sealed record CrossDocCompareRequest(
    List<string> DocumentIds,
    string? Terms = null,
    string? RuleNamespace = null,
    string? RuleId = null,
    int BinSize = 500);

public sealed record CrossDocRow(
    string DocumentId,
    int TotalUnits,
    Dictionary<string, int> TermChapterCounts);

public sealed record CrossDocCompareReport(
    string KnowledgeBaseId,
    IReadOnlyList<string> Terms,
    IReadOnlyList<CrossDocRow> Documents);

public interface ISeededLinkageService
{
    Task<ForeshadowCheckReport> CheckForeshadowingAsync(string kbId, string docId, ForeshadowCheckRequest req, CancellationToken ct = default);
    Task<CrossDocCompareReport> CompareDocumentsAsync(string kbId, CrossDocCompareRequest req, CancellationToken ct = default);
}

/// <summary>
/// AI 抽样词表 → 0-Token 全库联动与动态字典自进化服务：
/// 支持伏笔/概念生命周期分类（UnresolvedEarly / ResolvedLate / LateEmerging / Continuous）、多文档限流对比与规则回写。
/// </summary>
public sealed class SeededLinkageService : ISeededLinkageService
{
    private readonly IEntityCensusService _census;
    private readonly IDynamicRuleRegistry _rules;

    public SeededLinkageService(IEntityCensusService census, IDynamicRuleRegistry rules)
    {
        _census = census;
        _rules = rules;
    }

    private string ResolveTermsCsv(string kbId, string? explicitTerms, string? ruleNs, string? ruleId)
    {
        if (!string.IsNullOrWhiteSpace(explicitTerms))
            return explicitTerms.Trim();

        if (!string.IsNullOrWhiteSpace(ruleNs) && !string.IsNullOrWhiteSpace(ruleId))
        {
            var r = _rules.GetSnapshot(ruleNs, kbId).FirstOrDefault(x => string.Equals(x.RuleId, ruleId, StringComparison.OrdinalIgnoreCase) && x.Enabled);
            if (r != null && !string.IsNullOrWhiteSpace(r.Payload))
                return r.Payload;
        }
        return string.Empty;
    }

    private static string ClassifyLifecycle(EntityCensusItem item)
    {
        if (item.ChapterCount == 0) return "Absent";
        var bins = item.TimelineBins;
        if (bins.Count < 3) return "Continuous";

        int n = bins.Count;
        int earlyEnd = Math.Max(1, (int)Math.Ceiling(n * 0.35));
        int lateStart = Math.Min(n - 1, (int)Math.Floor(n * 0.65));

        int earlySum = bins.Take(earlyEnd).Sum(b => b.ActiveChapters);
        int midSum = bins.Skip(earlyEnd).Take(Math.Max(1, lateStart - earlyEnd)).Sum(b => b.ActiveChapters);
        int lateSum = bins.Skip(lateStart).Sum(b => b.ActiveChapters);

        if (earlySum > 0 && midSum == 0 && lateSum == 0) return "UnresolvedEarly";
        if (earlySum > 0 && midSum == 0 && lateSum > 0) return "ResolvedLate";
        if (earlySum == 0 && (midSum > 0 || lateSum > 0)) return "LateEmerging";
        return "Continuous";
    }

    public async Task<ForeshadowCheckReport> CheckForeshadowingAsync(string kbId, string docId, ForeshadowCheckRequest req, CancellationToken ct = default)
    {
        var termsCsv = ResolveTermsCsv(kbId, req.Terms, req.RuleNamespace, req.RuleId);
        if (string.IsNullOrWhiteSpace(termsCsv))
            return new ForeshadowCheckReport(kbId, docId, 0, null, Array.Empty<ConceptLifecycleItem>());

        var census = await _census.RunCensusAsync(kbId, docId, 40, req.BinSize, "terms", termsCsv, null, "chapter", ct);
        var items = census.TopEntities.Select(e => new ConceptLifecycleItem(
            Term: e.Name,
            LifecycleState: ClassifyLifecycle(e),
            ChapterCount: e.ChapterCount,
            MentionCount: e.MentionCount,
            FirstChapterSeq: e.FirstChapterSeq,
            LastChapterSeq: e.LastChapterSeq,
            PeakRange: e.PeakRange,
            Curve: string.Join("→", e.TimelineBins.Select(b => b.ActiveChapters))
        )).ToList();

        string? savedKey = null;
        if (req.SaveAsRule)
        {
            var rid = string.IsNullOrWhiteSpace(req.SaveRuleId) ? $"evolved_{docId[..Math.Min(8, docId.Length)]}" : req.SaveRuleId.Trim().ToLowerInvariant();
            await _rules.UpsertAsync(new DynamicRuleRecord
            {
                Namespace = "domain.lexicon",
                RuleId = rid,
                ScopeKbId = kbId,
                GroupPath = "domain/evolved",
                DisplayName = $"自进化词表 ({rid})",
                RuleKind = "wordlist",
                Payload = termsCsv,
                Enabled = true
            }, "auto_evolved_from_foreshadow_check", ct);
            savedKey = $"domain.lexicon/{rid}";
        }

        return new ForeshadowCheckReport(kbId, docId, census.TotalUnits, savedKey, items);
    }

    public async Task<CrossDocCompareReport> CompareDocumentsAsync(string kbId, CrossDocCompareRequest req, CancellationToken ct = default)
    {
        var termsCsv = ResolveTermsCsv(kbId, req.Terms, req.RuleNamespace, req.RuleId);
        var termList = termsCsv.Split(new[] { ',', '，', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(30).ToList();
        var docIds = (req.DocumentIds ?? new()).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct().Take(10).ToList();

        using var sem = new SemaphoreSlim(3, 3);
        var tasks = docIds.Select(async did =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var rep = await _census.RunCensusAsync(kbId, did, 30, req.BinSize, "terms", termsCsv, null, "chapter", ct);
                var counts = rep.TopEntities.ToDictionary(e => e.Name, e => e.ChapterCount, StringComparer.Ordinal);
                return new CrossDocRow(did, rep.TotalUnits, counts);
            }
            finally { sem.Release(); }
        });

        var rows = await Task.WhenAll(tasks);
        return new CrossDocCompareReport(kbId, termList, rows);
    }
}

public sealed class SeededLinkageWorkflowPayload
{
    public string KnowledgeBaseId { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string? Terms { get; set; }
    public string? RuleNamespace { get; set; }
    public string? RuleId { get; set; }
    public int BinSize { get; set; } = 500;
    public bool SaveAsRule { get; set; }
    public string? SaveRuleId { get; set; }
}

public sealed class SeededLinkageWorkflowHandler : IWorkflowHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ISeededLinkageService _svc;

    public string WorkflowType => "seeded_linkage";

    public SeededLinkageWorkflowHandler(ISeededLinkageService svc) => _svc = svc;

    public Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var p = JsonSerializer.Deserialize<SeededLinkageWorkflowPayload>(run.PayloadJson, JsonOpts) ?? new();
        if (string.IsNullOrWhiteSpace(p.KnowledgeBaseId) || string.IsNullOrWhiteSpace(p.DocumentId))
            return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(Array.Empty<WorkflowStepRecord>());
        return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(new[]
        {
            new WorkflowStepRecord { RunId = run.RunId, StepIndex = 0, Stage = "linkage", UnitLabel = $"linkage:{p.DocumentId}", ContentHash = string.Empty, InputJson = run.PayloadJson }
        });
    }

    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        var p = JsonSerializer.Deserialize<SeededLinkageWorkflowPayload>(step.InputJson, JsonOpts) ?? new();
        var rep = await _svc.CheckForeshadowingAsync(p.KnowledgeBaseId, p.DocumentId,
            new ForeshadowCheckRequest(p.Terms, p.RuleNamespace, p.RuleId, p.BinSize, p.SaveAsRule, p.SaveRuleId), ct);
        return new WorkflowStepResult(true, JsonSerializer.Serialize(rep, JsonOpts), 0);
    }

    public Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
        => Task.FromResult(steps.FirstOrDefault()?.OutputJson);
}
