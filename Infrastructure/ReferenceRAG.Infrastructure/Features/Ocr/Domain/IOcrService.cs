using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Domain;

public sealed record Point(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y);

public sealed record BoundingPolygon(
    [property: JsonPropertyName("topLeft")] Point TopLeft,
    [property: JsonPropertyName("topRight")] Point TopRight,
    [property: JsonPropertyName("bottomRight")] Point BottomRight,
    [property: JsonPropertyName("bottomLeft")] Point BottomLeft);

public sealed record OcrLine(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("confidence")] float Confidence,
    [property: JsonPropertyName("box")] BoundingPolygon? Box = null,
    [property: JsonPropertyName("words")] IReadOnlyList<OcrWordBox>? Words = null);

public sealed record OcrResult(
    [property: JsonPropertyName("fullText")] string FullText,
    [property: JsonPropertyName("lines")] IReadOnlyList<OcrLine> Lines,
    [property: JsonPropertyName("averageConfidence")] float AverageConfidence,
    [property: JsonPropertyName("engineName")] string EngineName,
    [property: JsonPropertyName("elapsedTime")] TimeSpan ElapsedTime,
    [property: JsonPropertyName("isSuccess")] bool IsSuccess = true,
    [property: JsonPropertyName("isTimeout")] bool IsTimeout = false,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage = null,
    [property: JsonPropertyName("format")] string Format = "plain_text",
    [property: JsonPropertyName("degraded")] bool Degraded = false,
    [property: JsonPropertyName("degradationReason")] string? DegradationReason = null,
    [property: JsonPropertyName("appliedProfile")] string? AppliedProfile = null,
    [property: JsonPropertyName("cacheHit")] bool CacheHit = false,
    [property: JsonPropertyName("timings")] OcrTimingsMs? Timings = null,
    [property: JsonPropertyName("effectiveOptions")] OcrEffectiveOptions? EffectiveOptions = null,
    [property: JsonPropertyName("failureCategory")] OcrFailureCategory FailureCategory = OcrFailureCategory.None)
{
    public static OcrResult CreateFailed(
        string errorMessage,
        string engineName,
        TimeSpan elapsed,
        bool isTimeout = false,
        OcrFailureCategory category = OcrFailureCategory.InferenceError) =>
        new(
            string.Empty,
            Array.Empty<OcrLine>(),
            0f,
            engineName,
            elapsed,
            IsSuccess: false,
            IsTimeout: isTimeout,
            ErrorMessage: errorMessage,
            FailureCategory: isTimeout ? OcrFailureCategory.Timeout : category);
}

public sealed record OcrBatchResult(
    IReadOnlyList<OcrResult> PageResults,
    string FullText,
    int TotalPages,
    int ProcessedPages,
    TimeSpan TotalElapsed);

/// <summary>
/// 通用 OCR 业务服务门面契约（多模态视觉感知基础设施一等公民）
/// 对外屏蔽底层推理适配器细节，内置双通道信号量限流、参数合并链、熔断级联与跨格式复用
/// </summary>
public interface IOcrService
{
    /// <summary>
    /// 当前默认推理引擎名称
    /// </summary>
    string EngineName { get; }

    /// <summary>
    /// 当前是否至少有一个可用 OCR 引擎
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 对单张图像字节流进行文字转录与版面分析（兼容原有调用）
    /// </summary>
    Task<OcrResult> RecognizeImageAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrExecutionOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// 使用自定义多维参数或命名预设对单张图像执行通用 OCR 识别
    /// </summary>
    Task<OcrResult> RecognizeAsync(
        ReadOnlyMemory<byte> imageBytes,
        OcrCustomParameters? customParameters,
        OcrExecutionOptions? executionOptions = null,
        CancellationToken ct = default)
        => RecognizeImageAsync(imageBytes, executionOptions, ct);

    /// <summary>
    /// 查询各推理引擎与熔断器状态快照
    /// </summary>
    Task<IReadOnlyList<OcrEngineStatusInfo>> GetEngineStatusesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<OcrEngineStatusInfo>>(Array.Empty<OcrEngineStatusInfo>());

    /// <summary>
    /// 批量流式转录多页图像（如 PDF 分页流）
    /// </summary>
    Task<OcrBatchResult> RecognizePagesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> pageStream,
        OcrExecutionOptions? options = null,
        IProgress<OcrProgressInfo>? progress = null,
        CancellationToken ct = default);
}
