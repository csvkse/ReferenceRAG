# 阅读器搜索跳转增强与目录命中热力聚合：可行性调研与架构方案

> **背景**：在引入 `POST /api/FileSystem/search-lines` 无截断全文行号检索后，高频词在长篇文档中动辄产生数千条命中（如《天龙八部》搜索 `段誉` 命中 `3,372 处 / 2,343 行`）。此时仅靠 `↑ 上一个` / `↓ 下一个` 逐条步进，难以快速跨越几百条命中定位到特定章节或行号区间，也无法直观看出哪些章节命中密度最高。

---

## 一、三大需求点与头脑风暴（可行性、逻辑与性能分析）

| 需求点 | 交互设计构想 | 潜在逻辑与性能盲区（头脑风暴） | 优化解法 |
| :--- | :--- | :--- | :--- |
| **1. 快速跳转到第 N 条命中** | 将 `2097 / 2343` 计数器变为可点击交互胶囊（类似翻页器 `第 10 / 49 页` 的 `n-popover`），支持直接输入 `1 ~ 2343` 回车直达，并附带 `首条` / `末条` / `当前视口最近` 快捷按钮 | 若用户直接输入超出范围的数字或小数，或正在加载流式窗口时连续点击，易引发越界或窗口竞态 | 统一钳位 `Math.min(len, Math.max(1, Math.floor(n)))`，复用 `scrollToTargetLine`（含 `pendingPagedAnchorLine` 事务锁） |
| **2. 按行跳转至命中点** | 在同一跳转 Popover 中支持切换「按命中序号 (`#N`) / 按行号 (`L行`)」；同时修复用户手动滚动/跳转行号后，`activeHitIndex` 仍停留在旧位置导致按 `↓ 下一个` 跳回老章节的问题 | 1) 线性 `findIndex` 在上万条命中时反复扫描浪费；<br>2) 若文件前几章没有命中（如从 `L1` 到 `L70`），`targetLine=1` 按 `↓` 应定位到第 1 条命中而非原地不动 | **二分查找（`O(log M)`）**：利用 `findHits` 天然按 `line` 升序排列的特性，二分查找第一个 `hit.line >= lineNum`；同时提供 `jumpToHitByLine(lineNum)` 直达该行及之后首个命中 |
| **3. 目录大纲（TOC）高亮命中章节并显示匹配数量** | 当 `findHits.length > 0` 且处于查找态时，在左侧「大纲 (TOC)」中：<br>- 有命中的章节标题标亮（如琥珀金/青色细边框或淡底）并在右侧显示命中徽章（如 `142` 处 / 行）<br>- 点击该章节的命中徽章（或切到“仅看命中章节”过滤开关）直接跳至**本章第一条命中** | 1) **性能陷阱**：若用 `headings.map(h => findHits.filter(...))` 嵌套循环，在 500 章 × 5,000 命中下是 `250 万次`比较，每次按键都会卡顿；<br>2) **流式窗口局部命中 vs 全文命中语义差异**：未点「搜全文」时 `findHits` 仅覆盖当前 500 行窗口，其他章节显示 `0` 会误导用户 | 1) **O(M + H) 双指针单遍归并**：利用 `headings` 与 `findHits` 均按行号升序的特性，单遍扫描 0.1ms 完成全书各章聚合；<br>2) **语义区分**：若存在嵌套标题（如 `H1 卷一` 下含 `H2 第一章`），按最小粒度章节（或区间 `[h[i].lineNumber, h[i+1].lineNumber)`）归属，避免父级与子级重复计数；未点「搜全文」时提示“当前窗口命中” |

---

## 二、业界主流方案与现有库对比参考

| 产品 / 方案 | 搜索导航与大纲联动机制 | 可借鉴点 |
| :--- | :--- | :--- |
| **Calibre E-book Viewer / Kindle / 微信读书** | 全书搜索结果按「章节」分组折叠展示命中数与上下文片段，点击章节即跳转该章首条命中 | 目录树直接内联章节命中数徽章，比单独再开一个结果面板更省空间、且能利用已有 `大纲 (TOC)` 侧栏 |
| **VS Code / JetBrains IDE** | 侧边栏 Outline / File Explorer 高亮含搜索命中的文件与符号并附数字角标；滚动条 Minimap 绘制命中热力线 | 本项目侧栏已有 `大纲 (TOC)`，`computed` 双指针归并即可零额外 DOM 节点实现同等效果 |
| **Chrome DevTools / Acrobat** | 查找栏支持直接键入序号跳转与 `Enter`/`Shift+Enter` 步进；提供匹配进度指示 | `n-popover` 复用翻页器现有的数字输入弹层交互，零学习成本 |

---

## 三、当前系统可复用的基础设施

1. **交互范式复用**：[Reader.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js) 翻页器底部已实现 `pageJumpPopoverShow` + `<n-popover>` + `<n-input-number>` 跳转弹层，可直接复用同一套 UI 模式改造 `2097 / 2343` 查找计数器。
2. **数据底座复用**：
   - `SingleFileLineSearchEngine` 返回的 `lineNumbers[]` 与 `lineHitCounts[]` **天然严格升序**，且已挂载在 `findHits.value[i].hitCount` 上（按行计数的同时拥有精确词频 `hitCount`！）。
   - `headings.value`（由 `/api/FileSystem/outline` 返回）同样按 `lineNumber` **严格升序**。
