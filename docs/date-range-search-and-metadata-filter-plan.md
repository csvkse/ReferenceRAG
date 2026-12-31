# ReferenceRAG 原生日期范围检索与 YAML Frontmatter 元数据过滤实施方案

> **文档状态**：可行性调研与架构方案（只读核查仓库源码，未修改业务代码或运行环境）  
> **目标范围**：`ReferenceRAG`（.NET 10.0 / SQLite FTS5 + 内存 SIMD 向量投影池 / MCP / Vue 3 + Naive UI）  
> **核心目标**：原生支持按日期范围（`dateFrom` / `dateTo`）与 YAML Frontmatter 元数据（`date` / `category` / `source_id`）提取、索引、下推过滤，并与混合检索、Cross-Encoder 重排、MCP 工具、前端 UI 及 `signal-watch` 归档目录端到端协同。

---

## 1. 可行性结论、推荐方案与决策依据

### 1.1 可行性结论
**高度可行（推荐立即按分阶段路线落地）。**  
ReferenceRAG v2 架构已确立「每知识库独立 `kb.db`（`SqliteKnowledgeBaseStore`）」为一等公民，且在 SQLite 索引、内存 SIMD 投影池（`InMemoryTensorProjectionPool`）、跨库检索契约（`KnowledgeBaseSearchRequest`）、MCP 入参适配器（`McpInputAdapters`）与前端免构建 Vue 3 + Naive UI 体系上均具备清晰扩展点。无需引入外部数据库或重型第三方依赖，即可在现有基础设施上以低侵入方式实现亚毫秒级过滤与零召回饥饿。

### 1.2 推荐方案与候选方案对比

| 维度 | 方案 A：结构化列 + 复合索引 + 选择性自适应下推 + 投影池列式扩展（推荐） | 方案 B：单列 `metadata_json` + SQLite `json_extract` 表达式索引 | 方案 C：仅在应用层（`SearchService` / `QueryOptimizer`）做后置过滤 |
| :--- | :--- | :--- | :--- |
| **过滤下推能力** | FTS5、LIKE 降级、SIMD 向量池全链路前置过滤 | 仅 SQL 层可用，SIMD 池仍需反序列化 JSON | 无下推，只能在召回 Top-K 后裁剪 |
| **窄日期窗口召回质量** | **无召回饥饿**（低基数自动切换预过滤文档集通道） | 仍受两阶段 FTS5 `LIMIT @candidates` 截断影响 | **严重召回饥饿**（Top-K 易全被区间外文档占满） |
| **内存与查询性能** | 投影池仅增 `long[]`（8B/chunk）+ 字符串引用，SIMD 循环纳秒级过滤 | 查询期重复解析 JSON，GC 压力大 | 需回表查全量文件元数据，增加延迟 |
| **Schema 演进与迁移** | 幂等 `ALTER TABLE` 增列，零停机、无损兼容旧库 | 增 1 列但需额外建多个表达式索引 | 无需改表，但无法支持 `category`/`source_id` 持久化 |
| **KISS / 维护成本** | 列义清晰、类型安全、SQL 直观，符合未发布项目零包袱原则 | 字段拼写易漂移、缺乏强类型约束 | 治标不治本，无法满足 `signal-watch` 周期归纳需求 |

**推荐决策**：采用 **方案 A**。核心成立条件：
1. 以 v2 `SqliteKnowledgeBaseStore`（`kb.db`）为主战场，同步以最小改动补齐旧单库 `SqliteVectorStore`（`vectors.db`）与 `SearchService`，消除 `AIQueryController` 与 `KnowledgeBaseSearchController` 之间的契约割裂。
2. 零新增 NuGet 包：Markdown Frontmatter 解析直接采用自研轻量行扫描器（零分配/确定性边界）或复用项目已引用的 `Markdig 1.3.2`（`Directory.Packages.props:24`），不引入 `YamlDotNet`。
3. 严格遵守「读路径禁止同步建索引/回填」红线，存量文档元数据补齐走后台低优先级回填信号与增量同步。

---

## 2. 仓库现状核实（源码级证据）

以下均基于对 `/data/lwt/works/csharp/web/ReferenceRAG` 真实源码的只读核查，明确区分**已核实事实**与**待验证项**。

### 2.1 已核实事实清单

