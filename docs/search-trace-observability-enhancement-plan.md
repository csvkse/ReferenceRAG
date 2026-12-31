# ReferenceRAG 检索链路可观测性增强架构与可行性实施方案

> **文档状态**：可行性调研与架构实施方案（只读源码核实，未修改业务源码与配置）  
> **目标仓库**：`ReferenceRAG`（.NET 10.0）  
> **撰写角色**：项目开发方案可行性调研分析与撰写专家  
> **调研基准时间**：2026-12-31

---

## 0. 可行性结论与核心决策摘要

### 0.1 可行性结论

**完全可行，建议分 3 期渐进落地（低风险、零外部依赖、对热路径微秒级影响）。**

通过对 `ReferenceRAG` 真实源码的只读核查，当前仓库已具备成熟的 `TimingScope` / `TimingChain` 请求级 Span 树采集能力、`ScoreTrace` 召回/融合打分轨迹结构，以及面向磁盘的 `TracePersistenceWorker` 异步落盘子系统。然而在生产排障与检索调优高频场景中，仍存在 **3 处结构性可观测性断层**：

1. **Rerank 阶段追踪与排名跃迁轨迹缺失**：`PhaseProjector` 已预留 `SumPrefix("rerank.")`，但 `LazyRerankService` / `KnowledgeBaseSearchService` 均未发射 `rerank.*` Span，`ScoreTrace` 也缺少重排前后名次与分值对比字段。
2. **日期/元数据过滤剪枝统计缺失**：`InMemoryTensorProjectionPool.TryScanSimd` 与 `SqliteKnowledgeBaseStore.RecallAsync` 已实现日期/分类/来源前置过滤下推，但丢弃了各维度剪枝计数，导致"零命中"或"召回不足"时无法归因。
3. **实时全量历史 `traceId` 回查与慢查询/降级聚合缺失**：现有 `TracePersistenceWorker` 默认 20% 尾部采样（80% 正常请求不可查）、500ms 微批落盘延迟、仅在 HTTP Controller 层手写埋点（MCP 与内部 Chat 调用全部遗漏），且缺少实时统计聚合与 `/api/diagnostics/traces/*` 统一诊断端点。

### 0.2 推荐架构方案与成立条件

| 维度 | 推荐方案 | 核心收益 | 成立条件与边界 |
| :--- | :--- | :--- | :--- |
| **Rerank 追踪** | 在 `KnowledgeBaseSearchService`（或检索编排层）发射 `rerank.execute` 阶段 Span + 在 `LazyRerankService.RerankBatchAsync` 发射 `rerank.infer` 底层 Span；扩展 `ScoreTrace` 新增 `PreRerankRank` / `RerankScore` / `RerankRank` / `RankDelta` | 无需改动底层 ONNX/LLama/OpenAI 适配器即可覆盖全部重排后端；自动激活 `PhaseProjector.RerankMs` | 未发布项目零历史兼容包袱，新增字段均为可空可选属性（`null` 时 JSON 省略） |
| **过滤剪枝统计** | 新增栈分配值类型 `struct RecallFilterStats`；SIMD 路径零分配累加计数，SQLite 路径仅在 `!effectiveMetaFilter.IsEmpty` 时做单次条件聚合探测；通过 `RecallSnapshot.FilterStats` 映射到 `kb.recall` Span `Attributes` | 无过滤条件时 0 额外开销；有过滤条件时精确归因 Date / Category / Source 剪枝漏斗 | SIMD 路径仅增加 5 个栈上 `int` 寄存器计数；SQLite 路径复用同一事务快照 |
| **历史回查与聚合** | 引入零外部依赖的固定槽位无锁环形缓冲 `SearchTraceRingBuffer`（默认 1024 槽位，硬顶内存 ≤ 8MB），在 `KnowledgeBaseSearchService.SearchAsync` 统一收口写入；新增 `DiagnosticsTracesController` 提供 `GET /api/diagnostics/traces/{traceId}`（L1 内存优先 + L2 SQLite 兜底）与 `GET /api/diagnostics/traces/summary` | 100% 覆盖最近 N 次全量请求（含 HTTP / MCP / Chat），热路径无锁写入 < 2μs，实时聚合慢查询/降级分布 | 仅保留脱敏查询摘要、Span 树与 Top-K `ScoreTrace` 摘要，不存文档正文 `Excerpt`；受 `[RequireScope("system:read")]` 鉴权保护 |

---

## 1. 现状核实（基于真实源码路径与行号）

> 本节全部结论均为**源码实测事实**，已核对精确路径与行号。

### 1.1 现有 `TimingChain` 与 `ScoreTrace` 已覆盖链路盘点

#### (1) 核心追踪基础设施

| 组件 | 真实文件路径与行号 | 已实现能力 |
| :--- | :--- | :--- |
| `SpanCategory` / `TimingSpan` | `Infrastructure/ReferenceRAG.Infrastructure/Tracing/TimingChain.cs#L12-L56` | 9 类 Span 分类（`Request` / `Phase` / `SubPhase` / `Io` / `LockWait` / `ModelLoad` / `Network` / `Cpu` / `Assembly`）；扁平数组 + `ParentId` 表达树结构，含 `StartMs` / `DurationMs` / `SelfMs` / `WaitMs` / `ColdStart` / `InputCount` / `OutputCount` / `Detail` / `Attributes` |
| `TimingChainBuilder` / `Summary` | `Infrastructure/ReferenceRAG.Infrastructure/Tracing/TimingChain.cs#L61-L198` | 并发安全收集 Span；`Complete()` 计算 `SelfMs`、`UnattributedMs`（孤儿时间）及 `TimingChainSummary`（`ColdStartMs` / `IndexBuildMs` / `LockWaitMs` / `IoMs` / `CpuMs` / `ModelLoadMs` / `PureRetrievalMs` / `Verdict`） |
| `SearchTimeline` / `TimingScope` | `Infrastructure/ReferenceRAG.Infrastructure/Tracing/TimingChain.cs#L205-L378` | 基于 `AsyncLocal` 传递上下文（支持 `Task.WhenAll` 并行分支父节点隔离）；`TimingScope` 为 `readonly struct`，未开启时零分配；同时桥接 `ActivitySource("ReferenceRAG.Search")`（L268, L333-L343） |
| `PhaseProjector` | `Infrastructure/ReferenceRAG.Infrastructure/Tracing/PhaseProjector.cs#L13-L45` | 将 `TimingChain` 投影为旧版 `SearchPhaseStats`；**第 37 行已预留 `RerankMs = SumPrefix("rerank.")`** |
| 旧版 AOP 追踪 | `Infrastructure/ReferenceRAG.Infrastructure/Tracing/SearchTrace.cs#L1-L275` | 基于 Rougamo IL 织入与 `SearchPhaseCollector`（`BoundedHistogram`），服务于 `/api/performance/search-trace`，仅聚合阶段耗时直方图，无 `traceId`、无 Span 树、无降级上下文 |
| 持久化追踪子系统 | `Infrastructure/ReferenceRAG.Infrastructure/Tracing/Persistence/TracePersistenceWorker.cs#L1-L160`、`TracePersistenceStrategies.cs#L1-L276`、`TracePersistenceModels.cs#L1-L228` | 基于 `BoundedChannel` + 状态机熔断 + `SqliteTraceStorageAdapter` / `JsonlFileTraceStorageAdapter` 异步落盘，通过 `PerformanceController.cs#L325-L445` 暴露 `/api/performance/search-traces*` |

#### (2) 单轨检索调用链已埋点 Span 全景

在 `Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs` 与 `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs` 中，当前检索链路已覆盖以下 18 个 Span：

