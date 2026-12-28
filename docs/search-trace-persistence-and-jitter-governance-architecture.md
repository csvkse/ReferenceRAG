# ReferenceRAG 搜索链路追踪持久化与抖动治理架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **关联现状**：`Infrastructure/ReferenceRAG.Infrastructure/Tracing/TimingChain.cs`、`SearchTrace.cs`、`wwwroot/app/components/TimingWaterfall.js`  
> **设计目标**：在不影响检索主链路延迟、不引入重型外部依赖的前提下，实现搜索链路追踪（`TimingChain`）的服务端持久化、复盘检索与对比分析，系统性治理 IO/并发/GC/存储抖动，并严格隔离与现有核心功能的交叉影响。

---

## 1. 结论与背景

### 1.1 可行性结论

**完全可行，且可基于现有本地基础设施低成本、高可靠落地。**

当前 ReferenceRAG 已具备完整的请求级耗时链采集（`SearchTimeline` / `TimingChainBuilder`）、Rougamo AOP 阶段统计（`SearchPhaseCollector`）、OpenTelemetry `ActivitySource("ReferenceRAG.Search")` 埋点及前端交互式瀑布图（`TimingWaterfall.js`）。目前的短板在于：

1. 历史追踪仅保存在浏览器 `localStorage`（最多 50 条脱敏摘要），**跨设备、跨用户、服务端异常现场无法集中回溯**；
2. 进程重启后内存态 `SearchPhaseCollector` 直方图归零；
3. 尚未连接外部 OTLP Collector，也缺乏本地持久化的服务端慢查询/降级复盘能力。

### 1.2 核心设计约束

1. **主链路零阻塞铁律**：追踪持久化属于观测旁路（Observability Side-Channel），**严禁**在检索热路径上同步写盘、同步序列化大 JSON 或等待数据库锁。
2. **Alpine musl 轻量容器兼容**：`ReferenceRAG.Infrastructure.csproj` 在 `GpuBackend == 'remote'`（`REFERENCERAG_REMOTE_SLIM`）下运行于 Alpine musl 容器，**禁止引入额外 glibc-only 原生动态库**。
3. **与业务库物理隔离**：沿用 `StorageExtensions.cs` 既有的分库模式（`vectors.db` / `bm25.db` / `graph.db` / `query_stats.db` / `auth.db` / `catalog.db`），追踪数据必须独立建库，避免与检索/索引争抢 SQLite 写锁。
4. **可插拔与渐进演进**：通过适配器与策略模式，默认零运维开箱即用（独立 SQLite WAL），同时保留一键对接业界 OTLP 生态（Jaeger / Grafana Tempo / Aspire Dashboard）的能力。

---

## 2. 本地基础设施调研与业界主流方案选型

### 2.1 本地现有基础设施盘点

| 基础设施 | 现有组件 / 包 | 版本 / 状态 | 复用价值 |
| :--- | :--- | :--- | :--- |
| **嵌入式关系存储** | `Microsoft.Data.Sqlite` | `10.0.12`（已集成，WAL 模式成熟） | **极高**：零新增依赖，跨 Windows/Linux/Alpine，支持 JSON 函数与复合索引 |
| **无锁异步队列** | `System.Threading.Channels` | .NET 10 BCL 内置 | **极高**：`BoundedChannel` 原生支持背压与 `DropOldest` / `TryWrite` |
| **受管后台任务** | `BackgroundService` + `PeriodicTimer` | 已有 8+ 宿主 Worker 范式 | **极高**：天然接入 ASP.NET Core 优雅停机（`HostOptions.ShutdownTimeout`） |
| **链路埋点标准** | `System.Diagnostics.ActivitySource` | 已在 `SearchTrace.cs` 初始化 | **高**：可直接被 OTLP Exporter 订阅，无需重写业务埋点 |
| **结构化日志** | `Serilog.Sinks.File` | `7.0.0`（已集成） | **中**：适合作为降级兜底或冷日志输出 |
| **前端可视化** | `TimingWaterfall.js` | 已支持瀑布图、对比、慢查询筛选 | **极高**：复用现有数据结构，仅需将数据源从 `localStorage` 升级为 API + 本地回退 |

### 2.2 第三方库与业界主流方案对比

