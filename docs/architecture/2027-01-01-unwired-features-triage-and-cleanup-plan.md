# ReferenceRAG 未接入主链路模块全景盘点与分流清理方案

- 文档编号：ADR-TRIAGE-2027-01-01
- 日期：2027-01-01
- 范围：`Business/ReferenceRAG.Business`、`Infrastructure/ReferenceRAG.Infrastructure`、`Host/*`、`tests/*`
- 作者视角：历史兼容审查与架构治理（Legacy Cleanup Architect）
- 状态：提案（Proposal）——**本文档不修改任何业务代码、不删除文件、不提交 Git**

---

## 一、结论摘要（Executive Summary）

本轮针对「已实现但未接入主链路」的 18 个候选类做了一次全仓静态盘点，结论如下：

| 分流类别 | 数量 | 代表模块 |
| --- | --- | --- |
| ① 直接接入主链路 | 1 | `LlmContextualEnricher`（成分待 Phase 0 复核） |
| ② 作为可选开关 / 策略接入 | 7 | `AdjacentChunkCompactor`、`DppKernelDiversitySelector`、`WeightedScoreFusionStrategy`、`CodeBlockStructureAdapter`、`ListTreeStructureAdapter`、`ChunkOrderService`、`BenchmarkMetricsCalculator` |
| ③ 清理删除 | 10 | `ContextualRetriever`、`NoOpMultiHopAssistStrategy`、`Cmrc2018DatasetAdapter`、`HotpotQaDatasetAdapter`、`QueryTestService`、`ChunkingExecutionStateMachine`、`SearchPipelineStateMachine`、`BM25Searcher`、`BM25RetrievalAdapter`、`DenseVectorRetrievalAdapter` |

**核心判断**：这批代码不是「写了忘接线」的单点遗漏，而是**上一代 V1 检索/切片架构在向 V2（`KnowledgeBaseSearchService` / `SqliteKnowledgeBaseStore` / `DocumentContextEnrichmentPipeline`）收敛过程中被留下的第二套实现**。因此处置原则不是「能接就接」，而是**先按 V2 架构口径做职责归属判定，再决定接线或清除**——否则会把 V1 的并行管线重新引回主链路，制造新的双轨。

> 未发布项目零兼容包袱原则：项目尚未正式发布，运行期不应保留任何 `if (legacy)` 分支或第二套并行实现。清理一律采用 **Expand → Migrate → Contract** 三段式，不做长期双轨。

---

## 二、证据纪律声明（先证据，后结论）

### 2.1 已核实证据（Verified）

以下为本次全仓 `grep` 实测结果（扫描 `*.cs` / `*.json` / `*.md` / `*.razor`，排除 `bin/`、`obj/` 与 `docs/`）：

| 候选类 | 定义位置（文件:行） | 生产代码引用 | 测试引用 |
| --- | --- | --- | --- |
| `LlmContextualEnricher` | `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Chunking/ChunkContextEnrichers.cs:202` | **0** | **0** |
| `AdjacentChunkCompactor` | `Business/ReferenceRAG.Business/Features/Search/Compaction/AdjacentChunkCompactor.cs:13` | **0** | 1（`tests/ReferenceRAG.Tests/SearchResultAdapterAndContextStrategyTests.cs:144,183`） |
| `DppKernelDiversitySelector` | `Business/ReferenceRAG.Business/Features/Search/Services/DppKernelDiversitySelector.cs:12` | **0** | 1 文件（`tests/ReferenceRAG.Tests/DppKernelDiversitySelectorTests.cs:16,21,39`） |
| `WeightedScoreFusionStrategy` | `Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Fusion/SearchFusionStrategies.cs:140` | **0** | **0** |
| `ContextualRetriever` | `Business/ReferenceRAG.Business/Features/Search/Services/ContextualRetriever.cs:7` | **0** | **0** |
| `NoOpMultiHopAssistStrategy` | `Business/ReferenceRAG.Business/Features/Search/Cognitive/MultiHopAssistContracts.cs:63` | **0** | **0** |
| `Cmrc2018DatasetAdapter` | `Business/ReferenceRAG.Business/Features/Search/Benchmark/Adapters/Cmrc2018DatasetAdapter.cs:14` | **0** | **0** |
| `HotpotQaDatasetAdapter` | `Business/ReferenceRAG.Business/Features/Search/Benchmark/Adapters/HotpotQaDatasetAdapter.cs:15` | **0** | **0** |
| `BenchmarkMetricsCalculator` | `Business/ReferenceRAG.Business/Features/Search/Benchmark/Services/BenchmarkMetricsCalculator.cs:22` | **0** | **0** |
| `QueryTestService` | `Business/ReferenceRAG.Business/Features/Search/Services/QueryTestService.cs:51` | **0** | **0** |
| `CodeBlockStructureAdapter` | `Business/ReferenceRAG.Business/Features/Chunking/ContinuousElements/Adapters/CodeBlockStructureAdapter.cs:8` | **0** | **0** |
| `ListTreeStructureAdapter` | `Business/ReferenceRAG.Business/Features/Chunking/ContinuousElements/Adapters/ListTreeStructureAdapter.cs:10` | **0** | **0** |
| `ChunkOrderService` | `Business/ReferenceRAG.Business/Features/Chunking/Services/ChunkOrderService.cs:10` | **0** | **0** |
| `ChunkingExecutionStateMachine` | `Business/ReferenceRAG.Business/Features/Chunking/StateMachine/ChunkingExecutionStateMachine.cs:49` | **0** | **0** |
| `SearchPipelineStateMachine` | `Business/ReferenceRAG.Business/Features/Search/StateMachine/SearchPipelineStateMachine.cs:9` | **0** | **0** |
| `BM25Searcher` | `Business/ReferenceRAG.Business/Features/Search/Services/BM25Searcher.cs:11` | **0** | 1 文件（`tests/ReferenceRAG.Tests/BM25SearcherTests.cs:9`） |
| `BM25RetrievalAdapter` | `Business/ReferenceRAG.Business/Features/Search/Adapters/SearchRetrievalAdapters.cs:11` | **0** | **0** |
| `DenseVectorRetrievalAdapter` | `Business/ReferenceRAG.Business/Features/Search/Adapters/SearchRetrievalAdapters.cs:37` | **0** | **0** |

