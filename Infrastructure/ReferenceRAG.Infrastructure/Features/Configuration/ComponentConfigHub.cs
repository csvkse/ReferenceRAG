using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReferenceRAG.Core.Features.Configuration.Options;
using ReferenceRAG.Core.Features.KnowledgeBase.Storage;

namespace ReferenceRAG.Core.Features.Configuration;

/// <summary>
/// 组件元数据与配置中心默认实现（基于 catalog.db 的 component_configs 表）
/// 内置短期内存镜像缓存（写穿失效），避免热路径高频请求反复命中 SQLite。
/// </summary>
public sealed class ComponentConfigHub : IComponentConfigHub
{
    private readonly ICatalogStore _catalogStore;
    private readonly ILogger<ComponentConfigHub>? _logger;
    private readonly ConcurrentDictionary<string, CachedRawConfig> _rawCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private sealed record CachedRawConfig(string? RawJson, DateTime ExpiresAtUtc);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public ComponentConfigHub(ICatalogStore catalogStore, ILogger<ComponentConfigHub>? logger = null)
    {
        _catalogStore = catalogStore ?? throw new ArgumentNullException(nameof(catalogStore));
        _logger = logger;
    }

    public async Task<T> GetOptionsAsync<T>(string componentKey, CancellationToken ct = default) where T : class, new()
    {
        // 每次从原始 JSON 反序列化，确保调用方拿到的对象实例完全隔离，修改字段不会污染缓存。
        var rawJson = await GetRawJsonAsync(componentKey, ct);
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new T();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<T>(rawJson, JsonOpts);
            return parsed ?? new T();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[ComponentConfigHub] 反序列化组件配置失败: {Key}, 返回默认配置", componentKey);
            return new T();
        }
    }

    public async Task SaveOptionsAsync<T>(string componentKey, T options, CancellationToken ct = default) where T : class
    {
        var json = JsonSerializer.Serialize(options, JsonOpts);
        await SaveRawJsonAsync(componentKey, json, ct);
        _logger?.LogInformation("[ComponentConfigHub] 成功保存组件配置: {Key}", componentKey);
    }

    public async Task<string?> GetRawJsonAsync(string componentKey, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (_rawCache.TryGetValue(componentKey, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached.RawJson;
        }

        var rawJson = await _catalogStore.GetComponentConfigAsync(componentKey, ct);
        _rawCache[componentKey] = new CachedRawConfig(rawJson, now.Add(CacheTtl));
        return rawJson;
    }

    public async Task SaveRawJsonAsync(string componentKey, string json, CancellationToken ct = default)
    {
        await _catalogStore.SaveComponentConfigAsync(componentKey, json, ct);
        _rawCache[componentKey] = new CachedRawConfig(json, DateTime.UtcNow.Add(CacheTtl));
    }

    public Task<IReadOnlyDictionary<string, string>> ListRawConfigsAsync(CancellationToken ct = default)
        => _catalogStore.GetAllComponentConfigsAsync(ct);

    public async Task<bool> ResetToDefaultAsync(string componentKey, CancellationToken ct = default)
    {
        var removed = await _catalogStore.DeleteComponentConfigAsync(componentKey, ct);
        _rawCache.TryRemove(componentKey, out _);
        return removed;
    }
}
