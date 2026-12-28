using System;

namespace ReferenceRAG.Core.Features.Codebase;

public enum RepoSyncState
{
    Idle = 0,
    Debouncing = 1,
    BurstThrottled = 2,
    Scanning = 3,
    Indexing = 4,
    Cooldown = 5,
    Degraded = 6
}

/// <summary>
/// Thread-safe FSM governing repository sync debouncing and branch-switch burst throttling.
/// </summary>
public sealed class RepoSyncDebounceStateMachine
{
    private readonly object _gate = new();
    private readonly int _burstFileThreshold;
    private readonly TimeSpan _debounceWindow;
    private readonly TimeSpan _burstCooldown;
    private readonly Func<DateTimeOffset> _clock;

    private RepoSyncState _state = RepoSyncState.Idle;
    private int _pendingEvents;
    private int _consecutiveFailures;
    private DateTimeOffset _lastEventAt = DateTimeOffset.MinValue;
    private DateTimeOffset _stateEnteredAt = DateTimeOffset.MinValue;

    public RepoSyncDebounceStateMachine(
        int burstFileThreshold = 500,
        int debounceWindowMs = 3000,
        int burstCooldownMs = 8000,
        Func<DateTimeOffset>? clock = null)
    {
        _burstFileThreshold = Math.Max(10, burstFileThreshold);
        _debounceWindow = TimeSpan.FromMilliseconds(Math.Max(100, debounceWindowMs));
        _burstCooldown = TimeSpan.FromMilliseconds(Math.Max(500, burstCooldownMs));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public RepoSyncState CurrentState { get { lock (_gate) return _state; } }
    public int PendingEvents { get { lock (_gate) return _pendingEvents; } }

    public void OnFileChanged(int count = 1)
    {
        lock (_gate)
        {
            var now = _clock();
            _lastEventAt = now;
            _pendingEvents += Math.Max(1, count);

            if (_state is RepoSyncState.Idle or RepoSyncState.Cooldown)
            {
                _state = _pendingEvents > _burstFileThreshold
                    ? RepoSyncState.BurstThrottled
                    : RepoSyncState.Debouncing;
                _stateEnteredAt = now;
            }
            else if (_state == RepoSyncState.Debouncing && _pendingEvents > _burstFileThreshold)
            {
                _state = RepoSyncState.BurstThrottled;
                _stateEnteredAt = now;
            }
        }
    }

    public bool TryBeginScan()
    {
        lock (_gate)
        {
            var now = _clock();
            if (_state == RepoSyncState.Debouncing && now - _lastEventAt >= _debounceWindow)
            {
                _state = RepoSyncState.Scanning;
                _stateEnteredAt = now;
                _pendingEvents = 0;
                return true;
            }

            if (_state == RepoSyncState.BurstThrottled && now - _lastEventAt >= _burstCooldown)
            {
                _state = RepoSyncState.Scanning;
                _stateEnteredAt = now;
                _pendingEvents = 0;
                return true;
            }

            return false;
        }
    }

    public void MarkIndexing(bool hasChanges)
    {
        lock (_gate)
        {
            _state = hasChanges ? RepoSyncState.Indexing : RepoSyncState.Idle;
            _stateEnteredAt = _clock();
        }
    }

    public void MarkCompleted()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _state = RepoSyncState.Cooldown;
            _stateEnteredAt = _clock();
        }
    }

    public void MarkFailure()
    {
        lock (_gate)
        {
            _consecutiveFailures++;
            _state = _consecutiveFailures >= 3 ? RepoSyncState.Degraded : RepoSyncState.Cooldown;
            _stateEnteredAt = _clock();
        }
    }

    public void CompleteCooldown()
    {
        lock (_gate)
        {
            if (_state is RepoSyncState.Cooldown or RepoSyncState.Degraded)
            {
                _state = _pendingEvents > 0 ? RepoSyncState.Debouncing : RepoSyncState.Idle;
                _stateEnteredAt = _clock();
            }
        }
    }
}
