using System.Collections.Concurrent;
using System.Threading.Channels;
using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using ReferenceRAG.Core.Features.KnowledgeBase.Jobs;

namespace ReferenceRAG.Business.Features.KnowledgeBase.Services;

public enum KnowledgeBaseJobKind
{
    Sync,
    Rechunk
}

/// <summary>
/// 知识库受管后台作业请求载荷
/// </summary>
public sealed record KnowledgeBaseJobRequest(
    KnowledgeBaseJobKind Kind,
    JobDefinition Job,
    ConnectorDefinition? Connector,
    IReadOnlyList<ConnectorDefinition>? AllConnectors,
    CancellationTokenSource JobCts,
    FolderReconciliationRequest? Reconciliation = null)
{
    public static KnowledgeBaseJobRequest ForSync(JobDefinition job, ConnectorDefinition connector, CancellationTokenSource cts,
        FolderReconciliationRequest? reconciliation = null)
        => new(KnowledgeBaseJobKind.Sync, job, connector, null, cts, reconciliation);

    public static KnowledgeBaseJobRequest ForRechunk(JobDefinition job, IReadOnlyList<ConnectorDefinition> connectors, CancellationTokenSource cts)
        => new(KnowledgeBaseJobKind.Rechunk, job, null, connectors, cts);
}

/// <summary>
/// 知识库后台作业队列接口（支持按 KnowledgeBaseId 分片调度：跨库并行、同库串行）
/// </summary>
public interface IKnowledgeBaseJobQueue
{
    ValueTask EnqueueAsync(KnowledgeBaseJobRequest request, CancellationToken ct = default);
    ValueTask<KnowledgeBaseJobRequest> DequeueAsync(CancellationToken ct = default);
    ValueTask<string> DequeueActivePartitionAsync(CancellationToken ct = default);
    bool TryDequeueForPartition(string knowledgeBaseId, out KnowledgeBaseJobRequest? request);
    void MarkPartitionIdle(string knowledgeBaseId);
}

/// <summary>
/// 按 KnowledgeBaseId 分区的有界作业队列（Adapter + Keyed Channel Pattern）：
/// 不同知识库拥有独立 SQLite kb.db（无写锁冲突），入队后可跨库并行消费；
/// 同一知识库内请求严格按 FIFO 串行消费。
/// </summary>
public sealed class KnowledgeBaseJobQueue : IKnowledgeBaseJobQueue
{
    private readonly ConcurrentDictionary<string, Channel<KnowledgeBaseJobRequest>> _partitions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _scheduledPartitions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Channel<string> _readyPartitions =
        Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly Channel<KnowledgeBaseJobRequest> _flatCompatChannel =
        Channel.CreateBounded<KnowledgeBaseJobRequest>(new BoundedChannelOptions(200)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });

    public async ValueTask EnqueueAsync(KnowledgeBaseJobRequest request, CancellationToken ct = default)
    {
        var kbId = string.IsNullOrWhiteSpace(request.Job.KnowledgeBaseId) ? "default" : request.Job.KnowledgeBaseId;
        var partition = _partitions.GetOrAdd(kbId, _ =>
            Channel.CreateBounded<KnowledgeBaseJobRequest>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            }));

        await partition.Writer.WriteAsync(request, ct);
        if (_scheduledPartitions.TryAdd(kbId, 1))
        {
            await _readyPartitions.Writer.WriteAsync(kbId, ct);
        }
    }

    public ValueTask<KnowledgeBaseJobRequest> DequeueAsync(CancellationToken ct = default)
    {
        return _flatCompatChannel.Reader.ReadAsync(ct);
    }

    public ValueTask<string> DequeueActivePartitionAsync(CancellationToken ct = default)
    {
        return _readyPartitions.Reader.ReadAsync(ct);
    }

    public bool TryDequeueForPartition(string knowledgeBaseId, out KnowledgeBaseJobRequest? request)
    {
        if (_partitions.TryGetValue(knowledgeBaseId, out var partition) &&
            partition.Reader.TryRead(out var item))
        {
            request = item;
            return true;
        }
        request = null;
        return false;
    }

    public void MarkPartitionIdle(string knowledgeBaseId)
    {
        _scheduledPartitions.TryRemove(knowledgeBaseId, out _);
        // 若在 MarkIdle 前刚有新请求写入，重新唤醒该分区防止漏消费
        if (_partitions.TryGetValue(knowledgeBaseId, out var partition) &&
            partition.Reader.Count > 0 &&
            _scheduledPartitions.TryAdd(knowledgeBaseId, 1))
        {
            _readyPartitions.Writer.TryWrite(knowledgeBaseId);
        }
    }
}
