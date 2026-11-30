# 知识图谱构建性能优化与 Obsidian 风格可视化调研方案

本文针对以下两个核心问题展开工程调研与架构设计：
1. **构建性能深度优化**：在当前并行管道（约 `0.18 篇/秒` 处理 34 部长篇小说）的基础上，进一步突破长尾与全量/增量构建瓶颈；
2. **Obsidian 风格交互式关系图谱可视化**：支持按知识库、文档、节点类型、连接度过滤与多跳探索，并在 1,000 ~ 10,000+ 节点规模下保持流畅交互。

---

## 第一部分：构建性能还能如何优化？（目标：增量秒级、全量提速 4~10 倍）

### 1.1 当前性能瓶颈诊断
实测 34 部金庸全集重建耗时约 180 秒（`0.18 篇/秒`），瓶颈主要集中在以下 5 个环节：

1. **缺少内容指纹增量跳过（每次全量清库重算）**：
   - `GraphController.cs` 每次重建先 `ClearAllAsync()`，哪怕 34 本书中只改了 1 本，也要重新对全部 34 本跑完 `jieba.NET` POS 标注。
2. **大文件长尾阻塞（文件级并行，单文件内串行）**：
   - `Parallel.ForEachAsync` 按文件并行，但单本 3~5MB 的小说（如《天龙八部》《鹿鼎记》）在一个线程内串行执行百万字分词，成为尾部延迟瓶颈。
3. **双次 `Split('\n')` 与无差别英文正则扫描**：
   - `GraphBuildPipeline` 为提取标题执行了一次 `content.Split('\n')`，`EntityNerExtractor` 内部又执行了第二次 `text.Split('\n')`，产生大量大数组与子串 GC 分配；
   - 纯中文段落依然逐段执行 `PascalCaseTermRegex().Matches(slice)`。
4. **单文件单事务提交（fsync 放大）**：
   - `SqliteGraphStore.UpsertFileGraphAsync` 每处理 1 个文件就 `BeginTransaction() ... Commit()` 一次，包含数千次单文件级磁盘同步开销。
5. **大量高频 `heading` 节点挤占写入与检索**：
   - 2000 章小说产生的数千个 `heading` 节点与实词节点混在同一事务逐条执行，SQLite WAL 写压力集中。

### 1.2 具体性能优化方案

| 优化项 | 具体做法 | 预期收益 |
| :--- | :--- | :--- |
| **P0: 增量指纹跳过 (`IncrementalHashStrategy`)** | 在 `document` 节点的 `metadata` 记录 `contentHash`（或 `size + mtime`）与 `nerVersion`。重建时默认走增量模式：未变更文档直接跳过，仅更新新增/修改/删除文件；另提供「强制全量重建」开关。 | **增量重建提速 20x~100x**（日常改几篇文档秒级完成） |
| **P0: 零分配行扫描 + 中文段落跳过英文正则** | 改用单次 `StringReader` / `ReadOnlySpan<char>` 流式扫描同时提取标题与收集段落；扫描段落前先判断 `HasAsciiUpper(slice)`，纯中文段落跳过 `PascalCaseTermRegex`。 | **减少 40%~60% 临时字符串 GC 压力** |
| **P1: 单本超长文本分块并行 NER** | 对超过 `200KB` 的单篇大文档，按自然段批（如每 `50KB` 一批）并行调用 `PosSegmenter.Cut`（`PosSegmenter` 词典查询只读线程安全），最后合并频次字典。 | **消除单本巨著长尾阻塞，提速 2x~4x** |
| **P1: 批事务合并提交 (`BatchUpsertAsync`)** | `Channel` 消费端改为按批聚合（每 `8` 篇文档或累积 `3000` 个节点/边）开启一次 SQLite 事务批量写入，并配合 `PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY;`。 | **SQLite 入库耗时降低 50%~80%** |
| **P2: 状态机增设 `IncrementalChecking` 阶段** | `GraphBuildStateMachine` 细化为 `Idle -> Scanning -> Diffing -> Building -> Persisting -> Completed`，前端同时显示「跳过未变更 X 篇 / 重建 Y 篇」。 | 遥测更精准透明 |

---

## 第二部分：Obsidian 风格知识图谱可视化调研与方案

### 2.1 业界主流方案与技术栈对比
参考 Obsidian 关系图谱（深色画布、按节点类型与连通度分层着色、节点半径映射度数、中心聚类与外围星团布局、悬停高亮一跳邻居、缩放渐显标签、支持按目录/标签/孤立点/深度实时过滤）：

| 技术方案 | 渲染机制 | 5,000+ 节点性能 | 集成复杂度（本项目 ESM 免构建） | 结论 |
| :--- | :--- | :--- | :--- | :--- |
| **SVG / DOM（如 D3 SVG / ECharts SVG）** | 浏览器 DOM 节点 | 差（>800 节点即明显掉帧卡顿） | 低 | **不采用**（无法承载 4,000+ 节点图谱） |
| **HTML5 Canvas 2D + Web Worker (`d3-force` / 自研四叉树力导向)** | 2D Canvas 光栅化 + 后台线程计算力导向物理坐标 | 良~优（300 ~ 3,000 节点 60fps；Web Worker 隔离确保 UI 零卡顿） | **极低**（零第三方依赖或仅单文件引入，完全契合 `vendor/` ESM 免构建规范） | **一期首选（轻量零依赖方案）** |
| **`sigma.js` (v3+) + `graphology` + `forceatlas2`** | WebGL GPU 顶点着色器批量渲染 | **极佳**（轻松支撑 10,000 ~ 100,000+ 节点 60fps） | 中（需将 ESM 产物打包托管至 `vendor/`，符合离线私有部署要求） | **二期/超大规模图谱升级方案** |
| **`force-graph` (Three.js/WebGL)** | Three.js WebGL + `d3-force` | 优（需在物理收敛后停止 tick 或放进 Web Worker） | 中（包体积较大） | 备选（偏 3D 展示场景） |