| 方案 | 典型代表 | 优势 | 劣势 / 适配风险 | 定位结论 |
| :--- | :--- | :--- | :--- | :--- |
| **独立 SQLite WAL 分库** | `Microsoft.Data.Sqlite`（`search_traces.db`） | 零额外进程、零新增依赖、支持复杂 SQL 筛选/聚合/对比、兼容 Alpine musl | 单机写入吞吐有上限（需微批与 WAL 治理） | **✅ 默认主适配器（Phase 1）** |
| **NDJSON 滚动文件 + Gzip** | 自研轻量流写 / `Serilog` | 极低写放大、适合冷归档与离线排查 | 不支持高效条件检索与分页 | **✅ 降级兜底 / 归档适配器（Phase 2）** |
| **OpenTelemetry OTLP** | `OpenTelemetry.Exporter.OpenTelemetryProtocol` -> Jaeger / Grafana Tempo / .NET Aspire Dashboard | 业界事实标准、分布式跨服务关联、生态完善 | 需部署外部 Collector/后端；纯托管包兼容 Alpine | **✅ 可选外部导出适配器（Phase 3）** |
| **DuckDB / LiteDB** | `DuckDB.NET` / `LiteDB` | 分析型压缩或文档存储 | DuckDB 含 glibc 原生库与 Alpine musl 冲突；LiteDB 并发弱于 SQLite WAL | **❌ 不采用** |
| **ClickHouse / Elasticsearch** | 独立集群 | 海量日志/Trace 分析 | 运维重量级，与单机/内嵌插件定位背离 | **❌ 不作为内置依赖（通过 OTLP 间接对接）** |

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 端到端数据流架构

```mermaid
flowchart TD
    subgraph HotPath["检索热路径（零阻塞，微秒级）"]
        A["AIQueryController / KnowledgeBasesController"] --> B["SearchTimeline.Complete()"]
        B --> C["ITraceRecorder.TryRecord(TraceEnvelope)"]
        C --> D{"ITraceSamplingStrategy<br/>(尾部采样 / 速率控制)"}
        D -- "丢弃(正常快查询采样外)" --> Z["仅更新内存计数指标"]
        D -- "保留(异常/降级/慢查询/命中采样)" --> E["BoundedChannel&lt;TraceEnvelope&gt;<br/>(TryWrite 非阻塞入队)"]
    end

    subgraph BackgroundPipeline["受管后台消费管线（TracePersistenceWorker）"]
        E --> F["微批聚合器<br/>(BatchSize=64 或 FlushInterval=500ms)"]
        F --> G["ITraceSanitizationStrategy<br/>(脱敏 / Payload 预算裁剪)"]
        G --> H["TracePersistenceStateMachine<br/>(健康 / 背压 / 降级 / 熔断 / 恢复 / 排空)"]
        H --> I["ITraceStorageAdapter"]
    end

    subgraph Adapters["可插拔存储适配器层"]
        I --> J["SqliteTraceStorageAdapter<br/>(data/system/search_traces.db)"]
        I --> K["JsonlFileTraceStorageAdapter<br/>(降级 / 冷归档)"]
        I --> L["OtlpTraceExportAdapter<br/>(可选外部 Collector)"]
    end

    subgraph Maintenance["低频维护任务（独立调度，错峰执行）"]
        M["ITraceRetentionStrategy<br/>(TTL + 配额 + 分批清理)"] --> J
        N["WAL Passive Checkpoint"] --> J
    end

    subgraph QueryUI["复盘与排查入口"]
        O["GET /api/performance/search-traces"] --> J
        P["TimingWaterfall.js<br/>(服务端分页 + 本地回退)"] --> O
    end
```

### 3.2 核心设计模式类图

