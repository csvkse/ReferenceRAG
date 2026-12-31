# ReferenceRAG 旧单库与全仓历史兼容逻辑清零及 v2 单轨架构收敛方案

> **文档状态**：可行性调研与架构设计（只读源码核查，未修改业务代码）
> **适用范围**：ReferenceRAG 全仓（`Infrastructure` / `Business` / `Host` / `wwwroot` / `tests`）
> **核心原则**：未发布项目零兼容包袱（Zero Legacy Burden）、单一事实源（Single Source of Truth, SSOT）、KISS / YAGNI

---

## 0. 执行摘要与可行性结论

### 0.1 可行性结论
**高度可行，建议立即分期执行彻底清零。**

经对仓库真实源码只读核查，ReferenceRAG 当前处于**典型的“v1 旧单库 + v2 每库独立隔离架构”双轨并存态**：
1. **数据与写入已经割裂**：v2 架构以 `data/system/catalog.db`（`CatalogStore`）+ `data/kbs/{kbId}/kb.db`（`SqliteKnowledgeBaseStore` + `InMemoryTensorProjectionPool`）为权威底座；然而 `StorageExtensions.cs` 仍在启动时创建并挂载旧单库 `vectors.db`（`SqliteVectorStore`）、`bm25.db`（`Fts5BM25Store`）、`graph.db`（`SqliteGraphStore`）与 `LexicalIndexCoordinator`，且 `BusinessComposition.cs` 仍在后台运行 4 个旧索引宿主服务（`IndexService`、`AutoIndexService`、`StartupSyncService`、`OrphanCleanupService`）。
2. **代码冗余与依赖包袱沉重**：仅 13 个核心旧文件就占 **9,228 行**代码（实测 `wc -l`），且为了支持旧 `SqliteVectorStore`，全仓被迫携带预览版 NuGet 包 `Microsoft.SemanticKernel.Connectors.SqliteVec` (`1.74.0-preview`) 与跨平台原生动态库 `vec0.dll` / `vec0.so` / `vec0.dylib`；而 v2 `SqliteKnowledgeBaseStore` **完全不使用 `sqlite-vec`**，改用 .NET 10 `System.Numerics.Tensors.TensorPrimitives` 内存连续投影池完成硬件级 SIMD 向量扫描。
3. **收敛阻力极低**：全仓剩余 `ISearchService` 调用方仅 **4 处**（`MafChatService`、`QueryTestService`、`AIQueryController`、`RagWebHostExtensions.InitializeSearchAsync` 空操作），且 `MafChatService` 与 MCP 检索工具已全面接入 `IKnowledgeBaseSearchService`。

### 0.2 推荐方案
采用 **“v2 单轨彻底收敛（Zero-Legacy Consolidation）”** 方案：
- **彻底删除**旧单库存储（`vectors.db` / `bm25.db` / `graph.db`、`SqliteVectorStore`、`JsonVectorStore`、`SharedSqliteConnection`、`SqliteGraphStore`、`FileIndexPipeline`、`IndexService`、`AutoIndexService`、`StartupSyncService`、`OrphanCleanupService`、`SearchService`、`LegacySourceMigrator`、`IndexController`、`BM25IndexController`），卸载 `Microsoft.SemanticKernel.Connectors.SqliteVec`。
- **清零配置双轨别名**：移除 `ObsidianRagConfig` 中 `EmbeddingConfig` / `RerankConfig` / `ChatModelConfig` 的历史扁平属性（`UseCuda`/`CudaDeviceId`/`CudaLibraryPath`/`Mode`/`ModelPath`/`ApiBaseUrl`/`ApiKey`）与重复节（`Chat.SystemOne`、`Service.DiagKey`、`Sources`），收敛为 `ActiveModelUrn` + `ActiveBackend` + 强类型后端 Profile；用 SQLite `PRAGMA user_version` 替代散落 20+ 处的 `try { ALTER TABLE } catch` 探测。
- **保留外部标准协议边界**：严格保留 OpenAI 兼容端点（`/v1/*`）、MCP SSE 协议（`/api/mcp` + `McpInputAdapters`）、桌面端 IPC 桥接（`InfiniFrame`）与 LWT 插件前缀路由（`/plugins/<name>/`）。
- **引入静态与架构门禁**：通过 xUnit 架构测试 + `wwwroot/check.mjs` 静态检查，防止旧符号与兼容垫片回流。

### 0.3 成立条件与决策依据
| 维度 | 成立条件 / 决策依据 | 事实/推断标记 |
| --- | --- | --- |
| **零包袱前提** | 项目尚未对外正式发布，无需承接历史 `vectors.db` 或旧 `appsettings.json` 扁平字段的永久向后兼容。 | 任务约束（事实） |
| **存储替代成熟度** | `SqliteKnowledgeBaseStore` 已完整实现 `IKnowledgeBaseStore` + `IGraphStore` + FTS5 词法索引 + `chunk_vectors` + `InMemoryTensorProjectionPool` SIMD 检索。 | 源码核实（事实） |
| **迁移收口成本** | `ISearchService` 仅剩 4 个调用方；前端 `Search.js` / `Dashboard.js` / `BM25Index.js` / `VectorManager.js` 可直接切换至 `/api/knowledge-bases/*` 与 `/api/knowledge-base-search`。 | 源码核实（事实） |
| **包体积与稳定性收益** | 移除 `SqliteVec` 预览包与 `vec0.*` 原生库可消除跨平台原生库加载失败风险；停用 4 个旧后台服务可消除启动期锁竞争与显存/磁盘抖动。 | 架构推导（推断） |

---

## 1. 旧单库（`vectors.db` / `SqliteVectorStore`）全量盘点与双轨割裂分析

### 1.1 旧单库核心资产清单（实测源码与行数）