**关键观察（事实）**：

1. **全部 18 个类在 `Business/`、`Infrastructure/`、`Host/` 三处均零生产引用**，即 DI 容器中不存在注册点，主链路（Web/API/Desktop Host 入口）无法到达。
2. 仅 3 个类有测试（`DppKernelDiversitySelector`、`AdjacentChunkCompactor`、`BM25Searcher`）。**存在测试不等于已接线**——这三个类的测试是"脱网单元测试"，只验证算法本身，不验证任何主链路集成路径。
3. `ISearchRetrievalAdapter.cs:9,22` 定义的 `IBM25RetrievalAdapter` / `IDenseVectorRetrievalAdapter` 接口**同样只有自身实现类引用**，构成一对孤立的接口-实现对（无消费者），是典型的"预留扩展点过期"。
4. `.ao/prompts/projects/rr-backend.md:4` 明确把 `AdjacentChunkCompactor`、`ChunkIngestionStateMachine` 列为"优先复用既有基础设施"，说明其中至少部分是有意保留但**未完成接线的半成品**，而非纯粹死代码。
5. `ContextualRetriever` 的 `ContextualRetrieverOptions` 定义在同一个文件（`ContextualRetriever.cs:183`），即**整套配置类也随实现一起孤立**，不存在被其他模块复用配置的可能性。

### 2.2 推断（Hypothesis，需 Phase 0 复核）

以下为基于命名、路径与职责的**推断**，尚未逐行比对 V2 实现，Phase 0 必须核实后才能落地删除：

- **H1**：`ContextualRetriever` 与 V2 的 `KnowledgeBaseSearchService` + `DocumentContextEnrichmentPipeline` 在「检索 + 上下文扩展」职责上重叠，前者为 V1 遗留的上下文化检索器。
- **H2**：`BM25RetrievalAdapter` / `DenseVectorRetrievalAdapter` 是 V1 双路召回适配层的残留；V2 已用 `SqliteKnowledgeBaseStore` 的内置 FTS + 向量检索替代。
- **H3**：`ChunkingExecutionStateMachine` / `SearchPipelineStateMachine` 与现存 `ChunkIngestionStateMachine` 存在状态机重复定义（后者被 `rr-backend.md` 列为在用基础设施）。
- **H4**：`BM25Searcher` 是纯内存 BM25 实现，与 `SqliteKnowledgeBaseStore` 的 SQLite FTS5 检索构成两套打分逻辑，存在**打分口径漂移**风险。
- **H5**：`LlmContextualEnricher` 是「LLM 上下文增强」的独立实现，可能已被 `DocumentContextEnrichmentPipeline` 部分覆盖——这是本方案中**唯一需要优先确认「接还是删」的高价值项**，因为它涉及是否要引入 LLM 调用成本。

> 纪律：H1–H5 在 Phase 0 未取得代码级证据前，**不得进入 Contract 阶段的删除动作**。本方案为每条都设置了前置核实门禁（见第六节 G0）。

---

## 三、全景架构图：现状（双轨并存）

```mermaid
flowchart LR
    subgraph HOST["Host 层（Web / API / Desktop）"]
        EP["HTTP / MCP 入口"]
    end

    subgraph V2["V2 主链路（在用，唯一接线）"]
        KBS["KnowledgeBaseSearchService"]
        STORE["SqliteKnowledgeBaseStore"]
        DCEP["DocumentContextEnrichmentPipeline"]
        CIS{"ChunkIngestionStateMachine（在用）"}
    end

    subgraph ORPHAN_SEARCH["孤立检索模块（0 生产引用）"]
        CR["ContextualRetriever"]
        BM25S["BM25Searcher"]
        BM25A["BM25RetrievalAdapter"]
        DVEA["DenseVectorRetrievalAdapter"]
        SPSM["SearchPipelineStateMachine"]
        NMH["NoOpMultiHopAssistStrategy"]
    end

    subgraph ORPHAN_OPT["候选可选能力（算法已实现）"]
        ACC["AdjacentChunkCompactor"]
        DPP["DppKernelDiversitySelector"]
        WSF["WeightedScoreFusionStrategy"]
        CBS["CodeBlockStructureAdapter"]
        LTS["ListTreeStructureAdapter"]
        COS["ChunkOrderService"]
    end

    subgraph ORPHAN_ENRICH["候选增强（成本敏感）"]
        LCE["LlmContextualEnricher"]
    end

    subgraph ORPHAN_BENCH["孤立评测模块"]
        CMRC["Cmrc2018DatasetAdapter"]
        HOTPOT["HotpotQaDatasetAdapter"]
        BMC["BenchmarkMetricsCalculator"]
        QTS["QueryTestService"]
    end

    subgraph ORPHAN_SM["重复状态机"]
        CESM["ChunkingExecutionStateMachine"]
    end

    EP --> KBS
    KBS --> STORE
    KBS --> DCEP

    ORPHAN_SEARCH -.->|"未接线"| KBS
    ORPHAN_OPT -.->|"未接线"| KBS
    ORPHAN_ENRICH -.->|"未接线"| DCEP
    ORPHAN_BENCH -.->|"未接线"| EP
    ORPHAN_SM -.->|"与在用状态机重复"| CIS

    classDef live fill:#d7f5e0,stroke:#1f7a44,stroke-width:2px
    classDef orphan fill:#fff0d6,stroke:#b8860b,stroke-dasharray: 5 3
    classDef dead fill:#ffe0e0,stroke:#b33,stroke-dasharray: 5 3
    class KBS,STORE,DCEP,CIS live
    class ACC,DPP,WSF,CBS,LTS,COS,LCE,CMRC,HOTPOT,BMC,QTS orphan
    class CR,BM25S,BM25A,DVEA,SPSM,NMH,CESM dead
```

