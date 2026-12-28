# ReferenceRAG 多类型与混合知识库自适应构建（切片 / BM25 / 图谱）架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **实证背景**：已在 `pfd71` 验证纯文本长篇小说（39MB `《从零开始》`）、纯源码目录（`Tracing/Persistence` 8 个 `.cs`）以及真实混合目录（`workhadarchives`，同时包含 `C#`、`Vue`、`Skills` Markdown 文档）  
> **设计目标**：从当前「KB 级一刀切」升级为**「文档级内容画像（Document Content Profile）自动路由」**，原生支持纯类型库与混合类型库，让切片、BM25 分词/打分、知识图谱抽取按文档类型精准适配，同时治理混合负载下的 CPU/IO/锁抖动并保证现有功能零回退。

---

## 1. 现状诊断：当前知识库类型与适配缺口

### 1.1 当前存在的知识库类型

目前 ReferenceRAG 从两个正交维度划分知识库（见 `BookshelfService.cs`、`KnowledgeBaseService.cs`）：

1. **按检索通道（`EmbeddingSpecId`）**：
   - **纯词法库**（`spec_lexical_only` / `IsPureLexical = true`）：零模型依赖，纯 BM25 + 多跳 + PRF。
   - **混合检索库**（绑定具体 Embedding 模型 Spec）：向量 + BM25 双路 RRF 融合。
2. **按业务形态与切片预设（`ChunkingSpecId`）**：
   - **托管书架库（Bookshelf）** vs **外部目录连接器库（Folder Connector）**。
   - 4 套 KB 级切片预设：`spec_chunk_lexical_paragraph`、`spec_chunk_default`、`spec_chunk_precision_dense`、`spec_chunk_narrative`（长篇叙事）。

### 1.2 是否支持混合类型库？

- **物理层支持**：同一个知识库（如刚挂载的 `workhadarchives`）可以同时存放 `.cs/.ts/.vue` 源码、`.md` 技术文档、`.txt` 长篇小说、`.pdf` 资料。
- **逻辑层尚未自适应（一刀切）**：当前 `ChunkingSpec`、BM25 通道策略、图谱实体抽取均绑定在 **KB 级别**，导致以下 3 类错配：

| 构建环节 | 当前现状 | 混合类型库（如 `workhadarchives`）下的痛点 |
| :--- | :--- | :--- |
| **切片（Chunking）** | 全库共用 1 个 `ChunkingSpec`；`>4M` 字符走流式行切片 | 源码需要按类/函数边界切片并保留 `File > Class > Method`；技术文档需要按 Markdown 标题层级切片；长篇小说需要按自然段/章节切片 |
| **BM25（词法索引与检索）** | 已支持中文 `jieba` + ASCII `CamelCase/snake_case` 子词展开 | 源码查询更看重精确符号/路径匹配（不宜过度模糊扩展）；长篇小说强依赖 Context-IDF 多跳与长句 PRF；技术文档强依赖标题权重 |
| **知识图谱（Graph / NER）** | `BuildFileGraph` + `EntityExtractionBackfillWorker` 对全库一视同仁 | 对 `.cs/.js/.json` 跑中文人物/地点 NER 会产生大量垃圾实体节点，并白白消耗后台 CPU 与图谱存储 |

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 本地现有资产复用

| 本地组件 | 现状 | 在本方案中的复用 |
| :--- | :--- | :--- |
| `CodeStructureFirstAdaptiveStrategy` / `MarkdownChunker` / 零拷贝 `FallbackLineChunk` | 均已纯托管实现 | 收拢为 `IDocumentChunkingStrategy` 策略族，按文档画像动态路由 |
| `SourceCodeDocumentExtractor` / `PlainTextDocumentExtractor` / `PdfPigDocumentExtractor` | 已覆盖文档 + 35+ 源码后缀 | 在 `DocumentExtractResult` 中输出标准 `ContentProfile` 标签 |
| `CamelSnakeIdentifierTokenizerStrategy` + `LexicalSegmenter` (`jieba.NET`) | 已实现且双侧零干扰 | 按 `ContentProfile` 选择词法通道策略与检索打分权重 |
| `TracePersistenceWorker` (`search_traces.db`) | 已覆盖入库 5 阶段 Span + 搜索全链路 | 新增 `content_profile` 属性，可直接量化各类型文档的入库与检索耗时 |

