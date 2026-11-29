# 正式环境文本阅读器打开 `.txt` 文件内容为空的根因调研、业界对比与防回归门禁方�?
> **文档路径**：`docs/reader-empty-render-plain-text-mode-investigation-and-solution.md`  
> **创建日期**�?026-11-29  
> **状�?*：已实施并通过 Dev 环境全链路与浏览器验�? 
> **复现环境**：`http://<PROD_HOST>:5123/reader?source=.claude/skills/novel-scraper/chapters/ch_03.txt&path=.claude/skills/novel-scraper/chapters/ch_03.txt&line=3&highlight=...`（实测线�?`Reader.js` 47,435 字节与代码库当前版本规范化比对完全一致）  
> **涉及模块**：`Reader.js`、`ReaderViewerStrategy.js`、`TextLayoutStrategy.js`、`lexical-search-template.js`、`check.mjs`、`reader-and-file-search.test.mjs`、`FileReaderService.cs`

---

## 目录

1. [问题现象与线上核验](#1-问题现象与线上核�?
2. [根因深度解剖（主�?+ 伴生缺陷 + 门禁盲区）](#2-根因深度解剖主因--伴生缺陷--门禁盲区)
3. [现有开源库调研与借鉴评估](#3-现有开源库调研与借鉴评估)
4. [业界主流方案对比与工程实践参考](#4-业界主流方案对比与工程实践参�?
5. [当前系统可复用基础设施与第三方库盘点](#5-当前系统可复用基础设施与第三方库盘�?
6. [具体技术解决方案](#6-具体技术解决方�?
7. [问题本质分析与同类门�?/ 防回归测试体系](#7-问题本质分析与同类门�?-防回归测试体�?

---

## 1. 问题现象与线上核�?
### 1.1 用户侧现�?
在正式环境（`http://<PROD_HOST>:5123/`）通过检索跳转打开 `.claude/skills/novel-scraper/chapters/ch_03.txt`（并在左侧「同级文件」列表点�?`ch_09.txt`）时，出现以下典型特征：

| UI 区域 | 实际表现 | 说明 |
| :--- | :--- | :--- |
| **顶部状态栏** | 正常显示文件�?`ch_09.txt`、`574 行`、`126.6 KB`、`自动换行` 开关、`下载文件` 按钮 | 证明 `/api/FileSystem/metadata` �?`/api/FileSystem/read-text` 已成功定位物理文件并读取到真实内�?|
| **左侧边栏** | 「同级文件」成功列�?`ch_01.txt` ~ `ch_19.txt` 并高亮当前项 | 证明 `/api/FileSystem/browse` 正常工作 |
| **顶部 Tag / URL** | 蓝色标签显示 `.claude/skills/novel-scraper/chapters/ch_03.txt`，浏览器 URL 仍停留在 `ch_03.txt` | 存在 `source` 字段映射污染与点击同级文件未同步路由问题 |
| **右侧正文视口** | **完全空白**（既无加载中 Spinner、也无错�?`n-alert`、也无空状�?`n-empty`、也无大文件流式工具栏） | 既非后端报错，也非路径丢失，而是前端模板渲染分支彻底落空 |

### 1.2 线上代码一致性核�?
直接拉取正式环境静态资�?`http://<PROD_HOST>:5123/app/views/Reader.js`�?7,435 字节，HTTP 200）及 `http://<PROD_HOST>:5123/app/services/reader/ReaderViewerStrategy.js` 与仓库本地代码进�?UTF-8 换行符归一化比对，结果�?**`UTF8_NORM_MATCH=True`**，确认线上运行的即是当前仓库的源码，不存在构建产物陈旧或部署漂移�?
---

## 2. 根因深度解剖（主�?+ 伴生缺陷 + 门禁盲区�?
```mermaid
flowchart TD
    A["打开 .txt 文件 (�? ch_03.txt / ch_09.txt, 126.6 KB, 574 �?"] --> B["Reader.js: getMetadata 成功<br/>sizeBytes=129638, totalLines=574, isMarkdown=false, isBinary=false"]
    B --> C["ReaderStrategyFactory.resolveTier(129638, 574)<br/><= 2MB �?<= 5000 �?�?返回 ReaderTier.FULL"]
    C --> D["进入全量分支 Reader.js:566-596<br/>viewerMode.value = ReaderStrategyFactory.resolveMode(path, false)"]
    D --> E{"ReaderViewerStrategy.resolveMode 判断"}
    E -->|".md / .markdown"| F["返回 'markdown' �?命中 v-else-if=&quot;viewerMode === 'markdown'&quot; (正常)"]
    E -->|"codeExts 白名�?(.cs/.js/.json �?"| G["返回 'code' �?命中 v-else-if=&quot;viewerMode === 'code'&quot; (正常)"]
    E -->|".txt / .log / .csv / .ini / 无后缀 / .mdown / .mkd"| H["返回 ViewerMode.TEXT ('text')"]
    H --> I["readText 成功填充 fileLines (574 �?<br/>loading = false, errorMessage = ''"]
    I --> J["Vue 渲染 Reader.js:877-968 模板条件�?]
    J --> K["v-if=&quot;!currentPath && !loading&quot; �?false<br/>v-else-if=&quot;viewerMode === 'code'&quot; �?false<br/>v-else-if=&quot;viewerMode === 'markdown'&quot; �?false<br/>(缺失 'text' 分支�?v-else 兜底!)"]
    K --> L["结果: <n-spin> 内部渲染 0 个可�?DOM 节点 �?右侧正文区域彻底空白"]
```

### 2.1 直接主因：`ViewerMode` 策略枚举�?`Reader.js` 模板分支非穷举（Non-Exhaustive Dispatch�?
1. **策略层定义了三种模式**�?   �?[ReaderViewerStrategy.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderViewerStrategy.js#L6-L10) 中，明确定义了三�?`ViewerMode`�?   ```js
   export const ViewerMode = Object.freeze({
       CODE: 'code',
       MARKDOWN: 'markdown',
       TEXT: 'text'
   });
   ```
   �?`ReaderStrategyFactory.resolveMode(filePath, isBinary)`（第 82-93 行）仅将 `.md` / `.markdown` 映射�?`'markdown'`，将 `CodeViewerStrategy.codeExts` 白名单（`.cs`, `.js`, `.json`, `.py` �?26 种代�?配置后缀）映射为 `'code'`�?*其余所有扩展名（包�?`.txt`、`.log`、`.csv`、`.ini`、`.conf`、`.env`、`.rst`、`.srt`、无扩展名文件如 `README`/`LICENSE`/`Dockerfile` 等）全部返回 `ViewerMode.TEXT`（`'text'`�?*�?
2. **全量模式触发�?`'text'`，而大文件流式模式掩盖了该缺陷**�?   - �?[Reader.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L559-L568) 中：
     - 当文�?**超过** `2MB` �?**超过** `5000` 行时，`resolveTier()` 返回 `ReaderTier.STREAMING`，进�?`loadStreamingWindow()`（[Reader.js:231](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L231)）并**强制锁定** `viewerMode.value = ViewerMode.CODE`。因此此前联调大部头小说（如超过 5000 行的 `.txt`）时并未暴露该问题！
     - 当文�?**不超�?* `2MB` �?**不超�?* `5000` 行时（如本次 `ch_03.txt` / `ch_09.txt` �?`126.6 KB`、`574 行`），`resolveTier()` 返回 `ReaderTier.FULL`，进�?[Reader.js:568](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L568)，将 `viewerMode.value` 赋值为 `ReaderStrategyFactory.resolveMode(...)` —�?�?**`'text'`**�?   - 随后 `fileSystemApi.readText(...)` 成功取回全文并拆分出 574 项存�?`fileLines.value`，`loading.value` 置为 `false`�?
3. **模板层完全缺�?`'text'` 分支�?`v-else` 兜底**�?   查看 [Reader.js:876-968](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L876-L968)�?   ```html
   <div v-if="!currentPath && !loading" ...>...</div>
   <div v-else-if="viewerMode === 'code'" ...>...</div>
   <div v-else-if="viewerMode === 'markdown'" ...>...</div>
   <!-- 既无 v-else-if="viewerMode === 'text'"，也�?v-else 兜底�?-->
   ```
   �?`viewerMode === 'text'` 时，三条分支全部求值为 `false`，Vue 仅在 `<n-spin>` 内部留下注释占位节点，导致右侧阅读区彻底为空�?
---

### 2.2 排查过程中同时发现的 5 项伴生缺�?
| 编号 | 缺陷位置 | 现象与根�?| 影响 |
| :--- | :--- | :--- | :--- |
| **DEF-01** | [Reader.js:150-166](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L150-L166) | `scrollToTargetLine()` 同样只写�?`if (viewerMode.value === ViewerMode.CODE)` �?`else if (viewerMode.value === ViewerMode.MARKDOWN)`�?*遗漏 `ViewerMode.TEXT`**�?| 即使仅在模板补上 `'text'`，行跳转、`?line=3` 定位与大纲跳转也会静默失效�?|
| **DEF-02** | [ReaderViewerStrategy.js:50-93](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderViewerStrategy.js#L50-L93)<br>vs<br>[FileReaderService.cs:149](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/FileReaderService.cs#L149) | 1）`ReaderStrategyFactory.getStrategies()` 定义了策略数组却未被 `resolveMode()` 调用（死代码）；<br>2）后端认�?`.md`/`.markdown`/`.mdown`/`.mkd` �?Markdown，但 `resolveMode()` 硬编码只�?`.md`/`.markdown`，导�?`.mdown`/`.mkd` 也落�?`'text'` 白屏�?br>3）`resolveMode` �?`isBinary=true` 时也返回 `ViewerMode.TEXT`，把二进制文件与合法纯文本混为一谈�?| 策略扩展不一致、二进制与纯文本语义混淆�?|
| **DEF-03** | [lexical-search-template.js:74](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/lexical-search-template.js#L74) | `knowledgeBaseResponse` 组装 `hits` 时写错字段：`source: hit.sourceKey`（文档相对路径），而非连接�?数据源标识�?| 截图中顶�?Tag 显示 `.claude/skills/novel-scraper/chapters/ch_03.txt`；迫�?`Reader.js:483` 每次额外请求 `sourcesApi.getAll()` 并逐源试探 `getMetadata()`；若 `sourceKey` �?`/` 开头还会被 [Reader.js:548](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L548) 误当 `effectiveSourcePath` 从而触发后�?`FileBrowserPath.IsWithin` 返回 **403 Forbidden**�?|
| **DEF-04** | [Reader.js:188-191](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L188-L191) | `handleSelectSibling()` 点击左侧同级文件（如 `ch_09.txt`）时只调�?`loadFile(...)`，未同步 `router.replace()` 更新 URL Query，也未重�?`currentSource`�?| 造成“界面显�?`ch_09.txt`、地址栏与 Tag 仍显�?`ch_03.txt`”的状态分裂；刷新页面会跳�?`ch_03.txt`�?|
| **DEF-05** | [Reader.js:61,531,947](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L935-L948) | `highlightQuery` �?URL 解析并存入状态后，行内容渲染仍直接输�?`{{ item.text }}`，未对命中关键词做内联高亮；同时 0 字节空文件也缺乏显式“文件内容为空”提示�?| 搜索跳转携带 `?highlight=...` 时仅有整行脉冲，无关键词标亮；空文件难以区分“真为空”与“渲染异常”�?|

---

### 2.3 质量门禁盲区：为什么现�?137 个前端单测与静态检查全绿却漏掉了该 Bug�?
我们对现有门禁脚本做了实测排查（执行 `node Business/ReferenceRAG.Business/wwwroot/check.mjs` �?`npm test`）：

1. **`check.mjs` 存在反引号模板解析盲�?*�?   [check.mjs:410](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/check.mjs#L410) 仅匹配单�?JSON 字符串模板（`/^component\.template = (".*");$/m`），输出 `Validated 61 JS modules and 14 executable Vue templates` —�?**`Reader.js`、`FileSearch.js` 等采用反引号多行模板的视图被 `check.mjs` 模板校验直接跳过**�?2. **`scripts/check-mobile.mjs` 只验编译语法，不验枚举穷举�?*�?   [check-mobile.mjs:28-49](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/scripts/check-mobile.mjs#L28-L49) 虽已支持反引号模板提取并编译全部 24 个视图模板，�?Vue 编译器只检查模板语法合法性，不会检�?`viewerMode === 'code' | 'markdown'` 是否覆盖�?`ViewerMode` 的全部枚举值，也不会要�?`v-if` 链必须包�?`v-else` 兜底�?3. **单元测试“只测了策略输出，未测视图消费”的契约断裂**�?   [reader-and-file-search.test.mjs:108-116](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/tests/reader-and-file-search.test.mjs#L108-L116) 显式断言�?`ReaderStrategyFactory.resolveMode('notes.txt', false) === ViewerMode.TEXT`，却**没有任何测试验证 `Reader.js` 模板或挂载渲染能消费 `ViewerMode.TEXT`**，导致“策略层正确返回 `'text'`”和“视图层拒绝渲染 `'text'`”在两个独立测试盲区下同时通过�?
---

## 3. 现有开源库调研与借鉴评估

针对“Web 端多格式文本/代码/Markdown 在线阅读�?+ 未知扩展名安全回退 + 枚举穷举防护”，调研了以下成熟开源库与工具链�?
| �?/ 工具 | 核心机制 | 解决/防范同类问题的方�?| 是否适合直接引入本项�?|
| :--- | :--- | :--- | :--- |
| **CodeMirror 6** (`@codemirror/view`, `@codemirror/state`) | 基于视口的增量虚拟化渲染，语言支持作为可�?Compartment 插件注入 | **“默认即纯文本”设�?*：未匹配到语言扩展时，不传任何 `lang-*` 扩展即天然以纯文本渲染，行号装订线、搜索高亮、自动折行（`EditorView.lineWrapping`）全部正常工作，不存在“缺分支变白屏”�?| **借鉴设计，暂不引�?*：本项目要求免构建原�?ESM 且受 G-M8 预算约束（`naive-ui` 408.3KB / 首屏 530.8KB / 800KB 上限），引入 CM6 多包增加打包与缓存体积；现有 `NVirtualList` 已具备完整虚拟滚动与流式锚点能力�?|
| **Shiki** / **highlight.js** | 语法高亮引擎 | 均内建强制回退语言标识：Shiki 提供 `lang: 'text'`（别�?`'txt'`、`'plain'`）；highlight.js 提供 `plaintext`（别�?`'text'`、`'txt'`），遇到未注册扩展名统一落入纯文本渲染器�?| **借鉴其“统一基线渲染�?+ 按需增强”模�?*；Naive UI `NCode` 内部即基�?`highlight.js` 接口设计，但用于普通长文本时仍需配合虚拟滚动，不能替�?`NVirtualList`�?|
| **Monaco Editor** | VS Code 同源 Web 编辑�?| 对未知类型或超大文件自动切换 `language: 'plaintext'` 并关�?`minimap` / `folding` / `hover` 等重型特性�?| **不建议引�?*：Worker 依赖重、体积远�?G-M8 性能预算，在零构建原�?ESM 环境下维护成本过高�?|
| **vue-virtual-scroller** (`RecycleScroller`) | 通用虚拟列表组件 | 与内容格式彻底解耦，所有按行文本（代码、日志、小�?`.txt`）统一走行数组虚拟滚动渲染�?| **思路与当�?`NVirtualList` 完全一�?*，无需重复引入�?|
| **TypeScript `never` 穷举检�?/ `@vue/compiler-dom` AST** | 静态类型或模板指令 AST 校验 | 对受限联合类�?枚举在分支末端做 `assertNever`；或在构�?门禁期用编译�?AST 检�?`v-if` / `v-else-if` / `v-else` 对枚举值域的全覆盖�?| **强烈建议借鉴落地�?Node 门禁**：项目已本地托管 `vendor/vue.js`（Vue 3.5.32，内置编译器 `compile` �?AST 解析能力），零新增第三方依赖即可构建同类穷举门禁�?|

---

## 4. 业界主流方案对比与工程实践参�?
对比 **VS Code Web**�?*GitHub Blob Viewer**�?*Sourcegraph (CodeMirror 6)** �?**ReferenceRAG 当前实现**�?
| 维度 | VS Code Web / Monaco | GitHub Blob Viewer | Sourcegraph | ReferenceRAG 当前状态与改进方向 |
| :--- | :--- | :--- | :--- | :--- |
| **未知格式 / 纯文本兜底策�?* | 扩展名未命中语言服务时，统一退�?`plaintext` 文本编辑器模型，保留行号、查找、折行全部基础能力 | 以“纯文本行渲染”为所有文本类文件统一基座；代码高亮与 Markdown 富文本均为可选增强层，大文件/异常文件直接退回纯文本并展�?Banner | 迁移�?CodeMirror 6，默认空语言扩展即渲染带行号纯文本；遇到二进制或超大文件显式提示不可预览/提供下载 | **现状**：`code` �?`markdown` 为平级独占分支，`.txt` 被分流到未实现的 `'text'` 分支直接空白�?br>**改进**：以“带行号虚拟滚动文本基座”作�?`code` �?`text` 的统一基线，并�?`v-else` 兜底任何未知状态�?|
| **状态与视图分支穷举保证** | TypeScript 严格模式 + `switch` 穷举检查（`never`�?| React/TS 组件基于严格联合类型渲染，并�?Storybook/Playwright 覆盖�?MIME 类型快照 | TypeScript 联合类型 + 视图单测矩阵 | **现状**：无 TypeScript 编译期检查，�?`check.mjs` 跳过反引号模板�?br>**改进**：在 `check.mjs` + 单元测试中建�?**“枚举值域 �?模板分支 / 控制器分支”AST 静态门�?+ Vue SSR/挂载渲染测试**�?|
| **大文件与长行排版** | 阈值关闭折�?分词，保留行号对�?| 行数组分段水�?+ 超过阈值提示纯文本 | 视口按需虚拟�?+ 行长度截�?| **现状**：已有完善的流式窗口（`ReaderWindowStrategy`）、双向续读（`ContinuationPolicy`）、`TextLayoutStrategy`（但 `Reader.js` 未直接复�?`TextLayoutStrategy.js`）�?|
| **URL 锚点与文件切换同�?* | 切换文件同步更新激�?Tab/URI，支�?`#L42` | 切换文件导航更新浏览�?URL，支�?`#L42-L55` | Query/Hash 双向同步 | **现状**：点击同级文件不更新 URL；搜索回传的 `source` 被污染为 `hit.sourceKey`�?|

### 核心架构启示

业界成熟的在线文�?代码阅读器在设计视图路由时，普遍遵循 **“基线可渲染原则（Baseline Renderability）�?* �?**“增强分层原则（Progressive Enhancement）�?*，而非并列脆弱的多选一分支�?
- **纯文本按行阅读（含行号、虚拟滚动、换行控制、行跳转、关键词标亮）是所有非二进制文本文件的共同基线**（涵�?`.txt`、`.log`、`.csv`、`.cs`、`.js`、无后缀文件及大文件流式模式）；
- **Markdown 富文本视�?* 只是�?`.md/.markdown/.mdown/.mkd` 且全量模式下额外提供的“可切换增强视图”，即使解析失败也应平滑降级回基线行视图�?- **二进�?/ 空文�?/ 未知模式** 必须有显�?UI 反馈（Banner / `n-empty` / 下载引导），**绝对不允许出现“无错误提示也无正文”的静默空白状�?*�?
---

## 5. 当前系统可复用基础设施与第三方库盘�?
经逐文件检索确认，系统内部已有高度完备的基础设施�?*无需引入任何新的第三�?npm �?NuGet 包即可完成彻底修复与门禁升级**�?
| 基础设施 / 本地�?| 位置 | 当前能力与现�?| 本次复用方式 |
| :--- | :--- | :--- | :--- |
| **`NVirtualList` / `NEmpty` / `NAlert` / `useThemeVars`** | `Business/ReferenceRAG.Business/wwwroot/vendor/naive-ui.js` (v2.44.1) | 已在 `Reader.js` 中使用，支持 `:item-resizable="true"`、自适应暗黑主题变量与空状�?告警组件 | 直接复用�?`code` �?`text` 的统一基线虚拟滚动列表，以及空文件 / 未知模式 / 二进制兜�?UI |
| **`TextLayoutStrategy.js`** | `Business/ReferenceRAG.Business/wwwroot/app/services/reader/TextLayoutStrategy.js` | 已实�?`resolveLineStyle`、`resolveGutterStyle`、`resolveRowStyle`，当前仅 `FileSearch.js` 复用，`Reader.js` 内联重复手写了一套样�?| �?`Reader.js` 直接复用 `TextLayoutStrategy`，消除两处折行样式漂�?|
| **`ReaderViewerStrategy.js`** | `Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderViewerStrategy.js` | 已定�?`ViewerMode`、`ReaderTier`、`ReaderStrategyFactory`、`MarkdownViewerStrategy`、`CodeViewerStrategy`、`PlainTextViewerStrategy` | 收敛死代�?`getStrategies()`，对�?Markdown 扩展名，分离 `BINARY` 状态，�?`TEXT`/`CODE` 映射到统一行渲染能力契�?|
| **`ReaderWindowStrategy` / `VirtualListAdapter` / `ReaderViewportSentinel` / `ReaderStateMachine` / `ContinuationPolicy` / `PrefetchPolicy`** | `Business/ReferenceRAG.Business/wwwroot/app/services/reader/` | 完整的流式滑动窗口、视口锚定、并�?generation 守卫与预取基础设施 | 100% 复用，无需改动 |
| **`vue.js` (`compile` / `baseParse` / `createSSRApp`)** | `Business/ReferenceRAG.Business/wwwroot/vendor/vue.js` (v3.5.32) | 已在 `check.mjs` 中通过 `import { compile } from './vendor/vue.js'` 使用 | 直接用于升级 `check.mjs`（支持反引号模板 + 枚举-模板指令覆盖校验）及编写无浏览器 Vue 渲染测试 |
| **`extractTemplates`（双风格模板提取器）** | `scripts/check-mobile.mjs:28-49` | 已完美解决“单�?JSON 双引号模�?+ 多行反引号模板”提取问�?| 将同类提取逻辑抽离/复用�?`check.mjs`，彻底消�?`check.mjs` 跳过 `Reader.js` 的盲�?|
| **`FileReaderService.cs` & `FileSystemController.cs`** | `Infrastructure/.../FileReaderService.cs`、`Host/.../FileSystemController.cs` | `GetMetadataAsync` �?`ReadLineRangeAsync` 工作正常，支�?`.md`/`.markdown`/`.mdown`/`.mkd` 识别及二进制 NUL 字节检�?| 前端与后�?Markdown 后缀名清单对齐；后端 `read-text` / `read-range` / `metadata` 无需大改 |

---

## 6. 具体技术解决方�?
### 6.1 方案总览：基线行渲染统一 + 显式兜底 + 策略单源�?
```mermaid
flowchart LR
    Resolve["ReaderStrategyFactory.resolveMode(path, isBinary)"] --> Binary{"isBinary?"}
    Binary -->|是| ModeBin["ViewerMode.BINARY<br/>(渲染二进制提�?+ 下载按钮)"]
    Binary -->|否| Strategies["遍历 getStrategies():<br/>Markdown �?Code �?PlainText"]
    Strategies -->|".md/.markdown/.mdown/.mkd"| ModeMd["ViewerMode.MARKDOWN<br/>(渲染 HTML，可切回源码行视�?"]
    Strategies -->|"代码后缀"| ModeCode["ViewerMode.CODE"]
    Strategies -->|".txt/.log/其余所有文�?| ModeText["ViewerMode.TEXT"]
    ModeCode --> LineView["共享基线: NVirtualList 行阅读视�?br/>(行号装订�?+ 折行 + 跳转 + 高亮)"]
    ModeText --> LineView
    Fallback["任何未预�?viewerMode �?] --> SafeElse["v-else 显式告警 + 降级提示<br/>(杜绝静默空白)"]
```

### 6.2 详细改造清�?
#### 改造一：`Reader.js` 视图分支统一与防御�?`v-else` 兜底（消除空白根因）

1. **统一 `CODE` �?`TEXT` 的虚拟行渲染视口**（[Reader.js:883](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L883)）：
   - �?`v-else-if="viewerMode === 'code'"` 扩展为：
     ```html
     v-else-if="viewerMode === 'code' || viewerMode === 'text'"
     ```
     并在样式上按模式区分字体族（`code` 使用等宽 `'Cascadia Code', Consolas, Monaco, monospace`，`text` 可沿用系统阅读字体或保留等宽可选），两者共�?`NVirtualList`、行号装订线、`wrapLines` 折行（复�?`TextLayoutStrategy.js`）、`targetLine` 脉冲高亮以及流式滑动窗口�?   - **当文件实际为空（0 字节 / `fileLines.length === 0` 且非加载中）�?*，在视口内部给出明确提示（如 `n-empty`：“该文件暂无内容�? 字节）”），避免把“真为空文件”误认为“页面故障”�?2. **补充 `ViewerMode.BINARY` 与终�?`v-else` 防御兜底**�?   - 增加 `v-else-if="viewerMode === 'binary'"` 分支，展示“当前为二进制文件，不支持纯文本在线阅读”并提供「下载文件」快捷操作按钮�?   - 在条件链末尾强制保留 **`v-else`** 兜底卡片（显示当前异�?`viewerMode` 值与下载/反馈入口），确保状态机或策略层在任何未来迭代中新增模式时，视图�?*永远不会静默空白**�?3. **同步修复 `scrollToTargetLine()`**（[Reader.js:150](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L150)）：
   ```js
   if (viewerMode.value === ViewerMode.CODE || viewerMode.value === ViewerMode.TEXT) {
       // 统一通过 viewerAdapter.scrollToIndex(...) 定位目标�?   } else if (viewerMode.value === ViewerMode.MARKDOWN) {
       ...
   }
   ```
   确保打开 `.txt` 文件携带 `?line=3` 或点击顶部「跳转行」能精确定位并脉冲高亮第 3 行�?
#### 改造二：`ReaderViewerStrategy.js` 策略单源化与前后端契约对�?
1. �?`ReaderStrategyFactory.resolveMode(filePath, isBinary)` 真正通过 `getStrategies()` 分派，消灭死代码�?   - 新增 `ViewerMode.BINARY = 'binary'`，当 `isBinary === true` 时返�?`ViewerMode.BINARY`（不再误返回 `ViewerMode.TEXT`）�?   - �?`MarkdownViewerStrategy.canHandle` 扩展名更新为 `new Set(['.md', '.markdown', '.mdown', '.mkd'])`，与后端 `FileReaderService.cs:149` 保持 100% 一致�?   - �?`PlainTextViewerStrategy` 作为非二进制文本的终极兜底策略（`canHandle` 返回 `!isBinary`），保障任何无扩展名文件（`Makefile`、`LICENSE`）或罕见文本格式（`.txt`、`.log`、`.ini`、`.srt`）均可稳定命�?`ViewerMode.TEXT`�?
#### 改造三：`lexical-search-template.js` �?`Reader.js` 路由/数据源语义修�?
1. **修复知识库检索结果的 `source` 字段污染**（[lexical-search-template.js:74](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/lexical-search-template.js#L74)）：
   - �?`source: hit.sourceKey` 修正�?`source: hit.connectorName || hit.connectorId || hit.source || ''`（仅传递数据源/连接器名称，绝不把文档相对路�?`sourceKey` 写入 `source` 参数）�?2. **修复同级文件切换时的 URL 状态脱�?*（[Reader.js:188-191](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js#L188-L191)）：
   - 点击左侧「同级文件」时，通过 `router.replace({ name: 'Reader', query: { source: currentSource.value || undefined, path: file.path, line: '1' } })` 更新路由，使地址�?URL、顶部文件名、浏览器刷新恢复三者保持一致�?3. **补齐 `highlightQuery` 关键词内联高�?*（可选增强，闭环搜索跳转体验）：
   - 在行渲染中使用安全分词切片函数（纯文本数组切�?+ `<mark>`，严�?`v-html` �?XSS）高�?`highlightQuery`，直接利用已存在�?URL 与状态中�?`highlight` 参数�?
---

## 7. 问题本质分析与同类门�?/ 防回归测试体�?
### 7.1 问题本质抽象

从软件工程本质看，这次线上故障不是简单的“少写了一�?`txt` 判断”，而是以下 **三类系统性工程隐�?* 叠加的结果：

1. **非穷举分发（Non-Exhaustive Variant Dispatch�?*：枚�?策略定义�?$N$ 个值（`code`、`markdown`、`text`），但消费者（模板 `v-if`、行定位 `scrollToTargetLine`）只实现�?$N-1$ 个分支且缺少默认兜底（`v-else`）。在�?TypeScript 编译器静态检查的�?JS + Vue 模板体系中，该问题在编译期与静态门禁期完全不可见�?2. **静态门禁工具的“解析器漂移�?*：项目已�?`check.mjs` 做前端质量守卫，但因历史演进只识别双引号单行字符串模板，导致采用反引号模板的新页面（`Reader.js`、`FileSearch.js`）事实上脱离了主门禁覆盖�?3. **单元契约测试的“生产�?消费者脱节�?*：测试仅断言 `resolveMode('notes.txt') === 'text'`（生产者行为），未验证 `Reader.js` �?`'text'` 的渲染结果（消费者行为），形成了“各自测通、集成断裂”的假绿�?
---

### 7.2 同类问题自动化门禁设计（Quality Gates�?
为从根本上杜绝同类“策略枚举漏�?/ 反引号视图脱�?/ 静默空白”问题再次流入正式环境，建议落地以下 **4 道自动化门禁**�?
#### 门禁 G-R1：消�?`check.mjs` 模板提取盲区（全量模板纳管）
- **目标**：让 `node Business/ReferenceRAG.Business/wwwroot/check.mjs` 100% 覆盖全部前端组件（无论双引号 JSON 还是反引号多行模板）�?- **实现策略**：复�?`scripts/check-mobile.mjs` 中的 `extractTemplates(source)`，统一替换 `check.mjs:410` 的单行正则匹配；同时�?`check.mjs` 末尾增加覆盖率断言（提取编译的模板数必须包�?`app/views/Reader.js`、`app/views/FileSearch.js` 等所有含 `component.template =` 的文件，防止正则再次静默漏扫）�?
#### 门禁 G-R2：枚举值域 �?模板分支 / 逻辑开关“穷举性静态门禁”（核心同类门禁�?- **目标**：静态检测所有“枚举常量驱动模�?`v-if` / `v-else-if` 渲染”的组件是否存在遗漏分支或缺�?`v-else` 兜底�?- **实现策略**（直接基�?`vendor/vue.js` 内置编译器或模板 AST 扫描，添加到 `check.mjs` �?`reader-and-file-search.test.mjs`）：
  1. **动态导�?`ViewerMode`**，获取其全部枚举值集�?`Object.values(ViewerMode)`（如 `['code', 'markdown', 'text', 'binary']`）�?  2. **解析 `Reader.js` 模板中的条件�?*：提取所有引�?`viewerMode` �?`v-if` / `v-else-if` 相等性分支，检查：
     - `ViewerMode` �?*每一个枚举�?*都必须出现在模板的可达渲染分支中（允许合并条件如 `viewerMode === 'code' || viewerMode === 'text'`）；
     - 同一条件链末�?*必须存在 `v-else` 防御性兜底节�?*�?  3. **推广到同类模�?*：对工程内同类策�?状态机枚举（如 `Search.js` / `JobCenter` / `KnowledgeBases.js` 中按枚举切视图的 `v-if` 链）建立统一声明式校验表 `EXHAUSTIVE_TEMPLATE_ENUMS`：只要源码或模板使用了对应枚举变量切换主视图，就强制校验“枚举全覆盖 + `v-else` 存在”�?  4. **JS 控制流同步校�?*：断言 `Reader.js` �?`scrollToTargetLine` 必须同时覆盖 `ViewerMode.CODE` �?`ViewerMode.TEXT`�?
#### 门禁 G-R3：前后端扩展名与路由契约一致性门禁（Contract Alignment�?- **目标**：消除“后端判为某类型、前端却分流到另一分支”或“搜索结果把路径当源名传给阅读器”的跨端契约漂移�?- **实现策略**（写�?`tests/ReferenceRAG.Host.Tests/FrontendViewIntegrityTests.cs` 或独立契约测试）�?  1. 读取 `FileReaderService.cs` �?Markdown 后缀列表�?`ReaderViewerStrategy.js` �?`MarkdownViewerStrategy`，断言前端识别�?Markdown 后缀集合覆盖后端全集（`.md`、`.markdown`、`.mdown`、`.mkd`）�?  2. 在前端单测中针对 `lexical-search-template.js` �?`knowledgeBaseResponse` 增加断言：`chunk.source` 不得等于 `hit.sourceKey`（不得把文件路径冒充数据源名）�?
#### 门禁 G-R4：Vue 运行时模板渲染防空白门禁（无浏览�?SSR + Playwright E2E�?- **目标**：真正执行视图模板渲染，确保给定典型文件输入�?DOM 产出的正文内容非空，彻底消除“逻辑测通、模板渲染为空”的假绿�?- **两层回归测试设计**�?  1. **轻量�?Node 运行时渲染测�?*（加�?`reader-and-file-search.test.mjs`，零外部依赖，耗时 < 50ms）：
     使用本地 `vendor/vue.js` 提供�?`compile` + `h` + `createSSRApp` / 运行时渲染函数（或构造极简组件挂载桩），分别注入如下输入矩阵执�?`Reader.js` 模板编译渲染�?     | 用例 | 输入文件特征 | 预期 `resolveTier` | 预期 `resolveMode` | 渲染产物必须包含�?DOM 特征 |
     | :--- | :--- | :--- | :--- | :--- |
     | **TC-01** | `ch_03.txt`�?26KB, 574�? 非二进制�?| `FULL` | `text` | 虚拟列表容器存在，渲染出正文行及行号，非�?|
     | **TC-02** | `app.log` / `Dockerfile` / `.env`（无后缀或非常规纯文本） | `FULL` | `text` | 虚拟列表容器存在，渲染出正文行，非空 |
     | **TC-03** | `README.md` / `note.mkd` | `FULL` | `markdown` | `.markdown-preview-content` 渲染�?HTML |
     | **TC-04** | `Program.cs` / `index.js` | `FULL` | `code` | 虚拟列表容器存在，渲染出代码行及行号 |
     | **TC-05** | `big_novel.txt`�?5000�?�?>2MB�?| `STREAMING` | `code` | 流式窗口工具�?+ 虚拟列表容器 |
     | **TC-06** | `empty.txt`�? 字节�?| `FULL` | `text` | 显式空文件提示，禁止无提示纯黑空�?|
     | **TC-07** | `image.bin`（`isBinary=true`�?| `FULL` | `binary` | 二进制提示及下载引导，禁止纯黑空�?|
     | **TC-08** | 注入非法 `viewerMode = 'unknown_future_mode'` | �?| �?| 命中 `v-else` 防御兜底提示，禁止空�?|
  2. **真实浏览�?E2E 回归（Playwright，复�?`wwwroot/tests/e2e-mobile.mjs` 已有 `playwright-core` 基础设施�?*�?     打开 `/reader?path=.../ch_03.txt&line=3`，断言页面�?`console.error`，且右侧 `.v-vl` 容器 `boundingBox().height > 100`、文本内容包含第 3 行内容且目标行高亮激活�?
---

## 8. 实施落地与验收记�?
### 8.1 已完成代码与门禁变更
1. [ReaderViewerStrategy.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderViewerStrategy.js)：新�?`ViewerMode.BINARY` �?`BinaryViewerStrategy`；对齐后�?Markdown 后缀（`.md` / `.markdown` / `.mdown` / `.mkd`）；`resolveMode()` 改用 `getStrategies()` 单源分派并新�?`isLineBasedMode()`�?2. [TextLayoutStrategy.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/TextLayoutStrategy.js)：新增纯文本安全的关键词高亮分段�?`splitHighlightSegments()`（无 `v-html`，防 XSS）�?3. [Reader.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js)�?   - 模板统一 `viewerMode === 'code' || viewerMode === 'text'` 虚拟行阅读视口，补充 `viewerMode === 'binary'`�? 字节空文件显式提示与 `v-else` 防御性兜底；
   - `scrollToTargetLine()` 通过 `ReaderStrategyFactory.isLineBasedMode()` 覆盖 `CODE` �?`TEXT`�?   - `loadFile()` 先判 `meta?.isBinary` 避免冗余 `read-text` 400 错误，并清洗 `source === path` 的污染值；
   - `handleSelectSibling()` 通过 `router.replace()` 同步浏览�?URL�?   - 接入 `useBreakpoints()`（移动端默认收起目录并提供「展开/收起目录」按钮）及修复垂�?Flex 高度链（`min-height: 0; overflow: hidden`）�?4. [lexical-search-template.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/lexical-search-template.js)：修�?`hits` 映射 `source: hit.connectorName || hit.connectorId || hit.source || ''`，不再将 `hit.sourceKey` 写入 `source`�?5. [check.mjs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/check.mjs)、[reader-and-file-search.test.mjs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/tests/reader-and-file-search.test.mjs) �?[FrontendViewIntegrityTests.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/tests/ReferenceRAG.Host.Tests/FrontendViewIntegrityTests.cs)：落�?G-R1（反引号模板全覆盖，校验模板数从 14 提升�?25）、G-R2（`ViewerMode` 枚举↔Vue AST 分支穷举�?`v-else` 门禁）、G-R3（前后端扩展名与路由契约门禁）与 G-R4（Vue 运行时渲染测试矩阵）�?
### 8.2 本地门禁�?Dev 环境浏览器验收实�?- **前端静态门�?*：`node Business/ReferenceRAG.Business/wwwroot/check.mjs` 通过�?1 模块�?5 �?Vue 模板全量通过）�?- **前端单元测试**：`npm --prefix Business/ReferenceRAG.Business/wwwroot test` 140/140 全部通过（含 G-R2 / G-R3 / G-R4 新增用例）�?- **移动端与性能门禁**：`node scripts/check-mobile.mjs`�?5 模板通过）与 `node scripts/check-perf.mjs --static-only` 全部通过�?- **Linux Dev 快速部�?*：通过 `scripts/deploy-linux.ps1 -FrontendOnly` 同步�?Dev 容器（`http://<DEV_HOST>:5124/`）�?- **真实浏览器（Edge Headless / Playwright）Dev 验收**�?  - `.txt` 全量模式（`ch_03.txt` 574 行）：`.v-vl`�?66×730）正常渲染文本行、行号、第 3 行高亮与关键�?`<mark>` 标亮；跳转行定位与自动换行开关切换正常；
  - 同级文件切换（点�?`ch_09.txt`）：正文切换且地址�?URL 同步更新�?  - 0 字节空文件（`test.txt`）与二进制文件（`ocr_test_sample.png`）均展示明确提示�?  - Markdown（`越女�?md`）、搜索原位跳转（`射雕英雄�?md`，URL `source=""` 未再被路径污染）、知识库管理、数据源管理、模型管�?PaddleOCR 标签页均加载正常�?  - 移动�?375×667 视口：`scrollWidth=375/375` 无横向溢出，`.v-vl` 高度 375px（虚拟化正常）�?  - 注：IDE 内置 `webview_browser` 面板在本次执行时尚未�?IDE 中打开连接（`no active webview browser windows connected to Language Server`），故由本机 Edge Headless Playwright 完成真实浏览器全链路验收�?