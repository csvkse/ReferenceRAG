# 实体后台补齐调度、锁竞争与并发性能调研及优化方案

## 1. 正式环境实测暴露的并发与调度问题

在正式环境（`5123`）上线「双阶段渐进式实体抽取」后，实测出现以下现象：

| 知识库 | 文档数 | 实体数 (`Entities`) | 关系边 (`Edges`) | 同步任务 (`2369275ffc9f42e5`) |
| :--- | :---: | :---: | :---: | :--- |
| **`小说`** (`9fbc62e7a2b34442`) | `1,042` | **`30,991`** | **`851,496`** | 15 分钟仅推进至 **`78 / 2699`**（`kb.db` 7.6GB / WAL 535MB） |
| **`Notes`** (`40745ffb28444648`) | `6,781` | `0`（排队阻塞） | `20,419` | 已完成 |
| **`默认知识库`** (`dadd847d18b54162`) | `165` | `0`（排队阻塞） | `956` | 已完成 |

### 根因定位
1. **CPU 满载与 `_writeGate` 写锁饥饿（[SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs) & [GraphBuildPipeline.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Graph/Services/GraphBuildPipeline.cs)）**：
   - `EntityExtractionBackfillWorker` 调用 `GraphBuildPipeline.ExecuteAsync` 时默认开启最高 `8` 核并行（`MaxDegreeOfParallelism = Math.Clamp(cpu, 2, 8)`）对 `1,042` 本超长小说提取了 `30,991` 实体与 `851,496` 条边；
   - 期间每批 `UpsertBatchFileGraphsAsync` 写入 up to 4,000 条边，与同库正在运行的 `KnowledgeBaseSyncWorker`（`2369275ffc9f42e5`）在 **`SqliteKnowledgeBaseStore._writeGate`（`SemaphoreSlim(1, 1)`）与 SQLite WAL 单写者锁**上激烈争抢，同时 8 核 NER 推理榨干 CPU，导致前景 `sync` 吞吐骤降（15 分钟仅 78 篇）。
2. **大库队头阻塞（Head-of-Line Blocking）**：
   - `EntityExtractionBackfillWorker.ScanAllAsync` 按 `ListKnowledgeBasesAsync` 默认顺序先处理超重负载的 `小说` 库，导致体量极小的 `默认知识库`（165 篇）和 `Notes`（6,781 篇短笔记）实体长期处于 `0` 等待状态。
3. **缺少“前景 `sync` 优先抢占”机制**：
   - `EntityExtractionBackfillWorker` 未检查目标知识库当前是否存在 `Running` / `Queued` 的 `sync` 任务，后台重型抽取与前景 `sync` 并发死磕同一数据库文件。

---

## 2. 业界主流方案调研与对比

| 业界方案 / 架构模式 | 核心思想 | 对 ReferenceRAG 的借鉴价值 |
| :--- | :--- | :--- |
| **SQLite WAL 写队列与短事务让渡（.NET Best Practice）** | SQLite WAL 允许并发读但仅允许**单写者**；后台任务必须采用**微批短事务（Micro-Batch Unit of Work）+ 批间让渡（Yield）**，避免长事务饿死前景请求 | `UpsertBatchFileGraphsAsync` 拆小批（如 8~16 篇/批或 <= 1,000 边），批间检查前景信号并让渡 `_writeGate` |
| **混合两级优先级调度（Foreground Sync Preemption + 后台 SJF）** | 前景交互/同步任务拥有**绝对优先权**（Cooperative Preemption），后台索引池内部采用 **最短作业优先（Shortest Job First, SJF）** | 1) 前景 `sync` 运行时后台 Worker 协作暂停/跳过该库；2) 后台队列内部按总字符量/文档数从小到大调度 |
| **Token-Bucket / 并发度隔离** | 将后台索引并发度限制在低水位（如 1~2 并发），为前景同步与在线检索保留充足 CPU 与磁盘 IOPS | `EntityExtractionBackfillWorker` 传递 `maxConcurrency = 1~2`，仅手动全量重建时才允许高并发 |

---

## 3. 当前系统已有可复用基础设施

