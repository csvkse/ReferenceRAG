# 知识图谱「聚焦态只看当前实体关联章节 / 取消自身类型不丢失中心实体」：调研与架构方案

> **问题现象**：在 `/graph` 中选中并隔离某个实体（如 `耶律洪基`，类型 `人名`，处于 `当前: 1跳` + `显示章节` 开启状态）后，用户希望**只查看 `耶律洪基` 关联的章节**（隐藏其他干扰人名如 `段誉`、`萧峰`、`阿紫` 等）。但当用户点击图例取消 `人名` 时，由于 `耶律洪基` 自身也属于 `人名`，导致 `耶律洪基` 连同整个隔离视图一起消失。

---

## 一、根因剖析

1. **图例过滤直接触发全局后端重拉，无「中心锚点豁免」语义**：
   - 目前点击图例 `toggleVisualNodeType('person')` 会修改 `selectedNodeTypes` 并触发 `/api/graph/view?types=...` 重拉；后端 `WHERE type IN (...)` 将所有 `person` 节点（包括当前正在聚焦的中心锚点 `耶律洪基`）一并剔除。
2. **「全局拓扑裁剪」与「聚焦态（Ego-Network）邻居类型过滤」未解耦**：
   - 在未聚焦任何节点的全局视角下，取消 `人名` 意味着“不加载任何人名节点”；
   - 但在 `isolate`（1跳 / 2跳 Ego-Network）聚焦视角下，用户已经锁定了中心实体 `P`（Pivot），此时点击图例的真实意图是**“只看与 `P` 相连的特定类型邻居（如仅看 `章节`、仅看 `地名`）”**，中心实体 `P` 本身作为图谱锚点应当被豁免，不能被自己所属的类型过滤掉。
3. **缺少一键「仅看关联章节」快捷筛选**：
   - 即便保留了锚点，用户想“只看当前实体的关联章节”时，仍需手动逐个取消 `人名`、`地名`、`机构`、`术语`、`标签`、`文档` 6 个图例开关，操作繁琐。

---

## 二、业界主流方案与现有库对比参考

| 产品 / 图引擎 | Ego-Network 类型过滤设计 | 可借鉴之处 |
| :--- | :--- | :--- |
| **Neo4j Bloom / Linkurious** | **Pinned / Pivot Node Exemption**：中心锚点节点处于锁定态，Legend 类型过滤仅作用于非锚点邻居节点（Neighbor Type Filter） | 明确引入 **Pivot Anchor Exemption（中心锚点豁免）** 规则，过滤邻接类型时不销毁中心点 |
| **Obsidian Local Graph** | 将 **Depth（跳数）** 与 **Groups/Filters（邻域类型显隐）** 解耦在前端 Canvas/WebGL 渲染层实时掩码过滤 | 在聚焦态下切换图例类型**零网络请求、零物理布局抖动** |
| **Gephi / Sigma.js (`nodeReducer`)** | 在渲染器内部维护 `hiddenTypes: Set<string>`，节点可见性判定为 `node.id === pivotId \|\| !hiddenTypes.has(node.type)` | 复用 `GraphCanvasEngine` 现有邻接表与聚焦掩码即可零依赖实现 |

---

## 三、当前系统可复用的基础设施

1. **`GraphCanvasEngine.js`（Canvas2D & WebGL 双渲染器）**：
   - 两套引擎均已内置 `this.selectedNode`、`this.focusMode`（`'highlight'` / `'isolate'`）、`this.focusDepth` 与 `this.neighbors` 邻接缓存。
2. **`GraphSelectionPolicy.js`**：
   - 已有集中式的选中态协调模块，可直接扩展纯函数 `isVisualNodeVisibleInFilter({ node, selectedNodeId, focusMode, hiddenTypes })`。
3. **章节开关 `visualIncludeHeadings` 与 `/api/graph/neighbors`**：
   - 后端与前端已支持 `includeHeadings: true` 展示章节节点，且前端 `visible` 过滤无需改动后端数据库存储结构。

