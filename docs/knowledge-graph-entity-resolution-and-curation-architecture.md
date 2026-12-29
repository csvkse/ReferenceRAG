# ReferenceRAG 知识图谱实体识别错误诊断、预处理/后处理分层治理与实体消歧架构设计

> **文档状态**：架构设计（评审稿）  
> **适用仓库**：`ReferenceRAG`（主实现）  
> **关联资产**：`Infrastructure/ReferenceRAG.Infrastructure/Features/Graph/Curation/`（`SqliteCurationStore`、`CompiledRuleCache`、`CurationConflictEngine`）、`Ner/`（`NerProviders`、`NerEvaluationEngine`）、`annotations.db`（L2 精细标注）  
> **设计目标**：系统性解决中文知识图谱中的「称谓前后缀粘连、同人物多名字无法关联、切词碎片、超级噪音节点」等对象识别错误，明确**预处理 vs 后处理**边界，引入**状态机 + 适配器 + 策略模式**构建零 $O(N^2)$ 抖动、兼容 Alpine musl 的实体消歧与人工策展闭环。

---

## 1. 当前知识图谱对象识别的 6 类典型错误

| 编号 | 错误类型 | 典型示例 | 根因 |
| :--- | :--- | :--- | :--- |
| **E1** | **称谓前后缀粘连** | `玩家紫日`、`紫日大人`、`男爵夫人`、`小幸运`、`李教授` | 分词/NER 将称谓词与人名合并输出，产生大量重复变体节点 |
| **E2** | **同人物多名字/外号无法关联** | `紫日` ↔ `凌风` ↔ `幸运星主人`；`艾辛格移动要塞` ↔ `艾辛格双子城` | 缺乏规范实体（Canonical Entity）与别名映射（`ALIAS_OF`）机制 |
| **E3** | **跨词界切分错误与碎片** | `紫日说`、`幸运地`（粘连动词/助词）；`艾辛` + `格`（专名被切碎） | 通用词典未收录领域专名，边界裁剪规则不足 |
| **E4** | **泛化词/虚词超级节点（Supernode）** | `系统`、`玩家`、`任务`、`自己`、`方法` 连接到上万段落 | 缺乏高频低 IDF 过滤与节点度数上限控制，导致图谱扩散爆炸 |
| **E5** | **跨书/跨库同名歧义** | A 书的「林风」与 B 书的「林风」被错误合并 | 合并作用域未严格隔离在 `(kb_id, document_scope)` 内 |
| **E6** | **偶然共现噪音边** | 仅因同段落出现 1 次就建立强关系边 | 缺乏共现频次阈值与 PMI（点互信息）剪枝 |

---

## 2. 核心分层决策：预处理 vs 后处理

| 处理阶段 | 职责边界 | 适用解决的问题 | 典型手段 |
| :--- | :--- | :--- | :--- |
| **预处理（Pre-Processing）**<br>抽取前 / 分词期 | **防错于未然**（确定性高、零回溯成本） | **E3（切碎）、E4（泛化词）、E1（固定前后缀）** | ① 文档画像门禁（已落地：`Code`/`StructuredData` 跳过中文 NER）；<br>② 专名保护词典（`NoSplitTerms` / `Whitelist`）；<br>③ 停用词表（`Stopwords`）；<br>④ 确定性前后缀剥离（`AffixStripAdapter`：仅当剥离后主体已在高置信词表中存在时才剥离，防止误伤真名如「老舍」「小沈阳」）。 |
| **后处理（Post-Processing）**<br>抽取后 / 构图期与离线治理 | **聚合同义、消歧去噪、人工闭环**（需要全局统计与上下文） | **E1（长尾前后缀）、E2（同人物多名字）、E4（超级节点）、E5（同名隔离）、E6（噪音边）** | ① 实体规范化与别名归并（显式 `AliasMap` + 同库 Blocking 上下文聚类）；<br>② 超级节点度抑制 + PMI 边剪枝；<br>③ 人工策展反哺（L2 `annotations.db` 标 `maps_to` / `anomaly` 异步投影回 `SqliteCurationStore`）。 |

---

## 3. 本地基础设施与业界主流方案调研

### 3.1 本地现有资产复用
- **`SqliteCurationStore` + `CompiledRuleCache` + `CurationConflictEngine`**：已具备 `Stopwords`、`NoSplitTerms`、`Whitelist`、`ForceSplits` 规则存储与冲突裁决引擎，只需扩展 **`AliasRules`（`alias -> canonical`）** 与 **`AffixRules`**，零重写！
- **`AhoCorasickMatcher`**：已用于多模式专名匹配，可直接用于零回溯高速前后缀与别名扫描。
- **`annotations.db`（L2 标注系统）**：已支持 `graph_node` / `graph_edge` 标注与 `maps_to` 关系边，天然作为人工消歧的交互入口。