无需引入 Hangfire/Quartz 等外部调度库，系统现有组件已完全覆盖所需能力：
1. **作业状态查询**：`ICatalogStore.ListJobsAsync(kbId, ct)`（[CatalogStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/CatalogStore.cs#L548)），可 $O(1)$ 查询某知识库当前是否有 `Status is JobStatus.Running or JobStatus.Queued` 的 `sync` 任务。
2. **增量断点续跑基础**：`IGraphStore.GetDocumentHashesAsync(ct)` + `GraphBuildPipeline` 的 `existingHashes` 跳过逻辑——一旦被前景 `sync` 抢占中断，已落库批次的文档哈希已持久化，下次恢复时**自动跳过已完成文档**，无需从头重算。
3. **存储租约与通道**：`IKnowledgeBaseStorageManager.AcquireLeaseAsync` 与 `System.Threading.Channels`。

---

## 4. 设计模式优化方案（策略模式 + 适配器模式 + 状态机）

### 4.1 策略模式（`IBackfillSchedulingStrategy`：前景抢占 + 最短作业优先 SJF）
1. **抢占判定策略（`ForegroundSyncPreemptionPolicy`）**：
   - 在 `EntityExtractionBackfillWorker.BackfillOneAsync` 开始前及每批抽取间隙，调用 `catalog.ListJobsAsync(kbId)`：若存在 `Operation == "sync"` 且 `Status is Running or Queued` 的任务，立即返回（状态流转为 `PreemptedBySync`），优先将 CPU 与 `_writeGate` 让给 `sync` 完成入库。
2. **后台排序策略（`ShortestJobFirstSchedulingStrategy`）**：
   - `ScanAllAsync` 先为所有启用库采集轻量元信息（状态为 `Pending` 的 `DocumentCount` 与估算总字符数），按 **预估工作量从小到大排序**（如 `默认知识库` → `Notes` → `小说`），彻底消除大库队头阻塞。
3. **资源限流策略（`BackgroundWorkerConcurrencyProfile`）**：
   - 后台补齐模式在 `GraphBuildPipeline.ExecuteAsync` 中限制 `maxWorkers = Math.Clamp(Environment.ProcessorCount / 4, 1, 2)`，并与 `sync` 完全错峰运行。

### 4.2 适配器模式（`IBackfillWorkloadAdapter`）
- 将「估算待抽取工作量」与「分窗/切片读取待处理文档」统一封装为适配器（复用 `SqliteChunkGraphSourceAdapter`）：
  - 支持按 `maxDocsPerWindow`（如每窗口 `50` 篇）分批枚举未命中 `existingHashes` 的文档，避免单次将 1,042 本超长小说的全文一次性全量加载进内存导致 OOM 或长锁。

### 4.3 状态机模式（`EntityBackfillSchedulerState`）
在 `EntityExtractionBackfillWorker` 内显式维护调度状态机：
```text
Idle ──[收到信号/定时扫描]──► SelectingNextKb (SJF 排序)
                                  │
                    ┌─────────────┴─────────────┐
                    ▼ (目标库有 Sync 运行)        ▼ (无 Sync 冲突)
             PreemptedBySync              RunningWindow (限流 + 微批落库)
             (让渡锁，等待下次唤醒)               │
                                                ├──[检测到 Sync 启动]──► Yielded (保存已落库批次，断点可续)
                                                └──[全部窗口完成]────► MarkEntityExtractionCompleted -> Ready
```

---

## 5. 可行性与预期收益

- **可行性**：改动集中在 `EntityExtractionBackfillWorker`、`GraphBuildPipeline`（增加可选 `maxWorkers` 参数与协作中断检查）及 `SqliteKnowledgeBaseStore`，零外部依赖、零历史兼容包袱，可 100% 复用现有 `existingHashes` 断点能力。
- **预期效果**：
  1. `默认知识库`（165 篇）与 `Notes`（6,781 篇）将在**数十秒内**优先完成实体抽取，不再被 `小说` 库阻塞；
  2. `小说` 库 `sync` 任务（`2369275ffc9f42e5`）不再与后台 NER 争抢 `_writeGate` 与 8 核 CPU，恢复高速文档入库；
  3. `sync` 完成后自动唤醒后台 Worker 按窗口增量补齐实体，兼顾高吞吐与系统稳定性。
