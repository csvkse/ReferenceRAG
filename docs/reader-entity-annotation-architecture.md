# 阅读器实体标注（NER Annotation）原理与实现

本文档说明 ReferenceRAG 阅读器（`/reader`）中「实体标注」功能的端到端工作原理，涵盖后端实体获取、前端 Trie 前缀树匹配、多视图渲染集成以及开关持久化。

---

## 1. 整体数据流

```mermaid
flowchart LR
    A["用户开启「实体标注」或切换文档"] --> B["前端调用 GET /api/graph/document-entities"]
    B --> C{"知识图谱是否已有该文档实体?"}
    C -- 是 --> D["从 IGraphStore 读取 person/location/org/term 节点"]
    C -- 否 --> E["读取本地文件前 512KB，运行 EntityNerExtractor 实时抽取"]
    D --> F["返回 DocumentEntityDto 列表"]
    E --> F
    F --> G["前端构建 EntityTrieMatcher 前缀树"]
    G --> H{"当前阅读视图模式"}
    H -- "纯文本/代码 (滚动或翻页)" --> I["getLineSegments + splitSegmentsWithEntities 切分片段 + Popover 卡片"]
    H -- "Markdown (滚动或翻页)" --> J["displayMarkdownHtml 遍历 DOM 文本节点注入 .reader-ner-entity"]
```

---

## 2. 后端：双轨实体获取（图谱优先 + 实时 NER 兜底）

入口位于 `Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs` 的 `GetDocumentEntities`（`GET /api/graph/document-entities?path=...&kbId=...&limit=80`）：

1. **知识图谱优先查询**：
   - 将 `path` 归一化为图谱节点 ID（统一斜杠并去除前导 `/`），向目标 `IGraphStore`（指定 `kbId` 时通过 `_kbStorageManager.AcquireLeaseAsync` 获取对应知识库存储，否则使用默认 `_graphStore`）发起 `GetNeighborsAsync(normalizedNodeId, depth: 1)`。
   - 筛选节点类型为 `person`、`location`、`org`、`term` 的邻居节点，封装为 `DocumentEntityDto(Name, Type, Frequency, Description)`。
2. **实时 Jieba NER 兜底**：
   - 若图谱中尚无该文档的实体（`entities.Count == 0`），且 `System.IO.File.Exists(path)` 为真：
   - 对 ≤ 512 KB 的文件全量读取，对 > 512 KB 的文件读取前 512 KB 样本（通过 `TextEncodingAdapter` 自动检测编码）。
   - 调用 `EntityNerExtractor.Extract(sampleText, maxEntities: limit, minFrequency: 2)` 抽取高频实体（默认要求文档内出现频次 ≥ 2）。
3. **返回结果**：
   - 按 `limit`（范围 `1..200`，默认 `80`）截断后返回 `{ path, count, entities }`。

---

## 3. 前端：Trie 前缀树线性匹配引擎

核心实现位于 `Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderSearchEngine.js`：

1. **实体类型与色彩映射（`EntityTypeLabels` / `resolveEntityMeta`）**：
   - `PERSON`（人名）：绿色 `#18a058`
   - `LOCATION`（地名）：蓝色 `#2080f0`
   - `ORG`（机构/门派）：橙色 `#f0a020`
   - `TERM`（术语/概念，默认兜底）：紫色 `#8a2be2`
2. **Trie 前缀树构建（`EntityTrieMatcher`）**：
   - `knownEntities` 更新时，通过 `computed` 构造 `EntityTrieMatcher` 实例。
   - 过滤长度小于 2 的实体名，将所有实体逐字符插入前缀树 `this.root`，并在终止节点挂载 `$entity`。
   - 将单行文本中数百个实体的多模式匹配复杂度从 $O(N \times E)$ 降至 $O(N)$。
3. **最长匹配优先扫描（`matchAll(str)`）**：
   - 单次线性遍历文本，遇到匹配字符时向下游走并记录最后一个 `$entity` 命中位置 `bestEnd`（实现最长匹配优先，例如优先匹配完整人名/机构名而非前缀短词）。
   - 命中后直接将游标跳转至 `bestEnd`，保证输出区间互不重叠。
4. **关键字高亮融合（`splitSegmentsWithEntities`）**：
   - 在纯文本/代码视图中，同时处理「页内搜索关键字」与「实体区间」，优先保留搜索关键字 `<mark>`，再切分实体与普通文本片段。

---

## 4. 阅读器多模式渲染与交互

在 `Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js` 中，实体标注覆盖以下全部视图组合：

1. **纯文本 / 代码模式（滚动模式 & 翻页模式）**：
   - 调用 `getLineSegments(item.text)` 将每行文本拆分为片段数组：
     - 关键字命中：渲染为 `<mark>`；
     - 实体命中：渲染为虚线下划线 + 浅色背景高亮，并包裹 `<n-popover trigger="hover">`，悬停时展示实体类型标签、名称、描述，以及「页内定位」（联动页内查找）和「图谱查看」（跳转 `/graph?q=...`）按钮；
     - 普通文本：渲染为 `<span>`。
   - 翻页模式通过 `v-memo="[item.line === selectedLine, item.text, nerEnabled, knownEntities.length, highlightQuery, isRegexHighlight]"` 保证翻页时仅重渲染发生变化的节点。
2. **Markdown 模式（滚动模式 & 翻页模式）**：
   - 通过 `displayMarkdownHtml` 计算属性对 `renderedHtml` 进行后处理：
   - 使用 `document.createTreeWalker(..., NodeFilter.SHOW_TEXT)` 遍历文本节点，跳过 `<code>`、`<pre>`、`<mark>`、`<a>` 及已标注的 `.reader-ner-entity` 节点；
   - 对每个文本节点执行 `entityTrieMatcher.value.matchAll(text)`，将命中区间包裹为 `<span class="reader-ner-entity" data-entity-name="...">`；
   - 在 `handlePagedClick` 与 `handleMarkdownClick` 中拦截 `.reader-ner-entity` 点击事件，触发 `searchEntityInDocument(entityName)` 进行页内定位。
3. **开关持久化与竞态防护**：
   - `nerEnabled` 状态通过 `LayoutPreferenceKey.READER_NER_ENABLED`（`localStorage`）持久化；
   - `loadDocumentEntities` 使用递增令牌 `nerGeneration` 与 `targetPath` 双重校验，防止快速切换文档时旧请求覆盖新文档实体列表。

---

## 5. 已知边界

- 实时 NER 兜底仅抽取文件前 512 KB 内容且要求出现频次 ≥ 2，长篇小说后半段首次出现的新专有名词若未进入知识图谱，需待图谱索引构建后才能识别。
- `EntityTrieMatcher` 忽略单字实体（`name.length < 2`），以避免单字误匹配造成页面过度高亮。
