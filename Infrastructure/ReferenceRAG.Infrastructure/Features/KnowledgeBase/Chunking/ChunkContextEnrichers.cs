using ReferenceRAG.Core.Features.KnowledgeBase.Domain;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Infrastructure.Features.KnowledgeBase.Chunking;

public sealed record DocumentStructureInput(
    string SourceKey,
    string? Title,
    string FullText,
    string? DocumentProfile = null);

public sealed record ChunkStructureAnchor(
    string? BookTitle,
    string? Volume,
    string? Chapter,
    string? HeadingPath,
    IReadOnlyList<string> Entities);

public sealed record DocumentStructureMap(
    string DocumentType,
    string BookTitle,
    IReadOnlyList<(int StartLine, string? Volume, string? Chapter)> Headings,
    IReadOnlyList<string> TopEntities)
{
    public ChunkStructureAnchor ResolveForLine(int startLine, string? explicitHeadingPath)
    {
        string? vol = null;
        string? chap = null;
        for (int i = 0; i < Headings.Count; i++)
        {
            if (Headings[i].StartLine <= startLine)
            {
                if (!string.IsNullOrWhiteSpace(Headings[i].Volume)) vol = Headings[i].Volume;
                if (!string.IsNullOrWhiteSpace(Headings[i].Chapter)) chap = Headings[i].Chapter;
            }
            else break;
        }
        return new ChunkStructureAnchor(BookTitle, vol, chap, explicitHeadingPath, TopEntities);
    }
}

/// <summary>文档类型结构解析适配器（策略 + 适配器模式，便于按体裁扩展）。</summary>
public interface IDocumentStructureAdapter
{
    string DocumentType { get; }
    bool CanHandle(DocumentStructureInput input);
    DocumentStructureMap ExtractStructure(DocumentStructureInput input);
}

/// <summary>切片级上下文前缀生成器（支持规则级零成本增强与后续 LLM 摘要扩展）。</summary>
public interface IChunkContextEnricher
{
    string Name { get; }
    string? BuildContextPrefix(ChunkStructureAnchor anchor, string chunkText);
}

/// <summary>小说/网文结构适配器：提取书名、卷、章回名与高频人物/实体锚点。</summary>
public sealed class NovelStructureAdapter : IDocumentStructureAdapter
{
    private static readonly Regex VolumeRegex = new(@"^\s*(第[零一二三四五六七八九十百千万0-9]+[卷部篇集][^\r\n]{0,24})\s*$", RegexOptions.Compiled);
    private static readonly Regex ChapterRegex = new(@"^\s*(第[零一二三四五六七八九十百千万0-9]+[章回节][^\r\n]{0,30})\s*$", RegexOptions.Compiled);

    public string DocumentType => "novel";

    public bool CanHandle(DocumentStructureInput input)
    {
        if (string.Equals(input.DocumentProfile, "novel", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(input.FullText)) return false;
        var sample = input.FullText.Length > 4000 ? input.FullText[..4000] : input.FullText;
        return ChapterRegex.IsMatch(sample) || VolumeRegex.IsMatch(sample);
    }

    public DocumentStructureMap ExtractStructure(DocumentStructureInput input)
    {
        var bookTitle = ResolveTitle(input);
        var headings = new List<(int StartLine, string? Volume, string? Chapter)>();
        var lines = input.FullText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.Length > 45) continue;
            var vm = VolumeRegex.Match(line);
            if (vm.Success) { headings.Add((i + 1, vm.Groups[1].Value.Trim(), null)); continue; }
            var cm = ChapterRegex.Match(line);
            if (cm.Success) { headings.Add((i + 1, null, cm.Groups[1].Value.Trim())); }
        }
        return new DocumentStructureMap(DocumentType, bookTitle, headings, Array.Empty<string>());
    }

    internal static string ResolveTitle(DocumentStructureInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.Title)) return input.Title.Trim();
        var file = Path.GetFileNameWithoutExtension(input.SourceKey ?? string.Empty);
        return string.IsNullOrWhiteSpace(file) ? "未命名文档" : file.Trim();
    }
}

/// <summary>古籍/典籍结构适配器：提取典籍名、卷/篇名与条文编号。</summary>
public sealed class ClassicsStructureAdapter : IDocumentStructureAdapter
{
    private static readonly Regex ClassicsHeadingRegex = new(@"^\s*(#{1,4}\s*[^\r\n]{1,32}|卷[一二三四五六七八九十百0-9]+[^\r\n]{0,20}|[^\r\n]{1,16}第[一二三四五六七八九十百0-9]+)\s*$", RegexOptions.Compiled);

    public string DocumentType => "classics";

    public bool CanHandle(DocumentStructureInput input)
    {
        if (string.Equals(input.DocumentProfile, "classics", StringComparison.OrdinalIgnoreCase)) return true;
        var key = input.SourceKey ?? string.Empty;
        return key.Contains("古籍", StringComparison.OrdinalIgnoreCase)
            || key.Contains("经", StringComparison.OrdinalIgnoreCase)
            || key.Contains("传", StringComparison.OrdinalIgnoreCase);
    }

