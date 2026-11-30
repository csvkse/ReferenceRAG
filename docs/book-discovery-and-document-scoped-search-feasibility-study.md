# 书籍发现与指定文档检索可行性调研

调研日期：2026-11-29。第 1–6 节记录实施前基线、取舍和设计。当前交付与本地验证见第 7 节。

## 1. 当前能做到什么

| 用户目标 | MCP | REST API | 实际边界 |
| --- | --- | --- | --- |
| 确认知识库是否收录某本书 | `list_files(pathKeyword, knowledgeBaseIds, connectorId, limit)` | `GET /api/knowledge-bases/{id}/documents?search=…&connectorId=…&page=1&pageSize=20` | 在已入库文档的 `sourceKey` 或 `locator` 做字面子串匹配。书名出现在文件名或路径时适用。目录名也会命中，书名只写在 PDF 元数据、封面或正文时可能漏检。MCP 返回 `totalMatched` 和 `truncated`，目前只拉取每库第一页并按遍历顺序拼接。 |
| 在挂载的数据源按文件名查找 | `find_files_by_pattern(globPattern, sourceName, maxResults)` | `GET /api/filesystem/find-files?sourceName=…&globPattern=…` | 递归枚举磁盘，glob 实际匹配 basename。能发现未入库文件，返回的数据源加相对路径只代表磁盘观察结果。 |
| 在指定磁盘文本中查精确词或正则 | `search_file_content(pattern, sourceName, subPath, filePattern, isRegex)` | `POST /api/filesystem/search`，使用 `pattern`、`sources`、`subPath`、`filePattern` | 可用源名、相对子目录及完整 basename 缩小范围。目录递归，同名文件仍可能命中。引擎会跳过判定为二进制或超过大小上限的文件。PDF 正文用已抽取的知识库切片。 |
| 限定到一本已入库书，查切片正文 | 可用 `knowledge_base_drill_down` 或 `read_evidence` 按已知结果回读 | `GET /api/knowledge-bases/{id}/chunks?documentId=…&search=…&enabledOnly=true&page=1&pageSize=20` | REST 可按文档 ID 精确限定，`search` 使用 `LIKE`，`%` 和 `_` 具有通配语义。省略 `search` 可顺序分页浏览。回读工具要求已知标识，适用于展开证据。 |
| 只在一本书内做词法排序、语义或混合 RAG | `knowledge_search` 只公开查询、模式、Top K 和知识库范围 | `POST /api/knowledge-base-search` 有连接器和路径范围，缺少 `documentIds` | `pathPrefix` 与 `folders` 合并为目录条件，可命中恰好等于给定路径的记录，也可命中其子路径，且源键、定位符可能重名。该接口缺少可验证的文档身份约束。 |

现有调用示例。替换 `kb_books` 和 `doc_123` 为服务返回的 ID，REST 查询参数按 URL 编码传输。

```json
{"name":"list_files","arguments":{"pathKeyword":"设计模式","knowledgeBaseIds":"[\"kb_books\"]","limit":20}}
```

```http
GET /api/knowledge-bases/kb_books/documents?search=%E8%AE%BE%E8%AE%A1%E6%A8%A1%E5%BC%8F
GET /api/knowledge-bases/kb_books/chunks?documentId=doc_123&search=Observer&enabledOnly=true
```

```json
{"name":"search_file_content","arguments":{"pattern":"Observer","sourceName":"Books","subPath":"architecture","filePattern":"Design Patterns.md"}}
```

查书时，可先用书名或其译名查 `list_files`，再核对库、连接器、路径和版本，避免选错同名书。对已入库 PDF，使用文档 ID 查抽取后的切片。获取文档与切片的权限范围有待核实，现有示例适用于确认具备相应访问权限的调用方。

