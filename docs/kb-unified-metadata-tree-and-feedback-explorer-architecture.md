# ReferenceRAG 知识库综合元信息与 5 层评分树查询接口架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **关联基础**：[search-hit-history-and-feedback-rerank-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/search-hit-history-and-feedback-rerank-architecture.md)、[multi-type-and-hybrid-kb-adaptive-pipeline-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/multi-type-and-hybrid-kb-adaptive-pipeline-architecture.md)  
> **设计目标**：提供一个统一的**综合元信息与评分树查询接口**，支持按知识库、文件源、目录路径、具体文件地址等多维过滤，支持**可选深度子树（`maxDepth`）**与懒加载展开，一站式聚合文档/切片/空间/BM25/图谱统计与 5 层评分树（含备注与异常冒泡），并在 3 万+ 文件规模下保持毫秒级响应与零抖动。

---

## 1. 业务场景与核心挑战

在多知识库、多文件源、多项目目录（如 `workhadarchives` 含 3 万+ 文件）的日常运维与检索排查中，用户和 AI Agent 需要一个**全局透视入口**：

1. **按任意粒度下钻过滤**：支持按 `kbId` → `connectorId` → `pathPrefix`（项目/目录）→ `filePath` / `documentId`（单文件）精确过滤，并可叠加 `contentProfile`（`Code`/`TechDoc`/`Narrative`）与 `feedbackLabel`（只看精选/异常）。
2. **可选深度子树（`maxDepth`）**：支持 `maxDepth = 0`（仅当前节点汇总）、`maxDepth = 1`（当前层 + 直接子节点，适合前端树控件懒加载）、`maxDepth = 2..6`（多级展开）。
3. **综合元信息 + 5 层评分树**：每个节点同时返回：
   - **存储与索引元信息**：文件数、切片数、估算字节数、BM25 状态、画像分布；
   - **图谱与命中元信息**：图谱节点/边数、历史命中次数；
   - **评分树与备注**：本节点直接反馈（`ownFeedback`）、继承自上级的有效倍率（`effectiveFeedback`）、子树异常/精选冒泡统计（`subtreeExcellentCount` / `subtreeAnomalyCount`）。

### 核心挑战
- **3 万文件目录树爆炸**：若不做深度与节点预算控制，一次性构造 3 万节点 JSON 会触发 >50MB LOH 分配与前端卡死。
- **N+1 SQL 查询抖动**：若按目录节点递归查 SQLite，一次展开就会发上百条 SQL，严重拖慢并争抢 `kb.db` 锁。

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 本地现有资产复用

| 本地组件 | 复用方式 |
| :--- | :--- |
| `CatalogStore` (`catalog.db`) | 读取知识库与文件源（Connector）元数据 |
| `SqliteKnowledgeBaseStore` (`kb.db` WAL 只读) | 单次前缀范围 SQL 读取 `(id, source_key, chunk_count, file_size_bytes)`，零 N+1 查询 |
| `InMemoryFeedbackCacheAdapter` (`ConcurrentDictionary`) | **微秒级 O(1) 读取 5 层评分树与备注**，零 DB IO |
| `GraphStore` (`graph.db`) | 读取库级/文件级图谱统计（`Degraded` 模式下可跳过） |
| `SqliteFeedbackStorageAdapter` (`search_feedback.db`) | 可选聚合热门命中次数（`includeHitStats=true` 时按需加载） |

### 2.2 业界主流方案借鉴
- **GitHub Tree API / VS Code Explorer Lazy Tree**：默认只展开 `maxDepth=1..2`，每个目录节点返回 `hasChildren` 与 `totalChildren`，支持前端按需下钻。
- **Backstage Software Catalog / Vespa Summary Budget**：引入硬预算守卫（`maxNodes` 上限），超限时平滑折叠并标注 `truncated=true`，杜绝大响应 OOM。

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 综合元信息树查询数据流

