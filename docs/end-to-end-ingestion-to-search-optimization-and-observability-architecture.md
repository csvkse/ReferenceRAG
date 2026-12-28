# ReferenceRAG 入库到搜索全流程优化与端到端链路追踪架构方案

> **文档状态**：架构设计（评审稿）  
> **实证基线**：`pfd71` 真机持久化追踪记录 `ff55136dc873ea4814dd8b2f03580f8a`（总耗时 `36ms`，15 个 Span）与 `7231082841d55a43c93c6965b689cd5f`（单书定向检索，总耗时 `5ms`，9 个 Span）  
> **覆盖范围**：Write Path（文档入库 → 解析/OCR → 切片 → 向量 → BM25 → 图谱）+ Read Path（多库/单书检索 → 词法规划 → 降级/多跳 → 融合 → 结果装配）+ 统一持久化可观测闭环  
> **前置基础**：已落地的 [search-trace-persistence-and-jitter-governance-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/search-trace-persistence-and-jitter-governance-architecture.md)

---

## 1. 实证问题诊断（基于真实持久化追踪记录）

在 `pfd71` 实测双书检索（`ff55136dc873ea4814dd8b2f03580f8a`）中，服务端 `search_traces.db` 捕获到如下完整 Span 链：

```text
[s01] request.kb-search (36ms, self=8ms, unattributed=8ms)
 ├── [s02] kb.fanout (23ms)
 │    └── [s03] kb.recall (23ms)  detail: 词法索引补齐中 (100%)，已降级为关键词扫描召回
 │         ├── [s04] kb.lease (0ms)
 │         ├── [s05] kb.lexical-index.status (0ms)  detail: Stale (chunks=2, indexed=2, gen=0/3)
 │         ├── [s06] kb.lexical.plan (0ms)          detail: anchors=2(量子/纠缠)
 │         ├── [s07] kb.lexical.like-fallback (5ms, out=2)
 │         ├── [s08] kb.lexical.early-exit (7ms)
 │         └── [s09] kb.lexical.expand (7ms)
 │              ├── [s10/s11] kb.lexical.hop + kb.fts.match "超导" (0ms, out=0)
 │              ├── [s12/s13] kb.lexical.hop + kb.fts.match "深海" (0ms, out=0)
 │              └── [s14] kb.lexical.interleave (1ms)
 └── [s15] fusion.rrf (5ms, out=2)
```

从真实数据中直接暴露出 **5 个根因级问题**：

| 编号 | 所在链路 | 实测现象 | 根因定位 | 影响 |
| :--- | :--- | :--- | :--- | :--- |
| **P1** | 搜索热路径 | `s05` 已判定 FTS 为 `Stale` 且 `s07` 走 `like-fallback`，但 `s08`/`s09` 仍继续做早停与二跳 `fts.match`（命中恒为 0） | `SqliteKnowledgeBaseStore.cs`（L2370~L2453）未将 `usedLikeFallback` 作为二跳短路守卫 | **白白浪费 14ms / 36ms（39% 延迟）** |
| **P2** | 搜索热路径 | 仅 2 条命中，`s08`（`kb.lexical.early-exit`）耗时 `7ms`，高于 `like-fallback`（5ms）与 `fusion.rrf`（5ms） | 首轮早停决策存在重复分词或冗余计算 | 放大常规查询尾延迟 |
| **P3** | 搜索可观测 | `unattrMs = 8ms / 36ms`（22%）；且 `kb.recall` 降级未同步写入 `search_traces.status = 'degraded'` | `KnowledgeBaseSearchService` 缺少 `SpanCategory.Assembly` 埋点；控制器硬编码 `Status = "ok"` | 无法按 `status=degraded` 复盘书库降级；尾部装配耗时黑盒 |
| **P4** | 入库→搜索衔接 | 新建 2 篇仅 2 个 Chunk 的小文档后，立即搜索就出现 `Stale (gen=0/3)` 触发降级 | 入库与 BM25 写入完全解耦，`LexicalIndexBackfillWorker` 异步轮询存在时间窗 | 刚入库的小文档首查必降级，用户体验差 |
| **P5** | 入库全链路 | 文档入库 → 解析/OCR → 切片 → Embedding → BM25 → 图谱抽取无端到端 Trace | 后台 Worker（`KnowledgeBaseJobWorker` / `LexicalIndexBackfillWorker` / `EntityExtractionBackfillWorker`）仅有零散日志 | 无法定位“入库慢/漏索引 → 搜索降级/漏召回”因果链 |

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 本地现有资产复用评估