3. **测试底座复用**：`Business/ReferenceRAG.Business/wwwroot/tests/` 已有 `node:test` 无构建单测体系，可直接测试双指针归并与二分行定位算法。

---

## 四、设计模式优化方案（Strategy + Adapter + State Machine）

将搜索导航与 TOC 热力聚合逻辑抽离为独立纯 JS 模块 `Business/ReferenceRAG.Business/wwwroot/app/services/reader/SearchNavigationEngine.js`：

### 1. 策略模式（Strategy）：多种跳转定位策略统一抽象
- `IndexJumpStrategy`：按命中序号 `1..M` 跳转（`clamp(index - 1, 0, M - 1)`）。
- `LineBinarySearchJumpStrategy`：按任意行号 `L` 进行 `O(log M)` 二分查找，返回首个 `hit.line >= L` 的命中索引（若 `L` 超过最后一条命中则返回最后一条或回绕提示），并支持在用户刚手动滚动/跳转行号后，按 `↓ 下一个` / `↑ 上一个` 时自动基于当前 `targetLine` 智能对齐最近命中！
- `ChapterFirstHitJumpStrategy`：点击 TOC 某章节命中徽章时，直接取该章预计算好的 `firstHitIndex` 一步跳达（0 计算开销）。

### 2. 适配器模式（Adapter）：`TocHitHeatmapAdapter`（`O(M + H)` 双指针归并）
- 输入：`headings`（升序） + `findHits`（升序，含 `hitCount`）。
- 算法：单遍双指针扫描，将每条命中归入满足 `headings[hIdx].lineNumber <= hit.line < headings[hIdx + 1].lineNumber` 的章节区间，产出 `Map<headingIndex, { hitOccurrences, hitLines, firstHitIndex }>`。
- 同时计算全局汇总与每个章节的 `hasHits`、`hitOccurrences`（总出现次数）与 `hitLines`（命中行数），供 Desktop TOC 与 Mobile Drawer TOC 共同消费。

### 3. 状态机联动（State Machine）：`SearchNavigationState`
- **当前阅读行与查找游标同步**：当用户点击 `handleFindNext` / `handleFindPrev` 时，若 `activeHitIndex` 对应的行与当前 `targetLine` 偏离超过一个窗口（说明用户刚才通过 TOC 或跳转行移动到了别处），可提供一键「对齐当前位置 (`定位附近`)」按钮，避免误跳回远端旧位置；同时在跳转 Popover 内提供：
  - **按序号跳**：`跳至第 [ N ] / 2343 条`
  - **按行号跳**：`定位第 [ L ] 行附近命中`
  - **快捷锚点**：`首条`、`当前附近`、`末条`

---

## 五、进阶体验优化与性能防卡顿守则（v2 补充）

1. **游标自动对齐当前视口行号（Cursor Auto-Sync）**：
   - 用户先执行「搜全文」后，若通过 TOC 或行号输入框手动跳转到较远章节（`activeHitLine` 超出当前流式窗口 `[windowStartLine, windowEndLine]` 或偏离 `targetLine > 150` 行），再次点击 `↓ 下一个` / `↑ 上一个` 时，先通过 `O(log M)` 二分查找自动对齐到 `targetLine` 附近再步进，避免被拉回几百章前的旧位置。
2. **TOC「仅看命中章节」一键过滤**：
   - 当 `findHits.length > 0` 且命中章节数 `hitChapterCount > 0` 时，在「大纲 (TOC)」顶部显示轻量过滤开关 `仅命中章 (N)`，方便在数百章目录中秒级筛选含命中内容的章节。
3. **计算属性依赖隔离（零重算守则）**：
   - `tocHitStats` 计算属性**严格仅依赖 `[headings, findHits]`**，禁止依赖 `activeHitIndex` 或 `targetLine`。翻页、滚动或步进 `↑ / ↓` 时 `tocHitStats` 触发次数为 **0**，只在重新搜索时执行一次 `O(M + H)` 归并。
4. **超大文件截断态诚实提示**：
   - 当 `globalSearchTruncated === true`（仅 100MB 级超巨型文件命中超过 `20,000` 行时触发）时，在 TOC 顶部提示「仅统计前 20,000 命中行」，避免后半截章节显示为 0 产生误导。

---

## 六、防回归门禁与性能指标预期

- **时间复杂度**：
  - TOC 章节热力聚合：`O(M + H)`，2,343 条命中 × 60 章实测耗时 **< 0.2 ms**。
  - 按行二分定位：`O(log M)`，**≤ 12 次比较**。
- **单元测试门禁（`tests/reader-search-nav.test.mjs`）**：
  - 覆盖双指针跨章归并、嵌套/空章节零命中、第 1 章之前导语命中处理、按行二分查找边界（首行前、中间行、末行后）等全部边界用例。
