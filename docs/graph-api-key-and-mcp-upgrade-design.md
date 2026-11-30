# 知识图谱大版本升级后的 API Key 权限与 MCP 工具演进方案

> 本文档调研当前 ReferenceRAG 知识图谱升级后的能力现状，评估现有 **API Key 权限矩阵** 与 **MCP 工具集** 在功能覆盖、安全隔离、性能/Token 预算及设计模式上的不足，结合业界主流方案与本系统既有基础设施，给出可落地的演进方案。

---

## 1. 结论摘要：是否需要更新？

**需要，且优先级高。** 当前知识图谱已从早期的「仅 Wiki-link 笔记关联」升级为具备**物理库隔离（`graph_nodes` / `graph_edges`）、Jieba NER 实体抽取（`person` / `location` / `org` / `term`）、章节层级（`heading`）、共现关系（`co_occurs`）、多策略构图基准评测及人工干预**的完整子系统；但 **API Key 权限定义** 与 **MCP 工具层** 仍停留在旧版本，存在以下三类明显短板：

1. **权限粒度与 ABAC 隔离缺口**：`GraphController` 未执行 API Key 知识库作用域（`AllowedKnowledgeBaseIds`）下推过滤；CPU 密集型的 `/api/graph/benchmark` 与全量 `/api/graph/view` 仅受 `search:read` 保护。
2. **MCP 工具能力严重滞后**：仅暴露 `GraphSearch` 和 `GraphSearchByTitle` 2 个工具，且提示词仍写着“wiki-link / Obsidian 笔记相对路径”，模型无法感知 NER 实体、章节、文档实体清单与多实体子图能力。
3. **上下文爆炸与性能隐患**：`GraphSearch` 无 `types` 过滤与 `maxNodes` / `maxEdges` 裁剪，在中心节点（连接度数百、边数上万）上执行 `depth=2..3` 会直接序列化超大 JSON 撑爆 Agent 上下文。

---

## 2. 现状盘点与欠缺分析

### 2.1 API Key 权限与后端控制器（[GraphController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs)、[McpCatalogRegistry.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Security/McpCatalogRegistry.cs)）

| 现状点 | 具体问题 | 风险/影响 |
|---|---|---|
| **权限作用域过粗** | `GraphController` 类级 `[RequireScope("search:read")]` 覆盖了 `/view`（最高 15,000 节点）、`/document-entities`（触发本地文件读取与实时 Jieba NER）、`/benchmark`（CPU 密集型全量对比评测） | 只读检索 Key 可触发高 CPU 评测或拉取全库图谱；`McpCatalogRegistry` 中 `search:read` 的 `RouteHint` 也未同步新端点 |
| **知识库 ABAC 隔离缺失** | `GraphController` 中 `GetGraphView`、`GetGraphStats`、`SearchNodes` 等直接调用 `KnowledgeBaseScopeResolver.ResolveReadAsync(_catalogStore, kbId)`，未读取 `HttpContext.Items["CurrentApiKey"]` 并交由 `ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases` 过滤 | 受限 API Key 指定或遍历 `__all__` 时可能越权读取未授权知识库的图谱节点 |
| **本地文件兜底缺校验** | `GetDocumentEntities` 在图谱无数据时按 `System.IO.File.Exists(path)` 读取文件做实时 NER，未结合 `AllowedSources` 校验 | 存在跨数据源探针读取风险 |

### 2.2 MCP 工具层（[GraphSearchTools.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/GraphSearchTools.cs)）

| 维度 | 现状 | 欠缺 |
|---|---|---|
| **工具数量与覆盖面** | 仅 `GraphSearch`、`GraphSearchByTitle` 2 个工具 | 缺少图谱概览统计（`graph_stats`）、单文档实体提取（`graph_document_entities`）、多锚点公共子图/关联路径（`graph_subgraph`），也未提供可选受控的图谱人工修正工具 |
| **提示词准确度** | 描述为「通过 wiki-link 查找相关文档」「nodeId 为文件相对路径」 | 误导模型认为图谱只能查 `.md` 文件路径，无法用于查人物、地点、机构、术语与章节 |
| **性能与 Token 预算** | `GraphSearch` 返回全部 `Nodes` 与 `Edges`，无 `types`、`includeHeadings`、`maxNodes`、`maxEdges` 参数，也无 `degree` / `weight` 排序裁剪 | 在《天龙八部》这类高连接度文档或 `depth=2` 场景下，单次返回可达数千节点、上万条边，拖垮 Agent 推理延迟与 Token 预算 |
| **返回契约一致性** | `GraphSearch` 手写 `JsonSerializer.Serialize(response)`；`GraphSearchByTitle` 使用 `McpResult.Ok(...)` | 信封格式不统一，且缺少 `truncated` / `totalMatching` 截断提示 |

