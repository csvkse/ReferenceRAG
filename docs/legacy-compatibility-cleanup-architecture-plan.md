# ReferenceRAG 历史兼容逻辑全景调研与零包袱清理架构方案

> **版本**：v1.0  
> **日期**：2027-01-01  
> **原则**：**未发布项目零兼容包袱原则** —— 在正式 v1.0 发版前，将演进期遗留的冗余字段、旧版请求契约、双轨工厂、停写旧表与前端兼容层一次性收口，消除“新旧字段互相覆盖”等高频根因。

---

## 1. 全仓历史兼容全景盘点（6 大类，14 处确证资产）

| 类别 | 兼容项 | 精确源码位置 | 维护危害 | 清理建议 |
|---|---|---|---|---|
| **1. 配置模型双轨字段** | `EmbeddingConfig` / `RerankConfig` 顶层扁平旧字段（`Mode`、`ApiBaseUrl`、`ApiKey`、`ModelName`、`ModelPath`）与新 `ActiveBackend` / `OpenAiApi` / `LocalOnnx` 并存 | `ObsidianRagConfig.cs:394-415, 908-930` | **极高**：已多次导致 `SettingsController.SynchronizeModelUrnBindings` 把 `OpenAiApi` 覆盖回 `LocalOnnx` | **彻底移除**扁平旧字段，统一为 `ActiveBackend + Profile` |
| **2. `[Obsolete]` 硬件加速字段** | `UseCuda`、`CudaDeviceId`、`CudaLibraryPath`（6 处 `[Obsolete]`，产生大量 `CS0618` 编译告警） | `ObsidianRagConfig.cs:394-412, 908-926`<br>`LazyModelServices.cs:677-705` | **中**：编译告警噪音大、新旧加速配置不同步 | **彻底移除**，统一走 `Acceleration` 对象 |
| **3. 模型工厂旧分支** | `LazyRerankService._legacyFactory` 与旧 `mode == "openai"` 判断 | `LazyModelServices.cs:566-590`<br>`ModelManagementExtensions.cs:106` | **极高**：曾导致在线重排被强行路由至 `OnnxRerankAdapter` 产生 100% 降级 | **彻底移除 `_legacyFactory`**，统一走 `IModelBackendStrategy` |
| **4. 检索请求双契约** | `CrossKnowledgeBaseSearchRequest` 与 `KnowledgeBaseSearchRequest` 隐式转换 + `"legacy"` 默认 `SearchCaller` | `IKnowledgeBaseService.cs:237, 254`<br>`KnowledgeBaseSearchContracts.cs:155`<br>`KnowledgeBaseSearchService.cs:249, 329`<br>`MafChatService.cs:760, 886`<br>`KnowledgeBaseChatService.cs:70` | **高**：两套请求 DTO 并行维护，新增参数（如 `ExpandParentContext`、`MultiHopAssistProvider`）需两处同步 | **彻底移除 `CrossKnowledgeBaseSearchRequest`**，全仓统一使用 `KnowledgeBaseSearchRequest` |
| **5. 存储层停写旧表与快照** | 已停写的冗余 FTS5 旧表 `fts_chunks`；`ChunkingSpec` 的 `IsLegacySnapshot` 历史快照过滤 | `SqliteKnowledgeBaseStore.cs:155-165`<br>`KnowledgeBaseService.cs:1662-1700`<br>`wwwroot/shared/chunking-spec.js:15` | **中**：建表与迁移冗余，前端需额外过滤 `isLegacySnapshot` | 新建库停建 `fts_chunks`；提供一次性迁移工具清理旧快照后移除 `includeLegacy` |
| **6. 前端与事件旧桥接** | `JobCenter.js` / `IndexJobSource.js` 的 `legacyEvents: { IndexComplete: 'sync' }`；`MafChatService` 的 `LegacyExpected` 归属态 | `wwwroot/core/jobs/JobCenter.js:110`<br>`wwwroot/core/jobs/sources/IndexJobSource.js:14`<br>`MafChatService.cs:842` | **低~中**：增加状态机分支与事件排障复杂度 | 统一 SignalR 标准化事件契约后删除 `legacyEvents` |

---

## 2. 目标架构设计（状态机 + 适配器/策略模式）

