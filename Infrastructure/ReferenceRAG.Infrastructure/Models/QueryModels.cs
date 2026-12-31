namespace ReferenceRAG.Core.Models;

/// <summary>
/// AI 查询请求
/// </summary>
public class AIQueryRequest
{
    /// <summary>
    /// 查询文本
    /// </summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>
    /// 查询模式
    /// </summary>
    public QueryMode Mode { get; set; } = QueryMode.Standard;

    /// <summary>
    /// 返回结果数量
    /// </summary>
    public int TopK { get; set; } = 10;

    /// <summary>
    /// 上下文窗口大小
    /// </summary>
    public int ContextWindow { get; set; } = 1;

    /// <summary>
    /// 最大 token 数
    /// </summary>
    public int MaxTokens { get; set; } = 3000;

    /// <summary>
    /// 限定搜索的源（空=全部）
    /// </summary>
    public List<string>? Sources { get; set; }

    /// <summary>
    /// 限定搜索的知识库 ID 列表（空=自动检索全部已启用的知识库）
    /// </summary>
    public List<string>? KnowledgeBaseIds { get; set; }

    /// <summary>
    /// 过滤条件
    /// </summary>
    public SearchFilter? Filters { get; set; }

    /// <summary>起始日期（含，支持 YYYY-MM-DD 或 ISO-8601 UTC/带偏移时间戳）</summary>
    public string? DateFrom { get; set; }

    /// <summary>截止日期（含，纯日期自动展开至当日 23:59:59.999Z）</summary>
    public string? DateTo { get; set; }

    /// <summary>文档分类过滤（精确匹配，忽略大小写）</summary>
    public string? Category { get; set; }

    /// <summary>文档来源 ID 过滤（精确匹配，忽略大小写）</summary>
    public string? SourceId { get; set; }

    /// <summary>
    /// 选项
    /// </summary>
    public QueryOptions? Options { get; set; }

    /// <summary>
    /// BM25 K1 参数（仅混合搜索模式有效）
    /// </summary>
    public float K1 { get; set; } = 1.5f;

    /// <summary>
    /// BM25 B 参数（仅混合搜索模式有效）
    /// </summary>
    public float B { get; set; } = 0.75f;

    /// <summary>
    /// 是否启用重排（覆盖配置）
    /// null: 使用配置文件的 Rerank.Enabled
    /// true: 强制启用重排
    /// false: 强制禁用重排
    /// </summary>
    public bool? EnableRerank { get; set; } = false;

    /// <summary>
    /// 重排后返回数量（覆盖配置）
    /// null: 使用配置文件的 Rerank.TopN
    /// </summary>
    public int? RerankTopN { get; set; }

    /// <summary>
    /// Agent 精简模式：省略 Prompt 和 Chunks[*].Content（约减少 60% 响应体积）。
    /// 适合 Agent 直接使用 context 字段时使用。
    /// </summary>
    public bool Slim { get; set; } = false;

    /// <summary>
    /// 上下文与 Prompt 格式化策略（Standard / Obsidian / StructuredXml / Compact）
    /// </summary>
    public ContextFormat ContextFormat { get; set; } = ContextFormat.Standard;

    /// <summary>
    /// 是否在装配上下文时自动合并同文件的连续相邻分块（默认启用）
    /// </summary>
    public bool MergeAdjacentChunks { get; set; } = true;
}

/// <summary>
/// 上下文格式化策略枚举
/// </summary>
public enum ContextFormat
{
    /// <summary>标准 Markdown：包含编号、文件名、路径、行号与章节元数据，兼顾人类与 LLM 阅读</summary>
    Standard = 0,
    /// <summary>Obsidian 增强：侧重双链与笔记跳转，格式友好</summary>
    Obsidian = 1,
    /// <summary>结构化 XML：专为 Agent 规划与严格工具抽取定制</summary>
    StructuredXml = 2,
    /// <summary>紧凑极简：去除冗余标签，适用于窄上下文预算</summary>
    Compact = 3
}

/// <summary>
/// AI 查询响应
/// </summary>
public class AIQueryResponse
{
    /// <summary>
    /// 原始查询
    /// </summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>
    /// 查询模式
    /// </summary>
    public QueryMode Mode { get; set; }

