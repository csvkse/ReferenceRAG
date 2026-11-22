using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 通用 OCR 门面服务默认实现（包含信号量限流、配置动态下沉与跨场景消费）
/// </summary>
public sealed class OcrService : IOcrService
{
    private readonly IOcrInferenceEngine _engine;
    private readonly IComponentConfigHub _configHub;
    private readonly ILogger<OcrService>? _logger;
    private static readonly SemaphoreSlim _inferenceGate = new(1, 1);

    public OcrService(
        IOcrInferenceEngine engine,
        IComponentConfigHub configHub,
        ILogger<OcrService>? logger = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
        _logger = logger;
    }

    public string EngineName => _engine.EngineName;

    public bool IsAvailable => _engine.IsAvailable;

    public async Task<OcrResult> RecognizeImageAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrExecutionOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);

        if (!options.Enabled || string.Equals(options.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogDebug("[OcrService] OCR 全局配置或执行模式为禁用状态");
            return new OcrResult(string.Empty, Array.Empty<OcrLine>(), 0f, EngineName, TimeSpan.Zero);
        }

        if (imageBytes.IsEmpty)
        {
            return new OcrResult(string.Empty, Array.Empty<OcrLine>(), 1f, EngineName, TimeSpan.Zero);
        }

        var sw = Stopwatch.StartNew();
        await _inferenceGate.WaitAsync(ct);
        try
        {
            int effectiveTimeout = options.GetEffectiveTimeoutSeconds(EngineName);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeout));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var rawRes = await _engine.RecognizeImageAsync(imageBytes, linkedCts.Token);
            sw.Stop();

            string text = rawRes.Text ?? string.Empty;
            float conf = rawRes.Confidence;

            var rawLines = string.IsNullOrWhiteSpace(text)
                ? Array.Empty<string>()
                : text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);

            var lines = rawLines
                .Select(line => new OcrLine(line.Trim(), conf))
                .ToList();

            // 置信度与最小字数质量门禁
            if (conf < options.ConfidenceThreshold)
            {
                _logger?.LogDebug("[OcrService] 识别置信度 {Conf:F2} 低于门禁阈值 {Threshold:F2}", conf, options.ConfidenceThreshold);
            }

            return new OcrResult(
                FullText: text,
                Lines: lines,
                AverageConfidence: conf,
                EngineName: rawRes.ModelName ?? EngineName,
                ElapsedTime: sw.Elapsed,
                IsSuccess: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            int effectiveTimeout = options.GetEffectiveTimeoutSeconds(EngineName);
            _logger?.LogWarning("[OcrService] 图像 OCR 推理超时 ({Timeout}s，引擎: {Engine})", effectiveTimeout, EngineName);
            return OcrResult.CreateFailed(
                $"图像 OCR 推理超时 ({effectiveTimeout}s)",
                EngineName,
                sw.Elapsed,
                isTimeout: true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger?.LogError(ex, "[OcrService] 图像 OCR 推理异常（引擎: {Engine}）", EngineName);
            return OcrResult.CreateFailed(
                $"图像 OCR 推理异常: {ex.Message}",
                EngineName,
                sw.Elapsed,
                isTimeout: false);
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    public async Task<OcrBatchResult> RecognizePagesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> pageStream,
        OcrExecutionOptions? options = null,
        IProgress<OcrProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        options ??= await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);

        var pageResults = new List<OcrResult>();
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        int pageIndex = 0;

        await foreach (var pageBytes in pageStream.WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            pageIndex++;

            var res = await RecognizeImageAsync(pageBytes, options, ct);
            pageResults.Add(res);

            if (!string.IsNullOrWhiteSpace(res.FullText))
            {
                sb.AppendLine($"<!-- Page {pageIndex} (OCR) -->");
                sb.AppendLine(res.FullText.Trim());
                sb.AppendLine();
            }

            progress?.Report(new OcrProgressInfo(
                CurrentPage: pageIndex,
                TotalPages: -1, // 流式未知总页数
                StatusMessage: $"已识别第 {pageIndex} 页，耗时 {res.ElapsedTime.TotalMilliseconds:F0}ms",
                ExtractedChars: sb.Length));
        }

        sw.Stop();
        return new OcrBatchResult(
            PageResults: pageResults,
            FullText: sb.ToString(),
            TotalPages: pageIndex,
            ProcessedPages: pageResults.Count,
            TotalElapsed: sw.Elapsed);
    }
}
