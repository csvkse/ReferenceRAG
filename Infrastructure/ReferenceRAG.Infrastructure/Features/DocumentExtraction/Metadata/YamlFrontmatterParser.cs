using System;
using System.Collections.Generic;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Metadata;

/// <summary>
/// 轻量零依赖 YAML Frontmatter 解析器。
/// 仅扫描文首前 8KB / 128 行内的 '---' ... '---'（或 '...'）块，
/// 支持标量 key: value、行内数组 [a, b] 及多行 '- item' 列表；
/// 遇未闭合或非法结构时安全回退为空，绝不抛出未捕获异常。
/// </summary>
public static class YamlFrontmatterParser
{
    public const int MaxScanChars = 8192;
    public const int MaxScanLines = 128;
    public const int MaxScalarValueLength = 128;
    public const int MaxTitleLength = 512;
    public const int MaxTagsCount = 32;

    public sealed record FrontmatterParseResult(
        bool HasFrontmatter,
        IReadOnlyDictionary<string, string> Scalars,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Lists,
        int BodyStartOffset)
    {
        public static FrontmatterParseResult Empty { get; } = new(
            false,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
            0);
    }

    public static FrontmatterParseResult Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return FrontmatterParseResult.Empty;

        int pos = 0;
        if (text[0] == '\uFEFF') pos = 1;

        int limit = Math.Min(text.Length, pos + MaxScanChars);
        if (!TryReadLine(text, limit, ref pos, out var firstLine))
            return FrontmatterParseResult.Empty;

        if (!firstLine.TrimEnd().Equals("---", StringComparison.Ordinal))
            return FrontmatterParseResult.Empty;

        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        bool closed = false;
        string? activeListKey = null;
        int lineCount = 1;

        while (pos < limit && lineCount < MaxScanLines)
        {
            if (!TryReadLine(text, limit, ref pos, out var line))
                break;

            lineCount++;
            var trimmed = line.Trim();

            if (trimmed.Equals("---", StringComparison.Ordinal) || trimmed.Equals("...", StringComparison.Ordinal))
            {
                closed = true;
                break;
            }

            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            // 多行列表项: "  - value"
            if (activeListKey != null && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                var item = StripQuotes(trimmed[2..].Trim());
                if (item.Length > 0)
                {
                    if (!lists.TryGetValue(activeListKey, out var bucket))
                    {
                        bucket = new List<string>();
                        lists[activeListKey] = bucket;
                    }
                    if (bucket.Count < MaxTagsCount)
                    {
                        bucket.Add(Truncate(item, MaxScalarValueLength));
                    }
                }
                continue;
            }

            // 顶层键值对（忽略嵌套缩进键）
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
                continue;

            activeListKey = null;
            int colonIdx = line.IndexOf(':');
            if (colonIdx <= 0)
                continue;

            var key = line[..colonIdx].Trim();
            if (key.Length == 0 || key.Length > 64)
                continue;

            var rawVal = line[(colonIdx + 1)..].Trim();
            rawVal = StripInlineComment(rawVal);

            if (rawVal.Length == 0)
            {
                // 可能是多行列表的起始键
                activeListKey = key;
                continue;
            }

            if (rawVal.StartsWith('[') && rawVal.EndsWith(']'))
            {
                var inner = rawVal[1..^1];
                var items = ParseInlineList(inner);
                if (items.Count > 0)
                {
                    lists[key] = items;
                }
                continue;
            }

            var unquoted = StripQuotes(rawVal);
            if (unquoted.Length > 0)
            {
                var maxLen = string.Equals(key, "title", StringComparison.OrdinalIgnoreCase)
                    ? MaxTitleLength
                    : MaxScalarValueLength;
                scalars[key] = Truncate(unquoted, maxLen);
            }
        }

        if (!closed)
            return FrontmatterParseResult.Empty;

        var roLists = new Dictionary<string, IReadOnlyList<string>>(lists.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in lists)
            roLists[kv.Key] = kv.Value;

        return new FrontmatterParseResult(true, scalars, roLists, pos);
    }

    private static bool TryReadLine(string text, int limit, ref int pos, out string line)
    {
        if (pos >= limit)
        {
            line = string.Empty;
            return false;
        }

        int start = pos;
        while (pos < limit && text[pos] != '\n' && text[pos] != '\r')
            pos++;

        line = text.Substring(start, pos - start);

        if (pos < limit && text[pos] == '\r') pos++;
        if (pos < limit && text[pos] == '\n') pos++;
        return true;
    }

    private static List<string> ParseInlineList(string inner)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(inner)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < inner.Length && result.Count < MaxTagsCount)
        {
            while (i < inner.Length && (inner[i] == ' ' || inner[i] == '\t' || inner[i] == ',')) i++;
            if (i >= inner.Length) break;

            string token;
            if (inner[i] == '"' || inner[i] == '\'')
            {
                char quote = inner[i++];
                int start = i;
                while (i < inner.Length && inner[i] != quote) i++;
                token = inner[start..i].Trim();
                if (i < inner.Length && inner[i] == quote) i++;
            }
            else
            {
                int start = i;
                while (i < inner.Length && inner[i] != ',') i++;
                token = inner[start..i].Trim();
            }

            if (token.Length > 0)
            {
                var truncated = Truncate(token, MaxScalarValueLength);
                if (seen.Add(truncated))
                    result.Add(truncated);
            }
        }
        return result;
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2)
        {
            if ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
            {
                return value[1..^1].Trim();
            }
        }
        return value;
    }

    private static string StripInlineComment(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (value[0] == '"' || value[0] == '\'') return value;
        int hashIdx = value.IndexOf(" #", StringComparison.Ordinal);
        return hashIdx >= 0 ? value[..hashIdx].TrimEnd() : value;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];
}