```mermaid
classDiagram
    class ITraceRecorder {
        <<interface>>
        +TryRecord(TraceEnvelope envelope) bool
        +GetHealthSnapshot() TracePersistenceHealth
    }

    class TracePersistenceStateMachine {
        -TracePersistenceState _state
        -int _consecutiveFailures
        -DateTimeOffset _circuitOpenedAt
        +CurrentState TracePersistenceState
        +OnEnqueueSuccess(double queueFillRatio)
        +OnEnqueueDropped()
        +OnFlushSuccess(int count, long elapsedMs)
        +OnFlushFailure(Exception ex)
        +BeginDrain()
        +CompleteStop()
    }

    class ITraceSamplingStrategy {
        <<interface>>
        +ShouldPersist(TraceEnvelope envelope, TracePersistenceState state) SamplingDecision
    }

    class TailBasedSamplingStrategy {
        +SlowThresholdMs long
        +NormalSampleRate double
        +ShouldPersist(...) SamplingDecision
    }

    class ITraceSanitizationStrategy {
        <<interface>>
        +Sanitize(TraceEnvelope envelope) SanitizedTraceRecord
    }

    class DefaultTraceSanitizationStrategy {
        +MaxSpans int
        +MaxPayloadBytes int
        +MaskQueryText bool
        +Sanitize(...) SanitizedTraceRecord
    }

    class ITraceRetentionStrategy {
        <<interface>>
        +RetentionDays int
        +MaxDatabaseSizeMb int
        +PurgeBatchSize int
        +ExecuteCleanupAsync(ITraceStorageAdapter adapter, CancellationToken ct) Task
    }

    class ITraceStorageAdapter {
        <<interface>>
        +Name string
        +InitializeAsync(CancellationToken ct) Task
        +WriteBatchAsync(IReadOnlyList~SanitizedTraceRecord~ batch, CancellationToken ct) Task
        +QueryAsync(TraceQueryFilter filter, CancellationToken ct) Task~TracePageResult~
        +GetByTraceIdAsync(string traceId, CancellationToken ct) Task~TraceDetailResult~
        +PurgeExpiredAsync(DateTimeOffset cutoff, int maxRows, CancellationToken ct) Task~int~
        +TryCheckpointAsync(CancellationToken ct) Task
    }

    class SqliteTraceStorageAdapter
    class JsonlFileTraceStorageAdapter
    class OtlpTraceExportAdapter
    class CompositeTraceStorageAdapter

    ITraceRecorder --> TracePersistenceStateMachine
    ITraceRecorder --> ITraceSamplingStrategy
    ITraceSamplingStrategy <|.. TailBasedSamplingStrategy
    ITraceSanitizationStrategy <|.. DefaultTraceSanitizationStrategy
    ITraceStorageAdapter <|.. SqliteTraceStorageAdapter
    ITraceStorageAdapter <|.. JsonlFileTraceStorageAdapter
    ITraceStorageAdapter <|.. OtlpTraceExportAdapter
    ITraceStorageAdapter <|.. CompositeTraceStorageAdapter
    CompositeTraceStorageAdapter o-- ITraceStorageAdapter
```

### 3.3 持久化生命周期有限状态机（FSM）

为彻底避免磁盘满、IO 抖动或写入异常反噬主检索服务，持久化子系统由显式状态机 `TracePersistenceStateMachine` 驱动：

```mermaid
stateDiagram-v2
    [*] --> Initializing
    Initializing --> Healthy : Adapter初始化成功
    Initializing --> CircuitOpen : 初始化失败(写权限/磁盘异常)

    Healthy --> Backpressure : 队列水位 >= 70%
    Healthy --> Degraded : 单次落盘慢(>500ms) 或 连续失败1~2次

    Backpressure --> Healthy : 队列水位 <= 40% 且落盘正常
    Backpressure --> Degraded : 队列满发生丢弃 或 连续失败

    Degraded --> Healthy : 连续3次落盘成功且耗时正常
    Degraded --> CircuitOpen : 连续失败 >= 5次 或 磁盘配额耗尽

    CircuitOpen --> Recovering : 冷却窗口到期(默认30s，指数退避上限5m)
    Recovering --> Healthy : 探针批次写入成功
    Recovering --> CircuitOpen : 探针失败(退避加倍)

    Healthy --> Draining : 收到 ApplicationStopping
    Backpressure --> Draining : 收到 ApplicationStopping
    Degraded --> Draining : 收到 ApplicationStopping
    CircuitOpen --> Stopped : 收到 ApplicationStopping(跳过落盘)
    Recovering --> Stopped : 收到 ApplicationStopping

    Draining --> Stopped : 队列排空完成 或 达到排空超时(默认3s)
    Stopped --> [*]
```

#### 状态行为守卫表