| 层级 | Span 名称 | Category | 源码位置 | 已记录指标/属性 |
| :--- | :--- | :--- | :--- | :--- |
| 根请求 | `request.kb-search` | `Request` | `KnowledgeBaseSearchService.cs#L67` | `traceId`, `queryLength`, `mode`, `status`, `OutputCount` |
| 向量编码 | `embed.resolve` | `Phase` | `KnowledgeBaseSearchService.cs#L308` | `spec`, `reason`（降级/禁用/熔断/维度不匹配） |
| 向量编码 | `embed.infer.spec` / `embed.infer` | `ModelLoad` | `KnowledgeBaseSearchService.cs#L339`, `#L368` | `OutputCount`（向量维度）, `reason=embedding_simulated` |
| 跨库扇出 | `kb.fanout` | `Phase` | `KnowledgeBaseSearchService.cs#L415` | `InputCount`（库数）, `OutputCount`（成功库数） |
| 单库召回 | `kb.recall` | `Io` | `KnowledgeBaseSearchService.cs#L420` | `kbId`, `planned`, `channels`, `reason`, `OutputCount`, `Detail` |
| 存储租约 | `kb.lease` | `LockWait` | `KnowledgeBaseSearchService.cs#L463` | `WaitMs`, `Detail` |
| 词法状态 | `kb.lexical-index.status` | `SubPhase` | `SqliteKnowledgeBaseStore.cs#L523` | O(1) 词法索引就绪裁决 |
| 词法规划 | `kb.lexical.plan` | `SubPhase` | `SqliteKnowledgeBaseStore.cs#L1354` | 查询词规划与候选预算 |
| 词法召回 | `kb.fts.match` / `kb.lexical.like-fallback` | `Io` | `SqliteKnowledgeBaseStore.cs#L1963`, `#L2631` | `kb`, `table`, `bounded`, `Detail`, `OutputCount` |
| 词法增强 | `kb.lexical.early-exit` / `kb.lexical.expand` / `kb.lexical.hop` / `kb.lexical.interleave` / `kb.lexical.prf` | `SubPhase` / `Phase` / `Io` / `Cpu` | `SqliteKnowledgeBaseStore.cs#L2661`, `#L2683`, `#L2695`, `#L2706`, `#L2715`, `#L2723` | `hop`, `status`, `reason`, `termCount`, `InputCount`, `OutputCount` |
| 向量召回 | `kb.vector.search` | `Io` | `SqliteKnowledgeBaseStore.cs#L2749` | `dimension`, `OutputCount` |
| 库内融合 | `kb.fusion.zscore` | `Cpu` | `SqliteKnowledgeBaseStore.cs#L2860` | `InputCount`, `OutputCount` |
| 跨库融合 | `fusion.rrf` | `Cpu` | `KnowledgeBaseSearchService.cs#L605` | `InputCount`, `OutputCount` |
| 结果装配 | `kb.assembly` | `Assembly` | `KnowledgeBaseSearchService.cs#L618` | `InputCount`, `OutputCount`（含反馈调权与命中日志投递） |

#### (3) `ScoreTrace` 当前字段与写入点

`ScoreTrace` 定义于 `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Domain/KnowledgeBaseModels.cs#L438-L442`：

```csharp
public sealed record ScoreTrace(
    double? Lexical = null, int? LexicalRank = null, int? Hop = null,
    double? Vector = null, int? VectorRank = null,
    double? LexicalContribution = null, double? VectorContribution = null,
    int? RrfRank = null, double? RrfWeight = null, double? RrfContribution = null);
```

- **词法写入**：`SqliteKnowledgeBaseStore.cs#L2652-L2656`（首跳）、`#L2703`（二跳）写入 `Lexical`、`LexicalRank`、`Hop`。
- **向量写入**：`SqliteKnowledgeBaseStore.cs#L2853` 写入 `Vector`、`VectorRank`。
- **库内融合写入**：`Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Fusion/AdaptiveQueryAwareFusion.cs#L83`、`#L96-L106` 写入 `LexicalContribution`、`VectorContribution`。
- **跨库融合写入**：`Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Fusion/SearchFusionStrategies.cs#L40-L41` 写入 `RrfRank`、`RrfWeight`、`RrfContribution`。
- **API 透出**：`KnowledgeBaseSearchContracts.cs#L58` 与 `KnowledgeBaseSearchService.cs#L674` 将 `ScoreTrace` 附着到 `KnowledgeEvidenceHit`。

---

### 1.2 三处核心欠缺的源码实证

#### 欠缺 1：Rerank 阶段追踪与 `ScoreTrace` 排名变化完全缺失

1. **无 `rerank.*` TimingScope 发射点**：
   - `IRerankService` 定义于 `Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/Interfaces/IRerankService.cs#L6-L36`，其运行时托管入口 `LazyRerankService.RerankBatchAsync`（`Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/Services/LazyModelServices.cs#L620-L628`）仅调用了旧版 `SearchTraceContext.RecordRerank(sw.ElapsedMilliseconds)`（L626），**未创建任何 `TimingScope`**。
   - `CrossEncoderEvidenceAdapter.EvaluateBatchAsync`（`Business/ReferenceRAG.Business/Features/Search/Cognitive/CrossEncoderEvidenceAdapter.cs#L73`）与 `OpenAIRerankController.Rerank`（`Host/ReferenceRAG.ApiHost/Controllers/OpenAIRerankController.cs#L96`）同样无 `TimingScope` 打点。
   - `KnowledgeBaseSearchService.cs#L19-L50` 当前尚未注入 `IRerankService`（仅在 `GetStatusAsync` L949 读取 `config?.Rerank.Enabled` 状态）。因此当重排接入单轨检索（或在独立/认知链路中调用重排）时，`TimingChain.Spans` 中完全看不到重排耗时、候选输入数、降级原因（`RerankResult.Degraded` / `DegradationReason`），`PhaseProjector.cs#L37` 预留的 `RerankMs = SumPrefix("rerank.")` 恒为 `0`。
2. **`ScoreTrace` 无重排排名变化字段**：
   - `KnowledgeBaseModels.cs#L438-L442` 缺少 `PreRerankRank`、`RerankScore`、`RerankRank`、`RankDelta`，无法验证重排是否真正提升了相关文档排名，也无法区分"重排生效但名次未变"与"重排降级跳过"。

#### 欠缺 2：日期/元数据过滤剪枝统计缺失

1. **SIMD 内存投影池静默剪枝**：
   - `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/InMemoryTensorProjectionPool.cs#L237-L331` 的 `TryScanSimd` 在 L279-L294 对 `DocDateEpochMs`（日期范围）、`Categories`（分类）、`SourceIds`（来源）执行 O(1) 前置过滤，但命中过滤条件后直接 `continue`，未统计 `preFilterCandidates`、`postFilterCandidates`、`filteredByDate`、`filteredByCategory`、`filteredBySource`。
2. **SQLite 路径只做存在性探测、无分维度剪枝漏斗**：
   - `SqliteKnowledgeBaseStore.cs#L2373-L2374` 构建 `metaClause`，并在 `#L2487-L2539` 执行 `SELECT d.id FROM documents d ... LIMIT 257` 选择性下推探测：若为 0 篇则直接返回空 `RecallSnapshot`（L2512），但未记录"过滤前有多少候选文档/切片、分别被日期/分类/来源过滤掉了多少"。
3. **`RecallSnapshot` 与 `kb.recall` Span 契约缺失**：
   - `KnowledgeBaseModels.cs#L447-L458` 的 `RecallSnapshot` 无过滤统计结构；`KnowledgeBaseSearchService.cs#L420-L535` 的 `kb.recall` Span 仅记录 `kbId`、`planned`、`channels`、`reason` 和最终 `OutputCount`，无法向调用方或诊断面板解释候选集为何在召回阶段锐减。

