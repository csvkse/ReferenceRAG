# Agent 驱动的知识图谱与文档实体分词优化及持久化固化方案

> 本文档针对当前图谱与阅读器中出现的中文 NER 分词噪声（人名后缀粘连、称谓误标、方位词误标、切词残留、缺失实体与弱共现边问题），探讨由 **Agent 协同优化并持久化固化（不被重建破坏）** 的可行性、业界方案对比、设计模式架构与具体落地方案。

---

## 1. 问题根因分析

结合 [EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs) 与 [SqliteGraphStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs) 的当前实现，问题源于以下四个层面：

| 现象 | 典型例子 | 底层根因 |
|---|---|---|
| **人名后缀动词粘连** | `段誉心`、`段誉见`、`段誉大`、`段誉听`、`段誉笑`、`段誉摇`、`段誉忙`、`段誉叹`、`段誉自` | `jieba.NET` 的 `PosSegmenter`（HMM 未登录词识别）在文学/古白话语境下，将人名后紧邻的单字动作/心理动词整体切分为单一 `nr` 词 |
| **称谓/泛词误标 `person`** | `伯父`、`伯母`、`仁兄`、`令尊`、`令爱`、`严妈妈` | 传统分词词性标注将亲属称谓、敬辞、常见社会称谓归入 `nr` 或人名类，缺少领域停用词表过滤 |
| **方位/虚词/动作误标 `location`** | `上山`、`下山`、`上马`、`中那`、`之极`、`之土`、`中自` | 地名（`ns`）启发式与词性规则未拦截“方位词+单字”“文言虚词组合”等伪地名 |
| **切词残留与强语义缺失** | `乌龟`、`仰天`；`co_occurs` 仅反映同段共现 | 缺少后置语义校验；现有 `ClearAllAsync()` 在图谱全量重建时直接 `DELETE` 全部 `graph_nodes`/`graph_edges`，手工或 Agent 修正无法留存 |

---

## 2. 头脑风暴：可行性、逻辑与性能评估

### 2.1 为什么不能只靠「每次让 LLM 全量重抽」？
- **性能与成本不可接受**：以《天龙八部》（约 123 万字）为例，当前 `EntityNerExtractor` 均衡策略仅需 **~3 秒** 完成全篇抽取；若全量改用 LLM 逐段抽取，耗时将飙升至数十分钟甚至数小时，且成本高昂。
- **最优解法（混合闭环架构）**：
  - **底层高速引擎**：继续保留 `jieba.NET PosSegmenter` + `AhoCorasickMatcher`（`O(N)` 扫描）作为毫秒~秒级基座；
  - **规则与词典自愈**：把高频噪声清洗与词典调优前置到分词和后处理管道；
  - **Agent 扮演「图谱策展人（Curator）」**：Agent 只需对**已抽取出的 Top-N 实体样本或邻接噪声**做一次语义审阅，批量下发「排除词 / 别名合并 / 补充实体 / 强语义关系」指令；
  - **图谱与阅读器同源联动**：同一套清洗与固化规则同时作用于图谱构图（`GraphIndexingService`）和阅读器实时实体抽取（`/api/graph/document-entities`），做到 **“Agent 优化一次，图谱 + 阅读器双端永久生效”**。

### 2.2 逻辑与边界关键点
1. **后缀粘连自动归并 vs 规则黑名单**：对于 `段誉笑`、`段誉叹`，理想情况不是简单丢弃（否则会损失该处共现统计），而是**归并回 `段誉`**（即 `段誉笑 -> 段誉` 的正则后缀剥离 + 别名映射），既消除了垃圾节点，又保留了真实人物频次！
2. **增量与全量重建不丢失**：所有 Agent/人工优化必须保存在**独立于自动图谱表的持久化覆写层**中。任何全量或增量重建只能清理自动生成的数据，并在重建末尾确定性重放（Replay）固化规则。

---

## 3. 业界主流方案与现有基础设施复用

### 3.1 业界主流参考
- **Jieba / PosSegmenter 词典调优与后缀剥离**：
  - 避免把「姓名+称谓/动作」整串加入用户词典，而是将基础实体名写入 `WordSegmenter.AddWord(name, freq, pos)` 提高切分优先级，再通过后置正则/词表剥离尾部高频动词与称谓后缀。
