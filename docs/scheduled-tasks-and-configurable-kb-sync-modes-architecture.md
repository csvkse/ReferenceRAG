# ReferenceRAG 定时任务引擎与可配置知识库增量扫描架构设计方案

- **日期**：2026-12-29
- **状态**：Proposed（架构设计，待审批后实施）
- **参考基线**：
  - `/data/lwt/works/csharp/agent/AITool/docs/2026-12-28-scheduled-tasks-v2-extensibility-architecture-design.md`（AITool v2 定时任务架构）
  - `ReferenceRAG/docs/token-efficient-scoped-map-reduce-ai-analysis-architecture.md`（通用持久化工作流 `DurableWorkflowEngine`）
  - `ReferenceRAG/docs/codebase-rag-adaptation-and-jitter-governance-architecture.md`（代码库防抖状态机 `RepoSyncDebounceStateMachine`）

---

## 1. 背景与核心目标

当前 `ReferenceRAG` 已具备通用持久化工作流引擎（`DurableWorkflowEngine`，支持 `ai_scoped_analysis` 与 `kb_sync`）以及基础文件监听组件（`FileMonitorService`），但在日常长期运营与多类型知识库（小说/文档/代码库/SMB 挂载目录）管理中仍存在两类核心缺口：

1. **缺少内建定时调度能力**：无法按 Cron / 固定间隔 / 一次性时间点自动触发「知识库增量同步」「范围限定 AI 分层汇总」「图谱/BM25 增量整理」等周期性任务。
2. **知识库增量扫描模式不可配置**：当前文件监听与手动触发耦合在全局配置中，无法针对不同知识库/连接器按需配置为：
   - **`Manual`（手动增量）**：仅在用户或 API 显式触发时执行（适合归档库、超大静态小说库）。
   - **`AutoWatch`（自动监听）**：基于 `FileSystemWatcher` + 防抖状态机实时响应本地文件变更（适合本地活跃笔记/代码库）。
   - **`Scheduled`（定时增量）**：关闭实时 `inotify` 监听，按 Cron/间隔定时扫描增量变更（**特别适合 SMB/NFS 跨节点挂载目录**，如 `pfd71` 挂载的 `workhadarchives`，因为网络文件系统无法可靠触发内核 `inotify`）。
   - **`Hybrid`（自动监听 + 定时兜底校准）**：实时监听保障秒级响应，叠加低频定时校准（如每日凌晨）防止偶发事件丢失。

---

## 2. 业界主流方案对标与本地基础设施调研

### 2.1 业界主流参考与 AITool v2 经验复用

| 参考对象 | 核心借鉴点 | 在 ReferenceRAG 中的落地映射 |
| :--- | :--- | :--- |
| **AITool Scheduled Tasks v2** | `Channel<T>` 精准唤醒、执行目标策略解耦、租约（Lease）超时回收、`Retrying` 指数退避、失火策略 | 引入 `ScheduleWakeupCoordinator`、`IScheduleTargetAdapter`、`ScheduleStateMachine`、`IRetryBackoffStrategy` |
| **Kubernetes CronJob** | `concurrencyPolicy`（`Allow`/`Forbid`/`Replace`）与 `startingDeadlineSeconds` | 防止长耗时同步/AI 汇总任务在高频 Cron 下重入堆积 |
| **Temporal Schedules** | 调度计划（Schedule）与执行实例（Workflow Run）彻底解耦 | 定时调度器只负责**按时触发与并发控制**，实际执行全部委托给现有 `IDurableWorkflowEngine` |

### 2.2 本地基础设施与第三方库适配性（.NET 10 + Alpine musl）

| 能力模块 | 候选方案 | Alpine musl / AOT 兼容性 | 决策与理由 |
| :--- | :--- | :--- | :--- |
| **Cron 解析** | `Cronos`（纯托管零反射）或内置轻量 5 段 Cron 解析器 | **100% 兼容**（零 ICU / 零原生依赖） | 通过 `ICronExpressionAdapter` 封装，支持标准 5 段 Cron + `utc_offset_minutes` 本地时区偏移 |
| **持久化存储** | `Microsoft.Data.Sqlite`（已内置） | **原生支持** | 独立 `data/system/schedules.db`（WAL + `busy_timeout=5000`），与 `kb.db` / `workflows.db` / `search_traces.db` 物理隔离 |
| **精准唤醒** | .NET 10 `Channel<T>` + `PeriodicTimer` | **原生支持** | 写操作（新建/修改/恢复任务）向 `WakeupChannel` 发信号，调度循环按最近 `next_run_utc` 精确休眠，告别固定轮询空转 |
| **工作流执行** | 现有 `IDurableWorkflowEngine` | **已上线验证** | 直接复用 `kb_sync`、`ai_scoped_analysis` 的断点缓存、`maxTotalTokens` 硬熔断、暂停/续跑与 `search_traces.db` 追踪 |
| **文件监听防抖** | 现有 `FileMonitorService` + `RepoSyncDebounceStateMachine` | **已上线验证** | 按连接器维度动态启停 `FileSystemWatcher`，复用滑动窗口防抖与冷却状态机 |

