# ReferenceRAG 自动化多随机位置真实文本召回评测框架与脚本方案

> **文档状态**：可行性调研与架构实施方案（只读源码核实，未修改业务源码与配置）  
> **目标仓库**：`ReferenceRAG`（.NET 10.0 + 原生 ESM 脚本体系）  
> **撰写角色**：项目开发方案可行性调研分析与撰写专家  
> **调研基准时间**：2026-12-31

---

## 0. 可行性结论、推荐方案与决策依据

### 0.1 可行性结论

**完全可行，推荐采用「零外部 npm 依赖的原生 Node.js ESM 模块化脚本套件」分 3 期落地。**

经对 `ReferenceRAG` 真实代码库、REST 契约与刚上线的可观测性接口（`TimingChain`、`ScoreTrace`、`RecallFilterStats`、`GET /api/diagnostics/traces/{traceId}`）只读核查，当前服务端已具备支撑「自动化多随机位置真实文本抽样 + 6 维范围隔离验收 + Miss 自动根因归因」所需的全部只读与检索接口，**无需修改任何业务源码或数据库结构即可在脚本层完整闭环**。

### 0.2 候选技术路线对比与推荐方案

| 候选方案 | 运行时与依赖 | 复用现有资产 | 适配成本 | 维护负担 | 引入风险 | 结论 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **方案 A（推荐）：纯 Node.js ESM 脚本套件**（`scripts/benchmark-random-span.mjs` + `scripts/lib/recall-benchmark/`） | Node.js ≥ 22（仓库实测 `v22.24.0`，原生 `fetch` / `node:crypto` / `node:util` `parseArgs`），**零 npm 外部依赖** | 直接复用现有 `scripts/accept-*.mjs`、`scripts/test-search-trace.mjs` 的鉴权与子路径适配范式；可直接集成进 `scripts/verify-gate.ps1` | 低 | 低（单一脚本技术栈，免编译即改即跑） | 极低（不引入第三方包安全/锁定风险） | **推荐** |
| **方案 B：C# xUnit 集成测试工程**（`tests/ReferenceRAG.Benchmarks`） | .NET 10 SDK | 可直接复用 `KnowledgeBaseSearchContracts` C# 类型 | 中（需编译、处理 CLI 参数与 Markdown 报告生成） | 中（每次调整抽样策略或报告格式需重新 build） | 中（与远程运行中容器/Dev 环境联调不如轻量脚本灵活） | 备选（仅适合纯内存夹具单测） |
| **方案 C：Python + pytest 评测框架** | Python 3 + `httpx`/`numpy` | 无法复用现有 `scripts/*.mjs` 鉴权与门禁工具链 | 中高（引入额外 venv/依赖管理） | 高（跨 JS/C#/Python 三套技术栈） | 中（Windows/Linux 环境依赖漂移） | 不推荐 |

### 0.3 方案成立条件与边界

1. **目标服务可用性**：目标 ReferenceRAG 实例已启动且至少包含 1 个已建索引的知识库（或通过 `--bootstrap-fixture` 使用临时自建夹具并在 `finally` 自动清理）。
2. **鉴权作用域**：调用方凭据（管理员 JWT Token 或受限 API Key）需具备 `sources:read`、`index:read`、`search:read` 及 `system:read`（用于回查 `GET /api/diagnostics/traces/{traceId}`，见 `DiagnosticsTracesController.cs#L19`）。
3. **只读非侵入边界**：评测引擎默认对目标知识库严格只读，不修改文档、不写入反馈/标注；报告仅落盘至 `.gitignore` 已忽略的 `support/artifacts/benchmarks/` 目录（遵循 `AGENT.md` 第 8.7 节），严禁污染源码树或泄露凭据。
4. **未发布项目零兼容包袱原则**：脚本直接面向统一单轨接口 `POST /api/knowledge-base-search` 与新版可观测性契约设计，**不再为废弃的 `POST /api/ai/query` 编写双轨兼容壳**。

---

## 1. 仓库现状核查（真实代码与契约证据）

> 本节严格区分**源码已验证事实**、**基于事实的工程推断**与**待实测验证项**。

### 1.1 现有基准与验收脚本盘点（已验证事实）

| 现有脚本 | 目标接口 | 鉴权与环境加载 | 评测方式 | 核心局限性 |
| :--- | :--- | :--- | :--- | :--- |
| `scripts/benchmark-retrieval.mjs`（L1-L391） | 旧版 `POST /api/ai/query`（L106） | 无鉴权，硬编码 `REFERENCERAG_API` 默认 `127.0.0.1:5124` | 读取静态夹具 `tests/fixtures/jinyong-golden-qa.json` + 3 条硬编码语义变体 | 停留在旧接口；仅用 `mustContainKeywords.some(...)` 粗判；无位置分布、无范围过滤、无 Miss 归因；报告直接写 `docs/` 易污染版本库 |
| `scripts/run-long-query-benchmark.mjs`（L1-L203） | 旧版 `POST /api/ai/query`（L86） | 同上 | 硬编码 10 条金庸长句（L13-L81） | 固定问句过拟合；无 `traceId` 追踪；无法验证任意真实知识库 |
| `scripts/run-human-exploration-benchmark.mjs`（L1-L218） | 旧版 `POST /api/ai/query`（L29） | 同上 | 静态夹具 `human-exploration-benchmark.json` 7 维认知问句 | 同上，未接入 `knowledge-base-search` 与 `scoreTrace` |
| `scripts/accept-novel-search-suite.mjs`（L1-L147） | 新版 `POST /api/knowledge-base-search`（L90） | `WEB_ADMIN_PASSWORD` 登录 `/api/Auth/Login` + `/plugins/reference-rag` 前缀 | 针对单本书硬编码 6 条问句 + 检查 `timingChain` 与 `/api/performance/search-traces/health` | 固定小说 ID 与 6 条手写问句；仅测 `lexical` 与单书隔离；无随机抽样、无 NDCG/MRR、无 Miss 归因 |
| `scripts/accept-codebase-search-suite.mjs`（L1-L87） | 新版 `POST /api/knowledge-base-search`（L67） | 同上 | 临时建库挂载 `Tracing/Persistence` 测 4 个硬编码符号，测后删库 | 仅测 4 个静态符号；未覆盖多目录/跨库/日期元数据过滤 |
| `scripts/accept-all-user-journeys.mjs`（L1-L251） | 新版 `POST /api/knowledge-base-search` 等 | 同上 | 覆盖 J01-J10 用户旅程冒烟 | 偏向功能联通性验收，非统计级召回质量基准 |
| `scripts/test-search-trace.mjs`（L1-L65） | 新版 `POST /api/knowledge-base-search`（L35） | `RR_API` + `RR_TOKEN` 环境变量 | 临时书架导入 2 份合成文本验证 `timingChain` 与 `scoreTrace.hop` | 仅做链路结构断言，无真实语料多位置召回评估 |

