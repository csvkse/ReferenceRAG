using ReferenceRAG.Core.Features.Annotations;
using Microsoft.Data.Sqlite;
using ReferenceRAG.Core.Features.Schedules;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Core.Features.Workflows;

var root = Directory.CreateTempSubdirectory("rr-smoke-");
using var sp = new ServiceCollection().AddSingleton<IWorkflowHandler, Handler>().BuildServiceProvider();
using var engine = new SqliteDurableWorkflowEngine(Path.Combine(root.FullName, "workflows.db"), sp);
var run = await engine.StartRunAsync("test", "{}");
var queued = await engine.StartRunAsync("test", "{}", commandId:"once");
if ((await engine.StartRunAsync("test", "{}", commandId:"once")).RunId != queued.RunId) throw new Exception("Duplicate");
var qv = (await engine.GetRunAsync(queued.RunId))!.Version;
if (await engine.PauseRunAsync(queued.RunId, default, qv + 99)) throw new Exception("Stale expectedVersion accepted");
if (!await engine.PauseRunAsync(queued.RunId, default, qv) || await engine.PauseRunAsync(queued.RunId)
    || !await engine.CancelRunAsync(queued.RunId, default, qv + 1) || await engine.ResumeRunAsync(queued.RunId)) throw new Exception("CAS");
var totalCount = await engine.CountRunsAsync("test");
var page1 = await engine.ListRunsAsync("test", 1, default, 0);
var page2 = await engine.ListRunsAsync("test", 1, default, 1);
if (totalCount < 2 || page1.Count != 1 || page2.Count != 1 || page1[0].RunId == page2[0].RunId) throw new Exception("Pagination");
using var schedule = new DurableScheduleEngine(engine, NullLogger<DurableScheduleEngine>.Instance);
var plan = await schedule.CreateAsync(new(){Name="interval",TargetType="test",IntervalSeconds=3600});
var manual = await schedule.TriggerNowAsync(plan.ScheduleId);
if (manual?.WorkflowRunId == null || (await schedule.GetAsync(plan.ScheduleId))?.NextRunUtcMs != plan.NextRunUtcMs
    || (await schedule.TriggerNowAsync(plan.ScheduleId))?.Outcome != "skipped_overlap") throw new Exception("Manual schedule");
using var notes = new SqliteAnnotationStorageAdapter(Path.Combine(root.FullName, "annotations.db"));
var note = new CreateAnnotationRequest { KnowledgeBaseId="k",TargetId="d",AnchorDomain="file_text",
    Granularity="chapter",Label="summary",ReviewerId="workflow:once",Note="summary" };
var saved = await notes.CreateAsync(note);
if ((await notes.CreateAsync(note)).Id != saved.Id) throw new Exception("Duplicate note");
var stamp = saved.UpdatedAtUtc.ToUnixTimeMilliseconds();
if (!await notes.EditAsync(saved.Id,stamp,"revised",1,default) || await notes.EditAsync(saved.Id,stamp,"stale",2,default))
    throw new Exception("Note version");
using (var db = new SqliteConnection("Data Source=" + engine.DatabasePath))
{
    db.Open();
    using var command = db.CreateCommand();
    command.CommandText = "INSERT INTO workflow_runs(run_id,workflow_type,status,payload_json,created_at_utc,updated_at_utc,lease_until) VALUES('expired','test','Running','{}',1,1,1)";
    command.ExecuteNonQuery();
}
await engine.StartAsync(default);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
while ((await engine.GetRunAsync(run.RunId))!.Status is "Queued" or "Running")
    await Task.Delay(30, timeout.Token);
var result = (await engine.GetRunAsync(run.RunId))!;
if (result.Status != "PartialSuccess") throw new Exception("Expected PartialSuccess, got " + result.Status);
if (await engine.ResumeRunAsync(run.RunId) || await engine.CancelRunAsync(run.RunId))
    throw new Exception("Terminal status changed");
if ((await engine.GetRunAsync("expired"))?.Status != "Reconciling") throw new Exception("Unsafe recovery");
var handler = (Handler)sp.GetRequiredService<IWorkflowHandler>();
using var second = new SqliteDurableWorkflowEngine(engine.DatabasePath, sp);
await second.StartAsync(default);
var blocked = await engine.StartRunAsync("test", "blocked");
await handler.Entered.Task.WaitAsync(timeout.Token);
if (!await second.CancelRunAsync(blocked.RunId)) throw new Exception("Cancel not accepted");
handler.Release.SetResult();
while ((await engine.GetRunAsync(blocked.RunId))!.Status == "Cancelling")
    await Task.Delay(30, timeout.Token);
if ((await engine.GetRunAsync(blocked.RunId))!.Status != "Cancelled" || handler.Executions != 1)
    throw new Exception("Cancellation lost or duplicated claim");
var limited = await engine.StartRunAsync("test", "limited", 40);
while ((await engine.GetRunAsync(limited.RunId))!.Status is "Queued" or "Running")
    await Task.Delay(30, timeout.Token);
if ((await engine.GetRunAsync(limited.RunId))!.Status != "BudgetExceeded") throw new Exception("Budget");
await second.StopAsync(default);
await engine.StopAsync(default);
var unknown = Path.Combine(root.FullName,"unknown.db");
using (var db = new SqliteConnection("Data Source=" + unknown))
{
    db.Open();
    using var command = db.CreateCommand();
    command.CommandText = "PRAGMA user_version=42;";
    command.ExecuteNonQuery();
    using var unsupported = new SqliteDurableWorkflowEngine(unknown,sp);
    try { await unsupported.InitializeAsync(default); throw new Exception("Unexpected schema accepted"); }
    catch (InvalidDataException) { }
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table'";
    if (Convert.ToInt32(command.ExecuteScalar()) != 0) throw new Exception("Unknown database modified");
}
Console.WriteLine("Workflow smoke passed");

sealed class Handler : IWorkflowHandler
{
    public string WorkflowType => "test";
    public Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<WorkflowStepRecord>>([new(){Stage="a"}, new(){Stage="b"}]);
    public int Executions;
    public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct)
    {
        if (run.PayloadJson == "blocked")
        {
            Interlocked.Increment(ref Executions);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
        return new WorkflowStepResult(step.StepIndex == 0, "{}", 42);
    }
    public Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct)
        => Task.FromResult<string?>("{}");
}
