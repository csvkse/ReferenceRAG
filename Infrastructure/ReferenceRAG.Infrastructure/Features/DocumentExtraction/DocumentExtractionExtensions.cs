using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration;
using ReferenceRAG.Core.Features.DocumentExtraction.Domain;
using ReferenceRAG.Core.Features.DocumentExtraction.Engines;
using ReferenceRAG.Core.Features.DocumentExtraction.Extractors;
using ReferenceRAG.Core.Features.DocumentExtraction.Services;
using ReferenceRAG.Core.Features.DocumentExtraction.Strategies;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Features.Ocr.Services;
using ReferenceRAG.Core.Features.Ocr.StateMachine;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.DocumentExtraction;

public static class DocumentExtractionExtensions
{
    public static IServiceCollection AddDocumentExtractionServices(this IServiceCollection services)
    {
        services.AddSingleton<GracefulDegradeScannedStrategy>();
        services.AddSingleton<RapidOcrOnnxEngine>(sp => new RapidOcrOnnxEngine(
            sp.GetRequiredService<IComponentConfigHub>(),
            sp.GetRequiredService<ConfigManager>(),
            sp.GetService<IGpuMemoryManager>(),
            sp.GetService<ILogger<RapidOcrOnnxEngine>>()));
        services.AddSingleton<CloudVlmOcrEngine>(sp => new CloudVlmOcrEngine(
            httpClient: null,
            apiKey: null,
            baseUrl: null,
            modelName: null,
            logger: sp.GetService<ILogger<CloudVlmOcrEngine>>(),
            configHub: sp.GetService<IComponentConfigHub>(),
            configManager: sp.GetService<ConfigManager>()));

        services.AddSingleton<IOcrProfileStore, OcrProfileStore>();
        services.AddSingleton<OcrParameterResolver>();
        services.AddSingleton<SkiaOcrImagePreprocessor>();
        services.AddSingleton<OcrResultCache>();
        services.AddSingleton<OcrLaneBulkhead>();
        services.AddSingleton<OcrCircuitBreakerStateMachine>();
        services.AddSingleton<OcrLayoutFormatter>();

        services.AddSingleton<IOcrEngineAdapter>(sp => sp.GetRequiredService<RapidOcrOnnxEngine>());
        services.AddSingleton<IOcrEngineAdapter>(sp => sp.GetRequiredService<CloudVlmOcrEngine>());

        services.AddSingleton<IPdfPageRasterizer, PdfiumPageRasterizer>();
        services.AddSingleton<IOcrInferenceEngine>(sp =>
            new CompositeOcrEngine(
                new IOcrInferenceEngine[]
                {
                    sp.GetRequiredService<RapidOcrOnnxEngine>(),
                    sp.GetRequiredService<CloudVlmOcrEngine>()
                },
                sp.GetService<ILogger<CompositeOcrEngine>>(),
                sp.GetService<IComponentConfigHub>()));
        services.AddSingleton<IOcrService>(sp => new OcrService(
            sp.GetServices<IOcrEngineAdapter>(),
            sp.GetRequiredService<IComponentConfigHub>(),
            sp.GetRequiredService<OcrParameterResolver>(),
            sp.GetRequiredService<SkiaOcrImagePreprocessor>(),
            sp.GetRequiredService<OcrResultCache>(),
            sp.GetRequiredService<OcrLaneBulkhead>(),
            sp.GetRequiredService<OcrCircuitBreakerStateMachine>(),
            sp.GetRequiredService<OcrLayoutFormatter>(),
            sp.GetService<ILogger<OcrService>>()));
        services.AddSingleton<IScannedPdfHandlingStrategy>(sp =>
            new OnnxOcrScannedStrategy(
                sp.GetRequiredService<IOcrService>(),
                sp.GetRequiredService<IComponentConfigHub>(),
                sp.GetService<IPdfPageRasterizer>(),
                sp.GetService<ILogger<OnnxOcrScannedStrategy>>(),
                sp.GetService<ILogger<GracefulDegradeScannedStrategy>>()));
        services.AddSingleton<IDocumentContentExtractor, PdfPigDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, EpubDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, DocxDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, ImageDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, SourceCodeDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, PlainTextDocumentExtractor>();
        services.AddSingleton<IDocumentContentExtractor, UnsupportedBinaryDocumentExtractor>();
        services.AddSingleton<IDocumentExtractorRouter, DocumentExtractorRouter>();

        return services;
    }
}
