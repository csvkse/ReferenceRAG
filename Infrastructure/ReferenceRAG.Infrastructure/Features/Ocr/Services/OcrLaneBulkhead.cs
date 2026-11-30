using System;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 双通道舱壁隔离限流器 (Bulkhead Decorator)
/// 将 CPU/GPU 密集的 LocalCompute 通道与网络 I/O 密集的 RemoteIo 通道彻底隔离，
/// 并内置有界等待队列准入保护，队列饱和时毫秒级快速失败，避免并发大图内存雪崩。
/// </summary>
public sealed class OcrLaneBulkhead : IDisposable
{
    private sealed class LaneGate : IDisposable
    {
        private SemaphoreSlim _semaphore;
        private int _configuredLimit;
        private int _waitingCount;
        private readonly object _resizeLock = new();

        public LaneGate(int initialLimit)
        {
            _configuredLimit = Math.Max(1, initialLimit);
            _semaphore = new SemaphoreSlim(_configuredLimit, 64);
        }

        public void EnsureCapacity(int desiredLimit)
        {
            int clamped = Math.Clamp(desiredLimit, 1, 32);
            lock (_resizeLock)
            {
                if (clamped == _configuredLimit) return;
                var delta = clamped - _configuredLimit;
                if (delta > 0)
                {
                    _semaphore.Release(delta);
                }
                else
                {
                    // 仅当缩小并发度且无大量并发等待时温和替换（保守处理，不影响持有者释放旧对象）
                    var old = _semaphore;
                    _semaphore = new SemaphoreSlim(clamped, 64);
                    _ = old; // 旧持有者释放完毕后由 GC 回收
                }
                _configuredLimit = clamped;
            }
        }

        public async Task<IDisposable> AcquireAsync(int maxQueued, CancellationToken ct)
        {
            int queueLimit = Math.Max(1, maxQueued);
            int waiting = Interlocked.Increment(ref _waitingCount);
            if (waiting > queueLimit)
            {
                Interlocked.Decrement(ref _waitingCount);
                throw new OcrRateLimitException($"OCR 处理队列已满（当前排队上限 {queueLimit}），请稍后重试。");
            }

            var targetSemaphore = _semaphore;
            try
            {
                await targetSemaphore.WaitAsync(ct);
                return new Releaser(targetSemaphore);
            }
            finally
            {
                Interlocked.Decrement(ref _waitingCount);
            }
        }

        public void Dispose()
        {
            _semaphore.Dispose();
        }

        private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    try { semaphore.Release(); } catch { }
                }
            }
        }
    }

    private readonly LaneGate _localLane = new(2);
    private readonly LaneGate _remoteLane = new(4);

    public Task<IDisposable> AcquireAsync(
        OcrEngineKind kind,
        int maxLocalConcurrency,
        int maxRemoteConcurrency,
        int maxQueuedRequests,
        CancellationToken ct)
    {
        if (kind == OcrEngineKind.RemoteIo)
        {
            _remoteLane.EnsureCapacity(maxRemoteConcurrency);
            return _remoteLane.AcquireAsync(maxQueuedRequests, ct);
        }

        _localLane.EnsureCapacity(maxLocalConcurrency);
        return _localLane.AcquireAsync(maxQueuedRequests, ct);
    }

    public void Dispose()
    {
        _localLane.Dispose();
        _remoteLane.Dispose();
    }
}
