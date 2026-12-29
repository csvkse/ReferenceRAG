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

    [HttpPost("api/schedules")]
    public async Task<ActionResult<ScheduleRecord>> Create([FromBody] CreateScheduleRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.TargetType))
            return BadRequest(new { error = "targetType 不能为空" });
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
    public async Task<ActionResult<ScheduleRecord>> Update(string id, [FromBody] CreateScheduleRequest request, CancellationToken ct)
    {
        var rec = await _schedules.UpdateAsync(id, request, ct);
        return rec == null ? NotFound() : Ok(rec);
    }

    [HttpPost("api/schedules/{id}/pause")]
    public async Task<ActionResult> Pause(string id, CancellationToken ct)
        => await _schedules.PauseAsync(id, ct) ? Ok(new { id, state = "Paused" }) : NotFound();

    [HttpPost("api/schedules/{id}/resume")]
    public async Task<ActionResult> Resume(string id, CancellationToken ct)
        => await _schedules.ResumeAsync(id, ct) ? Ok(new { id, state = "Scheduled" }) : NotFound();

    [HttpPost("api/schedules/{id}/trigger-now")]
    public async Task<ActionResult<ScheduleRunRecord>> TriggerNow(string id, CancellationToken ct)
    {
        var run = await _schedules.TriggerNowAsync(id, ct);
        return run == null ? NotFound() : Ok(run);
    }

    [HttpDelete("api/schedules/{id}")]
    public async Task<ActionResult> Delete(string id, CancellationToken ct)
        => await _schedules.DeleteAsync(id, ct) ? Ok(new { id, deleted = true }) : NotFound();

    [HttpGet("api/knowledge-bases/{kbId}/connectors/{connectorId}/scan-policy")]
    public async Task<ActionResult<ConnectorScanPolicy>> GetScanPolicy(string kbId, string connectorId, CancellationToken ct)
        => Ok(await _scanPolicies.GetPolicyAsync(kbId, connectorId, ct));

    [HttpPut("api/knowledge-bases/{kbId}/connectors/{connectorId}/scan-policy")]
    public async Task<ActionResult<ConnectorScanPolicy>> SetScanPolicy(string kbId, string connectorId, [FromBody] ConnectorScanPolicy policy, CancellationToken ct)
    {
        policy.KbId = kbId;
        policy.ConnectorId = connectorId;
        return Ok(await _scanPolicies.SetPolicyAsync(policy, ct));
    }
}
