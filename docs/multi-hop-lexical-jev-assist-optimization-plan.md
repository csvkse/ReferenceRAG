# ReferenceRAG 多跳词法检索与可选 JEV 辅助优化方案

> **版本**：v1.0  
> **日期**：2027-01-01  
> **适用范围**：ReferenceRAG（`KnowledgeBaseSearchService`、`SearchPipelinePhase`、`CognitiveEvidenceEvaluatorFactory`、`JevSystemOneEvidenceAdapter`、`SearchTraceRingBuffer`）  
> **前置基线**：已完成跨库 RRF 归一、长句融合权重均衡（`0.42/0.58`）、按 `specId` 401 熔断、`OpenAiApi` 重排路由修复、4 项调用链路追踪升级，以及 `pfd71` 上 SiliconFlow + TypeSafe AI JEV（经代理 ~600ms）全链路实测。

---

## 1. 背景与实测问题

在 100% 完整向量覆盖的 3 个典籍库（易经易学、中医古籍、道家道教）上，使用 `scripts/benchmark-random-span.mjs`（Seed `20261231`，`0 errors / 0 partial / 0 leaks`）完成了 **A（词法 `lexical`）vs B（向量 `semantic`）vs C（综合 `auto`）** 三臂配对对照：

| 场景 | 模式 | Hit@1 | Hit@3 / Hit@5 | MRR | P95 ms |
|---|---|---:|---:|---:|---:|
| **精确原文 (`exact_span`)** | `lexical` | 75.0% | **100.0%** | 0.8750 | 771 ms |
| | `semantic` | **100.0%** | **100.0%** | **1.0000** | 1361 ms |
| | `auto` | 75.0% | **100.0%** | 0.8750 | 1171 ms |
| **不重合语义 (`zero_overlap_semantic`)** | `lexical` | 58.3% | **66.7%** | 0.6250 | **801 ms** |
| | `semantic` | 75.0% | 79.2% | 0.7583 | 1395 ms |
| | `auto` | **87.5%** | **87.5%** | **0.8750** | 1312 ms |

### 核心痛点
1. **纯词法在不重合语义下存在 33.3% 漏召回**：当用户提问与原文缺乏字面重合时，单跳 BM25 无法仅靠字面召回目标切片。
2. **传统多跳词法缺少精准“闸门”**：
   - 无条件多跳会导致延迟成倍上升，并把无关桥接实体引入候选池造成精度漂移；
   - 仅靠 BM25 统计分数难以区分“字面高分但语义跑偏”与“真正回答了问题的证据”。
3. **现有 JEV 底座尚未闭环接入多跳词法主链路**：
   - 源码已具备 `JevSystemOneClient`、`JevDecisionEngine`、`JevSystemOneEvidenceAdapter`（`CognitiveLexicalBackend.Jev`）与 `SearchPipelinePhase`（Hop 0 认知判定），且在 `pfd71` 上经代理实测 `test-systemone` 耗时 **644 ms**、`test-cognitive-backend (Jev)` 耗时 **602 ms**（正例 `53.0%` 通过、负例 `1.0%` 拒收），但尚未在多跳词法与跨库主链路中形成受控的可选增益闭环。

---

## 2. 总体架构与核心设计

### 2.1 设计原则（适配器 + 策略模式解耦）
1. **策略与适配器彻底解耦**：`KnowledgeBaseSearchService` **不直接依赖** `JevSystemOneClient` 或 `IJevDecisionEngine`，而是只依赖抽象策略接口 `IMultiHopAssistStrategy`（由 `IMultiHopAssistStrategyFactory` 按配置/请求动态解析），便于后续无缝替换为本地 ONNX、小模型 LLM、规则统计或空实现。
2. **严格可选（Opt-in）**：默认解析为 `NoOpMultiHopAssistStrategy`（零开销直通）；仅在配置开启或请求级指定 `UseAssist` 时才切入具体适配器，确保普通精确查词继续保持 `< 650ms` 零额外开销。
3. **Fail-Open 零阻断**：任意适配器超时（默认 `1500ms` 预算）、熔断或网络异常时，由统一装饰器/网关自动降级为 `NoOp` 兜底，不抛错、不丢已有词法结果。
4. **一跳定生死（Bounded Hops）**：最多执行 Hop 0 → Hop 1 两跳，避免多跳递归发散。

### 2.1.1 适配器与策略模式分层结构

