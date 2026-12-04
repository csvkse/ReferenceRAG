using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ReferenceRAG.Infrastructure.Features.FileSystem;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class SingleFileLineSearchEngineTests : IDisposable
{
    private readonly string _tempDir;

    public SingleFileLineSearchEngineTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _tempDir = Path.Combine(Path.GetTempPath(), $"rag-linesearch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); }
        catch { /* ignore */ }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task ExecuteAsync_ByteScannerCountsNewlinesInRetainedOverlap(string newline)
    {
        const int block = 64 * 1024;
        var path = Path.Combine(_tempDir, "overlap.txt");
        var input = new string('x', block - newline.Length - 2) + newline + "needle" + newline + "needle";
        await File.WriteAllTextAsync(path, input, new UTF8Encoding(false));

        var literal = await SingleFileLineSearchEngine.ExecuteAsync(
            new SingleFileLineSearchOptions(path, "needle", IsRegex: false, CaseSensitive: true));
        var regex = await SingleFileLineSearchEngine.ExecuteAsync(
            new SingleFileLineSearchOptions(path, "needle", IsRegex: true, CaseSensitive: true));

        Assert.Equal("simd-utf8-byte", literal.StrategyUsed);
        Assert.Equal(new[] { 2, 3 }, regex.LineNumbers);
        Assert.Equal(regex.LineNumbers.ToArray(), literal.LineNumbers.ToArray());
        Assert.Equal(regex.TotalOccurrences, literal.TotalOccurrences);
        Assert.Equal(regex.TotalLinesScanned, literal.TotalLinesScanned);
    }

    [Fact]
    public async Task ExecuteAsync_SimdUtf8_HandlesChunkBoundaryAndCountsOccurrences()
    {
        var path = Path.Combine(_tempDir, "large_utf8.txt");
        var sb = new StringBuilder();
        // 构造超过 64KB 的文本，并在跨 64KB 边界处放置目标词
        for (int i = 1; i <= 1200; i++)
        {
            if (i == 1) sb.AppendLine("第1行 段誉初入无量山，段誉遇钟灵");
            else if (i == 900) sb.AppendLine("第900行 跨块边界测试 段誉 与王语嫣");
            else sb.AppendLine($"第{i:D4}行 普通填充文本用于拉长字节长度超过六十四KB缓冲区边界测试_{i}");
        }
        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(false));

        var res = await SingleFileLineSearchEngine.ExecuteAsync(new SingleFileLineSearchOptions(
            FilePath: path,
            Pattern: "段誉",
            IsRegex: false,
            CaseSensitive: false));

        Assert.True(res.Success);
        Assert.Equal("simd-utf8-byte", res.StrategyUsed);
        Assert.Equal(2, res.TotalMatchedLines);
        Assert.Equal(3, res.TotalOccurrences);
        Assert.Equal(new[] { 1, 900 }, res.LineNumbers);
        Assert.Equal(new[] { 2, 1 }, res.LineHitCounts);
    }

    [Fact]
    public async Task ExecuteAsync_NoBomGbkFile_AutoDetectsEncodingAndMatches()
    {
        var path = Path.Combine(_tempDir, "gbk_nobom.txt");
        var gbk = Encoding.GetEncoding("GB18030");
        var content = "第一行 天龙八部\n第二行 岳老二南海鳄神\n第三行 结束\n";
        await File.WriteAllBytesAsync(path, gbk.GetBytes(content));

        var res = await SingleFileLineSearchEngine.ExecuteAsync(new SingleFileLineSearchOptions(
            FilePath: path,
            Pattern: "岳老二",
            IsRegex: false,
            CaseSensitive: false));

        Assert.True(res.Success);
        Assert.Equal("streaming-text-line", res.StrategyUsed);
        Assert.Equal(1, res.TotalMatchedLines);
        Assert.Equal(new[] { 2 }, res.LineNumbers);
    }

    [Fact]
    public async Task ExecuteAsync_RegexQuery_UsesRegexStrategy()
    {
        var path = Path.Combine(_tempDir, "regex.txt");
        await File.WriteAllTextAsync(path, "段誉与段正淳\n乔峰\n段延庆与段誉\n", Encoding.UTF8);

        var res = await SingleFileLineSearchEngine.ExecuteAsync(new SingleFileLineSearchOptions(
            FilePath: path,
            Pattern: "段.{1,2}",
            IsRegex: true,
            CaseSensitive: false));

        Assert.True(res.Success);
        Assert.Equal("regex-nonbacktracking", res.StrategyUsed);
        Assert.Equal(2, res.TotalMatchedLines);
        Assert.Equal(4, res.TotalOccurrences);
        Assert.Equal(new[] { 1, 3 }, res.LineNumbers);
    }

    [Fact]
    public async Task ExecuteAsync_BinaryFile_ReturnsFailure()
    {
        var path = Path.Combine(_tempDir, "bin.dat");
        await File.WriteAllBytesAsync(path, new byte[] { 0x4D, 0x5A, 0x00, 0x01, 0x02 });

        var res = await SingleFileLineSearchEngine.ExecuteAsync(new SingleFileLineSearchOptions(
            FilePath: path,
            Pattern: "MZ"));

        Assert.False(res.Success);
    }
}
