# ReferenceRAG 搜索命中记录、文档/切片反馈打分与评分融合架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **关联基础**：[search-trace-persistence-and-jitter-governance-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/search-trace-persistence-and-jitter-governance-architecture.md)、`CitationRef.Digest`、`KnowledgeBaseSearchService.cs`（`fusion.rrf` / `ScoreTrace`）  
> **设计目标**：在不影响检索 P99 延迟、不污染业务库锁的前提下，新增**搜索文件/切片命中历史记录**与**文档/切片级反馈打分及备注机制**，并将显式反馈以有界、平滑、可解释的方式接入搜索评分，帮助搜索者快速识别「优秀权威内容」与「异常/过时/乱码内容」。

---

## 1. 业务目标与核心挑战

### 1.1 核心需求
1. **搜索命中记录（Search Hit History）**：记录检索命中的文件与切片轨迹（`trace_id`、`kb_id`、`document_id`、`chunk_id`、`chunk_digest`、`rank`、`base_score`、`feedback_boost`、`final_score`），便于复盘热点文档、盲区内容与排序变化。
2. **文档 / 切片反馈打分与备注（Feedback & Annotation）**：
   - 支持**文档级**（整本书/源码文件）与**切片级**（具体段落/函数块）可选打分与备注；
   - 预设语义标签：`Excellent`（+2 精选）、`Good`（+1 优质）、`Neutral`（0 中性）、`LowQuality`（-1 低质）、`Anomaly`（-2 异常：如 `garbled` 乱码 / `outdated` 过时 / `duplicate` 重复 / `noise` 噪音）；
   - 搜索结果卡片直接向搜索者展示评分徽章、异常告警与备注摘要。
3. **接入搜索评分（Feedback-Aware Reranking）**：
   - 将文档级与切片级反馈平滑融合进 RRF 最终得分，并在 `ScoreTrace` 中显式返回 `BaseScore`、`FeedbackMultiplier`、`FeedbackLabel`，保证排序完全可解释。

### 1.2 核心工程约束
- **检索热路径零 DB IO**：评分阶段严禁同步查询 SQLite，必须走微秒级内存快照缓存。
- **防排序震荡与防刷分**：反馈只能作为**有界调制因子**（例如钳位在 `[0.55x, 1.35x]`），绝不能让无关文档仅靠高分盖过真正相关的命中。
- **重切自愈（Rechunk Resilience）**：文档重新切片后 `chunk_id` 可能变化，反馈必须同时锚定 `chunk_digest`（复用 `CitationRef.ComputeDigest`），支持自动重锚定。

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 本地现有资产复用

| 本地组件 | 现状 | 在本方案中的复用 |
| :--- | :--- | :--- |
| `Microsoft.Data.Sqlite 10.0.12` | 已采用物理分库模式（`vectors.db` / `search_traces.db`） | 新增独立 `data/system/search_feedback.db`（WAL + `synchronous=NORMAL`），与业务库和追踪库完全隔离 |
| `CitationRef.Digest` | `KnowledgeBaseSearchService` 已为每个命中切片计算内容摘要 | 作为切片反馈的跨版本内容锚点（`chunk_digest`），重切后自动重绑 |
| `ScoreTrace`（`RecallItem` / `KnowledgeEvidenceHit`） | 已透出 `Lexical` / `Vector` / `Hop` 等评分明细 | 扩展 `FeedbackMultiplier` / `FeedbackTag` / `FeedbackNotePreview`，前端零破坏展示 |
| `BoundedChannel` + `TracePersistenceWorker` 范式 | 已验证微秒级入队 + 微批落盘 + FSM 熔断 | 复用同款非阻塞通道记录 `search_hit_logs` |

### 2.2 业界主流方案借鉴

| 业界方案 | 核心机制 | 对 ReferenceRAG 的落点 |
| :--- | :--- | :--- |
| **Vespa / Elasticsearch Explicit Feedback Boosting** | 使用有界平滑函数（`tanh` / `log1p`）将显式正负反馈转为乘法增益，避免线性加权破坏相关性量纲 | 采用 `BoundedTanhBoostStrategy`，总倍率硬钳位在 `[0.55x, 1.35x]` |
| **Sourcegraph / Notion AI 质量标注与异常折叠** | 对标记为 `outdated` / `anomaly` 的内容降权并展示醒目警示徽章，而非静默硬删除（防止误标丢召回） | `Anomaly` 默认乘以 `0.55x` 降权 + 透出 `anomaly_flag`，可选开启 `excludeAnomalies=true` 硬过滤 |
| **ClickHouse / OTel 异步命中日志** | 仅异步记录 Top-K 命中摘要并按 TTL 分批淘汰，不阻塞查询响应 | `BoundedChannel` 异步微批写入 Top-10 命中记录，默认保留 14 天 + 分批清理 |

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 端到端数据流架构

