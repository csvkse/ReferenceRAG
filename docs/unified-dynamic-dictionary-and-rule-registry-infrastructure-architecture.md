# ReferenceRAG 统一动态字典与规则注册中心（Infrastructure）架构设计方案

- **日期**：2026-12-29
- **状态**：Proposed（基础设施级架构设计，待评审后分阶段实施）
- **前置基线**：
  - `docs/multi-dimensional-analytics-dynamic-presets-and-graph-curation-architecture.md`（动态预设与图谱治理）
  - `docs/multi-domain-document-intelligence-and-dimension-analytics-architecture.md`（多领域文档智能分析）

---

## 1. 核心问题与全局静态规则盘点

随着 `ReferenceRAG` 覆盖小说、代码库、合同、官方文档、CSV、运维日志等多类场景，系统中出现了大量**硬编码在 C# 类中的固定正则、词表与阈值**。每当遇到新格式（如英文章节 `Chapter 12`、日文轻小说 `第一話`、Rust/Java 方法定义、特定行业合同风险词），都需要改代码重新编译。

经全面盘点，以下 **8 大类静态规则与字典** 均适合统一收口到「动态字典与规则注册中心」基础设施中管理：

| 类别 Namespace | 当前硬编码位置 | 动态化后的核心价值 |
| :--- | :--- | :--- |
| **1. `structure.boundary`（结构边界规则）** | `ChapterRangeScopeAdapter`（`第X章`）、`CodeSymbolExtractor`（类/方法正则） | 动态适配中/英/日文章节与卷标题、合同条款号、任意编程语言的类/接口/函数边界 |
| **2. `census.preset`（多维普查预设）** | `SqlitePresetAndCurationRegistry`（已落地 20 个预设） | 统一纳入树形分组、版本审计、导入导出与启停控制 |
| **3. `nlp.stopwords`（停用词与降噪词典）** | `EntityCensusService`（`StopWords`、`ForbiddenPrefixes`、`AllowedShortExceptions`） | 按知识库/语言动态增删白名单与黑名单词，零代码修复人名/术语误报 |
| **4. `graph.curation`（图谱消歧与治理）** | `graph_curation_rules`（`merge` / `block` / `retype`） | 统一版本号管理与增量同步重放，支持一键回滚 |
| **5. `ingest.ignore`（忽略与排除规则）** | `BuiltinArtifactBlacklistStrategy`（`node_modules`/`bin`/`obj`） | 按知识库动态追加自定义忽略目录、大文件阈值或二进制后缀 |
| **6. `domain.lexicon`（领域词典与风险库）** | `NovelStylometryAdapter`（动作/感官词）、`ContractRiskScannerAdapter`（风险词/必查条款） | 法务/网文/运维团队可在线维护专属风险词库与文体特征词库 |
| **7. `search.synonym`（检索同义词与缩写）** | 词法扩展与查询规划器 | 支持行业缩写与同义词热生效（如 `k8s ↔ kubernetes`、`pfd ↔ prodfordev`） |
| **8. `classifier.profile`（文档品类判定）** | `DomainIntelligenceService.ResolveProfile` | 动态扩展新文件品类判定规则（如 `.sql`、`.proto`、财报 PDF） |

---

## 2. 业界主流方案对标与本地基础设施适配性调研

### 2.1 业界主流参考
- **Apollo / Nacos（配置中心）**：核心思想是「Namespace 隔离 + 版本号快照 + 发布/回滚审计 + 客户端本地不可变缓存」，彻底避免业务热路径直接查库。
- **OPA（Open Policy Agent）**：将策略/规则与业务代码完全解耦，业务只依赖统一的 `Evaluate` 契约。
- **Elasticsearch Analysis Pipelines**：将分词器、停用词、同义词、字符过滤器抽象为可热重载的命名字典集合。

### 2.2 本地基础设施适配性（.NET 10 + Alpine musl）

