using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Services;

/// <summary>
/// 统一推理思维链清洗器（Core 层单一事实来源）
/// 用于在非推理消费场景（如通用 OCR、工具摘要、历史消息裁剪）中剥离 &lt;think&gt;/&lt;thought&gt;/&lt;reasoning&gt; 标签，
/// 覆盖成对闭合、尾部截断未闭合与孤立闭合前导块三类常见输出形态。
/// </summary>
public static class ReasoningOutputSanitizer
{
    private static readonly Regex PairedReasoningRegex = new(
        @"<\s*(?:think|thought|reasoning)\b[^>]*>[\s\S]*?<\s*/\s*(?:think|thought|reasoning)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnclosedReasoningRegex = new(
        @"<\s*(?:think|thought|reasoning)\b[^>]*>[\s\S]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingOrphanCloseRegex = new(
        @"^(?![\s\S]*<\s*(?:think|thought|reasoning)\b)[\s\S]*?<\s*/\s*(?:think|thought|reasoning)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 剥离所有可识别的推理思维链块（支持大小写、成对标签、尾部未闭合以及 Prompt 预填开标签导致的孤立闭合标签前缀）。
    /// </summary>
    public static string StripReasoningBlocks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        // 1. 移除成对闭合的 <think>...</think> / <thought>...</thought> / <reasoning>...</reasoning>
        var cleaned = PairedReasoningRegex.Replace(text, string.Empty);

        // 2. 若 Prompt 预填了 <think> 且回复仅返回前半段推理文本 + 孤立的 </think>，从开头剥离至闭合标签末尾
        cleaned = LeadingOrphanCloseRegex.Replace(cleaned, string.Empty);

        // 3. 移除可能残余的未闭合 <think> 标签开头至末尾
        cleaned = UnclosedReasoningRegex.Replace(cleaned, string.Empty);

        return cleaned.Trim();
    }

    /// <summary>
    /// 统一净化 OCR 引擎原始输出：先整段剥离多行思维链块，再对不带坐标框的 VLM 行数组按纯净正文重建，
    /// 或对带坐标框的混合输出按行清洗并剔除思考残留行。
    /// </summary>
    public static OcrEngineOutput SanitizeOcrOutput(OcrEngineOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.IsSuccess) return output;

        var rawText = output.Text ?? string.Empty;
        var cleanText = StripReasoningBlocks(rawText);
        bool textChanged = !string.Equals(cleanText, rawText.Trim(), StringComparison.Ordinal);

        if (!textChanged && (output.Lines == null || output.Lines.Count == 0 ||
            !output.Lines.Any(l => ContainsReasoningMarker(l.Text))))
        {
            return output;
        }

        if (string.IsNullOrWhiteSpace(cleanText))
        {
            return output with
            {
                Text = string.Empty,
                Lines = Array.Empty<OcrLine>()
            };
        }

        IReadOnlyList<OcrLine> cleanLines;
        bool hasGeometricBoxes = output.Lines is { Count: > 0 } && output.Lines.Any(l => l.Box != null);
        if (!hasGeometricBoxes)
        {
            float fallbackConfidence = output.Lines is { Count: > 0 }
                ? output.Lines.Average(l => l.Confidence)
                : output.Confidence;

            cleanLines = cleanText
                .Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .Select(l => new OcrLine(l, fallbackConfidence))
                .ToArray();
        }
        else
        {
            cleanLines = output.Lines!
                .Select(l => l with { Text = StripReasoningBlocks(l.Text) })
                .Where(l => !string.IsNullOrWhiteSpace(l.Text))
                .ToArray();
        }

        return output with
        {
            Text = cleanText,
            Lines = cleanLines
        };
    }

    public static bool ContainsReasoningMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("<think", StringComparison.OrdinalIgnoreCase)
            || text.Contains("</think", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<thought", StringComparison.OrdinalIgnoreCase)
            || text.Contains("</thought", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<reasoning", StringComparison.OrdinalIgnoreCase)
            || text.Contains("</reasoning", StringComparison.OrdinalIgnoreCase);
    }
}
