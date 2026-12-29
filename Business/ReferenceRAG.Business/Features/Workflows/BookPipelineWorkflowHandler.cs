using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.KnowledgeBase.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Business.Features.Workflows;

/// <summary>
/// 书架单书异步处理工作流处理器（chunk / embed / graph 统一纳入工作流中心可观测状态机）。
/// </summary>
public sealed class BookPipelineWorkflowHandler : IWorkflowHandler
{
    private readonly IServiceProvider _sp;

    public string WorkflowType => "book_pipeline";

    public BookPipelineWorkflowHandler(IServiceProvider sp)
    {
        _sp = sp ?? throw new ArgumentNullException(nameof(sp));
    }

    public sealed record Payload(
        string ShelfId,
        string BookId,
        string[]? Stages = null,
        string? Strategy = null,
        string? Tier = null);

    public Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<Payload>(run.PayloadJson, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("book_pipeline payload 无效");
        if (string.IsNullOrWhiteSpace(payload.ShelfId) || string.IsNullOrWhiteSpace(payload.BookId))
            throw new InvalidOperationException("book_pipeline 缺少 shelfId 或 bookId");

        var stages = (payload.Stages is { Length: > 0 } ? payload.Stages : ["chunk"])
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => s is "chunk" or "embed" or "graph")
            .Distinct()
            .ToArray();
        if (stages.Length == 0) stages = ["chunk"];

        var steps = stages.Select((stage, idx) => new WorkflowStepRecord
        {
            StepIndex = idx,
            Stage = stage,
            UnitLabel = $"{payload.BookId}:{stage}",
            ContentHash = $"{payload.ShelfId}:{payload.BookId}:{stage}",
            InputJson = run.PayloadJson,
        }).ToList();
        return Task.FromResult<IReadOnlyList<WorkflowStepRecord>>(steps);
    }

    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<Payload>(run.PayloadJson, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("book_pipeline payload 无效");
        var bookshelf = _sp.GetRequiredService<IBookshelfService>();

        switch (step.Stage)
        {
            case "chunk":
            {
                var res = await bookshelf.ChunkBookAsync(payload.ShelfId, payload.BookId, null, ct);
                return new WorkflowStepResult(true, JsonSerializer.Serialize(res, JsonSerializerOptions.Web), 0);
            }
            case "embed":
            {
                var res = await bookshelf.EmbedBookAsync(payload.ShelfId, payload.BookId, ct);
                return new WorkflowStepResult(true, JsonSerializer.Serialize(res, JsonSerializerOptions.Web), 0);
            }
            case "graph":
            {
                var res = await bookshelf.BuildBookGraphAsync(payload.ShelfId, payload.BookId, payload.Strategy, payload.Tier, ct);
                return new WorkflowStepResult(true, JsonSerializer.Serialize(res, JsonSerializerOptions.Web), 0);
            }
            default:
                return new WorkflowStepResult(false, null, 0, $"未知阶段: {step.Stage}");
        }
    }

    public Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
    {
        var summary = new
        {
            workflowType = WorkflowType,
            stages = steps.Select(s => new { s.Stage, s.Status, s.ErrorMessage }).ToArray(),
        };
        return Task.FromResult<string?>(JsonSerializer.Serialize(summary, JsonSerializerOptions.Web));
    }
}
