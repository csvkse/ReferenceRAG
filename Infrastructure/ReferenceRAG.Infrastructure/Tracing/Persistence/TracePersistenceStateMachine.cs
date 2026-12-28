using System;

namespace ReferenceRAG.Core.Tracing.Persistence;

/// <summary>
/// Thread-safe finite state machine governing trace persistence health, backpressure,
/// circuit breaking with exponential backoff, recovery probing, and graceful draining.
/// </summary>
public sealed class TracePersistenceStateMachine
{
    private readonly object _gate = new();
    private readonly int _failureThreshold;
    private readonly int _slowFlushThresholdMs;
    private readonly TimeSpan _baseCooldown;
    private readonly TimeSpan _maxCooldown;
    private readonly Func<DateTimeOffset> _clock;

    private TracePersistenceState _state = TracePersistenceState.Initializing;
    private int _consecutiveFailures;
    private int _consecutiveHealthyFlushes;
    private int _circuitOpenCount;
    private DateTimeOffset _circuitOpenedAt = DateTimeOffset.MinValue;
    private string? _lastError;

    public TracePersistenceStateMachine(
        TracePersistenceOptions options,
        Func<DateTimeOffset>? clock = null)
    {
        _failureThreshold = Math.Max(1, options.CircuitFailureThreshold);
        _slowFlushThresholdMs = Math.Max(50, options.SlowFlushThresholdMs);
        _baseCooldown = TimeSpan.FromSeconds(Math.Max(1, options.CircuitBaseCooldownSeconds));
        _maxCooldown = TimeSpan.FromSeconds(Math.Max(options.CircuitBaseCooldownSeconds, options.CircuitMaxCooldownSeconds));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TracePersistenceState CurrentState
    {
        get { lock (_gate) { return _state; } }
    }

    public string? LastError
    {
        get { lock (_gate) { return _lastError; } }
    }

    public void MarkInitialized()
    {
        lock (_gate)
        {
            if (_state == TracePersistenceState.Initializing)
            {
                _state = TracePersistenceState.Healthy;
                _consecutiveFailures = 0;
                _consecutiveHealthyFlushes = 0;
                _lastError = null;
            }
        }
    }

    public void MarkInitializationFailed(Exception ex)
    {
        lock (_gate)
        {
            _lastError = ex.Message;
            OpenCircuitLocked();
        }
    }

    public void OnQueueWatermark(double fillRatio)
    {
        lock (_gate)
        {
            if (_state == TracePersistenceState.Healthy && fillRatio >= 0.70)
            {
                _state = TracePersistenceState.Backpressure;
            }
            else if (_state == TracePersistenceState.Backpressure && fillRatio <= 0.40)
            {
                _state = TracePersistenceState.Healthy;
            }
        }
    }

    public void OnEnqueueDropped()
    {
        lock (_gate)
        {
            if (_state is TracePersistenceState.Healthy or TracePersistenceState.Backpressure)
            {
                _state = TracePersistenceState.Degraded;
                _consecutiveHealthyFlushes = 0;
            }
        }
    }

    public void OnFlushSuccess(long elapsedMs, double queueFillRatio)
    {
        lock (_gate)
        {
            if (_state is TracePersistenceState.Draining or TracePersistenceState.Stopped)
                return;

            _consecutiveFailures = 0;
            _lastError = null;

            if (_state == TracePersistenceState.Recovering)
            {
                _circuitOpenCount = 0;
                _consecutiveHealthyFlushes = 0;
                _state = queueFillRatio >= 0.70
                    ? TracePersistenceState.Backpressure
                    : TracePersistenceState.Healthy;
                return;
            }

            if (elapsedMs > _slowFlushThresholdMs)
            {
                _consecutiveHealthyFlushes = 0;
                if (_state is TracePersistenceState.Healthy or TracePersistenceState.Backpressure)
                {
                    _state = TracePersistenceState.Degraded;
                }
                return;
            }

            if (_state == TracePersistenceState.Degraded)
            {
                _consecutiveHealthyFlushes++;
                if (_consecutiveHealthyFlushes >= 3)
                {
                    _consecutiveHealthyFlushes = 0;
                    _state = queueFillRatio >= 0.70
                        ? TracePersistenceState.Backpressure
                        : TracePersistenceState.Healthy;
                }
            }
            else if (_state == TracePersistenceState.Backpressure && queueFillRatio <= 0.40)
            {
                _state = TracePersistenceState.Healthy;
            }
        }
    }

    public void OnFlushFailure(Exception ex)
    {
        lock (_gate)
        {
            if (_state is TracePersistenceState.Draining or TracePersistenceState.Stopped)
                return;

            _lastError = ex.Message;
            _consecutiveHealthyFlushes = 0;
            _consecutiveFailures++;

            if (_state == TracePersistenceState.Recovering || _consecutiveFailures >= _failureThreshold)
            {
                OpenCircuitLocked();
            }
            else
            {
                _state = TracePersistenceState.Degraded;
            }
        }
    }

    /// <summary>
    /// Checks whether a CircuitOpen state has elapsed its exponential cooldown window
    /// and transitions to Recovering for a single probe batch.
    /// </summary>
    public bool TryTransitionToRecovering()
    {
        lock (_gate)
        {
            if (_state != TracePersistenceState.CircuitOpen)
                return false;

            var multiplier = Math.Pow(2, Math.Min(6, Math.Max(0, _circuitOpenCount - 1)));
            var cooldown = TimeSpan.FromTicks(Math.Min(
                _maxCooldown.Ticks,
                (long)(_baseCooldown.Ticks * multiplier)));

            if (_clock() - _circuitOpenedAt >= cooldown)
            {
                _state = TracePersistenceState.Recovering;
                return true;
            }

            return false;
        }
    }

    public bool BeginDrain()
    {
        lock (_gate)
        {
            if (_state is TracePersistenceState.CircuitOpen or TracePersistenceState.Recovering or TracePersistenceState.Stopped)
            {
                _state = TracePersistenceState.Stopped;
                return false;
            }

            _state = TracePersistenceState.Draining;
            return true;
        }
    }

    public void CompleteStop()
    {
        lock (_gate)
        {
            _state = TracePersistenceState.Stopped;
        }
    }

    private void OpenCircuitLocked()
    {
        _state = TracePersistenceState.CircuitOpen;
        _circuitOpenCount++;
        _circuitOpenedAt = _clock();
    }
}
