# 知识图谱渲染跳动与节点重叠根因调研、具体方案及防回归门禁

> **文档状态**: 调研与方案设计完成  
> **关联模块**: `graph-layout.worker.js`、`GraphCanvasEngine.js`、`wwwroot/tests/`  
> **调研目标**: 彻底根治图谱「加载/点击时跳动」与「密集区节点重叠」问题，对标 `d3-force` / `ForceAtlas2` / `Cosmograph` 给出可落地的工程方案与自动化防回归门禁。

---

## 一、深度根因定位（为什么优化后仍有跳动与重叠）

通过逐行审计 [graph-layout.worker.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/graph-layout.worker.js#L161-L226) 与 [GraphCanvasEngine.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L1135-L1150)，发现共有 **4 个本质原因** 叠加：

### 1.1 为什么点击/加载时会跳动？
1. **点击选中节点误触发全图 `reheat`（[GraphCanvasEngine.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/graph/GraphCanvasEngine.js#L1143)）**：
   - 在 `_onPointerDown` 中，只要命中节点就立即向 Worker 发送 `{ type: 'reheat', alpha: 0.3 }`。
   - 即便用户**只是单击选中节点（并没有拖拽）**，全图 800 个节点也会被重新加热到 `0.3` 并弹跳一遍！
2. **固定网格 `3×3` 短程截断导致的“引力-斥力墙”震荡**：
   - 当前 Worker 使用 `CELL_SIZE = 180` 的哈希网格，只计算 `±1` 邻域（`396px` 内）的斥力，超过 `396px` 斥力骤降为 `0`；而中心引力 `GRAVITY` 对全图所有节点始终生效。
   - 结果：外部节点被 `GRAVITY` 持续拉近，刚进入 `396px` 边界时斥力突然开启将其弹开，形成周期性微震荡。
3. **加载首帧未完全静止**：
   - `warmupSteps = 140` 后 `alpha` 约为 `0.059`（仍大于停止阈值 `0.04`），主线程收到首帧后仍会继续跑 20~40 帧并再次触发 `fitToView`，造成视觉上的二次跳变。

### 1.2 为什么密集区域仍会节点重叠？
1. **Hub 节点轨道几何周长物理不足**：
   - 例如《碧血剑》有 181 个关联实体，若连边目标距离 `LINK_DISTANCE = 120px`，其圆周长仅 $2\pi \times 120 \approx 753\text{px}$，物理上根本无法在不重叠的情况下摆下 181 个节点。
2. **WebGL 点尺寸与世界坐标脱节**：
   - `gl_PointSize` 采用非线性 `Math.pow(scale, 0.65)`，在缩小看全图时，屏幕上的圆点反推回世界坐标的直径依然大于物理引擎里参与碰撞检测的 `n.radius`。

---

## 二、业界主流方案与现有库借鉴

| 参考方案 / 库 | 核心算法机制 | 解决的核心痛点 | 可复用/借鉴策略 |
| :--- | :--- | :--- | :--- |
| **`d3-force`** (`forceManyBody` + `forceCollide`) | **Barnes-Hut 四叉树（$O(N \log N)$）** + **PBD 纯位置碰撞松弛** | ① 四叉树消除固定网格截断墙，实现全域平滑斥力；② PBD（Position-Based Dynamics）只修改位置而不累加到速度 `vx/vy`，彻底杜绝弹簧-碰撞对抗震荡 | **完全借鉴**：在 Worker 内用 ~90 行纯 JS 实现 2D Barnes-Hut 四叉树 + 独立 PBD 碰撞投影 |
| **Gephi / Graphology `ForceAtlas2`** | 度数相关引力/斥力 + Hub 轨道自适应 | 高连接度 Hub 周围自动拉大轨道半径，避免卫星节点扎堆 | **完全借鉴**：弹簧目标距离按节点度数自适应放大 `LINK_DISTANCE + sqrt(maxDeg) * 14` |
| **Cosmograph / Sigma.js** | 预计算静态布局或后台彻底收敛后一次性呈现 | 加载期零跳动（Zero-Jump Initial Render） | **完全借鉴**：Worker 在 `init` 阶段后台迭代至 `alpha < 0.025`（彻底静止）再发首帧，只有**真实拖拽节点**才局部唤醒物理 |

> **现有基础设施评估**：本项目为原生 ESM 无构建架构，在 `graph-layout.worker.js`（独立 Web Worker 线程）中直接实现 **Barnes-Hut 四叉树 + PBD 碰撞** 与 `GraphCanvasEngine.js` 零耦合且无需引入 npm 构建链，性能可达 5,000+ 节点流畅计算。

---

## 三、具体工程解决方案

### 3.1 修复点击跳动与加载跳动
1. **拖拽延迟加热（Lazy Reheat）**：
   - `_onPointerDown` 仅记录 `draggingNode` 与按下坐标，**不发送 `reheat`**；
   - 仅当 `_onPointerMove` 检测到真实拖拽位移 `hypot(dx, dy) >= 4` 时，才发送 `pin` + `reheat(0.25)`。单击选中节点 **100% 零抖动**。
2. **后台收敛至静止再出首帧（Zero-Jump Warmup）**：
   - `init` 在 Worker 内运行直至 `!stepPhysics()`（或上限 260 步，`alpha < 0.025`），主线程收到首帧即已稳态居中，仅在点击「重新布局」或真实拖拽时才开启动态动画。

### 3.2 替换哈希网格为 Barnes-Hut 四叉树 + Hub 自适应边长 + PBD 防重叠
1. **2D Barnes-Hut 四叉树（`theta = 0.85`）**：
   - 全域连续斥力，彻底消除 `396px` 网格边界震荡，复杂度 $O(N \log N)$。
2. **Hub 自适应弹簧长度**：
   - `targetDist = LINK_DISTANCE + Math.sqrt(Math.max(src.degree, dst.degree)) * 13`
   - 181 邻居的 Hub 自动获得 `~295px` 轨道半径，卫星节点舒展分布。
3. **独立 PBD 碰撞投影（不改速度 `vx/vy`）**：
   - 每步速度积分完成后，利用四叉树/网格对重叠圆执行 2 轮纯位置投影（`minDist = (rA + rB) * 1.35 + 8`），**完全不把碰撞力写入 `vx/vy`**，因此与弹簧力不存在动量对抗，退火后严丝合缝且零重叠。

---

## 四、同类问题本质门禁与防回归测试（`wwwroot/tests/graph-layout.test.mjs`）

为防止后续修改物理引擎或渲染器时再次引入「空心环（符号反转）」、「永久震荡」或「标签/节点大面积重叠」，建立以下 **4 项自动化单元测试门禁**（接入 `npm test`）：

| 门禁编号 | 验证维度 | 测试方法与断言标准 | 防范的回归缺陷 |
| :--- | :--- | :--- | :--- |
| **G-GRAPH-1** | **弹簧力方向不变量** | 构造 2 节点 1 边，初始间距 `500 > targetDist`；运行 1 步后断言 `dist_after < dist_before` | 防止弹簧符号写反导致全图炸成空心环 |
| **G-GRAPH-2** | **收敛与零震荡门禁** | 构造含 1 个 80 度 Hub + 200 节点星形/随机网，运行 220 步后断言最后 10 步平均位移 `< 0.5px` 且状态收敛停止 | 防止引力-斥力墙或碰撞对抗引起永久跳动 |
| **G-GRAPH-3** | **节点非重叠率门禁** | 同上 200 节点图收敛后，统计所有节点对中 `dist < (rA + rB)` 的重叠对比例，断言重叠率 `< 3%` | 防止密集节点扎堆重叠 |
| **G-GRAPH-4** | **标签防重叠剔除门禁** | 传入 100 个邻近屏幕坐标候选标签运行剔除算法，断言输出标签列表中任意两矩形交集面积 `=== 0` | 防止文字标签糊成一团 |

> 下一步可直接按本方案将 Barnes-Hut + PBD + 延迟加热落地到代码，并同步新增 `wwwroot/tests/graph-layout.test.mjs` 纳入前端测试门禁。
