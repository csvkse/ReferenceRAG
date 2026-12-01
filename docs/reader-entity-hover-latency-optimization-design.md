# 文本阅读器实体悬浮弹窗加载缓慢根因分析与性能优化方案

> **文档状态**：调研与架构设计定稿（只读源码核实，未修改业务代码）  
> **关联提交**：`f5b1087`（`v1.0.51-120-gf5b1087`，2026-12-01 05:19:35 +08:00）  
> **核心结论**：当前实体悬浮弹窗"等待几秒"并非单一原因，而是 **前端 2 次串行 RTT 瀑布流 + 未传 `kbId` 引发全库扇出 + 后端 `LIKE '%...%'` 无索引全表扫描 + `_writeGate` 串行锁下 N+1 SQLite 查询** 四重瓶颈叠加所致。通过 **契约下沉（`document-entities` 预携带 `nodeId`/摘要）+ 聚合直查端点 + `kbId` 精准路由 + 后端 SQL 批量/索引优化 + 前端 LRU 与 `AbortController` 状态机**，可将热路径响应从数秒级降至 **0ms（缓存命中）/ < 30ms（冷查询）**。

---

## 1. 版本溯源与现状核实

### 1.1 引入变更的版本
通过 `git log -S "正在加载图谱关联"` 与 `git log -S "entityHoverDetails"` 核实：
- **引入提交**：`f5b108713d2d3987e1afdda8c7db02d4e0361a60`（Tag 基准：`v1.0.51-120-gf5b1087`）
- **提交信息**：`feat(ner,graph,reader): add unified lexical/NER curation, long-text playground/benchmark, ONNX/HTTP NER providers & graph pipeline optimizations`
- **改动范围**：在该提交之前，`Reader.js` 的实体高亮仅展示基础名称与频次，不触发悬浮二次图谱关联查询；`f5b1087` 新增了 `entityHoverDetails`、`ensureEntityHoverDetails`、`handleMarkdownEntityMouseOver` 及“正在加载图谱关联…”异步加载卡片。

### 1.2 真实代码入口核实
1. **文档加载阶段（已拿到 `kbId`，但前端丢弃、后端丢弃 `nodeId`）**：
   - 前端 `Reader.js:980-1012` (`loadDocumentEntities`) 调用 `graphApi.documentEntities(targetPath, undefined, 80)`（`api/index.js:314`）。
   - 后端 `GraphController.cs:968-1149` (`GetDocumentEntities`) 已解析出 `resolvedKbId` 并在图谱中遍历 `lease.Store.GraphStore.GetNeighborsAsync(nodeKey, depth: 1)` 拿到每个实体的 `GraphNode`，但 `DocumentEntityDto` 仅投影 `(Name, Type, Frequency, Description)`，丢弃了 `n.Id`；前端 `loadDocumentEntities` 也未保存 `res.data?.kbId`。
2. **悬浮触发阶段（3 种阅读视图均在 Hover 瞬间才发请求）**：
   - Markdown 视图：`Reader.js:1181-1210` (`handleMarkdownEntityMouseOver`) 经过 `110ms` 定时器后打开浮层并调用 `ensureEntityHoverDetails(entity)`。
   - 滚动文本视图：`Reader.js:3209` `<n-popover trigger="hover" @update:show="(v) => v && ensureEntityHoverDetails(seg.entity)">`。
   - 翻页视图：`Reader.js:3420` 同样使用 `n-popover` 监听 `@update:show` 调用 `ensureEntityHoverDetails`。
3. **详情拉取瀑布流（`Reader.js:1081-1161` `ensureEntityHoverDetails`）**：
   - 第 1 步：`await graphApi.search(name, 8)`（**未传 `kbId`**）。
   - 第 2 步：从搜索结果匹配出 `matchedNode.id`，再串行 `await graphApi.neighbors(nodeId, 1)`（**仍未传 `kbId`**）。