---

## 四、分流决策矩阵（三分类）

### ① 建议直接接入主链路（1 项）

| 项 | 依据 | 风险 | 依赖 | 建议动作 |
| --- | --- | --- | --- | --- |
| `LlmContextualEnricher`<br>`Infrastructure/.../Chunking/ChunkContextEnrichers.cs:202` | 位于切片元数据增强的**正确分层**（Infrastructure/Chunking），与 V2 的 `DocumentContextEnrichmentPipeline` 同属"入库期上下文增强"环节；`ChunkContextEnrichers.cs` 同文件内其他 Enricher 处于同一用途簇，说明该文件是**有意设计的增强器家族**，`LlmContextualEnricher` 只是家族里尚未挂上的一支。 | **高（成本风险）**：每次切片入库触发一次 LLM 调用，会显著抬高入库延迟与 Token 消耗；若无限流/缓存，可能在小模型并发下触发熔断。 | 需 Phase 0 确认：是否与 `DocumentContextEnrichmentPipeline` 已有实现重复（H5）；是否已有 Enricher 注册点（策略工厂）。 | **Phase 0 复核后接入**：若与现有 pipeline 重复 → 降级为 ③删除；若不重复 → 按"可选开关"接（默认关闭），**不建议默认开启**。 |

> 说明：本项虽归入 ①，但落地时必须带 **默认关闭的策略开关**，否则会把成本风险直接引入主链路。若 Phase 0 判定 H5 成立（已被 pipeline 覆盖），则本项直接并入 ③。

### ② 建议作为可选开关 / 策略接入（7 项）

| 项 | 依据 | 风险 | 依赖 | 接入方式 |
| --- | --- | --- | --- | --- |
| `AdjacentChunkCompactor`<br>`Business/.../Search/Compaction/AdjacentChunkCompactor.cs:13` | **已有测试**（`SearchResultAdapterAndContextStrategyTests.cs:144`），且被 `rr-backend.md:4` 列为"优先复用基础设施"。属检索后处理（结果合并），与 V2 无职责冲突。 | 中：合并相邻分块会改变召回条数与呈现粒度，可能影响相关性指标与用户预期。 | 需确认检索结果 DTO 是否兼容；需在 `KnowledgeBaseSearchService` 后处理阶段有挂载点。 | 作为**后处理策略**（`IResultPostProcessor` 风格）接入，配置项 `Search:Compaction:Enabled`，**默认 false**。 |
| `DppKernelDiversitySelector`<br>`Business/.../Search/Services/DppKernelDiversitySelector.cs:12` | **已有完整单测**（`DppKernelDiversitySelectorTests.cs`，含空输入/单条/多条边界覆盖）。DPP 多样性重排是业界标准做法，与 `WeightedScoreFusionStrategy` 互补。 | 中：DPP 需要 Embedding 向量做核矩阵，会引入额外向量读取与 O(n²) 计算；大召回集下有延迟风险。 | 需要候选文档向量可用（`SqliteKnowledgeBaseStore` 支持）；需在融合之后、Top-K 截断之前挂载。 | 作为**重排策略**接入，配置项 `Search:Diversity:Enabled` + `Lambda` 参数，**默认 false**；同时对候选集大小设上限。 |
| `WeightedScoreFusionStrategy`<br>`Infrastructure/.../Search/Fusion/SearchFusionStrategies.cs:140` | 已是 `ISearchFusionStrategy` 的实现（**接口已存在，说明策略模式骨架在位**），`SearchFusionStrategies.cs` 同文件有其他融合策略，属同一策略族。 | 中：权重来自配置 `kbWeights`，配置漂移会导致排序不稳定；需与 V2 现有打分口径对齐。 | 需确认 `ISearchFusionStrategy` 是否已有默认实现被 V2 使用——若有，本项只是**新增一个可选策略**而非替换。 | 通过策略工厂注册为**可选融合策略**，配置项 `Search:Fusion:Strategy=Weighted`，**默认保持现状**。 |
| `CodeBlockStructureAdapter`<br>`Business/.../Chunking/ContinuousElements/Adapters/CodeBlockStructureAdapter.cs:8` | 实现 `IContinuousElementAdapter<CodeBlockElement>`，属**连续元素适配器策略族**（有接口约束）；代码块是文档解析的主流元素类型，缺失会导致代码块被按行硬切。 | 中：影响切片边界，需回归验证对既有切片结果的稳定性（可能改变分块数）。 | 需确认 `IContinuousElementAdapter` 的注册工厂是否在 V2 切片链路中被调用；需确认 `CodeBlockElement` 的产生方（Markdig）已启用。 | 由**适配器工厂注册**为可选元素适配器，配置项 `Chunking:ContinuousElements:CodeBlock:Enabled`，**默认 false**，观察切片数差异后再评估开启。 |
| `ListTreeStructureAdapter`<br>`Business/.../Chunking/ContinuousElements/Adapters/ListTreeStructureAdapter.cs:10` | 同上，实现 `IContinuousElementAdapter<ListTreeElement>`，与 `CodeBlockStructureAdapter` 同族。 | 中：列表树切分易与标题层级切片策略冲突，需注意**优先级仲裁**。 | 同 CodeBlock；另需确认与标题层级切片的**优先级顺序**。 | 同 CodeBlock，配置项 `Chunking:ContinuousElements:ListTree:Enabled`，**默认 false**。 |
| `ChunkOrderService`<br>`Business/.../Chunking/Services/ChunkOrderService.cs:10` | 纯静态服务（无状态），负责分块顺序；分块顺序错误会导致上下文拼接跳序，属**正确性辅助**而非可选增强。 | 低：纯函数性质，无外部依赖，回归面小。 | 需确认 V2 切片链路是否已有等价顺序保证（若已有，则本项降为 ③删除）。 | **优先核实**是否有等价实现；若无 → 直接接入切片链路（此时归类为 ①）；若有 → ③删除。 |
| `BenchmarkMetricsCalculator`<br>`Business/.../Search/Benchmark/Services/BenchmarkMetricsCalculator.cs:22` | 纯静态指标计算（Recall/MRR/nDCG 类），无外部依赖，是评测链路的**可复用基础设施**。 | 低：仅计算，无副作用。 | 依赖 benchmark 数据集适配器存在（见 ③ 中数据集处置结论）；若数据集适配器全删，则本项亦无消费者。 | **仅在保留评测链路的前提下**作为可选能力保留；否则随数据集适配器一并清理。需 Phase 0 决策「是否保留 benchmark 能力」。 |

