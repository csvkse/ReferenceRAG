# Playground 与 Benchmark 长文本及多类型语料评测扩展方案

> 本文档针对 **NER Playground 与 Benchmark 如何支持长文本（10K~500K+ 字符）压测、多类型文本（小说/技术代码/公文法律/学术论文/多语混排/真实知识库文档）评测，以及设计模式优化与业界评测体系借鉴** 进行可行性与落地调研。

---

## 1. 现状分析与核心痛点

### 1.1 当前实现（`NerCurationController` + `NerCuration.js`）
- **Playground**：单次硬限制 5,000 字符；仅提供 1 段单一武侠+新闻混合短文本。
- **Benchmark**：单次硬限制 50,000 字符；仅支持纯文本粘贴输入；准确率指标仅做**大小写不敏感字符串集合交集**（无 Span 边界对齐、无 Strict/Partial 分层诊断、无长文本滑窗分段明细）。
- **无历史记录与异步进度**：长文本或勾选 `llm`/`cascade` 跑 Benchmark 时可能耗时数十秒，当前同步 HTTP 请求容易超时且无法保留对比历史。

### 1.2 当前系统已有可复用基础设施
1. **`SlidingWindowNerProviderBase`**（[NerProviderContracts.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Ner/NerProviderContracts.cs)）：后端已内置重叠滑窗切分（`MaxCharsPerChunk` + `OverlapChars`）、全局字符偏移还原与重叠区间去重，天然支持超长文本！
2. **`GraphController.BenchmarkStrategies` + `DocumentExtractorRouter`**（[GraphController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs)）：已有从知识库直接按 `kbId + documentId` 抽取真实文档（`.md`/`.txt`/`.pdf`/`.docx`/代码等）并跑策略对比的成熟模式。
3. **`TestRecordStore`**（[TestRecordStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Services/TestRecordStore.cs)）：`SemanticTestController` 与 `RerankTestController` 已具备测试历史记录持久化能力，可直接复用或参考。
4. **`Microsoft.ML.Tokenizers` & `OnnxRuntime` & `Jieba.NET`**：已具备真实多后端推理与分词能力。

---

## 2. 业界主流方案对比与借鉴

| 参考方案 / 库 | 核心评测维度 | 对 ReferenceRAG 的借鉴 |
|---|---|---|
| **`seqeval`** (CoNLL-2003 / OntoNotes 标准) | 实体级 Strict F1：必须 Span 边界 **且** 实体类型完全一致 | 在有标注 Offset/Type 的语料上计算 Strict P/R/F1 |
| **`nervaluate`** (SemEval-2013 Task 9.1 四维评测) | 拆分为 **Strict / Exact / Partial / Type** 四套指标 + **COR / INC / PAR / MIS / SPU** 五类错误归因 | **极有诊断价值**：能精准区分「实体边界切偏（如带了后缀“公司/先生”）」与「实体类别标错（如把 `org` 标成 `term`）」 |
| **CLUENER2020 / MSRA / OntoNotes 5.0** | 覆盖新闻、对话、小说、法律、技术等多领域 | 内置多类型语料预设包（Presets）+ 支持从当前知识库真实文档抽样 |
| **Promptfoo / Ragas Eval Matrix** | 矩阵式跑批（多语料 × 多模型 × 多规则版本）+ 延迟 P50/P95 + 吞吐（字/秒） | 支持“多类型语料一键跑全套 Benchmark”并输出多维对比矩阵 |

---

## 3. 设计模式优化方案

### 3.1 语料源适配器模式（Corpus Source Adapter Pattern）
将 Playground/Benchmark 的输入源抽象为统一接口 `INerBenchmarkCorpusAdapter`：
1. **`InlineTextCorpusAdapter`**：用户输入文本（支持短文本、长文本与文件上传 `.txt`/`.md`）。
2. **`PresetDomainCorpusAdapter`**：内置多领域预设测试集（含 Ground Truth 期望实体与类型）：
   - **文学小说/武侠**（高频人名、门派、地名、称谓噪声测试）
   - **技术文档/代码混排**（中英混排、PascalCase/CamelCase、ASCII 词边界校验如 `AI` vs `RAID`）
   - **商业/法律/公文**（长机构名、后缀剥离 `affix_trim`、别名归并测试）
   - **新闻/百科长文本**（万字级多章节、跨段落实体共现与滑窗边界一致性）
3. **`KnowledgeBaseDocumentCorpusAdapter`**：直接复用 `ICatalogStore` + `DocumentExtractorRouter`，从用户现有知识库选择真实文档（支持截取前 N 万字或全文压测），让用户用自己的真实业务语料评测。