### 1.2 服务端检索、语料读取与可观测性契约核实（已验证事实）

#### (1) 统一单轨检索契约 (`POST /api/knowledge-base-search`)

- **控制器与校验**：`Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L1435-L1579`、`Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L265-L315`
- **请求体 (`KnowledgeBaseSearchRequest`, `KnowledgeBaseSearchContracts.cs#L127-L143`)**：
  - `query`（必填）、`mode`（`auto | lexical | semantic | hybrid`）、`topK`（默认 5）、`allowDegrade`（布尔）
  - 范围条件：`knowledgeBaseIds`（**禁传空数组 `[]`**，最多 8 库，省略或 `null` 表示全部可用库）、`connectorId`、`pathPrefix`（指定时**必须且仅指定 1 个 KB**，禁止含 `..`）、`folders`（多目录过滤数组，`SqliteKnowledgeBaseStore.cs#L2361-L2434`）、`documentIds`（指定时**必须单 KB**，1–32 个 ID）
  - 元数据过滤：`dateFrom`、`dateTo`（支持 `YYYY-MM-DD` 闭区间展开与 ISO-8601，`DateRangeFilterNormalizer.cs#L150-L189`；`dateFrom > dateTo` 抛 400）、`category`、`sourceId`
- **响应体 (`KnowledgeBaseSearchResponse`, `KnowledgeBaseSearchContracts.cs#L169-L263`)**：
  - 顶层状态：`outcome`（`matched | no_match | insufficient_evidence`）、`completeness`（`complete | partial`）、`traceId`、`elapsedMs`、`degraded`、`degradationReason`、`indexDegraded`、`earlyPruned`、`usedRecallFloor`、`noMatchReason`、`warnings`
  - 单库执行记录：`executions[]`（`knowledgeBaseId`, `plannedChannels`, `completedChannels`, `status`, `reasonCode`）
  - 命中项：`hits[]`（`citationRef`, `knowledgeBaseId`, `documentId`, `chunkId`, `sourceKey`, `startLine`, `endLine`, `excerpt`, `score`, `channels`, `coverage`, `isFloor`, `docDateUtc`, `category`, `sourceId`, `scoreTrace`）
  - 链路追踪：`timingChain`（含 `traceId`, `totalMs`, `unattributedMs`, `spans[]`, `summary`）

#### (2) 新上线可观测性接口与数据结构

| 能力 | 源码位置 | 核心字段与归因价值 |
| :--- | :--- | :--- |
| **`ScoreTrace`** | `KnowledgeBaseModels.cs#L438-L444` | `lexical`, `lexicalRank`, `hop`, `vector`, `vectorRank`, `lexicalContribution`, `vectorContribution`, `rrfRank`, `rrfWeight`, `rrfContribution`, `preRerankRank`, `rerankScore`, `rerankRank`, `rankDelta` |
| **`RecallFilterStats`** | `KnowledgeBaseModels.cs#L449-L462`、`KnowledgeBaseSearchService.cs#L208-L233`、`L671-L678` | `preFilterCandidates`, `postFilterCandidates`, `filteredByDate`, `filteredByCategory`, `filteredBySource`, `granularity`（`chunk \| document \| mixed`）, `isExact`；同时写入 `kb.recall` Span 的 `attributes` |
| **`GET /api/diagnostics/traces/{traceId}`** | `DiagnosticsTracesController.cs#L39-L115` | L1 内存无锁环形缓冲优先（0ms 延迟、100% 覆盖近期全量请求）+ L2 持久化兜底；返回 `aggregatedFilterStats`、`rerankExecuted`、`rerankDegraded`、`degraded`、`indexDegraded`、`timingChain`、`hitTraces[]` |
| **`GET /api/diagnostics/traces/summary`** | `DiagnosticsTracesController.cs#L121-L148` | 聚合窗口内延迟分位（P50/P95/P99）、阶段 P95、降级分布、过滤剪枝漏斗与慢查询 Top-N |
| **执行 `reasonCode` 枚举** | `KnowledgeBaseSearchService.cs#L592`, `#L663-L666`, `#L693` | `mode_unavailable`、`vector_coverage_incomplete`、`index_degraded`、`lexical_only`、`query_vector_unavailable`、`recall_failed` |
| **脱敏规范** | `TraceRedactionHelper.cs#L13-L139`、`AGENT.md` 第 5 节 | 屏蔽 `sk-*`、`Bearer *`、`lwt_live_*`、`password/token/secret/api_key` 键值对；凭据仅从环境变量或 `/env/.envdev` 动态加载 |

#### (3) 语料发现与真实文本抽样所需只读 API

| 接口 | 源码位置 | 用途与关键约束 |
| :--- | :--- | :--- |
| `GET /api/knowledge-bases` & `GET /api/knowledge-base-search/status` | `KnowledgeBasesController.cs#L65`, `#L1586` | 发现可用知识库、是否纯词法（`isPureLexical`）、文档数、切片数、向量覆盖率（`vectorizedChunkCount / chunkCount`） |
| `GET /api/knowledge-bases/{id}/paths` & `GET /api/knowledge-bases/metadata-tree` | `KnowledgeBasesController.cs#L103`, `#L276` | 获取目录树与路径前缀，支撑同目录/跨目录分组抽样 |
| `GET /api/knowledge-bases/{id}/documents` | `KnowledgeBasesController.cs#L805-L844` | 分页枚举文档，直接返回 `id`, `sourceKey`, `chunkCount`, `docDateUtc`, `category`, `sourceId`（`KnowledgeBaseDocumentRecord`, `KnowledgeBaseModels.cs#L570-L595`） |
| `GET /api/knowledge-bases/{id}/chunks` | `KnowledgeBasesController.cs#L1001-L1020` | 按 `documentId` 分页枚举真实切片，返回 `id`, `ordinal`, `text`, `startLine`, `endLine`, `hasVector`, `enabled`, `headingPath`（`KnowledgeBaseChunkRecord`, `KnowledgeBaseModels.cs#L687-L700`） |
| `GET /api/filesystem/document/read-range` | `FileSystemController.Documents.cs#L21-L27` | 按行范围回读本地物理原文；**关键边界**：非本地 Folder/File 连接器（如书架/API 直接导入）返回 `409 Conflict`（L70-L72），因此抽样引擎须以 `/chunks` 为主数据源、`/read-range` 为可选校验通道 |

