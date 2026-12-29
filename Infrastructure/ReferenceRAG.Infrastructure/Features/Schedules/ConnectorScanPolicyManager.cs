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
using ReferenceRAG.Core.Features.Workflows;

namespace ReferenceRAG.Core.Features.Schedules;

public sealed class ConnectorScanPolicy
{
    public string KbId { get; set; } = string.Empty;
    public string ConnectorId { get; set; } = string.Empty;
    public string Mode { get; set; } = "Manual"; // Manual, AutoWatch, Scheduled, Hybrid
    public string? CronExpr { get; set; }
    public int IntervalMinutes { get; set; } = 60;
    public int DebounceMs { get; set; } = 5000;
    public int CooldownSeconds { get; set; } = 30;
    public string? LocalPath { get; set; }
    public string? BoundScheduleId { get; set; }
    public long UpdatedAtUtcMs { get; set; }
}

public interface IConnectorScanPolicyManager
{
    Task<ConnectorScanPolicy> GetPolicyAsync(string kbId, string connectorId, CancellationToken ct = default);
    Task<IReadOnlyList<ConnectorScanPolicy>> ListPoliciesAsync(string? kbId = null, CancellationToken ct = default);
    Task<ConnectorScanPolicy> SetPolicyAsync(ConnectorScanPolicy policy, CancellationToken ct = default);
}

/// <summary>
/// 知识库连接器增量扫描模式策略管理器：支持 Manual / AutoWatch / Scheduled / Hybrid 热切换。
/// AutoWatch/Hybrid 内置滑动防抖（DebounceMs + MaxWait=60s）与冷却期（CooldownSeconds），避免文件风暴抖动。
/// </summary>
public sealed class ConnectorScanPolicyManager : BackgroundService, IConnectorScanPolicyManager
{
    private readonly IDurableScheduleEngine _scheduleEngine;
    private readonly IDurableWorkflowEngine _workflowEngine;
    private readonly ILogger<ConnectorScanPolicyManager> _logger;
    private readonly string _dbPath;
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private readonly ConcurrentDictionary<string, WatcherEntry> _watchers = new(StringComparer.Ordinal);
    private SqliteConnection? _conn;

    private sealed class WatcherEntry : IDisposable
    {
        public required FileSystemWatcher Watcher { get; init; }
        public Timer? DebounceTimer;
        public long Generation;
        public long FirstEventMs;
        public long LastDispatchMs;
        public void Dispose()
        {
            lock (this) { Generation++; DebounceTimer?.Dispose(); }
            Watcher.EnableRaisingEvents = false;
            Watcher.Dispose();
        }
    }

    public ConnectorScanPolicyManager(
        IDurableScheduleEngine scheduleEngine,
        IDurableWorkflowEngine workflowEngine,
        ILogger<ConnectorScanPolicyManager> logger)
    {
        _scheduleEngine = scheduleEngine;
        _workflowEngine = workflowEngine;
        _logger = logger;
        _dbPath = workflowEngine.DatabasePath;
    }

    private async Task EnsureDbAsync(CancellationToken ct)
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
                PRAGMA busy_timeout=5000;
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

