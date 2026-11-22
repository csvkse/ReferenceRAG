namespace ReferenceRAG.Core.Features.Configuration.Options;

/// <summary>
/// 通用 OCR 专属下沉配置实体
/// </summary>
public sealed class OcrExecutionOptions
{
    /// <summary>
    /// 是否全局启用 OCR 基础设施能力
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 执行策略模式：
    /// - "OnDemandManual": 默认策略，导入时秒级跳过，用户在界面手动点击 [OCR识别] 时按需触发；
    /// - "AutoIngest": 自动策略，导入时若检测为扫描件/图片即刻自动执行 OCR；
    /// - "Disabled": 彻底禁用，任何入口均不执行 OCR。
    /// </summary>
    public string ExecutionMode { get; set; } = "OnDemandManual";

    /// <summary>
    /// 选用的推理引擎适配器 ("RapidOcr", "CloudVlm", "Mock")
    /// </summary>
    public string Engine { get; set; } = "RapidOcr";

    /// <summary>
    /// 预置端侧模型包名称 (如 "pp-ocrv4-mobile", "pp-ocrv4-server")
    /// </summary>
    public string ModelPackage { get; set; } = "pp-ocrv4-mobile";

    /// <summary>
    /// 自定义模型权重目录（留空则默认使用 {modelsRootPath}/ocr）
    /// </summary>
    public string? CustomModelDirectory { get; set; }

    /// <summary>
    /// 文本检测与识别置信度阈值过滤 (0.0 ~ 1.0)
    /// </summary>
    public float ConfidenceThreshold { get; set; } = 0.5f;

    /// <summary>
    /// 最小有意义字符数过滤门禁 (过滤图标、杂质、小噪点)
    /// </summary>
    public int MinMeaningfulCharThreshold { get; set; } = 10;

    /// <summary>
    /// 自适应降采样长边上限（超过则等比缩放至此像素，避免内存爆炸）
    /// </summary>
    public int MaxImageDimension { get; set; } = 1536;

    /// <summary>
    /// 单页/单图标准推理超时时间（秒，针对端侧 ONNX 默认 60s）
    /// </summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// 云端多模态视觉大模型单页推理超时时间（秒，针对稠密文本自回归生成默认 90s）
    /// </summary>
    public int VlmTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// 大部头书籍/长篇文档处理时的批次大小（默认 20 页一个批次并上报进度）
    /// </summary>
    public int BookBatchSize { get; set; } = 20;

    /// <summary>
    /// 根据当前推理引擎动态获取生效的超时时长
    /// </summary>
    public int GetEffectiveTimeoutSeconds(string? engineName)
    {
        if (!string.IsNullOrEmpty(engineName) && engineName.Contains("Vlm", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Max(TimeoutSeconds, VlmTimeoutSeconds);
        }
        return Math.Max(5, TimeoutSeconds);
    }

    /// <summary>
    /// 硬件加速后端 ("CPU", "DirectML", "CUDA")
    /// </summary>
    public string PreferredBackend { get; set; } = "CPU";
}
