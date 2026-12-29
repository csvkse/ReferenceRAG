using System;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Business.Features.Workflows;

public sealed class KbSyncWorkflowPayload
{
    public string KnowledgeBaseId { get; set; } = string.Empty;
    public List<string>? ConnectorIds { get; set; }
}

/// <summary>
/// 知识库同步工作流适配器（workflowType = "kb_sync"）：将多连接器同步任务接入通用 DurableWorkflowEngine，支持 dryRun 预估、断点续跑与统一进度查询。
/// </summary>
public sealed class KbSyncWorkflowHandler : IWorkflowHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IServiceProvider _sp;

    public string WorkflowType => "kb_sync";

    public KbSyncWorkflowHandler(IServiceProvider sp)
    {
        _sp = sp;
    }

    public async Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<KbSyncWorkflowPayload>(run.PayloadJson, JsonOpts)
                      ?? new KbSyncWorkflowPayload();
        if (string.IsNullOrWhiteSpace(payload.KnowledgeBaseId))
            return Array.Empty<WorkflowStepRecord>();

        var connectorIds = new List<string>();
        if (payload.ConnectorIds is { Count: > 0 })
        {
            connectorIds.AddRange(payload.ConnectorIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal));
        }
        else
        {
            using var scope = _sp.CreateScope();
            var kbSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();
            var connectors = await kbSvc.GetConnectorsAsync(payload.KnowledgeBaseId, ct);
            connectorIds.AddRange(connectors.Select(c => c.Id));
        }

        var steps = new List<WorkflowStepRecord>(connectorIds.Count);
        for (int i = 0; i < connectorIds.Count; i++)
        {
            var cid = connectorIds[i];
            steps.Add(new WorkflowStepRecord
            {
                RunId = run.RunId,
                StepIndex = i,
                Stage = "sync",
                UnitLabel = $"kb:{payload.KnowledgeBaseId}/connector:{cid}",
                ContentHash = string.Empty, // 同步任务每次均需真实触发，不复用历史输出缓存
                InputJson = JsonSerializer.Serialize(new { payload.KnowledgeBaseId, connectorId = cid }, JsonOpts)
            });
        }

        return steps;
    }

    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(step.InputJson);
        var root = doc.RootElement;
        var kbId = root.GetProperty("knowledgeBaseId").GetString() ?? string.Empty;
        var connectorId = root.GetProperty("connectorId").GetString() ?? string.Empty;

        using var scope = _sp.CreateScope();
        var kbSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeBaseService>();
        var job = await kbSvc.TriggerSyncJobAsync(kbId, connectorId, ct);

        if (step.Checkpoint != null)
            await step.Checkpoint(JsonSerializer.Serialize(new { jobId = job.Id, connectorId, knowledgeBaseId = kbId }), ct);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        while (job.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Cancelling or JobStatus.WaitingForInput)
        {
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("索引作业未返回终态");
            await Task.Delay(1500, ct);
            job = await kbSvc.GetJobAsync(job.Id, ct) ?? throw new InvalidOperationException("索引作业已不可查");
        }

        var outJson = JsonSerializer.Serialize(new
        {
            knowledgeBaseId = kbId,
            connectorId,
            jobId = job.Id,
            status = job.Status.ToString()
        }, JsonOpts);

        return new WorkflowStepResult(job.Status == JobStatus.Succeeded, outJson, 0, job.Status == JobStatus.Succeeded ? null : job.Status.ToString());
    }

    public Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
    {
        var jobs = new List<JsonElement>();
        foreach (var s in steps.Where(x => x.Status == "succeeded" && !string.IsNullOrEmpty(x.OutputJson)))
        {
            using var d = JsonDocument.Parse(s.OutputJson!);
            jobs.Add(d.RootElement.Clone());
        }

        var summary = JsonSerializer.Serialize(new
        {
            runId = run.RunId,
            workflowType = WorkflowType,
            totalConnectors = steps.Count,
            triggeredCount = jobs.Count,
            jobs
        }, JsonOpts);
        return Task.FromResult<string?>(summary);
    }
}