---

## 3. 核心架构与设计模式

### 3.1 总体分层解耦架构图

```mermaid
flowchart TD
    subgraph Entry["管理与触发入口"]
        API["SchedulesController (/api/schedules*)"]
        KBAPI["KnowledgeBasesController (Connector ScanPolicy)"]
        UI["前端工作台 (定时任务管理 + 知识库扫描模式配置)"]
    end

    subgraph Scheduler["定时调度引擎 (Durable Schedule Engine)"]
        Wakeup["ScheduleWakeupCoordinator (Channel 精准唤醒)"]
        FSM["ScheduleStateMachine (Scheduled/Running/Retrying/Paused/Exhausted)"]
        Cron["ITriggerStrategy (Cron / Interval / OneShot)"]
        Conc["IScheduleConcurrencyPolicy (Forbid / Allow / Replace)"]
        Backoff["IRetryBackoffStrategy (Exponential + Jitter)"]
    end

    subgraph Targets["执行目标适配器族 (IScheduleTargetAdapter)"]
        T1["KbSyncTargetAdapter -> workflowType=kb_sync"]
        T2["ScopedAiAnalysisTargetAdapter -> workflowType=ai_scoped_analysis"]
        T3["MaintenanceTargetAdapter -> BM25/图谱增量整理"]
    end

    subgraph ScanModes["知识库扫描模式策略族 (IKbScanModeStrategy)"]
        M1["ManualScanStrategy (仅手动)"]
        M2["AutoWatchScanStrategy (FileWatcher + 防抖状态机)"]
        M3["ScheduledScanStrategy (自动绑定定时任务，适合 SMB)"]
        M4["HybridScanStrategy (AutoWatch + 低频定时校准)"]
    end

    subgraph Infra["持久化与可观测底座"]
        SDB["data/system/schedules.db (SQLite WAL)"]
        WFE["IDurableWorkflowEngine (workflows.db)"]
        Trace["TracePersistenceWorker (search_traces.db)"]
    end

    Entry --> Wakeup
    Entry --> ScanModes
    Wakeup --> FSM
    FSM --> Cron & Conc & Backoff
    FSM --> Targets
    Targets --> WFE
    M3 --> Wakeup
    M4 --> Wakeup
    M2 & M4 --> WFE
    FSM --> SDB
    WFE --> Trace
```

### 3.2 定时任务生命周期状态机（`ScheduleStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Scheduled: Create (Enabled=true)
    [*] --> Paused: Create (Enabled=false)

    Scheduled --> Paused: Pause
    Paused --> Scheduled: Resume (重算 next_run_utc)

    Scheduled --> Running: ClaimWithLease (并发检查通过)
    Scheduled --> Scheduled: SkipOverlap (Forbid) / SkipMisfire

    Running --> Scheduled: Succeeded (周期任务 & 未达 max_runs)
    Running --> Completed: Succeeded (OneShot 或已达 max_runs)
    Running --> Retrying: Failed (attempt < max_attempts)
    Running --> Exhausted: Failed (达到最大连续失败次数，自动熔断)
    Running --> Retrying: LeaseExpired (进程崩溃租约超时自动回收)

    Retrying --> Running: BackoffElapsed (指数退避 + Jitter 到期)
    Retrying --> Paused: Pause
    Exhausted --> Scheduled: ManualReset / Resume
```

### 3.3 知识库连接器扫描模式与防抖状态机

```mermaid
stateDiagram-v2
    [*] --> ManualOnly: ScanMode = Manual
    [*] --> Watching: ScanMode = AutoWatch / Hybrid
    [*] --> ScheduledWait: ScanMode = Scheduled

    Watching --> Debouncing: FileChanged (滑动窗口 3~10s)
    Debouncing --> Debouncing: MoreEvents (重置计时器，上限 MaxWait=60s)
    Debouncing --> Triggering: QuietWindowReached
    Triggering --> Cooldown: Enqueue kb_sync (冷却期 30s)
    Cooldown --> Watching: CooldownExpired

    ScheduledWait --> Triggering: Cron/Interval Due
    Watching --> ScheduledWait: 模式切换为 Scheduled (释放 Watcher)
    ScheduledWait --> Watching: 模式切换为 AutoWatch/Hybrid (注册 Watcher)
    Watching --> ManualOnly: 模式切换为 Manual (释放 Watcher)
