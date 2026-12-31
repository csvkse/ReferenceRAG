using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Metadata;

/// <summary>
/// 文档级标准化元数据值对象
/// </summary>
public sealed record DocumentMetadata(
    DateTime? DocDateUtc = null,
    long? DocDateEpochMs = null,
    string DocDateSource = "none",
    string? Category = null,
    string? SourceId = null,
    IReadOnlyList<string>? Tags = null,
    string? Title = null,
    int MetadataVersion = 1)
{
    public const int CurrentMetadataVersion = 1;

    public static DocumentMetadata Empty { get; } = new();
}

/// <summary>
/// 检索与文档列表共用的标准化元数据过滤条件
/// </summary>
public sealed record DocumentMetadataFilter(
    DateTime? DateFromUtc = null,
    DateTime? DateToUtc = null,
    string? Category = null,
    string? SourceId = null,
    IReadOnlyList<string>? Tags = null)
{
    public static DocumentMetadataFilter Empty { get; } = new();

    public long? DateFromEpochMs => DateFromUtc.HasValue
        ? new DateTimeOffset(DateTime.SpecifyKind(DateFromUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
        : null;

    public long? DateToEpochMs => DateToUtc.HasValue
        ? new DateTimeOffset(DateTime.SpecifyKind(DateToUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
        : null;

    public bool IsEmpty =>
        !DateFromUtc.HasValue &&
        !DateToUtc.HasValue &&
        string.IsNullOrWhiteSpace(Category) &&
        string.IsNullOrWhiteSpace(SourceId) &&
        (Tags == null || Tags.Count == 0);
}

/// <summary>
/// 查询期日期范围与元数据入参规范化与校验器
/// </summary>
public static partial class DateRangeFilterNormalizer
{
    public const int MaxMetadataValueLength = 128;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex PureDateRegex();

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HasTimezoneSuffixRegex();

    /// <summary>
    /// 解析并校验 dateFrom / dateTo / category / sourceId，生成统一的 <see cref="DocumentMetadataFilter"/>。
    /// 非法格式或 dateFrom > dateTo 时抛出 <see cref="ArgumentException"/>。
    /// </summary>
    public static DocumentMetadataFilter Normalize(
        string? dateFrom,
        string? dateTo,
        string? category = null,
        string? sourceId = null,
        IReadOnlyList<string>? tags = null)
    {
        DateTime? fromUtc = ParseQueryBoundary(dateFrom, isEndOfDay: false, "dateFrom");
        DateTime? toUtc = ParseQueryBoundary(dateTo, isEndOfDay: true, "dateTo");

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            throw new ArgumentException(
                $"日期范围无效: dateFrom ({fromUtc.Value:O}) 不能晚于 dateTo ({toUtc.Value:O})。");
        }

        var normCategory = NormalizeMetadataValue(category, "category");
        var normSourceId = NormalizeMetadataValue(sourceId, "sourceId");

        List<string>? normTags = null;
        if (tags is { Count: > 0 })
        {
            normTags = new List<string>(Math.Min(tags.Count, 32));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in tags)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                var trimmed = t.Trim();
                if (trimmed.Length > MaxMetadataValueLength)
                    trimmed = trimmed[..MaxMetadataValueLength];
                if (seen.Add(trimmed))
                {
                    normTags.Add(trimmed);
                    if (normTags.Count >= 32) break;
                }
            }
            if (normTags.Count == 0) normTags = null;
        }

        if (!fromUtc.HasValue && !toUtc.HasValue && normCategory == null && normSourceId == null && normTags == null)
        {
            return DocumentMetadataFilter.Empty;
        }

        return new DocumentMetadataFilter(fromUtc, toUtc, normCategory, normSourceId, normTags);
    }

    /// <summary>
    /// 从已解析的 DateTime 边界构建过滤器（供 AIQueryRequest.Filters.DateRange 等场景复用）。
    /// </summary>
    public static DocumentMetadataFilter NormalizeDateTimes(
        DateTime? start,
        DateTime? end,
        string? category = null,
        string? sourceId = null,
        IReadOnlyList<string>? tags = null)
    {
        DateTime? fromUtc = start.HasValue ? ToUtc(start.Value) : null;
        DateTime? toUtc = end.HasValue ? ToUtc(end.Value) : null;

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            throw new ArgumentException(
                $"日期范围无效: start ({fromUtc.Value:O}) 不能晚于 end ({toUtc.Value:O})。");
        }

        var normCategory = NormalizeMetadataValue(category, "category");
        var normSourceId = NormalizeMetadataValue(sourceId, "sourceId");

        if (!fromUtc.HasValue && !toUtc.HasValue && normCategory == null && normSourceId == null && (tags == null || tags.Count == 0))
        {
            return DocumentMetadataFilter.Empty;
        }

        return new DocumentMetadataFilter(fromUtc, toUtc, normCategory, normSourceId, tags);
    }

    public static DateTime? ParseQueryBoundary(string? raw, bool isEndOfDay, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();

        // 纯日期 YYYY-MM-DD：闭区间展开
        if (PureDateRegex().IsMatch(text))
        {
            if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
            {
                throw new ArgumentException(
                    $"参数 {paramName} 不是有效的公历日期: '{raw}'。请使用 YYYY-MM-DD 或 ISO-8601 格式（如 2026-12-31 或 2026-12-31T23:59:59Z）。");
            }

            return isEndOfDay
                ? new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 23, 59, 59, 999, DateTimeKind.Utc)
                : new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 0, 0, 0, 0, DateTimeKind.Utc);
        }

        // 完整时间戳（含 T 或空格）
        if (HasTimezoneSuffixRegex().IsMatch(text))
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            {
                return dto.UtcDateTime;
            }
        }
        else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            // 仅接受包含数字分隔符的标准日期格式，拒绝模糊自然语言
            if (text.Length >= 8 && char.IsDigit(text[0]))
            {
                return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            }
        }

        throw new ArgumentException(
            $"参数 {paramName} 日期格式无效: '{raw}'。请使用 YYYY-MM-DD 或 ISO-8601 格式（如 2026-12-31 或 2026-12-31T08:00:00Z）。");
    }

    private static string? NormalizeMetadataValue(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > MaxMetadataValueLength)
        {
            throw new ArgumentException($"参数 {paramName} 长度超出上限（最大 {MaxMetadataValueLength} 字符）。");
        }
        return trimmed;
    }

    private static DateTime ToUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };
}
