# ReferenceRAG 召回率、在线模型与调用链路追踪全过程优化复盘

> **日期**：2027-01-01  
> **目标环境**：`pfd71`（ProdForDev 节点）& `pfd77`（ProdForDev 主构建节点）  
> **涉及提交**：`ab129da`、`7619ea0`、`017dd7b`、`c54d588`  
> **安全声明**：本文档已做完整脱敏，不含任何真实 API Key 或凭据。

---

## 1. 优化全过程与纵向收益演进

固定随机种子 `20261231`，通过自动化配对评测脚本（`scripts/benchmark-random-span.mjs`）量化每轮改动收益：

| 阶段 | 核心改动 | 跨库 `Hit@5` | 综合 `Hit@5` | 综合 `MRR` | 降级率 | 客户端 `P50 / P95` |
|---|---|---:|---:|---:|---:|---:|
| **0. 初始基线** | 原始五库实测（跨库召回崩塌、100% 降级） | 37.5% | 66.7% | 0.5729 | 100% | 5480 / 8356 ms |
| **1. 跨库 RRF 归一** | 按快照最大通道权重归一至 `0.5` | **62.5%** (+25pp) | **83.3%** (+16.6pp) | 0.6605 | 100% | 5480 / 8356 ms |
| **2. P0 熔断与同分破平** | 按 `specId` 401 5分钟熔断 + 多 Spec 并行嵌入 + 同分按原分破平 | 62.5% | 83.3% | 0.6622 | 60%（重排降级清零） | **2588** / 9309 ms |
| **3. 打通在线嵌入+重排** | 修复 `LazyRerankService` `ActiveBackend=OpenAiApi` 路由 + 有效 SiliconFlow Key | **75.0%** (+37.5pp) | 83.3% | **0.7014** | **0%** | 2600 / 8558 ms |
| **4. 召回池扩容+子查询** | 单库初筛 `30→50`、重排池 `20→30` + 长句核心子句补漏 | **75.0%**（`Hit@1` 62.5%） | 83.3%（`single_doc` 100%） | **0.7222** | **0%** | **1121 / 2240 ms** |
| **5. 权重均衡+全量 A/B/C** | 长句权重 `0.25/0.75 → 0.42/0.58`（完整向量 3 库 × 3 策略 × 3 模式） | — | **`auto` 91.7%**<br>（精确/不重合均 **100%**） | 0.6611<br>（`auto` 0.7264 nDCG） | **0%** | **942 / 1089 ms** |

### 最终完整 A/B/C 三臂交叉验收（100% 完整向量 3 库，72 请求，`0 errors / 0 partial / 0 leaks`）

| 查询策略 | `lexical` (词法) `Hit@5` | `semantic` (向量) `Hit@5` | `auto` (综合) `Hit@5` |
|---|---:|---:|---:|
| **精确原文 (`exact_span`)** | 100.0% | 77.8% | **100.0%** |
| **语义提问 (`semantic_question`)** | 88.9% | 44.4% | **77.8%** |
| **不重合语义 (`zero_overlap_semantic`)** | 33.3% | 100.0% | **100.0%** |
| **三类综合 (N=24/臂)** | 79.2% (`P95 597ms`) | 70.8% (`P95 1061ms`) | **91.7%** (`P95 1112ms`) |

---

## 2. 遇到的问题、根因与解决方案清单

### 问题 1：跨知识库召回明显下降（单库 75% → 跨库 37.5%）
- **根因**：`RrfSearchFusionStrategy` 对长句纯词法库快照按 `wBm25=0.25` 计权，而库内已融合快照按 `0.5` 计权，导致纯词法库或向量降级库候选被双通道库整体压半挤出 Top K；且相等 RRF 贡献按 `ChunkId` 字典序随机破平。
- **方案**：在 `SearchFusionStrategies.cs` 中按每个快照最大通道权重归一至统一尺度 `0.5`，同分时改按融合前原始分降序破平（独立种子 `20270101` 复核跨库 `Hit@5` 达 `75.0%`）。

### 问题 2：外部嵌入 401 无熔断导致 P95 飙升至 8.3s
- **根因**：`spec_classics_sf_bgem3` 凭据失效返回 `401`，但无按 `specId` 的熔断冷却，每次查询都重复等待 5s+；且多 Spec 串行编码。
- **方案**：在 `KnowledgeBaseSearchService.cs` 增加按 `specId` 隔离的熔断器（`401/403` 冷却 5 分钟，一般异常冷却 30 秒），并将多 Spec 编码改为 `Task.WhenAll` 并行，服务端 P50 从 `5138ms` 降至 `1706ms`。

