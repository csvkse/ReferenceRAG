using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Services;

namespace ReferenceRAG.Core.Features.Feedback;

public sealed class HitHistoryPersistenceWorker : BackgroundService, IHitHistoryRecorder
{
    public static IHitHistoryRecorder? AmbientRecorder { get; private set; }
    public static IFeedbackCacheAdapter? AmbientCache { get; private set; }

    private readonly IFeedbackStorageAdapter _storage;
    private readonly IFeedbackCacheAdapter _cache;
    private readonly ILogger<HitHistoryPersistenceWorker>? _logger;
    private readonly Channel<SearchHitLog> _channel;

    public HitHistoryPersistenceWorker(
        IFeedbackStorageAdapter storage,
        IFeedbackCacheAdapter cache,
        ILogger<HitHistoryPersistenceWorker>? logger = null)
    {
        _storage = storage;
        _cache = cache;
        _logger = logger;
        _channel = Channel.CreateBounded<SearchHitLog>(new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        AmbientRecorder = this;
        AmbientCache = cache;
    }

    public bool TryRecordHits(IReadOnlyList<SearchHitLog> hits)
    {
        if (hits == null || hits.Count == 0) return false;
        bool any = false;
        int limit = Math.Min(hits.Count, 10);
        for (int i = 0; i < limit; i++)
        {
            if (_channel.Writer.TryWrite(hits[i])) any = true;
        }
        return any;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _storage.InitializeAsync(stoppingToken);
            var aggs = await _storage.LoadActiveAggregatesAsync(stoppingToken);
            _cache.ReplaceAll(aggs);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Feedback] 初始化失败（不影响主检索链路）");
            return;
        }

        var batch = new List<SearchHitLog>(64);
        var lastCleanup = DateTimeOffset.UtcNow;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                batch.Clear();
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                delayCts.CancelAfter(500);

                try
                {
                    if (await _channel.Reader.WaitToReadAsync(delayCts.Token))
                    {
                        while (batch.Count < 64 && _channel.Reader.TryRead(out var item))
                            batch.Add(item);
                    }
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }

                if (batch.Count > 0)
                {
                    try { await _storage.WriteHitLogsBatchAsync(batch, stoppingToken); }
                    catch (Exception ex) { _logger?.LogDebug(ex, "[Feedback] 命中日志微批写入失败"); }
                }

                if (DateTimeOffset.UtcNow - lastCleanup >= TimeSpan.FromMinutes(30))
                {
                    lastCleanup = DateTimeOffset.UtcNow;
                    try
                    {
                        await _storage.PurgeExpiredHitLogsAsync(DateTimeOffset.UtcNow.AddDays(-14), 500, stoppingToken);
                        await _storage.TryCheckpointAsync(stoppingToken);
                    }
                    catch { }
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}

public static class FeedbackExtensions
{
    public static IServiceCollection AddSearchFeedbackAndHitHistory(this IServiceCollection services)
    {
        services.AddSingleton<IFeedbackCacheAdapter, InMemoryFeedbackCacheAdapter>();
        services.AddSingleton<IFeedbackScoringStrategy, BoundedTanhBoostStrategy>();
        services.AddSingleton<IFeedbackStorageAdapter>(sp =>
        {
            var cfg = sp.GetService<ConfigManager>()?.Load();
            var dataPath = string.IsNullOrWhiteSpace(cfg?.DataPath) ? "data" : cfg.DataPath;
            return new SqliteFeedbackStorageAdapter(Path.Combine(dataPath, "system", "search_feedback.db"));
        });
        services.AddSingleton<HitHistoryPersistenceWorker>();
        services.AddSingleton<IHitHistoryRecorder>(sp => sp.GetRequiredService<HitHistoryPersistenceWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<HitHistoryPersistenceWorker>());
        return services;
    }
}
