using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.Services;

namespace ReferenceRAG.Service.Controllers;

/// <summary>
/// 索引任务管理 — /api/index/jobs（v2 知识库作业单一事实源）
/// </summary>
[ApiController]
[Route("api/index/jobs")]
[RequireScope("index:read")]
public class IndexJobsController : ControllerBase
{
    private readonly ILogger<IndexJobsController> _logger;
    private readonly ICatalogStore? _catalogStore;
    private readonly IKnowledgeBaseService? _kbService;
    private readonly KnowledgeBaseJobCoordinator? _coordinator;

    public IndexJobsController(
        ILogger<IndexJobsController> logger,
        IServiceProvider? serviceProvider = null,
        ICatalogStore? catalogStore = null,
        IKnowledgeBaseService? kbService = null,
        KnowledgeBaseJobCoordinator? coordinator = null)
    {
        _logger = logger;
        _catalogStore = catalogStore ?? serviceProvider?.GetService<ICatalogStore>();
        _kbService = kbService ?? serviceProvider?.GetService<IKnowledgeBaseService>();
        _coordinator = coordinator ?? serviceProvider?.GetService<KnowledgeBaseJobCoordinator>();
    }

    private async Task<(Dictionary<string, string> KbNames, Dictionary<string, string> ConnNames)> BuildTargetLookupAsync()
    {
        var kbNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var connNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_catalogStore == null) return (kbNames, connNames);

