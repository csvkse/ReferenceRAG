using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Guards;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Features.Ocr.Domain;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace ReferenceRAG.Tests;

/// <summary>
/// 扫描版 PDF OCR 识别与全生命周期工业级质量门禁测试套件
/// 覆盖：
/// - G-OCR-ROBUST-01（光栅化兜底门禁）
/// - G-OCR-TIMEOUT-02（非静默超时与结构化状态门禁）
/// - G-OCR-MAGIC-04（魔数严格校验与格式感知门禁）
/// </summary>
public class ScannedPdfOcrGateTests
{
    [Fact]
    public void Gate_G_OCR_MAGIC_04_BinaryMagicGuard_CorrectlyDetectsJpegAndPng()
    {
        byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        Assert.Equal("image/jpeg", BinaryMagicGuard.DetectImageMimeType(jpegBytes));
        Assert.Equal("image/png", BinaryMagicGuard.DetectImageMimeType(pngBytes));
        Assert.True(BinaryMagicGuard.IsImage(jpegBytes));
        Assert.True(BinaryMagicGuard.IsImage(pngBytes));
    }

    [Fact]
    public void Gate_RawImageEncoder_BgraToPng_ProducesValidPngStream()
    {
        int width = 4;
        int height = 4;
        byte[] bgra = new byte[width * height * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 255;     // B
            bgra[i + 1] = 0;   // G
            bgra[i + 2] = 0;   // R
            bgra[i + 3] = 255; // A
        }

        byte[] png = RawImageEncoder.EncodeBgraToPng(bgra, width, height);

        Assert.NotNull(png);
        Assert.True(png.Length > 20);
        Assert.Equal(0x89, png[0]);
        Assert.Equal(0x50, png[1]);
        Assert.Equal(0x4E, png[2]);
        Assert.Equal(0x47, png[3]);
        Assert.Equal("image/png", BinaryMagicGuard.DetectImageMimeType(png));
    }

    [Fact]
    public async Task Gate_G_OCR_TIMEOUT_02_WhenOcrTimesOut_ReturnsExtractionFailedAndNotSilentEmpty()
    {
        // Arrange: 构造单页纯扫描 PDF（仅有画框无文字）
        byte[] pdfBytes = CreateMinimalPdfBytes();
        using var pdfDoc = PdfDocument.Open(pdfBytes);

        var mockOcrService = new Mock<IOcrService>();
        mockOcrService.SetupGet(x => x.IsAvailable).Returns(true);
        mockOcrService.SetupGet(x => x.EngineName).Returns("MockVlm");

        // 模拟 OCR 服务返回超时结果 (IsTimeout: true)
        mockOcrService
            .Setup(x => x.RecognizeImageAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<OcrExecutionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OcrResult.CreateFailed("推理超时 (90s)", "MockVlm", TimeSpan.FromSeconds(90), isTimeout: true));

        var mockRasterizer = new Mock<IPdfPageRasterizer>();
        mockRasterizer.SetupGet(x => x.IsAvailable).Returns(true);
        mockRasterizer
            .Setup(x => x.RasterizePageToPng(It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00]);

        var strategy = new OnnxOcrScannedStrategy(
            mockOcrService.Object,
            configHub: null,
            rasterizer: mockRasterizer.Object);

        var options = new DocumentExtractionOptions(EnableOcr: true, RawPdfBytes: pdfBytes);

        // Act
        var result = await strategy.HandleAsync(pdfDoc, "test_scanned.pdf", options);

        // Assert: 门禁防御断言 - 绝对不能被误判为 EmptyDocument，必须是 ExtractionFailed 且诊断包含超时
        Assert.Equal(DocumentParseStatus.ExtractionFailed, result.Status);
        Assert.Contains("超时", result.DiagnosticMessage);
        Assert.Equal(0, result.ExtractedCharCount);
    }