4. **后端执行路径（`GraphController.cs` + `SqliteKnowledgeBaseStore.cs`）**：
   - `GraphController.Search`（`655-694`）：当 `kbId` 为空时，调用 `ResolveAuthorizedReadScopeAsync(null)` 遍历**所有已授权知识库**，逐库 `AcquireLeaseAsync` 后调用 `SearchNodesAsync(q, limit)`。
   - `SqliteKnowledgeBaseStore.SearchNodesAsync`（`3231-3252`）：在 `_writeGate` 互斥锁内执行 `SELECT ... FROM graph_nodes WHERE title LIKE '%query%' OR id LIKE '%query%' LIMIT @limit`。而 `graph_nodes`（`178-184`）仅对 `id` 建了主键索引，**`title` 无索引**，且前缀 `%` 强制全表扫描。
   - `GraphController.GetNeighbors`（`600-653`）：当 `kbId` 为空时，再次遍历**所有已授权知识库**，且**即使在第一个库命中也不会提前退出**，而是继续扫描剩余所有库。
   - `SqliteKnowledgeBaseStore.GetNeighborsAsync`（`3191-3229`）：在 `_writeGate` 互斥锁内先查边表 `GetEdgesInternal`，随后在 `while (queue.Count > 0)` 循环中对**每个邻接节点逐个执行 `GetNodeInternal(current, conn)`**（典型 N+1 SQLite 查询）。对于热门实体（如"大山"关联数十/数百篇文档与章节及共现词），单次请求即产生数百次 SQL 查询，并将全部 `document`/`heading`/实体节点序列化返回给前端，前端却只统计 `docCount`、`chapterCount` 和前 6 个关联实体。

### 1.3 瓶颈时序图（当前现状）

```mermaid
sequenceDiagram
    autonumber
    actor User as 用户鼠标悬停实体
    participant UI as Reader.js (ensureEntityHoverDetails)
    participant API as GraphController (search / neighbors)
    participant Store as SqliteKnowledgeBaseStore (_writeGate)

    User->>UI: Hover 实体（如 "大山"）
    Note over UI: Markdown 模式先等待 110ms 防抖
    UI-->>User: 弹出卡片，显示 "正在加载图谱关联…"
    UI->>API: GET /api/graph/search?q=大山&limit=8 (无 kbId!)
    loop 遍历全部已授权知识库
        API->>Store: AcquireLeaseAsync + _writeGate.WaitAsync()
        Store-->>API: WHERE title LIKE '%大山%' (无索引全表扫描)
    end
    API-->>UI: 返回 nodes[] (耗时 T1)
    UI->>API: GET /api/graph/neighbors?nodeId=xxx&depth=1 (无 kbId!)
    loop 再次遍历全部已授权知识库 (不提前终止)
        API->>Store: AcquireLeaseAsync + _writeGate.WaitAsync()
        Store->>Store: GetEdgesInternal(nodeId)
        loop N+1 查询: 对每个邻接文档/章节/实体
            Store->>Store: GetNodeInternal(neighborId)
        end
        Store-->>API: 返回完整节点与边列表
    end
    API-->>UI: 返回全量邻接图 (耗时 T2)
    Note over UI: 前端过滤出 docCount / chapterCount / 前6个实体
    UI-->>User: 刷新卡片内容 (总等待 = 110ms + T1 + T2，快速划过多个实体时 _writeGate 排队加剧至数秒)
```

---

## 2. 五维模型定义与非目标定界

### 2.1 五维模型
| 维度 | 定义 |
| :--- | :--- |
| **操作 (Action)** | 实体悬浮预览的**数据预取、按需聚合查询、LRU 内存缓存、过时请求取消**。 |
| **对象 (Object)** | `Reader.js` 中高亮的图谱实体（`Person`、`Location`、`Org`、`Term` 等）及其 1-hop 轻量摘要（`docCount`、`chapterCount`、`relatedEntities` Top 6、`nodeId`、`kbId`）。 |
| **范围 (Scope)** | 1) 前端：`Reader.js`、`api/index.js` 及新增轻量 `EntityHoverService`；2) 后端：`GraphController.cs`（`document-entities` 与新聚合端点）、`SqliteKnowledgeBaseStore.cs`（`graph_nodes(title)` 索引与批量查询）。 |
| **表达 (Expression)** | 悬浮卡片打开即展示已有摘要（本地窗口命中次数 + 已预取的图谱摘要）；仅当冷未命中时才显示加载态，且控制在 **< 50ms** 完成，支持悬停移出立即取消。 |
| **上下文 (Context)** | 当前阅读文档所属的 `path` 与 `resolvedKbId`（优先限定在单库内检索；仅当未归属知识库时回退受控范围）。 |

### 2.2 非目标定界 (Non-Goals)
1. **不做全图谱预加载到浏览器**：大型知识库可能有数万实体节点与数十万边，不能把整张图谱随文档一次性拉入前端内存。
2. **不改变全图可视化页面 (`Graph.js`) 的 `GetNeighborsAsync` 完整图结构语义**：完整子图仍保留 `Nodes + Edges` 返回，仅对其内部 N+1 查询做透明性能优化，不破坏 `Graph.js` 契约。
3. **不引入外部缓存中间件（如 Redis）**：保持单机/容器嵌入式 SQLite + 进程内 `IMemoryCache` / `ConcurrentDictionary` 零外部依赖架构。

