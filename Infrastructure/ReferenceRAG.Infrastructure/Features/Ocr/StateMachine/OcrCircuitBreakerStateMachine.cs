using System;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.StateMachine;

/// <summary>
/// OCR 引擎健康熔断状态机 (Tier 1B Health FSM: Closed <-> Open <-> HalfOpen)
/// 避免远端 VLM 限流/宕机或端侧引擎连续故障时引发请求雪崩与长时间超时阻塞。
/// </summary>
public sealed class OcrCircuitBreakerStateMachine
{
    private readonly int _failureThreshold;
    private readonly TimeSpan _cooldownDuration;
    private readonly ILogger<OcrCircuitBreakerStateMachine>? _logger;
    private readonly ConcurrentDictionary<string, EngineHealthBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);

    private sealed class EngineHealthBucket
    {
        public readonly object Gate = new();
        public OcrCircuitState State = OcrCircuitState.Closed;
        public int ConsecutiveFailures;
        public DateTime? OpenedAtUtc;
        public bool HalfOpenProbeInFlight;
    }

    public OcrCircuitBreakerStateMachine(
        int failureThreshold = 3,
        TimeSpan? cooldownDuration = null,
        ILogger<OcrCircuitBreakerStateMachine>? logger = null)
    {
        _failureThreshold = Math.Max(1, failureThreshold);
        _cooldownDuration = cooldownDuration ?? TimeSpan.FromSeconds(30);
        _logger = logger;
    }

    public bool AllowRequest(string engineId)
    {
        var bucket = _buckets.GetOrAdd(engineId, _ => new EngineHealthBucket());
        lock (bucket.Gate)
        {
            if (bucket.State == OcrCircuitState.Closed)
            {
                return true;
            }

            if (bucket.State == OcrCircuitState.Open)
            {
                var elapsed = DateTime.UtcNow - (bucket.OpenedAtUtc ?? DateTime.MinValue);
                if (elapsed >= _cooldownDuration)
                {
                    bucket.State = OcrCircuitState.HalfOpen;
                    bucket.HalfOpenProbeInFlight = true;
                    _logger?.LogInformation("[OcrCircuitBreaker] 引擎 {EngineId} 冷却期结束，跃迁至 HalfOpen 探测态", engineId);
                    return true;
                }

                return false;
            }

            // HalfOpen 态仅放行单个探测请求，其余并发请求快速避让至备用引擎
            if (!bucket.HalfOpenProbeInFlight)
            {
                bucket.HalfOpenProbeInFlight = true;
                return true;
            }

            return false;
        }
    }

    public void RecordSuccess(string engineId)
    {
        var bucket = _buckets.GetOrAdd(engineId, _ => new EngineHealthBucket());
        lock (bucket.Gate)
        {
            if (bucket.State != OcrCircuitState.Closed)
            {
                _logger?.LogInformation("[OcrCircuitBreaker] 引擎 {EngineId} 恢复健康，熔断器关闭 (Closed)", engineId);
            }

            bucket.State = OcrCircuitState.Closed;
            bucket.ConsecutiveFailures = 0;
            bucket.OpenedAtUtc = null;
            bucket.HalfOpenProbeInFlight = false;
        }
    }

    public void RecordFailure(string engineId, string? reason = null)
    {
        var bucket = _buckets.GetOrAdd(engineId, _ => new EngineHealthBucket());
        lock (bucket.Gate)
        {
            bucket.HalfOpenProbeInFlight = false;
            bucket.ConsecutiveFailures++;

            if (bucket.State == OcrCircuitState.HalfOpen || bucket.ConsecutiveFailures >= _failureThreshold)
            {
                if (bucket.State != OcrCircuitState.Open)
                {
                    _logger?.LogWarning(
                        "[OcrCircuitBreaker] 引擎 {EngineId} 连续失败 {Count} 次，熔断开启 (Open {Cooldown}s): {Reason}",
                        engineId, bucket.ConsecutiveFailures, _cooldownDuration.TotalSeconds, reason ?? "未知异常");
                }

                bucket.State = OcrCircuitState.Open;
                bucket.OpenedAtUtc = DateTime.UtcNow;
            }
        }
    }

    public (OcrCircuitState State, int ConsecutiveFailures, double CooldownRemainingSeconds) GetSnapshot(string engineId)
    {
        if (!_buckets.TryGetValue(engineId, out var bucket))
        {
            return (OcrCircuitState.Closed, 0, 0);
        }

        lock (bucket.Gate)
        {
            if (bucket.State == OcrCircuitState.Open && bucket.OpenedAtUtc.HasValue)
            {
                var remaining = (_cooldownDuration - (DateTime.UtcNow - bucket.OpenedAtUtc.Value)).TotalSeconds;
                if (remaining <= 0)
                {
                    return (OcrCircuitState.HalfOpen, bucket.ConsecutiveFailures, 0);
                }

                return (OcrCircuitState.Open, bucket.ConsecutiveFailures, Math.Round(remaining, 1));
            }

            return (bucket.State, bucket.ConsecutiveFailures, 0);
        }
    }
}