---

## 3. 业界主流方案对比与借鉴

| 方案 | 核心设计 | 可借鉴点 |
|---|---|---|
| **Neo4j MCP (`mcp-neo4j-cypher` / `mcp-neo4j-graphrag`)** | 1) **Schema/Metadata 先验发现**（先查标签、关系类型、统计）；<br>2) **混合检索入口**（向量/全文定位锚点 + 局部子图遍历）；<br>3) 限定关系类型与跳数的模式匹配 | 先提供 `graph_stats` 让 Agent 了解图谱规模与类型分布；遍历工具必须支持 `types`（节点类型）与 `edgeTypes` 过滤 |
| **LightRAG (Local / Global / Subgraph API)** | 1) **Local 模式**以实体为核心扩展 $N$ 跳邻居并关联原文切片；<br>2) `GET /graphs` 支持 `label`、`max_depth`、`max_nodes` 裁剪；<br>3) **按中心度/权重排序截断**控制 LLM Token 预算 | 强制要求图谱遍历/子图接口具备 `maxNodes` / `maxEdges` 预算参数，按 `Degree` / `Weight` 降序裁剪并返回 `truncated` 标记 |
| **Microsoft GraphRAG** | 将全图宏观概览（社区/统计）与局部实体邻域查询解耦 | 为 Agent 区分「全局概览（`graph_stats`）」「锚点定位（`graph_search_by_title` / `graph_document_entities`）」「局部子图扩展（`graph_search` / `graph_subgraph`）」三层渐进工具 |

---

## 4. 现有基础设施与第三方库复用评估

经核查 [Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props) 与现有项目组件，**无需引入 Neo4j 或额外第三方图计算库（如 QuikGraph）**，当前系统已有完备的可复用基础设施：

- **协议与 SDK**：`ModelContextProtocol` (`2.2.0`)、`ModelContextProtocol.AspNetCore` (`2.2.0`)、`McpHelper.Core` (`2.4.0`)。
- **存储与图计算**：`SqliteGraphStore`（已实现 `GetGraphViewAsync` 含 `MaxNodes` Top-N 裁剪与章节配额、`GetNeighborsAsync`、`SearchNodesAsync`、`GetStatsAsync`）与 `EntityNerExtractor`（基于 `jieba.NET` `0.42.2`）。
- **权限与安全守卫**：`McpCatalogRegistry`（REST + MCP 单一事实源）、`ApiKeyPermissionMatrix`（分级作用域 + `CanAccessKnowledgeBase` / `GetEffectiveAllowedKnowledgeBases`）、`McpPermissionGuard`（长连接实时吊销感知）。
- **MCP 公共适配器与缓存**：`McpInputAdapters`（统一 `ParseKnowledgeBaseIds` / `ClampInt` / `ParseStringArray`）、`McpStatsCache`（30 秒 TTL + `SemaphoreSlim` 单飞缓存）、`McpResult`（统一返回信封与错误码）。

---

## 5. 基于设计模式的优化架构

```mermaid
flowchart LR
    Call["API / MCP 调用"] --> Guard["McpPermissionGuard / RequireScope (状态机实时鉴权)"]
    Guard --> ScopeAdapter["AuthorizedScopeAdapter (ABAC 知识库作用域交集)"]
    ScopeAdapter --> InputAdapter["McpGraphInputAdapter (参数归一化 & 上限钳制)"]
    InputAdapter --> Cache["McpStatsCache / 读模型缓存 (Decorator 30s TTL)"]
    InputAdapter --> Budget["IGraphSubgraphBudgetStrategy (Strategy 裁剪策略)"]
    Budget --> Store["SqliteGraphStore (多库租约与图遍历)"]
    Store --> OutAdapter["GraphResponseAdapter (统一 McpResult 信封 + truncated 提示)"]
```

### 5.1 策略模式（Strategy Pattern）：子图裁剪与 Token 预算控制
- 抽象 `IGraphSubgraphBudgetStrategy`（或在 `GraphQueryService` 中统一）：
  - **Degree/Weight Top-N 策略**：当邻域/子图节点超过 `maxNodes`（MCP 默认 `40`，上限 `120`；REST 视图默认 `800`）时，保留锚点与高权重节点，丢弃长尾低度节点。
  - **章节配额策略**：与 `SqliteGraphStore.GetGraphViewInternal` 一致，显式传入 `includeHeadings=true` 时为 `heading` 预留配额，避免被高频实体完全挤占。
  - **边预算策略**：`maxEdges`（MCP 默认 `80`，上限 `300`），优先保留 `mentions` / `co_occurs` 高权重边，杜绝 `O(k^d)` 序列化爆炸。

