using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 内置 + 自定义 OCR 参数预设管理（持久化于 ComponentConfigHub 的 "ocr.profiles" 键）
/// </summary>
public sealed class OcrProfileStore : IOcrProfileStore
{
    public const string ConfigKey = "ocr.profiles";
    private static readonly Regex ProfileIdPattern = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{1,63}$", RegexOptions.Compiled);

    private readonly IComponentConfigHub _configHub;

    public OcrProfileStore(IComponentConfigHub configHub)
    {
        _configHub = configHub ?? throw new ArgumentNullException(nameof(configHub));
    }

    public static IReadOnlyList<OcrNamedProfile> BuiltinProfiles { get; } =
    [
        new OcrNamedProfile
        {
            Id = "balanced",
            Name = "通用均衡 (Balanced)",
            Description = "默认通用场景：端侧自适应分辨率与方向校正，保留行坐标与阅读顺序重组",
            IsBuiltin = true,
            Parameters = new OcrCustomParameters
            {
                Engine = new OcrEngineOptionsInput { Strategy = "auto", PreferredEngine = "rapid_ocr" },
                Preprocessing = new OcrPreprocessingOptions { MaxSideLen = 1536, Padding = 32, Contrast = 1.0f },
                Detection = new OcrDetectionOptions { DoAngle = true, MostAngle = true, BoxThresh = 0.3f, BoxScoreThresh = 0.5f, UnClipRatio = 1.6f },
                Recognition = new OcrRecognitionOptions { Language = "auto", MinConfidence = 0.5f, MinMeaningfulChars = 0, Granularity = "line" },
                Output = new OcrOutputOptions { Format = "plain_text", LayoutMode = "reading_order", IncludeBoxes = true, UseCache = true }
            }
        },
        new OcrNamedProfile
        {
            Id = "document-hd",
            Name = "高清扫描文档 (Document HD)",
            Description = "高分辨率多栏论文与扫描文档：开启高分辨率长边与 Markdown 段落排版重建",
            IsBuiltin = true,
            Parameters = new OcrCustomParameters
            {
                Engine = new OcrEngineOptionsInput { Strategy = "fallback", PreferredEngine = "rapid_ocr", ModelPackage = "pp-ocrv4-server" },
                Preprocessing = new OcrPreprocessingOptions { MaxSideLen = 2048, LimitSideLen = 736, Padding = 50, Contrast = 1.05f },
                Detection = new OcrDetectionOptions { DoAngle = true, MostAngle = true, BoxThresh = 0.28f, BoxScoreThresh = 0.45f, UnClipRatio = 1.7f },
                Recognition = new OcrRecognitionOptions { Language = "auto", MinConfidence = 0.45f, MinMeaningfulChars = 0, Granularity = "line" },
                Output = new OcrOutputOptions { Format = "markdown", LayoutMode = "paragraph_merge", IncludeBoxes = true, UseCache = true }
            }
        },
        new OcrNamedProfile
        {
            Id = "receipt-enhance",
            Name = "票据增强与级联 (Receipt Enhance)",
            Description = "模糊拍照、热敏小票与低对比度票据：灰度化+对比度锐化+低框阈，低置信度自动升级 VLM 精识",
            IsBuiltin = true,
            Parameters = new OcrCustomParameters
            {
                Engine = new OcrEngineOptionsInput { Strategy = "cascade", PreferredEngine = "rapid_ocr", CascadeConfidenceThreshold = 0.72f },
                Preprocessing = new OcrPreprocessingOptions { MaxSideLen = 2048, Padding = 40, Grayscale = true, Contrast = 1.35f, Sharpen = true },
                Detection = new OcrDetectionOptions { DoAngle = true, MostAngle = true, BoxThresh = 0.22f, BoxScoreThresh = 0.4f, UnClipRatio = 1.8f },
                Recognition = new OcrRecognitionOptions { Language = "auto", MinConfidence = 0.35f, MinMeaningfulChars = 0, Granularity = "line" },
                Vlm = new OcrVlmOptions
                {
                    Prompt = "请精确转录图片中所有文字、金额、日期与关键字段，保留原有结构与换行，仅输出结果不要额外说明。",
                    OutputFormat = "markdown"
                },
                Output = new OcrOutputOptions { Format = "markdown", LayoutMode = "reading_order", IncludeBoxes = true, UseCache = true }
            }
        },
        new OcrNamedProfile
        {
            Id = "table-markdown",
            Name = "复杂表格/公式 VLM (Table Markdown)",
            Description = "优先采用视觉大模型（Cloud/Local VLM）精准还原复杂合并表格、数学公式与版式",
            IsBuiltin = true,
            Parameters = new OcrCustomParameters
            {
                Engine = new OcrEngineOptionsInput { Strategy = "fallback", PreferredEngine = "cloud_vlm" },
                Preprocessing = new OcrPreprocessingOptions { MaxSideLen = 2048, Padding = 0 },
                Recognition = new OcrRecognitionOptions { Language = "auto", MinConfidence = 0.0f, MinMeaningfulChars = 0, Granularity = "line" },
                Vlm = new OcrVlmOptions
                {
                    Prompt = "请完整提取图片中的所有文字与表格内容。表格请使用标准 Markdown 表格语法还原，数学公式使用 LaTeX 表示，直接输出正文，不要附加问候或解释。",
                    OutputFormat = "markdown",
                    Temperature = 0.01f,
                    MaxTokens = 4096
                },
                Output = new OcrOutputOptions { Format = "markdown", LayoutMode = "raw", IncludeBoxes = false, UseCache = true }
            }
        },
        new OcrNamedProfile
        {
            Id = "fast-screenshot",
            Name = "极速截图取词 (Fast Screenshot)",
            Description = "桌面/网页清晰截图：跳过方向分类器与坐标输出，最低延迟返回纯文本",
            IsBuiltin = true,
            Parameters = new OcrCustomParameters
            {
                Engine = new OcrEngineOptionsInput { Strategy = "explicit", PreferredEngine = "rapid_ocr" },
                Preprocessing = new OcrPreprocessingOptions { MaxSideLen = 1280, Padding = 32 },
                Detection = new OcrDetectionOptions { DoAngle = false, MostAngle = false },
                Recognition = new OcrRecognitionOptions { Language = "auto", MinConfidence = 0.5f, MinMeaningfulChars = 0, Granularity = "text_only" },
                Output = new OcrOutputOptions { Format = "plain_text", LayoutMode = "reading_order", IncludeBoxes = false, UseCache = true }
            }
        }
    ];

