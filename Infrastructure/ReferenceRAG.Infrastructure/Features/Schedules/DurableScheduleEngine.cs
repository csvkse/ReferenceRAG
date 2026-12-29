using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Core.Features.Schedules;

public sealed class ScheduleRecord
{
    public string ScheduleId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string State { get; set; } = "Scheduled"; // Scheduled, Paused, Running, Retrying, Completed, Exhausted
    public string TriggerType { get; set; } = "interval"; // cron, interval, oneshot
    public string? CronExpr { get; set; }
    public int IntervalSeconds { get; set; } = 3600;
    public int UtcOffsetMinutes { get; set; } = 480; // Default Asia/Shanghai (+8)
    public int JitterSeconds { get; set; }
    public string ConcurrencyPolicy { get; set; } = "forbid"; // forbid, allow, replace
    public string MisfirePolicy { get; set; } = "skip"; // skip, fire_once
    public string TargetType { get; set; } = "kb_sync"; // kb_sync, ai_scoped_analysis
    public string TargetPayloadJson { get; set; } = "{}";
    public long MaxTotalTokens { get; set; } = 100_000;
    public int MaxConsecutiveFailures { get; set; } = 5;
    public int ConsecutiveFailures { get; set; }
    public long? NextRunUtcMs { get; set; }
    public long? LastRunUtcMs { get; set; }
    public string? LastWorkflowRunId { get; set; }
    public long? LeaseUntilUtcMs { get; set; }
    public long CreatedAtUtcMs { get; set; }
    public long UpdatedAtUtcMs { get; set; }
}

public sealed class ScheduleRunRecord
{
    public long Id { get; set; }
    public string ScheduleId { get; set; } = string.Empty;
    public string? WorkflowRunId { get; set; }
    public string TriggerReason { get; set; } = "scheduled"; // scheduled, manual, retry
    public string Outcome { get; set; } = "dispatched"; // dispatched, skipped_overlap, skipped_misfire, failed
    public string? ErrorMessage { get; set; }
    public long StartedAtUtcMs { get; set; }
    public long? FinishedAtUtcMs { get; set; }
}

public sealed class CreateScheduleRequest
{
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string TriggerType { get; set; } = "interval";
    public string? CronExpr { get; set; }
    public int IntervalSeconds { get; set; } = 3600;
    public int UtcOffsetMinutes { get; set; } = 480;
    public string ConcurrencyPolicy { get; set; } = "forbid";
    public string MisfirePolicy { get; set; } = "skip";
    public string TargetType { get; set; } = "kb_sync";
    public string TargetPayloadJson { get; set; } = "{}";
    public long MaxTotalTokens { get; set; } = 100_000;
    public int MaxConsecutiveFailures { get; set; } = 5;
    public long? RunAtUtcMs { get; set; } // For oneshot
}

public interface IDurableScheduleEngine
{
    Task<ScheduleRecord> CreateAsync(CreateScheduleRequest request, CancellationToken ct = default);
    Task<ScheduleRecord?> GetAsync(string scheduleId, CancellationToken ct = default);
    Task<IReadOnlyList<ScheduleRecord>> ListAsync(int limit = 100, CancellationToken ct = default);
    Task<IReadOnlyList<ScheduleRunRecord>> ListRunsAsync(string scheduleId, int limit = 30, CancellationToken ct = default);
    Task<ScheduleRecord?> UpdateAsync(string scheduleId, CreateScheduleRequest request, CancellationToken ct = default);
    Task<bool> PauseAsync(string scheduleId, CancellationToken ct = default);
    Task<bool> ResumeAsync(string scheduleId, CancellationToken ct = default);
    Task<ScheduleRunRecord?> TriggerNowAsync(string scheduleId, CancellationToken ct = default);
    Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default);
}

