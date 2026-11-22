using System;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Domain;

/// <summary>
/// 文档抽取选项参数（支持按需启用端侧/云端 OCR、大文档分卷切片与进度回调）
/// </summary>
public sealed record DocumentExtractionOptions(
    bool EnableOcr = false,
    IProgress<OcrProgressInfo>? Progress = null,
    byte[]? RawPdfBytes = null,
    int? StartPage = null,
    int? MaxPages = null,
    int? BatchSize = null)
{
    public static DocumentExtractionOptions Default { get; } = new(EnableOcr: false);

    public static DocumentExtractionOptions WithOcr(
        IProgress<OcrProgressInfo>? progress = null,
        byte[]? rawPdfBytes = null,
        int? startPage = null,
        int? maxPages = null,
        int? batchSize = null) =>
        new(
            EnableOcr: true,
            Progress: progress,
            RawPdfBytes: rawPdfBytes,
            StartPage: startPage,
            MaxPages: maxPages,
            BatchSize: batchSize);
}