        var kbs = await _catalogStore.ListKnowledgeBasesAsync();
        foreach (var kb in kbs)
        {
            kbNames[kb.Id] = kb.Name;
            var conns = await _catalogStore.GetConnectorsByKnowledgeBaseAsync(kb.Id);
            foreach (var c in conns)
            {
                var label = !string.IsNullOrWhiteSpace(c.TargetPath)
                    ? Path.GetFileName(c.TargetPath.TrimEnd('/', '\\'))
                    : c.Kind;
                if (string.IsNullOrWhiteSpace(label)) label = c.Id;
                connNames[c.Id] = label;
            }
        }
        return (kbNames, connNames);
    }

    private static string ResolveJobTargetLabel(
        JobDefinition job,
        IReadOnlyDictionary<string, string>? kbNames,
        IReadOnlyDictionary<string, string>? connNames)
    {
        if (string.IsNullOrWhiteSpace(job.KnowledgeBaseId)) return "全量知识库";

        var kbName = kbNames != null && kbNames.TryGetValue(job.KnowledgeBaseId, out var name)
            ? name
            : null;

        string? connName = null;
        if (!string.IsNullOrWhiteSpace(job.IdempotencyKey) && connNames != null)
        {
            var parts = job.IdempotencyKey.Split(':');
            if (parts.Length >= 2 && connNames.TryGetValue(parts[1], out var cn))
            {
                connName = cn;
            }
        }

        if (!string.IsNullOrWhiteSpace(kbName) && !string.IsNullOrWhiteSpace(connName))
            return $"{kbName} · {connName} ({job.KnowledgeBaseId})";
        if (!string.IsNullOrWhiteSpace(kbName))
            return $"{kbName} ({job.KnowledgeBaseId})";
        return job.KnowledgeBaseId;
    }

    private static IndexJobResponse MapKbJobToResponse(
        JobDefinition job,
        IReadOnlyDictionary<string, string>? kbNames = null,
        IReadOnlyDictionary<string, string>? connNames = null)
    {
        var isFinished = job.Status is JobStatus.Succeeded or JobStatus.PartiallySucceeded or JobStatus.Failed or JobStatus.Cancelled;
        var statusStr = job.Status switch
        {
            JobStatus.Queued => "Pending",
            JobStatus.Running => "Running",
            JobStatus.Cancelling => "Running",
            JobStatus.Succeeded => "Completed",
            JobStatus.PartiallySucceeded => "Completed",
            JobStatus.Failed => "Failed",
            JobStatus.Cancelled => "Cancelled",
            _ => job.Status.ToString()
        };

        var jobType = job.Operation switch
        {
            "bm25_rebuild" => "BM25 倒排",
            "graph_rebuild" => "知识图谱",
            "sync" => "文档同步",
            "reindex" => "向量重构",
            "rechunk" => "重新切片",
            _ => job.Operation
        };

        var pct = job.TotalUnits > 0
            ? (int)Math.Min(100, Math.Round((double)job.ProcessedUnits * 100 / job.TotalUnits))
            : (isFinished ? 100 : 0);

        var duration = (job.FinishedAt ?? DateTime.UtcNow) - job.CreatedAt;
        var durationStr = duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes}m {duration.Seconds}s"
            : duration.TotalMinutes >= 1
                ? $"{duration.Minutes}m {duration.Seconds}s"
                : $"{duration.TotalSeconds:F1}s";

        var currentMsg = job.Operation switch
        {
            "bm25_rebuild" => $"正在重建词法倒排索引 ({job.ProcessedUnits}/{job.TotalUnits})",
            "graph_rebuild" => $"正在提取知识图谱关系 ({job.ProcessedUnits}/{Math.Max(job.ProcessedUnits, job.TotalUnits)})",
            "sync" => $"正在同步文档 ({job.ProcessedUnits}/{job.TotalUnits})",
            "reindex" => $"正在重构向量 ({job.ProcessedUnits}/{job.TotalUnits})",
            _ => job.Phase.ToString()
        };

        return new IndexJobResponse
        {
            JobId = job.Id,
            Status = statusStr,
            Sources = new List<string> { ResolveJobTargetLabel(job, kbNames, connNames) },
            Force = false,
            TotalFiles = job.TotalUnits,
            ProcessedFiles = job.ProcessedUnits,
            CurrentFile = currentMsg,
            Errors = string.IsNullOrEmpty(job.ErrorMessage) ? 0 : 1,
            ProgressPercent = pct,
            StartTime = job.CreatedAt,
            EndTime = job.FinishedAt,
            Duration = durationStr,
            ErrorMessage = job.ErrorMessage,
            Phase = job.Phase.ToString(),
            TargetResource = $"kb:{job.KnowledgeBaseId}",
            JobType = jobType
        };
    }

    /// <summary>获取活跃任务列表（v2 知识库后台长时任务）</summary>
    [HttpGet]
    public async Task<ActionResult<List<IndexJobResponse>>> GetActive()
    {
        var list = new List<IndexJobResponse>();
        if (_catalogStore != null)
        {
            var (kbNames, connNames) = await BuildTargetLookupAsync();
            var kbJobs = await _catalogStore.ListJobsAsync();
            var activeKb = kbJobs
                .Where(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.WaitingForInput or JobStatus.Cancelling)
                .Select(j => MapKbJobToResponse(j, kbNames, connNames));
            list.AddRange(activeKb);
        }
        return Ok(list);
    }

    /// <summary>获取所有任务（活跃 + 历史）</summary>
    [HttpGet("all")]
    public async Task<ActionResult<AllJobsResponse>> GetAll()
    {
        var active = new List<IndexJobResponse>();
        var history = new List<IndexJobResponse>();
        if (_catalogStore != null)
        {
            var (kbNames, connNames) = await BuildTargetLookupAsync();
            var kbJobs = await _catalogStore.ListJobsAsync();
            active.AddRange(kbJobs
                .Where(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.WaitingForInput or JobStatus.Cancelling)
                .Select(j => MapKbJobToResponse(j, kbNames, connNames)));
            history.AddRange(kbJobs
                .Where(j => j.Status is JobStatus.Succeeded or JobStatus.PartiallySucceeded or JobStatus.Failed or JobStatus.Cancelled)
                .Select(j => MapKbJobToResponse(j, kbNames, connNames)));
        }

        return Ok(new AllJobsResponse
        {
            ActiveJobs = active,
            CompletedJobs = history.OrderByDescending(j => j.EndTime ?? j.StartTime).ToList()
        });
    }

    /// <summary>获取历史任务</summary>
    [HttpGet("history")]
    public async Task<ActionResult<List<IndexJobResponse>>> GetHistory()
    {
        var history = new List<IndexJobResponse>();
        if (_catalogStore != null)
        {
            var (kbNames, connNames) = await BuildTargetLookupAsync();
            var kbJobs = await _catalogStore.ListJobsAsync();
            history.AddRange(kbJobs
                .Where(j => j.Status is JobStatus.Succeeded or JobStatus.PartiallySucceeded or JobStatus.Failed or JobStatus.Cancelled)
                .Select(j => MapKbJobToResponse(j, kbNames, connNames)));
        }
        return Ok(history.OrderByDescending(j => j.EndTime ?? j.StartTime).Take(50).ToList());
    }

    /// <summary>清空历史记录</summary>
    [RequireScope("index:write", "Dangerous")]
    [HttpDelete("history")]
    public async Task<ActionResult> ClearHistory()
    {
        if (_catalogStore != null)
        {
            await _catalogStore.PruneJobsAsync(null, TimeSpan.Zero);
        }
        return Ok(new { message = "已清空历史记录" });
    }

    /// <summary>获取指定任务状态</summary>
    [HttpGet("{jobId}")]
    public async Task<ActionResult<IndexJobResponse>> GetJob(string jobId)
    {
        if (_catalogStore != null)
        {
            var kbJob = await _catalogStore.GetJobAsync(jobId);
            if (kbJob != null) return Ok(MapKbJobToResponse(kbJob));
        }

        return NotFound(new { error = $"任务 '{jobId}' 不存在或已过期" });
    }

    /// <summary>取消任务</summary>
    [RequireScope("index:write", "Execute")]
    [HttpPost("{jobId}/cancel")]
    public async Task<ActionResult> CancelJob(string jobId)
    {
        if (_kbService != null)
        {
            var kbCancelled = await _kbService.CancelJobAsync(jobId);
            if (kbCancelled) return Ok(new { message = "任务已取消" });
        }

        return NotFound(new { error = $"任务 '{jobId}' 不存在或已完成" });
    }

    /// <summary>从断点续跑已中断/失败的知识库同步任务</summary>
    [RequireScope("index:write", "Execute")]
    [HttpPost("{jobId}/resume")]
    public async Task<ActionResult<IndexJobResponse>> ResumeJob(string jobId)
    {
        if (_catalogStore == null || _kbService == null)
            return BadRequest(new { error = "当前服务未启用知识库作业管理" });

        var kbJob = await _catalogStore.GetJobAsync(jobId);
        if (kbJob == null)
            return NotFound(new { error = $"任务 '{jobId}' 不存在" });

        if (!string.Equals(kbJob.Operation, "sync", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = $"暂仅支持文档同步任务断点续跑（当前类型: {kbJob.Operation}）" });

        string? connectorId = null;
        if (!string.IsNullOrWhiteSpace(kbJob.IdempotencyKey))
        {
            var parts = kbJob.IdempotencyKey.Split(':');
            if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
            {
                connectorId = parts[1];
            }
        }

        var resumed = await _kbService.TriggerSyncJobAsync(kbJob.KnowledgeBaseId, connectorId, HttpContext.RequestAborted);
        var (kbNames, connNames) = await BuildTargetLookupAsync();
        return Accepted($"/api/index/jobs/{resumed.Id}", MapKbJobToResponse(resumed, kbNames, connNames));
    }
}