```mermaid
flowchart TD
    subgraph HotRead["搜索热路径（微秒级只读，零 DB IO）"]
        Q["KnowledgeBaseSearchService"] --> F["fusion.rrf (BaseScore)"]
        F --> R["IFeedbackScoringStrategy<br/>(BoundedTanhBoostStrategy)"]
        C["InMemoryFeedbackCacheAdapter<br/>(ConcurrentDictionary O(1) 读)"] --> R
        R --> A["kb.assembly<br/>(注入 ScoreTrace.Feedback + Badge + Note)"]
        A --> Resp["返回给搜索者"]
        A -. "TryWrite Top-10 (非阻塞)" .-> Ch["BoundedChannel&lt;HitLogBatch&gt;"]
    end

    subgraph FeedbackWrite["显式反馈写入路径（低频、强一致）"]
        U["搜索者提交打分/标签/备注"] --> API["POST /api/feedback"]
        API --> FSM["FeedbackLifecycleStateMachine<br/>(Active / Updated / Stale / Reanchored / Archived)"]
        FSM --> DB["SqliteFeedbackStorageAdapter<br/>(data/system/search_feedback.db)"]
        DB --> C
    end

    subgraph HitBg["异步命中日志落盘（防抖动）"]
        Ch --> W["HitHistoryPersistenceWorker<br/>(64批 / 500ms 微批事务 + TTL 分批清理)"]
        W --> DB
    end
```

### 3.2 反馈条目生命周期有限状态机（`FeedbackLifecycleStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Active : 用户提交文档/切片打分与备注
    Active --> Active : 同评审者更新分值/标签/备注(幂等覆盖)
    Active --> StaleVersion : 文档发生 Rechunk/Sync 且原 chunk_id 消失
    StaleVersion --> Reanchored : 通过 chunk_digest 在新切片中精准重锚定
    Reanchored --> Active : 更新新 chunk_id 映射并刷新缓存
    StaleVersion --> Archived : 超过30天未命中重锚定(保留历史记录，不参与评分)
    Active --> Archived : 用户撤销/归档反馈(立即从内存缓存移除)
    Archived --> [*]
```

### 3.3 核心设计模式类图

```mermaid
classDiagram
    class IFeedbackStorageAdapter {
        <<interface>>
        +InitializeAsync(ct) Task
        +UpsertFeedbackAsync(FeedbackRecord record, ct) Task
        +LoadActiveSnapshotsAsync(ct) Task~IReadOnlyList~FeedbackAggregate~~
        +WriteHitLogsBatchAsync(IReadOnlyList~SearchHitLog~ batch, ct) Task
        +QueryHitHistoryAsync(HitHistoryFilter filter, ct) Task~HitHistoryPage~
        +PurgeExpiredHitLogsAsync(DateTimeOffset cutoff, int maxRows, ct) Task~int~
    }
    class SqliteFeedbackStorageAdapter

    class IFeedbackCacheAdapter {
        <<interface>>
        +TryGetDocumentFeedback(string kbId, string docId, out FeedbackAggregate agg) bool
        +TryGetChunkFeedback(string kbId, string chunkId, string? digest, out FeedbackAggregate agg) bool
        +ApplyUpdate(FeedbackAggregate agg) void
    }
    class InMemoryFeedbackCacheAdapter

    class IFeedbackScoringStrategy {
        <<interface>>
        +Evaluate(double baseScore, FeedbackAggregate? docFb, FeedbackAggregate? chunkFb) FeedbackScoreResult
    }
    class BoundedTanhBoostStrategy {
        +DocWeight double
        +ChunkWeight double
        +MinMultiplier double
        +MaxMultiplier double
        +Evaluate(...) FeedbackScoreResult
    }

    class FeedbackLifecycleStateMachine {
        +CurrentState FeedbackState
        +OnUpsert()
        +OnChunkMissing()
        +OnDigestReanchored()
        +OnArchive()
    }

    IFeedbackStorageAdapter <|.. SqliteFeedbackStorageAdapter
    IFeedbackCacheAdapter <|.. InMemoryFeedbackCacheAdapter
    IFeedbackScoringStrategy <|.. BoundedTanhBoostStrategy