### 1.3 推断与待验证项

- **推断**：当目标知识库单次评测超过 1024 次检索时，L1 环形缓冲（默认容量 1024，见 `docs/search-trace-observability-enhancement-plan.md` §0.2）会覆盖最早的记录，因此**对 Miss/低排名用例必须立即（同步或微批内）调用 `GET /api/diagnostics/traces/{traceId}` 回查**，避免等到整轮评测结束再批量查询而退化到 L2（L2 不存 `hitTraces` 与 `aggregatedFilterStats`，见 `DiagnosticsTracesController.cs#L85-L110`）。
- **待验证项**：需在真实多库环境实测 `GET /api/knowledge-bases/{id}/chunks?documentId=...&pageSize=200` 对万级切片超大文档的分页延迟，验证是否需要通过“先查 `total` 再随机跳转页码”避免全量拉取。

---

## 2. 总体架构与核心设计模式

### 2.1 模块化组件架构（C4 组件视图）

```mermaid
flowchart TB
    CLI["CLI 入口<br/>scripts/benchmark-random-span.mjs<br/>参数解析 / 状态机驱动 / 退出码门禁"]

    subgraph Lib["scripts/lib/recall-benchmark/ (纯 Node.js ESM, 零外部依赖)"]
        Auth["Auth & HTTP Adapter<br/>http-client.mjs<br/>直连/插件子路径自适应<br/>Token/API Key/重试/限流"]
        PRNG["Deterministic PRNG<br/>prng.mjs<br/>xmur3 + Mulberry32 (--seed)"]
        Sampler["随机位置真实文本抽样引擎<br/>span-sampler.mjs<br/>4 位置分桶 + 4 查询策略"]
        Matrix["多维验收矩阵编排器<br/>matrix-planner.mjs<br/>6 验收模式 + 负例隔离用例"]
        Metrics["指标计算器<br/>metrics.mjs<br/>Hit@K / MRR / NDCG@K / P50/P95"]
        Attr["Miss 根因归因引擎<br/>miss-attributor.mjs<br/>scoreTrace + timingChain + traceId 诊断"]
        Report["脱敏报告生成器<br/>reporter.mjs<br/>JSON + Markdown + 基线对比"]
    end

    subgraph Server["ReferenceRAG 服务端（只读调用）"]
        KBAPI["/api/knowledge-bases/*<br/>文档/切片/目录树元数据"]
        SearchAPI["POST /api/knowledge-base-search<br/>单轨检索 + TimingChain + ScoreTrace"]
        DiagAPI["GET /api/diagnostics/traces/{traceId}<br/>L1 环形缓冲 + RecallFilterStats"]
    end

    CLI --> Auth
    CLI --> PRNG
    CLI --> Sampler
    CLI --> Matrix
    CLI --> Metrics
    CLI --> Attr
    CLI --> Report

    Sampler --> Auth
    Matrix --> Auth
    Attr --> Auth

    Auth --> KBAPI
    Auth --> SearchAPI
    Auth --> DiagAPI
```

### 2.2 关键设计模式选型（KISS/YAGNI 约束）

| 变化点 | 采用模式 | 相对简单过程式代码的收益 | 复杂度控制 |
| :--- | :--- | :--- | :--- |
| **执行流程与异常收口** | **状态机（State Machine）** | 延续 `benchmark-retrieval.mjs` 风格，明确划分 `INIT -> AUTH -> DISCOVER -> SAMPLE -> WARMUP -> EXECUTE -> ATTRIBUTE -> REPORT -> GATE` 状态，支持任一阶段优雅降级与失败定界 | 轻量枚举 + 状态迁移表，无外部 FSM 框架 |
| **查询生成策略** | **策略模式（Strategy）** | 4 种查询生成器（精确子串/去噪关键词/扰动截断/长查询）实现统一接口 `generate(span, rng) -> QueryCandidate`，可按 CLI `--strategies` 自由组合 | 4 个纯函数注册表，无深层继承 |
| **直连 vs 插件网关适配** | **适配器模式（Adapter）** | 统一屏蔽 `http://127.0.0.1:5124/api/...` 与 `http://127.0.0.1:5272/plugins/reference-rag/api/...` 路径差异及 `camelCase`/`PascalCase` 响应字段差异 | 单一 `ApiClient` 类内聚处理 |
| **Miss 根因归因** | **有序责任链 / 规则表（Chain of Rules）** | 按“外部硬阻断 -> 索引/覆盖率缺陷 -> 过滤剪枝 -> 切片边界 -> 重排/融合掉队 -> 词法/语义召回失败”优先级逐条判定，避免 if-else 嵌套失控 | 声明式规则数组，每条规则输出 `{ code, confidence, evidence }` |

### 2.3 执行状态机

```mermaid
stateDiagram-v2
    [*] --> INIT: 解析 CLI 参数 & 初始化 Seeded PRNG
    INIT --> AUTH: 加载环境变量 /env/.envdev 鉴权
    AUTH --> DISCOVER: 探测 /knowledge-base-search/status 与目标 KB/文档
    DISCOVER --> SAMPLE: 分页采样文档切片 & 生成 Ground Truth 用例集
    SAMPLE --> WARMUP: 预热查询 (默认 2 次, 消除 JIT/连接冷启动)
    WARMUP --> EXECUTE: 并发受控执行 6 维矩阵检索
    EXECUTE --> ATTRIBUTE: 对 Miss/低排名用例即时回查 /diagnostics/traces/{traceId}
    ATTRIBUTE --> REPORT: 聚合指标 & 输出脱敏 JSON + Markdown 报告
    REPORT --> GATE: 阈值校验 & 可选基线对比
    GATE --> [*]: exit 0 / 1 / 2
    AUTH --> [*]: 鉴权失败 (exit 2)
    DISCOVER --> [*]: 无可用语料 (exit 2)
```

