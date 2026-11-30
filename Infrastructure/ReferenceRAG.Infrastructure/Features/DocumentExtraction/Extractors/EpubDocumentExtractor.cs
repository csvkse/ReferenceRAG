using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Extractors;

/// <summary>
/// EPUB 电子书内容抽取器（纯 BCL ZipArchive + XML 解析，零外部依赖）：
/// 解析 container.xml -> OPF spine 顺序章节 -> 清洗 XHTML 为纯文本与 Markdown 标题结构。
/// </summary>
public sealed partial class EpubDocumentExtractor : IDocumentContentExtractor
{
    [GeneratedRegex(@"<(script|style|head)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"<h([1-6])[^>]*>([\s\S]*?)</h\1>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingTagRegex();

    [GeneratedRegex(@"</?(?:p|div|br|li|tr|blockquote|section|article)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiNewlineRegex();

    public bool CanHandle(string extension, ReadOnlySpan<byte> magicHeader)
    {
        return string.Equals(extension, ".epub", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<DocumentExtractResult> ExtractAsync(
        Stream stream,
        string sourceKey,
        DocumentExtractionOptions? options = null,
        CancellationToken ct = default)
    {
        try
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            ms.Position = 0;

            using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            var opfPath = ResolveOpfPath(archive);
            if (string.IsNullOrEmpty(opfPath))
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ExtractionFailed,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: "EPUB 缺少有效的 container.xml 或 OPF 清单");
            }

            var opfEntry = FindEntry(archive, opfPath);
            if (opfEntry == null)
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ExtractionFailed,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: $"EPUB 缺少 OPF 文件: {opfPath}");
            }

            string opfDir = Path.GetDirectoryName(opfPath)?.Replace('\\', '/') ?? string.Empty;
            XDocument opfDoc;
            using (var opfStream = opfEntry.Open())
            {
                opfDoc = await XDocument.LoadAsync(opfStream, LoadOptions.None, ct);
            }

            var manifest = new Dictionary<string, (string Href, string MediaType)>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in opfDoc.Descendants().Where(e => e.Name.LocalName == "item"))
            {
                var id = item.Attribute("id")?.Value;
                var href = item.Attribute("href")?.Value;
                var mediaType = item.Attribute("media-type")?.Value ?? string.Empty;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(href))
                {
                    manifest[id] = (Uri.UnescapeDataString(href), mediaType);
                }
            }

            var spineIds = opfDoc.Descendants()
                .Where(e => e.Name.LocalName == "itemref")
                .Select(e => e.Attribute("idref")?.Value)
                .Where(id => !string.IsNullOrEmpty(id))
                .Cast<string>()
                .ToList();

            var sb = new StringBuilder();
            var title = opfDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(title))
            {
                sb.AppendLine($"# {title}");
                sb.AppendLine();
            }

            var orderedEntries = new List<ZipArchiveEntry>();
            foreach (var idref in spineIds)
            {
                if (manifest.TryGetValue(idref, out var item))
                {
                    var fullHref = string.IsNullOrEmpty(opfDir) ? item.Href : $"{opfDir}/{item.Href}";
                    var entry = FindEntry(archive, fullHref);
                    if (entry != null) orderedEntries.Add(entry);
                }
            }

            // 兜底：若 spine 为空，按条目名遍历 html/xhtml
            if (orderedEntries.Count == 0)
            {
                orderedEntries.AddRange(archive.Entries.Where(e =>
                    e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                    e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                    e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)));
            }

            foreach (var entry in orderedEntries)
            {
                ct.ThrowIfCancellationRequested();
                using var es = entry.Open();
                using var sr = new StreamReader(es, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var html = await sr.ReadToEndAsync(ct);
                var clean = HtmlToReadableText(html);
                if (!string.IsNullOrWhiteSpace(clean))
                {
                    sb.AppendLine(clean);
                    sb.AppendLine();
                }
            }

            var resultText = MultiNewlineRegex().Replace(sb.ToString(), "\n\n").Trim();
            if (string.IsNullOrWhiteSpace(resultText))
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.EmptyDocument,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: "EPUB 未包含可提取的正文文本");
            }

            return new DocumentExtractResult(
                Status: DocumentParseStatus.Success,
                ExtractedText: resultText,
                ExtractedCharCount: resultText.Length);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new DocumentExtractResult(
                Status: DocumentParseStatus.ExtractionFailed,
                ExtractedText: string.Empty,
                DiagnosticMessage: $"EPUB 解析失败: {ex.Message}");
        }
    }

    private static string? ResolveOpfPath(ZipArchive archive)
    {
        var containerEntry = FindEntry(archive, "META-INF/container.xml");
        if (containerEntry != null)
        {
            using var s = containerEntry.Open();
            var doc = XDocument.Load(s);
            var rootfile = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile");
            var fullPath = rootfile?.Attribute("full-path")?.Value;
            if (!string.IsNullOrWhiteSpace(fullPath)) return fullPath;
        }
        return archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))?.FullName;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        return archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string HtmlToReadableText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = ScriptStyleRegex().Replace(html, string.Empty);
        text = HeadingTagRegex().Replace(text, m =>
        {
            int level = int.Parse(m.Groups[1].Value);
            var inner = AnyTagRegex().Replace(m.Groups[2].Value, string.Empty).Trim();
            return string.IsNullOrEmpty(inner) ? string.Empty : $"\n{new string('#', level)} {inner}\n";
        });
        text = BlockBreakRegex().Replace(text, "\n");
        text = AnyTagRegex().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);

        var lines = text.Split('\n').Select(l => l.TrimEnd());
        return string.Join("\n", lines);
    }
}
