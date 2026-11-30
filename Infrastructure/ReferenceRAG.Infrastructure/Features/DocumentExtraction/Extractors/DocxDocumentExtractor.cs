using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;

namespace ReferenceRAG.Core.Features.DocumentExtraction.Extractors;

/// <summary>
/// Microsoft Word (.docx) 文档内容抽取器（纯 BCL ZipArchive + OpenXML 解析，零外部依赖）：
/// 保留 Heading 1~6 标题层级为 Markdown 标题语法，并提取所有段落文本。
/// </summary>
public sealed class DocxDocumentExtractor : IDocumentContentExtractor
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public bool CanHandle(string extension, ReadOnlySpan<byte> magicHeader)
    {
        return string.Equals(extension, ".docx", StringComparison.OrdinalIgnoreCase);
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
            var docEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/'), "word/document.xml", StringComparison.OrdinalIgnoreCase));

            if (docEntry == null)
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.ExtractionFailed,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: "DOCX 缺少 word/document.xml");
            }

            XDocument doc;
            using (var docStream = docEntry.Open())
            {
                doc = await XDocument.LoadAsync(docStream, LoadOptions.None, ct);
            }

            var body = doc.Root?.Element(W + "body");
            if (body == null)
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.EmptyDocument,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: "DOCX 正文为空");
            }

            var sb = new StringBuilder();
            foreach (var p in body.Descendants(W + "p"))
            {
                ct.ThrowIfCancellationRequested();
                var text = string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Trim();
                if (string.IsNullOrEmpty(text)) continue;

                var styleVal = p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;
                int headingLevel = ParseHeadingLevel(styleVal);
                if (headingLevel > 0)
                {
                    sb.AppendLine($"{new string('#', headingLevel)} {text}");
                }
                else
                {
                    sb.AppendLine(text);
                }
                sb.AppendLine();
            }

            var extracted = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(extracted))
            {
                return new DocumentExtractResult(
                    Status: DocumentParseStatus.EmptyDocument,
                    ExtractedText: string.Empty,
                    DiagnosticMessage: "DOCX 未包含可提取文本");
            }

            return new DocumentExtractResult(
                Status: DocumentParseStatus.Success,
                ExtractedText: extracted,
                ExtractedCharCount: extracted.Length);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new DocumentExtractResult(
                Status: DocumentParseStatus.ExtractionFailed,
                ExtractedText: string.Empty,
                DiagnosticMessage: $"DOCX 解析失败: {ex.Message}");
        }
    }

    private static int ParseHeadingLevel(string? styleVal)
    {
        if (string.IsNullOrEmpty(styleVal)) return 0;
        if (styleVal.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(styleVal.AsSpan(7), out int lvl) && lvl >= 1 && lvl <= 6)
        {
            return lvl;
        }
        return 0;
    }
}
