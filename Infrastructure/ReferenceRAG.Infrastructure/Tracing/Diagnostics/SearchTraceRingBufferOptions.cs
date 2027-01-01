using ReferenceRAG.Core.Tracing.Persistence;

namespace ReferenceRAG.Core.Tracing.Diagnostics;

/// <summary>
/// 检索链路 L1 内存环形缓冲与诊断聚合配置（绑定 appsettings.json 的 SearchTraceDiagnostics 节点）。
/// </summary>
public sealed class SearchTraceRingBufferOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>固定槽位容量，强制向上取整为 2 的幂，硬边界 [64, 4096]。</summary>
    public int Capacity { get; set; } = 1024;

    /// <summary>慢查询判定阈值（毫秒）。</summary>
    public long SlowQueryThresholdMs { get; set; } = 300;

    /// <summary>查询文本脱敏模式，复用持久化子系统枚举。</summary>
    public QueryStorageMode QueryStorageMode { get; set; } = QueryStorageMode.Masked;

    public int MaxQueryPreviewLength { get; set; } = 64;
    public int MaxSpansPerRecord { get; set; } = 64;
    public int MaxDetailLength { get; set; } = 256;
    public int MaxAttributesPerSpan { get; set; } = 12;

    /// <summary>仅保留 Top-K 命中的 ID 与 ScoreTrace 摘要，严禁存储正文 Excerpt。</summary>
    public int MaxHitTracesPerRecord { get; set; } = 20;

    /// <summary>是否启用慢查询/降级记录的本地 JSONL 滚动持久化（单元测试可关闭以隔离磁盘状态）。</summary>
    public bool EnablePersistence { get; set; } = true;
}
