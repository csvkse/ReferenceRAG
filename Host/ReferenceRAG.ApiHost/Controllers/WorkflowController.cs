using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Business.Features.Workflows;
using ReferenceRAG.Core.Features.Presets;
using ReferenceRAG.Core.Features.Workflows;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

public sealed record StartWorkflowRequest(
    string WorkflowType,
    JsonElement Payload,
    long MaxTotalTokens = 100_000,
    bool DryRun = false);

/// <summary>
/// 通用轻量持久化工作流 REST API（支持 dryRun 预估 / 进度查询 / 暂停 / 恢复 / 取消 / 断点续跑）
/// </summary>
[ApiController]
[Route("api/workflows")]
[RequireScope("search:read")]
public sealed class WorkflowController : ControllerBase
{
    private readonly IDurableWorkflowEngine _engine;
    private readonly IReadOnlyDictionary<string, IWorkflowHandler> _handlers;
    private readonly IEntityCensusService _census;
    private readonly IPresetAndCurationRegistry _presets;
    private readonly ICodeCallGraphService _callGraph;
    private readonly IDomainIntelligenceService _domainIntel;
    private readonly ISeededLinkageService _linkage;

    public WorkflowController(
        IDurableWorkflowEngine engine,
        IEnumerable<IWorkflowHandler> handlers,
        IEntityCensusService census,
        IPresetAndCurationRegistry presets,
        ICodeCallGraphService callGraph,
        IDomainIntelligenceService domainIntel,
        ISeededLinkageService linkage)
    {
        _engine = engine;
        _handlers = handlers.ToDictionary(h => h.WorkflowType, StringComparer.OrdinalIgnoreCase);
        _census = census;
        _presets = presets;
        _callGraph = callGraph;
        _domainIntel = domainIntel;
        _linkage = linkage;
    }

    [HttpPost("/api/knowledge-bases/{kbId}/documents/{docId}/foreshadow-check")]
    public async Task<ActionResult<ForeshadowCheckReport>> ForeshadowCheck(
        string kbId,
        string docId,
        [FromBody] ForeshadowCheckRequest request,
        CancellationToken ct = default)
        => Ok(await _linkage.CheckForeshadowingAsync(kbId, docId, request, ct));

    [HttpPost("/api/knowledge-bases/{kbId}/compare")]
    public async Task<ActionResult<CrossDocCompareReport>> CrossDocCompare(
        string kbId,
        [FromBody] CrossDocCompareRequest request,
        CancellationToken ct = default)
        => Ok(await _linkage.CompareDocumentsAsync(kbId, request, ct));

    /// <summary>
    /// 多领域文档 L0 零 Token 多维画像接口（自动识别 novel/contract/csv/official_doc）
    /// </summary>
    [HttpGet("/api/knowledge-bases/{kbId}/documents/{docId}/analyze")]
    public async Task<ActionResult<DomainAnalysisReport>> AnalyzeDocumentDomain(
        string kbId,
        string docId,
        [FromQuery] string? profile = "auto",
        [FromQuery] int maxChunks = 300,
        CancellationToken ct = default)
        => Ok(await _domainIntel.AnalyzeDocumentAsync(kbId, docId, profile, maxChunks, ct));

    [HttpGet("/api/census-presets")]
    public async Task<ActionResult<IReadOnlyList<CensusPresetRecord>>> ListPresets([FromQuery] string? category = null, CancellationToken ct = default)
    {
        var all = await _presets.ListPresetsAsync(ct);
        if (string.IsNullOrWhiteSpace(category)) return Ok(all);
        return Ok(all.Where(p => string.Equals(p.Category, category.Trim(), StringComparison.OrdinalIgnoreCase)).ToList());
    }

    [HttpGet("/api/census-presets/tree")]
    public async Task<ActionResult<IReadOnlyList<PresetTreeNode>>> GetPresetTree([FromQuery] string? rootPath = null, CancellationToken ct = default)
        => Ok(await _presets.GetPresetTreeAsync(rootPath, ct));

    [HttpPost("/api/census-presets")]
    public async Task<ActionResult<CensusPresetRecord>> UpsertPreset([FromBody] CensusPresetRecord preset, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(preset.PresetId))
            return BadRequest(new { error = "presetId 不能为空" });
        try
        {
            return Ok(await _presets.UpsertPresetAsync(preset, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("/api/census-presets/{presetId}")]
    public async Task<ActionResult> DeletePreset(string presetId, CancellationToken ct)
        => await _presets.DeletePresetAsync(presetId, ct) ? Ok(new { presetId, deleted = true }) : NotFound();

    [HttpGet("/api/graph/curation/rules")]
    public async Task<ActionResult<IReadOnlyList<GraphCurationRuleRecord>>> ListCurationRules([FromQuery] string? kbId = null, CancellationToken ct = default)
        => Ok(await _presets.ListCurationRulesAsync(kbId, ct));

    [HttpPost("/api/graph/curation/rules")]
    public async Task<ActionResult<GraphCurationRuleRecord>> AddCurationRule([FromBody] GraphCurationRuleRecord rule, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rule.SourceName))
            return BadRequest(new { error = "sourceName 不能为空" });
        return Ok(await _presets.AddCurationRuleAsync(rule, ct));
    }

