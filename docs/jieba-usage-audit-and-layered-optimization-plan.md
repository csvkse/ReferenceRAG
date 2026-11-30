# 系统结巴分词（jieba.NET）全量盘点与分层协同优化方案

> 本文档盘点当前 ReferenceRAG 代码库中所有 `jieba.NET`（`JiebaSegmenter` / `PosSegmenter`）的使用点，分析哪些模块适合直接接入 `INerProvider` 多后端架构、哪些模块必须保留 `JiebaSegmenter` 极速底座并共享「规则固化层」，以及如何规避多知识库静态词典串库风险。

---

## 1. 系统内全部 9 处结巴分词使用点盘点

| 序号 | 模块分类 | 文件路径 | 核心用法 | 耗时敏感度 |
|---|---|---|---|---|
| 1 | **图谱与阅读器 NER** | [EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs) | `PosSegmenter` 词性标注抽取 `nr/ns/nt` 等命名实体，并构建 `AhoCorasickMatcher` | 中（建图秒级 / 阅读器百毫秒级） |
| 2 | **查询词性加权** | [JiebaPosAnalysisAdapter.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/JiebaPosAnalysisAdapter.cs) | `PosSegmenter` 识别查询中的专有名词（`nr/ns/nt/nz/nw` 赋予 `3.0x` 权重），过滤功能词与口语套话 | 中（每次检索 1 次，10~30ms 可接受） |
| 3 | **长查询选词** | [ContextIdfTermSelector.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/ContextIdfTermSelector.cs) | 结合上下文与 IDF 筛选核心查询词 | 中（每次检索 1 次） |
| 4 | **伪相关反馈扩词** | [StatisticalPrfOperator.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/StatisticalPrfOperator.cs) | 从初筛命中文档中统计高频共现词做 PRF 扩词 | 中（每次检索 1 次） |
| 5 | **物理库 FTS5 分词** | [SqliteKnowledgeBaseStore.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Storage/SqliteKnowledgeBaseStore.cs) | 知识库文档入库写 FTS5 倒排表与查询分词 | **极高**（需扫描数万~数十万切片，0.5ms 级） |
| 6 | **BM25 查询检索** | [BM25Searcher.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/Features/Search/Services/BM25Searcher.cs) | 传统 BM25 检索分词 | **极高** |
| 7 | **旧库词法索引** | [LexicalIndexCoordinator.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Database/LexicalIndexCoordinator.cs) | 旧向量库词法索引协调分词 | **极高** |
| 8 | **分词缓存代理** | [TokenizationCacheProxy.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Storage/Services/TokenizationCacheProxy.cs) | 对 `JiebaSegmenter.CutForSearch` 结果做缓存代理 | **极高** |
| 9 | **启动预热** | [LexicalSegmenterWarmup.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/LexicalSegmenterWarmup.cs) | 宿主启动时预热进程级静态 `WordDictionary` 与 HMM Viterbi 模型（消除首查 ~1.2s 冷启动） | 启动期一次性 |

---

## 2. 分层协同优化策略（不能“一刀切”，必须按职责分层）

```mermaid
flowchart TB
    Rules[("统一规则固化层<br/>(8类规则 + 全局/库/文档作用域)")]
    Rules --> LayerA["Layer A: 实体与意图理解层 (可接入 INerProvider 多后端)"]
    Rules --> LayerB["Layer B: 词法扩词与查询重整层 (共享规则过滤/别名)"]
    Rules --> LayerC["Layer C: FTS5 倒排分词底座 (保留 JiebaSegmenter + 规则后适配)"]

    LayerA --> A1["EntityNerExtractor (图谱/阅读器)"]
    LayerA --> A2["JiebaPosAnalysisAdapter (查询专名 3.0x 加权)"]

    LayerB --> B1["ContextIdfTermSelector (长查询选词)"]
    LayerB --> B2["StatisticalPrfOperator (PRF 扩词降噪)"]

    LayerC --> C1["TokenizationCacheProxy / SqliteKnowledgeBaseStore / BM25Searcher"]
```

