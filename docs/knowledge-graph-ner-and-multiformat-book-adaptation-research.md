# 知识库图谱、实体识别标注与多格式书籍/小说适配深度调研方案

## 1. 现状诊断与核心痛点

通过对现有前后端代码库的逐行审查，当前系统在**知识图谱构建**、**实体识别标注（NER）**以及**普通书籍/小说及多格式文本适配**方面，确实存在明显的「重 Markdown、轻通用书籍与非结构化长文本」的局限性：

### 1.1 知识库图谱现状：`GraphIndexingService` 与 `WikiLinkExtractor`
- **强依赖 Obsidian/Markdown 语法**：
  - [GraphIndexingService.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Graph/Services/GraphIndexingService.cs) 与 [WikiLinkExtractor.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/WikiLinkExtractor.cs) 目前仅解析 `# 标题`、`[[wikilink]]`、`![[embed]]` 和 `#tag`。
  - 产出的节点类型仅限 `document`、`heading`、`tag`、`external`，**完全没有人物（`PERSON`）、地名（`LOCATION`）、门派/机构（`ORG`）、功法/术语（`TERM`）等语义实体节点**，也没有实体共现/关系边（`CO_OCCURS`、`MENTIONS`）。
- **导致阅读器实体标注「无米之炊」**：
  - 当阅读器 [Reader.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Reader.js) 开启「实体标注」并调用 `/api/graph/search` 时，对于小说（如《越女剑》《天龙八部》）或普通书籍，图谱库中不存在对应的实体节点，导致前端几乎无法高亮任何人名或地名。

### 1.2 阅读器与文档解析现状：仅对 Markdown 友好，书籍/小说适配不足
1. **章节目录（TOC）提取仅限 `#` 语法**：
   - [FileReaderService.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/FileReaderService.cs) 的 `GetMetadataAsync` 中明确限制 `if (isMarkdown && !inCodeBlock && line.StartsWith('#'))`。
   - 对于 `.txt` 小说或普通书籍中的 `第一章 ...`、`第十二回 ...`、`卷一 ...`、`Chapter 1`、`序言 / 楔子 / 番外`，TOC 大纲为空，无法实现小说章节快速导航。
2. **文件编码处理存在断层（中文 TXT 乱码隐患）**：
   - 索引侧的 [PlainTextDocumentExtractor.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Extractors/PlainTextDocumentExtractor.cs) 已接入 `TextEncodingAdapter.DetectAndDecode(bytes)` 自动识别 GBK/GB18030/UTF-16；
   - 但阅读器后端 [FileReaderService.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/FileSystem/FileReaderService.cs) 在 `ReadLineRangeAsync` 与 `GetMetadataAsync` 中**硬编码 `Encoding.UTF8`**，遇到国内常见的 GBK/GB18030 编码 `.txt` 小说会直接显示乱码。
3. **电子书与办公文档格式支持缺失**：
   - [DocumentExtractorRouter.cs](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/DocumentExtraction/Services/DocumentExtractorRouter.cs) 目前仅挂载 `PdfPigDocumentExtractor`（PDF）与 `PlainTextDocumentExtractor`（纯文本）。
   - 常见的电子书/书籍格式（`.epub`、`.docx`、`.fb2`、`.rtf`）在索引端被 `UnsupportedBinaryDocumentExtractor` 拒收；在阅读器端被 `IsBinaryFileAsync` 识别为二进制文件（ZIP `PK` 头或 `0x00` 字节），无法在线阅读。
4. **前端实体匹配算法性能瓶颈**：
   - [ReaderSearchEngine.js](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/services/reader/ReaderSearchEngine.js) 目前采用 `for (const ent of entityList) str.indexOf(ent.name)` 的朴素多模式串遍历，复杂度为 $O(N \times E)$（$N$ 为单行长度，$E$ 为实体词典规模）。若一本书提取出 500+ 实体且一次渲染上千行，会造成不必要的 CPU 损耗。

---

## 2. 业界主流方案对比与参考

