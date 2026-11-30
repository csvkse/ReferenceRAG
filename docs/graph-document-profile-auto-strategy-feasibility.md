# 文档画像感知的自适应构图策略（MD / README / CSV / 小说）可行性与架构调研

> **文档状态**: 调研与可行性评估完成  
> **关联模块**: `EntityNerExtractor.cs`、`GraphBuildPipeline.cs`、`GraphController.cs`、`TocExtractionStrategy.cs`  
> **核心目标**: 在「策略 × 配额档位」双配置架构下，为 `自适应构图策略 (auto)` 引入 **O(1) 文档画像识别器（`GraphDocumentProfileDetector`）**，针对 Markdown 笔记/README、CSV 结构化表格、长篇小说与超巨型语料自动匹配专属抽取策略，并分析潜在逻辑/性能陷阱与对策。

---

## 一、头脑风暴：可行性、逻辑漏洞与性能边界剖析

### 1.1 陷阱 1：`.md` 包装的小说 vs 真正的技术 README / 笔记
- **现状问题**：当前测试语料中《天龙八部.md》《连城诀.md》同样使用 `.md` 扩展名，如果仅靠扩展名判定为 `Markdown` 就走技术文档或跳过小说策略，会导致误判。
- **解决方案（内容特征联合判别）**：
  - 仅用前 **4KB** 样本做 O(1) 探测：
  - 若文件名为 `README*`、`AGENT*`、`CHANGELOG*` 或包含代码块（`` ``` `` / `~~~`）或 `[[wikilink]]` ≥ 2 处 → 判定为 **`TechnicalMarkdown`**；
  - 若 `.txt`/`.epub`/`.docx` 或 `.md` 中检测到小说章节特征（`NovelChapterTocStrategy` 命中 ≥ 2 处）且总长 `> 150KB` → 判定为 **`NovelLongText`**；
  - 短文本（`<= 300KB`）且非表格 → 直接走 `exact`（几十毫秒内 100% 零丢失）。

### 1.2 陷阱 2：CSV / TSV 误判与无意义段落共现
- **现状问题**：`PlainTextDocumentExtractor` 会将 `.csv` 原文直接返回给构图管线。若把 `.csv` 喂给 `PosSegmenter` 和段落共现，不仅慢，还会把每行逗号分隔的字段当成“同段落共现实体”，产生大量虚假关系边。
- **防误判守卫**：
  - 仅当扩展名为 `.csv` / `.tsv`（或前 15 行中 ≥ 75% 的行拥有相同列数 ≥ 2 的逗号/制表符分隔）时，才判定为 **`StructuredTable`**；
  - **专属 `TabularEntityStrategy`**：跳过 `PosSegmenter` HMM，直接解析首行表头（作为 `term` 节点）及高频枚举列值（2~24 字符非纯数字，出现 ≥ 3 次），只建 `document -> column/entity` 的 `mentions` 边，**不建伪段落共现边**，耗时 **< 5ms**。

### 1.3 陷阱 3：`balanced_plus` 残差补抽退化为 `exact`
- **现状问题**：若某文档全是生僻外文/代码导致 AC 命中率极低，把所有零命中长段送回 `PosSegmenter` 会退化成 `exact`。
- **对策**：严格限制 `slice.Length >= 180 && acHitCount == 0`，且单文档补抽上限封顶为 **总段落数的 15%**，确保最坏情况耗时也远低于 `exact`。

### 1.4 陷阱 4：跨文档词典预热（Lexicon Bootstrapping）串库噪声
- **对策**：共享词典 `ConcurrentDictionary<string, (string Type, int Score)>` 仅作用于当前知识库的一次重建周期，容量封顶 **Top 1,500**；且阶段 B 只会统计**当前文档内真实出现 `>= effectiveMinFreq` 次**的实体，绝不会凭空制造跨文档虚假实体。

### 1.5 陷阱 5：双配置增量指纹一致性
- `EffectiveHash = $"{SHA256_8(content)}:{strategyKey}:{tierKey}"`
- 任何一维配置变更都会精确失效旧指纹并触发重算。

---

## 二、设计模式优化架构

### 2.1 四大模式协同
1. **适配器模式（`GraphDocumentProfileDetector`）**：
   - 将异构文件元数据（扩展名、文件名、前 4KB 样本、总字符数）统一适配为强类型 `GraphDocumentProfile`（`StructuredTable` / `TechnicalMarkdown` / `NovelLongText` / `MegaCorpus` / `GeneralShort`）。
2. **策略模式（`IGraphEntityExtractionStrategy` + `ITextSamplingStrategy`）**：
   - 新增 `TabularEntityStrategy`（CSV/TSV 表格专用）
   - 新增 `StructureOnlyEntityStrategy`（纯结构与双链，跳过 NER）
   - 新增 `AutoAdaptiveEntityStrategy`（根据 `GraphDocumentProfile` 动态委派到 `Tabular` / `exact` / `balanced_plus` / `balanced`）
3. **装饰器 / 管线增强模式（`GraphExtractionOptions`）**：
   - 通过 `EnableResidualRescan`、`SharedLexicon`、`MaxEntitiesCap` 正交控制 `balanced_plus` 与配额档位（`auto` / `compact` / `standard` / `deep`），避免代码重复。
4. **状态机（`GraphBuildStateMachine`）**：
   - 遥测记录实际路由的子策略与耗时分解，透明可观测。

---

## 三、业界主流方案对比与当前系统基础设施复用

| 维度 | 业界主流方案（Unstructured.io / LlamaIndex / GraphRAG） | 本项目复用与轻量实现 |
| :--- | :--- | :--- |
| **多格式路由** | 按 MIME/内容特征路由到 Dedicated Partitioner（Markdown/CSV/Book） | 复用 `DocumentExtractorRouter` + `TocExtractionStrategy` + 新增 `GraphDocumentProfileDetector` |
| **表格处理** | 转成 Markdown/Row Summary 再送 LLM 抽图（高成本） | 纯 CPU `TabularEntityStrategy` 提取表头与高频维度值，**<5ms 零成本** |
| **长文本高召回** | 全量 LLM Chunk 抽取（极慢） | `DensityStratifiedSampling`（`SearchValues` SIMD）+ `SharedLexicon` + 15% 上限 `ResidualRescan` |

**当前系统可直接复用组件**：`Markdig`（已安装）、`jieba.NET`（`PosSegmenter`）、`SearchValues<char>`、自研 `AhoCorasickMatcher.ScanLongest`、`WikiLinkExtractor`、`NovelChapterTocStrategy`、`GraphBuildPipeline` 与 `POST /api/graph/benchmark` 沙箱面板。

---

## 四、实施路径与验收标准
1. 在 `EntityNerExtractor.cs` 落地：
   - 非线性自适应配额 `ResolveMaxEntities(textLength, tier)`（支持 `auto` 80~2400、`compact` ≤300、`standard` ≤800、`deep` ≤2400）；
   - `TabularEntityStrategy`、`StructureOnlyEntityStrategy`、`BalancedPlusEntityStrategy`（含 `ResidualRescan` + `SharedLexicon`）、`AutoAdaptiveEntityStrategy`；
2. 在 `GraphBuildPipeline.cs` 与 `GraphController.cs` 接入 `strategy`（`auto` / `exact` / `balanced_plus` / `balanced` / `fast` / `structure_only`）+ `tier`（`auto` / `compact` / `standard` / `deep`）双配置与共享词典；
3. 在 `Graph.js` 上线语义化双下拉框（含沙箱 Benchmark 双维度对比）；
4. 通过 `dotnet test`、`check.mjs`、`graph-layout.test.mjs`、Linux 容器部署与内置浏览器全量验收。