> **现有前端库核查**：当前 `Business/ReferenceRAG.Business/wwwroot/vendor/` 仅包含 `vue.js`、`vue-router.js`、`naive-ui.js`、`axios.js`、`marked.js`、`signalr.js`、`icons.js`，尚未引入图谱可视化库。

---

### 2.2 设计模式与总体架构设计

为兼顾**即刻可用的轻量高性能**与**未来平滑升级 WebGL（`sigma.js`）**，前后端均采用经典设计模式解耦：

```mermaid
flowchart LR
    A["Graph.js 过滤状态机 (Filter StateMachine)"] --> B["GET /api/graph/view (后端按 KB/文档/类型/TopN 裁剪)"]
    B --> C["IGraphDataAdapter (数据适配: GraphNode/Edge -> 视觉节点半径/颜色/聚簇)"]
    C --> D["IGraphLayoutStrategy (Web Worker 力导向 / ForceAtlas2)"]
    D --> E["IGraphRendererAdapter (Canvas 2D 引擎 / 未来 Sigma WebGL 引擎)"]
```

#### 1. 后端增强：新增图谱视图裁剪接口（`GET /api/graph/view`）
当前 `GraphController.cs` 已有 `stats`、`search`、`neighbors`、`subgraph`、`document-entities`，但缺少直接服务于全局/局部可视化画布的裁剪接口。建议新增：
- **过滤参数**：
  - `kbId`：指定知识库（或全部知识库聚合）；
  - `documentId` / `pathPrefix`：指定文档或目录过滤（仅返回该文档自身及其 1~2 跳关联节点/边）；
  - `types`：按 `document,heading,person,location,org,term,tag,external` 多选过滤；
  - `includeHeadings`（默认 `false`！）：章节标题动辄上千个且高度重复，全局关系图谱默认隐藏 `heading` 节点（仅在过滤单文档或勾选时展示），让核心人物/文档/门派网络清晰呈现；
  - `includeOrphans`：是否展示孤立节点（无任何边连接的节点）；
  - `maxNodes`（默认 `800`，可选 `300 / 800 / 1500 / 3000`）：按**节点度数（连接边数）降序 Top-N** 裁剪，并仅返回两端都在 Top-N 集合内的边，确保画布始终清爽且不卡死。

#### 2. 前端架构（`Business/ReferenceRAG.Business/wwwroot/app/services/graph/`）
1. **适配器模式（`GraphViewAdapter` & `IGraphRendererAdapter`）**：
   - **数据适配器**：将后端节点/边转换为统一视觉模型（按类型着色：文档=青绿 `#18a058`、人物=琥珀金 `#f0a020`、地名=天蓝 `#2080f0`、机构/门派=紫 `#a855f7`、术语=青 `#06b6d4`、标签=粉 `#ec4899`；节点半径按连接度数对数缩放 `4px ~ 16px`）。
   - **渲染器适配器**：首期提供 `Canvas2DGraphRenderer`（支持平移、滚轮缩放、节点拖拽、悬停高亮一跳邻接网 + 其余节点 15% 淡出、缩放级别自适应显示节点文字标签），未来可零改动替换为 `SigmaWebGLGraphRenderer`。
2. **策略模式（`IGraphLayoutStrategy`）**：
   - 将物理力学模拟放进独立 **Web Worker**（或分帧时间片 `requestAnimationFrame` + 空间网格加速斥力），支持：
     - 「辐射星团布局」（类似 Obsidian，文档与核心实体居中、外围小节点按连接聚集）；
     - 「收敛自动休眠」（动能低于阈值后停止物理 tick，静止状态下 CPU 占用 0%）。
3. **状态机模式（`GraphVisualStateMachine`）**：
   - 状态：`Idle -> Loading -> LayoutRunning -> Settled -> Error`；
   - 管理过滤条件变更防抖、选中节点锁定聚焦（再次点击或双击直接跳转到 [Reader.js](../../Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js) 打开对应文档/搜索实体）、以及与下方列表/邻居遍历面板的双向联动。

---

## 3. 落地节奏建议

1. **阶段一（可视化核心闭环 + 性能 P0）**：
   - 后端新增 `GET /api/graph/view`（支持按 KB、文档、节点类型、隐藏标题、孤立点、度数 Top-N 裁剪）与增量内容哈希跳过；
   - 前端在 `Graph.js` 上方新增「可视化关系图谱」画布卡片（Canvas 2D + 空间网格斥力优化 + Obsidian 暗夜发光配色 + 过滤工具条 + 点击节点聚焦/打开阅读器）。
2. **阶段二（构建极致提速 + 超大图谱 WebGL）**：
   - 后端落地单本长文分块并行 NER + `Channel` 批量事务提交；
   - 若知识库节点突破 `5,000+` 需同屏全显，在 `vendor/` 引入 `sigma.js` 实现 WebGL 渲染适配器无缝替换。
