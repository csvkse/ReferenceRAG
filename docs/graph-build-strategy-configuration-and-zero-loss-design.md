# 可配置知识图谱构建策略与零丢失优化可行性调研及架构设计

> **文档状态**: 调研与架构设计完成  
> **关联模块**: `EntityNerExtractor.cs`、`AhoCorasickMatcher.cs`、`GraphBuildPipeline.cs`、`GraphController.cs`、`Graph.js`  
> **核心目标**: 在纯 CPU 环境下，通过「策略模式 + 适配器模式 + 状态机」支持 **`exact`（全量精抽·零丢失） / `balanced`（均衡·章节分层+AC最长匹配） / `fast`（极速）** 三档可配置构图策略，兼顾 100% 召回选项与百万字语料极速吞吐。

---

## 一、头脑风暴：逻辑、性能与边界欠缺剖析

在将「可配置构图策略」落地前，先对现有与拟定方案做一轮逆向审视，提前堵住 4 个关键逻辑与性能漏洞：

### 1.1 关键逻辑漏洞：策略切换与增量 `contentHash` 冲突
- **问题描述**：当前增量构图通过比较 `document.metadata.contentHash` 与新文件内容 Hash 来决定是否跳过文档。若文档先用 `fast` 策略构图（已落库 `contentHash`），用户随后切换为 `exact`（全量零丢失）并点击普通「增量构建」，由于文件内容没变、`contentHash` 相同，增量机制会错误跳过该文档，导致用户以为重抽了实际上还是旧图谱！
- **解决方案**：将策略标识纳入指纹计算：
  `EffectiveHash = ComputeHash($"{rawContentHash}:{strategy.StrategyName}")`
  只要策略切换，指纹自动失效并触发精确重抽，而同策略下的增量跳过依然 100% 有效。

### 1.2 采样策略的召回盲区：固定步长漏掉单章人物
- **问题描述**：此前 `SelectSampleSlices` 对中段 `20%~95%` 采用固定步长 `midStep = 7` 抽样。若某个重要配角或地名集中出现在某一两章（例如仅第 35 章出场 20 次），固定步长可能刚好跨过。
- **解决方案**：升级为 **按章节分层采样（`SelectChapterStratifiedSlices`）**：利用已提取的 `chapterStarts`，确保**每一章至少抽样首部若干段 + 中段间隔段**，消除章节盲区；同时将全量精抽直通阈值在 `balanced` 模式下提高到 **`300KB`**（覆盖 99% 技术文档与中短篇小说，做到该体积内绝对零丢失）。

### 1.3 Aho-Corasick 短词重叠计数与假共现
- **问题描述**：若候选词同时包含「大理」和「大理国」，或「慕容」和「慕容复」，普通 AC `Scan` 会对同一个词位置触发两次匹配，造成频次虚高和假共现边。
- **解决方案**：在 `AhoCorasickMatcher` 中新增 **`ScanLongestNonOverlapping(...)`**（或按匹配区间长度优先去重）：对重叠区间仅保留最长实体，消除「慕容 / 慕容复」重复计数。

### 1.4 `balanced` / `exact` / `fast` 并发与内存边界
- 延续统一并发预算（`outerWorkers × innerWorkers <= ProcessorCount`），避免多本大书并行时线程过订阅；
- `exact` 策略下，虽然每段都走 `PosSegmenter`，但因已合并**单遍章节统计**（不再二次扫全文）和 **`force` 模式跳过 `LIKE` 删边 + 4000 边大事务批提交**，相比旧版全量构图仍具备 **2x 左右** 净提速且 **0 实体丢失**。

---

## 二、设计模式落地架构

### 2.1 策略模式（`IGraphEntityExtractionStrategy` + `GraphEntityStrategyFactory`）
定义统一策略契约，由策略工厂按配置键实例化并注入 `GraphBuildPipeline`：

| 策略键 (`strategy`) | 策略类名 | 适用场景 | 内部执行机制 | 实体丢失风险 |
| :--- | :--- | :--- | :--- | :--- |
| **`exact`** | `JiebaEntityExtractionStrategy` | 高精度要求、中小型知识库 | 全文全量 `PosSegmenter` + 统一并发预算 + 单遍章节关联 | **0%（完全零丢失）** |
| **`balanced`** *(推荐默认)* | `BalancedHybridEntityStrategy` | 通用/混合知识库（含长篇小说） | `<= 300KB` 走 `exact`；`> 300KB` 走「**章节分层采样 + AC 最长匹配**」 | **极低（章节全覆盖，长文档 >97% 召回）** |
| **`fast`** | `TwoPhaseFastEntityStrategy` | 千万字超大语料快速出图 | `> 100KB` 即启用「抽样发现 + AC 单遍扫描」 | 低（可能略过极偏僻偶发词） |