### 问题 3：配置了 `OpenAiApi` 重排但仍被强行路由到 `OnnxRerankAdapter`（100% 重排降级）
- **根因**：① `LazyModelServices.cs` 中 `LazyRerankService.EnsureReadyAsync` 仅检查旧字段 `Mode == "openai"`，忽略了新字段 `ActiveBackend == "OpenAiApi"`；② `SettingsController.SynchronizeModelUrnBindings` 在存在旧 `ActiveModelUrn` 时会将后端回写为 `LocalOnnx`。
- **方案**：修复 `LazyRerankService` 双字段识别，清除旧 URN 绑定后配置 SiliconFlow `BAAI/bge-reranker-v2-m3`，重排降级率从 `100%` 清零至 `0%`，跨库 `Hit@1` 翻倍。

### 问题 4：长句融合权重 `0.25/0.75` 过度倾斜压制词法 Top 命中
- **根因**：`AdaptiveQueryAwareFusion.cs` 与 `AdaptiveSearchFusionHelper.cs` 在长句下采用 3:1 权重，向量中低排噪声候选把词法第 1 名挤出单库融合池。
- **方案**：回调为均衡偏语义的 `0.42 / 0.58`，`auto & semantic_question` 的 `Hit@5` 从 `50.0%` 跃升至 `75.0%`，`Hit@1` 翻倍。

### 问题 5：调用链路追踪存在 4 项观测盲区
- **根因**：单字符串 `DegradationReason` 发生首因覆盖；`PhaseProjector.ProjectLabels` 重复累加父子嵌套阶段耗时；`/summary` 缺少分阶段错误率与按 KB 维度聚合；环形缓冲重启即清空。
- **方案**：落地 `DegradationCauses[]`、`PhaseStats`、`KbStats`、`CandidateTraces[]`、`fusion.rrf` 的 `snapshots` 分布、`ProjectLabels` 叶子去重，以及 `data/logs/slow-traces.jsonl` 异步滚动落盘与启动回放。

### 问题 6：多跳词法辅助与入库期上下文增强的架构解耦
- **方案**：
  - 落地 5 个可插拔多跳辅助适配器家族（`NoOp` / `Statistical` / `CrossEncoder` / `Jev` / `SmallLlm`），实测证实纯词法扩跳收益有限，`auto` 双通道 + 默认 `NoOp` 为最优默认策略；
  - 落地多文档类型结构适配器（`Novel` / `Classics` / `Markdown` / `Code` / `Generic`）、可选 `LlmContextualEnricher` 与按需动态父窗口展开（`expandParentContext` / `parentExcerpt`）。

### 问题 7：JEV（TypeSafe AI System One）直连受地区限制（HTTP 451）
- **方案**：在 `pfd71` 上为 `SystemOne` 配置 `ProxyPolicy = "Custom"` 与 LWT 部署代理，实测 `test-systemone`（`644ms`）与 `test-cognitive-backend`（`602ms`）全部通过。

### 问题 8：远端构建 `pfd77` 容器 `2222` 端口 `connection refused`
- **根因**：容器重启后 `container-ssh` 插件未自动拉起 `sshd`。
- **方案**：在 `pfd77` 注册 `reference-rag` 项目（实测 `82.5s` 编译通过），并在 `scripts/build-remote-first.mjs` 增加 `-sdk` 节点自动探测并拉起 `container-ssh` 的自愈逻辑。

---

## 3. 沉淀资产与后续建议

- **方案文档**：
  - `docs/multi-hop-lexical-jev-assist-optimization-plan.md`
  - `docs/contextual-retrieval-and-parent-child-chunking-plan.md`
- **自动化评测与专家**：
  - `scripts/benchmark-random-span.mjs`（支持固定种子、`--baseline`、A/B/C 三模式 × 6 种策略、零越界门禁）
  - `rr/recall` 专家已自升级至 `20261231-003`
- **后续建议**：为剩余 `vector_coverage_incomplete` 知识库补齐 `BAAI/bge-m3` 向量索引，并择机将本地 `master` 提交推送至远程仓库。