```

### 3.4 定时触发 → 工作流执行 → 链路追踪时序图

```mermaid
sequenceDiagram
    participant W as ScheduleWorker
    participant DB as schedules.db (WAL)
    participant C as ConcurrencyPolicy
    participant WF as DurableWorkflowEngine
    participant T as search_traces.db

    W->>DB: 查询 next_run_utc <= now 且 state IN (Scheduled, Retrying)
    W->>C: 检查是否存在活跃 Run (last_workflow_run_id)
    alt Concurrency = Forbid 且上一次仍在运行
        W->>DB: 记录 SkipOverlap + 推进 next_run_utc
    else 允许执行
        W->>DB: 原子认领 ClaimWithLease (state=Running, lease_until=now+5m)
        W->>WF: StartRunAsync(workflowType, payloadJson, maxTotalTokens)
        WF-->>W: 返回 workflowRunId
        W->>DB: 记录 schedule_runs 历史关联 workflowRunId
        WF->>T: 完成后自动落盘 pipelineType=schedule_run / ai_analysis
        W->>DB: 更新状态为 Scheduled(下一次) 或 Completed
    end
```

---

## 4. 抖动（Jitter）治理专项

| 抖动源 / 风险场景 | 根因分析 | 治理策略 |
| :--- | :--- | :--- |
| **整点惊群（Thundering Herd）** | 多个任务同时设在 `0 2 * * *` 触发，瞬间打满 CPU/SQLite/AI 网关 | 为每个任务注入确定性 Hash 偏移 `jitter_seconds`（默认 `0~30s`）+ 全局并发调度上限 `MaxConcurrentDispatches = 2` |
| **文件监听风暴（Git checkout / 批量解压）** | 短时间触发数千次 `FileSystemWatcher` 事件导致反复全量扫描 | `AutoWatchScanStrategy` 内置滑动防抖（默认 `DebounceMs=5000`、`MaxWaitMs=60000`）+ 冷却期（`CooldownSeconds=30`）+ `Concurrency=Forbid` |
| **SMB/NFS 挂载目录 `inotify` 失效** | 跨节点 SMB 挂载（如 `workhadarchives`）不会向客户端发送内核文件变更事件 | 对 SMB/网络路径默认推荐 `Scheduled` 模式（定时增量扫描，基于 `mtime+size` 快速比对，跳过未变更文件） |
| **长任务重入堆积** | 39MB 小说/3万文件代码库同步耗时 10 分钟，而定时周期为 5 分钟 | 默认 `ConcurrencyPolicy = Forbid`（上一次未结束直接跳过并记录 `SkipOverlap`）；支持可选 `Replace`（取消旧 Run 启动新 Run） |
| **LLM 429 / 上游抖动导致定时汇总失败** | AI 网关限流或瞬时超时 | `Retrying` 状态 + 指数退避（`30s → 120s → 300s` + 随机 Jitter），连续失败达阈值（默认 5 次）进入 `Exhausted` 熔断防雪崩 |
| **后台任务抢占在线搜索与数据库锁** | 定时同步与用户实时检索竞争 SQLite 写锁 | `schedules.db` 独立 WAL 文件物理隔离；AI 分析任务强制携带 `maxTotalTokens` 硬预算上限与 `content_hash` 0-Token 缓存 |

---

## 5. 与现有功能的交叉影响分析与隔离边界

| 现有模块 | 交叉影响点 | 隔离与兼容策略 |
| :--- | :--- | :--- |
| **`KnowledgeBaseSyncWorker` & `Connector`** | 连接器配置需新增 `ScanPolicy` 字段（`Mode` / `CronExpression` / `IntervalMinutes` / `DebounceMs`） | 字段全部设为可选（Nullable），旧连接器默认兼容为 `Manual`（或保留现有全局行为），**零破坏性变更** |
| **`FileMonitorService`** | 现有全局单目录监听无法区分多知识库的不同扫描模式 | 通过 `IKbScanModeStrategy` 托管按 `ConnectorId` 维度的 `FileSystemWatcher` 生命周期，动态增删改连接器扫描模式时即时热生效，无需重启容器 |
| **`DurableWorkflowEngine`** | 定时任务高频触发可能增加 `workflows.db` 记录数 | 调度器只传 `workflowType` + `payloadJson`，不侵入引擎内部逻辑；保留最近 N 条历史自动清理策略 |
| **`ai-gateway` & Token 账单** | 定时触发 `ai_scoped_analysis` 若无预算控制可能持续消耗 Token | 定时任务配置强制校验 `maxTotalTokens` 上限，且复用 `content_hash` 缓存（内容未变更时 0 Token 消耗） |
| **`search_traces.db`** | 定时任务执行记录需可追溯但不能冲爆追踪库 | 复用已落地的 `TailBasedSamplingStrategy`，`ai_analysis` 100% 落盘，普通高频 `kb_sync` 按异常/慢查询优先落盘 |

---

## 6. 软件工程全流程：数据模型、API 契约与分阶段落地计划

### 6.1 核心数据表（`data/system/schedules.db`）
- `schedules`：`schedule_id`, `name`, `enabled`, `state`, `trigger_type` (`cron`/`interval`/`oneshot`), `cron_expr`, `interval_seconds`, `utc_offset_minutes`, `jitter_seconds`, `concurrency_policy` (`forbid`/`allow`/`replace`), `misfire_policy` (`skip`/`fire_once`), `target_type` (`kb_sync`/`ai_scoped_analysis`/`maintenance`), `target_payload_json`, `max_total_tokens`, `max_consecutive_failures`, `consecutive_failures`, `next_run_utc`, `last_run_utc`, `last_workflow_run_id`, `lease_until_utc`, `created_at_utc`, `updated_at_utc`。
- `schedule_runs`：`id`, `schedule_id`, `workflow_run_id`, `trigger_reason` (`scheduled`/`manual`/`retry`), `outcome` (`dispatched`/`skipped_overlap`/`skipped_misfire`/`failed`), `error_message`, `started_at_utc`, `finished_at_utc`。

### 6.2 REST API 契约
- **定时任务管理**（`SchedulesController`，`/api/schedules`）：
  - `POST /api/schedules`：创建定时任务（校验 Cron/Interval、目标类型与 Token 预算）。
  - `GET /api/schedules`：列出所有定时任务及下次执行时间、当前状态机状态。
  - `GET /api/schedules/{id}` / `GET /api/schedules/{id}/runs`：查询详情与执行历史。
  - `PUT /api/schedules/{id}`：更新配置并立即唤醒调度器重算 `next_run_utc`。
  - `POST /api/schedules/{id}/pause` | `resume` | `trigger-now`：暂停、恢复（含 `Exhausted` 复位）、立即手动触发一次。
  - `DELETE /api/schedules/{id}`：删除定时任务。
- **知识库连接器扫描模式配置**（扩展 `KnowledgeBasesController`）：
  - `PUT /api/knowledge-bases/{kbId}/connectors/{connectorId}/scan-policy`：在线切换 `Manual` / `AutoWatch` / `Scheduled` / `Hybrid` 模式，自动热启停 `FileSystemWatcher` 或自动创建/更新/停用关联的 `kb_sync` 定时任务。

### 6.3 分阶段实施与验收路线图
- **Phase 1（定时调度核心底座）**：落地 `data/system/schedules.db`、`ScheduleStateMachine`、`CronTriggerStrategy`、`ScheduleWakeupCoordinator`、`DurableScheduleWorker` 与 `SchedulesController`，对接现有 `IDurableWorkflowEngine`（支持 `kb_sync` 与 `ai_scoped_analysis`）。
- **Phase 2（可配置知识库增量扫描模式）**：落地 `ConnectorScanPolicy` 模型、`IKbScanModeStrategy` 四种策略适配器（`Manual`/`AutoWatch`/`Scheduled`/`Hybrid`）与连接器热切换 API。
- **Phase 3（前端管理界面与全量真机验收）**：在前端增加定时任务管理视图与连接器扫描模式选择器；在 `pfd71` 上验收：
  1. `Manual` / `AutoWatch`（本地目录修改防抖触发）/ `Scheduled`（SMB 目录 `workhadarchives` 定时增量）三种模式切换与隔离；
  2. `Concurrency=Forbid` 防重入跳过、`trigger-now` 即时触发、以及定时触发 `ai_scoped_analysis` 0-Token 缓存复用闭环。