    public async Task<ConnectorScanPolicy> GetPolicyAsync(string kbId, string connectorId, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = "SELECT * FROM connector_scan_policies WHERE kb_id = $kb AND connector_id = $cid LIMIT 1;";
            cmd.Parameters.AddWithValue("$kb", kbId);
            cmd.Parameters.AddWithValue("$cid", connectorId);
            using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) return ReadPolicy(r);
            return new ConnectorScanPolicy { KbId = kbId, ConnectorId = connectorId, Mode = "Manual" };
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<ConnectorScanPolicy>> ListPoliciesAsync(string? kbId = null, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        await _dbLock.WaitAsync(ct);
        try
        {
            var list = new List<ConnectorScanPolicy>();
            using var cmd = _conn!.CreateCommand();
            if (string.IsNullOrWhiteSpace(kbId))
                cmd.CommandText = "SELECT * FROM connector_scan_policies ORDER BY updated_at_utc_ms DESC;";
            else
            {
                cmd.CommandText = "SELECT * FROM connector_scan_policies WHERE kb_id = $kb ORDER BY updated_at_utc_ms DESC;";
                cmd.Parameters.AddWithValue("$kb", kbId);
            }
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadPolicy(r));
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public async Task<ConnectorScanPolicy> SetPolicyAsync(ConnectorScanPolicy policy, CancellationToken ct = default)
    {
        await EnsureDbAsync(ct);
        var mode = NormalizeMode(policy.Mode);
        policy.Mode = mode;
        policy.DebounceMs = Math.Clamp(policy.DebounceMs <= 0 ? 5000 : policy.DebounceMs, 500, 60_000);
        policy.CooldownSeconds = Math.Clamp(policy.CooldownSeconds <= 0 ? 30 : policy.CooldownSeconds, 5, 3600);
        policy.IntervalMinutes = Math.Clamp(policy.IntervalMinutes <= 0 ? 60 : policy.IntervalMinutes, 1, 10080);

        var existing = await GetPolicyAsync(policy.KbId, policy.ConnectorId, ct);
        var boundScheduleId = existing.BoundScheduleId;

        // 1. Manage auto-bound kb_sync schedule for Scheduled / Hybrid modes
        if (mode is "Scheduled" or "Hybrid")
        {
            var payloadJson = JsonSerializer.Serialize(new
            {
                knowledgeBaseId = policy.KbId,
                connectorIds = new[] { policy.ConnectorId }
            });
            var schedReq = new CreateScheduleRequest
            {
                Name = $"[AutoScan:{mode}] {policy.KbId}/{policy.ConnectorId}",
                Enabled = true,
                TriggerType = !string.IsNullOrWhiteSpace(policy.CronExpr) ? "cron" : "interval",
                CronExpr = policy.CronExpr,
                IntervalSeconds = policy.IntervalMinutes * 60,
                ConcurrencyPolicy = "forbid",
                TargetType = "kb_sync",
                TargetPayloadJson = payloadJson
            };

            if (!string.IsNullOrWhiteSpace(boundScheduleId))
            {
                var updated = await _scheduleEngine.UpdateAsync(boundScheduleId, schedReq, ct);
                if (updated == null)
                    boundScheduleId = (await _scheduleEngine.CreateAsync(schedReq, ct)).ScheduleId;
            }
            else
            {
                boundScheduleId = (await _scheduleEngine.CreateAsync(schedReq, ct)).ScheduleId;
            }
        }
        else if (!string.IsNullOrWhiteSpace(boundScheduleId))
        {
            await _scheduleEngine.PauseAsync(boundScheduleId, ct);
        }

        policy.BoundScheduleId = boundScheduleId;
        policy.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 2. Persist policy
        await _dbLock.WaitAsync(ct);
        try
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = """
                INSERT INTO connector_scan_policies (
                    kb_id, connector_id, mode, cron_expr, interval_minutes, debounce_ms, cooldown_seconds,
                    local_path, bound_schedule_id, updated_at_utc_ms
                ) VALUES ($kb, $cid, $m, $cron, $intv, $deb, $cd, $lp, $bsid, $now)
                ON CONFLICT(kb_id, connector_id) DO UPDATE SET
                    mode = excluded.mode,
                    cron_expr = excluded.cron_expr,
                    interval_minutes = excluded.interval_minutes,
                    debounce_ms = excluded.debounce_ms,
                    cooldown_seconds = excluded.cooldown_seconds,
                    local_path = excluded.local_path,
                    bound_schedule_id = excluded.bound_schedule_id,
                    updated_at_utc_ms = excluded.updated_at_utc_ms;
                """;
            cmd.Parameters.AddWithValue("$kb", policy.KbId);
            cmd.Parameters.AddWithValue("$cid", policy.ConnectorId);
            cmd.Parameters.AddWithValue("$m", policy.Mode);
            cmd.Parameters.AddWithValue("$cron", (object?)policy.CronExpr ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$intv", policy.IntervalMinutes);
            cmd.Parameters.AddWithValue("$deb", policy.DebounceMs);
            cmd.Parameters.AddWithValue("$cd", policy.CooldownSeconds);
            cmd.Parameters.AddWithValue("$lp", (object?)policy.LocalPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bsid", (object?)policy.BoundScheduleId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", policy.UpdatedAtUtcMs);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }

        // 3. Hot-apply FileSystemWatcher for AutoWatch / Hybrid modes
        ApplyWatcher(policy);
        return policy;
    }

    private void ApplyWatcher(ConnectorScanPolicy policy)
    {
        var key = $"{policy.KbId}:{policy.ConnectorId}";
        if (_watchers.TryRemove(key, out var old))
            old.Dispose();

        if (policy.Mode is not ("AutoWatch" or "Hybrid")) return;
        if (string.IsNullOrWhiteSpace(policy.LocalPath) || !Directory.Exists(policy.LocalPath)) return;

        try
        {
            var fsw = new FileSystemWatcher(policy.LocalPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            var entry = new WatcherEntry { Watcher = fsw };

            void OnFsEvent(object _, FileSystemEventArgs e)
            {
                lock (entry)
                {
                    if (!_watchers.TryGetValue(key, out var current) || current != entry) return;
                    var now = Environment.TickCount64;
                    if (entry.FirstEventMs == 0) entry.FirstEventMs = now;
                    var due = Math.Min(now + policy.DebounceMs, entry.FirstEventMs + 60000);
                    if (entry.LastDispatchMs > 0) due = Math.Max(due, entry.LastDispatchMs + policy.CooldownSeconds * 1000L);
                    var generation = ++entry.Generation;
                    entry.DebounceTimer?.Dispose();
                    entry.DebounceTimer = new Timer(state =>
                    {
                        lock (entry)
                        {
                            if (entry.Generation != generation || !_watchers.TryGetValue(key, out var live) || live != entry) return;
                            entry.FirstEventMs = 0;
                            entry.LastDispatchMs = Environment.TickCount64;
                        }
                        _ = DispatchAsync();
                    }, null, Math.Max(1L, due - now), Timeout.Infinite);
                }
            }

            async Task DispatchAsync()
            {
                try
                {
                    var payload = JsonSerializer.Serialize(new { knowledgeBaseId = policy.KbId, connectorIds = new[] { policy.ConnectorId } });
                    await _workflowEngine.StartRunAsync("kb_sync", payload, 100_000, CancellationToken.None);
                }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "监听派发失败，将在冷却后补扫");
                    OnFsEvent(fsw, null!);
                }
            }

            fsw.Error += (_, _) => OnFsEvent(fsw, null!);
            fsw.Changed += OnFsEvent;
            fsw.Created += OnFsEvent;
            fsw.Deleted += OnFsEvent;
            fsw.Renamed += (s, e) => OnFsEvent(s, e);
            _watchers[key] = entry;
            fsw.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ConnectorScanPolicyManager] Failed to start FileSystemWatcher on {Path}", policy.LocalPath);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await EnsureDbAsync(stoppingToken);
        var policies = await ListPoliciesAsync(null, stoppingToken);
        foreach (var p in policies) ApplyWatcher(p);
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    public override void Dispose()
    {
        foreach (var kv in _watchers) kv.Value.Dispose();
        _watchers.Clear();
        base.Dispose();
    }

    private static string NormalizeMode(string? mode) => (mode ?? "Manual").Trim().ToLowerInvariant() switch
    {
        "autowatch" or "auto_watch" or "watch" => "AutoWatch",
        "scheduled" or "cron" => "Scheduled",
        "hybrid" => "Hybrid",
        _ => "Manual"
    };

    private static ConnectorScanPolicy ReadPolicy(SqliteDataReader r) => new()
    {
        KbId = r.GetString(0),
        ConnectorId = r.GetString(1),
        Mode = r.GetString(2),
        CronExpr = r.IsDBNull(3) ? null : r.GetString(3),
        IntervalMinutes = r.GetInt32(4),
        DebounceMs = r.GetInt32(5),
        CooldownSeconds = r.GetInt32(6),
        LocalPath = r.IsDBNull(7) ? null : r.GetString(7),
        BoundScheduleId = r.IsDBNull(8) ? null : r.GetString(8),
        UpdatedAtUtcMs = r.GetInt64(9)
    };
}

public static class DurableScheduleExtensions
{
    public static IServiceCollection AddDurableScheduling(this IServiceCollection services)
    {
        services.AddSingleton<DurableScheduleEngine>();
        services.AddSingleton<IDurableScheduleEngine>(sp => sp.GetRequiredService<DurableScheduleEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<DurableScheduleEngine>());

        services.AddSingleton<ConnectorScanPolicyManager>();
        services.AddSingleton<IConnectorScanPolicyManager>(sp => sp.GetRequiredService<ConnectorScanPolicyManager>());
        services.AddHostedService(sp => sp.GetRequiredService<ConnectorScanPolicyManager>());
        return services;
    }
}
