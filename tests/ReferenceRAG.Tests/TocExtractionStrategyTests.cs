using ReferenceRAG.Infrastructure.Features.FileSystem;
using Xunit;

namespace ReferenceRAG.Tests;

public sealed class TocExtractionStrategyTests
{
    [Theory]
    [InlineData("一", 2)]
    [InlineData("二", 2)]
    [InlineData("十二", 2)]
    [InlineData("一 青衫磊落险峰行", 2)]
    [InlineData("三 十 挥洒缚豪英", 2)]
    [InlineData("第十一章 向来痴", 2)]
    [InlineData("第一卷", 1)]
    public void NovelChapterTocStrategy_ExtractsValidChapterHeadings(string line, int expectedLevel)
    {
        var strategy = new NovelChapterTocStrategy();
        var item = strategy.TryExtractHeading(line, 42);
        Assert.NotNull(item);
        Assert.Equal(expectedLevel, item!.Level);
        Assert.Equal(42, item.LineNumber);
    }

    [Theory]
    [InlineData("得得得，得得得……")]
    [InlineData("“一”")]
    [InlineData("一百个人走了过来。")]
    [InlineData("一万")]
    public void NovelChapterTocStrategy_IgnoresNormalProseLines(string line)
    {
        var strategy = new NovelChapterTocStrategy();
        var item = strategy.TryExtractHeading(line, 10);
        Assert.Null(item);
    }
}
