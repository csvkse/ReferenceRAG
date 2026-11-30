# ReferenceRAG 分词、实体识别与知识图谱一体化终极优化方案（无历史兼容包袱版）

> **文档定位**：本文档汇总并统合以下前期调研结论，形成一份覆盖 **BM25/FTS5 底层分词、知识图谱与阅读器实体构建、语义与查询分析层** 的端到端完整落地方案。因系统尚未正式上线，**无需保留任何历史数据兼容性包袱**，所有表结构、管道与契约均按最简、最强一致性原则一次到位设计。
>
> **关联前置调研文档**：
> - [graph-api-key-and-mcp-upgrade-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/graph-api-key-and-mcp-upgrade-design.md)（已完成 P0+P1+P2）
> - [graph-entity-curation-and-durable-override-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/graph-entity-curation-and-durable-override-design.md)
> - [graph-curation-group-scope-and-conflict-resolution-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/graph-curation-group-scope-and-conflict-resolution-design.md)
> - [graph-advanced-ner-and-rule-types-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/graph-advanced-ner-and-rule-types-design.md)
> - [graph-pluggable-ner-provider-architecture-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/graph-pluggable-ner-provider-architecture-design.md)
> - [jieba-usage-audit-and-layered-optimization-plan.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/jieba-usage-audit-and-layered-optimization-plan.md)

---

## 1. 全局架构蓝图：三层同源、规则统一、零静态词典污染

```mermaid
flowchart TB
    subgraph Governance["统一治理底座 (CatalogStore 全局目录库)"]
        Groups["curation_rule_groups (分组 & 优先级)"]
        Rules["curation_rules (8类规则原语)"]
        Bindings["curation_group_bindings (Global / 多选KB / 多选Doc)"]
        Compiler["CompiledRuleCache (Decorator: 冲突消解 + 环路熔断 + 内存快照)"]
        Groups --> Rules --> Compiler
        Bindings --> Compiler
    end

    subgraph Providers["可插拔 NER 后端 (INerProvider + 状态机)"]
        P_Jieba["JiebaLocalProvider (0~2ms 兜底)"]
        P_Onnx["OnnxNerProvider (Chinese BERT / GLiNER-ONNX)"]
        P_Http["HttpRemoteNerProvider (SpaCy / HanLP / UIE)"]
        P_Llm["LlmNerProvider (LLamaSharp / OpenAI)"]
        P_Cascade["CascadeHybridProvider (ONNX初筛 + LLM精修)"]
    end

    Compiler -->|"1. 词典边界同步"| BM25["【层一】BM25 / FTS5 底层分词<br/>SqliteKnowledgeBaseStore + TokenizationCacheProxy<br/>(保留 CutForSearch 亚毫秒底座 + 后置边界补全)"]
    Compiler -->|"2. 规则过滤责任链"| GraphNER["【层二】图谱构建 & 阅读器实体标注<br/>CircuitBreaker -> CurationRuleNerDecorator<br/>(origin='auto'/'manual' 抗重建固化)"]
    Providers --> GraphNER
    Compiler -->|"3. 专名口径对齐"| QueryLayer["【层三】语义与查询分析层<br/>JiebaPosAnalysisAdapter (3.0x加权)<br/>ContextIdfTermSelector + StatisticalPrfOperator"]
    Providers -.->|"可选轻量实体识别"| QueryLayer
```

---

## 2. 头脑风暴：可行性、逻辑闭环与性能瓶颈治理

### 2.1 三大核心痛点的根本消除
1. **为什么之前「图谱、阅读器、BM25」各自为政？**
   - `EntityNerExtractor`、`JiebaPosAnalysisAdapter` 和 `SqliteKnowledgeBaseStore` 各自独立调用 `jieba.NET`，没有统一的规则和词表事实源；修改了图谱节点，阅读器和 BM25 照样切碎专有名词。
   - **新方案**：以全局 `CatalogStore` 的 `CompiledRuleCache` 作为唯一词表与边界事实源，三层共用同一套编译快照 `CompiledCurationRuleSet`。
