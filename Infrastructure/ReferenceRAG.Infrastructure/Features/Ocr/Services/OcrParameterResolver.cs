using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 四级 OCR 参数合并与强校验责任链 (Strategy / Chain of Responsibility)
/// SystemDefaults -> OcrExecutionOptions -> NamedProfile -> RequestOverrides
/// </summary>
public sealed class OcrParameterResolver
{
    private static readonly HashSet<string> ValidStrategies = new(StringComparer.OrdinalIgnoreCase)
        { "auto", "explicit", "cascade", "fallback" };

    private static readonly HashSet<string> ValidEngines = new(StringComparer.OrdinalIgnoreCase)
        { "rapid_ocr", "rapidocr", "cloud_vlm", "cloudvlm", "local_vlm", "localvlm", "mock" };

    private static readonly HashSet<string> ValidBackends = new(StringComparer.OrdinalIgnoreCase)
        { "Auto", "CPU", "DirectML", "CUDA" };

    private static readonly HashSet<string> ValidGranularities = new(StringComparer.OrdinalIgnoreCase)
        { "text_only", "line", "word", "char" };

    private static readonly HashSet<string> ValidFormats = new(StringComparer.OrdinalIgnoreCase)
        { "plain_text", "text", "markdown", "json" };

    private static readonly HashSet<string> ValidLayoutModes = new(StringComparer.OrdinalIgnoreCase)
        { "raw", "reading_order", "paragraph_merge" };

    private readonly IOcrProfileStore _profileStore;

    public OcrParameterResolver(IOcrProfileStore profileStore)
    {
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    }

    public async Task<OcrEffectiveOptions> ResolveAsync(
        OcrExecutionOptions executionOptions,
        OcrCustomParameters? requestParameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);
        if (requestParameters != null)
        {
            ValidateCustomParameters(requestParameters);
        }

        // 1. 决定生效预设 ID（请求显式 > 全局默认 > balanced）
        string profileId = !string.IsNullOrWhiteSpace(requestParameters?.Profile)
            ? requestParameters.Profile.Trim()
            : (!string.IsNullOrWhiteSpace(executionOptions.DefaultProfile) ? executionOptions.DefaultProfile.Trim() : "balanced");

        OcrNamedProfile? profile = await _profileStore.GetAsync(profileId, ct);
        if (profile == null && !string.IsNullOrWhiteSpace(requestParameters?.Profile))
        {
            throw new ArgumentException($"未知的 OCR 参数预设: '{profileId}'。请先通过预设清单查询可用预设。");
        }

        // 2. 初始化：系统默认 + OcrExecutionOptions 全局配置
        var opts = new OcrEffectiveOptions
        {
            AppliedProfile = profile?.Id ?? "custom",
            Strategy = executionOptions.Engine switch
            {
                var e when string.Equals(e, "Cascade", StringComparison.OrdinalIgnoreCase) => "cascade",
                var e when string.Equals(e, "Auto", StringComparison.OrdinalIgnoreCase) => "auto",
                _ => "fallback"
            },
            PreferredEngine = NormalizeEngineId(executionOptions.Engine),
            ModelPackage = string.IsNullOrWhiteSpace(executionOptions.ModelPackage) ? "pp-ocrv4-mobile" : executionOptions.ModelPackage,
            HardwareBackend = NormalizeBackend(executionOptions.PreferredBackend),
            VlmProviderId = executionOptions.VlmProviderId,
            VlmModel = executionOptions.VlmModel,
            CascadeConfidenceThreshold = Math.Clamp(executionOptions.CascadeConfidenceThreshold, 0f, 1f),
            MaxSideLen = Math.Clamp(executionOptions.MaxImageDimension, 256, 4096),
            MinConfidence = Math.Clamp(executionOptions.ConfidenceThreshold, 0f, 1f),
            MinMeaningfulChars = requestParameters?.IsExternalInvocation == true ? 0 : Math.Max(0, executionOptions.MinMeaningfulCharThreshold),
            TimeoutSeconds = Math.Clamp(executionOptions.TimeoutSeconds, 5, 300),
            UseCache = executionOptions.EnableResultCache
        };

        // 3. 叠加预设层 (NamedProfile)
        if (profile?.Parameters != null)
        {
            opts = ApplyLayer(opts, profile.Parameters, executionOptions);
        }

        // 4. 叠加单次请求层 (RequestOverrides)
        if (requestParameters != null)
        {
            opts = ApplyLayer(opts, requestParameters, executionOptions);
        }