| 状态 | 入队行为 | 采样策略动态调整 | 存储写入行为 | 对主检索链路影响 |
| :--- | :--- | :--- | :--- | :--- |
| `Healthy` | 正常 `TryWrite` | 标准尾部采样 | 正常微批写入主适配器 | **0 阻塞** |
| `Backpressure` | 正常 `TryWrite` | **自动收紧**：仅保留异常/降级/慢查询，正常查询采样率降为 0 | 增大批次上限（64 -> 128），缩短无谓等待 | **0 阻塞** |
| `Degraded` | 正常 `TryWrite` | 仅保留异常与严重慢查询（`> 2x` 阈值） | 若配置了 `JsonlFile` 兜底则切换写入，否则限速重试 | **0 阻塞** |
| `CircuitOpen` | **短路跳过**（仅计 `DroppedCircuitOpen`） | 全量跳过持久化 | 停止所有写盘，释放 IO | **0 阻塞、0 IO** |
| `Recovering` | 允许极少量探针入队 | 仅放行 1 个探针批次 | 执行单批探针写入验证存储恢复 | **0 阻塞** |
| `Draining` | 拒绝新入队 | — | 限时（3s）将队列剩余数据刷盘后关闭连接 | 不拖慢容器优雅停机 |

---

## 4. 抖动（Jitter）系统性治理方案

围绕链路追踪持久化最容易引发的 **5 类真实抖动源**，制定针对性治理措施：

### 4.1 抖动源与治理对照表

| 抖动类型 | 典型诱因 | 治理机制 | 量化目标 |
| :--- | :--- | :--- | :--- |
| **1. 主路径写盘抖动** | 请求线程同步写 SQLite 或等待 `SemaphoreSlim` | `BoundedChannel<TraceEnvelope>(capacity: 1024)` + `TryWrite` 非阻塞投递；主线程零 await IO | 主链路 P99 额外开销 **< 0.5 ms** |
| **2. 突发流量/重试风暴抖动** | 批量压测或 Agent 循环检索瞬间涌入数百请求 | **尾部采样（Tail-Based Sampling）**：异常/降级/慢查询/冷启动 100% 保留；正常快查询按比例（默认 10%~20%）+ 令牌桶限流；队列高水位自动收紧 | 突发 200 QPS 下内存占用 **< 16 MB**，零 OOM |
| **3. SQLite WAL Checkpoint 与 fsync 抖动** | 逐条提交事务导致频繁 fsync；或 WAL 膨胀触发自动 `FULL` Checkpoint 阻塞写 | ① **微批事务**：每 64 条或 500ms 合并一次 `BEGIN IMMEDIATE ... COMMIT`；② `PRAGMA synchronous = NORMAL`；③ `PRAGMA busy_timeout = 1500`；④ 独立低频 `PRAGMA wal_checkpoint(PASSIVE)` | 写放大降低 **90%+**，单批落盘 **< 15 ms** |
| **4. 历史清理长事务抖动** | 定时 `DELETE FROM search_traces WHERE created_at < ?` 一次删数万行锁库数秒 | **分批淘汰（Chunked Purge）**：每次最多删 `500` 行（按 `rowid`/`created_at` 索引），批间 `Task.Delay(50ms)` 让出 IO；仅在空闲窗口执行增量 `PRAGMA incremental_vacuum` | 清理期间查询与写入无感知抖动 |
| **5. 序列化与大对象 GC 抖动** | 在请求线程序列化数百个 Span 到大字符串，触发 LOH（>85KB）分配与 Gen2 GC | ① 序列化全部下沉到后台单消费者线程；② **Payload 预算裁剪**：单条 Trace 最多保留 `128` 个 Span，单 Span `Detail` 截断至 `512` 字符，超限记录 `truncated=true`；③ 超过 `8KB` 的 `spans_json` 使用 `GZip` 压缩存入 `BLOB` | 消除 LOH 尖刺，单条存储均值 **1.5 ~ 4 KB** |

### 4.2 写入与熔断交互时序图

