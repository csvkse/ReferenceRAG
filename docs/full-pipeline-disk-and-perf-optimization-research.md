# 全链路磁盘占用、文件切片、向量与知识图谱性能深度优化调研（无历史兼容包袱版）

> 本文档面向「不考虑历史数据兼容」的全新重构视角，系统性盘点 ReferenceRAG 在 **磁盘占用、文件切片与入库、向量索引、知识图谱构建** 四大维度的剩余优化空间，结合业界主流方案与当前系统已有基础设施，给出可落地的架构设计模式与量化收益。

---

## 1. 现状盘点：已完成优化 vs 剩余高价值空间

### 已落地（本轮已完成）
- 消除同步循环内重复 `EnsureLexicalIndexAsync` / FTS5 `OPTIMIZE`（I/O 从 `1.1 TB` 降回正常）；
- 停写冗余旧 `fts_chunks` 与 `chunks.embedding_text == text` 去重置空（预计节省 ~46% 空间）；
- 实体抽取改为复用 `kb.db` 分块 + 前景 `sync` 抢占 + SJF 调度。

### 剩余 4 大深度优化空间
1. **磁盘占用仍有 ~60%~75% 压缩空间**：
   - `chunks.text` 仍以未压缩 UTF-8 明文存储（占 `chunks` 表主要体积）；
   - `fts_chunks_lexical` 仍保留 `%_content` 阴影表（`1.73 GB`）与 `detail=full` 词位置偏移（占倒排 `data` 约 40%）；
   - `chunk_vectors.vector_blob` 仍为 `float32`（4 字节/维），1024 维 `bge-m3` 每块占 `4 KB`。
2. **文件切片与入库吞吐（`KnowledgeBaseSyncWorker`）**：
   - 当前采用**单文档单事务**（每篇文档调用一次 `CommitDocumentAsync` 开启/提交一次事务与 WAL flush），在 2,699 篇小说/数千篇小笔记场景下触发数千次 fsync；
   - 切分（Chunking）与 jieba 分词均在单协程内同步串行执行，未利用多核流水线。
3. **向量检索与存储（`chunk_vectors` + `ModelManager`）**：
   - 百万级分块下全量 `float32` 扫表内存/I/O 压力大；缺少 `FP16`/`INT8` 标量量化与分片批处理推理。
4. **知识图谱边爆炸（`GraphBuildPipeline`）**：
   - `小说` 库仅 1,044 篇即产生 **`32,326` 个 `heading` 节点与 `1,068,712` 条 `graph_edges`**（篇均 >1,000 条边，占 `412 MB`+ 且严重拖慢落库与前端 WebGL 渲染）。

---

## 2. 业界主流方案对比与现有基础设施复用

| 维度 | 业界主流方案 | .NET 10 / 现有系统可直接复用的基础设施（零新依赖） |
| :--- | :--- | :--- |
| **正文压缩** | Zstandard (`zstd`) BLOB 压缩（压缩率 65%~75%） | .NET 10 内置 **`System.IO.Compression.BrotliStream`**（压缩率媲美 zstd，零第三方原生库依赖） |
| **FTS5 极简倒排** | FTS5 `content='', contentless_delete=1` + `detail=column` | `Microsoft.Data.Sqlite 10.0.12`（SQLite 3.46+ 原生支持）+ 改用 **`rowid = c.rowid` 关联 `chunks`**（不再依赖 `chunk_id UNINDEXED` 列回表） |
| **向量标量量化** | `FP16`（省 50%）/ `INT8`（省 75%，召回损失 <1%） | .NET 内置 **`System.Half`** + **`System.Numerics.Tensors 10.0.14`**（SIMD `TensorPrimitives.CosineSimilarity` / `Dot`） |
| **入库批处理** | Producer-Consumer 流水线 + Micro-Batch Unit of Work | `System.Threading.Channels` + `GraphBuildPipeline` 同款并行抽取单写者模式 |
| **图谱边裁剪** | Salience Filtering（显著性过滤）+ Degree Capping（度数封顶）+ 章节折叠 | 现有 `GraphQuotaPolicy`、`GraphDocumentProfile`、`CompiledRuleCache` |

---

## 3. 设计模式架构优化方案

### 3.1 磁盘占用极致瘦身（适配器 + 策略模式）
1. **`IChunkCompressionAdapter`（正文 Brotli 透明压缩适配器）**：
   - 写入：`chunks.text_blob`（或复用列标识位）对长度 `> 256 bytes` 的分块使用 `BrotliEncoder`（`CompressionLevel.Fastest`）压缩存储，平均压缩率 **~65%**（`906 MB` 原文 → `~320 MB`）。
   - 读取：仅对召回命中的 Top-K（如 20~50 条）分块在内存中实时解压，单次检索解压耗时 `< 1 ms`。