```

### 3.4 搜索评分融合与异步命中落盘时序图

```mermaid
sequenceDiagram
    participant S as KnowledgeBaseSearchService
    participant Cache as InMemoryFeedbackCacheAdapter
    participant Score as BoundedTanhBoostStrategy
    participant Ch as BoundedChannel(HitLogs)
    participant DB as search_feedback.db

    S->>S: fusion.rrf 计算 BaseScore
    loop 对 Top-K 候选 (内存 O(1)，零锁)
        S->>Cache: TryGetDocumentFeedback / TryGetChunkFeedback
        Cache-->>S: docFb, chunkFb
        S->>Score: Evaluate(baseScore, docFb, chunkFb)
        Score-->>S: finalScore, multiplier, badge, notePreview
    end
    S->>S: 按 finalScore 重排 + 写入 ScoreTrace
    S->>Ch: Writer.TryWrite(HitLogBatch) [微秒级非阻塞]
    S-->>S: 返回搜索结果(含反馈徽章与备注)

    Note over Ch,DB: 后台微批线程 (64条/500ms) 单事务写入 search_hit_logs
```

---

## 4. 评分融合数学模型与抖动（Jitter）治理

### 4.1 有界平滑评分公式（`BoundedTanhBoostStrategy`）

对单条候选切片，综合文档级均值分 $s_{\text{doc}} \in [-2, +2]$ 与切片级均值分 $s_{\text{chunk}} \in [-2, +2]$：

$$s_{\text{eff}} = 0.35 \cdot s_{\text{doc}} \cdot \alpha(n_{\text{doc}}) + 0.65 \cdot s_{\text{chunk}} \cdot \alpha(n_{\text{chunk}})$$

其中样本置信度平滑系数 $\alpha(n) = \frac{n}{n + 1}$（防止单条反馈瞬间打满权重），时间衰减系数可选按 180 天半衰期衰减。最终乘法增益：

$$M = 1.0 + 0.35 \cdot \tanh(0.6 \cdot s_{\text{eff}}), \quad M \in [0.55,\ 1.35]$$

$$\text{FinalScore} = \text{BaseScore} \times M$$

- **优秀精选（`+2`）**：最高提升至 `1.35x`，在相关性接近的候选中优先排前；
- **异常内容（`-2` / `Anomaly`）**：最低压降至 `0.55x` 并附带 `Anomaly` 警示徽章与备注；若用户传 `excludeAnomalies=true`，则在装配前直接过滤。

### 4.2 抖动治理矩阵

| 抖动源 | 治理措施 | 量化目标 |
| :--- | :--- | :--- |
| **搜索热路径查库抖动** | 评分阶段 100% 读 `InMemoryFeedbackCacheAdapter`（`ConcurrentDictionary`），启动时一次性加载活跃反馈，写反馈时写穿更新缓存 | 搜索热路径额外开销 **< 0.1ms** |
| **高频搜索写命中日志抖动** | 仅记录 Top-10 命中；通过 `BoundedChannel(1024)` + `TryWrite` 非阻塞投递，后台每 64 条 / 500ms 单事务写入独立 `search_feedback.db` | 主链路 **0 阻塞、0 锁竞争** |
| **命中日志表膨胀抖动** | 默认保留 14 天 + 上限 256MB，复用分批淘汰（每次删 500 行 + 批间 yield 50ms + `PASSIVE` Checkpoint） | 清理期无查询抖动 |
| **刷分/单条极端反馈导致排序震荡** | `UNIQUE(kb_id, target_type, target_id, reviewer_id)` 幂等覆盖 + $\alpha(n)$ 平滑 + `[0.55x, 1.35x]` 硬钳位 | 排序稳定、可解释、不可被刷爆 |

---

## 5. 数据库 Schema 与 REST API 契约

### 5.1 SQLite Schema（`data/system/search_feedback.db`）

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA busy_timeout = 1500;
PRAGMA auto_vacuum = INCREMENTAL;

-- 1. 文档/切片显式反馈与备注表
CREATE TABLE IF NOT EXISTS content_feedback (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    kb_id           TEXT    NOT NULL,
    target_type     TEXT    NOT NULL, -- 'document' | 'chunk'
    target_id       TEXT    NOT NULL, -- document_id 或 chunk_id
    chunk_digest    TEXT    NULL,     -- CitationRef.Digest，用于重切后自动重锚定
    reviewer_id     TEXT    NOT NULL DEFAULT 'default',
    rating          INTEGER NOT NULL, -- -2(Anomaly) | -1(LowQuality) | 0(Neutral) | +1(Good) | +2(Excellent)
    label           TEXT    NOT NULL, -- 'excellent' | 'good' | 'neutral' | 'low_quality' | 'anomaly'
    anomaly_type    TEXT    NULL,     -- 'garbled' | 'outdated' | 'duplicate' | 'noise' | 'incorrect'
    note            TEXT    NULL,     -- 搜索者备注（上限 500 字）
    state           TEXT    NOT NULL DEFAULT 'active', -- active | stale | archived
    created_at_utc  INTEGER NOT NULL,
    updated_at_utc  INTEGER NOT NULL,
    UNIQUE(kb_id, target_type, target_id, reviewer_id)
);

CREATE INDEX IF NOT EXISTS idx_fb_kb_state   ON content_feedback(kb_id, state);
CREATE INDEX IF NOT EXISTS idx_fb_digest     ON content_feedback(kb_id, chunk_digest);

-- 2. 搜索文件及切片命中历史表
CREATE TABLE IF NOT EXISTS search_hit_logs (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    trace_id            TEXT    NOT NULL,
    created_at_utc      INTEGER NOT NULL,
    kb_id               TEXT    NOT NULL,
    document_id         TEXT    NOT NULL,
    source_key          TEXT    NULL,
    chunk_id            TEXT    NOT NULL,
    chunk_digest        TEXT    NULL,
    rank                INTEGER NOT NULL,
    base_score          REAL    NOT NULL,
    feedback_multiplier REAL    NOT NULL DEFAULT 1.0,
    final_score         REAL    NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_hit_created ON search_hit_logs(created_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_hit_kb_doc  ON search_hit_logs(kb_id, document_id, created_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_hit_chunk   ON search_hit_logs(kb_id, chunk_id, created_at_utc DESC);
```