/// <summary>
/// 纯托管零依赖 5 段标准 Cron 表达式解析器（兼容 Alpine musl / Native AOT，无 ICU 依赖）。
/// 支持: *, */n, a, a-b, a,b,c
/// </summary>
public static class SimpleCronParser
{
    public static DateTimeOffset? GetNextOccurrence(string cronExpr, DateTimeOffset fromUtc, int utcOffsetMinutes)
    {
        var parts = (cronExpr ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return null;

        var mins = ParseField(parts[0], 0, 59);
        var hours = ParseField(parts[1], 0, 23);
        var doms = ParseField(parts[2], 1, 31);
        var months = ParseField(parts[3], 1, 12);
        var dows = ParseField(parts[4], 0, 6);
        if (mins == null || hours == null || doms == null || months == null || dows == null) return null;

        var offset = TimeSpan.FromMinutes(Math.Clamp(utcOffsetMinutes, -720, 840));
        var local = fromUtc.ToOffset(offset);
        var candidate = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, offset).AddMinutes(1);
        var limit = candidate.AddYears(1);

        while (candidate <= limit)
        {
            if (!months.Contains(candidate.Month))
            {
                candidate = new DateTimeOffset(candidate.Year, candidate.Month, 1, 0, 0, 0, offset).AddMonths(1);
                continue;
            }
            if (!doms.Contains(candidate.Day) || !dows.Contains((int)candidate.DayOfWeek))
            {
                candidate = new DateTimeOffset(candidate.Year, candidate.Month, candidate.Day, 0, 0, 0, offset).AddDays(1);
                continue;
            }
            if (!hours.Contains(candidate.Hour))
            {
                candidate = new DateTimeOffset(candidate.Year, candidate.Month, candidate.Day, candidate.Hour, 0, 0, offset).AddHours(1);
                continue;
            }
            if (!mins.Contains(candidate.Minute))
            {
                candidate = candidate.AddMinutes(1);
                continue;
            }
            return candidate.ToUniversalTime();
        }
        return null;
    }

    private static HashSet<int>? ParseField(string field, int min, int max)
    {
        var set = new HashSet<int>();
        foreach (var token in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var stepSplit = token.Split('/');
            int step = 1;
            if (stepSplit.Length == 2)
            {
                if (!int.TryParse(stepSplit[1], out step) || step <= 0) return null;
            }
            else if (stepSplit.Length > 2) return null;

            var rangePart = stepSplit[0];
            int start = min, end = max;
            if (rangePart != "*")
            {
                var dash = rangePart.Split('-');
                if (dash.Length == 1)
                {
                    if (!int.TryParse(dash[0], out start)) return null;
                    end = stepSplit.Length == 2 ? max : start;
                }
                else if (dash.Length == 2)
                {
                    if (!int.TryParse(dash[0], out start) || !int.TryParse(dash[1], out end)) return null;
                }
                else return null;
            }
            if (start < min || end > max || start > end) return null;
            for (int v = start; v <= end; v += step) set.Add(v);
        }
        return set.Count > 0 ? set : null;
    }
}

/// <summary>
/// 通用轻量持久化定时调度引擎（与执行器共用 SQLite，事务提交计划、运行与派发记录）。
/// 调度与执行彻底解耦：到期后委托给 IDurableWorkflowEngine 执行。
/// </summary>
public sealed class DurableScheduleEngine : BackgroundService, IDurableScheduleEngine
{
    private readonly IDurableWorkflowEngine _workflowEngine;
    private readonly ILogger<DurableScheduleEngine> _logger;
    private readonly string _dbPath;
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private readonly Channel<bool> _wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private SqliteConnection? _conn;

    public DurableScheduleEngine(
        IDurableWorkflowEngine workflowEngine,
        ILogger<DurableScheduleEngine> logger)
    {
        _workflowEngine = workflowEngine;
        _logger = logger;
        _dbPath = workflowEngine.DatabasePath;
    }

    internal string DbPath => _dbPath;

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        await _workflowEngine.InitializeAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            if (_conn != null) return;
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();
            _conn = new SqliteConnection(cs);
            await _conn.OpenAsync(ct);

            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=FULL;
                PRAGMA busy_timeout=5000;