| 本地组件 | 现状 | 在本方案中的角色 |
| :--- | :--- | :--- |
| `TracePersistenceWorker` + `SqliteTraceStorageAdapter` | 已落地 `data/system/search_traces.db`（WAL + 微批 + FSM 熔断） | **直接复用**：扩展 `pipeline_type`（`search` / `ingestion`）与 `document_id` / `scope_kind` 维度，零新增存储组件 |
| `TimingChainBuilder` / `TimingScope` | 已支持 `AsyncLocal` 树形 Span 与 `SelfMs` / 孤儿时间计算 | **直接复用**：用于入库作业级粗粒度阶段采集（`IngestionTimeline`） |
| `SqliteKnowledgeBaseStore` / `LexicalIndexCoordinator` | 独立 `kb.db` + `bm25.db` | 新增小文档同步直写 FTS 策略 + `like-fallback` 二跳短路守卫 |
| `KnowledgeBaseJobWorker` / `LexicalIndexBackfillWorker` / `EntityExtractionBackfillWorker` | 受管 `BackgroundService` | 接入统一 `IngestionLifecycleStateMachine` 与阶段 Span 埋点 |
| Alpine `REFERENCERAG_REMOTE_SLIM` | 纯托管 + `Microsoft.Data.Sqlite` | **严格遵守**：不引入任何新的 glibc 原生库 |

### 2.2 业界主流方案对比与借鉴

| 业界实践 | 核心思想 | 对 ReferenceRAG 的借鉴落点 |
| :--- | :--- | :--- |
| **OpenTelemetry Semantic Conventions (Messaging / Batch)** | 读链路（短同步）与写链路（长异步）通过 `TraceContext` + `Link` 关联，而非强行拼成单条超长 Span | 入库作业生成独立 `IngestionTrace`，通过 `(kb_id, document_id)` 与后续 `SearchTrace` 双向关联 |
| **Elasticsearch / Vespa Refresh-on-Small-Write** | 小批量写入支持轻量近实时刷新（Near-Real-Time），大批量走异步段合并 | 小文档（`chunks <= 32`）入库时同步直写 FTS 词法索引，大文档走后台 `LexicalIndexBackfillWorker` 异步分批 |
| **ClickHouse / Lucene Adaptive Execution** | 索引未就绪降级时立即裁剪高开销扩展算子 | 命中 `like-fallback` 时立即跳过 `early-exit` 与二跳 `fts.match` |
| **Temporal / Durable Task 分阶段状态机** | 长流程（解析→切片→向量→BM25→图谱）显式建模为可恢复 FSM，支持单阶段重试与降级跳过 | 引入 `DocumentIngestionStateMachine`，失败可精确停留在失败阶段并保留现场 Trace |

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 入库到搜索端到端闭环架构

```mermaid
flowchart TD
    subgraph WritePath["Write Path: 数据入库与索引构建"]
        W1["文档入库 (CreateDocument / Upload)"] --> W2["DocumentIngestionStateMachine<br/>(Queued→Parsing→Chunking→Indexing→Graphing→Ready)"]
        W2 --> W3{"IIngestionRoutingStrategy<br/>(小文档同步 vs 大文档异步)"}
        W3 -- "小文档 (chunks<=32)" --> W4["同步切片 + 同步直写 FTS (消除首查 Stale)"]
        W3 -- "大文档 / 批量" --> W5["KnowledgeBaseJobWorker<br/>(分批切片 + 限流 Embedding + 异步 BM25 + 错峰图谱)"]
        W4 --> W6["可选异步: Embedding / 图谱补齐"]
        W5 --> W7["IngestionTrace (作业级粗粒度 Span)"]
        W4 --> W7
    end

    subgraph ReadPath["Read Path: 书库/单书检索优化"]
        R1["POST /api/knowledge-base-search<br/>(支持 knowledgeBaseIds / documentIds / pathPrefix)"] --> R2["ISearchExecutionStrategy<br/>(单书快路径 / 全库多跳 / 降级短路)"]
        R2 --> R3{"词法索引状态"}
        R3 -- "Fresh" --> R4["BM25 首跳 → 轻量早停 → Context-IDF 二跳 → RRF"]
        R3 -- "Stale (like-fallback)" --> R5["LIKE 兜底 → 短路跳过早停与二跳 → 标记 degraded"]
        R4 --> R6["结果装配 (SpanCategory.Assembly)"]
        R5 --> R6
        R6 --> R7["SearchTrace (透传 status/degradeReason/scopeKind)"]
    end

    subgraph UnifiedObservability["统一可观测闭环 (复用 search_traces.db)"]
        W7 --> O1["ITraceRecorder (BoundedChannel + FSM 熔断)"]
        R7 --> O1
        O1 --> O2["SqliteTraceStorageAdapter<br/>(pipeline_type=search|ingestion, kb_id, document_id)"]
        O2 --> O3["复盘 API + TimingWaterfall.js<br/>(按 kb_id / document_id 串联入库与搜索因果链)"]
    end
```