---

## 四、具体解决方案

### 1. 渲染层「中心锚点豁免 + 邻居类型掩码」（`GraphCanvasEngine.js`）
在 Canvas2D 与 WebGL 渲染器中新增 `setHiddenTypes(typesIterable)`：
- **可见性判定统一规则**：
  - 非隔离模式或无选中节点：`!hiddenTypes.has(node.type)`；
  - 隔离聚焦模式（`focusMode === 'isolate' && selectedNode`）：
    **`node.id === selectedNode.id || !hiddenTypes.has(node.type)`**。
- **边可见性**：仅当 `source` 与 `target` 均可见（且满足 `isolate` 跳数集合）时才绘制该边，避免孤立悬空边。

### 2. 聚焦态点击图例走前端零网络过滤（`Graph.js`）
- 当 `visualFocusMode === 'isolate' && selectedVisualNode` 处于激活态时：
  - 点击图例 `toggleVisualNodeType(type)`（允许取消到只剩 0 个选中类型——即**只保留中心锚点**，不再受 `cur.length > 1` 限制！）：
    - **不调用** `loadVisualGraph()` 重拉后端（避免把 `耶律洪基` 裁掉，也避免画面重新物理抖动）；
    - 直接将未选中的类型传入 `graphRenderer.setHiddenTypes(hiddenTypes)`，**中心实体 `耶律洪基` 始终保留在画布中央**，其余类型邻居按需隐藏或显示！
  - 当用户点击「退出关联隔离」回到全图视角时，若之前在隔离态修改了图例过滤，再同步执行一次 `graphRenderer.setHiddenTypes([])` 或按当前 `selectedNodeTypes` 刷新全图。

### 3. 右下角浮层新增一键「仅看关联章节」快捷按钮（`Graph.js`）
- 在右下角选中实体浮层（`selectedVisualNode` 为非章节实体时）新增 **`仅看章节`** 按钮：
  1. 自动确保 `visualIncludeHeadings = true`（若此前未加载章节节点，则自动开启 `显示章节` 并携带 `preserveSelectionId` + `isolate(1)` 重载图谱）；
  2. 自动将 `selectedNodeTypes` 切换为 `['heading']` 并通过 `setHiddenTypes` 隐藏其他所有非章节类型（仅保留中心实体 `耶律洪基` 与所有关联 `章节` 节点）；
  3. 再次点击（或点「全部邻居」）即可一键恢复全类型邻居展示。

---

## 五、问题本质的同类门禁与防回归测试

该问题的本质是：**「集合过滤条件（`type IN ...`）未区分“中心查询主体（Pivot）”与“扩展邻域（Neighbors）”，将主体自身误当作普通集合元素一起过滤」**。

1. **纯函数门禁与单元测试（`tests/graph-ego-filter.test.mjs`）**：
   - 在 `GraphSelectionPolicy.js` 中抽离 `computeHiddenTypesForFocus` 与 `isNodeVisibleWithAnchorExemption`：
     - **用例 1**：`focusMode = 'isolate'`、`selectedNode = { id: 'entity:person:耶律洪基', type: 'person' }`、`selectedTypes = ['heading']`（取消了 `person`）→ `耶律洪基` **必须保持可见（锚点豁免）**，其他 `person`（如 `段誉`）**必须隐藏**，`heading` **必须可见**。
     - **用例 2**：`focusMode = 'highlight'`（非隔离全图模式）、`selectedTypes = ['heading']` → 普通全图过滤下 `person` 全部隐藏。
2. **浏览器 E2E 回归门禁**：
   - 在 `/graph` 双击隔离 `耶律洪基`（`当前: 1跳`），点击「仅看章节」（或手动开启 `显示章节` 后取消 `人名` / `文档` 等）：断言画布中 **`耶律洪基` 节点与右下角详情卡依然存在**，且画布仅展示 `耶律洪基` 及其关联章节节点（其他人物节点已隐藏）。