                CREATE TABLE IF NOT EXISTS schedules (
                    schedule_id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    state TEXT NOT NULL,
                    trigger_type TEXT NOT NULL,
                    cron_expr TEXT,
                    interval_seconds INTEGER NOT NULL DEFAULT 3600,
                    utc_offset_minutes INTEGER NOT NULL DEFAULT 480,
                    jitter_seconds INTEGER NOT NULL DEFAULT 0,
                    concurrency_policy TEXT NOT NULL DEFAULT 'forbid',
                    misfire_policy TEXT NOT NULL DEFAULT 'skip',
                    target_type TEXT NOT NULL,
                    target_payload_json TEXT NOT NULL,
                    max_total_tokens INTEGER NOT NULL DEFAULT 100000,
                    max_consecutive_failures INTEGER NOT NULL DEFAULT 5,
                    consecutive_failures INTEGER NOT NULL DEFAULT 0,
                    next_run_utc_ms INTEGER,
                    last_run_utc_ms INTEGER,
                    last_workflow_run_id TEXT,
                    lease_until_utc_ms INTEGER,
                    created_at_utc_ms INTEGER NOT NULL,
                    updated_at_utc_ms INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_schedules_next_run ON schedules(state, next_run_utc_ms);

                CREATE TABLE IF NOT EXISTS schedule_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    schedule_id TEXT NOT NULL,
                    workflow_run_id TEXT,
                    trigger_reason TEXT NOT NULL,
                    outcome TEXT NOT NULL,
                    error_message TEXT,
                    started_at_utc_ms INTEGER NOT NULL,
                    finished_at_utc_ms INTEGER
                );
                CREATE INDEX IF NOT EXISTS idx_schedule_runs_sid ON schedule_runs(schedule_id, started_at_utc_ms DESC);

                CREATE TABLE IF NOT EXISTS connector_scan_policies (
                    kb_id TEXT NOT NULL,
                    connector_id TEXT NOT NULL,
                    mode TEXT NOT NULL DEFAULT 'Manual',
                    cron_expr TEXT,
                    interval_minutes INTEGER NOT NULL DEFAULT 60,
                    debounce_ms INTEGER NOT NULL DEFAULT 5000,
                    cooldown_seconds INTEGER NOT NULL DEFAULT 30,
                    local_path TEXT,
                    bound_schedule_id TEXT,
                    updated_at_utc_ms INTEGER NOT NULL,
                    PRIMARY KEY (kb_id, connector_id)
                );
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