2. **`ContentlessRowIdFtsStrategy`（无正文、无位置偏移 FTS5 策略）**：
   - 不依赖历史数据时，将 `fts_chunks_lexical` 彻底重构为 **`rowid` 外键直连 `chunks.rowid`**：
     ```sql
     CREATE VIRTUAL TABLE fts_chunks_lexical USING fts5(
         title, heading, text,
         content='',
         contentless_delete=1,
         detail=column
     );
     ```
   - 写入时显式传入 `rowid = chunk_rowid`；检索时通过 `JOIN chunks c ON c.rowid = fts.rowid` 回表。
   - **收益**：彻底消除 `fts_chunks_lexical_content`（`1.73 GB` → `0 MB`），且 `detail=column` 剥离词位置偏移使倒排 `data` 再减 **30%~40%**（`1.07 GB` → `~650 MB`）！
3. **`IVectorQuantizationAdapter`（FP16 / INT8 向量量化适配器）**：
   - 在 `kb_manifest` 记录 `vector_encoding = 'fp16' | 'int8'`；写入时将 `float[]` 转为 `Half[]`（`fp16`，体积减半）或 `sbyte[] + scale`（`int8`，体积降为 1/4），配合 `TensorPrimitives` SIMD 算相似度，内存与磁盘直接 **节省 50%~75%**。

### 3.2 文件切片与入库流水线化（Pipeline + Micro-Batch 状态机）
- **现状痛点**：`KnowledgeBaseSyncWorker` 对每篇文档串行执行「读盘 → 解析 → 切分 → jieba 分词 → 单事务提交」。
- **优化方案（Producer-Consumer 流水线）**：
  - **Stage A（多核并发准备池）**：`Parallel.ForEachAsync`（2~4 并发）完成文件读取、文本抽取、切分与 jieba 分词，产出不可变 `PreparedDocumentBatch` 投递至有界 `Channel<PreparedDocumentBatch>`；
  - **Stage B（微批单写者事务）**：单个 Writer 协程从 `Channel` 攒批（如 **每 10~20 篇小文档或累计 2,000 个分块** 合并为一个 SQLite `BEGIN IMMEDIATE` 事务提交，超大单篇小说单独一事务），将小文件场景（如 `Notes` 6,781 篇）的事务提交与 fsync 开销降低 **10~20 倍**！

### 3.3 知识图谱边爆炸治理（显著性策略 + 章节折叠适配器）
- **现状痛点**：长篇小说每篇产生数百个 `heading` 节点与上千条共现边，导致 `graph_edges` 突破百万级。
- **优化方案**：
  1. **章节节点折叠策略（`HeadingGraphFoldingPolicy`）**：对小说/长文档，仅将一级卷名或前 N 个关键章节纳入图谱 `heading` 节点，普通章节标题保留在 `chunks.heading_path` 中供检索过滤，不再写入百万条 `doc -> heading` 边。
  2. **显著性与度数封顶策略（`EdgeSaliencePruningStrategy`）**：在 `GraphBuildPipeline` 落库前对每篇文档提取的共现边按 PMI/共现频次排序，仅保留 **Top-K 高显著性关系边**（如单实体最大度数封顶 `<= 50`），淘汰单次偶现噪声边，图谱体积可缩减 **60%~80%**，同时显著提升图谱检索与前端可视化信噪比。

---

## 4. 综合收益预估（以 `小说` `906.5 MB` 原文为例）

| 指标 | 原始基准 (`8.0 GB`) | 本轮已上线 (`~4.3 GB`) | **本方案全量落地后（预估）** |
| :--- | :---: | :---: | :---: |
| **`chunks` 存储** | `2,698 MB` | `~1,200 MB` | **`~420 MB`**（Brotli 压缩） |
| **`fts_chunks`（旧表）** | `2,166 MB` | `0 MB` | **`0 MB`** |
| **`fts_chunks_lexical`** | `2,800 MB` | `~2,800 MB` | **`~650 MB`**（`content=''` + `rowid` 回表 + `detail=column`） |
| **`graph` 图谱** | `413 MB` | `~413 MB` | **`~120 MB`**（显著性裁剪 + 章节折叠） |
| **总磁盘体积 / 放大倍数** | **`8.0 GB` (`9.0x`)** | **`~4.3 GB` (`4.7x`)** | **`~1.2 GB`（仅原文的 `1.3x`！）** |
| **小文件入库速度** | ~25 篇/秒 | ~40 篇/秒 | **~150~300 篇/秒**（多核分词 + 微批事务） |

---

## 5. 推荐分期落地顺序
1. **P0（性价比最高）**：`KnowledgeBaseSyncWorker` 微批事务攒批提交 + `chunks` Brotli 压缩（零查询 SQL 结构改动，立省 ~65% 正文空间并提速小文件入库 5 倍）。
2. **P1**：`fts_chunks_lexical` 升级为 `rowid` 直连 `content='', contentless_delete=1, detail=column`（再省 `~2.1 GB`）。
3. **P2**：`chunk_vectors` `FP16`/`INT8` 标量量化 + `GraphBuildPipeline` 显著性裁剪与章节折叠。
