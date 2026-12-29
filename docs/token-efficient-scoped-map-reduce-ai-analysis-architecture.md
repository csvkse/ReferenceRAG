# ReferenceRAG 省 Token、高精度、可限定范围的通用 AI 分层分析（Map-Reduce）架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **关联基础**：现有 AI 助手与 `IModelRouter`、`KnowledgeBaseJobWorker`、`IFileReaderService`、`search_traces.db`（链路追踪持久化）、`annotations.db`（L2 精细笔记）  
> **设计目标**：构建一套面向长篇小说、技术文档库与多项目代码库的**通用受管 AI 分析引擎**，通过「零 Token 前置过滤 + 大小模型混排 Map-Reduce + 内容哈希缓存」将 Token 消耗降低 **70%~90%**、显著提升引用准确度，支持按**文件夹 / 选定文件集合 / 行范围 / 章节范围**精准限定，并提供实时进度查询、断点续跑与全链路追踪。

---

## 1. 核心设计原则：如何同时做到「省 Token」与「高精度」？

面对 39MB 长篇小说（2202 万字 / 3,000+ 章）或 3.2 万文件的代码库（`workhadarchives`），直接把原文塞给 LLM 会遇到**上下文溢出、Token 账单爆炸、中间遗忘（Lost-in-the-Middle）幻觉**三大问题。本方案采用 **「三阶段漏斗 + 大小模型混排 + 强引用锚定」**：

1. **Stage 0：零 Token 确定性裁剪（省 70%~90% Token）**
   - 先按用户限定的范围（`pathPrefix` / `documentIds[]` / `lineRange` / `chapterRange`）锁定候选集；
   - 再用本地 **BM25 FTS + 章节目录索引（`ChapterOutlineAdapter`）** 筛选出与目标主题/主角相关的精准区间，**直接跳过无关章节与文件**，零 Token 消耗。
2. **Stage 1：Map 阶段（小模型 + 有界分块 + 内容哈希缓存）**
   - 每个 Map 单元严格控制在 `2,000 ~ 4,000 tokens`，使用低成本快速模型（如 Flash / 本地轻量模型）提取**结构化事实 JSON**（必须附带 `startLine` / `endLine` / `chapterTitle` 证据锚点）；
   - 按 `SHA256(unitContent + taskPrompt + modelId)` 缓存结果，**重复分析或断点续跑 0 重复 Token 消耗**。
3. **Stage 2：Reduce 阶段（强模型分层有序汇总 + 沉淀至 L2 笔记）**
   - 仅将压缩后的结构化 Map 摘要（体积缩减 10~20 倍）按**章节时间线**或**代码目录树**顺序送入高推理模型做分层 Reduce（每 15~20 个单元合成 1 份卷/模块摘要 → 最终合成全局报告）；
   - 产出自动沉淀到 `annotations.db`（`granularity = chapter | section`），后续可直接检索复用。

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 本地现有资产复用

| 本地组件 | 复用方式 |
| :--- | :--- |
| `IModelRouter` / 现有 AI 助手配置 | 复用已配置的 LLM Provider，支持为 `Map` 与 `Reduce` 分别指定经济模型与高推理模型 |
| `SqliteKnowledgeBaseStore` (BM25 FTS) + `IFileReaderService` | Stage 0 零 Token 预筛选与精准流式行范围读取 |
| `KnowledgeBaseJobWorker` 范式 | 受管后台长时作业，支持 `Queued / Running / Paused / Cancelled` 与优雅停机 |
| `TracePersistenceWorker` (`search_traces.db`) | 接入 `pipelineType = "ai_analysis"`，记录各阶段耗时与 Token 消耗 |
| `SqliteAnnotationStorageAdapter` (`annotations.db`) | 将高质量章节/模块摘要持久化沉淀，避免重复分析 |

### 2.2 业界主流方案借鉴
- **Microsoft GraphRAG Global/Local Map-Reduce**：先局部抽取带权事实，再分层归约，解决超长语料全局问答。
- **LlamaIndex TreeSummarize + Citation Grounding**：强制每个结论附带精确行号/章节来源，大幅降低幻觉。
- **LangGraph Durable Checkpointing**：每个 Map 单元落盘检查点，进程重启或网络抖动后从断点继续，绝不重跑已付费单元。

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 通用受管 AI 分析流水线架构