- **LightRAG / Microsoft GraphRAG 的 HITL（Human-in-the-Loop）不可变覆写层**：
  - 将实体消歧/归一化映射（`Canonicalization`）、黑名单否定（`Blocklist`）和人工强关系边存储在独立的 Sidecar 持久化表（如 `canonical_mapping` / `verified_override`）中；每次文档增量/全量摄取时，**先经过覆写层归一化再落库**，确保手工修正永不被自动化流水线覆盖。

### 3.2 当前系统可复用基础设施
- `jieba.NET`（`0.42.2`）：已内置，支持 `PosSegmenter` 与自定义词典加载/动态加词。
- `EntityNerExtractor`（[EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs)）：已抽象 `IGraphEntityExtractionStrategy` 策略接口与 `AhoCorasickMatcher`。
- `SqliteGraphStore`：每个物理知识库拥有独立的 SQLite 数据库，天然适合就地新增策展规则表，实现跨库隔离的规则固化。
- `GraphSearchTools` & `McpCatalogRegistry`：已具备 `McpPermissionGuard`（`index:write` 权限控制）和 `GraphUpsertNode` / `GraphUpsertEdge` 基础设施。

---

## 4. 基于设计模式的优化架构

```mermaid
flowchart TB
    Doc["文档文本"] --> Jieba["Jieba PosSegmenter + 自定义白名单加词"]
    Jieba --> Chain["实体后处理过滤责任链 (IEntityPostFilterStrategy)"]
    subgraph Chain["后处理策略链 (Strategy + Chain of Responsibility)"]
        S1["1. 尾部动词/动作粘连剥离 (段誉笑 → 段誉)"]
        S2["2. 通用称谓/方位词/切词残留黑名单过滤"]
        S3["3. 知识库持久化规则覆写 (停用词 / 别名合并 / 类型修正)"]
        S1 --> S2 --> S3
    end
    Chain --> AutoGraph["写入自动图谱层 (origin = 'auto')"]
    Rules[("持久化固化层<br/>graph_curation_rules<br/>graph_manual_edges")] -. "Rebuild 重建后自动重放 (Decorator)" .-> AutoGraph
    Agent["Agent / 管理员 (MCP: graph_curate_entities)"] --> State["规则状态机 (Draft → Verified → Applied)"]
    State --> Rules
```

### 4.1 策略模式 + 责任链模式（Strategy & Chain of Responsibility）
将 `EntityNerExtractor` 内部的硬编码过滤抽离为可组合的后处理管道 `IEntityPostFilterStrategy`：
1. **`PersonSuffixTrimStrategy`（粘连后缀剥离策略）**：
   - 针对 `person` 候选词：若长度为 3~4 字，去掉末字（如 `心/见/大/听/笑/摇/忙/叹/自/道/说/问/想/看/走/来/去`）后的前缀在当前文档/词库中已是高频 `person` 实体（频次 ≥ 已知阈值），自动合并计数至基础人名（`段誉笑` → `段誉`）。
2. **`DomainNoiseStopwordStrategy`（领域噪声拦截策略）**：
   - 内置并可扩展「称谓/敬辞黑名单」（`伯父/伯母/仁兄/令尊/令爱/严妈妈/师兄/师弟/姑娘/少侠` 等）与「方位/虚词/切词残留黑名单」（`上山/下山/上马/中那/之极/之土/中自/仰天` 等），以及基于词性/结构的 `location` 约束（如禁止以 `之/中/自/那` 开头的伪地名）。
3. **`DurableRuleOverrideStrategy`（持久化规则策略）**：
   - 从当前知识库的 `graph_curation_rules` 表加载已固化规则，执行最终裁决：黑名单剔除、别名归一化（`canonical_name`）、强制类型修正（`type_fix`）及白名单补全（将缺失实体注入 `AhoCorasickMatcher` 词表做全文精确召回）。

### 4.2 适配器模式（Adapter Pattern）
- **`GraphCurationCommandAdapter`**：将 Agent 或前端提交的高层意图（如“把 `段誉心, 段誉笑` 合并为 `段誉`”、“屏蔽 `伯父, 仁兄`”、“补充 `天山童姥 (person)`”、“添加强关系 `段誉 -[结拜]-> 乔峰`”）统一适配为标准的 SQLite `graph_curation_rules` / `graph_manual_edges` 记录，并同步更新内存中的 Jieba 动态词典与阅读器实体缓存。