```mermaid
flowchart TD
    Q["GET /api/knowledge-bases/metadata-tree<br/>(kbId / connectorId / pathPrefix / filePath / maxDepth / maxNodes)"] --> FSM["MetadataTreeQueryStateMachine<br/>(Idle→CacheHit→Building→Completed/Truncated/Degraded)"]

    FSM -- "命中15s短期快照" --> Resp["返回统一 MetadataTreeResponse"]
    FSM -- "未命中" --> Agg["MetadataTreeAggregator"]

    subgraph Adapters["可插拔元信息适配器层（单遍读取，无 N+1）"]
        A1["CatalogMetadataAdapter<br/>(KB / Connector)"] --> Agg
        A2["KbStoreMetadataAdapter<br/>(单条 SQL 按 pathPrefix 读文档与切片汇总)"] --> Agg
        A3["FeedbackTreeMetadataAdapter<br/>(InMemory O(1) 读 5 层评分与备注)"] --> Agg
        A4["GraphMetadataAdapter<br/>(图谱统计，降级时可跳过)"] --> Agg
    end

    Agg --> Strat1["DepthAndNodeBudgetStrategy<br/>(按 maxDepth 与 maxNodes 构建轻量 Trie 并预算裁剪)"]
    Strat1 --> Strat2["FeedbackInheritanceStrategy<br/>(自顶向下算 effectiveFeedback + 自底向上冒泡异常数)"]
    Strat2 --> Cache["写入 15s 短期快照缓存"]
    Cache --> Resp
```

### 3.2 查询执行有限状态机（`MetadataTreeQueryStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> CacheHit : 命中有效短期快照(TTL=15s)
    Idle --> Building : 缓存未命中，开始聚合

    Building --> Completed : 全部适配器完成且节点数 <= maxNodes
    Building --> BudgetTruncated : 节点数触达 maxNodes 上限(平滑折叠子树并设 truncated=true)
    Building --> Degraded : 图谱/命中统计超时或库忙碌(跳过非核心统计，返回核心元信息+评分树)

    CacheHit --> [*]
    Completed --> [*]
    BudgetTruncated --> [*]
    Degraded --> [*]
```

### 3.3 核心设计模式类图

```mermaid
classDiagram
    class IMetadataSourceAdapter {
        <<interface>>
        +Name string
        +LoadAsync(MetadataQueryContext ctx, CancellationToken ct) Task
    }
    class CatalogMetadataAdapter
    class KbStoreMetadataAdapter
    class FeedbackTreeMetadataAdapter
    class GraphMetadataAdapter

    class ITreeTraversalBudgetStrategy {
        <<interface>>
        +MaxDepth int
        +MaxNodes int
        +BuildTree(IReadOnlyList~FlatDocMeta~ docs, string? pathPrefix) MetadataTreeNode
    }
    class DepthAndNodeBudgetStrategy

    class IFeedbackInheritanceStrategy {
        <<interface>>
        +ApplyFeedbackTree(MetadataTreeNode root, IFeedbackCacheAdapter cache) void
    }
    class HierarchicalFeedbackInheritanceStrategy

    class MetadataTreeQueryStateMachine {
        +CurrentState TreeQueryState
        +OnCacheHit()
        +OnBudgetTruncated()
        +OnPartialDegraded(string reason)
        +OnCompleted()
    }

    IMetadataSourceAdapter <|.. CatalogMetadataAdapter
    IMetadataSourceAdapter <|.. KbStoreMetadataAdapter
    IMetadataSourceAdapter <|.. FeedbackTreeMetadataAdapter
    IMetadataSourceAdapter <|.. GraphMetadataAdapter
    ITreeTraversalBudgetStrategy <|.. DepthAndNodeBudgetStrategy
    IFeedbackInheritanceStrategy <|.. HierarchicalFeedbackInheritanceStrategy
