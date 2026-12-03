using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Models;
using ReferenceRAG.Infrastructure.Features.Storage.Services;

namespace ReferenceRAG.Infrastructure.Features.FileSystem;

public sealed partial class FileReaderService : IFileReaderService
{
    private const int MaxLineChars = 65536; // 单行字符上限 64KB，防止极端压缩文件引发内存风暴
    private const int MaxAllowedReadLines = 2000; // 单次读取最大安全行数
    private readonly IVectorStore? _vectorStore;
    private readonly ILogger<FileReaderService>? _logger;
    private static readonly ConcurrentDictionary<string, (DateTime ModifiedUtc, string[] Lines)> _structuredDocCache = new(StringComparer.OrdinalIgnoreCase);

    public FileReaderService(IVectorStore? vectorStore = null, ILogger<FileReaderService>? logger = null)
    {
        _vectorStore = vectorStore;
        _logger = logger;
    }

    private static bool IsStructuredRichDocument(string ext)
        => ext is ".epub" or ".docx" or ".pdf";

    private static async Task<string[]?> TryExtractStructuredLinesAsync(string normalizedPath, FileInfo fileInfo, CancellationToken ct)
    {
        var ext = fileInfo.Extension.ToLowerInvariant();
        if (!IsStructuredRichDocument(ext)) return null;

        if (_structuredDocCache.TryGetValue(normalizedPath, out var cached) && cached.ModifiedUtc == fileInfo.LastWriteTimeUtc)
        {
            return cached.Lines;
        }

        IDocumentContentExtractor extractor = ext switch
        {
            ".epub" => new EpubDocumentExtractor(),
            ".docx" => new DocxDocumentExtractor(),
            ".pdf" => new PdfPigDocumentExtractor(new GracefulDegradeScannedStrategy()),
            _ => throw new NotSupportedException()
        };

        await using var fs = new FileStream(normalizedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var result = await extractor.ExtractAsync(fs, normalizedPath, null, ct);
        if (result.Status != DocumentParseStatus.Success)
        {
            return Array.Empty<string>();
        }

        var lines = (result.ExtractedText ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        if (_structuredDocCache.Count >= 8) _structuredDocCache.Clear();
        _structuredDocCache[normalizedPath] = (fileInfo.LastWriteTimeUtc, lines);
        return lines;
    }

    public async Task<FileLineRangeResult> ReadLineRangeAsync(
        string normalizedPath,
        int startLine = 1,
        int? endLine = null,
        long byteOffset = 0,
        string? encoding = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(normalizedPath))
        {
            throw new FileNotFoundException($"文件不存在: {normalizedPath}", normalizedPath);
        }

        var fileInfo = new FileInfo(normalizedPath);
        var ext = fileInfo.Extension.ToLowerInvariant();
        if (IsStructuredRichDocument(ext))
        {
            var structuredLines = await TryExtractStructuredLinesAsync(normalizedPath, fileInfo, ct) ?? Array.Empty<string>();
            var sStart = Math.Max(1, startLine);
            var sCount = endLine.HasValue && endLine.Value >= sStart
                ? Math.Min(endLine.Value - sStart + 1, MaxAllowedReadLines)
                : 200;
            var slice = structuredLines.Skip(sStart - 1).Take(sCount).ToList();
            var sHasMore = (sStart - 1 + slice.Count) < structuredLines.Length;
            return new FileLineRangeResult(
                Path: normalizedPath,
                Name: fileInfo.Name,
                StartLine: sStart,
                EndLine: sStart + slice.Count - 1,
                TotalLines: structuredLines.Length,
                ReturnedLines: slice.Count,
                HasMore: sHasMore,
                NextStartLine: sHasMore ? (sStart + slice.Count) : 0,
                NextByteOffset: 0,
                Lines: slice,
                Content: string.Join("\n", slice)
            );
        }

        if (await IsBinaryFileAsync(normalizedPath, ct))
        {
            throw new InvalidOperationException("检测到二进制文件，无法执行按行流式读取");
        }

        var start = Math.Max(1, startLine);
        var targetLineCount = endLine.HasValue && endLine.Value >= start
            ? Math.Min(endLine.Value - start + 1, MaxAllowedReadLines)
            : 200;
        var targetEnd = start + targetLineCount - 1;

        var lines = new List<string>(Math.Min(targetLineCount, 500));
        var currentLine = 1;
        var hasMore = false;
        long nextByteOffset = 0;
        var reachedEof = false;

        var detection = await TextEncodingAdapter.DetectFileEncodingDetailedAsync(normalizedPath, encoding, ct);
        var detectedEncoding = detection.Encoding;
        var forceRepair = string.Equals(encoding, "repair-mojibake", StringComparison.OrdinalIgnoreCase);

        await using var fs = new FileStream(normalizedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (byteOffset > 0 && byteOffset < fs.Length)
        {
            fs.Seek(byteOffset, SeekOrigin.Begin);
            currentLine = start; // 信任调用方传入的精确 byteOffset 对应的行号
        }
        else if (start > 1)
        {
            // 极速字节扫描快进：利用 64KB 原生字节缓冲快速定位 '\n'，避开数万次 string 堆分配与 async 状态机开销
            var skipBuffer = new byte[65536];
            long currentOffset = 0;
            while (currentLine < start && !ct.IsCancellationRequested)
            {
                var bytesRead = await fs.ReadAsync(skipBuffer.AsMemory(0, skipBuffer.Length), ct);
                if (bytesRead == 0) break;

                var idx = 0;
                while (idx < bytesRead && currentLine < start)
                {
                    if (skipBuffer[idx] == (byte)'\n')
                    {
                        currentLine++;
                        if (currentLine == start)
                        {
                            fs.Seek(currentOffset + idx + 1, SeekOrigin.Begin);
                            break;
                        }
                    }
                    idx++;
                }
                currentOffset += bytesRead;
            }
        }

        using var reader = new StreamReader(fs, detectedEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: 8192);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null)
            {
                reachedEof = true;
                break;
            }

            if (line.Length > MaxLineChars)
            {
                line = line[..MaxLineChars] + " ... [截断]";
            }

            if (currentLine >= start && currentLine <= targetEnd)
            {
                lines.Add(line);
            }
            else if (currentLine > targetEnd)
            {
                hasMore = true;
                nextByteOffset = fs.Position;
                break;
            }

            currentLine++;
        }

        var totalLines = reachedEof ? (currentLine - 1) : -1;
        var content = string.Join("\n", lines);
        var finalHealth = detection.HealthStatus;
        var finalReason = detection.DiagnosticReason;
        var finalEncodingName = detection.EncodingName;

        if ((forceRepair || finalHealth == TextHealthStatus.Suspect || finalHealth == TextHealthStatus.Garbled)
            && TextEncodingAdapter.TryRepairMojibake(content, forceRepair, out var repairedContent, out var repairReason))
        {
            content = repairedContent;
            lines = repairedContent.Split('\n').ToList();
            finalHealth = TextHealthStatus.Repaired;
            finalReason = repairReason;
            finalEncodingName = $"{finalEncodingName} (已修复双重乱码)";
        }

        return new FileLineRangeResult(
            Path: normalizedPath,
            Name: fileInfo.Name,
            StartLine: start,
            EndLine: start + lines.Count - 1,
            TotalLines: totalLines,
            ReturnedLines: lines.Count,
            HasMore: hasMore,
            NextStartLine: hasMore ? (targetEnd + 1) : 0,
            NextByteOffset: nextByteOffset,
            Lines: lines,
            Content: content,
            DetectedEncoding: finalEncodingName,
            TextHealthStatus: finalHealth.ToString(),
            DiagnosticReason: finalReason
        );
    }

