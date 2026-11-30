using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ReferenceRAG.Core.Models;

namespace ReferenceRAG.Infrastructure.Features.FileSystem;

/// <summary>
/// 文档大纲 (TOC) 提取策略接口 (Strategy Pattern)
/// </summary>
public interface ITocExtractionStrategy
{
    bool CanHandle(string extension, bool isMarkdown);
    HeadingOutlineItem? TryExtractHeading(string trimmedLine, int lineNumber);
}

/// <summary>
/// Markdown 标题提取策略 (# ~ ######)
/// </summary>
public sealed class MarkdownTocStrategy : ITocExtractionStrategy
{
    public bool CanHandle(string extension, bool isMarkdown) => isMarkdown;

    public HeadingOutlineItem? TryExtractHeading(string trimmedLine, int lineNumber)
    {
        if (string.IsNullOrEmpty(trimmedLine) || !trimmedLine.StartsWith('#'))
            return null;

        var level = 0;
        while (level < trimmedLine.Length && trimmedLine[level] == '#')
        {
            level++;
        }

        if (level >= 1 && level <= 6 && level < trimmedLine.Length && char.IsWhiteSpace(trimmedLine[level]))
        {
            var title = trimmedLine[level..].Trim();
            if (!string.IsNullOrWhiteSpace(title))
            {
                return new HeadingOutlineItem(level, title, lineNumber);
            }
        }
        return null;
    }
}

/// <summary>
/// 普通书籍/小说章节大纲提取策略：
/// 识别中文章回（第X章/回/卷/节/部/篇）、英文（Chapter/Part/Prologue/Epilogue）及常见序跋标题。
/// </summary>
public sealed partial class NovelChapterTocStrategy : ITocExtractionStrategy
{
    // 卷/部级标题（Level 1）：第一卷、卷一、Part 1
    [GeneratedRegex(@"^(?:第[零一二三四五六七八九十百千万0-9]+[卷部篇]|卷[零一二三四五六七八九十百千万0-9]+|Part\s+[0-9IVX]+)(?:[\s:：\-\.]+.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeRegex();

    // 章/回/节级标题（Level 2）：第一章 剑气、第12回、Chapter 1: ...
    [GeneratedRegex(@"^(?:第[零一二三四五六七八九十百千万0-9]+[章节回]|Chapter\s+[0-9IVX]+)(?:[\s:：\-\.]+.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRegex();

    // 序言/楔子/尾声/番外（Level 2）
    [GeneratedRegex(@"^(?:序|序言|序章|楔子|引子|前言|后记|尾声|番外(?:篇)?|Prologue|Epilogue|Preface)(?:[\s:：\-]+.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialSectionRegex();

    // 中文数字序号章回（如：一　青衫磊落险峰行、三 十　挥洒缚豪英）
    [GeneratedRegex(@"^[一二三四五六七八九十百千万零〇]{1,6}(?:\s[一二三四五六七八九十百千万零〇]{1,4})?[\s\u3000]+\S.{0,45}$")]
    private static partial Regex ChineseNumeralChapterRegex();

    // 独占一行的纯中文数字序号章节（如：一、二、十一，常见于无副标题的中短篇小说）
    [GeneratedRegex(@"^[一二三四五六七八九十百]{1,4}$")]
    private static partial Regex StandaloneChineseNumeralRegex();

    public bool CanHandle(string extension, bool isMarkdown) => !isMarkdown;

    public HeadingOutlineItem? TryExtractHeading(string trimmedLine, int lineNumber)
    {
        if (string.IsNullOrWhiteSpace(trimmedLine) || trimmedLine.Length > 80)
            return null;

        var clean = trimmedLine.Trim();
        if (VolumeRegex().IsMatch(clean))
        {
            return new HeadingOutlineItem(1, clean, lineNumber);
        }
        if (ChapterRegex().IsMatch(clean) || SpecialSectionRegex().IsMatch(clean))
        {
            return new HeadingOutlineItem(2, clean, lineNumber);
        }
        if ((ChineseNumeralChapterRegex().IsMatch(clean) || StandaloneChineseNumeralRegex().IsMatch(clean))
            && !clean.EndsWith('。')
            && !clean.EndsWith('”')
            && !clean.EndsWith('」'))
        {
            return new HeadingOutlineItem(2, clean, lineNumber);
        }
        return null;
    }
}
