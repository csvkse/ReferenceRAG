# 多知识库并行任务调度与中断断点续跑：可行性调研与架构方案

## 1. 现状问题与实测诊断

在正式环境任务监控面板（`/system`）中实测暴露两项核心调度痛点：

1. **不同知识库无法并行执行（`Pending` 假阻塞）**：
   - `Notes`（`40745ffb28444648/kb.db`）正在执行 `文档同步` 时，`小说`（`9fbc62e7a2b34442/kb.db`）的同步任务明明操作的是**完全独立的 SQLite 文件、零写锁冲突**，却被迫处于 `Pending` 排队等待。
   - **根因**：[KnowledgeBaseJobWorker.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/KnowledgeBaseJobWorker.cs#L42-L55) 仅使用单个 `while` 循环顺序消费全局单一 `IKnowledgeBaseJobQueue`。
2. **进程重启/中断后无法自动断点续跑**：
   - 如 `b0af4e9b1b0143cc` 已推进至 `5549 / 6828`，容器重启后 [JobRecoveryService.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/JobRecoveryService.cs#L50-L70) 直接将其标记为 `Failed`（`"服务进程重启或异常中断，任务已终止"`），重新触发新任务后又从 `0 / 6828` 重新读取文件计算哈希。

---

## 2. 可行性、逻辑与性能分析

| 问题 | 可行性 | 关键约束与性能边界 |
| :--- | :--- | :--- |
| **不同知识库并行执行** | **完全可行**（物理隔离） | 各知识库拥有独立 `data/kbs/{kbId}/kb.db`，无 SQLite 写锁冲突；唯一共享瓶颈是**全局 CPU/GPU 模型推理与磁盘 IOPS**，需限制全局最大并行库数（如 `2~3` 个库），且**同库内必须严格串行**。 |
| **中断任务断点继续** | **完全可行**（已有数据基座） | `KnowledgeBaseSyncWorker` 每处理完一篇文档即提交 `kb.db`；只需补齐：① `JobRecoveryService` 重启自动续入队；② 基于 `source_revision`（`Size + Mtime`）免读盘快速跳过；③ 前端提供「继续任务」操作。 |

---

## 3. 业界主流方案对比与现有基础设施复用

| 维度 | 业界主流方案 | 当前系统已有可复用基础设施（零新依赖） |
| :--- | :--- | :--- |
| **跨库并行调度** | **Keyed Worker Pool / Partitioned Channel**（按 `TenantId` 分片队列，消除 Noisy Neighbor 队头阻塞） | .NET 内置 `System.Threading.Channels` + `ConcurrentDictionary<string, Channel<T>>` + 现有 `KnowledgeBaseJobCoordinator`（已支持按 `kbId` 单飞控制） |
| **断点续跑与跳过** | **Cursor/Checkpoint + Deterministic Upsert**（Temporal / Durable Task 模式） | `CatalogStore`（持久化 `JobDefinition`）+ `documents.source_revision` / `content_hash` + `KnowledgeBaseSyncWorker` 增量比对逻辑 |

---

## 4. 设计模式优化方案

### 4.1 适配器 + 策略模式：按 `KnowledgeBaseId` 分区并行队列（`PartitionedKnowledgeBaseJobQueue`）
1. **适配器模式（`PartitionedKnowledgeBaseJobQueue : IKnowledgeBaseJobQueue`）**：
   - 内部按 `KnowledgeBaseId` 维护 `ConcurrentDictionary<string, Channel<KnowledgeBaseJobRequest>>`，每个知识库对应独立的 `SingleReader = true` 有界通道（保证**同库严格串行**）。
2. **策略模式（`IKbConcurrencyLimiter`）**：
   - `KnowledgeBaseJobWorker` 使用 `SemaphoreSlim(maxParallelKbs)`（默认 `Math.Clamp(Environment.ProcessorCount / 2, 2, 3)`）控制全局同时运行的知识库数量，为每个活跃 `kbId` 启动独立消费协程。
   - **效果**：`Notes` 与 `小说` 等不同知识库可**真正并行同步**，且 GPU/CPU 资源受控不雪崩。

### 4.2 状态机 + 备忘录模式：断点保存与自动续跑（`JobRecoveryService` + `FastFingerprint`）
1. **状态机流转增强（[JobRecoveryService.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/KnowledgeBase/Services/JobRecoveryService.cs)）**：
   - 宿主启动扫描 `CatalogStore.GetActiveJobsAsync()` 时：
     - `JobStatus.Cancelling`（用户主动取消）→ 收口为 `Cancelled`；
     - `JobStatus.Running` / `Queued` 且 `Operation == "sync"`（非主动取消，如容器升级/重启中断）→ **重置为 `Queued` 并自动重新入队到 `IKnowledgeBaseJobQueue` 续跑**（在 `JobDefinition` 记录 `ResumedCount` 防止无限崩溃死循环，如 `ResumedCount >= 3` 才兜底标为 `Failed`）。
2. **备忘录模式 + `O(1)` 快速指纹跳过（[KnowledgeBaseSyncWorker.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs)）**：
   - 续跑或增量扫描时，优先比对文件元信息指纹 `source_revision`（`"{Length}:{LastWriteTimeUtcTicks}"`）与 `documents.source_revision`：若一致则**跳过打开文件流与 SHA-256 计算**，已完成的 5,549 篇文件可在 **< 1 秒内**越过，进度直接从断点比例继续推进。
3. **手动中断任务续跑**：
   - 在 `IndexJobsController` 新增 `POST /api/index/jobs/{jobId}/resume`（并支持从 `IdempotencyKey` 提取 `ConnectorId` 重新入队），前端任务历史对 `Cancelled`/`Failed` 的知识库任务提供「继续/重试」按钮。

---

## 5. 预期收益
- **吞吐提升**：`默认知识库`、`Notes`、`小说` 多库同时触发时总耗时从「串行相加」降为「最慢单库耗时」。
- **重启零返工**：升级部署或容器重启后，进行中的同步任务自动从已提交断点毫秒级跳过已完成文件并继续，不再从 `0` 重扫。
