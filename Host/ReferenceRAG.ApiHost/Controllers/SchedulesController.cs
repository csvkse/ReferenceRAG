using System;
using System.Linq;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using ReferenceRAG.Core.Features.Schedules;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 通用定时任务与知识库连接器可配置扫描模式 REST API
/// </summary>
[ApiController]
[WorkflowBoundary]
[RequireScope("search:read")]
public sealed class SchedulesController : ControllerBase
{
    private readonly IDurableScheduleEngine _schedules;
    private readonly IConnectorScanPolicyManager _scanPolicies;

    public SchedulesController(IDurableScheduleEngine schedules, IConnectorScanPolicyManager scanPolicies)
    {
        _schedules = schedules;
        _scanPolicies = scanPolicies;
    }

    private static bool Valid(CreateScheduleRequest request)
    {
        if (request.UtcOffsetMinutes is < -720 or > 840 || request.MisfirePolicy is not ("skip" or "fire_once")
            || (request.TriggerType == "cron" && SimpleCronParser.GetNextOccurrence(request.CronExpr ?? "", DateTimeOffset.UtcNow, request.UtcOffsetMinutes) == null))
            return false;
        if (request.TriggerType is not ("interval" or "oneshot" or "cron")
            || request.ConcurrencyPolicy is not ("allow" or "forbid" or "replace")
            || request.MaxTotalTokens <= 0 || request.TargetType is not ("kb_sync" or "ai_scoped_analysis" or "entity_census" or "domain_analysis" or "seeded_linkage"))
            return false;
        try
        {
            using var payload = System.Text.Json.JsonDocument.Parse(request.TargetPayloadJson);
            return WorkflowBoundaryAttribute.Safe(payload.RootElement) && payload.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && payload.RootElement.TryGetProperty("knowledgeBaseId", out var kb)
                && kb.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(kb.GetString());
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    [HttpPost("api/schedules/preview")]
    public ActionResult Preview(CreateScheduleRequest request)
    {
        if (!Valid(request)) return BadRequest();
        var now = DateTimeOffset.UtcNow;
        var times = new List<long>();
        for (int n = 0; n < 5; n++)
        {
            if (request.TriggerType == "oneshot")
            {
                if (request.RunAtUtcMs.HasValue) times.Add(request.RunAtUtcMs.Value);
                break;
            }
            var next = request.TriggerType == "cron"
                ? SimpleCronParser.GetNextOccurrence(request.CronExpr!, now, request.UtcOffsetMinutes)
                : now.AddSeconds(Math.Max(30, request.IntervalSeconds));
            if (next == null) break;
            now = next.Value;
            times.Add(now.ToUnixTimeMilliseconds());
        }
        return Ok(times);
    }

    [HttpPost("api/schedules")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<ScheduleRecord>> Create([FromBody] CreateScheduleRequest request, CancellationToken ct)
    {
        if (!Valid(request))
            return BadRequest(new { error = "计划目标、参数或预算无效" });
        var rec = await _schedules.CreateAsync(request, ct);
        return Created($"/api/schedules/{rec.ScheduleId}", rec);
    }

    [HttpGet("api/schedules")]
    public async Task<ActionResult<IReadOnlyList<ScheduleRecord>>> List([FromQuery] int limit = 100, CancellationToken ct = default)
        => Ok(await _schedules.ListAsync(limit, ct));

    [HttpGet("api/schedules/{id}")]
    public async Task<ActionResult<ScheduleRecord>> Get(string id, CancellationToken ct)
    {
        var rec = await _schedules.GetAsync(id, ct);
        return rec == null ? NotFound() : Ok(rec);
    }

    [HttpGet("api/schedules/{id}/runs")]
    public async Task<ActionResult<IReadOnlyList<ScheduleRunRecord>>> ListRuns(string id, [FromQuery] int limit = 30, CancellationToken ct = default)
        => Ok(await _schedules.ListRunsAsync(id, limit, ct));

    [HttpPut("api/schedules/{id}")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<ScheduleRecord>> Update(string id, [FromBody] CreateScheduleRequest request, CancellationToken ct)
    {
        if (!Valid(request)) return BadRequest();
        var rec = await _schedules.UpdateAsync(id, request, ct);
        return rec == null ? NotFound() : Ok(rec);
    }

    [HttpPost("api/schedules/{id}/pause")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult> Pause(string id, CancellationToken ct)
        => await _schedules.PauseAsync(id, ct) ? Ok(new { id, state = "Paused" }) : NotFound();

    [HttpPost("api/schedules/{id}/resume")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult> Resume(string id, CancellationToken ct)
        => await _schedules.ResumeAsync(id, ct) ? Ok(new { id, state = "Scheduled" }) : NotFound();

    [HttpPost("api/schedules/{id}/trigger-now")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<ScheduleRunRecord>> TriggerNow(string id, CancellationToken ct)
    {
        var run = await _schedules.TriggerNowAsync(id, ct);
        return run == null ? NotFound() : Ok(run);
    }

    [HttpDelete("api/schedules/{id}")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult> Delete(string id, CancellationToken ct)
        => await _schedules.DeleteAsync(id, ct) ? Ok(new { id, deleted = true }) : NotFound();

    [HttpGet("api/knowledge-bases/{kbId}/connectors/{connectorId}/scan-policy")]
    public async Task<ActionResult<ConnectorScanPolicy>> GetScanPolicy(string kbId, string connectorId, CancellationToken ct)
        => Ok(await _scanPolicies.GetPolicyAsync(kbId, connectorId, ct));

    [HttpPut("api/knowledge-bases/{kbId}/connectors/{connectorId}/scan-policy")]
    [RequireScope("index:write", "Execute")]
    public async Task<ActionResult<ConnectorScanPolicy>> SetScanPolicy(string kbId, string connectorId, [FromBody] ConnectorScanPolicy policy, [FromServices] IKnowledgeBaseService kb, CancellationToken ct)
    {
        var connector = (await kb.GetConnectorsAsync(kbId, ct)).FirstOrDefault(c => c.Id == connectorId);
        if (connector == null) return NotFound();
        if (policy.Mode is not ("Manual" or "Scheduled" or "Hybrid" or "AutoWatch")) return BadRequest();
        policy.LocalPath = connector.TargetPath;
        if (policy.Mode is "Hybrid" or "AutoWatch" && !System.IO.Directory.Exists(policy.LocalPath))
            return BadRequest(new { error = "监听模式需要可访问的本地目录连接器" });
        policy.KbId = kbId;
        policy.ConnectorId = connectorId;
        return Ok(await _scanPolicies.SetPolicyAsync(policy, ct));
    }
}
