using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Infrastructure.Features.FileSystem;

public sealed record SingleFileLineSearchOptions(
    string FilePath,
    string Pattern,
    bool IsRegex = false,
    bool CaseSensitive = false,
    int MaxMatchedLines = 20_000,
    long MaxFileSizeBytes = 100L * 1024 * 1024);

public sealed record SingleFileLineSearchResult(
    bool Success,
    string? ErrorMessage,
    int TotalOccurrences,
    int TotalMatchedLines,
    int TotalLinesScanned,
    bool Truncated,
    long ElapsedMs,
    string StrategyUsed,
    string EncodingName,
    List<int> LineNumbers,
    List<int> LineHitCounts);

public interface IFileLineSearchStrategy
{
    string StrategyName { get; }
    Task<SingleFileLineSearchResult> SearchAsync(
        FileStream fs,
        Encoding encoding,
        int bomOffset,
        SingleFileLineSearchOptions options,
        CancellationToken ct);
}

/// <summary>
/// 编码流适配器（Adapter）：探测 UTF-8 / UTF-8-BOM / UTF-16 / 无 BOM GB18030(GBK) 与二进制门禁
/// </summary>
public static class FileEncodingStreamAdapter
{
    static FileEncodingStreamAdapter()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
            // ignore if already registered
        }
    }

    public static async Task<(bool IsBinary, Encoding Encoding, int BomOffset)> DetectAsync(
        FileStream fs,
        CancellationToken ct)
    {
        var sampleBuf = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            fs.Position = 0;
            int read = await fs.ReadAsync(sampleBuf.AsMemory(0, 8192), ct);
            var span = sampleBuf.AsSpan(0, read);

            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                return (false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false), 3);

            if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xFE)
                return (false, Encoding.Unicode, 2);

            if (span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF)
                return (false, Encoding.BigEndianUnicode, 2);

            // 非 UTF-16 BOM 场景：检测前 4KB 是否包含 0x00 二进制特征字节
            int probeLen = Math.Min(span.Length, 4096);
            if (span[..probeLen].IndexOf((byte)0) >= 0)
                return (true, Encoding.UTF8, 0);

            int checkLen = span.Length;
            if (checkLen == 8192)
            {
                while (checkLen > 0 && checkLen > span.Length - 4 && (span[checkLen - 1] & 0xC0) == 0x80)
                    checkLen--;
                if (checkLen > 0 && (span[checkLen - 1] & 0x80) != 0 && (span[checkLen - 1] & 0xC0) != 0x80)
                    checkLen--;
            }

            var det = ReferenceRAG.Infrastructure.Features.Storage.Services.TextEncodingAdapter.DetectEncodingInternal(
                span[..Math.Max(0, checkLen)]);
            return (false, det.Encoding, 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sampleBuf);
        }
    }
}

/// <summary>
/// 策略 1：SIMD 零分配 UTF-8 字节流扫描（借鉴 ripgrep：64KB 块读 + Span.IndexOf/Count 硬件向量化 + 跨块边界重叠）
/// </summary>
public sealed class SimdUtf8ByteSearchStrategy : IFileLineSearchStrategy
{
    public string StrategyName => "simd-utf8-byte";

    public static bool CanHandle(Encoding encoding, SingleFileLineSearchOptions options, out byte[] patternBytes)
    {
        patternBytes = Array.Empty<byte>();
        if (options.IsRegex || encoding.CodePage != Encoding.UTF8.CodePage) return false;
        if (options.Pattern.AsSpan().IndexOfAny('\r', '\n') >= 0) return false;
        if (!options.CaseSensitive && ContainsAsciiLetter(options.Pattern)) return false;

        patternBytes = Encoding.UTF8.GetBytes(options.Pattern);
        return patternBytes.Length > 0 && patternBytes.Length <= 4096;
    }