| 模块 | 文件路径与行号 | 现状核实 | 对本次需求的影响 |
| :--- | :--- | :--- | :--- |
| **双存储架构定位** | [RagSearchTools.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/RagSearchTools.cs#L19-L23) | v2 之后每库独立 `kb.db` 为检索一等公民，MCP 工具全部走 `IKnowledgeBaseSearchService`，**不再回落到已停止写入的旧单库 `vectors.db`**。 | 必须以 `SqliteKnowledgeBaseStore` + `KnowledgeBaseSearchService` 为核心实现，旧库仅做最小对齐。 |
| **v2 `kb.db` Schema** | [SqliteKnowledgeBaseStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L105-L260) | `documents` 表含 `id, connector_id, source_key, locator, source_revision, content_hash, document_version, parse_status, title, created_at, updated_at` 等列；通过幂等 `ALTER TABLE` 演进列。**无 `doc_date_*`、`category`、`source_id` 列**。 | 可沿用现有幂等 `ALTER TABLE` 模式无损扩列。 |
| **旧单库 `vectors.db` Schema** | [SqliteVectorStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteVectorStore.cs#L220-L253) | `files` 表含 `tags, created_at, updated_at, indexed_at`，无 `doc_date_utc/category/source_id`；`FileIndexPipeline.cs:155` 直接写入本地时间 `File.GetLastWriteTime(filePath)` 到 `ModifiedAt`。 | 本地时间未统一 UTC，跨时区存在偏移风险。 |
| **元数据与 Frontmatter 提取** | [PlainTextDocumentExtractor.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Extractors/PlainTextDocumentExtractor.cs#L31-L91)<br>[DocumentExtractResult.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Domain/DocumentExtractResult.cs#L6-L14)<br>[MarkdownChunker.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Chunking/Services/MarkdownChunker.cs#L1-L250) | `PlainTextDocumentExtractor` 仅做编码检测与乱码门禁，**未解析 YAML Frontmatter**（`Title` 为 `null`）；`MarkdownChunker` 亦无 Frontmatter 剥离逻辑，YAML 头会被混入首个切片。 | 需在文档抽取/索引流水线引入 Frontmatter 解析器，并明确切片期是否保留/剥离 Frontmatter。 |
| **文件扫描与 `mtime` 来源** | [FolderFileInventory.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Connectors/FolderFileInventory.cs#L8-L130)<br>[LocalConnectors.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Connectors/LocalConnectors.cs#L48-L55) | `FolderFileEntry` 已捕获 `LastWriteTimeUtc`，并编码为 `SourceRevision = $"{lastWriteTime.Ticks}_{length}"`。`KnowledgeBaseSyncWorker.cs:258` 若 `SourceRevision` 一致则直接跳过读取。 | 1) 文件 `mtime` 兜底可直接复用 UTC 时间；<br>2) **关键缺陷预警**：存量库若仅依赖 `SourceRevision`，会跳过未提取元数据的新增列回填，需配合 `metadata_version` 机制。 |
| **检索请求契约割裂** | [QueryModels.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Models/QueryModels.cs#L45-L48), [L346-L360](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Models/QueryModels.cs#L346-L360)<br>[KnowledgeBaseSearchContracts.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchContracts.cs#L118-L131)<br>[KnowledgeBaseModels.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Domain/KnowledgeBaseModels.cs#L376-L392) | `AIQueryRequest.Filters` 已有 `SearchFilter.DateRange(Start, End)`，但：<br>1) `SearchService.ApplyFilters`（[SearchService.cs:1426-1449](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Search/Services/SearchService.cs#L1426-L1449)）**仅过滤 `Folders`，完全忽略 `DateRange` 与 `Tags`**；<br>2) `SearchService.RecallFromKnowledgeBasesAsync`（[SearchService.cs:1065-1073](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Search/Services/SearchService.cs#L1065-L1073)）未透传任何 `Filters`；<br>3) `KnowledgeBaseSearchRequest` 与 `CrossKnowledgeBaseSearchRequest` 无日期/分类/source_id 字段；<br>4) `RecallRequest.MetadataFilters` 在 [SqliteKnowledgeBaseStore.cs:2193-2204](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2193-L2204) 中仅解析 `folders/folder/path`。 | 现状中 `DateRange` 仅在旧路径 `QueryOptimizer.cs:173-190` 与 `LexicalSearchScope.cs:59-60` 生效，v2 知识库检索完全不支持日期与元数据过滤。 |
| **FTS5 两阶段召回与饥饿风险** | [SqliteKnowledgeBaseStore.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L1826-L1989) | `BuildLexicalRecallSql` 先在 `fts_chunks_lexical` 内 `ORDER BY score ASC LIMIT @candidates`（80→320→1280，上限 2000），再 `CROSS JOIN chunks` + `JOIN documents` 做外层过滤。 | 若日期窗口窄（如近 7 天仅占全库 2%），高频词在全局 Top-2000 中可能全部落于旧年份，导致**假空结果（Recall Starvation）**。 |
| **内存 SIMD 向量投影池** | [InMemoryTensorProjectionPool.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/InMemoryTensorProjectionPool.cs#L27-L234) | 连续 `float[]` 矩阵 + 平行元数据数组（`ConnectorIds, SourceKeys, Locators`），在 SIMD 余弦前按 `targetConnectorId` 与 `authorizeDocument` 过滤；无日期/分类/source_id 数组。 | 增加平行数组后可在 SIMD 计算前 O(1) 过滤，零 SQLite I/O 且无 Top-K 饥饿。 |
| **重排（Rerank）链路现状** | [SearchService.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Search/Services/SearchService.cs#L605-L715)<br>[KnowledgeBaseSearchService.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L530-L595) | `SearchService` 集成了 `IRerankService`；而 `KnowledgeBaseSearchService` 当前仅执行跨库扇出 + RRF 融合 + 分层反馈加权，**未直接接入 `IRerankService`**（MCP 侧需单独调 `rerank_results`）。 | 过滤条件前置到召回层后，两条路径的 Rerank 均天然只精排区间内候选；建议同步在 `KnowledgeBaseSearchRequest` 暴露可选 `enableRerank` 衔接 `IRerankService`。 |
| **REST API 与 MCP 工具** | [KnowledgeBasesController.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L1404-L1520)<br>[AIQueryController.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/AIQueryController.cs#L179-L235)<br>[RagSearchTools.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/RagSearchTools.cs#L37-L75)<br>[KnowledgeBaseMcpTools.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/KnowledgeBaseMcpTools.cs#L91-L185) | `POST /api/knowledge-base-search`、`POST /api/ai/query` 及 MCP `knowledge_search` / `knowledge_base_search` / `lexical_search` / `semantic_search` / `hybrid_search` 均无 `dateFrom`/`dateTo`/`category`/`sourceId` 入参。 | 需统一扩展 REST DTO、MCP 工具参数与 `McpInputAdapters` 校验器。 |
| **前端检索 UI** | [Search.js](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Search.js#L1-L360)<br>[lexical-search-template.js](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/lexical-search-template.js#L1-L151) | 免构建 ESM + Vue 3 + Naive UI，通过 `knowledgeBaseRequest(...)` 组装请求，仅支持 `mode/topK/knowledgeBaseIds/folders/documentIds`，无日期与元数据筛选控件。 | 可通过 `n-date-picker` + 分类/来源输入最小侵入扩展，并由 `check.mjs` 做 AST 门禁验证。 |

### 2.2 待验证项与边界声明
- **外部系统 `signal-watch`**：本仓库内未检出 `signal-watch` 源码（`grep -rni "signal-watch"` 为空）。第 6 节关于 `signal-watch` 归档目录结构与 Frontmatter 字段的协同方案基于常见归档约定与需求声明（`date` / `category` / `source_id` + `YYYY-MM-DD` 路径），落地联调前需核对 `signal-watch` 实际落盘目录与 Frontmatter 键名大小写/别名。
- **第三方包现状**：已核实 `Directory.Packages.props` 包含 `Microsoft.Data.Sqlite 10.0.12`、`Markdig 1.3.2`、`jieba.NET 0.42.2`、`ModelContextProtocol 2.2.0`，**未引入 `YamlDotNet`**。

---

## 3. 元数据提取策略与 UTC 时区规范

### 3.1 元数据模型与提取范围
在文档级（Document-level）统一提取并持久化以下标准化元数据（`DocumentMetadata` 值对象）：
- `DocDateUtc`（`DateTime?`，`Kind == DateTimeKind.Utc`）：文档业务日期/时间。
- `DocDateEpochMs`（`long?`）：`DocDateUtc` 对应的 Unix 毫秒时间戳（用于 SQLite 整数范围索引与内存 SIMD 数组零装箱比对）。
- `DocDateSource`（`string`，枚举值：`frontmatter` | `path` | `mtime` | `none`）：日期溯源标记，便于前端展示、审计与排障。
- `Category`（`string?`）：来自 Frontmatter `category`（规范化为 `Trim()`，长度上限 128 字符，空串转 `null`）。
- `SourceId`（`string?`）：来自 Frontmatter `source_id`（兼容别名 `sourceId`，规范化为 `Trim()`，长度上限 128 字符）。
- `Tags`（`IReadOnlyList<string>?`）：来自 Frontmatter `tags`（支持 YAML 行内数组 `[a, b]` 与多行 `- a` 列表，去重并限最多 32 个）。
- `Title`（`string?`）：若 Frontmatter 存在非空 `title`，优先作为文档标题，否则回退至现有标题提取逻辑。

### 3.2 日期解析优先级策略链（Strategy + Chain of Responsibility）

定义 `IDocumentMetadataExtractor` 统一入口与三层日期裁决策略（`IDocumentDateResolverStrategy`），严格按优先级顺序命中即止：

```mermaid
flowchart TD
    A["输入: 文档原文 text + 相对路径 sourceKey + 物理路径/SourceRevision"] --> B["Stage 1: FrontmatterParser<br/>检测文首 '---' 块（限前 8KB）"]
    B --> C{"Frontmatter 含有效 date?<br/>(支持 published_at / created_at 可选配置)"}
    C -- "是" --> D["解析并归一化为 UTC<br/>source = 'frontmatter'"]
    C -- "否" --> E["Stage 2: PathDateResolver<br/>正则扫描 sourceKey 中的 YYYY-MM-DD<br/>(优先取最末/最具体匹配)"]
    E --> F{"路径命中合法公历日期?"}
    F -- "是" --> G["按 00:00:00Z 归一化为 UTC<br/>source = 'path'"]
    F -- "否" --> H["Stage 3: FileMtimeResolver<br/>从 SourceRevision ticks 或 File.GetLastWriteTimeUtc 提取"]
    H --> I{"存在有效 mtime?"}
    I -- "是" --> J["直接取 UTC 时间戳<br/>source = 'mtime'"]
    I -- "否" --> K["doc_date_utc = NULL<br/>source = 'none'"]
```

### 3.3 判定表：日期格式解析与 UTC 时区归一化规范

| 输入形态示例 | 解析规则 | 归一化 UTC 结果（`doc_date_utc`） | 备注 / 边界保护 |
| :--- | :--- | :--- | :--- |
| `2026-12-31T08:30:00+08:00` | `DateTimeOffset.TryParse(..., RoundtripKind)` → `.UtcDateTime` | `2026-12-31T00:30:00Z` | 显式时区偏移精确换算 |
| `2026-12-31T00:30:00Z` | 同上 | `2026-12-31T00:30:00Z` | 零偏移直存 |
| `2026-12-31 08:30:00`（无时区） | 视为 `UTC`（或配置项 `Indexing.DefaultDocumentTimezoneOffset`，默认 `+00:00`） | `2026-12-31T08:30:00Z` | 统一契约，避免跨机器部署漂移 |
| `2026-12-31` 或 `2026/12/31`（纯日期） | 精确解析为公历日期，时间部分固定 `00:00:00Z` | `2026-12-31T00:00:00Z` | 与查询期 `dateTo` 闭区间展开配套 |
| 路径 `signals/2026-12-30/brief.md` | 正则 `(?<!\d)((?:19\|20)\d{2})[-/_](0[1-9]\|1[0-2])[-/_](0[1-9]\|[12]\d\|3[01])(?!\d)` + `DateOnly.TryParse` 校验闰年/月天数 | `2026-12-30T00:00:00Z` | 拒绝 `2026-02-30` 等非法日期；路径含多个日期时取最接近文件名的最后一个匹配 |
| 文件 `mtime`（`SourceRevision = "{ticks}_{len}"`） | `new DateTime(ticks, DateTimeKind.Utc)` | 精确 UTC 毫秒 | **禁止使用 `File.GetLastWriteTime`（本地时间）**，旧路径 `FileIndexPipeline.cs:155` 需同步改为 `GetLastWriteTimeUtc` |
| 非法/损坏值（如 `date: TBD`） | 记录 Debug 日志，不抛异常，自动降级至下一级策略 | 降级至 Path 或 Mtime | 故障隔离：单文件坏 YAML 绝不中断批量同步 |

### 3.4 查询期 `dateFrom` / `dateTo` 区间边界语义
为确保人类、前端日期选择器与 AI Agent 的直觉一致，服务端统一在 `DateRangeFilterNormalizer` 中解析：
- **纯日期输入**（`YYYY-MM-DD`，无 `T` 与时区）：
  - `dateFrom = "2026-12-01"` → 闭区间下界 `2026-12-01T00:00:00.000Z`（`epochMs >= fromMs`）。
  - `dateTo = "2026-12-31"` → **自动展开为当日末毫秒** `2026-12-31T23:59:59.999Z`（`epochMs <= toMs`），避免 `2026-12-31T08:00:00Z` 的文档因大于 `00:00:00Z` 而被漏召回。
- **完整时间戳输入**（含 `T` 与 `Z` 或 `±HH:MM`，如 `2026-12-31T23:59:59+08:00`）：
  - 按 `DateTimeOffset` 精确转换为 UTC 毫秒，不做自动展开。
- **可选 `timezoneOffsetMinutes`（或 ISO 偏移）**：若调用方在纯日期模式下显式传入时区（如 `+08:00`），则将本地当日 `[00:00:00, 23:59:59.999]` 换算为 UTC 区间；默认按 UTC 处理并在文档/OpenAPI 明确声明。
- **非法区间校验**：若 `dateFrom > dateTo` 或格式不可解析，立即返回 `400 Bad Request` / MCP `invalid_argument`，不执行数据库查询。
- **`doc_date_epoch_ms IS NULL` 的文档**：当请求显式指定 `dateFrom` 或 `dateTo` 时，无日期文档**不匹配**（严格遵循过滤契约）；未指定日期范围时正常参与检索。

### 3.5 YAML Frontmatter 解析实现与切片协同
- **零新依赖实现**：实现轻量 `YamlFrontmatterParser`（约 120 行纯 C#）：
  - 仅扫描文档开头（允许可选 UTF-8 BOM `\uFEFF`），首行严格匹配 `---`（可含尾随空白），在最多前 8KB / 128 行内寻找闭合 `---` 或 `...`。
  - 支持标准标量 `key: value`（含单/双引号去除）、行内数组 `tags: [a, b]`、多行缩进列表 `- item`，忽略注释行 `#`。
  - 不解析复杂嵌套 YAML（KISS/YAGNI），遇非法缩进或未闭合 `---` 时安全回退为「无 Frontmatter」，保留原文完整切片。
- **对 `MarkdownChunker` 的影响**：
  - 切片时**保留原始行号映射**（确保 `start_line`/`end_line` 与 `ReadEvidence` 编辑器跳转精准对齐），但可在 `MarkdownChunker` 中将已识别的 Frontmatter 块标记为非正文头部（跳过切分或仅作文档元数据不进入正文向量，通过增加前置空行/偏移量保持后续正文行号 100% 准确），避免 `---` 分隔线和 YAML 键值对干扰 Embedding 语义与 BM25 词频。

---

## 4. SQLite Schema / 索引演进、无损迁移与混合检索协同

### 4.1 数据库 Schema 演进（ER 模型与 DDL）

```mermaid
erDiagram
    kb_manifest {
        TEXT kb_id PK
        INTEGER read_revision
        INTEGER content_generation
        INTEGER vector_generation
        INTEGER metadata_schema_version "新增: 默认 0 -> 1"
    }
    documents {
        TEXT id PK
        TEXT connector_id
        TEXT source_key
        TEXT source_revision
        TEXT title
        TEXT doc_date_utc "新增: ISO-8601 UTC"
        INTEGER doc_date_epoch_ms "新增: Unix ms 索引键"
        TEXT doc_date_source "新增: frontmatter|path|mtime|none"
        TEXT meta_category "新增: 规范化分类"
        TEXT meta_source_id "新增: 规范化来源ID"
        TEXT meta_tags_json "新增: JSON 数组"
        INTEGER metadata_version "新增: 默认 0, 当前 1"
    }
    chunks {
        TEXT id PK
        TEXT document_id FK
        INTEGER ordinal
        INTEGER enabled
        TEXT text
    }
    chunk_vectors {
        TEXT chunk_id PK
        TEXT document_id FK
        BLOB vector_blob
    }
    fts_chunks_lexical {
        TEXT title
        TEXT heading
        TEXT text
    }
    documents ||--o{ chunks : "1:N"
    chunks ||--o| chunk_vectors : "1:1"
    chunks ||--o| fts_chunks_lexical : "rowid 1:1"
```

#### 1) v2 `kb.db`（`SqliteKnowledgeBaseStore.InitializeAsync`）幂等迁移 DDL
沿用 [SqliteKnowledgeBaseStore.cs:245-260](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L245-L260) 现有幂等 `ALTER TABLE` 机制（不破坏既有数据、不重建表）：
```sql
-- documents 表新增列（每条独立 try/catch SqliteException 保证幂等）
ALTER TABLE documents ADD COLUMN doc_date_utc TEXT;
ALTER TABLE documents ADD COLUMN doc_date_epoch_ms INTEGER;
ALTER TABLE documents ADD COLUMN doc_date_source TEXT;
ALTER TABLE documents ADD COLUMN meta_category TEXT;
ALTER TABLE documents ADD COLUMN meta_source_id TEXT;
ALTER TABLE documents ADD COLUMN meta_tags_json TEXT;
ALTER TABLE documents ADD COLUMN metadata_version INTEGER NOT NULL DEFAULT 0;

-- 支撑日期范围、分类与来源组合过滤的 B-Tree 索引
CREATE INDEX IF NOT EXISTS idx_docs_date_epoch
    ON documents(doc_date_epoch_ms) WHERE doc_date_epoch_ms IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_docs_cat_date
    ON documents(meta_category COLLATE NOCASE, doc_date_epoch_ms);
CREATE INDEX IF NOT EXISTS idx_docs_srcid_date
    ON documents(meta_source_id COLLATE NOCASE, doc_date_epoch_ms);
CREATE INDEX IF NOT EXISTS idx_docs_meta_ver
    ON documents(metadata_version);
```

#### 2) 旧单库 `vectors.db`（`SqliteVectorStore.InitializeDatabase`）最小对齐 DDL
在 [SqliteVectorStore.cs:242-253](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteVectorStore.cs#L242-L253) 同理幂等追加：
```sql
ALTER TABLE files ADD COLUMN doc_date_utc TEXT;
ALTER TABLE files ADD COLUMN doc_date_epoch_ms INTEGER;
ALTER TABLE files ADD COLUMN doc_date_source TEXT;
ALTER TABLE files ADD COLUMN meta_category TEXT;
ALTER TABLE files ADD COLUMN meta_source_id TEXT;
CREATE INDEX IF NOT EXISTS idx_files_date_epoch ON files(doc_date_epoch_ms);
```

### 4.2 存量无损迁移与后台回填机制（破解 `SourceRevision` 跳过陷阱）
如第 2.1 节核实，`KnowledgeBaseSyncWorker.cs:258` 在常规增量同步时会因 `SourceRevision` 未变而跳过文件。若不处理，已入库的老文档 `doc_date_epoch_ms` 将长期为 `NULL`。
- **两段式零阻塞回填策略**：
  1. **即时兜底（Schema 迁移期，< 50ms）**：仅对 `metadata_version = 0` 的行，不做磁盘 I/O，在后台 Worker 首次唤醒时按批（200 篇/批）优先读取磁盘文件解析 Frontmatter（仅读前 8KB 头部流，避免全文件读取与重切片/重算向量！）；若物理文件不可达，则按 `source_key` 路径日期 → `source_revision` 中的 UTC ticks 兜底回填，并将 `metadata_version = 1`。
  2. **原子生效**：元数据回填**不修改 `chunks` 与 `chunk_vectors`**，仅 `UPDATE documents SET ...` 并推进 `read_revision` 与触发 `InMemoryTensorProjectionPool.Invalidate()`（轻量刷新投影池元数据列），**零重切片、零重算 Embedding、零重建 FTS5**。
  3. **显式触发入口**：在 `KnowledgeBaseSyncWorker` 中支持 `metadata_version < CurrentMetadataVersion` 作为断点快照的补齐条件；同时提供运维端点 `POST /api/knowledge-bases/{id}/metadata/backfill` 供人工触发。

### 4.3 混合检索、FTS5、SIMD 向量池与重排全链路协同

#### 核心问题与架构解法：选择性自适应召回（Selectivity-Aware Recall）
当请求携带 `dateFrom/dateTo/category/sourceId`（统一封装为 `DocumentMetadataFilter`）时，不同查询的选择性差异极大（可能命中 10 篇，也可能命中 50,000 篇）。

```mermaid
sequenceDiagram
    participant Caller as API / MCP / UI
    participant KBSS as KnowledgeBaseSearchService
    participant Store as SqliteKnowledgeBaseStore
    participant Pool as InMemoryTensorProjectionPool
    participant Rerank as IRerankService (可选)

    Caller->>KBSS: SearchAsync(query, dateFrom, dateTo, category, sourceId, enableRerank)
    KBSS->>KBSS: DateRangeFilterNormalizer 校验与 UTC 归一化
    par 跨库扇出 (最多 8 库)
        KBSS->>Store: RecallAsync(RecallRequest + MetadataFilter)
        Store->>Store: 1. 构造 metadata SQL 子句 + 估算匹配文档基数<br/>(SELECT id FROM documents WHERE ... LIMIT 257)
        alt 匹配文档数 == 0
            Store-->>KBSS: 快速短路返回空快照 (0ms FTS/SIMD 零开销)
        else 匹配文档数 <= 256 (高选择性/窄日期窗口)
            Store->>Store: 2a. FTS5 走文档集预过滤通道 (temp table / IN)<br/>彻底消除两阶段 LIMIT 候选饥饿
            Store->>Pool: 2b. SIMD 投影池按 DocDateEpochMs/Category/SourceId O(1) 过滤
        else 匹配文档数 > 256 (宽日期窗口)
            Store->>Store: 2a. FTS5 走两阶段 CROSS JOIN + metadata WHERE 子句<br/>候选窗口 80->320->1280->2000 自适应放大
            Store->>Pool: 2b. SIMD 投影池按列式数组 O(1) 过滤
        end
        Store->>Store: 3. 库内早停 / Context-IDF 二跳 (均携带过滤子句) / Z-Score 融合
        Store-->>KBSS: RecallSnapshot (含 DocDateUtc, Category, SourceId)
    end
    KBSS->>KBSS: 跨库 RRF 融合 + 分层反馈加权
    opt enableRerank == true 且 hits.Count > 1
        KBSS->>Rerank: RerankBatchAsync(query, topM 候选正文)
        Rerank-->>KBSS: 精排重打分结果
    end
    KBSS-->>Caller: KnowledgeBaseSearchResponse (含 appliedFilters 与文档元数据)
```

#### 关键子模块协同细节
1. **FTS5 词法召回防饥饿与防规划器反转**：
   - **高选择性分支（`matchedDocIds.Count <= 256`）**：复用 `SqliteKnowledgeBaseStore.cs:1845` 已验证的 `documentScoped` 路径（`c.document_id IN (...)` 或 `TEMP TABLE filtered_kb_documents WITHOUT ROWID`），直接限定在目标文档切片内执行 `fts_chunks_lexical MATCH @match`。即使查询词是全库高频词，也能 100% 召回窄日期窗口内的所有相关切片，耗时在毫秒级。
   - **宽窗口分支（`matchedDocIds.Count > 256`）**：保留 `BuildLexicalRecallSql` 的 `CROSS JOIN` 防反转结构（[SqliteKnowledgeBaseStore.cs:1968-1989](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L1968-L1989)），在最外层 `WHERE` 追加 `metadataClause`，并同步追加到 `ExecuteLikeFallbackAsync`、`CollectByBoundedPrefetchAsync` 与 Context-IDF 第二跳 `ExecuteLexicalQueryInternalAsync`（[SqliteKnowledgeBaseStore.cs:2466](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2466)），杜绝二跳/降级通道越界泄漏区间外文档。
2. **`InMemoryTensorProjectionPool` 零 I/O 列式过滤**：
   - 在 `TensorSnapshot`（[InMemoryTensorProjectionPool.cs:27-75](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/InMemoryTensorProjectionPool.cs#L27-L75)）中新增 3 个平行数组：
     - `public readonly long[] DocDateEpochMs;`（`long.MinValue` 表示 `NULL`）
     - `public readonly string?[] Categories;`
     - `public readonly string?[] SourceIds;`
   - 在 `TryScanSimd` 循环内（[InMemoryTensorProjectionPool.cs:187-198](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/InMemoryTensorProjectionPool.cs#L187-L198)），在调用 `TensorPrimitives.CosineSimilarity` 之前执行 O(1) 整数区间与大小写不敏感字符串比对，不满足即 `continue`；既避免无效 SIMD 计算，又保证 `TopK` 全部来自合法过滤集合。
   - **注意空结果短路**：当过滤后 `scoredList.Count == 0` 时，`TryScanSimd` 应返回 `true`（表示 SIMD 已完成精确扫描且结果为空），而**不能**让调用方误以为投影池未命中而回退全表 SQLite 扫描（修正 [SqliteKnowledgeBaseStore.cs:2527](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L2527) 中 `if (simdItems.Count > 0)` 的判断，改为判断 `bool simdScanned`）。
3. **重排（Rerank）协同**：
   - 在 `KnowledgeBaseSearchService` 可选注入 `Lazy<IRerankService?>`，为 `KnowledgeBaseSearchRequest` 新增可选 `bool? EnableRerank = null` 与 `int? RerankTopN = null`；当启用重排时，仅对已通过日期/元数据过滤并完成跨库 RRF 融合的 Top-M（如 `Math.Min(40, Math.Max(topK * 3, 20))`）候选执行 `RerankBatchAsync`，保留降级保护（模型未就绪时回退 RRF 顺序并在 `warnings` 标注）。
   - 在旧路径 `SearchService.cs:1065`（`RecallFromKnowledgeBasesAsync`）中透传 `request.Filters` 到 `CrossKnowledgeBaseSearchRequest`，并在 `SearchService.ApplyFilters`（`SearchService.cs:1426`）补齐 `DateRange` / `Category` / `SourceId` 过滤兜底，确保 `POST /api/ai/query` 与 `POST /api/knowledge-base-search` 行为一致。

---

## 5. REST API、MCP 工具与前端筛选 UI 契约

### 5.1 统一过滤契约（后端值对象）
```csharp
public sealed record DocumentMetadataFilter(
    DateTime? DateFromUtc = null,
    DateTime? DateToUtc = null,
    string? Category = null,
    string? SourceId = null,
    IReadOnlyList<string>? Tags = null)
{
    public bool IsEmpty =>
        !DateFromUtc.HasValue && !DateToUtc.HasValue &&
        string.IsNullOrWhiteSpace(Category) &&
        string.IsNullOrWhiteSpace(SourceId) &&
        (Tags == null || Tags.Count == 0);
}
```

### 5.2 REST API 契约演进

#### 1) `POST /api/knowledge-base-search`（主检索端点）
在 `KnowledgeBaseSearchRequest`（[KnowledgeBaseSearchContracts.cs:118-131](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchContracts.cs#L118-L131)）新增可选字段（向后兼容，全可空）：
```json
{
  "query": "Rust 异步运行时性能回归",
  "mode": "hybrid",
  "knowledgeBaseIds": ["kb_signal_watch"],
  "topK": 10,
  "dateFrom": "2026-12-24",
  "dateTo": "2026-12-31",
  "category": "engineering",
  "sourceId": "hackernews",
  "enableRerank": true
}
```
响应 `KnowledgeEvidenceHit` 与 `RecallItem` 新增可选只读元数据字段：
```json
{
  "citationRef": { "knowledgeBaseId": "kb_signal_watch", "documentId": "d01", "chunkId": "c05", "documentVersion": 1, "digest": "a1b2c3d4e5f60708" },
  "title": "Tokio 调度器尾延迟分析",
  "sourceKey": "2026-12-28/hn-tokio-tail-latency.md",
  "docDateUtc": "2026-12-28T06:15:00Z",
  "docDateSource": "frontmatter",
  "category": "engineering",
  "sourceId": "hackernews",
  "score": 0.9124,
  "channels": ["lexical", "vector"]
}
```

#### 2) `POST /api/ai/query`（兼容检索端点）
扩展 `SearchFilter`（[QueryModels.cs:346-352](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Models/QueryModels.cs#L346-L352)）：
- 保留 `DateRange`（`Start`/`End`），同时新增 `Category`（`string?`）与 `SourceId`（`string?`），并在 `AIQueryRequest` 支持顶层或 `filters` 嵌套传入（推荐统一收敛到 `filters`，不保留冗余双轨解析壳）。

#### 3) `GET /api/knowledge-bases/{id}/documents`（文档列表端点）
在 [KnowledgeBasesController.cs:805-828](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs#L805-L828) 新增查询参数：
`?dateFrom=2026-12-24&dateTo=2026-12-31&category=engineering&sourceId=hackernews`，便于前端与 Agent 按时间窗口列出归档文档清单（无需提供关键词即可浏览周期内全部归档）。

### 5.3 MCP 工具契约演进
在 [RagSearchTools.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/RagSearchTools.cs#L37-L75)（`knowledge_search`、`lexical_search`、`semantic_search`、`hybrid_search`）、[KnowledgeBaseMcpTools.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Host/ReferenceRAG.ApiHost/McpTools/KnowledgeBaseMcpTools.cs#L91-L100)（`knowledge_base_search`）及 `KnowledgeFileTools.cs`（`list_files`）统一追加以下可选参数：

| 参数名 | 类型 | 说明与校验规则（统一走 `McpInputAdapters.ParseDateRange`） |
| :--- | :--- | :--- |
| `dateFrom` | `string?` | 起始日期（含），支持 `YYYY-MM-DD` 或 ISO-8601 UTC/带偏移时间戳；非法格式返回 `invalid_argument` |
| `dateTo` | `string?` | 截止日期（含），纯日期自动展开至当日 `23:59:59.999Z`；若 `dateFrom > dateTo` 返回 `invalid_argument` |
| `category` | `string?` | 文档 Frontmatter 分类精确匹配（忽略大小写，最大 128 字符） |
| `sourceId` | `string?` | 文档 Frontmatter `source_id` 精确匹配（忽略大小写，最大 128 字符） |

同时在 `McpResultContracts.cs` 中为 `KnowledgeBaseSearchResult`、`ListFilesResult` 同步补充 `appliedFilters` 与 `docDateUtc/docDateSource/category/sourceId` 字段，确保 MCP `outputSchema` 与运行时 JSON 严格一致。

### 5.4 前端检索 UI 契约（Vue 3 + Naive UI 免构建架构）
在 [Search.js](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Search.js) 与 [lexical-search-template.js](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/lexical-search-template.js) 中做最小模块化扩展：
1. **筛选控件**：
   - 使用 Naive UI `n-date-picker`（`type="daterange"`, `value-format="yyyy-MM-dd"`, `clearable`），内置快捷范围：`近 7 天`、`近 30 天`、`本月`。
   - 高级筛选折叠区内新增 `category`（`n-input`，支持清空）与 `sourceId`（`n-input`，支持清空）过滤框。
   - 重置按钮（`handleReset`）同步清空日期范围、分类与 `sourceId`。
2. **请求组装**：扩展 `knowledgeBaseRequest(query, ids, topK, mode, folders, documentIds, filters)`，仅当值非空时写入 `dateFrom`、`dateTo`、`category`、`sourceId`。
3. **结果卡片展示**：在 `knowledgeBaseResponse` 映射 `docDateUtc`、`docDateSource`、`category`、`sourceId`，在每条命中卡片标题行展示紧凑日期标签（如 `2026-12-28`，tooltip 注明来源 `frontmatter`/`path`/`mtime`）与分类/来源 Tag。
4. **前端质量门禁**：变更后必须通过 `node Business/ReferenceRAG.Business/wwwroot/check.mjs` 与 `node --test Business/ReferenceRAG.Business/wwwroot/tests/*.test.mjs`。

---

## 6. 与 `signal-watch` 归档目录协同的端到端流程

> **说明**：以下目录布局与 Frontmatter 约定基于常见信号监测归档模式及需求说明，联调前需核对 `signal-watch` 实际落盘路径与字段名。

### 6.1 归档目录约定示例
```text
/data/archives/signal-watch/
├── 2026-12-28/
│   ├── hn-tokio-tail-latency.md
│   └── arxiv-rag-date-filtering.md
└── 2026-12-29/
    └── github-release-dotnet10.md
```
典型 Markdown 文件头：
```markdown
---
title: "Tokio 调度器尾延迟分析"
date: 2026-12-28T06:15:00Z
category: engineering
source_id: hackernews
tags: [rust, async, performance]
---
正文内容...
```

### 6.2 端到端协同工作流
1. **知识库挂载与增量同步**：
   - 在 ReferenceRAG 创建独立知识库（如 `kb_signal_watch`，推荐 `Hybrid` 模式，资源受限环境可选 `PureLexical`），绑定 `LocalFolderConnector` 指向 `/data/archives/signal-watch`（`filePattern: "*.md"`）。
   - `signal-watch` 每日落盘新 Markdown 后，通过 ReferenceRAG 定时同步或 `POST /api/knowledge-bases/kb_signal_watch/jobs` 触发增量同步：`KnowledgeBaseSyncWorker` 自动解析 YAML Frontmatter（优先 `date`，缺省自动从目录 `2026-12-28` 抽取，再次由 `mtime` UTC 兜底），写入 `documents` 结构化列并更新 FTS5/向量投影池。
2. **Agent 周期性检索与归纳（周报/专题复盘）**：
   - **步骤 A（宏观盘点）**：Agent 调用 MCP `list_files(knowledgeBaseId="kb_signal_watch", dateFrom="2026-12-24", dateTo="2026-12-31", category="engineering")`，获取本周工程类归档清单与总量。
   - **步骤 B（主题混合检索）**：Agent 调用 MCP `knowledge_search`：
     ```json
     {
       "query": "调度器 尾延迟 性能优化",
       "mode": "hybrid",
       "knowledgeBaseIds": "[\"kb_signal_watch\"]",
       "dateFrom": "2026-12-24",
       "dateTo": "2026-12-31",
       "category": "engineering",
       "sourceId": "hackernews",
       "topK": 15
     }
     ```
   - **步骤 C（精确证据回读与归纳）**：Agent 取高分命中的 `citationRef` 批量调用 `read_evidence(citations=...)` 获取未截断正文与精确行号，输出带日期、来源与行号引用的结构化周报，彻底避免混入历史年份过时信号。

### 6.3 脱敏 HTTP 调用示例
```bash
curl -X POST "http://127.0.0.1:5000/api/knowledge-base-search" \
  -H "Authorization: Bearer sk-proj-test-secret-key-1234567890" \
  -H "Content-Type: application/json" \
  -d '{
    "query": "调度器尾延迟优化",
    "mode": "hybrid",
    "knowledgeBaseIds": ["kb_signal_watch"],
    "dateFrom": "2026-12-24",
    "dateTo": "2026-12-31",
    "category": "engineering",
    "sourceId": "hackernews",
    "topK": 10
  }'
```

---

## 7. 性能、边界、安全影响评估

### 7.1 性能影响（基于源码结构的理论估算，非实测值）
- **写入/同步路径**：Frontmatter 仅扫描文首 ≤ 8KB，单文件解析耗时预期 `< 0.1ms`；对 `documents` 增加 3 个 B-Tree 索引会略微增加单文档提交写入开销（预期 `< 0.5ms/doc`），远低于分块与 Embedding 耗时。
- **内存占用（`InMemoryTensorProjectionPool`）**：10 万切片规模下，新增 `long[] DocDateEpochMs` 仅占 `~800KB`；`Categories` 与 `SourceIds` 采用字符串驻留（同批去重复用引用），内存增量预期 `< 2MB`。
- **查询延迟**：
  - 零匹配日期区间：B-Tree 索引计数查询 `< 1ms` 即短路返回，跳过 FTS5 与 SIMD。
  - 窄日期窗口（≤ 256 篇）：文档预过滤 FTS5 + SIMD 列式过滤，延迟预期低于全库无过滤查询。
  - 宽日期窗口：与现有两阶段 FTS5 / SIMD 持平，过滤判断为纯内存整数比较，开销可忽略。

### 7.2 边界与异常矩阵

| 场景 | 预期行为 | 失败风险与防护 |
| :--- | :--- | :--- |
| `dateFrom > dateTo` | 返回 `400 Bad Request` / MCP `invalid_argument` | 入口处 `DateRangeFilterNormalizer` 统一拦截 |
| 非法日期字符串（如 `2026-02-30`、`yesterday`） | 返回 `400` / `invalid_argument`，附带合法格式示例 | 拒绝静默忽略，防止调用方误以为已按日期过滤 |
| 无日期文档遇到日期过滤 | 被严格排除 | `doc_date_epoch_ms IS NOT NULL` 与 `long.MinValue` 哨兵保护 |
| 损坏 YAML Frontmatter（未闭合 `---` 或非法字符） | 降级跳过 Frontmatter，继续走 Path → Mtime | 绝不抛未捕获异常阻塞整批同步 |
| 跨库扇出时部分库尚未完成存量元数据回填 | 已回填库正常命中，未回填库若存在 `metadata_version = 0` 文档，在 `warnings` 追加 `{kbId}: metadata_backfill_pending` 并异步触发回填信号 | 可观测、不静默误导、不阻塞读线程 |
| `documentIds` 与 `dateFrom/dateTo` 同时传入 | 取逻辑交集（AND），若指定文档不在日期范围内则不返回 | 保持所有过滤条件均为严格交集语义 |

### 7.3 安全与权限边界
- **SQL 注入防护**：所有日期、分类、`sourceId` 条件一律使用 `SqliteParameter` 绑定，严禁字符串拼接用户输入。
- **鉴权优先级**：API Key 对应的 `AuthorizedKnowledgeBaseIds` 与 `AuthorizeDocument` 权限校验（[KnowledgeBaseSearchService.cs:190-204](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs#L190-L204)）始终与元数据过滤取**严格交集**，任何元数据过滤均不能绕过目录/知识库访问边界；无权访问的文档不得通过日期计数或错误提示泄露存在性。
- **Frontmatter 长度与 DoS 防护**：解析器硬限读取前 8KB / 128 行，单字段值截断至 128 字符，Tags 上限 32 个，防止恶意超大 YAML 头导致内存膨胀。

---

## 8. 分阶段实施路线

| 阶段 | 核心交付物 | 关键修改范围（仅规划，未执行） | 预计工作量 |
| :--- | :--- | :--- | :--- |
| **Phase 1：元数据提取与 Schema 迁移** | `YamlFrontmatterParser`、`DocumentMetadataExtractor`（三层策略链）、UTC 归一化工具；`kb.db` 与 `vectors.db` 幂等 DDL；`IndexBatch` & `KnowledgeBaseSyncWorker` 写入元数据；后台元数据回填信号 | `Infrastructure/.../DocumentExtraction`、`Infrastructure/.../KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs`、`Infrastructure/.../KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs`、`Infrastructure/.../Database/SqliteVectorStore.cs` | 1.5–2 天 |
| **Phase 2：存储层检索下推与投影池改造** | `DocumentMetadataFilter`；选择性自适应 FTS5 通道（防窄窗口饥饿）+ LIKE 降级/二跳同步过滤；`InMemoryTensorProjectionPool` 列式数组与 `simdScanned` 修正；`KnowledgeBaseSearchService` 透传与可选 `IRerankService` 衔接；`SearchService.ApplyFilters` 补齐 | `SqliteKnowledgeBaseStore.cs`、`InMemoryTensorProjectionPool.cs`、`KnowledgeBaseSearchContracts.cs`、`KnowledgeBaseSearchService.cs`、`SearchService.cs` | 2 天 |
| **Phase 3：REST API 与 MCP 工具契约** | `KnowledgeBaseSearchController`、`KnowledgeBasesController.GetDocuments`、`AIQueryController`；`RagSearchTools`、`KnowledgeBaseMcpTools`、`KnowledgeFileTools`、`McpInputAdapters`、`McpResultContracts` | `Host/ReferenceRAG.ApiHost/Controllers/`、`Host/ReferenceRAG.ApiHost/McpTools/` | 1 天 |
| **Phase 4：前端 UI 与 `signal-watch` 联调验收** | `Search.js`、`lexical-search-template.js` 日期选择器与元数据标签展示；前端单测 + `check.mjs`；全套 xUnit 单元/集成测试与 `signal-watch` 端到端联调 | `Business/ReferenceRAG.Business/wwwroot/app/views/`、`tests/ReferenceRAG.Tests/` | 1–1.5 天 |

---

## 9. 可测验收标准（输入 / 预期 / 失败判据）

| 编号 | 验收场景 | 输入 | 预期结果 | 失败判据 |
| :--- | :--- | :--- | :--- | :--- |
| **AC-01** | 日期提取优先级与 UTC 归一化 | 3 篇 MD：① 含 `date: 2026-12-28T08:00:00+08:00`；② 无 Frontmatter，路径 `2026-12-27/note.md`；③ 无 Frontmatter 无路径日期，`mtime = 2026-12-26T10:00:00Z` | ① `2026-12-28T00:00:00Z` (`frontmatter`)；② `2026-12-27T00:00:00Z` (`path`)；③ `2026-12-26T10:00:00Z` (`mtime`) | 任一优先级错位、使用了本地时区而非 UTC、或 Frontmatter 损坏导致同步报错 |
| **AC-02** | 窄日期窗口防 FTS5 召回饥饿 | 同库写入 3,000 篇含高频词 `"benchmark"` 的 2025 年旧文档 + 5 篇含 `"benchmark"` 的 `2026-12-28` 新文档；检索 `query="benchmark", dateFrom="2026-12-27", dateTo="2026-12-29", mode="lexical", topK=10` | 稳定召回全部 5 篇 2026-12-28 文档，且 0 篇 2025 年文档混入 | 返回 0 条或少于 5 条（召回饥饿），或混入 2025 年文档 |
| **AC-03** | 混合检索 + SIMD 投影池 + 重排协同 | 向量库已加载至 `InMemoryTensorProjectionPool`；检索 `mode="hybrid", dateFrom="2026-12-24", dateTo="2026-12-31", category="engineering", sourceId="hackernews", enableRerank=true` | 词法与向量通道均仅返回匹配日期/分类/来源的切片，Rerank 仅对区间内候选打分，响应包含 `docDateUtc`/`category`/`sourceId` | 向量通道返回区间外文档、空结果时错误回退全表扫描、或 Rerank 候选含越界文档 |
| **AC-04** | 纯日期闭区间与非法入参校验 | ① `dateFrom="2026-12-28", dateTo="2026-12-28"` 查 `2026-12-28T18:30:00Z` 文档；② `dateFrom="2026-12-31", dateTo="2026-12-01"`；③ `dateFrom="not-a-date"` | ① 成功命中当日带时间戳文档；②③ 均返回 `400`（REST）或 `invalid_argument`（MCP） | ① 漏召回当日非零点文档；②③ 未拦截或返回 `500` |
| **AC-05** | 存量旧库无损升级与回填 | 打开不含新列的旧 `kb.db` 快照启动服务并执行一次检索 + 后台回填 | 启动自动幂等加列无报错；检索不阻塞；回填完成后老文档具备 `doc_date_utc` 且原有 `chunks`/`chunk_vectors` 数量与哈希零变化 | 启动抛 `SqliteException`、读请求阻塞在回填上、或触发全量重切片/重算向量 |
| **AC-06** | MCP 工具与前端 UI 门禁 | 运行 `dotnet test` 新增用例、`node Business/ReferenceRAG.Business/wwwroot/check.mjs`、`node --test Business/ReferenceRAG.Business/wwwroot/tests/*.test.mjs` | 全部测试通过，`check.mjs` 0 错误；UI 选择日期范围后请求体正确携带 `dateFrom`/`dateTo` 且结果卡片渲染日期徽标 | 任一单测或 AST 检查失败、或重置按钮未清空筛选条件 |

---

## 10. 回退策略

| 维度 | 具体设计 |
| :--- | :--- |
| **触发条件** | 1) 存量库上线后出现 `SqliteException` / 索引锁定超时；<br>2) 带日期过滤的混合检索 P95 延迟退化超过基线 3 倍或出现召回准确率回归；<br>3) Frontmatter 解析导致特定业务 Markdown 切片行号漂移。 |
| **回退操作** | 1) **代码级回退**：回滚应用二进制/镜像至发布前版本（或关闭配置开关 `Search.EnableMetadataFilterPushdown = false` 仅停用过滤下推与 Frontmatter 剥离）；<br>2) **数据库零操作兼容**：SQLite `documents` / `files` 新增列均为可空或带 `DEFAULT 0`，旧版本 SQL 显式列出列名（如 `SqliteKnowledgeBaseStore.cs:1428`），**无需执行 `DROP COLUMN` 或重建 `kb.db`**，旧版二进制可直接无损读取已加列的数据库；<br>3) 如需清理新增索引释放磁盘，可在停机窗口执行 `DROP INDEX IF EXISTS idx_docs_date_epoch; DROP INDEX IF EXISTS idx_docs_cat_date; DROP INDEX IF EXISTS idx_docs_srcid_date; DROP INDEX IF EXISTS idx_docs_meta_ver;`。 |
| **恢复验证** | 1) 验证 `GET /api/knowledge-bases` 与不带日期参数的 `POST /api/knowledge-base-search` 返回 200 且结果集与基线一致；<br>2) 验证 `PRAGMA integrity_check` 返回 `ok` 且 `chunks` / `chunk_vectors` 行数与回退前一致；<br>3) 检查服务日志无 `SqliteException` 与 `IncompleteVectorCoverageException` 异常尖刺。 |
