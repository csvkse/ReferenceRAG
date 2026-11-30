# 知识图谱大文档扩展性、吞吐追踪与架构演进调研报告

本文针对 ReferenceRAG 当前知识图谱构建引擎在**超大文档（如 2000 章长篇小说）**、**构建进度/速度可观测性**、**逻辑与性能瓶颈**，以及**设计模式重构与业界主流方案（LightRAG / Microsoft GraphRAG / .NET ONNX NER）**进行可行性调研与架构设计。

---

## 1. 现状深度诊断（三大核心问题）

### 1.1 遇到 2000 章大文档小说，是否存在节点/标签缺失？
**存在明显缺失**。核查当前源码发现存在 **4 处硬性截断上限**：

1. **章节标题节点硬截断（缺失 1700 章）**：
   - [GraphController.cs](../../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L214) 硬编码 `headingCount < 300`（[GraphIndexingService.cs](../../Business/ReferenceRAG.Business/Features/Graph/Services/GraphIndexingService.cs#L60) 为 `500`）。
   - 对于 2000 章小说，第 `301 ~ 2000` 章的 `heading` 节点及 `has_heading` 边会被**静默丢弃**。
2. **全局实体配额过小**：
   - [GraphController.cs](../../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L266) 硬编码 `maxEntities: 60`（独立构建为 `80`）。
   - 2000 章小说往往包含数百个核心人物、门派与地名，全书仅保留频次最高的 60 个实体，会导致中后期出场人物和支线实体全部缺失。
3. **单段超长文本被直接丢弃尾部**：
   - [EntityNerExtractor.cs](../../Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs#L86) 对超过 `4000` 字符的自然段直接截断 `para[..4000]`。若遇到无换行或少换行的单行长章文本，第 4000 字之后的内容**完全不会被扫描**。
4. **共现边上限受限于实体配额**：
   - 共现边上限为 `maxEntities * 3`（即 180 条），大文档中后期人物之间的 `co_occurs` 关系极易被挤出。

---

### 1.2 当前知识图谱构建能否追踪文档处理速度与真实进度？
**目前不可用，仅能看到粗粒度状态与结束总耗时**。核查 [GraphController.cs](../../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L303-L309) 发现：

1. **百分比写死为 `50%`**：重建循环中每次推送写死了 `PublishJobEventAsync(..., 50)`，前端无法获取 `0% -> 100%` 的真实进度条。
2. **未预扫描总数**：`connector.ScanAsync(...)` 边扫描边提取，导致 `job.TotalUnits` 只能用 `Math.Max(rebuilt, job.TotalUnits)` 动态估算，无法计算剩余时间（ETA）。
3. **缺少吞吐速率与阶段耗时**：仅在全部结束后输出一条总耗时日志（`elapsed={Elapsed}ms`），缺乏 `docs/sec`（文档速率）、`chars/sec`（字符吞吐）、以及 `解析耗时 / NER 耗时 / SQLite 写入耗时` 的分阶段遥测。

---

### 1.3 逻辑与性能瓶颈审计

1. **SQLite 节点写入存在命令重复编译开销**：
   - 在 [SqliteGraphStore.cs](../../Infrastructure/ReferenceRAG.Infrastructure/Features/Database/SqliteGraphStore.cs#L227-L255) 中，写入边（`edgeList`）复用了同一个 `SqliteCommand` 与预绑定参数；但写入节点（`UpsertNode`）在 `foreach` 循环内**每次都重新 `CreateCommand()`**。当单本大书产生数千个章节/实体节点时，产生大量无谓的命令准备开销。
2. **单线程串行执行 CPU 解析与 IO 入库**：
   - 文档读取/格式解析（CPU/IO）、结巴 NER 抽取（CPU）、SQLite 事务落库（IO）全部在同一串行循环内阻塞执行，未利用多核 CPU 并行度。
3. **控制层存在两套重复构建逻辑**：
   - [GraphController.cs](../../Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs) 中「单知识库连接器重建」与「独立文件重建」分别维护了一套标题提取 + NER + 建边循环，代码重复且参数不一致（如 `headingCount < 300` vs `< 500`、`maxEntities: 60` vs `80`）。

---

## 2. 现有系统基础设施与业界主流方案对比

### 2.1 本项目已具备可复用基础设施（[Directory.Packages.props](../../Directory.Packages.props)）
无需引入重型新框架，项目内已内置以下核心组件可直接复用：
- **推理与分词**：`jieba.NET (0.42.2)`、`Microsoft.ML.OnnxRuntime / Gpu / DirectML (1.24.4)`、`Microsoft.ML.Tokenizers (2.0.0)`、`BERTTokenizers (1.2.0)`、`Tokenizers.HuggingFace (3.23.1)`。
- **异步作业与遥测**：`IndexJob`、`JobCoordinator`、`PublishJobEventAsync`（SSE/SignalR 进度广播）、前端 `TimingWaterfall` 耗时瀑布图基础设施。
- **文本解析与目录策略**：`DocumentExtractorRouter`、`NovelChapterTocStrategy`、`WikiLinkExtractor`。

### 2.2 .NET 中文 NER 库对比

| 方案 | 核心机制 | 中文 NER 精度 | 吞吐与资源开销 | 可行性结论 |
| :--- | :--- | :--- | :--- | :--- |
| **`jieba.NET` + 领域词典** | 词典查表 + DAG + 字级 HMM/Viterbi | 中（需依赖 `StopEntities` 停用词与频次门槛） | 极快（纯内存，零模型体积，毫秒级启动） | **当前基线**：适合零门槛快扫，支持后续追加 `LoadUserDict` 提升特定语料精度。 |
| **`Microsoft.ML.OnnxRuntime` + 中文 NER (如 LAC / BERT-CRF INT8)** | Transformer / BiLSTM 上下文序列标注 | **高**（能准确识别古风/新造人名与门派，大幅降低误报） | 中高（INT8 量化 CPU 提速 3-5x，GPU 极快；模型约 40-150MB） | **最佳中期升级路径**：项目已内置 ORT + Tokenizers，零新框架成本。 |
| **Catalyst NLP (`Catalyst`)** | 纯 C# 感知机/线性模型管道 | 低~中（生态偏拉丁语系，缺开箱即用的中文深度 NER） | 极快（纯 C# Span 优化） | 不推荐用于中文小说/技术文档 NER。 |

### 2.3 业界 GraphRAG 架构对比（Microsoft GraphRAG vs LightRAG）

| 维度 | Microsoft GraphRAG | LightRAG | ReferenceRAG 演进借鉴 |
| :--- | :--- | :--- | :--- |
| **图谱结构** | 实体关系 + Leiden 社区聚类 + 多层级社区摘要 | 实体关系图 + 实体/关系双层向量索引 | 采用 **LightRAG 轻量结构优先理念**，避免全图重聚类导致的高昂更新代价。 |
| **增量更新** | 需处理社区漂移（Community Drift）与局部重摘要 | 天然支持按文档增量合并节点与边，局部子图检索无全局依赖 | 保持当前按文档 `UpsertFileGraphAsync` 增量替换语义，适合动态知识库。 |
| **抽取成本** | 全量依赖 LLM，索引成本高（常规 RAG 的 10-40 倍） | 轻量 Prompt 抽取，成本显著低于 MS GraphRAG | 采用 **分级混合抽取**：默认本地 CPU（结巴/ONNX）零成本构建；可选针对高价值文档启用 LLM 精炼三元组。 |

---

## 3. 设计模式重构与具体优化方案

建议将 `GraphController.cs` 中的零散构建逻辑下沉为标准管道，引入**适配器模式 + 策略模式 + 状态机模式**：

```mermaid
flowchart LR
    A["数据源 (Folder / File / Store)"] --> B["IGraphSourceAdapter (适配器)"]
    B --> C["GraphBuildStateMachine (状态机)"]
    C --> D["Scanning 预统计总文件数"]
    D --> E["Extracting (Parallel CPU + 策略分派)"]
    E --> F["ITocExtractionStrategy (自适应章节上限)"]
    E --> G["IGraphEntityStrategy (Jieba / ONNX / LLM)"]
    E --> H["Channel 单写者批量落库 (UpsertNode 复用 Command)"]
    H --> I["Telemetry (docs/s, chars/s, 真实%, ETA)"]
```

### 3.1 策略模式（`IGraphExtractionStrategy`）解决大文档缺失与精度问题
1. **自适应配额策略（消除 2000 章截断）**：
   - `maxHeadings` 不再硬死 `300`，改为自适应配额（如 `Math.Clamp(contentLines.Length / 20, 500, 10000)`），确保 2000~5000 章小说目录完整保留。
   - `maxEntities` 按文本规模自适应放大（如 `Math.Clamp(text.Length / 2000, 80, 500)`），`co_occurs` 上限同步按 `maxEntities * 4` 放宽。
2. **长段安全滑窗（消除 `para[..4000]` 截断）**：
   - 单行超过 `4000` 字符时，按句号/分号/固定步长（带 `100` 字符重叠）分窗扫描，不再丢弃尾部文本。
3. **可插拔实体抽取策略**：
   - 抽象 `IEntityExtractionStrategy`：默认 `JiebaEntityStrategy`（支持加载自定义词典），后续平滑接入 `OnnxNerEntityStrategy`（复用已有 `Microsoft.ML.OnnxRuntime` + `Microsoft.ML.Tokenizers`）及可选 `LlmTripletStrategy`。

### 3.2 适配器模式（`IGraphSourceAdapter`）消除双轨重复逻辑
- 统一将 `LocalFolderConnector`、`SingleFileConnector` 以及 `FileRecord` 列表适配为统一的 `GraphBuildDocument` 流，供同一套构建管道消费，彻底消除 `GraphController.cs` 内的两套重复代码。

### 3.3 状态机与生产者-消费者管道（`GraphBuildStateMachine` + `Channel<T>`）
1. **明确状态流转与真实进度**：
   - `Idle -> Scanning（快速枚举统计 TotalFiles & TotalBytes） -> Building（逐文件真实计算 Percent = processed * 100 / total） -> Completed / Failed / Cancelled`。
2. **吞吐率与阶段遥测记录**：
   - 实时计算并推送 `DocsPerSecond`、`CharsPerSecond`、`EtaSeconds`，以及 `ExtractMs` / `NerMs` / `DbWriteMs` 累计分布，复用前端既有进度与耗时展示组件。
3. **并发加速 + SQLite 命令复用**：
   - 使用 `Parallel.ForEachAsync`（并发度 `Math.Max(2, Environment.ProcessorCount / 2)`）并行执行文本解析与分词 NER，结果写入有界 `Channel<FileGraphPayload>`，由单协程统一开启事务写入 SQLite；
   - 修复 `SqliteGraphStore.UpsertFileGraphAsync` 中 `UpsertNode` 每次循环 `new CreateCommand()` 的问题，改为与 `UpsertEdge` 一致的预编译 `SqliteCommand` 参数复用。

---

## 4. 实施优先级建议

1. **P0（立即可做，低风险高收益）**：
   - 放开 `headingCount < 300` 与 `maxEntities: 60` 的硬截断，改为按文本规模自适应配额；修复 `para[..4000]` 单行截断为滑窗分片；
   - 修复 `SqliteGraphStore` `UpsertNode` 命令复用；
   - `GraphController` 重建前先统计总文件数，推送真实百分比、`docs/sec` 与 `chars/sec`。
2. **P1（架构收敛与提速）**：
   - 抽出 `IGraphSourceAdapter` + `GraphBuildStateMachine` + `Channel` 并行提取/单写者入库管道，统一单库与独立重建逻辑。
3. **P2（精度跃迁）**：
   - 为 `jieba.NET` 接入自定义词典热加载，并基于项目现有 `Microsoft.ML.OnnxRuntime` + `Microsoft.ML.Tokenizers` 增加可选中文 ONNX NER 策略。
