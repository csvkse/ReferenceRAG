# ReferenceRAG AI 抽样提词 → 0-Token 全库联动与规则自进化架构方案

- **日期**：2026-12-29
- **状态**：Approved & Implementing（设计并直接落地验收）
- **前置基线**：
  - `docs/unified-dynamic-dictionary-and-rule-registry-infrastructure-architecture.md`（统一动态字典与规则注册中心）
  - `docs/multi-domain-document-intelligence-and-dimension-analytics-architecture.md`（多领域文档智能底座）
  - `docs/scheduled-tasks-and-configurable-kb-sync-modes-architecture.md`（定时调度引擎）

---

## 1. 背景与核心目标

将已验证的 **「小样本 AI 提词（~500 Tokens）→ 全库 0-Token 普查（3,416 章）」** 固化为标准、可扩展、可复用的高阶联动能力，并深度对接 `IDynamicRuleRegistry` 动态字典基础设施，一次性解锁三大核心场景：

1. **伏笔回收与衰减追踪（`Foreshadowing & Lifecycle Tracker`）**：基于 `EntityCensusService` 的时间轴分桶曲线，自动将任意概念/伏笔/需求词分类为：
   - `UnresolvedEarly`（仅前期出现、中后期彻底归零，疑似未回收伏笔或已废弃特性）
   - `ResolvedLate`（前期抛出、中期沉寂、后期复现，精准定位伏笔回收章）
   - `Continuous`（贯穿全文的核心主线）
   - `LateEmerging`（中后期新引入的新势力/新模块）
2. **跨文档 / 跨项目横向对比矩阵（`Cross-Document Comparison Matrix`）**：使用同一组词表或 `IDynamicRuleRegistry` 动态字典，一键对同一知识库内多篇文档并发执行 0-Token 普查，输出横向对比雷达。
3. **动态字典自进化闭环（`Rule Auto-Evolution`）**：支持将抽样提炼或人工确认的高价值词表一键沉淀到 `IDynamicRuleRegistry`（`data/system/rules.db`），供后续定时巡检（`DurableScheduleEngine`）与外部 Agent 永久 0-Token 复用。

---

## 2. 业界主流方案对标与本地基础设施适配

| 能力模块 | 业界参考 | 本地基础设施复用（.NET 10 + Alpine musl） |
| :--- | :--- | :--- |
| **伏笔/趋势生命周期判定** | 时序异常检测（Burst / Decay Detection） | 纯托管数学分桶判定（基于 `EntityCensusItem.TimelineBins`），零外部依赖、0 Token |
| **动态词典存储与热生效** | Apollo / Nacos 配置中心 | 直接复用 `IDynamicRuleRegistry`（`rules.db` WAL + 双缓冲零锁快照 + 版本回滚） |
| **多文档并行对比** | Elasticsearch Multi-Search | 复用 `IEntityCensusService`（带版本级内存缓存）+ 受控并发 `SemaphoreSlim(3)` 防 SQLite 抖动 |
| **异步长任务与笔记沉淀** | Temporal Workflows | 复用 `IDurableWorkflowEngine`（`workflowType = "seeded_linkage"`）+ `IAnnotationStorageAdapter` |

---

## 3. 核心架构与设计模式

### 3.1 总体联动架构图

```mermaid
flowchart TD
    subgraph Entry["外部 Agent / 前端 / 定时任务"]
        API["SeededLinkage APIs (/foreshadow-check, /compare, /api/workflows)"]
        Sched["DurableScheduleEngine (定时增量巡检)"]
    end

    subgraph Linkage["联动分析引擎 (ISeededLinkageService)"]
        S1["ISeedProviderStrategy (显式词表 / DynamicRuleRegistry / AI抽样提词)"]
        S2["LifecycleClassifier (UnresolvedEarly / ResolvedLate / Continuous / LateEmerging)"]
        S3["CrossDocComparator (SemaphoreSlim=3 限流并发对比)"]
        S4["RuleEvolutionAdapter (一键回写 IDynamicRuleRegistry)"]
    end

    subgraph Infra["既有基础设施底座"]
        Rule["IDynamicRuleRegistry (rules.db 零锁快照)"]
        Census["IEntityCensusService (0-Token 时间轴 + 缓存)"]
        Ann["L2 Annotations (annotations.db)"]
        WF["IDurableWorkflowEngine (workflows.db)"]
    end

    API & Sched --> S1
    S1 <--> Rule
    S1 --> Census
    Census --> S2 & S3
    S2 & S3 --> S4 --> Rule
    S2 --> Ann
    Linkage --> WF
```

### 3.2 伏笔/概念生命周期状态机（`ConceptLifecycleClassifier`）

```mermaid
stateDiagram-v2
    [*] --> Scanning: 输入词表 (来自动态字典/显式参数)
    Scanning --> Absent: totalChapters == 0
    Scanning --> UnresolvedEarly: 仅前30%区间出现，后50%区间全为0
    Scanning --> ResolvedLate: 前期出现 -> 中期归零 -> 后期复现
    Scanning --> LateEmerging: 前30%区间为0，中后期才登场
    Scanning --> Continuous: 全周期持续活跃
```

---

## 4. 抖动治理与交叉影响隔离

- **跨文档并发限流**：多文档横向对比硬限制 `maxDocs <= 10` 且并发度 `SemaphoreSlim(3)`，避免同时扫描多个大文档引发 SQLite I/O 抖动。
- **动态字典零锁读取**：从 `IDynamicRuleRegistry.GetSnapshot()` 直接读取内存快照，热更新时原子切换，零阻塞。
- **零破坏兼容**：新增独立服务 `ISeededLinkageService` 与 `workflowType = "seeded_linkage"`，不修改现有搜索、同步、普查和规则中心的任何既有契约。