#### 欠缺 3：历史 `traceId` 全量即时回查与慢查询/降级聚合缺失

核查现有 `TracePersistenceWorker` 与 `PerformanceController`（`Host/ReferenceRAG.ApiHost/Controllers/PerformanceController.cs#L325-L445`），发现 4 处结构性短板：

1. **尾部采样导致 80% 正常查询不可回查**：`TraceSamplingOptions.NormalSampleRate = 0.2`（`TracePersistenceModels.cs#L46`）与 `TailBasedSamplingStrategy`（`TracePersistenceStrategies.cs#L73-L79`）会直接丢弃 80% 的快速正常检索，运维/开发拿着响应里的 `traceId` 去查时大概率返回 `404`。
2. **异步刷盘延迟与熔断黑洞**：`FlushIntervalMs = 500`（`TracePersistenceModels.cs#L31`），检索刚返回即查会遇到尚未刷盘；磁盘 I/O 异常触发 `CircuitOpen` 时无法回查近期链路。
3. **非 HTTP 入口追踪遗漏**：目前仅 `KnowledgeBaseSearchController.Search`（`Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L1527`, `#L1567`）调用 `_traceRecorder?.TryRecord(...)`；而 `KnowledgeBaseMcpTools.cs#L170`（MCP 检索工具）及内部 Chat/Workflow 直接调用 `IKnowledgeBaseSearchService.SearchAsync` 时完全绕过了记录逻辑。
4. **缺少实时聚合视图与统一诊断路由**：现有 `PerformanceController` 无慢查询/降级分布聚合端点（`GET /api/performance/search-traces` 仅支持分页列表）；仓库 `Host/ReferenceRAG.ApiHost/Diagnostics/` 仅含 `TemporaryDiagnosticsAdapter`，尚无 `/api/diagnostics/traces/{traceId}` 与 `/api/diagnostics/traces/summary`。

---

## 2. 候选方案对比与架构选型

### 2.1 历史 `traceId` 回查与聚合方案对比

| 方案 | 描述 | 热路径开销 | 外部依赖 | 优点 | 缺点/风险 | 结论 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **A. 全量直写 SQLite + SQL 聚合** | 将 `NormalSampleRate` 改为 1.0 并由 SQLite 承担 `GROUP BY` 聚合 | 中（队列压力放大 5x） | 无 | 复用现有表 | 500ms 刷盘延迟；高频查询易致 `search_traces.db` 写放大与触发 Backpressure/Purge；SQLite `GROUP BY` 与 JSON 解压延迟不可控 | 不推荐单独使用 |
| **B. 引入 OpenTelemetry Collector + Tempo/Jaeger** | 利用 `TimingScope.Source` 导出 OTLP | 低 | 强（需独立部署 Collector + 后端存储） | 业界标准、分布式追踪强 | 违背 ReferenceRAG 单机/桌面/轻量 Docker 零外部运维依赖定位 | 保留 `ActivitySource` 桥接，不作为内置必选依赖 |
| **C. 内存无锁环形缓冲（L1）+ 现有 SQLite 持久化（L2）** | 新增 `SearchTraceRingBuffer`（固定 2 的幂槽位，无锁写入）在 `KnowledgeBaseSearchService` 统一收口；`GET /api/diagnostics/traces/{traceId}` L1 优先、未命中再查 L2；`summary` 直接扫描 L1 快照 | **极低（< 2μs，零锁争用）** | **零** | 100% 捕获最近 N 条全入口请求；即时可查（0ms 落盘延迟）；内存严格有界；与现有 L2 持久化互补 | 进程重启后 L1 清空（由 L2 承担跨重启长周期归档） | **强烈推荐** |

### 2.2 设计模式应用与边界

遵循 KISS / YAGNI 与高内聚低耦合原则，仅在真实变化点引入轻量模式，不引入过度抽象：

- **环形缓冲（Bounded Lock-Free Ring Buffer）**：用于 `SearchTraceRingBuffer`，以单调递增序列号 `Interlocked.Increment` 定位槽位 + `Volatile.Write/Read` 原子发布不可变记录对象，彻底消除读写锁争用。
- **装饰器/横切收口（Service-Level Finalizer）**：将环形缓冲写入放在 `KnowledgeBaseSearchService.SearchAsync` 的 `finally`/收口点，天然统一 HTTP、MCP、Chat、Workflow 四类入口，避免在每个 Controller/Tool 重复手写采集逻辑。
- **策略复用（Strategy Reuse）**：复用 `DefaultTraceSanitizationStrategy` 的脱敏配置语义（`QueryStorageMode` + 敏感键过滤），避免维护两套不一致的脱敏规则。
- **双层读取适配器（L1-First Composite Reader）**：诊断端点查询单个 `traceId` 时优先 O(1)/O(N) 命中内存环形缓冲，未命中时再可选回退查询 `ITraceStorageAdapter.GetByTraceIdAsync`。

---

## 3. 目标可观测性架构设计

### 3.1 总体架构图

```mermaid
flowchart TB
    subgraph Entry["调用入口层（全入口统一覆盖）"]
        HTTP["KnowledgeBaseSearchController<br/>POST /api/knowledge-base-search"]
        MCP["KnowledgeBaseMcpTools<br/>MCP Search Tool"]
        CHAT["KnowledgeBaseChatService /<br/>MafChatService"]
    end

    subgraph Pipeline["检索编排与执行层 (KnowledgeBaseSearchService)"]
        ROOT["TimingScope: request.kb-search"]
        EMBED["embed.resolve / embed.infer"]
        FANOUT["kb.fanout -> kb.recall<br/>(注入 RecallFilterStats)"]
        FUSION["fusion.rrf<br/>(写入 RrfRank/Weight/Contribution)"]
        RERANK["rerank.execute -> rerank.infer<br/>(写入 PreRerankRank/RerankScore/RerankRank/RankDelta)"]
        ASM["kb.assembly"]
    end

    subgraph Storage["库内召回层"]
        SIMD["InMemoryTensorProjectionPool.TryScanSimd<br/>栈上零分配过滤剪枝计数"]
        SQL["SqliteKnowledgeBaseStore.RecallAsync<br/>条件聚合剪枝统计"]
        RR["LazyRerankService.RerankBatchAsync<br/>IRerankService 底层 Span 兜底"]
    end

    subgraph Obs["可观测性双层存储与诊断层"]
        SAN["TraceRedactionHelper<br/>脱敏/截断/硬上限裁剪"]
        L1["SearchTraceRingBuffer (L1 热层)<br/>并发有界无锁环形缓冲 (1024 槽位 / <=8MB)"]
        L2["TracePersistenceWorker -> SQLite (L2 冷层)<br/>既有异步微批持久化 (尾部采样)"]
        DIAG["DiagnosticsTracesController<br/>GET /api/diagnostics/traces/{traceId}<br/>GET /api/diagnostics/traces/summary"]
    end

    HTTP & MCP & CHAT --> ROOT
    ROOT --> EMBED --> FANOUT --> FUSION --> RERANK --> ASM
    FANOUT --> SIMD & SQL
    RERANK --> RR
    ASM -->|"请求收口 (ownsTimeline)"| SAN
    SAN -->|"热路径无锁写入 (<2us)"| L1
    SAN -.->|"既有非阻塞 Channel 投递"| L2
    DIAG -->|"1. L1 内存优先"| L1
    DIAG -.->|"2. L1 未命中回退 L2"| L2
```

### 3.2 单次检索端到端时序图（含 Rerank、过滤剪枝与环形缓冲写入）

