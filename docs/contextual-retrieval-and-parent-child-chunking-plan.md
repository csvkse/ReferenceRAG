# ReferenceRAG 入库期上下文增强（Contextual Retrieval）与多文档类型结构适配方案（v2.0）

> **版本**：v2.0（深度复用现有基础设施 + 零新增三方依赖 + 多文档类型结构适配）  
> **日期**：2027-01-01  
> **适用范围**：ReferenceRAG 文档切分、入库状态机、SQLite 存储（`SqliteKnowledgeBaseStore`）、内存向量投影池（`InMemoryTensorProjectionPool`）与检索装配链路  
> **目标**：充分复用 ReferenceRAG 现有第三方库（`Markdig`、`PdfPig`、`jieba.NET`）与内部基础设施（`IAdaptiveChunkingStrategy`、`AdjacentChunkCompactor`、`NamePhraseExtractor`、`EntityNerExtractor`、`WikiLinkExtractor`、`ChunkIngestionStateMachine`），在当前按文档类型切分基础上扩展**结构化上下文增强**与**分层父子检索**，将跨库与不重合语义召回率从 `83.3%–87.5%` 推向 **`93%–97%+`**。

---

## 1. 可直接复用的现有基础设施与第三方库（零新增依赖）

| 类别 | 现有组件 / 第三方库 | 源码位置 / 版本 | 在本方案中的复用方式 |
|---|---|---|---|
| **Markdown AST** | `Markdig` | `1.3.2`（`Directory.Packages.props`） | 提取完整 `H1 > H2 > H3` 标题树与代码块/表格归属 |
| **PDF 大纲/页码** | `PdfPig` | `0.1.16`（`Directory.Packages.props`） | 提取 PDF 书签（Outlines/TOC）、论文节名与页码锚点 |
| **中文分词** | `jieba.NET` | `0.42.2`（`Directory.Packages.props`） | 章节核心词、专有名词与高频概念词提取 |
| **自适应切分** | `IAdaptiveChunkingStrategy`<br>`ChunkingExecutionStateMachine`<br>`ContinuousChunkingStrategyFactory` | `Business/.../Features/Chunking/` | 直接在其上挂载文档类型结构适配器，保持表格/代码块/列表连续性 |
| **实体与人名提取** | `NamePhraseExtractor`<br>`EntityNerExtractor`<br>`LexicalEntityExtractor`<br>`WikiLinkExtractor` | `Infrastructure/.../Lexical/`<br>`Infrastructure/.../Graph/` | **零 LLM 成本**提取小说本章登场人物、古籍方剂/篇名、知识库双链实体注入上下文前缀 |
| **相邻窗口合并** | `AdjacentChunkCompactor` | `Business/.../Features/Search/Compaction/` | **零额外存储成本**实现业界 Sentence-Window（相邻 `ordinal ± 1` 动态父窗口展开） |
| **入库治理** | `ChunkIngestionStateMachine`<br>`ChunkGatekeeperService`<br>`NoiseChunkDetector` | `Business/.../Features/Indexing/`<br>`Infrastructure/.../Helpers/` | 在入库状态机中新增上下文增强阶段并复用噪声过滤与质量门控 |

---

## 2. 业界主流最佳实践融合

1. **Anthropic Contextual Retrieval（双文本分离）**：
   - `chunks.text` 保持原始正文纯净（100% 兼容 `CitationRef`、行号高亮与引用摘要）；
   - 新增 `chunks.context_prefix`，Embedding 与 FTS5 统一索引 `index_text = context_prefix + "\n" + text`。
2. **LlamaIndex Hierarchical / Sentence-Window Retrieval（分层检索 + 动态父窗口）**：
   - 细粒度 Child 切片（`256–384t`）负责高精度召回与重排；
   - 检索装配阶段优先复用现有 `AdjacentChunkCompactor` 按 `ordinal ± 1` 动态展开上下文窗口（无需为旧库重建父块），对新建库可选开启显式 `parent_chunk_id` 父段落关联。
3. **Document-Type Aware Structure Adapters（按文档类型结构化适配）**：
   - 针对小说、古籍、技术文档、论文、代码等不同体裁，使用专用结构适配器提取层级元数据与实体锚点，彻底解决长文档中/尾部代词孤立问题。

---

## 3. 多文档类型结构适配器扩展设计

### 3.1 核心解耦接口（策略 + 适配器模式）

```csharp
/// <summary>文档类型结构解析适配器：从文档与切片位置提取层级结构与关联实体</summary>
public interface IDocumentStructureAdapter
{
    string DocumentType { get; } // "novel" | "classics" | "markdown" | "pdf_academic" | "code" | "generic"
    bool CanHandle(DocumentStructureInput input);
    DocumentStructureMap ExtractStructure(DocumentStructureInput input);
}

/// <summary>切片级上下文前缀生成器（可插拔：规则结构 / 实体增强 / 可选小模型摘要）</summary>
public interface IChunkContextEnricher
{
    string Name { get; } // "none" | "structure_rule" | "llm_contextual"
    Task<string?> BuildContextPrefixAsync(ChunkEnrichContext ctx, CancellationToken ct = default);
}
```

### 3.2 各文档类型结构适配矩阵

