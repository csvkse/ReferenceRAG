using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Core.Tracing.Persistence;

namespace ReferenceRAG.Core.Tracing.Diagnostics;

public static class SearchTraceDiagnosticsExtensions
{
    public static IServiceCollection AddSearchTraceDiagnostics(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var opts = new SearchTraceRingBufferOptions();
            var config = sp.GetService<IConfiguration>();
            if (config != null)
            {
                ApplyConfiguration(opts, config.GetSection("SearchTraceDiagnostics"));
            }
            return opts;
        });

        services.AddSingleton<ISearchTraceRingBuffer>(sp =>
            new SearchTraceRingBuffer(sp.GetRequiredService<SearchTraceRingBufferOptions>()));

        return services;
    }

    private static void ApplyConfiguration(SearchTraceRingBufferOptions opts, IConfigurationSection s)
    {
        if (bool.TryParse(s["Enabled"], out var enabled)) opts.Enabled = enabled;
        if (int.TryParse(s["Capacity"], out var cap)) opts.Capacity = cap;
        if (long.TryParse(s["SlowQueryThresholdMs"], out var slow)) opts.SlowQueryThresholdMs = slow;
        if (Enum.TryParse<QueryStorageMode>(s["QueryStorageMode"], true, out var qm)) opts.QueryStorageMode = qm;
        if (int.TryParse(s["MaxQueryPreviewLength"], out var qLen)) opts.MaxQueryPreviewLength = qLen;
        if (int.TryParse(s["MaxSpansPerRecord"], out var maxSpans)) opts.MaxSpansPerRecord = maxSpans;
        if (int.TryParse(s["MaxDetailLength"], out var maxDetail)) opts.MaxDetailLength = maxDetail;
        if (int.TryParse(s["MaxAttributesPerSpan"], out var maxAttrs)) opts.MaxAttributesPerSpan = maxAttrs;
        if (int.TryParse(s["MaxHitTracesPerRecord"], out var maxHits)) opts.MaxHitTracesPerRecord = maxHits;
    }
}
