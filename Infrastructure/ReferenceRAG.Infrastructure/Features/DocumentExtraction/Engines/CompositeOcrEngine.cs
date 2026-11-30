using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Engines;

/// <summary>
/// 组合/责任链 OCR 适配器（组合模式与适配器模式）
/// 根据 OcrExecutionOptions.Engine 偏好选举首选可用引擎，并支持降级兜底。
/// </summary>
public sealed class CompositeOcrEngine : IOcrInferenceEngine
{
    private readonly IReadOnlyList<IOcrInferenceEngine> _engines;
    private readonly IComponentConfigHub? _configHub;
    private readonly ILogger<CompositeOcrEngine>? _logger;

    public CompositeOcrEngine(
        IEnumerable<IOcrInferenceEngine>? engines = null,
        ILogger<CompositeOcrEngine>? logger = null,
        IComponentConfigHub? configHub = null)
    {
        _logger = logger;
        _configHub = configHub;
        _engines = engines?.ToList() ?? new List<IOcrInferenceEngine>();
    }

    public bool IsAvailable => _engines.Any(e => e.IsAvailable);

    public string EngineName
    {
        get
        {
            var active = SelectActiveEngine(null);
            return active != null ? $"Composite({active.EngineName})" : "Composite(None)";
        }
    }

    public async Task<OcrRecognitionResult> RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken ct = default)
    {
        string? configuredEngine = null;
        if (_configHub != null)
        {
            try
            {
                configuredEngine = (await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct)).Engine;
            }
            catch { }
        }

        var active = SelectActiveEngine(configuredEngine);
        if (active == null)
        {
            _logger?.LogWarning("[CompositeOcrEngine] 无任何可用的 OCR 识别引擎");
            return new OcrRecognitionResult(string.Empty, 0f, EngineName);
        }

        return await active.RecognizeImageAsync(imageBytes, ct);
    }

    private IOcrInferenceEngine? SelectActiveEngine(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var normalized = OcrParameterResolver.NormalizeEngineId(preferred);
            var matched = _engines.FirstOrDefault(e =>
                e.IsAvailable &&
                (e.EngineName.Contains(preferred, StringComparison.OrdinalIgnoreCase) ||
                 (normalized == "cloud_vlm" && e.EngineName.Contains("CloudVlm", StringComparison.OrdinalIgnoreCase)) ||
                 (normalized == "rapid_ocr" && e.EngineName.Contains("RapidOcr", StringComparison.OrdinalIgnoreCase))));
            if (matched != null) return matched;
        }

        return _engines.FirstOrDefault(e => e.IsAvailable);
    }
}
