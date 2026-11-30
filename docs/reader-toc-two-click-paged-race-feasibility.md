# 阅读器「翻页模式点击目录章节需点两次」：根因调研、业界对比与防回归方案

> **问题现象**：在阅读器（`/reader`）开启 **仿真整屏翻页（`paged`）** + **大文件流式窗口** 时，点击左侧「大纲 (TOC)」中**不在当前已加载窗口内**的章节（如 `L10014 二十一 千里茫茫若梦`），第一次点击后会加载新窗口并把 TOC 标绿，但正文页码却停留在上一次的百分比位置（如 `第 10 / 49 页 · 42.4%`）；**再点击第二次**才能准确跳转到章节标题所在页。

---

## 一、根因全链路剖析（Vue `watch` + 嵌套 `nextTick` 竞态）

经逐行追踪 [Reader.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js) 中的 `handleTOCClick` → `scrollToTargetLine` → `loadStreamingWindow` → `measurePagedLayout`，发现这是一个典型的**异步排版重算覆盖显式导航目标**的竞态问题：

```text
第 1 次点击 TOC（目标行 10014 不在当前窗口 [windowStart, windowEnd] 内）：
  1. scrollToTargetLine(10014) ──▶ 调用 loadStreamingWindow(10014, true)
  2. loadStreamingWindow 拉取新窗口并更新 fileLines / renderedHtml
  3. renderedHtml 变更触发 watch(...)：
     └─ nextTick #1 ──▶ 调用 measurePagedLayout({ keepPageRatio: true })
          ├─ 读取旧窗口的 prevRatio = currentPageIndex / (prevTotal - 1)（例如 42.4%）
          └─ 注册 nextTick #2 ──▶ goToPage(Math.round(prevRatio * (measured - 1)))
  4. 与此同时，loadStreamingWindow 执行 await nextTick()（仅等 1 个 tick）
     └─ 调用 scrollToTargetLine(10014) ──▶ goToPage(目标章节所在页)
  5. 紧接着 nextTick #2 触发执行！
     └─ keepPageRatio 把刚刚跳好的页码，强行覆盖回旧比例 42.4%（第 10 / 49 页）！

第 2 次点击 TOC（此时 10014 已在当前窗口内）：
  1. 不再触发 loadStreamingWindow，renderedHtml 不变
  2. watch 不触发 measurePagedLayout({ keepPageRatio: true })
  3. scrollToTargetLine 直接读取 el.offsetLeft ──▶ 一次跳转成功！
```

此外还存在两个次级隐患：
1. **CSS Multi-column 排版测量时机**：`measurePagedLayout` 内部在修改 `pagedPageWidth.value` 后仅用 `nextTick()`（DOM 更新微任务），未等待浏览器帧渲染（`requestAnimationFrame`）或未显式返回 `Promise`，`scrollToTargetLine` 无法 `await` 排版测量彻底完成再读取 `el.offsetLeft`。
2. **窗外跳转与 Resize 混用同一策略**：窗外章节跳转时“内容本身已经换了”，此时保持旧窗口的 `prevRatio` 没有任何语义意义，反而破坏用户导航意图。

---

## 二、业界主流方案与现有库对比参考

| 方案 / 产品 | 核心机制 | 可借鉴之处 |
| :--- | :--- | :--- |
| **epub.js / Readium / FolioReader** | **Pending Location / CFI 锚点队列**：任何触发重排的操作（加载新章节、窗口大小变化、改字号）完成后，统一消费 `pendingTargetLocation`，而非用旧百分比覆盖 | **直接借鉴**：引入 `pendingPagedTargetLine` 显式意图状态，布局测量完成后优先对齐目标行锚点 |
| **VS Code / CodeMirror 6** | **Viewport Transaction + Epoch 序号**：区分 `UserScroll/Jump`（精确行号优先级最高）与 `LayoutResize`（保持可视区首行/比例） | 明确分离「用户主动跳转」与「纯视口尺寸变化」两条控制流，禁止异步 `watch` 反向覆盖主动跳转 |
| **原生 DOM / CSS Multi-column** | `nextTick()` + `requestAnimationFrame()` 双重确认布局稳定，无需额外分页库 | 本项目已采用原生 CSS Multi-column，零依赖且性能极高，仅需修补异步事务时序即可 |

---

## 三、当前系统可复用的基础设施