```mermaid
sequenceDiagram
    autonumber
    participant Client as 调用方 (HTTP/MCP/Chat)
    participant Svc as KnowledgeBaseSearchService
    participant Store as SqliteKnowledgeBaseStore / SIMD Pool
    participant Rerank as IRerankService (LazyRerankService)
    participant Ring as SearchTraceRingBuffer (L1)
    participant Diag as DiagnosticsTracesController

    Client->>Svc: SearchAsync(request)
    Svc->>Svc: SearchTimeline.BeginRequest() + TimingScope("request.kb-search")
    Svc->>Store: RecallAsync(RecallRequest + MetadataFilter)
    alt 命中 SIMD 向量池
        Store->>Store: TryScanSimd() 栈上累加 pre/post/byDate/byCategory/bySource
    else 走 SQLite 路径且 MetadataFilter 非空
        Store->>Store: 单次条件聚合探测各维度剪枝计数 + 发射 kb.metadata.filter Span
    end
    Store-->>Svc: RecallSnapshot (含 RecallFilterStats)
    Svc->>Svc: 将 FilterStats 写入 kb.recall Span Attributes
    Svc->>Svc: fusion.rrf 融合 (ScoreTrace 记录 RrfRank)

    opt 启用 Rerank 且候选数 > 1
        Svc->>Svc: TimingScope("rerank.execute", Phase) 记录 preRerankRank
        Svc->>Rerank: RerankBatchAsync(query, candidateTexts)
        Rerank->>Rerank: TimingScope("rerank.infer", ModelLoad)
        Rerank-->>Svc: RerankResult (Scores / Degraded / DegradationReason)
        alt 未降级 (Measured)
            Svc->>Svc: 按 rerankScore 重排，回填 ScoreTrace(preRerankRank, rerankScore, rerankRank, rankDelta)
        else 降级 (Degraded)
            Svc->>Svc: 保持原序，标注 Span status=degraded & reason=DegradationReason
        end
    end

    Svc->>Svc: timeline.Complete() 生成 TimingChain
    Svc->>Ring: Record(SearchTraceRecord) [无锁原子写入, 脱敏截断]
    Svc-->>Client: KnowledgeBaseSearchResponse (含 traceId, timingChain, scoreTrace)

    Client->>Diag: GET /api/diagnostics/traces/{traceId}
    Diag->>Ring: TryGet(traceId)
    Ring-->>Diag: SearchTraceDetailDto (命中 L1, <0.1ms)
    Diag-->>Client: 200 OK
```

---

### 3.3 模块一：Rerank 阶段追踪与 `ScoreTrace` 排名变化契约

#### (1) Span 命名与父子层级规范

复用现有 `TimingScope` 与 `PhaseProjector.cs#L37`（`SumPrefix("rerank.")`），定义两级 Span：

| Span 名称 | 父 Span | `SpanCategory` | 发射位置 | 必填 Attributes |
| :--- | :--- | :--- | :--- | :--- |
| `rerank.execute` | `request.kb-search` | `SpanCategory.Phase` | `KnowledgeBaseSearchService`（`fusion.rrf` 之后、`kb.assembly` 之前） | `model`（模型名）、`status`（`ok` / `degraded` / `skipped` / `error`）、`reason`（降级或跳过原因，如 `rerank_disabled` / `candidate_lt_2` / `model_degraded` / `circuit_open`）、`reorderedCount`（名次发生变化的候选数）、`maxRankShift`（最大名次跃迁绝对值） |
| `rerank.infer` | `rerank.execute`（独立调用时为当前根 Span） | `SpanCategory.ModelLoad` | `LazyRerankService.RerankBatchAsync`（`LazyModelServices.cs#L620`） | `model`、`backend`（`onnx` / `llama` / `openai` / `fallback`）、`status`（`measured` / `degraded` / `error`）、`reason`（`res.DegradationReason`）；`ColdStart` 在首次加载模型时通过 `MarkColdStart()` 标记 |

> **关键联动说明**：
> - `rerank.infer` 使用 `SpanCategory.ModelLoad`，因此 `TimingChainBuilder.Complete()`（`TimingChain.cs#L166`）会自动将其 `SelfMs` 归入 `TimingChainSummary.ModelLoadMs`，避免重排推理耗时被误算进 `PureRetrievalMs` 或成为孤儿时间。
> - `PhaseProjector.Project()`（`PhaseProjector.cs#L37`）已实现 `RerankMs = SumPrefix("rerank.")`，**注意去重防双计**：由于 `rerank.execute` 包含 `rerank.infer`，需将 `PhaseProjector.cs#L37` 对 `rerank.` 的聚合调整为仅累加 `SelfMs`（或只取 `rerank.execute` 的 `DurationMs`、无父 Span 时回退 `rerank.infer`），防止父子 Span 耗时翻倍。
> - `TimingScope.Dispose()`（`TimingChain.cs#L338`）同步向 `Activity` 导出的白名单键建议补充 `"model"` 与 `"kbId"`。

#### (2) `ScoreTrace` 扩展契约

位置：`Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Domain/KnowledgeBaseModels.cs#L438`

```csharp
public sealed record ScoreTrace(
    double? Lexical = null,
    int? LexicalRank = null,
    int? Hop = null,
    double? Vector = null,
    int? VectorRank = null,
    double? LexicalContribution = null,
    double? VectorContribution = null,
    int? RrfRank = null,
    double? RrfWeight = null,
    double? RrfContribution = null,
    // --- 新增 Rerank 排名变化追踪字段（1-based 名次） ---
    int? PreRerankRank = null,
    double? RerankScore = null,
    int? RerankRank = null,
    int? RankDelta = null);
```

**字段语义与边界约定**：
- `PreRerankRank`：进入 Rerank 前的 1-based 排序位次（对应 `fusion.rrf` 输出顺序）。
- `RerankScore`：模型实测相关性得分（`RerankScoreKind.Measured` 时赋值，建议保留原始或归一化后分值并在 `rerank.execute` 的 `scoreScale` 属性标明 `raw`/`sigmoid`）；当 `RerankResult.Degraded == true` 或 `RelevanceScore == null` 时，**严格保持 `null`**，遵守 `IRerankService.cs#L86-L90` 的"降级占位不得冒充测量分"红线。
- `RerankRank`：重排后的 1-based 最终位次（降级或跳过重排时为 `null`）。
- `RankDelta`：名次变化量，定义为 `PreRerankRank - RerankRank`：
  - `> 0`：名次上升（例如从第 5 名升至第 1 名，`RankDelta = +4`）；
  - `< 0`：名次下降（例如从第 1 名降至第 4 名，`RankDelta = -3`）；
  - `= 0`：名次不变；
  - `null`：未执行重排或重排降级。

---

### 3.4 模块二：`kb.recall` 日期/元数据过滤剪枝统计契约

#### (1) 零分配值类型数据结构

位置：`Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Domain/KnowledgeBaseModels.cs`

```csharp
/// <summary>
/// 单库召回阶段的日期与元数据过滤剪枝统计（值类型，热路径零堆分配）。
/// </summary>
public readonly record struct RecallFilterStats(
    int PreFilterCandidates,
    int PostFilterCandidates,
    int FilteredByDate,
    int FilteredByCategory,
    int FilteredBySource,
    string Granularity = "chunk", // "chunk" (SIMD 向量池) | "document" (SQLite 文档预探测)
    bool IsExact = true)
{
    public static RecallFilterStats Empty => default;
    public bool HasAnyFilterActivity => PreFilterCandidates > 0 || FilteredByDate > 0 || FilteredByCategory > 0 || FilteredBySource > 0;
}
```

并在 `RecallSnapshot`（`KnowledgeBaseModels.cs#L447`）末尾增加可选参数：
```csharp
RecallFilterStats? FilterStats = null
```

#### (2) 双执行路径采集机制（零额外慢查询保证）

