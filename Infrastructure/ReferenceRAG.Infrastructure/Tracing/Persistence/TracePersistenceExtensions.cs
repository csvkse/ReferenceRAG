using System;
using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Tracing.Persistence;

public static class TracePersistenceExtensions
{
    public static IServiceCollection AddSearchTracePersistence(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var opts = new TracePersistenceOptions();
            var config = sp.GetService<IConfiguration>();
            if (config != null)
            {
                ApplyConfiguration(opts, config.GetSection("SearchTracePersistence"));
            }
            return opts;
        });

        services.AddSingleton<TracePersistenceStateMachine>(sp =>
            new TracePersistenceStateMachine(sp.GetRequiredService<TracePersistenceOptions>()));

        services.AddSingleton<ITraceSamplingStrategy>(sp =>
            new TailBasedSamplingStrategy(sp.GetRequiredService<TracePersistenceOptions>().Sampling));

        services.AddSingleton<ITraceSanitizationStrategy>(sp =>
            new DefaultTraceSanitizationStrategy(sp.GetRequiredService<TracePersistenceOptions>().Sanitization));

        services.AddSingleton<ITraceRetentionStrategy>(sp =>
            new DefaultTraceRetentionStrategy(sp.GetRequiredService<TracePersistenceOptions>().Retention));

        services.AddSingleton<ITraceStorageAdapter>(sp =>
        {
            var opts = sp.GetRequiredService<TracePersistenceOptions>();
            var dataPath = ResolveDataPath(sp);
            var dbPath = string.IsNullOrWhiteSpace(opts.DatabasePath)
                ? Path.Combine(dataPath, "system", "search_traces.db")
                : opts.DatabasePath;
            return new SqliteTraceStorageAdapter(dbPath);
        });

        services.AddSingleton<TracePersistenceWorker>(sp =>
        {
            var opts = sp.GetRequiredService<TracePersistenceOptions>();
            var dataPath = ResolveDataPath(sp);
            ITraceStorageAdapter? fallback = null;
            if (string.Equals(opts.FallbackAdapter, "JsonlFile", StringComparison.OrdinalIgnoreCase))
            {
                var fbDir = string.IsNullOrWhiteSpace(opts.FallbackDirectory)
                    ? Path.Combine(dataPath, "system", "trace-fallback")
                    : opts.FallbackDirectory;
                fallback = new JsonlFileTraceStorageAdapter(fbDir);
            }

            return new TracePersistenceWorker(
                opts,
                sp.GetRequiredService<TracePersistenceStateMachine>(),
                sp.GetRequiredService<ITraceSamplingStrategy>(),
                sp.GetRequiredService<ITraceSanitizationStrategy>(),
                sp.GetRequiredService<ITraceStorageAdapter>(),
                sp.GetRequiredService<ITraceRetentionStrategy>(),
                fallback,
                sp.GetService<ILogger<TracePersistenceWorker>>());
        });

        services.AddSingleton<ITraceRecorder>(sp => sp.GetRequiredService<TracePersistenceWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<TracePersistenceWorker>());

        return services;
    }

    private static string ResolveDataPath(IServiceProvider sp)
    {
        var cfgMgr = sp.GetService<ConfigManager>();
        var cfg = cfgMgr?.Load();
        return string.IsNullOrWhiteSpace(cfg?.DataPath) ? "data" : cfg.DataPath;
    }

    private static void ApplyConfiguration(TracePersistenceOptions opts, IConfigurationSection s)
    {
        if (bool.TryParse(s["Enabled"], out var enabled)) opts.Enabled = enabled;
        if (!string.IsNullOrWhiteSpace(s["Adapter"])) opts.Adapter = s["Adapter"]!;
        if (s["FallbackAdapter"] != null) opts.FallbackAdapter = s["FallbackAdapter"];
        if (!string.IsNullOrWhiteSpace(s["DatabasePath"])) opts.DatabasePath = s["DatabasePath"];
        if (!string.IsNullOrWhiteSpace(s["FallbackDirectory"])) opts.FallbackDirectory = s["FallbackDirectory"];
        if (int.TryParse(s["QueueCapacity"], out var qc)) opts.QueueCapacity = qc;
        if (int.TryParse(s["BatchSize"], out var bs)) opts.BatchSize = bs;
        if (int.TryParse(s["FlushIntervalMs"], out var fi)) opts.FlushIntervalMs = fi;
        if (int.TryParse(s["DrainTimeoutMs"], out var dt)) opts.DrainTimeoutMs = dt;

        var sampling = s.GetSection("Sampling");
        if (long.TryParse(sampling["SlowThresholdMs"], out var slow)) opts.Sampling.SlowThresholdMs = slow;
        if (double.TryParse(sampling["NormalSampleRate"], out var rate)) opts.Sampling.NormalSampleRate = rate;
        if (bool.TryParse(sampling["AlwaysCaptureErrors"], out var ce)) opts.Sampling.AlwaysCaptureErrors = ce;
        if (bool.TryParse(sampling["AlwaysCaptureDegraded"], out var cd)) opts.Sampling.AlwaysCaptureDegraded = cd;
        if (bool.TryParse(sampling["AlwaysCaptureColdStart"], out var cc)) opts.Sampling.AlwaysCaptureColdStart = cc;

        var san = s.GetSection("Sanitization");
        if (Enum.TryParse<QueryStorageMode>(san["QueryStorageMode"], true, out var qm)) opts.Sanitization.QueryStorageMode = qm;
        if (int.TryParse(san["MaxSpans"], out var ms)) opts.Sanitization.MaxSpans = ms;
        if (int.TryParse(san["MaxDetailLength"], out var md)) opts.Sanitization.MaxDetailLength = md;
        if (int.TryParse(san["GzipThresholdBytes"], out var gz)) opts.Sanitization.GzipThresholdBytes = gz;

        var ret = s.GetSection("Retention");
        if (int.TryParse(ret["RetentionDays"], out var rd)) opts.Retention.RetentionDays = rd;
        if (int.TryParse(ret["MaxDatabaseSizeMb"], out var mb)) opts.Retention.MaxDatabaseSizeMb = mb;
        if (int.TryParse(ret["PurgeBatchSize"], out var pb)) opts.Retention.PurgeBatchSize = pb;
        if (int.TryParse(ret["CleanupIntervalMinutes"], out var ci)) opts.Retention.CleanupIntervalMinutes = ci;
    }
}