```

### 3.4 单遍聚合与预算裁剪时序图

```mermaid
sequenceDiagram
    participant C as 前端 / Agent
    participant API as MetadataTreeController
    participant Cache as ShortTtlSnapshotCache(15s)
    participant DB as kb.db (只读 WAL)
    participant FB as InMemoryFeedbackCache
    participant Trie as DepthAndNodeBudgetStrategy

    C->>API: GET /api/knowledge-bases/metadata-tree?kbId=xxx&pathPrefix=Vue/&maxDepth=2&maxNodes=200
    API->>Cache: TryGet(cacheKey)
    alt 命中缓存
        Cache-->>API: snapshot (< 1ms)
        API-->>C: 200 OK (fromCache=true)
    else 未命中
        API->>DB: 单条 SQL 查询 WHERE source_key LIKE 'Vue/%'
        DB-->>API: 扁平文档元信息列表 (仅 id/source_key/chunks/size)
        API->>Trie: 单遍构建目录 Trie，按 maxDepth=2 与 maxNodes=200 聚合与裁剪
        API->>FB: 内存 O(1) 注入 5 层评分树、备注与子树异常冒泡
        API->>Cache: 写入 15s 快照
        API-->>C: 200 OK (含 truncated / hasMoreChildren)
    end
```

---

## 4. 抖动（Jitter）治理与交叉影响隔离

### 4.1 抖动治理矩阵

| 抖动源 | 治理措施 | 目标 |
| :--- | :--- | :--- |
| **3 万文件树 JSON 体积爆炸** | `maxDepth` 默认 `2`（硬上限 `6`）；`maxNodes` 默认 `200`（硬上限 `1000`）；超预算目录自动聚合为汇总节点并标 `hasMoreChildren=true` | 单次响应体 **< 150KB**，零 LOH 抖动 |
| **N+1 SQL 查询抖动** | 禁止按目录递归查 SQLite；仅发 **1 条**范围 SQL 读取扁平列，在内存中单遍构建目录前缀聚合树 | 3 万文件聚合耗时 **< 35ms** |
| **大同步期间并发读锁抖动** | 只读 WAL 快照读取 + 15s 短期内存快照缓存（`POST/DELETE /api/feedback` 时精准失效）；图谱统计超时 `300ms` 自动降级跳过 | 不阻塞前台搜索与后台同步 |

### 4.2 REST API 契约与响应示例

- **接口**：`GET /api/knowledge-bases/metadata-tree`
- **查询参数**：
  - `kbId`（可选，不传则列出所有知识库为根节点）
  - `connectorId`（可选，过滤指定文件源）
  - `pathPrefix`（可选，如 `Vue/Project/`，自动归一化 `/`）
  - `filePath` / `documentId`（可选，精确查询单文件元信息与评分链）
  - `contentProfile`（可选，`Code` / `TechDoc` / `Narrative` / `StructuredData`）
  - `feedbackLabel`（可选，`excellent` / `anomaly` 等，仅保留命中节点及其祖先路径）
  - `maxDepth`（默认 `2`，范围 `0..6`）
  - `maxNodes`（默认 `200`，范围 `10..1000`）
  - `includeGraph`（默认 `true`）、`includeHitStats`（默认 `false`）

- **节点响应结构（核心字段）**：
```json
{
  "nodeType": "directory",
  "id": "Vue/Example",
  "name": "Example",
  "kbId": "dbf828fe6eec4ac1",
  "docCount": 42,
  "chunkCount": 318,
  "estimatedBytes": 1245184,
  "profiles": { "Code": 30, "TechDoc": 12 },
  "ownFeedback": { "rating": 2, "label": "excellent", "note": "Vue 示例核心目录" },
  "effectiveFeedback": { "multiplier": 1.031, "inheritedFrom": "path_prefix" },
  "subtreeFeedback": { "excellentCount": 3, "anomalyCount": 0 },
  "totalChildren": 5,
  "hasMoreChildren": false,
  "children": []
}
```

### 4.3 交叉影响与分阶段落地
- **零破坏**：纯新增只读查询端点，不修改现有 `/api/knowledge-bases`、`/api/knowledge-base-search`、`/api/feedback` 契约；100% 纯托管兼容 Alpine musl。
- **Phase 1**：落地 `MetadataTreeModels`、`DepthAndNodeBudgetStrategy`、`HierarchicalFeedbackInheritanceStrategy` 与 `GET /api/knowledge-bases/metadata-tree`。
- **Phase 2**：接入 15s 短期快照缓存与反馈变更精准失效，并在 `pfd71` 上针对 `workhadarchives`（3 万+ 文件）做 `maxDepth=1/2/3`、`pathPrefix`、`filePath` 压测与验收。
