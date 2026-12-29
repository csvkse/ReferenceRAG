using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Core.Features.Rules;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 统一动态字典与规则注册中心 REST API（支持多层级树、沙箱试跑、原子热更新与历史版本秒级回滚）
/// </summary>
[ApiController]
[WorkflowBoundary]
[Route("api/rules")]
[RequireScope("search:read")]
public sealed class RuleRegistryController : ControllerBase
{
    private readonly IDynamicRuleRegistry _registry;

    public RuleRegistryController(IDynamicRuleRegistry registry)
    {
        _registry = registry;
    }

    [HttpGet]
    public ActionResult<object> List([FromQuery] string? ns = null, [FromQuery] string? kbId = null)
        => Ok(new { snapshotVersion = _registry.SnapshotVersion, items = _registry.GetSnapshot(ns, kbId) });

    [HttpGet("tree")]
    public async Task<ActionResult<IReadOnlyList<RuleTreeNode>>> Tree([FromQuery] string? ns = null, CancellationToken ct = default)
        => Ok(await _registry.GetRuleTreeAsync(ns, ct));

    [HttpPut("{ns}/{ruleId}")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<object>> Upsert(string ns, string ruleId, [FromBody] DynamicRuleRecord rule, [FromQuery] string? note = null, CancellationToken ct = default)
    {
        rule.ExpectedUpdate = rule.UpdatedAtUtcMs;
        rule.Namespace = ns;
        rule.RuleId = ruleId;
        try
        {
            var saved = await _registry.UpsertAsync(rule, note, ct);
            return Ok(new { snapshotVersion = _registry.SnapshotVersion, rule = saved });
        }
        catch (System.Data.DBConcurrencyException) { return Conflict(); }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("test")]
    public ActionResult<RuleTestResult> SandboxTest([FromBody] RuleTestRequest request)
        => Ok(_registry.TestRule(request));

    [HttpGet("{ns}/{ruleId}/revisions")]
    public async Task<ActionResult<IReadOnlyList<RuleRevisionRecord>>> Revisions(string ns, string ruleId, [FromQuery] int limit = 20, CancellationToken ct = default)
        => Ok(await _registry.ListRevisionsAsync(ns, ruleId, limit, ct));

    [HttpPost("{ns}/{ruleId}/rollback")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<object>> Rollback(string ns, string ruleId, [FromQuery] long revisionId, CancellationToken ct = default)
    {
        var restored = await _registry.RollbackAsync(ns, ruleId, revisionId, ct);
        return restored == null ? NotFound() : Ok(new { snapshotVersion = _registry.SnapshotVersion, rule = restored });
    }

    [HttpDelete("{ns}/{ruleId}")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult> Delete(string ns, string ruleId, CancellationToken ct = default)
        => await _registry.DeleteAsync(ns, ruleId, ct) ? Ok(new { ns, ruleId, snapshotVersion = _registry.SnapshotVersion, deleted = true }) : NotFound();

    [HttpGet("export")]
    public ActionResult<object> Export([FromQuery] string? ns = null)
        => Ok(new
        {
            exportedAtUtc = DateTimeOffset.UtcNow,
            snapshotVersion = _registry.SnapshotVersion,
            rules = _registry.GetSnapshot(ns)
        });

    [HttpPost("import")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<object>> Import([FromBody] List<DynamicRuleRecord> rules, CancellationToken ct = default)
    {
        int imported = 0;
        var errors = new List<string>();
        foreach (var r in rules ?? new List<DynamicRuleRecord>())
        {
            try
            {
                await _registry.UpsertAsync(r, "batch_import", ct);
                imported++;
            }
            catch (Exception ex)
            {
                errors.Add($"{r.Namespace}/{r.RuleId}: {ex.Message}");
            }
        }
        return Ok(new { imported, failed = errors.Count, errors, snapshotVersion = _registry.SnapshotVersion });
    }
}