    public DocumentStructureMap ExtractStructure(DocumentStructureInput input)
    {
        var bookTitle = NovelStructureAdapter.ResolveTitle(input);
        var headings = new List<(int StartLine, string? Volume, string? Chapter)>();
        var lines = input.FullText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.Length > 40) continue;
            if (ClassicsHeadingRegex.IsMatch(line))
            {
                headings.Add((i + 1, null, line.TrimStart('#', ' ')));
            }
        }
        return new DocumentStructureMap(DocumentType, bookTitle, headings, Array.Empty<string>());
    }
}

/// <summary>Markdown/技术文档结构适配器：解析 H1-H6 标题栈作为层次上下文。</summary>
public sealed class MarkdownStructureAdapter : IDocumentStructureAdapter
{
    private static readonly Regex MdHeadingRegex = new(@"^(#{1,6})\s+(.+?)\s*#*$", RegexOptions.Compiled);
    public string DocumentType => "markdown";

    public bool CanHandle(DocumentStructureInput input)
        => string.Equals(input.DocumentProfile, "markdown", StringComparison.OrdinalIgnoreCase)
           || (input.SourceKey?.EndsWith(".md", StringComparison.OrdinalIgnoreCase) == true);

    public DocumentStructureMap ExtractStructure(DocumentStructureInput input)
    {
        var bookTitle = NovelStructureAdapter.ResolveTitle(input);
        var headings = new List<(int StartLine, string? Volume, string? Chapter)>();
        var stack = new string?[6];
        var lines = input.FullText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = MdHeadingRegex.Match(lines[i].TrimEnd('\r'));
            if (!m.Success) continue;
            var level = Math.Clamp(m.Groups[1].Value.Length, 1, 6) - 1;
            stack[level] = m.Groups[2].Value.Trim();
            for (int k = level + 1; k < 6; k++) stack[k] = null;
            var path = string.Join(" > ", stack.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrWhiteSpace(path))
                headings.Add((i + 1, null, path));
        }
        return new DocumentStructureMap(DocumentType, bookTitle, headings, Array.Empty<string>());
    }
}

/// <summary>代码/API 结构适配器：提取 class/interface/record/def/function 签名作为上下文。</summary>
public sealed class CodeStructureAdapter : IDocumentStructureAdapter
{
    private static readonly Regex SymbolRegex = new(@"^\s*(?:public|private|internal|protected|export|async|static|\s)*(?:class|interface|record|struct|function|def)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);
    private static readonly string[] CodeExts = { ".cs", ".ts", ".js", ".mjs", ".py", ".go", ".rs", ".java" };
    public string DocumentType => "code";

    public bool CanHandle(DocumentStructureInput input)
        => string.Equals(input.DocumentProfile, "code", StringComparison.OrdinalIgnoreCase)
           || CodeExts.Any(ext => input.SourceKey?.EndsWith(ext, StringComparison.OrdinalIgnoreCase) == true);

    public DocumentStructureMap ExtractStructure(DocumentStructureInput input)
    {
        var bookTitle = Path.GetFileName(input.SourceKey ?? string.Empty);
        if (string.IsNullOrWhiteSpace(bookTitle)) bookTitle = NovelStructureAdapter.ResolveTitle(input);
        var headings = new List<(int StartLine, string? Volume, string? Chapter)>();
        var lines = input.FullText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = SymbolRegex.Match(lines[i]);
            if (m.Success) headings.Add((i + 1, null, m.Groups[1].Value));
        }
        return new DocumentStructureMap(DocumentType, bookTitle, headings, Array.Empty<string>());
    }
}

/// <summary>可选小模型上下文摘要增强器（Phase 3）：带内容哈希缓存与超时 Fail-Open 降级回规则前缀。</summary>
public sealed class LlmContextualEnricher
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly ConcurrentDictionary<string, string> PrefixCache = new(StringComparer.Ordinal);
    private static readonly StructureRuleContextEnricher FallbackEnricher = new();

    public async Task<string?> BuildContextPrefixAsync(
        ChunkStructureAnchor anchor,
        string chunkText,
        string? baseUrl,
        string? apiKey,
        string model = "Qwen/Qwen2.5-7B-Instruct",
        CancellationToken ct = default)
    {
        var rulePrefix = FallbackEnricher.BuildContextPrefix(anchor, chunkText);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(chunkText))
            return rulePrefix;

        var cacheKey = ComputeHash($"{rulePrefix}|{chunkText[..Math.Min(200, chunkText.Length)]}");
        if (PrefixCache.TryGetValue(cacheKey, out var cached)) return cached;

        try
        {
            var url = baseUrl.TrimEnd('/') + "/chat/completions";
            var payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.1,
                max_tokens = 64,
                messages = new[]
                {
                    new { role = "system", content = "用一句不超过45字的中文概括该片段在全文中的位置、主语和核心主题，用于检索上下文前缀。只输出这一句话。" },
                    new { role = "user", content = $"{rulePrefix}\n{(chunkText.Length > 400 ? chunkText[..400] : chunkText)}" }
                }
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var resp = await SharedHttp.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var summary = (doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    var combined = string.IsNullOrWhiteSpace(rulePrefix) ? $"[{summary}]" : $"{rulePrefix} {summary}";
                    if (combined.Length > 140) combined = combined[..140];
                    if (PrefixCache.Count < 8192) PrefixCache[cacheKey] = combined;
                    return combined;
                }
            }
        }
        catch
        {
            // Fail-Open 回退到规则前缀
        }
        return rulePrefix;
    }

    private static string ComputeHash(string s)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];
}

