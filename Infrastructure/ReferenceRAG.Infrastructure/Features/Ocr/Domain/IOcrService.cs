using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Domain;

public sealed record Point(int X, int Y);

public sealed record BoundingPolygon(
    Point TopLeft,
    Point TopRight,
    Point BottomRight,
    Point BottomLeft);

public sealed record OcrLine(
    string Text,
    float Confidence,
    BoundingPolygon? Box = null);

public sealed record OcrResult(
    string FullText,
    IReadOnlyList<OcrLine> Lines,
    float AverageConfidence,
    string EngineName,
    TimeSpan ElapsedTime,
    bool IsSuccess = true,
    bool IsTimeout = false,
    string? ErrorMessage = null)
{
    public static OcrResult CreateFailed(string errorMessage, string engineName, TimeSpan elapsed, bool isTimeout = false) =>
        new(string.Empty, Array.Empty<OcrLine>(), 0f, engineName, elapsed, IsSuccess: false, IsTimeout: isTimeout, ErrorMessage: errorMessage);
}

public sealed record OcrBatchResult(
    IReadOnlyList<OcrResult> PageResults,
    string FullText,
    int TotalPages,
    int ProcessedPages,
    TimeSpan TotalElapsed);

/// <summary>
/// 通用 OCR 业务服务门面契约（多模态视觉感知基础设施一等公民）
/// 对外屏蔽底层推理适配器细节，内置信号量限流保护与跨格式复用
/// </summary>
public interface IOcrService
{
    /// <summary>
    /// 当前使用的推理引擎名称
    /// </summary>
    string EngineName { get; }

    /// <summary>
    /// 当前 OCR 引擎模型与运行环境是否就绪
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 对单张图像字节流进行文字转录与版面分析
    /// </summary>
    Task<OcrResult> RecognizeImageAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrExecutionOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// 批量流式转录多页图像（如 PDF 分页流）
    /// </summary>
    Task<OcrBatchResult> RecognizePagesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> pageStream,
        OcrExecutionOptions? options = null,
        IProgress<OcrProgressInfo>? progress = null,
        CancellationToken ct = default);
}
