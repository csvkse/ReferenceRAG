using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.Services;

/// <summary>
/// 版面阅读顺序与多格式输出适配器 (Layout Strategy & Output Adapter)
/// 支持：raw / reading_order（同行聚类+从左到右排列）/ paragraph_merge（段落与多栏换行合并），
/// 以及 plain_text / markdown / json 输出格式化。
/// </summary>
public sealed class OcrLayoutFormatter
{
    private static readonly JsonSerializerOptions JsonOutOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public (string FullText, IReadOnlyList<OcrLine> OrderedLines) Format(
        IReadOnlyList<OcrLine> rawLines,
        string rawText,
        OcrEffectiveOptions options)
    {
        if (rawLines.Count == 0)
        {
            var trimmed = rawText?.Trim() ?? string.Empty;
            if (string.Equals(options.OutputFormat, "json", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = FormatJsonFallback(trimmed, Array.Empty<OcrLine>(), options);
            }
            return (trimmed, Array.Empty<OcrLine>());
        }

        var ordered = OrderLines(rawLines, options.LayoutMode);

        IReadOnlyList<OcrLine> finalLines = ordered;
        if (!options.IncludeBoxes)
        {
            finalLines = ordered.Select(l => l with { Box = null, Words = null }).ToArray();
        }
        else if (options.Granularity is not ("word" or "char"))
        {
            finalLines = ordered.Select(l => l.Words != null ? l with { Words = null } : l).ToArray();
        }

        string formattedText;
        if (string.Equals(options.OutputFormat, "json", StringComparison.OrdinalIgnoreCase))
        {
            var plainText = FormatText(ordered, options.LayoutMode, "plain_text");
            formattedText = FormatJsonFallback(rawText, finalLines, options, plainText);
        }
        else
        {
            formattedText = FormatText(ordered, options.LayoutMode, options.OutputFormat);
        }

        return (formattedText, finalLines);
    }

    private static string FormatJsonFallback(
        string rawText,
        IReadOnlyList<OcrLine> lines,
        OcrEffectiveOptions options,
        string? plainTextOverride = null)
    {
        var candidate = UnwrapMarkdownJsonFence(rawText);
        if (!string.IsNullOrWhiteSpace(candidate) && (candidate.StartsWith('{') || candidate.StartsWith('[')))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                return candidate;
            }
            catch
            {
                // 非严格 JSON 时降级为标准结构化 JSON 包装
            }
        }

        var payload = new
        {
            text = plainTextOverride ?? string.Join('\n', lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0)),
            lines = lines.Select(l => new
            {
                text = l.Text,
                confidence = l.Confidence,
                box = options.IncludeBoxes ? l.Box : null,
                words = (options.IncludeBoxes && options.Granularity is "word" or "char") ? l.Words : null
            }).ToArray()
        };
        return JsonSerializer.Serialize(payload, JsonOutOptions);
    }

    private static string UnwrapMarkdownJsonFence(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
            s = s["```json".Length..].TrimStart();
        else if (s.StartsWith("```", StringComparison.Ordinal))
            s = s["```".Length..].TrimStart();
        if (s.EndsWith("```", StringComparison.Ordinal))
            s = s[..^3].TrimEnd();
        return s;
    }

    private static IReadOnlyList<OcrLine> OrderLines(IReadOnlyList<OcrLine> lines, string layoutMode)
    {
        if (string.Equals(layoutMode, "raw", StringComparison.OrdinalIgnoreCase))
            return lines;

        var withBoxes = lines.Where(l => l.Box != null).ToList();
        if (withBoxes.Count == 0 || withBoxes.Count != lines.Count)
            return lines;

        // 按中心点 Y 聚类，允许行高一半的垂直抖动作为同一物理文本行
        var items = lines.Select(line =>
        {
            var b = line.Box!;
            double minY = Math.Min(Math.Min(b.TopLeft.Y, b.TopRight.Y), Math.Min(b.BottomLeft.Y, b.BottomRight.Y));
            double maxY = Math.Max(Math.Max(b.TopLeft.Y, b.TopRight.Y), Math.Max(b.BottomLeft.Y, b.BottomRight.Y));
            double minX = Math.Min(b.TopLeft.X, b.BottomLeft.X);
            double centerY = (minY + maxY) * 0.5;
            double height = Math.Max(8.0, maxY - minY);
            return (Line: line, CenterY: centerY, MinX: minX, Height: height);
        }).OrderBy(x => x.CenterY).ToList();

        var rows = new List<List<(OcrLine Line, double CenterY, double MinX, double Height)>>();
        foreach (var item in items)
        {
            var lastRow = rows.Count > 0 ? rows[^1] : null;
            if (lastRow != null)
            {
                double rowAvgY = lastRow.Average(r => r.CenterY);
                double rowAvgH = lastRow.Average(r => r.Height);
                if (Math.Abs(item.CenterY - rowAvgY) <= Math.Max(rowAvgH * 0.55, 6.0))
                {
                    lastRow.Add(item);
                    continue;
                }
            }
            rows.Add([item]);
        }

        var ordered = new List<OcrLine>(lines.Count);
        foreach (var row in rows)
        {
            row.Sort((a, b) => a.MinX.CompareTo(b.MinX));
            foreach (var entry in row)
                ordered.Add(entry.Line);
        }

        return ordered;
    }

    private static string FormatText(IReadOnlyList<OcrLine> lines, string layoutMode, string outputFormat)
    {
        if (lines.Count == 0) return string.Empty;

        bool mergeParagraphs = string.Equals(layoutMode, "paragraph_merge", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(outputFormat, "markdown", StringComparison.OrdinalIgnoreCase);

        if (!mergeParagraphs || lines.All(l => l.Box == null))
        {
            return string.Join('\n', lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0));
        }

        var sb = new StringBuilder();
        double? prevMaxY = null;
        double? prevHeight = null;
        double? prevCenterY = null;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var text = line.Text.Trim();
            if (text.Length == 0) continue;

            var b = line.Box;
            if (b == null)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(text);
                continue;
            }

            double minY = Math.Min(Math.Min(b.TopLeft.Y, b.TopRight.Y), Math.Min(b.BottomLeft.Y, b.BottomRight.Y));
            double maxY = Math.Max(Math.Max(b.TopLeft.Y, b.TopRight.Y), Math.Max(b.BottomLeft.Y, b.BottomRight.Y));
            double height = Math.Max(8.0, maxY - minY);
            double centerY = (minY + maxY) * 0.5;

            if (sb.Length == 0)
            {
                sb.Append(text);
            }
            else if (prevCenterY.HasValue && Math.Abs(centerY - prevCenterY.Value) <= Math.Max((prevHeight ?? height) * 0.55, 6.0))
            {
                // 同一水平行多段（如表格列或两栏），使用分隔符拼入同行
                sb.Append(string.Equals(outputFormat, "markdown", StringComparison.OrdinalIgnoreCase) ? "  " : " ");
                sb.Append(text);
            }
            else if (prevMaxY.HasValue && prevHeight.HasValue && (minY - prevMaxY.Value) > prevHeight.Value * 0.85)
            {
                // 段落间距较大，空一行分段
                sb.AppendLine();
                sb.AppendLine();
                sb.Append(text);
            }
            else
            {
                sb.AppendLine();
                sb.Append(text);
            }

            prevMaxY = maxY;
            prevHeight = height;
            prevCenterY = centerY;
        }

        return sb.ToString();
    }
}