### 3.2 文档入库全流程有限状态机（`DocumentIngestionStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Parsing : Worker 领取作业
    Parsing --> Chunking : 文本/OCR 解析完成
    Parsing --> Failed : 解析异常(保留 IngestionTrace)

    Chunking --> LexicalIndexing : 切片写入 kb.db 完成
    Chunking --> Failed : 切片异常

    LexicalIndexing --> VectorIndexing : FTS 写入完成(小文档同步/大文档分批)
    LexicalIndexing --> DegradedReady : FTS 写入暂失败(标记 Stale 排队补齐)

    VectorIndexing --> GraphBuilding : 向量写入完成(或无模型跳过)
    VectorIndexing --> DegradedReady : Embedding 失败/熔断(仅词法可用)

    GraphBuilding --> Ready : 实体与关系抽取完成(或配置关闭跳过)
    GraphBuilding --> DegradedReady : 图谱抽取超时/限流(不阻塞检索)

    DegradedReady --> Ready : BackfillWorker 错峰补齐成功
    Failed --> Queued : 人工/定时重试
    Ready --> [*]
```

### 3.3 核心设计模式类图（策略 + 适配器 + 状态机）

```mermaid
classDiagram
    class DocumentIngestionStateMachine {
        +CurrentState IngestionState
        +TransitionTo(IngestionState next, string reason)
        +MarkDegraded(string stage, string reason)
        +MarkFailed(string stage, Exception ex)
    }

    class IIngestionRoutingStrategy {
        <<interface>>
        +ResolveMode(int estimatedChunks, bool hasOcr) IngestionMode
    }
    class AdaptiveIngestionRoutingStrategy {
        +SyncChunkThreshold int
        +ResolveMode(...) IngestionMode
    }

    class ISearchExecutionStrategy {
        <<interface>>
        +CanRunSecondHop(SearchExecutionContext ctx) bool
        +CanRunEarlyExit(SearchExecutionContext ctx) bool
    }
    class FallbackShortCircuitSearchStrategy {
        +CanRunSecondHop(ctx) bool
        +CanRunEarlyExit(ctx) bool
    }
    class SingleDocumentFastPathStrategy {
        +CanRunSecondHop(ctx) bool
        +CanRunEarlyExit(ctx) bool
    }

    class ITraceStorageAdapter {
        <<interface>>
        +WriteBatchAsync(batch, ct)
        +QueryAsync(filter, ct)
    }
    class SqliteTraceStorageAdapter
    class JsonlFileTraceStorageAdapter

    class ITraceSamplingStrategy {
        <<interface>>
        +ShouldPersist(TraceEnvelope env, TracePersistenceState state)
    }
    class PipelineAwareSamplingStrategy {
        +ShouldPersist(...)
    }

    IIngestionRoutingStrategy <|.. AdaptiveIngestionRoutingStrategy
    ISearchExecutionStrategy <|.. FallbackShortCircuitSearchStrategy
    ISearchExecutionStrategy <|.. SingleDocumentFastPathStrategy
    ITraceStorageAdapter <|.. SqliteTraceStorageAdapter
    ITraceStorageAdapter <|.. JsonlFileTraceStorageAdapter
    ITraceSamplingStrategy <|.. PipelineAwareSamplingStrategy