1. **`ReaderSearchEngine.findNearestMarkdownAnchor(container, lineNum)`**（已在 `Reader.js` 使用）：可直接复用，用于在 `measurePagedLayout` 完成后把任意 `pendingPagedTargetLine` 映射为精确的 DOM 节点和 `offsetLeft`。
2. **`scrollToTargetLine` 统一导航入口**：所有 TOC 点击、行号输入框跳转、搜索命中跳转、语义检索跳转均收敛于该函数。
3. **无构建测试底座（`node --test` + `check.mjs`）**：已有 `Business/ReferenceRAG.Business/wwwroot/tests/graph-layout.test.mjs` 示范，可直接新增纯函数布局时序单测。

---

## 四、具体解决方案（锚点优先 + 异步排版事务收敛）

### 1. 明确区分「导航锚点」与「比例保持」
- 在 `Reader.js` 新增 `pendingPagedAnchorLine`（初始 `null`）：
  - 当 `scrollToTargetLine(lineNum)` 需要跨窗口加载（调用 `loadStreamingWindow`）时，在 `paginationMode === 'paged'` 下记录 `pendingPagedAnchorLine = lineNum`。
  - 在 `watch([paginationMode, viewerMode, renderedHtml, ...])` 中，若 `pendingPagedAnchorLine != null`，**禁止**传递 `keepPageRatio: true`，而是把 `targetLine: pendingPagedAnchorLine` 传入 `measurePagedLayout`！
- 在 `measurePagedLayout({ keepPageRatio = false, targetPage = null, targetLine = null } = {})` 中：
  - 返回 `Promise`（内部使用 `await nextTick()`）。
  - 测量完 `totalWindowPages` 后，按优先级决定最终页码：
    1. `targetPage === 'last'` 或 `typeof targetPage === 'number'`（跨窗口翻页场景）
    2. `targetLine != null` 或 `pendingPagedAnchorLine != null`：直接查找锚点元素 `el.offsetLeft`，计算 `Math.floor(Math.max(0, el.offsetLeft) / stride)` 并 `goToPage(pageIdx, false)`，随后清空 `pendingPagedAnchorLine = null`！
    3. `keepPageRatio`：仅当纯改字号/改行高/折叠工具栏且无待跳转锚点时，才按 `prevRatio` 恢复页码。
- 在 `loadStreamingWindow` 末尾：在 `paged` 模式下直接 `await measurePagedLayout({ targetLine: centerLine })` 并清空标记，消除 `watch` 嵌套 `nextTick` 的二次覆盖。

---

## 五、问题本质的同类门禁与防回归测试

该问题的本质是：**「响应式副作用（`watch`）在延迟微任务中持有过期状态（`prevRatio`），覆盖了显式命令式导航（`scrollToTargetLine`）」**。为防止同类 Bug 复发，建立三层防回归门禁：

1. **架构规范门禁（Code Review / 开发约束）**：
   - 凡是会修改内容数据源（`fileLines` / `renderedHtml`）的异步加载函数，**禁止**依赖 `watch` 里的 `keepPageRatio: true` 自动恢复旧位置；必须由调度器显式传递目标锚点（`targetLine` / `targetPage`）。
2. **纯逻辑单元测试门禁（`tests/reader-paged-target.test.mjs`）**：
   - 将 `measurePagedLayout` 的页码决策逻辑抽离为纯函数 `resolvePagedTargetIndex({ targetPage, anchorOffsetLeft, stride, measuredPages, keepPageRatio, prevRatio, currentPageIndex })`，用 `node --test` 校验：
     - 用例 1：同时传入 `keepPageRatio: true` 与有效锚点 `anchorOffsetLeft` 时，**必须**优先返回锚点页码而非 `prevRatio` 页码；
     - 用例 2：无锚点且 `keepPageRatio: true`（如改字号/折叠流式栏）时，按 `prevRatio` 保持比例；
     - 用例 3：`targetPage === 'last'` 时返回 `measuredPages - 1`。
3. **浏览器 E2E 回归门禁（内置浏览器验收）**：
   - 在 `翻页` 模式下处于第 1 章某页（如第 5 页）时，**仅点击一次**跨窗口的远端章节（如 `L10014 二十一 千里茫茫若梦`），断言当前页直接显示该章节标题（`第 1 页` 或标题所在页且可视区包含章节标题），一次到位无需二次点击。