2. **为什么不能修改 `jieba.NET` 全局静态 `WordDictionary`？**
   - [LexicalSegmenterWarmup.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/LexicalSegmenterWarmup.cs#L8-L9) 已证实 `WordDictionary` 是进程级静态单例。如果为知识库 A 添加专有词，会直接污染知识库 B 的分词结果。
   - **新方案**：保持 `JiebaSegmenter` 静态词典纯净，所有分库/分文档的 `no_split`、`whitelist`、`force_split`、`alias` 均在内存编译期通过 `AhoCorasickMatcher` 与 `TokenizationCacheProxy` 后适配完成，**彻底隔离多知识库**。
3. **为什么不直接把 FTS5 建索引也换成 ONNX/LLM 或原生 C++ 插件？**
   - FTS5 倒排需要保留全量非实体词（动词、报错码、配置键）且需维持几十万切片的亚毫秒吞吐，ONNX/LLM 无法承担；原生 C++ 插件（`simple` / `cppjieba`）会破坏 Windows 桌面端与 Linux 容器的零原生依赖部署优势。
   - **新方案**：FTS5 保留 C# `CutForSearch` 预分词 + `tokenizer_version` 机制（升级为 `jieba-0.42.2/curated-v2`），仅在后处理阶段补充固化边界 token 与同义词扩展，兼顾跨平台零依赖与最高召回精度。

---

## 3. 业界方案对比与本系统基础设施复用

| 领域 | 业界主流参考 | 本系统已具备的可复用基础设施（[Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props)） |
|---|---|---|
| **多后端 NER** | SpaCy + GLiNER-ONNX + Presidio + LLM Fallback | `Microsoft.ML.OnnxRuntime` (`1.24.4` 含 CPU/CUDA/DirectML/OpenVINO)、`BERTTokenizers` (`1.2.0`)、`Tokenizers.HuggingFace` (`3.23.1`)、`Microsoft.Extensions.AI` (`10.10.0`)、`LLamaSharp` (`0.30.0`) |
| **规则层级与冲突** | ServiceNow Dictionary Overrides / Drools Salience | `CatalogStore`（全局目录 SQLite）、`KnowledgeBaseScopeResolver`、`McpCatalogRegistry`（组合模式） |
| **实体消解约束** | Entity Resolution `Must-Link` / `Cannot-Link` | `AhoCorasickMatcher`（`O(N)` 最长匹配）、`EntityTrieMatcher`（前端阅读器） |
| **FTS5 中文分词** | SQLite Trigram / Bigram / C++ 插件 / 应用层预分词 | `SqliteKnowledgeBaseStore` 已实现 C# 预分词 + `tokenizer_version` 版本追踪与重建机制 |

---

## 4. 三大核心层详细设计

### 4.1 统一规则固化底座（8 大规则原语 + 分组多作用域 + 冲突消解）

1. **8 大规则原语（Rule Primitives）**：
   - `stopword`（停用词排除：`伯父/仁兄/上山/中那/之极/仰天`）
   - `whitelist`（缺失实体强制补充：`无崖子 (person)`、`珍珑棋局 (term)`）
   - `alias`（Must-Link 别名归并：`乔帮主 -> 萧峰`、`段誉笑 -> 段誉`）
   - `type_fix`（类型修正：`少林寺: term -> org`）
   - `no_split`（防拆分原子锁定：`慕容复`、`ReferenceRAG.ApiHost`、`太湖聚贤庄`）
   - `no_merge`（Cannot-Link 硬性防合并：`段正淳 != 段正明`、`Java != JavaScript`）
   - `force_split`（强拆分边界：`段誉王语嫣 -> [段誉, 王语嫣]`）
   - `affix_trim`（声明式词缀剥离：如 `person` 尾部单字动词 `心/笑/叹/道/见` 自动剥离并归并）

2. **全局目录库极简 Schema（无历史兼容包袱）**：
   - `curation_rule_groups(id, name, description, priority, channels, target_providers, is_enabled, created_at, updated_at)`
   - `curation_rules(id, group_id, rule_type, pattern, canonical_name, entity_type, channels, target_providers, salience, is_enabled, source, status, updated_at)`
   - `curation_group_bindings(id, group_id, scope_type ['global'|'kb'|'document'], kb_id, document_id, created_at)`
   - `ner_channel_provider_bindings(id, channel ['graph'|'reader'|'query'], kb_id, provider_id, fallback_provider_id, config_json, is_enabled, updated_at)`
   - 各知识库 `graph.db` 的 `graph_nodes` / `graph_edges` 直接内置 `origin TEXT NOT NULL DEFAULT 'auto'` 列。

3. **多渠道正交配置与渠道后端路由（`channels` + `ner_channel_provider_bindings`）**：
   - **规则正交过滤与分组继承语义**：采用**单套规则 + 多选适用渠道**（`CompiledRuleCache` 按 `(channel, kbId, docId, providerId)` 编译快照），规则表的 `channels` / `target_providers` 默认为 `'inherit'`（继承所属分组），若显式配置则与所属分组**取交集**（`Group ∩ Rule`）：
     - `stopword` / `type_fix` / `no_merge`：默认仅作用于 `['graph', 'reader', 'query']`，**默认不作用在 `fts`**，防止误删普通词导致 BM25 全文检索漏召回；
     - `no_split` / `whitelist` / `force_split` / `alias`：默认全渠道 `['fts', 'graph', 'reader', 'query']` 生效（一次配置，四端同源）；
     - `target_providers` 默认 `'all'`（全部后端通用），`fts` 固定传入 `providerId = "jieba"`，复合后端（`Cascade`）以其主抽词阶段 `providerId` 匹配。
   - **独立的渠道后端路由配置**（全局默认 + 按 `kbId` 覆盖，不与每条规则耦合）：
     - `fts`：锁定 `Jieba CutForSearch + 固化边界规则`，不开放 ONNX/LLM 选项以保障倒排吞吐；
     - `graph`：可选 `Jieba` / `ONNX (BERT/GLiNER)` / `HTTP (SpaCy/HanLP/UIE)` / `LLM` / `Cascade` + 兜底链（默认推荐 `ONNX` 或 `Cascade`）；
     - `reader`：可选 `Jieba` / 轻量 `ONNX` / `HTTP` + 兜底链（兼顾百毫秒响应）；
     - `query`：可选 `Jieba` / 轻量 `ONNX`（10–30ms 低延迟）。

4. **确定性冲突消解策略（`ICurationConflictStrategy`）**：
   - **作用域优先级**：$\text{Document} \succ \text{KnowledgeBase} \succ \text{Global}$；
   - **同层裁决**：`Group.Priority` → `Rule.Salience` → `UpdatedAt`；
   - **硬约束**：`no_merge (Cannot-Link)` 拥有最高否决权；`alias` 链编译期自动路径压缩（`A→B→C` 压为 `A→C`），环路在写入期直接拦截或熔断并标记 `ConflictBlocked`。

---

### 4.2 层一：BM25 / FTS5 索引与结巴分词优化
涉及：[SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs)、[TokenizationCacheProxy.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Storage/Services/TokenizationCacheProxy.cs)、[BM25Searcher.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Search/Services/BM25Searcher.cs)、[LexicalIndexCoordinator.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Database/LexicalIndexCoordinator.cs)。

1. **Tokenizer 升级（`jieba-0.42.2/curated-v2`）与缓存键隔离**：
   - 保持 `JiebaSegmenter.CutForSearch` 亚毫秒级切词主干；`TokenizeBatch` 透传 `(kbId, docId)`，且 `TokenizationCacheProxy` 缓存键必须包含 `(kbId, docId, ruleDigest, textHash)`，杜绝跨库/跨文档规则串缓存；
   - 在 `TokenizeLexical(text, kbId, docId)` 中接入 `CompiledRuleSetAdapter`（从内存快照读取，无 SQL 开销）：
     - **原子词补全（`no_split` / `whitelist`）**：通过 `AhoCorasickMatcher` 扫描原文，若命中原子词（如 `慕容复`、`ReferenceRAG.ApiHost`），强制将其完整 token 保留/追加到 FTS5 词串中，确保精确词组 100% 命中；
     - **强拆替换（`force_split`）**：对误粘连复合词按配置边界拆分后再写入 FTS5；
     - **停用词降噪（可选）**：仅对显式勾选了 `fts` 渠道的规则生效。
2. **查询侧双向等价簇扩展**：
   - 在 `CompiledRuleSet` 中为 `fts` 渠道构建**双向等价簇（`EquivalenceClusters`）**（按 `kbId` 作用域生效，并受 `no_merge` 硬边界隔离）；无论用户搜别名（`乔帮主`）还是主名（`萧峰`），均自动扩展为 `(萧峰 OR 乔帮主 OR 萧大王)`，彻底消除单向扩展漏召回。
3. **单文档定向重分词与版本驱动重算**：
   - 针对**文档级** `fts` 规则变更，提供单文档级 FTS5 定向重分词接口（仅重算该文档切片，耗时 <50ms），避免触发整库重算；全局/KB 级 `fts` 规则变更时再结合 `kb_manifest.tokenizer_version` 与 `fts_rule_digest` 触发增量重算。

---

### 4.3 层二：知识图谱实体构建与阅读器标注优化
涉及：[EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs)、`GraphIndexingService`、`SqliteGraphStore`、`GraphController`。

1. **多后端 `INerProvider` 接入**：
   - 抽象 `INerProvider` + `INerLabelAdapter`（统一输出 `person/location/org/term` + `Confidence` + `Span`）；
   - 实现 `JiebaLocalProvider`（内置零依赖兜底）、`OnnxNerProvider`（复用 `OnnxRuntime` + `BERTTokenizers`，支持 Chinese BERT-NER / GLiNER-ONNX）、`HttpRemoteNerProvider`（SpaCy/HanLP/UIE）与 `CascadeHybridProvider`（ONNX/Jieba 初筛 + LLM 低置信度复核）。
   - 受 `CircuitBreakerNerDecorator`（熔断自动降级至 Jieba）与 Provider 生命周期状态机（`Uninitialized → Loading → Ready → Degraded / Unloaded`）保护。
2. **规则过滤责任链、就地应用与抗重建固化**：
   - 所有 Provider 产出统一经过 `CurationRuleNerDecorator`：`ForceSplit → NoSplit锁定 → AffixTrim → Stopword → Cannot-Link守卫 → Alias归并 → TypeFix`。
   - `SqliteGraphStore` 重建时仅执行 `DELETE FROM graph_nodes WHERE origin = 'auto'`（及对应 `auto` 边），并在末尾执行 `ReplayManualOverridesAsync()`：**重放 `manual` 边前校验两端节点是否存在**（属于 `whitelist` 则自动补建节点，若对应文档已删除则标记为 `Dangling` 提示，不产生悬空边）；规则提交时支持默认**就地增量应用（In-Place Apply）**，秒级合并/清理现存 `graph.db`。
3. **阅读器联动与白名单置顶防截断**：
   - `GET /api/graph/document-entities` 在 `kbId` 未传时，自动通过 `CatalogStore` 根据 `path` / `source` 反查归属知识库，确保知识库级与文档级规则在阅读器中自动生效；
   - 返回实体清单前将命中 `whitelist` / `no_split` 的固化实体**置顶优先保留**，防止在 `limit = 80` 截断时被高频长尾词挤掉。

---

### 4.4 层三：语义与查询分析层优化
涉及：[JiebaPosAnalysisAdapter.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/JiebaPosAnalysisAdapter.cs)、[ContextIdfTermSelector.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/ContextIdfTermSelector.cs)、[StatisticalPrfOperator.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/StatisticalPrfOperator.cs)、[GraphSearchTools.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/GraphSearchTools.cs)。

1. **查询专名加权口径统一（`JiebaPosAnalysisAdapter`）**：
   - 在分析用户 Query 前先用 `CompiledRuleSet`（或可选轻量 `OnnxNerProvider`）锁定专有名词与 `no_split` 边界，赋予准确的 `3.0x` 专名权重；把原本被切碎或粘连的查询词（如 `段誉笑` → `段誉`）还原后再送入检索计划。
2. **选词与 PRF 扩词降噪（`ContextIdfTermSelector` & `StatisticalPrfOperator`）**：
   - 接入 `Stopwords`、`AffixTrim` 与 `Aliases`，阻止 `伯父/上山/中那/段誉笑` 进入 PRF 扩展词集，提高二次召回纯度。
3. **Agent 自驱策展闭环（MCP `graph_curate_entities`）**：
   - 配合已上线的 `graph_stats`、`graph_document_entities`、`graph_search`、`graph_subgraph`，Agent 发现噪声后可直接调用 `graph_curate_entities` 批量提交分组规则（`stopword` / `alias` / `no_split` / `no_merge` / `whitelist` 等）并挂载到指定 KB 或文档，立即生效且永久固化。

---

### 4.5 专用全局分词与实体治理页面（`/ner-curation`）

1. **独立全局页面的定位与布局**：
   - 因规则同时服务 **BM25、知识图谱、阅读器、查询分析** 四大模块，需建设独立的全局治理页面（如 `/ner-curation`「分词与实体治理」）：
     - **左侧分组与渠道挂载面板**：分组增删改、优先级拖拽/排序、渠道多选开关（`fts` / `graph` / `reader` / `query`）、作用域多选绑定（`Global` / 多选 `KB` / 多选 `Document`）；
     - **右侧规则明细与冲突审计**：支持 8 类规则复选框多选批量操作（移动分组、启停、导出/导入词包），实时标出 `Active` / `Shadowed`（被谁覆盖）/ `ConflictBlocked` 状态；
     - **后端 Provider 与多渠道性能评测沙箱（Playground + Benchmark）**：
       - 配置各渠道默认的 `INerProvider`（Jieba / ONNX / HTTP / LLM 级联）及健康熔断状态；
       - **即时对比试跑（Playground）**：输入自定义文本或抽取文档片段（单次文本硬上限 `5,000` 字防超时），选择目标渠道与 KB/文档作用域，多选后端实时对比「优化前 vs 优化后」的切词/实体结果、命中规则溯源（`Active`/`Shadowed`）与多后端差异（Diff）；
       - **文档基准压测（Benchmark）**：复用 `/api/graph/benchmark` 纯内存沙箱模式（统一暴露 `POST /api/ner-curation/benchmark`，受 `search:benchmark` 管控；`LLM`/`Cascade` 样本上限 `50,000` 字且支持超时/取消），选择测试文档与可选 Ground Truth 期望实体清单：有 Ground Truth 时输出真实 **Precision / Recall / F1**，无 Ground Truth 时以选定基线后端输出 **相对召回率（Recall vs Baseline）** 与差异实体，同步展示耗时（ms）、吞吐（字/秒）与提速倍数。
2. **权限作用域与门禁对齐（`McpCatalogRegistry`）**：
   - 规则/路由查询与 Playground 试跑归属 `index:read`，规则/路由增删改归属 `index:write`，`POST /api/ner-curation/benchmark` 归属 `search:benchmark`（`Execute`），并在 `McpCatalogRegistry.cs` 同步注册 `RouteHint`，确保通过 `EndpointScopeParityGateTests` 与 `ApiKeyAuthorizationTests` 门禁。
3. **与现有页面的轻量化联动**：
   - `/graph` 节点浮层与 `/reader` 实体卡片仅保留轻量快捷按钮（「拉黑噪声词」「合并别名」「管理规则」），点击直接落库或带参跳转至 `/ner-curation`。

---

## 5. 设计模式全景汇总

| 设计模式 | 落地组件 | 解决的核心问题 |
|---|---|---|
| **策略模式 (Strategy)** | `INerProvider` / `INerRoutingStrategy` / `ICurationConflictStrategy` | 多后端抽取算法切换、多场景路由、冲突裁决可插拔 |
| **责任链模式 (Chain of Responsibility)** | `ForceSplit → NoSplit → AffixTrim → Stopword → CannotLink → Alias → TypeFix` | 确保多类边界与清洗规则按确定性顺序执行，互不干扰 |
| **适配器模式 (Adapter)** | `INerLabelAdapter`、`CompiledRuleSetAdapter`、`GraphCurationCommandAdapter` | 屏蔽不同后端标签格式与底层表结构差异，统一对外契约 |
| **组合模式 (Composite)** | `CurationRuleGroup` + `CurationRuleItem` + `CurationGroupBinding` | 支持分组复用、规则多选与 Global/KB/Document 多级挂载 |
| **装饰器模式 (Decorator)** | `CurationRuleNerDecorator`、`CircuitBreakerNerDecorator`、`CompiledRuleCache` | 规则统一后置增强、熔断保护与内存快照缓存 |
| **状态机模式 (State Machine)** | Provider 生命周期状态机 & 规则状态机（`Active/Shadowed/ConflictBlocked/Disabled`） | 显存/服务异常平滑降级，冲突状态透明可观测 |

---

## 6. 建议实施路线（绿色新建，分四阶段交付）

1. **Phase 1：规则固化底座与冲突消解引擎**
   - 在 `CatalogStore` 建表（`curation_rule_groups` / `curation_rules` / `curation_group_bindings`），在 `graph.db` 增加 `origin` 列；实现 `CompiledRuleCache`、8 类规则过滤链与 `ClearAutoGeneratedAsync`。
2. **Phase 2：BM25 / FTS5 与查询分析层同源改造**
   - `TokenizationCacheProxy`、`SqliteKnowledgeBaseStore`（`curated-v2`）、`JiebaPosAnalysisAdapter`、`ContextIdfTermSelector`、`StatisticalPrfOperator` 全面接入 `CompiledRuleSet`。
3. **Phase 3：可插拔 `INerProvider` 与 ONNX/HTTP/LLM 接入**
   - 落地 `INerProviderRegistry`、`OnnxNerProvider`（复用 `OnnxRuntime` + `BERTTokenizers`）、`HttpRemoteNerProvider`、`CascadeHybridProvider` 与熔断状态机，并接入 `/graph` 构图沙箱对比评测。
4. **Phase 4：专用全局控制台与 Agent MCP 策展闭环**
   - 上线独立全局页面 `/ner-curation`（分组、多选知识库/文档/渠道挂载、`Shadowed`/`ConflictBlocked` 冲突可视化、Provider 配置与实时分词/NER 试跑沙箱），在 `/graph` 与 `/reader` 增加快捷入口，上线 MCP 工具 `graph_curate_entities` 并在内置浏览器完成全链路验收。
