# 「全部知识库」构图作用域守卫与图谱策略基准测试模块设计方案

> **文档状态**: 调研与方案设计完成  
> **关联模块**: `Graph.js`、`GraphController.cs`、`EntityNerExtractor.cs`、`GraphBuildPipeline.cs`  
> **调研目标**:  
> 1. 在「全部知识库（聚合统计）」视图下隐藏图谱构图与手动写操作控件，防止误操作覆盖或触发 `scope_required` 报错；  
> 2. 在知识图谱页面新增「策略基准测试（Benchmark）」沙箱模块，支持选择单篇文档横向对比 `exact` / `balanced` / `fast` 三档策略的构建速度、吞吐量与实体召回差异。

---

## 一、需求 1：「全部知识库」视图隐藏构图与写操作控件

### 1.1 现状问题与风险
- 在 [Graph.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js#L44-L53) 中，当用户选择 `全部知识库 (聚合统计)`（`selectedKbId === '__all__'`）时，`getActiveKbId()` 返回 `undefined`。
- 而后端 [GraphController.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Host/ReferenceRAG.ApiHost/Controllers/GraphController.cs#L83) 对写接口实行严格单库作用域校验（`缺省作用域直接 400`），且不同知识库应保留各自独立的构图策略配置，不应该在全局聚合视图下误触发重建或覆盖。

### 1.2 改造方案
- 在 [Graph.js](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Business/ReferenceRAG.Business/wwwroot/app/views/Graph.js#L636-L690) 中增加作用域门禁 `isAllScope = computed(() => selectedKbId.value === '__all__')`：
  - 当 `isAllScope === true` 时：**隐藏**「+ 手动干预实体/关系」、策略下拉框（`均衡加速 / 全量精抽 / 极速模式`）、「增量重建」与「强制全量」按钮，仅保留统计刷新的「刷新」按钮，并展示轻量提示标签 `全部知识库为聚合只读视图，切换至具体知识库后可执行构图与编辑`。
  - 当切换至具体物理知识库时，自动恢复展示构图策略与重建按钮。

---

## 二、需求 2：知识图谱策略基准测试模块（Strategy Benchmark Sandbox）

### 2.1 头脑风暴：可行性、逻辑与性能边界剖析

1. **不能污染正式图谱数据库（沙箱隔离）**：
   - 基准测试绝不能调用 `SqliteGraphStore.Upsert...` 或 `ClearAllAsync`，全程只在内存执行 `ExtractDetailed(...)` 并统计结果，测完即释放。
2. **多策略必须「串行」评测，严禁并行跑三档策略**：
   - **性能测算陷阱**：由于 `exact` / `balanced` / `fast` 内部本身都会使用多核并行（`Parallel.For`），如果同时并行跑三个策略，CPU 会发生严重线程争抢，导致测出来的耗时完全失真！
   - **正确做法**：先执行 1 次文本提取与章节识别（共享基准预处理，消除磁盘 I/O 波动），然后按 `exact -> balanced -> fast` **顺序串行**运行并分别用独立 `Stopwatch` 计时。
3. **安全性：文档路径必须在所属知识库连接器白名单内**：
   - 后端接收 `{ kbId, documentId }` 时，必须通过 `_catalogStore.GetConnectorsByKnowledgeBaseAsync(kbId)` + `ConnectorGraphSourceAdapter` 枚举匹配合法的 `GraphBuildSourceItem`，**严禁直接对用户传入的任意路径 `File.OpenRead`**，彻底杜绝路径穿越漏洞。
4. **首屏零资源占用**：
   - 与「可视化关系图谱」一致，基准测试卡片在 `/graph` 页面**默认折叠**，仅在用户展开并点击「开始对比测试」时才发起请求，不影响页面打开速度。

### 2.2 设计模式落地
- **策略模式（复用 `GraphEntityStrategyFactory`）**：直接循环调用 `GraphEntityStrategyFactory.Resolve(key)` 获取 `exact`、`balanced`、`fast` 策略实例，保证测试结果与真实构图管线 **100% 同源等价**。
- **适配器模式（`BenchmarkDocumentAdapter`）**：复用 `ConnectorGraphSourceAdapter` 将选中知识库内的文档标识安全适配为只读文本流与章节偏移数组 `chapterStarts`。
- **状态机（`idle -> running -> completed | error`）**：前端测试面板清晰流转状态，防止测试未结束时重复点击触发多次高 CPU 运算。

### 2.3 对比指标与业界参考
借鉴 RAG/NLP 评测框架（如 Ragas / GraphRAG Eval）的「**基线对照（Baseline vs Candidate）**」思想，以 `exact`（全量精抽）作为 100% 召回基线，输出如下对比矩阵：

| 对比字段 | 含义与计算方式 | 业务价值 |
| :--- | :--- | :--- |
| **`strategy` / `label`** | 策略标识（`exact` / `balanced` / `fast`） | 明确配置档位 |
| **`nerMs`** | 纯实体+共现+章节关联耗时（毫秒） | 衡量构图速度 |
| **`speedupVsExact`** | `exactMs / currentMs`（如 `3.8x`） | 直观展示提速倍数 |
| **`charsPerSecond`** | 文档字符数 / 耗时 | 评估大文档吞吐率 |
| **`entityCount` / `cooccurrenceCount` / `chapterEdgeCount`** | 抽出的实体数、共现边数、章节关联边数 | 对比图谱丰富度 |
| **`recallVsExact`** | 以 `exact` 实体集合为分母的召回重合率（`%`） | **量化是否存在实体丢失** |
| **`missedEntities`** | 相对 `exact` 漏掉的高频实体 Top-10 列表 | 让用户直观看到漏了哪些词、值不值得用加速模式 |
| **`topEntities`** | 各策略抽出的 Top-12 高频实体预览（含频次） | 校验核心实体是否一致 |

---

## 三、当前系统可复用基础设施与接口契约

### 3.1 可复用基础设施
- **文档枚举与提取**：`ConnectorGraphSourceAdapter`、`DocumentExtractorRouter.CreateDefault()`、`MarkdownTocStrategy`、`NovelChapterTocStrategy`。
- **策略执行引擎**：`GraphEntityStrategyFactory`、`EntityNerExtractor`、`AhoCorasickMatcher`。
- **前端组件**：`Graph.js` 中已有的 `kbOptions`、`visualDocOptions`（可复用为测试文档下拉数据源）以及 Naive UI 的 `n-data-table`、`n-tag`、`n-card`。

### 3.2 新增后端接口契约（`GraphController.cs`）
- **端点**：`POST /api/graph/benchmark`
- **请求体**：
  ```json
  {
    "kbId": "2e3ee772f3e14a7d",
    "documentId": "/app/sources/smoke/天龙八部.md",
    "strategies": ["exact", "balanced", "fast"]
  }
  ```
- **响应体**：
  ```json
  {
    "kbId": "2e3ee772f3e14a7d",
    "documentId": "/app/sources/smoke/天龙八部.md",
    "title": "天龙八部",
    "charCount": 1248500,
    "lineCount": 24996,
    "chapterCount": 52,
    "extractMs": 14,
    "results": [
      {
        "strategy": "exact",
        "strategyName": "jieba-pos-ner",
        "nerMs": 4820,
        "speedupVsExact": 1.0,
        "charsPerSecond": 259024,
        "entityCount": 500,
        "cooccurrenceCount": 2000,
        "chapterEdgeCount": 612,
        "recallVsExact": 100.0,
        "missedEntities": [],
        "topEntities": [...]
      }
    ]
  }
  ```

---

## 四、验收标准
1. 在 `/graph` 页面选中「全部知识库（聚合统计）」时，构图策略下拉框、增量重建、强制全量与手动干预按钮均已隐藏；切回具体知识库后恢复显示；
2. 展开「🧪 构图策略对比测试（沙箱）」面板，选择具体知识库下的任意文档（如 `天龙八部.md` 或 `连城诀.md`）并点击「开始对比测试」，无需修改正式库即可在数秒内展示 `exact` / `balanced` / `fast` 三档耗时、提速倍数、召回率与差异实体；
3. 测试过程中与完成后，正式知识库的 `stats` 节点/边数保持完全不变（沙箱零污染）。