### 3.2 评测指标策略模式（Evaluation Metric Strategy Pattern）
定义 `INerEvaluationStrategy`：
- **`NameSetEvaluationStrategy`**（现有模式，轻量无 Offset 标注）：仅提供实体名列表时，计算 Unique Entity Name 的 Precision / Recall / F1（以及无 Ground Truth 时的 Recall vs Baseline）。
- **`SpanFourModeEvaluationStrategy`**（借鉴 `nervaluate`）：当语料或 Ground Truth 带有类型/Offset（`{"name":"张三丰","type":"person"}`）时，输出：
  - **Strict F1**（名称 + 类型全对）
  - **Exact/Entity F1**（名称对、类型可忽略）
  - **Partial Overlap**（部分子串命中，诊断边界切碎问题）
  - **Error Breakdown**：给出 `Missed（漏召）`、`Spurious（误召噪声）`、`TypeMismatch（类型错标）` 明细清单，方便用户**一键将 `Spurious` 误召词加入 `stopword` 或将 `Missed` 词加入 `whitelist`**（评测 → 治理闭环！）。

### 3.3 滑窗分片与性能监控（Performance & Safety Guard）
- **上限分级与安全保护**：
  - **Playground（同步交互）**：放宽至 **30,000 字符**（足够测完整章节），返回按滑窗分片数、总耗时、首字/单窗耗时与高频实体 Top-N（避免前端渲染上万个 `<n-tag>` 卡顿，UI 默认折叠展示 Top-100 并支持搜索过滤）。
  - **Benchmark（长文本压测）**：放宽至 **200,000 字符**（对 `llm`/`cascade` 自动增加单次并发安全上限与超时保护，或提示预估耗时；支持分段采样如 `前 20K / 50K / 全文`）。
  - **异步/流式进度（可选扩展）**：超过 50K 字且包含 `llm` 时可走后台 Job + SignalR 进度推送，避免 HTTP 反向代理超时。

---

## 4. 逻辑与性能欠缺排查清单

| 潜在问题 | 解决方案 |
|---|---|
| **前端 DOM 卡顿**：长文本抽取产出上千个实体 Span，直接 `v-for` 渲染全部 Tag 会导致浏览器卡死 | Playground 结果区按 `name` 去重聚合并展示频次（如 `张三丰 ×42`），默认展示 Top-80 + “展开全部 / 搜索过滤” |
| **LLM 超长文本超时与成本失控**：200K 字全跑 `llm` 会发 ~85 次大模型请求 | Benchmark 针对 `llm`/`cascade` 增加 `maxCharsForLlm` 保护阈值（默认 20,000 字，超出自动提示“已对 LLM 启用前 20K 采样对比”）或显示预估 Window 数 |
| **Ground Truth 仅写实体名无法测类型准确度** | 支持两用格式：纯文本每行一个实体名，或 `实体名|类型`（如 `张三丰|person`），自动升级为 Strict + Type 评测 |
| **跨窗口重复统计** | `SlidingWindowNerProviderBase` 已做跨窗重叠区去重，在汇总指标中同时输出 `totalSpans`（总出现次数）与 `uniqueEntities`（去重实体数） |

---

## 5. 具体实施方案（前后端改动清单）

1. **后端 (`NerEvaluationEngine.cs` + `NerCorpusPresets.cs` + `NerCurationController.cs`)**
   - 新增 `NerCorpusPresets`：内置 5 类多领域预设语料（武侠文学、技术中英混排、商业公文、长文本万字压测、噪声抗性测试），每套自带推荐 `groundTruth` 与 `recommendedRules`；暴露 `GET /api/ner-curation/presets`。
   - 新增 `POST /api/ner-curation/corpus/from-kb`（或直接在 `playground`/`benchmark` 请求体支持可选 `kbId + documentId + maxChars`），直接加载真实知识库文档原文！
   - 升级 `NerCurationController.RunPlayground`（上限提升至 `30,000` 字，增加分片计数、去重聚合实体 Top-N）与 `RunBenchmark`（上限提升至 `200,000` 字，接入 `INerEvaluationStrategy`，返回 `Missed` / `Spurious` / `TypeMismatch` 诊断详情 + `Strict/Entity/Partial` 分层指标）。
2. **前端 (`NerCuration.js` + `api/index.js`)**
   - **语料选择器**：在 Playground 与 Benchmark 顶部增加「预设语料类型」下拉（5 大领域 + 长文本压测）和「从知识库文档加载」选择器，一键填充文本与 Ground Truth。
   - **结果区防卡顿与闭环治理**：Playground 展示去重频次聚合标签（Top-80 + 搜索），Benchmark 表格新增展开行查看 `漏召 (Missed)` 与 `误召 (Spurious)` 实体，并提供 **“一键加入停用词 / 白名单”** 快捷按钮直接写入当前规则组！
