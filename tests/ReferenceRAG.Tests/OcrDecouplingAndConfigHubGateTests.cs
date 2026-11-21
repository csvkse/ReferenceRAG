using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace ReferenceRAG.Tests;

public class OcrDecouplingAndConfigHubGateTests
{
    private static readonly byte[] TinyPngBytes = [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    private sealed class MockOcrEngine : IOcrInferenceEngine
    {
        private readonly string _returnedText;
        private readonly float _confidence;
        public bool IsAvailable { get; set; } = true;
        public string EngineName => "MockOcrEngine";

        public MockOcrEngine(string returnedText = "示例文本：ReferenceRAG 通用 OCR 识别测试内容", float confidence = 0.95f)
        {
            _returnedText = returnedText;
            _confidence = confidence;
        }

        public Task<OcrRecognitionResult> RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken ct = default)
        {
            return Task.FromResult(new OcrRecognitionResult(_returnedText, _confidence, EngineName));
        }
    }

    [Fact]
    public async Task ComponentConfigHub_SaveAndRetrieve_PersistsToCatalogStore()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"catalog_test_{Guid.NewGuid():N}.db");
        try
        {
            var catalog = new CatalogStore(tempDb);
            await catalog.InitializeAsync();
            var hub = new ComponentConfigHub(catalog);

            // 1. 默认未配置时返回安全默认值
            var defaultOcr = await hub.GetOptionsAsync<OcrExecutionOptions>("ocr");
            Assert.True(defaultOcr.Enabled);
            Assert.Equal("OnDemandManual", defaultOcr.ExecutionMode);
            Assert.Equal(10, defaultOcr.MinMeaningfulCharThreshold);

            // 2. 修改并持久化下沉配置
            defaultOcr.ExecutionMode = "AutoIngest";
            defaultOcr.MinMeaningfulCharThreshold = 25;
            defaultOcr.TimeoutSeconds = 45;
            await hub.SaveOptionsAsync("ocr", defaultOcr);

            // 3. 读取已持久化的配置
            var loadedOcr = await hub.GetOptionsAsync<OcrExecutionOptions>("ocr");
            Assert.Equal("AutoIngest", loadedOcr.ExecutionMode);
            Assert.Equal(25, loadedOcr.MinMeaningfulCharThreshold);
            Assert.Equal(45, loadedOcr.TimeoutSeconds);

            // 4. 重置至默认
            var reset = await hub.ResetToDefaultAsync("ocr");
            Assert.True(reset);

            var resetOcr = await hub.GetOptionsAsync<OcrExecutionOptions>("ocr");
            Assert.Equal("OnDemandManual", resetOcr.ExecutionMode);
        }
        finally
        {
            if (File.Exists(tempDb))
            {
                try { File.Delete(tempDb); } catch { }
            }
        }
    }

    [Fact]
    public void ImageDocumentExtractor_CanHandle_MatchesImagesAndRejectsNonImages()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"catalog_test_{Guid.NewGuid():N}.db");
        var catalog = new CatalogStore(tempDb);
        var hub = new ComponentConfigHub(catalog);
        var ocr = new OcrService(new MockOcrEngine(), hub);
        var extractor = new ImageDocumentExtractor(ocr, hub);

        Assert.True(extractor.CanHandle(".png", TinyPngBytes.AsSpan(0, 8)));
        Assert.True(extractor.CanHandle(".jpg", ReadOnlySpan<byte>.Empty));
        Assert.True(extractor.CanHandle(".jpeg", ReadOnlySpan<byte>.Empty));
        Assert.True(extractor.CanHandle(".webp", ReadOnlySpan<byte>.Empty));
        Assert.True(extractor.CanHandle(".bmp", ReadOnlySpan<byte>.Empty));

        Assert.False(extractor.CanHandle(".txt", ReadOnlySpan<byte>.Empty));
        Assert.False(extractor.CanHandle(".pdf", "%PDF-"u8));
    }

    [Fact]
    public async Task ImageDocumentExtractor_OnDemandManual_ReturnsScannedRequiresOcr()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"catalog_test_{Guid.NewGuid():N}.db");
        var catalog = new CatalogStore(tempDb);
        var hub = new ComponentConfigHub(catalog);
        var ocr = new OcrService(new MockOcrEngine(), hub);
        var extractor = new ImageDocumentExtractor(ocr, hub);

        using var ms = new MemoryStream(TinyPngBytes);
        var result = await extractor.ExtractAsync(ms, "diagram.png", DocumentExtractionOptions.Default);

        Assert.Equal(DocumentParseStatus.ScannedRequiresOcr, result.Status);
        Assert.Empty(result.ExtractedText);
        Assert.Contains("按需", result.DiagnosticMessage);
    }

    [Fact]
    public async Task ImageDocumentExtractor_WithOcr_TranscribesTextSuccessfully()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"catalog_test_{Guid.NewGuid():N}.db");
        var catalog = new CatalogStore(tempDb);
        var hub = new ComponentConfigHub(catalog);
        var ocr = new OcrService(new MockOcrEngine("架构设计第一性原理重构与测试验证通过"), hub);
        var extractor = new ImageDocumentExtractor(ocr, hub);

        using var ms = new MemoryStream(TinyPngBytes);
        var result = await extractor.ExtractAsync(ms, "screenshot.png", DocumentExtractionOptions.WithOcr());

        Assert.Equal(DocumentParseStatus.Success, result.Status);
        Assert.Contains("架构设计第一性原理", result.ExtractedText);
        Assert.True(result.ExtractedCharCount > 10);
    }

    [Fact]
    public async Task ImageDocumentExtractor_LowMeaningfulChars_FiltersNoise()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"catalog_test_{Guid.NewGuid():N}.db");
        var catalog = new CatalogStore(tempDb);
        var hub = new ComponentConfigHub(catalog);
        // 仅有 2 个字符（小于阈值 10）
        var ocr = new OcrService(new MockOcrEngine("OK"), hub);
        var extractor = new ImageDocumentExtractor(ocr, hub);

        using var ms = new MemoryStream(TinyPngBytes);
        var result = await extractor.ExtractAsync(ms, "icon.png", DocumentExtractionOptions.WithOcr());

        // 低信噪比图片被门禁安全过滤为空白，避免污染切片与向量索引
        Assert.Equal(DocumentParseStatus.EmptyDocument, result.Status);
        Assert.Contains("图标或低信噪比杂质", result.DiagnosticMessage ?? string.Empty);
    }

    [Fact]
    public async Task OnnxOcrScannedStrategy_WithAutoIngest_AutomaticallyInvokesOcr()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"catalog_test_{Guid.NewGuid():N}.db");
        var catalog = new CatalogStore(tempDb);
        await catalog.InitializeAsync();
        var hub = new ComponentConfigHub(catalog);

        // 设置为 AutoIngest 模式
        await hub.SaveOptionsAsync("ocr", new OcrExecutionOptions
        {
            Enabled = true,
            ExecutionMode = "AutoIngest"
        });

        var ocr = new OcrService(new MockOcrEngine("自动转录测试成功：无需显式开启 EnableOcr 即可自动流转"), hub);
        var strategy = new OnnxOcrScannedStrategy(ocr, hub);

        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.AddPng(TinyPngBytes, new PdfRectangle(50, 50, 200, 200));
        var pdfBytes = builder.Build();

        using var pdf = PdfDocument.Open(pdfBytes);
        // 调用时未指定 EnableOcr (传入 Default)，因为 AutoIngest 策略生效，自动执行 OCR
        var res = await strategy.HandleAsync(pdf, "scanned_book.pdf", DocumentExtractionOptions.Default);

        Assert.Equal(DocumentParseStatus.Success, res.Status);
        Assert.Contains("自动转录测试成功", res.ExtractedText);
    }
}
