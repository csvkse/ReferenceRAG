using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Domain;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OcrEngineKind
{
    LocalCompute = 0,
    RemoteIo = 1
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OcrExecutionPhase
{
    ValidatingInput = 0,
    ResolvingOptions = 1,
    CheckingCache = 2,
    Preprocessing = 3,
    AcquiringLane = 4,
    InferringPrimary = 5,
    EscalatingCascade = 6,
    PostProcessing = 7,
    Completed = 8,
    Degraded = 9,
    TimedOut = 10,
    RateLimited = 11,
    Failed = 12
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OcrCircuitState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OcrFailureCategory
{
    None = 0,
    Disabled = 1,
    Unavailable = 2,
    InvalidArgument = 3,
    RateLimited = 4,
    Timeout = 5,
    InferenceError = 6
}

public sealed record OcrEngineCapabilities(
    bool SupportsBoxes,
    bool SupportsWordBoxes,
    bool SupportsPrompt,
    bool SupportsJsonSchema,
    bool SupportsCustomHyperparams);

public sealed record OcrWordBox(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("confidence")] float Confidence,
    [property: JsonPropertyName("box")] BoundingPolygon? Box = null);

public sealed record OcrTimingsMs(
    [property: JsonPropertyName("decode")] double Decode,
    [property: JsonPropertyName("preprocess")] double Preprocess,
    [property: JsonPropertyName("queueWait")] double QueueWait,
    [property: JsonPropertyName("inference")] double Inference,
    [property: JsonPropertyName("postprocess")] double Postprocess,
    [property: JsonPropertyName("total")] double Total);

public sealed record OcrRoi
{
    [JsonPropertyName("x")]
    public double X { get; init; }

    [JsonPropertyName("y")]
    public double Y { get; init; }

    [JsonPropertyName("width")]
    public double Width { get; init; } = 1.0;

    [JsonPropertyName("height")]
    public double Height { get; init; } = 1.0;

    /// <summary>
    /// 坐标单位："normalized" (0.0~1.0) 或 "pixel"
    /// </summary>
    [JsonPropertyName("unit")]
    public string Unit { get; init; } = "normalized";
}

public sealed class OcrEngineOptionsInput
{
    /// <summary>
    /// 路由策略："auto" | "explicit" | "cascade" | "fallback"
    /// </summary>
    [JsonPropertyName("strategy")]
    public string? Strategy { get; set; }

    /// <summary>
    /// 首选引擎："rapid_ocr" ("rapidocr") | "cloud_vlm" ("cloudvlm") | "local_vlm" ("localvlm")
    /// </summary>
    [JsonPropertyName("preferredEngine")]
    public string? PreferredEngine { get; set; }

    [JsonPropertyName("modelPackage")]
    public string? ModelPackage { get; set; }

    /// <summary>
    /// 硬件加速偏好："Auto" | "CPU" | "DirectML" | "CUDA"
    /// </summary>
    [JsonPropertyName("hardwareBackend")]
    public string? HardwareBackend { get; set; }

    [JsonPropertyName("vlmProviderId")]
    public string? VlmProviderId { get; set; }

    [JsonPropertyName("vlmModel")]
    public string? VlmModel { get; set; }

    [JsonPropertyName("cascadeConfidenceThreshold")]
    public float? CascadeConfidenceThreshold { get; set; }
}

public sealed class OcrPreprocessingOptions
{
    [JsonPropertyName("roi")]
    public OcrRoi? Roi { get; set; }

    [JsonPropertyName("maxSideLen")]
    public int? MaxSideLen { get; set; }

    [JsonPropertyName("limitSideLen")]
    public int? LimitSideLen { get; set; }

    [JsonPropertyName("padding")]
    public int? Padding { get; set; }

    [JsonPropertyName("rotateAngle")]
    public int? RotateAngle { get; set; }

    [JsonPropertyName("grayscale")]
    public bool? Grayscale { get; set; }

    [JsonPropertyName("contrast")]
    public float? Contrast { get; set; }

    [JsonPropertyName("brightness")]
    public float? Brightness { get; set; }

    [JsonPropertyName("binarizeThreshold")]
    public int? BinarizeThreshold { get; set; }

    [JsonPropertyName("sharpen")]
    public bool? Sharpen { get; set; }
}

public sealed class OcrDetectionOptions
{
    [JsonPropertyName("doAngle")]
    public bool? DoAngle { get; set; }

    [JsonPropertyName("mostAngle")]
    public bool? MostAngle { get; set; }

    [JsonPropertyName("clsThresh")]
    public float? ClsThresh { get; set; }

    [JsonPropertyName("clsPreserveAspectRatio")]
    public bool? ClsPreserveAspectRatio { get; set; }

    [JsonPropertyName("boxThresh")]
    public float? BoxThresh { get; set; }

    [JsonPropertyName("boxScoreThresh")]
    public float? BoxScoreThresh { get; set; }

    [JsonPropertyName("unClipRatio")]
    public float? UnClipRatio { get; set; }

    [JsonPropertyName("widthHeightRatio")]
    public float? WidthHeightRatio { get; set; }

    [JsonPropertyName("minHeight")]
    public int? MinHeight { get; set; }
}

public sealed class OcrRecognitionOptions
{
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("minConfidence")]
    public float? MinConfidence { get; set; }

    [JsonPropertyName("minMeaningfulChars")]
    public int? MinMeaningfulChars { get; set; }

    /// <summary>
    /// 识别粒度："text_only" | "line" | "word" | "char"
    /// </summary>
    [JsonPropertyName("granularity")]
    public string? Granularity { get; set; }
}