### 3.2 业界主流方案借鉴（兼容 Alpine musl）
- **Microsoft GraphRAG / LightRAG Entity Resolution**：引入 `CanonicalEntityId` + `Aliases[]`，高置信度自动合并，中置信度输出 `PendingReview` 队列供人工确认。
- **Splink / Record Linkage Blocking**：**严禁全库 $O(N^2)$ 两两实体比对**；先按「共享核心子串 / 同文档共现窗口 / 同类型」做 Blocking 分桶，仅在桶内（通常 `< 50` 个实体）计算 Jaccard / 字符包含相似度。
- **SpaCy EntityRuler**：确定性规则层（预处理）+ 统计/聚类层（后处理）分层解耦，纯托管 C# 零 glibc 原生依赖。

---

## 4. 总体架构设计（状态机 + 适配器 + 策略模式）

### 4.1 预处理 + 后处理双阶段治理架构

```mermaid
flowchart TD
    subgraph Pre["阶段 1: 预处理层 (抽取前，微秒级确定性过滤)"]
        D["文档文本 (TechDoc / Narrative)"] --> P1["CompiledRuleCache<br/>(Whitelist / NoSplitTerms / Stopwords)"]
        P1 --> P2["NerProvider (jieba / 统计NER)"]
        P2 --> P3["AffixStripAdapter<br/>(安全前后缀剥离: 玩家紫日→紫日)"]
    end

    subgraph Post["阶段 2: 后处理层 (构图期与错峰消歧)"]
        P3 --> N1["AliasDictionaryAdapter<br/>(显式别名表: 凌风→紫日)"]
        N1 --> N2["BlockingCooccurrenceClusterAdapter<br/>(按子串/共现分桶，禁止 O(N^2) 全量比对)"]
        N2 --> FSM["EntityResolutionStateMachine<br/>(Raw→Normalized→AutoMerged / PendingReview / Rejected→Canonical)"]
        FSM --> S1["SupernodeAndPmiPruningStrategy<br/>(超级节点抑制 + 低PMI噪音边剪枝)"]
        S1 --> G["graph.db (Canonical Nodes + ALIAS_OF 边)"]
    end

    subgraph HumanLoop["阶段 3: 人工策展闭环 (一次纠偏，永久生效)"]
        L2["L2 annotations.db<br/>(对图谱节点标 anomaly 或 maps_to)"] -. "异步投影" .-> Cur["SqliteCurationStore<br/>(更新 Stopwords / AliasRules)"]
        Cur --> P1
        Cur --> N1
    end
```

### 4.2 实体消歧有限状态机（`EntityResolutionStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> RawCandidate : NER 产出原始实体
    RawCandidate --> Rejected : 命中 Stopwords / 单字噪音 / 动词粘连规则
    RawCandidate --> Normalized : 通过清洗与安全前后缀剥离

    Normalized --> AutoMerged : 命中显式 AliasRules 或 置信度 >= 0.92(同库同类型)
    Normalized --> PendingReview : 聚类置信度 0.65 ~ 0.92(写入待确认队列，不强行合并)
    Normalized --> Canonical : 无冲突独立实体

    AutoMerged --> Canonical : 绑定 CanonicalId + 写入 ALIAS_OF 边
    PendingReview --> Canonical : 人工确认合并(同步反哺 AliasRules)
    PendingReview --> Rejected : 人工标记误识别(同步反哺 Stopwords)

    Canonical --> Audited : 超级节点/PMI 定期体检通过
    Rejected --> [*]
```

### 4.3 核心设计模式类图

```mermaid
classDiagram
    class IEntityNormalizationAdapter {
        <<interface>>
        +Order int
        +Normalize(EntityCandidate candidate, NormalizationContext ctx) EntityCandidate
    }
    class AffixStripAdapter
    class AliasDictionaryAdapter
    class BoundaryNoiseFilterAdapter

    class IEntityMergeStrategy {
        <<interface>>
        +EvaluateMerge(EntityCandidate a, EntityCandidate b, MergeContext ctx) MergeDecision
    }
    class ConservativeAutoMergeStrategy {
        +AutoMergeThreshold double
        +ReviewThreshold double
        +EvaluateMerge(...) MergeDecision
    }

    class ISupernodePruningStrategy {
        <<interface>>
        +ShouldPruneNode(GraphNodeStats node, int totalDocs) bool
        +ShouldPruneEdge(int cooccurCount, double pmi) bool
    }
    class PmiAndDegreePruningStrategy

    class EntityResolutionStateMachine {
        +CurrentState EntityResolutionState
        +OnNormalized()
        +OnAutoMerged(string canonicalId)
        +OnPendingReview(double score)
        +OnRejected(string reason)
    }

    IEntityNormalizationAdapter <|.. AffixStripAdapter
    IEntityNormalizationAdapter <|.. AliasDictionaryAdapter
    IEntityNormalizationAdapter <|.. BoundaryNoiseFilterAdapter
    IEntityMergeStrategy <|.. ConservativeAutoMergeStrategy
    ISupernodePruningStrategy <|.. PmiAndDegreePruningStrategy