---

## 3. 随机位置真实文本抽样引擎设计

### 3.1 确定性随机种子机制（可复现性保障）

- **算法选型**：采用 `xmur3`（将任意字符串/数字 `--seed` 哈希为 32-bit 状态）+ `Mulberry32` 确定性 PRNG。
- **确定性排序前置**：抽样前对服务端返回的 `knowledgeBases` 按 `id` 字典序排序、`documents` 按 `id` 排序、`chunks` 按 `ordinal` 升序排序，消除数据库返回顺序抖动。
- **子种子隔离**：每个阶段/文档派生独立子流（如 `deriveSeed(globalSeed, kbId, docId, bucket)`），保证增减某个验收模式不影响其他模式抽样序列。

### 3.2 高效文本与切片采集策略（防大库全量拉取抖动）

1. **文档筛选**：调用 `GET /api/knowledge-bases/{kbId}/documents?page=1&pageSize=100`，优先过滤 `chunkCount >= 3` 且 `parseStatus !== 'Failed'` 的有效文档；若总数过大，按页码随机抽样而非全量扫描。
2. **切片精准定位**：
   - 对中小型文档（`chunkCount <= 200`）：单次 `GET /api/knowledge-bases/{kbId}/chunks?documentId={docId}&page=1&pageSize=200&enabledOnly=true` 拉取全量切片。
   - 对超长文档（`chunkCount > 200`，如长篇小说）：先按 `pageSize=1` 获取 `total`，再根据 4 个位置分桶计算目标页码，**仅拉取目标区间所在页（3–4 次轻量请求）**，避免 O(N) 拉取数千切片拖慢评测。
3. **跨切片边界原文构造**：
   - 选取相邻有效切片 `C[k]` 与 `C[k+1]`（满足 `C[k+1].ordinal === C[k].ordinal + 1`）。
   - 优先取 `C[k].text` 末尾 40%–50% 字符 + `C[k+1].text` 开头 40%–50% 字符，并去除两切片间可能的 Overlap 重复前缀（通过最长公共前后缀检测），记录 `chunkIds: [C[k].id, C[k+1].id]`、`startLine: C[k].endLine - delta`、`endLine: C[k+1].startLine + delta`。

### 3.3 文档位置分桶定义（4 类分桶）

设文档有效切片总数为 $N$（按 `ordinal` 排序，索引 $i \in [0, N-1]$，归一化位置 $p = i / \max(1, N-1)$）：

| 分桶 ID | 位置区间 | 抽样目标 | 揭示的典型检索隐患 |
| :--- | :--- | :--- | :--- |
| `head` | $p \in [0.00, 0.15]$ | 文档开头、摘要、目录、引子 | 标题加权过强掩盖正文、低信息头部模板污染 |
| `middle` | $p \in (0.15, 0.85)$ | 主体核心段落 | 长文档中段 BM25 TF 稀释、向量淹没 |
| `tail` | $p \in [0.85, 1.00]$ | 结尾、附录、后记 | 入库截断/部分向量化导致尾部 `hasVector=false` 失召 |
| `chunk_boundary` | 任意相邻切片对 $(C_k, C_{k+1})$ | 跨越切片切分点的连续语句 | 固定字数/Token 切片打断实体与因果短语，单块均无法覆盖完整查询词 |

> **边界退化处理**：若某文档 $N < 3$，则跳过 `chunk_boundary` 桶或在报告中标注 `insufficient_chunks`，不强制报错中断整轮评测。

### 3.4 查询生成策略（4 种策略）

所有策略在抽样文本上均先执行**有效文本校验**：剥离纯空白行、纯 Markdown 分隔符/代码围栏、超短无意义片段（有效字符 < 16 时重采样，最多重试 5 次）。

| 策略 ID | 生成算法（纯本地无 LLM 依赖，确定性可复现） | 长度范围 | 考察目标 |
| :--- | :--- | :--- | :--- |
| `exact_span` | 在目标切片/跨边界文本内按句号/换行/逗号切分语义窗，随机截取连续子串并清洗首尾孤立标点 | 14–40 字符 | 精准召回底线（验证 FTS5/向量基础可用性） |
| `denoised_keywords` | 对目标片段做中英文轻量分词（英文按标识符/CamelCase/snake_case 切词，中文按连续汉字 n-gram 与标点/停用词切分），剔除高频停用词，按字符长度与局部稀缺度抽取 3–6 个核心词元空格拼接 | 3–6 词元 | 关键词组合召回与多词 AND/OR 规划 |
| `perturbed_truncated` | 基于 `exact_span` 或 `denoised_keywords` 注入受控扰动：随机丢弃 15%–25% 词元、截断首尾 20% 字符，或拼接口语化问句壳（如 `"请问关于 … 是怎么描述的"`） | 12–45 字符 | 容错性、模糊匹配与语义泛化能力 |
| `long_query` | 抽取连续多句（或跨切片上下文）+ 自然语言问句封装，确保长度严格 > 24 字符（触发后端长句 Tiered NEAR 与 `kb.lexical.prf` 伪相关反馈路径） | 35–110 字符 | 长句检索、PRF 激活与向量长文本表征 |

### 3.5 Ground Truth 与命中判定契约

每条生成的测试用例严格记录精确 Ground Truth（JSON Schema）：

```json
{
  "caseId": "c_0042",
  "seed": "20261231",
  "dimension": "single_kb",
  "isNegativeBoundary": false,
  "kbId": "kb_demo_01",
  "documentId": "doc_9f2a1c",
  "sourceKey": "architecture/tracing/ring-buffer.md",
  "chunkIds": ["chk_18", "chk_19"],
  "startLine": 214,
  "endLine": 238,
  "bucket": "chunk_boundary",
  "strategy": "long_query",
  "query": "请说明检索链路中无锁环形缓冲在并发写入时如何避免锁争用以及容量上限...",
  "metadata": {
    "docDateUtc": "2026-12-20T00:00:00Z",
    "category": "architecture",
    "sourceId": "docs-repo"
  },
  "searchRequest": {
    "knowledgeBaseIds": ["kb_demo_01"],
    "mode": "hybrid",
    "topK": 10,
    "allowDegrade": true
  }
}
```