public sealed class OcrVlmOptions
{
    [JsonPropertyName("prompt")]
    public string? Prompt { get; set; }

    /// <summary>
    /// VLM 输出格式偏好："plain_text" | "markdown" | "json"
    /// </summary>
    [JsonPropertyName("outputFormat")]
    public string? OutputFormat { get; set; }

    [JsonPropertyName("jsonSchema")]
    public string? JsonSchema { get; set; }

    [JsonPropertyName("temperature")]
    public float? Temperature { get; set; }

    [JsonPropertyName("maxTokens")]
    public int? MaxTokens { get; set; }

    /// <summary>
    /// 推理型视觉模型（如 Qwen3 / Qwen3.5 / DeepSeek-R1）是否开启思维链；默认 false（关闭思考直接输出转录文本）
    /// </summary>
    [JsonPropertyName("enableThinking")]
    public bool? EnableThinking { get; set; }
}

public sealed class OcrOutputOptions
{
    /// <summary>
    /// 输出格式："plain_text" ("text") | "markdown" | "json"
    /// </summary>
    [JsonPropertyName("format")]
    public string? Format { get; set; }

    /// <summary>
    /// 版面重组策略："raw" | "reading_order" | "paragraph_merge"
    /// </summary>
    [JsonPropertyName("layoutMode")]
    public string? LayoutMode { get; set; }

    [JsonPropertyName("includeBoxes")]
    public bool? IncludeBoxes { get; set; }

    [JsonPropertyName("includeEffectiveOptions")]
    public bool? IncludeEffectiveOptions { get; set; }

    [JsonPropertyName("includeTimings")]
    public bool? IncludeTimings { get; set; }

    [JsonPropertyName("useCache")]
    public bool? UseCache { get; set; }

    [JsonPropertyName("timeoutSeconds")]
    public int? TimeoutSeconds { get; set; }
}

public sealed class OcrCustomParameters
{
    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("engine")]
    public OcrEngineOptionsInput? Engine { get; set; }

    [JsonPropertyName("preprocessing")]
    public OcrPreprocessingOptions? Preprocessing { get; set; }

    [JsonPropertyName("detection")]
    public OcrDetectionOptions? Detection { get; set; }

    [JsonPropertyName("recognition")]
    public OcrRecognitionOptions? Recognition { get; set; }

    [JsonPropertyName("vlm")]
    public OcrVlmOptions? Vlm { get; set; }

    [JsonPropertyName("output")]
    public OcrOutputOptions? Output { get; set; }

    /// <summary>
    /// 指示是否来自外部通用 API / MCP 调用（决定 MinMeaningfulChars 默认取 0 而非知识库 10）
    /// </summary>
    [JsonIgnore]
    public bool IsExternalInvocation { get; set; } = true;
}

public sealed class OcrNamedProfile
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("isBuiltin")]
    public bool IsBuiltin { get; set; }

    [JsonPropertyName("parameters")]
    public OcrCustomParameters Parameters { get; set; } = new();
}

public sealed record OcrEffectiveOptions
{
    [JsonPropertyName("appliedProfile")]
    public string AppliedProfile { get; init; } = "balanced";

    [JsonPropertyName("strategy")]
    public string Strategy { get; init; } = "auto";

    [JsonPropertyName("preferredEngine")]
    public string PreferredEngine { get; init; } = "rapid_ocr";

    [JsonPropertyName("modelPackage")]
    public string ModelPackage { get; init; } = "pp-ocrv4-mobile";

    [JsonPropertyName("hardwareBackend")]
    public string HardwareBackend { get; init; } = "Auto";

    [JsonPropertyName("vlmProviderId")]
    public string? VlmProviderId { get; init; }

    [JsonPropertyName("vlmModel")]
    public string? VlmModel { get; init; }

    [JsonPropertyName("cascadeConfidenceThreshold")]
    public float CascadeConfidenceThreshold { get; init; } = 0.72f;

    [JsonPropertyName("roi")]
    public OcrRoi? Roi { get; init; }

    [JsonPropertyName("maxSideLen")]
    public int MaxSideLen { get; init; } = 1536;

