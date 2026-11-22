using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.Ocr.Domain;
using UglyToad.PdfPig;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Strategies;

/// <summary>
/// 基于端侧与云端 OCR 推理引擎的按需扫描件与混合型 PDF 处置策略（策略模式）
/// 1. 默认状态 (OnDemandManual) 时秒级降级跳过，保护全库同步吞吐；
/// 2. 自动状态 (AutoIngest) 或显式按需 (EnableOcr=true) 时，逐页智能识别：
///    - 若页面已具有足够数字文本层（如双层搜索 PDF），直接提取文字（0ms，不调用 OCR）；
///    - 双轨图像自适应：优先提取合规嵌入图，遇到多瓦片/JBIG2/无内嵌图时自动启动 Chromium PDFium 整页光栅化兜底；
///    - 状态机分卷驱动 (BookBatchStateMachine, G-OCR-LARGEBOOK-03)：支持 20 页分卷、检查点续做与切片探测；
///    - 调用注入的 IOcrService 进行端侧/云端文字转录，并通过 IProgress 上报页级/分卷进度；
/// 3. 非静默容错与同类门禁：准确标识超时与异常页码，杜绝误判为空白文档。
/// </summary>
public sealed class OnnxOcrScannedStrategy : IScannedPdfHandlingStrategy
{
    private readonly IOcrService? _ocrService;
    private readonly IOcrInferenceEngine? _ocrEngine;
    private readonly IComponentConfigHub? _configHub;
    private readonly IPdfPageRasterizer? _rasterizer;
    private readonly GracefulDegradeScannedStrategy _fallbackStrategy;
    private readonly ILogger<OnnxOcrScannedStrategy>? _logger;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public OnnxOcrScannedStrategy(
        IOcrService? ocrService = null,
        IComponentConfigHub? configHub = null,
        IPdfPageRasterizer? rasterizer = null,
        ILogger<OnnxOcrScannedStrategy>? logger = null,
        ILogger<GracefulDegradeScannedStrategy>? fallbackLogger = null)
    {
        _ocrService = ocrService;
        _configHub = configHub;
        _rasterizer = rasterizer;
        _fallbackStrategy = new GracefulDegradeScannedStrategy(fallbackLogger);
        _logger = logger;
    }

    public OnnxOcrScannedStrategy(
        IOcrInferenceEngine? ocrEngine,
        IPdfPageRasterizer? rasterizer = null,
        ILogger<OnnxOcrScannedStrategy>? logger = null,
        ILogger<GracefulDegradeScannedStrategy>? fallbackLogger = null)
    {
        _ocrEngine = ocrEngine;
        _rasterizer = rasterizer;
        _fallbackStrategy = new GracefulDegradeScannedStrategy(fallbackLogger);
        _logger = logger;
    }

    public bool IsAvailable => (_ocrService != null && _ocrService.IsAvailable) || (_ocrEngine != null && _ocrEngine.IsAvailable);

    public string EngineName => _ocrService?.EngineName ?? _ocrEngine?.EngineName ?? "Unknown";

