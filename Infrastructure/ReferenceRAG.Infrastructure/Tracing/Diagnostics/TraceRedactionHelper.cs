using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ReferenceRAG.Core.Tracing.Persistence;

namespace ReferenceRAG.Core.Tracing.Diagnostics;

/// <summary>
/// 检索追踪脱敏与硬上限裁剪工具（保护查询中的潜在凭据与环形缓冲内存硬顶）。
/// </summary>
public static partial class TraceRedactionHelper
{
    [GeneratedRegex(@"(?:sk-[A-Za-z0-9_-]{8,}|Bearer\s+\S+|lwt_live_\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"(?<=\b(?:password|passwd|token|secret|api[_-]?key)\s*[:=]\s*)\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretPattern();

    public static (string? Preview, string? Hash, int Length) RedactQuery(string? query, SearchTraceRingBufferOptions options)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (null, null, 0);

        var trimmed = query.Trim();
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        var hash = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
        var maxLen = Math.Clamp(options.MaxQueryPreviewLength, 16, 256);

        var scrubbed = ScrubSecrets(trimmed);

        string preview = options.QueryStorageMode switch
        {
            QueryStorageMode.Sha256Only => $"sha256:{hash} (len={trimmed.Length})",
            QueryStorageMode.Plain => Truncate(scrubbed, maxLen) ?? string.Empty,
            _ => BuildMaskedPreview(scrubbed, trimmed.Length, maxLen)
        };

        return (preview, hash, trimmed.Length);
    }

    public static string ScrubSecrets(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var s = TokenPattern().Replace(input, "[REDACTED]");
        s = KeyValueSecretPattern().Replace(s, "[REDACTED]");
        return s;
    }

    public static TimingChain SanitizeTimingChain(TimingChain chain, SearchTraceRingBufferOptions options)
    {
        var maxSpans = Math.Clamp(options.MaxSpansPerRecord, 8, 256);
        var maxDetail = Math.Clamp(options.MaxDetailLength, 32, 1024);
        var maxAttrs = Math.Clamp(options.MaxAttributesPerSpan, 4, 32);

        var sourceSpans = chain.Spans;
        var take = sourceSpans == null ? 0 : Math.Min(sourceSpans.Count, maxSpans);
        var sanitizedSpans = new List<TimingSpan>(take);

        for (int i = 0; i < take; i++)
        {
            var s = sourceSpans![i];
            sanitizedSpans.Add(new TimingSpan
            {
                Id = s.Id,
                ParentId = s.ParentId,
                Name = s.Name,
                DisplayName = s.DisplayName,
                Category = s.Category,
                StartMs = s.StartMs,
                DurationMs = s.DurationMs,
                SelfMs = s.SelfMs,
                WaitMs = s.WaitMs,
                ColdStart = s.ColdStart,
                InputCount = s.InputCount,
                OutputCount = s.OutputCount,
                Detail = Truncate(s.Detail == null ? null : ScrubSecrets(s.Detail), maxDetail),
                Attributes = SanitizeAttributes(s.Attributes, maxAttrs, maxDetail)
            });
        }

        return new TimingChain
        {
            TraceId = chain.TraceId,
            TotalMs = chain.TotalMs,
            UnattributedMs = chain.UnattributedMs,
            Spans = sanitizedSpans,
            Summary = chain.Summary
        };
    }

    private static Dictionary<string, string>? SanitizeAttributes(
        Dictionary<string, string>? attrs,
        int maxCount,
        int maxValLen)
    {
        if (attrs == null || attrs.Count == 0) return null;

        var result = new Dictionary<string, string>(Math.Min(attrs.Count, maxCount), StringComparer.Ordinal);
        foreach (var kv in attrs)
        {
            if (result.Count >= maxCount) break;

            if (IsSensitiveKey(kv.Key))
            {
                result[kv.Key] = "***";
                continue;
            }

            result[kv.Key] = Truncate(ScrubSecrets(kv.Value), maxValLen) ?? string.Empty;
        }
        return result;
    }

    private static bool IsSensitiveKey(string key) =>
        key.Contains("token", StringComparison.OrdinalIgnoreCase)
        || key.Contains("key", StringComparison.OrdinalIgnoreCase)
        || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("password", StringComparison.OrdinalIgnoreCase)
        || key.Contains("authorization", StringComparison.OrdinalIgnoreCase);

    private static string BuildMaskedPreview(string scrubbed, int originalLength, int maxLen)
    {
        if (scrubbed.StartsWith("[REDACTED]", StringComparison.Ordinal))
        {
            return $"[REDACTED] (len={originalLength})";
        }
        var prefixLen = Math.Min(4, scrubbed.Length);
        var masked = $"{scrubbed[..prefixLen]}*** (len={originalLength})";
        return Truncate(masked, maxLen) ?? masked;
    }

    private static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLen) return value;
        return value[..maxLen] + "...";
    }
}