```mermaid
sequenceDiagram
    participant API as Search/AIQuery Controller
    participant Rec as TraceRecorder
    participant Ch as BoundedChannel(1024)
    participant W as TracePersistenceWorker
    participant FSM as StateMachine
    participant DB as SqliteTraceStorageAdapter

    API->>Rec: TryRecord(envelope)
    Rec->>FSM: 读取 CurrentState
    alt State == CircuitOpen
        Rec-->>API: false (立即短路，耗时 <1us)
    else 可采样
        Rec->>Rec: TailBasedSamplingStrategy.ShouldPersist()
        Rec->>Ch: Writer.TryWrite(envelope)
        Rec-->>API: true (耗时 <50us)
    end

    loop 微批循环 (64条 或 500ms)
        W->>Ch: 批量读取 envelopes
        W->>W: Sanitize + 预算裁剪 + 可选Gzip
        W->>DB: WriteBatchAsync(batch) [单事务]
        alt 写入成功
            DB-->>W: OK (elapsedMs)
            W->>FSM: OnFlushSuccess(count, elapsedMs)
        else SQLite忙/磁盘满/IO异常
            DB-->>W: Exception
            W->>FSM: OnFlushFailure(ex)
            Note over FSM: 连续失败>=5 -> 切换 CircuitOpen<br/>启动30s冷却退避
        end
    end
```

---

## 5. 与现有功能的交叉影响分析与隔离矩阵

| 现有模块 / 功能 | 潜在交叉影响 | 隔离与兼容策略 |
| :--- | :--- | :--- |
| **`SearchTrace.cs` (Rougamo AOP + `BoundedHistogram`)** | 已有 `/api/performance/search-trace` 返回内存直方图；若新持久化接管该端点会破坏现有前端/监控契约 | **严格共存、职责正交**：保留 `/api/performance/search-trace` 不变；新增 `/api/performance/search-traces`（复数）提供持久化明细检索、详情与对比 |
| **`TimingChain.cs` (`SearchTimeline`)** | `TimingChainBuilder.Complete()` 在请求结束时生成不可变对象；若持久化层修改其字段会引发并发竞争 | `TimingChain` 交由持久化层前视为**只读快照**；脱敏与裁剪仅作用于新构造的 `SanitizedTraceRecord` |
| **业务 SQLite 库（`vectors.db` / `bm25.db` / `graph.db` / `catalog.db` / `kb.db`）** | 若共用 `SharedSqliteConnection` 或同库建表，追踪写入会阻塞向量/BM25/知识库读写 | **物理分库**：新建 `data/system/search_traces.db`，独立连接、独立 `SemaphoreSlim`、独立 WAL 文件，与所有业务库零锁竞争 |
| **`QueryStatsService` (`query_stats.db`)** | `query_stats.db` 已记录查询计数与基础统计，易出现边界模糊 | **职责清晰划分**：`query_stats.db` 负责轻量聚合指标（高频计数）；`search_traces.db` 负责单次请求的完整 Span 瀑布图、归因与复盘 |
| **`AIQueryController` & `KnowledgeBasesController`** | 正常返回、混合降级（`vector_coverage_incomplete`）、`SearchCapabilityException` 及未捕获异常均需落盘 | 在控制器统一收口点（`finally` 或统一结果包装器）调用 `TryRecord`，确保**失败与降级链路 100% 捕获** |
| **前端 `TimingWaterfall.js` (`localStorage` 50 条)** | 现有测试 `search-trace.test.mjs` 依赖本地历史与脱敏逻辑 | 前端采取**双源渐进策略**：优先请求服务端 `/api/performance/search-traces`，服务端关闭或离线时自动回退到 `localStorage`，保持现有 29 项前端单测 100% 兼容 |
| **LWT 插件 `plugins/reference-rag`（热更新 / 健康检查 / 卷配额）** | ① 插件重启时若排空过慢会触发 `stop` 超时；② 追踪库故障若导致 `/health` 返回 500 会触发插件 FSM 误判 `RECOVERING`；③ 追踪库无限增长会撑爆容器卷 | ① `Draining` 超时硬上限 `3s`（远小于插件停止超时）；② 追踪持久化健康状态**仅上报为可观测子项（`degraded`）**，**绝不拉低 `/health` HTTP 200**；③ 默认磁盘配额上限 `256 MB` + `14 天` TTL 自动淘汰 |
| **隐私与安全（脱敏）** | 知识库查询词可能含业务敏感信息，落盘后存在泄露风险 | 默认开启 `DefaultTraceSanitizationStrategy`：支持配置 `QueryStorageMode = Plain | Masked | Sha256Only`（生产/共享环境默认 `Masked`，仅保留前 4 字 + 长度 + 哈希）；剥离任何 Token/ApiKey 字段 |