```

### 4.4 增量消歧与防 $O(N^2)$ 抖动时序图

```mermaid
sequenceDiagram
    participant W as EntityExtractionBackfillWorker
    participant Pre as AffixStrip + AliasDictionary
    participant Blk as BlockingIndex (子串/首尾字分桶)
    participant Merge as ConservativeAutoMergeStrategy
    participant DB as graph.db + curation.db

    W->>Pre: 批量输入新抽取实体 (每窗 20 篇)
    Pre-->>W: 清洗后实体 (已剥离「玩家」「大人」等安全前后缀)
    W->>Blk: 按 2-gram / 核心子串查候选桶 (桶上限 <= 50)
    Blk-->>W: 局部候选集 (O(1) 均摊，绝不全表 O(N^2))
    W->>Merge: 计算同库共现上下文相似度
    alt score >= 0.92
        Merge-->>W: AutoMerged -> 写 ALIAS_OF 边
    else 0.65 <= score < 0.92
        Merge-->>W: PendingReview -> 写入待确认表(不阻塞构图)
    end
    W->>DB: 分批提交 Canonical 节点 + PMI 过滤后的高质量边
```

---

## 5. 抖动（Jitter）治理与交叉影响隔离

| 抖动源 / 风险 | 治理措施 |
| :--- | :--- |
| **全库实体两两消歧 $O(N^2)$ CPU 爆炸** | 强制 **Blocking 分桶**（按 2-gram 子串与实体类型分桶，单桶上限 50）+ **单库隔离**（禁止跨 KB 自动合并），复杂度从 $O(N^2)$ 降至近 $O(N)$ |
| **误剥离真实人名（如「老舍」「小龙女」）** | `AffixStripAdapter` 采用**存在性守卫**：仅当剥离前后缀后的主体（如「紫日」）在当前库中独立出现次数 $\ge 3$ 且高于带缀形式时才执行剥离 |
| **合并写锁阻塞在线图谱查询** | 消歧归并完全在 `EntityExtractionBackfillWorker` 错峰窗口执行，每窗结束检测 `ActiveSearchCount` 主动让渡；保留原始节点作为 `ALIAS_OF` 别名而非物理删除，支持一键回滚 |
| **与现有功能的交叉影响** | 复用现有 `SqliteCurationStore` 与 `CompiledRuleCache` 扩展 `AliasRules`，不破坏现有图谱查询 `/api/graph/stats` 与搜索链路；100% 纯托管兼容 Alpine musl |

---

## 6. 软件工程全流程分阶段落地计划

| 阶段 | 交付内容 | 验收标准 |
| :--- | :--- | :--- |
| **Phase 1：预处理强化（安全前后缀 + 边界清洗）** | 落地 `AffixStripAdapter`（带存在性守卫）与 `BoundaryNoiseFilterAdapter`（过滤「紫日说」「幸运地」等动词/助词粘连） | 《从零开始》图谱中「玩家紫日」「紫日说」等变体噪音减少 **> 70%**，零误伤正常人名 |
| **Phase 2：显式别名归并 + 超级节点/PMI 剪枝** | `SqliteCurationStore` 新增 `AliasRules`（`alias -> canonical`）；落地 `AliasDictionaryAdapter` 与 `PmiAndDegreePruningStrategy` | 配置 `凌风 -> 紫日` 后图谱自动合并并可通过任一别名检索到关联子图；泛化超级节点显著收敛 |
| **Phase 3：Blocking 候选聚类 + L2 标注反哺闭环** | 落地 `BlockingCooccurrenceClusterAdapter`（输出 `PendingReview` 队列）及 L2 `annotations.db`（`maps_to`/`anomaly`）到 `SqliteCurationStore` 的异步投影 | 3 万节点规模下消歧耗时 **< 2s**，人工标注一次纠偏永久生效 |
