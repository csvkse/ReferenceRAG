# 文档阅读器沉浸式体验与专业排版深度优化调研方案

> **调研触发背景**：基于正式环境实际阅读长篇小说（如 `圣女母亲.txt`）时的真实截图反馈，当前阅读器虽已具备全屏布局、关键字搜索与流式窗口能力，但距离「Kindle / 微信读书 / Typora / VS Code Zen Mode」级的舒适阅读体验仍有明显差距。

---

## 1. 现状截图诊断与核心痛点

通过审查当前 `/reader` 沉浸全屏模式下的真实界面，存在以下 4 大直接影响阅读心流的痛点：

1. **沉浸模式下非阅读区依然占据大量顶部空间**：
   - 顶部依然常驻 **3 层工具栏**：① 顶部工作台卡片（返回/文件信息/跳转/开关组） ② 搜索浮窗（Find Widget） ③ 流式窗口状态栏（`已载入第 1 ~ 500 行...`）。三层叠加占用约 150px 垂直空间，视觉噪音极重。
2. **行号装订线（Gutter）在阅读小说/书籍时无法隐藏**：
   - 行号 `207 ~ 233` 与灰色背景条在读代码时非常有用，但读小说/长文时形成强烈的「编辑器/代码感」，分散注意力。
3. **正文区域缺乏出版级排版约束（版心过宽、空行过大、硬折行）**：
   - **版心无上限**：文本贴着左侧边缘一直铺满整个宽屏（1000px+），人眼换行回扫极易疲劳。
   - **空行过高**：经典 `.txt` 小说段落之间常有空行（如第 210、212、214 行），当前每行强制 `minHeight: 26px`，导致段落间距显得极其松散稀疏。
   - **缺乏护眼纸张主题与衬线字体**：仅跟随系统全局亮/暗主题，缺少适合长时间阅读的羊皮纸（Sepia）、护眼绿（Sage）、暗夜护眼灰等纸张预设与中文衬线/楷体选项。
4. **缺少阅读进度记忆、翻页快捷键与浮动排版控制**：
   - 重新打开同一本小说时不会自动定位到上次读到的行号；
   - 缺少底部/顶部极细阅读进度条、键盘翻页（`PageDown / Space / J / K`）及沉浸模式下的轻量浮动设置面板。

---

## 2. 业界主流方案对比与参考

| 维度 | 业界标杆方案（微信读书 / Kindle Web / Foliate.js / Typora / VS Code Zen） | 核心设计标准 | 对 ReferenceRAG 的借鉴价值 |
| :--- | :--- | :--- | :--- |
| **沉浸模式（Zen / Distraction-Free）** | **VS Code Zen Mode / 微信读书全屏** | 进入沉浸模式后**自动隐藏顶部工具栏、状态栏与侧边栏**，仅保留正文；鼠标移至顶部边缘或点击屏幕中心/浮动按钮时才临时呼出控制栏。 | 在 `isZenMode` 下默认隐藏顶部工作台 Card 与流式窗口栏，仅保留极简悬浮设置胶囊与顶部 Hover 呼出区，实现 **98%+ 纯净阅读视口**。 |
| **行号与装订线控制** | **Typora / GitHub / Obsidian** | 源码模式显示行号，阅读/小说模式下隐藏行号装订线，支持一键开关并持久化偏好。 | 在 `TextLayoutStrategy` 与 `LayoutPreference` 新增 `showLineNumbers` 策略，**沉浸模式或纯文本阅读可一键隐藏行号**，彻底消除代码编辑器感。 |
| **版心宽度与排版（Measure & Rhythm）** | **Foliate.js (`max-inline-size`) / Kindle / Medium** | 最佳可读行宽为 **45~75 个字符（约 `680px ~ 820px`）**，水平居中（`margin: 0 auto`）；行高 `1.6 ~ 2.0`；空行高度压缩为正文行高的 `40% ~ 50%`。 | 在 `Reader.js` 虚拟列表行容器外层或内部应用 **居中版心策略**（提供「紧凑 680px / 标准 820px / 铺满 100%」三档切换），并对空行压缩高度。 |
| **护眼纸张主题** | **微信读书 / Kindle / Apple Books** | 提供 **默认跟随主题 / 暖黄羊皮纸 (`#f4ecd8`) / 豆沙护眼绿 (`#cce8cf`) / 柔和暗夜 (`#1a1a1f`)**，避免纯白刺眼与纯黑眩光（Halation）。 | 复用 CSS 变量与局部容器样式覆盖，无需修改全局 Naive UI 主题即可在阅读视口内实现实时纸张切换。 |