> ② 类统一要求：所有开关**默认 false**，且必须在配置 Schema 中显式声明 + 文档登记，避免再次出现"实现了但 nobody knows"的隐性能力。

### ③ 建议清理删除（10 项）

| 项 | 判定理由 | 风险 / 注意事项 | 依赖前置 |
| --- | --- | --- | --- |
| `ContextualRetriever` + `ContextualRetrieverOptions`<br>`Business/.../Search/Services/ContextualRetriever.cs:7,183` | 零引用 + 零测试 + 整套配置类随之孤立；与 V2 `KnowledgeBaseSearchService` + `DocumentContextEnrichmentPipeline` 职责重叠（H1）。**它是最典型的"V1 上下文化检索器残留"**，保留会诱导后人误以为主链路仍走它。 | 删除前须确认无反射/DI 按字符串解析的加载路径（`Assembly.GetTypes` 风格的自动注册）。 | G0 核实 H1 |
| `NoOpMultiHopAssistStrategy`<br>`Business/.../Search/Cognitive/MultiHopAssistContracts.cs:63` | **空实现（NoOp）且无消费者**，属"为将来预留的占位策略"。零包袱原则下，未使用的占位实现应删除；需要时从 VCS 历史恢复即可。 | 若同文件内 `IMultiHopAssistStrategy` 接口被其他实现使用，则**只删 NoOp 类，保留接口**（不可整文件删）。 | 检查同文件其他成员引用面 |
| `Cmrc2018DatasetAdapter`<br>`Business/.../Search/Benchmark/Adapters/Cmrc2018DatasetAdapter.cs:14` | 零引用 + 零测试；中文阅读理解数据集适配器，与当前"知识库检索"产品目标不对齐。 | 若团队决定保留 benchmark 复现能力，则改为 ② 并补测试；**需产品侧一次性确认**。 | 产品决策：是否保留 benchmark 能力 |
| `HotpotQaDatasetAdapter`<br>`Business/.../Search/Benchmark/Adapters/HotpotQaDatasetAdapter.cs:15` | 同上，英文多跳 QA 数据集适配器，与中文知识库场景不匹配。 | 同上；另需确认 `IGeneralBenchmarkDatasetAdapter` 接口是否还有其他实现（若全部删除，接口一并删）。 | 产品决策；接口引用面 |
| `QueryTestService`<br>`Business/.../Search/Services/QueryTestService.cs:51` | 零引用 + 零测试；"查询测试"服务与 V2 检索服务职责重叠，属**上一代调试入口**。 | 若 Host 层测试页/开发者工具页仍指向它，需先确认前端调用面；本例 grep 显示无引用，但**未扫描前端 JS/TS 静态资源**，需补充核实。 | 补扫前端资源引用 |
| `ChunkingExecutionStateMachine`<br>`Business/.../Chunking/StateMachine/ChunkingExecutionStateMachine.cs:49` | 零引用；与 `ChunkIngestionStateMachine`（`rr-backend.md:4` 明确列为在用基础设施）**状态机重复定义**（H3）。双状态机是历史包袱的典型形态。 | 需逐状态比对两者状态集，确认无"仅此状态机才能表达"的语义；若存在差异，先迁移语义再删。 | G0 核实 H3 + 状态集合比对 |
| `SearchPipelineStateMachine`<br>`Business/.../Search/StateMachine/SearchPipelineStateMachine.cs:9` | 零引用；检索管线阶段机，V2 主链路未使用（`KnowledgeBaseSearchService` 内无引用）。 | 同上；另需确认可观测性/遥测代码是否按阶段名解析该类。 | G0 核实；遥测引用面 |
| `BM25Searcher`<br>`Business/.../Search/Services/BM25Searcher.cs:11` | **有单测但零生产引用**（`BM25SearcherTests.cs`）。纯内存 BM25，与 `SqliteKnowledgeBaseStore` 的 FTS 检索构成**两套打分口径**（H4），是漂移风险源。 | 中：需先确认 V2 的 FTS 打分已完整覆盖 BM25 语义（k1/b 参数、IDF、长度归一），避免删后丢失能力。 | G0 核实 H4 + 打分口径对比 |
| `BM25RetrievalAdapter`<br>`Business/.../Search/Adapters/SearchRetrievalAdapters.cs:11` | 孤立接口-实现对（`ISearchRetrievalAdapter.cs:9`），无消费者（H2）。V1 双路召回适配层残留。 | 与 `DenseVectorRetrievalAdapter` 成对，需**同批删除**避免留下半对。 | G0 核实 H2 |
| `DenseVectorRetrievalAdapter`<br>`Business/.../Search/Adapters/SearchRetrievalAdapters.cs:37` | 同上（`ISearchRetrievalAdapter.cs:22`），无消费者（H2）。 | 同上，成对删除。 | G0 核实 H2 |

