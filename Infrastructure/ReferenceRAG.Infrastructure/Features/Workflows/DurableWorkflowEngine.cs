using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.Workflows;

public enum WorkflowRunStatus
{
    Queued = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5, Pausing, Cancelling, Reconciling, Finalizing, PartialSuccess, BudgetExceeded
}

public sealed class WorkflowRunRecord
{
    public string RunId { get; init; } = string.Empty;
    public string WorkflowType { get; init; } = string.Empty;
    public string Status { get; init; } = "Queued";
    public string PayloadJson { get; init; } = "{}";
    public int TotalSteps { get; set; }
    public int CompletedSteps { get; set; }
    public long MaxTotalTokens { get; init; }
    public long UsedTokens { get; set; }
    public string? CurrentStepLabel { get; set; }
    public string? FinalOutputJson { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public long Version { get; init; }
}

public sealed class WorkflowStepRecord
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string, CancellationToken, Task>? Checkpoint { get; set; }
    public long StepId { get; init; }
    public string RunId { get; init; } = string.Empty;
    public int StepIndex { get; init; }
    public string Stage { get; init; } = string.Empty;
    public string UnitLabel { get; init; } = string.Empty;
    public string ContentHash { get; init; } = string.Empty;
    public string InputJson { get; init; } = "{}";
    public string Status { get; set; } = "pending"; // pending | running | succeeded | failed | skipped
    public int RetryCount { get; set; }
    public string? OutputJson { get; set; }
    public long TokensUsed { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed record WorkflowStepResult(bool Success, string? OutputJson = null, long TokensUsed = 0, string? ErrorMessage = null);

public interface IWorkflowHandler
{
    string WorkflowType { get; }
    Task<IReadOnlyList<WorkflowStepRecord>> PlanStepsAsync(WorkflowRunRecord run, CancellationToken ct);
    Task<WorkflowStepResult> ExecuteStepAsync(WorkflowRunRecord run, WorkflowStepRecord step, CancellationToken ct);
    Task<string?> FinalizeRunAsync(WorkflowRunRecord run, IReadOnlyList<WorkflowStepRecord> steps, CancellationToken ct);
}

public interface IDurableWorkflowEngine
{
    string DatabasePath { get; }
    Task InitializeAsync(CancellationToken ct);
    Task<WorkflowRunRecord> StartRunAsync(string workflowType, string payloadJson, long maxTotalTokens = 100_000, CancellationToken ct = default, string? commandId = null);
    Task<WorkflowRunRecord?> GetRunAsync(string runId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkflowStepRecord>> GetStepsAsync(string runId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkflowRunRecord>> ListRunsAsync(string? workflowType = null, int limit = 20, CancellationToken ct = default, int offset = 0);
    Task<long> CountRunsAsync(string? workflowType = null, CancellationToken ct = default);
    Task<bool> PauseRunAsync(string runId, CancellationToken ct = default, long? expectedVersion = null);
    Task<bool> ResumeRunAsync(string runId, CancellationToken ct = default, long? expectedVersion = null);
    Task<bool> CancelRunAsync(string runId, CancellationToken ct = default, long? expectedVersion = null);
}

public sealed class SqliteDurableWorkflowEngine : BackgroundService, IDurableWorkflowEngine
{
    private readonly string _dbPath;
    public string DatabasePath => _dbPath;
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private const int LeaseMs = 90000;
    private readonly IServiceProvider _sp;
    private readonly ILogger<SqliteDurableWorkflowEngine>? _logger;
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, int.MaxValue);
    private SqliteConnection? _conn;

    public SqliteDurableWorkflowEngine(
        string dbPath,
        IServiceProvider sp,
        ILogger<SqliteDurableWorkflowEngine>? logger = null)
    {
        _dbPath = dbPath;
        _sp = sp;
        _logger = logger;
    }

    public Task InitializeAsync(CancellationToken ct) => EnsureInitializedAsync(ct);

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            if (_conn != null) return;
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ConnectionString);
            await _conn.OpenAsync(ct);
            using var probe = _conn.CreateCommand();
            probe.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(await probe.ExecuteScalarAsync(ct));
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table'";
            if (version != 1 && (version != 0 || Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) != 0))
                throw new InvalidDataException("Unknown workflow schema. Use a fresh workflow-center directory.");

            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                BEGIN IMMEDIATE;
                PRAGMA user_version = 1;
                PRAGMA busy_timeout = 1500;

                CREATE TABLE IF NOT EXISTS workflow_runs (
                    run_id              TEXT PRIMARY KEY,
                    workflow_type       TEXT NOT NULL,
                    status              TEXT NOT NULL,
                    payload_json        TEXT NOT NULL,
                    total_steps         INTEGER NOT NULL DEFAULT 0,
                    completed_steps     INTEGER NOT NULL DEFAULT 0,
                    max_total_tokens    INTEGER NOT NULL DEFAULT 100000,
                    used_tokens         INTEGER NOT NULL DEFAULT 0,
                    current_step_label  TEXT NULL,
                    final_output_json   TEXT NULL,
                    error_message       TEXT NULL,
                    created_at_utc      INTEGER NOT NULL,
                    updated_at_utc      INTEGER NOT NULL,
                    owner TEXT,
                    lease_until INTEGER,
                    version INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS workflow_steps (
                    step_id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    run_id          TEXT NOT NULL,
                    step_index      INTEGER NOT NULL,
                    stage           TEXT NOT NULL,
                    unit_label      TEXT NOT NULL,
                    content_hash    TEXT NOT NULL,
                    input_json      TEXT NOT NULL,
                    status          TEXT NOT NULL DEFAULT 'pending',
                    retry_count     INTEGER NOT NULL DEFAULT 0,
                    output_json     TEXT NULL,
                    tokens_used     INTEGER NOT NULL DEFAULT 0,
                    error_message   TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_wf_runs_status ON workflow_runs(status, updated_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_wf_steps_run   ON workflow_steps(run_id, step_index);
                CREATE UNIQUE INDEX IF NOT EXISTS idx_workflow_unit ON workflow_steps(run_id,step_index);
                COMMIT;
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            _conn?.Dispose();
            _conn = null;
            throw;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<WorkflowRunRecord> StartRunAsync(string workflowType, string payloadJson, long maxTotalTokens = 100_000, CancellationToken ct = default, string? commandId = null)
    {
        await EnsureInitializedAsync(ct);
        var runId = commandId ?? Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            using var tx = _conn.BeginTransaction();
            cmd.Transaction = tx;
            if (workflowType == "kb_sync" && commandId == null)
            {
                cmd.CommandText = "SELECT run_id FROM workflow_runs WHERE status='Queued' AND workflow_type='kb_sync' AND payload_json=$match LIMIT 1";
                cmd.Parameters.AddWithValue("$match", payloadJson);
                if (await cmd.ExecuteScalarAsync(ct) is string queued) runId = queued;
            }
            cmd.CommandText = """
                INSERT INTO workflow_runs (run_id, workflow_type, status, payload_json, max_total_tokens, created_at_utc, updated_at_utc)
                VALUES ($id, $type, 'Queued', $payload, $maxTok, $now, $now) ON CONFLICT(run_id) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.Parameters.AddWithValue("$type", workflowType);
            cmd.Parameters.AddWithValue("$payload", payloadJson);
            cmd.Parameters.AddWithValue("$maxTok", Math.Max(0, maxTotalTokens));
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(ct);
            tx.Commit();
        }
        finally { _dbLock.Release(); }

        _wakeSignal.Release();
        var created = (await GetRunAsync(runId, ct))!;
        if (created.WorkflowType != workflowType || created.PayloadJson != payloadJson || created.MaxTotalTokens != maxTotalTokens)
            throw new ArgumentException("重复命令的参数不同");
        return created;
    }

    public async Task<WorkflowRunRecord?> GetRunAsync(string runId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                SELECT run_id, workflow_type, status, payload_json, total_steps, completed_steps,
                       max_total_tokens, used_tokens, current_step_label, final_output_json,
                       error_message, created_at_utc, updated_at_utc, version
                FROM workflow_runs WHERE run_id = $id LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", runId);
            using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? ReadRun(r) : null;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<WorkflowStepRecord>> GetStepsAsync(string runId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                SELECT step_id, run_id, step_index, stage, unit_label, content_hash,
                       input_json, status, retry_count, output_json, tokens_used, error_message
                FROM workflow_steps WHERE run_id = $id ORDER BY step_index ASC;
                """;
            cmd.Parameters.AddWithValue("$id", runId);
            var list = new List<WorkflowStepRecord>();
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadStep(r));
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<WorkflowRunRecord>> ListRunsAsync(string? workflowType = null, int limit = 20, CancellationToken ct = default, int offset = 0)
    {
        await EnsureInitializedAsync(ct);
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(workflowType)
                ? "SELECT run_id, workflow_type, status, payload_json, total_steps, completed_steps, max_total_tokens, used_tokens, current_step_label, final_output_json, error_message, created_at_utc, updated_at_utc, version FROM workflow_runs ORDER BY updated_at_utc DESC, rowid DESC LIMIT $lim OFFSET $off;"
                : "SELECT run_id, workflow_type, status, payload_json, total_steps, completed_steps, max_total_tokens, used_tokens, current_step_label, final_output_json, error_message, created_at_utc, updated_at_utc, version FROM workflow_runs WHERE workflow_type = $type ORDER BY updated_at_utc DESC, rowid DESC LIMIT $lim OFFSET $off;";
            if (!string.IsNullOrWhiteSpace(workflowType)) cmd.Parameters.AddWithValue("$type", workflowType);
            cmd.Parameters.AddWithValue("$lim", limit);
            cmd.Parameters.AddWithValue("$off", offset);
            var list = new List<WorkflowRunRecord>();
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadRun(r));
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<long> CountRunsAsync(string? workflowType = null, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(workflowType)
                ? "SELECT COUNT(*) FROM workflow_runs;"
                : "SELECT COUNT(*) FROM workflow_runs WHERE workflow_type = $type;";
            if (!string.IsNullOrWhiteSpace(workflowType)) cmd.Parameters.AddWithValue("$type", workflowType);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        finally { _dbLock.Release(); }
    }

    public Task<bool> PauseRunAsync(string runId, CancellationToken ct = default, long? expectedVersion = null) => SetStatusAsync(runId, "Paused", ct, expectedVersion);
    public Task<bool> CancelRunAsync(string runId, CancellationToken ct = default, long? expectedVersion = null) => SetStatusAsync(runId, "Cancelled", ct, expectedVersion);

    public async Task<bool> ResumeRunAsync(string runId, CancellationToken ct = default, long? expectedVersion = null)
    {
        var ok = await SetStatusAsync(runId, "Queued", ct, expectedVersion);
        if (ok) _wakeSignal.Release();
        return ok;
    }

    private async Task<bool> SetStatusAsync(string runId, string status, CancellationToken ct, long? expectedVersion = null)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                UPDATE workflow_runs SET status = CASE
                  WHEN $st='Paused' AND status='Running' THEN 'Pausing'
                  WHEN $st='Cancelled' AND status IN ('Running','Pausing') THEN 'Cancelling'
                  ELSE $st END, version=version+1, updated_at_utc=$now
                WHERE run_id=$id AND ($expectedVersion IS NULL OR version=$expectedVersion) AND (
                    ($st='Paused' AND status IN ('Queued','Running')) OR
                    ($st='Queued' AND status='Paused') OR
                    ($st='Cancelled' AND status IN ('Queued','Running','Paused','Pausing')));
                """;
            cmd.Parameters.AddWithValue("$st", status);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.Parameters.AddWithValue("$expectedVersion", (object?)expectedVersion ?? DBNull.Value);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _dbLock.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await EnsureInitializedAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nextRun = await PickNextQueuedRunAsync(stoppingToken);
                if (nextRun == null)
                {
                    await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                using var scope = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var heartbeat = RenewAsync(nextRun.RunId, scope);
                try { await ProcessRunAsync(nextRun, scope.Token); }
                catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
                catch (Exception error)
                {
                    _logger?.LogWarning(error, "工作流 {RunId} 执行中断", nextRun.RunId);
                    await CompleteRunAsync(nextRun.RunId, "Reconciling", null, "执行中断，请核对外部效果", stoppingToken);
                }
                finally
                {
                    scope.Cancel();
                    try { await heartbeat; } catch (OperationCanceledException) { }
                    await SettleIntentAsync(nextRun.RunId, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[DurableWorkflow] 调度循环异常");
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    private async Task RenewAsync(string id, CancellationTokenSource scope)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(scope.Token))
            {
                await _dbLock.WaitAsync(scope.Token);
                try
                {
                    using var cmd = _conn!.CreateCommand();
                    cmd.CommandText = "UPDATE workflow_runs SET lease_until=$next WHERE run_id=$id AND owner=$owner AND lease_until>$now";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$owner", _owner);
                    cmd.Parameters.AddWithValue("$now", Now);
                    cmd.Parameters.AddWithValue("$next", Now + LeaseMs);
                    if (await cmd.ExecuteNonQueryAsync(scope.Token) == 0) break;
                }
                finally { _dbLock.Release(); }
            }
        }
        finally { scope.Cancel(); }
    }

    private async Task SettleIntentAsync(string id, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                UPDATE workflow_runs SET status=CASE status WHEN 'Pausing' THEN 'Paused' ELSE 'Cancelled' END,
                    version=version+1,owner=NULL,lease_until=NULL,updated_at_utc=$now
                WHERE run_id=$id AND owner=$owner AND lease_until>$now AND status IN ('Pausing','Cancelling')
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$owner", _owner);
            cmd.Parameters.AddWithValue("$now", Now);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    private async Task<WorkflowRunRecord?> PickNextQueuedRunAsync(CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.CommandText = """
                UPDATE workflow_runs SET status='Reconciling',owner=NULL,lease_until=NULL,version=version+1,
                    updated_at_utc=$now,error_message='租约已过期，需核对外部效果'
                WHERE lease_until <= $now AND status IN ('Running','Finalizing','Pausing','Cancelling')
                """;
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.Parameters.AddWithValue("$owner", _owner);
            cmd.Parameters.AddWithValue("$lease", Now + LeaseMs);
            cmd.CommandText = """
                UPDATE workflow_runs SET status='Running',owner=$owner,lease_until=$lease,version=version+1,updated_at_utc=$now
                WHERE run_id=(SELECT run_id FROM workflow_runs WHERE status='Queued' ORDER BY created_at_utc, rowid LIMIT 1)
                AND status='Queued'
                RETURNING run_id,workflow_type,status,payload_json,total_steps,completed_steps,max_total_tokens,
                          used_tokens,current_step_label,final_output_json,error_message,created_at_utc,updated_at_utc
                """;
            using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? ReadRun(r) : null;
        }
        finally { _dbLock.Release(); }
    }

    private async Task ProcessRunAsync(WorkflowRunRecord run, CancellationToken ct)
    {
        var handlers = _sp.GetServices<IWorkflowHandler>();
        IWorkflowHandler? handler = null;
        foreach (var h in handlers)
        {
            if (string.Equals(h.WorkflowType, run.WorkflowType, StringComparison.OrdinalIgnoreCase))
            {
                handler = h;
                break;
            }
        }
        if (handler == null)
        {
            await CompleteRunAsync(run.RunId, "Failed", null, $"未注册工作流处理器: {run.WorkflowType}", ct);
            return;
        }



        var steps = new List<WorkflowStepRecord>(await GetStepsAsync(run.RunId, ct));
        if (steps.Count == 0)
        {
            var planned = await handler.PlanStepsAsync(run, ct);
            await SavePlannedStepsAsync(run.RunId, planned, ct);
            steps = new List<WorkflowStepRecord>(await GetStepsAsync(run.RunId, ct));
        }

        int completed = 0;
        long usedTokens = run.UsedTokens;
        foreach (var s in steps)
        {
            if (s.Status == "succeeded") { completed++; continue; }
            if (s.Status != "pending") continue;

            var fresh = await GetRunAsync(run.RunId, ct);
            if (fresh == null || fresh.Status != "Running") return;

            if (usedTokens >= run.MaxTotalTokens)
            {
                await UpdateStepAsync(s.StepId, "skipped", null, 0, "max_total_tokens_reached", ct);
                continue;
            }

            await UpdateRunProgressAsync(run.RunId, steps.Count, completed, usedTokens, s.UnitLabel, ct);

            // External effects must never be substituted by another run's output.
            run.UsedTokens = usedTokens;
            s.Checkpoint = (output, token) => UpdateStepAsync(s.StepId, "pending", output, 0, null, token);
            var res = await handler.ExecuteStepAsync(run, s, ct);
            usedTokens += res.TokensUsed;
            if (res.Success)
            {
                await UpdateStepAsync(s.StepId, "succeeded", res.OutputJson, res.TokensUsed, null, ct);
                completed++;
            }
            else
            {
                await UpdateStepAsync(s.StepId, "failed", res.OutputJson, res.TokensUsed, res.ErrorMessage, ct);
            }
            await UpdateRunProgressAsync(run.RunId, steps.Count, completed, usedTokens, s.UnitLabel, ct);
        }

        var allSteps = await GetStepsAsync(run.RunId, ct);
        if (allSteps.Any(step => step.Status == "skipped" || step.ErrorMessage == "max_total_tokens_reached") || usedTokens > run.MaxTotalTokens)
        {
            await CompleteRunAsync(run.RunId, "BudgetExceeded", null, "预算不足", ct);
            return;
        }
        if (completed != allSteps.Count || completed == 0)
        {
            await CompleteRunAsync(run.RunId, completed > 0 ? "PartialSuccess" : "Failed", null,
                $"成功 {completed}/{allSteps.Count}，未执行成果写回", ct);
            return;
        }
        if (!await BeginFinalizationAsync(run.RunId, ct)) return;
        run.UsedTokens = usedTokens;
        run.CompletedSteps = completed;
        run.TotalSteps = allSteps.Count;
        var finalOut = await handler.FinalizeRunAsync(run, allSteps, ct);
        if (run.UsedTokens != usedTokens)
            await UpdateRunProgressAsync(run.RunId, steps.Count, completed, run.UsedTokens, null, ct);
        await CompleteRunAsync(run.RunId, run.UsedTokens > run.MaxTotalTokens ? "BudgetExceeded" : "Completed", finalOut, null, ct);
    }

    private async Task<bool> BeginFinalizationAsync(string id, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_runs SET status='Finalizing',version=version+1 WHERE run_id=$id AND owner=$owner AND lease_until>$now AND status='Running'";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$owner", _owner);
            cmd.Parameters.AddWithValue("$now", Now);
            return await cmd.ExecuteNonQueryAsync(ct) == 1;
        }
        finally { _dbLock.Release(); }
    }

    private async Task SavePlannedStepsAsync(string runId, IReadOnlyList<WorkflowStepRecord> planned, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var tx = _conn!.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO workflow_steps (run_id, step_index, stage, unit_label, content_hash, input_json, status)
                VALUES ($rid, $idx, $st, $lbl, $hash, $inp, 'pending');
                """;
            var pRid = cmd.Parameters.Add("$rid", SqliteType.Text);
            var pIdx = cmd.Parameters.Add("$idx", SqliteType.Integer);
            var pSt = cmd.Parameters.Add("$st", SqliteType.Text);
            var pLbl = cmd.Parameters.Add("$lbl", SqliteType.Text);
            var pHash = cmd.Parameters.Add("$hash", SqliteType.Text);
            var pInp = cmd.Parameters.Add("$inp", SqliteType.Text);

            for (int i = 0; i < planned.Count; i++)
            {
                pRid.Value = runId;
                pIdx.Value = i;
                pSt.Value = planned[i].Stage;
                pLbl.Value = planned[i].UnitLabel;
                pHash.Value = planned[i].ContentHash;
                pInp.Value = planned[i].InputJson;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            using var upd = _conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE workflow_runs SET total_steps = $tot, updated_at_utc = $now WHERE run_id = $rid;";
            upd.Parameters.AddWithValue("$tot", planned.Count);
            upd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            upd.Parameters.AddWithValue("$rid", runId);
            await upd.ExecuteNonQueryAsync(ct);
            tx.Commit();
        }
        finally { _dbLock.Release(); }
    }

    private async Task UpdateStepAsync(long stepId, string status, string? outputJson, long tokens, string? err, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_steps SET status = $st, output_json = $out, tokens_used = $tok, error_message = $err WHERE step_id = $id AND status='pending' AND run_id IN (SELECT run_id FROM workflow_runs WHERE owner=$owner AND lease_until>$now);";
            cmd.Parameters.AddWithValue("$owner", _owner);
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$st", status);
            cmd.Parameters.AddWithValue("$out", (object?)outputJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tok", tokens);
            cmd.Parameters.AddWithValue("$err", (object?)err ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", stepId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    private async Task UpdateRunProgressAsync(string runId, int total, int completed, long usedTokens, string? label, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_runs SET total_steps = $tot, completed_steps = $comp, used_tokens = $tok, current_step_label = $lbl, updated_at_utc = $now WHERE run_id = $id AND owner=$owner AND lease_until>$now;";
            cmd.Parameters.AddWithValue("$owner", _owner);
            cmd.Parameters.AddWithValue("$tot", total);
            cmd.Parameters.AddWithValue("$comp", completed);
            cmd.Parameters.AddWithValue("$tok", usedTokens);
            cmd.Parameters.AddWithValue("$lbl", (object?)label ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", runId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    private async Task CompleteRunAsync(string runId, string status, string? finalOutput, string? err, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_runs SET status = $st, final_output_json = $out, error_message = $err, updated_at_utc = $now, owner=NULL, lease_until=NULL, version=version+1 WHERE run_id=$id AND owner=$owner AND lease_until>$now AND (status IN ('Running','Finalizing') OR $st='Reconciling');";
            cmd.Parameters.AddWithValue("$owner", _owner);
            cmd.Parameters.AddWithValue("$st", status);
            cmd.Parameters.AddWithValue("$out", (object?)finalOutput ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$err", (object?)err ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", runId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    private static WorkflowRunRecord ReadRun(SqliteDataReader r) => new()
    {
        RunId = r.GetString(0),
        WorkflowType = r.GetString(1),
        Status = r.GetString(2),
        PayloadJson = r.GetString(3),
        TotalSteps = r.GetInt32(4),
        CompletedSteps = r.GetInt32(5),
        MaxTotalTokens = r.GetInt64(6),
        UsedTokens = r.GetInt64(7),
        CurrentStepLabel = r.IsDBNull(8) ? null : r.GetString(8),
        FinalOutputJson = r.IsDBNull(9) ? null : r.GetString(9),
        ErrorMessage = r.IsDBNull(10) ? null : r.GetString(10),
        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(11)),
        UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12)),
        Version = r.FieldCount > 13 && !r.IsDBNull(13) ? r.GetInt64(13) : 0
    };

    private static WorkflowStepRecord ReadStep(SqliteDataReader r) => new()
    {
        StepId = r.GetInt64(0),
        RunId = r.GetString(1),
        StepIndex = r.GetInt32(2),
        Stage = r.GetString(3),
        UnitLabel = r.GetString(4),
        ContentHash = r.GetString(5),
        InputJson = r.GetString(6),
        Status = r.GetString(7),
        RetryCount = r.GetInt32(8),
        OutputJson = r.IsDBNull(9) ? null : r.GetString(9),
        TokensUsed = r.GetInt64(10),
        ErrorMessage = r.IsDBNull(11) ? null : r.GetString(11)
    };
}

public static class DurableWorkflowExtensions
{
    private static string WorkflowPath(string dataPath)
    {
        var path = Environment.GetEnvironmentVariable("RR_WORKFLOW_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(path)) return Path.Combine(Path.GetFullPath(path), "workflows.db");
        var system = Path.Combine(dataPath, "system");
        if (File.Exists(Path.Combine(system, "workflows.db")) || File.Exists(Path.Combine(system, "schedules.db"))
            || File.Exists(Path.Combine("data", "system", "schedules.db")))
            throw new InvalidOperationException("请备份原工作流和计划，指定独立 RR_WORKFLOW_DIRECTORY 后启动");
        return Path.Combine(system, "workflow-center", "workflows.db");
    }

    public static IServiceCollection AddDurableWorkflowEngine(this IServiceCollection services)
    {
        services.AddSingleton<SqliteDurableWorkflowEngine>(sp =>
        {
            var cfg = sp.GetService<ConfigManager>()?.Load();
            var dataPath = string.IsNullOrWhiteSpace(cfg?.DataPath) ? "data" : cfg.DataPath;
            return new SqliteDurableWorkflowEngine(
                WorkflowPath(dataPath),
                sp,
                sp.GetService<ILogger<SqliteDurableWorkflowEngine>>());
        });
        services.AddSingleton<IDurableWorkflowEngine>(sp => sp.GetRequiredService<SqliteDurableWorkflowEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<SqliteDurableWorkflowEngine>());
        return services;
    }
}