| 组件 / 文件路径 | 行数 | 关键行号与职责 | 与 v2 的重叠/冲突 |
| --- | ---: | --- | --- |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteVectorStore.cs` | 2,299 | L21 实现 `IVectorStore, IDocumentStore`；L78-165 加载 `vec0.dll/so/dylib`；L409-411 创建 `vec_*` 虚拟表 | 与 `SqliteKnowledgeBaseStore`（`kb.db`）完全重叠；是 `Microsoft.SemanticKernel.Connectors.SqliteVec` 唯一消费者 |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/Database/JsonVectorStore.cs` | 615 | L11 开发测试用 JSON 向量存储，实现 `IVectorStore, IDocumentStore` | 生产完全未注册，仅历史遗留死代码 |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SharedSqliteConnection.cs` | 43 | L13 供旧单库 `SqliteVectorStore`/`Fts5BM25Store`/`SqliteGraphStore` 共享连接与全局串行锁 | v2 每库独立 `kb.db` + `KnowledgeBaseStorageManager` 租约池，不再需要全局单连接锁 |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs` | 1,007 | L25 独立 `graph.db` 图谱存储 | v2 `SqliteKnowledgeBaseStore` 已原生实现 `IGraphStore`（L25 `SqliteKnowledgeBaseStore : IKnowledgeBaseStore, IGraphStore`） |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/Database/Extensions/StorageExtensions.cs` | 136 | L22-74 注册 `vectors.db`、`bm25.db`、`graph.db`、`LexicalIndexCoordinator`；L95-100 `FileReaderService` 注入 `IVectorStore` | 启动即创建空/过期旧库文件并运行 `LexicalIndexCoordinator.RecoverAsync()` |
| `Business/ReferenceRAG.Business/Features/Indexing/Services/FileIndexPipeline.cs` | 787 | L16-77 依赖 `IVectorStore` + `IBM25Store`；L112-164 写入旧 `vectors.db`；L372 检查 `vectors.db` | 与 v2 `KnowledgeBaseSyncWorker` + `KnowledgeBaseJobWorker` 双轨重复索引 |
| `Business/ReferenceRAG.Business/Features/Indexing/Services/IndexService.cs` | 506 | L30 依赖 `IFileIndexPipeline`；L120 检查 `vectors.db` 过期向量 | 与 v2 `KnowledgeBaseJobCoordinator` + `KnowledgeBaseJobQueue` 作业系统割裂 |
| `Business/ReferenceRAG.Business/Features/Indexing/Services/AutoIndexService.cs` | 356 | L18-88 监听 `config.Sources` 并通过 `FileIndexPipeline` 写入旧库 | 与 v2 `Connector` 扫描调度（`DurableScheduling` + `KnowledgeBaseSyncWorker`）并发抢占文件句柄与模型显存 |
| `Business/ReferenceRAG.Business/Features/Indexing/Services/StartupSyncService.cs` | 682 | L14-120 启动时扫描 `config.Sources` 与 `_vectorStore` 同步 | 与 v2 `JobRecoveryService` + `ReconciliationJob` 重复启动扫描 |
| `Business/ReferenceRAG.Business/Features/Indexing/Services/OrphanCleanupService.cs` | 97 | 后台清理旧 `vectors.db` 孤儿记录 | 旧库移除后无存在意义 |
| `Business/ReferenceRAG.Business/Features/Search/Services/SearchService.cs` | 1,716 | L30 `_vectorStore` + L46 `_kbSearchService` 双轨混杂；L133/921/1169/1341/1409/1550/1646 仍直连 `_vectorStore` | 与 `KnowledgeBaseSearchService` 严重重叠；词法路径先查 KB 再回落旧 `LexicalIndexCoordinator` 与 `bm25.db`（L864-960） |
| `Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/LegacySourceMigrator.cs` | 56 | L16-55 启动期将 `config.Sources` 一次性迁入 `catalog.db` `connectors` 表 | 未发布项目无需启动期自动迁移壳 |
| `Host/ReferenceRAG.ApiHost/Controllers/IndexController.cs` | 480 | L20-140 `/api/index/*` 直读 `_vectorStore` 统计与清理旧模型向量 | `Dashboard.js` / `VectorManager.js` / `KnowledgeBases.js` 仍调用，导致计数与 v2 漂移 |
| `Host/ReferenceRAG.ApiHost/Controllers/BM25IndexController.cs` | 584 | L24-29 同时注入旧 `_bm25Store`/`_vectorStore` 与 v2 `_kbStorageManager`；L177/244/289/480 `LegacyIndexUnavailable()` | 仅需由 `KnowledgeBasesController` 的 `/{id}/lexical-index/*` 统一承接 |
| **合计（仅核心 13 文件，不含策略/适配器/测试）** | **9,228+** | （另含 `Fts5BM25Store`、`LexicalIndexCoordinator`、`HybridSearchService`、`SqliteIndexStorageAdapter` 等辅助类） | — |

### 1.2 旧单库与 v2 `kb.db` 架构的四大割裂症结
1. **后台服务双跑与资源竞争**：`BusinessComposition.cs`（L31-35）同时托管 `IndexService`、`AutoIndexService`、`StartupSyncService`、`OrphanCleanupService`，而 `KnowledgeBaseBusinessExtensions.cs`（L18-40）托管 `JobRecoveryService`、`KnowledgeBaseJobWorker`、`ReconciliationJob`、`LexicalIndexBackfillWorker`、`EntityExtractionBackfillWorker`。两者共享同一物理目录与 GPU/CPU 推理算力，极易诱发文件锁冲突与显存抖动。
2. **数据口径静默漂移**：`IKnowledgeBaseService.cs`（L104）、`SourcesController.cs`（L89-93）、`RagSearchTools.cs`（L21）与 `IndexStatusTools.cs`（L48-49）均明确注释：**旧单库 `vectors.db` 在物理隔离架构下已不再接收新写入**。但 `IndexController.GetSummary()`（L85-115）仍直读 `_vectorStore`，导致仪表盘与模型页展示过期快照。
3. **检索路径分裂与隐式回落**：`SearchService.SearchLexicalAsync`（L864-960）先调用 `SearchKnowledgeBasesAsync`（v2），若 0 命中则静默回落旧 `LexicalIndexCoordinator` 与原生 `Fts5BM25Store + _vectorStore`；而向量/混合路径（L1341、L1646）仍直接走旧 `_vectorStore.SearchAsync`。
4. **预览版原生依赖拖累发布**：`Directory.Packages.props`（L46）与 `ReferenceRAG.Infrastructure.csproj`（L24）仅因 `SqliteVectorStore` 而引入 `Microsoft.SemanticKernel.Connectors.SqliteVec` (`1.74.0-preview`)。移除后可彻底摆脱 `vec0.dll/so/dylib` 原生二进制部署问题。

### 1.3 彻底移除旧单库的剩余依赖盘点（全部可低成本解耦）
1. **`ISearchService` 仅剩 4 个调用方**（`git grep ISearchService` 实测）：
   - `Business/ReferenceRAG.Business/Features/Chat/Services/MafChatService.cs`（L796、L882、L970、L1889）：该类 L748/L937 已接入 `IKnowledgeBaseSearchService`，且 L1097/L1387 仅检查旧 `vectors.db` 过期状态，直接切换至 `IKnowledgeBaseSearchService` 即可。
   - `Business/ReferenceRAG.Business/Features/Search/Services/QueryTestService.cs`（L51、L56）：语义检索评测集运行器，改为调用 `IKnowledgeBaseSearchService`。
   - `Host/ReferenceRAG.ApiHost/Controllers/AIQueryController.cs`（L140、L158、L184）：前端 `Search.js` 切换至 `/api/knowledge-base-search` 后可直接下线该控制器。
   - `Host/ReferenceRAG.ApiHost/Extensions/RagWebHostExtensions.cs`（L214-226）：`InitializeSearchAsync()` 调用 `ISearchService.InitializeAsync()`，而 `SearchService.InitializeAsync()`（L110-114）已是纯 `Task.CompletedTask` 空操作，可直接删除。
2. **`FileReaderService.cs`**（L24-31）：构造注入 `IVectorStore?` 仅用于历史元数据辅助查询，可移除参数或改为按需读取 `IKnowledgeBaseStorageManager`。
3. **MCP 工具回落分支**：`IndexStatusTools.cs`（L97-136、L186-225）与 `GraphSearchTools.cs`（L240、L749）在 v2 服务不可用时回落 `IVectorStore`/`IBM25Store`/`IGraphStore`，直接删除回落分支即可。
4. **`GraphController.cs`**（L28-33、L184-914）：移除 `_graphStore`（旧 `graph.db`）、`_vectorStore` 及 `LegacyGraphUnavailable()`，统一通过 `IKnowledgeBaseStorageManager` 访问 per-KB `SqliteKnowledgeBaseStore.GraphStore`。

---

## 2. 全仓历史兼容逻辑盘点与分级清零清单

按未发布项目零兼容原则，将全仓历史兼容逻辑分为三级：
- **Tier 1（可直接删除）**：无真实业务价值、已有 v2 替代或纯死代码/空壳。
- **Tier 2（需先收敛再删）**：仍有少量内部调用方（前端/Chat/评测），需先切换调用方再删除旧契约。
- **Tier 3（必须保留的外部协议边界）**：面向外部客户端、AI Agent 或宿主平台的标准协议契约。

### 2.1 配置字段与迁移兼容（`ObsidianRagConfig.cs` / `ConfigMigrationRunner.cs`）

| 分类 | 位置（文件:行号） | 现状问题 | 清理动作 |
| --- | --- | --- | --- |
| **Tier 1** | `ObsidianRagConfig.cs:395-417`, `885-907` | `EmbeddingConfig` 与 `RerankConfig` 保留 `[Obsolete]` 的 `UseCuda` / `CudaDeviceId` / `CudaLibraryPath` | 彻底删除；硬件加速统一使用各 Profile 下的 `Acceleration` (`HardwareAccelerationConfig`) |
| **Tier 2** | `ObsidianRagConfig.cs:349-496`, `831-948` | `EmbeddingConfig` / `RerankConfig` 保留 10+ 个未标注 `[JsonIgnore]` 的扁平代理属性（`ModelPath`/`ModelName`/`Mode`/`ApiBaseUrl`/`ApiKey`/`ApiDimension`/`ApiMaxInputTokens`/`CurrentModel`），JSON 序列化时与 `LocalOnnx`/`LocalGguf`/`OpenAiApi` 同时落盘，反序列化顺序会导致互相覆盖 | 全部内部读点收敛到 `ActiveModelUrn` + `ActiveBackend` + 对应强类型 Profile 后删除全部扁平属性 |
| **Tier 2** | `ObsidianRagConfig.cs:1192-1226` | `ChatModelConfig` 保留 `[JsonIgnore]` 扁平代理 `Endpoint`/`ApiKey`/`Model`；且 L1157 `ChatModelConfig.SystemOne` 与 L116 顶层 `ObsidianRagConfig.SystemOne` 重复 | 统一使用 `Chat.OpenAiApi` 与顶层 `ObsidianRagConfig.SystemOne`，删除重复节与代理属性 |
| **Tier 1** | `ObsidianRagConfig.cs:759-767` | `ServiceConfig.DiagKey` / `DiagRoutePrefix` 与 L773-786 `DiagnosticsConfig` 重复 | 删除 `ServiceConfig` 冗余诊断字段，统一走 `Diagnostics` |
| **Tier 2** | `ObsidianRagConfig.cs:24`, `626`, `631`, `1029` | 旧 `Sources` 列表、`Search.DefaultSources`、`Search.BM25Provider`、`Indexing.ContextWindowSize`（与 `Search.ContextWindow` 重复） | 来源管理统一收敛为 `catalog.db` `connectors` 表后删除 `config.Sources` 及冗余字段 |
| **Tier 1** | `ConfigMigrationRunner.cs:18` | `_migrations = []` 空数组壳，却在每次启动解析 `appsettings.json` | 删除空迁移运行器及 `SchemaVersion` 历史迁移壳（保留纯配置校验即可） |
| **Tier 1** | `RagWebHostExtensions.cs:196-206`, `LegacySourceMigrator.cs` | 启动期调用 `LegacySourceMigrator.MigrateLegacySourcesAsync` 迁移 `config.Sources` 到 `catalog.db` | 移除启动迁移调用与 `LegacySourceMigrator.cs`、`CatalogStore` 中的 `connector_migrations` 表 |

### 2.2 REST API 路由与 DTO 别名

| 分类 | 位置（文件:行号） | 现状问题 | 清理动作 |
| --- | --- | --- | --- |
| **Tier 2** | `IndexController.cs:15-480`（`/api/index/*`） | 直读旧 `vectors.db` 统计与清理旧模型向量，与 `/api/knowledge-bases/*` 统计割裂 | 将 `Dashboard.js` / `VectorManager.js` / `KnowledgeBases.js` 迁移到 KB 汇总接口后彻底删除 `IndexController` |
| **Tier 2** | `BM25IndexController.cs:20-584`（`/api/BM25Index/*`） | 已标注 `[ApiExplorerSettings(IgnoreApi = true)]`，混杂旧 `bm25.db` 与 `LegacyIndexUnavailable()` | 将 `BM25Index.js` 迁移至 `KnowledgeBasesController` 的 `/{id}/lexical-index/*` 后删除 `BM25IndexController` |
| **Tier 2** | `AIQueryController.cs:136-410`（`/api/ai/query`, `/api/ai/drill-down`, `/api/ai/status`） | 旧检索入口，依赖 `ISearchService` + `IVectorStore` + `IBM25Store` | 将 `Search.js` 迁移至统一 `/api/knowledge-base-search` + `read-evidence` 后删除 `AIQueryController` |
| **Tier 1** | `SettingsController.cs:175`（`GET /api/Settings/cuda-availability`） | 旧 CUDA 单点探测路由，已被 `GET /api/Settings/hardware-acceleration/status` 替代 | 删除路由及前端 `settingsApi.getCudaAvailability` |
| **Tier 1** | `KnowledgeBasesController.cs:472-475`（`?includeLegacy=false`） | `chunking-specs` 列表的 `includeLegacy` 与 `isLegacySnapshot` 兼容参数 | 清除旧分块快照兼容参数与过滤逻辑 |
| **Tier 2** | `KnowledgeBaseSearchContracts.cs:155-171`, `KnowledgeBaseSearchService.cs:105-114` | `CrossKnowledgeBaseSearchRequest` / `CrossKnowledgeBaseSearchResponse` 隐式类型转换与兼容重载 | 将 `OpenAIChatController.cs:147` 等调用方改为直接构造 `KnowledgeBaseSearchRequest` 后删除旧 DTO 与隐式转换 |

### 2.3 MCP 工具别名与旧库回落

| 分类 | 位置（文件:行号） | 现状问题 | 清理动作 |
| --- | --- | --- | --- |
| **Tier 2** | `RagSearchTools.cs:51-89` | `LexicalSearch` / `SemanticSearch` / `HybridSearch` 三个旧检索工具仅是 `KnowledgeSearch(mode=...)` 的薄别名，注释已推荐统一入口 | 收敛为单一 `knowledge_search`（+ `read_evidence` / `drill_down` / `rerank`），减少 LLM 工具选择幻觉与 Token 消耗 |
| **Tier 1** | `IndexStatusTools.cs:97-136`, `186-225` | `GetIndexStatus` / `GetDocumentInfo` 在缺少 `kbService` 时回落 `IVectorStore` + `IBM25Store` | 删除旧库回落分支，强制要求 `IKnowledgeBaseService` 与 `knowledgeBaseId` |
| **Tier 1** | `GraphSearchTools.cs:240`, `749` | `IGraphStore`（旧 `graph.db`）回落分支 | 删除旧 `graph.db` 回落，统一走 `IKnowledgeBaseStorageManager` |
| **Tier 3** | `McpInputAdapters.cs:27-120` | 统一收敛外部 Agent 传入的 `knowledgeBaseIds`（JSON 数组/逗号分隔/空数组）与参数上下界校验 | **保留**：属于面向异构 MCP 客户端的外部协议容错边界，非内部历史债 |

### 2.4 SQLite Schema 版本与存储内部兼容

| 分类 | 位置（文件:行号） | 现状问题 | 清理动作 |
| --- | --- | --- | --- |
| **Tier 1** | `SqliteKnowledgeBaseStore.cs:223-360`、`CatalogStore.cs:183-245` | 每次 `InitializeAsync` 执行 20+ 条 `try { ALTER TABLE ... ADD COLUMN } catch (SqliteException)` 探测 | 合并为规范 `CREATE TABLE IF NOT EXISTS` 终态 DDL + `PRAGMA user_version = 1` 显式版本检查（启动 0 异常开销） |
| **Tier 1** | `SqliteKnowledgeBaseStore.cs:4690` | 注释“已停写冗余 `fts_chunks`，仅保留清理以兼容旧库” | 彻底移除 `fts_chunks` 清理代码与虚拟表定义，统一使用现行词法倒排表 |
| **Tier 1** | `SqliteKnowledgeBaseStore.cs:2902-2904`、`627` | 旧 `float[]` 原始字节解码兼容路径与升级兼容快路径 | 统一单一二进制向量编解码格式（含显式版本号头或固定 `MemoryMarshal.Cast<byte, float>`） |
| **Tier 1** | `OcrService.cs:71`, `520` | `LegacyEngineAdapterBridge`（桥接旧 `IOcrInferenceEngine` 到 `IOcrEngineAdapter`） | 所有 OCR 引擎直接实现 `IOcrEngineAdapter` 后删除桥接类 |

### 2.5 前端旧接口与双轨 UI 兼容（`Business/ReferenceRAG.Business/wwwroot/`）

| 分类 | 位置（文件:行号） | 现状问题 | 清理动作 |
| --- | --- | --- | --- |
| **Tier 2** | `wwwroot/app/api/index.js:62-64`, `96-113`, `284`, `442` | 仍导出 `aiQueryApi`、`indexApi`、`bm25IndexApi`、`settingsApi.getCudaAvailability`、`includeLegacy` | 随对应视图迁移后删除 |
| **Tier 2** | `wwwroot/app/views/Search.js:335`, `389` | 同时导入 `aiQueryApi` 与 `knowledgeBaseSearchApi`，检索仍调用旧 `/api/ai/query` 与 `/api/ai/drill-down` | 统一改为调用 `knowledgeBaseSearchApi`，移除双轨状态映射 |
| **Tier 2** | `wwwroot/app/views/Dashboard.js:108`, `VectorManager.js:64-87`, `KnowledgeBases.js:353,572` | 调用旧 `indexApi.getSummary()` / `getModels()` / `getCurrentModel()` / `cleanup()`，过滤 `isLegacySnapshot` | 改为聚合 `knowledgeBasesApi` 统计与模型管理接口，下线 `VectorManager.js` 旧组件 |
| **Tier 2** | `wwwroot/app/views/BM25Index.js:90-234` | 调用旧 `bm25IndexApi` | 改为直接调用 `knowledgeBasesApi` 的词法索引管理端点 |
| **Tier 1** | `wwwroot/app/views/Models.js:420` | `(!config.chat?.activeBackend && !!config.chat?.endpoint)` 旧配置探测 | 统一按 `config.chat.activeBackend` 判断 |

### 2.6 Tier 3：必须保留的外部协议边界（严禁误删）

| 外部边界 | 文件位置 | 保留原因 |
| --- | --- | --- |
| **OpenAI 兼容 API** | `OpenAIChatController.cs` (`/v1/chat/completions`), `OpenAIEmbeddingsController.cs` (`/v1/embeddings`), `OpenAIModelsController.cs` (`/v1/models`), `OpenAIRerankController.cs` | 面向外部 IDE / ChatUI / LWT AI Gateway 的行业标准协议（严格 camelCase JSON），内部仅需将检索委托改为直连 `IKnowledgeBaseSearchService` |
| **MCP SSE 协议与工具规范** | `RagWebHostExtensions.cs:71-116` (`/api/mcp`), `McpHelper`, `McpInputAdapters.cs`, `McpResult.cs` | 面向外部 AI Agent（Claude/Codex/Antigravity 等）的 MCP 协议边界 |
| **桌面端 IPC 桥接** | `Host/ReferenceRAG.DesktopHost/*` (`InfiniFrame`), `wwwroot/core/transport/ipc.js`, `wwwroot/shared/desktop-startup.js` | Windows 桌面宿主 `app://` 协议与进程内 IPC 通信契约 |
| **LWT 插件网关与路径前缀** | `wwwroot/index.html:8`, `wwwroot/app/config/env.js:2` (`/plugins/<name>/`), `ScopedAiAnalysisWorkflowHandler.cs:97-105` (`LWT_AI_GATEWAY_*`) | 宿主机反向代理子路径挂载与 LWT 生态网关集成协议 |

---

## 3. 目标收敛架构设计（Single Source of Truth）

清理后全仓收敛为**“一目录（`catalog.db`）+ N 隔离库（`kbs/{kbId}/kb.db`）+ 统一模型/检索管线”**的单轨架构，不再存在任何全局旧向量/词法/图谱库。

### 3.1 目标单轨架构总图

```mermaid
flowchart TB
    subgraph External["外部协议与交互层 (Tier 3 边界 + Web/Desktop)"]
        UI["原生 ESM 前端 (Vue3 + Naive UI)\n/plugins/<name>/ & app:// IPC"]
        OAI["OpenAI 兼容端点\n/v1/chat/completions, /v1/embeddings, /v1/models"]
        MCP["MCP SSE 端点 (/api/mcp)\nMcpInputAdapters + knowledge_search"]
        REST["v2 REST API\n/api/knowledge-bases, /api/bookshelves, /api/settings"]
    end

    subgraph Orchestration["业务编排层 (Single Source of Truth)"]
        KBS["KnowledgeBaseService\n(KB/Connector/Document CRUD)"]
        KBSearch["KnowledgeBaseSearchService\n(策略模式: Lexical / Semantic / Hybrid / Cognitive)"]
        JobWorker["KnowledgeBaseJobWorker + SyncWorker\n(状态机驱动: 索引/向量化/词法/图谱补齐)"]
        Chat["MafChatService\n(直连 IKnowledgeBaseSearchService)"]
    end

    subgraph Adapters["统一适配器层 (Adapter Pattern)"]
        ModelAdap["ModelBackendAdapter 族\n(LocalOnnx | LocalGguf | OpenAiApi)\n按 ActiveModelUrn 唯一路由"]
        StoreMgr["KnowledgeBaseStorageManager\n(租约引用计数 + 在线热备 + 隔离池)"]
        ExtAdap["DocumentExtractorAdapter\n(Markdig / 流式行扫描 / PdfPig / OCR)"]
    end

    subgraph Storage["持久化底座 (Zero Legacy DB)"]
        Catalog["data/system/catalog.db\n(KB/Connector/Spec/Jobs, user_version=1)"]
        KBDB["data/kbs/{kbId}/kb.db\n(documents/chunks/chunk_vectors/lexical/graph)"]
        SIMD["InMemoryTensorProjectionPool\n(.NET 10 TensorPrimitives SIMD 矩阵)"]
        SysDB["独立系统分库\n(auth.db / search_traces.db / workflows.db / rules.db)"]
    end

    UI --> REST
    OAI --> Chat
    OAI --> ModelAdap
    MCP --> KBSearch
    MCP --> KBS
    REST --> KBS
    REST --> KBSearch
    Chat --> KBSearch
    Chat --> ModelAdap

    KBS --> StoreMgr
    KBS --> Catalog
    KBSearch --> StoreMgr
    KBSearch --> ModelAdap
    JobWorker --> ExtAdap
    JobWorker --> ModelAdap
    JobWorker --> StoreMgr
    JobWorker --> Catalog

    StoreMgr --> KBDB
    KBDB -.->|Generation Swap| SIMD
```

### 3.2 设计模式落地与 KISS/YAGNI 收益评估

| 变化点 | 采用模式 | 具体职责与边界 | 相对简单 `if/else` 的收益与复杂度 |
| --- | --- | --- | --- |
| **KB / 连接器 / 索引作业生命周期** | **有限状态机（FSM）** | 统一收口 `Idle → Scanning → Chunking → Embedding → LexicalBackfill → Ready / Degraded / Failed`，禁止并发重入与悬空中间态 | 根治 `AutoIndexService` 与 `SyncWorker` 并发写锁抖动、进程崩溃后孤儿作业滞留；复杂度极低（显式状态枚举 + 转移守卫表） |
| **存储与推理后端异构性** | **适配器模式（Adapter）** | 1) `IKnowledgeBaseStore` 统一封装 `kb.db` + `InMemoryTensorProjectionPool`；2) `IEmbeddingBackendAdapter` / `IRerankBackendAdapter` / `IChatBackendAdapter` 直接消费强类型 Profile（`LocalOnnx`/`LocalGguf`/`OpenAiApi`），彻底取消 `ObsidianRagConfig` 扁平代理 | 消除配置序列化覆盖 Bug；新增后端（如 Vulkan/OpenVINO/新云厂商）零侵入核心检索链路 |
| **多模式检索、融合与重排** | **策略模式（Strategy）** | `KnowledgeBaseSearchService` 按 `mode`（`auto`/`lexical`/`semantic`/`hybrid`）与配置组合 `ISearchChannelStrategy` + `ISearchFusionStrategy`（RRF）+ `IRerankStrategy`（CrossEncoder / DPP / Cognitive） | 彻底消灭 `SearchService` 1,716 行巨石类中的多层回落分支；每个策略可独立单测与耗时归因 |

### 3.3 核心生命周期状态机（FSM）

```mermaid
stateDiagram-v2
    [*] --> Created : CreateKnowledgeBase (catalog.db)
    Created --> Syncing : AddConnector / TriggerSync
    Syncing --> Chunked : Extract & Gatekeep (Markdig / StreamScan)
    Chunked --> Vectorizing : EmbeddingEnabled == true
    Chunked --> LexicalReady : PureLexical (spec_lexical_only)
    Vectorizing --> Ready : Swap InMemoryTensorProjectionPool + Advance Epoch
    Vectorizing --> Degraded : CircuitBreaker Open / Model Failure
    LexicalReady --> Ready : LexicalBackfill Complete
    Degraded --> Vectorizing : Model Recovered / Retry Job
    Ready --> Syncing : Scheduled Scan / Reconcile Drift
    Ready --> Rebuilding : Switch EmbeddingSpec / Rechunk
    Rebuilding --> Ready : Atomic Shadow Table Swap (chunk_vectors)
    Rebuilding --> Failed : Unrecoverable IO/Model Error
    Failed --> Syncing : Manual Resume / Retry
    Ready --> Deleting : DeleteKnowledgeBase (Drain Active Leases)
    Deleting --> [*] : Close Pool & Remove kbs/{kbId}
```

### 3.4 统一检索与降级时序图（移除旧库回落后）

```mermaid
sequenceDiagram
    autonumber
    participant Client as 前端 / MCP / Chat
    participant API as KnowledgeBasesController / MCP
    participant Search as KnowledgeBaseSearchService
    participant CB as ResilienceCircuitBreaker
    participant Embed as IEmbeddingBackendAdapter
    participant Mgr as KnowledgeBaseStorageManager
    participant Store as SqliteKnowledgeBaseStore + SIMD Pool

    Client->>API: POST /api/knowledge-base-search (mode, kbIds, query)
    API->>Search: SearchAsync(KnowledgeBaseSearchRequest)
    Search->>Search: 校验权限 & 解析目标 KB 列表 (catalog.db)

    par 向量通道 (mode in auto/semantic/hybrid)
        Search->>CB: 检查向量断路器状态
        alt 断路器闭合且 KB 非纯词法
            Search->>Embed: EmbedQueryAsync(query, timeout=2500ms)
            Embed-->>Search: queryVector (float[])
        else 超时或失败且 AllowDegrade=true
            Search->>Search: 标记 Degraded=true (不再回落 vectors.db)
        end
    and 词法通道 (mode in auto/lexical/hybrid)
        Search->>Mgr: AcquireLeaseAsync(kbId, ReadOnly)
        Mgr-->>Search: StorageLease (IndexEpochSnapshot)
        Search->>Store: SearchLexicalAsync(query, filters)
        Store-->>Search: Lexical Hits
    end

    opt 存在 queryVector
        Search->>Store: SearchVectorSimdAsync(queryVector) via InMemoryTensorProjectionPool
        Store-->>Search: Vector Hits (TensorPrimitives.CosineSimilarity)
    end

    Search->>Search: ISearchFusionStrategy (RRF) + DPP / IRerankStrategy
    Search-->>API: KnowledgeBaseSearchResponse (Hits + CitationRef + TimingChain)
    API-->>Client: 200 OK (含精确降级原因与耗时瀑布)
```

### 3.5 配置与路由收敛判定表

| 场景 | 当前双轨行为（缺陷） | 目标单轨行为（SSOT） |
| --- | --- | --- |
| 启动数据目录初始化 | 创建 `vectors.db`、`bm25.db`、`graph.db` + `catalog.db` + `kbs/*/kb.db`，并跑 `LegacySourceMigrator` | 仅初始化 `data/system/*.db` 与 `data/kbs/{kbId}/kb.db`；若检测到遗留 `vectors.db`，仅记录一次性 `Information` 日志提示用户可手工删除 |
| 读取/保存模型配置 | `EmbeddingConfig.ModelPath`/`UseCuda`/`Mode` 与 `LocalOnnx`/`OpenAiApi` 双向代理并同时写入 JSON | 仅序列化与反序列化 `ActiveModelUrn`、`ActiveBackend`、`LocalOnnx`、`LocalGguf`、`OpenAiApi`；未知旧字段由 `JsonSerializer` 静默忽略，不再写回 |
| 检索 0 命中或向量不可用 | `SearchService` 回落 `LexicalIndexCoordinator` → `bm25.db` → `vectors.db` | 严格限定在目标 `kb.db` 内按 `AllowDegrade` 降级为该库词法通道并透传 `DegradeReason`，绝不跨库/回落旧库 |
| 数据库 Schema 初始化 | 每次打开执行 20+ 条 `try { ALTER TABLE } catch` | 检查 `PRAGMA user_version`：新库一次性建终态表并置 `user_version = 1`；已有库版本匹配直接跳过 DDL |

---

## 4. 本地基础设施评估与业界主流方案对比

### 4.1 现有本地基础设施适配性（全部经源码与 `Directory.Packages.props` 核实）

| 基础设施组件 | 版本 / 位置 | 当前利用现状 | 收敛后角色与评估 |
| --- | --- | --- | --- |
| **.NET 10.0 + `System.Numerics.Tensors`** | `net10.0` / `10.0.14` (`InMemoryTensorProjectionPool.cs:298`) | 已在 v2 实现 `TensorPrimitives.CosineSimilarity` 连续矩阵 SIMD 扫描（注释标注 10 万向量 ~3.5ms） | **核心向量检索引擎**，完全替代 `sqlite-vec`，零原生 DLL 部署风险 |
| **`Microsoft.Data.Sqlite`** | `10.0.12` (`SqliteKnowledgeBaseStore.cs`, `KnowledgeBaseStorageManager.cs`) | 支持 WAL 并发读、FTS5、`BackupDatabase` 在线热备、每库物理文件隔离 | **核心单机持久化底座**；配合 `PRAGMA user_version` 实现零异常 Schema 管理 |
| **`Markdig`** | `1.3.2` (`MarkdownChunker.cs:1`) + 大文档流式旁路 (`KnowledgeBaseSyncWorker.cs:630`) | 常规文档 AST 结构化分块；>4M 字符自动旁路零拷贝行扫描防 LOH OOM | **保留复用**，移除旧 `FileIndexPipeline` 对 `IMarkdownChunker` 的重复调用入口 |
| **`Microsoft.SemanticKernel.Connectors.SqliteVec`** | `1.74.0-preview` (`Directory.Packages.props:46`) | **仅被旧 `SqliteVectorStore` 引用**，引入 `vec0.dll/so/dylib` | **直接卸载**，减少预览版依赖风险与发布包体积 |
| **LWT 插件桥接与桌面宿主** | `InfiniLore.InfiniFrame` `0.62.1`、`wwwroot/index.html:8`、`ScopedAiAnalysisWorkflowHandler.cs:97` | 支持 `/plugins/<name>/` 子路径、`app://` 桌面 IPC、`LWT_AI_GATEWAY_*` | **作为 Tier 3 外部契约完整保留** |

### 4.2 业界主流单轨集合架构对比

| 方案 | 数据隔离模型 | 向量检索实现 | 运维/部署成本 | 对 ReferenceRAG 的借鉴与结论 |
| --- | --- | --- | --- | --- |
| **Qdrant** | Collection 物理分片（每集合独立段/WAL/配置） | Rust HNSW + 量化 | 需独立常驻进程/容器 | **借鉴其 Collection 隔离理念**（ReferenceRAG v2 的 per-KB `kb.db` + `EmbeddingSpec` 绑定已等价实现）；单机桌面/轻量容器场景无需引入独立 Qdrant 进程 |
| **Weaviate** | Class / Tenant 隔离 + 统一 Hybrid (BM25 + Vector) API | Go HNSW + 倒排 | 独立服务，内存占用高 | **借鉴其单一 Hybrid 查询契约**，合并旧 `/api/ai/query`、`/api/BM25Index/search` 与 `/api/knowledge-base-search` 为唯一入口 |
| **AnythingLLM** | Workspace 单一抽象（文件/切片/向量/对话全挂 Workspace，无“全局源 + 知识库”双轨） | 内置 LanceDB / 可插拔外部库 | 嵌入式轻量 | **直接对标借鉴**：彻底废除 ReferenceRAG 的“全局 `config.Sources` + `vectors.db`”双轨，所有文档源均作为 KnowledgeBase 的 Connector 管理 |
| **ReferenceRAG v2（推荐）** | `catalog.db` + 每库独立 `kbs/{kbId}/kb.db` | SQLite BLOB + .NET 10 SIMD `InMemoryTensorProjectionPool` + FTS5 | 零外部进程，支持桌面单文件部署与在线热备 | **最适配当前技术栈与定位**，只需清零 v1 历史残余即可达到生产级单轨架构 |

---

## 5. 软件工程全流程分期落地路线、静态门禁、验收标准与回退策略

遵循“先收敛调用方 → 再拆旧实现 → 最后固化门禁”的安全顺序，共分 5 个阶段（均在独立 `.worktrees/v2-consolidation` 工作树推进）：

### 5.1 分阶段清理路线

| 阶段 | 目标与范围 | 核心操作 | 静态防回流门禁 |
| --- | --- | --- | --- |
| **Phase 0：基线冻结与门禁就位** | 建立回归基线与防回流规则 | 1. 运行全量 `dotnet test` 与前端 `npm run check && npm test` 记录基线。<br>2. 新增 `ArchitectureConsolidationGateTests`（初版设为基线白名单模式）。 | CI 启用 `wwwroot/check.mjs` + 架构门禁测试 |
| **Phase 1：调用方全量收敛（Tier 2 前置）** | 消除对 `ISearchService`、旧 REST API 与旧 DTO 的全部内部依赖 | 1. `MafChatService`、`QueryTestService`、`OpenAIChatController` 全面切换为 `IKnowledgeBaseSearchService` + `KnowledgeBaseSearchRequest`。<br>2. 前端 `Search.js`、`Dashboard.js`、`BM25Index.js`、`KnowledgeBases.js` 切换至 v2 端点，移除 `VectorManager.js`。<br>3. 移除 `RagWebHostExtensions.InitializeSearchAsync()` 与 `FileReaderService` 的 `IVectorStore` 参数。<br>4. 删除 `IndexStatusTools` / `GraphSearchTools` / `GraphController` 的旧库回落分支。 | 架构测试断言：除待删旧类外，业务与控制器禁止注入 `IVectorStore`、`IBM25Store`、`ISearchService` |
| **Phase 2：彻底拆除旧单库与后台服务** | 物理删除 v1 存储、旧索引管道、旧检索服务与预览版依赖 | 1. 从 `BusinessComposition.cs` 移除 `IndexService`、`AutoIndexService`、`StartupSyncService`、`OrphanCleanupService` 托管注册。<br>2. 从 `StorageExtensions.cs` 移除 `SharedSqliteConnection`、`SqliteVectorStore`、`Fts5BM25Store`、`SqliteGraphStore`、`LexicalIndexCoordinator` 注册。<br>3. 删除 13+ 个旧核心文件（`SqliteVectorStore.cs`、`JsonVectorStore.cs`、`FileIndexPipeline.cs`、`SearchService.cs`、`IndexController.cs`、`BM25IndexController.cs`、`AIQueryController.cs`、`LegacySourceMigrator.cs` 等）及关联旧单测。<br>4. 从 `Directory.Packages.props` 与 `.csproj` 卸载 `Microsoft.SemanticKernel.Connectors.SqliteVec`。 | 架构门禁升级为**零容忍**：源码与 `.csproj` 禁止出现 `SqliteVectorStore`、`vectors.db`、`SqliteVec`、`FileIndexPipeline`、`ISearchService` |
| **Phase 3：配置、Schema 与 MCP 契约清零** | 清零配置扁平别名、空迁移壳与 `ALTER TABLE` 探测 | 1. 删除 `ObsidianRagConfig` 中 `UseCuda`/`CudaDeviceId`/`CudaLibraryPath`/`Mode`/`ModelPath`/`ApiBaseUrl`/`ApiKey`、`Chat.SystemOne`、`Service.DiagKey`、`Sources`。<br>2. 删除 `ConfigMigrationRunner.cs`、`SettingsController` 的 `cuda-availability`、`OcrService.LegacyEngineAdapterBridge`。<br>3. `CatalogStore` 与 `SqliteKnowledgeBaseStore` 收敛为终态 DDL + `PRAGMA user_version = 1`；删除 `fts_chunks` 清理兼容。<br>4. 评估并收口 `RagSearchTools` 三个旧检索别名（若外部客户端已统一使用 `knowledge_search`，一并移除）。 | 序列化契约测试断言：`ObsidianRagConfig` JSON 输出不含 `useCuda`、`cudaDeviceId`、`apiBaseUrl` 等旧键；`InitializeAsync` 零 `SqliteException` |
| **Phase 4：端到端验收与清理收尾** | 完整回归、性能核验与文档更新 | 1. 全量后端单测 + 前端 AST/单测 + Web/Desktop 启动冒烟。<br>2. 验证干净数据目录启动后仅生成 `data/system/*.db` 与 `data/kbs/*/kb.db`，**零** `vectors.db`/`bm25.db`/`graph.db`。<br>3. 更新 `AGENT.md` 与 `README.md` 架构说明。 | 全量门禁全绿并合入主分支 |

### 5.2 分阶段可测验收标准（输入 / 预期 / 失败判据）

| 阶段 | 测试输入 / 执行命令 | 预期结果 | 失败判据（任一命中即阻断合入） |
| --- | --- | --- | --- |
| **Phase 1** | 1. `POST /api/knowledge-base-search`（4 种 `mode`）<br>2. `POST /v1/chat/completions`（带 RAG 注入）<br>3. `node Business/ReferenceRAG.Business/wwwroot/check.mjs && node --test Business/ReferenceRAG.Business/wwwroot/tests/*.test.mjs` | 1. 所有模式返回有效 `hits` + `citationRef` + `timingChain`。<br>2. Chat 与 MCP 检索结果一致。<br>3. 前端 AST 校验与单测 100% 通过。 | 出现 404/500、前端引用已删除 API 导出符号、或 Chat 检索回退返回空上下文。 |
| **Phase 2** | 1. 在全新空 `DataPath` 启动 `ReferenceRAG.WebHost` 并创建一个 KB + Connector 完成索引。<br>2. 检查 `DataPath` 磁盘文件列表。<br>3. 运行 `dotnet build ReferenceRAG.slnx` 与 `dotnet test`。 | 1. 磁盘仅存在 `data/system/*.db` 与 `data/kbs/{kbId}/kb.db`。<br>2. 解决方案零编译错误，输出目录不含 `vec0.dll`/`vec0.so`。<br>3. `ArchitectureConsolidationGateTests` 通过。 | 磁盘重新生成 `vectors.db`/`bm25.db`/`graph.db`；编译出现缺失类型引用；任何新测试失败。 |
| **Phase 3** | 1. 调用 `GET /api/Settings` 并解析返回 JSON。<br>2. 保存修改后的设置并重启宿主。<br>3. 检查新库 `PRAGMA user_version`。 | 1. JSON 仅包含规范字段（`activeModelUrn`、`activeBackend`、`localOnnx`/`localGguf`/`openAiApi`），无 `useCuda`/`apiBaseUrl` 冗余键。<br>2. 重启后配置无字段丢失或互覆盖。<br>3. `catalog.db` 与 `kb.db` 的 `user_version == 1`。 | `GET /api/Settings` 仍序列化出旧扁平键；修改 `OpenAiApi` 后重启被默认值覆盖；启动日志出现 `ALTER TABLE` 异常。 |
| **Phase 4** | 1. 运行 `POST /v1/chat/completions`、`POST /v1/embeddings`、`GET /v1/models`。<br>2. 通过 MCP SSE (`/api/mcp`) 调用 `knowledge_search` 与 `read_evidence`。<br>3. 在 `/plugins/reference-rag/` 前缀下访问前端页面。 | Tier 3 全部外部协议边界 100% 兼容可用，无回归；单库 10 万向量以内检索延迟无劣化。 | OpenAI 端点字段大小写破坏、MCP 工具调用报错或子路径静态资源 404。 |

### 5.3 安全回退策略

| 维度 | 详细方案 |
| --- | --- |
| **触发条件** | 1. 任一阶段合并前 CI 出现无法在当日修复的回归缺陷（如检索召回率大幅下降、Desktop IPC 启动失败、OpenAI/MCP 协议破坏）。<br>2. 生产/开发联调环境切换后出现 `kb.db` 无法打开、配置反序列化失败或核心页面白屏。 |
| **回退操作** | 1. **代码级回退**：因每阶段在 `.worktrees/v2-consolidation` 按独立原子提交推进，直接执行 `git revert <phase-commit-range>` 或切回上一个稳定 Git Tag 镜像（`scripts/deploy-linux.ps1` 指定上一镜像 `@sha256:...`）。<br>2. **数据与配置级回退**：执行清理前对 `appsettings.json` 与 `data/system/catalog.db` 做只读快照备份（不触碰用户原始文档目录）；回退时还原 `appsettings.json` 备份即可恢复旧配置读取。 |
| **恢复验证** | 1. 回退后调用 `GET /api/System/health`（或 `/api/knowledge-bases`）返回 HTTP 200。<br>2. 执行一次 `knowledge_search` 与前端 `Search` 页面冒烟查询，确认命中数 > 0 且无 500 错误。<br>3. 核对 `git status` 与容器运行日志确认无启动崩溃循环。 |

---

## 6. 事实、推断与待验证项说明

- **已核实事实（100% 源自只读源码检查）**：
  - 所有文件路径、行号、`wc -l` 行数（9,228 行核心旧代码）、NuGet 依赖版本（`Directory.Packages.props`）、DI 注册（`StorageExtensions.cs`、`BusinessComposition.cs`、`RagWebHostExtensions.cs`）、4 个 `ISearchService` 剩余调用方、20+ 处 `ALTER TABLE` 探测及前端旧 API 调用均已通过源码直接核实。
- **工程推断**：
  - 移除 4 个旧后台托管服务与 `sqlite-vec` 原生库后的内存/启动耗时/锁竞争改善幅度，需在 Phase 2 完成后通过本地基准测试量化。
- **待验证项（实施前需与团队确认）**：
  1. `RagSearchTools.cs` 中 `LexicalSearch`/`SemanticSearch`/`HybridSearch` 三个旧 MCP 工具别名，是否有外部已配置的 Prompt/Skill 仍硬编码调用？若是，可先保留一轮过渡期并在描述中标记移除计划，或同步更新调用侧 Skill 后直接删除。
  2. `tests/ReferenceRAG.Tests/` 中直接实例化 `SqliteVectorStore` / `FileIndexPipeline` 的历史单测（如 `SqliteVectorStoreTests.cs`、`VectorCoverageRecoveryTests.cs`、`VectorSimilarityTests.cs`、`ModelVectorOptimizationTests.cs`），在 Phase 2 删除旧类时需同步删除或将有价值的行为断言迁移至 `SqliteKnowledgeBaseStore` 测试套件。
