using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Extractors;

/// <summary>
/// 专业单张图像内容抽取器（支持 .png, .jpg, .jpeg, .webp, .bmp）
/// 依托 IOcrService 进行多模态视觉文本转录与降噪门禁过滤
/// </summary>
public sealed class ImageDocumentExtractor : IDocumentContentExtractor
{
    private readonly IOcrService _ocrService;
    private readonly IComponentConfigHub _configHub;
    private readonly ILogger<ImageDocumentExtractor>? _logger;

    private static readonly HashSet<string> SupportedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff"
    };

    public ImageDocumentExtractor(
        IOcrService ocrService,
        IComponentConfigHub configHub,
        ILogger<ImageDocumentExtractor>? logger = null)
    {
        _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
        _logger = logger;
    }

    public bool CanHandle(string extension, ReadOnlySpan<byte> magicHeader)
    {
        if (BinaryMagicGuard.IsImage(magicHeader)) return true;
        return SupportedExts.Contains(extension);
    }

    public async Task<DocumentExtractResult> ExtractAsync(
        Stream stream,
        string sourceKey,
        DocumentExtractionOptions? options = null,
        CancellationToken ct = default)
    {
        try
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            if (ms.Length == 0)
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.EmptyDocument,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: "图像流为空 (0 字节)"
                );
            }

            var ocrOptions = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);

            // 1. 若全局或模式禁用
            if (!ocrOptions.Enabled || string.Equals(ocrOptions.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.EmptyDocument,
                    ExtractedText: string.Empty,
                    PageCount: 1,
                    ExtractedCharCount: 0,
                    IsScannedPdf: false,
                    DiagnosticMessage: "OCR 基础设施已被全局禁用，跳过图像文字识别"
                );
            }

            // 2. 检查是否触发识别（options.EnableOcr == true 或 AutoIngest 模式）
            bool shouldRecognize = options?.EnableOcr == true
                || string.Equals(ocrOptions.ExecutionMode, "AutoIngest", StringComparison.OrdinalIgnoreCase);

            if (!shouldRecognize)
            {
                // 默认 OnDemandManual：秒级跳过，标记为 ScannedRequiresOcr 供前端触发 [OCR识别]
                _logger?.LogInformation("[ImageDocumentExtractor] 图像文档已收录，按需等待触发 OCR: {Key}", sourceKey);
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ScannedRequiresOcr,
                    ExtractedText: string.Empty,
                    PageCount: 1,
                    ExtractedCharCount: 0,
                    IsScannedPdf: false,
                    DiagnosticMessage: "图像文档已收录，可通过点击 [OCR识别] 按需转录文本"
                );
            }

            // 3. 检查 OCR 引擎是否就绪
            if (!_ocrService.IsAvailable)
            {
                _logger?.LogWarning("[ImageDocumentExtractor] OCR 引擎不可用，返回等待状态: {Key}", sourceKey);
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ScannedRequiresOcr,
                    ExtractedText: string.Empty,
                    PageCount: 1,
                    ExtractedCharCount: 0,
                    IsScannedPdf: false,
                    DiagnosticMessage: "当前系统未装配 OCR 推理模型权重或云端多模态接口（请前往模型管理下载 OCR 模型）"
                );
            }

            // 4. 调用 IOcrService 执行文字识别与版面分析
            options?.Progress?.Report(new OcrProgressInfo(
                CurrentPage: 1,
                TotalPages: 1,
                StatusMessage: "正在进行图像 OCR 文字识别与排版提取...",
                ExtractedChars: 0));

            var ocrResult = await _ocrService.RecognizeImageAsync(ms.ToArray(), ocrOptions, ct);
            string fullText = ocrResult.FullText?.Trim() ?? string.Empty;

            options?.Progress?.Report(new OcrProgressInfo(
                CurrentPage: 1,
                TotalPages: 1,
                StatusMessage: $"图像 OCR 识别完成，共识别 {fullText.Length} 字符",
                ExtractedChars: fullText.Length));

            // 5. 噪声过滤门禁 (MinMeaningfulCharThreshold)
            if (fullText.Length < ocrOptions.MinMeaningfulCharThreshold)
            {
                _logger?.LogInformation("[ImageDocumentExtractor] 图像识别字符数 ({Chars}) 低于门禁阈值 ({Threshold})，判定为空白或低信噪比图像: {Key}",
                    fullText.Length, ocrOptions.MinMeaningfulCharThreshold, sourceKey);

                return new DocumentExtractResult(
                    Status: DocumentParseStatus.EmptyDocument,
                    ExtractedText: string.Empty,
                    PageCount: 1,
                    ExtractedCharCount: fullText.Length,
                    IsScannedPdf: false,
                    DiagnosticMessage: $"图像已完成 OCR 识别，但检出的有效文字少于 {ocrOptions.MinMeaningfulCharThreshold} 字符（图标或低信噪比杂质），已安全过滤"
                );
            }

            return new DocumentExtractResult(
                Status: DocumentParseStatus.Success,
                ExtractedText: fullText,
                PageCount: 1,
                ExtractedCharCount: fullText.Length,
                IsScannedPdf: false,
                DiagnosticMessage: $"单图 OCR 识别成功：共 {fullText.Length} 字符（置信度: {ocrResult.AverageConfidence:F2}，耗时: {ocrResult.ElapsedTime.TotalMilliseconds:F0}ms）"
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[ImageDocumentExtractor] 图像抽取异常: {Key}", sourceKey);
            return new DocumentExtractResult(
                Status: DocumentParseStatus.ExtractionFailed,
                ExtractedText: string.Empty,
                PageCount: 1,
                ExtractedCharCount: 0,
                IsScannedPdf: false,
                DiagnosticMessage: $"图像解析失败: {ex.Message}"
            );
        }
    }
}