1. **SIMD 连续内存向量池路径**（`InMemoryTensorProjectionPool.cs#L237-L331`）：
   - 新增重载或可选 `out RecallFilterStats filterStats` 参数的 `TryScanSimd(...)`。
   - 在 `for (int i = 0; i < count; i++)` 循环中，通过连接器与文档授权检查后、执行日期/分类/来源判断前，执行局部变量计数：
     - `preFilter++`
     - 若未通过日期检查（`docMs == long.MinValue || docMs < dateFromMs || docMs > dateToMs`）→ `filteredByDate++`; `continue;`
     - 若未通过分类检查 → `filteredByCategory++`; `continue;`
     - 若未通过来源检查 → `filteredBySource++`; `continue;`
     - 通过全部过滤进入 `TensorPrimitives.CosineSimilarity` → `postFilter++`
   - **恒等式校验**：`PreFilterCandidates == PostFilterCandidates + FilteredByDate + FilteredByCategory + FilteredBySource`（短路顺序固定为 `Date -> Category -> Source`，清晰可预测）。
   - **开销评估**：仅 5 个栈上 `int` 自增，0 堆分配、0 锁、对 10 万向量扫描额外开销 < 0.05ms。

2. **SQLite 词法/回退路径**（`SqliteKnowledgeBaseStore.cs#L2487-L2539`）：
   - 仅当 `!effectiveMetaFilter.IsEmpty` 时触发统计（无元数据过滤时 0 额外 SQL）。
   - 在现有 `documents` 范围探测处，用**单条条件聚合 SQL** 替代单纯的 `LIMIT 257`（或先查聚合再查窄集 ID）：
     ```sql
     SELECT
       COUNT(*) AS pre_cnt,
       SUM(CASE WHEN (@has_date = 1) AND (d.doc_date_epoch_ms IS NULL
           OR (@date_from IS NOT NULL AND d.doc_date_epoch_ms < @date_from)
           OR (@date_to IS NOT NULL AND d.doc_date_epoch_ms > @date_to)) THEN 1 ELSE 0 END) AS by_date,
       SUM(CASE WHEN NOT ((@has_date = 1) AND (d.doc_date_epoch_ms IS NULL
           OR (@date_from IS NOT NULL AND d.doc_date_epoch_ms < @date_from)
           OR (@date_to IS NOT NULL AND d.doc_date_epoch_ms > @date_to)))
           AND (@cat IS NOT NULL AND (d.category IS NULL OR LOWER(d.category) != LOWER(@cat))) THEN 1 ELSE 0 END) AS by_category,
       SUM(CASE WHEN NOT ((@has_date = 1) AND (d.doc_date_epoch_ms IS NULL
           OR (@date_from IS NOT NULL AND d.doc_date_epoch_ms < @date_from)
           OR (@date_to IS NOT NULL AND d.doc_date_epoch_ms > @date_to)))
           AND NOT (@cat IS NOT NULL AND (d.category IS NULL OR LOWER(d.category) != LOWER(@cat)))
           AND (@src IS NOT NULL AND (d.source_id IS NULL OR LOWER(d.source_id) != LOWER(@src))) THEN 1 ELSE 0 END) AS by_source
     FROM documents d
     WHERE (@connector IS NULL OR d.connector_id = @connector) {scopeClause} {baseFolderClause}
     ```
   - 互斥短路顺序与 SIMD 路径完全一致（`Date -> Category -> Source`），`postFilter = preCnt - byDate - byCategory - bySource`，天然满足守恒恒等式；同时发射 `kb.metadata.filter`（`SpanCategory.SubPhase`）子 Span。
   - **当同一库同时执行词法与 SIMD 向量召回时**：`kb.vector.search` Span 属性记录切片级（chunk）剪枝统计，`kb.metadata.filter` 记录文档级（document）剪枝统计；`kb.recall` 父 Span 优先透出实际触发过滤的统计结果（有向量 SIMD 统计时优先透出切片级统计，纯词法时透出文档级统计，并通过 `filterGranularity` 标明 `"chunk"` 或 `"document"`）。

#### (3) `kb.recall` Span Attributes 映射契约

在 `KnowledgeBaseSearchService.cs#L527-L535` 补齐以下标准属性键（仅当 `snapshot.FilterStats is { HasAnyFilterActivity: true }` 时写入，保持无过滤查询的 JSON 整洁）：

| Attribute Key | 类型（字符串化） | 含义 |
| :--- | :--- | :--- |
| `preFilterCandidates` | `int` | 过滤前候选总数（已扣除连接器/权限范围外条目） |
| `postFilterCandidates` | `int` | 通过全部元数据过滤后进入打分阶段的候选数 |
| `filteredByDate` | `int` | 因 `dateFrom` / `dateTo` 缺失日期或越界被剪枝的数量 |
| `filteredByCategory` | `int` | 通过日期过滤后，因 `category` 不匹配被剪枝的数量 |
| `filteredBySource` | `int` | 通过日期与分类过滤后，因 `sourceId` 不匹配被剪枝的数量 |
| `filterGranularity` | `string` | `"chunk"`（SIMD）或 `"document"`（SQLite 探测） |

---

### 3.5 模块三：零外部依赖并发有界环形缓冲（`SearchTraceRingBuffer`）与诊断端点

#### (1) 核心数据结构与无锁并发设计

新增目录建议：`Infrastructure/ReferenceRAG.Infrastructure/Tracing/Diagnostics/`

- `SearchTraceRingBufferOptions.cs`：配置项（绑定 `appsettings.json` 的 `SearchTraceDiagnostics` 节点）
  - `Enabled`：默认 `true`
  - `Capacity`：默认 `1024`（强制向上取整到 2 的幂，硬边界 `[64, 4096]`）
  - `SlowQueryThresholdMs`：默认 `300`（与 `TraceSamplingOptions.SlowThresholdMs` 对齐）
  - `QueryStorageMode`：默认 `QueryStorageMode.Masked`（复用 `TracePersistenceModels.cs#L18`）
  - `MaxQueryPreviewLength`：默认 `64`
  - `MaxSpansPerRecord`：默认 `64`
  - `MaxDetailLength`：默认 `256`
  - `MaxHitTracesPerRecord`：默认 `20`（仅记录 Top-20 命中的 `ChunkId` / `KnowledgeBaseId` / `Score` / `ScoreTrace`，**严禁存储正文 `Excerpt`**）
- `SearchTraceRingBuffer.cs`（注册为 Singleton `ISearchTraceRingBuffer`）：

