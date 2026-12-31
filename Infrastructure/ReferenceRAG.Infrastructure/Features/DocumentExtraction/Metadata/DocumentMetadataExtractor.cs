using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Metadata;

/// <summary>
/// 文档元数据提取器契约
/// </summary>
public interface IDocumentMetadataExtractor
{
    DocumentMetadata Extract(
        string? text,
        string? sourceKey,
        string? locator = null,
        string? sourceRevision = null,
        DateTime? fileMtimeUtc = null,
        string? fallbackTitle = null);
}

/// <summary>
/// 默认文档元数据提取器：
/// 实现 YAML Frontmatter 解析与三层日期裁决策略（Frontmatter date > 路径 YYYY-MM-DD > 文件 UTC mtime）。
/// </summary>
public sealed partial class DocumentMetadataExtractor : IDocumentMetadataExtractor
{
    public static DocumentMetadataExtractor Default { get; } = new();

    [GeneratedRegex(@"(?<!\d)((?:19|20)\d{2})[-/_](0[1-9]|1[0-2])[-/_](0[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PathDateRegex();

    [GeneratedRegex(@"^((?:19|20)\d{2})[-/](0?[1-9]|1[0-2])[-/](0?[1-9]|[12]\d|3[01])$", RegexOptions.CultureInvariant)]
    private static partial Regex PureDateSlashOrDashRegex();

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HasTimezoneSuffixRegex();

    public DocumentMetadata Extract(
        string? text,
        string? sourceKey,
        string? locator = null,
        string? sourceRevision = null,
        DateTime? fileMtimeUtc = null,
        string? fallbackTitle = null)
    {
        var fm = YamlFrontmatterParser.Parse(text);

        string? title = null;
        string? category = null;
        string? sourceId = null;
        IReadOnlyList<string>? tags = null;

        DateTime? docDateUtc = null;
        string docDateSource = "none";

        if (fm.HasFrontmatter)
        {
            if (fm.Scalars.TryGetValue("title", out var fmTitle) && !string.IsNullOrWhiteSpace(fmTitle))
                title = fmTitle.Trim();

            if (fm.Scalars.TryGetValue("category", out var fmCategory) && !string.IsNullOrWhiteSpace(fmCategory))
                category = NormalizeField(fmCategory);

            if (fm.Scalars.TryGetValue("source_id", out var fmSourceId) && !string.IsNullOrWhiteSpace(fmSourceId))
                sourceId = NormalizeField(fmSourceId);
            else if (fm.Scalars.TryGetValue("sourceId", out var fmSourceIdCamel) && !string.IsNullOrWhiteSpace(fmSourceIdCamel))
                sourceId = NormalizeField(fmSourceIdCamel);

            if (fm.Lists.TryGetValue("tags", out var fmTags) && fmTags.Count > 0)
            {
                tags = DeduplicateTags(fmTags);
            }
            else if (fm.Scalars.TryGetValue("tags", out var fmTagScalar) && !string.IsNullOrWhiteSpace(fmTagScalar))
            {
                tags = DeduplicateTags(fmTagScalar.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            // Stage 1: Frontmatter date (优先 date，其次 published_at / created_at)
            foreach (var dateKey in new[] { "date", "published_at", "created_at" })
            {
                if (fm.Scalars.TryGetValue(dateKey, out var rawDate) && TryParseFrontmatterDate(rawDate, out var parsedDate))
                {
                    docDateUtc = parsedDate;
                    docDateSource = "frontmatter";
                    break;
                }
            }
        }

        // Stage 2: 路径 YYYY-MM-DD（优先取最末/最具体的合法公历日期）
        if (!docDateUtc.HasValue && TryResolvePathDate(sourceKey, out var pathDate))
        {
            docDateUtc = pathDate;
            docDateSource = "path";
        }

        // Stage 3: 文件 UTC mtime（优先显式参数 -> SourceRevision ticks -> File.GetLastWriteTimeUtc）
        if (!docDateUtc.HasValue && TryResolveFileMtimeUtc(fileMtimeUtc, sourceRevision, locator, out var mtimeUtc))
        {
            docDateUtc = mtimeUtc;
            docDateSource = "mtime";
        }

        long? epochMs = docDateUtc.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(docDateUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
            : null;

        return new DocumentMetadata(
            DocDateUtc: docDateUtc,
            DocDateEpochMs: epochMs,
            DocDateSource: docDateSource,
            Category: category,
            SourceId: sourceId,
            Tags: tags,
            Title: title ?? fallbackTitle,
            MetadataVersion: DocumentMetadata.CurrentMetadataVersion);
    }

    public static bool TryParseFrontmatterDate(string? raw, out DateTime utcDate)
    {
        utcDate = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var text = raw.Trim();

        // 纯日期 2026-12-31 或 2026/12/31 -> 00:00:00Z
        var pureMatch = PureDateSlashOrDashRegex().Match(text);
        if (pureMatch.Success)
        {
            int year = int.Parse(pureMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(pureMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            int day = int.Parse(pureMatch.Groups[3].Value, CultureInfo.InvariantCulture);
            if (DateOnly.TryParseExact($"{year:D4}-{month:D2}-{day:D2}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                utcDate = new DateTime(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Utc);
                return true;
            }
            return false;
        }

        // 带显式时区偏移（Z 或 ±HH:MM）
        if (HasTimezoneSuffixRegex().IsMatch(text))
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            {
                utcDate = dto.UtcDateTime;
                return true;
            }
            return false;
        }

        // 无时区时间戳（如 2026-12-31 08:30:00）默认视为 UTC
        if (text.Length >= 8 && char.IsDigit(text[0]) &&
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            utcDate = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            return true;
        }

        return false;
    }

    public static bool TryResolvePathDate(string? sourceKey, out DateTime utcDate)
    {
        utcDate = default;
        if (string.IsNullOrWhiteSpace(sourceKey)) return false;

        var matches = PathDateRegex().Matches(sourceKey);
        // 路径含多个日期时，取最接近文件名的最后一个合法公历日期
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            var candidate = $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}";
            if (DateOnly.TryParseExact(candidate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
            {
                utcDate = new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 0, 0, 0, DateTimeKind.Utc);
                return true;
            }
        }

        return false;
    }

    public static bool TryResolveFileMtimeUtc(
        DateTime? explicitMtimeUtc,
        string? sourceRevision,
        string? locator,
        out DateTime utcDate)
    {
        if (explicitMtimeUtc.HasValue && explicitMtimeUtc.Value.Year >= 1970)
        {
            utcDate = explicitMtimeUtc.Value.Kind == DateTimeKind.Utc
                ? explicitMtimeUtc.Value
                : explicitMtimeUtc.Value.ToUniversalTime();
            return true;
        }

        // SourceRevision 格式通常为 "{lastWriteTimeUtc.Ticks}_{length}"
        if (!string.IsNullOrWhiteSpace(sourceRevision))
        {
            var sep = sourceRevision.IndexOf('_');
            var tickPart = sep > 0 ? sourceRevision[..sep] : sourceRevision;
            if (long.TryParse(tickPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) &&
                ticks >= DateTime.UnixEpoch.Ticks &&
                ticks <= DateTime.MaxValue.Ticks)
            {
                var dt = new DateTime(ticks, DateTimeKind.Utc);
                if (dt.Year >= 1970 && dt.Year <= 2200)
                {
                    utcDate = dt;
                    return true;
                }
            }
        }

        // 最后尝试物理文件 GetLastWriteTimeUtc（严格禁止 GetLastWriteTime）
        if (!string.IsNullOrWhiteSpace(locator))
        {
            try
            {
                var path = locator.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(locator, UriKind.Absolute, out var uri)
                    ? uri.LocalPath
                    : locator;
                if (File.Exists(path))
                {
                    utcDate = File.GetLastWriteTimeUtc(path);
                    return true;
                }
            }
            catch
            {
                // 忽略无效路径或无权限探测
            }
        }

        utcDate = default;
        return false;
    }

    private static string? NormalizeField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= DateRangeFilterNormalizer.MaxMetadataValueLength
            ? trimmed
            : trimmed[..DateRangeFilterNormalizer.MaxMetadataValueLength];
    }

    private static IReadOnlyList<string>? DeduplicateTags(IEnumerable<string> rawTags)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in rawTags)
        {
            var norm = NormalizeField(t);
            if (norm != null && seen.Add(norm))
            {
                list.Add(norm);
                if (list.Count >= YamlFrontmatterParser.MaxTagsCount) break;
            }
        }
        return list.Count > 0 ? list : null;
    }
}