| 维度 | 业界标杆方案 | 核心机制与优点 | 对 ReferenceRAG 的借鉴策略 |
| :--- | :--- | :--- | :--- |
| **书籍/小说知识图谱** | **Microsoft GraphRAG** vs **LightRAG** | **GraphRAG**：抽取实体与关系后用 Leiden 聚类生成社区摘要，擅长宏观全局提问，但 LLM Token 消耗极大。<br>**LightRAG**：双层检索（实体级 + 主题级），单次抽取并增量更新，成本低、速度快。 | 采用 **「双轨混合抽取（LightRAG 思想）」**：<br>1. **L1 零成本高速轨**：利用系统已有的 `jieba.NET` 词性标注（`nr` 人名、`ns` 地名、`nt` 机构）+ 共现窗口构建基础实体与共现关系图谱；<br>2. **L2 可选 LLM 精炼轨**：对核心章节按需调用本地/云端 LLM 抽取人物关系（师徒、仇敌、所属门派）与别名归并。 |
| **小说/文本 NER** | **BookNLP / HanLP / Jieba POS / ONNX BERT-NER** | **Jieba POS**：基于 HMM+词典的词性标注，CPU 毫秒级完成中文人名/地名识别。<br>**BERT-NER (ONNX)**：上下文语境消歧能力强，准确率高。 | **优先复用系统已引入的 `jieba.NET`（0.42.2）** 实现零外部模型依赖的开箱即用 NER；同时预留 `INerStrategy` 接口，未来可无缝挂载 `Microsoft.ML.OnnxRuntime`（系统已内置 1.24.4）跑中文 NER 模型。 |
| **多格式电子书解析与阅读** | **Calibre / Foliate.js / Readium / VersOne.Epub / OpenXML** | 统一抽象「容器解包 → 章节 Spine 解析 → 纯文本/HTML 流化」三段式管线，将 EPUB/DOCX/PDF/TXT 归一化为「章节 + 行文本」视图模型。 | 后端通过 **格式适配器** 将 `.epub`（`VersOne.Epub`）、`.docx`（`DocumentFormat.OpenXml`）、`.pdf`（已有 `PdfPig`）在读取与索引时透明归一化为按行/按章流，前端阅读器无需为每种格式重写虚拟滚动引擎。 |
| **前端多实体高亮渲染** | **Aho-Corasick（AC 自动机） / Trie 树** | 单次线性扫描 $O(N)$ 完成成百上千个实体词的精确匹配，彻底摆脱 $O(N \times E)$ 嵌套循环。 | 在前端 `ReaderSearchEngine.js` 引入轻量级 **Aho-Corasick / Trie 树**（约 80 行纯原生 JS 实现，零第三方依赖），配合最长匹配优先原则（如优先匹配「郭靖」而非单字或子串）。 |

---

## 3. 系统现有基础设施与可复用资产盘点