    [JsonPropertyName("limitSideLen")]
    public int LimitSideLen { get; init; }

    [JsonPropertyName("padding")]
    public int Padding { get; init; } = 32;

    [JsonPropertyName("rotateAngle")]
    public int? RotateAngle { get; init; }

    [JsonPropertyName("grayscale")]
    public bool Grayscale { get; init; }

    [JsonPropertyName("contrast")]
    public float Contrast { get; init; } = 1.0f;

    [JsonPropertyName("brightness")]
    public float Brightness { get; init; }

    [JsonPropertyName("binarizeThreshold")]
    public int? BinarizeThreshold { get; init; }

    [JsonPropertyName("sharpen")]
    public bool Sharpen { get; init; }

    [JsonPropertyName("doAngle")]
    public bool DoAngle { get; init; } = true;

    [JsonPropertyName("mostAngle")]
    public bool MostAngle { get; init; } = true;

    [JsonPropertyName("clsThresh")]
    public float ClsThresh { get; init; } = 0.9f;

    [JsonPropertyName("clsPreserveAspectRatio")]
    public bool ClsPreserveAspectRatio { get; init; } = true;

    [JsonPropertyName("boxThresh")]
    public float BoxThresh { get; init; } = 0.3f;

    [JsonPropertyName("boxScoreThresh")]
    public float BoxScoreThresh { get; init; } = 0.5f;

    [JsonPropertyName("unClipRatio")]
    public float UnClipRatio { get; init; } = 1.6f;

    [JsonPropertyName("widthHeightRatio")]
    public float WidthHeightRatio { get; init; } = 8.0f;

    [JsonPropertyName("minHeight")]
    public int MinHeight { get; init; } = 30;

    [JsonPropertyName("language")]
    public string Language { get; init; } = "auto";

    [JsonPropertyName("minConfidence")]
    public float MinConfidence { get; init; } = 0.5f;

    [JsonPropertyName("minMeaningfulChars")]
    public int MinMeaningfulChars { get; init; }

    [JsonPropertyName("granularity")]
    public string Granularity { get; init; } = "line";

    [JsonPropertyName("prompt")]
    public string? Prompt { get; init; }

    [JsonPropertyName("vlmOutputFormat")]
    public string VlmOutputFormat { get; init; } = "markdown";

    [JsonPropertyName("jsonSchema")]
    public string? JsonSchema { get; init; }

    [JsonPropertyName("temperature")]
    public float Temperature { get; init; } = 0.01f;

    [JsonPropertyName("maxTokens")]
    public int MaxTokens { get; init; } = 2048;

    [JsonPropertyName("enableThinking")]
    public bool? EnableThinking { get; init; }

    [JsonPropertyName("outputFormat")]
    public string OutputFormat { get; init; } = "plain_text";

    [JsonPropertyName("layoutMode")]
    public string LayoutMode { get; init; } = "reading_order";

    [JsonPropertyName("includeBoxes")]
    public bool IncludeBoxes { get; init; } = true;

    [JsonPropertyName("includeEffectiveOptions")]
    public bool IncludeEffectiveOptions { get; init; } = true;

    [JsonPropertyName("includeTimings")]
    public bool IncludeTimings { get; init; } = true;

    [JsonPropertyName("useCache")]
    public bool UseCache { get; init; } = true;

    [JsonPropertyName("timeoutSeconds")]
    public int TimeoutSeconds { get; init; } = 60;
}

public sealed record OcrImageFrame(
    ReadOnlyMemory<byte> EncodedBytes,
    string MimeType,
    int Width,
    int Height,
    string ContentSha256);

public sealed record OcrEngineOutput(
    string Text,
    float Confidence,
    string ModelName,
    IReadOnlyList<OcrLine>? Lines = null,
    bool IsSuccess = true,
    string? ErrorMessage = null,
    bool IsTimeout = false);

public sealed record OcrEngineStatusInfo(
    [property: JsonPropertyName("engineId")] string EngineId,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("isAvailable")] bool IsAvailable,
    [property: JsonPropertyName("circuitState")] string CircuitState,
    [property: JsonPropertyName("consecutiveFailures")] int ConsecutiveFailures,
    [property: JsonPropertyName("cooldownRemainingSeconds")] double CooldownRemainingSeconds,
    [property: JsonPropertyName("capabilities")] OcrEngineCapabilities Capabilities);

public interface IOcrEngineAdapter
{
    string EngineId { get; }
    string DisplayName { get; }
    OcrEngineKind Kind { get; }
    OcrEngineCapabilities Capabilities { get; }
    bool IsAvailable { get; }

    Task<OcrEngineOutput> RecognizeAsync(
        OcrImageFrame frame,
        OcrEffectiveOptions options,
        CancellationToken ct = default);
}

public sealed class OcrRateLimitException : Exception
{
    public OcrRateLimitException(string message) : base(message) { }
}