### 2.2 业界主流方案借鉴

| 业界方案 | 核心机制 | 对 ReferenceRAG 的借鉴 |
| :--- | :--- | :--- |
| **LlamaIndex / Unstructured Partition Router** | 入库先做轻量 MIME/后缀/结构嗅探（Document Router），再分发到专属解析与切片管线 | 引入 `IDocumentProfileClassifier`（微秒级无模型分类：`Code` / `TechDoc` / `Narrative` / `StructuredData`） |
| **Sourcegraph / Vespa Field-Typed Indexing** | 不同内容类型写入同一索引但携带 `doc_type` 字段，查询期按类型动态调整 BM25 权重与扩展算子 | `documents` / `chunks` 增加轻量 `content_profile` 标记，BM25 检索与图谱构建按画像路由 |
| **Microsoft GraphRAG / LightRAG 分层构图** | 只对高语义密度文档做实体关系抽取，代码类文档改用结构依赖（`import`/`class`/`calls`） | `IGraphBuilderStrategy` 分流：小说/文档走中文 NER + WikiLink，源码走轻量 `import/class` 依赖图，JSON/日志跳过 NER |

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 混合类型知识库自适应流水线架构

```mermaid
flowchart TD
    subgraph Ingress["1. 统一准入与画像分类（微秒级，零模型开销）"]
        A["文档进入 (SyncWorker / CreateDocument)"] --> B["IDocumentProfileClassifier<br/>(后缀 + 头部嗅探 + 结构特征)"]
        B --> P1["Code<br/>(.cs/.ts/.js/.py/.go/.vue)"]
        B --> P2["TechDoc<br/>(.md/.rst/PDF技术手册)"]
        B --> P3["Narrative<br/>(.txt/.epub 长篇小说)"]
        B --> P4["StructuredData<br/>(.json/.yaml/.csv/.sql)"]
    end

    subgraph Pipeline["2. 按画像动态路由策略族"]
        P1 --> C1["CodeChunkingStrategy<br/>(符号边界 + 2MB门禁)"]
        P2 --> C2["MarkdownHeadingChunkingStrategy<br/>(标题树 + 代码块保护)"]
        P3 --> C3["NarrativeStreamingChunkingStrategy<br/>(零拷贝流式段落 + 章节)"]
        P4 --> C4["FlatKeyValueChunkingStrategy<br/>(紧凑行块)"]

        C1 --> B1["BM25: 标识符子词 + 路径高权"]
        C2 --> B2["BM25: jieba + 标题高权 + 标识符"]
        C3 --> B3["BM25: jieba + 多跳扩展 + PRF"]
        C4 --> B4["BM25: 精确键名匹配"]

        B1 --> G1["Graph: 轻量 import/class 依赖边<br/>(跳过中文 NER)"]
        B2 --> G2["Graph: WikiLink + 概念实体"]
        B3 --> G3["Graph: 人物/地点/组织 NER"]
        B4 --> G4["Graph: 跳过构图 (0 CPU 开销)"]
    end

    subgraph Control["3. 自适应调度与防抖治理"]
        M["MixedKbPipelineStateMachine<br/>(Idle→Normal→HeavyLoad→Throttled→Degraded)"] --> Pipeline
        Pipeline --> T["TracePersistenceWorker (search_traces.db)"]
    end
```

### 3.2 混合库资源隔离与防抖状态机（`MixedKbPipelineStateMachine`）

混合库同步时常出现「几百个小 `.cs` 文件 + 1 本 39MB 小说 + 10 份 PDF」混跑，必须通过状态机防止重型文档（PDF/超长小说/NER）饿死轻量源码同步或拖慢在线检索：

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Normal : 开始同步 / 补齐作业
    Normal --> HeavyLoad : 单文档 > 4MB 或 堆内存 > 70% 或 在线搜索活跃
    HeavyLoad --> Normal : 重型文档完成 且 内存回落 < 55%

    HeavyLoad --> Throttled : 并发搜索等待 > 15ms 或 连续慢提交(>500ms) >= 3
    Throttled --> HeavyLoad : 冷却 2s 且 并发搜索归零

    Normal --> Degraded : 单阶段异常(如 NER/Embedding 失败)
    HeavyLoad --> Degraded : OOM 预警 / 磁盘 IO 阻塞
    Degraded --> Normal : 降级跳过非核心阶段(图谱/向量)并连续3批正常

    Normal --> Idle : 作业完成
    Throttled --> Idle : 作业完成
    Degraded --> Idle : 作业部分完成(记录详细失败清单)