| 能力模块 | 候选方案 | Alpine musl 兼容性 | 决策与理由 |
| :--- | :--- | :--- | :--- |
| **统一持久化** | `Microsoft.Data.Sqlite`（`data/system/rules.db` WAL） | **原生支持** | 整合现有 `presets.db`，支持 JSON Payload + 版本快照表 `rule_revisions`，零外部中间件依赖 |
| **零锁高频读取** | `ImmutableRuleSnapshot` + `Volatile.Read`（双缓冲不可变快照） | **原生支持** | 搜索/切片/普查热路径 100% 读内存不可变快照（O(1) 零锁），写操作在后台编译新快照后原子替换指针 |
| **正则安全防护** | `RegexSafetyValidator` + 预编译 `Regex`（250ms 超时） | **原生支持** | 规则发布前强制静态校验 + 试跑沙箱，编译失败直接拦截，绝不污染线上运行态 |
| **多消费者联动** | `IRuleChangeSubscriber`（进程内发布-订阅） | **原生支持** | 规则发布后通过防抖事件（500ms 合并）通知 `EntityCensusService` 等缓存精准失效 |

---

## 3. 核心架构与设计模式

### 3.1 统一动态字典基础设施架构图

```mermaid
flowchart TD
    subgraph Entry["管理与编排入口"]
        API["RuleRegistryController (/api/rules*, /api/rules/tree, /rollback)"]
        Agent["外部 Agent / 前端规则中心"]
    end

    subgraph Infra["动态字典与规则基础设施 (IDynamicRuleRegistry)"]
        Val["IRuleValidatorStrategy (Regex安全 / JSON Schema / 环路检测)"]
        FSM["RulePublishStateMachine (Draft/Validating/Published/RolledBack)"]
        Store["SqliteRuleStore (data/system/rules.db WAL + Revisions)"]
        Snap["ImmutableRuleSnapshot (双缓冲原子指针 + 预编译Regex缓存)"]
        Bus["DebouncedRuleChangeBus (500ms 批量防抖通知)"]
    end

    subgraph Consumers["复用该基础设施的业务模块"]
        C1["结构边界解析器 (卷/章/代码类方法/合同条款)"]
        C2["EntityCensusService (20+预设 + 停用词 + 别名合并)"]
        C3["DomainIntelligenceService (文体/风险/品类词典)"]
        C4["FolderFileInventory (动态忽略黑名单)"]
        C5["SearchService (同义词扩展与查询改写)"]
    end

    Agent --> API --> Val --> FSM
    FSM --> Store
    FSM --> Snap
    FSM --> Bus
    Snap -.->|O(1) 零锁读| C1 & C2 & C3 & C4 & C5
    Bus -.->|按需失效缓存| C2 & C5
```

### 3.2 规则热发布与防抖状态机（`RulePublishStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Draft: 创建/编辑规则 (含多层级 GroupPath)
    Draft --> Validating: 提交发布
    Validating --> Rejected: ReDoS / 语法错误 / 环路冲突
    Rejected --> Draft: 修正规则

    Validating --> Compiling: 校验通过 (后台预编译 Regex & 构建新不可变快照)
    Compiling --> Published: 原子切换快照指针 + 写入 rule_revisions + 触发防抖事件
    Compiling --> Rejected: 编译异常 (旧快照不受任何影响)

    Published --> RolledBack: 一键回滚至指定 revision (原子切回历史快照)
    RolledBack --> Published: 重新发布新版本