源码依据：[IndexStatusTools](../Host/ReferenceRAG.ApiHost/McpTools/IndexStatusTools.cs#L229)、[KnowledgeFileTools](../Host/ReferenceRAG.ApiHost/McpTools/KnowledgeFileTools.cs#L211)、[REST 文件接口](../Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L380)、[REST 文档与切片接口](../Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L612)、[切片条件](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L3618)、[统一 MCP 搜索签名](../Host/ReferenceRAG.ApiHost/McpTools/RagSearchTools.cs#L36)、[REST 请求契约](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchContracts.cs#L115)。

### 参考技能和 CLI 的差异

- `files --path-keyword` 已调用 `list_files`，但格式化仍读取 `total`、`path` 和 `sourceName`。当前后端提供 `totalMatched`、`sourceKey`、`locator` 和知识库信息，CLI 可能显示不完整的路径和总数。
- `files` 的 glob 分支调用 `find_files_by_pattern`；`grep` 传源与子目录，未把 `filePattern`、`isRegex` 暴露为 CLI 参数。需要精确文件筛选时，当前可直接用 MCP 或 REST。
- 技能的故障处理应分别描述目录查找无匹配、索引尚未收录、内容检索无证据和结果不完整。某个问题没搜到切片并不能据此判断书未收录。

参考：[ReferenceRAG 技能](../support/skill/ReferenceRAG/SKILL.md)、[MCP 参考](../support/skill/ReferenceRAG/references/mcp-tools.md)、[rag_cli.py](../support/skill/ReferenceRAG/scripts/rag_cli.py#L402)。

## 2. 实现缺口与性能风险

| 缺口 | 影响与处置 |
| --- | --- |
| 全库候选截断早于文档范围 | `BuildLexicalRecallSql` 先从 FTS 按分数取 `@candidates`，再连接 `chunks/documents` 并应用范围。库外高分候选可挤掉目标书的切片。严格范围分支应先约束合格候选，再取 Top K，覆盖长查询各级、上下文扩展和降级扫描。仅提高候选上限不能保证召回。 |
| 小范围向量仍有全库成本 | SQL 路径可利用 `idx_chunk_vectors_doc`，当前优先加载知识库的 SIMD 投影池，然后遍历投影筛选，带来全库冷加载与热态逐项检查。单书优先按 ID 取向量后做精确相似度，容量足够时再用文档到投影位置的映射。向量覆盖检查也应限定目标，库外缺向量不应拖累该书。 |
| 目录查询需要扫描 | 路径 `%词%` 带前置通配符，普通 B-tree 难以加速，REST 还精确计算总数和做偏移分页。MCP 对多个库逐库查询，即使展示额度已经用完也继续计数与取页。应先测每库目录规模，再决定是否加名称索引和游标。 |
| 授权代价与入口语义不一 | 统一检索的授权回调可创建临时表，当前枚举整库文档。严格少量 ID 时应先取指定行并授权。`list_files` 可见工具权限检查，其枚举分支未显式按调用者过滤库和源；REST 文档及切片清单显式检查库，但调用链未传源范围。两条磁盘文件名入口在省略源时，把空源交给可枚举全部有效源的引擎。这些是源码层面的权限复核项，需用受限 Key 的集成测试确认各入口实际行为。 |
| 磁盘范围可能扩大 | `subPath` 不存在、指向文件或未通过目录边界检查时，当前引擎保留源根作为搜索目录。精确文件模式应先确认相对文件存在且可访问，失败时直接返回状态，并检查链接或 junction 穿越。 |
| 存在、可检索、在线是不同事实 | 已入库记录可能没有可用切片、需要 OCR、磁盘不可达或内容已更新。手工上传与连接器同步的可用能力也不同。目录结果应表达入库身份与解析状态，物理状态只在有可靠观察时返回。 |

源码依据：[召回 SQL](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L1738)、[授权及向量覆盖检查](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L1965)、[向量召回](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2151)、[文件扫描](../Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/ManagedFileSearchEngine.cs#L188)、[已有目录与索引对账调研](folder-connector-index-drift-investigation-and-reconciliation.md)。

## 3. 业界方案与库的对比

| 方案 | 做法 | 对 ReferenceRAG 的取舍 |
| --- | --- | --- |
| SQLite B-tree + FTS5 | B-tree 支持 ID、规范化名称等值或满足条件的前缀查询，FTS5 支持全文、BM25 和 trigram 子串候选 | 首选现有 SQLite。小规模书目可有界扫描，达到性能门槛再补 trigram。一至两个 Unicode 字符需要保留字面匹配分支。可用安全构造的 `MATCH` 生成候选，再按原语义复核，绕开 `LIKE … ESCAPE` 无法使用 trigram LIKE 优化的限制。要用本项目的 SQLite provider 验证查询计划与运行时支持。 [FTS5 官方文档](https://www.sqlite.org/fts5.html#the_trigram_tokenizer) · [SQLite 查询优化器](https://www.sqlite.org/optoverview.html#the_like_optimization) |
| Elasticsearch | 用 `keyword` 保存文件或文档 ID，词法和向量搜索应用范围，向量过滤应放在 kNN 条款内 | 可借鉴精确字段与分析字段分离，以及过滤和排序的执行位置。可作为共享大型检索部署备选，需承担进程、索引同步与回放成本。 [Elasticsearch kNN 过滤](https://www.elastic.co/docs/solutions/search/vector/knn/filtered-knn-search) |
| Azure AI Search | 可过滤字段结合混合搜索，有 `preFilter` 等向量过滤模式 | 可借鉴元数据硬过滤与混排设计。高选择性过滤要实测；托管方案还涉及数据出域、服务成本与部署方式。 [Azure AI Search 向量过滤](https://learn.microsoft.com/en-us/azure/search/vector-search-filters) |
| Qdrant | payload 索引估算命中规模，在直接精确评分与过滤式 HNSW 之间选择 | 借鉴按候选数切换策略。适合向量服务独立扩展时评估，采用时仍需同步书目与切片身份。 [Qdrant 过滤策略](https://qdrant.tech/documentation/search-design/vector-search-filtering/) |
| OpenAI Vector Stores | 搜索请求传 `attribute_filter`，返回包含文件身份和文件名的切片结果 | 借鉴“先得文件身份，再带硬过滤搜切片”的 API 交互。源文件名可作为展示字段，可过滤的业务标识按属性设计。 [Vector Store Search 契约](https://developers.openai.com/api/reference/resources/vector_stores/methods/search/) |
| Lucene.NET | 嵌入式 .NET 全文索引，可给书目字段使用独立分析器 | 当多字段、多语言和排名能力超出 SQLite 可维护范围时可做原型。官网 4.8 仍标为 Beta，引入第二份索引需管理一致性。 [Lucene.NET 官方文档](https://lucenenet.apache.org/) |
| ripgrep | 扫描磁盘文本，支持正则和 glob | 借鉴流式扫描、筛选和跳过策略。项目现有托管引擎已经覆盖主要用法，只有扫描基准达不到目标时才考虑原生进程适配器。 [ripgrep 项目](https://github.com/BurntSushi/ripgrep) |

## 4. 仓库已有基础设施

| 能力 | 现有实现与复用方式 |
| --- | --- |
| 文档身份与范围 | 每库 SQLite 的 `documents.id` 与 `UNIQUE(connector_id, source_key)` 已存在，`chunks(document_id)`、`chunk_vectors(document_id)` 已建索引。复用 `GetDocumentByIdAsync`、`GetDocumentsAsync` 与只读租约。 |
| 正文搜索与相似度 | `SqliteKnowledgeBaseStore.RecallAsync`、双 FTS 表、中文词法预处理、向量 BLOB 精确评分、SIMD 投影池、RRF 及证据门禁已具备。单书方案需要调整候选选择与范围传递。 |
| 磁盘与解析 | `IFileSearchEngine`、托管文本/正则策略、Hunk 状态机、`SourceCatalog`、`DocumentExtractorRouter`、PdfPig 及 OCR 流程可复用。当前 PDF 抽取器重点处理正文和扫描识别，专门的书名、作者及 ISBN 需要新增采集和存储。 |
| 权限与证据 | `ApiKeyPermissionMatrix`、`KnowledgeBaseFileAuthorization`、`McpPermissionGuard` 和 `ReadEvidence` 可复用。新入口要在目录候选、计数、召回和回读使用相同的权限交集，沿用版本和摘要校验。 |
| 依赖 | 仓库已引用 `Microsoft.Data.Sqlite 10.0.12`、`jieba.NET 0.42.2`、`PdfPig 0.1.16`、`McpHelper.Core 2.4.0`；也声明并引用了预览版 `Microsoft.SemanticKernel.Connectors.SqliteVec 1.74.0-preview`。本次核查的统一召回走 BLOB 和 SIMD，不能仅根据包引用推断统一入口已用 SQLiteVec。项目依赖清单未发现 Lucene.NET、Azure AI Search、Elasticsearch 或 Qdrant 客户端。 |

源码依据：[SQLite 表及索引](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L108)、[统一业务编排](../Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L343)、[PDF 抽取器](../Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Extractors/PdfPigDocumentExtractor.cs#L56)、[依赖版本](../Directory.Packages.props)。相关既有设计见[知识库路径过滤](knowledgebase-path-filtering-and-routing-address-unification-study.md)与[磁盘搜索引擎](agent-grade-file-search-engine-and-regex-optimization-architecture.md)。

## 5. 推荐设计

### 5.1 将文件发现与正文检索串联

1. **查书**。复用 `list_files` 和文档列表，可新增可选的名称模式 `exact`、`prefix`、`contains`，保留 `pathKeyword/search` 的现有语义。将 basename、去扩展名的显示名、书名元数据作为独立字段，结果标明命中字段。排序先用完整文件名或标题等值，再用前缀和子串，配合稳定的 ID 次序。大小写、Unicode NFC 和路径分隔符按字段处理，保留原样供展示。译名、作者、ISBN 和版本区分可在元数据质量有保障后加入。发现返回 `(knowledgeBaseId, documentId)`、连接器、相对定位、解析状态和可用切片概况。同名或多版本保留各自身份。跨库候选截断时返回明确标记，再细查单库或使用新增游标。
2. **选书**。以 `(knowledgeBaseId, documentId)` 作为引用。名称查询存在多个合理候选时由调用者选择，或明确选择多份文件。重命名和重连可能改变连接器的 `source_key`，现有 ID 的稳定性需按连接器确认。一次研究可附带 `documentVersion` 或用证据回读校验版本，变化时提示重新定位。书拆成多个文件时由用户明确选定这些 ID，书目聚合可后续引入。
3. **搜书内正文**。建议为 REST `POST /api/knowledge-base-search` 和 MCP `knowledge_search` 增加可选 `documentIds`。第一期要求同时给一个 `knowledgeBaseId`（现有请求通过单元素 `knowledgeBaseIds` 表示），ID 先去重并设上限，初始建议 32。省略保留旧契约，空数组报参数错误。范围与连接器、目录、调用者权限取交集。未知、不可见或与显式范围冲突的 ID 给出统一的范围不可用信号，避免披露隐藏文档存在，默认使显式多 ID 请求整体失败。只有范围已解析且正常执行过检索，才以 `no_match` 表达内容无匹配。MCP 优先用可生成明确 schema 的数组契约，若框架版本有映射限制，沿用现有 JSON 数组字符串并统一校验。
4. **回读证据或整理全书**。搜主题后使用 `citationRef` 回读。做全书梳理时使用文档内受限分页、按章读取并汇总覆盖范围，Top K 搜索只覆盖相关片段。优先回传已有的 `headingPath`、行号、文档版本；只有解析链保留可信页码时才展示 PDF 页码，抽取文本行号按其自身坐标解释。多轮研究由客户端每次显式传入同一组 ID，必要时保存文档版本。

建议契约示例，属于待实现方案。

```json
{
  "query": "Observer 模式如何处理订阅者生命周期？",
  "mode": "auto",
  "knowledgeBaseIds": ["kb_books"],
  "documentIds": ["doc_123"],
  "topK": 8
}
```

### 5.2 适配器、策略与状态机

- **适配器**。在 REST/MCP 边界把输入映射为同一个业务范围对象，分开解析入库 ID 与物理相对路径。复用已有 `McpInputAdapters` 和业务调用者上下文。将范围传至 `RecallRequest`，候选、词法扩展、覆盖检查、向量、融合、重排及回读均保留文档身份。最终出口再核验命中归属。统一召回由 `KnowledgeBaseSearchService` 直接调用存储，旧 `Features/Search` 下的适配器及策略能借鉴结构，接线前要确认其实际调用路径。
- **策略**。目录按 exact/prefix/contains 选择查询；正文对狭窄范围走文档 ID 优先的词法和向量策略。词法可尝试 `chunks` 的文档索引驱动，按 FTS `rowid` 与 `MATCH` 取交集，以切片 ID 及版本验证映射一致性。实表与 FTS 的 `rowid` 未必相同，若需要新映射，须覆盖新增、编辑、重切片、删除和重建。用查询计划与数据决定从文档或倒排表驱动，保证范围在限制候选前生效。纯词法库沿用原有能力降级，但范围贯穿降级路径。
- **状态机**。`发现 → 待消歧或已选定 → 校验权限与版本 → 范围内召回 → 回读证据` 适用于 Agent 工作流。正常 HTTP 请求可用显式分支和响应状态表达。只有后续需要持续的研究会话、可恢复构建或回填时，才考虑持久化状态机，索引任务优先复用已有 `JobStateMachine`。旧搜索的 `SearchPipelineStateMachine` 可提供阶段命名和追踪参考。

### 5.3 分期与替代方案

| 路线 | 收益 | 成本与采用条件 |
| --- | --- | --- |
| A. SQLite 原地补齐，推荐首期 | 现有文档列表与按 ID 切片可直接验证流程，追加严格召回范围就能满足单书研究 | 需要共同处理范围授权与候选截断。先对现有数据测量，首期可以只补 API/MCP 和 SQL 路径，避免强制重建正文索引。 |
| B. 加本地书目索引 | 支持多字段书名、作者、ISBN、排序与更低的子串查找延迟 | 先选 SQLite 规范化列和 B-tree，确有需求再加独立 trigram；Lucene.NET 留给更复杂的多语言和排序。迁移需支持历史数据回填、写入同事务或可重放，以及索引重建后的计数一致性。 |
| C. 外置搜索后端 | 提供共享大规模查询、过滤向量索引或独立扩容 | 需要数据库与索引的一致发布、删除、权限变更和对账。仅在本地方案的实测容量或延迟达不到目标时用相同数据和指标做对照。 |

首期依次交付目录授权和现状契约对齐、限定文档的词法检索、按 ID 取向量及范围内混排、CLI/技能文档同步。目录索引可以加表或加列独立发布，通过启用前后的结果对照和回填幂等测试验证；关闭新查询分支即可回退到旧目录模式。严格范围能力在失败时显式报错，不能退回无文档限制的检索。

## 6. 验证与性能验收

- **已执行 Host 验证**。运行 `McpListFilesFilterGateTests`、`FileSearchAndReaderTests`、`McpKnowledgeBaseRoutingGateTests`，20 项通过。验证范围限于这三组测试。
- **已执行 SQLite 逻辑实验**。用 Python 内置 SQLite 3.50.4 在内存建立 FTS5 表。100 条库外记录得分高于目标文档的第 101 条记录。全局先取 80 条再过滤得到 `[]`，先按文档候选查询再评分得到 `[(101,)]`。`EXPLAIN QUERY PLAN` 在后一条 SQL 显示使用 `idx_chunks_doc_id`，再以 `rowid` 和 `MATCH` 访问 FTS。这证明过滤顺序可改变召回结果，实验采用简化的同 `rowid` 数据模型。
- **正确性门槛**。构造同名不同路径、版本和连接器，外库高分候选挤出，中文短词、大小写、`%`/`_`、扫描版 PDF、零切片、挂载断开、重切片与删除并发、权限撤销，以及受限 Key 省略源等场景。各模式和降级路径的范围外命中数必须为零。目录计数与结果使用同一授权谓词，范围异常和合法空结果能区分。
- **性能门槛**。测 1/5/32 文件、约百至数万合格切片、有无向量覆盖、并发及冷热缓存。记录目录与召回各阶段 P50/P95/P99、访问候选行数、向量加载字节、临时表规模、截断率及 `Recall@K`。用范围内穷举向量和范围内完整词法排名作为基线，比较 `EXPLAIN QUERY PLAN`、排序耗时和查询首包。大库目录对比 `%词%` 与名称索引/候选复核，单书向量对比全库投影初始化与按 ID 读 BLOB。先建立目标机器基线，再定毫秒预算与策略切换阈值。
- **验证边界**。本次为调研，未连接用户的运行中知识库、未检查某本书的实际收录，也未测生产语料下的延迟或向量召回。现有权限复核项和建议契约需用真实 Host 路由与受限 Key 的合成数据集验收。

## 7. 实施结果与本地 Linux 验收

### 已交付的使用路径

- `list_files` 和 REST 文档列表支持 `name` 与 `nameMatch=exact|prefix|contains`。匹配文件名、去扩展名的名称及采集到的书名。返回命中字段、版本、解析状态和文档 ID。PDF 标题通过现有 PdfPig 抽取流程写入文档记录，手工录入使用显式标题。旧记录不做书名回填。
- MCP 与 REST 统一 RAG 接收 `documentIds`。范围在候选截断之前生效。范围内语义检索按文档读向量并精确评分，混合检索保留词法和向量通道。API 对受限 Key 的文档发现、计数和切片查询使用授权谓词。未知和无权的指定文档使用同一错误语义。
- MCP、REST、CLI 和文本搜索页支持按精确源内相对路径扫描。路径找不到时返回明确错误。搜索页支持同名候选选择、文档限定和证据回读。PDF 命中回读已抽取切片及行号。

### 验收记录

| 场景 | 本地结果 |
| --- | --- |
| Linux Dev 发布 | 以仓库的 `support/deploy/docker/Dockerfile.dev` 用 WSLC 构建，独立容器绑定 `127.0.0.1:5124`，健康检查为 `healthy`。验收中的页面修订热同步到容器，并核对实际提供的静态文件。 |
| 文件名与 PDF 书名 | 内置浏览器查 `handbook` 能列出两个同名不同路径的候选。查 `Orbital Design Atlas` 能定位文件名为 `payload-42.pdf` 的文档。 |
| 范围内召回与回读 | 浏览器选择一个 `handbook.md` 后只看到该版本的标记。文本阅读器落在正确文件。另一个 PDF 场景验证“回读证据”展示抽取正文和行范围，命中后不再同时显示空结果。真实 MCP HTTP 调用通过 `list_files`、`knowledge_search`、`read_evidence` 和 `search_file_content`。 |
| 精确磁盘搜索 | 浏览器只扫描选中的一个文件，返回该版本的命中。不存在的路径显示明确中文错误。 |
| 源管理和目录对账 | 源管理的物理探查展示磁盘清单与匹配规则。知识库对账预览区分仅索引和仅磁盘路径，勾选确认前禁用清理。另用 Dev API 运行测试夹具，出现解析失败时保留旧索引，排除失败输入后确认同步可清理失效记录。 |
| PDF 解析与 OCR 页面 | 数字 PDF 入库并返回抽取切片。合成纯图 PDF 在文档列表显示“扫描件 (需OCR)”，切片总数为零，并可打开针对该文档的 OCR 确认框。设置与模型管理页自动显示 OCR 组件包。 |
| 相关自动化门禁 | 扩大 Host 回归后 127 项通过、1 项失败，失败为既有的 `ocr_recognize_image` 出现在目录中但未注册到宿主。核心的目录对账、文件盘点、PDF 和大书 OCR 相关用例 27 项通过、1 项跳过。前端 61 个 JS 模块、14 个模板通过门禁，137 项测试通过。实库存储回归用 2,100 条范围外切片验证目标文档不会被候选窗口挤出，并验证范围外缺失的向量不会阻止单书向量召回。 |

上表保留首次验收结果。2026-11-29 已修复占位模型及 MCP 注册问题，并在本地 Linux 用真实 Mobile 权重通过扫描 PDF 识别、切片入库与词法检索。详见 [PDF OCR 补充验收记录](pdf-features-and-dev-acceptance-report.md#9-真实-ocr-权重下载与扫描件入库复验)。

语义检索在自动化测试中使用构造向量，当前浏览器验收库为纯词法库。未建立生产语料延迟基线，目录 trigram、外置搜索后端和作者/ISBN 聚合仍留待相应需求与实测触发。