    public async Task<FileMetadataResult> GetMetadataAsync(string normalizedPath, string? encoding = null, CancellationToken ct = default)
    {
        if (!File.Exists(normalizedPath))
        {
            throw new FileNotFoundException($"文件不存在: {normalizedPath}", normalizedPath);
        }

        var fileInfo = new FileInfo(normalizedPath);
        var ext = fileInfo.Extension.ToLowerInvariant();
        var isMarkdown = ext is ".md" or ".markdown" or ".mdown" or ".mkd";

        if (IsStructuredRichDocument(ext))
        {
            var structuredLines = await TryExtractStructuredLinesAsync(normalizedPath, fileInfo, ct) ?? Array.Empty<string>();
            var structuredHeadings = new List<HeadingOutlineItem>();
            var mdToc = new MarkdownTocStrategy();
            var novelToc = new NovelChapterTocStrategy();
            for (int i = 0; i < structuredLines.Length && structuredHeadings.Count < 5000; i++)
            {
                var trimmed = structuredLines[i].Trim();
                var h = mdToc.TryExtractHeading(trimmed, i + 1) ?? novelToc.TryExtractHeading(trimmed, i + 1);
                if (h != null) structuredHeadings.Add(h);
            }

            return new FileMetadataResult(
                Path: normalizedPath,
                Name: fileInfo.Name,
                Extension: ext,
                SizeBytes: fileInfo.Length,
                TotalLines: structuredLines.Length,
                LineEnding: "LF",
                ModifiedUtc: fileInfo.LastWriteTimeUtc,
                IsBinary: false,
                IsMarkdown: ext is ".epub" or ".docx",
                Frontmatter: new Dictionary<string, string>(),
                Headings: structuredHeadings,
                RequiresRange: true
            );
        }

        var isBinary = await IsBinaryFileAsync(normalizedPath, ct);

        if (isBinary)
        {
            return new FileMetadataResult(
                Path: normalizedPath,
                Name: fileInfo.Name,
                Extension: ext,
                SizeBytes: fileInfo.Length,
                TotalLines: 0,
                LineEnding: "None",
                ModifiedUtc: fileInfo.LastWriteTimeUtc,
                IsBinary: true,
                IsMarkdown: false,
                Frontmatter: new Dictionary<string, string>(),
                Headings: new List<HeadingOutlineItem>()
            );
        }

        var headings = new List<HeadingOutlineItem>();
        var frontmatter = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var totalLines = 0;
        var crlfCount = 0;
        var lfOnlyCount = 0;

        // 状态机流转变量
        var inStart = true;
        var inFrontmatter = false;
        var inCodeBlock = false;

        var detection = await TextEncodingAdapter.DetectFileEncodingDetailedAsync(normalizedPath, encoding, ct);
        var detectedEncoding = detection.Encoding;
        var forceRepair = string.Equals(encoding, "repair-mojibake", StringComparison.OrdinalIgnoreCase);
        var markdownTocStrategy = new MarkdownTocStrategy();
        var novelTocStrategy = new NovelChapterTocStrategy();
        const int maxHeadings = 5000;

        await using var fs = new FileStream(normalizedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, detectedEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: 8192);

        while (!ct.IsCancellationRequested)
        {
            var rawLine = await reader.ReadLineAsync(ct);
            if (rawLine == null) break;
            totalLines++;

            var line = rawLine.TrimEnd();

            // 1. 首行探测 Frontmatter 开始
            if (inStart)
            {
                inStart = false;
                if (isMarkdown && line.Trim() == "---")
                {
                    inFrontmatter = true;
                    continue;
                }
            }

            // 2. Frontmatter 解析状态
            if (inFrontmatter)
            {
                if (line.Trim() == "---")
                {
                    inFrontmatter = false; // Frontmatter 结束
                    continue;
                }

                var colonIdx = line.IndexOf(':');
                if (colonIdx > 0)
                {
                    var k = line[..colonIdx].Trim();
                    var v = line[(colonIdx + 1)..].Trim().Trim('"', '\'');
                    if (!string.IsNullOrEmpty(k) && !frontmatter.ContainsKey(k))
                    {
                        frontmatter[k] = v;
                    }
                }
                continue;
            }

            // 3. 代码块状态机切换 (遇到 ``` 或 ~~~ 开启/关闭)
            if (isMarkdown && (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal)))
            {
                inCodeBlock = !inCodeBlock;
                continue;
            }

            // 4. 策略模式提取大纲标题 (Markdown # 标题优先，并兼容小说/书籍章节标题)
            if (!inCodeBlock && headings.Count < maxHeadings)
            {
                var trimmedLine = line.Trim();
                var heading = isMarkdown
                    ? (markdownTocStrategy.TryExtractHeading(trimmedLine, totalLines) ?? novelTocStrategy.TryExtractHeading(trimmedLine, totalLines))
                    : (novelTocStrategy.TryExtractHeading(trimmedLine, totalLines) ?? markdownTocStrategy.TryExtractHeading(trimmedLine, totalLines));
                if (heading != null)
                {
                    headings.Add(heading);
                }
            }
        }