**分级相关性判定规则（同时支撑 Hit@K、MRR 与分级 NDCG@K）**：

| 相关性等级 `rel` | 判定条件 | 说明 |
| :--- | :--- | :--- |
| **`rel = 2`（精确位置命中）** | `hit.knowledgeBaseId === gt.kbId` 且 `hit.documentId === gt.documentId` 且满足以下之一：<br/>1) `gt.chunkIds.includes(hit.chunkId)`；<br/>2) 行区间重叠 `Math.max(hit.startLine, gt.startLine - margin) <= Math.min(hit.endLine, gt.endLine + margin)`（默认 `margin = 2` 行） | 计入 **Exact-Span Hit@K** 与 **NDCG 高权增益（$2^2 - 1 = 3$）** |
| **`rel = 1`（同文档非重叠命中）** | `hit.knowledgeBaseId === gt.kbId` 且 `hit.documentId === gt.documentId`，但行区间与 `chunkId` 均未重叠 | 计入 **Doc-Level Hit@K** 与 **NDCG 次权增益（$2^1 - 1 = 1$）**，不计入精确位置命中 |
| **`rel = 0`（未命中）** | 其他文档或空结果 | 增益为 0 |

---

## 4. 多维验收矩阵与 6 种范围条件

为完整验证 ReferenceRAG 的范围隔离、多库扇出融合与元数据下推剪枝能力，矩阵编排器自动构造以下 **6 种验收模式**（严格遵循服务端 `KnowledgeBaseSearchService.cs#L276-L315` 参数校验规则）：

| 模式 ID | 验收场景 | 请求范围参数构造 | 正例断言 | 负例 / 隔离防泄露断言 |
| :--- | :--- | :--- | :--- | :--- |
| **M1: `single_doc`** | 单文本隔离召回 | `knowledgeBaseIds: [kbId]`<br/>`documentIds: [docId]`（1 ≤ 数量 ≤ 32） | 目标文档随机 4 桶召回 `Hit@5` 达标 | 100% 命中项满足 `hit.documentId === docId`（越界泄露率 = 0%） |
| **M2: `same_dir`** | 同目录范围召回 | `knowledgeBaseIds: [kbId]`<br/>`pathPrefix: dirA`（不含 `..`）及 `folders: [dirA]` 双路径对照 | 目录 `dirA` 下文档召回率达标，对比 `pathPrefix` 与 `folders` 一致性 | 100% 命中项 `sourceKey` 以 `dirA/` 开头（区分平台路径分隔符归一化） |
| **M3: `cross_dir`** | 跨目录对比与隔离校验 | 同库选取互不相交的 `dirA` 与 `dirB`：<br/>① `folders: [dirA, dirB]` 联合检索；<br/>② 用 `dirA` 抽样文本在 `folders: [dirB]` 下检索 | 联合检索 `dirA`/`dirB` 双方均能正常召回且排名无显著劣化 | **跨目录负例**：在 `folders: [dirB]` 下严禁返回任何 `dirA` 文档（`leakageCount === 0`） |
| **M4: `single_kb`** | 单知识库全库召回 | `knowledgeBaseIds: [kbId]` | 全库多文档、4 分桶、4 策略综合召回达标 | 100% 命中项满足 `hit.knowledgeBaseId === kbId` |
| **M5: `cross_kb`** | 跨知识库多 KB 扇出与 RRF 融合 | `knowledgeBaseIds: [kb1, kb2, ...]`（2 ≤ 数量 ≤ 8） | 验证 `kb.fanout` 并发扇出、`fusion.rrf` 融合后目标文档召回；计算相对 `single_kb` 的 **跨库排名衰减（Rank Drop）** | 验证无未授权/未请求 KB 混入；检查 `executions[]` 状态与降级标记 |
| **M6: `metadata_filter`** | 日期/元数据过滤（含边界负例） | 选取带有真实 `docDateUtc` / `category` / `sourceId` 的文档，构造：<br/>① **正例**：`dateFrom = docDate`、`dateTo = docDate`（闭区间）、匹配 `category` / `sourceId`；<br/>② **边界负例**：`dateTo = docDate - 1d`、`dateFrom = docDate + 1d`、不匹配 `category` / `sourceId`；<br/>③ **契约异常例**：`dateFrom > dateTo` | 正例命中目标文档，且全部命中项满足过滤窗口（`hit.docDateUtc ∈ [from, to]`、`category`/`sourceId` 一致） | **边界负例**：目标文档**严禁出现**在 `hits` 中（防越界泄露），且回查诊断接口验证 `RecallFilterStats` 对应维度剪枝计数 `> 0`；契约异常例断言返回 `HTTP 400` |

> **自动降级跳过规则**：若目标环境仅存在 1 个知识库（无法构成 `cross_kb`）、或文档无子目录结构（无法构成 `cross_dir`）、或所有文档均无 `docDateUtc/category/sourceId` 元数据，对应模式在报告中标记为 `SKIPPED_INSUFFICIENT_CORPUS` 并输出具体原因，不产生误报。

---

## 5. 指标体系与自动 Miss 根因归因引擎

### 5.1 多维评测指标体系

| 指标类别 | 具体指标 | 计算公式 / 定义 |
| :--- | :--- | :--- |
| **召回准确度** | `Hit@1`、`Hit@3`、`Hit@5`、`Hit@10` | 正例中精确位置命中（`rel = 2`）首次出现排名 $\le K$ 的比例；同时输出文档级（`rel >= 1`）作为对照 |
| **排序质量** | `MRR@10`、`NDCG@5`、`NDCG@10` | $\text{MRR} = \frac{1}{|Q|}\sum \frac{1}{\text{rank}_i}$；$\text{DCG@K} = \sum_{j=1}^K \frac{2^{\text{rel}_j}-1}{\log_2(j+1)}$，$\text{IDCG@K}$ 按目标切片数计算归一化 |
| **位置覆盖均衡度** | 分桶召回率（`head` / `middle` / `tail` / `chunk_boundary`） | 按 4 个分桶分别计算 `Hit@5` 与 `MRR`，计算 `max(bucket) - min(bucket)` **位置偏斜度（Positional Skew）** |
| **性能分位** | 端到端与服务端 `P50 / P95 / P99` 延迟 | 区分客户端墙钟耗时与 `timingChain.totalMs`；拆分 `embed.*`、`kb.recall`、`fusion.rrf`、`rerank.execute`、`kb.assembly` 各阶段 P95 |
| **通道与健康度** | **双路激活率**、降级率、地板层触发率、负例零泄露率 | 双路激活率 = `executions` 中同时完成 `lexical` + `vector` 的占比（`hybrid`/`auto` 模式下）；负例零泄露率 = 边界负例 0 越界占比（门禁要求 100%） |