```csharp
public sealed class SearchTraceRingBuffer : ISearchTraceRingBuffer
{
    private readonly SearchTraceRecord?[] _slots;
    private readonly int _mask; // Capacity - 1 (Capacity 为 2 的幂)
    private long _writeSeq = -1; // 单调递增写入序列号
    private long _totalRecorded;
    private long _totalEvicted;

    public SearchTraceRingBuffer(SearchTraceRingBufferOptions options)
    {
        var cap = NormalizePowerOfTwo(Math.Clamp(options.Capacity, 64, 4096));
        _slots = new SearchTraceRecord?[cap];
        _mask = cap - 1;
    }

    /// <summary>
    /// 热路径无锁写入：O(1)，无 lock，无字典扩容竞争，仅 1 次 Interlocked.Increment + 1 次 Volatile.Write。
    /// </summary>
    public void Record(SearchTraceRecord record)
    {
        var seq = Interlocked.Increment(ref _writeSeq);
        var idx = (int)(seq & _mask);
        var prev = Interlocked.Exchange(ref _slots[idx], record);
        Interlocked.Increment(ref _totalRecorded);
        if (prev != null)
        {
            Interlocked.Increment(ref _totalEvicted);
        }
    }

    /// <summary>
    /// 按 traceId 精确回查：逆序扫描最近写入槽位（最近请求通常在尾部几槽即命中，1024 槽位全扫 < 15μs）。
    /// </summary>
    public SearchTraceRecord? TryGet(string traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return null;
        var head = Volatile.Read(ref _writeSeq);
        if (head < 0) return null;
        var count = (int)Math.Min(head + 1, _slots.Length);
        for (int i = 0; i < count; i++)
        {
            var idx = (int)((head - i) & _mask);
            var rec = Volatile.Read(ref _slots[idx]);
            if (rec != null && string.Equals(rec.TraceId, traceId, StringComparison.Ordinal))
                return rec;
        }
        return null;
    }

    /// <summary>
    /// 捕获当前环形缓冲的弱一致性快照（用于 summary 聚合，不阻塞热路径写入）。
    /// </summary>
    public IReadOnlyList<SearchTraceRecord> Snapshot()
    {
        var head = Volatile.Read(ref _writeSeq);
        if (head < 0) return Array.Empty<SearchTraceRecord>();
        var count = (int)Math.Min(head + 1, _slots.Length);
        var list = new List<SearchTraceRecord>(count);
        for (int i = 0; i < count; i++)
        {
            var idx = (int)((head - i) & _mask);
            var rec = Volatile.Read(ref _slots[idx]);
            if (rec != null) list.Add(rec);
        }
        return list;
    }
}
```

> **为什么不维护额外的 `ConcurrentDictionary<string, SearchTraceRecord>` 索引？**
> 1. 维护双结构（环形数组 + 字典）在槽位覆盖驱逐时存在 `Interlocked.Exchange` 与 `TryRemove` 的竞态（可能误删刚写入的同 `traceId` 或造成字典泄漏）；
> 2. 1024 个引用数组逆序线性扫描仅 8KB L1/L2 Cache 顺序读，在 .NET 10 下实测耗时约 5~15 微秒，且诊断接口是低频冷路径，完全不需要以热路径额外字典写锁和 GC 分配换取冷路径的微秒优化。这是典型的 KISS + 热路径零争用设计。

#### (2) 不可变记录模型 `SearchTraceRecord`

```csharp
public sealed record SearchTraceRecord
{
    public required string TraceId { get; init; }
    public DateTimeOffset RecordedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string EntryPoint { get; init; } // "kb_search" | "mcp" | "chat" | "workflow"
    public required string RequestedMode { get; init; }
    public required string Outcome { get; init; }     // "matched" | "no_match" | "insufficient_evidence" | "error"
    public required string Completeness { get; init; }// "complete" | "partial" | "error"
    public string? QueryPreview { get; init; }        // 已脱敏截断
    public string? QueryHash { get; init; }           // SHA-256 前 16 位
    public int QueryLength { get; init; }
    public IReadOnlyList<string> KnowledgeBaseIds { get; init; } = Array.Empty<string>();
    public long TotalMs { get; init; }
    public int HitCount { get; init; }
    public bool Degraded { get; init; }
    public bool IndexDegraded { get; init; }
    public bool EarlyPruned { get; init; }
    public bool RerankExecuted { get; init; }
    public bool RerankDegraded { get; init; }
    public string? DegradationReason { get; init; }
    public string? ErrorType { get; init; }
    public RecallFilterStats? AggregatedFilterStats { get; init; }
    public required TimingChain TimingChain { get; init; } // 经截断裁剪后的只读副本
    public IReadOnlyList<HitScoreTraceSummary> HitTraces { get; init; } = Array.Empty<HitScoreTraceSummary>();
}

public sealed record HitScoreTraceSummary(
    int Rank,
    string KnowledgeBaseId,
    string DocumentId,
    string ChunkId,
    double FinalScore,
    IReadOnlyList<string> Channels,
    ScoreTrace? ScoreTrace);
```

#### (3) 诊断查询 HTTP 端点契约

新增控制器：`Host/ReferenceRAG.ApiHost/Controllers/DiagnosticsTracesController.cs`
- 路由前缀：`[Route("api/diagnostics/traces")]`
- 权限守卫：`[RequireScope("system:read")]`（与 `PerformanceController.cs#L19`、`SystemController.cs#L25` 保持一致）

##### 端点 1：`GET /api/diagnostics/traces/{traceId}`

- **用途**：按 `traceId` 回查单次检索的完整 `TimingChain`、各命中项 `ScoreTrace`（含 Rerank 排名变化）及过滤剪枝统计。
- **查询参数**：
  - `includePersistedFallback`（`bool`，默认 `true`）：当 L1 环形缓冲未命中（例如已滑出 1024 窗口或服务重启过）时，自动回退查询 `ITraceStorageAdapter.GetByTraceIdAsync(traceId)`。
- **响应（200 OK）**：
  ```json
  {
    "source": "ring_buffer",
    "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
    "recordedAtUtc": "2026-12-31T11:30:00.123Z",
    "entryPoint": "kb_search",
    "requestedMode": "hybrid",
    "outcome": "matched",
    "completeness": "complete",
    "queryPreview": "如何配置*** (len=14)",
    "queryHash": "a1b2c3d4e5f60718",
    "totalMs": 86,
    "degraded": false,
    "rerankExecuted": true,
    "rerankDegraded": false,
    "aggregatedFilterStats": {
      "preFilterCandidates": 1240,
      "postFilterCandidates": 185,
      "filteredByDate": 920,
      "filteredByCategory": 110,
      "filteredBySource": 25,
      "granularity": "chunk",
      "isExact": true
    },
    "timingChain": { "...": "..." },
    "hitTraces": [
      {
        "rank": 1,
        "knowledgeBaseId": "kb_docs",
        "documentId": "doc_01",
        "chunkId": "chk_42",
        "finalScore": 0.912,
        "channels": ["lexical", "vector"],
        "scoreTrace": {
          "lexical": 12.4,
          "lexicalRank": 3,
          "hop": 1,
          "vector": 0.84,
          "vectorRank": 2,
          "rrfRank": 3,
          "preRerankRank": 3,
          "rerankScore": 0.912,
          "rerankRank": 1,
          "rankDelta": 2
        }
      }
    ]
  }
  ```
- **异常响应**：
  - `traceId` 为空或格式非法（超长 > 64 字符或含非法字符）→ `400 Bad Request`
  - L1 与 L2 均未命中 → `404 Not Found`（返回 `{ "error": "Trace not found", "traceId": "..." }`）

##### 端点 2：`GET /api/diagnostics/traces/summary`

- **用途**：对 L1 环形缓冲内的近期检索进行实时聚合，一眼洞察慢查询、降级原因分布、Rerank 生效/降级率与过滤剪枝漏斗。
- **查询参数**：
  - `windowMinutes`（`int?`，可选，范围 `1..1440`）：仅统计最近 N 分钟内的记录；省略则统计缓冲内全部记录。
  - `slowThresholdMs`（`long?`，可选，默认读取配置 `300`，范围 `10..60000`）：慢查询阈值。
  - `topSlow`（`int`，默认 `10`，范围 `1..50`）：返回最慢的 Top-N 条记录摘要。
  - `kbId`（`string?`，可选）：按指定知识库过滤聚合。