        // 换行符类型研判
        var lineEnding = (crlfCount > 0 && lfOnlyCount > 0) ? "Mixed" : (crlfCount > 0 ? "CRLF" : "LF");

        // 联动 RAG 向量知识库分块统计
        int? ragChunkCount = null;
        DateTime? ragLastIndexed = null;
        if (_vectorStore != null)
        {
            try
            {
                var fileRecord = await _vectorStore.GetFileByPathAsync(normalizedPath, ct);
                if (fileRecord != null)
                {
                    ragChunkCount = fileRecord.ChunkCount;
                    ragLastIndexed = fileRecord.IndexedAt;
                }
            }
            catch { /* 忽略向量库查询瞬态异常 */ }
        }

        return new FileMetadataResult(
            Path: normalizedPath,
            Name: fileInfo.Name,
            Extension: ext,
            SizeBytes: fileInfo.Length,
            TotalLines: totalLines,
            LineEnding: lineEnding,
            ModifiedUtc: fileInfo.LastWriteTimeUtc,
            IsBinary: false,
            IsMarkdown: isMarkdown,
            Frontmatter: frontmatter,
            Headings: headings,
            RagChunkCount: ragChunkCount,
            RagLastIndexed: ragLastIndexed,
            DetectedEncoding: detection.EncodingName,
            TextHealthStatus: detection.HealthStatus.ToString(),
            DiagnosticReason: detection.DiagnosticReason
        );
    }

    private static async Task<bool> IsBinaryFileAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[Math.Min((int)fs.Length, 8192)];
            var read = await fs.ReadAsync(buffer.AsMemory(), ct);
            return buffer.Take(read).Contains((byte)0);
        }
        catch
        {
            return false;
        }
    }
}