```

### 3.3 核心设计模式类图

```mermaid
classDiagram
    class DocumentContentProfile {
        <<enumeration>>
        Code
        TechDoc
        Narrative
        StructuredData
    }

    class IDocumentProfileClassifier {
        <<interface>>
        +Classify(string sourceKey, long sizeBytes, ReadOnlySpan~char~ head) DocumentContentProfile
    }

    class IDocumentPipelineAdapter {
        <<interface>>
        +Profile DocumentContentProfile
        +Chunk(string text, ChunkingSpec spec) IReadOnlyList~ChunkData~
        +TokenizeForIndex(string text) string
        +BuildGraph(string sourceKey, string text, IReadOnlyList~ChunkData~ chunks) FileGraphPayload?
        +ShouldRunNer bool
    }

    class CodePipelineAdapter
    class TechDocPipelineAdapter
    class NarrativePipelineAdapter
    class StructuredDataPipelineAdapter

    class DocumentPipelineRouter {
        +Resolve(DocumentContentProfile profile) IDocumentPipelineAdapter
    }

    class ISearchScoringStrategy {
        <<interface>>
        +ResolveWeights(DocumentContentProfile? dominantProfile) SearchChannelWeights
        +AllowMultiHop(DocumentContentProfile? dominantProfile) bool
    }

    DocumentPipelineRouter o-- IDocumentPipelineAdapter
    IDocumentPipelineAdapter <|.. CodePipelineAdapter
    IDocumentPipelineAdapter <|.. TechDocPipelineAdapter
    IDocumentPipelineAdapter <|.. NarrativePipelineAdapter
    IDocumentPipelineAdapter <|.. StructuredDataPipelineAdapter
    DocumentPipelineRouter --> IDocumentProfileClassifier
```

### 3.4 混合库入库与检索交互时序图

```mermaid
sequenceDiagram
    participant W as KnowledgeBaseSyncWorker
    participant Cls as DocumentProfileClassifier
    participant Rtr as DocumentPipelineRouter
    participant FSM as MixedKbPipelineStateMachine
    participant DB as kb.db / fts_chunks_lexical / graph.db

    loop 每篇文档 (已过 .gitignore 与产物剪枝)
        W->>Cls: Classify(sourceKey, size, head)
        Cls-->>W: profile (Code / TechDoc / Narrative / StructuredData)
        W->>Rtr: Resolve(profile)
        Rtr-->>W: adapter
        W->>FSM: CheckBudget(size, activeSearches)
        alt State == Throttled
            Note over W: 批间 yield 50ms，暂停非核心 NER/Embedding
        end
        W->>DB: adapter.Chunk + TokenizeForIndex + CommitDocument (写入 content_profile)
        alt adapter.ShouldRunNer == false (如 Code / StructuredData)
            Note over W: 跳过中文 NER，仅写轻量依赖边或跳过图谱
        else TechDoc / Narrative
            W->>DB: 标记待异步 NER 补齐
        end
    end
