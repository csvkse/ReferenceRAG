# 可视化关系图谱探索体验可行性与设计

调研日期 2026-12-03。源码核对一节的引用行号对应工作树基线 `28b769e`。性能目标为建议，实际交付边界见下方实现对照。

## 实现对照

- `GraphExplorer` 在具体知识库内提供实体分页、按文档和路径筛选、出处与直接关系。局部图加载第一批最多 100 条关系。旧页面的标题搜索已由实体表接替。按 ID 多跳遍历及帮助中公开的搜索 API 仍服务各自的调用者。关系与出处也可以从画布选中实体后打开。
- `/api/graph/explorer/{entities,appearances,relations}` 使用授权校验、单库读租约与按条件绑定的游标。实体 ID 来自可公开的规范实体节点。历史或手工的路径型 ID 暂无新映射。文档选择使用现有授权文档分页接口。出处的 `sourceLabel` 在首版表示连接器类型。
- 阅读器新增 `kbId + documentId` 入口。元数据、全量读取、流式范围、行搜索和下载均走 `/api/FileSystem/document/*`，每次读取均核实库、文档与本地连接器。已记录的定位路径与当前连接器目标冲突时，提示同步知识库。返回利用现有页面缓存恢复筛选和详情。旧 Reader 路径入口仍供知识源、文件搜索等调用。章节锚点为后续能力。PDF、EPUB 和 DOCX 的元数据提供 `requiresRange`，由 Reader 调用现有分段读取能力。
- 受来源白名单限制的调用目前拒绝新探索和文档引用读取。可核实的本地文件与目录连接器支持阅读器跳转。共现边保留图库权重，书内边证据仍需数据支持。无需数据迁移。
- 出处列表和阅读器共享本地连接器类型解析，旧 `LocalFolder` 与 `SingleFile` 分别按 `Folder` 与 `File` 处理。阅读时按知识库 ID 和文档 ID 核实来源、权限与路径。
- 实体表格按视口限高，表头固定，分页留在表格滚动区之外。加载新的查询结果或切换分页时从表格顶部开始。

| 文档读取入口 | 附加参数和约束 |
| --- | --- |
| GET `document/metadata` | 可选 `encoding`。响应复用文件元数据，路径只返回相对来源键。 |
| GET `document/read-range` | `startLine`、`endLine` 和可选 `encoding`。沿用文件阅读服务的行范围限制。 |
| GET `document/read-text` | 沿用 5 MB 上限与二进制识别。 |
| POST `document/search-lines` | 查询字符串中的库与文档 ID 固定搜索范围。请求体接收 `pattern`、`isRegex`、`caseSensitive`、`maxMatches`。 |
| GET `document/download` | 仅下载已授权的单文件。 |

上述入口的完整前缀均为 `/api/FileSystem/`，必填查询项为 `kbId` 和 `documentId`。文件读端点要求 `files:read`，图谱探索要求 `search:graph`。受限返回 `403`，文档或文件已移除返回 `404`，来源变更或无法唯一定位返回 `409`。

## 1. 建议与范围

**优先做单知识库内的「找实体 → 看关联 → 查出处」闭环。** 在现有 `/graph` 页面提供「表格 / 图谱」切换。表格负责完整范围内的分页查找，图谱保留概览和局部探索，详情按需加载。截图显示画布有 300 个节点、24,759 条边，提示匹配 97,066 个节点且已裁剪。它足以说明节点上限和线条可读性是两件事，无法据此判定线上查询耗时、边来源或标签质量。

| 范围 | 决策 |
| --- | --- |
| 表格 | 实体列表和选中实体的一跳关系表。节点数、关系权重和出处数分别标注统计口径。 |
| 筛选 | 明确选择知识库后，支持名称关键字、实体类型（含人名）、单本书、路径；后续支持以指定人物为中心查询一跳关系。 |
| 详情 | 显示实体的类型、关联、可核实的文档与相对路径。将产品文案「归属书籍」解释为「出现在哪些文档」；同一实体可出现于多本书。 |
| 非目标 | 跨库实体合并与同名消歧、人物语义关系推断、最短路径、全文索引重做、NER 调参或重建、图数据库迁移、导出及批量治理。当前任务交付设计文档。 |
| 约束 | 保持 Vue 3 + Naive UI 原生 ESM 和本地静态依赖；读服务不触发索引、治理或其他写操作。知识库和来源授权优先于展示与聚合。 |