```mermaid
flowchart TD
    subgraph Request["1. 范围限定与预算预估 (Dry-Run)"]
        U["用户 / AI 助手发起分析<br/>(scope: kb / folder / fileSet / lineRange / chapterRange)"] --> Est["TokenBudgetStrategy.Estimate()<br/>(返回预估单元数与 Token 上限)"]
    end

    subgraph Stage0["2. Stage 0: 零 Token 确定性定位与过滤"]
        Est --> Scope["IScopeSourceAdapter 适配器族"]
        Scope --> S1["ChapterRangeAdapter (按第X~Y章)"]
        Scope --> S2["LineRangeAdapter (按起始~结束行)"]
        Scope --> S3["FolderPrefixAdapter (按目录前缀)"]
        Scope --> S4["SelectedFileSetAdapter (按选定文件集合)"]
        S1 & S2 & S3 & S4 --> FTS["本地 BM25 预过滤 (剔除无关章节/文件)"]
    end

    subgraph Exec["3. 受管 Map-Reduce 执行 (AiAnalysisJobStateMachine)"]
        FTS --> Map["Map 并发池 (MaxConcurrency=2, 经济模型)<br/>+ ContentHash 缓存命中跳过"]
        Map --> Red["Reduce 分层有序汇总 (强模型)<br/>(按章序时间线 / 目录树)"]
        Red --> Out["输出结构化报告 + 可选沉淀至 annotations.db"]
    end

    subgraph Obs["4. 进度查询与链路追踪闭环"]
        Map & Red --> Prog["GET /api/ai-analysis/jobs/{id}<br/>(实时进度 / 已耗Token / 部分结果预览)"]
        Map & Red --> Trace["TracePersistenceWorker (search_traces.db, pipelineType=ai_analysis)"]
    end
```

### 3.2 分析作业有限状态机（`AiAnalysisJobStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Planning : Worker 领取作业
    Planning --> Filtering : 范围解析与章节/文件切片规划完成
    Filtering --> Mapping : BM25 预过滤完成(确定有效 Map 单元数)
    Filtering --> Completed : 过滤后 0 命中(0 Token 消耗直接返回)

    Mapping --> Reducing : 全部 Map 单元完成(或命中缓存)
    Mapping --> Paused : 用户暂停 / 触发 Token 预算软预警
    Mapping --> BudgetExceeded : 触达 MaxTotalTokens 硬上限(停止新 Map，就地 Reduce 已完成部分)

    Paused --> Mapping : 用户恢复(从 Checkpoint 续跑)
    BudgetExceeded --> Reducing : 对已完成 Map 执行收尾汇总

    Reducing --> Persisting : 分层汇总完成
    Persisting --> Completed : 报告落盘 + 可选写入 annotations.db

    Mapping --> PartiallyCompleted : 部分单元重试耗尽但整体可汇总
    Planning --> Failed : 范围无效 / 不可恢复异常
    Mapping --> Cancelled : 用户取消(保留已完成 Checkpoint)
    Reducing --> Cancelled : 用户取消
```

### 3.3 核心设计模式类图

```mermaid
classDiagram
    class AnalysisScope {
        +KnowledgeBaseId string
        +PathPrefix string?
        +DocumentIds IReadOnlyList~string~?
        +StartLine int?
        +EndLine int?
        +FromChapter int?
        +ToChapter int?
        +FilterQuery string?
    }

    class IScopeSourceAdapter {
        <<interface>>
        +CanHandle(AnalysisScope scope) bool
        +PlanUnitsAsync(AnalysisScope scope, int maxUnitTokens, CancellationToken ct) Task~IReadOnlyList~AnalysisUnit~~
    }
    class ChapterRangeScopeAdapter
    class LineRangeScopeAdapter
    class FolderPrefixScopeAdapter
    class SelectedFileSetScopeAdapter

    class ITokenBudgetStrategy {
        <<interface>>
        +MaxTotalTokens long
        +Estimate(IReadOnlyList~AnalysisUnit~ units) TokenEstimate
        +TryConsume(long promptTokens, long completionTokens) bool
    }
    class HardCapTokenBudgetStrategy

    class IMapReduceStrategy {
        <<interface>>
        +BuildMapPrompt(AnalysisUnit unit, string goal) string
        +BuildReducePrompt(IReadOnlyList~MapOutput~ batch, string goal) string
    }
    class ChronologicalChapterReduceStrategy
    class HierarchicalFolderReduceStrategy

    IScopeSourceAdapter <|.. ChapterRangeScopeAdapter
    IScopeSourceAdapter <|.. LineRangeScopeAdapter
    IScopeSourceAdapter <|.. FolderPrefixScopeAdapter
    IScopeSourceAdapter <|.. SelectedFileSetScopeAdapter
    ITokenBudgetStrategy <|.. HardCapTokenBudgetStrategy
    IMapReduceStrategy <|.. ChronologicalChapterReduceStrategy
    IMapReduceStrategy <|.. HierarchicalFolderReduceStrategy