```

---

## 4. 抖动（Jitter）专项治理

| 抖动场景 | 根因 | 治理措施 | 目标 |
| :--- | :--- | :--- | :--- |
| **混合库中重型文档饿死轻量文件** | 39MB 小说或扫描 PDF 占用工作线程数十秒，阻塞上百个小源码文件入库 | 同步队列按**轻量优先（`< 512KB` 先行）+ 重型分槽**排序，并由 `MixedKbPipelineStateMachine` 在重型文档处理时自动让出 IO | 轻量源码秒级可搜，重型文档不卡死队列 |
| **对源码/JSON 误跑中文 NER** | `EntityExtractionBackfillWorker` 全量扫描所有文档，浪费 CPU 并污染图谱 | 文档落库记录 `content_profile`；`EntityExtractionBackfillWorker` **仅扫描 `TechDoc` / `Narrative`**，直接跳过 `Code` / `StructuredData` | 混合库后台图谱 CPU 消耗降低 **60%~80%** |
| **大同步期间在线检索抖动** | 同步提交频繁抢占 `kb.db` 写锁 | `Throttled` 状态下每提交 1 批（或每 200ms）检测 `ActiveSearchCount`，有在线查询时自动 `Task.Delay(50ms)` | 同步期间并发检索 P95 延迟增幅 **< 15%** |
| **混合库搜索扩展误伤精准代码查询** | 搜精确 C# 类名时触发无意义二跳扩展 | `ISearchScoringStrategy`：当命中文档主要为 `Code` 时，优先精准符号与路径命中，收紧多跳扩展；`Narrative` 保持完整多跳 + PRF | 代码查询稳定 **< 15ms**，小说长句保持高召回 |

---

## 5. 与现有功能的交叉影响与隔离矩阵

| 现有模块 | 潜在交叉影响 | 兼容与隔离策略 |
| :--- | :--- | :--- |
| **现有 `kb.db` Schema** | 已有 `documents` 表无 `content_profile` 列 | 在 `SqliteKnowledgeBaseStore.InitializeAsync` 幂等执行 `ALTER TABLE documents ADD COLUMN content_profile TEXT NULL`，旧文档按后缀实时推断回退 |
| **现有 4 套 `ChunkingSpec`** | 托管书架（`BookshelfService`）显式绑定了 `spec_chunk_narrative` 等 | **显式优先、自动兜底**：若 KB 显式指定非默认 `ChunkingSpec`（如书架小说模式），优先尊重用户指定；仅在默认/混合模式下启用 `DocumentPipelineRouter` 自动路由 |
| **现有小说/代码自动化套件** | 不可破坏 `accept-novel-search-suite.mjs`（6/6）与 `accept-codebase-search-suite.mjs`（4/4） | `NarrativePipelineAdapter` 直接复用现有零拷贝流式切片与多跳 BM25；`CodePipelineAdapter` 复用现有 `SourceCodeDocumentExtractor` 与 `CamelSnakeIdentifierTokenizerStrategy` |
| **Alpine `REFERENCERAG_REMOTE_SLIM`** | 零原生依赖约束 | 全套画像分类、策略路由与轻量符号提取均为 **100% 纯托管 C#** |

---

## 6. 软件工程全流程实施与验收计划

### 6.1 分阶段里程碑

| 阶段 | 交付内容 | 风险 |
| :--- | :--- | :--- |
| **Phase 1：画像分类与存储透传** | `DocumentContentProfile`、`DefaultDocumentProfileClassifier`、`kb.db` 幂等新增 `content_profile` 列；`EntityExtractionBackfillWorker` 按画像跳过 `Code`/`StructuredData` | 低 |
| **Phase 2：统一管道适配器与状态机** | `IDocumentPipelineAdapter`（4 套实现）+ `DocumentPipelineRouter` + `MixedKbPipelineStateMachine` 接入 `KnowledgeBaseSyncWorker` | 中 |
| **Phase 3：检索按画像调权与混合库验收** | `ISearchScoringStrategy` 接入 `KnowledgeBaseSearchService`；基于 `workhadarchives`（混合库）+ `《从零开始》`（小说库）+ `Tracing`（代码库）执行三合一自动化验收 | 低 |

### 6.2 验收标准（DoD）
1. **混合库分类准确性**：`workhadarchives` 中 `.cs/.js/.vue` 100% 标记为 `Code`，`.md` 标记为 `TechDoc`，`.txt` 长篇标记为 `Narrative`，`.json` 标记为 `StructuredData`。
2. **图谱零噪音**：`EntityExtractionBackfillWorker` 100% 跳过 `Code` 与 `StructuredData` 文档，不产生代码关键字噪音实体。
3. **全套回归全绿**：小说 6/6 + 代码库 4/4 + 混合库检索 + 前端单测 + LWT 插件 13 项单测全部通过，`pfd71` Alpine 构建 0 错误。