### 4.3 装饰器模式（Decorator Pattern）— 抗重建防破坏核心
- **`DurableCurationGraphDecorator`**：包装 `SqliteGraphStore` 与 `GraphIndexingService` 的重建流程：
  - **清理阶段**：全量重建不再粗暴 `DELETE FROM graph_nodes`，而是改为仅清理 `origin = 'auto'` 的自动抽取节点与自动边（`co_occurs` / `mentions` / `has_heading`），**物理保留** `graph_curation_rules`、`graph_manual_edges` 与 `origin = 'manual'` 节点。
  - **构建阶段**：自动抽取管线运行时自动注入当前知识库的 `whitelist`（补缺失实体）、`alias`（合并别名）与 `stopword`（拦截噪声）。
  - **收尾重放（Replay）**：自动构建完成后，自动执行一次 `ReplayManualOverridesAsync()`，确保所有手工/Agent 强语义边与白名单节点 100% 还原。

### 4.4 状态机模式（State Machine Pattern）
为 Agent 批量策展引入审阅与生效状态机：
- **`Draft`（候选建议）** → **`Verified`（已固化生效）** → **`Applied`（已重放至图谱）** → **`Revoked`（已撤销回滚）**。
- 支持「先预览/试跑、后固化」或「受控自动固化」，防止 Agent 误判导致核心角色被拉黑且无法恢复。

---

## 5. 具体持久化表结构与工具落地设计

### 5.1 SQLite 固化表结构（存放在各知识库独立 `graph.db` 中）

1. **实体策展规则表 `graph_curation_rules`**：
   - `id` (TEXT PK)
   - `rule_type` (`'stopword'` | `'alias'` | `'whitelist'` | `'type_fix'`)
   - `pattern` (TEXT NOT NULL，待匹配词/噪声词)
   - `canonical_name` (TEXT，别名归并的目标标准名，或白名单实体名)
   - `entity_type` (TEXT，`person` | `location` | `org` | `term`)
   - `status` (`'verified'` | `'draft'` | `'revoked'`)
   - `source` (`'agent'` | `'user'`)
   - `created_at` / `updated_at`
2. **节点/边来源标记（`origin` 列）**：
   - 为 `graph_nodes` 与 `graph_edges` 增加 `origin` 字段（默认 `'auto'`，人工/Agent 干预为 `'manual'`），重建时按 `WHERE origin = 'auto'` 精确清理。

### 5.2 Agent MCP 工具与 API 扩展

1. **新增 MCP 工具 `graph_curate_entities`**（挂载于 `index` 模块，受 `index:write` 管控）：
   - 支持单次批量提交：
     - `stopwords`（要排除的噪声词列表，如 `["伯父", "仁兄", "上山", "中那"]`）
     - `aliases`（别名归并映射，如 `{"段誉心": "段誉", "段誉笑": "段誉", "乔帮主": "乔峰"}`）
     - `whitelist`（缺失实体补充，如 `[{"name": "无崖子", "type": "person"}]`）
     - `applyImmediately`（默认 `true`：写入 `graph_curation_rules` 后，立即在现有图谱中就地执行节点合并/清理，无需等待全量重建即可秒级生效！）
2. **强语义关系边工具复用**：
   - 直接复用已落地的 `graph_upsert_edge`（写入 `origin = 'manual'`，如 `师徒`、`父子`、`结拜`、`所属门派`），并在 `graph_search` / `graph_subgraph` 返回中携带 `origin` 或明确区分 `co_occurs`（弱共现）与强语义边。
3. **阅读器联动**：
   - `/api/graph/document-entities` 在实时 Jieba NER 兜底阶段同样加载对应知识库的 `graph_curation_rules`，确保阅读器高亮与图谱实体口径完全一致。

---

## 6. 实施优先级建议

1. **第一阶段（算法立竿见影降噪）**：在 `EntityNerExtractor` 落地 `PersonSuffixTrimStrategy`（`段誉笑 -> 段誉`）与通用中文称谓/方位词内置停用词表，无需等 Agent 干预即可消除 70%+ 切词噪声。
2. **第二阶段（固化底座与重建防破坏）**：在 `SqliteGraphStore` 新增 `graph_curation_rules` 与 `origin` 列，改造 `ClearAllAsync` 为 `ClearAutoGeneratedAsync` + `ReplayOverridesAsync`。
3. **第三阶段（Agent 闭环工具与前端面板）**：上线 `graph_curate_entities` MCP 工具与 `/graph` 页面的「规则固化管理」抽屉，让 Agent 可直接帮用户巡检、清洗并永久固化各知识库的实体词表。
