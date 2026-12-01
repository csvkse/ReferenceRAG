# Reader 点击目录标题跳转后选中标题不匹配根因调研与治理方案

> [!NOTE]
> 本文档基于只读源码调研与现场截图取证编写，严格区分**已实证事实**与**待验证假设**，无任何真实凭据或敏感信息泄露。  
> 触发案例：`处女女警.txt`（340 行，134.0 KB，`折行` 开启，`无行号` 开启，`滚动` 模式）点击左侧大纲 `L207 第十五章：卧底第二天` 后，右侧正文准确停在 `第十五章：卧底第二天`，但顶栏 `跳转行` 变为 `271`，左侧大纲错误高亮 `L264 第十九章：美人计II`。

---

## 1. 复现基线与已实证事实 vs 待验证假设

### 1.1 已实证事实（Observed Facts，源码与截图直接佐证）
1. **目录高亮完全绑定 `targetLine.value`**（`Reader.js:1600-1610`）：
   - `activeHeadingIndex` 通过遍历 `headings.value` 找到最后一个 `lineNumber <= targetLine.value` 的标题索引。
2. **点击目录触发 `scrollToTargetLine(207, true)`**（`Reader.js:1612-1616, 1531-1583`）：
   - 函数入口先写入 `targetLine.value = 207`、`lineJumpInput.value = 207`，末尾写入 `selectedLine.value = 207`。
   - 这与截图中**右侧 `第十五章：卧底第二天` 保留琥珀色左边框**（`isLineInItemRange(item, selectedLine)`）完全一致。
3. **滚动监听会反向覆写 `targetLine.value` 与 `lineJumpInput.value`**（`Reader.js:1432-1461, 1480-1482`）：
   - `viewportSentinel.onScroll` 调用 `syncReadingProgressFromViewport(snapshot)`。
   - 当 `captureAnchor()` 返回 `null` 或非行模式（`Markdown`）时，第 `1448-1452` 行使用**整篇像素比例线性估算**：
     `currentLine = Math.round(start + (scrollTop / maxScroll) * (end - start))`。
   - 随后第 `1456-1458` 行无条件执行 `targetLine.value = clamped; lineJumpInput.value = clamped`。
   - 截图中 `跳转行` 为 `271`（`271 / 340 ≈ 79.7%` 像素高度），`L264 <= 271 < L284`，因此 `activeHeadingIndex` 被推进到 `L264 第十九章：美人计II`。

### 1.2 待验证假设（Hypotheses）
- **H1（主要）**：在 `处女女警.txt` 开启 `折行`（`reflowHardWrap`）+ 虚拟列表动态行高（`:item-resizable="true"`）下，`viewerAdapter.scrollToIndex(itemIndex)` 触发滚动后，因虚拟列表尚未完成新窗口 DOM 挂载或 `captureAnchor()` 落入重排过渡帧返回 `null`，导致 `syncReadingProgressFromViewport` 退化为 `scrollTop / maxScroll` 像素比例估算（`271`），覆写了 `targetLine = 207`。
- **H2（次要）**：若 `vueuc` `VVirtualList` 节点池复用导致 `querySelectorAll('[id^="line-"]')` 的 DOM 顺序与视觉 `top` 顺序不一致，或 `scrollToIndex` 因动态行高重测后视口发生二次偏移，也会使 `pickAnchorRow` 选中偏大/偏小的行号。

---

## 2. 调用链时序还原与横向同类隐患排查

### 2.1 现场失效时序图（Mermaid Sequence）

```mermaid
sequenceDiagram
    actor User
    participant TOC as 左侧大纲 (activeHeadingIndex)
    participant Reader as Reader.js (targetLine / selectedLine)
    participant VLA as VirtualListAdapter
    participant Sentinel as viewportSentinel.onScroll

    User->>TOC: 点击 L207 第十五章：卧底第二天
    TOC->>Reader: handleTOCClick -> scrollToTargetLine(207, true)
    Reader->>Reader: targetLine=207, lineJumpInput=207, selectedLine=207
    Reader->>VLA: scrollToIndex(itemIndex, { behavior: 'auto' })
    VLA-->>Sentinel: 异步触发 scroll 事件（虚拟列表重排/测量过渡帧）
    Sentinel->>Reader: syncReadingProgressFromViewport(snapshot)
    Reader->>VLA: captureAnchor()
    VLA-->>Reader: 返回 null（或重排未就绪）
    Reader->>Reader: 退化为 scrollTop/maxScroll 估算 -> currentLine = 271
    Reader->>Reader: 覆写 targetLine=271, lineJumpInput=271
    Reader-->>TOC: activeHeadingIndex 重新计算 -> 错选 L264 第十九章
```

