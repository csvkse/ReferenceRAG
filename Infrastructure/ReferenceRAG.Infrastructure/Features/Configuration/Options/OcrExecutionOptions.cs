using System;
using System.Collections.Generic;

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
    /// 知识库入库执行策略模式：
    /// - "OnDemandManual": 默认策略，导入时秒级跳过，用户在界面手动点击 [OCR识别] 时按需触发；
    /// - "AutoIngest": 自动策略，导入时若检测为扫描件/图片即刻自动执行 OCR；
    /// - "Disabled": 彻底禁用，任何入口均不执行 OCR。
    /// </summary>
    public string ExecutionMode { get; set; } = "OnDemandManual";

    /// <summary>
    /// 选用的推理引擎策略或适配器 ("Auto", "RapidOcr", "CloudVlm", "LocalVlm", "Cascade")
    /// </summary>
    public string Engine { get; set; } = "RapidOcr";

    /// <summary>
    /// 默认参数预设 ID（如 "balanced", "document-hd", "receipt-enhance"）
    /// </summary>
    public string DefaultProfile { get; set; } = "balanced";

    /// <summary>
    /// 预置端侧模型包名称 (如 "pp-ocrv4-mobile", "pp-ocrv4-server")
    /// </summary>
    public string ModelPackage { get; set; } = "pp-ocrv4-mobile";

    /// <summary>
    /// 自定义模型权重目录（留空则默认使用 {modelsRootPath}/ocr）
    /// </summary>
    public string? CustomModelDirectory { get; set; }

    /// <summary>
    /// 绑定的云端视觉模型服务商 ID（来自 ModelProviders，留空则回退 Chat.OpenAiApi 或环境变量）
    /// </summary>
    public string? VlmProviderId { get; set; }

    /// <summary>
    /// 云端视觉模型名称覆盖
    /// </summary>
    public string? VlmModel { get; set; }

    /// <summary>
    /// 级联模式触发 VLM 精识的置信度阈值 (0.0 ~ 1.0)
    /// </summary>
    public float CascadeConfidenceThreshold { get; set; } = 0.72f;

    /// <summary>
    /// 文本检测与识别置信度阈值过滤 (0.0 ~ 1.0)
    /// </summary>
    public float ConfidenceThreshold { get; set; } = 0.5f;

    /// <summary>
    /// 知识库入库最小有意义字符数过滤门禁 (过滤图标、杂质、小噪点)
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
    /// 云端/本地多模态视觉大模型单页推理超时时间（秒，默认 90s）
    /// </summary>
    public int VlmTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// 大部头书籍/长篇文档处理时的批次大小（默认 20 页一个批次并上报进度）
    /// </summary>
    public int BookBatchSize { get; set; } = 20;

    /// <summary>
    /// 硬件加速后端 ("Auto", "CPU", "DirectML", "CUDA")
    /// </summary>
    public string PreferredBackend { get; set; } = "Auto";

    /// <summary>
    /// 本地计算通道最大并发度（CPU/GPU ONNX & Local VLM）
    /// </summary>
    public int MaxLocalConcurrency { get; set; } = 2;

    /// <summary>
    /// 远程网络 I/O 通道最大并发度（Cloud VLM HTTP）
    /// </summary>
    public int MaxRemoteConcurrency { get; set; } = 4;

    /// <summary>
    /// 舱壁队列最大等待请求数（超出即刻 429/rate_limited 快速拒绝，保护内存）
    /// </summary>
    public int MaxQueuedRequests { get; set; } = 16;

    /// <summary>
    /// 是否启用基于图像+参数指纹的结果缓存
    /// </summary>
    public bool EnableResultCache { get; set; } = true;

    /// <summary>
    /// 结果缓存 TTL（秒）
    /// </summary>
    public int ResultCacheTtlSeconds { get; set; } = 300;

    /// <summary>
    /// 本地端侧模型空闲自动卸载超时（秒，<= 0 表示常驻不卸载）
    /// </summary>
    public int ModelIdleTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// 是否允许通过外部 HTTP/HTTPS URL 拉取图片执行 OCR（内置 SSRF 防护）
    /// </summary>
    public bool AllowExternalUrl { get; set; } = true;

    /// <summary>
    /// 是否允许外部 URL 访问内网/回环地址（默认严格禁用以防范 SSRF）
    /// </summary>
    public bool AllowPrivateNetworkUrls { get; set; } = false;

    /// <summary>
    /// 外部图片 URL 拉取最大字节数（默认 10 MB）
    /// </summary>
    public long MaxExternalImageBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// 外部图片 URL 下载超时时间（秒）
    /// </summary>
    public int ExternalFetchTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// 允许外部图片 API/MCP 读取的显式白名单根目录（默认空，仅限 ISourceCatalog 数据源）
    /// </summary>
    public List<string> AllowedExternalImageRoots { get; set; } = new();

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
}
