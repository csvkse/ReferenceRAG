using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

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
}