> 补充清理项（本次扫描附带发现，建议一并纳入 Phase 3）：`ISearchRetrievalAdapter.cs` 的 `IBM25RetrievalAdapter` / `IDenseVectorRetrievalAdapter` 两个接口，若其实现类删除后无其他引用，**接口文件整体删除**——孤立接口是"看着像扩展点、实际是死代码"的最高危形态。

---

## 五、清理后目标架构（状态机 + 策略 + 适配器 + 工厂）

```mermaid
classDiagram
    class IKnowledgeBaseSearchService {
        <<interface>>
        +SearchAsync(query, options) SearchResult
    }

    class KnowledgeBaseSearchService {
        -IPostProcessor[] postProcessors
        -IRerankStrategy[] rerankStrategies
        -ISearchFusionStrategy fusionStrategy
        +SearchAsync(query, options) SearchResult
    }

    class ISearchFusionStrategy {
        <<interface>>
        +Fuse(bm25, dense) ScoredChunk[]
    }

    class WeightedScoreFusionStrategy {
        -IReadOnlyDictionary~string,double~ kbWeights
        +Fuse(bm25, dense) ScoredChunk[]
    }

    class IResultPostProcessor {
        <<interface>>
        +Process(chunks) Chunk[]
    }

    class AdjacentChunkCompactor {
        <<static adapter>>
        +CompactAdjacentChunks(chunks, maxGapLines) Chunk[]
    }

    class IRerankStrategy {
        <<interface>>
        +Rerank(query, candidates) Chunk[]
    }

    class DppKernelDiversitySelector {
        <<static adapter>>
        +Diversify(candidates, lambda, k) Chunk[]
    }

    class IContinuousElementAdapter~T~ {
        <<interface>>
        +TryExtract(element) ContinuousSpan
    }

    class CodeBlockStructureAdapter
    class ListTreeStructureAdapter

    class ContinuousElementAdapterFactory {
        +Resolve(elementType) IContinuousElementAdapter
    }

    class ChunkIngestionStateMachine {
        <<canonical state machine>>
        +Transition(event) State
    }

    class DocumentContextEnrichmentPipeline {
        -IChunkContextEnricher[] enrichers
        +EnrichAsync(chunk) EnrichedChunk
    }

    class IChunkContextEnricher {
        <<interface>>
        +EnrichAsync(chunk) EnrichedChunk
    }

    class LlmContextualEnricher {
        -bool enabled
        +EnrichAsync(chunk) EnrichedChunk
    }

    IKnowledgeBaseSearchService <|.. KnowledgeBaseSearchService
    KnowledgeBaseSearchService --> ISearchFusionStrategy
    KnowledgeBaseSearchService --> IResultPostProcessor
    KnowledgeBaseSearchService --> IRerankStrategy
    ISearchFusionStrategy <|.. WeightedScoreFusionStrategy
    IResultPostProcessor <|.. AdjacentChunkCompactor
    IRerankStrategy <|.. DppKernelDiversitySelector
    ContinuousElementAdapterFactory --> IContinuousElementAdapter~T~
    IContinuousElementAdapter~T~ <|.. CodeBlockStructureAdapter
    IContinuousElementAdapter~T~ <|.. ListTreeStructureAdapter
    DocumentContextEnrichmentPipeline --> IChunkContextEnricher
    IChunkContextEnricher <|.. LlmContextualEnricher
    ChunkIngestionStateMachine --> ContinuousElementAdapterFactory
```

**架构要点**：