    private static bool ContainsAsciiLetter(string s)
    {
        foreach (char c in s)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) return true;
        }
        return false;
    }

    public async Task<SingleFileLineSearchResult> SearchAsync(
        FileStream fs,
        Encoding encoding,
        int bomOffset,
        SingleFileLineSearchOptions options,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var patternBytes = Encoding.UTF8.GetBytes(options.Pattern);
        int patLen = patternBytes.Length;
        int overlap = patLen - 1;
        const int chunkSize = 64 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize + overlap);

        var lineNumbers = new List<int>(256);
        var lineHitCounts = new List<int>(256);
        int maxLines = Math.Clamp(options.MaxMatchedLines, 1, 50_000);
        int currentLine = 1;
        int totalOccurrences = 0;
        int carryLen = 0;
        int consumedMatchBytes = 0;
        bool truncated = false;
        bool hasAnyByte = false;
        bool finalByteIsLineBreak = false;
        bool previousIsCr = false;
        int lastRecordedLine = -1;

        void CountLineBreaks(ReadOnlySpan<byte> span)
        {
            while (!span.IsEmpty)
            {
                int next = span.IndexOfAny((byte)'\r', (byte)'\n');
                if (next < 0)
                {
                    previousIsCr = false;
                    return;
                }
                bool isCr = span[next] == '\r';
                if (isCr || next > 0 || !previousIsCr) currentLine++;
                previousIsCr = isCr;
                span = span[(next + 1)..];
            }
        }

        try
        {
            fs.Position = bomOffset;
            while (!ct.IsCancellationRequested)
            {
                int bytesRead = await fs.ReadAtLeastAsync(buffer.AsMemory(carryLen, chunkSize), chunkSize, false, ct);
                if (bytesRead == 0 && carryLen == 0) break;
                hasAnyByte = true;

                int totalLen = carryLen + bytesRead;
                // 只扫描到 totalLen - overlap（若已到文件末尾则全扫），保证跨块命中不漏、不重复
                bool isLastChunk = bytesRead < chunkSize;
                int scanLimit = isLastChunk ? totalLen : Math.Max(0, totalLen - overlap);
                var scanSpan = buffer.AsSpan(0, totalLen);

                int cursor = consumedMatchBytes;
                int newlineCursor = 0;
                finalByteIsLineBreak = scanSpan[^1] is (byte)'\r' or (byte)'\n';

                while (cursor < scanLimit)
                {
                    int relIdx = scanSpan[cursor..].IndexOf(patternBytes);
                    if (relIdx < 0) break;

                    int matchPos = cursor + relIdx;
                    if (matchPos >= scanLimit) break;

                    // 统计从 newlineCursor 到 matchPos 之间新增的 \n 数量
                    if (matchPos > newlineCursor)
                    {
                        CountLineBreaks(scanSpan[newlineCursor..matchPos]);
                        newlineCursor = matchPos;
                    }

                    if (lastRecordedLine == currentLine)
                    {
                        lineHitCounts[^1]++;
                    }
                    else
                    {
                        if (lineNumbers.Count >= maxLines)
                        {
                            truncated = true;
                            break;
                        }
                        lineNumbers.Add(currentLine);
                        lineHitCounts.Add(1);
                        lastRecordedLine = currentLine;
                    }

                    totalOccurrences++;
                    cursor = matchPos + patLen;
                }

                if (truncated) break;

                if (scanLimit > newlineCursor)
                {
                    CountLineBreaks(scanSpan[newlineCursor..scanLimit]);
                }

                if (isLastChunk) break;

                carryLen = totalLen - scanLimit;
                consumedMatchBytes = Math.Max(0, cursor - scanLimit);
                if (carryLen > 0)
                {
                    Buffer.BlockCopy(buffer, scanLimit, buffer, 0, carryLen);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        sw.Stop();
        int totalLinesScanned = hasAnyByte ? currentLine - (finalByteIsLineBreak && !truncated ? 1 : 0) : 0;
        return new SingleFileLineSearchResult(
            Success: true,
            ErrorMessage: null,
            TotalOccurrences: totalOccurrences,
            TotalMatchedLines: lineNumbers.Count,
            TotalLinesScanned: totalLinesScanned,
            Truncated: truncated,
            ElapsedMs: sw.ElapsedMilliseconds,
            StrategyUsed: StrategyName,
            EncodingName: encoding.WebName,
            LineNumbers: lineNumbers,
            LineHitCounts: lineHitCounts);
    }
}

/// <summary>
/// 策略 2：自适应编码流式文本扫描（支持无 BOM GBK/GB18030、UTF-16 及 ASCII 大小写不敏感检索）
/// </summary>
public sealed class StreamingTextLineSearchStrategy : IFileLineSearchStrategy
{
    public string StrategyName => "streaming-text-line";

    public async Task<SingleFileLineSearchResult> SearchAsync(
        FileStream fs,
        Encoding encoding,
        int bomOffset,
        SingleFileLineSearchOptions options,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var lineNumbers = new List<int>(256);
        var lineHitCounts = new List<int>(256);
        int maxLines = Math.Clamp(options.MaxMatchedLines, 1, 50_000);
        int lineNumber = 0;
        int totalOccurrences = 0;
        bool truncated = false;
        var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        fs.Position = bomOffset;
        using var reader = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            lineNumber++;

            int hits = CountOccurrences(line, options.Pattern, comparison);
            if (hits > 0)
            {
                if (lineNumbers.Count >= maxLines)
                {
                    truncated = true;
                    break;
                }
                lineNumbers.Add(lineNumber);
                lineHitCounts.Add(hits);
                totalOccurrences += hits;
            }
        }

        sw.Stop();
        return new SingleFileLineSearchResult(
            Success: true,
            ErrorMessage: null,
            TotalOccurrences: totalOccurrences,
            TotalMatchedLines: lineNumbers.Count,
            TotalLinesScanned: lineNumber,
            Truncated: truncated,
            ElapsedMs: sw.ElapsedMilliseconds,
            StrategyUsed: StrategyName,
            EncodingName: encoding.WebName,
            LineNumbers: lineNumbers,
            LineHitCounts: lineHitCounts);
    }

    private static int CountOccurrences(string text, string pattern, StringComparison comparison)
    {
        int count = 0;
        int idx = 0;
        while ((idx = text.IndexOf(pattern, idx, comparison)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }
        return count;
    }
}

/// <summary>
/// 策略 3：正则扫描（优先 NonBacktracking 线性时间引擎杜绝 ReDoS，不支持特性自动回退带超时编译正则）
/// </summary>
public sealed class RegexLineSearchStrategy : IFileLineSearchStrategy
{
    public string StrategyName => "regex-nonbacktracking";

    public static Regex CreateRegex(string pattern, bool caseSensitive)
    {
        var baseOpts = RegexOptions.Compiled | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        try
        {
            return new Regex(pattern, baseOpts | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, baseOpts, TimeSpan.FromMilliseconds(200));
        }
    }

    public async Task<SingleFileLineSearchResult> SearchAsync(
        FileStream fs,
        Encoding encoding,
        int bomOffset,
        SingleFileLineSearchOptions options,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var regex = CreateRegex(options.Pattern, options.CaseSensitive);
        var lineNumbers = new List<int>(256);
        var lineHitCounts = new List<int>(256);
        int maxLines = Math.Clamp(options.MaxMatchedLines, 1, 50_000);
        int lineNumber = 0;
        int totalOccurrences = 0;
        bool truncated = false;

        fs.Position = bomOffset;
        using var reader = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            lineNumber++;

            int hits;
            try { hits = regex.Count(line); }
            catch (RegexMatchTimeoutException) { hits = 0; }

            if (hits > 0)
            {
                if (lineNumbers.Count >= maxLines)
                {
                    truncated = true;
                    break;
                }
                lineNumbers.Add(lineNumber);
                lineHitCounts.Add(hits);
                totalOccurrences += hits;
            }
        }

        sw.Stop();
        return new SingleFileLineSearchResult(
            Success: true,
            ErrorMessage: null,
            TotalOccurrences: totalOccurrences,
            TotalMatchedLines: lineNumbers.Count,
            TotalLinesScanned: lineNumber,
            Truncated: truncated,
            ElapsedMs: sw.ElapsedMilliseconds,
            StrategyUsed: StrategyName,
            EncodingName: encoding.WebName,
            LineNumbers: lineNumbers,
            LineHitCounts: lineHitCounts);
    }
}

