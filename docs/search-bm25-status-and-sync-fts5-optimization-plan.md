# 向量搜索「BM25: 无索引」误报与知识库同步卡顿（11GB / 1.1TB IO）根因调研与解决方案

## 1. 现象与实测诊断证据

在正式环境（`http://127.0.0.1:5123/` 对应容器）上实测排查以下两项异常：

### 问题一：向量搜索页显示 `BM25: 无索引`（同时 `向量: 26936 分块`）
- 实测接口 `GET /api/ai/status` 返回：
  ```json
  {
    "Bm25IndexedDocuments": 0,
    "Bm25HasIndex": false,
    "VectorIndexedChunks": 26936,
    "VectorHasIndex": true,
    "TotalFiles": 165
  }
  ```
- **代码定位**：[AIQueryController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/AIQueryController.cs#L352-L404) 的 `GetStatus()` 仅查询了**旧版全局单库** `_bm25Store.GetStatsAsync()` 与 `_vectorStore.GetVectorStatsAsync()`：
  1. 历史库中仅构建了旧版向量索引（`26936` 分块），未执行旧版 `/api/bm25/rebuild`，故 `_bm25Store` 为 `0`；
  2. 新版多知识库架构的词法索引均存储在各知识库独立 SQLite 库的 `fts_chunks_lexical` 表中（如 `小说`、`Notes` 等知识库），`AIQueryController.GetStatus()` **完全未聚合 `IKnowledgeBaseStorageManager` 下各知识库的词法索引与文档统计**，导致页面误报 `BM25: 无索引`。

---

### 问题二：知识库 `9fbc62e7a2b34442`（小说，2,699 文件）同步极其缓慢并卡死
- 任务 `5512b2df1367498f` 运行 **4h 56m 50s** 仅处理 `788 / 2699`；新任务 `985b5ae4fadb4321` 运行十余分钟仍停在 `3 / 2699`（`Phase: Chunking`）。
- 容器物理指标实测（`docker stats` & `/app/data/kbs/9fbc62e7a2b34442/`）：
  - `reference-rag` 容器 **Block I/O 高达 `98.5GB / 1.1TB`**，CPU 持续 `36%`；
  - `kb.db` 体积已膨胀至 **`11 GB`**，`kb.db-wal` 达 **`1.1 GB`**。
- **代码级死穴定位（$O(N^2)$ 写放大灾难）**：
  1. **每篇文档循环内全量调用 `EnsureLexicalIndexAsync`**：[KnowledgeBaseSyncWorker.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs#L332) 在 `foreach (var change in changes)`（2,699 次循环）中，**每处理 1 个文件就调用一次 `lease.Store.EnsureLexicalIndexAsync(ct)`**。
  2. **无条件触发全库 FTS5 `optimize` 与全表 `COUNT` 扫描**：`EnsureLexicalIndexAsync` 内部调用 [BackfillLexicalIndexAsync](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L471-L616)：
     - 每次进入均执行 `SELECT COUNT(*) FROM chunks` 与 `SELECT COUNT(*), COUNT(DISTINCT chunk_id) FROM fts_chunks_lexical` 全表扫描；
     - 若此前任务被取消或存在 `checkpoint <= 0` 且 `distinctIds < total`，甚至直接触发 `ClearLexicalIndexAsync()` **清空整张词法表从零全库重建**；
     - **最致命的是第 615 行**：在函数收尾处**无条件执行 `await OptimizeLexicalIndexAsync(ct)`**（`INSERT INTO fts_chunks_lexical(fts_chunks_lexical) VALUES('optimize')`）。在 11 GB 的 SQLite 库上，每同步 1 篇小说就重写一次整棵 FTS5 倒排 B-Tree，单次产生数百 MB~GB 级 WAL 写放大，导致 2,699 个文件变成 $O(N^2)$ 级 TB 写入。
  3. **单文档单事务 + 单线程串行解析**：每篇文档独立获取 `ReadWrite` 租约、独立 SQLite 事务提交（`CommitDocumentAsync`）与独立图谱写入，无批处理事务合并，且单篇大文件解析缺少单文件超时熔断保护。

---

## 2. 业界主流方案对比与现有基础设施评估

### 2.1 业界主流 SQLite FTS5 批处理与增量同步最佳实践

| 维度 | 业界主流方案（SQLite FTS5 / Lucene / Meilisearch） | 当前系统现状 | 优化方向 |
| :--- | :--- | :--- | :--- |
| **FTS5 `optimize` 时机** | 仅在**整批导入结束（Post-Bulk Phase）**或定期维护窗口执行一次 `'optimize'`，严禁在逐文档写入循环内执行 | 每篇文档循环内均调用 `EnsureLexicalIndexAsync` → 触发 `OptimizeLexicalIndexAsync` | **移出循环**：同步开始前至多预检一次状态，全部文档提交后在 `Publishing` 阶段执行**一次** `OptimizeLexicalIndexAsync` |
| **事务批处理（Batching）** | `Microsoft.Data.Sqlite` 显式单事务包裹 `5,000~20,000` 行或 `10~50` 篇文档提交 + Prepared Statement 复用 | 每篇文档单独开启/提交一次事务与一次 WAL sync | 引入 **文档批次缓冲提交（Micro-Batch Commit）**，每 16~32 篇（或累计 2,000 切片）合并提交 |
| **FTS5 存储结构** | **External Content Table**（`content='chunks'`）仅存倒排词条，不重复存储原文 | `fts_chunks_lexical` 独立存储分词文本，与 `chunks` 表叠加导致 `kb.db` 膨胀至 11 GB | 新建库/重建时评估启用 `content=''`（仅索引模式，检索回表读 `chunks`）或控制 `PRAGMA wal_autocheckpoint` |
| **流水线并发（Producer-Consumer）** | `System.Threading.Channels`：多 Worker 并行读取/解析/分块，单 Writer 串行顺序落库 | `foreach` 单线程逐篇串行读取、分块、写库 | 复用 .NET 内置 `Channel<T>`，解析与分块并发度 `2~4`，SQLite 写入保持单消费者批量落库 |

### 2.2 现有系统基础设施复用确认
- `SqliteKnowledgeBaseStore` 已实现基于 `kb_manifest` 的 `GetLexicalIndexStatusAsync()`（**O(1) 快路径**，只读连接无锁）与 `OptimizeLexicalIndexAsync()`，只需调整调用时机与增加 `skipOptimizeWhenNoOp` 守卫即可直接复用。
- `AIQueryController` 可直接注入/可选解析 `IKnowledgeBaseStorageManager`（与 `GraphController` 一致），聚合并汇总多知识库的真实词法索引文档数与分块数。

---

## 3. 具体解决方案与设计模式应用

### 方案 A：修复 `Search` 页 `BM25: 无索引` 误报（[AIQueryController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/AIQueryController.cs)）
1. 在 `GetStatus()` 中同时统计：
   - 旧版 `_bm25Store` 文档数；
   - 若注入了 `IKnowledgeBaseStorageManager`，遍历已启用知识库，调用只读 `O(1)` 的 `GetLexicalIndexStatusAsync()`（或读取 `kb_manifest` / `GetStatsAsync`），累加词法已索引文档数与切片数。
2. 当旧版 `_bm25Store` 为 0 但多知识库 `fts_chunks_lexical` 已有索引时，`Bm25HasIndex = true` 并展示真实已索引文档/分块数，消除前端「BM25: 无索引」误导。

### 方案 B：消除知识库同步 $O(N^2)$ 写放大与提速 100 倍+（[KnowledgeBaseSyncWorker.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Jobs/KnowledgeBaseSyncWorker.cs) & [SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs)）
1. **状态机阶段解耦（`SyncLifecycle`）**：
   - **`Scanning` 阶段前一次性预检**：在 `foreach` 循环**之前**仅调用一次 `EnsureLexicalTableAsync`（或当 `GetLexicalIndexStatusAsync().Status != Ready` 且仅需要补齐历史缺口时才执行一次补齐，绝不在循环内调用）。
   - **`Chunking` 阶段增量直写**：每篇文档在 `CommitDocumentAsync` 事务内直接写入本篇新增切片的 `fts_chunks_lexical` 行并推进 `lexical_indexed_rowid` / `lexical_generation`，**零回溯扫描、零清表**。
   - **`Publishing` 收尾阶段单次 Optimize**：仅当本次任务实际新增/更新了文档（`committedDocs > 0`），才在全部 2,699 篇处理完毕后的 `Publishing` 阶段执行**1 次** `OptimizeLexicalIndexAsync(ct)` + `PRAGMA wal_checkpoint(TRUNCATE)`（控制 WAL 体积不再无限膨胀至 1.1 GB）。
2. **`BackfillLexicalIndexAsync` 幂等与空操作守卫（Strategy + Early-Return）**：
   - 在 `BackfillLexicalIndexAsync` 中：若 `processed == 0`（未写入任何新切片）且未触发修复，**严禁调用 `OptimizeLexicalIndexAsync(ct)`**。
   - 当 `checkpoint <= 0` 但 `distinctIds > 0` 时，采用 `WHERE rowid > (SELECT COALESCE(MAX(chunk_rowid), 0))` 增量补齐，避免轻易执行 `ClearLexicalIndexAsync()` 推倒重来。
3. **单文件超时熔断与日志可观测**：
   - 为 `_extractorRouter.ExtractAsync` 叠加单文件 `CancellationTokenSource.CreateLinkedTokenSource` 超时保护（如 60 秒），防止单个损坏超大文件拖死整批 2,699 个文档，并在日志输出当前处理文件名与每 50 篇耗时统计。

---

## 4. 防回归门禁与单元测试设计

为彻底杜绝同类 $O(N^2)$ 性能退化与状态统计丢失回归，需同步补充以下测试与门禁：

1. **门禁 1：`SyncWorker_LoopMustNotInvokeFullBackfillOrOptimizePerDocument`**
   - **目标**：静态源码门禁或 Mock `IKnowledgeBaseStore` 行为测试：同步 10 篇文档时，`EnsureLexicalIndexAsync` / `BackfillLexicalIndexAsync` / `OptimizeLexicalIndexAsync` 在文档循环内调用次数 **必须为 0**（整批收尾最多调用 1 次 `OptimizeLexicalIndexAsync`）。
2. **门禁 2：`BackfillLexicalIndex_NoOpDoesNotTriggerFts5Optimize`**
   - **目标**：对已对齐代次的 `SqliteKnowledgeBaseStore` 连续调用两次 `BackfillLexicalIndexAsync`，验证第二次 `processed == 0` 且在 `O(1)` 时间内返回（`< 20 ms`），不触发 `OPTIMIZE`。
3. **门禁 3：`AIQueryStatus_AggregatesKnowledgeBaseLexicalIndexWhenLegacyBm25Empty`**
   - **目标**：当旧版 `_bm25Store` 为空而 `IKnowledgeBaseStorageManager` 存在已索引词法库时，`/api/ai/status` 必须返回 `Bm25HasIndex = true` 且 `Bm25IndexedDocuments > 0`。

---

## 5. 正式环境部署、清空重建与实测验收

1. **门禁与回归测试**：`SyncAndLexicalStatusGateTests`、`EndpointScopeParityGateTests`、`NerCurationTests` 共 12 项测试全部通过（`0` 失败）。
2. **正式环境清空与重建**：
   - 使用 `referencerag:dev-rocm` 镜像重建正式容器 `reference-rag`（端口 `5123`）。
   - 停止容器并清理全部知识库历史数据（`/app/data/kbs/*/kb.db*`），重启后为「小说」「Notes」「默认知识库」触发全量同步重建。
3. **实测指标对比**：
   - **`/api/ai/status`**：`Bm25HasIndex` 从 `false`（`0`）恢复为 `true`（`Bm25IndexedDocuments: 174` 随同步持续增长）。
   - **同步速度与磁盘体积**：`小说` 首个连接器（`264/264`）约 30 秒完成（`kb.db` `197MB`、`kb.db-wal` `41MB`，彻底消除 11 GB / 1.1 TB I/O 膨胀）；`Notes` 同步速度约 `25 文件/秒`（45 秒内从 `45/6786` 推进至 `1195/6786`）。
