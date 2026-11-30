# 知识图谱布局异常诊断、权重视觉分级与聚焦隔离优化方案

> **文档状态**: 调研与设计完成（待执行）  
> **关联模块**: `GraphCanvasEngine.js`、`graph-layout.worker.js`、`Graph.js`、`SqliteGraphStore.cs`、`GraphController.cs`  
> **调研背景**: 针对 5124 端口实测反馈的「中心全为连线、节点被推成外围空心环」、「适应画布仅见局部连线」、「高权重核心人物与普通实体大小无差异」、「缺少仅显示选中实体关联模式」等问题，结合当前系统代码与业界主流图谱可视化方案进行根因诊断与架构设计。

---

## 一、现状问题根因诊断（基于代码与实测截图）

### 1.1 为什么「中间都是链接线、没有节点」？
在 [graph-layout.worker.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/graph-layout.worker.js#L72-L86) 中，弹簧胡克定律的**矢量符号写反了**：

```js
const dx = dst.x - src.x;               // 向量方向：src -> dst
const dy = dst.y - src.y;
const dist = Math.sqrt(dx * dx + dy * dy) || 1;
const diff = (LINK_DISTANCE - dist) / dist; // 当 dist > LINK_DISTANCE 时，diff 为负数！
const fx = dx * diff * kLink;           // fx 指向 dst 的反方向（推离 dst）
const fy = dy * diff * kLink;
if (!src.pinned) { src.vx += fx; src.vy += fy; } // src 被推离 dst！
if (!dst.pinned) { dst.vx -= fx; dst.vy -= fy; } // dst 被推离 src！
```

- **物理后果**：所有存在连线的节点之间不但没有「弹簧拉力」，反而在距离大于 `LINK_DISTANCE (56)` 时产生**随距离线性增大的强斥力**，把全图节点一路推向最外围，直到与中心向心力 `GRAVITY (0.055)` 平衡，形成一个**巨型空心圆环**，而所有连线横穿空心圆心，导致画面中心全是密集的交叉连线。

### 1.2 为什么「适应画布后只能看见局部连接线」？
1. **缩放下限硬截断**：在 [GraphCanvasEngine.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L807) 中：
   ```js
   const scale = Math.min(1.8, Math.max(0.12, Math.min((w * 0.82) / spanX, (h * 0.82) / spanY)));
   ```
   当空心环直径达到数万像素时，理想缩放比约为 `0.02~0.04`，但被 `Math.max(0.12, ...)` 强行截断在 `0.12`，导致视口永远只能框住中心 `12%` 比例的局部区域（恰好是只有连线、没有节点的中空地带）。
2. **缺少抗离群点保护**：若少数孤立节点或边缘集群飞得较远，普通 `min/max` 包围盒会把中心点拉偏、把有效视图缩得极小。

### 1.3 为什么「实体之间没有权重差异」？
1. **后端未聚合频次/权重**：目前 `GraphViewNode` 仅传递 `degree`（关联边条数）。实际上在 `graph_edges.line_number` 中已持久化了 `mentions` 出现频次和 `co_occurs` 共现权重，但 [SqliteGraphStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs#L698-L720) 尚未聚合并返回 `Weight`。
2. **前端半径映射区间过窄且封顶过早**：在 [GraphCanvasEngine.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L46) 中：
   `radius = Math.min(16, Math.max(3.5, 3.5 + Math.log2(degree + 1) * 2.1))`
   `degree = 28` 时半径已达 `13.7px`，`degree = 410`（如核心主角黄蓉）被 `Math.min(16, ...)` 封顶在 `16px`，视觉上与普通配角几乎无差异。

### 1.4 为什么选中实体后依然满屏干扰线？
- 当前选中/悬停节点时（`GraphCanvasEngine.js` 第 384、880 行），非关联节点和边仅做透明度降级（WebGL 下 `alpha = 0.04` / `0.14`）。当图中存在 3000+ 条边时，大量 `0.04` 透明度的线叠加在一起依然会形成明显灰雾网格，无法聚焦查看单一实体的纯净关系网。

---

## 二、业界主流方案对比与现有基础设施评估

### 2.1 业界主流方案对比

| 方案 / 产品 | 核心物理与渲染技术 | 权重映射与聚焦交互 | 对本项目的借鉴与取舍 |
| :--- | :--- | :--- | :--- |
| **Obsidian Graph View** | Verlet 力导向（Center/Repel/Link 三力）+ Canvas/WebGL | 节点大小随连接度缩放；内置 **Local Graph（局部图谱）** 支持 1~3 跳深度隔离；低缩放自动淡出标签 | **交互标杆**：完全借鉴其「深度 1~2 跳局部隔离 + Hub 节点优先显标 + 边权透明度分级」交互设计 |
| **Sigma.js + Graphology** | WebGL 渲染 + ForceAtlas2（度数相关质量 + Barnes-Hut $O(N \log N)$） | 节点尺寸、标签阈值与边粗细均支持 Reducer 动态映射 | 借鉴 ForceAtlas2 的「**Hub 节点质量更大（防被推飞、自然居于聚类核心）**」与空间四叉树思路 |
| **Cosmograph** | GPU 物理模拟 + WebGL Instanced 渲染十万级节点 | 支持选中子图隔离（Focus mode）与权重色阶/尺寸映射 | 本项目无 npm/Vite 打包管线，引入重型第三方捆绑包违背当前 ESM 无构建约定 |

### 2.2 当前系统可复用基础设施
- **前端渲染与线程架构**：已具备 `WebGLGraphRenderer`、`Canvas2DGraphRenderer`、`graph-layout.worker.js`（Transferable `Float32Array` 零拷贝传坐标）及 `GraphVisualStateMachine`、`GraphViewAdapter`，无需引入外部库即可直接升级算法与交互。
- **后端存储契约**：`graph_edges.line_number` 已存储 `mentions` 频次与 `co_occurs` 共现权重，只需在 `SqliteGraphStore.GetGraphViewInternal` 中一次全表扫描时顺带累加 `weightMap` 即可零额外查询成本输出权重。

---

## 三、可行性设计与架构优化（设计模式落地）

### 3.1 物理引擎修复与质量优化（`graph-layout.worker.js` + `Canvas2DGraphRenderer`）
1. **修复弹簧力符号**：
   ```js
   const diff = (dist - LINK_DISTANCE) / dist; // 正值=拉近，负值=推开
   const fx = dx * diff * kLink;
   const fy = dy * diff * kLink;
   src.vx += fx; src.vy += fy;
   dst.vx -= fx; dst.vy -= fy;
   ```
2. **引入节点质量（ForceAtlas2 Hub 居中原则）与防重叠碰撞**：
   - 节点质量 `mass = 1 + Math.log2(degree + 1) * 0.6`。高权重节点受斥力偏移更小、向心力更稳，自然沉淀在所属文档/人物集群中心，不再被推到边缘。
   - **边权引力加权**：`co_occurs` 或 `mentions` 权重越高的边，弹簧系数适当放大（`1 + Math.min(2, Math.log10(edgeWeight + 1))`），让强关联实体（如主角与其核心门派/伴侣）紧凑聚拢。
   - **空间网格优化**：保持 $O(N)$ 近似空间哈希加速，同时对超近距离（`dist < rA + rB + 4`）施加柔和碰撞分离力，避免大节点互相遮挡。
3. **修复 `fitToView()` 适应画布算法**：
   - 将最小缩放下限从 `0.12` 放宽至 `0.015`。
   - 对 500 节点以上大图采用 **P2 ~ P98 分位包围盒**（忽略极少数飞散孤立点），确保点击「适应画布」后稳定将主体图谱铺满视口 82% 区域。

### 3.2 设计模式 1：聚焦隔离模式（`IGraphFocusStrategy` + 状态机扩展）
- **交互入口**：
  - 顶部工具栏新增聚焦模式切换：**「全图高亮」 / 「仅看选中关联 (1跳 / 2跳)」**。
  - 点击任意实体节点时，右下角详情浮窗同步提供 **「仅看关联」**、**「扩展 2 跳」**、**「显示全图」** 快捷按钮；支持搜索框选中节点后自动进入关联隔离视图。
- **状态机流转（`GraphVisualStateMachine`）**：
  - 状态扩展为：`idle -> loading -> layout -> settled -> focused（高亮淡出） / isolated（邻域隔离）`。
  - 在 `isolated` 模式下，前端通过 `BFS` 计算选中节点的 $K$ 跳子图集合（$O(V + E)$，< 1ms），**仅绘制子图内的节点与边**（其余节点/边完全隐藏不参与渲染与命中检测），并自动将子图平滑 `fitToView` 居中放大！

### 3.3 设计模式 2：权重尺寸与视觉分级（`INodeSizingStrategy` + `GraphViewAdapter`）
1. **后端权重聚合（`SqliteGraphStore.cs` & `GraphModels.cs`）**：
   - `GraphViewNode` 新增 `int Weight`（默认 0）：在 `GetGraphViewInternal` 扫描 `graph_edges` 时，对 `mentions` 和 `co_occurs` 边累加 `line_number`（即出现频次/共现次数）到 `weightMap[fromId]` / `weightMap[toId]`。
   - 保持 `Degree`（连接度）与 `Weight`（出现/共现总权重）双指标，前端详情卡同时展示「连接度」与「累计权重」。
2. **前端尺寸策略模式（`NodeSizingStrategy`）**：
   - 支持切换/默认使用 **「按权重（频次+共现）」** 或 **「按连接度」**：
     ```js
     // 混合幂律/对数缩放：兼顾小节点可见性与 Hub 节点统治力（范围 3.5px ~ 28px）
     const score = mode === 'weight' ? Math.max(degree, weight) : degree;
     const norm = Math.log1p(score) / Math.log1p(Math.max(10, maxScore));
     const radius = 3.5 + Math.pow(norm, 1.35) * 24.5;
     ```
   - **渲染顺序与视觉层级**：
     - 节点按 `radius` 从小到大绘制，确保核心大节点永远在最上层不被小节点遮住。
     - **边透明度与 LOD 分级**：全局视图下根据边权 `weight` 动态分配透明度（普通弱边 `0.06~0.12`，高权重强关系边 `0.28~0.45`），彻底消除「满屏蜘蛛网」；标签层优先渲染 `radius` 最大的 Top 30 核心节点，小节点随缩放 `scale` 渐进显现。

---

## 四、实施计划与预期效果

| 阶段 | 改动文件 | 核心交付 | 预期效果 |
| :--- | :--- | :--- | :--- |
| **1. 物理引擎与适应画布修复** | `graph-layout.worker.js`, `GraphCanvasEngine.js` | 修复弹簧力符号、引入节点质量与边权引力、修复 `fitToView` P2-P98 包围盒与 `0.015` 缩放下限 | 彻底消除「空心圆环」与「适应画布只见局部线」，形成自然的社区团簇拓扑 |
| **2. 权重聚合与尺寸分级** | `IGraphStore.cs`, `SqliteGraphStore.cs`, `GraphCanvasEngine.js`, `Graph.js` | 后端聚合 `Weight`，前端实现 `3.5px~28px` 分级渲染、大节点置顶、边权透明度分级 | 「黄蓉」「郭靖」「天龙八部」等核心节点显著放大居中，视觉主次一目了然 |
| **3. 仅看选中实体关联模式** | `GraphCanvasEngine.js`, `Graph.js` | 实现 `1跳 / 2跳` 邻域隔离过滤、状态机流转、点击浮窗快捷切换与自动居中 | 点击任意实体可一键剥离无关干扰，纯净查看其 1~2 跳核心关系网 |

---

## 五、验收标准
1. 全局视图与单文档视图下不再出现外围空心环，节点自然聚簇分布在画布中心区域；
2. 点击「适应画布」能完整囊括主体图谱（含绝大部分节点与连线），无局部截断；
3. 高频/高连接度实体节点半径明显大于普通实体，低权重边不糊屏；
4. 点击任一实体后点击「仅看关联」，画布立即隐藏无关节点与连线并自动居中展示 1 跳/支持扩展 2 跳关系网络。