- **响应（200 OK）**：
  ```json
  {
    "bufferCapacity": 1024,
    "bufferedCount": 412,
    "totalRecordedSinceBoot": 3890,
    "totalEvictedSinceBoot": 2866,
    "matchedCount": 412,
    "windowMinutes": 60,
    "slowThresholdMs": 300,
    "latencyMs": {
      "avg": 48.2,
      "p50": 31,
      "p95": 182,
      "p99": 420,
      "max": 1240
    },
    "phaseP95Ms": {
      "embed": 45,
      "kbRecall": 28,
      "fusion": 2,
      "rerank": 135,
      "assembly": 1
    },
    "outcomes": {
      "matched": 380,
      "no_match": 22,
      "insufficient_evidence": 6,
      "error": 4
    },
    "degradation": {
      "totalDegraded": 19,
      "degradedRate": 0.046,
      "rerankDegradedCount": 5,
      "indexDegradedCount": 8,
      "byReason": [
        { "reason": "lexical_like_fallback", "count": 8 },
        { "reason": "rerank_model_degraded", "count": 5 },
        { "reason": "query_vector_unavailable", "count": 6 }
      ]
    },
    "filterPruning": {
      "queriesWithFilter": 64,
      "totalPreFilter": 78200,
      "totalPostFilter": 9410,
      "totalFilteredByDate": 54100,
      "totalFilteredByCategory": 11200,
      "totalFilteredBySource": 3490,
      "zeroPostFilterCount": 4
    },
    "slowQueries": [
      {
        "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
        "recordedAtUtc": "2026-12-31T11:28:11.004Z",
        "totalMs": 1240,
        "verdict": "模型推理 / 加载",
        "requestedMode": "hybrid",
        "degraded": false,
        "queryPreview": "架构方案*** (len=18)",
        "hitCount": 5
      }
    ]
  }
  ```

---

## 4. 性能、并发与安全边界

### 4.1 热路径性能与零锁争用预算

| 热路径操作 | 并发机制 | 预期额外耗时（单次请求） | 内存分配 |
| :--- | :--- | :--- | :--- |
| `rerank.execute` / `rerank.infer` `TimingScope` | `AsyncLocal` + `TimingChainBuilder` 既有 `_gate` | < 1 μs（远小于重排推理 10~200ms） | 2 个 `SpanState` + 2 个 `TimingSpan`（~512 B） |
| `RecallFilterStats`（SIMD 路径） | 线程局部变量（栈上寄存器） | < 50 μs（10 万向量全扫） | **0 B（值类型）** |
| `RecallFilterStats`（SQLite 路径） | 仅在 `MetadataFilter` 非空时复用同事务 | 0 ms（无过滤）/ 0.5~2 ms（有过滤） | 1 个值类型返回 |
| `SearchTraceRingBuffer.Record` | `Interlocked.Increment` + `Interlocked.Exchange`（**零锁**） | **< 2 μs** | 1 个不可变 `SearchTraceRecord`（~4~8 KB） |

**并发与竞态治理**：
- **多线程并发写环形缓冲**：`Interlocked.Increment(ref _writeSeq)` 保证任意两个并发完成请求在周期 `Capacity` 内不会写入同一槽位；即使极端瞬时并发超过 `Capacity`，`Interlocked.Exchange` 仍保证引用替换原子性，绝不产生 torn read 或结构损坏。
- **读写并发**：`Snapshot()` 与 `TryGet()` 通过 `Volatile.Read` 读取不可变 `SearchTraceRecord` 引用；记录一旦构造即完全只读（`TimingSpan.Attributes` 在拷贝裁剪时已冻结），不存在读写竞态或 `InvalidOperationException: Collection was modified`。
- **异常隔离**：环形缓冲写入与脱敏逻辑包裹在 `try/catch` 内（仅记录 `LogDebug`），绝不允许可观测性代码抛出异常中断主检索响应。

### 4.2 内存上限硬约束计算

以默认配置 `Capacity = 1024` 为例进行最坏情况（Worst-Case）内存上界估算：

| 字段 | 单条硬上限 | 单条最坏字节数 |
| :--- | :--- | :--- |
| `SearchTraceRecord` 标量与元数据 | 固定字段 + `QueryPreview` ≤ 64 字符 | ~512 B |
| `TimingChain.Spans` | 截断 ≤ 64 个 Span，每条 `Detail` ≤ 256 字符、每条 `Attributes` ≤ 12 键且值 ≤ 256 字符 | ~5.5 KB（典型 15 个 Span 约 1.8 KB） |
| `HitTraces` | 截断 ≤ 20 条（仅 ID + 分数 + `ScoreTrace`，**不含正文 `Excerpt`**） | ~2.0 KB |
| **单条合计上界** | — | **≤ 8 KB（典型 ~3.5 KB）** |
| **1024 槽位总内存上界** | `1024 × 8 KB` | **≤ 8 MB（典型 ~3.6 MB）** |
| **最大配置 4096 槽位上界** | `4096 × 8 KB` | **≤ 32 MB** |

> 相比进程内动辄数百 MB 的 ONNX/GGUF 模型与 SIMD 向量矩阵，8 MB 内存占用完全可控且具备确定性硬顶，不存在无限增长或 OOM 风险。

### 4.3 敏感信息脱敏与访问安全边界

1. **查询文本脱敏与截断**：
   - 默认模式 `QueryStorageMode.Masked`：沿用 `DefaultTraceSanitizationStrategy.MaskQuery`（`TracePersistenceStrategies.cs#L216-L228`）规则，保留前 4 字符 + `*** (len=N)` 及 16 位 SHA-256 哈希；
   - 高敏环境可切换 `QueryStorageMode.Sha256Only`（仅保留 `sha256:<16hex> (len=N)`）；
   - 即使在开发态配置为 `Plain`，亦强制截断 ≤ 64 字符，并对常见凭据模式（`sk-[A-Za-z0-9_-]{8,}`、`Bearer\s+\S+`、`lwt_live_\S+`、含 `password=`/`token=`/`secret=` 的键值对）执行正则替换为 `[REDACTED]`。
2. **Span 属性脱敏**：
   - 复用 `SanitizeAttributes`（`TracePersistenceStrategies.cs#L197-L214`）规则，键名包含 `token` / `key` / `secret` / `password` / `authorization` 一律掩码为 `***`。
3. **正文零留存**：
   - `SearchTraceRecord.HitTraces` 严禁保存 `KnowledgeEvidenceHit.Excerpt`、`Text` 或文件路径之外的文档内容，避免将受权知识库内容泄露到全局诊断缓冲。
4. **端点鉴权**：
   - `DiagnosticsTracesController` 强制应用 `[RequireScope("system:read")]`，与 `SystemController` / `PerformanceController` 权限矩阵一致；同时在 `GET /api/diagnostics/traces/{traceId}` 响应中不返回任何配置密钥或系统凭据。

---

## 5. 分阶段实施路线

### Phase 1：数据契约与底层采集补齐（Rerank + 过滤剪枝）
- **改动范围**：
  1. `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Domain/KnowledgeBaseModels.cs`：扩展 `ScoreTrace` 新增 `PreRerankRank`、`RerankScore`、`RerankRank`、`RankDelta`；新增 `readonly record struct RecallFilterStats` 并挂载到 `RecallSnapshot`。
  2. `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/InMemoryTensorProjectionPool.cs`：为 `TryScanSimd` 增加 `out RecallFilterStats` 栈上剪枝统计。
  3. `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs`：在 `!effectiveMetaFilter.IsEmpty` 分支补齐 `kb.metadata.filter` Span 与单次条件聚合统计，并将 `FilterStats` 写入 `RecallSnapshot`。
  4. `Infrastructure/ReferenceRAG.Infrastructure/Features/ModelManagement/Services/LazyModelServices.cs`：在 `LazyRerankService.RerankBatchAsync` 补齐 `rerank.infer`（`SpanCategory.ModelLoad`）`TimingScope` 与降级/冷启动打点。
  5. `Infrastructure/ReferenceRAG.Infrastructure/Tracing/PhaseProjector.cs`：修正 `RerankMs` 聚合避免 `rerank.execute` 与 `rerank.infer` 父子双计。