### 5.2 Miss 与低排名自动根因归因时序与判定表

当任一正例用例满足 **Miss（Top-10 未精确命中）** 或 **低排名（`rank > --low-rank-threshold`，默认 `3`）** 时，归因引擎立即执行以下闭环：

```mermaid
sequenceDiagram
    participant Runner as 评测执行器
    participant Search as POST /api/knowledge-base-search
    participant Diag as GET /api/diagnostics/traces/{traceId}
    participant Attr as Miss 根因归因引擎

    Runner->>Search: 1. 执行正例检索 (mode, scope, topK=10)
    Search-->>Runner: 2. 返回 hits[], executions[], timingChain, traceId
    alt 精确位置 Miss 或 rank > 3
        Runner->>Diag: 3. 立即回查 L1 环形缓冲 (防 1024 槽位淘汰)
        Diag-->>Runner: 4. 返回 aggregatedFilterStats, rerankExecuted, hitTraces[]
        opt 跨文档/跨库且目标未进 Top-10
            Runner->>Search: 5. 发起单文档对照探针 (documentIds=[gt.documentId], topK=5)
            Search-->>Runner: 6. 返回单文档内真实词法/向量得分与排名
        end
        Runner->>Attr: 7. 综合主响应 + 诊断记录 + 对照探针运行判定树
        Attr-->>Runner: 8. 输出主根因标签 + 辅因 + 结构化证据链
    end
```

#### 自动归因判定表（按优先级短路匹配主根因，同时记录命中辅因）

| 优先级 | 根因标签（Root Cause Code） | 自动化判定条件（基于真实接口字段） | 典型修复方向建议 |
| :---: | :--- | :--- | :--- |
| **P1** | `FILTER_OVER_PRUNED` | 诊断记录 `aggregatedFilterStats` 非空且 `postFilterCandidates === 0`（或 `filteredByDate + filteredByCategory + filteredBySource > 0` 且单文档无过滤探针可命中） | 检查 `DateRangeFilterNormalizer` 时区边界、`DocDateUtc` 提取准确性或 `category`/`sourceId` 归一化 |
| **P2** | `VECTOR_COVERAGE_INCOMPLETE` | `executions` 含 `reasonCode === 'vector_coverage_incomplete'` 或 `'query_vector_unavailable'` 或 `'mode_unavailable'` 或 `'lexical_only'`（且请求模式为 `semantic`/`hybrid`） | 补齐知识库向量化作业或检查嵌入模型状态与 `EmbeddingSpecId` 绑定 |
| **P3** | `INDEX_DEGRADED_OR_FALLBACK` | `response.indexDegraded === true` 或 `executions` 含 `reasonCode === 'index_degraded'` 或 `timingChain.spans` 含 `kb.lexical.like-fallback` | 触发 `/api/knowledge-bases/{id}/lexical-index/backfill` 或修复 FTS5 索引 |
| **P4** | `RERANK_RANK_DROPPED` | 诊断记录 `rerankExecuted === true` 且目标切片 `scoreTrace.preRerankRank <= 3` 但 `scoreTrace.rerankRank > 3`（`rankDelta < 0`），或 `rerankDegraded === true` | 检查 Rerank 模型领域适配性、截断长度或重排超时降级原因 |
| **P5** | `RRF_RANK_DROPPED` | 存在以下任一证据：① 目标切片在 `hits` 中 `scoreTrace.lexicalRank <= 3` 或 `vectorRank <= 3`，但 `rrfRank > 5`；② 目标未进主查询 Top-10，但**单文档对照探针成功精确命中**（说明单文档召回正常，在跨文档/跨库竞争与 RRF 融合中被压低） | 调整 RRF 常数 $k$ / 双路权重或核查同库高噪声模板文档干扰 |
| **P6** | `CHUNK_BOUNDARY_SPLIT` | `gt.bucket === 'chunk_boundary'`，且单文档探针仍 Miss 或仅命中相邻两块之一且 `coverage < 0.6` | 增大 `ChunkingSpec` 的 `OverlapTokens` 或优化按段落/语义边界切分策略 |
| **P7** | `LEXICAL_TOKEN_MISS` | 词法通道已执行（`completedChannels` 含 `lexical`）、未触发 P1–P3，且 `kb.fts.match` 输出为 0 或单文档探针 `lexical` 模式仍 Miss | 检查中文分词词典/标识符子词切分（CamelCase/snake_case）或停用词过度过滤 |
| **P8** | `SEMANTIC_DRIFT_OR_LOW_SIMILARITY` | 向量通道已完整执行（`completedChannels` 含 `vector`，无覆盖率缺失），但目标未进入向量 Top-K 或 `scoreTrace.vector` 显著低于 Top-1 | 检查嵌入模型维度/前缀配置（`QueryPrefix`/`DocumentPrefix`）或长文本截断（`MaxTokens`） |
| **P9** | `UNKNOWN_UNATTRIBUTED` | 以上规则均未命中（如 L1 缓冲被淘汰且服务端返回异常状态） | 附带原始 `traceId` 与 `timingChain.summary.verdict` 供人工复盘 |

---

## 6. CLI 参数契约、脱敏报告与 CI 门禁集成

### 6.1 CLI 参数契约

脚本入口：`scripts/benchmark-random-span.mjs`（使用 Node 原生 `util.parseArgs` 解析）。