```

### 3.3 规则变更零抖动原子切换时序图

```mermaid
sequenceDiagram
    participant U as 用户 / 外部 Agent
    participant R as DynamicRuleRegistry
    participant V as RegexSafetyValidator
    participant DB as rules.db (WAL)
    participant S as ImmutableRuleSnapshot
    participant B as 业务热路径 (Search / Census / Chunker)

    U->>R: PUT /api/rules/{ns}/{id} (例如新增英文章节边界 ^Chapter\s+\d+)
    R->>V: 静态安全校验 + 250ms 超时试编译
    V-->>R: OK
    R->>DB: 事务写入规则 + 生成 revision #42
    R->>S: 后台构建新不可变快照 (含预编译 Regex)
    R->>S: Interlocked.Exchange 原子替换全局快照指针
    B->>S: 并发读热路径 (全程零锁、零停顿、立即读到 #42)
    R-->>U: 200 OK (revision=42, hotReloaded=true)
```

---

## 4. 抖动（Jitter）治理与交叉影响隔离

| 抖动源 / 风险 | 治理措施 |
| :--- | :--- |
| **热更新阻塞正在进行的搜索与切片** | 采用 **双缓冲不可变快照（Copy-on-Write）**，写线程在后台构建并预编译完新快照后，仅用一次原子指针替换生效，读热路径全程零锁 |
| **高频批量导入规则引发缓存雪崩** | `DebouncedRuleChangeBus` 对 500ms 内的多次规则变更自动合并为 1 次版本号递增与缓存失效事件 |
| **错误正则导致全系统崩溃或卡死** | `RegexSafetyValidator` 拦截嵌套量词 + 强制 `250ms` 匹配超时 + 发布前沙箱试跑；任何异常直接拒绝发布，绝不破坏当前生效快照 |
| **与现有功能的交叉影响** | 1. 现有 `/api/census-presets*` 与 `/api/graph/curation/rules*` 保留为兼容门面，底层平滑委托给 `IDynamicRuleRegistry`；<br>2. 所有内置规则作为只读种子（`IsBuiltIn=true`）随代码内置，数据库仅存增量覆写与自定义规则，**删库也能 100% 自动恢复默认行为** |

---

## 5. 软件工程全流程：数据模型、API 契约与分阶段落地计划

### 5.1 统一数据模型（`data/system/rules.db`）
- `dynamic_rules`：`rule_id`, `namespace` (`structure.boundary` / `census.preset` / `nlp.stopwords` / `domain.lexicon` / `ingest.ignore` / `search.synonym` ...), `scope_kb_id` (`*` 全局或指定 `kbId`), `group_path`（多层级树路径）, `display_name`, `rule_kind` (`regex` / `wordlist` / `kv_map` / `json_config`), `payload_json`, `enabled`, `priority`, `updated_at_utc_ms`。
- `rule_revisions`：`revision_id`, `rule_id`, `namespace`, `snapshot_json`, `operator_note`, `created_at_utc_ms`（支持任意版本一键回滚）。

### 5.2 统一 REST API 契约（`RuleRegistryController`）
- `GET /api/rules?namespace=...&kbId=...`：按命名空间与知识库查询生效规则。
- `GET /api/rules/tree?namespace=...`：返回多层级动态分组树。
- `PUT /api/rules/{namespace}/{ruleId}`：创建/更新规则（自动安全校验、热编译快照并记录版本）。
- `POST /api/rules/{namespace}/{ruleId}/test`：沙箱试跑（传入一段样本文本，零落盘直接返回匹配结果，方便外部 Agent 调试正则）。
- `POST /api/rules/{namespace}/{ruleId}/rollback?revisionId=...`：秒级回滚至历史版本。
- `DELETE /api/rules/{namespace}/{ruleId}`：删除自定义规则（内置规则自动还原为出厂默认值）。

### 5.3 分阶段实施路线图
- **Phase 1（统一基础设施底座 `IDynamicRuleRegistry`）**：落地 `data/system/rules.db`、`ImmutableRuleSnapshot` 双缓冲原子切换、`RegexSafetyValidator`、沙箱试跑 `/test` 与版本回滚 `/rollback`，并内置 8 大命名空间的默认种子规则。
- **Phase 2（核心模块接入动态规则）**：将 `ChapterRangeScopeAdapter`（卷/章边界）、`CodeCallGraphService`（代码类/方法边界）、`EntityCensusService`（停用词/白名单）与 `DomainIntelligenceService`（文体/合同风险词典）切换为从 `IDynamicRuleRegistry` 零锁读取。
- **Phase 3（导入导出 + 前端规则中心 + 真机验收）**：支持 JSON 规则包一键导入/导出，在 `pfd71` 上验收「运行时热添加英文章节边界规则 + 沙箱试跑 + 秒级回滚」全闭环。