```csharp
// 1. 统一策略接口（Core 层，零外部模型依赖）
public interface IMultiHopAssistStrategy
{
    string Name { get; } // "none" | "jev" | "cross_encoder" | "llm_small" | "statistical"
    bool IsAvailable { get; }

    /// <summary>Hop 0 证据充分度判定：决定早停或续跳</summary>
    Task<Hop0GateDecision> EvaluateHop0Async(Hop0GateContext ctx, CancellationToken ct);

    /// <summary>Hop 1 桥接词/实体剪枝：返回 Top N 跳转方向</summary>
    Task<IReadOnlyList<BridgeTermCandidate>> RankBridgeTermsAsync(
        string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct);
}

// 2. 策略解析工厂（按配置/请求级覆写动态路由，内置熔断与 Fail-Open 回退）
public interface IMultiHopAssistStrategyFactory
{
    IMultiHopAssistStrategy Resolve(string? requestedProvider = null);
}
```

| 适配器实现 | 适用场景 | 替换成本 |
|---|---|---|
| `NoOpMultiHopAssistStrategy`（默认） | 关闭多跳辅助，零额外延迟直通 | 内置默认 |
| `JevMultiHopAssistAdapter`（本期首选） | 复用 `JevSystemOneEvidenceAdapter` + `IJevDecisionEngine`，~600ms 极速概率判定 | 实现接口并注册 DI |
| `CrossEncoderMultiHopAssistAdapter`（预留） | 复用现有 `IRerankService`（本地 ONNX / SiliconFlow Rerank）做 Hop 0 充分度判定 | 零改动主链路 |
| `SmallLlmMultiHopAssistAdapter`（预留） | 任意 OpenAI 兼容小模型（如 Qwen2.5-7B）做语义判定与桥接词生成 | 零改动主链路 |
| `StatisticalMultiHopAssistStrategy`（预留） | 纯本地 BM25 分差/熵值启发式规则，0 外部网络开销 | 零改动主链路 |

### 2.2 状态机流转设计

```mermaid
flowchart TD
    Q["用户查询 Query"] --> H0["Hop 0: 词法快速召回 (FTS5/BM25, ~50ms)"]
    H0 --> G0{"是否启用可选 JEV 辅助?<br/>(Config & Circuit Closed)"}
    G0 -- "否 / 熔断" --> R["直接进入融合与重排"]
    G0 -- "是" --> J0["JEV Hop 0 认知证据判定<br/>评估 Top 3 候选 Noul 充分度"]
    J0 --> D0{"最高 Noul >= 0.65?"}
    D0 -- "是 (证据充分)" --> ES["早停 (EarlyStop)<br/>直接进入重排返回"]
    D0 -- "否 (证据不足)" --> EX["Hop 1 桥接扩展<br/>提取 Top 候选关联实体/子概念"]
    EX --> J1["JEV Choice 桥接方向剪枝<br/>仅保留 Top 1-2 高相关桥接词"]
    J1 --> H1["Hop 1 二次词法召回 + 可选向量补漏"]
    H1 --> M["合并去重 -> RRF 融合 -> Rerank 重排"]
```

### 2.3 三大核心机制

#### 机制 A：Hop 0 证据充分度早停/续跳闸门
- **输入**：原始 `Query` + Hop 0 词法召回的 Top 3 候选摘要（截断至每条 280 字，控制 Token 与延迟）。
- **判定**：复用 `JevSystemOneEvidenceAdapter.EvaluateAsync`，并发/批量获取 Top 3 的 `Noul` 概率分：
  - `maxNoul >= HighConfidenceThreshold`（默认 `0.65`）：标记 `EarlyStopped = true`，直接结束词法扩跳；
  - `maxNoul < LowConfidenceThreshold`（默认 `0.35`）：判定词法初筛证据不足，触发 Hop 1 扩展；
  - 介于 `[0.35, 0.65)`：按配置决定是否触发轻量 Hop 1（默认在 `auto` 模式下交给向量通道补足，在纯 `lexical` 模式下触发 Hop 1）。

#### 机制 B：Hop 1 桥接词/实体剪枝
- 从 Hop 0 命中的 Top 5 切片中提取高频实体/概念短语（去停用词与已包含在原 Query 中的词，取 Top 6 候选桥接词）。
- 调用 `JevDecisionEngine` 的 `choice` 能力对候选桥接词做一次相关性排序，**仅保留概率最高的 1~2 个桥接方向**构造 Hop 1 子查询，防止“越跳越偏”。

#### 机制 C：超时、熔断与降级兜底
- 复用按组件隔离的冷却熔断器（参考 `KnowledgeBaseSearchService._specCircuitBreakers`）：
  - `401 / 403 / 451`（鉴权或地区限制）：冷却 **5 分钟**，避免重复阻塞；
  - 超时或 `5xx`：连续失败 3 次后冷却 **60 秒**；
- 所有降级均写入 `DegradationCauses[]`（`phase = "cognitive.jev"`），不覆盖向量或重排的降级原因。

---

