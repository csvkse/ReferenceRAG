# 一体化分词、实体识别与图谱固化方案：深度可行性审查与性能架构评估

> 本文档对 [unified-lexical-ner-and-graph-curation-master-plan.md](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/docs/unified-lexical-ner-and-graph-curation-master-plan.md) 进行工程级可行性头脑风暴、并发/内存/边界压测推演、设计模式精炼，以及业界方案与本系统既有基础设施复用确认。

---

## 1. 综合可行性结论

**技术可行性高、落地风险可控、无需引入重型新外部中间件。**
方案的核心底座（`Microsoft.Data.Sqlite`、`jieba.NET`、`Microsoft.ML.OnnxRuntime`、`BERTTokenizers`、`Microsoft.Extensions.AI`、`AhoCorasickMatcher`）在当前仓库中均已就绪。只要在实现期解决好以下 **5 个隐蔽的逻辑与性能陷阱**，即可稳定支撑百万字级文档与高并发检索场景。

---

## 2. 头脑风暴：逻辑、性能与并发潜在欠缺（Stress-Test）

### 2.1 内存膨胀与缓存击穿（`CompiledRuleCache`）
- **潜在欠缺**：如果以 `(channel, kbId, docId, providerId)` 作为缓存键，一个知识库若有 2,000 篇文档，4 个渠道就会产生 $2000 \times 4 = 8000$ 份 `HashSet` / `AhoCorasickMatcher` 实例，造成巨大内存冗余；且规则更新时全量失效会引发并发冷启动重复编译（Cache Stampede）。
- **优化解法（享元模式 + 单飞加载）**：
  1. **享元共享（Flyweight）**：编译前先查 `curation_group_bindings` 索引，若目标 `docId` **没有挂载任何文档级规则**（99% 的文档如此），直接返回 `(channel, kbId, "*", providerId)` 的知识库级共享快照，零额外内存分配；
  2. **按库失效 + 单飞（Single-Flight）**：复用 `McpStatsCache` 的 `SemaphoreSlim` 门控与按 `kbId` 精确失效，防止并发请求同时重复编译同一套规则。

### 2.2 英文/代码专名的子串误匹配（`AhoCorasickMatcher` 边界陷阱）
- **潜在欠缺**：纯字符级 AC 自动机在遇到英文或代码专名时，会把 `JavaScript` 中的 `Java`、`TaskCompletionSource` 中的 `Task` 当成独立实体命中，污染技术文档图谱与 FTS5 token。
- **优化解法**：在 `AhoCorasickMatcher` 命中回调中增加 **ASCII 词边界断言**——当匹配词首/尾为 ASCII 字母或数字时，校验其左右相邻字符不得同为 `[A-Za-z0-9_]`（中文字符则无需此限制）。

### 2.3 长文档滑窗推理的坐标偏移与重复计数（`INerProvider`）
- **潜在欠缺**：`OnnxNerProvider` / `LlmNerProvider` 受 512 tokens 或上下文长度限制，必须对长段落做带重叠（Overlap）的滑窗切分；若不合并重叠区间，同一实体会在重叠区被抽两次，导致阅读器坐标错位和图谱频次虚高。
- **优化解法（模板方法模式）**：抽象 `SlidingWindowNerProviderBase`，统一处理 `ChunkWithOverlap → LocalOffsetToGlobalOffset → 重叠 Span 去重（保留高置信度/最长区间）`，所有远端或大模型 Provider 只需实现单块推理。

### 2.4 规则变更后的「图谱就地更新 vs 重建」一致性
- **潜在欠缺**：用户新增一条 `alias`（`段誉笑 → 段誉`）后期望立刻看到图谱变化，但全量重建耗时数秒到数十秒。
- **优化解法**：`ApplyCurationRulesInPlaceAsync` 直接在 `graph.db` 执行事务级 SQL 归并（将 `段誉笑` 的边重指向 `段誉` 并合并权重，删除 `段誉笑` 节点），实现毫秒级就地生效；同时持久化规则确保下次全量重建依然一致。