```

### 3.4 入库与搜索解耦协同与抖动抑制时序图

```mermaid
sequenceDiagram
    participant U as 用户/Agent
    participant Ingest as KnowledgeBaseService
    participant Route as AdaptiveIngestionRoutingStrategy
    participant DB as kb.db / bm25.db
    participant BG as BackfillWorkers (向量/图谱)
    participant Trace as TracePersistenceWorker

    U->>Ingest: CreateDocument (小文档 <= 32 chunks)
    Ingest->>Route: ResolveMode(chunks=2)
    Route-->>Ingest: SyncLexical + AsyncVectorGraph
    Ingest->>DB: 写入 chunks + 同步直写 FTS (gen=latest)
    Ingest->>Trace: TryRecord(IngestionTrace, 100%采样, 非阻塞)
    Ingest-->>U: 201 Created (立即可搜，0 Stale 降级)
    Note over BG: 后台错峰限速执行 Embedding & 图谱抽取<br/>每批间 yield 50ms，避免抢占搜索 IO

    U->>DB: Search(documentIds=[docA])
    Note over DB: FTS=Fresh -> 走单书快路径<br/>若遇 Stale -> 短路跳过早停与二跳
    DB->>Trace: TryRecord(SearchTrace, 含 Assembly Span 与真实 status)
```

---

## 4. 全流程抖动（Jitter）专项治理

| 链路环节 | 抖动源 | 治理措施 | 量化目标 |
| :--- | :--- | :--- | :--- |
| **入库切片 & BM25 写入** | 大文档一次性写入数百 Chunk 与 FTS 事务，锁死 `kb.db` / `bm25.db` 导致并发搜索排队 | ① **小文档（`<=32` chunks）**同步直写，消除首查 `Stale`；② **大文档（`>32` chunks）**按每批 `64` chunks 分事务提交，批间 `Task.Delay(30ms)` 让出读写锁 | 并发搜索 `kb.lease` 锁等待 **< 10ms** |
| **向量推理 & 图谱抽取** | 后台 `EntityExtractionBackfillWorker` / Embedding 批量任务占满 CPU/GPU，拖慢在线搜索 | 后台 Worker 引入**并发度上限（`MaxDegreeOfParallelism = 1`）+ 在线检索优先退避（ActiveSearchCount > 0 时自动减速）** | 入库期间在线搜索 P95 增幅 **< 15%** |
| **搜索降级抖动（P1/P2）** | `like-fallback` 后继续执行 `early-exit`（7ms）与无效二跳 FTS（7ms） | `FallbackShortCircuitSearchStrategy` 在 `usedLikeFallback == true` 时立即短路跳过早停与二跳；优化 `early-exit` 避免重复分词 | 降级场景延迟直接降低 **~35% ~ 40%** |
| **入库追踪写放大抖动** | 若按每个 Chunk 打 Span，一本 1000-chunk 的书会产生上千 Span 撑爆通道与 DB | **粗粒度阶段 Span 铁律**：每篇文档/作业仅 1 条 Trace、固定 `6~10` 个阶段 Span（`ingest.parse` / `ingest.chunk` / `ingest.bm25` / `ingest.embed` / `ingest.graph`），数量放入 `InputCount` / `OutputCount` | 单条入库 Trace 体积 **< 2 KB**，零 LOH 抖动 |
| **追踪持久化自身抖动** | 高频搜索 + 批量入库同时写入 `search_traces.db` | 复用现有 `TracePersistenceWorker`：`BoundedChannel(1024)` + 微批单事务 + `PipelineAwareSamplingStrategy`（入库 100% 采样，搜索按尾部采样，高水位自动收紧搜索正常采样） | 持久化对主流程 P99 增幅 **< 0.5ms** |

---

## 5. 与现有功能的交叉影响与隔离矩阵

| 现有模块 | 潜在交叉影响 | 隔离与兼容方案 |
| :--- | :--- | :--- |
| **`SqliteKnowledgeBaseStore.cs`（词法检索）** | 短路跳过二跳逻辑若误判，可能影响正常 FTS 多跳召回（如「青云探测器 → 星海」二跳） | 短路条件**严格限定为 `usedLikeFallback == true`**；正常 `Fresh` 索引下二跳行为 100% 保持不变 |
| **`search_traces.db` Schema** | 已有运行中的 `search_traces.db` 表结构，新增字段不能破坏旧库升级 | 在 `SqliteTraceStorageAdapter.InitializeAsync` 中执行幂等增量迁移（`ALTER TABLE search_traces ADD COLUMN ...` 检测列存在性）：新增 `pipeline_type`（默认 `'search'`）、`document_id`、`scope_kind`（`all` / `kb` / `single_doc` / `path_prefix`） |
| **`KnowledgeBaseSearchController`** | 透传 `Status = "degraded"` 与 `DegradeReason` | 仅更新持久化 `TraceEnvelope` 的 `Status` / `DegradeReason`，**不改变** HTTP 响应体契约与状态码 |
| **现有 29 项前端单测 & 13 项 LWT 插件单测** | `TimingChain` 新增 `SpanCategory.Assembly` Span | `TimingWaterfall.js` 已原生支持 `Assembly` 分类着色（`#64748b`），零破坏 |
| **LWT 插件 `reference-rag` 健康检查** | 入库 Worker 忙碌或追踪库异常 | 入库与追踪均不阻塞 `/health` 端点；`Draining` 停机排空维持 `3s` 硬上限 |

