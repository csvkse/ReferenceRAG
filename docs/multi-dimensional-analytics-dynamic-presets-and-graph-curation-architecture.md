# ReferenceRAG 多维检索分析演进、动态策略注册表与图谱治理架构方案

- **日期**：2026-12-29
- **状态**：Proposed（头脑风暴与下一阶段架构设计，待评审后分阶段实施）
- **前置基线**：
  - `docs/token-efficient-scoped-map-reduce-ai-analysis-architecture.md`（通用工作流 + AI 网关 Map-Reduce）
  - `docs/scheduled-tasks-and-configurable-kb-sync-modes-architecture.md`（定时任务 + 四模式增量扫描）
  - `docs/knowledge-graph-entity-resolution-and-curation-architecture.md`（图谱实体消歧与治理）
  - `docs/codebase-rag-adaptation-and-jitter-governance-architecture.md`（代码库适配底座）

---

## 1. 现状盘点与高价值欠缺维度（Brainstorming）

目前 `ReferenceRAG` 已具备 BM25 多跳检索、向量/混合检索、L1 评分加权、L2 细粒度标注、元信息树、通用持久化工作流、定时调度、以及零 Token 动态普查（`preset` / `terms` / `customPattern` + 章节时间轴 + 同章共现）。

从**深度知识挖掘、代码智能分析、外部 Agent 编排**三个视角审视，仍有 **5 大高价值维度** 存在明显欠缺：

| 维度 | 当前现状 | 核心欠缺 | 演进价值 |
| :--- | :--- | :--- | :--- |
| **1. 人物/实体关系网络** | 仅有无向「同章共现次数」 | 无法区分关系类型（盟友/敌对/主仆/交易）与关系随时间（章节）的演化 | 从“谁一起出现”升级为“谁和谁是什么关系、何时反目或结盟” |
| **2. 代码方法调用与影响链** | 已有符号提取与标识符分词 | 缺少跨文件 `Callers / Callees` 调用链、接口→实现映射、改动影响半径分析 | 让外部 Coding Agent 毫秒级回答“改这个函数会影响哪些接口/模块” |
| **3. 时空与多维 Facet 过滤** | 支持目录/文件/行号/章号 | 缺少「物理时间（修改时间/入库时间）」「故事内地点/势力/角色」「代码语言/符号类型」「评分/笔记标签」组合过滤 | 实现真正的“限定某时间段 + 某地点/模块 + 高分文档”精准检索 |
| **4. 预设策略动态热注册** | 5 个 `preset` 硬编码在 C# `switch` 中 | 新增行业/领域策略（如法务条款、财务指标、运维错误码）必须改代码重编译 | 外部 Agent 与用户可通过 API 运行时热注册、测试、版本化自定义策略 |
| **5. 图谱对象在线调整闭环** | 仅有离线消歧管线 | 缺少在线「合并/拆分/重标类型/拉黑/修正边」的 HITL 治理闭环与普查种子一键回填 | 彻底根治长篇小说与技术文档中的图谱脏节点、重复别名与误识别 |

---

## 2. 业界主流方案对标与本地基础设施适配性调研

### 2.1 业界主流参考
- **Microsoft GraphRAG / LightRAG**：强调实体社区发现（Community Detection）与局部/全局双层问答；我们以“零 Token 普查 + 种子词典 + 按需 LLM 关系精炼”实现其 90% 价值而仅消耗 5% Token。
- **Sourcegraph SCIP / CodeGraph**：轻量级符号索引 + 跨文件引用边（`calls` / `implements` / `imports`），无需重型 IDE 进程即可在毫秒级完成影响范围追踪。
- **Elasticsearch / Meilisearch Faceted Filtering**：倒排检索与结构化元数据位图过滤分离，先通过 Facet 缩小候选集再做相关性排序。

### 2.2 本地基础设施与第三方库适配性（.NET 10 + Alpine musl）

