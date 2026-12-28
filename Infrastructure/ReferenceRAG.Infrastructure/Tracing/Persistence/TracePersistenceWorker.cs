using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReferenceRAG.Core.Tracing.Persistence;

/// <summary>
/// Managed background worker & non-blocking hot-path trace recorder.
/// Combines BoundedChannel buffering, micro-batching, FSM circuit breaking,
/// fallback writing, periodic retention cleanup, and bounded graceful draining.
/// </summary>
public sealed class TracePersistenceWorker : BackgroundService, ITraceRecorder
{
    private readonly TracePersistenceOptions _options;
    private readonly TracePersistenceStateMachine _fsm;
    private readonly ITraceSamplingStrategy _sampling;
    private readonly ITraceSanitizationStrategy _sanitization;
    private readonly ITraceStorageAdapter _primaryAdapter;
    private readonly ITraceStorageAdapter? _fallbackAdapter;
    private readonly ITraceRetentionStrategy _retention;
    private readonly ILogger<TracePersistenceWorker>? _logger;
    private readonly Channel<TraceEnvelope> _channel;

    private long _totalEnqueued;
    private long _totalPersisted;
    private long _totalSampledOut;
    private long _totalDroppedQueueFull;
    private long _totalDroppedCircuitOpen;
    private long _totalFlushFailures;
    private long _totalFallbackWrites;
    private long _lastFlushDurationMs;
    private long _cachedDbSizeBytes;

    /// <summary>Ambient singleton reference for background workers instantiated outside DI.</summary>
    public static ITraceRecorder? AmbientRecorder { get; private set; }

    public TracePersistenceWorker(
        TracePersistenceOptions options,
        TracePersistenceStateMachine fsm,
        ITraceSamplingStrategy sampling,
        ITraceSanitizationStrategy sanitization,
        ITraceStorageAdapter primaryAdapter,
        ITraceRetentionStrategy retention,
        ITraceStorageAdapter? fallbackAdapter = null,
        ILogger<TracePersistenceWorker>? logger = null)
    {
        _options = options;
        _fsm = fsm;
        _sampling = sampling;
        _sanitization = sanitization;
        _primaryAdapter = primaryAdapter;
        _fallbackAdapter = fallbackAdapter;
        _retention = retention;
        _logger = logger;

        var capacity = Math.Max(64, options.QueueCapacity);
        _channel = Channel.CreateBounded<TraceEnvelope>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        AmbientRecorder = this;
    }

    public bool TryRecord(TraceEnvelope envelope)
    {
        if (!_options.Enabled || envelope.Chain == null)
            return false;

        var state = _fsm.CurrentState;
        if (state == TracePersistenceState.CircuitOpen)
        {
            if (!_fsm.TryTransitionToRecovering())
            {
                Interlocked.Increment(ref _totalDroppedCircuitOpen);
                return false;
            }
            state = TracePersistenceState.Recovering;
        }

        var decision = _sampling.ShouldPersist(envelope, state);
        if (!decision.ShouldPersist)
        {
            Interlocked.Increment(ref _totalSampledOut);
            return false;
        }

        if (_channel.Writer.TryWrite(envelope))
        {
            Interlocked.Increment(ref _totalEnqueued);
            UpdateQueueWatermark();
            return true;
        }

        Interlocked.Increment(ref _totalDroppedQueueFull);
        _fsm.OnEnqueueDropped();
        return false;
    }

    public TracePersistenceHealth GetHealthSnapshot() => new()
    {
        Enabled = _options.Enabled,
        Adapter = _primaryAdapter.Name,
        State = _fsm.CurrentState.ToString(),
        QueueCount = _channel.Reader.Count,
        QueueCapacity = Math.Max(64, _options.QueueCapacity),
        TotalEnqueued = Interlocked.Read(ref _totalEnqueued),
        TotalPersisted = Interlocked.Read(ref _totalPersisted),
        TotalSampledOut = Interlocked.Read(ref _totalSampledOut),
        TotalDroppedQueueFull = Interlocked.Read(ref _totalDroppedQueueFull),
        TotalDroppedCircuitOpen = Interlocked.Read(ref _totalDroppedCircuitOpen),
        TotalFlushFailures = Interlocked.Read(ref _totalFlushFailures),
        TotalFallbackWrites = Interlocked.Read(ref _totalFallbackWrites),
        LastFlushDurationMs = Interlocked.Read(ref _lastFlushDurationMs),
        LastError = _fsm.LastError,
        DatabaseSizeMb = Math.Round(Interlocked.Read(ref _cachedDbSizeBytes) / (1024.0 * 1024.0), 3)
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _fsm.CompleteStop();
            return;
        }

        try
        {
            await _primaryAdapter.InitializeAsync(stoppingToken);
            if (_fallbackAdapter != null)
                await _fallbackAdapter.InitializeAsync(stoppingToken);
            _fsm.MarkInitialized();
            await RefreshDbSizeAsync(stoppingToken);
        }
        catch (Exception ex)
        {
            _fsm.MarkInitializationFailed(ex);
            _logger?.LogWarning(ex, "[TracePersistence] 初始化失败，进入熔断状态（不影响主检索链路）");
        }

