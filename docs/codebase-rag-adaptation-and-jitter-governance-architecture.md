# ReferenceRAG 代码库知识化适配、符号级检索与抖动治理架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）及 `WebToolForLinux/plugins/reference-rag`（宿主插件协同）  
> **前置基础**：[ManagedFileSearchEngine.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/ManagedFileSearchEngine.cs)、[CodeStructureFirstAdaptiveStrategy.cs](file:///data/lwt/works/csharp/web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Chunking/Strategies/CodeStructureFirstAdaptiveStrategy.cs)、[end-to-end-ingestion-to-search-optimization-and-observability-architecture.md](file:///data/lwt/works/csharp/web/ReferenceRAG/docs/end-to-end-ingestion-to-search-optimization-and-observability-architecture.md)  
> **设计目标**：在兼容 Alpine musl 轻量容器、零破坏现有文档/小说检索的前提下，补齐代码库（Source Code Repository）的入库过滤、标识符词法分词、符号级结构切片、双轨混合检索（KB 索引 + 实时文件搜索协同）与全流程抖动治理。

---

## 1. 背景与核心痛点

当前 ReferenceRAG 已具备优秀的文档/长篇小说检索能力（39MB / 19,920 Chunk 单书检索 `5~43ms`）以及独立的实时文件正则搜索引擎（`IFileSearchEngine`），但在将**代码仓库**纳入知识库（KB）时存在 4 个断层：

1. **入口拒收**：`PlainTextDocumentExtractor.SupportedExtensions` 仅含 `.txt/.md/.json/.yaml/.xml/.html/.sql` 等，主流源码后缀（`.cs/.ts/.tsx/.js/.mjs/.py/.go/.rs/.java/.cpp/.h/.sh/.ps1/.dockerfile`）被拒收。
2. **目录噪音与压缩文件炸弹**：`FolderFileInventory` 尚未默认识别 `.gitignore` 与构建产物目录（`.git/`、`node_modules/`、`bin/`、`obj/`、`dist/`、`*.min.js`、`package-lock.json`），直接挂载代码库会引发索引膨胀与 OOM。
3. **标识符分词失配**：中文 `jieba` 分词器未对 `CamelCase` / `PascalCase` / `snake_case` / `Namespace.Class.Method` 做子词展开，搜索局部符号名（如搜 `TraceRecorder` 匹配 `SqliteTraceStorageAdapter` 或 `trace_recorder`）召回率低。
4. **缺少符号级结构与分支切换抖动防护**：未提取 `class / interface / function / import` 作为 `HeadingPath` 与轻量依赖边；开发过程中 `git checkout` / `npm install` 瞬间变更数千文件时，缺乏防抖合并与限流机制。

---

## 2. 本地基础设施与业界主流方案调研

### 2.1 本地现有资产复用

| 本地组件 | 现有能力 | 代码库适配中的复用方式 |
| :--- | :--- | :--- |
| `CodeStructureFirstAdaptiveStrategy` & `CodeBlockStructureAdapter` | 已支持代码块结构优先切片 | **直接复用**：扩展为语言无关的符号边界切片策略 |
| `ManagedFileSearchEngine` (`IFileSearchEngine`) | 实时目录关键字/正则检索 | **双轨协同**：精确正则/实时未提交代码走 `IFileSearchEngine`，语义/多跳/跨仓知识走 KB |
| `KnowledgeBaseSyncWorker`（零拷贝流式切片 + 详细失败诊断） | 已根治大文件 OOM 并接入 `IngestionTrace` | **直接复用**：接入代码忽略策略、轻量符号提取与分支切换防抖 |
| `TracePersistenceWorker` (`search_traces.db`) | 已支持 `pipeline_type` / `document_id` / `scope_kind` | **直接复用**：零新增表即可监控代码库入库与检索耗时 |
| `REFERENCERAG_REMOTE_SLIM` (Alpine musl) | 纯托管 .NET 10 + `Microsoft.Data.Sqlite` | **硬约束**：禁止引入 glibc-only 原生解析库 |

### 2.2 第三方库与业界主流方案对比

| 方案 | 业界代表 | 优势 | 劣势 / 适配风险 | 选型结论 |
| :--- | :--- | :--- | :--- | :--- |
| **纯托管轻量符号解析器 + 标识符子词分词** | Sourcegraph Zoekt / GitHub Blackbird 词法思路 + 自研多语言正则状态机 | **零原生依赖、100% 兼容 Alpine musl**、微秒级解析、覆盖 C#/TS/JS/Py/Go/Rust/Java/Shell | 不做完整类型推断与跨文件语义解析 | **✅ 默认内置主方案（Phase 1~2）** |
| **Tree-sitter (`TreeSitter.DotNet`)** | Cursor / Continue.dev / Aider | 精准 AST 语法树 | 依赖多语言 C/C++ 原生 `.so/.dll`（glibc 耦合重、Alpine musl 易崩、镜像膨胀） | **⚠️ 仅作为可选外部/桌面端适配器接口预留，不作为默认依赖** |
| **Roslyn (`Microsoft.CodeAnalysis.CSharp`)** | Visual Studio / OmniSharp | C# 完美语义与调用链 | 仅限 C#、内存占用高（单仓数百 MB） | **❌ 不内置于轻量容器** |
| **LSP / CodeGraph 外部索引** | Sourcegraph SCIP / CodeGraph SQLite | 跨文件精准调用链与引用图 | 需独立构建索引流程 | **✅ 通过 `ICodeSymbolAdapter` 预留外部图谱桥接位（Phase 3）** |

---

## 3. 总体架构设计（状态机 + 适配器 + 策略模式）

### 3.1 代码库入库与检索端到端架构

```mermaid
flowchart TD
    subgraph Ingest["Write Path: 代码库受控入库"]
        A["代码仓库连接器 (Kind=CodeRepo / Folder)"] --> B["ICodeIgnoreStrategy<br/>(.gitignore + 构建黑名单 + 单行超长/压缩文件门禁)"]
        B --> C["RepoSyncDebounceStateMachine<br/>(Idle→Debouncing→Scanning→Indexing→Cooldown→Degraded)"]
        C --> D["ICodeLanguageAdapter<br/>(C# / TS-JS / Python / Go / Rust / Generic)"]
        D --> E["ICodeChunkingStrategy<br/>(符号边界切片 + HeadingPath=File>Class>Method)"]
        E --> F["IIdentifierTokenizerStrategy<br/>(原词 + CamelCase/snake_case 子词展开)"]
        F --> G["kb.db + fts_chunks_lexical + 轻量符号图谱(imports/defines)"]
    end

    subgraph Search["Read Path: 代码双轨检索"]
        Q["用户/Agent 代码查询"] --> R{"查询意图路由"}
        R -- "精确正则 / 实时未提交文件" --> S1["ManagedFileSearchEngine (实时磁盘扫描)"]
        R -- "自然语言 / 符号概念 / 单文件 / 跨仓" --> S2["KnowledgeBaseSearchService<br/>(标识符分词 + BM25 多跳 + 单文件 documentIds)"]
        S2 --> G
    end

    subgraph Obs["统一可观测闭环"]
        C --> T["TracePersistenceWorker (search_traces.db)"]
        S2 --> T
    end
```

### 3.2 代码库同步防抖有限状态机（`RepoSyncDebounceStateMachine`）

代码仓库与普通静态书库的最大区别在于：**`git checkout`、`git pull`、`dotnet build`、`npm install` 会在 1 秒内触发数千次文件系统事件**。必须用显式状态机治理同步风暴：

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Debouncing : 收到文件变更事件 / 手动同步
    Debouncing --> Debouncing : 窗口内新事件到达(重置3s滑动窗，最长等待15s)
    Debouncing --> BurstThrottled : 窗口内变更文件数 > 500(判定为分支切换/依赖安装)
    BurstThrottled --> Scanning : 静默冷却 8s 后合并为单次全量快照比对
    Debouncing --> Scanning : 滑动窗到期(变更 <= 500)

    Scanning --> Indexing : 过滤 .gitignore/黑名单 后有有效源码变更
    Scanning --> Idle : 全部被忽略或内容哈希未变(0 写入)

    Indexing --> Cooldown : 分批提交完成(每批32文件，批间让出IO)
    Indexing --> Degraded : 内存/IO 超预算 或 连续失败 >= 3
    Cooldown --> Idle : 冷却 2s 结束
    Cooldown --> Debouncing : 冷却期收到新变更
    Degraded --> Idle : 退避窗口到期(30s)且资源恢复
```

### 3.3 核心设计模式类图

```mermaid
classDiagram
    class ICodeIgnoreStrategy {
        <<interface>>
        +ShouldIgnoreDirectory(string relPath) bool
        +ShouldIgnoreFile(string relPath, long sizeBytes, ReadOnlySpan~byte~ head) IgnoreDecision
    }
    class CompositeCodeIgnoreStrategy
    class GitIgnoreRuleStrategy
    class BuiltinArtifactBlacklistStrategy
    class MinifiedAndBinaryGuardStrategy

    class ICodeLanguageAdapter {
        <<interface>>
        +LanguageId string
        +SupportedExtensions IReadOnlySet~string~
        +ExtractSymbols(string text) IReadOnlyList~CodeSymbolSpan~
    }
    class CSharpSymbolAdapter
    class TypeScriptJsSymbolAdapter
    class PythonSymbolAdapter
    class GoSymbolAdapter
    class GenericBraceSymbolAdapter

    class IIdentifierTokenizerStrategy {
        <<interface>>
        +ExpandIdentifiers(ReadOnlySpan~char~ token, ICollection~string~ output)
    }
    class CamelSnakeIdentifierTokenizerStrategy

    class RepoSyncDebounceStateMachine {
        +CurrentState RepoSyncState
        +OnFileChanged(string path)
        +OnBurstDetected(int count)
        +OnBatchCompleted(long elapsedMs)
        +OnResourcePressure()
    }

    CompositeCodeIgnoreStrategy o-- ICodeIgnoreStrategy
    ICodeIgnoreStrategy <|.. GitIgnoreRuleStrategy
    ICodeIgnoreStrategy <|.. BuiltinArtifactBlacklistStrategy
    ICodeIgnoreStrategy <|.. MinifiedAndBinaryGuardStrategy
    ICodeLanguageAdapter <|.. CSharpSymbolAdapter
    ICodeLanguageAdapter <|.. TypeScriptJsSymbolAdapter
    ICodeLanguageAdapter <|.. PythonSymbolAdapter
    ICodeLanguageAdapter <|.. GoSymbolAdapter
    ICodeLanguageAdapter <|.. GenericBraceSymbolAdapter
    IIdentifierTokenizerStrategy <|.. CamelSnakeIdentifierTokenizerStrategy
```

### 3.4 代码库入库与检索协同交互时序图

```mermaid
sequenceDiagram
    participant FS as Git Checkout / 文件变更
    participant FSM as RepoSyncDebounceStateMachine
    participant Ign as CompositeCodeIgnoreStrategy
    participant Lang as ICodeLanguageAdapter
    participant Tok as CamelSnakeIdentifierTokenizer
    participant DB as kb.db + fts_chunks_lexical
    participant Search as KnowledgeBaseSearchService

    FS->>FSM: 突发 1,200 个文件变更事件
    FSM->>FSM: 切换 BurstThrottled (静默合并 8s)
    FSM->>Ign: 扫描快照并过滤 .gitignore / bin / obj / node_modules
    Ign-->>FSM: 仅保留 18 个有效源码变更
    loop 分批处理 (每批 32 文件，批间 yield 30ms)
        FSM->>Lang: ExtractSymbols(sourceText)
        Lang-->>FSM: Class/Method 边界 + HeadingPath
        FSM->>Tok: 标识符子词展开 (保留原词 + 子词)
        FSM->>DB: 写入 chunks + 更新 FTS
    end
    Search->>Tok: 查询词同样走标识符子词展开
    Search->>DB: BM25 精准+子词召回 (单文件/全仓)
```

---

## 4. 代码库场景专属抖动（Jitter）治理

| 抖动源 | 典型诱因 | 治理机制 | 量化目标 |
| :--- | :--- | :--- | :--- |
| **1. 分支切换 / 依赖安装风暴** | `git checkout`、`npm install`、`dotnet restore` 瞬间产生数千文件事件 | `RepoSyncDebounceStateMachine`：3s 滑动窗 + 超过 500 文件自动进入 `BurstThrottled`（静默 8s 合并为单次快照比对） | 零重复全量重建，CPU 峰值受控 |
| **2. 压缩/生成代码炸弹** | `bundle.min.js`、`*.g.cs`、`package-lock.json` 单行长达 500KB，拖垮分词与正则 | `MinifiedAndBinaryGuardStrategy`：前 4KB 嗅探平均行长 `> 500` 字符或无换行大文件直接跳过并记录原因；源码单文件默认上限 `2MB`（可配） | 彻底杜绝压缩 JS 引发的正则回溯与 LOH OOM |
| **3. 标识符分词膨胀抖动** | 过度拆分导致 FTS 倒排表体积暴增 5 倍、查询变慢 | **受控双轨展开**：仅对长度 `4~64` 的 ASCII 标识符做 `CamelCase` / `snake_case` 拆分，单标识符最多展开 `6` 个子词，过滤长度 `< 2` 的单字母碎片 | FTS 索引体积增幅 **< 25%**，查询保持 **< 30ms** |
| **4. 代码库大同步阻塞在线搜索** | 全仓数千文件同步写 `kb.db` 抢占读写锁 | 每批最多提交 `32` 个文件，批间 `Task.Delay(30ms)`；检测到活跃在线搜索（`ActiveSearchCount > 0`）自动降速 | 同步期间并发搜索 `kb.lease` 等待 **< 10ms** |
| **5. 符号解析器异常导致整仓失败** | 某份语法残缺的源码触发解析异常 | 单文件异常自动降级为 `GenericBraceSymbolAdapter` / 流式行切片，永不中断整仓同步，并在 `IngestionTrace` 留痕 | 整仓同步成功率 **100%** |

---

## 5. 与现有功能的交叉影响与隔离矩阵

| 现有模块 | 潜在交叉影响 | 隔离与兼容策略 |
| :--- | :--- | :--- |
| **`PlainTextDocumentExtractor.cs`** | 若直接把源码后缀全加进现有 `PlainTextDocumentExtractor`，会导致普通文本库和代码库无法差异化处理 | **保持向后兼容**：新增独立 `SourceCodeDocumentExtractor`（优先级高于 `PlainTextDocumentExtractor`），仅处理源码后缀并携带 `LanguageId` 元数据；现有 `.txt/.md` 路径零改动 |
| **`FolderFileInventory.cs`** | 若默认开启 `.gitignore` 过滤，可能误伤用户普通文档目录中恰好存在的 `.gitignore` | **按连接器策略隔离**：`Kind = "CodeRepo"`（或开启 `RespectGitIgnore = true`）才启用 `CompositeCodeIgnoreStrategy`；现有普通 `Folder` 书库行为 100% 不变 |
| **中文自然语言分词（`jieba.NET`）** | 标识符拆分若误作用于中文小说，可能干扰词频统计 | `CamelSnakeIdentifierTokenizerStrategy` **仅对纯 ASCII 标识符词元触发**，对中文词元零触碰，确保现有小说/文档搜索 6/6 回归与多跳 BM25 零回退 |
| **`ManagedFileSearchEngine`** | 与 KB 代码搜索定位重叠 | **明确职责分工**：`ManagedFileSearchEngine` 负责实时未索引磁盘文件与精确正则；KB 负责跨仓/历史/多跳/概念+符号混合检索 |
| **Alpine `REFERENCERAG_REMOTE_SLIM` & LWT 插件** | 不可引入 glibc 原生库；不可拖慢插件启动/重启 | 全套适配层 **100% 纯托管 C#**，零新增 NuGet 原生依赖；同步任务响应 `CancellationToken` 在 `3s` 内优雅中止 |

---

## 6. 软件工程全流程实施与验收计划

### 6.1 分阶段里程碑

| 阶段 | 交付内容 | 风险 |
| :--- | :--- | :--- |
| **Phase 1：源码准入与过滤防抖** | `SourceCodeDocumentExtractor`（覆盖主流 25+ 源码后缀）、`CompositeCodeIgnoreStrategy`（`.gitignore` + 构建产物黑名单 + 压缩 JS 门禁）、`RepoSyncDebounceStateMachine` | 低 |
| **Phase 2：标识符分词与符号级切片** | `CamelSnakeIdentifierTokenizerStrategy`（写入与查询双侧对齐）、`CSharp` / `TS-JS` / `Python` / `Go` / `Generic` 轻量符号适配器、输出 `HeadingPath = File > Class > Method` | 中 |
| **Phase 3：双轨协同与自动化验收** | 前端/API 支持按 `language` / `pathPrefix` / `documentIds` 过滤代码；新增 `scripts/accept-codebase-search-suite.mjs` 针对本仓库（`ReferenceRAG`）做真机入库与符号检索验收 | 低 |

### 6.2 可量化验收标准（DoD）

1. **防噪音与防抖动验收**：挂载 `ReferenceRAG` 自身源码目录，`.git/`、`bin/`、`obj/`、`*.min.js` 100% 被过滤，0 份压缩/构建产物入库，0 OOM。
2. **标识符与符号搜索验收**：
   - 搜 `TraceRecorder`、`like_fallback`、`SqliteTraceStorageAdapter`、`BuildLexicalQueryPlan` 均在 **< 50ms** 内精准命中对应源码文件与行号，且 `HeadingPath` 包含类名/方法名。
   - 单文件搜索（`documentIds: [singleCsFile]`）100% 严格隔离。
3. **零回归验收**：
   - 现有小说自动化套件 `accept-novel-search-suite.mjs` **6/6** 全绿。
   - `ReferenceRAG` 前端单测、`LWT` 插件 13 项单测与 `pfd71` Alpine `Remote/Slim` 构建 0 错误。