### 2.2 横向排查同类隐患

| 隐患点 | 源码位置 | 触发条件与影响 |
| --- | --- | --- |
| **1. Markdown 模式纯靠像素比例估算** | `Reader.js:1439, 1447-1453` | `isLineBasedMode` 为 `false`，`syncReadingProgressFromViewport` 永远走 `scrollTop / maxScroll`；只要各章节长度不均，点击目录或滚动后高亮必然错位。 |
| **2. 文件尾部视口钳位导致回跳** | `Reader.js:1600-1610` + 浏览器 `maxScroll` | 点击靠近文档末尾的章节（如最后 1 屏内），`scrollTop` 被浏览器钳位在 `maxScroll`，视口顶部行号小于目标标题行号，`activeHeadingIndex` 会倒退高亮上一章。 |
| **3. 编程式跳转无锁（与鼠标阅读冲突）** | `Reader.js:1531-1583, 1432-1461` | `scrollToTargetLine` 期间没有抑制 `syncReadingProgressFromViewport` 对 `targetLine` 的覆写（`viewportSentinel` 仅屏蔽了 `onReachEnd/Start` 自动续读，未屏蔽进度回写）。 |
| **4. 跨窗口跳转（流式大文件）** | `Reader.js:1540-1546` | 大文件流式跳转先 `loadStreamingWindow(lineNum, true)`，窗口重建后的首批 `scroll` 事件若被估算回写，同样会污染 `targetLine`。 |

---

## 3. 业界主流方案对比与现有基础设施复用

### 3.1 业界方案对比

| 方案 | 代表产品 | 核心机制 | 优点 | 缺点 |
| --- | --- | --- | --- | --- |
| **Programmatic Scroll Lock + 真实行锚点** | **VS Code / JetBrains** | 显式跳转锁定目录高亮窗口期（约 400–600ms 或直到用户手动滚动）；阅读滚动仅基于真实 DOM 行号，不基于整篇线性比例 | 跳转 100% 精准不跳变；代码轻量 | 需维护跳转锁时间戳/状态 |
| **ScrollSpy + 底部钳位兜底** | **VitePress / Docusaurus** | 按渲染后的标题 DOM 位置自底向上判定当前激活标题；当 `scrollTop` 到达底部附近直接激活目标/末章 | 对长短不一的 Markdown 章节非常准确 | 在虚拟列表（未渲染全部标题 DOM）下不适用 |
| **混合方案（本系统推荐）** | **ReferenceRAG (目标)** | **1) 编程跳转锁（Lock）** 保护点击目录后的 `targetLine` 不被自身引发的滚动事件覆写；**2) 真实锚点优先**（TEXT/CODE 走排序后的 DOM `[id^="line-"]`，Markdown 走 `[data-source-line]`），禁止在编程跳转或 `captureAnchor` 失败时用像素比例反写 `activeHeadingIndex`；**3) 解耦状态**：拆分 `readingProgressLine`（阅读进度）与 `pinnedHeadingLine`（点击目录锁定的激活标题，用户主动滚动才解除） | 彻底根治错位、兼顾虚拟列表与 Markdown、零新增第三方依赖 | 需补齐 `VirtualListAdapter` 与 `Reader.js` 单测门禁 |

### 3.2 现有基础设施复用
- 复用 `VirtualListAdapter.js`（`pickAnchorRow`、`captureAnchor`），仅需修正 `rows` 按 `row.top` 升序排序（防止节点池顺序错乱）并在过渡帧为空时返回 `null` 由上层安全跳过而非退化为像素比例覆写。
- 复用 `ReaderViewportSentinel`（已有 `isDisarmed()` / `disarm()` 机制）或新增轻量的 `programmaticJumpGuard` 时间窗状态机。
- 复用 `ReaderSearchEngine.findNearestMarkdownAnchor` 的 `data-source-line` 锚点体系解决 Markdown 模式行号定位。

---

## 4. 分阶段解决方案与状态机设计

### 4.1 激活标题状态机（Mermaid State）

