using ReferenceRAG.Core.Features.ModelManagement.Telemetry;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Business.Features.Search.Adapters;

/// <summary>
/// 重排 Cross-Encoder 适配器实现
/// </summary>
public class RerankExecutionAdapter : IRerankExecutionAdapter
{
    private readonly IRerankService? _rerankService;
    private readonly IModelTelemetryService? _telemetryService;

    public RerankExecutionAdapter(
        IRerankService? rerankService = null,
        IModelTelemetryService? telemetryService = null)
    {
        _rerankService = rerankService;
        _telemetryService = telemetryService;
    }

    public bool IsAvailable => _rerankService != null;

    public ModelExecutionInfo? ModelInfo
    {
        get
        {
            if (_rerankService == null) return null;

            if (_telemetryService != null)
            {
                var tel = _telemetryService.GetCurrentRerankTelemetry();
                return new ModelExecutionInfo
                {
                    ModelName = !string.IsNullOrEmpty(tel.Configuration.ModelName) ? tel.Configuration.ModelName : _rerankService.ModelName,
                    Variant = !string.IsNullOrEmpty(tel.Configuration.Quantization) ? tel.Configuration.Quantization : null,
                    Format = tel.Configuration.ModelFormat,
                    Device = tel.Hardware.ExecutionDevice,
                    IsGpu = tel.Hardware.IsGpuMode,
                    State = tel.StateMachine.StateName
                };
            }

            return new ModelExecutionInfo
            {
                ModelName = _rerankService.ModelName,
                Format = "onnx",
                Device = "CPU",
                IsGpu = false,
                State = _rerankService.IsLoaded ? "Ready" : "Idle"
            };
        }
    }

    public async Task<RerankResult> RerankBatchAsync(
        string query,
        List<string> documents,
        CancellationToken cancellationToken = default)
    {
        if (_rerankService == null)
        {
            return new RerankResult
            {
                Query = query,
                // 未装配重排服务：不伪造 0.5 分，改为显式降级（分数 null）。
                Documents = documents.Select((d, i) => new RerankDocument
                {
                    Index = i,
                    RelevanceScore = null,
                    ScoreKind = ReferenceRAG.Core.Interfaces.RerankScoreKind.Degraded
                }).ToList(),
                Degraded = true,
                DegradationReason = "重排服务未装配"
            };
        }

        return await _rerankService.RerankBatchAsync(query, documents, cancellationToken);
    }
}