通过检查 [Directory.Packages.props](file:///E:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props) 与核心服务，**系统已有大量可直接复用的宝贵基础设施**：

1. **分词与中文 NER 基础设施（已内置）**：
   - `jieba.NET` (`0.42.2`) 已存在于依赖清单中！其内置的 `JiebaNet.Segmenter.PosSeg.PosSegmenter` 原生支持中文词性标注：
     - `nr` / `nrfg` / `nrt`：人名（含音译人名、武侠/古风姓名）
     - `ns`：地名
     - `nt`：机构团体（门派、组织、公司）
     - `nz`：其他专名（功法、术语、典籍）
2. **编码探测适配器（已内置）**：
   - `TextEncodingAdapter.DetectAndDecode` 已在基础设施层实现，可直接复用到 `FileReaderService`，彻底解决 GBK/GB18030 小说乱码问题。
3. **ONNX 与 LLM 推理基础设施（已内置）**：
   - `Microsoft.ML.OnnxRuntime` (`1.24.4`) 与 `LLamaSharp` (`0.30.0`) 已就绪，支持未来平滑扩展深度学习 NER 与 LLM 关系抽取。
4. **图谱存储与前端框架（已内置）**：
   - `IGraphStore` / `SqliteGraphStore` 已支持任意 `Type` 的 `GraphNode` 与 `GraphEdge`；只需扩展 `Type` 枚举（`person`、`location`、`org`、`term`）和 `CO_OCCURS` / `MENTIONS` 边即可，**无需破坏性修改数据库表结构**。
   - 前端已有 `ReaderStateMachine.js`、`ReaderViewerStrategy.js`、`ReaderSearchEngine.js`、`NVirtualList`，架构清晰，易于通过策略与适配器模式扩展。

---

## 4. 可行性、逻辑与性能缺陷深度分析及设计模式优化

### 4.1 知识图谱与 NER 优化的逻辑陷阱与对策

| 潜在问题 | 逻辑 / 性能风险 | 解决方案 |
| :--- | :--- | :--- |
| **高频词/虚词误识别** | Jieba 分词对小说中的常见动作词或双字词（如「姑娘」「江湖」「现在」）偶有误标为 `nr`/`ns`。 | 引入 **TF-IDF / 频次阈值 + 停用词黑名单 + 最小长度过滤（≥2字）**：在单文档或语料库中仅保留出现次数 $\ge 2$ 且不在通用停用词表中的实体入图谱，大幅提升信噪比。 |
| **百万字长篇小说图谱爆炸** | 若将每章每句的所有实体全量入库并两两连边，边数呈 $O(K^2)$ 膨胀，导致前端 Graph 视图渲染卡死。 | 1. **段落/共现窗口限制**：仅在同一自然段或同一 Chunk 内共现的实体建立 `CO_OCCURS` 边，并按权重（共现次数）累加去重；<br>2. **Top-N 截断**：单文档仅保留核心实体（按出现频次 Top 100）入图谱，或在 `GraphController` 查询时默认按权重排序返回 Top-N。 |
| **别名分裂（Alias Fragmentation）** | 小说中同一人物常有多个称呼（如「乔峰」与「萧峰」、「张无忌」与「曾阿牛」）。 | 在实体节点属性中增加 `Aliases` 字段；L1 阶段支持基于共享姓氏/后缀的启发式合并，L2 阶段支持用户手动合并或 LLM 别名消歧。 |
| **前端阅读器卡顿** | 对已打开的 10 万行文档一次性计算所有行的实体分词会阻塞主线程。 | **按需视口懒计算**：利用 `NVirtualList` 仅对当前可见行（约 30~50 行）调用 `getLineSegments`，结合 **Trie/AC 自动机** 单次扫描，每帧计算耗时 < 1ms。 |

### 4.2 设计模式架构优化（策略模式 + 适配器模式 + 状态机）

```mermaid
flowchart TB
    subgraph Backend ["后端文档解析与图谱构建管线"]
        direction TB
        F[原始文件: MD / TXT / EPUB / DOCX / PDF] --> Router[DocumentExtractorRouter<br/>策略路由]
        Router --> Adp1[PlainText + EncodingAdapter<br/>自动编码探测]
        Router --> Adp2[EpubFormatAdapter<br/>VersOne.Epub]
        Router --> Adp3[DocxFormatAdapter<br/>OpenXML]
        Router --> Adp4[PdfPigDocumentExtractor<br/>已有]

        Adp1 & Adp2 & Adp3 & Adp4 --> Norm[NormalizedBookStream<br/>统一行/章节模型]
        Norm --> TOC[TocExtractorStrategy<br/>Markdown # / 小说章节正则 / EPUB Spine]
        Norm --> GraphPipe[GraphExtractionPipeline]

        GraphPipe --> S1[MarkdownWikiLinkStrategy<br/>已有: #tag / wikilink]
        GraphPipe --> S2[JiebaNerCooccurrenceStrategy<br/>新增: 人名/地名/机构 + 共现边]
        GraphPipe --> S3[LlmRelationStrategy<br/>可选增强: 人物关系/别名归并]
    end

    subgraph Frontend ["前端阅读器引擎"]
        direction TB
        Mode[ReaderViewerStrategy<br/>CODE / MARKDOWN / TEXT / BOOK / BINARY]
        FSM[ReaderStateMachine<br/>IDLE/LOADING/READY/BOOK_CHAPTER/SEARCHING]
        AC[AhoCorasickMatcher<br/>O&#40;N&#41; 多实体匹配引擎]
        Hover[EntityPopover<br/>实体详情 + 图谱跳转 + 全文定位]
        Mode --> FSM --> AC --> Hover
    end
```

1. **策略模式（Strategy Pattern）**：
   - **后端大纲提取策略 `ITocExtractionStrategy`**：
     - `MarkdownTocStrategy`：解析 `# ~ ######`（忽略代码块与 Frontmatter）。
     - `NovelChapterTocStrategy`：识别中文章回正则 `^第[零一二三四五六七八九十百千万0-9]+[章节回卷集部篇]\s*.*$`、英文 `^Chapter\s+\d+` 及 `序言/楔子/尾声/番外` 等。
     - `EpubSpineTocStrategy`：直接读取 EPUB 内置 NCX/Nav 目录树。
   - **后端图谱提取策略 `IGraphExtractionStrategy`**：
     - `WikiLinkGraphStrategy`（保留现有 Markdown 双向链与标签提取）。
     - `EntityNerGraphStrategy`（基于 `jieba.NET` `PosSegmenter` 提取 `PERSON`/`LOCATION`/`ORG`，按 Chunk 窗口构建 `MENTIONS` 与 `CO_OCCURS` 边）。
   - **前端阅读视图策略 `ReaderViewerStrategy.js`**：
     - 新增 `ViewerMode.BOOK`（或增强 `TEXT` 为「书籍排版模式」），支持段首缩进、段落间距、舒适行高（1.8）、字体大小/主题切换及章节快速切换。
2. **适配器模式（Adapter Pattern）**：
   - **编码与格式适配器**：
     - `FileReaderService` 接入 `TextEncodingAdapter`，将 GBK/GB18030/UTF-16 文件透明适配为 UTF-8 流。
     - 新增 `EpubReaderAdapter`（基于 `VersOne.Epub`）与 `DocxReaderAdapter`（基于 `DocumentFormat.OpenXml`），将富文本/压缩包格式按章节展开为标准虚拟行列表（`FileLineRangeResult`），使现有流式滑动窗口、关键字搜索、语义定位、实体标注**零改造即可直接支持 EPUB/DOCX**！
   - **实体词典适配器**：
     - 后端 `/api/graph/entities?path=...&kbId=...` 接口将图谱中与当前文档关联的实体（或全库高频实体）适配为轻量级前端字典 `[{ name, type, frequency, aliases, description }]`。
3. **状态机模式（State Machine Pattern）**：
   - 升级 `ReaderStateMachine.js`：增加 `LOADING_ENTITIES` 异步并行态，确保「加载文档正文」与「加载实体词典」互不阻塞；切换文件时通过 `generation` token 自动丢弃旧文档的延迟实体响应，防止实体错位标注到新文档上。

---

## 5. 依赖库选型评估

| 需求场景 | 推荐库 | 是否已引入 | 体积/许可证/成熟度评估 |
| :--- | :--- | :--- | :--- |
| **中文分词与基础 NER（人名/地名/机构）** | `jieba.NET` (`0.42.2`) | **是（已引入）** | 纯托管 C#，无原生二进制依赖，MIT 协议，支持用户自定义词典（可加载小说人名/专有名词词库）。 |
| **EPUB 电子书解析** | `VersOne.Epub` | 否（建议新增） | .NET 生态最主流的纯托管 EPUB2/EPUB3 解析库，MIT 协议，无外部依赖，直接提取元数据、目录树和 HTML 章节。 |
| **Word (`.docx`) 解析** | `DocumentFormat.OpenXml` | 否（建议新增） | 微软官方 SDK，MIT 协议，流式读取段落与标题样式（Heading 1/2/3），稳定可靠。 |
| **前端多实体匹配** | 自研轻量 Aho-Corasick / Trie（纯 ESM JS） | 无需引入外部库 | ~80 行原生 ES Module 代码，符合项目「免构建、零外部重依赖」哲学，单次 $O(N)$ 匹配。 |

---

## 6. 分阶段落地演进路线图

### Phase 1：基础体验与 TXT 小说/书籍全面适配（P0，立即见效）
1. **修复 `FileReaderService` 编码问题**：统一使用 `TextEncodingAdapter` 探测字节流编码，彻底解决 GBK/GB18030 `.txt` 小说乱码。
2. **新增 `NovelChapterTocStrategy`**：在 `FileReaderService.GetMetadataAsync` 中为 `.txt` 等非 Markdown 文本启用中英文章节正则识别（`第X章/回/卷`、`Chapter X`、`序/楔子/尾声`），让普通小说立即拥有完整的左侧 TOC 目录大纲。
3. **前端 `Reader.js` 书籍阅读模式增强**：为 `.txt`/小说模式提供字号调节、段落间距优化与章节快捷跳转体验。

### Phase 2：知识图谱 NER 升级与前端 AC 自动机联动（P0~P1，核心能力跃升）
1. **后端引入 `EntityNerGraphStrategy`**：复用 `jieba.NET` 的 `PosSegmenter` 在知识图谱重建/索引时，为**所有文档格式**（不限于 Markdown）提取 `PERSON`（`nr`）、`LOCATION`（`ns`）、`ORG`（`nt`）实体节点，并建立文档 `MENTIONS` 边与段落内实体 `CO_OCCURS` 共现边（带频次权重与 Top-N 剪枝）。
2. **新增按文档查询实体接口**：在 `GraphController` 新增 `GET /api/graph/document-entities?path=...&kbId=...`，精准返回当前文档关联的实体及其类型、出现频次与关联关系摘要（替代当前前端用文件名模糊搜索的临时方案）。
3. **前端 `ReaderSearchEngine.js` 升级**：将实体匹配从 $O(N \times E)$ 的 `indexOf` 升级为 $O(N)$ 的 **Trie / Aho-Corasick 自动机**；Hover 卡片支持按实体类型着色（人名绿色、地名蓝色、机构橙色），并增加「在图谱中查看」「以此实体检索全文」快捷按钮。

### Phase 3：EPUB / DOCX 多格式电子书与办公文档扩展（P1，格式生态闭环）
1. **引入 `VersOne.Epub` 与 `DocumentFormat.OpenXml`**：
   - 在 `DocumentExtraction` 层新增 `EpubDocumentExtractor` 与 `DocxDocumentExtractor`，使知识库索引与向量化原生支持电子书和 Word 文档。
   - 在 `FileReaderService` 层新增格式适配器，将 EPUB/DOCX 章节与段落透明映射为可流式分页、可 TOC 导航、可关键字/语义搜索、可实体标注的标准阅读流。

### Phase 4：可选 LLM 深度图谱增强（P2，演进预留）
- 参照 LightRAG 架构，在图谱重建面板提供「开启 LLM 深度关系与别名抽取」可选项，利用系统已有的 `LLamaSharp` / 云端大模型 API 抽取复杂人物关系（如师徒、敌对、亲属）并合并人物别名。

---

## 7. 总结

当前系统在技术栈上已经具备了 `jieba.NET`、`TextEncodingAdapter`、`PdfPig`、`SqliteGraphStore` 等绝大部分核心基础设施。**核心短板在于「图谱抽取规则和阅读器目录解析被硬编码锁定在了 Markdown 语法上」，以及「阅读器后端缺少编码自适应与 EPUB/DOCX 格式适配器」**。

通过引入 **格式适配器（Encoding / EPUB / DOCX）**、**策略模式（TOC 章节策略 / Jieba NER 图谱策略）** 以及 **前端 Aho-Corasick 自动机**，可以在不引入沉重外部服务的前提下，让 ReferenceRAG 从「Markdown 笔记阅读器」全面进化为「支持海量小说、电子书、技术文档的全能智能知识阅读与图谱分析平台」。