    private static int ComputeDeterministicJitter(string id)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(id));
        return bytes[0] % 30; // 0..29s deterministic offset to prevent thundering herd
    }

    private static long? ComputeNextRunMs(string triggerType, string? cronExpr, int intervalSeconds, int utcOffsetMinutes, int jitterSeconds, long? runAtUtcMs = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.Equals(triggerType, "oneshot", StringComparison.OrdinalIgnoreCase))
            return runAtUtcMs ?? now.AddMinutes(1).ToUnixTimeMilliseconds();

        if (string.Equals(triggerType, "cron", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(cronExpr))
        {
            var next = SimpleCronParser.GetNextOccurrence(cronExpr, now, utcOffsetMinutes);
            return next?.AddSeconds(jitterSeconds).ToUnixTimeMilliseconds();
        }

        var sec = Math.Max(30, intervalSeconds);
        return now.AddSeconds(sec + jitterSeconds).ToUnixTimeMilliseconds();
    }

    private void SignalWakeup() => _wakeup.Writer.TryWrite(true);

    public async Task<ScheduleRecord> CreateAsync(CreateScheduleRequest req, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var id = Guid.NewGuid().ToString("N")[..16];
        var jitter = ComputeDeterministicJitter(id);
        var nextMs = req.Enabled
            ? ComputeNextRunMs(req.TriggerType, req.CronExpr, req.IntervalSeconds, req.UtcOffsetMinutes, jitter, req.RunAtUtcMs)
            : null;

        var rec = new ScheduleRecord
        {
            ScheduleId = id,
            Name = string.IsNullOrWhiteSpace(req.Name) ? $"{req.TargetType}-{id[..6]}" : req.Name.Trim(),
            Enabled = req.Enabled,
            State = req.Enabled ? "Scheduled" : "Paused",
            TriggerType = req.TriggerType.ToLowerInvariant(),
            CronExpr = req.CronExpr,
            IntervalSeconds = Math.Max(30, req.IntervalSeconds),
            UtcOffsetMinutes = req.UtcOffsetMinutes,
            JitterSeconds = jitter,
            ConcurrencyPolicy = string.IsNullOrWhiteSpace(req.ConcurrencyPolicy) ? "forbid" : req.ConcurrencyPolicy.ToLowerInvariant(),
            MisfirePolicy = string.IsNullOrWhiteSpace(req.MisfirePolicy) ? "skip" : req.MisfirePolicy.ToLowerInvariant(),
            TargetType = req.TargetType.Trim(),
            TargetPayloadJson = string.IsNullOrWhiteSpace(req.TargetPayloadJson) ? "{}" : req.TargetPayloadJson,
            MaxTotalTokens = req.MaxTotalTokens > 0 ? req.MaxTotalTokens : 100_000,
            MaxConsecutiveFailures = Math.Clamp(req.MaxConsecutiveFailures, 1, 50),
            NextRunUtcMs = nextMs,
            CreatedAtUtcMs = nowMs,
            UpdatedAtUtcMs = nowMs
        };

        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO schedules (
                    schedule_id, name, enabled, state, trigger_type, cron_expr, interval_seconds, utc_offset_minutes,
                    jitter_seconds, concurrency_policy, misfire_policy, target_type, target_payload_json,
                    max_total_tokens, max_consecutive_failures, consecutive_failures, next_run_utc_ms,
                    created_at_utc_ms, updated_at_utc_ms
                ) VALUES (
                    $id, $name, $en, $st, $tt, $cron, $intv, $off,
                    $jit, $conc, $mis, $tgt, $pay,
                    $tok, $maxf, 0, $next, $now, $now
                );
                """;
            cmd.Parameters.AddWithValue("$id", rec.ScheduleId);
            cmd.Parameters.AddWithValue("$name", rec.Name);
            cmd.Parameters.AddWithValue("$en", rec.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$st", rec.State);
            cmd.Parameters.AddWithValue("$tt", rec.TriggerType);
            cmd.Parameters.AddWithValue("$cron", (object?)rec.CronExpr ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$intv", rec.IntervalSeconds);
            cmd.Parameters.AddWithValue("$off", rec.UtcOffsetMinutes);
            cmd.Parameters.AddWithValue("$jit", rec.JitterSeconds);
            cmd.Parameters.AddWithValue("$conc", rec.ConcurrencyPolicy);
            cmd.Parameters.AddWithValue("$mis", rec.MisfirePolicy);
            cmd.Parameters.AddWithValue("$tgt", rec.TargetType);
            cmd.Parameters.AddWithValue("$pay", rec.TargetPayloadJson);
            cmd.Parameters.AddWithValue("$tok", rec.MaxTotalTokens);
            cmd.Parameters.AddWithValue("$maxf", rec.MaxConsecutiveFailures);
            cmd.Parameters.AddWithValue("$next", (object?)rec.NextRunUtcMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", nowMs);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }

        SignalWakeup();
        return rec;
    }

    public async Task<ScheduleRecord?> GetAsync(string scheduleId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT * FROM schedules WHERE schedule_id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", scheduleId);
            using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? ReadSchedule(r) : null;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<ScheduleRecord>> ListAsync(int limit = 100, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            var list = new List<ScheduleRecord>();
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT * FROM schedules ORDER BY created_at_utc_ms DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 500));
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadSchedule(r));
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<ScheduleRunRecord>> ListRunsAsync(string scheduleId, int limit = 30, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            var list = new List<ScheduleRunRecord>();
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT * FROM schedule_runs WHERE schedule_id = $id ORDER BY started_at_utc_ms DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$id", scheduleId);
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new ScheduleRunRecord
                {
                    Id = r.GetInt64(0),
                    ScheduleId = r.GetString(1),
                    WorkflowRunId = r.IsDBNull(2) ? null : r.GetString(2),
                    TriggerReason = r.GetString(3),
                    Outcome = r.GetString(4),
                    ErrorMessage = r.IsDBNull(5) ? null : r.GetString(5),
                    StartedAtUtcMs = r.GetInt64(6),
                    FinishedAtUtcMs = r.IsDBNull(7) ? null : r.GetInt64(7)
                });
            }
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<ScheduleRecord?> UpdateAsync(string scheduleId, CreateScheduleRequest req, CancellationToken ct = default)
    {
        var existing = await GetAsync(scheduleId, ct);
        if (existing == null) return null;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nextMs = req.Enabled
            ? ComputeNextRunMs(req.TriggerType, req.CronExpr, req.IntervalSeconds, req.UtcOffsetMinutes, existing.JitterSeconds, req.RunAtUtcMs)
            : null;

        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                UPDATE schedules SET
                    name = $name, enabled = $en, state = $st, trigger_type = $tt, cron_expr = $cron,
                    interval_seconds = $intv, utc_offset_minutes = $off, concurrency_policy = $conc,
                    misfire_policy = $mis, target_type = $tgt, target_payload_json = $pay,
                    max_total_tokens = $tok, next_run_utc_ms = $next, updated_at_utc_ms = $now
                WHERE schedule_id = $id;
                """;
            cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(req.Name) ? existing.Name : req.Name.Trim());
            cmd.Parameters.AddWithValue("$en", req.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$st", req.Enabled ? "Scheduled" : "Paused");
            cmd.Parameters.AddWithValue("$tt", req.TriggerType.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$cron", (object?)req.CronExpr ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$intv", Math.Max(30, req.IntervalSeconds));
            cmd.Parameters.AddWithValue("$off", req.UtcOffsetMinutes);
            cmd.Parameters.AddWithValue("$conc", string.IsNullOrWhiteSpace(req.ConcurrencyPolicy) ? "forbid" : req.ConcurrencyPolicy.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$mis", string.IsNullOrWhiteSpace(req.MisfirePolicy) ? "skip" : req.MisfirePolicy.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$tgt", req.TargetType.Trim());
            cmd.Parameters.AddWithValue("$pay", string.IsNullOrWhiteSpace(req.TargetPayloadJson) ? "{}" : req.TargetPayloadJson);
            cmd.Parameters.AddWithValue("$tok", req.MaxTotalTokens > 0 ? req.MaxTotalTokens : 100_000);
            cmd.Parameters.AddWithValue("$next", (object?)nextMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", nowMs);
            cmd.Parameters.AddWithValue("$id", scheduleId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }

        SignalWakeup();
        return await GetAsync(scheduleId, ct);
    }

    public async Task<bool> PauseAsync(string scheduleId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE schedules SET enabled = 0, state = 'Paused', updated_at_utc_ms = $now WHERE schedule_id = $id;";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", scheduleId);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<bool> ResumeAsync(string scheduleId, CancellationToken ct = default)
    {
        var rec = await GetAsync(scheduleId, ct);
        if (rec == null) return false;
        var nextMs = ComputeNextRunMs(rec.TriggerType, rec.CronExpr, rec.IntervalSeconds, rec.UtcOffsetMinutes, rec.JitterSeconds);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "UPDATE schedules SET enabled = 1, state = 'Scheduled', consecutive_failures = 0, next_run_utc_ms = $next, updated_at_utc_ms = $now WHERE schedule_id = $id;";
            cmd.Parameters.AddWithValue("$next", (object?)nextMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", scheduleId);
            var ok = await cmd.ExecuteNonQueryAsync(ct) > 0;
            if (ok) SignalWakeup();
            return ok;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "DELETE FROM schedules WHERE schedule_id = $id; DELETE FROM schedule_runs WHERE schedule_id = $id;";
            cmd.Parameters.AddWithValue("$id", scheduleId);
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<ScheduleRunRecord?> TriggerNowAsync(string scheduleId, CancellationToken ct = default)
    {
        var rec = await GetAsync(scheduleId, ct);
        if (rec == null) return null;
        return await DispatchScheduleAsync(rec, "manual", ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await EnsureInitializedAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dueList = await GetDueSchedulesAsync(stoppingToken);
                foreach (var rec in dueList)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    await DispatchScheduleAsync(rec, rec.State == "Retrying" ? "retry" : "scheduled", stoppingToken);
                }

                var delayMs = await ComputeWaitDelayMsAsync(stoppingToken);
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var delayTask = Task.Delay(delayMs, delayCts.Token);
                var wakeTask = _wakeup.Reader.ReadAsync(delayCts.Token).AsTask();
                await Task.WhenAny(delayTask, wakeTask);
                delayCts.Cancel();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DurableScheduleEngine] Loop error");
                await Task.Delay(3000, stoppingToken);
            }
        }
    }

    private async Task<ScheduleRunRecord> DispatchScheduleAsync(ScheduleRecord rec, string reason, CancellationToken ct)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var runRec = new ScheduleRunRecord
        {
            ScheduleId = rec.ScheduleId,
            TriggerReason = reason,
            StartedAtUtcMs = nowMs
        };

        var manual = reason == "manual";
        await _dbLock.WaitAsync(ct);
        try
        {
            using var tx = _conn!.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", rec.ScheduleId);
            cmd.CommandText = "SELECT * FROM schedules WHERE schedule_id=$id";
            using (var row = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct)) throw new InvalidOperationException("计划已删除");
                var current = ReadSchedule(row);
                if (!manual && (!current.Enabled || current.NextRunUtcMs != rec.NextRunUtcMs
                    || current.NextRunUtcMs is null || current.NextRunUtcMs > nowMs))
                {
                    runRec.Outcome = "superseded";
                    return runRec;
                }
                rec = current;
            }

            cmd.Parameters.AddWithValue("$now", nowMs);
            cmd.Parameters.AddWithValue("$payload", rec.TargetPayloadJson);
            cmd.Parameters.AddWithValue("$type", rec.TargetType);
            cmd.CommandText = "SELECT status FROM workflow_runs WHERE run_id=$previous";
            cmd.Parameters.AddWithValue("$previous", (object?)rec.LastWorkflowRunId ?? DBNull.Value);
            var active = await cmd.ExecuteScalarAsync(ct) as string;
            var overlap = active is "Running" or "Queued" or "Pausing" or "Paused" or "Cancelling" or "Finalizing" or "Reconciling";
            var missed = !manual && rec.MisfirePolicy == "skip" && rec.NextRunUtcMs < nowMs - 60000;
            if (!missed && overlap && rec.ConcurrencyPolicy == "replace" && active is "Queued" or "Paused")
            {
                cmd.CommandText = "UPDATE workflow_runs SET status='Cancelled',version=version+1,updated_at_utc=$now WHERE run_id=$previous";
                await cmd.ExecuteNonQueryAsync(ct);
                overlap = false;
            }
            if (missed)
                runRec.Outcome = "skipped_misfire";
            else if (overlap && rec.ConcurrencyPolicy != "allow")
                runRec.Outcome = "skipped_overlap";
            else
            {
                runRec.WorkflowRunId = Guid.NewGuid().ToString("N");
                cmd.Parameters.AddWithValue("$new", runRec.WorkflowRunId);
                cmd.Parameters.AddWithValue("$budget", rec.MaxTotalTokens);
                cmd.CommandText = "INSERT INTO workflow_runs(run_id,workflow_type,status,payload_json,max_total_tokens,created_at_utc,updated_at_utc) VALUES($new,$type,'Queued',$payload,$budget,$now,$now)";
                await cmd.ExecuteNonQueryAsync(ct);
                runRec.Outcome = "dispatched";
            }

            var once = rec.TriggerType == "oneshot";
            var next = manual ? rec.NextRunUtcMs : once ? null :
                ComputeNextRunMs(rec.TriggerType, rec.CronExpr, rec.IntervalSeconds, rec.UtcOffsetMinutes, rec.JitterSeconds);
            cmd.Parameters.AddWithValue("$next", (object?)next ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", manual ? rec.State : once ? "Completed" : "Scheduled");
            cmd.Parameters.AddWithValue("$run", (object?)runRec.WorkflowRunId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$reason", reason);
            cmd.Parameters.AddWithValue("$outcome", runRec.Outcome);
            runRec.FinishedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.Parameters.AddWithValue("$end", runRec.FinishedAtUtcMs);
            cmd.CommandText = @"UPDATE schedules SET state=$state,next_run_utc_ms=$next,
                last_workflow_run_id=COALESCE($run,last_workflow_run_id),last_run_utc_ms=$now,updated_at_utc_ms=$now
                WHERE schedule_id=$id;
                INSERT INTO schedule_runs(schedule_id,workflow_run_id,trigger_reason,outcome,started_at_utc_ms,finished_at_utc_ms)
                VALUES($id,$run,$reason,$outcome,$now,$end);";
            await cmd.ExecuteNonQueryAsync(ct);
            tx.Commit();
            return runRec;
        }
        finally { _dbLock.Release(); }
    }

    private async Task<List<ScheduleRecord>> GetDueSchedulesAsync(CancellationToken ct)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _dbLock.WaitAsync(ct);
        try
        {
            var list = new List<ScheduleRecord>();
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT * FROM schedules WHERE enabled = 1 AND state IN ('Scheduled', 'Retrying') AND next_run_utc_ms IS NOT NULL AND next_run_utc_ms <= $now ORDER BY next_run_utc_ms ASC LIMIT 10;";
            cmd.Parameters.AddWithValue("$now", nowMs);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadSchedule(r));
            return list;
        }
        finally { _dbLock.Release(); }
    }

    private async Task<int> ComputeWaitDelayMsAsync(CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT MIN(next_run_utc_ms) FROM schedules WHERE enabled = 1 AND state IN ('Scheduled', 'Retrying') AND next_run_utc_ms IS NOT NULL;";
            var obj = await cmd.ExecuteScalarAsync(ct);
            if (obj == null || obj == DBNull.Value) return 30_000;
            var nextMs = Convert.ToInt64(obj);
            var diff = nextMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return (int)Math.Clamp(diff, 500, 30_000);
        }
        finally { _dbLock.Release(); }
    }

    private static ScheduleRecord ReadSchedule(SqliteDataReader r) => new()
    {
        ScheduleId = r.GetString(0),
        Name = r.GetString(1),
        Enabled = r.GetInt32(2) != 0,
        State = r.GetString(3),
        TriggerType = r.GetString(4),
        CronExpr = r.IsDBNull(5) ? null : r.GetString(5),
        IntervalSeconds = r.GetInt32(6),
        UtcOffsetMinutes = r.GetInt32(7),
        JitterSeconds = r.GetInt32(8),
        ConcurrencyPolicy = r.GetString(9),
        MisfirePolicy = r.GetString(10),
        TargetType = r.GetString(11),
        TargetPayloadJson = r.GetString(12),
        MaxTotalTokens = r.GetInt64(13),
        MaxConsecutiveFailures = r.GetInt32(14),
        ConsecutiveFailures = r.GetInt32(15),
        NextRunUtcMs = r.IsDBNull(16) ? null : r.GetInt64(16),
        LastRunUtcMs = r.IsDBNull(17) ? null : r.GetInt64(17),
        LastWorkflowRunId = r.IsDBNull(18) ? null : r.GetString(18),
        LeaseUntilUtcMs = r.IsDBNull(19) ? null : r.GetInt64(19),
        CreatedAtUtcMs = r.GetInt64(20),
        UpdatedAtUtcMs = r.GetInt64(21)
    };
}