---

## 6. 软件工程全流程实施与验收计划

### 6.1 分阶段实施路线图

| 阶段 | 核心改造 | 涉及文件 | 预期收益 |
| :--- | :--- | :--- | :--- |
| **Stage 1：搜索热路径优化与追踪补全** | ① `like-fallback` 短路跳过 `early-exit` 与无效二跳；② 补齐 `SpanCategory.Assembly` 结果装配 Span；③ 控制器透传 `degraded` 状态与 `scope_kind` / `document_id` | `SqliteKnowledgeBaseStore.cs`、`KnowledgeBaseSearchService.cs`、`KnowledgeBasesController.cs` | 降级延迟降 ~39%，孤儿时间降到 < 5%，降级可精准筛选 |
| **Stage 2：小文档同步 FTS 与 `early-exit` 轻量化** | ① `AdaptiveIngestionRoutingStrategy`（`chunks <= 32` 同步直写 FTS）；② 排查并轻量化 `early-exit` 7ms 开销 | `KnowledgeBaseService.cs`、`SqliteKnowledgeBaseStore.cs` | 消除小文档刚入库首查 `Stale` 降级 |
| **Stage 3：入库全流程粗粒度追踪接入** | ① `search_traces.db` 幂等新增 `pipeline_type` / `document_id` / `scope_kind`；② `DocumentIngestionStateMachine` + `KnowledgeBaseJobWorker` / `LexicalIndexBackfillWorker` / `EntityExtractionBackfillWorker` 接入阶段 Span；③ 新增 `GET /api/performance/search-traces?pipelineType=ingestion&documentId=...` | `SqliteTraceStorageAdapter.cs`、`TracePersistenceModels.cs`、`KnowledgeBaseJobWorker.cs` 等 | 打通「入库 → 切片 → BM25 → 向量 → 图谱 → 搜索」端到端复盘闭环 |

### 6.2 验收标准（DoD）

1. **搜索优化验收**：
   - `Stale` 降级场景下，`TimingChain` 不再出现无效二跳 `kb.fts.match (out=0)`，且 `search_traces.status == "degraded"`。
   - 正常 `Fresh` 索引下，双书多跳 BM25 回归测试 100% 通过（`Hop=2` 召回不受影响）。
   - `UnattributedMs` 占比从 `22%` 降至 **`< 5%`**。
2. **入库与衔接验收**：
   - 新建小文档（`<= 32` chunks）后立即搜索，**首次搜索即命中 `Fresh` 索引（0 降级）**。
   - 通过 `GET /api/performance/search-traces?pipelineType=ingestion&kbId=...` 可查到完整入库阶段耗时（Parse / Chunk / BM25 / Embed / Graph）。
3. **抖动与稳定性验收**：
   - 大文档批量入库期间并发执行书库搜索，`kb.lease` 锁等待 < 10ms，LWT 插件持续 `HEALTHY`（连续失败 0 次）。
   - `pfd71` 远端 `ReferenceRAG (Remote/Slim)` 编译 0 错误，现有前端与插件回归全绿。