        return opts;
    }

    public static void ValidateCustomParameters(OcrCustomParameters? p)
    {
        if (p == null) return;

        if (p.Engine != null)
        {
            if (!string.IsNullOrWhiteSpace(p.Engine.Strategy) && !ValidStrategies.Contains(p.Engine.Strategy.Trim()))
                throw new ArgumentException($"engine.strategy 无效: '{p.Engine.Strategy}'。可选值: auto, explicit, cascade, fallback。");

            if (!string.IsNullOrWhiteSpace(p.Engine.PreferredEngine) && !ValidEngines.Contains(p.Engine.PreferredEngine.Trim()))
                throw new ArgumentException($"engine.preferredEngine 无效: '{p.Engine.PreferredEngine}'。可选值: rapid_ocr, cloud_vlm, local_vlm。");

            if (!string.IsNullOrWhiteSpace(p.Engine.HardwareBackend) && !ValidBackends.Contains(p.Engine.HardwareBackend.Trim()))
                throw new ArgumentException($"engine.hardwareBackend 无效: '{p.Engine.HardwareBackend}'。可选值: Auto, CPU, DirectML, CUDA。");

            if (p.Engine.CascadeConfidenceThreshold is { } cct && (!float.IsFinite(cct) || cct < 0f || cct > 1f))
                throw new ArgumentException("engine.cascadeConfidenceThreshold 必须在 0.0 至 1.0 之间。");
        }

        if (p.Preprocessing != null)
        {
            var pre = p.Preprocessing;
            if (pre.Roi != null)
            {
                if (pre.Roi.Width <= 0 || pre.Roi.Height <= 0 || pre.Roi.X < 0 || pre.Roi.Y < 0)
                    throw new ArgumentException("preprocessing.roi 的 x/y 必须 >= 0 且 width/height 必须 > 0。");
                if (!string.Equals(pre.Roi.Unit, "normalized", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(pre.Roi.Unit, "pixel", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("preprocessing.roi.unit 仅支持 'normalized' 或 'pixel'。");
                if (string.Equals(pre.Roi.Unit, "normalized", StringComparison.OrdinalIgnoreCase) &&
                    (pre.Roi.X >= 1.0 || pre.Roi.Y >= 1.0 || pre.Roi.X + pre.Roi.Width > 1.0001 || pre.Roi.Y + pre.Roi.Height > 1.0001))
                    throw new ArgumentException("当 roi.unit 为 'normalized' 时，区域必须在 [0, 1] 范围内。");
            }

            if (pre.MaxSideLen is < 256 or > 4096)
                throw new ArgumentException("preprocessing.maxSideLen 必须在 256 至 4096 之间。");
            if (pre.LimitSideLen is < 0 or > 4096)
                throw new ArgumentException("preprocessing.limitSideLen 必须在 0 至 4096 之间。");
            if (pre.Padding is < 0 or > 200)
                throw new ArgumentException("preprocessing.padding 必须在 0 至 200 之间。");
            if (pre.RotateAngle is { } angle && angle is not (0 or 90 or 180 or 270))
                throw new ArgumentException("preprocessing.rotateAngle 仅支持 0, 90, 180 或 270。");
            if (pre.Contrast is { } c && (!float.IsFinite(c) || c < 0.2f || c > 3.0f))
                throw new ArgumentException("preprocessing.contrast 必须在 0.2 至 3.0 之间。");
            if (pre.Brightness is { } b && (!float.IsFinite(b) || b < -1.0f || b > 1.0f))
                throw new ArgumentException("preprocessing.brightness 必须在 -1.0 至 1.0 之间。");
            if (pre.BinarizeThreshold is < 0 or > 255)
                throw new ArgumentException("preprocessing.binarizeThreshold 必须在 0 至 255 之间。");
        }

        if (p.Detection != null)
        {
            var det = p.Detection;
            if (det.ClsThresh is { } ct && (!float.IsFinite(ct) || ct < 0.1f || ct > 1.0f))
                throw new ArgumentException("detection.clsThresh 必须在 0.1 至 1.0 之间。");
            if (det.BoxThresh is { } bt && (!float.IsFinite(bt) || bt < 0.05f || bt > 0.95f))
                throw new ArgumentException("detection.boxThresh 必须在 0.05 至 0.95 之间。");
            if (det.BoxScoreThresh is { } bst && (!float.IsFinite(bst) || bst < 0.05f || bst > 0.95f))
                throw new ArgumentException("detection.boxScoreThresh 必须在 0.05 至 0.95 之间。");
            if (det.UnClipRatio is { } ucr && (!float.IsFinite(ucr) || ucr < 1.0f || ucr > 3.5f))
                throw new ArgumentException("detection.unClipRatio 必须在 1.0 至 3.5 之间。");
            if (det.MinHeight is < 1 or > 500)
                throw new ArgumentException("detection.minHeight 必须在 1 至 500 之间。");
        }

        if (p.Recognition != null)
        {
            var rec = p.Recognition;
            if (rec.MinConfidence is { } mc && (!float.IsFinite(mc) || mc < 0f || mc > 1f))
                throw new ArgumentException("recognition.minConfidence 必须在 0.0 至 1.0 之间。");
            if (rec.MinMeaningfulChars is < 0 or > 5000)
                throw new ArgumentException("recognition.minMeaningfulChars 必须在 0 至 5000 之间。");
            if (!string.IsNullOrWhiteSpace(rec.Granularity) && !ValidGranularities.Contains(rec.Granularity.Trim()))
                throw new ArgumentException($"recognition.granularity 无效: '{rec.Granularity}'。可选值: text_only, line, word, char。");
        }

        if (p.Vlm != null)
        {
            var vlm = p.Vlm;
            if (vlm.Prompt is { Length: > 4000 })
                throw new ArgumentException("vlm.prompt 长度不能超过 4000 字符。");
            if (vlm.JsonSchema is { Length: > 16000 })
                throw new ArgumentException("vlm.jsonSchema 长度不能超过 16000 字符。");
            if (!string.IsNullOrWhiteSpace(vlm.OutputFormat) && !ValidFormats.Contains(vlm.OutputFormat.Trim()))
                throw new ArgumentException($"vlm.outputFormat 无效: '{vlm.OutputFormat}'。可选值: plain_text, markdown, json。");
            if (vlm.Temperature is { } temp && (!float.IsFinite(temp) || temp < 0f || temp > 2.0f))
                throw new ArgumentException("vlm.temperature 必须在 0.0 至 2.0 之间。");
            if (vlm.MaxTokens is < 64 or > 16384)
                throw new ArgumentException("vlm.maxTokens 必须在 64 至 16384 之间。");
        }

        if (p.Output != null)
        {
            var outp = p.Output;
            if (!string.IsNullOrWhiteSpace(outp.Format) && !ValidFormats.Contains(outp.Format.Trim()))
                throw new ArgumentException($"output.format 无效: '{outp.Format}'。可选值: plain_text, markdown, json。");
            if (!string.IsNullOrWhiteSpace(outp.LayoutMode) && !ValidLayoutModes.Contains(outp.LayoutMode.Trim()))
                throw new ArgumentException($"output.layoutMode 无效: '{outp.LayoutMode}'。可选值: raw, reading_order, paragraph_merge。");
            if (outp.TimeoutSeconds is < 5 or > 300)
                throw new ArgumentException("output.timeoutSeconds 必须在 5 至 300 秒之间。");
        }
    }

    private static OcrEffectiveOptions ApplyLayer(OcrEffectiveOptions current, OcrCustomParameters layer, OcrExecutionOptions exec)
    {
        var eng = layer.Engine;
        var pre = layer.Preprocessing;
        var det = layer.Detection;
        var rec = layer.Recognition;
        var vlm = layer.Vlm;
        var outp = layer.Output;

        string format = current.OutputFormat;
        if (!string.IsNullOrWhiteSpace(outp?.Format))
        {
            format = NormalizeFormat(outp.Format);
        }

        string vlmFormat = current.VlmOutputFormat;
        if (!string.IsNullOrWhiteSpace(vlm?.OutputFormat))
        {
            vlmFormat = NormalizeFormat(vlm.OutputFormat);
        }
        else if (!string.IsNullOrWhiteSpace(outp?.Format))
        {
            vlmFormat = format;
        }

        string granularity = !string.IsNullOrWhiteSpace(rec?.Granularity)
            ? rec.Granularity.Trim().ToLowerInvariant()
            : current.Granularity;

        bool includeBoxes = outp?.IncludeBoxes ?? (granularity == "text_only" ? false : current.IncludeBoxes);

        return current with
        {
            Strategy = !string.IsNullOrWhiteSpace(eng?.Strategy) ? eng.Strategy.Trim().ToLowerInvariant() : current.Strategy,
            PreferredEngine = !string.IsNullOrWhiteSpace(eng?.PreferredEngine) ? NormalizeEngineId(eng.PreferredEngine) : current.PreferredEngine,
            ModelPackage = !string.IsNullOrWhiteSpace(eng?.ModelPackage) ? eng.ModelPackage.Trim() : current.ModelPackage,
            HardwareBackend = !string.IsNullOrWhiteSpace(eng?.HardwareBackend) ? NormalizeBackend(eng.HardwareBackend) : current.HardwareBackend,
            VlmProviderId = !string.IsNullOrWhiteSpace(eng?.VlmProviderId) ? eng.VlmProviderId.Trim() : current.VlmProviderId,
            VlmModel = !string.IsNullOrWhiteSpace(eng?.VlmModel) ? eng.VlmModel.Trim() : current.VlmModel,
            CascadeConfidenceThreshold = eng?.CascadeConfidenceThreshold ?? current.CascadeConfidenceThreshold,

            Roi = pre?.Roi ?? current.Roi,
            MaxSideLen = pre?.MaxSideLen ?? current.MaxSideLen,
            LimitSideLen = pre?.LimitSideLen ?? current.LimitSideLen,
            Padding = pre?.Padding ?? current.Padding,
            RotateAngle = pre?.RotateAngle ?? current.RotateAngle,
            Grayscale = pre?.Grayscale ?? current.Grayscale,
            Contrast = pre?.Contrast ?? current.Contrast,
            Brightness = pre?.Brightness ?? current.Brightness,
            BinarizeThreshold = pre?.BinarizeThreshold ?? current.BinarizeThreshold,
            Sharpen = pre?.Sharpen ?? current.Sharpen,

            DoAngle = det?.DoAngle ?? current.DoAngle,
            MostAngle = det?.MostAngle ?? current.MostAngle,
            ClsThresh = det?.ClsThresh ?? current.ClsThresh,
            ClsPreserveAspectRatio = det?.ClsPreserveAspectRatio ?? current.ClsPreserveAspectRatio,
            BoxThresh = det?.BoxThresh ?? current.BoxThresh,
            BoxScoreThresh = det?.BoxScoreThresh ?? current.BoxScoreThresh,
            UnClipRatio = det?.UnClipRatio ?? current.UnClipRatio,
            WidthHeightRatio = det?.WidthHeightRatio ?? current.WidthHeightRatio,
            MinHeight = det?.MinHeight ?? current.MinHeight,

            Language = !string.IsNullOrWhiteSpace(rec?.Language) ? rec.Language.Trim() : current.Language,
            MinConfidence = rec?.MinConfidence ?? current.MinConfidence,
            MinMeaningfulChars = rec?.MinMeaningfulChars ?? current.MinMeaningfulChars,
            Granularity = granularity,

            Prompt = !string.IsNullOrWhiteSpace(vlm?.Prompt) ? vlm.Prompt.Trim() : current.Prompt,
            VlmOutputFormat = vlmFormat,
            JsonSchema = !string.IsNullOrWhiteSpace(vlm?.JsonSchema) ? vlm.JsonSchema.Trim() : current.JsonSchema,
            Temperature = vlm?.Temperature ?? current.Temperature,
            MaxTokens = vlm?.MaxTokens ?? current.MaxTokens,
            EnableThinking = vlm?.EnableThinking ?? current.EnableThinking,

            OutputFormat = format,
            LayoutMode = !string.IsNullOrWhiteSpace(outp?.LayoutMode) ? outp.LayoutMode.Trim().ToLowerInvariant() : current.LayoutMode,
            IncludeBoxes = includeBoxes,
            IncludeEffectiveOptions = outp?.IncludeEffectiveOptions ?? current.IncludeEffectiveOptions,
            IncludeTimings = outp?.IncludeTimings ?? current.IncludeTimings,
            UseCache = (outp?.UseCache ?? current.UseCache) && exec.EnableResultCache,
            TimeoutSeconds = outp?.TimeoutSeconds ?? current.TimeoutSeconds
        };
    }

    public static string NormalizeEngineId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "rapid_ocr";
        return raw.Trim().ToLowerInvariant() switch
        {
            "rapidocr" or "rapid_ocr" or "localonnx" or "local_onnx" => "rapid_ocr",
            "cloudvlm" or "cloud_vlm" => "cloud_vlm",
            "localvlm" or "local_vlm" => "local_vlm",
            "mock" or "mockocrengine" => "mock",
            "cascade" or "auto" => "rapid_ocr",
            _ => raw.Trim().ToLowerInvariant()
        };
    }

    private static string NormalizeFormat(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "text" or "plain_text" => "plain_text",
        "markdown" or "md" => "markdown",
        "json" => "json",
        _ => "plain_text"
    };

    private static string NormalizeBackend(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Auto";
        return raw.Trim().ToLowerInvariant() switch
        {
            "cpu" => "CPU",
            "directml" => "DirectML",
            "cuda" => "CUDA",
            _ => "Auto"
        };
    }
}