```mermaid
stateDiagram-v2
    [*] --> FollowingViewport: 初始阅读 / 用户主动滚轮或触摸滚动
    FollowingViewport --> PinnedByJump: 点击大纲标题 / 行号跳转\n(记录 pinnedLine, 开启跳转保护锁 600ms)
    PinnedByJump --> PinnedByJump: 跳转引起的惯性 scroll / 虚拟列表重测\n(不修改 targetLine 与 activeHeadingIndex)
    PinnedByJump --> FollowingViewport: 用户主动滚动 (wheel/touch/pointerdown)\n且超出跳转锁窗口期
```

### 4.2 分阶段实施计划
- **Phase 1（核心修复：编程跳转锁 + 禁止估算反写 `activeHeadingIndex`）**：
  1. 在 `Reader.js` 中引入 `pinnedHeadingGuard`（记录跳转目标行与保护截止时间 / 用户主动交互解除信号）：调用 `scrollToTargetLine` 触发的 `scroll` 事件**绝不**覆写 `targetLine` 与 `activeHeadingIndex`。
  2. `syncReadingProgressFromViewport` 在 `TEXT/CODE` 模式下仅信任真实 `captureAnchor()` 返回的有效行号；若过渡帧返回 `null`，**直接跳过本次同步**，绝不用 `scrollTop / maxScroll` 估算值覆写 `targetLine`（仅在纯 `scroll` 持久化草稿且无精确行号时保留只读进度计算，不回写 UI 选中态）。
  3. `VirtualListAdapter.captureAnchor()` 内对 `rows` 按 `top` 升序排序后再调用 `pickAnchorRow`，避免虚拟节点池复用导致的顺序错乱。
- **Phase 2（Markdown 模式真实锚点同步）**：
  - 在 `MARKDOWN` 模式下，通过 `[data-source-line]` / `h1..h6` 可视锚点计算当前视口行号，替代原有的 `scrollTop / maxScroll` 比例估算。
- **Phase 3（体验增强）**：
  - `activeHeadingIndex` 变化时，可选温和将高亮项滚入左侧大纲可视区（`scrollIntoView({ block: 'nearest' })`），避免长目录高亮项跑出可视范围。

### 4.3 回退方式（Rollback）
- 改动局限于前端 `Reader.js`、`VirtualListAdapter.js` 及新增纯函数辅助模块；任意阶段出现问题均可通过 `git revert <commit>` + `deploy-linux.ps1 -FrontendOnly` 在 5 秒内回退。

---

## 5. 可执行防回归门禁与测试矩阵

将核心判定逻辑抽离为纯函数（或复用现有 `ReaderSearchUtils.js` / `VirtualListAdapter.js`），接入 `node --test Business/ReferenceRAG.Business/wwwroot/tests/*.test.mjs` 与 `check.mjs`：

| 用例 ID | 类型 | 输入 / 场景 | 预期断言 |
| --- | --- | --- | --- |
| **TOC-SYNC-01** | 正例 | 跳转至 `L207` 后，紧接着在 100ms 内触发 `onScroll`（且 `captureAnchor()` 返回 `null`，`scrollTop/maxScroll` 算得 `271`） | 跳转锁生效，`targetLine` 仍为 `207`，`activeHeadingIndex` 仍指向 `L207`（绝不变成 `L264`）。 |
| **TOC-SYNC-02** | 正例 | 跳转至文件末段 `L301`（视口被浏览器钳位，顶部可见 `L240`），无用户主动滚动 | 保持高亮 `L301`，不倒退回 `L235`。 |
| **TOC-SYNC-03** | 正例 | 跳转锁过期后用户主动滚轮向下滚动至 `L270`（`captureAnchor()` 返回 `270`） | 解除锁定，`targetLine` 平滑更新为 `270`，`activeHeadingIndex` 更新为 `L264`。 |
| **TOC-SYNC-04** | 负例 | 虚拟列表节点池 DOM 顺序乱序（`[line-280(top=300), line-207(top=10)]`）传入 `pickAnchorRow` / `captureAnchor` | 排序后准确选中视觉最顶部的 `line-207`，而非 DOM 首节点 `line-280`。 |
| **TOC-SYNC-05** | 门禁 | 静态检查 `Reader.js` 源码中 `syncReadingProgressFromViewport` | 存在跳转锁守卫，且 `TEXT/CODE` 模式不再用 `scrollTop/maxScroll` 无条件覆写 `targetLine`。 |
