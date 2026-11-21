namespace ReferenceRAG.Core.Features.Configuration.Options;

/// <summary>
/// PDF 提取器专属下沉配置实体
/// </summary>
public sealed class PdfExtractorOptions
{
    /// <summary>
    /// 是否在提取 PDF 时允许 fallback 调用 OCR
    /// </summary>
    public bool EnableOcr { get; set; } = false;

    /// <summary>
    /// 扫描件判定门禁：整篇文本少于此阈值则可能为扫描件
    /// </summary>
    public int MinLettersThreshold { get; set; } = 200;

    /// <summary>
    /// 扫描件判定门禁：每页平均文本少于此阈值则判定为扫描件
    /// </summary>
    public double AvgLettersThreshold { get; set; } = 15.0;

    /// <summary>
    /// 混合排版自适应探测阈值：单页已有文字大于等于此阈值时直接提取文字，跳过 OCR
    /// </summary>
    public int HybridTextLetterThreshold { get; set; } = 30;

    /// <summary>
    /// 当未开启 OCR 且检测为扫描件时，是否极速跳过以保护同步吞吐
    /// </summary>
    public bool FastFailScannedWithoutOcr { get; set; } = true;
}