| 参数 | 类型 / 默认值 | 说明 |
| :--- | :--- | :--- |
| `--base <url>` | string / `http://127.0.0.1:5124` | 目标服务根地址（支持直连 `http://127.0.0.1:5124` 或插件网关 `http://127.0.0.1:5272`） |
| `--api-prefix <path>` | string / 自动探测 | 默认先探测 `/api/system/health`，失败再探测 `/plugins/reference-rag/api/system/health` |
| `--seed <value>` | string / `20261231` | 确定性随机种子，同语料同种子 100% 复现用例集 |
| `--kb <id1,id2,...>` | csv / 自动发现全部启用 KB | 指定评测目标知识库 ID 列表（跨库最多 8 个） |
| `--modes <list>` | csv / `lexical,hybrid` | 检索模式列表（`auto,lexical,semantic,hybrid`） |
| `--dimensions <list>` | csv / `all` | 验收维度（`single_doc,same_dir,cross_dir,single_kb,cross_kb,metadata_filter`） |
| `--buckets <list>` | csv / `head,middle,tail,chunk_boundary` | 位置分桶子集 |
| `--strategies <list>` | csv / `exact_span,denoised_keywords,perturbed_truncated,long_query` | 查询生成策略子集 |
| `--samples-per-bucket <n>` | int / `4` | 每个「维度 × 位置分桶」抽取的真实样本数 |
| `--top-k <n>` | int / `10` | 检索返回条数（计算 Hit@1/3/5/10、MRR、NDCG@K） |
| `--concurrency <n>` | int / `2` | 评测请求并发度（受控限流，避免打满本地 SQLite/模型显存） |
| `--low-rank-threshold <n>` | int / `3` | 触发自动根因归因的排名阈值（默认 Miss 或 Rank > 3） |
| `--probe-single-doc` | boolean / `true` | 对跨文档/跨库 Miss 用例启用单文档对照探针以精准区分 `RRF_RANK_DROPPED` 与 `LEXICAL_TOKEN_MISS` |
| `--baseline <path>` | string / 可选 | 上一次 `report.json` 路径，输出各维度 Delta 退化对比 |
| `--out-dir <path>` | string / `support/artifacts/benchmarks/<ts>-<seed>` | 报告输出目录（默认位于 `.gitignore` 忽略目录） |
| `--gate-hit5 <float>` | float / `0.75` | 门禁阈值：综合 `Hit@5` 下限 |
| `--gate-p95-ms <int>` | int / `1500` | 门禁阈值：服务端 `P95` 延迟上限（ms） |
| `--gate-zero-leak` | boolean / `true` | 门禁阈值：范围隔离与元数据边界负例泄露率必须严格为 `0%` |
| `--dry-run-sample` | boolean / `false` | 仅执行抽样并落盘脱敏 `cases.json`，不发起检索（便于人工抽检 Ground Truth 质量） |

**典型运行示例（严格使用占位符，凭据仅由环境变量注入）**：

```bash
# 方式 1：读取本地 /env/.envdev 环境变量执行全维度评测
node --env-file=env/.envdev scripts/benchmark-random-span.mjs \
  --base http://127.0.0.1:5124 \
  --seed 20261231 \
  --modes lexical,hybrid \
  --dimensions all \
  --samples-per-bucket 5 \
  --gate-hit5 0.80 \
  --gate-p95-ms 1200

# 方式 2：使用 API Key Token（需含 sources:read, index:read, search:read, system:read）
RR_TOKEN=sk-proj-test-secret-key-1234567890 \
  node scripts/benchmark-random-span.mjs --base http://127.0.0.1:5124 --seed fixed-ci-01
```

### 6.2 脱敏报告输出规范（JSON + Markdown）

输出目录默认位于 `support/artifacts/benchmarks/<timestamp>-<seed>/`（遵循 `AGENT.md` 第 8.7 节，绝不写入 `docs/` 或提交到 Git）：

1. **`report.json`（机器可读，用于基线对比与 CI 解析）**：
   - `meta`：`runId`, `timestampUtc`, `seed`, `targetBase`（剥离任何 userinfo/query token）, `cliArgs`（白名单参数）, `serviceHealth`
   - `summary`：全局 `Hit@1/3/5/10`、`MRR@10`、`NDCG@5/10`、`P50/P95/P99`、双路激活率、降级率、负例零泄露率
   - `breakdowns`：按 `dimension`（6 维）、`bucket`（4 分桶）、`strategy`（4 策略）、`mode`（检索模式）四维交叉透视表
   - `rootCauseSummary`：按 9 类根因标签聚合的计数、占比与 Top 示例 `traceId`
   - `baselineDiff`（若传入 `--baseline`）：各项指标增量与退化告警列表
   - `cases[]`：脱敏后的逐条明细（含 `gt` 定位、实际命中排名、`scoreTrace` 摘要、`timingChain.summary`、归因结果；**正文摘要截断 ≤ 120 字符**）
2. **`report.md`（人类可读复盘报告）**：
   - 顶层结论与门禁红绿灯总览表
   - 6 维验收矩阵得分表 + 4 位置分桶热力对比表
   - Miss 根因归因分布（按占比降序）+ Top-10 典型 Miss 诊断卡片（附 `traceId`、期望行号、实际 Top-1、归因证据、建议动作）
   - 若有基线，附退化/提升对照表
3. **强制二次脱敏器（Client-Side Redactor）**：
   - 在落盘 JSON/MD 与控制台打印前，对所有字符串字段强制执行与 `TraceRedactionHelper.cs#L15-L49` 同源的正则清洗（替换 `Bearer \S+`、`sk-[A-Za-z0-9_-]{8,}`、`lwt_live_\S+`、`password/token/secret/api_key` 键值对以及当前进程注入的 `WEB_ADMIN_PASSWORD` / `RR_TOKEN` 为 `[REDACTED]`）。
   - 报告生成后可无缝通过 `scripts/security-scan.ps1` 凭据扫描门禁。

### 6.3 CI 与回归门禁集成策略

- **退出码契约**：
  - `0`：全部门禁阈值达标（`Hit@5 >= gate`、`P95 <= gate`、负例泄露率 `=== 0%`、基线无超过容忍阈值的回退）。
  - `1`：业务质量门禁未达标（召回/延迟/隔离泄露/基线退化）。
  - `2`：基础设施或配置错误（鉴权失败、服务不可达、目标语料为空）。