| 能力模块 | 候选方案 | Alpine musl 兼容性 | 决策与理由 |
| :--- | :--- | :--- | :--- |
| **代码调用关系提取** | `Roslyn` (C#) + 轻量正则/词法 AST 适配器 (TS/JS/Go/Py) | **100% 纯托管** | 避免引入 `tree-sitter` 原生 `.so`（musl ABI 风险）；按语言通过 `ICodeCallGraphAdapter` 策略扩展 |
| **动态策略存储** | `Microsoft.Data.Sqlite`（独立 `data/system/presets.db` WAL） | **原生支持** | 支持正则安全校验（250ms 超时 + 禁止嵌套量词）与热缓存刷新，零重启生效 |
| **时空/Facet 过滤** | SQLite 联合索引 + 内存位图缓存 | **原生支持** | 在 `kb_documents` / `kb_chunks` 上复用已有索引，过滤条件以 `ISearchFilterStrategy` 链式组合 |
| **图谱在线调整** | 复用 `graph.db` + 新增 `graph_curation_ops` 审计日志表 | **原生支持** | 每次合并/拆分/拉黑均可回滚（Undo/Redo），并在下次增量同步时自动重放规则防“脏数据复活” |

---

## 3. 核心架构与设计模式

### 3.1 总体解耦架构图

```mermaid
flowchart TD
    subgraph External["用户与外部 Agent 入口"]
        Agent["外部 Agent (REST / MCP)"]
        UI["前端工作台 (图谱治理 / 策略中心 / 高级检索)"]
    end

    subgraph Facet["多维时空过滤管线 (ISearchFilterStrategy Chain)"]
        F1["TemporalFilter (物理时间 / 章节区间)"]
        F2["SpatialEntityFilter (地点 / 势力 / 角色交集)"]
        F3["CodeFacetFilter (语言 / 符号类型 / 目录)"]
        F4["QualityFacetFilter (L1评分 / L2笔记标签)"]
    end

    subgraph Registry["动态策略注册中心 (IPresetRegistry)"]
        PRDB["presets.db (WAL)"]
        Safe["RegexSafetyValidator (防ReDoS)"]
        BuiltIn["内置策略 + 运行时热注册策略"]
    end

    subgraph Analyzers["多维分析适配器族"]
        A1["RelationGraphAnalyzer (人物关系/阵营/时间演化)"]
        A2["CodeCallGraphAnalyzer (Callers/Callees/影响半径)"]
        A3["EntityCensusService (零Token普查 + 种子回填)"]
    end

    subgraph Curation["图谱在线治理状态机 (GraphCurationEngine)"]
        Ops["Merge / Split / Retype / Blocklist / EditEdge"]
        Replay["增量同步规则重放器 (防脏节点复活)"]
        GDB["graph.db (SQLite WAL)"]
    end

    External --> Facet & Registry & Analyzers & Curation
    Registry --> PRDB & Safe & BuiltIn
    BuiltIn --> A3
    A1 & A2 & A3 --> GDB
    Curation --> Ops --> Replay --> GDB
```

### 3.2 图谱对象在线治理状态机（`GraphCurationStateMachine`）

解决“手工改完图谱，下次增量同步又把脏节点导回来”的核心痛点：

```mermaid
stateDiagram-v2
    [*] --> DraftOp: 提交调整 (Merge/Split/Retype/Block)
    DraftOp --> Validating: 校验冲突与环路
    Validating --> Rejected: 存在循环别名或无效目标
    Validating --> PreviewReady: 生成影响预览 (受影响边/切片数)

    PreviewReady --> Applying: 确认执行 (事务锁)
    Applying --> Persisted: 写入 graph.db + graph_curation_ops 规则表
    Applying --> RolledBack: 异常自动回滚

    Persisted --> Replaying: 触发增量同步/回填时自动重放规则
    Replaying --> Persisted: 保持治理态不退化
    Persisted --> Undone: 一键撤销 (Restore Snapshot)
```

### 3.3 外部 Agent 组合调用时序图（代码影响分析 & 人物关系演化）

```mermaid
sequenceDiagram
    participant A as 外部 Agent
    participant P as PresetRegistry
    participant C as EntityCensus / CallGraph
    participant G as GraphCuration
    participant W as DurableWorkflowEngine

    A->>P: POST /api/census-presets (热注册自定义领域策略)
    P-->>A: 201 Created (实时生效，无需重启)
    A->>C: GET /census?preset=my_domain&binSize=200
    C-->>A: 返回时间轴曲线 + 同章共现 (0 Token)
    A->>G: POST /api/graph/curation/apply (合并别名 / 屏蔽噪点)
    G-->>A: 200 OK (持久化规则 + 防复活)
    A->>W: POST /api/workflows (ai_scoped_analysis, 限定高光区间)
    W-->>A: 返回带行号引用的关系演化/影响链报告
```

---

## 4. 抖动（Jitter）治理专项

| 抖动源 / 风险 | 治理措施 |
| :--- | :--- |
| **恶意/低效自定义正则导致 CPU 100%（ReDoS）** | `RegexSafetyValidator` 在注册时静态拦截嵌套量词（如 `(a+)+`），运行期强制 `RegexMatchTimeout = 250ms`，单切片超时自动跳过并计数熔断 |
| **代码调用图全量扫描卡顿** | 仅在增量同步（`kb_sync`）阶段按变更文件增量提取调用边，查询时直接查索引表（O(log N)），调用深度硬上限 `maxDepth <= 5` 防环路爆炸 |
| **图谱合并/拆分引发读写锁抖动** | 图谱写操作全部走单事务批处理（`graph_curation_ops`）+ 内存缓存版本号递增，读查询走 WAL 快照零阻塞 |
| **多维 Facet 过滤组合导致 SQL 慢查询** | 过滤链按选择性排序（`kbId` → `documentId` → `startLine/endLine` → `entity/tag`），超过 50ms 自动记录到 `search_traces.db` 供排查 |

---

## 5. 与现有功能的交叉影响与隔离边界

| 现有模块 | 交叉影响点 | 隔离与兼容策略 |
| :--- | :--- | :--- |
| **`/api/knowledge-base-search`** | 新增可选 `filters`（时间/地点/角色/语言/评分） | 全量可选参数，不传时 100% 走原有极速路径，零性能损耗 |
| **`EntityCensusService`** | 从硬编码 `switch` 升级为读 `IPresetRegistry` | 保留原有 5 个内置 `preset` 作为只读系统种子，外部调用参数完全向后兼容 |
| **`graph.db` & `EntityExtractionBackfillWorker`** | 图谱在线调整后需防止回填覆盖 | 回填 Worker 写入前统一过 `GraphCurationRuleReplayer`（别名重定向 + 黑名单丢弃） |
| **`DurableWorkflowEngine`** | 新增 `relation_evolution` 与 `code_callgraph` 处理器 | 独立实现 `IWorkflowHandler` 插件式注册，不修改引擎核心状态机 |

---

## 6. 软件工程全流程与分阶段实施路线图

- **Phase 1（动态策略注册表 `presets.db` + 安全校验）**：
  - 落地 `IPresetRegistry`、`RegexSafetyValidator` 与 `/api/census-presets` CRUD API，支持运行时热增删改查自定义策略并立即被 `/census` 调用。
- **Phase 2（图谱在线治理闭环 + 普查种子一键回填）**：
  - 落地 `/api/graph/curation/*`（Merge / Split / Retype / Blocklist / Undo）与 `graph_curation_ops` 防复活重放器，支持将 `EntityCensus` 高频实体一键同步为 `graph.db` 种子节点与共现边。
- **Phase 3（代码调用关系图 `CodeCallGraph` + 时空多维 Facet 过滤）**：
  - 落地 `ICodeCallGraphAdapter`（C#/JS/TS/Go/Python 调用链与影响半径 API）以及检索接口的时空/标签/语言组合过滤。
- **Phase 4（人物关系类型与时间演化分析）**：
  - 基于同章共现 + 区间切片，按需调用 AI 网关提炼“关系类型（盟友/对手/主仆）+ 随章节演化轨迹”，接入前端可视化与外部 Agent 验收脚本。
