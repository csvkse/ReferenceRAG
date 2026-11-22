using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Engines;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;

namespace ReferenceRAG.Core.Features.DocumentExtraction;

public static class DocumentExtractionExtensions
{
    public static IServiceCollection AddDocumentExtractionServices(this IServiceCollection services)
    {
        services.AddSingleton<GracefulDegradeScannedStrategy>();
        services.AddSingleton<RapidOcrOnnxEngine>();
        services.AddSingleton<CloudVlmOcrEngine>();
        services.AddSingleton<IPdfPageRasterizer, PdfiumPageRasterizer>();
        services.AddSingleton<IOcrInferenceEngine>(sp =>
            new CompositeOcrEngine(
                new IOcrInferenceEngine[]
                {
                    sp.GetRequiredService<CloudVlmOcrEngine>(),
                    sp.GetRequiredService<RapidOcrOnnxEngine>()
                },
                sp.GetService<Microsoft.Extensions.Logging.ILogger<CompositeOcrEngine>>()));
        services.AddSingleton<IOcrService, OcrService>();
        services.AddSingleton<IScannedPdfHandlingStrategy>(sp =>
            new OnnxOcrScannedStrategy(
                sp.GetRequiredService<IOcrService>(),
                sp.GetRequiredService<ReferenceRAG.Core.Features.Configuration.IComponentConfigHub>(),
                sp.GetService<IPdfPageRasterizer>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<OnnxOcrScannedStrategy>>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<GracefulDegradeScannedStrategy>>()));
        services.AddSingleton<IDocumentContentExtractor, PdfPigDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, ImageDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, PlainTextDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, UnsupportedBinaryDocumentExtractor>();
        services.AddSingleton<IDocumentExtractorRouter, DocumentExtractorRouter>();

        return services;
    }
}
