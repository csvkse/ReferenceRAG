# 分段策略与设置页分段配置统一调研与架构设计

> [!NOTE]
> 本文档基于只读源码核实编写，严格遵循仓库凭据安全规范（无任何真实密钥或线上敏感信息）。  
> 核心目标：解决「设置页分段配置（`ChunkingConfig`）」与「知识库分段规格（`chunking_specs`）」双轨脱节、`spec_chunk_<kbId>` 匿名快照不可读、重名预设无法区分以及规格详情不可见的问题。

---

## 1. 真实入口核实与现状诊断

经源码核实，当前系统中分段配置存在**两套并行模型**：

1. **设置页全局配置轨道（`ObsidianRagConfig.Chunking`）**
   - **前端入口**：`Business/ReferenceRAG.Business/wwwroot/app/views/Settings.js`（`检索与分段` Tab，绑定 `config.chunking`：`mode`、`adaptiveStrategyType`、`adaptiveLevel`、`maxTokens`、`minTokens`、`overlapTokens`、`targetWindowUtilizationPercent`、`preserveCodeBlocks`、`preserveHeadings`）。
   - **后端落盘**：`ConfigManager` 读写全局配置 JSON（`appsettings.json` / 运行时配置）。
   - **实际作用**：仅在 `KnowledgeBaseService.CreateKnowledgeBaseAsync`（`Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseService.cs:158-177`）创建**非纯词法**且未指定预设的知识库时，读取一次 `config.Chunking` 并**固化快照**为 `spec_chunk_<kbId>` 存入 `chunking_specs` 表；此后修改设置页对任何存量知识库均不生效。

2. **知识库分段规格轨道（`CatalogStore.chunking_specs`）**
   - **存储表**：`Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs:67-93` 定义 `chunking_specs` 表，并预置 7 条内置种子：
     - `spec_chunk_default`（`Balanced / Level2 / Max=512 / Min=50 / Overlap=50 / Util=70%`）
     - `spec_chunk_code_first`（`CodeFirst / Level2 / Max=1024 / Min=60 / Overlap=80 / Util=75%`）
     - `spec_chunk_precision_dense`（`PrecisionDense / Level2 / Max=256 / Min=30 / Overlap=30 / Util=80%`）
     - `spec_chunk_narrative`（`DeepNarrative / Level2 / Max=1500 / Min=100 / Overlap=150 / Util=70%`）
     - `spec_chunk_lexical_paragraph`（`DiscourseParagraph / Level2 / Max=800 / Min=80 / Overlap=0 / Util=80%`）
     - `spec_chunk_lexical_dense`（`SlidingWindow / Level2 / Max=400 / Min=50 / Overlap=40 / Util=75%`）
     - `spec_chunk_lexical_code`（`CodeFirst / Level2 / Max=1200 / Min=100 / Overlap=0 / Util=85%`）
   - **已有 CRUD API**：`Host/ReferenceRAG.ApiHost/Controllers/KnowledgeBasesController.cs:348-398` 已提供完整的 `GET/POST/PUT/DELETE /api/knowledge-bases/chunking-specs` 端点；`/{id}/rechunk` 端点调用 `KnowledgeBaseService.TriggerRechunkAsync`。
   - **前端展示缺陷**（`Business/ReferenceRAG.Business/wwwroot/app/views/KnowledgeBases.js:299-304, 2327-2335`）：
     - `chunkingSpecOptions` 仅渲染 `${StrategyType} (${Mode})`，导致 `spec_chunk_code_first`（1024/80）与 `spec_chunk_lexical_code`（1200/0）在下拉框中完全同名（均为 `CodeFirst (Adaptive)`）。
     - `当前分段规格` 仅以 `<n-tag>` 渲染原始 ID（如 `spec_chunk_lexical_paragraph` 或 `spec_chunk_<kbId>`），用户无法查看 `MaxTokens`、`OverlapTokens`、`AdaptiveLevel` 等实际参数。