/// <summary>通用/Markdown 文档结构适配器：直接复用 HeadingPath 与文档标题。</summary>
public sealed class GenericStructureAdapter : IDocumentStructureAdapter
{
    public string DocumentType => "generic";
    public bool CanHandle(DocumentStructureInput input) => true;

    public DocumentStructureMap ExtractStructure(DocumentStructureInput input)
        => new(DocumentType, NovelStructureAdapter.ResolveTitle(input), Array.Empty<(int, string?, string?)>(), Array.Empty<string>());
}

/// <summary>规则级零成本上下文前缀生成器（硬上限 120 字防刷屏）。</summary>
public sealed class StructureRuleContextEnricher : IChunkContextEnricher
{
    public string Name => "structure_rule";
    private const int MaxPrefixLength = 120;

    public string? BuildContextPrefix(ChunkStructureAnchor anchor, string chunkText)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(anchor.BookTitle))
            parts.Add($"出处:{anchor.BookTitle}");
        if (!string.IsNullOrWhiteSpace(anchor.Volume))
            parts.Add(anchor.Volume);
        if (!string.IsNullOrWhiteSpace(anchor.Chapter))
            parts.Add(anchor.Chapter);
        else if (!string.IsNullOrWhiteSpace(anchor.HeadingPath)
                 && !string.Equals(anchor.HeadingPath, anchor.BookTitle, StringComparison.OrdinalIgnoreCase))
            parts.Add(anchor.HeadingPath);

        if (anchor.Entities.Count > 0)
            parts.Add("关联:" + string.Join(",", anchor.Entities.Take(3)));

        if (parts.Count == 0) return null;
        var prefix = "[" + string.Join(" | ", parts.Distinct(StringComparer.OrdinalIgnoreCase)) + "]";
        if (prefix.Length > MaxPrefixLength)
            prefix = prefix[..(MaxPrefixLength - 1)] + "]";
        return prefix;
    }
}

/// <summary>统一入库期上下文增强管线入口（O(N) 扫描，零外部费用）。</summary>
public static class DocumentContextEnrichmentPipeline
{
    private static readonly IDocumentStructureAdapter[] DefaultAdapters =
    {
        new NovelStructureAdapter(),
        new ClassicsStructureAdapter(),
        new MarkdownStructureAdapter(),
        new CodeStructureAdapter(),
        new GenericStructureAdapter()
    };

    private static readonly IChunkContextEnricher DefaultRuleEnricher = new StructureRuleContextEnricher();

    public static DocumentStructureMap Analyze(DocumentStructureInput input)
    {
        foreach (var adapter in DefaultAdapters)
        {
            if (adapter.CanHandle(input))
                return adapter.ExtractStructure(input);
        }
        return DefaultAdapters[^1].ExtractStructure(input);
    }

    public static string? BuildPrefix(DocumentStructureMap map, int startLine, string? explicitHeadingPath, string chunkText)
    {
        var anchor = map.ResolveForLine(startLine, explicitHeadingPath);
        return DefaultRuleEnricher.BuildContextPrefix(anchor, chunkText);
    }

    public static string ComposeIndexText(string? contextPrefix, string rawText)
        => string.IsNullOrWhiteSpace(contextPrefix) ? rawText : $"{contextPrefix}\n{rawText}";

    /// <summary>
    /// 零成本结构化上下文增强：为切片的 EmbeddingText 注入书名/卷/章/标题路径前缀，
    /// 保持原始 Text 不变，避免破坏原文展示与精确原文匹配。
    /// </summary>
    public static List<ChunkData> EnrichChunks(IReadOnlyList<ChunkData> chunks, DocumentStructureInput input)
    {
        if (chunks == null || chunks.Count == 0) return new List<ChunkData>();
        var map = Analyze(input);
        var result = new List<ChunkData>(chunks.Count);
        for (int i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            var prefix = BuildPrefix(map, c.StartLine, c.HeadingPath, c.Text);
            var baseEmbed = c.EmbeddingText ?? c.Text;
            if (!string.IsNullOrWhiteSpace(prefix) && !baseEmbed.StartsWith(prefix, StringComparison.Ordinal))
            {
                result.Add(c with { EmbeddingText = ComposeIndexText(prefix, baseEmbed) });
            }
            else
            {
                result.Add(c);
            }
        }
        return result;
    }
}
