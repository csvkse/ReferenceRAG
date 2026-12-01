# 知识库存储 9 倍放大治理与 FTS5 精简方案调研

## 1. 问题现象与实测拆解

在正式环境对 `小说` 知识库（`9fbc62e7a2b34442`）执行 `du -sh` 与 `sqlite3 dbstat` 实测，发现存储放大严重：

- **源目录总大小**：`39 MB`（`小说下载`）+ `2.4 GB`（`TXT`）≈ **`2.44 GB`**
- **当前已入库原文（`727,219` 个分块）**：`chunks.text` UTF-8 原始文本 = **`906.5 MB`**
- **当前 `kb.db` 体积**：**`8.0 GB`（`8,192 MB`）** + `kb.db-wal` **`603 MB`**
- **原文占比**：**`11.1%`**（存储放大 **`9.0 倍`**；全量 2.44 GB 同步完预计膨胀至 **~22 GB**）

### `dbstat` 精确占用拆解
| 表 / 索引 | 实测占用 | 占 `kb.db` 比例 | 根因 |
| :--- | :---: | :---: | :--- |
| **`chunks`** | **`2,697.9 MB`** | **33%** | 同时存了 `text`（`906.5 MB`）与完全相同的 `embedding_text`（`906.5 MB`）**两份副本** |
| **`fts_chunks_lexical`** | **`2,799.6 MB`** | **34%** | 默认 Standard FTS5：`content` 阴影表存了分词后全文副本（`1,726.0 MB`）+ 倒排索引 `data`（`1,073.6 MB`） |
| **`fts_chunks`** | **`2,166.2 MB`** | **26%** | 旧版 FTS5 同步写入：**再存一份**全文副本（`1,234.8 MB`）+ 倒排索引 `data`（`931.4 MB`） |
| **`graph_edges` + `graph_nodes` + 索引** | **`412.8 MB`** | **5%** | 106 万+ 条图谱边及 3 个索引 |
| 其他索引 | `~115 MB` | ~2% | `idx_chunks_doc_id` 等 |

---

## 2. 可行性、逻辑与性能欠缺分析

1. **逻辑冗余（`embedding_text` 重复持久化）**：
   - [SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L4585) 读路径早已使用 `COALESCE(c.embedding_text, c.text)`，但写路径仍无条件将与 `text` 完全一致的字符串写入 `embedding_text`，白白浪费 1 份完整原文空间。
2. **双 FTS5 虚表双写（性能与空间双输）**：
   - `CommitDocumentAsync` 与 `CreateDocumentAsync` 对每条分块同时写入 `fts_chunks` 与 `fts_chunks_lexical` 两张 FTS5 虚表（[SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L1409)）；而在启用词法索引后检索只查 `fts_chunks_lexical`（第 2208 行），旧 `fts_chunks` 完全沦为“只写不读”的 2.17 GB 死负载，还把同步写入耗时翻倍。
3. **Standard FTS5 阴影表冗余（`%_content` 存 3 份原文）**：
   - `fts_chunks_lexical` 存的是 jieba 分词后的空格文本，检索时仅用其倒排索引与 `bm25()` 算分，随后通过 `chunk_id` 回表 `chunks.text` 拿原文展示——**根本不需要在 `fts_chunks_lexical_content` 再存一份 `1.73 GB` 的分词文本副本**！

---

## 3. 业界主流方案对比与现有基础设施复用

| 业界方案 | 空间优化原理 | BM25 / 检索影响 | 对 ReferenceRAG 的适用性 |
| :--- | :--- | :--- | :--- |
| **SQLite FTS5 Contentless (`content=''`, `contentless_delete=1`)** | 不生成 `%_content` 阴影表，仅保留倒排索引 `data` + 文档长度 `docsize` | **BM25 算分 100% 精确一致**；仅 `snippet()`/`highlight()` 需回表 `chunks.text`（系统本就回表） | **最佳匹配**：零外部依赖，`Microsoft.Data.Sqlite 10.0.12` 内置 SQLite 3.43+ 原生支持 `contentless_delete=1`（支持直接 `DELETE`） |
| **SQLite FTS5 External Content (`content='chunks'`)** | 引用外部表不存副本 | 要求外部表存原始分词文本，不适合存 jieba 空格分词串 | 仅适合未分词原文，不适合 `fts_chunks_lexical` |
| **Tantivy / Lucene `index_option = freqs`** | 剥离词位置信息（Positions/Offsets），仅保留词频（TF） | 倒排索引再省 30%~50%，但丧失精确短语邻近匹配 | 可作为后续 FTS5 `detail=column` 可选优化 |

