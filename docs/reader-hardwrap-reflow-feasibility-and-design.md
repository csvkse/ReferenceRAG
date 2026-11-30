# 阅读器硬换行智能重排（Hard-Wrap Reflow）可行性调研与架构设计方案

## 1. 问题背景与痛点分析

在本地知识库与网文 `.txt` 阅读场景（例如 `带着美艳医母闯末世.txt`）中，大量历史或抓取生成的 `.txt` 文件带有**机械硬换行（Hard Wrap）**：每行固定在约 `35~76` 字符处强制插入 `\n` 回车符。

- **当前现象**：即使在阅读器排版面板中将 `版心宽度` 切换为 **`铺满`**（`maxWidth: '100%', width: '100%'`），由于 [Reader.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js) 以物理 `\n` 逐行渲染 `[data-line]`，每行仅包含 35~40 个汉字，导致宽屏下右侧存在大量空白、句子被生硬截断、翻页与实体高亮视觉割裂。
- **核心诉求**：在不破坏现有 **行号锚点跳转（`?line=`）、全文检索定位、目录大纲跳章、虚拟滚动与实体标注** 的前提下，将属于同一自然段的硬换行碎行智能合并为流畅段落，使「840px 居中」与「铺满」排版真正生效。

---

## 2. 业界主流方案对比与现有库调研

### 2.1 业界主流方案对比

| 方案 / 产品 | 核心算法思路 | 优点 | 局限性与适配点 |
| :--- | :--- | :--- | :--- |
| **Calibre Heuristic Processing (`unwrap_lines`)** | 统计全文行长**中位数（Median）** + `--html-unwrap-factor`（默认 `0.4~0.45`）比例阈值 + 行尾标点线索（`.`/`!`/`?`/`”` 不合并，`,`/小写字母合并） | 通用性强，能区分自然段尾短行与强制折行 | 西文依赖空格与大小写；中文无词间空格，需补充全角缩进与中文标点规则 |
| **开源阅读（Legado） / Koodo Reader / KOReader** | 1) **首行缩进强信号**（`　　` 或 2+ 空格必开新段）<br>2) **章节标题保护**（`第X章`、`Chapter` 独立成段）<br>3) **行尾终结标点 + 引号配对**（`。”`/`！`/`？`/`」`/`』`）<br>4) **行长阈值**（接近众数/中位数且无终结标点则合并） | 极度贴合中文网文 `.txt` 排版习惯，误合并率极低 | 需处理无缩进但靠空行/标点分段的混合文本 |
| **Web 前端纯 CSS 方案（`white-space: normal`）** | 直接把所有 `\n` 当空格折叠 | 零 JS 计算成本 | **不可用**：会把真实段落分隔、对话换行、章节标题全部糊成一坨，且丢失物理行号 |

### 2.2 现有系统基础设施复用评估

经核查 [Business/ReferenceRAG.Business/wwwroot/app/services/reader/](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/)，当前系统已具备高度模块化的阅读器基础设施，**无需引入额外第三方库**即可纯前端零依赖复用：

1. **视图策略路由**：[ReaderViewerStrategy.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderViewerStrategy.js) 已区分 `ViewerMode.TEXT`、`ViewerMode.CODE`、`ViewerMode.MARKDOWN`、`ViewerMode.BINARY`。重排逻辑可严格限定仅在 `ViewerMode.TEXT` 生效，彻底隔离代码/日志/Markdown。
2. **排版偏好持久化**：[LayoutPreference.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/LayoutPreference.js) 可直接新增 `READER_REFLOW_MODE`（`auto` / `smart` / `off`）偏好键。
3. **行号与跳转引擎**：[SearchNavigationEngine.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/SearchNavigationEngine.js) 与 [pagedLayoutUtils.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/pagedLayoutUtils.js) 均基于 `[data-line]` 与范围查找，只需为合并后的逻辑段保留 `startLine`（即 `line`）与 `endLine` 区间即可无缝兼容。
4. **实体标注引擎**：[ReaderSearchEngine.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderSearchEngine.js) 的 `EntityTrieMatcher` 是 `O(N)` 扫描，合并段落后反而能修复**跨行实体被硬换行切断**（例如 `陈启` 在行尾、`超` 在下一行首）导致无法高亮的隐藏缺陷！

---

## 3. 头脑风暴：可行性、逻辑边界与性能评估

### 3.1 逻辑与边界痛点排查
1. **物理行号错位风险**：
   - 若直接修改后端返回的 `fileLines` 并丢弃原行号，会导致目录 `?line=3500`、全文搜索命中行号、以及行号装订线全部错位。
   - **解法**：后端完全不变；前端引入 **逻辑行区间映射** `{ line: startLine, endLine, text, isMerged }`，行号装订线显示起始行号 `startLine`（或悬停提示 `L120-L124`），跳转查找改为区间匹配 `startLine <= targetLine && targetLine <= endLine`。
2. **非硬换行文件误合并风险**：
   - 对本就是长段落的 `.txt`、诗歌、歌词、表格或日志，强行合并会破坏原有排版。
   - **解法**：引入 **自适应探测（Auto-Bypass）**：先采样当前窗口非空行计算行长中位数 $M$ 与集中度。只有当 $20 \le M \le 90$ 且短行比例符合机械折行特征时才激活重排；否则自动旁路（Bypass）。
