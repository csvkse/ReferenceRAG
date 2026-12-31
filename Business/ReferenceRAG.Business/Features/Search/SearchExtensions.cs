using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.ModelManagement.Telemetry;
using ReferenceRAG.Core.Interfaces;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;
using ReferenceRAG.Business.Features.Search.Cognitive;
using ReferenceRAG.Business.Features.Search.Adapters;

namespace ReferenceRAG.Core.Extensions;

public static class SearchExtensions
{
    public static IServiceCollection AddSearch(this IServiceCollection services)
    {
        services.AddSingleton<QueryOptimizer>();
        services.AddSingleton<MetricsCollector>(sp => new MetricsCollector(
            sp.GetService<ICatalogStore>(),
            sp.GetService<IKnowledgeBaseStorageManager>()));
        services.AddSingleton<AlertService>();

        services.AddSingleton<ReferenceRAG.Infrastructure.Features.Resilience.ResilienceCircuitBreaker>();

        services.AddSingleton<ICognitiveEvidenceEvaluatorFactory>(sp =>
        {
            var loggerFactory = sp.GetService<ILoggerFactory>();
            return new CognitiveEvidenceEvaluatorFactory(
                rerankAdapterFactory: () => sp.GetService<IRerankExecutionAdapter>()
                    ?? new RerankExecutionAdapter(sp.GetService<IRerankService>(), sp.GetService<IModelTelemetryService>()),
                jevClientFactory: () =>
                {
                    var existing = sp.GetService<ReferenceRAG.Infrastructure.Features.Cognitive.ISystemOneClient>();
                    if (existing != null) return existing;
                    var cfgMgr = sp.GetService<ConfigManager>();
                    var config = cfgMgr?.Load();
                    if (config?.SystemOne != null && !string.IsNullOrWhiteSpace(config.SystemOne.ApiKey))
                    {
                        var proxy = ReferenceRAG.Infrastructure.Features.Network.DynamicWebProxyAdapter.ResolveProxy(
                            config,
                            config.SystemOne.ProxyPolicy,
                            config.SystemOne.CustomProxyUrl);
                        return new ReferenceRAG.Infrastructure.Features.Cognitive.JevSystemOneClient(
                            apiKey: config.SystemOne.ApiKey,
                            baseUrl: config.SystemOne.BaseUrl,
                            model: config.SystemOne.Model,
                            timeoutSeconds: config.SystemOne.TimeoutMs > 0 ? (int)Math.Ceiling(config.SystemOne.TimeoutMs / 1000.0) : 15,
                            proxy: proxy);
                    }
                    return null;
                },
                loggerFactory: loggerFactory);
        });

        services.AddSingleton<IMultiHopAssistStrategyFactory>(sp =>
        {
            var loggerFactory = sp.GetService<ILoggerFactory>();
            Func<ReferenceRAG.Infrastructure.Features.Cognitive.ISystemOneClient?> jevClientFactory = () =>
            {
                var existing = sp.GetService<ReferenceRAG.Infrastructure.Features.Cognitive.ISystemOneClient>();
                if (existing != null) return existing;
                var cfgMgr = sp.GetService<ConfigManager>();
                var config = cfgMgr?.Load();
                if (config?.SystemOne != null && !string.IsNullOrWhiteSpace(config.SystemOne.ApiKey))
                {
                    var proxy = ReferenceRAG.Infrastructure.Features.Network.DynamicWebProxyAdapter.ResolveProxy(
                        config,
                        config.SystemOne.ProxyPolicy,
                        config.SystemOne.CustomProxyUrl);
                    return new ReferenceRAG.Infrastructure.Features.Cognitive.JevSystemOneClient(
                        apiKey: config.SystemOne.ApiKey,
                        baseUrl: config.SystemOne.BaseUrl,
                        model: config.SystemOne.Model,
                        timeoutSeconds: config.SystemOne.TimeoutMs > 0 ? (int)Math.Ceiling(config.SystemOne.TimeoutMs / 1000.0) : 15,
                        proxy: proxy);
                }
                return null;
            };
            Func<(string BaseUrl, string ApiKey, string Model)?> smallLlmFactory = () =>
            {
                var cfg = sp.GetService<ConfigManager>()?.Load();
                var baseUrl = cfg?.Embedding?.OpenAiApi?.BaseUrl ?? cfg?.Embedding?.ApiBaseUrl;
                var apiKey = cfg?.Embedding?.OpenAiApi?.ApiKey ?? cfg?.Embedding?.ApiKey;
                if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(apiKey))
                    return (baseUrl, apiKey, "Qwen/Qwen2.5-7B-Instruct");
                return null;
            };
            return new MultiHopAssistStrategyFactory(new IMultiHopAssistStrategy[]
            {
                new StatisticalMultiHopAssistStrategy(),
                new JevMultiHopAssistAdapter(jevClientFactory, loggerFactory?.CreateLogger<JevMultiHopAssistAdapter>()),
                new CrossEncoderMultiHopAssistAdapter(() => sp.GetService<IRerankService>(), loggerFactory?.CreateLogger<CrossEncoderMultiHopAssistAdapter>()),
                new SmallLlmMultiHopAssistAdapter(smallLlmFactory, loggerFactory?.CreateLogger<SmallLlmMultiHopAssistAdapter>())
            });
        });

        return services;
    }
}
