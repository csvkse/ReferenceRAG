using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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
    Cancelled = 5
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
}

public sealed class WorkflowStepRecord
{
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
    Task<WorkflowRunRecord> StartRunAsync(string workflowType, string payloadJson, long maxTotalTokens = 100_000, CancellationToken ct = default);
    Task<WorkflowRunRecord?> GetRunAsync(string runId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkflowStepRecord>> GetStepsAsync(string runId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkflowRunRecord>> ListRunsAsync(string? workflowType = null, int limit = 20, CancellationToken ct = default);
    Task<bool> PauseRunAsync(string runId, CancellationToken ct = default);
    Task<bool> ResumeRunAsync(string runId, CancellationToken ct = default);
    Task<bool> CancelRunAsync(string runId, CancellationToken ct = default);
}

public sealed class SqliteDurableWorkflowEngine : BackgroundService, IDurableWorkflowEngine
{
    private readonly string _dbPath;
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

            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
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
                    updated_at_utc      INTEGER NOT NULL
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
                CREATE INDEX IF NOT EXISTS idx_wf_steps_hash  ON workflow_steps(content_hash, status);
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task<WorkflowRunRecord> StartRunAsync(string workflowType, string payloadJson, long maxTotalTokens = 100_000, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var runId = Guid.NewGuid().ToString("N")[..16];
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO workflow_runs (run_id, workflow_type, status, payload_json, max_total_tokens, created_at_utc, updated_at_utc)
                VALUES ($id, $type, 'Queued', $payload, $maxTok, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.Parameters.AddWithValue("$type", workflowType);
            cmd.Parameters.AddWithValue("$payload", payloadJson);
            cmd.Parameters.AddWithValue("$maxTok", Math.Max(1000, maxTotalTokens));
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }

        _wakeSignal.Release();
        return (await GetRunAsync(runId, ct))!;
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
                       error_message, created_at_utc, updated_at_utc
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

    public async Task<IReadOnlyList<WorkflowRunRecord>> ListRunsAsync(string? workflowType = null, int limit = 20, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        limit = Math.Clamp(limit, 1, 100);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(workflowType)
                ? "SELECT run_id, workflow_type, status, payload_json, total_steps, completed_steps, max_total_tokens, used_tokens, current_step_label, final_output_json, error_message, created_at_utc, updated_at_utc FROM workflow_runs ORDER BY updated_at_utc DESC LIMIT $lim;"
                : "SELECT run_id, workflow_type, status, payload_json, total_steps, completed_steps, max_total_tokens, used_tokens, current_step_label, final_output_json, error_message, created_at_utc, updated_at_utc FROM workflow_runs WHERE workflow_type = $type ORDER BY updated_at_utc DESC LIMIT $lim;";
            if (!string.IsNullOrWhiteSpace(workflowType)) cmd.Parameters.AddWithValue("$type", workflowType);
            cmd.Parameters.AddWithValue("$lim", limit);
            var list = new List<WorkflowRunRecord>();
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadRun(r));
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public Task<bool> PauseRunAsync(string runId, CancellationToken ct = default) => SetStatusAsync(runId, "Paused", ct);
    public Task<bool> CancelRunAsync(string runId, CancellationToken ct = default) => SetStatusAsync(runId, "Cancelled", ct);

    public async Task<bool> ResumeRunAsync(string runId, CancellationToken ct = default)
    {
        var ok = await SetStatusAsync(runId, "Queued", ct);
        if (ok) _wakeSignal.Release();
        return ok;
    }

    private async Task<bool> SetStatusAsync(string runId, string status, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_runs SET status = $st, updated_at_utc = $now WHERE run_id = $id;";
            cmd.Parameters.AddWithValue("$st", status);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", runId);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _dbLock.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await EnsureInitializedAsync(stoppingToken);
        // Auto-recover any Running runs interrupted by process restart -> Queued
        await _dbLock.WaitAsync(stoppingToken);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_runs SET status = 'Queued' WHERE status = 'Running';";
            await cmd.ExecuteNonQueryAsync(stoppingToken);
        }
        finally { _dbLock.Release(); }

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

                await ProcessRunAsync(nextRun, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[DurableWorkflow] 调度循环异常");
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    private async Task<WorkflowRunRecord?> PickNextQueuedRunAsync(CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                SELECT run_id, workflow_type, status, payload_json, total_steps, completed_steps,
                       max_total_tokens, used_tokens, current_step_label, final_output_json,
                       error_message, created_at_utc, updated_at_utc
                FROM workflow_runs WHERE status = 'Queued' ORDER BY created_at_utc ASC LIMIT 1;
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

        await SetStatusAsync(run.RunId, "Running", ct);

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
            if (s.Status is "succeeded" or "skipped") { completed++; continue; }

            var fresh = await GetRunAsync(run.RunId, ct);
            if (fresh == null || fresh.Status is "Paused" or "Cancelled") return;

            if (usedTokens >= run.MaxTotalTokens)
            {
                await UpdateStepAsync(s.StepId, "skipped", null, 0, "max_total_tokens_reached", ct);
                continue;
            }

            await UpdateRunProgressAsync(run.RunId, steps.Count, completed, usedTokens, s.UnitLabel, ct);

            // Check content_hash cache across previous succeeded steps (0 token reuse!)
            var cachedOut = await TryGetCachedOutputAsync(s.ContentHash, ct);
            if (cachedOut != null)
            {
                await UpdateStepAsync(s.StepId, "succeeded", cachedOut, 0, null, ct);
                completed++;
                await UpdateRunProgressAsync(run.RunId, steps.Count, completed, usedTokens, s.UnitLabel, ct);
                continue;
            }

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
        var finalOut = await handler.FinalizeRunAsync(run, allSteps, ct);
        await CompleteRunAsync(run.RunId, "Completed", finalOut, null, ct);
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

    private async Task<string?> TryGetCachedOutputAsync(string contentHash, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return null;
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT output_json FROM workflow_steps WHERE content_hash = $h AND status = 'succeeded' AND output_json IS NOT NULL LIMIT 1;";
            cmd.Parameters.AddWithValue("$h", contentHash);
            var obj = await cmd.ExecuteScalarAsync(ct);
            return obj as string;
        }
        finally { _dbLock.Release(); }
    }

    private async Task UpdateStepAsync(long stepId, string status, string? outputJson, long tokens, string? err, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE workflow_steps SET status = $st, output_json = $out, tokens_used = $tok, error_message = $err WHERE step_id = $id;";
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
            cmd.CommandText = "UPDATE workflow_runs SET total_steps = $tot, completed_steps = $comp, used_tokens = $tok, current_step_label = $lbl, updated_at_utc = $now WHERE run_id = $id;";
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
            cmd.CommandText = "UPDATE workflow_runs SET status = $st, final_output_json = $out, error_message = $err, updated_at_utc = $now WHERE run_id = $id;";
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
        UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12))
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
    public static IServiceCollection AddDurableWorkflowEngine(this IServiceCollection services)
    {
        services.AddSingleton<SqliteDurableWorkflowEngine>(sp =>
        {
            var cfg = sp.GetService<ConfigManager>()?.Load();
            var dataPath = string.IsNullOrWhiteSpace(cfg?.DataPath) ? "data" : cfg.DataPath;
            return new SqliteDurableWorkflowEngine(
                Path.Combine(dataPath, "system", "workflows.db"),
                sp,
                sp.GetService<ILogger<SqliteDurableWorkflowEngine>>());
        });
        services.AddSingleton<IDurableWorkflowEngine>(sp => sp.GetRequiredService<SqliteDurableWorkflowEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<SqliteDurableWorkflowEngine>());
        return services;
    }
}
