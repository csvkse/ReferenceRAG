# ReferenceRAG 动态项目根与清单文件识别注册机制架构方案

- **日期**：2026-12-29
- **状态**：Approved & Implementing（设计并直接落地验收）
- **前置基线**：
  - `docs/unified-dynamic-dictionary-and-rule-registry-infrastructure-architecture.md`（统一动态字典与规则注册中心 `IDynamicRuleRegistry`）
  - `docs/kb-unified-metadata-tree-and-feedback-explorer-architecture.md`（元信息树与 15s 缓存）

---

## 1. 问题与目标

目前 [MetadataTreeBuilder.cs](../Infrastructure/ReferenceRAG.Infrastructure/Features/KnowledgeBase/Metadata/MetadataTreeBuilder.cs) 中的双层项目识别规则（Tier 1 清单文件如 `.sln`/`.csproj`/`package.json` + Tier 2 源码入口文件如 `Program.cs`/`App.vue`/`main.go`）仍硬编码在 `TryDetectProjectMarker` 方法中。遇到新生态（如 Flutter `pubspec.yaml`、PHP `composer.json`、Swift `Package.swift`、Zig `build.zig`、F# `*.fsproj`、Unity `ProjectSettings.asset`）时必须修改 C# 代码并重编译。

本方案将 **项目清单文件（Manifest）** 与 **源码入口兜底特征（Entrypoint）** 全部收口到已落地的 `IDynamicRuleRegistry` 基础设施中（命名空间 `project.markers`），实现：
1. **零代码热扩展**：通过 `PUT /api/rules/project.markers/{ruleId}` 运行时热添加任意语言/框架的项目清单与入口规则。
2. **优先级分层**：`Priority < 50` 为 Tier 1 清单文件（如 `.sln`、`package.json`），`Priority >= 50` 为 Tier 2 源码入口兜底（如 `Program.cs`、`App.vue`），同目录自动优选高优先级标记。
3. **零锁快照 + 缓存一致性**：`MetadataTreeBuilder` 直接读取 `IDynamicRuleRegistry` 零锁不可变快照，同时将 `SnapshotVersion` 纳入 `metadata-tree` 缓存键，规则热更新后下一次请求**立即生效，无陈旧缓存抖动**。

---

## 2. 架构图与状态机

```mermaid
flowchart TD
    Agent["外部 Agent / 规则中心 UI"] -->|PUT /api/rules/project.markers/{id}| Reg["IDynamicRuleRegistry (rules.db WAL)"]
    Reg -->|原子切换 SnapshotVersion++| Snap["ImmutableRuleSnapshot (O(1) 零锁读)"]
    Snap -->|"project.markers (Tier1 清单 + Tier2 入口)"| MTB["MetadataTreeBuilder"]
    KB["kb.db 单次快照"] --> MTB
    MTB -->|CacheKey含 SnapshotVersion| API["GET /api/knowledge-bases/metadata-tree"]
```

```mermaid
stateDiagram-v2
    [*] --> SeedLoaded: 启动加载内置 project.markers 种子
    SeedLoaded --> Serving: MetadataTreeBuilder 零锁读取快照
    Serving --> HotUpdating: PUT /api/rules/project.markers/{id}
    HotUpdating --> Serving: SnapshotVersion 原子递增 (旧缓存自动失效)
```

---

## 3. 抖动治理与交叉影响隔离

- **防缓存撕裂抖动**：`metadata-tree` 的 15 秒缓存键拼接 `rules.SnapshotVersion`，修改项目识别字典后毫秒级生效，无需等待 15 秒过期。
- **零锁热路径**：单遍扫描 32,301 个文件时只读内存不可变列表，不触发任何 SQLite 查询或锁竞争。
- **向后兼容**：当 `IDynamicRuleRegistry` 未注入（如单元测试）时，自动回退到内置默认规则集，零破坏性变更。
