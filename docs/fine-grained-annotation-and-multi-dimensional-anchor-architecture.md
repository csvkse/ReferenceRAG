# ReferenceRAG 细粒度标注（章节/段/句/行/词/字/图谱/BM25）与高维关联系统架构设计

> **文档状态**：架构设计（评审稿）  
> **核心结论**：**必须与搜索热路径反馈系统解耦为「L1 搜索评分反馈层 + L2 精细调研标注与高维关联系统」双层架构**，通过单向异步投影桥接，既满足字/词/句/行/图谱/BM25 的极细粒度高维调研与跨维度构建，又保证搜索热路径 `< 0.1ms` 零抖动。  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **关联基础**：[search-hit-history-and-feedback-rerank-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/search-hit-history-and-feedback-rerank-architecture.md)、[kb-unified-metadata-tree-and-feedback-explorer-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/kb-unified-metadata-tree-and-feedback-explorer-architecture.md)

---

## 1. 架构决策：为什么必须解耦为双层系统？

| 维度 | L1：现有搜索反馈层（`search_feedback.db`） | L2：新建精细标注与高维关联系统（`annotations.db`） |
| :--- | :--- | :--- |
| **核心定位** | 搜索结果在线重排（Hot Path Reranking） | 精细内容调研、多维批注、跨维度关联与二次知识构建 |
| **定位粒度** | 粗粒度 5 层（`kb / connector / path_prefix / document / chunk`） | **全维度 10 级**（`chunk / graph_node / graph_edge / bm25_term` + 文件内 `chapter / paragraph / sentence / line / word / char`） |
| **数据规模** | 百~千级（全量常驻内存 `ConcurrentDictionary`） | 万~十万级（按需懒加载 + 空间区间索引，不可全量塞进搜索热缓存） |
| **延迟要求** | **< 0.1ms**（搜索热路径硬约束） | **< 30ms**（阅读器/图谱/调研面板交互查询） |
| **版本演化** | 按 `chunk_digest` 锚定 | 采用 **W3C Web Annotation 多重选择器**（位置偏移 + 上下文引文 `prefix/exact/suffix` + 行号）抗文档编辑漂移 |
| **关系网络** | 无边（纯属性聚合） | **原生支持标注间高维有向边**（`supports` / `contradicts` / `cites` / `refines` / `maps_to`） |

**结论**：若把字/词/句/行/图谱/BM25 标注直接塞进 L1，会瞬间撑爆搜索内存缓存并拖慢检索 P99；**拆分为独立 `annotations.db` + 单向异步投影到 L1/BM25 策展规则**，是兼顾高维研究能力与搜索极致性能的最优解。

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 业界主流标准借鉴

| 业界标准 / 产品 | 核心设计 | 本方案落点 |
| :--- | :--- | :--- |
| **W3C Web Annotation Data Model** | 用 `Target` + 多重 `Selector`（`TextPositionSelector` + `TextQuoteSelector`）定位任意字符区间 | 文件内 `chapter/paragraph/sentence/line/word/char` 统一抽象为 `TextAnchorSelector`，文档微调后可通过 `prefix + exact + suffix` 模糊重锚定 |
| **Hypothesis / Obsidian / Logseq / Readwise** | 块级/行内高亮 + 标签体系 + 双向关联边（Meta-Graph） | `annotation_links` 表支持任意两个标注（如「小说第 255 行句子」↔「图谱人物节点」↔「BM25 词条」）建立跨维度关联 |
| **Elasticsearch / Vespa Query Curation** | 将人工对 BM25 词条的反馈（同义词/停用词/加权词）异步编译为词法策展规则 | `bm25_term` 标注通过 `AnnotationToCurationProjector` 桥接到现有 `CompiledCurationRuleSet` |

### 2.2 本地基础设施适配（Alpine musl 兼容）
- 存储：`Microsoft.Data.Sqlite 10.0.12`（独立 `data/system/annotations.db`，WAL + R-Tree/区间索引，零新增原生库）。
- 异步投影：`BoundedChannel` + `BackgroundService`（复用已验证的防抖微批范式）。

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 双层解耦与单向投影架构

```mermaid
flowchart TD
    subgraph L2["L2: 精细调研标注与高维关联系统 (独立 annotations.db)"]
        U["调研者 / Agent"] --> API["AnnotationController (/api/annotations)"]
        API --> Adp["IAnchorAdapter 适配器族"]
        Adp --> A1["FileTextAnchorAdapter<br/>(chapter / paragraph / sentence / line / word / char)"]
        Adp --> A2["ChunkAnchorAdapter (chunk + digest)"]
        Adp --> A3["GraphAnchorAdapter (graph_node / graph_edge)"]
        Adp --> A4["Bm25TermAnchorAdapter (bm25_term)"]
        Adp --> FSM["AnchorReconciliationStateMachine<br/>(Exact→Drifted→FuzzyReanchored→Orphaned→Archived)"]
        FSM --> DB2["SqliteAnnotationStorageAdapter<br/>(annotations + annotation_links + annotation_tags)"]
    end

    subgraph Bridge["单向异步投影桥 (零阻塞、防抖动)"]
        DB2 -. "promoteToSearch=true (BoundedChannel)" .-> P1["AnnotationToFeedbackProjector"]
        DB2 -. "bm25_term 标注" .-> P2["AnnotationToCurationProjector"]
    end

    subgraph L1["L1: 现有搜索热路径 (0 耦合 annotations.db)"]
        P1 --> DB1["search_feedback.db + InMemoryFeedbackCache (<0.1ms)"]
        P2 --> Cur["CompiledCurationRuleSet (BM25 停用词/加权词)"]
        DB1 --> Search["KnowledgeBaseSearchService"]
        Cur --> Search
    end
```

