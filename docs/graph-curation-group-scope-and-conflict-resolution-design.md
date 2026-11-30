# 知识图谱规则固化管理：多作用域挂载、分组与自动冲突消解方案

> 本文档在 [graph-entity-curation-and-durable-override-design.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/graph-entity-curation-and-durable-override-design.md) 基础上，进一步调研**按知识库/按文档多选挂载、规则分组（Rule Groups）以及自动冲突处理**的可行性、性能/逻辑短板、业界参考、设计模式建模与具体落地方案。

---

## 1. 可行性与痛点头脑风暴

### 1.1 为什么需要「分组 + 多作用域挂载 + 自动冲突处理」？
如果规则只是一张扁平表且只能绑定单个知识库：
1. **重复维护爆炸**：通用清洗规则（如古白话称谓 `伯父/仁兄/令尊`、方位伪地名 `上山/中那/之极`）在 5 个小说知识库里要复制粘贴 5 份；
2. **误伤范围过大**：某些词在文档 A 是噪声（如《现代论文》里的某缩写），在文档 B 却是核心实体（如《天龙八部》中的人名/门派），需要精确挂载到**指定文档**或**指定知识库**；
3. **规则打架不可预测**：当用户多选挂载多个分组，或同时存在「全局默认组」与「文档特例组」时，同一词语可能同时出现 `stopword` 与 `whitelist`，或出现 `A → B`、`B → C` 甚至 `A → B → A` 的别名环路。

### 1.2 逻辑与性能潜在欠缺（必须提前规避）
1. **存储位置选型误区**：若规则只存在各知识库独立的 `graph.db` 中，就无法支持「全局分组」和「一个分组同时挂载到多个知识库」。**结论**：规则分组与挂载关系应存放在**全局目录库（`CatalogStore`）**，各知识库重建或阅读器抽词时按作用域编译加载。
2. **文档级挂载的性能陷阱**：如果在每段文本扫描时都去 SQLite 查一遍「当前文档挂载了哪些规则」，10 万段文本会瞬间拖垮性能。**结论**：必须在内存中使用 **作用域编译缓存（Compiled Rule Snapshot）**，按 `(kbId, docId)` 生成扁平化的 `HashSet` / `Dictionary` / `AhoCorasickMatcher`，确保运行期匹配保持 $O(1)$ 查表与 $O(N)$ 单遍扫描。
3. **阅读器实时兜底与图谱重建的一致性**：同一篇文档在阅读器 `/api/graph/document-entities`（实时 Jieba 兜底）与图谱 `GraphIndexingService` 重建时，必须调用同一个**规则编译解析器**，否则会出现“图谱里屏蔽了，阅读器里还在高亮”的割裂感。

---

## 2. 业界主流方案与现有系统复用

### 2.1 业界主流分层规则与冲突消解参考
| 参考体系 | 核心机制 | 对本系统的借鉴 |
|---|---|---|
| **ServiceNow Dictionary Overrides / CSS Specificity** | **粒度越细优先级越高**（Global < Workspace/Tenant < Document/Instance） | 确立作用域绝对偏序：`Document ≻ KnowledgeBase ≻ Global` |
| **Drools / NRules（Salience 冲突消解）** | 同层级多条规则命中时，按显式整数权重 `Salience` + 最近更新时间裁决 | 为规则分组增加 `Priority`（分组优先级），为单条规则增加 `Weight/UpdatedAt` 作为同层决胜条件 |
| **GraphRAG / LightRAG HITL Canonicalization** | 别名归一化与强约束校验（禁止环形合并、自动路径压缩） | 在保存与编译阶段执行 **并查集 / 有向无环图（DAG）检测**，自动压缩 `A→B→C` 为 `A→C`，拦截 `A↔B` 环路 |
| **本系统现有基础设施** | `CatalogStore`（全局目录与关联）、`KnowledgeBaseScopeResolver`、`McpCatalogRegistry`（组合模式）、`AhoCorasickMatcher` | 无需引入外部规则引擎（如 Drools/NRules），直接复用 SQLite 目录库与内存 AC 自动机即可满足需求 |

---

## 3. 基于设计模式的优化架构

```mermaid
flowchart LR
    Store[("CatalogStore 全局规则库<br/>规则分组 / 规则项 / 挂载绑定")] --> Resolver["CurationRuleScopeResolver<br/>(作用域过滤: Global + KB + Doc)"]
    Resolver --> Conflict["ConflictResolutionStrategy<br/>(Strategy: 粒度优先 + 组优先级 + 环路压缩)"]
    Conflict --> Adapter["CompiledRuleSetAdapter<br/>(Adapter: 输出 Stopwords / AliasMap / Whitelist)"]
    Adapter --> Cache["CompiledRuleCache<br/>(Decorator: 内存快照缓存 + 写失效)"]
    Cache --> Extractor["EntityNerExtractor & Reader NER<br/>(O(1) 哈希 + AC 自动机扫描)"]
```