| 适配器 | 识别规则与复用组件 | 提取的上下文前缀示例（硬上限 ≤ 120 字） | 解决的核心痛点 |
|---|---|---|---|
| **`NovelStructureAdapter`（小说/网文）** | 正则状态机识别 `第[一二三...0-9]+[卷部篇]`、`第[一二三...0-9]+[章回节]` + 复用 `NamePhraseExtractor` 提取本章 Top 3 登场人物 | `[书名: 从零开始 \| 卷: 第三卷 \| 章: 第128章 决战 \| 人物: 冰龙, 紫日]` | 根治 2200 万字长篇小说中/尾部大量“他/她/此地”代词孤立导致的漏召回 |
| **`ClassicsStructureAdapter`（古籍/典籍）** | 识别 `卷X` / 篇名 / 条文序号 + 复用 `LexicalEntityExtractor` 提取核心术语/方剂名 | `[典籍: 伤寒论 \| 篇: 辨太阳病脉证并治 \| 条文: 第12条 \| 术语: 桂枝汤]` | 根治古籍正文字数短、白话提问与古文条文缺乏上下文关联的问题 |
| **`MarkdownStructureAdapter`（笔记/技术文档）** | 复用 `Markdig 1.3.2` AST 标题树 + `WikiLinkExtractor` 提取双链实体 | `[文档: 架构设计 \| 路径: 2.检索链路 > 2.3融合策略 \| 关联: RRF, Rerank]` | 保留完整章节层级，避免子节脱离主题 |
| **`PdfAcademicStructureAdapter`（论文/PDF）** | 复用 `PdfPig 0.1.16` 书签大纲 + 章节（Abstract/Method/Experiments）+ 页码 | `[论文: Contextual Retrieval \| 节: 3.2 Experiments \| P.7]` | 精准区分论文不同章节中重复出现的指标与术语 |
| **`CodeStructureAdapter`（代码/API）** | 复用现有 `CodeBlockContinuousChunkingStrategy` + 签名正则提取 `Namespace/Class/Method` | `[代码: KnowledgeBaseSearchService.cs \| 方法: SearchAsync]` | 解决长代码文件切片丢失类名与方法上下文 |

---

## 4. 数据层、流水线与检索层改动清单

### 4.1 SQLite 增量 Schema 迁移（零破坏、向后兼容）
在 `SqliteKnowledgeBaseStore.cs:130` 幂等追加列：
- `context_prefix TEXT NULL`：结构化上下文前缀（长度上限 120 字）；
- `parent_chunk_id TEXT NULL`：可选显式父切片 ID；
- `chunk_level INTEGER NOT NULL DEFAULT 0`：`0` = 检索切片（Child），`1` = 父上下文切片（不重复算向量）；
- `structure_meta_json TEXT NULL`：可选轻量 JSON（存 `book/volume/chapter/entities`，便于前端阅读器展示章节定位与后续按卷/章过滤）。

### 4.2 入库与切分流水线接入点
1. **`ChunkingSpec` 扩展**：新增 `DocumentProfile`（`auto | novel | classics | markdown | pdf | code`）、`ContextEnricherMode`（`none | structure_rule | llm_contextual`）、`EnableParentChild`（默认 `false`）。
2. **`SqliteKnowledgeBaseStore.cs:4324`**：在 `ChunkingExecutionStateMachine` 切分前调用 `IDocumentStructureAdapter` 生成 `DocumentStructureMap`（一次扫描整篇文档，复杂度 `O(N)`），为每个切片绑定所属卷/章/节与实体；随后由 `IChunkContextEnricher` 生成 `context_prefix`。
3. **`SqliteKnowledgeBaseStore.cs:1568`**：入库时 `chunks.text` 存原始正文，FTS5 与 Embedding 编码输入使用 `string.IsNullOrEmpty(prefix) ? text : $"{prefix}\n{text}"`。
4. **复用 `AdjacentChunkCompactor`**：在 `KnowledgeBaseSearchService` 的 `kb.assembly` 阶段，支持按需启用动态父窗口（`ordinal ± 1` 合并或按 `parent_chunk_id` 回查），`CitationRef` 仍精确锁定 Child 行号。

---

## 5. 成本控制、风险防护与分阶段验收

### 5.1 关键防护
- **前缀防刷屏**：`context_prefix` 硬上限 120 字、去除重复层级，防止书名高频词压倒正文 BM25 权重；
- **零外部费用默认模式**：`structure_rule` 全程纯本地（复用 `Markdig`/`PdfPig`/`jieba.NET`/`NamePhraseExtractor`），20,000 切片大库增量耗时 `< 2s`；
- **可选 LLM 摘要防爆预算**：仅在显式开启 `llm_contextual` 时调用小模型，带 `chunk_hash + structure_hash` 缓存与 Fail-Open 降级回 `structure_rule`。

### 5.2 分阶段实施与 A/B 验收门禁
- **Phase 1（1~2 天，零外部成本）**：落地 `IDocumentStructureAdapter` + `NovelStructureAdapter` + `ClassicsStructureAdapter` + `MarkdownStructureAdapter` + `RuleHeaderContextEnricher` + SQLite 3 列迁移。
  - 验收：选 1 个小说库 + 1 个古籍库影子重建，用 `benchmark-random-span.mjs`（Seed `20261231`）验证 `middle`/`tail` 桶与 `zero_overlap_semantic` 召回净提升，且 `exact_span` 零退化。
- **Phase 2（1~2 天）**：接入 `AdjacentChunkCompactor` 动态父窗口与可选 `parent_chunk_id` 显式父子切片。
- **Phase 3（可选）**：接入 `LlmContextualEnricher`（带哈希缓存与预算上限），冲击 `zero_overlap_semantic Hit@5 >= 93%`。