### 2.1 复用本地基础设施与业界主流方案
- **复用本地基础设施**：
  - `ConfigManager`（统一承载一次性启动 Schema 迁移，替代运行时到处写兼容分支）；
  - `ModelBackendStrategyFactory`（替代 `_legacyFactory`，统一路由 `LocalOnnx` / `LocalGguf` / `OpenAiApi`）；
  - `ResilienceCircuitBreaker` & `SearchTraceRingBuffer`（统一观测与熔断）。
- **借鉴业界主流做法**：
  - **Expand-Migrate-Contract（扩展-迁移-收缩）**：参考 Stripe / Kubernetes API 演进规范，把历史兼容从“业务逻辑里的 `if (legacy)`”集中收敛到**启动期单次 Schema Migration**，运行期主链路保持 100% 纯净无兼容分支。

### 2.2 配置与模型路由类图（清理后）

```mermaid
classDiagram
    class ConfigManager {
        +Load() ObsidianRagConfig
        -RunOneShotMigration(json) ObsidianRagConfig
    }
    class IConfigMigrationStep {
        <<interface>>
        +int FromSchemaVersion
        +int ToSchemaVersion
        +Migrate(JsonObject root)
    }
    class IModelBackendStrategy {
        <<interface>>
        +string BackendName
        +CreateEmbeddingAdapterAsync()
        +CreateRerankAdapterAsync()
    }
    class OpenAiBackendStrategy
    class LocalOnnxBackendStrategy
    class LocalGgufBackendStrategy

    ConfigManager --> IConfigMigrationStep : 启动期一次性迁移
    IModelBackendStrategy <|.. OpenAiBackendStrategy
    IModelBackendStrategy <|.. LocalOnnxBackendStrategy
    IModelBackendStrategy <|.. LocalGgufBackendStrategy
```

### 2.3 清理生命周期状态机（软件工程全流程）

```mermaid
stateDiagram-v2
    [*] --> Inventory: 1. 静态扫描与引用计数
    Inventory --> ContractFreeze: 2. 确定目标唯一契约 (Schema v3)
    ContractFreeze --> OneShotMigrator: 3. 编写 ConfigManager 一次性迁移器
    OneShotMigrator --> RefactorCallers: 4. 替换全仓旧调用方 (Chat/MCP/Web)
    RefactorCallers --> DeleteLegacy: 5. 删除 Obsolete/Legacy 分支与旧 DTO
    DeleteLegacy --> GateVerify: 6. 远端编译(0 CS0618) + 单测 + ABC 回归
    GateVerify --> [*]: 全部通过，零包袱发版
    GateVerify --> RefactorCallers: 发现遗漏引用
```

---

## 3. 分阶段清理路线图（低风险、可回滚）

```mermaid
flowchart LR
    P1["Phase 1 (1天)<br/>移除 CrossKnowledgeBaseSearchRequest<br/>与 legacyEvents"] --> P2["Phase 2 (1-2天)<br/>移除 UseCuda/Obsolete 字段<br/>与 LazyRerankService._legacyFactory"]
    P2 --> P3["Phase 3 (1天)<br/>ConfigManager Schema v3 一次性迁移<br/>移除顶层扁平旧配置与 SynchronizeModelUrnBindings 覆盖"]
    P3 --> P4["Phase 4 (0.5天)<br/>停建冗余 fts_chunks 旧表<br/>清理 isLegacySnapshot 前端过滤"]
```

### 各阶段验收门禁（Software Engineering Gates）
1. **编译零旧警告门禁**：远端构建（`pfd77` / `pfd71`）`0 Error` 且 `CS0618`（Obsolete）告警归零（当前存在 6+ 处）。
2. **静态引用门禁**：`grep -rn "CrossKnowledgeBaseSearchRequest\|_legacyFactory\|UseCuda\|legacyEvents"` 返回 0 命中。
3. **在线回归门禁**：在 `pfd71` 复用 `scripts/benchmark-random-span.mjs`（Seed `20261231`）跑完整 A/B/C 验证：
   - `auto` 综合 `Hit@5 >= 90%`，`exact_span` & `zero_overlap_semantic` 均 `100%`；
   - `Errors = 0`，`DegradedRate = 0%`，`P95 < 1500 ms`。
4. **可回滚保障**：保留 `versions/pre-cleanup-*` 二进制副本与 `config.json.v2.bak` 配置快照。
