# 快速书架模式（Quick Bookshelf Mode）可行性调研与架构设计方案

> 调研日期：2026-12-20  
> 调研性质：只读源码核实 + 架构可行性分析 + 契约与分期设计（**不修改任何业务源码**）  
> 目标路径：`docs/quick-bookshelf-mode-feasibility-and-design.md`

---

## 0. 执行摘要（TL;DR）

**结论：完全可行，且强烈推荐采用「扩展现有知识库模型（Scheme A）」实现，而非新建独立存储引擎。**

现有 ReferenceRAG 已具备约 **75%~80%** 的底层能力：物理隔离的每库 SQLite 存储（`data/kbs/{kbId}/kb.db`）、可复用的 `chunking_specs` 与 `embedding_specs`、多格式电子书抽取器（PDF/EPUB/DOCX/TXT/MD + 大书 OCR 分卷状态机）、单文档重切与原子提交、图谱构建管道（支持按 `documentId` 过滤查看）、以及严格限定 `documentIds` 的检索与证据回读能力。

真正的增量缺口集中在 **6 个点**：
1. **托管书架模式与不可变内部目录守卫**（`kb_kind`、`is_managed` 连接器、`{dataRoot}/kbs/{kbId}/files/` 以及服务端对 `FileSystemController` / 连接器变更的硬拦截）。
2. **专用上传与双删一致性**（校验大小/扩展名/魔数/防路径穿越/拒绝静默覆盖；删书同步清理磁盘文件、索引及图谱节点）。
3. **单书配置覆写持久化**（`documents` 表新增覆写字段；**严禁单书独立切换 Embedding 模型**以防向量空间污染）。
4. **单书增量管道补齐**（单书重切透出向量化成功/降级状态；单书独立向量化入口；单书完整 NER 实体图谱构建适配器 `SingleDocumentGraphSourceAdapter`）。
5. **修复既有全库重切静默跳过缺陷**（`KnowledgeBaseSyncWorker` 当前按 `source_revision` 跳过未变文件，导致修改书库 `ChunkingSpec` 后重切不生效）。
6. **快速书架前端工作台**（复用原生 ESM + Vue 3 + Naive UI + 现有搜索/图谱/阅读组件）。

**零新增 NuGet 依赖**即可完成首期交付。

---

## 1. 需求拆解：目标、非目标与约束

### 1.1 明确目标（Goals）
- **G1 多书库（书架）**：支持创建多个独立书库，每个书库独立绑定并可修改切片规格（`ChunkingSpec`）、向量模型（`EmbeddingSpec`，含纯词法模式）及其他处理参数。
- **G2 托管只增删语义**：每个书架基于现有知识库模式，绑定一个**内部不可编辑的托管文件夹源**（默认禁止修改源路径、禁止增删/重绑连接器）；文件**只允许上传新增与删除**，不允许重命名、移动、复制、在线编辑文本或创建任意子目录。
- **G3 单书级（按书籍为单位）工作流**：上传单本文件后，支持针对**单文件**执行：
  - 快速调整配置（切片策略/参数、OCR 页范围、图谱策略/档位）；
  - 快速切片（解析 + 分块 + 噪音过滤）；
  - 快速量化/向量化（将分块编码为向量写入 `chunk_vectors`，**术语歧义见 §2.2**）；
  - 快速生成知识图谱（单书实体/关系抽取与 WikiLink 入库）；
  - 快速验证（查看切片预览、解析状态、向量覆盖率、图谱节点数、单书问答/检索命中）；
  - 搜索内容（严格限定该书 `documentId` 或该书库范围内检索与回读证据）。

### 1.2 非目标（Non-Goals / 首期明确不做）
- **N1** 不新建与 `catalog.db` / `kb.db` 平行的第二套书籍数据库或检索引擎。
- **N2** 不允许单书覆盖书库级的 Embedding 模型（会破坏同库向量维度与余弦语义空间可比性；若某书必须用不同模型，应放到另一书库）。
- **N3** 不支持书架内的文件夹层级整理、拖拽移动、文件重命名、在线编辑器改写原文件。
- **N4** 首期不新增 MOBI/AZW3/DJVU 解析器（复用现有 PDF/EPUB/DOCX/TXT/MD；可扩展抽取器策略后续迭代）。
- **N5** 首期不引入外部对象存储（S3/MinIO）、外置向量库（Qdrant/ES）或分布式消息队列。
- **N6** 不做复杂书目元数据库（ISBN 抓取、豆瓣元数据、封面墙、阅读批注同步）。

### 1.3 硬性约束（Constraints）
- **C1 架构约束**：遵循项目现有分层（`ApiHost` → `Business` → `Infrastructure`），前端保持免构建原生 ESM + Vue 3 + Naive UI（`Business/ReferenceRAG.Business/wwwroot/`）。
- **C2 安全红线**：内部托管目录绝不能绕过 `SafePathGuard` 符号链接/穿越检查；API Key 鉴权须与现有 `ApiKeyPermissionMatrix` / `RestrictKnowledgeBaseToFullSourceScopeAttribute` 一致；文档及示例严禁真实凭据。
- **C3 并发与一致性**：SQLite 每库单写者（`_writeGate`）与 `KnowledgeBaseJobCoordinator` 互斥边界清晰；单书失败不得污染或误删历史有效切片（沿用 `G-PDF-FAILSAFE-01`）。

---

## 2. 事实、推断与待验证项矩阵

### 2.1 已核实的源码事实（Facts）

