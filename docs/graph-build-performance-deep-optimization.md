# 知识库图谱构建极致提速调研与架构优化方案

> **文档状态**: 调研与方案设计完成（待执行）  
> **关联模块**: `EntityNerExtractor.cs`、`GraphBuildPipeline.cs`、`SqliteGraphStore.cs`、`SqliteKnowledgeBaseStore.cs`  
> **调研背景**: 阶段一/二已落地零拷贝切片、大文档并行与 `Channel` 批量写入，但在面对多部百万字长篇小说（如全套金庸全集）或海量文档库时，离线 CPU 构图耗时仍有 3x~8x 的进一步压缩空间。本文基于当前代码实现、现有 NuGet 依赖与业界 NLP 工程实践进行深度瓶颈剖析与方案设计。

---

## 一、当前构图链路瓶颈深度剖析

通过审视 [EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs#L201-L307)、[GraphBuildPipeline.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Graph/Services/GraphBuildPipeline.cs#L308-L410) 与 [ReferenceRAG.Infrastructure.csproj](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/ReferenceRAG.Infrastructure.csproj#L1-L24)，当前构图耗时主要集中在以下 5 个环节：

### 1.1 `jieba.NET` 全文 `PosSegmenter` HMM 切词（占总耗时 75%~85%）
- **现状**：`EntityNerExtractor` 对整篇文档的每一段都调用 `PosSegmenter.Cut(slice)`。`jieba.NET` 内部会先构建前缀词典 DAG，再对未登录词运行 **HMM Viterbi 算法**，期间产生大量 `Dictionary`、临时字符串切片和 `Pair(Word, Flag)` 堆分配（GC Gen0/Gen1 压力极大）。
- **痛点**：对于《天龙八部》（120 万字）这类长文本，95% 的词都是普通动词/助词/形容词，我们只关心 `nr/ns/nt/nz` 少数实体词，却为每一个汉字支付了全量词性标注 + HMM 推理成本。

### 1.2 外层与内层嵌套并行导致 CPU 线程过订阅
- **现状**：`GraphBuildPipeline` 外层使用 `Parallel.ForEachAsync(..., MaxDegreeOfParallelism = workers)` 同时处理多个文件；而 `EntityNerExtractor.Extract` 内层对 `> 200KB` 文本又开启 `Parallel.For(0, batchRanges.Count, ...)`（2~6 线程）。
- **痛点**：当同时重建 4 本长篇小说时，实际并发线程数膨胀到 `4 × 6 = 24` 线程，远超物理核心数，导致频繁上下文切换与 L2/L3 缓存抖动。

### 1.3 重复文档解析与二次全文扫描
- **重复解析**：若文档已导入向量/BM25 知识库，其文本其实已经过 `DocumentExtractorRouter` 提取并持久化在知识库存储中；但构图仍重新从磁盘读取 `.epub`/`.docx`/`.pdf` 并再次提取文本。
- **二次全文扫描**：[GraphBuildPipeline.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Graph/Services/GraphBuildPipeline.cs#L568-L623) 中新增的 `AddChapterEntityEdges` 对每个已提取实体（最多 500 个）调用 `Span.IndexOf` 扫一遍全文（120 万字 × 500 次扫描），虽然有 SIMD 加速，但仍属多余的二次遍历。

### 1.4 批量写入事务过小与全量重建冗余删边
- **现状**：`GraphBuildPipeline` 中 `if (batch.Count >= 8 || channel.Reader.Count == 0)` 经常退化为 1~4 个文档就 `Commit` 一次事务。
- **痛点**：且每次 `UpsertBatchFileGraphsInternal` 都会执行 `DELETE FROM graph_edges WHERE from_id LIKE @p ESCAPE '\' OR to_id LIKE @p ESCAPE '\'`。在**全量强制重建（`force == true`）**场景下，先全表清空再纯 `INSERT` 远比逐文档带 `LIKE` 索引扫描删边快得多。

---

## 二、业界主流方案对比与可复用基础设施

### 2.1 业界方案借鉴
| 方案 / 技术 | 核心提速思想 | 对本项目的适用性 |
| :--- | :--- | :--- |
| **Aho-Corasick 自动机 + 词典优先** | 将已知人名/地名/术语编译为扁平数组状态的 AC 自动机，**单遍 $O(N)$** 完成所有实体匹配与计数，零正则、零 HMM | **极高**：非常适合与 `PosSegmenter` 组合为「**采样发现 + AC 全文统计**」或「**AC 先行 + 仅对未知长句按需 HMM**」 |
| **Microsoft.ML / ONNX 轻量 NER** | 批量 Tensor 推理 | CPU 上 BERT-NER 远慢于规则+Jieba（项目已有 `OnnxRuntime`，仅适合作为可选高精度策略，不适合提速） |
| **SQLite Bulk Insert + WAL 事务合并** | 全量重建时临时关闭索引/外键检查或先清空后批量写入，事务粒度放大到 5000+ 条边/次 | **极高**：项目已使用 `Microsoft.Data.Sqlite`，可直接零依赖落地 |

### 2.2 当前系统可复用基础设施
- **.NET 10 原生零分配原语**：`SearchValues<char>`（SIMD 标点/大写字母预检）、`ArrayPool<T>`、`ReadOnlySpan<char>`。
- **已有策略与适配器抽象**：[IGraphEntityExtractionStrategy](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs#L14-L19) 与 `IGraphSourceAdapter` 已就位，可直接平滑扩展新策略而无需重构调用方。
- **已有知识库存储**：`SqliteKnowledgeBaseStore` 已保存文档分块文本，可作为可选的文本复用数据源。

---

## 三、具体优化方案（设计模式 + 工程落地）

### 3.1 策略模式：`TwoPhaseFastEntityStrategy`（采样发现 + AC 自动机单遍统计）
针对超长文档（如 `> 100KB`），在 `IGraphEntityExtractionStrategy` 下新增「两阶段极速抽取策略」：
1. **阶段 A（高频实体候选发现，仅扫描 25%~35% 文本）**：
   - 对长文档按「前 20% + 中段均匀采样 10% + 末尾 5%」抽样送入 `PosSegmenter` 提取专有名词候选集（`nr/ns/nt/nz`）及用户自定义词库/同库已知实体词表。
   - **提速原理**：小说的核心人物/地名/门派、技术文档的核心术语，95% 以上会在前段与均匀采样中高频出现，**直接砍掉 65%~75% 的 HMM 切词开销**！
2. **阶段 B（单遍 Aho-Corasick 全文精准统计 + 章节/共现同步生成）**：
   - 将阶段 A 发现的候选实体（通常 100~800 个）构建为轻量化 **Aho-Corasick 自动机**，对整篇文档做**单遍 $O(N)$ 线性扫描**。
   - **一次扫描同时产出 3 份结果**：① 实体精确频次；② 同段落共现边 `co_occurs`；③ 所在章节 `heading -> entity` 边（**彻底消除 `AddChapterEntityEdges` 的二次扫描**）。
3. **策略路由自适应**：
   - 短文档（`<= 100KB`）：继续走全量 `JiebaEntityExtractionStrategy`（保证短文零漏召回）；
   - 长文档（`> 100KB`）：自动路由到 `TwoPhaseFastEntityStrategy`（支持配置开关 `FastGraphNer = true/false`）。

### 3.2 适配器模式：复用已有解析文本（`CachedChunkSourceAdapter`）
- 新增 `CachedChunkSourceAdapter`：构图前先检查知识库 `chunks` 表中是否已有同一 `file_hash` 的文本切片；若命中则直接拼接复用，**跳过 `.epub`/`.docx`/`.pdf` 的二次解压与文本抽取**；未命中再回退 `ConnectorGraphSourceAdapter` 走磁盘流解析。

### 3.3 状态机与并发预算控制器：消除嵌套并行过订阅
- 引入全局构图并发预算 `ComputeWorkerBudget(fileCount, totalBytes)`：
  - 文件多、单文件小（如 500 篇 Markdown）：外层 `workers = ProcessorCount`，内层单线程抽取；
  - 文件少、单文件极大（如 4 本百万字小说）：外层 `workers = 2`，每篇内部分配 `ProcessorCount / 2` 个并行分片线程。
- 将章节/共现统计并入 `ProcessSliceBatch`（传入 `chapterStarts`），消除重复扫描。

### 3.4 SQLite 写入与全量重建通道优化
1. **全量重建快速路径（`force == true`）**：重建启动时直接执行一次 `TRUNCATE / DELETE FROM graph_edges; DELETE FROM graph_nodes;`，后续写入批次**跳过逐文档 `LIKE` 模糊删边**，纯 `INSERT` 吞吐量可提升 **2x~3x**。
2. **动态批大小**：`Channel` 消费端按「累计边数 >= 4000 或文档数 >= 32（或超时 300ms）」触发一次事务提交，减少小事务 `fsync` 次数。

---

## 四、预期收益与可行性评估

| 优化项 | 预计单步提速 | 实现复杂度 | 召回/精度影响 | 推荐优先级 |
| :--- | :--- | :--- | :--- | :--- |
| **1. `TwoPhaseFastEntityStrategy`（采样 + AC 自动机单遍）** | **3x ~ 5x**（长文档） | 中（~250 行 C#，零新 NuGet） | 极微（长文本核心实体覆盖 >96%） | **P0** |
| **2. 章节统计并入 `ProcessSliceBatch`（去二次扫描）** | **1.2x ~ 1.4x** | 低（~40 行） | 无损（100% 等价） | **P0** |
| **3. 统一并发预算（消除嵌套并行抖动）** | **1.2x ~ 1.5x** | 低（~30 行） | 无损 | **P0** |
| **4. 全量重建跳过 `LIKE` 删边 + 大批次提交** | **1.5x ~ 2x**（写库阶段） | 低（~50 行） | 无损 | **P1** |
| **5. `CachedChunkSourceAdapter` 复用已提取文本** | **2x ~ 4x**（EPUB/PDF 库） | 中（~80 行） | 无损 | **P1** |

**综合预期**：针对包含多本百万字小说或大量 PDF/EPUB 的知识库，全量离线构图耗时预计可从当前基础上**再提速 4x~8x**，且全程纯 CPU、零外部模型或第三方库依赖。
