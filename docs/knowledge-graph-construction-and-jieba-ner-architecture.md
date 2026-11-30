# 知识图谱构建规则、结巴 NER 机制与演进方案

本文整理 ReferenceRAG 当前知识图谱（Knowledge Graph）的构建规则、后端实现链路、应用场景、`jieba.NET` 词性标注原理，以及后续替换/升级方案。

---

## 1. 知识图谱的构建规则与实现

知识图谱在独立知识库重建（`POST /api/graph/rebuild`）及增量索引期间以**纯 CPU 离线管道**构建，最终写入各物理知识库专属的 `graph_nodes` 与 `graph_edges` 表。

核心实现位于：
- [GraphController.cs](../../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs)
- [GraphIndexingService.cs](../../Business/ReferenceRAG.Business/Features/Graph/Services/GraphIndexingService.cs)
- [EntityNerExtractor.cs](../../Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs)

图谱按**三层结构**抽取节点与边：

### 1.1 文档与章节结构层
- **文档节点 (`document`)**：为每个已解析文件创建节点，ID 为标准化路径或 `SourceKey`。
- **文本抽取**：通过 `DocumentExtractorRouter` 统一抽取多种格式文本（`.md`、`.txt`、`.epub`、`.docx` 等）。
- **章节标题节点 (`heading`)**：
  - Markdown 文件使用标题解析器提取 `#` 标题；
  - 非 Markdown 纯文本或无 `#` 标题的书籍回退至 `NovelChapterTocStrategy`（中文小说章节正则，如 `第X章`、`第X回` 等）；
  - 每篇文档最多提取 `300` 个标题节点，并建立 `document -> heading` 的 `has_heading` 边。

### 1.2 显式引用层（`WikiLinkExtractor`）
- 扫描文档中的 `[[wiki-link]]` 双向链接与 `#tag` 标签：
  - 生成 `tag` 节点（`#{target}`）及引用边；
  - 链接指向库内文档或锚点时关联目标节点；无法匹配库内路径时生成 `external`（外链）节点。

### 1.3 NER 命名实体与段落共现层（`EntityNerExtractor`）
- **自然段切片**：按 `\n` 切分自然段（忽略长度 `< 4` 的行，单段超过 `4000` 字符时截断扫描），既控制单次分词内存，又天然形成共现窗口。
- **动态频次门槛**：
  - 文本长度 `< 800` 字：门槛 `1` 次；
  - 文本长度 `800 ~ 10000` 字：门槛 `2` 次（默认）；
  - 文本长度 `> 10000` 字：门槛 `Math.Max(3, minFrequency)`，过滤长篇小说/文档中的偶发误识别。
- **实体上限与落库**：
  - 按频次降序取前 `maxEntities`（默认 `60`/`80`）个高频实体；
  - 同一词若被标注为多种词性，保留频次最高的类型；
  - 生成 `entity:{type}:{name}` 节点、文档到实体的 `mentions` 边，以及同段落内实体两两之间的 `co_occurs` 共现边（附带共现次数权重）。

---

## 2. 知识图谱的作用

1. **图谱可视化与多跳遍历（`/graph`）**：支持按人名、地名、门派/机构、术语或文档节点做 `1~N` 跳邻居关系遍历，直观呈现跨文档的人物关系网与共现强度。
2. **RAG 检索与问答上下文辅助**：节点关联的 `ChunkIds` 与实体/标题关系可为语义与词法检索提供结构化线索。
3. **阅读器实词标注联动（[Reader.js](../../Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js)）**：阅读器加载图谱实体构建前缀树（Trie）匹配器，在阅读文本时自动高亮人名/地名/机构/术语，点击即可页内定位或跳转图谱查看关联关系。

---

## 3. 与结巴分词器（`jieba.NET`）的关系及词性判断原理

### 3.1 词性映射规则
[EntityNerExtractor.cs](../../Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs) 直接使用 `JiebaNet.Segmenter.PosSeg.PosSegmenter.Cut(slice)` 返回的 `(Word, Flag)`，并仅保留以下 4 类专名标签：

| 结巴词性标签 (`Flag`) | 映射实体类型 (`Type`) | 含义 |
| :--- | :--- | :--- |
| `nr` / `nrfg` / `nrt` | `person` | 人名（含音译人名、复姓/特定人名） |
| `ns` | `location` | 地名 |
| `nt` | `org` | 机构、团体、门派 |
| `nz` | `term` | 其他专名 |

补充规则：
- 英文技术术语通过正则 `\b(?:[A-Z][a-z0-9]+){2,}\b`（`PascalCase`）提取为 `term`（如 `ReferenceRAG`、`OnnxRuntime`）。
- 长度限制 `2 ~ 12` 字符，且经过 `StopEntities` 停用词表过滤（剔除 `姑娘`、`少爷`、`长老`、`江湖`、`系统`、`方法` 等高频泛词）。

### 3.2 结巴底层如何判断词性？
`PosSegmenter` 采用**「静态词典查表 + 词频 DAG 分词 + HMM（隐马尔可夫模型）+ Viterbi 解码」**，不依赖深度语义理解：

1. **已知词（词典查表 + 转移概率）**：
   - 结巴内置静态词典记录了常见词的词频及默认词性（如 `北京 -> ns`、`清华大学 -> nt`）。
   - 分词阶段构建 DAG（有向无环图）求最大概率路径，词性阶段结合前后词性的转移概率用 Viterbi 解码选出最优标签序列。
2. **未登录词（HMM 字级隐状态预测）**：
   - 对于词典中未收录的新词（如小说人名 `谢烟客`、`丁珰`），以单个汉字为观测值，利用内置的字级复合隐状态（词位 `B/M/E/S` × 词性）跑 Viterbi 算法猜测。
   - 若某汉字在现代训练语料中常作姓氏或人名用字，其发射概率偏向 `nr`，就会与相邻字组合成 `nr` 词。
3. **局限性**：
   - 训练语料偏现代新闻，遇到古风/武侠生僻词（如 `国剑士`、`长老`、`长剑`）或长句连写时，仅靠字频统计容易误标词性，因此需要配合停用词表与频次门槛降噪。

---

## 4. 结巴分词器的替换与演进方案

| 方案 | 精度与能力 | 性能与资源开销 | 适用建议 |
| :--- | :--- | :--- | :--- |
| **现状维持 + 自定义词典增强** | 中等（加载领域词典后可显著减少特定作品/项目术语错切） | 极快（纯内存词典，毫秒级，零额外依赖） | **短期性价比最高**：在 `EntityNerExtractor` 开放用户自定义词典（`LoadUserDict`）并将已确认高频实体反哺词典。 |
| **ONNX 中文序列标注 NER 模型**（如百度 LAC / 轻量 BERT-BiLSTM-CRF 量化版） | **高**（基于双向上下文判断实体边界与类别，大幅降低古风/技术文本误判） | 较快（直接复用项目已集成的 `OnnxRuntime`，CPU 可跑，模型约 40–150MB） | **中期最推荐的工程替换方案**：直接替换 `PosSegmenter` 抽取层，对外保持 `ExtractedEntity` 契约不变。 |
| **本地/云端 LLM 结构化三元组抽取（GraphRAG）** | **极高**（不仅抽实体，还能抽取「谁对谁做了什么」有向语义三元组，替代纯段落共现） | 慢、算力/Token 成本高 | 适合小规模高价值文档库，或采用「ONNX/结巴初筛 + LLM 精炼核心章节」的混合分级策略。 |