### 3.2 精细锚点自愈有限状态机（`AnchorReconciliationStateMachine`）

当文件被编辑、重新切片或图谱重建时，字符偏移与行号可能漂移，由显式状态机保障标注永不静默错位：

```mermaid
stateDiagram-v2
    [*] --> Exact : 创建标注(记录精确位置 + prefix/exact/suffix 引文快照)
    Exact --> Exact : 文档未变更，校验通过
    Exact --> Drifted : 检测到文档 ContentHash 或 ChunkDigest 变更
    Drifted --> FuzzyReanchored : IReanchorStrategy 按 TextQuoteSelector(prefix/exact/suffix) 局部重定位成功
    FuzzyReanchored --> Exact : 写回新行号/字符偏移与新 ContentHash
    Drifted --> Orphaned : 文档中已找不到匹配引文(保留原始引文快照供人工复盘)
    Orphaned --> Exact : 人工重新指定锚点
    Exact --> Archived : 用户归档/删除
    Orphaned --> Archived : 用户归档/删除
    Archived --> [*]
```

### 3.3 核心设计模式类图

```mermaid
classDiagram
    class AnchorDomain {
        <<enumeration>>
        FileText
        Chunk
        GraphNode
        GraphEdge
        Bm25Term
    }

    class FileGranularity {
        <<enumeration>>
        Chapter
        Paragraph
        Sentence
        Line
        Word
        Char
    }

    class IAnchorAdapter {
        <<interface>>
        +Domain AnchorDomain
        +Validate(AnnotationAnchor anchor) ValidationResult
        +ResolvePreviewAsync(AnnotationAnchor anchor, CancellationToken ct) Task~string~
    }
    class FileTextAnchorAdapter
    class ChunkAnchorAdapter
    class GraphAnchorAdapter
    class Bm25TermAnchorAdapter

    class IReanchorStrategy {
        <<interface>>
        +TryReanchor(AnnotationRecord record, string newText) ReanchorResult
    }
    class ExactQuoteReanchorStrategy
    class FuzzyWindowReanchorStrategy

    class IProjectionStrategy {
        <<interface>>
        +ShouldPromoteToSearch(AnnotationRecord record) bool
        +ProjectAsync(AnnotationRecord record, CancellationToken ct) Task
    }
    class FeedbackRollupProjectionStrategy
    class Bm25CurationProjectionStrategy

    IAnchorAdapter <|.. FileTextAnchorAdapter
    IAnchorAdapter <|.. ChunkAnchorAdapter
    IAnchorAdapter <|.. GraphAnchorAdapter
    IAnchorAdapter <|.. Bm25TermAnchorAdapter
    IReanchorStrategy <|.. ExactQuoteReanchorStrategy
    IReanchorStrategy <|.. FuzzyWindowReanchorStrategy
    IProjectionStrategy <|.. FeedbackRollupProjectionStrategy
    IProjectionStrategy <|.. Bm25CurationProjectionStrategy
```

### 3.4 精细标注创建、重锚定与异步投影时序图

```mermaid
sequenceDiagram
    participant U as 调研者 / 阅读器
    participant API as AnnotationController
    participant Adp as FileTextAnchorAdapter
    participant DB2 as annotations.db
    participant Proj as AnnotationToFeedbackProjector
    participant DB1 as search_feedback.db + Cache

    U->>API: POST /api/annotations (granularity=sentence, line=255, exact="幸运！就叫幸运吧！", rating=+2, promoteToSearch=true)
    API->>Adp: Validate + 补全 prefix/suffix 上下文快照
    API->>DB2: 写入 annotations (state=Exact)
    API-->>U: 201 Created (立即返回)

    opt promoteToSearch == true
        API->>Proj: TryEnqueue(annotationId) [非阻塞]
        Proj->>DB1: 聚合更新对应 chunk/document 反馈并刷新内存缓存
    end
```

---

## 4. 抖动（Jitter）治理与交叉影响隔离

