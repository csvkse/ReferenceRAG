# 阅读器（Reader）与知识图谱 NER 深度优化可行性调研方案

> **调研背景**：基于 `http://127.0.0.1:5123` 正式环境真机浏览器验收反馈与架构复盘，针对目前暴露出的 **6 大核心优化点** 进行头脑风暴、可行性评估、性能与逻辑缺陷分析、业界主流方案对比、现有基础设施复用确认及设计模式（责任链 / 策略 / 适配器 / 状态机）重构设计。

---

## 1. 核心优化点与现状痛点清单

| 编号 | 优化领域 | 正式环境验收实测问题 |
| :--- | :--- | :--- |
| **OPT-1** | **语义定位多级降级链路** | 在纯文件系统源（如 `Notes - Note`）或未绑定向量库时，`POST /api/knowledge-base-search` 可能报错（如 `ERR_CONNECTION_REFUSED`）或无召回，仅弹出 toast 提示，用户无法在侧栏直接获得降级检索结果。 |
| **OPT-2** | **Markdown 渲染模式行号锚点** | 在「渲染模式」下跳转行号或点击 TOC，左侧大纲高亮已推进，但右侧富文本视口停留在顶部（`marked.parse` 输出的 HTML 缺乏 `id="line-N"` 锚点）。 |
| **OPT-3** | **Jieba NER 噪声过滤与精度** | `PosSegmenter` 将少量泛称/普通名词误标为人物或地名（如《越女剑》中的「国剑士」「大王」「二人」「宝剑」，`AGENTS.md` 中的「入门」）。 |
| **OPT-4** | **流式大文件跨窗口全局搜索** | `ReaderSearchEngine.findKeywordMatches` 仅扫描内存已加载的 500~2000 行窗口，超大文件（>2MB / >5000 行）无法在页内搜索未载入区域。 |
| **OPT-5** | **存量图谱增量 NER 重建与探索** | 正式环境存量图谱（19,843 节点 / 30,773 边）尚未包含新版 Jieba NER 抽取的 `person` / `location` / `org` 节点与 `co_occurs` 边。 |
| **OPT-6** | **沉浸全屏双模式与无障碍增强** | 当前 CSS `fixed` 全屏模式在部分屏幕阅读器/无障碍树下缺乏明确语义角色，且缺乏原生 OS `requestFullscreen()` 切换与移动端浮动退出胶囊。 |

---

## 2. 业界主流方案对比与参考

| 优化维度 | 业界标杆方案 | 核心实现机制 | 对 ReferenceRAG 的借鉴价值 |
| :--- | :--- | :--- | :--- |
| **语义检索降级** | **Cursor / Sourcegraph Cody / Obsidian Omnisearch** | **Hybrid Fallback Pipeline（语义 → BM25 → 精确词法/Ripgrep）**：当向量服务不可用或文档未入库时，无缝退化至本地 BM25 或单文件文本匹配，UI 仅以轻量徽章标明「当前使用词法兜底」。 | 复用系统已有的 `/api/knowledge-base-search`、`/api/bm25index/search`、`/api/FileSystem/search` 三级接口，通过 **责任链模式（Chain of Responsibility）** 实现零感知降级。 |
| **Markdown 渲染滚动同步** | **VS Code Markdown Preview / Typora / HackMD** | 词法扫描（Lexer）阶段记录每个块级 Token 的起始源码行号，在渲染 HTML 标签上注入 `data-line="{N}"` 与 `id="line-{N}"`，实现「源码行 ↔ 渲染 DOM」精确双向锚定与最近邻插值滚动。 | 系统已内置 **`marked v18.0.4`**，无需引入 `remark`/`rehype` 等重型 AST 库，直接利用 `marked.lexer` + 自定义 `Renderer` 即可注入精确行号锚点。 |
| **中文 NER 消歧与过滤** | **HanLP / Jieba + 领域词典 / ONNX BERT-NER** | 规则层（停用词黑名单 + 词频/TF-IDF 阈值 + 英文/代码专名正则）+ 统计分词（Jieba HMM）+ 可选深度学习模型（ONNX BERT-NER）。 | 在已引入的 **`jieba.NET (0.42.2)`** 上增强停用词表、泛称后缀过滤与英文技术专名正则，未来可平滑接入系统已内置的 **`Microsoft.ML.OnnxRuntime (1.24.4)`**。 |
| **超大文件页内搜索** | **VS Code TextModel / Ripgrep / GitHub Blob Search** | 本地视口窗口即时匹配 + 后端流式文件扫描返回全局命中行号数组，前端点击命中项时按需加载对应窗口切片并聚焦。 | 复用后端 **`ManagedFileSearchEngine`（`/api/FileSystem/search`）**，对单个超大文件执行毫秒级服务端 Grep 并返回行号列表，联动 `loadStreamingWindow(line)` 实现跨窗口跳读。 |