### 3.1 组合模式（Composite Pattern）：分组与规则树
- **分组（`CurationRuleGroup`）**：逻辑容器（如「通用古白话降噪组」「金庸人物别名组」），自带 `Priority`、`IsEnabled`、`Tags`。
- **规则项（`CurationRuleItem`）**：叶子节点（`stopword` / `alias` / `whitelist` / `type_fix`），支持批量多选、跨组移动、批量启停。
- **挂载绑定（`CurationGroupBinding`）**：多对多关联表，支持将一个分组同时挂载到：
  - `ScopeType = Global`（全部知识库生效）
  - `ScopeType = KnowledgeBase`（多选 `TargetId = kbId`）
  - `ScopeType = Document`（多选 `TargetId = kbId::docPath`）

### 3.2 策略模式（Strategy Pattern）：确定性冲突自动消解
定义 `ICurationConflictStrategy`，按固定流水线自动处理三类冲突：
1. **作用域特化优先（Specificity Wins）**：
   $$\text{Document 挂载} \succ \text{KnowledgeBase 挂载} \succ \text{Global 挂载}$$
   例如：全局组屏蔽了 `严妈妈`，但《天龙八部》文档挂载的分组将 `严妈妈` 设为 `whitelist(person)`，则在该文档中自动以白名单生效，全局组该条规则在视图上标记为 `Shadowed（被文档规则覆盖）`。
2. **同层级优先级与动作偏置（Priority & Action Bias）**：
   - 当同一作用域下多选挂载了多个分组且对同一 `pattern` 存在互斥规则时：
     - 优先比较 `Group.Priority`（数值大者胜）；
     - 若优先级相同，按最新 `UpdatedAt` 胜出（并在后台记录一条可读的冲突审计说明，前端高亮提示用户）。
   - 对于同一词的不同动作：`stopword` 与 `whitelist` 互斥（胜者唯一生效）；`alias` 与 `type_fix` 可叠加（先归一化名称再修正类型）。
3. **别名链自动压缩与环路熔断（Alias DAG Compression）**：
   - 若存在 `段誉心 → 段誉笑` 且 `段誉笑 → 段誉`，编译期自动路径压缩为 `段誉心 → 段誉`；
   - 若检测到环路（如 `A → B` 且 `B → A`），在写入 API / MCP 阶段直接拦截报错，若为历史存量并发写入则自动按规则优先级断开低优先级边并标记 `ConflictBlocked`。

### 3.3 适配器模式（Adapter Pattern）
- **`CompiledRuleSetAdapter`**：对外屏蔽分组、多选绑定、冲突消解的复杂性，向上游（`EntityNerExtractor` 与 `/api/graph/document-entities`）只输出一个极简不可变快照 `CompiledCurationRuleSet`：
  - `IReadOnlySet<string> Stopwords`
  - `IReadOnlyDictionary<string, string> Aliases`
  - `IReadOnlyDictionary<string, string> WhitelistWithTypes`
  - `IReadOnlyDictionary<string, string> TypeOverrides`

### 3.4 状态机模式（State Machine Pattern）
每条规则在特定目标作用域下具备清晰的运行时状态，方便前端与 Agent 排查：
- **`Active`**：当前作用域实际生效；
- **`Shadowed`**：被更细作用域（如文档级）或更高优先级分组的冲突规则覆盖（不报错，透明展示“被谁覆盖”）；
- **`ConflictBlocked`**：存在别名成环或非法定义，已被安全熔断不参与执行；
- **`Disabled`**：分组或规则自身处于停用状态。

---

## 4. 数据模型与交互设计

### 4.1 全局目录库表结构（`CatalogStore`）
1. **`curation_rule_groups`**：`id`, `name`, `description`, `priority (INT)`, `is_enabled (BOOL)`, `created_at`, `updated_at`
2. **`curation_rules`**：`id`, `group_id (FK)`, `rule_type`, `pattern`, `canonical_name`, `entity_type`, `salience (INT)`, `is_enabled`, `source ('user'|'agent')`, `updated_at`
3. **`curation_group_bindings`**：`id`, `group_id (FK)`, `scope_type ('global'|'kb'|'document')`, `kb_id`, `document_id`, `created_at`

### 4.2 前端「规则固化管理」工作台交互（`/graph` 抽屉或独立页签）
- **左侧：规则分组列表**：支持新建分组、调整优先级、一键启停、多选挂载目标（切换 `全局` / 多选 `知识库` / 搜索多选 `文档`）。
- **右侧：分组内规则明细**：支持复选框多选批量删除、批量移动分组、批量导出/导入 JSON 词包；顶部提供「**冲突检测与预览**」按钮，列出所有 `Shadowed` 覆盖关系与潜在冲突。
- **Agent 协同（MCP `graph_curate_entities`）**：Agent 提交优化时可指定 `groupName`、`scopeType`、`knowledgeBaseIds`、`documentIds`，系统自动复用同一套分组挂载与冲突消解管线，返回生效条目与被覆盖/拦截明细。