    /// <summary>
    /// 组装好的上下文
    /// </summary>
    public string Context { get; set; } = string.Empty;

    /// <summary>
    /// 生成的 Prompt
    /// </summary>
    public string Prompt { get; set; } = string.Empty;

    /// <summary>
    /// 匹配的分段列表
    /// </summary>
    public List<ChunkResult> Chunks { get; set; } = new();

    /// <summary>
    /// 相关文件列表
    /// </summary>
    public List<FileSummary> Files { get; set; } = new();

    /// <summary>
    /// 统计信息
    /// </summary>
    public SearchStats Stats { get; set; } = new();

    /// <summary>
    /// 是否有更多结果
    /// </summary>
    public bool HasMore { get; set; }

    /// <summary>
    /// 建议
    /// </summary>
    public string? Suggestion { get; set; }

    /// <summary>
    /// 是否执行了重排
    /// </summary>
    public bool RerankApplied { get; set; }

    /// <summary>
    /// 重排统计详情
    /// </summary>
    public RerankStats? RerankStats { get; set; }
}

/// <summary>
/// 分段结果
/// </summary>
public class ChunkResult
{
    public string RefId { get; set; } = string.Empty;
    public string FileId { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string? Source { get; set; }
    public string? Title { get; set; }
    public string Content { get; set; } = string.Empty;
    public float Score { get; set; }
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public string? HeadingPath { get; set; }
    public string ObsidianLink { get; set; } = string.Empty;

    /// <summary>
    /// 统一资源定位标识（如 file:///... 或 manual://...）
    /// </summary>
    public string? Locator { get; set; }

    /// <summary>
    /// 行号区间简写（如 L10-L45 或 L10），若无有效行号则为 null
    /// </summary>
    public string? LineRange => (StartLine > 0 && EndLine >= StartLine)
        ? (StartLine == EndLine ? $"L{StartLine}" : $"L{StartLine}-L{EndLine}")
        : null;

    /// <summary>
    /// BM25 分数（混合搜索模式有效）
    /// </summary>
    public float? BM25Score { get; set; }

    /// <summary>
    /// Embedding 分数（混合搜索模式有效）
    /// </summary>
    public float? EmbeddingScore { get; set; }

    /// <summary>
    /// 重排分数（启用重排时有效）
    /// </summary>
    public double? RerankScore { get; set; }
}

/// <summary>
/// 文件摘要
/// </summary>
public class FileSummary
{
    public string Id { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? Title { get; set; }
    public int ChunkCount { get; set; }
}

/// <summary>
/// 搜索统计
/// </summary>
public class SearchStats
{
    public int TotalMatches { get; set; }
    public long DurationMs { get; set; }
    public int EstimatedTokens { get; set; }
    /// <summary>各阶段耗时明细（由 SearchTraceAttribute 自动填充）</summary>
    public SearchPhaseStats? Phases { get; set; }
    /// <summary>搜索流水线状态机与模型遥测信息</summary>
    public SearchPipelineTelemetry? PipelineTelemetry { get; set; }
    /// <summary>全链路请求耗时链（Span 树 + 归因摘要）；未开启耗时链时为 null</summary>
    public ReferenceRAG.Core.Tracing.TimingChain? TimingChain { get; set; }
    public bool IsDegraded { get; set; } = false;
    public string? DegradeReason { get; set; }
    public bool IsEarlyPruned { get; set; } = false;
}

/// <summary>
/// 搜索执行流水线状态机遥测信息
/// </summary>
public class SearchPipelineTelemetry
{
    public string StrategyName { get; set; } = string.Empty;
    public ModelExecutionInfo? EmbeddingModel { get; set; }
    public ModelExecutionInfo? RerankModel { get; set; }
    public List<SearchPipelineStepTelemetry> Steps { get; set; } = new();
}

/// <summary>
/// 搜索执行所依赖的模型信息
/// </summary>
public class ModelExecutionInfo
{
    public string ModelName { get; set; } = string.Empty;
    public string? Variant { get; set; }
    public string Format { get; set; } = string.Empty;
    public string Device { get; set; } = string.Empty;
    public bool IsGpu { get; set; }
    public string State { get; set; } = string.Empty;
}

/// <summary>
/// 搜索状态机单阶段执行步骤遥测
/// </summary>
public class SearchPipelineStepTelemetry
{
    public string Phase { get; set; } = string.Empty;
    public string PhaseName { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int InputCandidates { get; set; }
    public int OutputCandidates { get; set; }
    public string? Details { get; set; }
}

/// <summary>
/// 搜索各阶段耗时（毫秒），null 表示该阶段未执行
/// </summary>
public class SearchPhaseStats
{
    /// <summary>模型加载/冷启动就绪耗时（若已在内存常驻则为 0）</summary>
    public long ModelLoadMs { get; set; }
    /// <summary>ONNX / GGUF Embedding 向量推理</summary>
    public long EmbedMs { get; set; }
    /// <summary>BM25 关键词召回</summary>
    public long Bm25Ms { get; set; }
    /// <summary>标题图搜索（TryTitleFirstSearch）</summary>
    public long TitleMs { get; set; }
    /// <summary>纯向量相似检索（ExecuteStandardSearch 或混合中的向量召回）</summary>
    public long VectorMs { get; set; }
    /// <summary>混合搜索融合与排序（HybridSearchService）</summary>
    public long HybridMs { get; set; }
    /// <summary>图扩展（ExpandWithGraph）</summary>
    public long GraphMs { get; set; }
    /// <summary>Cross-Encoder 重排（RerankService）</summary>
    public long RerankMs { get; set; }
    /// <summary>词法倒排索引构建/补齐（冷启动的一次性成本，正常查询应为 0）</summary>
    public long LexicalIndexMs { get; set; }
    /// <summary>锁等待 / 排队耗时（包含在上述各阶段内，单独标注便于归因）</summary>
    public long LockWaitMs { get; set; }
    /// <summary>磁盘 / 数据库 IO 总耗时</summary>
    public long IoMs { get; set; }
    /// <summary>未能归因到任何子阶段的"孤儿时间"</summary>
    public long UnattributedMs { get; set; }
}

/// <summary>
/// 重排统计
/// </summary>
public class RerankStats
{
    /// <summary>
    /// 召回候选数
    /// </summary>
    public int CandidatesCount { get; set; }