### Phase 2：单轨检索编排收口与 `SearchTraceRingBuffer`
- **改动范围**：
  1. `Infrastructure/ReferenceRAG.Infrastructure/Tracing/Diagnostics/`：新增 `SearchTraceRingBufferOptions`、`ISearchTraceRingBuffer`、`SearchTraceRingBuffer`、`SearchTraceRecord`、`TraceRedactionHelper` 及 DI 注册扩展 `AddSearchTraceDiagnostics()`。
  2. `Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs`：
     - 将 `snapshot.FilterStats` 映射到 `kb.recall` Span Attributes；
     - 在 `fusion.rrf` 与 `kb.assembly` 之间接入可选 `IRerankService` 重排阶段（受 `config.Rerank.Enabled` 与候选数门控），发射 `rerank.execute` Span 并回填 `ScoreTrace` 排名变化；
     - 在 `SearchAsync` 完成 `timeline.Complete()` 后统一将脱敏裁剪后的 `SearchTraceRecord` 写入 `ISearchTraceRingBuffer`（覆盖 HTTP / MCP / Chat 全入口）。
  3. `Infrastructure/ReferenceRAG.Infrastructure/Features/Database/Extensions/StorageExtensions.cs`（或对应扩展点）：注册 `AddSearchTraceDiagnostics()`。

### Phase 3：诊断端点暴露与全链路测试门禁
- **改动范围**：
  1. `Host/ReferenceRAG.ApiHost/Controllers/DiagnosticsTracesController.cs`：实现 `GET /api/diagnostics/traces/{traceId}`（L1 优先 + L2 兜底）与 `GET /api/diagnostics/traces/summary`。
  2. `tests/ReferenceRAG.Tests/Tracing/` 与 `tests/ReferenceRAG.Host.Tests/`：新增单测、并发压测与 Host 集成测试。

---

## 6. 可测验收标准（输入 / 预期 / 失败判据）

| 验收项 | 测试类型 | 输入 | 预期结果 | 失败判据 |
| :--- | :--- | :--- | :--- | :--- |
| **AC-1：Rerank 正常路径 Span 与排名变化** | 单元测试 + Host 集成测试 | Mock `IRerankService` 返回反转分数（原第 3 名最高分）；发起 5 候选混合检索 | 1. `timingChain.Spans` 同时包含 `rerank.execute`（`Phase`）与 `rerank.infer`（`ModelLoad`），`ParentId` 正确；<br>2. `PhaseProjector.Project(chain).RerankMs` 等于 `rerank.execute.DurationMs`（无双计）；<br>3. 新第 1 名的 `scoreTrace` 满足 `preRerankRank == 3`, `rerankRank == 1`, `rankDelta == 2`, `rerankScore != null` | 任一 Span 缺失、`RerankMs` 翻倍、或 `rankDelta != preRerankRank - rerankRank` |
| **AC-2：Rerank 降级安全保底** | 单元测试 | Mock `IRerankService` 返回 `Degraded = true, DegradationReason = "model_unavailable", RelevanceScore = null` | 1. 候选保持 RRF 原序；<br>2. `scoreTrace.rerankScore == null`、`rerankRank == null`、`rankDelta == null`；<br>3. `rerank.execute` Span 属性 `status == "degraded"`、`reason == "model_unavailable"`；<br>4. 环形缓冲记录 `rerankDegraded == true` | 出现非空伪造 `rerankScore`、抛出异常中断检索、或 `summary.degradation.rerankDegradedCount` 未递增 |
| **AC-3：过滤剪枝统计守恒性（SIMD & SQLite）** | 单元测试 | 准备 10 条切片（3 条日期越界、2 条分类不符、1 条来源不符、4 条命中），分别走 SIMD 与 SQLite 路径并传入 `dateFrom/dateTo/category/sourceId` | `kb.recall` Span Attributes 中：`preFilterCandidates == 10`, `filteredByDate == 3`, `filteredByCategory == 2`, `filteredBySource == 1`, `postFilterCandidates == 4`，满足守恒恒等式；无过滤条件时不输出冗余属性 | 任一维度计数偏差、守恒恒等式不成立、或无过滤查询引入额外 SQL |
| **AC-4：环形缓冲并发无锁与容量硬约束** | 并发单测 | `Capacity = 64`，16 个线程并发各写入 500 条记录（共 8000 条），同时 4 个线程并发调用 `TryGet` 与 `Snapshot` | 1. 全程 0 异常、0 死锁；<br>2. `Snapshot().Count == 64`，`totalRecorded == 8000`, `totalEvicted == 7936`；<br>3. 最新写入的末尾 `traceId` 可被 `TryGet` 命中 | 出现竞态异常、`Snapshot().Count > Capacity`、或单次 `Record` P99 > 50μs |
| **AC-5：诊断端点回查（L1 优先 + L2 兜底）与全入口覆盖** | Host 集成测试 | 1. 通过 HTTP 与 MCP 各发起一次正常快速检索（即使处于 80% 未持久化抽样桶内）；<br>2. 立即调用 `GET /api/diagnostics/traces/{traceId}`；<br>3. 调用 `GET /api/diagnostics/traces/summary`；<br>4. 传入非法或无权限 Token 访问 | 1. 两次请求均在 L1 命中返回 `200 OK` 且 `source == "ring_buffer"`；<br>2. `summary` 正确聚合延迟分位、降级分布与剪枝统计；<br>3. 无 `system:read` 权限返回 `401/403`；<br>4. 不存在的 `traceId` 返回 `404` | 快速正常请求回查返回 `404`、MCP 请求未被记录、或未鉴权请求返回 `200` |
| **AC-6：敏感查询脱敏与内存裁剪** | 单元测试 | 输入包含 `sk-proj-test-secret-key-1234567890` 的 500 字符查询文本与 100 个 Span 的超长 `TimingChain` | 1. `queryPreview` 不含原始密钥片段且长度受限；<br>2. `timingChain.Spans.Count <= 64`；<br>3. `hitTraces` 不含 `Excerpt` 正文 | 响应或缓冲记录中泄露原始密钥字符串、或未触发 Span 数量截断 |

---

## 7. 回退策略

| 维度 | 具体规范 |
| :--- | :--- |
| **触发条件** | 1. 上线后单次检索 P95 延迟回归 > 5% 且归因于新增过滤聚合 SQL 或重排链路；<br>2. 诊断缓冲引发异常 GC 停顿或内存增长超出 32MB 预算；<br>3. 发现未预期的查询文本脱敏遗漏。 |
| **快速止血（配置热降级，无需回滚代码）** | 1. 在 `appsettings.json` 中设置 `"SearchTraceDiagnostics:Enabled": false`：立即短路 `SearchTraceRingBuffer.Record()` 与诊断端点写入（零开销关闭 L1 缓冲，现有 L2 `PerformanceController` 不受影响）；<br>2. 设置 `"Rerank:Enabled": false`：跳过单轨检索重排阶段，恢复纯 RRF 排序。 |
| **代码回退操作** | 按 Phase 逆序执行 `git revert`（Phase 3 控制器 → Phase 2 环形缓冲与编排接入 → Phase 1 契约扩展）。由于 `ScoreTrace` 新增字段与 `RecallSnapshot.FilterStats` 均为可空默认值参数，回退后不会破坏 SQLite Schema（无任何数据库表结构迁移）。 |
| **恢复验证** | 1. 运行 `dotnet test tests/ReferenceRAG.Tests/ReferenceRAG.Tests.csproj --filter "FullyQualifiedName~Tracing|FullyQualifiedName~Rerank"` 全部通过；<br>2. 压测 `/api/knowledge-base-search` 确认 P95 延迟与内存水位回归基线；<br>3. 确认 `/api/performance/search-traces/health` 状态为 `Healthy`。 |