### 2.1 Layer A：实体识别与查询意图加权层（✅ 全面接入 `INerProvider` + 固化规则）
- **`EntityNerExtractor`**：直接重构为 `INerProvider` + `CurationRuleNerDecorator`，支持 Jieba / ONNX BERT / GLiNER / 远程 HTTP / LLM 级联无缝切换。
- **`JiebaPosAnalysisAdapter`（查询侧 3.0x 加权）**：
  - 现有架构已通过 `IPosAnalysisAdapter` 抽象接口解耦，极其适合接入固化规则快照与可选的轻量 `OnnxNerProvider`：
  - 当用户提问「*慕容复和段誉在聚贤庄发生了什么*」或包含代码专名（如 `ReferenceRAG.ApiHost`）时，查询侧与图谱侧采用**完全一致的实体口径**（共享 `no_split`、`whitelist`、`alias`），避免专名被切碎而丢失 `3.0x` 专名加权。

### 2.2 Layer B：扩词与选词层（✅ 复用固化规则过滤与别名，无需重型模型）
- **`ContextIdfTermSelector` & `StatisticalPrfOperator`**：
  - 接入固化规则中的 `stopword`、`affix_trim` 与 `alias` 快照：
  - 在 PRF 伪相关反馈扩词阶段自动剔除 `段誉笑`、`伯父`、`上山`、`中那` 等切词噪声，并将别名归一到标准实体，防止噪声词污染二次检索 Query。

### 2.3 Layer C：FTS5 底层倒排分词层（⚠️ 保留 `JiebaSegmenter` 极速底座，仅共享边界规则）
- **为什么不能直接替换成 ONNX NER / LLM？**
  1. **覆盖面不同**：FTS5 倒排索引需要保留文本中的**全部词汇**（普通动词、形容词、报错码、配置键、文件名），而 NER 模型仅输出命名实体，会丢失大量非实体检索词；
  2. **吞吐量级不同**：物理知识库入库需对数万至数十万切片做 `CutForSearch`，必须维持亚毫秒级纯 CPU 分词吞吐。
- **如何安全复用规则优化（避免静态词典串库）？**
  - 如 [LexicalSegmenterWarmup.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Search/Lexical/LexicalSegmenterWarmup.cs#L8-L9) 注释所述，`jieba.NET` 的 `WordDictionary` 是**进程级静态单例**。若直接调用 `AddWord` 写入某一个知识库的专有词汇，会污染其他知识库的分词行为。
  - **正确做法（Decorator 后适配）**：保持 `JiebaSegmenter` 全局静态词典纯净，在 [TokenizationCacheProxy.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Storage/Services/TokenizationCacheProxy.cs) 这一层按 `(kbId, docId)` 挂载 `CompiledRuleSetAdapter`：
    - 索引写入/查询分词后，通过高速扫描补充 **`no_split` / `whitelist`** 完整原子 token（保证 `慕容复`、`ReferenceRAG.ApiHost` 可被精确整体召回）；
    - 在查询扩展阶段应用 **`alias`** 同义词扩展（搜 `乔帮主` 自动 OR 扩展 `萧峰`）；
    - 按 **`force_split`** 拆分粘连复合词。

---

## 3. 预期综合收益

1. **图谱 + 阅读器 + BM25 三端实体口径统一**：同一套固化规则同时作用于建图、阅读器高亮、查询专名加权与 PRF 扩词。
2. **零性能回退**：FTS5 建库与检索保持亚毫秒级吞吐；只有图谱构建与可选的查询实体识别路径按需启用 ONNX/LLM Provider。
3. **多知识库严格隔离**：通过 `TokenizationCacheProxy` 后适配取代修改全局 `WordDictionary`，彻底杜绝多库规则互相污染。