3. **流式窗口（500~2000 行）边界截断**：
   - 大文件在 `ReaderTier.STREAMING` 模式下按窗口加载，性能上绝不能对 4.4MB 全文件做全量重排。
   - **解法**：仅对当前内存中的 `fileLines`（上限 `2000` 行）做单遍 $O(N)$ 线性扫描。`2000` 行文本合并耗时 **< 2 ms**，主线程无感，无需 Web Worker 复杂通信。
4. **对话与标题误合并**：
   - 中文小说大量存在独立成行的对话（`“……”`）和章节标题（`第X章`、`序章`、`楔子`）。
   - **解法**：引入多线索权重判定（缩进、章节正则、行尾终结标点+引号配对、行长相对于中位数的比例）。

---

## 4. 设计模式架构优化方案

```mermaid
flowchart LR
    Raw["原始物理行 fileLines\n[{line, text}]"] --> SM["ReflowStateMachine\n(探测样本特征: Auto / Active / Bypassed)"]
    SM -->|Bypassed / Code| Identity["IdentityReflowStrategy\n(原样直通)"]
    SM -->|Active| Strategy["ChineseNovelReflowStrategy / CalibreHeuristicStrategy\n(缩进 + 章节 + 中位数阈值 + 标点线索)"]
    Identity --> Adapter["ReflowedLineAdapter\n输出统一结构 {line, endLine, text, rawLineCount}"]
    Strategy --> Adapter
    Adapter --> UI["VirtualList / PagedLayout / EntityTrieMatcher / SearchNav"]
```

### 4.1 状态机模式（`ReflowStateMachine`）
管理重排引擎的运行状态，避免对正常长行文本、代码或诗歌做无意义合并：
- `Disabled`：用户显式关闭重排，或当前处于 `Code` / `Markdown` / `Binary` 视图。
- `Analyzing`：对当前窗口前 200 条非空行统计行长分布（中位数 `medianLen`、75 分位 `p75Len`、短行率、缩进率）。
- `Bypassed`：判定文本本身已是正常长段落（例如 `medianLen > 95` 或无明显折行截断特征），自动退化为直通，界面可提示「当前文本无需重排」。
- `Active`：确认为硬换行文本（例如 `22 <= medianLen <= 85` 且存在连续近似等长行），启用合并策略。

### 4.2 策略模式（`ReflowStrategy`）
定义统一接口 `reflow(lines, metrics)`，支持按需扩展：
1. **`IdentityReflowStrategy`**：直通适配器，保持 `endLine = line`。
2. **`SmartHardWrapReflowStrategy`**（融合 Calibre 中位数法 + 中文网文启发式规则）：
   - **绝对不合并（开新段）条件**：
     - 空行（刷新当前段并保留段落间距）；
     - 章节标题行（`^第[零一二三四五六七八九十百千万0-9]+[章节回卷集部篇]|^Chapter\s+\d+|^序章|^楔子|^尾声`）；
     - 显式段落首行缩进（以 `　　` 或 `>= 2` 个半角空格开头，且上一行非未闭合引号截断）；
     - 上一行长度显著短于折行阈值（`prevLen < medianLen * 0.65`）**且**上一行以终结标点收尾（`[。！？…\.!\?]["”’」』）\)]*$`）。
   - **强制/优先合并条件**：
     - 上一行接近窗口折行宽度（`prevLen >= medianLen * 0.75`）且不以终结标点收尾（或处于逗号 `，、；：`、未闭合引号中），直接拼接下一行 `trimStart()` 后的文本（英文/数字边界自动补一个空格防止粘连，中文直接拼接）。

### 4.3 适配器模式（`ReflowedLineAdapter` & `SearchNavigationEngine` 适配）
- **数据结构适配**：重排输出项保持与 `VirtualListAdapter` 完全兼容的字段 `{ line, endLine, text, isMerged }`：
  - `line` 为合并段落的第一行物理行号（兼容 `:id="'line-' + item.line"` 与 `key-field="line"`）；
  - `endLine` 为末尾物理行号，供 `findHitIndexByLineRange` 做区间命中高亮与滚动定位；
  - `showLineNumbers` 开启时，装订线显示 `item.line`（若 `endLine > line` 可选微标提示或 tooltip `L{line}-L{endLine}`）。
- **实体标注收益**：合并后的 `item.text` 消除了跨行断词，[EntityTrieMatcher](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderSearchEngine.js) 在拼接后的完整段落上执行单次 `O(N)` 扫描，召回率与高亮连贯性同步提升。

---

## 5. 分步实施计划（后续可执行）

1. **新增纯前端策略模块**：新建 `Business/ReferenceRAG.Business/wwwroot/app/services/reader/TextReflowStrategy.js`（实现 `ReflowStateMachine`、`SmartHardWrapReflowStrategy`、`IdentityReflowStrategy`、`findLineRangeIndex`）。
2. **偏好与 UI 开关**：在 `LayoutPreference.js` 增加 `READER_REFLOW_MODE`（默认 `auto`），在 [Reader.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js) 排版弹窗「版心宽度」下方增加「智能重排」切换（`自动` / `强制` / `关闭`）。
3. **无侵入接入**：在 `Reader.js` 中增加 `displayLines` 计算属性（仅 `ViewerMode.TEXT` 走重排策略），将虚拟列表数据源、全文高亮与行号区间定位切换至 `displayLines`。
4. **单元测试与热更新验收**：在 `wwwroot/tests/` 补充 `reader-text-reflow.test.mjs`（覆盖中文硬换行、缩进保护、章节保护、英文空格拼接、行号区间映射），通过 `scripts/deploy-linux.ps1 -Mode Dev -FrontendOnly -Force` 秒级热更新并在内置浏览器验证 `铺满` + `智能重排` 效果。