- **与 `scripts/verify-gate.ps1` 的分层集成**：
  - 日常 PR 快速门禁（`verify-gate.ps1` 默认模式）保持无外部服务依赖，仅运行 `scripts/lib/recall-benchmark/*.test.mjs` 纯单元测试（PRNG 确定性、分桶逻辑、指标计算、归因规则判定表、脱敏器）。
  - 集成/发布前门禁：在 `verify-gate.ps1` 新增可选开关 `-RecallBenchmark`（或独立 Nightly Workflow），在隔离测试实例上以固定 `--seed` 执行小规模冒烟基准（`--samples-per-bucket 2`），将 `report.md` 上传为 CI Job Summary / Artifact。

---

## 7. 分阶段实施路线、验收标准与回退方案

### 7.1 分阶段实施路线

| 阶段 | 交付物 | 核心范围 | 预估工作量 |
| :--- | :--- | :--- | :--- |
| **Phase 1：抽样引擎与 6 维核心评测** | `scripts/benchmark-random-span.mjs`、`http-client.mjs`、`prng.mjs`、`span-sampler.mjs`、`matrix-planner.mjs`、`metrics.mjs` + 单元测试 | 确定性种子抽样（4 分桶 × 4 策略）、6 维验收矩阵（含隔离与日期/元数据负例）、`Hit@K/MRR/NDCG@K/P50/P95` 计算 | 2–3 天 |
| **Phase 2：可观测性联动与自动 Miss 归因** | `miss-attributor.mjs`、`reporter.mjs` + 归因判定表单元测试 | 即时回查 `GET /api/diagnostics/traces/{traceId}`、单文档对照探针、9 类根因自动判定、脱敏 JSON + Markdown 双格式报告 | 1.5–2 天 |
| **Phase 3：基线对比与门禁集成** | `--baseline` 漂移比对模块、`verify-gate.ps1` 可选开关集成、使用文档更新 | 跨版本召回/延迟退化检测、退出码门禁、CI Artifact 留档与清理规范对接 | 1 天 |

### 7.2 可测验收标准（输入 / 预期 / 失败判据）

| 验收项 | 输入条件 | 预期输出 | 失败判据 |
| :--- | :--- | :--- | :--- |
| **AC-1 确定性复现** | 同一知识库快照下，使用相同 `--seed 20261231 --dry-run-sample` 连续运行 2 次 | 两次生成的 `cases.json` 除 `timestampUtc` 外字节级完全一致（SHA-256 相同） | 任意 `caseId`、`query` 或 `startLine..endLine` 出现漂移 |
| **AC-2 四分桶与四策略覆盖** | 对包含 ≥ 20 切片的真实文档执行全策略抽样 | `head`、`middle`、`tail`、`chunk_boundary` 均产出有效样本；`long_query` 长度均 > 24 字符 | 任一分桶缺失（在文档切片数充足前提下）或 `chunk_boundary` 样本未跨越 2 个相邻切片 |
| **AC-3 范围与元数据零泄露** | 执行 M1(`single_doc`)、M2(`same_dir`)、M3(`cross_dir` 负例)、M6(`metadata_filter` 边界负例 + `dateFrom > dateTo`) | 全部隔离/边界负例泄露数为 `0`；M6 边界负例诊断记录 `RecallFilterStats` 对应过滤计数 `> 0`；非法日期返回 `HTTP 400` | 出现任意 1 条越界命中，或非法日期未返回 400 |
| **AC-4 Miss 自动归因闭环** | 构造 3 类受控故障夹具：① 纯词法库跑 `semantic`；② 日期边界外查询；③ 跨切片边界截断查询 | 归因引擎分别准确输出 `VECTOR_COVERAGE_INCOMPLETE`、`FILTER_OVER_PRUNED`、`CHUNK_BOUNDARY_SPLIT` 并附带真实 `traceId` 与证据字段 | 归因错误或全部落入 `UNKNOWN_UNATTRIBUTED` |
| **AC-5 凭据脱敏与安全门禁** | 注入模拟凭据 `WEB_ADMIN_PASSWORD=your_secure_password_here`、`RR_TOKEN=sk-proj-test-secret-key-1234567890` 运行全流程，随后执行 `pwsh scripts/security-scan.ps1` | `report.json`、`report.md` 及 stdout 中零出现原始凭据字符串；`security-scan.ps1` 退出码为 `0` | 任意输出文件检出明文凭据或安全门禁失败 |
| **AC-6 纯单元测试通过** | 运行 `node --test scripts/lib/recall-benchmark/*.test.mjs` | PRNG、行重叠判定、MRR/NDCG 数学公式、9 类归因规则、脱敏器全部单测通过 | 任一单测失败 |

### 7.3 风险与回退方案

| 风险场景 | 触发条件 | 回退操作 | 恢复验证 |
| :--- | :--- | :--- | :--- |
| **评测并发影响在线/Dev 宿主性能** | 运行期间宿主 `P95` 飙升或 `/api/performance/search-traces/health` 出现 `TotalDroppedQueueFull > 0` | 立即 `Ctrl+C` 中止脚本（脚本只读无状态，无脏数据遗留），将 `--concurrency` 降为 `1` 并减小 `--samples-per-bucket` | 查询 `GET /api/performance/search-traces/health` 确认 `State === 'Healthy'` |
| **L1 环形缓冲淘汰导致归因信息退化** | 单次运行检索量超过 1024 且未即时回查 `traceId` | 确保在 `EXECUTE` 阶段同步/即时完成 `GET /api/diagnostics/traces/{traceId}` 回查；若仍缺失则回退仅依据响应体 `timingChain` + `executions` 归因并标记 `l1Evicted: true` | 验证 Miss 用例 `traceSource === 'ring_buffer'` 占比 = 100% |
| **CI 门禁误报阻断发版** | 语料变动或模型切换导致固定基线失效 | 在 `verify-gate.ps1` 中关闭 `-RecallBenchmark` 开关（或在 CI 变量中切换为 `--advisory-only` 仅告警不阻断退出码），待重新生成新基线后再恢复强制门禁 | 确认主构建与常规 `verify-gate.ps1` 恢复绿色退出码 `0` |
| **报告产物堆积占用磁盘** | `support/artifacts/benchmarks/` 累积多轮大报告 | 按 `AGENT.md` 第 8.7 节清理旧运行目录（保留最近 N 份 `report.json` 基线即可） | 确认目录体积回落且 `git status` 保持纯净 |