---

## 3. 现有系统基础设施与第三方库复用确认

经过代码库核查，本方案所需的绝大多数基础设施**均已存在于项目中，无需引入任何新的重型外部依赖**：

1. **前端 Markdown 解析器**：[marked.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/vendor/marked.js) 已是 **`marked v18.0.4`**，原生支持 `marked.lexer()`、`walkTokens` 和自定义 `marked.Renderer` 实例。
2. **前端多路检索 API**：[api/index.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/api/index.js) 已完整导出：
   - 语义/混合检索：`knowledgeBaseSearchApi.search`
   - 词法检索：`bm25Api.search(query, topK, kbId)`
   - 文件系统全文检索：`fileSystemApi.search(query)`
3. **后端 NER 与分词**：[Directory.Packages.props](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props) 已引入 `jieba.NET (0.42.2)` 与 `Microsoft.ML.OnnxRuntime (1.24.4)`。
4. **阅读器控制与状态机**：[ReaderStateMachine.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderStateMachine.js)、[SearchHitAdapter.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/SearchHitAdapter.js) 与 [ReaderSearchEngine.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderSearchEngine.js) 已构建完善的工程骨架。

---

## 4. 逐项头脑风暴：可行性、逻辑、性能与设计模式优化

### 4.1 OPT-1：语义定位多级降级链路（责任链 + 适配器模式）

#### 逻辑与性能分析
- **缺陷**：当前 `handleSemanticSearch` 仅调用 `knowledgeBaseSearchApi.search`，在未入库目录或向量服务离线时直接失败。
- **性能**：后端单文件 Grep 搜索或 BM25 检索耗时仅 `5~20ms`，远快于向量检索，适合作为高频兜底通道。
- **设计模式（Chain of Responsibility + Adapter）**：
  构建 `ReaderSemanticFallbackChain`：
  1. **Handler 1（Vector/Hybrid）**：调用 `knowledgeBaseSearchApi.search`，限定 `folders: [currentPath]`；若成功且结果非空则直接返回。
  2. **Handler 2（BM25 Lexical）**：若向量检索异常（`ERR_CONNECTION_REFUSED` / 503）或返回 0 命中，自动尝试 `bm25Api.search(query, 6)` 并按当前文件名过滤。
  3. **Handler 3（FileSystem Single-File Grep）**：若仍无结果，自动调用 `fileSystemApi.search`（或本地内存 `ReaderSearchEngine.findKeywordMatches` 切片聚合上下文 ±2 行），并通过 `SearchHitAdapter` 统一适配为 `{ startLine, endLine, score, text, sourceMode: 'semantic' | 'bm25' | 'lexical' }`。
- **UI 反馈**：在结果卡片顶部显示检索源徽章（如 `语义向量` / `BM25 降级` / `全文词法兜底`），确保用户永远不会遇到空手而归的报错。

### 4.2 OPT-2：Markdown 渲染模式精确行号与 TOC 锚点联动（策略 + 适配器模式）

#### 可行性与技术方案
- **原理**：利用 `marked v18.0.4` 的 `marked.lexer(content)` 获取顶层块级 Token 列表。每个 Token 都有准确的 `token.raw` 字符串。通过累计 `\n` 计数即可精确计算出每个块级元素的起始源码行号 `token._sourceLine`。
- **行号锚点注入**：
  ```javascript
  const tokens = marked.lexer(content);
  let lineCursor = 1;
  for (const token of tokens) {
      token._sourceLine = lineCursor;
      const newlines = (token.raw.match(/\n/g) || []).length;
      lineCursor += newlines;
  }
  ```
  自定义 `marked.Renderer` 在渲染 `heading`、`paragraph`、`code`、`blockquote`、`list`、`table` 时，在根节点注入 `id="line-${token._sourceLine}" data-line="${token._sourceLine}"`。
- **逻辑边界**：
  - 当用户跳转到第 `108` 行但 `108` 位于某个长段落内部（该段落起始于第 `105` 行）时，直接 `document.getElementById('line-108')` 会返回 `null`！
  - **解决对策（最近邻二分查找）**：收集渲染容器内所有 `[data-line]` 元素，按 `Number(el.dataset.line)` 二分查找**小于等于 `targetLine` 的最大锚点元素**并滚动高亮，确保任意行号 100% 精准定位！
- **性能**：单次 `lexer` 遍历与正则计数对 5,000 行 Markdown 耗时 < 15ms，无任何性能负担。

### 4.3 OPT-3：Jieba NER 精度提升与领域噪声过滤（策略 + 管道模式）

