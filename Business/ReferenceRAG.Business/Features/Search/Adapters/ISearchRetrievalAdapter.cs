using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;

namespace ReferenceRAG.Business.Features.Search.Adapters;

/// <summary>
/// 重排精排适配器接口
/// </summary>
public interface IRerankExecutionAdapter
{
    bool IsAvailable { get; }
    ModelExecutionInfo? ModelInfo { get; }

    Task<RerankResult> RerankBatchAsync(
        string query,
        List<string> documents,
        CancellationToken cancellationToken = default);
}