1. **单一状态机**：仅保留 `ChunkIngestionStateMachine`，删除 `ChunkingExecutionStateMachine` 与 `SearchPipelineStateMachine`，消除"同一流程两套状态定义"。
2. **策略化可选能力**：所有 ② 类模块一律以 `I*Strategy` / `I*Processor` / `I*Adapter` 接口形态经工厂注册，**默认不激活**；主链路内不存在 `if (legacy)`、不存在 `if (useOldPath)` 之类条件分支。
3. **无运行期兼容分支**：Expand 阶段产生的双轨只允许存在于**启动期一次性迁移器**中（配置项重命名/合并），运行期 100% 纯净。
4. **`LlmContextualEnricher` 受开关约束**：作为 `IChunkContextEnricher` 的一支，由 `DocumentContextEnrichmentPipeline` 按配置装配，默认不装配。

---

## 六、分阶段执行清单（Expand → Migrate → Contract）

```mermaid
stateDiagram-v2
    [*] --> S0_盘点
    S0_盘点: Phase 0 盘点取证
    S0_盘点: - 复核 H1~H5
    S0_盘点: - 补扫前端资源与反向注入
    S0_盘点: - 产出最终三分类签字

    S0_盘点 --> S1_契约冻结
    S1_契约冻结: Phase 1 契约冻结
    S1_契约冻结: - 固化策略接口与配置 Schema
    S1_契约冻结: - 冻结 ② 类开关默认值=false
    S1_契约冻结: - 登记清理白名单

    S1_契约冻结 --> S2_一次性迁移
    S2_一次性迁移: Phase 2 Expand + Migrate
    S2_一次性迁移: - 工厂/DI 注册可选策略(默认关)
    S2_一次性迁移: - 接线 LCE/Compactor/DPP
    S2_一次性迁移: - 启动期一次性配置迁移器

    S2_一次性迁移 --> S3_调用方替换
    S3_调用方替换: Phase 3 调用方替换
    S3_调用方替换: - 删除孤立接口-实现对
    S3_调用方替换: - 测试迁移到新挂载点

    S3_调用方替换 --> S4_删除旧代码
    S4_删除旧代码: Phase 4 Contract 删除
    S4_删除旧代码: - 删除 ③ 类 10 项
    S4_删除旧代码: - 删除孤立接口文件
    S4_删除旧代码: - 删除相关测试

    S4_删除旧代码 --> S5_门禁验证
    S5_门禁验证: Phase 5 四重门禁
    S5_门禁验证 --> [*]

    S5_门禁验证 --> S4_删除旧代码: 门禁失败回滚
```

```mermaid
flowchart LR
    P0["Phase 0<br/>盘点取证<br/>H1~H5 核实"] --> P1["Phase 1<br/>契约冻结<br/>配置 Schema"]
    P1 --> P2["Phase 2<br/>可选策略接线<br/>默认关"]
    P1 --> P3["Phase 3<br/>调用方替换<br/>孤立接口清除"]
    P2 --> P4["Phase 4<br/>③类清理删除"]
    P3 --> P4
    P4 --> P5["Phase 5<br/>四重门禁"]
    P5 --> P6{"门禁通过?"}
    P6 -->|"是"| DONE["合入 main"]
    P6 -->|"否"| RB["二进制+配置快照回滚"]
    RB --> P4

    classDef plan fill:#e8f0ff,stroke:#2b5fd9
    classDef gate fill:#d7f5e0,stroke:#1f7a44,stroke-width:2px
    classDef rollback fill:#ffe0e0,stroke:#b33
    class P0,P1,P2,P3,P4 plan
    class P5,P6 gate
    class RB rollback
```

### Phase 0 — 盘点取证（阻塞性，前置）

- [ ] **核实 H1**：逐行比对 `ContextualRetriever` 与 `KnowledgeBaseSearchService` / `DocumentContextEnrichmentPipeline`，产出「职责重叠对照表」。若确认重叠 → `ContextualRetriever` 维持 ③。
- [ ] **核实 H2**：确认 `SqliteKnowledgeBaseStore` 是否已覆盖 `BM25RetrievalAdapter` / `DenseVectorRetrievalAdapter` 的双路召回能力。
- [ ] **核实 H3**：`ChunkingExecutionStateMachine` 与 `ChunkIngestionStateMachine` 的**状态集差异表**（列出仅前者存在的状态与迁移边）。
- [ ] **核实 H4**：V2 FTS 打分与 `BM25Searcher` 的 **k1 / b / IDF / 长度归一** 逐项参数对比，确认无能力丢失。
- [ ] **核实 H5**：`LlmContextualEnricher` 是否与 `DocumentContextEnrichmentPipeline` 内已有 Enricher 重复。
- [ ] **补扫遗漏引用面**：`*.js` / `*.ts` / `*.razor` / `appsettings*.json` / 反射式 DI 自动注册（`Assembly.GetTypes()` 风格注册）——本轮仅扫描 C# 与 JSON/MD，前端资源引用为**未验证项**。
- [ ] **输出**：最终三分类签字表（本文档第四节的确认版）。

**退出条件**：H1–H5 全部有代码级证据支撑；前端资源引用面扫描完成且零命中。

### Phase 1 — 契约冻结

- [ ] 冻结 `ISearchFusionStrategy` / `IRerankStrategy` / `IResultPostProcessor` / `IContinuousElementAdapter<T>` / `IChunkContextEnricher` 五个接口签名。
- [ ] 在配置 Schema 中显式声明所有新增开关，**默认值一律 `false`**：