### 5.2 适配器模式（Adapter Pattern）：入参归一化与输出契约统一
- **入参适配器**：复用并扩展 `McpInputAdapters`，增加 `ParseNodeTypes`（校验 `document/person/location/org/term/tag/heading/external`），统一兼容逗号分隔与 JSON 数组。
- **响应适配器**：统一 `GraphSearch` 改用 `McpResult.Ok(...)`，所有图谱 MCP 工具统一输出 `kbScope`、`knowledgeBaseIds`、`totalMatchingNodes`、`truncated`、`nodes`（含 `degree`、`weight`、`knowledgeBaseId`）与 `edges`（含 `weight`）。

### 5.3 装饰器模式（Decorator Pattern）：ABAC 作用域下推与统计缓存
- **ABAC 作用域装饰器**：在 `GraphController` 与 `GraphSearchTools` 调用 `KnowledgeBaseScopeResolver.ResolveReadAsync` 后，统一与 `ApiKeyPermissionMatrix.GetEffectiveAllowedKnowledgeBases(currentKey)` 取交集；若传入的 `kbId` 不在授权集合内，直接返回 `403` / `permission_denied`。
- **统计缓存装饰器**：扩展 `McpStatsCache` 增加 `GetGraphStatsAsync`（30 秒 TTL + `SemaphoreSlim` 单飞），在图谱重建/增删节点边时调用 `Invalidate()`。

### 5.4 状态机模式（State Machine Pattern）：实时吊销与高危操作分级
- 复用 `McpPermissionGuard` 在长连接会话中实时校验证书状态（`Active -> Disabled / Expired`）。
- 明确操作风险状态与权限分级：
  - **只读分析（`Read`）**：`search:read`（或细化 `search:graph`）—— 节点查询、邻域遍历、子图、统计、文档实体。
  - **计算评测（`Execute`）**：`search:benchmark` —— `/api/graph/benchmark`。
  - **图谱写入/重建（`Execute` / `Dangerous`）**：`index:write` —— 重建、增删改节点与边。

---

## 6. 具体落地改造清单

### P0：权限闭环与现有 MCP 工具加固（最小改动、最高收益）
1. **修复 `GraphController` 权限与 ABAC 漏洞**：
   - 为 `POST /api/graph/benchmark` 补上 `[RequireScope("search:benchmark", "Execute")]`；
   - 在 `GraphController` 所有查询/操作入口统一校验 `ApiKeyPermissionMatrix.CanAccessKnowledgeBase` / `GetEffectiveAllowedKnowledgeBases` 与 `CanAccessSource`；
   - 更新 `McpCatalogRegistry` 中 `search:read` / `search:benchmark` 的 `RouteHint`。
2. **升级 `GraphSearch` 与 `GraphSearchByTitle`**：
   - 更新工具与目录描述：明确支持 **文档、人物、地点、机构、术语、标签、章节** 多类型节点及多库聚合；
   - `GraphSearch` 增加 `types`（可选类型过滤）、`includeHeadings`（默认 `false`）、`maxNodes`（默认 `40`，上限 `120`）、`maxEdges`（默认 `80`，上限 `300`），按权重/度数裁剪并回传 `truncated`；统一改用 `McpResult.Ok`。
   - `GraphSearchByTitle` 增加可选 `types` 过滤，并返回节点 `degree` / `weight`。

### P1：补齐高价值只读 MCP 工具（全部挂载至 `search` 模块，沿用 `search:read`）
1. **`GraphStats`（`graph_stats`）**：返回指定或全部授权知识库的 `nodeCount`、`docCount`、`headingCount`、`entityCount`、`edgeCount`，供 Agent 先验探测图谱是否就绪。
2. **`GraphDocumentEntities`（`graph_document_entities`）**：传入 `path` 与可选 `knowledgeBaseId`，返回文档内高频 NER 实体列表（复用图谱查询 + `EntityNerExtractor` 兜底），适合长篇文档人物/概念速览。
3. **`GraphSubgraph`（`graph_subgraph`）**：传入多个种子节点 `nodeIds`（如 `["萧峰", "段誉"]`）与 `depth`（1–2），返回交集/关联子图（带 `maxNodes`/`maxEdges` 预算裁剪），用于发现跨实体隐含联系。

### P2：可选扩展（按需开放写操作与全局开关）
1. 仅在需要 Agent 自主维护图谱纠偏时，增设 `graph_upsert_node` / `graph_upsert_edge`（`ModuleCode = "index"`, `RiskLevel = "Execute"`），受 `index:write` 二次门禁保护。
2. 若需进一步降低前端/API Key 配置复杂度，可在 `ApiKeys.js` 的 `search` 模块下将图谱只读从 `search:read` 拆分为可选子权限 `search:graph`（依托 `ApiKeyPermissionMatrix.HasScope` 的单向继承特性，已拥有 `search` 或 `search:read` 的旧 Key 需做好兼容映射）。