```

### 3.4 断点续跑、限流与实时进度时序图

```mermaid
sequenceDiagram
    participant U as 用户 / AI 助手
    participant API as AiAnalysisController
    participant W as AiAnalysisJobWorker
    participant Cache as MapResultCache (SQLite)
    participant LLM as ModelRouter (Map小模型 / Reduce强模型)
    participant Trace as search_traces.db

    U->>API: POST /api/ai-analysis/jobs (scope + goal + maxTotalTokens=100000, dryRun=true)
    API-->>U: 预估: 42个有效单元, 预计消耗 ~65,000 tokens
    U->>API: POST /api/ai-analysis/jobs (dryRun=false)
    API-->>U: 202 Accepted (jobId)

    loop 每批次 Map (并发<=2, 令牌桶限速, 遇到429指数退避)
        W->>Cache: 查 SHA256(unit+prompt+model)
        alt 命中缓存
            Cache-->>W: 直接复用 (0 Token)
        else 未命中
            W->>LLM: 调用经济模型提取结构化证据 JSON
            LLM-->>W: JSON + usage(prompt/completion tokens)
            W->>Cache: 落盘 Checkpoint + 更新实时进度与 Token 累计
        end
    end

    W->>LLM: 分层 Reduce (按章序/目录树有序汇总)
    W->>Trace: TryRecord(pipelineType="ai_analysis", 各阶段 Span + TotalTokens)
    U->>API: GET /api/ai-analysis/jobs/{jobId}
    API-->>U: Completed + 完整有序报告 + 精确引用行号 + Token 账单
```

---

## 4. 抖动（Jitter）治理与交叉影响隔离

| 抖动源 / 风险 | 治理措施 |
| :--- | :--- |
| **LLM 429 限流 / 网络超时抖动** | 并发度硬上限 `MaxConcurrentLlmCalls = 2` + 令牌桶平滑发包 + 指数退避重试（3 次）；单单元失败标记为 `Skipped` 并保留其余成果，绝不因 1 章超时重跑全书 |
| **Token 账单失控抖动** | 强制支持 `dryRun=true` 先估后跑 + `MaxTotalTokens` 硬熔断（触发 `BudgetExceeded` 后对已完单元收尾汇总） + `SHA256` 单元级缓存防重复计费 |
| **长时作业抢占在线检索与本地 GPU** | 本地推理模式下检测 `ActiveSearchCount > 0` 自动暂停派发新 Map（让渡在线查询）；进度与缓存写入独立 `data/system/ai_analysis.db`（WAL），与 `kb.db` / `search_traces.db` 零锁竞争 |
| **与现有功能的交叉影响** | 复用现有 `IModelRouter` 与 `IFileReaderService`，不修改现有 `/api/knowledge-base-search` 和 `/api/ai/query` 契约；100% 纯托管兼容 Alpine musl |

---

## 5. REST API 契约与分阶段落地计划

### 5.1 核心 API 契约
- `POST /api/ai-analysis/jobs`：提交分析任务（支持 `dryRun=true` 仅做范围规划与 Token 预估；支持 `kbId`、`pathPrefix`、`documentIds[]`、`startLine/endLine`、`fromChapter/toChapter`、`filterQuery`、`maxTotalTokens`）。
- `GET /api/ai-analysis/jobs/{jobId}`：实时进度查询（FSM 状态、`processedUnits/totalUnits`、`cacheHitUnits`、`promptTokens/completionTokens`、当前章节/文件名、已完成部分预览与最终报告）。
- `POST /api/ai-analysis/jobs/{jobId}/pause` / `resume` / `cancel`：受控暂停、断点续跑与取消。

### 5.2 分阶段实施路线图
- **Phase 1（零 Token 范围适配器 + 章节目录索引）**：落地 `ChapterRangeScopeAdapter`（解析中文章节号与行区间）、`LineRangeScopeAdapter`、`FolderPrefixScopeAdapter`、`SelectedFileSetScopeAdapter` 与 `dryRun` 预估接口。
- **Phase 2（受管 Map-Reduce 引擎 + 缓存 + 进度与追踪）**：落地 `data/system/ai_analysis.db`、`AiAnalysisJobStateMachine`、`AiAnalysisJobWorker`（限流/重试/断点续跑）并接入 `search_traces.db`（`pipelineType = "ai_analysis"`）。
- **Phase 3（AI 助手前端集成 + 自动化验收）**：在现有 AI 助手面板增加「范围限定分析」入口，针对《从零开始》前 100 章与 `workhadarchives` 指定项目目录完成端到端验收。