## 2. 源码核对

| 已核实的事实 | 设计影响 | 证据 |
| --- | --- | --- |
| `/graph` 加载 `Graph.js`。页面展开后调用 `graphApi.view`，再把 DTO 交给 `createGraphRenderer().setData`。WebGL 路径使用布局 Worker，构造失败回退 Canvas 2D。 | 可以复用现有交互与渲染边界。表格进入时无需创建画布或启动 Worker。 | [路由](../Business/ReferenceRAG.Business/wwwroot/app/router/index.js#L103)、[画布加载](../Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js#L492)、[渲染工厂](../Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L1175) |
| 页面底部已有搜索与遍历，以及 Naive UI 两张表，每页 20 行。搜索固定取 10 个结果。类型筛选重算节点表，边表直接使用 `traversalResult.edges`。邻居接口的 BFS 上限为 3 跳，未限制一跳扇出或返回行数。 | 可以复用表格列和交互部件。现有表格分页发生在客户端，且两表过滤口径不同。继续复用旧遍历响应无法约束高扇出请求。 | [旧查询](../Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js#L166)、[旧表格](../Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js#L1371)、[BFS](../Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/GraphStoreQueryHelper.cs#L43) |
| `GET /api/graph/view` → `ResolveAuthorizedReadScopeAsync` → 单库只读租约或多库循环 → `SqliteKnowledgeBaseStore.GetGraphViewAsync` → `SqliteGraphStore.GetGraphViewInternal`。查询扫描节点及边，在内存计算度数、权重、候选和 Top-N，随后保留所选节点的诱导边，无独立边上限。度数先于范围裁剪计算。 | 图谱计数不能直接用作关系表分页总数、当前范围的度数或出处数。画布裁剪并不约束后端的扫描工作量。 | [视图控制器](../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L481)、[单库委派](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L3359)、[视图查询](../Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs#L837) |
| 当前按文档 ID 和 `pathPrefix` 产生种子并集；实际路径匹配是忽略大小写的子串。开启章节时沿 `has_heading` 展开，再扩一跳。文档下拉通过同一个画布接口取最多 300 个节点。普通节点搜索先精确标题再 `LIKE`，单库同时匹配 ID；跨库搜索按库迭代直至达上限。 | 文档候选、严格出处筛选、网络邻域有不同语义。复用旧 `pathPrefix` 或只筛画布上的节点会造成误读。长尾书籍适合复用知识库文档分页查询。 | [文档下拉](../Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js#L492)、[种子逻辑](../Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs#L901)、[搜索控制器](../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L680)、[文档列表](../Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L682) |
| `__all__` 的 `view` 按裸节点 ID 合并，按 `(From, To, Type)` 保留第一条边；`totalMatchingNodes` 累加每库候选数。`neighbors` 在显式传 `kbId` 且有节点结果时中断，`__all__` 也满足该非空判断。 | 旧聚合图可以作为概览。其节点、边与计数缺少一致的库归属契约，进入详情前需要先选定库，再确认实体。 | [跨库合并](../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L523)、[遍历归并](../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L639) |
| 构建使用 `entity:{type}:{name}`，文档 `sourceKey → entity` 为 `mentions`；章节也会产生 `mentions`。`co_occurs` 经过按权重裁剪，`line_number` 在两类 NER 边上用于频次/权重。边表主键是 `(from_id,to_id,type)`，图边行没有书籍或连接器来源键；文档目录按 `(connector_id,source_key)` 唯一。 | 只能表达「按名称归并的索引实体」「已入图的出处」与「图中共现」。共现无法从现有边推导出确凿的某本书、原文位置或亲属关系；图路径映射目录可能一对多。 | [提取和建边](../Business/ReferenceRAG.Business/Features/Graph/Services/GraphBuildPipeline.cs#L645)、[文档与边模式](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L111) |
| `entity-summary` 是面向阅读器的轻量摘要。统计所有边类型连到的 document/heading 去重数，返回相关实体名称和类型。缓存键用请求参数，没有纳入解析后的授权库集合；命中时返回的 `kbId` 与未命中分支口径也不同。当前图谱向阅读器传 `path`/`heading`，阅读器会按相对路径逐源探测。 | 可借鉴摘要的集合查询和前端取消模式。详情需独立的确切身份与文档映射，阅读器端需确认目标来源和权限后再开放跳转。 | [摘要控制器](../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L724)、[摘要 SQL](../Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/GraphStoreQueryHelper.cs#L235)、[悬浮服务](../Business/ReferenceRAG.Business/wwwroot/app/services/reader/EntityHoverService.js#L165)、[阅读器寻址](../Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L1999) |

**推断。** 稀疏的局部图和含关系语义的表格，更适合追查某个人与哪些实体相连、在哪本书出现。实体名称、类型可支持导航；同库同类型同名仍是一个图节点，跨书同名的真实身份需要新的证据模型。轮询、筛选和换库可发出重叠请求，`loadVisualGraph` 未见取消或响应代数检查，旧响应可能覆盖新状态。后面的验收应覆盖这个时序。

**待验证。** 生产数据的节点/边分布、`sourceKey` 与文档目录的一对一覆盖率、旧图及不同连接器的可读定位覆盖率、实际认证矩阵、SQLite 查询计划、冷暖延迟和 WebGL/Canvas 2D 帧耗时。图谱控制器的这几条读接口可见知识库白名单检查，未见在同一调用链交叉核对来源白名单，端到端影响需用本地夹具确认。本文没有接触线上数据或运行端到端场景。

## 3. 交互流程与筛选边界

1. 全库概览保留当前入口；选择具体知识库后，探索区默认显示表格。桌面用右侧详情抽屉，窄屏用底部抽屉或全宽详情，复用知识库页面现有 Drawer 用法。表格行、分页、清除筛选及详情关闭均可用键盘操作；关闭抽屉返回触发控件。
2. 实体表显示名称和类型，优先保留搜索可用性。点击某实体打开详情，显示「出现于文档」与「直接关系」两页。关系表按行展示对端名称、类型、关系、方向、可解释的权重；可在同一抽屉切换至关联实体，提供返回上一实体和明确的加载、空态、失败重试。出处页逐页展示书名、授权来源标签、相对路径和可用的阅读入口。
3. 搜索框使用明确提交与清除。书籍候选按需远程搜索，可防抖；加载范围独立于画布节点上限。选择同名书时展示来源与相对路径。切换知识库清空选中的书与实体，保留新库中仍具同义的关键字和类型。筛选、分页、选中实体与画布设置分开维护。
4. 图谱概览沿用既有筛选口径。在表中选中实体后可显式点击「查看局部图」，从有界的一跳结果构建子图，保留中心、聚焦邻居、清晰的已显示数量与裁剪说明。默认少画线、优先中心/选中标签，可显式显示更多关系。缩放、平移、双击和渲染回退沿用原有机制；大规模多跳探索延后。

| 条件 | 实体表匹配与交互 |
| --- | --- |
| `q` | 去首尾空白，按名称做字面子串匹配，空值等于未填。建议首期 SQLite 默认 ASCII 忽略大小写与 Unicode 同字匹配，明确不承诺拼音、简繁和 Unicode 大小写折叠。`%`、`_`、反斜杠按字面处理。 |
| `types` | 允许列表内取并集，初始可选 `person/location/org/term/tag`，兼容类型如 `organization` 的映射先核对数据。清空表示恢复全部支持类型。「仅看人物」使用 `person`。输入某个具体人物，先按名字找实体再以 ID 为锚点查看直接关系。 |
| `documentId` | 唯一的目录文档 ID。实体通过已核实的该文档 `mentions` 边命中。若同一 `sourceKey` 映射多条目录文档，显示匹配歧义并暂停归因。 |
| `pathContains` | 匹配可展示的相对路径子串。与书籍、类型、关键字之间取交集；书和路径必须由同一条获准文档记录满足。没指定书或路径时，允许展示无出处实体。 |
| 关系方向与范围 | 直接关系按存储的出入方向标识，`co_occurs` 语义上展示为共现，保留原始边身份。实体表的书籍/路径筛选只限于发现实体；抽屉标明「当前知识库内」并检索该实体的出处与关系。暂缓按书筛选共现边；即使一对实体都出现于同一本书，也无法证明这条共现边来自该书。 |

旧数据可先用文档 `mentions` 提供可靠的第一层出处。`mentions.line_number` 在 NER 数据里只显示为「提及权重」或已确认口径的次数；`co_occurs.line_number` 显示为「共现权重」；Wiki 链接行号与其他边字段分别处理。手工或未知来源缺可靠度量时显示空值。全文缺失、文件移动、目录歧义或旧图无出处有对应的提示与回退，继续允许查看已授权的实体基本信息。

### 从实体详情打开阅读器

- 在「出现于文档」每一行提供「在阅读器中打开」。P1 支持打开该行对应的文件。若后续能核实章节归属并提供可靠锚点，可直接进入章节；只有提及权重时，从文件开头打开。
- 建议新增按文档引用进入 `Reader` 的路径，路由仅传 `kbId`、`documentId` 和可选的已验证锚点，保留旧的 `path` 入口兼容已有调用。打开时服务端按目录 ID 重新解析数据源并校验文件读取权限。`readerAvailable` 只用于展示，文件迁移、删除或权限变化以实际打开时的校验为准。界面展示的相对路径供辨认，定位使用目录文档身份。
- 无法唯一定位时，在该行显示原因并关闭跳转入口。已经发起的跳转遇到文件不可用、权限撤销或锚点失效时显示对应反馈；锚点失效且文件仍可读时打开文件开头。返回图谱时恢复原知识库、筛选和选中实体。

## 4. 方案比较与设计选择

| 方案 | 收益 | 成本与适用范围 |
| --- | --- | --- |
| 用 `/view` 和 `/neighbors` 拼前端表格 | 首屏改动少，可作为「当前画布可见数据」查看。 | Top-N 和旧遍历扇出会限制完整查询，跨库来源无法恢复。适用于明确标注的临时画布投影。 |
| 新增单库分页读契约，复用 SQLite、Naive UI 和现有渲染器 | 完整查询与图谱裁剪可分别验证，新增只读能力可独立发布和回退。 | 增加少量投影 SQL、授权与状态管理。文档身份仍依赖目录与构建的一致性。**推荐。** |
| 替换渲染库或引入图数据库 | 可在明确的新渲染和图算法需求出现时降低算法维护量。 | 新分发依赖、数据同步、权限映射和交互回归成本高。仍须解决证据来源与分页问题。 |

| 渲染选项 | 与当前项目的适配判断 |
| --- | --- |
| 现有 WebGL / Canvas 2D | 已有布局 Worker、双渲染后端、选择保留、手势测试，先以等边数负载验证。仅收敛「局部关系如何转成渲染 DTO」这一处映射。 |
| Sigma.js | 官方说明以 WebGL 渲染并依赖 Graphology。适合后续专门的高密渲染对比，须量化数据结构转换、布局、手势及 Canvas 回退的迁移成本。 [官方快速入门](https://www.sigmajs.org/docs/) · [渲染说明](https://www.sigmajs.org/concepts/rendering/) |
| Cytoscape.js | 提供图选择器、布局和复合节点等功能，适合未来复杂图分析；官方性能说明强调边样式、密度、像素比的影响。首期缺少新增图算法需求。 [官方文档及性能指南](https://js.cytoscape.org/#performance) |
| Apache ECharts | `graph` 系列自带力导布局，适合统一可视化栈里的简单图；这里需要重新验证鼠标、触控、选择和视窗交互。 [官方 Graph 选项源文档](https://apache.googlesource.com/echarts-doc/%2B/d9ee873678896ed648397f31e3aa0aa82a521d17/en/option/series/graph.md) |

采用组合和薄适配。页面只负责选择与布局，单个页面级 composable 管理查询、请求代数与加载状态，表格和抽屉消费投影。服务器把授权、参数校验和只读租约放在入口，将可复用 SQL 放进单库的探索查询组件，保持共享 `IGraphStore` 旧契约。渲染工厂仍是引擎选择点，无需增加新的工厂。初期使用 `idle/loading/ready/empty/error` 及局部加载状态，不引入状态机框架；读取 API 保持固定语义，权限复用现有入口，不为假想的筛选扩展增加策略/责任链或观察者总线。出现第二种真实排序或渲染后端需求时再评估扩展点。

```mermaid
flowchart LR
    Screen[Graph 页面与探索状态] --> Table[实体表与详情抽屉]
    Screen --> Canvas[现有画布与局部关系投影]
    Screen --> API[单库探索只读端点]
    API --> Scope[接口权限、知识库与来源范围]
    Scope --> Query[单库投影查询]
    Query --> Graph[(现有节点与边表)]
    Query --> Catalog[(同库文档目录)]
    Table --> Reader[已核实的阅读器定位]
```

## 5. 建议契约

下列端点均为待实现契约，前缀为 `/api/graph/explorer`。使用 GET，`kbId` 显式且为单库，授权后开只读租约并传递取消。基本身份为 `(kbId, nodeId)`，文档为 `(kbId, documentId)`，边为 `(kbId, fromId, toId, type)`。`nodeId` 的前端值来自实体查询，禁止从实体名称或路径拼装，也不依赖 `#` 解析章节。旧接口保持原响应形状。

| 端点 | 参数 | 响应及口径 |
| --- | --- | --- |
| `GET /entities` | `kbId`, `q?`, `types?`, `documentId?`, `pathContains?`, `cursor?`, `limit?` | `{ items: [{ nodeId, title, type }], nextCursor }`。目录来源过滤和 `mentions` 存在条件用 `EXISTS`，同一实体只返回一行。 |
| `GET /relations` | `kbId`, `nodeId`, `edgeTypes?`, `neighborTypes?`, `cursor?`, `limit?` | `{ items: [{ fromId, toId, type, neighbor: { nodeId, title, type }, direction, weight }], nextCursor }`。建议以可查证的图库边为单位，正反边分别保存；自环单独标识（`self`），缺端点跳过并记数量。`weight` 可为 `null`。出入方向按锚点统一为 `out/in/self`。首期只公开可安全投影的实体型邻居；书籍和章节留在出处页。 |
| `GET /appearances` | `kbId`, `nodeId`, `cursor?`, `limit?` | `{ items: [{ documentId, title, sourceLabel, relativePath, readerAvailable }], nextCursor }`。以可唯一核实且已授权的文档为行，从直接文档 `mentions` 推导。同一文档重复证据只显示一次；路径可空。库内无法唯一映射时，可在不限来源的交互中给通用说明，无需输出原始键。 |

分页默认 `25`、最大 `100`，局部图单独限制在第一批最多 `100` 条关系和中心节点，图上明确标记已截断和「查看更多关系」入口。建议实体按 `title COLLATE BINARY, nodeId`、关系按存储键、出处按目录标题加 `documentId` 排序，固定同值兜底。按排序元组继续读取 `limit + 1`，游标绑定查询条件及库，服务端校验长度和结构，不将游标当作授权。受限场景游标内只携带获准、可公开的排序字段。首期有限分页，不计算总数；`nextCursor: null` 表示当前结果已读尽。索引写入后允许分页视图变化；前端发现已失效或用户刷新时从第一页重读。

输入限制建议 `q` 128 字符、`pathContains` 256 字符、类型枚举白名单和列表长度上限；全量/缺失库、格式不符或筛选不匹配的游标返回 `400`，无权访问库或受限来源当前不支持时返回 `403`。权限已通过后，不存在的库内节点或文档返回 `404`；合法空结果返回带空数组的 `200`。错误体沿用本项目 `errorCode` 约定，不返回文件路径或 SQL。已删除文档导致的旧边按无当前有效目录记录处理。

## 6. 性能、权限与发布约束

- **读成本。** 从图表中的实体与邻接边索引查起，把过滤、排序和 `LIMIT` 放入 SQL。关系使用双向索引各取一支并合并，显式去除重复自环；出处页批量关联文档目录。用 `EXPLAIN QUERY PLAN` 验证实体排序、活跃的大扇出 `mentions`、目录 `source_key` 查找。基础的 `%关键字%` 可能扫描候选；先测 CJK 短查询、稀有及无命中，再考虑复合索引或 FTS，避免首期双写。当前高密图还需区分数据库读取、序列化、传输、Worker 布局和渲染时间。
- **请求一致性。** 按视图、查询和详情分别组织加载。输入提交、换库、关闭详情、卸载时取消相关请求并检查序号及查询键，只有最新结果能写入当前状态。窄屏表格分页足以约束 DOM，测出瓶颈再引入虚拟滚动。首期不共享详情响应缓存，汰除跨用户和重建过期缓存的复杂度；复用阅读器悬浮服务的取消思路。
- **权限与来源。** 使用既有 `search:graph`、当前请求的知识库授权与来源策略。首先验证全来源角色路径。带来源白名单的调用在首期明确返回 `403`，直到能把来源约束下推到每个投影及计数。文档列表使用既有 `index:read` 门槛，缺权限时隐藏书籍选择或显示权限原因，允许余下已授权查询。即使未来对实体和出处解禁，只有端点均可见无法证明聚合共现边的来源，关系输出还需要可验证的边级出处。审查旧摘要缓存的有效授权范围和命中身份为独立安全问题，新接口不调用其缓存。
- **路径与阅读器。** UI 展示服务端从目录/连接器解析得到的安全相对路径，只使用组件文本插值。DTO 的 `nodeId` 只投影可公开的实体 ID。旧数据或手工节点的原始 ID 若包含内部位置，跳过该投影，需求明确后再设计安全引用。API 和遥测均不输出绝对路径、来源内部键、凭据或原文，遥测也不记录搜索原词与实体 ID。Reader 初期仅在验证 `documentId` 到唯一可读目标并走现有文件授权后开启入口。对无法安全固定来源或章节的情况，显示来源与相对路径，保持阅读入口不可用。后续若需补充解析接口，服务端从授权目录 ID 解析，且需验证文档打开接口实际访问的来源与授权相同。
- **监测及门槛建议。** 开发夹具覆盖约 10 万节点、包括至少一个超过 1,000 直接邻接的实体、以及约 25,000 边画布基线。分别记录实体搜索、关系、出处的服务端 p50/p95、响应大小、慢查询计划、取消次数及图谱交互耗时。初始验收目标为在约定参考机器和本地暖库下，串行采样至少 100 次后单页 API p95 ≤ 400 ms，大小 ≤ 128 KiB 未压缩，已加载表内切换 p95 ≤ 100 ms。将高密画布与同机、同数据、同视口的原实现比较；局部图上限依契约验证。冷库和并发压测先记录基线，目标与测试环境待评审确认。

## 7. 分期、验收与回退

| 阶段 | 可验收项 | 回退 |
| --- | --- | --- |
| P0 数据与鉴权核实 | 用脱敏合成库覆盖同库多连接器同 `sourceKey`、跨库同名人物和同名书、旧图无 `mentions`、受限来源及文档移动。统计唯一映射/无映射/歧义比例并记录临界查询计划。对 Reader 验证同名来源绝无误开。若定位契约不可证，详情先交付可核实出处。 | 只做数据核对和测试夹具，无用户功能需回退。 |
| P1 实体表、出处详情与文件跳转 | 中文关键字可找到画布 Top-N 以外实体；类型、书籍、路径按判定表得到准确交集；`%` 与 `_` 可按字面查找；同 ID 跨库不会串台，同库路径歧义无错误归因。从实体出处打开带不同内容的两份同名文件，验证每次读取的来源和文档 ID 与所选行一致。缺少唯一定位、打开前文件被删或权限被撤销时出现对应反馈，返回图谱后仍保留筛选与实体选择。空/加载/错误/重试可用，慢响应在换库后无回写。未授权整库、受限来源及绕过前端直调接口均按契约拒绝。验证前端 AST、现有图谱测试、服务层集成及桌面/窄屏键盘操作。 | 发布时以既有功能开关约定控制探索入口；若项目没有合适开关，使用单独的入口变更作为回退单位。若阅读器定位无法通过验收，先交付详情并关闭文件跳转。 |
| P2 直接关系与局部图 | 从关系表切换局部图，中心身份和方向一致。含 1,000+ 邻接的实体可翻页，稳定数据下遍历所有页无重复漏项，局部图最多 100 条边并标注裁剪；文档 `mentions` 字段不显示为行号；Canvas 2D、WebGL 和触屏现有行为复核。 | 撤下「直接关系 / 查看局部图」入口，保留 P1 和旧画布；增量读端点随对应宿主版本回退。 |
| P3 按证据扩展 | 依据实际使用补充章节锚点、关系类型/方向细筛和受限来源支持。边级书内证据只有在引入可靠来源且能够重建验证后另立方案。若现有渲染器达不到实测指标，再对比 Sigma.js、Cytoscape.js 的同数据样本。 | 分别回退各入口。若性能验证后新增 SQLite 索引，先回退查询；索引可留存，后续按独立迁移回收。 |

测试入口可沿用 `tests/ReferenceRAG.Tests/KnowledgeBaseGraphStoreTests.cs`、`GraphEntitySummaryTests.cs`、宿主 `KnowledgeBaseScopeResolverGateTests.cs` 以及 `wwwroot/tests/graph-*.test.mjs`。便于验收的最小数据集包含两个知识库、每库至少两本书、同名人物、不同类型同名节点、共现边、手工边及孤立实体。该设计无需变更现有图数据或触发重建，保留治理与索引各自的业务边界。

## 交付核验记录

| 变更范围 | 文件 |
| --- | --- |
| Web 页面与请求 | `Graph.js`、`GraphExplorer.js`、`useExplorerPage.js`、`Reader.js`、`app/api/index.js` |
| 宿主 | `GraphController.cs`、`GraphController.Explorer.cs`、`FileSystemController.cs`、`FileSystemController.Documents.cs` |
| 存储与模型 | `IKnowledgeBaseStorage.cs`、`SqliteKnowledgeBaseStore.cs`、`SqliteKnowledgeBaseStore.GraphExplorer.cs`、`GraphExplorerModels.cs`、`FileReadingModels.cs`、`FileReaderService.cs` |
| 自动化验证 | `GraphExplorerTests.cs`、`GraphDocumentReaderTests.cs`、`graph-explorer.test.mjs`、`e2e-graph-explorer.mjs` |

| 实际命令 | 退出码和结果 |
| --- | --- |
| `dotnet build ReferenceRAG.slnx --no-restore --verbosity quiet` | 0，零错误，164 条警告。 |
| `dotnet test ReferenceRAG.slnx --no-build --no-restore --filter 'FullyQualifiedName~GraphStore\|FullyQualifiedName~GraphEntitySummary\|FullyQualifiedName~GraphExplorerTests\|FullyQualifiedName~GraphDocumentReaderTests\|FullyQualifiedName~KnowledgeBaseScopeResolverGate\|FullyQualifiedName~FileSearchAndReaderTests'` | 0，30 项通过。 |
| 前端 `npm run check` | 0，87 个模块和 25 个 Vue 模板通过。 |
| 前端 `node tests/e2e-graph-explorer.mjs` | 0，1440px 与 390px 均通过。使用实际组件和本地模拟 API，验证关系、局部图区、普通文本与分段读取、返回图谱后的状态。 |
| 前端 `npm test` | 1，234/237 通过。变更前 233/236 通过。两次均有 G-FE-1（4 个未使用的 NER API 方法）、Sources 连接器导航断言、Reader G-R4 模板断言三项失败。 |
| `git diff --check` | 0。 |

新增测试先通过缺少查询方法和缺少页面分页模块得到失败结果，随后在实现后通过。开发过程中发现的新增编译、模板门禁与测试夹具清理错误已在最终验证中消除。浏览器使用模拟 API，后端测试使用临时 SQLite 与不同来源的同名文件。未运行 .NET 全量测试、真实部署环境权限矩阵和规模压测，性能目标尚未验收。现有 3 项前端基线失败仍阻止全量门禁通过。

回退时将本表中的业务与测试变更作为一个交付单元恢复到前一版本，保留原有 Reader 文件路径入口、图谱概览和多跳遍历。没有数据库迁移或重建，回退无需还原索引数据。工作区已有的 `AGENT.md` 和 `scripts/deploy-linux.ps1` 变更归属本次交付之外。