---

## 3. 系统现有基础设施复用确认

1. **偏好持久化仓库**：[LayoutPreference.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/LayoutPreference.js) 已封装 `localStorage` 安全读写，可直接扩展支持数值/字符串偏好（如版心宽度、行号显示、纸张主题、行距、字体、各文件上次阅读进度 `lastLine`）。
2. **排版策略引擎**：[TextLayoutStrategy.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/TextLayoutStrategy.js) 已实现 `resolveLineStyle`、`resolveGutterStyle`、`resolveRowStyle`，可直接在此扩展「版心宽度策略」「纸张主题策略」「空行压缩高度计算」。
3. **虚拟滚动引擎**：`NVirtualList` 已开启 `:item-resizable="true"`，天然支持不同行拥有不同高度（如正文行自适应高度，空行压缩为 `10px`，从而完美解决空行过高问题且不破坏虚拟滚动锚点！）。
4. **UI 组件库**：`Naive UI` 已内置 `NPopover`、`NSlider`、`NProgress`、`NRadioGroup`、`NSwitch`，可直接构建沉浸模式下的「排版设置浮动弹窗」。

---

## 4. 可行性、逻辑、性能分析与设计模式重构

### 4.1 设计模式应用架构

```mermaid
flowchart LR
    subgraph Strategy ["排版与主题策略层 (TextLayoutStrategy.js)"]
        W["ReadingWidthStrategy<br/>narrow(680px) / medium(820px) / full(100%)"]
        T["ReadingThemeStrategy<br/>auto / sepia / green / dark"]
        F["ReadingFontStrategy<br/>sans / serif / mono"]
        G["GutterVisibilityStrategy<br/>show / hide (Zen自动隐藏)"]
    end

    subgraph Repository ["偏好与进度仓库 (LayoutPreference.js)"]
        P["ReaderPreferences<br/>字号/行距/版心/主题/行号"]
        B["ReadingProgressStore<br/>LRU 记录每本书 lastReadLine"]
    end

    subgraph FSM ["交互状态机 (ReaderStateMachine.js)"]
        Z["ZenMode Sub-States<br/>PURE_READING ↔ TOPBAR_PEEK ↔ SETTINGS_OPEN"]
    end

    Repository --> Strategy --> ReaderView["Reader.js 虚拟列表渲染器"]
    FSM --> ReaderView
```

1. **策略模式（Strategy Pattern）**：
   - 将阅读区域的 **版心宽度（`narrow` / `medium` / `full`）**、**纸张主题（`auto` / `sepia` / `green` / `night`）**、**字体族（`sans` / `serif` / `mono`）** 抽象为纯函数策略映射表，杜绝模板中散落大量三元表达式。
2. **仓库模式（Repository Pattern）**：
   - 扩展 `LayoutPreference.js`，新增 `readPreferenceValue` / `writePreferenceValue` 与 `saveReadingProgress(path, line)` / `getReadingProgress(path)`（采用轻量 JSON 字典 + 最近 50 本书 LRU 淘汰，防止 `localStorage` 膨胀）。