| 领域 | 事实 | 源码依据 |
| --- | --- | --- |
| **Catalog Schema** | `knowledge_bases` 含 `id, name, description, enabled, desired_config_revision, effective_config_revision, embedding_spec_id, created_at, updated_at, chunking_spec_id`，**无** `kb_kind`/`is_managed` 字段；`connectors` 含 `UNIQUE(knowledge_base_id, path_key)`，**无**锁定标志。 | [CatalogStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs#L58-L116) |
| **KB 运行模式** | `KnowledgeBaseDefinition.Mode` 按 `EmbeddingSpecId` 推导 `PureLexical` / `Hybrid` / `VectorOnly`；已有 7 个内置 `ChunkingSpec` 与 5 个内置 `EmbeddingSpec`。 | [KnowledgeBaseModels.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Domain/KnowledgeBaseModels.cs#L15-L47), [CatalogStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs#L86-L157) |
| **物理存储隔离** | 每库独立存于 `{dataRoot}/kbs/{kbId}/kb.db`；`DeleteKnowledgeBaseAsync` 会递归删除整个 `{dataRoot}/kbs/{kbId}/` 目录。 | [KnowledgeBaseStorageManager.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/KnowledgeBaseStorageManager.cs#L76-L163) |
| **上传能力现状** | 仅存在 `POST /api/filesystem/upload`（`FileSystemController.Upload`）：使用 `UniquePath` 防重名覆盖，仅在传入 `sourcePath` 时校验沙箱；**无** `[RequestSizeLimit]`、**无**扩展名/魔数白名单、**无**入库触发。全仓仅 `OcrController` 配置了 `[RequestSizeLimit]`（15/55/60MB）。 | [FileSystemController.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L722-L763), grep `RequestSizeLimit` |
| **文件修改绕过风险** | `FileSystemController.WriteText` 与 `ExecuteAction`（`delete/rename/move/copy`）仅在请求参数提供 `sourcePath`/`sandBoxRoot` 时才调用 `TryAuthorizeSandboxPath`。若不加服务端托管目录黑名单，调用方可直接改写或移动书架物理文件。 | [FileSystemController.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L557-L720), [L813-L853](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/FileSystemController.cs#L813-L853) |
| **删文档不同步删盘** | `DeleteDocumentByIdAsync` 仅删除 `fts_chunks_lexical`、`fts_chunks`、`chunk_vectors`、`chunks`、`documents` 并递增代次，**不删除物理文件，也不删除图谱节点**。 | [SqliteKnowledgeBaseStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L3582-L3625) |
| **单书重切已具备** | `RechunkDocumentAsync(kbId, docId, enableOcr, startPage, maxPages)` 已实现：抽取 → 切片 → 噪音过滤 → 向量编码 → 原子提交 → `WikiLinkExtractor` 更新。**缺口**：① 无单书配置覆写字段，总读 `kb.ChunkingSpecId`；② 向量化失败时被 `catch` 静默吞掉降级为词法且不回传状态；③ 不执行完整 NER 实体图谱构建。 | [KnowledgeBaseService.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs#L1136-L1455) |
| **全库重切静默跳过缺陷** | `TriggerRechunkAsync` 经 `KnowledgeBaseJobWorker` 调用 `KnowledgeBaseSyncWorker.ExecuteSyncAsync`；后者在 `plan == null` 时加载 `existingRevisions` 并跳过 `source_revision` 未变化的全部文件！**因此改完 `ChunkingSpecId` 后触发全库重切会跳过未改动的旧文件**。 | [KnowledgeBaseJobWorker.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseJobWorker.cs#L156-L195), [KnowledgeBaseSyncWorker.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs#L188-L256) |
| **图谱构建粒度** | `GraphController.StartRebuild` 仅支持**全库**重建；`GetDocumentTextsForGraphAsync()` 扫描整库 `documents`。`GraphController.GetGraphView` **已支持** `[FromQuery] string? documentId = null` 过滤查看。 | [GraphController.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L150-L340), [L482-L582](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L482-L582), [SqliteKnowledgeBaseStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L5017-L5069) |
| **文档级检索已落地** | `POST /api/knowledge-base-search`、`KnowledgeBaseSearchService` 与 `SqliteKnowledgeBaseStore` **已实现** `documentIds` 严格范围检索（单库 1~32 个 ID）、`noMatch`/`usedRecallFloor`/`channels`/`citationRef` 证据回读。 | [KnowledgeBaseSearchContracts.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchContracts.cs#L127), [KnowledgeBaseSearchService.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L150-L435) |
| **文档解析与大书状态机** | `DocumentExtractorRouter` 已内置 `PdfPigDocumentExtractor`、`EpubDocumentExtractor`、`DocxDocumentExtractor`、`PlainTextDocumentExtractor`（含 `BinaryMagicGuard`）；另有 `BookBatchStateMachine` 支持分卷 OCR 检查点。 | [DocumentExtractorRouter.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Services/DocumentExtractorRouter.cs#L22-L60), [BookBatchStateMachine.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Domain/BookBatchStateMachine.cs#L1-L203) |
| **源对账与前端Origin** | `ReconcileAsync` 双向对比 `connectors` 与 `config.Sources`；`KnowledgeBases.js` 的 `getConnectorOrigin` 已将不在 `config.Sources` 中的连接器标注为 `仅知识库`。 | [KnowledgeBaseService.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs#L309-L375), [KnowledgeBases.js](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/KnowledgeBases.js#L35-L36) |
| **权限与 API Key** | `RestrictKnowledgeBaseToFullSourceScopeAttribute` 对具备 `AllowedKnowledgeBases` 的 Key 放行，对仅配置 `AllowedSources` 的 Key 返回 403。`SafePathGuard` 支持 `RejectAnyLink` / `ResolveAndContain`。 | [KnowledgeBasesController.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L1115-L1137), [SafePathGuard.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Security/SafePathGuard.cs#L11-L24) |
| **依赖清单** | 已引用 `Microsoft.Data.Sqlite 10.0.12`、`PdfPig 0.1.16`、`RapidOcrNet 2.0.0`、`Docnet.Core 2.6.0`、`jieba.NET 0.42.2`、`Markdig 1.3.2`、`System.Numerics.Tensors 10.0.14`；无需额外 NuGet 包。 | [Directory.Packages.props](file:///data/lwt/works/csharp/web/ReferenceRAG/Directory.Packages.props) |

### 2.2 推断（Inferences）
- **I1 “量化”语义**：中文 RAG 语境中，“切片，量化”通常指**向量化 / 嵌入编码（Embedding Vectorization）**，而非模型权重/向量压缩量化（INT8/SQ8/PQ）。本方案按「向量化/嵌入」设计，压缩量化列为待确认。
- **I2 内部文件夹物理位置**：将书架文件存放于 `{dataRoot}/kbs/{kbId}/files/` 最符合现状——既自动纳入现有 Docker 数据卷持久化，又在 `DeleteKnowledgeBaseAsync` 删除 KB 目录时自然回收磁盘空间。
- **I3 “基于现有 KB 模式新增内部不可编辑知识库”**：用户接受书架在底层仍是 `knowledge_bases` 的一行记录（通过 `kb_kind = 'Bookshelf'` 区分），在默认 KB 列表可选折叠/标签显示，且绑定一个系统托管、不可编辑的 `Folder` 连接器。

### 2.3 待验证/待确认项（To Verify / Open Questions）
- **V1 “量化”确切含义**：请确认是“向量化（Embedding）”还是“向量存储压缩量化（FP16/INT8/PQ）”，或者两者皆需。
- **V2 同名文件上传策略**：推荐严格返回 `409 Conflict`（引导先删再传），还是自动重命名共存？
- **V3 上传文件大小与格式上限**：Kestrel 默认请求体上限约 28.6 MiB，大部头扫描 PDF 常在 50~200 MiB；需确认单文件上限（如建议 100 MiB 或 200 MiB）及是否允许分片上传。
- **V4 在现有“知识库管理”页的可见性**：书架是否默认展示在 `/knowledge-bases` 中（带“书架·锁定”徽章）还是默认隐藏、仅在 `/bookshelves` 视图管理？
- **V5 向量模型变更策略**：切换书库级 `EmbeddingSpec` 时，是否复用现有蓝绿影子重构（`/reindex`）并自动锁定期间的单书操作？
- **V6 单书并发度**：单书图谱/向量化是否允许与同书库内其它书并行（需拆细 `KnowledgeBaseJobCoordinator` 锁粒度，当前为全库级单飞）。
- **V7 MCP 与受限 Key 暴露**：是否需要在首期为书架新增 MCP 工具，还是复用既有 `knowledge_search(knowledgeBaseIds, documentIds)` 与 `list_files`？

---

## 3. 业界方案对比与基础设施复用评估

### 3.1 主流产品/方案对比

| 方案 | 文件托管模型 | 单文件配置覆写 | 处理粒度与交互 | 对 ReferenceRAG 的借鉴与取舍 |
| --- | --- | --- | --- | --- |
| **OpenAI Vector Stores** | 平台托管文件对象，绑定不可变存储区 | 支持在 attach 时按文件覆盖 `chunking_strategy`（`auto` / `static`）及 `attributes`；变更需删旧重挂 | 上传 → 异步处理 → 带 `attribute_filter` 搜索 | 借鉴**“托管文件只增删 + 按文件独立覆写切片策略”**的简洁语义；不引入外部云依赖。 |
| **RAGFlow** | 数据集内托管上传文档 | **高**：按文件覆盖 DeepDoc 解析模板、切片规则、表格策略；支持切片预览与微调 | 上传 → 手动/自动解析 → 切片查看/编辑 → 检索测试 | 借鉴**单书“配置 → 切片 → 验证”闭环体验**；不做昂贵的视觉版面深度学习模型迁移。 |
| **Dify** | 知识库内上传文档 | **中**：库级默认 + 上传预处理 + 切分后预览/手工改切片 | 上传 → 清洗预览 → 切片入库 → 命中测试 | 借鉴**“快速验证 / 命中测试”面板直接嵌入文档详情**的交互路径。 |
| **AnythingLLM** | Workspace 托管文档 | **低**：仅工作空间级默认参数，文件级偏重“加入/移除向量库” | 拖放上传 → 一键嵌入 → 对话 | 借鉴**零配置开箱即用的极简上传体验**，但需补齐用户明确要求的单书配置与图谱控制。 |
| **Calibre（桌面书库参考）** | 受控内部库目录，禁止用户在外部乱改结构 | 按书独立转换/元数据配置 | 按书增删、转换、检索 | 借鉴**“内部目录受管不可篡改，用户只通过应用增删”**的目录不变式。 |

### 3.2 方案选型对比

| 维度 | 方案 A：扩展现有 KB 模型（**推荐**） | 方案 B：新建独立 Bookshelf 引擎 | 方案 C：纯前端包装现有 KB + `FileSystemController` |
| --- | --- | --- | --- |
| **存储与代码复用** | 极高（复用 `catalog.db`、`kb.db`、`StorageManager`、`DocumentExtractorRouter`、`GraphBuildPipeline`、`SearchService`） | 低（双套表/库/同步/搜索/鉴权/任务中心） | 表面极高，实则缺后端核心能力 |
| **不可编辑强约束** | 强（服务端策略 + `SafePathGuard` + 全局路径黑名单） | 强 | **极弱**（可被 API 绕过改名/移动/删除/改连接器） |
| **单书配置覆写与图谱** | 完整支持（加 2 列 + 1 个小 Adapter + 单书接口） | 完整支持但开发量 3~4x | **无法支持**（无持久化覆写、无单书 NER 图谱） |
| **MCP/API Key/监控复用** | 天然复用（书架即 KB，`documentIds` 已就绪） | 需全部重接 | 仅复用部分 |
| **增量复杂度与风险** | **低**（增量 DDL 幂等、向后兼容现有标准 KB） | 高（双轨维护成本失控） | 低，但无法验收核心需求 |
| **结论** | **采纳** | 拒绝（违背 KISS/YAGNI） | 拒绝（无法满足安全与单书能力） |

### 3.3 现有基础设施复用清单

| 所需能力 | 直接复用的现有组件 | 需补充的最小增量 |
| --- | --- | --- |
| 多书库 CRUD / 配置 | `CatalogStore`、`KnowledgeBaseService`、`chunking_specs`、`embedding_specs` | `knowledge_bases.kb_kind`、`connectors.is_managed` |
| 物理文件隔离与删除 | `KnowledgeBaseStorageManager`（`{dataRoot}/kbs/{kbId}/`） | 固定子目录 `files/` + 托管路径守卫 |
| 路径安全与防穿越 | `SafePathGuard`（`SymlinkGuardMode.RejectAnyLink`） | `ManagedBookshelfPathGuard`（拦截 `FileSystemController` 写/移/删/重命名） |
| 书籍解析 | `DocumentExtractorRouter`（PDF/EPUB/DOCX/TXT/MD）+ `BinaryMagicGuard` + `BookBatchStateMachine` | 上传扩展名/大小/魔数前置校验 |
| 单书切片与入库 | `KnowledgeBaseService.RechunkDocumentAsync`、`KnowledgeBaseSyncWorker.ChunkTextWithSpec`、`CommitDocumentAsync` | 接受并持久化单书 `override_config`；回传向量化结果/降级警告 |
| 单书向量化 | `IModelRouter`、`IEmbeddingBackendAdapter`、`SqliteKnowledgeBaseStore` | 新增单书 `EmbedDocumentAsync`（免重解析直接重算向量） |
| 单书知识图谱 | `GraphBuildPipeline`、`IGraphEntityExtractionStrategy`、`CompiledRuleCache`、`GraphController.GetGraphView(documentId)` | 新增 `SingleDocumentGraphSourceAdapter` + 单书构建接口 |
| 快速验证与搜索 | `KnowledgeBaseSearchService.SearchAsync`（已支持 `documentIds`）、`ReadEvidence`、`GetChunksAsync` | 前端单书工作台聚合面板 |
| 任务进度与取消 | `KnowledgeBaseJobCoordinator`、`JobStateMachine`、`JobCenter` | 细化或区分单书异步长任务（如大 PDF OCR / NER） |

---

## 4. 架构与设计模式分析（按变化点选型）

### 4.1 变化点与设计模式取舍（KISS / YAGNI 原则）

| 变化点 | 推荐模式 | 收益 vs 复杂度评估 | 不推荐的过度设计 |
| --- | --- | --- | --- |
| `Standard` KB 与 `Bookshelf` KB 的操作权限差异（连接器改删、文件改移、删文档是否删盘） | **策略模式**：`IKnowledgeBaseMutationPolicy`（2 个实现：`StandardKbPolicy` / `BookshelfKbPolicy`） | 极低复杂度（~60 行）；将分散在 Controller 与 Service 的 `if (kb.Kind == ...)` 收敛到单一权威入口，防止漏拦。 | 引入 RBAC 规则引擎或表达式策略 DSL |
| `FileSystemController` 阻止绕过书架 API 篡改内部托管目录 | **守卫/装饰器**：`ManagedBookshelfPathGuard`（复用 `SafePathGuard`） | 极低复杂度；无论调用方是否传 `sourcePath`，只要规范化后落入 `{dataRoot}/kbs/*/files/` 一律拦截非白名单操作。 | 修改 OS 文件系统 ACL（跨平台/容器挂载易碎） |
| 图谱构建输入源：全库 vs 单书 | **适配器模式**：`SingleDocumentGraphSourceAdapter : IGraphSourceAdapter` | 极低复杂度（~30 行）；100% 复用 `GraphBuildPipeline` 的并行抽取、规则编译、哈希跳过与单写者 `Channel` 落库。 | 复制一套单书图谱抽取代码 |
| 书籍文件解析格式差异（PDF/EPUB/DOCX/TXT/MD） | **策略 + 路由器（已存在）**：`DocumentExtractorRouter` | 零新增代码，直接复用。 | 另建书架解析工厂 |
| 上传 → 切片 → 向量化 → 图谱 组合编排 | **门面模式（Facade）**：`IBookshelfService`（或挂于薄编排服务） | 保持 Controller 精简，统一管理“先落盘再建档、失败回滚、删书双删”。 | 分布式 Saga / 持久化工作流引擎（如 Elsa/Temporal） |
| 单书多阶段状态反馈（待处理/切片中/已切片/已向量化/已建图/失败） | **派生状态机（轻量）** | 不引入独立后台状态引擎；状态由 DB 事实（`parse_status`, `chunk_count`, `vector_count`, `graph_status`, `last_error`）与内存运行态组合得出。 | 为单书强建多表事件溯源（Event Sourcing） |

### 4.2 C4 组件架构图

```mermaid
flowchart TB
    subgraph Client["前端 (原生 ESM + Vue 3 + Naive UI)"]
        UI_Shelf["Bookshelves.js (书架工作台)"]
        UI_KB["KnowledgeBases.js (标准库视图·展示锁徽章)"]
        UI_Shared["复用: GraphExplorer / Search / Reader / JobCenter"]
    end

    subgraph ApiHost["Host/ReferenceRAG.ApiHost"]
        C_Shelf["BookshelvesController (/api/bookshelves)"]
        C_KB["KnowledgeBasesController (/api/knowledge-bases)"]
        C_FS["FileSystemController (/api/filesystem)"]
        C_Search["KnowledgeBaseSearchController"]
        C_Graph["GraphController"]
    end

    subgraph Business["Business/ReferenceRAG.Business"]
        P_Mut["IKnowledgeBaseMutationPolicy<br/>(StandardKbPolicy / BookshelfKbPolicy)"]
        S_Shelf["BookshelfService (Facade)"]
        S_KB["KnowledgeBaseService"]
        S_Search["KnowledgeBaseSearchService (已支持 documentIds)"]
        G_Pipe["GraphBuildPipeline + SingleDocumentGraphSourceAdapter"]
    end

    subgraph Infra["Infrastructure/ReferenceRAG.Infrastructure"]
        Guard["ManagedBookshelfPathGuard + SafePathGuard"]
        Ext["DocumentExtractorRouter<br/>(PdfPig/Epub/Docx/PlainText/OCR)"]
        Catalog["CatalogStore (data/system/catalog.db)"]
        Store["KnowledgeBaseStorageManager<br/>(data/kbs/{kbId}/kb.db + files/)"]
        Models["IModelRouter / Embedding Adapters"]
    end

    UI_Shelf --> C_Shelf
    UI_Shelf --> C_Search
    UI_Shelf --> C_Graph
    UI_Shelf --> UI_Shared
    UI_KB --> C_KB

    C_Shelf --> S_Shelf
    C_KB --> P_Mut
    C_KB --> S_KB
    C_FS --> Guard
    C_Search --> S_Search
    C_Graph --> G_Pipe

    S_Shelf --> P_Mut
    S_Shelf --> S_KB
    S_Shelf --> G_Pipe
    S_Shelf --> Guard
    S_KB --> Ext
    S_KB --> Catalog
    S_KB --> Store
    S_KB --> Models
    G_Pipe --> Store
```

### 4.3 ER 模型与最小 Schema 变更（均向后兼容）

```mermaid
erDiagram
    KNOWLEDGE_BASES {
        text id PK
        text name
        text description
        int enabled
        text kb_kind "新增: 'Standard' | 'Bookshelf' (默认 Standard)"
        int desired_config_revision
        int effective_config_revision
        text embedding_spec_id FK
        text chunking_spec_id FK
        text created_at
        text updated_at
    }

    CONNECTORS {
        text id PK
        text knowledge_base_id FK
        text kind "Folder"
        text target_path "Bookshelf 固定为 {dataRoot}/kbs/{kbId}/files"
        text path_key
        int is_managed "新增: 0=普通, 1=系统托管不可编辑"
        int enabled
    }

    CHUNKING_SPECS {
        text id PK
        text mode
        text strategy_type
        int max_tokens
        int min_tokens
        int overlap_tokens
        int is_builtin
    }

    EMBEDDING_SPECS {
        text id PK
        text model_name
        int dimension
        int max_tokens
    }

    DOCUMENTS {
        text id PK "kb.db"
        text connector_id
        text source_key "书架内为规范化安全文件名"
        text locator "物理绝对路径"
        text content_hash "SHA-256 去重与变更校验"
        int document_version
        text parse_status
        text chunking_spec_id "新增: 可空, 单书覆写引用"
        text book_config_json "新增: 可空, OCR页范围/内联切片覆写/图谱策略"
        text embedding_status "新增: None|Pending|Ready|Degraded|Failed"
        text graph_status "新增: None|Running|Ready|Failed"
        int file_size_bytes "新增: 便于前端展示"
        text updated_at
    }

    CHUNKS {
        text id PK
        text document_id FK
        int ordinal
        text text
        int token_count
        int enabled
    }

    CHUNK_VECTORS {
        text chunk_id PK
        text document_id FK
        blob vector_blob
        int dimension
    }

    GRAPH_NODES {
        text id PK
        text type
        text title
    }

    KNOWLEDGE_BASES ||--o{ CONNECTORS : owns
    CHUNKING_SPECS ||--o{ KNOWLEDGE_BASES : default_for
    EMBEDDING_SPECS ||--o{ KNOWLEDGE_BASES : binds
    KNOWLEDGE_BASES ||--o{ DOCUMENTS : "1:1 kb.db"
    DOCUMENTS ||--o{ CHUNKS : contains
    CHUNKS ||--o| CHUNK_VECTORS : embeds
    DOCUMENTS ||--o{ GRAPH_NODES : references
```

> [!NOTE]
> 所有新增列均采用 `ALTER TABLE ... ADD COLUMN` 幂等迁移 + 安全默认值（`kb_kind='Standard'`、`is_managed=0`、可空字段为 `NULL`），零破坏现有标准知识库数据。

### 4.4 单书处理状态机

```mermaid
stateDiagram-v2
    [*] --> Uploaded : 上传校验通过<br/>落盘 files/ + 写入 documents 占位
    Uploaded --> Chunking : 快速切片(可选 autoProcess)
    Uploaded --> Deleting : 删除书籍

    Chunking --> Chunked : 解析+切片+过滤成功<br/>(保留/更新 parse_status)
    Chunking --> Failed : ExtractionFailed / IO 异常<br/>(保留旧切片 G-PDF-FAILSAFE-01)
    Chunking --> NoText : ScannedPdfNeedsOcr / Empty / Unsupported

    NoText --> Chunking : 开启 OCR (startPage/maxPages) 重试
    Chunked --> Chunking : 调整单书配置并重新切片
    Chunked --> Embedding : 快速向量化/量化
    Chunked --> Graphing : 快速生成图谱(可独立于向量)

    Embedding --> Vectorized : 全部切片向量写入成功
    Embedding --> VectorDegraded : 模型异常/部分失败<br/>(明确返回 Degraded + 原因, 不静默吞掉)
    VectorDegraded --> Embedding : 重试向量化
    Vectorized --> Chunking : 改配置重切 (需重新向量化)
    Vectorized --> Graphing : 快速生成图谱

    Graphing --> Graphed : 单书 NER + WikiLink 落库
    Graphing --> GraphFailed : 抽取失败(不影响切片与向量)
    GraphFailed --> Graphing : 重试图谱

    Chunked --> Deleting : 删除
    Vectorized --> Deleting : 删除
    VectorDegraded --> Deleting : 删除
    Graphed --> Deleting : 删除
    Failed --> Deleting : 删除
    NoText --> Deleting : 删除
    Deleting --> [*] : 清理 DB + 图谱节点 + 物理文件
```

### 4.5 核心业务时序图（单书上传 → 调参 → 切片 → 向量化 → 图谱 → 快速验证）

```mermaid
sequenceDiagram
    actor U as 用户
    participant UI as Bookshelves.js
    participant API as BookshelvesController
    participant SVC as BookshelfService
    participant Guard as ManagedBookshelfPathGuard
    participant Store as kb.db / files/
    participant Router as IModelRouter
    participant Graph as GraphBuildPipeline

    U->>UI: 上传书籍 PDF/EPUB (可选立即处理)
    UI->>API: POST /api/bookshelves/{id}/books (multipart)
    API->>SVC: UploadBookAsync(kbId, stream, fileName, options)
    SVC->>Guard: 校验扩展名/大小/魔数/文件名/无符号链接
    SVC->>Store: 写入临时文件 → 原子 Move 到 files/{safeName}<br/>(若同名存在则 409)
    SVC->>Store: 登记 documents (parse_status='Uploaded', hash, size)
    SVC-->>UI: 201 Created (bookId, status='Uploaded')

    opt 快速调整单书配置
        U->>UI: 修改切片策略/OCR页范围/图谱策略
        UI->>API: PUT /api/bookshelves/{id}/books/{bookId}/config
        API->>Store: 持久化 chunking_spec_id / book_config_json
    end

    U->>UI: 点击「快速切片」
    UI->>API: POST /api/bookshelves/{id}/books/{bookId}/chunk
    API->>SVC: ChunkBookAsync (读取单书覆写 ?? 书库默认)
    SVC->>Store: 抽取 → 切片 → 噪音过滤 → 原子提交 (vectors=null)
    SVC-->>UI: 200 OK (chunkCount, version, parseStatus)

    U->>UI: 点击「快速向量化」
    UI->>API: POST /api/bookshelves/{id}/books/{bookId}/embed
    API->>Router: AcquireLeaseAsync(kb.EmbeddingSpecId)
    Router-->>SVC: vectors[]
    SVC->>Store: 写入 chunk_vectors + 更新 embedding_status='Ready'
    SVC-->>UI: 200 OK (embeddedCount, status, warning?)

    U->>UI: 点击「快速生成图谱」
    UI->>API: POST /api/bookshelves/{id}/books/{bookId}/graph
    API->>Graph: ExecuteAsync(SingleDocumentGraphSourceAdapter(bookId))
    Graph->>Store: 仅删除并重算该文档自动节点/边 + 重放人工覆写规则
    Graph-->>UI: 200 OK / 202 Job (nodeCount, edgeCount)

    U->>UI: 快速验证 / 搜索内容
    UI->>API: POST /api/knowledge-base-search<br/>{knowledgeBaseIds:[id], documentIds:[bookId], query}
    API-->>UI: 命中切片 + score + channels + citationRef
```

### 4.6 数据流与信任边界（DFD）

```mermaid
flowchart LR
    U["用户浏览器 / API 客户端<br/>(非信任边界)"] -->|"multipart 文件 + 文件名"| V["上传校验闸门<br/>1.大小上限 2.白名单扩展名<br/>3.魔数校验 4.文件名规范化<br/>5.防重名覆盖"]
    V -->|"临时流"| T["{dataRoot}/kbs/{kbId}/files/.staging/{uuid}.tmp"]
    T -->|"原子 Move (SafePathGuard RejectAnyLink)"| F["受控内部书库目录<br/>{dataRoot}/kbs/{kbId}/files/{safeName}"]
    F -->|"只读流"| E["DocumentExtractorRouter<br/>(受超时与内存限制)"]
    E -->|"纯净文本"| C["Chunker + NoiseChunkDetector"]
    C -->|"ChunkData[]"| DB["kb.db<br/>(documents/chunks/fts_chunks_lexical)"]
    C -->|"EmbeddingText[]"| M["IModelRouter<br/>(本地/远程模型租约)"]
    M -->|"float[]"| DB
    DB -->|"单书文本"| G["GraphBuildPipeline<br/>(SingleDocumentGraphSourceAdapter)"]
    G -->|"graph_nodes / graph_edges"| DB
    DB -->|"授权 + documentIds 硬过滤"| Q["检索与证据回读<br/>(CitationRef 摘要校验)"]
```

### 4.7 操作权限判定表（Decision Table）

| 操作 / 接口 | Standard 知识库 | Bookshelf 书架知识库 | 拦截层与 HTTP 状态 |
| --- | --- | --- | --- |
| 修改 KB 名称 / 描述 / 启停 | 允许 | 允许 | `IKnowledgeBaseMutationPolicy` |
| 修改书库级 `ChunkingSpecId` | 允许 | 允许 | 修改后提示或触发全库强制重切 |
| 修改书库级 `EmbeddingSpecId` | 允许（走 `/reindex`） | 允许（走 `/reindex`） | 单书操作在 `/reindex` 期间返回 `409` |
| 新增 / 删除 / 更新 / 重绑 Connector | 允许 | **禁止** | `BookshelfKbPolicy` → `403 Forbidden` |
| `ReconcileAsync` 报告 | 正常纳入 | **默认跳过或标记托管**（不报孤儿/未挂载） | `KnowledgeBaseService.ReconcileAsync` |
| `BookshelvesController` 上传新书 | 不适用 | **允许**（仅允许根内扁平文件，拒子目录/重名覆盖） | 重复名 → `409`，非法类型 → `400` |
| `BookshelvesController` 删除单书 | 不适用 | **允许**（同步删 DB + 图谱节点 + 物理文件） | 作业运行中 → `409` |
| `FileSystemController` `write-text` 写托管目录 | 取决于 `sourcePath` | **绝对禁止** | `ManagedBookshelfPathGuard` → `403` |
| `FileSystemController` `action` (`rename`/`move`/`copy`/`delete`) | 取决于 `sandBoxRoot` | **绝对禁止**（删除仅能走书架 API 保证双删） | `ManagedBookshelfPathGuard` → `403` |
| `FileSystemController` `mkdir` / `upload` 直写托管目录 | 取决于 `sourcePath` | **绝对禁止** | `ManagedBookshelfPathGuard` → `403` |
| `FileSystemController` 只读浏览/下载（受权） | 允许 | 允许（或仅允许经书架下载接口） | 保留只读能力供阅读器复用 |
| 单书覆写 `EmbeddingSpecId` | 不支持 | **禁止**（向量空间一致性约束） | 返回 `400 Bad Request` |
| 单书覆写 `ChunkingSpec` / OCR / 图谱策略 | 可扩展 | **允许** | `documents.chunking_spec_id` / `book_config_json` |
| 删除整个书架（`DELETE /api/knowledge-bases/{id}`） | 允许 | 允许（需二次确认，级联删 `kbs/{id}/`） | 活跃作业时返回 `409` |

---

## 5. 关键契约草案（REST API / JSON Schema）

> [!TIP]
> 以下为建议契约，所有示例均使用占位符，严禁写入真实凭据。鉴权沿用现有 `Authorization: Bearer <API_KEY>` 与 `sources:read` / `sources:write` 作用域。

### 5.1 书架与书籍管理（`BookshelvesController`）

| 方法 | 路径 | 说明 | 关键状态码 |
| --- | --- | --- | --- |
| `GET` | `/api/bookshelves` | 列出所有 `kb_kind='Bookshelf'` 知识库（含书本数、总切片、已向量化数、已建图数聚合摘要） | `200` |
| `POST` | `/api/bookshelves` | 创建书架（自动创建 `{dataRoot}/kbs/{id}/files/` 与 `is_managed=1` 锁定连接器） | `201`, `400` |
| `PUT` | `/api/bookshelves/{id}` | 修改书架名称、描述、默认 `chunkingSpecId`、`embeddingSpecId`（切模型仍建议走 `/reindex`） | `200`, `409` |
| `DELETE` | `/api/bookshelves/{id}` | 删除书架并级联删除 `kb.db` 与 `files/` | `204`, `409` |
| `GET` | `/api/bookshelves/{id}/books` | 分页列出书籍及各阶段状态（`parseStatus`、`chunkCount`、`vectorCount`、`embeddingStatus`、`graphNodeCount`、`graphStatus`、`hasConfigOverride`） | `200`, `404` |
| `POST` | `/api/bookshelves/{id}/books` | 上传单本/批量书籍（`multipart/form-data`，支持 `autoProcess=none\|chunk\|chunk_embed\|full`） | `201`, `400`, `409`, `413` |
| `DELETE` | `/api/bookshelves/{id}/books/{bookId}` | 双删单书（DB + 词法 + 向量 + 图谱节点 + 磁盘文件） | `204`, `404`, `409` |
| `GET` | `/api/bookshelves/{id}/books/{bookId}` | 获取单书详情与有效配置（书库默认 vs 单书覆写） | `200`, `404` |
| `PUT` | `/api/bookshelves/{id}/books/{bookId}/config` | 调整/重置单书配置（传 `null` 字段表示回退继承书库默认） | `200`, `400`, `404` |
| `POST` | `/api/bookshelves/{id}/books/{bookId}/chunk` | 快速切片（可选是否保留现有向量；默认切片变化后标记向量需重建） | `200`, `409` |
| `POST` | `/api/bookshelves/{id}/books/{bookId}/embed` | 快速向量化/量化（只对现有切片编码写入 `chunk_vectors`，不重解析） | `200`/`202`, `400`(纯词法), `409` |
| `POST` | `/api/bookshelves/{id}/books/{bookId}/graph` | 快速生成单书知识图谱（复用 `GraphBuildPipeline` + `SingleDocumentGraphSourceAdapter`） | `200`/`202`, `409` |
| `GET` | `/api/bookshelves/{id}/books/{bookId}/verify` | 快速验证摘要（切片采样、Token 分布、向量覆盖率、图谱实体数、解析诊断） | `200`, `404` |

> 搜索与切片浏览、图谱浏览**直接复用现有端点**，不重复造轮子：
> - 内容搜索：`POST /api/knowledge-base-search`（传 `knowledgeBaseIds: [id]`, `documentIds: [bookId]`）
> - 切片预览：`GET /api/knowledge-bases/{id}/chunks?documentId={bookId}`
> - 图谱查看：`GET /api/graph/view?kbId={id}&documentId={sourceKey}`
> - 证据回读：`POST /api/knowledge-base-search/read`

### 5.2 请求/响应 JSON 示例

```json
// POST /api/bookshelves
{
  "name": "计算机科学精读架",
  "description": "技术专著快速试验",
  "embeddingSpecId": "bge-m3-default",
  "chunkingSpecId": "spec_chunk_default"
}
```

```json
// PUT /api/bookshelves/{id}/books/{bookId}/config
{
  "chunkingSpecId": "spec_chunk_narrative",
  "inlineChunkingOverride": null,
  "enableOcr": false,
  "startPage": null,
  "maxPages": null,
  "graphStrategy": "auto",
  "graphTier": "standard"
}
```

```json
// POST /api/bookshelves/{id}/books/{bookId}/embed  -> Response
{
  "bookId": "doc_0123456789ab",
  "sourceKey": "design-patterns.pdf",
  "totalChunks": 184,
  "embeddedChunks": 184,
  "embeddingSpecId": "bge-m3-default",
  "status": "Ready",
  "durationMs": 4820,
  "warning": null
}
```

---

## 6. 性能、安全、逻辑边界与风险评估

### 6.1 关键逻辑边界与缺陷预防

1. **向量空间一致性边界**：单书绝不允许独立更换 `EmbeddingSpecId`。如果用户想测试“同一本书用 `bge-small` vs `bge-m3` 哪个好”，引导其**创建两个书架并分别上传同一本书**（符合需求“支持创建多个书库，各个书库支持配置和修改切片、模型等设置”）。
2. **切片变更导致旧向量失配**：对单书执行 `chunk` 重新切片后，如果内容或切片 ID 发生变化，必须同步失效该书旧 `chunk_vectors` 与旧影子行，将 `embedding_status` 置为 `Pending`（或提供“切片并向量化”一键选项），防止出现“部分切片有向量、部分无向量”触发 `IncompleteVectorCoverageException`。
3. **图谱节点孤儿与重复清理**：`SingleDocumentGraphSourceAdapter` 重跑单书图谱时，应仅清理 `sourceKey` 关联的自动生成节点/边（**注意共享实体节点不可误删，需按现有 `SqliteGraphStore` 的 `document_entities`/引用计数语义核实**——这是实施 Phase 3 前必须写单元测试确认的细节！）。
4. **双删一致性（DB + 磁盘）**：删除单书时，推荐顺序为：获取单飞锁 → **先**删除 DB 记录（`documents`/`chunks`/`chunk_vectors`/`fts_chunks_lexical`）与文档专属图谱关联（提交事务）→ **再**删除物理文件。若磁盘文件已不存在视作幂等成功；若磁盘删除失败（如 Windows 文件占用），记录告警并返回诊断信息/后台待清理队列，避免出现“磁盘已删但 DB 仍报错”的半残状态。
5. **修复 `TriggerRechunkAsync` 静默跳过缺陷**：在 `KnowledgeBaseSyncWorker.ExecuteSyncAsync` 增加 `bool forceRechunk = false` 参数，由 `KnowledgeBaseJobWorker` 在 `Request.Kind == KnowledgeBaseJobKind.Rechunk` 时传 `true`，跳过 `existingRevisions` 快速剪枝。
6. **受控上传原子性**：先写入 `{dataRoot}/kbs/{kbId}/files/.staging/{guid}.tmp`（排除出 `FolderFileInventory` 扫描，或放到 `kbs/{kbId}/.staging/` 与 `files/` 同级！**放到 `kbs/{kbId}/.staging/` 更干净**），计算 SHA-256 与魔数校验通过后，再 `File.Move` 到 `files/{safeName}` 并写入 `documents`；若 DB 写入失败则回滚删除刚移动的文件。
7. **长文件名前缀与跨平台编码**：统一使用 NFC 规范化文件名；禁止 `..`、`/`、`\`、控制字符、Windows 保留名（`CON/PRN/AUX/NUL/COM1..9/LPT1..9`）及隐藏点文件（如 `.htaccess`、`.env`）。

### 6.2 性能考量
- **大 PDF 上传**：Kestrel 默认请求体限制约 28.6 MiB；书架上传端点显式标注 `[RequestSizeLimit(MaxBookUploadBytes)]`（例如默认 150 MiB，可配置）并使用流式写入 `.staging/`，严禁 `MemoryStream` 全量读入内存。
- **单书快速切片与向量化**：复用 `KnowledgeBaseService` 现有的批编码逻辑，并在编码期间**不要长时间持有 SQLite `_writeGate`**（先读文本 → 模型编码 → 再拿写锁原子提交 `CommitDocumentAsync`）。**现状核实发现**：当前 `RechunkDocumentAsync` 在方法开头第 1146 行即 `AcquireLeaseAsync(..., ReadWrite)`，虽然 `StorageLease` 只是引用计数不锁文件，但仍需确认实际写锁仅在 `CommitDocumentAsync` 内持有。
- **词法索引开销**：纯词法或混合模式单书切片后，仅增量维护该书 `fts_chunks_lexical` 行（不触发全库 `OPTIMIZE`）。
- **单书图谱并发**：复用 `GraphBuildPipeline` 的 `maxDegreeOfParallelism`，对单书传 `1`（或内部按章节并行），避免占用过多 CPU 拖慢并发搜索；若需支持同一书架内同时处理两本书，须检查 `KnowledgeBaseJobCoordinator` 的锁粒度（当前全库单飞），建议首期保持“同书库内写作业单飞、不同书库并行”（复用现有分区调度器，风险最低）。

### 6.3 安全考量
- **越权篡改防御**：`ManagedBookshelfPathGuard` 在 `FileSystemController` 全部写接口（`write-text`, `action`, `mkdir`, `upload`）执行前生效，无论请求是否携带 `sourcePath`/`sandBoxRoot`。
- **路径穿越与符号链接**：上传文件名仅取安全 basename + 拒绝分隔符；校验最终目标时采用 `SafePathGuard.ValidatePathWithinRoot(..., SymlinkGuardMode.RejectAnyLink)`。
- **魔数与文件类型白名单**：允许 `.pdf`, `.epub`, `.docx`, `.txt`, `.md`, `.markdown`, `.csv`, `.rst`, `.html`, `.htm`（可扩展）；复用 `BinaryMagicGuard` 拒绝伪装扩展名的可执行文件。
- **API Key 作用域**：书架内部目录不在 `config.Sources` 内，受限 Key 通过现有 `AllowedKnowledgeBases` 授权访问；`BookshelvesController` 需标注 `[RequireScope("sources:read")]` 与写操作 `[RequireScope("sources:write", "Execute")]` / `Dangerous`。
- **Docker 与桌面端权限**：书架文件在 `{dataRoot}/kbs/{kbId}/files/`，确保容器挂载的 `/app/data` 可读写，不涉及新增宿主机挂载点。

---

## 7. 分期实施计划、可测验收标准与回退方式

### 7.1 分期里程碑

| 阶段 | 目标与交付物 | 预计改动面（最小侵入） | 依赖 / 风险 |
| --- | --- | --- | --- |
| **Phase 1：数据模型、策略守卫与书架 CRUD + 上传双删** | ① `catalog.db` 幂等新增 `kb_kind`、`is_managed`；<br>② `IKnowledgeBaseMutationPolicy` + `ManagedBookshelfPathGuard`；<br>③ `BookshelvesController`（创建/列表/配置/删除书架，上传/删除单书）；<br>④ `ReconcileAsync` 排除托管目录误报；<br>⑤ 修复 `KnowledgeBaseSyncWorker` `forceRechunk` 缺陷。 | `KnowledgeBaseModels.cs`、`CatalogStore.cs`、`KnowledgeBaseService.cs`、`FileSystemController.cs`、`KnowledgeBasesController.cs`、新增 `BookshelvesController.cs`、`KnowledgeBaseSyncWorker.cs` | 低风险；需确认 V2/V3/V4 |
| **Phase 2：单书配置覆写、快速切片与独立向量化** | ① `kb.db` `documents` 表幂等新增 `chunking_spec_id`、`book_config_json`、`embedding_status`、`graph_status`、`file_size_bytes`；<br>② `PUT .../config`、`POST .../chunk`、`POST .../embed`；<br>③ 切片后返回真实向量状态（不再静默吞异常）；<br>④ `GET .../verify` 快速验证接口。 | `SqliteKnowledgeBaseStore.cs`、`KnowledgeBaseService.cs`、`BookshelfService.cs` | 低~中风险；需验证旧库升级零破坏 |
| **Phase 3：单书知识图谱构建** | ① 新增 `SingleDocumentGraphSourceAdapter : IGraphSourceAdapter`；<br>② `POST .../graph` 复用 `GraphBuildPipeline` + `CompiledRuleCache`；<br>③ 核实并单测“单书重跑不误删共享实体节点”。 | `GraphBuildPipeline.cs`、`SqliteKnowledgeBaseStore.cs`（如需按 doc 清理边/实体引用）、`BookshelfService.cs` | 中风险；关键是共享实体引用计数语义 |
| **Phase 4：前端快速书架工作台** | ① 新增 `/bookshelves` 路由与 `Bookshelves.js`（左侧书架列表 + 配置弹窗，中间书籍列表 + 拖拽上传，右侧单书抽屉：配置/切片/向量化/图谱/验证/单书搜索）；<br>② 复用 `GraphExplorer`、切片查看器、`JobCenter`；<br>③ `KnowledgeBases.js` 对托管库展示“书架·锁定”徽章并禁用连接器编辑按钮。 | `wwwroot/app/views/Bookshelves.js`、`router/index.js`、`layouts/MainLayout.js`、`api/index.js`、`KnowledgeBases.js` | 低风险；须过 `check.mjs` 与 `node --test` |
| **Phase 5（可选）：体验增强与 MCP** | 大书批量上传队列、单书与全库对比基准、可选 MCP 工具或书架模板、若确需压缩量化则评估 SQ8/FP16 存储。 | 视 Phase 1~4 实测反馈决定 | 按需推进（YAGNI） |

### 7.2 可测验收标准（Acceptance Criteria）

| 编号 | 验收场景 | 可观测通过标准 |
| --- | --- | --- |
| **AC-1** | 创建多个书架并独立配置 | 可创建 ≥2 个书架（如一个 `PureLexical`，一个 `Hybrid` + 不同 `ChunkingSpec`）；`catalog.db` 中 `kb_kind='Bookshelf'`，对应 `connectors.is_managed=1`，物理目录 `{dataRoot}/kbs/{id}/files/` 自动存在。 |
| **AC-2** | 严格禁止文件调整与源修改 | ① 调 `PUT/DELETE/POST /api/knowledge-bases/{id}/connectors*` 返回 `403`；<br>② 调 `POST /api/filesystem/write-text` 或 `action`（`rename`/`move`/`copy`/`delete`）指向 `{dataRoot}/kbs/{id}/files/*`（**即使不传 `sourcePath`**）返回 `403`；<br>③ `ReconcileAsync` 报告不将托管书架连接器误判为孤儿或未挂载问题。 |
| **AC-3** | 上传安全校验与防覆盖 | 上传 `.pdf/.epub/.docx/.md/.txt` 成功落盘并登记；上传同名文件返回 `409`；上传 `../evil.md` 或伪装 `.exe` 为 `.pdf` 返回 `400`；超限文件返回 `413`。 |
| **AC-4** | 双删一致性 | 删除单书后：`documents`/`chunks`/`chunk_vectors`/`fts_chunks_lexical` 中该书记录数为 `0`，物理文件已移除，不影响同书架其它书籍及共享图谱实体。 |
| **AC-5** | 单书调参与切片/向量化闭环 | 单书覆写 `chunkingSpecId` 后切片数按新规格变化，且**不改变**同书架其它书籍配置；`embed` 后 `embedding_status='Ready'` 且 `chunk_vectors` 覆盖率 100%；模拟模型异常时明确返回 `Degraded` 与原因，不静默报成功。 |
| **AC-6** | 全库重切修复验证 | 修改书库 `ChunkingSpecId` 并触发全库重切后，未改动磁盘时间的旧文件实际被重新切片，`document_version` 递增。 |
| **AC-7** | 单书图谱隔离 | 对书籍 A 触发 `POST .../graph` 后，`GET /api/graph/view?kbId={id}&documentId={bookA}` 返回实体与关系，书籍 B 的图谱与切片不受影响。 |
| **AC-8** | 单书快速验证与严格范围搜索 | `POST /api/knowledge-base-search` 传 `knowledgeBaseIds=[id], documentIds=[bookA]` 时，返回结果中属于非 `bookA` 的命中数严格为 `0`（含词法、向量、混合与降级路径）。 |
| **AC-9** | 单书禁止切换 Embedding 模型 | 在 `PUT .../config` 中尝试传入不同 `embeddingSpecId`（若允许字段或透传）返回 `400`，确保同库向量维度唯一。 |
| **AC-10** | 前端与门禁 | `node Business/ReferenceRAG.Business/wwwroot/check.mjs`、`node --test Business/ReferenceRAG.Business/wwwroot/tests/*.test.mjs` 及新增后端单元/集成测试全部通过。 |

### 7.3 回退方式（Rollback Strategy）

1. **Schema 回退兼容**：所有 DDL 均为**纯新增列**（含默认值或可空），不删改现有列；回退旧版本二进制时，旧代码忽略未知列仍可正常读取标准知识库。
2. **功能开关降级**：可通过配置项（如 `Bookshelf:Enabled = false`）关闭 `/api/bookshelves` 写入入口及前端菜单，无需迁移数据。
3. **单书异常回退**：上传失败自动清理 `.staging/` 临时文件；切片失败遵循 `G-PDF-FAILSAFE-01` 保留旧版本切片；向量化失败不破坏已生成的切片与词法检索。
4. **物理清理回退**：如需彻底废弃某测试书架，直接调用 `DELETE /api/knowledge-bases/{id}` 即可一键回收 `{dataRoot}/kbs/{id}/` 全部数据（不影响其它知识库）。

---

## 8. 风险清单与缓解措施

| 风险 | 概率 | 影响 | 缓解措施 |
| --- | --- | --- | --- |
| `FileSystemController` 遗漏某个路径写接口导致书架文件被篡改 | 中 | 高 | 集中封装 `ManagedBookshelfPathGuard`，并在集成测试中覆盖 `write-text`/`action`/`mkdir`/`upload` 全接口无 `sourcePath` 攻击用例。 |
| 单书重跑图谱误删被其他书籍引用的共享实体节点 | 中 | 高 | Phase 3 动手前先核查 `SqliteGraphStore` 删除与引用计数逻辑，编写双书共享实体回归测试。 |
| 大体积 PDF 上传阻塞内存或超时 | 中 | 中 | 使用流式落盘 `.staging/` + `[RequestSizeLimit]` + `autoProcess=none`（上传与耗时解析解耦）。 |
| 单书 `rechunk` 改变切片后忘记失效旧向量导致检索报错 | 高 | 中 | 在 `ChunkBookAsync` 原子提交时默认清理该书旧 `chunk_vectors` 并置 `embedding_status='Pending'`。 |
| 需求中“量化”实际指 INT8/FP16 向量压缩 | 低~中 | 中 | 实施前与需求方确认 V1；若确需压缩量化，单独开 Phase 5 评估存储放大与 `System.Numerics.Tensors` 评分精度损失。 |

---

## 9. 实施状态与验收记录

> 截至 2026-12-20，需求方已确认：①“量化”指 **向量化/嵌入（Embedding）**（不实施 INT8/FP16 压缩）；② 同名文件默认 `prompt` 提示用户选择；③ 单文件上传上限默认 **200 MiB**（可配置）；④ `/knowledge-bases` 保留显示托管库并加“书架·锁定”徽章；⑤ MCP 采用精简内聚版（8 工具）与独立 `bookshelves` 权限模块。

| 范围 | 状态 | 说明 |
| --- | --- | --- |
| Phase 1：模型、守卫、CRUD 与上传双删 | 已完成 | `kb_kind`/`is_managed`、`IKnowledgeBaseMutationPolicy`、`ManagedBookshelfPathGuard`、`BookshelvesController`、`FileSystemController` 拦截、`forceRechunk` 修复 |
| Phase 2：单书配置覆写、切片、向量化与验证 | 已完成 | 单书 `chunkingSpecId`/内联参数/OCR/图谱策略覆写、禁止单书切换 Embedding 模型、显式错误状态上报、`GET /verify` |
| Phase 3：单书知识图谱构建 | 已完成 | `SingleDocumentGraphSourceAdapter` 复用 `GraphBuildPipeline` + `CompiledRuleCache` |
| Phase 4：前端快速书架工作台 | 已完成 | `/bookshelves` + `Bookshelves.js`、`KnowledgeBases.js` 锁定徽章、`SpaRoutes.cs` 统一白名单 |
| REST + MCP + 独立权限模块 | 已完成 | `bookshelves:read/write/delete`；8 个 MCP 工具（`bookshelf_list` / `bookshelf_manage` / `bookshelf_list_books` / `bookshelf_add_book` / `bookshelf_delete_book` / `bookshelf_update_book_config` / `bookshelf_process_book` / `bookshelf_verify_book`） |
| 降级开关与 Phase 5 增强 | 已完成 | `Bookshelf:Enabled` 总开关（关闭后只读保留、写入返回 `503`/`service_unavailable`）；4 套内置书架模板（`GET /api/bookshelves/templates` + `templateId`）；批量多文件上传队列（含进度与冲突逐项处理）；`POST /api/bookshelves/{id}/books/{bookId}/compare` 单书 vs 全书架检索对比基准；INT8/FP16 压缩按确认决策延后（YAGNI） |
| `referencerag-dev` 真机验收 | 已通过 | REST 全链路 44/44、硅基流动向量/混合检索与根因修复 13/13、MCP 全流程 34/34、已授权服务端目录真实样本 `localPath` 正向导入 12/12 |
| `reference-rag` 生产部署 | 已上线 (`1.0.51.159`) | 原子切换健康运行，镜像内含完整 `wwwroot/` 与 `.br`/`.gz` 资源；带鉴权 REST/MCP 验收待提供有效生产 `auth.db` 测试 Key 后补跑（未绕过鉴权）。注：上述 `Bookshelf:Enabled` / 模板 / 批量队列 / `compare` 增强完成本地单测与门禁后可按需二次发版 |