        var batchSize = Math.Max(1, _options.BatchSize);
        var flushInterval = TimeSpan.FromMilliseconds(Math.Max(50, _options.FlushIntervalMs));
        var cleanupInterval = TimeSpan.FromMinutes(Math.Max(1, _options.Retention.CleanupIntervalMinutes));
        var lastCleanup = DateTimeOffset.UtcNow;
        var batch = new List<TraceEnvelope>(batchSize);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                batch.Clear();

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                delayCts.CancelAfter(flushInterval);

                try
                {
                    if (await _channel.Reader.WaitToReadAsync(delayCts.Token))
                    {
                        var effectiveBatchLimit = _fsm.CurrentState == TracePersistenceState.Backpressure
                            ? batchSize * 2
                            : batchSize;

                        while (batch.Count < effectiveBatchLimit && _channel.Reader.TryRead(out var item))
                        {
                            batch.Add(item);
                        }
                    }
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Flush interval elapsed
                }

                if (batch.Count > 0)
                {
                    await FlushBatchAsync(batch, stoppingToken);
                }

                if (DateTimeOffset.UtcNow - lastCleanup >= cleanupInterval)
                {
                    lastCleanup = DateTimeOffset.UtcNow;
                    await RunMaintenanceAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _channel.Writer.TryComplete();

        if (_options.Enabled && _fsm.BeginDrain())
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(200, _options.DrainTimeoutMs)));

            var remaining = new List<TraceEnvelope>();
            while (_channel.Reader.TryRead(out var item))
                remaining.Add(item);

            if (remaining.Count > 0)
            {
                try
                {
                    await FlushBatchAsync(remaining, drainCts.Token);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[TracePersistence] 优雅停机排空超时或失败，丢弃剩余 {Count} 条", remaining.Count);
                }
            }
        }

        _fsm.CompleteStop();
        await base.StopAsync(cancellationToken);
    }

    private async Task FlushBatchAsync(List<TraceEnvelope> envelopes, CancellationToken ct)
    {
        var records = new List<SanitizedTraceRecord>(envelopes.Count);
        foreach (var env in envelopes)
        {
            try
            {
                records.Add(_sanitization.Sanitize(env));
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[TracePersistence] 单条脱敏序列化失败，已跳过");
            }
        }

        if (records.Count == 0) return;

        var sw = Stopwatch.StartNew();
        try
        {
            await _primaryAdapter.WriteBatchAsync(records, ct);
            sw.Stop();
            Interlocked.Exchange(ref _lastFlushDurationMs, sw.ElapsedMilliseconds);
            Interlocked.Add(ref _totalPersisted, records.Count);
            _fsm.OnFlushSuccess(sw.ElapsedMilliseconds, GetQueueFillRatio());
        }
        catch (Exception ex)
        {
            sw.Stop();
            Interlocked.Exchange(ref _lastFlushDurationMs, sw.ElapsedMilliseconds);
            Interlocked.Increment(ref _totalFlushFailures);
            _fsm.OnFlushFailure(ex);
            _logger?.LogWarning(ex, "[TracePersistence] 主适配器写入失败（批次 {Count} 条），当前状态={State}",
                records.Count, _fsm.CurrentState);

            if (_fallbackAdapter != null)
            {
                try
                {
                    await _fallbackAdapter.WriteBatchAsync(records, ct);
                    Interlocked.Add(ref _totalFallbackWrites, records.Count);
                }
                catch (Exception fbEx)
                {
                    _logger?.LogDebug(fbEx, "[TracePersistence] 兜底适配器写入失败");
                }
            }
        }
    }

    private async Task RunMaintenanceAsync(CancellationToken ct)
    {
        if (_fsm.CurrentState is TracePersistenceState.CircuitOpen or TracePersistenceState.Draining or TracePersistenceState.Stopped)
            return;

        try
        {
            var purged = await _retention.ExecuteCleanupAsync(_primaryAdapter, ct);
            await RefreshDbSizeAsync(ct);
            if (purged > 0)
            {
                _logger?.LogInformation("[TracePersistence] 定期淘汰清理完成，删除 {Purged} 条过期/超额记录", purged);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[TracePersistence] 定期维护任务异常（非致命）");
        }
    }

    private async Task RefreshDbSizeAsync(CancellationToken ct)
    {
        try
        {
            var bytes = await _primaryAdapter.GetDatabaseSizeBytesAsync(ct);
            Interlocked.Exchange(ref _cachedDbSizeBytes, bytes);
        }
        catch
        {
            // Ignore
        }
    }

    private void UpdateQueueWatermark()
    {
        _fsm.OnQueueWatermark(GetQueueFillRatio());
    }

    private double GetQueueFillRatio()
    {
        var cap = Math.Max(1, _options.QueueCapacity);
        return (double)_channel.Reader.Count / cap;
    }
}