---

## 6. 数据库 Schema 与 REST API 契约

### 6.1 SQLite Schema（`data/system/search_traces.db`）

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA busy_timeout = 1500;
PRAGMA auto_vacuum = INCREMENTAL;
PRAGMA temp_store = MEMORY;

CREATE TABLE IF NOT EXISTS search_traces (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    trace_id            TEXT    NOT NULL UNIQUE,
    created_at_utc      INTEGER NOT NULL,          -- Unix 毫秒时间戳，便于范围查询与清理
    endpoint            TEXT    NOT NULL,          -- e.g. /api/ai/query, /api/knowledge-bases/{id}/search
    kb_id               TEXT    NULL,              -- 关联知识库 ID（可空）
    search_mode         TEXT    NOT NULL,          -- hybrid / lexical / vector / title_first
    status              TEXT    NOT NULL,          -- ok / degraded / error
    degrade_reason      TEXT    NULL,              -- e.g. vector_coverage_incomplete / mock_embedding
    error_code          TEXT    NULL,
    error_message       TEXT    NULL,
    query_preview       TEXT    NULL,              -- 脱敏后查询摘要
    query_hash          TEXT    NULL,              -- SHA-256 前16位，便于同查询复盘对比
    total_ms            INTEGER NOT NULL,
    pure_retrieval_ms   INTEGER NOT NULL,
    model_load_ms       INTEGER NOT NULL,
    cold_start_ms       INTEGER NOT NULL,
    index_build_ms      INTEGER NOT NULL,
    lock_wait_ms        INTEGER NOT NULL,
    io_ms               INTEGER NOT NULL,
    cpu_ms              INTEGER NOT NULL,
    unattributed_ms     INTEGER NOT NULL,
    verdict             TEXT    NULL,              -- 正常 / 冷启动 / 模型推理 / 锁竞争 / 词法索引构建
    result_count        INTEGER NOT NULL DEFAULT 0,
    max_hop             INTEGER NOT NULL DEFAULT 1,
    span_count          INTEGER NOT NULL DEFAULT 0,
    is_truncated        INTEGER NOT NULL DEFAULT 0,
    payload_encoding    TEXT    NOT NULL DEFAULT 'json', -- json / gzip+json
    spans_payload       BLOB    NOT NULL,          -- TimingSpan[] + 扩展元数据
    schema_version      INTEGER NOT NULL DEFAULT 1
);