| 抖动源 / 风险 | 治理措施 |
| :--- | :--- |
| **搜索热路径被细粒度标注拖慢** | **严格物理与内存双解耦**：搜索热路径永远不读 `annotations.db`，仅读 L1 内存缓存；L2 → L1 通过 `BoundedChannel` 异步聚合投影 |
| **阅读器打开大文件加载上千标注卡顿** | 按 `(kb_id, document_id, start_line, end_line)` 区间索引分页懒加载（仅拉当前视口 ±200 行内的标注） |
| **文档编辑后批量重锚定 CPU 尖刺** | 重锚定采用**懒触发（On-Read）+ 后台低频分批**：仅当用户打开已变更文档或在后台空闲窗时按每批 20 条执行 `FuzzyWindowReanchorStrategy` |
| **高维关联图谱查询爆炸** | `GET /api/annotations/{id}/graph` 强制 `maxHops <= 3`、`maxNodes <= 100` 预算截断 |
| **与现有功能的交叉影响** | 独立 `data/system/annotations.db`，零修改现有 `kb.db` / `search_traces.db` / `search_feedback.db` 表结构，100% 纯托管兼容 Alpine musl |

---

## 5. 数据库 Schema 与 REST API 契约

### 5.1 SQLite Schema（`data/system/annotations.db`）

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA busy_timeout = 1500;

-- 1. 全维度细粒度标注表
CREATE TABLE IF NOT EXISTS annotations (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    kb_id               TEXT    NOT NULL,
    anchor_domain       TEXT    NOT NULL, -- file_text | chunk | graph_node | graph_edge | bm25_term
    granularity         TEXT    NOT NULL, -- chapter | paragraph | sentence | line | word | char | chunk | node | edge | term
    target_id           TEXT    NOT NULL, -- document_id / chunk_id / node_id / term
    start_line          INTEGER NULL,
    end_line            INTEGER NULL,
    start_char          INTEGER NULL,
    end_char            INTEGER NULL,
    quote_prefix        TEXT    NULL,     -- W3C TextQuoteSelector 前文(32字)
    quote_exact         TEXT    NULL,     -- 被标注的精确文本(上限512字)
    quote_suffix        TEXT    NULL,     -- 后文(32字)
    doc_content_hash    TEXT    NULL,
    rating              INTEGER NOT NULL DEFAULT 0, -- -2..+2
    label               TEXT    NOT NULL DEFAULT 'note',
    note                TEXT    NULL,
    tags_json           TEXT    NULL,     -- ["核心设定", "伏笔", "待核实"]
    promote_to_search   INTEGER NOT NULL DEFAULT 0,
    anchor_state        TEXT    NOT NULL DEFAULT 'exact', -- exact | drifted | reanchored | orphaned | archived
    reviewer_id         TEXT    NOT NULL DEFAULT 'default',
    created_at_utc      INTEGER NOT NULL,
    updated_at_utc      INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_ann_doc_lines ON annotations(kb_id, target_id, start_line, end_line);
CREATE INDEX IF NOT EXISTS idx_ann_domain    ON annotations(kb_id, anchor_domain, granularity);

-- 2. 标注间高维有向关联表（研究者元图谱）
CREATE TABLE IF NOT EXISTS annotation_links (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    source_annotation_id INTEGER NOT NULL,
    target_annotation_id INTEGER NOT NULL,
    relation_type       TEXT    NOT NULL, -- supports | contradicts | refines | cites | maps_to
    note                TEXT    NULL,
    created_at_utc      INTEGER NOT NULL,
    UNIQUE(source_annotation_id, target_annotation_id, relation_type)
);

CREATE INDEX IF NOT EXISTS idx_link_src ON annotation_links(source_annotation_id);
CREATE INDEX IF NOT EXISTS idx_link_dst ON annotation_links(target_annotation_id);
```

### 5.2 REST API 契约
- `POST /api/annotations`：创建/更新任意维度（章节/段/句/行/词/字/切片/图谱/BM25）标注与评分。
- `GET /api/annotations?kbId=&domain=&granularity=&targetId=&fromLine=&toLine=&tag=`：按视口行范围或维度标签分页检索标注。
- `POST /api/annotations/links` / `GET /api/annotations/{id}/graph?maxHops=2`：建立与遍历标注间的高维关联图谱。
- `POST /api/annotations/reanchor?kbId=&documentId=`：触发文档编辑后的引文自愈重锚定。

---

## 6. 软件工程全流程分阶段落地计划

| 阶段 | 交付内容 |
| :--- | :--- |
| **Phase 1：独立底座与多维 CRUD** | 落地 `annotations.db`、`SqliteAnnotationStorageAdapter`、`IAnchorAdapter` 适配器族与 `/api/annotations` CRUD |
| **Phase 2：高维关联图谱与 W3C 自愈重锚定** | 落地 `annotation_links`、受控 `maxHops` 遍历与 `AnchorReconciliationStateMachine` + `TextQuoteSelector` 模糊重锚定 |
| **Phase 3：单向异步投影到 L1 搜索与 BM25 策展** | 落地 `AnnotationToFeedbackProjector`（`promoteToSearch=true` 自动汇入 L1 `search_feedback.db`）与 `AnnotationToCurationProjector`（`bm25_term` 标注同步到词法规则） |