### 2.5 `CatalogStore` 与 `graph.db` 的并发写锁
- **潜在欠缺**：Agent 批量策展写 `CatalogStore` + 就地更新 `graph.db` 时，若后台正好在跑图谱索引，可能触发 SQLite `database is locked`。
- **优化解法**：统一复用 `SqliteGraphStore` 的 `SemaphoreSlim` 写锁与 WAL 模式，就地更新与后台建图按 `kbId` 串行协调。

---

## 3. 设计模式精炼全景（在原方案基础上的强化）

| 模式 | 强化组件 | 解决的痛点 |
|---|---|---|
| **享元模式 (Flyweight)** | `CompiledRuleCache`（`docId = "*"` 共享快照） | 消除数千篇文档无特例规则时的内存复制爆炸 |
| **模板方法模式 (Template Method)** | `SlidingWindowNerProviderBase` | 统一滑窗切块、全局字符偏移还原与重叠 Span 去重 |
| **单飞装饰器 (Single-Flight)** | `CompiledRuleCache` 并发编译门控 | 规则热更新瞬间防缓存击穿 |
| **策略 + 责任链** | `IGraphEntityExtractionStrategy` + 8 类规则链 | 多后端切换与确定性规则执行顺序 |
| **适配器模式** | `INerLabelAdapter` + `CompiledRuleSetAdapter` | 屏蔽 BIO/SpaCy/Jieba/LLM 标签差异 |
| **状态机模式** | `NerProviderStateMachine` & `CurationRuleStatus` | 模型/外部服务熔断降级 & 规则 `Active/Shadowed/ConflictBlocked` 可观测 |

---

## 4. 业界主流方案与现有基础设施复用核对

### 4.1 业界主流参考
- **Microsoft Presidio (`AnalyzerEngine` + `DenyList`)**：统一编排多识别器、置信度融合与拒绝名单；本方案的 `INerProvider` + `CurationRuleNerDecorator` 与其职责高度一致。
- **SpaCy + `gliner-spacy` + `spacy-llm`**：高速本地模型（GLiNER-ONNX）主干 + 低置信度片段级联 LLM 兜底，对应本方案的 `CascadeHybridProvider`。
- **LightRAG HITL Canonicalization + ServiceNow Dictionary Overrides**：独立 Sidecar 覆写层 + 作用域优先级（$\text{Document} \succ \text{KB} \succ \text{Global}$）+ `Cannot-Link` 防误并守卫。

### 4.2 本系统可零成本复用的基础设施（已验证存在）
- **NuGet 依赖**（[Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props)）：`Microsoft.ML.OnnxRuntime` (`1.24.4`)、`BERTTokenizers` (`1.2.0`)、`Tokenizers.HuggingFace` (`3.23.1`)、`jieba.NET` (`0.42.2`)、`Microsoft.Extensions.AI` (`10.10.0`)、`LLamaSharp` (`0.30.0`)、`Microsoft.Data.Sqlite` (`10.0.12`)。
- **已有业务/架构组件**：
  - `McpStatsCache`（30s TTL + `SemaphoreSlim` 单飞模式范本）
  - `McpInputAdapters` & `McpCatalogRegistry`（入参适配 & 组合模式权限目录）
  - `SqliteGraphStore`（`SemaphoreSlim` 锁、Top-N 度数裁剪与章节配额）
  - `GraphController.BenchmarkStrategies`（纯内存沙箱对比评测范本）
  - `AhoCorasickMatcher`（后端 `O(N)` 扫描）& `EntityTrieMatcher`（前端阅读器匹配）

---

## 5. 最终落地优先级建议

1. **优先实施（高性价比、立竿见影）**：`CatalogStore` 规则分组与作用域表 + 享元 `CompiledRuleCache` + 8 类规则链 + `TokenizeLexical` 与 `EntityNerExtractor` 接入 + `origin` 抗重建固化 + `/ner-curation` 全局配置与试跑页。
2. **随后增强（精度跃升）**：基于系统已有的 `OnnxRuntime` + `BERTTokenizers` 落地 `OnnxNerProvider`（Chinese BERT / GLiNER-ONNX）与 `CascadeHybridProvider`，并在评测台跑分对比。
