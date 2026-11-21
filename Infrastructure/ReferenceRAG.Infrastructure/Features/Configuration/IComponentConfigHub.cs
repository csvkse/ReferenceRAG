using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ReferenceRAG.Core.Features.Configuration;

/// <summary>
/// 组件元数据与下沉配置中心接口（从全局 appsettings 彻底解耦，下沉至 catalog.db 独立持久化）
/// </summary>
public interface IComponentConfigHub
{
    /// <summary>
    /// 获取指定组件的强类型配置（若数据库未配置则返回具有安全默认值的实例）
    /// </summary>
    Task<T> GetOptionsAsync<T>(string componentKey, CancellationToken ct = default) where T : class, new();

    /// <summary>
    /// 保存或更新指定组件的强类型配置
    /// </summary>
    Task SaveOptionsAsync<T>(string componentKey, T options, CancellationToken ct = default) where T : class;

    /// <summary>
    /// 获取指定组件的原始 JSON 字符串
    /// </summary>
    Task<string?> GetRawJsonAsync(string componentKey, CancellationToken ct = default);

    /// <summary>
    /// 直接保存原始 JSON 配置
    /// </summary>
    Task SaveRawJsonAsync(string componentKey, string json, CancellationToken ct = default);

    /// <summary>
    /// 列出所有组件的原始配置字典
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> ListRawConfigsAsync(CancellationToken ct = default);

    /// <summary>
    /// 重置指定组件配置至默认值（从数据库删除自定项）
    /// </summary>
    Task<bool> ResetToDefaultAsync(string componentKey, CancellationToken ct = default);
}
