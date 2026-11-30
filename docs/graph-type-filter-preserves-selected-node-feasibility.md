# 知识图谱「点击实体类型过滤丢失当前查看实体」：根因调研与解决方案

> **问题现象**：在 `/graph`（可视化关系图谱）中选中或双击隔离某个实体（如 `黄蓉`，右下角弹出详情卡并进入 `当前: 1跳` / `退出关联隔离` 状态）后，点击画布左上角的图例过滤标签（如关闭/开启 `文档`、`术语`、`地名` 等），会导致当前查看的实体详情卡瞬间消失、画布选中态与 1跳/2跳聚焦丢失，但顶部的「退出关联隔离」按钮却依然残留。

---

## 一、根因全链路剖析

经追踪 [Graph.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js) 与 [GraphCanvasEngine.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js)，发现该问题由 **3 处状态重置与架构耦合** 共同造成：

1. **`loadVisualGraph` 显式清空选中实体**（[Graph.js:533](file:///E:/WorkProject/CSharp/PrivateProject\Web\ReferenceRAG\Business\ReferenceRAG.Business\wwwroot\app\views\Graph.js#L533)）：
   - 点击图例调用 `toggleVisualNodeType(type)` 修改 `selectedNodeTypes`，触发 `watch` 重新调用 `loadVisualGraph()`。
   - `loadVisualGraph()` 拿到 `/api/graph/view` 返回后，无条件执行 `selectedVisualNode.value = null;`。
2. **`GraphCanvasEngine.setData` 内部二次清空选中态并重置物理布局**（[GraphCanvasEngine.js:250](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L250)、[L810](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L810)）：
   - Canvas2D 与 WebGL 两个渲染器在 `setData(rawNodes, rawEdges)` 中均硬编码了 `this.selectedNode = null; this.hoveredNode = null;` 并重新 `reheat(1.0)` + `fitToView(false)`，彻底丢弃了之前的画布焦点与缩放视角。
3. **UI 状态机撕裂（幽灵隔离按钮）**：
   - `selectedVisualNode` 与 `graphRenderer.selectedNode` 被清空后，`visualFocusMode` 却仍停留在 `'isolate'`，导致顶部继续显示无意义的「退出关联隔离」按钮。
4. **Top-N 裁剪丢失风险**：
   - 若用户此前通过搜索或邻居遍历选中了低度数节点，或重新拉取 `/api/graph/view`（按度数 Top-N 裁剪），重新请求可能直接将该节点裁掉。

---

## 二、业界主流方案与现有库对比参考

| 方案 / 产品 | 图例类型过滤机制 | 可借鉴之处 |
| :--- | :--- | :--- |
| **Obsidian Graph View** | 将「数据加载」与「视觉分组/过滤」解耦；点击图例开关时，仅更新渲染层的可见性掩码（Visibility Mask），**不清空当前选中/悬停节点**，也不重置摄像机位置 | 明确区分「刷新拓扑数据」与「切换图例可见性」，保护用户当前阅读焦点 |
| **Cytoscape.js / Sigma.js / Neo4j Bloom** | 通过 `element.style('display', 'none')` 或 `nodeReducer` 控制节点/边显隐，选中态（`selected`）与邻域高亮独立保存在图状态对象中 | 在重算或重绘后通过 `reconcileSelection(newNodes, prevSelection)` 自动校准选中对象引用与聚焦模式 |

---

## 三、当前系统可复用的基础设施

1. **`GraphCanvasEngine` 双引擎统一接口**（Canvas2D + WebGL GPU）：两者均已实现 `setFocusMode(mode, depth)`、`selectedNode` 属性以及 `onSelectNode` 回调，只需补充选中态恢复与过滤协调逻辑即可同时覆盖两套引擎。
2. **`GraphViewAdapter.adapt`**：已在 `GraphCanvasEngine.js` 中统一构建 `nodeById` / `neighbors` 邻接索引，可快速判定节点是否仍在当前数据集中。
3. **无构建单测底座（`node --test`）**：可直接新增纯函数状态校准单测 `tests/graph-selection-preserve.test.mjs`，杜绝回归。

---

## 四、具体解决方案（状态恢复协调器 + 焦点一致性门禁）

### 1. 抽离状态校准纯函数 `reconcileGraphSelectionAfterReload`
在 `Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphSelectionPolicy.js` 中定义：
- **输入**：`{ nodes, prevSelectedId, prevFocusMode, prevFocusDepth }`
- **规则**：
  1. 若 `prevSelectedId` 存在于新 `nodes` 中（例如用户选中了 `人名:黄蓉`，去除了 `文档` 或 `术语` 过滤）：
     - 返回 `{ selectedNode: matchedNode, focusMode: prevFocusMode, focusDepth: prevFocusDepth, preserved: true }`；
     - `Graph.js` 恢复 `selectedVisualNode.value = matchedNode`，同步设置 `graphRenderer.selectedNode = matchedNode`，并重新调用 `graphRenderer.setFocusMode(focusMode, focusDepth)`。
  2. 若 `prevSelectedId` **不在**新 `nodes` 中（例如用户主动取消勾选了当前选中实体自身所属的 `人名` 类型，或切换了知识库/文档）：
     - 返回 `{ selectedNode: null, focusMode: 'highlight', focusDepth: 1, preserved: false }`；
     - 自动退出 `'isolate'` 模式，彻底消灭「幽灵退出关联隔离按钮」。

### 2. `GraphCanvasEngine` 支持保留选中与焦点模式
- 在 Canvas2D 与 WebGL 渲染器的 `setData(rawNodes, rawEdges, options = {})` 中支持可选参数 `{ preserveSelectionId = null, focusMode = null, focusDepth = 1 }`：
  - 若传入 `preserveSelectionId` 且新 `nodes` 中命中该节点，则自动绑定 `this.selectedNode = matched` 并应用 `focusMode` / `focusDepth`（避免 `setData` 无条件置空后再闪烁一帧）。

---

## 五、问题本质的同类门禁与防回归测试

该问题的本质是：**「数据重加载流水线（`loadVisualGraph` + `setData`）无条件销毁了正交的交互上下文（`selectedNode` + `focusMode`），且未对关联状态机做一致性收口」**。

1. **状态一致性门禁**：任何时候 `selectedVisualNode` 变为 `null` 时，必须同步将 `visualFocusMode` 收口为 `'highlight'`（不允许出现“无选中节点却处于 `isolate` 状态”的非法组合）。
2. **单元测试门禁（`tests/graph-selection-preserve.test.mjs`）**：
   - **用例 1**：选中 `黄蓉`（`isolate`, `depth=1`）后过滤掉其他类型，`黄蓉` 仍在返回节点中 → 必须保留选中对象与 `isolate(1)`。
   - **用例 2**：选中 `黄蓉`（`isolate`, `depth=2`）后过滤掉 `人名` 类型，`黄蓉` 不在返回节点中 → 必须清空选中并强制退出 `isolate` 回到 `highlight(1)`。
   - **用例 3**：无选中节点时重载图谱 → 保持 `null` 与 `highlight(1)`。
3. **浏览器 E2E 回归门禁**：在 `/graph` 选中并双击隔离 `黄蓉`（`当前: 1跳`），点击图例关闭 `文档` 或 `术语` 后，断言右下角 `黄蓉` 卡片与 `退出关联隔离` 依然保留；随后再关闭 `人名`，断言卡片与 `退出关联隔离` 同步 cleanly 消失。