---

## 2. 五维模型定界与非目标（Non-Goals）

### 2.1 五维模型定界

| 维度 | 界定内容 |
| --- | --- |
| **操作 (Action)** | 查询规格详情、统一管理/编辑自定义规格、指派全局默认规格（向量/纯词法）、创建或重切知识库时选择规格并预览参数对比、安全删除未被引用的自定义规格。 |
| **对象 (Object)** | `ChunkingSpec`（统一元数据含 `DisplayName`、`Description`、`IsBuiltin`）、全局默认指派键（存入 `CatalogStore.component_configs` 的 `chunking.defaults`）、`KnowledgeBaseDefinition.ChunkingSpecId` 绑定关系。 |
| **范围 (Scope)** | 覆盖 `CatalogStore`、`KnowledgeBaseService`、`KnowledgeBasesController`、`Settings.js`（检索与分段）、`KnowledgeBases.js`（创建/详情/重新分段弹窗）。 |
| **表达 (Presentation)** | 下拉选项采用「中文名称 + 策略标识 + 核心参数摘要」（如 `段落自然凝聚 (DiscourseParagraph) · 800 tokens / 重叠 0 / Level2`）；规格详情支持展开/悬停参数面板；历史 `spec_chunk_<kbId>` 仅在当前绑定库详情中可读展示，不污染全局预设下拉框。 |
| **上下文 (Context)** | 与现有 `EmbeddingSpec` 模型上限守卫（`ValidateChunkingSpecAgainstModelAsync`）、`KnowledgeBaseJobCoordinator` 单库任务互斥锁、以及 `DesiredConfigRevision / EffectiveConfigRevision` 漂移状态机保持兼容。 |

### 2.2 非目标（Non-Goals）

- **不做文档级独立分段覆盖**：不引入单个文件独立 `ChunkingSpecId`（与当前单库统一契约冲突，且增加 `chunks` 一致性复杂度）。
- **不强制重切存量知识库**：统一规格模型与修改全局默认指派时，**绝不**静默触发已有知识库重切或向量重建；存量 `spec_chunk_<kbId>` 继续保持可用。
- **不修改核心分块算法实现**：复用 `AdaptiveStrategyFactory` 及其现有 6 种策略逻辑，不重写分词/语法块切分器。

---

## 3. 业界主流方案对比与 ADR 取舍

### 3.1 业界方案对比

| 方案 | 典型代表 | 分段配置模型 | 优点 | 缺点 |
| --- | --- | --- | --- | --- |
| **数据集蓝图 + 文档覆盖** | **Dify** | 创建 Dataset 时选定通用/父子分段参数作为蓝图，允许按文档微调 | 直观、灵活、支持长短上下文分离 | 跨库复用预设较弱，无统一规格字典 |
| **模板驱动解析管道** | **RAGFlow** | 按文档类型（论文/手册/财报/通用）绑定解析与分段模板 | 结构化文档解析精度极高 | 模板与解析器强耦合，用户自定义门槛高 |
| **全局参数 + 匿名快照（现状）** | **ReferenceRAG (旧)** | 设置页管全局默认，KB 建库时生成 `spec_chunk_<kbId>` | 新建库免配置 | 双轨割裂、匿名快照不可读、重名预设无法区分 |
| **统一规格库 + 默认指派（目标）** | **ReferenceRAG (新)** | `chunking_specs` 作为唯一规格库，设置页管规格库与默认指派 | 单一数据源、可命名复用、参数全透明、零同步漂移 | 需兼容历史 `spec_chunk_<kbId>` 展示过滤 |

### 3.2 架构决策记录（ADR）