    /// <summary>
    /// 重排耗时（毫秒）
    /// </summary>
    public long RerankDurationMs { get; set; }

    /// <summary>
    /// 使用的重排模型
    /// </summary>
    public string ModelName { get; set; } = string.Empty;

    /// <summary>
    /// 平均重排分数
    /// </summary>
    public double AverageScore { get; set; }
}

/// <summary>
/// 搜索过滤条件
/// </summary>
public class SearchFilter
{
    public List<string>? Tags { get; set; }
    public List<string>? Folders { get; set; }
    public DateRange? DateRange { get; set; }
    public string? Category { get; set; }
    public string? SourceId { get; set; }
}

/// <summary>
/// 日期范围
/// </summary>
public class DateRange
{
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
}

/// <summary>
/// 查询选项
/// </summary>
public class QueryOptions
{
    public bool IncludeRecent { get; set; } = true;
    public bool DebiasPopularity { get; set; } = true;
}

/// <summary>
/// 深入查询请求
/// </summary>
public class DrillDownRequest
{
    public string Query { get; set; } = string.Empty;
    public List<string> RefIds { get; set; } = new();
    public int ExpandContext { get; set; } = 2;
    public QueryMode? Mode { get; set; }
    public List<string>? Sources { get; set; }

    /// <summary>
    /// 限定搜索的知识库 ID 列表（空=自动检索全部已启用的知识库）
    /// </summary>
    public List<string>? KnowledgeBaseIds { get; set; }
}

/// <summary>
/// 深入查询响应
/// </summary>
public class DrillDownResponse
{
    public List<ChunkResult> ExpandedChunks { get; set; } = new();
    public string FullContext { get; set; } = string.Empty;
}

/// <summary>
/// 路径查询响应
/// </summary>
public class PathsResponse
{
    /// <summary>
    /// 源列表
    /// </summary>
    public List<SourcePathInfo> Sources { get; set; } = new();
}

/// <summary>
/// 源路径信息
/// </summary>
public class SourcePathInfo
{
    /// <summary>
    /// 源名称
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// 源根路径
    /// </summary>
    public string RootPath { get; set; } = "";

    /// <summary>
    /// 该源下的文件夹路径列表
    /// </summary>
    public List<string> Folders { get; set; } = new();
}