## 3. 代码级改动清单与接口契约

| 模块 | 目标文件 | 改动内容 |
|---|---|---|
| **配置契约** | `Core/.../Config/ObsidianRagConfig.cs`（`SystemOneConfig` / `CognitiveLexicalConfig`） | 增加 `EnableMultiHopGate`（默认 `false`）、`HighConfidenceThreshold`（`0.65`）、`LowConfidenceThreshold`（`0.35`）、`Hop0EvalTopK`（`3`）、`MaxHop1BridgeTerms`（`2`）、`JevHopTimeoutMs`（`1500`） |
| **JEV 桥接剪枝** | `Infrastructure/.../Features/Cognitive/IJevDecisionEngine.cs` & `JevDecisionEngine.cs` | 新增 `RankBridgeTermsAsync(string query, IReadOnlyList<string> candidates, int topN, CancellationToken ct)`，基于 `choice` 概率返回 Top N 桥接词 |
| **多跳词法编排** | `Business/.../Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs` | 在 `kb.recall` 与 `fusion.rrf` 之间接入可选 `JevMultiHopGate`：仅当 `EnableMultiHopGate == true` 且 JEV 熔断器关闭时执行 Hop 0 判定与 Hop 1 扩展，合并去重后送入融合与重排 |
| **检索请求开关** | `Business/.../Features/KnowledgeBase/Services/KnowledgeBaseSearchContracts.cs` | `KnowledgeBaseSearchRequest` 新增可选 `bool? UseJevAssist = null`（请求级覆写，便于 A/B 对照测试） |
| **链路追踪埋点** | `Business/.../Features/KnowledgeBase/Services/KnowledgeBaseSearchService.cs` & `SearchTraceRingBuffer.cs` | 新增 `cognitive.jev.hop0`、`cognitive.jev.bridge`、`kb.recall.hop1` 三个 Span；在 `PhaseStats` 中独立聚合 `cognitive` 阶段 `Count/ErrorCount/P50/P95` |

---

## 4. 调用链路追踪（Tracing）埋点规范

所有 JEV 辅助决策必须全量接入现有 `TimingChain` 与 `SearchTraceRingBuffer`：

1. **`cognitive.jev.hop0` Span**：
   - `Attributes`：`evalCount`、`maxNoul`、`decision`（`early_stop` | `expand_hop1` | `fallback` | `circuit_open`）。
2. **`cognitive.jev.bridge` Span**：
   - `Attributes`：`candidateTermsCount`、`selectedTerms`（脱敏/截断）、`topProbability`。
3. **`kb.recall.hop1` Span**：
   - `Attributes`：`addedCandidates`（相对 Hop 0 新增去重候选数）、`kbId`。
4. **多因降级记录**：
   - JEV 超时/异常/熔断写入 `DegradationCauses[]`（`Phase: "cognitive.jev"`, `Code: "jev_timeout" | "jev_circuit_open" | "jev_error"`），不影响 `DegradationReason` 兼容性。

---

## 5. 分阶段实施与 A/B 验收计划

### Phase 1：Hop 0 闸门与单测（1~2 天）
- 实现配置项、`UseJevAssist` 请求开关与 Hop 0 `Noul` 判定及早停逻辑；
- 补充单元测试：覆盖早停、续跳、451/401 熔断短路、超时 Fail-Open 降级。

### Phase 2：Hop 1 桥接词剪枝与埋点（1~2 天）
- 实现 `RankBridgeTermsAsync` 与 Hop 1 词法补漏合并；
- 补齐 `cognitive.jev.*` Span 与 `PhaseStats` 聚合。

### Phase 3：同种子 A/B 实测验收
复用已固化的 `scripts/benchmark-random-span.mjs`，在 `pfd71` 上固定 Seed `20261231` 与独立 Seed `20270101`，对比 `mode=lexical`（关闭 JEV vs 开启 `UseJevAssist=true`）：

| 验收维度 | 门禁目标 |
|---|---|
| **`lexical & zero_overlap_semantic` Hit@5** | 相对当前基线（`66.7%`）净提升 **`>= +10 pp`** |
| **`lexical & exact_span` Hit@5** | 保持 **`>= 95%`**（零退化） |
| **早停率（`exact_span`）** | `>= 70%` 请求在 Hop 0 早停，不触发无谓 Hop 1 |
| **稳定性与安全** | `Errors = 0`、`Leaks = 0`、JEV 断网/451 时 100% Fail-Open 无报错 |

### 回滚方案
- 运行时开关回滚：在设置中将 `EnableMultiHopGate` 置为 `false`（即时热生效，0 停机）；
- 二进制回滚：保留 `versions/pre-rr-recall-*` 目录，必要时 2 秒原子切回上一稳定版本。