- **ADR-01：以 `CatalogStore.chunking_specs` 作为唯一数据源（Single Source of Truth）**
  - **决策**：新建知识库与重新分段统一绑定 `chunking_specs` 中的规格 ID，不再从 `ObsidianRagConfig.Chunking` 静默生成 `spec_chunk_<kbId>` 匿名快照。
  - **理由**：消除“设置页改了不生效、知识库里看不到参数”的认知割裂，复用已有的 `chunking_specs` 表与 REST CRUD 端点。
- **ADR-02：全局默认规格指派复用 `CatalogStore.component_configs`**
  - **决策**：使用 `CatalogStore.GetComponentConfigAsync("chunking.defaults")` / `SaveComponentConfigAsync` 存储 `{ defaultDenseSpecId, defaultLexicalSpecId }`。
  - **理由**：`component_configs` 表与版本自增逻辑已就绪（`CatalogStore.cs:974-1010`），无需改动 `appsettings.json` 结构或新增表迁移。
- **ADR-03：历史 `spec_chunk_<kbId>` 采取“详情解析、下拉隐藏、禁止新建”**
  - **决策**：列表接口支持 `?includeLegacySnapshots=false`（默认隐藏 `IsLegacySnapshot == true` 的历史快照），但 `GET /chunking-specs/{specId}` 与 KB 详情页仍完整解析并展示其参数。
  - **理由**：零迁移风险保护存量库，同时保持全局预设列表整洁。

---

## 4. 逻辑边界、性能分析与设计模式

### 4.1 边界条件与异常判定表

| 场景 | 边界条件 | 预期行为 |
| --- | --- | --- |
| **空值 / 缺失** | `kb.ChunkingSpecId` 为空或指向不存在的规格 | 回退解析 `spec_chunk_default`（纯词法回退 `spec_chunk_lexical_paragraph`），并在详情标记「已回退默认规格」。 |
| **并发 / 互斥** | 同库正在执行 `Rechunk` 或 `Sync` 时触发变更规格 | `KnowledgeBaseJobCoordinator.TryBeginJob` 返回冲突，API 返回 `409 Conflict` 并提示当前进行中作业 ID。 |
| **乱序 / 漂移** | `Rechunk` 运行期间外部修改了同一自定义 `ChunkingSpec` | `TriggerRechunkAsync` 启动时读取 `ChunkingSpec` 并在作业上下文快照传递；若引用中的自定义规格被编辑，递增引用该规格 KB 的 `DesiredConfigRevision` 触发漂移提示（`PendingReindex`）。 |
| **删除保护** | 删除内置预设（`IsBuiltin == true`）或被任意 KB 引用的规格 | 拒绝删除，返回 `409 Conflict`（内置预设不可删；被引用时列出引用 KB 名称）。 |
| **模型上限守卫** | 选择 `DeepNarrative (1500)` 绑定到 `MaxSeq=512` 的本地嵌入模型 | `ValidateChunkingSpecAgainstModelAsync` 拦截并返回 `400 Bad Request` 明确提示模型物理窗口上限。 |
| **取消 / 回退** | `TriggerRechunkAsync` 作业在执行中取消或失败 | `EffectiveConfigRevision` 保持不变，状态机保留 `ConfigDrifted`，支持再次重试或切回原规格。 |

### 4.2 性能瓶颈与资源复用

- **复用现有基础设施**：
  - 后端：`CatalogStore`（`chunking_specs` + `component_configs`）、`KnowledgeBasesController`（已有 5 个 `chunking-specs` 端点）、`AdaptiveStrategyFactory`。
  - 前端：`Naive UI`（`n-select` 支持 `renderLabel` 渲染双行描述、`n-descriptions`、`n-tag`、`n-tooltip`），无需引入任何新第三方 npm/NuGet 包。
- **性能**：`ListChunkingSpecsAsync` 全表仅 7~20 行，SQLite 单次查询 < 1ms；`Settings.js` 与 `KnowledgeBases.js` 共享内存缓存列表，无额外渲染瓶颈。

### 4.3 设计模式选用与“删除实验”

