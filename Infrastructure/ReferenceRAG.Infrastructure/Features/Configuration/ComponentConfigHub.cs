using System;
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
/// </summary>
public sealed class ComponentConfigHub : IComponentConfigHub
{
    private readonly ICatalogStore _catalogStore;
    private readonly ILogger<ComponentConfigHub>? _logger;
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
        var rawJson = await _catalogStore.GetComponentConfigAsync(componentKey, ct);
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
        await _catalogStore.SaveComponentConfigAsync(componentKey, json, ct);
        _logger?.LogInformation("[ComponentConfigHub] 成功保存组件配置: {Key}", componentKey);
    }

    public Task<string?> GetRawJsonAsync(string componentKey, CancellationToken ct = default)
        => _catalogStore.GetComponentConfigAsync(componentKey, ct);

    public Task SaveRawJsonAsync(string componentKey, string json, CancellationToken ct = default)
        => _catalogStore.SaveComponentConfigAsync(componentKey, json, ct);

    public Task<IReadOnlyDictionary<string, string>> ListRawConfigsAsync(CancellationToken ct = default)
        => _catalogStore.GetAllComponentConfigsAsync(ct);

    public Task<bool> ResetToDefaultAsync(string componentKey, CancellationToken ct = default)
        => _catalogStore.DeleteComponentConfigAsync(componentKey, ct);
}