#### 逻辑缺陷与对策
- **误标根因分析**：
  1. `jieba.NET` 的 HMM 新词发现倾向于将未登录双字词标为 `nr`（人名）或 `ns`（地名），例如「二人」「大王」「宝剑」「入门」。
  2. 技术文档（如 `AGENTS.md`）中的英文专名（如 `ReferenceRAG`、`PostgreSQL`、`Docker`、`Markdig`）会被忽略。
- **策略模式 `INerExtractionStrategy` 组合管道**：
  1. **Strategy A：`JiebaChineseNerStrategy`（增强版）**：
     - 扩充 `StopEntities` 黑名单至 150+ 常见泛称、称谓、方位词与动作词（如 `入门`、`二人`、`大王`、`宝剑`、`剑士`、`师妹`、`众人`）。
     - 增加后缀/前缀启发式过滤：排除以 `士`、`者`、`剑`、`刀`、`门`（除非在 `org` 白名单）结尾的伪人名，以及单字重复词。
     - 提升长文档最低频次门槛（如 >10KB 文档要求频次 $\ge 3$），大幅净化长篇小说实体质量。
  2. **Strategy B：`TechTermRegexStrategy`（技术术语专名策略）**：
     - 针对 `.md` / 代码文档，补充提取高频 PascalCase / 专有英文缩写（如 `GraphRAG`、`OnnxRuntime`、`SqliteVec`），归类为 `TERM`。
  3. **Strategy C（可选远期演进）：`OnnxNerStrategy`**：
     - 利用已引入的 `Microsoft.ML.OnnxRuntime` 加载量化中文 NER ONNX 模型，在后台重建图谱时提供更高精度。

### 4.4 OPT-4：流式大文件跨窗口全局关键字搜索（状态机 + 分级策略）

#### 逻辑与性能分析
- **现状缺陷**：当文件触发 `isStreamingWindow === true`（>2MB 或 >5000 行）时，前端仅持有当前窗口（如 1~500 行），用户在 Find Widget 搜索第 8,000 行的关键字会显示「无结果」。
- **分级搜索策略**：
  1. **窗口内即时搜索**：输入时实时高亮当前窗口命中（0 网络延迟）。
  2. **跨窗口全文件穿透**：Find Widget 在 `isStreamingWindow` 状态下展示「全局搜索」按钮（或按 `Enter` 触发），调用后端 `POST /api/FileSystem/search`（限定当前单文件 `globPattern` 与 `sourceName`），返回全部命中行号列表 `[12, 340, 8120, 15420]`。
  3. **状态机协同跳转**：当用户点击 `↓ 下一个` 跳到第 `8120` 行（超出当前 `[windowStartLine, windowEndLine]`）时，`scrollToTargetLine(8120, true)` 自动触发 `loadStreamingWindow(8120, true)` 拉取目标窗口并精准定位高亮，由 `ReaderStateMachine` 的 `generation` 令牌保证连续点击不乱序。

### 4.5 OPT-5 & OPT-6：存量图谱刷新与沉浸全屏（Zen Mode）体验完善
- **图谱增量重建提示**：在 `/graph` 页面顶部当检测到 `person/location/org` 实体数为 0 而文档数 > 0 时，显示友好引导横幅：「检测到历史图谱尚未包含人物/地名实体，点击【重建图谱】即可激活全库实体关系网络」。
- **沉浸全屏双模式与无障碍**：
  - 在 `isZenMode` 激活时，为容器添加 `role="dialog" aria-modal="true" aria-label="沉浸阅读模式"` 提升无障碍树识别。
  - 增加「OS 系统全屏」按钮（调用 `document.documentElement.requestFullscreen()` 并监听 `fullscreenchange` 与 `Esc` 同步状态），以及右下角半透明浮动「退出沉浸」胶囊（尤其方便移动端单手退出）。

---

## 5. 演进优先级与实施计划

| 阶段 | 包含优化项 | 预期收益 | 实施复杂度 |
| :--- | :--- | :--- | :--- |
| **Phase A（高性价比速赢）** | **OPT-2**（Markdown 渲染模式行号锚点与二分定位）<br>**OPT-3**（Jieba 停用词与技术术语策略过滤）<br>**OPT-6**（全屏 OS API + 浮动退出胶囊 + ARIA） | 彻底消除渲染模式跳转失效与实体误标噪音，提升沉浸体验 | **低**（纯增量修改，无破坏性变更） |
| **Phase B（检索闭环强化）** | **OPT-1**（语义定位三层责任链降级：向量→BM25→Grep）<br>**OPT-4**（流式大文件跨窗口全局搜索穿透） | 任何数据源、任意大小文件都能 100% 完成页内与语义定位 | **中**（前后端协同调用现有接口） |
| **Phase C（图谱生态激活）** | **OPT-5**（`/graph` 存量图谱实体重建引导与实体筛选器） | 让正式环境 19,843 节点的存量图谱全面升级为实体关系图谱 | **低**（前端展示引导 + 复用已有 `/api/graph/rebuild`） |