| 配置项 | 默认值 | 归属 |
| --- | --- | --- |
| `Search:Compaction:Enabled` | `false` | `AdjacentChunkCompactor` |
| `Search:Compaction:MaxGapLines` | `2` | 同上 |
| `Search:Diversity:Enabled` | `false` | `DppKernelDiversitySelector` |
| `Search:Diversity:Lambda` | `0.7` | 同上 |
| `Search:Diversity:MaxCandidates` | `50` | 同上（防止 O(n²) 失控） |
| `Search:Fusion:Strategy` | 现状值（不变） | `WeightedScoreFusionStrategy` |
| `Chunking:ContinuousElements:CodeBlock:Enabled` | `false` | `CodeBlockStructureAdapter` |
| `Chunking:ContinuousElements:ListTree:Enabled` | `false` | `ListTreeStructureAdapter` |
| `Chunking:ContextualEnrichment:Llm:Enabled` | `false` | `LlmContextualEnricher` |

- [ ] 建立**清理白名单文件**（记录 Phase 4 待删类型全限定名），供门禁脚本比对。
- [ ] 若涉及配置项重命名 → 编写**启动期一次性迁移器**（仅在启动时读旧键、写新键，运行期无兼容分支）。

**退出条件**：配置 Schema 通过校验；所有开关默认 false；白名单登记完毕。

### Phase 2 — 可选能力接线（Expand）

- [ ] 在策略工厂 / DI 容器中注册 ② 类模块，**受 Phase 1 开关控制**。
- [ ] 为 `KnowledgeBaseSearchService` 增加后处理/重排挂载点（若尚不存在）。
- [ ] 注册 `ContinuousElementAdapterFactory` 并接入 `ChunkIngestionStateMachine` 分支。
- [ ] `LlmContextualEnricher` 仅在核查 H5 通过后，以「可选 Enricher」形态装配进 `DocumentContextEnrichmentPipeline`，默认不装配。
- [ ] 清理在 Phase 0 中被判定"已有等价实现"的 ② 项（如 `ChunkOrderService`），转入 Phase 4 删除清单。

**退出条件**：默认配置下**主链路行为字节级等价**（可通过回归测试快照对比验证）。

### Phase 3 — 调用方替换

- [ ] 将仅存的三处测试挂载点迁移到新策略接口：`SearchResultAdapterAndContextStrategyTests.cs:144`（`AdjacentChunkCompactor`）、`DppKernelDiversitySelectorTests.cs`、`BM25SearcherTests.cs`（后者随删除一并移除）。
- [ ] 删除孤立接口-实现对：`IBM25RetrievalAdapter` / `IDenseVectorRetrievalAdapter` / `ISearchRetrievalAdapter.cs`。
- [ ] 确认 `IGeneralBenchmarkDatasetAdapter` 在产品决策为"删除 benchmark"时一并移除。

**退出条件**：所有测试引用指向保留接口；孤立接口零引用。

### Phase 4 — Contract 删除

按第四节 ③ 清单逐项删除（**建议按依赖逆序，接口在后**）：

1. `BM25RetrievalAdapter` + `DenseVectorRetrievalAdapter` + `ISearchRetrievalAdapter.cs`
2. `BM25Searcher` + `tests/ReferenceRAG.Tests/BM25SearcherTests.cs`
3. `SearchPipelineStateMachine`、`ChunkingExecutionStateMachine`
4. `ContextualRetriever.cs`（含 `ContextualRetrieverOptions`）
5. `NoOpMultiHopAssistStrategy`（**仅删该类，保留同文件接口——需先核实接口引用面**）
6. `Cmrc2018DatasetAdapter`、`HotpotQaDatasetAdapter`（及 `BenchmarkMetricsCalculator`，取决于产品决策）
7. `QueryTestService`

**删除约束**：
- 每次删除必须**独立提交**，便于单体回滚。
- 若某项在 Phase 0 被判定"需保留"，从白名单摘除并记录理由。
- 不做"注释掉保留"，不做 `[Obsolete]` 过渡——**未发布项目零兼容包袱**，直接删除，历史在 VCS 中。

**退出条件**：白名单中所有类型零命中。

### Phase 5 — 四重门禁验证

见第七节。

---

## 七、四重验收门禁

| 门禁 | 判定方式 | 通过标准 | 失败处置 |
| --- | --- | --- | --- |
| **G1 编译零旧警告** | `dotnet build` 全量构建，过滤 `CS0618`（已过时 API 使用） | `CS0618` 计数 = **0**；新增 `CS*` 警告数不高于基线 | 阻断合入 |
| **G2 静态引用清零** | 对白名单类型执行全仓 `grep`（含 `*.cs`、`*.razor`、`*.js`、`*.ts`、`appsettings*.json`） | **零命中**（除白名单文件自身） | 阻断合入 |
| **G3 自动化测试** | 全量单元 + 回归测试；默认配置下检索结果快照对比 | 全部通过；默认配置下 Top-K 结果快照与清理前**完全一致** | 阻断合入 |
| **G4 快照与回滚** | 清理前后各打一次「二进制 + 配置 Schema 快照」 | 回滚脚本经演练可在 5 分钟内恢复上一版可运行产物 | 阻断合入 |

### G1 具体命令建议

```bash
# 全量构建并提取 CS0618
dotnet build ReferenceRAG.slnx -warnaserror:CS0618 2>&1 | tee build.log
grep -c "CS0618" build.log   # 期望输出 0
```