3. **状态机与性能防呆**：
   - **虚拟列表空行高度优化**：由于 `NVirtualList` 开启了 `:item-resizable="true"`，当 `!item.text.trim()` 时将行高设为 `minHeight: '10px'`，有字行保持 `minHeight: '26px'`，无需重新拆分或合并 `fileLines` 数组（**完全不破坏行号与搜索高亮索引的一一对应关系**！）。
   - **沉浸模式下隐藏非阅读区**：通过 `isZenMode` 状态控制顶部工作台卡片与流式状态栏自动隐藏（仅在鼠标悬停顶部 16px 热区或点击右下角 `⚙️ 排版设置` 胶囊时滑出），使非阅读区占用空间从 `150px` 降至 `0px`。
   - **性能开销**：全为纯 CSS 属性计算与 `O(1)` 字典查找，对虚拟滚动帧率零影响（60fps 丝滑滚动）。

---

## 5. 具体功能落地方案（可立即执行）

### 功能 1：沉浸式阅读隐藏非阅读区域（Pure Zen Mode）
- 进入 `isZenMode` 时：
  - 默认隐藏顶部工作台工具栏与流式状态条（`v-if="!isZenMode || zenToolbarPinned"`）；
  - 顶部预留 14px 透明 Hover 热区（鼠标移入顶部时平滑展开顶栏，移出后自动收起）；
  - 右下角浮动胶囊区精简为 3 个微按钮：**`⚙️ 排版`**（弹出 `NPopover` 调节字号/行距/版心/主题/行号）、**`🔍 搜索`**、**`退出沉浸 (ESC)`**。

### 功能 2：支持显示/隐藏行号（Line Number Gutter Toggle）
- 新增 `showLineNumbers` 响应式开关（持久化到 `LayoutPreference`）。
- 针对 `.txt` 等非代码文件或进入沉浸模式时，提供快捷开关「隐藏行号」；隐藏后彻底移除左侧 56px 装订线，正文左侧与右侧对称留白。

### 功能 3：阅读区域出版级排版优化
- **居中版心**：新增 `readingWidth`（`680px` 经典版心 / `860px` 宽版心 / `100%` 铺满），在 `TEXT` 模式下默认居中（`margin: 0 auto`）并增加左右内边距。
- **空行紧凑化**：空行 `minHeight: '10px'`，有内容行根据 `readerLineHeight`（`1.5 ~ 2.2`）动态渲染，消除段落间过大的空白断层。
- **纸张主题预设**：支持 `默认主题`、`暖黄羊皮纸 (#f4ecd8)`、`护眼豆沙绿 (#cce8cf)`、`柔和暗夜 (#18181c)`，支持点击一键切换并持久化。
- **字体族切换**：支持 `系统默认（黑体/无衬线）`、`阅读衬线（宋体/思源宋体/Georgia）`、`等宽代码体`。

### 功能 4：更多高价值阅读体验增强
1. **自动阅读进度保存与断点续读**：
   - 若 URL 未显式指定 `line > 1`（例如用户直接从文件列表打开），自动读取 `localStorage` 中该文件的上次阅读行号并平滑定位，同时弹出轻量提示「已为您恢复至上次阅读位置（第 XXX 行）」。
   - 滚动时防抖（800ms）记录当前视口首行或 `targetLine`。
2. **底部极细阅读进度条**：
   - 在视口最底部渲染 2px 细进度条 + 右下角微字显示当前进度百分比（如 `2.6% · 211/8020`），流式大文件亦可感知全书进度。
3. **键盘舒适翻页**：
   - 在非输入框聚焦状态下，支持 `Space` / `PageDown` 向下翻一屏，`PageUp` 向上翻一屏，`[ / ]` 跳转上一章/下一章（基于 TOC `headings`）。

---

## 6. 总结

本方案完全复用系统现有的 `NVirtualList(:item-resizable="true")`、`TextLayoutStrategy.js`、`LayoutPreference.js` 与 `Naive UI` 组件库，**无需引入任何新第三方依赖**，且不破坏行号、搜索高亮、实体标注和流式窗口的核心索引契约，可一次性将小说与长文档的阅读体验提升至专业电子书阅读器水准。