    public async Task<IReadOnlyList<OcrNamedProfile>> ListAsync(CancellationToken ct = default)
    {
        var customMap = await LoadCustomProfilesAsync(ct);
        var result = new List<OcrNamedProfile>(BuiltinProfiles.Count + customMap.Count);
        foreach (var builtin in BuiltinProfiles)
        {
            if (customMap.TryGetValue(builtin.Id, out var overridden))
            {
                overridden.IsBuiltin = true;
                result.Add(overridden);
            }
            else
            {
                result.Add(builtin);
            }
        }

        foreach (var custom in customMap.Values
                     .Where(p => BuiltinProfiles.All(b => !string.Equals(b.Id, p.Id, StringComparison.OrdinalIgnoreCase)))
                     .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            custom.IsBuiltin = false;
            result.Add(custom);
        }

        return result;
    }

    public async Task<OcrNamedProfile?> GetAsync(string profileId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        var all = await ListAsync(ct);
        return all.FirstOrDefault(p => string.Equals(p.Id, profileId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task<OcrNamedProfile> SaveAsync(OcrNamedProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var id = profile.Id?.Trim() ?? string.Empty;
        if (!ProfileIdPattern.IsMatch(id))
            throw new ArgumentException("预设 ID 必须为 2~64 位字母、数字、下划线或连字符，且以字母或数字开头。");

        OcrParameterResolver.ValidateCustomParameters(profile.Parameters);

        var customMap = await LoadCustomProfilesAsync(ct);
        var isBuiltin = BuiltinProfiles.Any(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
        var normalized = new OcrNamedProfile
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(profile.Name) ? id : profile.Name.Trim(),
            Description = profile.Description?.Trim() ?? string.Empty,
            IsBuiltin = isBuiltin,
            Parameters = profile.Parameters ?? new OcrCustomParameters()
        };

        customMap[id] = normalized;
        await _configHub.SaveOptionsAsync(ConfigKey, customMap.Values.ToList(), ct);
        return normalized;
    }

    public async Task<bool> DeleteAsync(string profileId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        var id = profileId.Trim();
        var customMap = await LoadCustomProfilesAsync(ct);
        var isBuiltin = BuiltinProfiles.Any(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
        if (!customMap.Remove(id))
        {
            if (isBuiltin)
                throw new InvalidOperationException($"内置预设 '{id}' 未被自定义覆盖，不可直接删除。");
            return false;
        }

        await _configHub.SaveOptionsAsync(ConfigKey, customMap.Values.ToList(), ct);
        return true;
    }

    private async Task<Dictionary<string, OcrNamedProfile>> LoadCustomProfilesAsync(CancellationToken ct)
    {
        var list = await _configHub.GetOptionsAsync<List<OcrNamedProfile>>(ConfigKey, ct);
        var dict = new Dictionary<string, OcrNamedProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list)
        {
            if (item != null && !string.IsNullOrWhiteSpace(item.Id))
            {
                dict[item.Id.Trim()] = item;
            }
        }
        return dict;
    }
}