/// <summary>
/// 策略路由器（Strategy Factory）：自动探测编码与查询特征并分派最优扫描引擎
/// </summary>
public static class SingleFileLineSearchEngine
{
    public static async Task<SingleFileLineSearchResult> ExecuteAsync(
        SingleFileLineSearchOptions options,
        CancellationToken ct = default)
    {
        var fi = new FileInfo(options.FilePath);
        if (!fi.Exists)
            return ErrorResult($"文件不存在: {options.FilePath}");
        if (fi.Length > options.MaxFileSizeBytes)
            return ErrorResult($"文件超过 {options.MaxFileSizeBytes / (1024 * 1024)}MB 流式检索上限");

        await using var fs = new FileStream(
            options.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 16384,
            useAsync: true);

        var (isBinary, encoding, bomOffset) = await FileEncodingStreamAdapter.DetectAsync(fs, ct);
        if (isBinary)
            return ErrorResult("指定文件为二进制文件，不支持全文行号检索");

        IFileLineSearchStrategy strategy;
        if (options.IsRegex)
        {
            strategy = new RegexLineSearchStrategy();
        }
        else if (SimdUtf8ByteSearchStrategy.CanHandle(encoding, options, out _))
        {
            strategy = new SimdUtf8ByteSearchStrategy();
        }
        else
        {
            strategy = new StreamingTextLineSearchStrategy();
        }

        return await strategy.SearchAsync(fs, encoding, bomOffset, options, ct);
    }

    private static SingleFileLineSearchResult ErrorResult(string msg) => new(
        Success: false,
        ErrorMessage: msg,
        TotalOccurrences: 0,
        TotalMatchedLines: 0,
        TotalLinesScanned: 0,
        Truncated: false,
        ElapsedMs: 0,
        StrategyUsed: "none",
        EncodingName: "unknown",
        LineNumbers: new List<int>(),
        LineHitCounts: new List<int>());
}