### 现有可复用基础设施（无需引入第三方库）
- **`Microsoft.Data.Sqlite 10.0.12`**：内置新版 SQLite 引擎原生支持 FTS5 `content='', contentless_delete=1`。
- **`COALESCE(c.embedding_text, c.text)`**：所有向量/分块读取 SQL 已内置空值回退。
- **`kb_manifest.tokenizer_version`**：[SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs#L105) 已有版本标记，可平滑识别重建与代次切换。

---

## 4. 设计模式优化与具体落地方案

### 4.1 适配器模式（`ChunkTextStorageAdapter` 消除 `embedding_text` 冗余）
- **写入适配**：`embedding_text` 仅在与 `text` 不一致（如附加了上下文标题前缀）时才落库，相等时存 `NULL`：
  `var storedEmbeddingText = string.Equals(c.Text, c.EmbeddingText, StringComparison.Ordinal) ? null : c.EmbeddingText;`
- **读取适配**：沿用 `COALESCE(c.embedding_text, c.text)`，上层业务零感知。

### 4.2 策略模式（`ILexicalFtsSchemaStrategy` 统一单表无正文倒排）
1. **停写废弃双写**：新库与重建路径不再向旧 `fts_chunks` 写入数据；所有词法检索统一路由至 `fts_chunks_lexical`（`PureLexical` 与 `Hybrid` 均复用同一套 jieba 词法索引）。
2. **Contentless 建表策略**：
   ```sql
   CREATE VIRTUAL TABLE IF NOT EXISTS fts_chunks_lexical USING fts5(
       chunk_id UNINDEXED,
       document_id UNINDEXED,
       tokens,
       content='',
       contentless_delete=1,
       tokenize='unicode61'
   );
   ```
   - 删除文档时可直接执行 `DELETE FROM fts_chunks_lexical WHERE document_id = @doc_id;`（SQLite 3.43+ `contentless_delete=1` 原生支持），无需复杂伪删除触发器。
   - 查询时通过 `fts_chunks_lexical` 拿到 `chunk_id` 与 `bm25()` 分数后 `JOIN chunks c ON c.id = fts.chunk_id` 返回 `c.text`（与现有逻辑一致，不调用 FTS5 内置 `snippet()`）。

### 4.3 状态机模式（`TokenizerVersion` 升级检测）
- 将词法分词器版本常量升级（如 `jieba_v2_contentless`）。
- 由于尚未正式发布、无需保留历史兼容包袱，新初始化与重建的库直接采用精简表结构；旧库检测到版本不匹配时可通过 `BackfillLexicalIndexAsync` / 重建切换为新表并执行 `VACUUM` 回收空间。

---

## 5. 预期空间与性能收益（以 `小说` 库 `906.5 MB` 原文为例）

| 存储项 | 优化前 (`8.0 GB`) | 优化后（预估） | 节省 |
| :--- | :---: | :---: | :---: |
| `chunks` 表 | `2,697.9 MB` | **`~1,200 MB`**（去掉 `906.5 MB` 重复 `embedding_text`） | `-1.5 GB` |
| `fts_chunks_lexical` | `2,799.6 MB` | **`~1,074 MB`**（去掉 `1,726 MB` `%_content` 副本） | `-1.73 GB` |
| `fts_chunks`（旧表） | `2,166.2 MB` | **`0 MB`**（彻底移除双写） | `-2.17 GB` |
| `graph` + 其它索引 | `~528 MB` | `~528 MB` | `0` |
| **总体积 / 放大倍数** | **`8.0 GB`（`9.0x`）** | **`~2.8 GB`（`~3.0x`）** | **节省 ~65% 磁盘空间 + 写入提速 ~2x** |
