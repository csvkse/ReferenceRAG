# 可插拔多后端实体识别（NER Provider）架构设计方案

> 本文档调研如何将 ReferenceRAG 的实体抽取能力重构为**可插拔的多后端 Provider 架构**，使其能够统一接入本地分词、本地 ONNX 模型、外部 NLP 微服务（SpaCy/HanLP/UIE）以及大小语言模型（LLM），并与前序「规则固化管理」无缝融合。

---

## 1. 可行性与系统基础设施复用评估

**完全可行，且与本系统既有设计高度同构。**

经核查当前仓库与 [Directory.Packages.props](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Directory.Packages.props)，系统在 Embedding 与 Rerank 领域已经验证了成熟的多后端架构，以下基础设施可直接复用：
1. **模型与加速底座**：已内置 `Microsoft.ML.OnnxRuntime`（`1.24.4` 含 CPU/CUDA/DirectML/OpenVINO）、`BERTTokenizers`（`1.2.0`）、`Tokenizers.HuggingFace`（`3.23.1`）以及 `LLamaSharp`（`0.30.0`），还有完整的显存调度与 `LazyModelServices` 懒加载机制。
2. **LLM 与 HTTP 通道**：已内置 `Microsoft.Extensions.AI`（`10.10.0`）与 `Microsoft.Extensions.Http`，可直接用于对接本地或云端 LLM、外部 REST NER 服务。
3. **策略接口基础**：[EntityNerExtractor.cs](file:///e:/WorkProject/CSharp/PrivateProject/Web/ReferenceRAG/Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Services/EntityNerExtractor.cs) 已定义了 `IGraphEntityExtractionStrategy` 策略接口，并在 `/graph` 提供了构图策略沙箱对比测试。

---

## 2. 拟支持的多后端 NER 提供者矩阵

| Provider 类型 | 代表后端/库 | 适用场景 | 优点 | 缺点 |
|---|---|---|---|---|
| **1. `JiebaLocalProvider`** | 内置 `jieba.NET` (`0.42.2`) | 零依赖兜底、超低配机器、极速构建 | 0~2 ms/段，无模型下载门槛 | 古文/领域词粘连噪声较多 |
| **2. `OnnxNerProvider`** | `OnnxRuntime` + `BERTTokenizers`（支持 Chinese BERT-NER / **GLiNER-ONNX**） | 默认主力（标准服务器/桌面端） | 序列标注上下文边界精准；GLiNER 支持零样本自定义标签 | 需加载 50~150 MB 模型，受 512 token 滑窗限制 |
| **3. `HttpRemoteNerProvider`** | 外部 REST 微服务（如 **SpaCy + Presidio**、**HanLP**、**PaddleNLP UIE**） | 已有专业 NLP 团队/独立 GPU 服务器场景 | 可复用 Python 生态顶级模型，解耦 .NET 进程内存 | 依赖网络 RTT 与外部服务可用性 |
| **4. `LlmNerProvider`** | `IChatClient`（本地 `LLamaSharp` 或 OpenAI 兼容 API） | 高价值精修、零样本复杂关系抽取 | 语义理解最强，可顺带输出实体描述与强语义关系 | 吞吐低、耗时高（200~800 ms/批） |
| **5. `CascadeHybridProvider`** | `Jieba / ONNX` + `LLM` 级联编排 | 生产最优平衡模式 | 主干 90% 文本走高速局部模型，仅低置信度/争议片段触发 LLM | 编排逻辑略复杂，需置信度阈值调优 |

---

## 3. 逻辑、性能与一致性短板分析

1. **多后端标签体系碎片化**：
   - Jieba 输出 `nr/ns/nt`，BERT BIO 模型输出 `B-PER/I-PER/B-LOC`，SpaCy 输出 `PERSON/GPE/ORG`，LLM 输出中文分类。若不统一适配，下游图谱存储与前端着色将彻底混乱。
2. **输入长度与并发瓶颈**：
   - BERT/GLiNER 有 512 tokens 长度限制，LLM 有上下文与并发配额限制；必须由 Provider 显式声明能力元数据（`MaxCharsPerChunk`、`MaxBatchSize`、`RequiresGpuLease`），由上层调度器统一做重叠滑窗切分（Sliding Window with Overlap）与批量并发控制。
3. **跨后端切换导致的规则失效风险**：
   - 用户在图谱固化了「停用词/防拆分/别名合并」规则后，若切换了 NER Provider（如从 Jieba 切换到 ONNX 或 SpaCy），用户期望已固化的优化依然生效。因此**规则固化层必须位于所有 Provider 之上（后置统一过滤），而非耦合在某一个 Provider 内部**。
4. **外部服务/模型异常导致建图雪崩**：
   - 当远程 HTTP 服务超时或本地 ONNX 模型未下载时，不能阻塞整个知识库索引或阅读器实体的加载，必须具备熔断与静默降级至 `JiebaLocalProvider` 的能力。

---

## 4. 基于设计模式的统一接入架构

```mermaid
flowchart TB
    Caller["调用方: GraphIndexingService / 阅读器实时抽取 / 评测沙箱"] --> Registry["INerProviderRegistry<br/>(Factory + Registry: 发现与路由)"]
    Registry --> Breaker["CircuitBreakerNerDecorator<br/>(Decorator + StateMachine: 熔断与自动降级)"]
    Breaker --> RuleWrap["CurationRuleNerDecorator<br/>(Decorator: 统一注入 8 类固化规则与 Cannot-Link)"]
    RuleWrap --> Provider{"具体 INerProvider 实现"}
    Provider --> P1["JiebaLocalProvider"]
    Provider --> P2["OnnxNerProvider (BERT / GLiNER)"]
    Provider --> P3["HttpRemoteNerProvider (SpaCy / HanLP / UIE)"]
    Provider --> P4["LlmNerProvider (OpenAI / LLamaSharp)"]
    Provider --> P5["CascadeHybridProvider (置信度级联)"]
```

### 4.1 统一契约与适配器模式（Adapter Pattern）
- **核心接口 `INerProvider`**：
  - `string ProviderId`（如 `"jieba"`, `"onnx-bert"`, `"http-remote"`, `"llm"`, `"cascade"`）
  - `NerProviderCapabilities Capabilities`（`MaxCharsPerRequest`, `SupportsBatch`, `SupportsCustomLabels`, `SupportsConfidence`）
  - `Task<IReadOnlyList<NerSpanResult>> ExtractAsync(NerExtractRequest request, CancellationToken ct)`
- **标签与协议适配器（`INerLabelAdapter`）**：
  - 将 `B-PER/I-PER`（BIO 合并）、`nr/ns/nt`、`PERSON/GPE/FAC` 等外部标签统一映射为 ReferenceRAG 标准类型（`person` / `location` / `org` / `term`）及统一结构 `NerSpanResult(Name, Type, StartOffset, EndOffset, Confidence)`。

### 4.2 策略模式（Strategy Pattern）
支持按知识库或运行场景配置路由策略（`INerRoutingStrategy`）：
- **`SpeedFirstStrategy`**：固定走 `JiebaLocalProvider`（适合百万字快速预览或实时兜底）；
- **`LocalQualityStrategy`**：优先 `OnnxNerProvider`，未配置模型时回退 Jieba；
- **`CascadePrecisionStrategy`**：`OnnxNerProvider`（或 `Jieba`）首轮抽取，仅将 `Confidence < threshold` 或零命中长段路由给 `LlmNerProvider` 复核；
- **`PinnedProviderStrategy`**：绑定用户显式选定的外部 HTTP 或特定模型 Provider。

### 4.3 装饰器模式（Decorator Pattern）
1. **`CurationRuleNerDecorator`**：包裹任意 `INerProvider`，在 Provider 返回原始 `NerSpanResult` 后，统一执行「强拆 → 防拆分锁定 → 词缀剥离 → 停用词过滤 → 防合并守卫 → 别名归一化 → 白名单补充」，**保证切换任何后端，规则固化结果 100% 继承**。
2. **`CircuitBreakerNerDecorator`**：统计连续失败/超时次数，达到阈值自动熔断并在冷却期内直接将流量路由给兜底 `JiebaLocalProvider`，同时记录降级原因供系统诊断面板展示。

### 4.4 状态机模式（State Machine Pattern）
每个 `INerProvider` 实例维护明确的生命周期状态：
- **`Uninitialized`** → **`Loading`**（加载 ONNX 权重 / 探测远程 `/health`）→ **`Ready`**（正常服务）
- 运行异常时切换至 **`Degraded`**（熔断期，流量转兜底 Provider，定时半开探测恢复）或 **`Unavailable`**（模型缺失/配置禁用）
- 显存紧张时由 `ModelManager` 触发 **`Unloaded`**（释放 ONNX/LLM 显存，下次调用按需懒加载）。

---

## 5. 配置与系统集成建议

1. **配置契约（`Settings -> KnowledgeGraph -> NerProvider`）**：
   - 支持配置默认 Provider、远程 HTTP 端点（URL + Header/Auth + Timeout）、ONNX 模型路径、LLM 精修置信度阈值（默认 `0.75`）与降级开关。
2. **知识库级覆盖**：
   - 允许不同知识库选择不同 Provider（例如：技术源码库使用 `Jieba + 白名单`，文学/法律精读库使用 `OnnxNerProvider` 或 `CascadeHybridProvider`）。
3. **沙箱评测无缝复用**：
   - 现有 `/graph` 页面的「构图策略对比测试（沙箱）」可直接把各 `INerProvider` 作为参赛选手纳入横向评测，直观对比不同后端的耗时、吞吐与实体质量。