- **边界适配器（Adapter）**：前端 `ChunkingSpecPresenter`（纯函数适配器）+ 后端 `ChunkingSpecView` 映射，将内部字段统一适配为可读标题、参数摘要胶囊与 `IsBuiltin / IsLegacySnapshot / ReferencedKbCount` 视图，隔离旧版快照命名差异。
- **策略模式（Strategy）**：直接复用现有 `IAdaptiveChunkingStrategy` 与 `AdaptiveStrategyFactory`。
- **状态机（State Machine）**：直接复用现有 KB 版本漂移与作业状态机（`Synced -> PendingRechunk -> Running -> Synced / FailedRollback`）。
- **删除实验（防过度设计）**：
  - *如果删除独立的规格同步事件总线？* → 不需要，规格变更只影响新同步或显式 Rechunk，通过 `DesiredConfigRevision` 即可表达漂移。
  - *如果删除为兼容旧快照而建的数据库迁移脚本？* → 不需要，按前缀/标记过滤即可零成本兼容。

---

## 5. 架构与流程建模（Mermaid）

### 5.1 统一数据流与组件关系（C4 Component）

```mermaid
flowchart LR
    UI_Settings["Settings.js\n(规格预设管理 + 默认指派)"] --> API["KnowledgeBasesController\n(/chunking-specs + /defaults)"]
    UI_KB["KnowledgeBases.js\n(创建 / 详情 / 重新分段)"] --> API
    API --> Svc["KnowledgeBaseService\n(模型上限校验 + 互斥调度)"]
    Svc --> Store["CatalogStore (SQLite)\nchunking_specs + component_configs"]
    Svc --> Worker["KnowledgeBaseSyncWorker\n(按绑定 ChunkingSpecId 切片)"]
```

### 5.2 重新分段与规格详情时序（Sequence）

```mermaid
sequenceDiagram
    actor User
    participant KBUI as KnowledgeBases.js
    participant API as KnowledgeBasesController
    participant Svc as KnowledgeBaseService
    participant Cat as CatalogStore

    User->>KBUI: 打开「重新分段」弹窗
    KBUI->>API: GET /api/knowledge-bases/chunking-specs?includeLegacy=false
    API->>Cat: ListChunkingSpecsAsync() + 统计引用计数
    Cat-->>KBUI: 返回带 DisplayName/Description/Params 的规格列表
    KBUI-->>User: 展示「当前规格详情」+ 可区分的下拉选项
    User->>KBUI: 选定目标规格并确认
    KBUI->>API: POST /api/knowledge-bases/{id}/rechunk { targetChunkingSpecId }
    API->>Svc: TriggerRechunkAsync()
    Svc->>Svc: ValidateChunkingSpecAgainstModelAsync + TryBeginJob
    Svc->>Cat: 更新 KB.ChunkingSpecId & DesiredConfigRevision + 1
    Svc-->>KBUI: 200 OK (JobId)
```

### 5.3 知识库分段配置状态机（State）

```mermaid
stateDiagram-v2
    [*] --> Synced: 绑定 ChunkingSpec 并完成同步
    Synced --> PendingRechunk: 切换 ChunkingSpec / 编辑引用规格\n(DesiredConfigRevision > EffectiveConfigRevision)
    PendingRechunk --> Rechunking: TriggerRechunkAsync 获锁入队
    Rechunking --> Synced: 全部连接器重切完成\n(Effective = Desired)
    Rechunking --> PendingRechunk: 作业取消或失败\n(保留偏离状态，可重试或切回)
```

---

## 6. 接口与 Schema 契约

### 6.1 `chunking_specs` 表扩展字段（向后兼容 `ALTER TABLE`）

```sql
ALTER TABLE chunking_specs ADD COLUMN display_name TEXT NOT NULL DEFAULT '';
ALTER TABLE chunking_specs ADD COLUMN description TEXT NOT NULL DEFAULT '';
ALTER TABLE chunking_specs ADD COLUMN is_builtin INTEGER NOT NULL DEFAULT 0;
```