    public async Task<DocumentExtractResult> HandleAsync(
        PdfDocument document,
        string sourceKey,
        DocumentExtractionOptions? options = null,
        CancellationToken ct = default)
    {
        OcrExecutionOptions? ocrOptions = null;
        if (_configHub != null)
        {
            try
            {
                ocrOptions = await _configHub.GetOptionsAsync<OcrExecutionOptions>("ocr", ct);
            }
            catch
            {
                // 忽略非关键错误，保持默认配置
            }
        }
        ocrOptions ??= new OcrExecutionOptions();

        // 1. 若全局禁用 OCR 基础设施
        if (!ocrOptions.Enabled || string.Equals(ocrOptions.ExecutionMode, "Disabled", StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogDebug("[OnnxOcrScannedStrategy] OCR 为全局禁用状态，执行极速跳过: {Key}", sourceKey);
            return await _fallbackStrategy.HandleAsync(document, sourceKey, options, ct);
        }

        // 2. 检查是否触发识别（options.EnableOcr == true 或 AutoIngest 模式）
        bool shouldRunOcr = options?.EnableOcr == true
            || string.Equals(ocrOptions.ExecutionMode, "AutoIngest", StringComparison.OrdinalIgnoreCase);

        if (!shouldRunOcr)
        {
            _logger?.LogDebug("[OnnxOcrScannedStrategy] 当前执行模式为 OnDemandManual 且未指定 EnableOcr，执行默认极速跳过: {Key}", sourceKey);
            return await _fallbackStrategy.HandleAsync(document, sourceKey, options, ct);
        }

        // 3. 检查 OCR 引擎是否就绪
        if (!IsAvailable)
        {
            _logger?.LogWarning("[OnnxOcrScannedStrategy] OCR 引擎未装配或不可用，返回扫描件需 OCR 状态: {Key}", sourceKey);
            return new DocumentExtractResult(
                Status: DocumentParseStatus.ScannedRequiresOcr,
                ExtractedText: string.Empty,
                PageCount: document.NumberOfPages,
                ExtractedCharCount: 0,
                IsScannedPdf: true,
                DiagnosticMessage: "文档为扫描版，但当前系统尚未装配端侧 OCR 模型或云端多模态推理服务（需放置 ONNX 模型或配置 VLM 密钥）"
            );
        }

        _logger?.LogInformation("[OnnxOcrScannedStrategy] 启动按需 OCR 转录 (引擎: {Engine}): {Key}, 总页数={Pages}",
            EngineName, sourceKey, document.NumberOfPages);

        var sb = new StringBuilder();
        int totalPages = document.NumberOfPages;

        // 状态机初始化（G-OCR-LARGEBOOK-03）
        int batchSize = options?.BatchSize ?? ocrOptions.BookBatchSize;
        int startPage = options?.StartPage ?? 1;
        int? maxPages = options?.MaxPages;

        var stateMachine = new BookBatchStateMachine(
            totalPages: totalPages,
            batchSize: batchSize,
            startPage: startPage,
            maxPages: maxPages);
        stateMachine.Start();

        // 缓存原始 PDF 二进制数据用于光栅化兜底渲染
        byte[]? rawPdfBytes = options?.RawPdfBytes;
        if (rawPdfBytes == null && File.Exists(sourceKey))
        {
            try
            {
                rawPdfBytes = await File.ReadAllBytesAsync(sourceKey, ct);
            }
            catch
            {
                // 忽略非关键读取错误
            }
        }

        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();

            if (!stateMachine.ShouldProcessPage(page.Number))
            {
                continue;
            }

            // 逐页混合自适应策略 (Hybrid Page Adaptive):
            // 若该页已有足够的矢量文字（如双层搜索 PDF 或混合排版文档），直接使用已有文本，节省 90% 以上算力
            var pageText = page.Text;
            int letterCount = page.Letters?.Count ?? 0;
            if (!string.IsNullOrWhiteSpace(pageText) && letterCount >= 30)
            {
                sb.AppendLine($"<!-- Page {page.Number} -->");
                sb.AppendLine(pageText.Trim());
                sb.AppendLine();
                stateMachine.RecordPageDigital(page.Number, pageText.Length);

                options?.Progress?.Report(new OcrProgressInfo(
                    CurrentPage: page.Number,
                    TotalPages: totalPages,
                    StatusMessage: stateMachine.FormatProgressMessage(page.Number, "已有文本层，快速提取完成"),
                    ExtractedChars: stateMachine.TotalExtractedChars));
                continue;
            }

            // 双轨图像采集策略（G-OCR-ROBUST-01）：
            // 轨道 1：若页面内恰好包含 1 个有效图像 XObject（标准 JPEG 或可解码 PNG），快速直接复用
            byte[]? pageImageBytes = null;
            var images = page.GetImages().ToList();

            if (images.Count == 1)
            {
                var singleImg = images[0];
                if (singleImg.TryGetPng(out var pngBytes) && pngBytes.Length > 0)
                {
                    pageImageBytes = pngBytes;
                }
                else
                {
                    var raw = singleImg.RawBytes.ToArray();
                    // 校验 JPEG SOI 标记 (0xFF, 0xD8, 0xFF)
                    if (raw.Length >= 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
                    {
                        pageImageBytes = raw;
                    }
                }
            }

            // 轨道 2：光栅化兜底渲染（针对多瓦片叠加、JBIG2 压缩、二值化图层或无独立 XObject 的物理扫描页）
            if (pageImageBytes == null && _rasterizer != null && _rasterizer.IsAvailable && rawPdfBytes != null)
            {
                pageImageBytes = _rasterizer.RasterizePageToPng(rawPdfBytes, page.Number - 1, ocrOptions.MaxImageDimension);
                if (pageImageBytes != null)
                {
                    _logger?.LogDebug("[OnnxOcrScannedStrategy] 第 {Page} 页已成功应用 PDFium 整页光栅化兜底渲染", page.Number);
                }
            }

            // 若仍无法解析出任何页面图像，视为真正空白页
            if (pageImageBytes == null || pageImageBytes.Length == 0)
            {
                stateMachine.RecordPageBlank(page.Number);
                options?.Progress?.Report(new OcrProgressInfo(
                    CurrentPage: page.Number,
                    TotalPages: totalPages,
                    StatusMessage: stateMachine.FormatProgressMessage(page.Number, "未检出有效图像，已跳过"),
                    ExtractedChars: stateMachine.TotalExtractedChars));
                continue;
            }

            sb.AppendLine($"<!-- Page {page.Number} (OCR) -->");

            if (_ocrService != null)
            {
                var ocrRes = await _ocrService.RecognizeImageAsync(pageImageBytes, ocrOptions, ct);
                if (ocrRes.IsTimeout)
                {
                    stateMachine.RecordPageTimeout(page.Number);
                    sb.AppendLine($"<!-- Page {page.Number}: [OCR 推理超时，耗时 {ocrRes.ElapsedTime.TotalSeconds:F1}s] -->");
                    _logger?.LogWarning("[OnnxOcrScannedStrategy] 第 {Page} 页 OCR 推理超时", page.Number);
                }
                else if (ocrRes.IsSuccess && !string.IsNullOrWhiteSpace(ocrRes.FullText))
                {
                    sb.AppendLine(ocrRes.FullText.Trim());
                    stateMachine.RecordPageOcrSuccess(page.Number, ocrRes.FullText.Length);
                }
                else if (!ocrRes.IsSuccess)
                {
                    stateMachine.RecordPageError(page.Number, ocrRes.ErrorMessage);
                    sb.AppendLine($"<!-- Page {page.Number}: [OCR 异常: {ocrRes.ErrorMessage}] -->");
                }
            }
            else if (_ocrEngine != null)
            {
                var ocrRes = await _ocrEngine.RecognizeImageAsync(pageImageBytes, ct);
                if (!string.IsNullOrWhiteSpace(ocrRes.Text))
                {
                    sb.AppendLine(ocrRes.Text.Trim());
                    stateMachine.RecordPageOcrSuccess(page.Number, ocrRes.Text.Length);
                }
                else
                {
                    stateMachine.RecordPageBlank(page.Number);
                }
            }

            sb.AppendLine();

            string progressMsg = stateMachine.TimeoutPages.Contains(page.Number)
                ? stateMachine.FormatProgressMessage(page.Number, "超时，已自动继续")
                : stateMachine.FormatProgressMessage(page.Number, "OCR 转录完成");

            options?.Progress?.Report(new OcrProgressInfo(
                CurrentPage: page.Number,
                TotalPages: totalPages,
                StatusMessage: progressMsg,
                ExtractedChars: stateMachine.TotalExtractedChars));
        }

        stateMachine.Complete();

        // 质量门禁与容错判定（G-OCR-TIMEOUT-02 与 G-OCR-LARGEBOOK-03）
        if (stateMachine.TotalExtractedChars == 0)
        {
            if (stateMachine.TimeoutPages.Count > 0)
            {
                string pagesList = string.Join(", ", stateMachine.TimeoutPages.Take(10)) + (stateMachine.TimeoutPages.Count > 10 ? "..." : "");
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ExtractionFailed,
                    ExtractedText: string.Empty,
                    PageCount: totalPages,
                    ExtractedCharCount: 0,
                    IsScannedPdf: true,
                    DiagnosticMessage: $"OCR 执行失败：{stateMachine.TimeoutPages.Count} 页推理超时（第 {pagesList} 页），请放宽超时阈值或切换端侧高速模型重试"
                );
            }

            if (stateMachine.FailedPages.Count > 0)
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ExtractionFailed,
                    ExtractedText: string.Empty,
                    PageCount: totalPages,
                    ExtractedCharCount: 0,
                    IsScannedPdf: true,
                    DiagnosticMessage: $"OCR 执行失败：{stateMachine.FailedPages.Count} 页推理异常，请检查模型状态与服务配置"
                );
            }

            return new DocumentExtractResult(
                Status: DocumentParseStatus.EmptyDocument,
                ExtractedText: string.Empty,
                PageCount: totalPages,
                ExtractedCharCount: 0,
                IsScannedPdf: true,
                DiagnosticMessage: $"OCR 识别执行完毕，但在 {totalPages} 页图像中未检出有效文字内容"
            );
        }

        string resultMessage = stateMachine.FormatBatchSummary();

        return new DocumentExtractResult(
            Status: DocumentParseStatus.Success,
            ExtractedText: sb.ToString(),
            PageCount: totalPages,
            ExtractedCharCount: stateMachine.TotalExtractedChars,
            IsScannedPdf: true,
            DiagnosticMessage: resultMessage
        );
    }
}