### G2 具体命令建议

```bash
# 对白名单逐类执行静态清零检查（期望全部零命中）
for t in ContextualRetriever NoOpMultiHopAssistStrategy Cmrc2018DatasetAdapter \
         HotpotQaDatasetAdapter QueryTestService ChunkingExecutionStateMachine \
         SearchPipelineStateMachine BM25Searcher BM25RetrievalAdapter \
         DenseVectorRetrievalAdapter IBM25RetrievalAdapter IDenseVectorRetrievalAdapter; do
  hits=$(grep -rn "$t" --include='*.cs' --include='*.razor' --include='*.js' --include='*.ts' \
         --include='*.json' Business Infrastructure Host tests 2>/dev/null | wc -l)
  echo "$t: $hits"
done
```

### G3 回归关注点

- **检索快照**：清理前后对同一批查询（建议 ≥50 条，覆盖纯词法 / 纯向量 / 混合 / 空结果四类）比对 Top-K 结果与分数，要求**默认配置下完全一致**。
- **切片快照**：`ChunkOrderService` 与连续元素适配器若未开启，切片数必须零变化。
- **入库延迟基线**：确认 `LlmContextualEnricher` 默认关闭时，入库耗时无回归。

### G4 回滚方案

| 层级 | 回滚方式 |
| --- | --- |
| 代码层 | 每次删除独立提交，`git revert <sha>` 精确回滚 |
| 二进制层 | 保留清理前可运行产物副本（Desktop / Web 双形态），回滚时直接替换 |
| 配置层 | 清理前导出配置 Schema 与默认值快照；若引入配置迁移器，回滚需同时保留旧键可读版本 |
| 数据层 | 本次清理**不涉及数据库 Schema 变更**，无数据回滚需求；若 Phase 2 引入配置迁移器，须保证迁移器为幂等且可重入 |

---

## 八、风险登记（Risk Register）

| 编号 | 风险 | 概率 | 影响 | 缓解措施 |
| --- | --- | --- | --- | --- |
| R1 | Phase 0 未发现的反射式 DI 注册或前端资源引用 | 中 | 删除后运行期 `TypeLoadException` / 前端 404 | Phase 0 补扫 + G2 门禁扩大扫描后缀 |
| R2 | `BM25Searcher` 删除后 FTS 打分口径变化导致召回质量下降 | 中 | 中 | H4 逐参数对比 + G3 检索快照对比 |
| R3 | `ChunkingExecutionStateMachine` 含 `ChunkIngestionStateMachine` 未表达的状态语义 | 中 | 高 | H3 状态集差异表；有差异则先迁移语义再删 |
| R4 | `LlmContextualEnricher` 默认被误开启导致成本飙升 | 低 | 高 | 默认 `false` + Phase 1 配置 Schema 冻结 + 立即可回滚开关 |
| R5 | DPP 的 O(n²) 在候选集大时拖慢检索 | 中 | 中 | 配置 `MaxCandidates` 硬上限 + 延迟观测 |
| R6 | `NoOpMultiHopAssistStrategy` 删除时误删同文件接口 | 低 | 高 | 逐成员核实引用面，只删类不删接口 |
| R7 | 多次删除提交造成合并冲突 | 中 | 低 | 与其他并行改动者约定窗口期，按 Phase 顺序合入 |

---

## 九、未验证项与限制（Explicit Limitations）

以下内容本轮**未验证**，必须在 Phase 0 补齐：

1. **前端资源引用面**：本轮仅扫描 `*.cs` / `*.json` / `*.md` / `*.razor` 中的部分后缀，`wwwroot` 下的 `*.js` / `*.ts` / 打包产物未逐文件核查。`QueryTestService` 是否被开发者工具页调用**尚未确认**。
2. **反射/约定式 DI 注册**：未扫描 `Assembly.GetTypes()` / 扫程序集自动注册风格代码，存在"按类型名反射实例化"而静态 grep 不可见的可能。
3. **H1–H5 全部为待核实推断**：本文档未做 `KnowledgeBaseSearchService` / `SqliteKnowledgeBaseStore` / `DocumentContextEnrichmentPipeline` 的逐行实现比对，因此"职责重叠"结论在 Phase 0 前不构成删除依据。
4. **未执行实际构建与测试**：本轮为纯静态盘点，G1–G3 门禁结论为**期望值**，非实测值；`CS0618` 当前基线计数未知。
5. **`rr-backend.md:4` 的"优先复用"清单**只提到 `AdjacentChunkCompactor` 与 `ChunkIngestionStateMachine`，未覆盖其余 16 项；是否存在其他文档（如 `.planning/`、`docs/engineering/`）对该批模块另有约束**未核查**。

---

## 十、后续动作（Next Actions）

1. 评审本文档第四节的**产品侧决策点**：是否保留 benchmark 评测能力（决定 `Cmrc2018DatasetAdapter` / `HotpotQaDatasetAdapter` / `BenchmarkMetricsCalculator` / `QueryTestService` 四条的去留）。
2. 执行 Phase 0，产出 H1–H5 核实证据与最终签字表。
3. Phase 0 通过后，按 Phase 1 → 5 顺序推进；**每个 Phase 独立 PR，独立过门禁**。

---

**附：本文档为纯方案产出，未修改任何业务代码、未删除任何文件、未执行 Git 提交。**