    [Fact]
    public async Task Gate_G_OCR_ROBUST_01_WhenPageHasNoEmbeddedImages_FallbackToRasterizer()
    {
        // Arrange: 构造无内嵌图片的空白扫描 PDF
        byte[] pdfBytes = CreateMinimalPdfBytes();
        using var pdfDoc = PdfDocument.Open(pdfBytes);

        var mockOcrService = new Mock<IOcrService>();
        mockOcrService.SetupGet(x => x.IsAvailable).Returns(true);
        mockOcrService.SetupGet(x => x.EngineName).Returns("MockOcr");

        mockOcrService
            .Setup(x => x.RecognizeImageAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<OcrExecutionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrResult("新政治学概要 王邦佐", Array.Empty<OcrLine>(), 0.95f, "MockOcr", TimeSpan.FromSeconds(1)));

        var mockRasterizer = new Mock<IPdfPageRasterizer>();
        mockRasterizer.SetupGet(x => x.IsAvailable).Returns(true);
        mockRasterizer
            .Setup(x => x.RasterizePageToPng(It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var strategy = new OnnxOcrScannedStrategy(
            mockOcrService.Object,
            configHub: null,
            rasterizer: mockRasterizer.Object);

        var options = new DocumentExtractionOptions(EnableOcr: true, RawPdfBytes: pdfBytes);

        // Act
        var result = await strategy.HandleAsync(pdfDoc, "test_scanned.pdf", options);

        // Assert: 验证成功光栅化兜底并转录出文字
        Assert.Equal(DocumentParseStatus.Success, result.Status);
        Assert.Contains("新政治学概要", result.ExtractedText);
        Assert.True(result.ExtractedCharCount > 0);
        mockRasterizer.Verify(x => x.RasterizePageToPng(It.IsAny<byte[]>(), 0, It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public void Gate_OcrExecutionOptions_GetEffectiveTimeoutSeconds_ReturnsVlmSpecificTimeout()
    {
        var options = new OcrExecutionOptions
        {
            TimeoutSeconds = 40,
            VlmTimeoutSeconds = 90
        };

        Assert.Equal(40, options.GetEffectiveTimeoutSeconds("RapidOcr"));
        Assert.Equal(90, options.GetEffectiveTimeoutSeconds("CloudVlm(Qwen3-VL-8B)"));
    }

    [Fact]
    public void Gate_G_OCR_LARGEBOOK_03_BookBatchStateMachine_CorrectlyPartitionsBatchesAndCalculatesCheckpoints()
    {
        // Arrange: 针对 363 页大部头专著，每卷 20 页
        var sm = new BookBatchStateMachine(totalPages: 363, batchSize: 20, startPage: 1);

        // Assert: 验证分卷计算与状态机初始态
        Assert.Equal(363, sm.TotalPages);
        Assert.Equal(20, sm.BatchSize);
        Assert.Equal(19, sm.TotalBatches); // 363 / 20 向上取整 = 19 卷
        Assert.Equal(1, sm.StartPage);
        Assert.Equal(363, sm.EffectiveEndPage);
        Assert.Equal(BookBatchState.Idle, sm.State);

        sm.Start();
        Assert.Equal(BookBatchState.Processing, sm.State);
        Assert.Equal(1, sm.CurrentBatchIndex);

        // 模拟第 1 卷（1~20 页）处理
        for (int p = 1; p <= 20; p++)
        {
            Assert.True(sm.ShouldProcessPage(p));
            sm.RecordPageOcrSuccess(p, chars: 150);
        }

        // Assert: 自动跃迁至第 2 卷，检查点更新为第 20 页
        Assert.Equal(2, sm.CurrentBatchIndex);
        Assert.Equal(20, sm.LastCompletedPage);
        Assert.Equal(3000, sm.TotalExtractedChars);

        // 模拟第 21 页超时
        sm.RecordPageTimeout(21);
        Assert.Contains(21, sm.TimeoutPages);

        var msg = sm.FormatProgressMessage(22, "正在识别");
        Assert.Contains("[分卷 2/19", msg);

        sm.Complete();
        Assert.Equal(BookBatchState.Completed, sm.State);
        var summary = sm.FormatBatchSummary();
        Assert.Contains("分卷流式批处理完成: 19 卷共 363 页", summary);
        Assert.Contains("1 页超时跳过", summary);
    }

    [Fact]
    public async Task Gate_G_OCR_LARGEBOOK_03_OnnxOcrScannedStrategy_RespectsStartPageAndMaxPages()
    {
        // Arrange: 构造 5 页纯扫描 PDF
        byte[] pdfBytes = CreateMultiPagePdfBytes(pageCount: 5);
        using var pdfDoc = PdfDocument.Open(pdfBytes);

        var mockOcrService = new Mock<IOcrService>();
        mockOcrService.SetupGet(x => x.IsAvailable).Returns(true);
        mockOcrService.SetupGet(x => x.EngineName).Returns("MockVlm");

        int recognizedCalls = 0;
        mockOcrService
            .Setup(x => x.RecognizeImageAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<OcrExecutionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                recognizedCalls++;
                return new OcrResult($"识别文本段落 {recognizedCalls}", Array.Empty<OcrLine>(), 0.96f, "MockVlm", TimeSpan.FromMilliseconds(50));
            });

        var mockRasterizer = new Mock<IPdfPageRasterizer>();
        mockRasterizer.SetupGet(x => x.IsAvailable).Returns(true);
        mockRasterizer
            .Setup(x => x.RasterizePageToPng(It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var strategy = new OnnxOcrScannedStrategy(
            mockOcrService.Object,
            configHub: null,
            rasterizer: mockRasterizer.Object);

        // Act: 仅切片识别第 2 页与第 3 页 (StartPage = 2, MaxPages = 2)
        var options = new DocumentExtractionOptions(
            EnableOcr: true,
            RawPdfBytes: pdfBytes,
            StartPage: 2,
            MaxPages: 2,
            BatchSize: 1);

        var result = await strategy.HandleAsync(pdfDoc, "multi_page_scan.pdf", options);

        // Assert: 门禁断言 - 仅识别指定的 2 页，前置页与后置页严格跳过
        Assert.Equal(DocumentParseStatus.Success, result.Status);
        Assert.Equal(2, recognizedCalls); // 仅第 2, 3 页触发 OCR
        Assert.Contains("Page 2", result.ExtractedText);
        Assert.Contains("Page 3", result.ExtractedText);
        Assert.DoesNotContain("Page 1 (OCR)", result.ExtractedText);
        Assert.DoesNotContain("Page 4 (OCR)", result.ExtractedText);
        Assert.Contains("切片范围: 第 2~3 页", result.DiagnosticMessage);
    }

    private static byte[] CreateMinimalPdfBytes()
    {
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        return builder.Build();
    }

    private static byte[] CreateMultiPagePdfBytes(int pageCount)
    {
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < pageCount; i++)
        {
            builder.AddPage(PageSize.A4);
        }
        return builder.Build();
    }
}