### 5.2 REST API 契约

| 方法与路径 | 用途 |
| :--- | :--- |
| `POST /api/feedback` | 新增或更新文档/切片打分、异常标签与备注（幂等写穿 DB + 内存缓存） |
| `GET /api/feedback?kbId=&targetType=&label=&page=` | 分页查询已标记的优秀/异常文档与切片清单（便于人工复盘与清理） |
| `DELETE /api/feedback/{id}` | 归档/撤销反馈并立即刷新内存缓存 |
| `GET /api/feedback/hit-history?kbId=&documentId=&chunkId=&page=` | 查询文件/切片的历史命中记录与热门命中统计 |

---

## 6. 与现有功能的交叉影响与分阶段落地计划

### 6.1 交叉影响隔离
- **物理分库**：独立 `data/system/search_feedback.db`，与 `kb.db` / `vectors.db` / `bm25.db` / `search_traces.db` 零锁竞争。
- **向后兼容**：`KnowledgeEvidenceHit` 新增可选字段 `FeedbackSummary`（无反馈时为 `null`），`KnowledgeBaseSearchRequest` 新增可选参数 `ApplyFeedbackBoost`（默认 `true`）与 `ExcludeAnomalies`（默认 `false`），现有 6/6 小说与 4/4 代码库验收零破坏。
- **Alpine musl 兼容**：100% 纯托管 C# + `Microsoft.Data.Sqlite`。

### 6.2 分阶段实施路线图
- **Phase 1（存储 + 缓存 + 反馈 API）**：落地 `SqliteFeedbackStorageAdapter`、`InMemoryFeedbackCacheAdapter`、`FeedbackLifecycleStateMachine` 与 `/api/feedback*` 端点。
- **Phase 2（接入搜索评分 + 异步命中日志）**：在 `KnowledgeBaseSearchService` 的 `fusion.rrf` 后接入 `BoundedTanhBoostStrategy` 重排、`ScoreTrace` 透出反馈增益，并通过 `BoundedChannel` 异步写入 `search_hit_logs`。
- **Phase 3（前端交互 + 自动化验收）**：搜索结果卡片增加「精选/异常」快捷打分与备注弹窗，新增自动化验收脚本验证「标记异常降权 → 标记精选提权 → 命中历史可查 → 零性能抖动」。