-- 核心复盘索引：按时间倒序分页、慢查询筛选、异常/降级过滤、同查询历史对比
CREATE INDEX IF NOT EXISTS idx_traces_created_at   ON search_traces(created_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_traces_status_time  ON search_traces(status, created_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_traces_total_ms     ON search_traces(total_ms DESC, created_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_traces_kb_time      ON search_traces(kb_id, created_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_traces_query_hash   ON search_traces(query_hash, created_at_utc DESC);
```

### 6.2 服务端 REST API 契约

| 方法与路径 | 用途 | 关键参数 / 返回 |
| :--- | :--- | :--- |
| `GET /api/performance/search-traces` | 分页查询历史追踪摘要（不返回大 `spans_payload`） | `kbId`, `status`, `verdict`, `minTotalMs`, `queryHash`, `fromUtc`, `toUtc`, `page`, `pageSize`（上限 100） |
| `GET /api/performance/search-traces/{traceId}` | 获取单条完整链路详情（自动解压 `spans_payload`） | 返回完整 `TimingChain` + 请求上下文元数据 |
| `GET /api/performance/search-traces/compare` | 双链路对比（复盘优化前后差异） | `leftTraceId`, `rightTraceId` -> 返回各阶段耗时 Diff 与 Verdict 变化 |
| `GET /api/performance/search-traces/health` | 观测持久化子系统自身状态 | FSM 当前状态、队列水位、累计写入/丢弃/熔断次数、DB 体积（MB） |
| `DELETE /api/performance/search-traces` | 手动按时间或全量清理（需管理员权限） | `beforeUtc` 或 `all=true` |

---

## 7. 软件工程全流程实施与验收计划

### 7.1 分阶段里程碑

| 阶段 | 交付内容 | 风险等级 | 依赖 |
| :--- | :--- | :--- | :--- |
| **Phase 0：契约与骨架** | 定义 `TracePersistenceOptions`、`ITraceRecorder`、`ITraceStorageAdapter`、策略接口与 `TracePersistenceStateMachine` + 单元测试 | 低 | 无 |
| **Phase 1：SQLite WAL 主通道** | 实现 `SqliteTraceStorageAdapter`、`TracePersistenceWorker`（微批 + 优雅排空）、`TailBasedSamplingStrategy`、`DefaultTraceSanitizationStrategy`；接入 `AIQueryController` & `KnowledgeBasesController` | 中 | Phase 0 |
| **Phase 2：复盘 API + 前端升级 + 兜底适配** | 新增 `/api/performance/search-traces*` 端点；`TimingWaterfall.js` 支持服务端历史检索/对比与本地回退；实现 `JsonlFileTraceStorageAdapter` 降级兜底与分批清理任务 | 中 | Phase 1 |
| **Phase 3：OTLP 生态可选接入** | 新增 `OtlpTraceExportAdapter`（基于配置开关启用），将现有 `ActivitySource("ReferenceRAG.Search")` 导出至 Jaeger / Tempo / Aspire Dashboard | 低 | Phase 0 |

### 7.2 测试与压测验收标准

1. **单元测试（状态机与策略）**：
   - FSM 全状态转移覆盖（含连续失败熔断、冷却指数退避、探针恢复、`Draining` 超时保护）。
   - 尾部采样验证：异常、降级、慢查询、冷启动 100% 命中；高水位 `Backpressure` 下自动收紧正常采样。
   - 脱敏与预算裁剪验证：超 `128` Span 或超体积上限时正确截断并标记 `is_truncated = 1`。
2. **并发与抖动基准测试（`PerfTestRunner`）**：
   - 对比开启/关闭持久化时的 200 QPS 混合检索压测：主链路 P99 延迟增幅 **< 1 ms**。
   - 模拟磁盘只读 / SQLite 锁定故障：验证 5 次失败内进入 `CircuitOpen`，主检索接口 100% 返回 HTTP 200 且无延迟尖刺。
   - 模拟 `SIGTERM` 优雅停机：验证队列中已入队 Trace 在 3s 内完成刷盘落库，进程按时退出。
3. **真机与跨仓库回归验收（pfd71）**：
   - 远端构建 `REFERENCERAG_REMOTE_SLIM`（Alpine musl）0 编译错误、0 原生库缺失。
   - 触发一次多跳 BM25 检索 + 一次降级检索 + 一次异常检索，重启 ReferenceRAG 子进程后，通过 `/api/performance/search-traces` 仍可完整查询并渲染瀑布图。
   - LWT 插件 `reference-rag` 连续健康检查保持 `HEALTHY`（连续失败 0 次）。

### 7.3 配置开关与回滚预案

在 `appsettings.json` 中提供细粒度总控开关，支持秒级降级或关闭：

```json
{
  "SearchTracePersistence": {
    "Enabled": true,
    "Adapter": "Sqlite",
    "FallbackAdapter": "JsonlFile",
    "DatabasePath": "data/system/search_traces.db",
    "QueueCapacity": 1024,
    "BatchSize": 64,
    "FlushIntervalMs": 500,
    "DrainTimeoutMs": 3000,
    "Sampling": {
      "SlowThresholdMs": 800,
      "NormalSampleRate": 0.2,
      "AlwaysCaptureErrors": true,
      "AlwaysCaptureDegraded": true,
      "AlwaysCaptureColdStart": true
    },
    "Sanitization": {
      "QueryStorageMode": "Masked",
      "MaxSpans": 128,
      "MaxDetailLength": 512,
      "GzipThresholdBytes": 8192
    },
    "Retention": {
      "RetentionDays": 14,
      "MaxDatabaseSizeMb": 256,
      "PurgeBatchSize": 500,
      "CleanupIntervalMinutes": 30
    }
  }
}
```

- **紧急止血**：将 `SearchTracePersistence:Enabled` 设为 `false` 并重载/重启，立即退回纯内存模式，不影响任何业务检索。
- **数据清理**：删除独立文件 `data/system/search_traces.db*` 即可彻底重置，对 `vectors.db` / `bm25.db` / `catalog.db` / `kb.db` 零影响。