    [HttpDelete("/api/graph/curation/rules/{ruleId:long}")]
    public async Task<ActionResult> DeleteCurationRule(long ruleId, CancellationToken ct)
        => await _presets.DeleteCurationRuleAsync(ruleId, ct) ? Ok(new { ruleId, deleted = true }) : NotFound();

    [HttpGet("/api/knowledge-bases/{kbId}/code/callgraph")]
    public async Task<ActionResult<CodeCallGraphReport>> AnalyzeCodeCallGraph(
        string kbId,
        [FromQuery] string symbol,
        [FromQuery] int maxDepth = 2,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return BadRequest(new { error = "symbol 不能为空" });
        return Ok(await _callGraph.AnalyzeSymbolAsync(kbId, symbol.Trim(), maxDepth, ct));
    }

    /// <summary>
    /// 零 Token 多项目自动识别接口（按 .sln/.csproj/package.json/go.mod/pyproject.toml 等特征自动发现库内全部独立项目）
    /// </summary>
    [HttpGet("/api/knowledge-bases/{kbId}/projects")]
    public async Task<ActionResult<ProjectDiscoveryReport>> DiscoverProjects(
        string kbId,
        [FromQuery] int maxProjects = 50,
        CancellationToken ct = default)
        => Ok(await _callGraph.DiscoverProjectsAsync(kbId, maxProjects, ct));

    /// <summary>
    /// 外部 Agent 零 Token 快速实体/主角普查接口（支持版本级内存缓存）
    /// </summary>
    [HttpGet("/api/knowledge-bases/{kbId}/documents/{docId}/census")]
    public async Task<ActionResult<EntityCensusReport>> DocumentCensus(
        string kbId,
        string docId,
        [FromQuery] int topN = 20,
        [FromQuery] int binSize = 200,
        [FromQuery] string preset = "character",
        [FromQuery] string? terms = null,
        [FromQuery] string? customPattern = null,
        [FromQuery] string granularity = "chapter",
        CancellationToken ct = default)
        => Ok(await _census.RunCensusAsync(kbId, docId, topN, binSize, preset, terms, customPattern, granularity, ct));

    [HttpPost]
    public async Task<ActionResult<object>> Start([FromBody] StartWorkflowRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.WorkflowType))
            return BadRequest(new { error = "workflowType 不能为空" });

        var wfType = request.WorkflowType.Trim();
        var payloadJson = request.Payload.ValueKind == JsonValueKind.Undefined ? "{}" : request.Payload.GetRawText();

        if (request.DryRun)
        {
            if (!_handlers.TryGetValue(wfType, out var handler))
                return BadRequest(new { error = $"未知的 workflowType: {wfType}" });

            var tempRun = new WorkflowRunRecord
            {
                RunId = "dry-run",
                WorkflowType = wfType,
                Status = "DryRun",
                PayloadJson = payloadJson,
                MaxTotalTokens = request.MaxTotalTokens
            };
            var planned = await handler.PlanStepsAsync(tempRun, ct);
            long estTokens = planned.Sum(s => Math.Max(150L, (long)(s.InputJson.Length / 2.5) + 220L));
            if (planned.Count > 0) estTokens += 800; // Reduce overhead

            return Ok(new
            {
                dryRun = true,
                workflowType = wfType,
                totalUnits = planned.Count,
                estimatedTokens = estTokens,
                withinBudget = estTokens <= request.MaxTotalTokens,
                maxTotalTokens = request.MaxTotalTokens,
                previewUnits = planned.Take(10).Select(s => s.UnitLabel).ToList()
            });
        }

        var run = await _engine.StartRunAsync(wfType, payloadJson, request.MaxTotalTokens, ct);
        return Accepted($"/api/workflows/{run.RunId}", run);
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<WorkflowRunRecord>>> List(
        [FromQuery] string? workflowType = null,
        [FromQuery] int limit = 20,
        CancellationToken ct = default)
        => Ok(await _engine.ListRunsAsync(workflowType, limit, ct));

    [HttpGet("{runId}")]
    public async Task<ActionResult<object>> Get(string runId, [FromQuery] bool includeSteps = true, CancellationToken ct = default)
    {
        var run = await _engine.GetRunAsync(runId, ct);
        if (run == null) return NotFound(new { error = "Workflow run not found.", runId });
        if (!includeSteps) return Ok(run);
        var steps = await _engine.GetStepsAsync(runId, ct);
        return Ok(new { run, steps });
    }

    [HttpPost("{runId}/pause")]
    public async Task<ActionResult> Pause(string runId, CancellationToken ct)
        => await _engine.PauseRunAsync(runId, ct) ? Ok(new { runId, status = "Paused" }) : NotFound();

    [HttpPost("{runId}/resume")]
    public async Task<ActionResult> Resume(string runId, CancellationToken ct)
        => await _engine.ResumeRunAsync(runId, ct) ? Ok(new { runId, status = "Queued" }) : NotFound();

    [HttpPost("{runId}/cancel")]
    public async Task<ActionResult> Cancel(string runId, CancellationToken ct)
        => await _engine.CancelRunAsync(runId, ct) ? Ok(new { runId, status = "Cancelled" }) : NotFound();
}