---

## 3. 逻辑边界与设计模式选型

### 3.1 关键逻辑边界分析
1. **空值与无图谱文档回退**：当文档尚未入图、由 `_fallbackNerExtractor` 实时兜底抽取实体时，实体不存在 `nodeId`。此时应直接标记为 `hasGraphNode: false`，悬浮时**不再无效请求** `/api/graph/search` 与 `/api/graph/neighbors`，直接展示“文档内局部实体（暂未入图）”。
2. **并发与请求风暴（快速扫过文本）**：鼠标快速划过一排实体时，若每个实体都发请求，会瞬间占满浏览器 6 条 HTTP 并发连接并阻塞后端 `_writeGate`。必须使用 **Intent 延迟 + 单飞取消 (`AbortController`) + 同名请求去重 (In-flight Deduplication)**。
3. **乱序响应（Race Condition）**：实体 A 的慢请求晚于实体 B 返回时，不得覆盖当前悬停卡片（由状态机 `generation` + `activeEntityName` 校验）。
4. **取消与缓存污染**：被 `AbortController.abort()` 取消的请求不得写入 `loaded: true` 的空缓存，应回滚为 `idle` 状态以便下次重新悬停时正常加载。
5. **回退机制**：若新聚合端点异常或旧版后端未升级，前端通过边界适配器平滑降级，不影响文内定位与图谱跳转按钮的可用性。

### 3.2 设计模式选型与“删除实验”
| 模式 | 对应变化点 | 核心职责 | “删除实验”检验（为何不能删） |
| :--- | :--- | :--- | :--- |
| **状态机模式 (`EntityHoverStateMachine`)** | 悬停生命周期：`Idle -> IntentPending -> Fetching -> Ready / Fallback / Cancelled` | 管理 `generation`、防抖定时器、`AbortController` 取消与异常回滚，防止乱序与取消污染缓存。 | 若删除状态机直接写 `loading` 布尔 flag（现状），快速划过多个实体时无法取消在途请求且取消后易留下脏缓存状态。 |
| **边界适配器模式 (`EntitySummaryAdapter`)** | 数据来源解耦：1) `document-entities` 随文下发摘要；2) 轻量直查端点 `/graph/entity-summary`；3) 降级旧接口 | 屏蔽不同后端版本/来源的数据结构差异，统一输出 `{ nodeId, kbId, docCount, chapterCount, relatedEntities, windowHits }`。 | 若删除适配器，视图层需硬编码判断图谱实体与实时 NER 实体及新旧接口字段映射，违反单一职责。 |
| **策略模式 (`HoverPrefetchStrategy`)** | 预取时机：`DocumentPrefetch`（随 `document-entities` Top-N 预携带） vs `OnDemandFetch`（冷未命中单飞拉取） | 将当前文档高频前 30~80 个实体的轻量摘要在 `document-entities` 一次聚合返回，悬浮即 0ms 命中；冷门实体按需拉取并入 LRU。 | 若仅靠单一 OnDemand 策略，首次悬停热门实体仍必然有至少 1 次网络 RTT；结合双策略可实现高频实体 0ms 瞬开。 |

### 3.3 悬停状态机图

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> CacheHit : 悬停且 LRU/预取命中
    CacheHit --> [*] : 0ms 立即渲染
    Idle --> IntentPending : 鼠标移入实体 (启动 60ms~80ms 意图确认)
    IntentPending --> Idle : 鼠标提前移出 (clearTimeout, 零请求)
    IntentPending --> Fetching : 意图确认 -> 签发 generation + AbortController
    Fetching --> Cancelled : 移出/切换新实体 -> controller.abort()
    Cancelled --> Idle : 不写脏缓存
    Fetching --> Ready : 返回成功且 generation 有效 -> 写入 LRU
    Fetching --> Fallback : 超时/网络异常 -> 展示局部频次与操作按钮