### 6.2 全局默认指派契约（复用 `component_configs`，key = `chunking.defaults`）

```json
{
  "defaultDenseSpecId": "spec_chunk_default",
  "defaultLexicalSpecId": "spec_chunk_lexical_paragraph"
}
```

### 6.3 API 契约

- `GET /api/knowledge-bases/chunking-specs?includeLegacy=false`
  - 返回 `ChunkingSpecDto[]`：`id`, `displayName`, `description`, `mode`, `strategyType`, `adaptiveLevel`, `maxTokens`, `minTokens`, `overlapTokens`, `targetWindowUtilizationPercent`, `preserveCodeBlocks`, `preserveTables`, `preserveHeadings`, `isBuiltin`, `isLegacySnapshot`, `referencedKbCount`。
- `GET /api/knowledge-bases/chunking-specs/defaults` & `PUT /api/knowledge-bases/chunking-specs/defaults`
  - 读写全局默认向量/纯词法规格 ID（校验目标规格必须存在）。
- `DELETE /api/knowledge-bases/chunking-specs/{specId}`
  - 内置规格或 `referencedKbCount > 0` 时返回 `409 Conflict`。

---

## 7. 分期实施方案、验收矩阵与回退点

### 7.1 分期实施

- **Phase 1（后端契约统一）**：扩展 `ChunkingSpec` 与 `CatalogStore`（`display_name` / `description` / `is_builtin` + 7 条内置预设中文名补齐）；新增 `/chunking-specs/defaults`；`CreateKnowledgeBaseAsync` 改用默认规格 ID 而非生成 `spec_chunk_<kbId>`；删除接口增加内置与引用保护。
- **Phase 2（前端可视化与设置页联动）**：抽离共享 `ChunkingSpecPresenter`；修复 `KnowledgeBases.js` 下拉框重名问题并展示当前/目标规格完整参数；将 `Settings.js`「检索与分段」改造为「分段规格预设管理 + 默认指派」。
- **Phase 3（门禁测试与双端验收）**：补齐 xUnit 契约/并发/删除保护测试与 `check.mjs` + `node --test`，部署 Dev 并在内置浏览器验收。

### 7.2 可测验收矩阵

| 用例 ID | 验证项 | 预期结果 |
| --- | --- | --- |
| **AC-1** | 预设下拉区分度 | 7 个内置预设均显示中文名 + `MaxTokens / Overlap / Level`，两个 `CodeFirst` 清晰可辨。 |
| **AC-2** | 规格详情可见性 | 知识库列表、详情与「重新分段」弹窗均可直接查看当前绑定规格的完整参数；存量 `spec_chunk_<kbId>` 可查看详情但默认不出现在预设下拉框。 |
| **AC-3** | 设置页与新建库联动 | 在设置页将默认纯词法规格改为 `spec_chunk_narrative` 后，新建纯词法知识库直接绑定 `spec_chunk_narrative`，不再生成 `spec_chunk_<kbId>`。 |
| **AC-4** | 删除与并发守卫 | 删除内置预设或被引用规格返回 `409`；重切进行中再次切换返回 `409`。 |
| **AC-5** | 存量库零干扰 | 改造与修改默认指派后，存量 `小说`、`Notes` 等知识库保持原绑定不变，不触发意外重切。 |

### 7.3 回退点（Rollback Points）

- **代码级回退**：按 Phase 独立提交；若 Phase 2 前端联动出现异常，可单独回退前端提交，后端保留兼容 `spec_chunk_default` 与存量 `spec_chunk_<kbId>` 读取能力。
- **数据级回退**：`CatalogStore` 仅增量添加可空/带默认值列与 `component_configs` 键值，不删除或改写任何已有 `chunking_specs` 或 `knowledge_bases` 行，回退旧镜像即可无缝兼容。