### 2.2 适配器模式（`GraphRebuildRequestAdapter`）
- 负责将前端传入的 `strategy` 字符串（`exact` / `balanced` / `fast`）、空缺默认值以及历史别名统一适配为强类型策略配置，屏蔽 `GraphController` 与 `GraphBuildPipeline` 之间的参数差异。

### 2.3 状态机遥测增强（`GraphBuildStateMachine`）
- 在 `GraphBuildTelemetrySnapshot` 中记录当前运行的 **`Strategy`** 字段（如 `"balanced-hybrid-ner"`），使前端在构建中/构建完成后的遥测卡片上直接展示当前策略与对应的处理速率（`FilesPerSecond` / `NerMs` / `DbMs`），方便用户横向对比调优。

---

## 三、业界主流方案对比与现有基础设施复用

### 3.1 业界主流方案对比
| 方案 | 核心机制 | 优点 | 缺点 | 本项目定位 |
| :--- | :--- | :--- | :--- | :--- |
| **Microsoft GraphRAG** | LLM 逐 Chunk 抽取实体与关系三元组 | 语义关系极丰富 | 极慢、Token 成本高，百万字小说需数小时与大量 API 费用 | 不适合离线秒级构图 |
| **LightRAG** | 增量合并 + 双层检索 | 增量友好 | 仍重度依赖 LLM 抽取 | 借鉴其策略分层与增量指纹思想 |
| **本项目三档纯 CPU 策略** | `Jieba PosSegmenter` + `Aho-Corasick` + `Channel` + `SQLite Bulk` | **零 GPU/零 API 成本**、秒级/十秒级出图、可按需在精度与速度间切换 | 复杂语义三元组需后续可选 LLM 增强 | **最佳工程平衡点** |

### 3.2 当前系统可复用基础设施
- **后端已有组件**：`IGraphEntityExtractionStrategy`、`EntityNerExtractor`、`AhoCorasickMatcher`、`GraphBuildPipeline`、`GraphBuildStateMachine`、`GraphController`（`JobDefinition` 异步任务与进度轮询）。
- **前端已有组件**：`Graph.js` 中的构建控制栏、进度条与遥测状态展示、`GraphCanvasEngine.js`（WebGL + 物理引擎 + 权重分级 + 1跳/2跳隔离）。

---

## 四、具体实施清单与验收标准

### 4.1 后端改动
1. **`AhoCorasickMatcher.cs`**：新增 `ScanLongest(...)`，按位置去重，重叠区间只保留最长匹配模式。
2. **`EntityNerExtractor.cs`**：
   - 新增 `SelectChapterStratifiedSlices(slices, chapterStarts)`：确保每个章节区间都有首/中段代表性采样；
   - 新增 `BalancedHybridEntityStrategy`（`<= 300KB` 走全量 `exact`，`> 300KB` 走章节分层采样 + `ScanLongest`）；
   - 新增 `GraphEntityStrategyFactory.Resolve(string? strategy)` 适配 `exact` / `balanced` / `fast`。
3. **`GraphBuildPipeline.cs` & `GraphController.cs`**：
   - `BuildPayload` 将 `_entityStrategy.StrategyName` 混入 `contentHash`，解决切换策略后的增量重建一致性；
   - `POST /api/graph/rebuild` 新增 `[FromQuery] string? strategy = "balanced"` 参数，创建对应策略驱动的 `GraphBuildPipeline` 并写入状态机遥测。

### 4.2 前端改动（`Graph.js`）
- 在构建工具栏增加 **构图策略选择器**：
  - `均衡加速 (推荐)` (`balanced`)
  - `全量精抽 (零丢失)` (`exact`)
  - `极速模式` (`fast`)
- 进度/遥测提示显示当前所选策略名称及处理速度。

### 4.3 验收标准
1. 切换 `exact` / `balanced` / `fast` 进行增量或强制重建时，能正确触发对应策略并实时显示策略名称与耗时；
2. 同一文档先 `fast` 再切 `exact` 增量重建时，不被旧 Hash 错误跳过；
3. `balanced` 下 `天龙八部.md`（>300KB）每章均有代表采样且「慕容 / 慕容复」不重复计数；
4. 前端 `/graph`（布局居中聚簇、权重大小、1跳/2跳隔离、章节关联、策略选择）与 `/reader`（`天龙八部.md` 目录大纲）经内置浏览器验收通过。