```

---

## 4. 基础设施复用与业界方案对比 (ADR)

### 4.1 现有基础设施核实
- **后端**：
  - `GraphController.cs` 已具备 `ResolveAuthorizedReadScopeAsync(kbId)` 与 `_kbStorageManager.AcquireLeaseAsync(..., StorageAccess.ReadOnly)`，支持传入 `kbId` 精确路由单库。
  - `SqliteKnowledgeBaseStore.cs` 已有 `graph_edges(from_id)` 与 `graph_edges(to_id)` 索引，仅缺少 `graph_nodes(title)` 索引及批量节点读取 SQL（`WHERE id IN (...)`）。
  - 项目当前未在 `GraphController` 中注入 `IMemoryCache`（`git grep IMemoryCache` 无命中），但 `Microsoft.Extensions.Caching.Memory` 属于 ASP.NET Core 内置标准库（`services.AddMemoryCache()` 零新包依赖），可与 `CompiledRuleCache.cs` 中的 `ConcurrentDictionary` 失效机制保持一致（在 `graph/rebuild`、`nodes`、`edges` 变更时清理缓存）。
- **前端**：
  - `app/services/reader/ReaderStateMachine.js` 已验证了 `generation + AbortController` 防竞态模式，可直接复用其设计模式。
  - `vendor/axios.js` 原生支持 `{ signal: controller.signal }`。

### 4.2 业界主流方案对比与 ADR 取舍
| 方案 | 典型代表 | 优点 | 缺点 | ADR 取舍 |
| :--- | :--- | :--- | :--- | :--- |
| **A. 纯前端缓存 + 取消（不动后端）** | 基础 SPA Tooltip | 改动最小 | 首次悬停依然需 `search + neighbors` 2 次 RTT + 全库扫描 + N+1 SQL，冷启动仍慢 1~3 秒 | ❌ 不采纳，治标不治本 |
| **B. 悬浮预取 + LRU + `AbortController` + 后端聚合直查端点** | Wikipedia Page Previews / VS Code Hover | 1 次轻量请求直出摘要，快速划过零堆积，LRU 二次命中 0ms | 需新增 1 个轻量后端聚合接口与前端适配层 | ✅ **核心采纳** |
| **C. 文档加载时随 `document-entities` 批量预携带 Top-N 摘要** | Obsidian Page Preview / IDE 符号预索引 | 文档内最常点击的前 80 个实体**首次悬停即 0ms 瞬开**，无任何“正在加载…”闪烁 | 会使 `document-entities` 响应体略增（约 +5~15KB）并增加约 5~15ms 后端 SQL 耗时 | ✅ **与方案 B 组合采纳**（限制 Top-N 且单次批量 SQL 聚合） |

---

## 5. 契约定义与判定表

### 5.1 新增/扩展接口契约

1. **扩展 `GET /api/graph/document-entities`（`DocumentEntityDto` 向后兼容扩展）**
   - 保留现有 `name, type, frequency, description`，新增可选字段：
     - `nodeId?: string`（图谱节点真实 ID；实时 NER 兜底实体为 `null`）
     - `kbId?: string`（所属知识库 ID）
     - `docCount?: number`（关联文档数，仅 SQL `COUNT` 统计）
     - `chapterCount?: number`（关联章节数）
     - `relatedEntities?: Array<{ name: string, type: string }>`（最多 6 个共现/关联实体）
2. **新增轻量聚合端点 `GET /api/graph/entity-summary`**
   - 请求参数：`?name=...&nodeId=...&kbId=...&relatedLimit=6`
   - 响应体（仅返回弹窗所需最小集合，不返回全量节点与边）：
     ```json
     {
       "found": true,
       "kbId": "kb_xxx",
       "nodeId": "location:大山",
       "name": "大山",
       "type": "location",
       "docCount": 14,
       "chapterCount": 27,
       "relatedEntities": [
         { "name": "大理", "type": "location" }
       ]
     }
     ```
   - 后端单条 SQL 聚合（或 `COUNT` + `LIMIT 6` JOIN）配合 `IMemoryCache`（TTL 60s，图谱重建时失效），避免拉取数百个文档节点做全量反序列化。

### 5.2 前端悬停决策判定表

| 条件 | `entity.nodeId` 存在？ | `entity` 已携带/命中 LRU 摘要？ | 前端动作 | 用户感知耗时 |
| :--- | :--- | :--- | :--- | :--- |
| C1 | 否（实时 NER 局部实体） | — | 直接标记 `loaded: true`，不发网络请求 | **0ms** |
| C2 | 是 | 是（`document-entities` 预下发或 LRU 命中） | 直接读取缓存渲染，**跳过加载态** | **0ms** |
| C3 | 是 | 否（冷门实体） | 60ms 意图确认后取消前序请求，携带 `kbId` + `nodeId` + `signal` 请求 `/api/graph/entity-summary` | **< 30ms** |

---

## 6. 分期实施方案与回退点

### Phase 1（P0 止血：消除全库扇出、串行瀑布与 SQLite N+1）
1. **数据库索引与批量查询（`SqliteKnowledgeBaseStore.cs` & `SqliteGraphStore.cs`）**：
   - 初始化时补充 `CREATE INDEX IF NOT EXISTS idx_graph_nodes_title ON graph_nodes(title);`，并将精确匹配优先放在 `SearchNodesAsync` 前列（`title = @exact` 走索引）。
   - 优化 `GetNeighborsAsync`：用单次批量 `SELECT ... WHERE id IN (...)` 替代循环内逐个 `GetNodeInternal`，消除数百次 N+1 往返。
2. **后端精准路由与轻量聚合（`GraphController.cs`）**：
   - 新增 `GET /api/graph/entity-summary`，若传入 `kbId` 与 `nodeId` 直接单库点查；通过 SQL 聚合直接统计 `document`/`heading` 数量并仅取 Top 6 关联实体，接入 `IMemoryCache`（TTL 60s，重建/写操作时 `Invalidate`）。
   - 修复 `GetNeighbors` 在多库遍历时“已命中 Root 节点仍空跑剩余库”的浪费。
3. **前端上下文传递与请求取消（`Reader.js` + `api/index.js`）**：
   - `loadDocumentEntities` 保存 `resolvedKbId`，并将 `kbId` 透传给图谱查询。
   - 引入 `AbortController` 取消在途悬停请求，防止快速划过文本时请求排队堵塞 `_writeGate`。

### Phase 2（P1 治本：随文档预下发轻量摘要，高频实体 0ms 瞬开）
1. **扩展 `GetDocumentEntities`**：在后端单次批量查询中为文档 Top-N 实体附带 `nodeId`、`kbId`、`docCount`、`chapterCount` 与 Top-6 `relatedEntities`。
2. **前端缓存预热与 `EntityHoverService` 封装**：`loadDocumentEntities` 完成后直接填充 `entityHoverDetails`（LRU 容量上限 200），高频实体悬停时零请求、零“正在加载图谱关联…”闪烁。

### Phase 3（P2 极致体验：无锁读连接池优化）
1. **读写并发分离评估**：评估在 SQLite WAL 模式下为 `GetNeighborsAsync` / `SearchNodesAsync` / `GetEntitySummaryAsync` 使用独立只读连接（不抢占 `_writeGate`），彻底消除索引/写入期间前端悬停卡顿。

### 回退点设计
- **后端开关/兼容**：保留 `/api/graph/search` 与 `/api/graph/neighbors` 原有路由与契约不变；`DocumentEntityDto` 新增字段均为可空可选，旧前端完全兼容。
- **前端回退**：若 `/api/graph/entity-summary` 返回 404（旧后端），`EntitySummaryAdapter` 自动退回只展示本地 `windowHits` + 操作按钮（或有限度的单库 `neighbors`），不阻塞文本阅读。

---

## 7. 可测验收矩阵

| 编号 | 验收场景 | 操作步骤 | 预期结果 | 验证方式 |
| :--- | :--- | :--- | :--- | :--- |
| **AC-1** | 高频文档实体零等待 | 打开已入图长文档（如金庸小说），鼠标悬停在任意高亮实体（如“大山”） | 弹窗直接展示关联文档数、章节数与关联实体，**不出现“正在加载图谱关联…”闪烁** | 浏览器 DevTools Network 观察 0 个额外 `/graph/search` 请求 |
| **AC-2** | 冷门实体直查加速 | 悬停在未预下发摘要的实体上 | 仅发出 **1 次** `/api/graph/entity-summary?kbId=...` 请求，无 `/graph/search` 瀑布流，耗时 < 50ms | 后端日志 / Network 面板计时 |
| **AC-3** | 快速扫过取消防堆积 | 鼠标 1 秒内连续划过 10 个不同实体 | 前 9 个未确认意图或已移出的请求被 `AbortController` 取消或防抖拦截，最终仅保留最后停留实体请求，SQLite `_writeGate` 无排队 | Network 面板可见 `canceled` 状态，无 5xx/卡顿 |
| **AC-4** | 未入图局部实体不发无效请求 | 打开未建图谱的新文件（实时 NER 兜底）并悬停实体 | `nodeId` 为空，直接展示局部频次与按钮，不发图谱查询 | Network 面板无 `/graph/search` 或 `/entity-summary` 请求 |
| **AC-5** | 乱序响应不串台 | 模拟实体 A 请求慢于实体 B 返回 | 卡片最终只渲染实体 B 的数据，实体 A 过时响应被 `generation` 校验丢弃 | 前端单元测试 (`node --test`) |
| **AC-6** | 图谱重建后缓存失效 | 重建知识图谱后再次查询同一实体摘要 | `IMemoryCache` 已失效并重新聚合最新数据 | 后端集成测试 (`dotnet test`) |
