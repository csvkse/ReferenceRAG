# ReferenceRAG 剩余静态数据动态化全景与 Prompt/脱敏/分类规则注册架构方案

- **日期**：2026-12-29
- **状态**：Approved & Implementing（收口盘点并直接落地验收）
- **前置基线**：
  - `docs/unified-dynamic-dictionary-and-rule-registry-infrastructure-architecture.md`（统一动态字典底座 `IDynamicRuleRegistry`）
  - `docs/dynamic-project-and-manifest-marker-registry-architecture.md`（`project.markers` 动态化）

---

## 1. 剩余静态数据全景盘点

在已完成 `structure.boundary`、`nlp.stopwords`、`domain.lexicon`、`ingest.ignore`、`search.synonym`、`project.markers` 六大命名空间动态化后，系统中还剩 **4 类高价值静态配置数据** 值得纳入 `IDynamicRuleRegistry` 统一管理，从而实现全链路“零硬编码、零重启热扩展”：

| 新增 Namespace | 当前硬编码痛点 | 动态化后的核心收益 |
| :--- | :--- | :--- |
| **1. `prompt.templates`（AI 分析提示词模板）** | `ScopedAiAnalysisWorkflowHandler` 的 Map/Reduce 系统提示词写死在 C# 字符串中 | 在线热调优 Map/Reduce 提示词，按领域切换法务审阅/代码审计/网文精评模板，带 `rule_revisions` 版本审计与一键回滚 |
| **2. `security.redaction`（追踪与日志脱敏规则）** | 凭据/敏感词脱敏规则分散在静态正则中 | 企业/个人可热追加专属 API Key 前缀、内部域名、手机号/身份证脱敏模式，防止敏感信息落盘 `search_traces.db` |
| **3. `ingest.extensions`（入库后缀白名单）** | 代码/文档允许入库的后缀写死在连接器默认值中 | 按知识库热开启 `.sln`/`.csproj`/`package.json`/`.proto`/`.sql` 等后缀，根治清单文件未入库问题 |
| **4. `classifier.profile`（文档品类判定规则）** | `DomainIntelligenceService.ResolveProfile` 硬编码 4 种品类 | 运行时扩展财报、运维日志、API 规范等新品类自动判定 |

---

## 2. 架构图与状态机

```mermaid
flowchart TD
    Reg["IDynamicRuleRegistry (data/system/rules.db WAL + 零锁快照)"]
    NS1["prompt.templates (Map/Reduce/领域审阅模板)"]
    NS2["security.redaction (敏感凭据与隐私脱敏)"]
    NS3["ingest.extensions (后缀白名单)"]
    NS4["classifier.profile (品类判定)"]

    Reg --> NS1 & NS2 & NS3 & NS4
    NS1 -->|零锁读取| WF["ScopedAiAnalysisWorkflowHandler"]
    NS2 -->|脱敏过滤| TR["TracePersistenceWorker"]
    NS3 -->|入库过滤| INV["FolderFileInventory"]
    NS4 -->|品类路由| DOM["DomainIntelligenceService"]
```

```mermaid
stateDiagram-v2
    [*] --> BuiltInSeed: 加载 9 大命名空间出厂种子
    BuiltInSeed --> ActiveSnapshot: 构建 ImmutableRuleSnapshot v1
    ActiveSnapshot --> Validating: PUT /api/rules/{ns}/{id} (ReDoS/长度校验)
    Validating --> Rejected: 校验失败 (旧快照零受影响)
    Validating --> ActiveSnapshot: 原子递增 SnapshotVersion (新 Prompt/脱敏规则即时生效)
    ActiveSnapshot --> ActiveSnapshot: POST /rollback (秒级回滚至任意历史版本)
```

---

## 3. 抖动治理与交叉影响隔离

- **Prompt 模板长度与注入防抖**：`prompt.templates` 变更通过 `rule_revisions` 留痕，若新模板效果不佳可 1 秒回滚至上一版本；同时 `ScopedAiAnalysisWorkflowHandler` 在读取不到自定义模板时自动回退至内置安全默认模板。
- **脱敏正则防 ReDoS**：`security.redaction` 同样强制过 `RegexSafetyValidator`（拦截嵌套量词 + 250ms 超时）。
- **零破坏兼容**：所有 4 个新命名空间均作为内置种子平滑加入 `SqliteDynamicRuleRegistry`，不改变现有任何 API 契约。
