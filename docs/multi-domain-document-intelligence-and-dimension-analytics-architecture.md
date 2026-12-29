# ReferenceRAG 多模态多领域文档深度调研分析与维度优化架构方案

- **日期**：2026-12-29
- **状态**：Proposed（全品类文档分析架构设计，待评审后分阶段实施）
- **覆盖品类**：代码库、长篇小说、合同/法务、官方文档、网页资讯、PDF 文档、CSV/表格数据
- **前置基线**：
  - `docs/multi-type-and-hybrid-kb-adaptive-pipeline-architecture.md`（多类型与混合知识库底座）
  - `docs/multi-dimensional-analytics-dynamic-presets-and-graph-curation-architecture.md`（动态策略注册表、图谱治理与代码调用链）
  - `docs/token-efficient-scoped-map-reduce-ai-analysis-architecture.md`（低 Token 分层工作流）

---

## 1. 核心理念：从“通用文本检索”升级为“领域感知的多维文档智能”

不同类型文档承载的信息结构与分析目标截然不同：用检索代码的方法去读小说会丢失叙事节奏，用读小说的方法去审合同会漏掉违约条款，用纯文本切片处理 CSV 会彻底破坏列关系。

本方案提出 **“双层分析模型（Two-Tier Domain Intelligence）”**：
- **L0 零 Token 确定性画像层（必选，毫秒~秒级）**：基于规则、词法、统计、AST/版面结构，零 LLM 消耗产出客观量化指标（如小说对话占比/句长/角色时间轴、代码调用链/复杂度、合同金额/日期/条款完整性、CSV 列分布与缺失率）。
- **L1 按需 LLM 深度精炼层（可选，受 `maxTotalTokens` 预算保护）**：仅将 L0 筛出的高价值片段（如高张力章节、高风险合同条款、高复杂度核心函数）送入 `ai-gateway` 做语义级点评与综合研判。

---

## 2. 七大文档品类：多层级 × 多维度分析矩阵

| 文档品类 | 结构层级 | L0 零 Token 确定性维度（快、准、0 成本） | L1 按需 AI 精炼维度（深度语义） |
| :--- | :--- | :--- | :--- |
| **1. 小说 / 文学** | 全书 → 卷 → 章 → 场景 → 句 | **文笔指纹**（平均句长、长短句方差、对话占比、高频副词/修辞密度）、**角色/物品/势力时间轴**、同章共现、场景切换频次、出场密度曲线 | 描写手法点评（白描/心理/环境烘托）、文风画像、人物弧光与关系演化、伏笔与回收追踪、节奏张力评估 |
| **2. 代码库** | 仓库 → 模块 → 文件 → 类 → 方法 | 符号表、**Callers/Callees 调用链**、影响半径、圈复杂度/超长函数热点、跨模块依赖与循环引用、TODO/FIXME/过时 API 清单 | 架构分层合理性评审、并发/安全隐患审计、重构建议、面向业务域的模块职责说明书 |
| **3. 合同 / 法务** | 合同 → 条款 → 附件/签章 | 甲乙方主体、金额/币种/大写校验、起止日期/有效期、关键条款完备度检查（违约/保密/争议管辖/不可抗力）、跨版本条款 Diff | **风险条款雷达**（霸王条款、不对等违约金、自动续约陷阱、赔偿上限缺失）、合规修改建议 |
| **4. 官方文档 / RFC** | 文档集 → 主题 → 节 → 参数表/示例 | 术语表、CLI/API/配置项清单、错误码索引、版本标记（`Deprecated`/`Experimental`）、死链与示例代码覆盖率 | 最佳实践提炼、跨版本迁移指南（Breaking Changes）、故障排障决策树 |
| **5. 网页 / 资讯** | 站点 → 页面 → 正文/引用/链接 | 正文去噪比（正文/模板比）、发布时间与时效衰减、外链与引用来源统计、实体/观点关键词聚类 | 事实与观点分离、跨来源交叉核验（冲突检测）、信息增量摘要 |
| **6. PDF 文档** | 页 → 版面区（标题/正文/表/图/脚注） | 页数/目录大纲、表格与图表 Caption 索引、参考文献引文提取、扫描件 OCR 置信度与脏页标记 | 论文核心贡献/方法/局限提炼、研报核心数据结论汇总、跨页表格语义解读 |
| **7. CSV / 表格** | 表 → 列（Schema） → 行/分组 | 自动类型推断（数值/日期/枚举/文本）、缺失率、唯一值基数、数值分位数/异常值（3σ/IQR）、TopK 分布 | 异常数据成因推测、指标口径解释、自然语言转受控统计聚合（NL2Query） |

---

## 3. 业界主流方案对标与本地基础设施适配性调研

### 3.1 业界主流参考
- **Unstructured / Docling（IBM）**：按文档版面元素（Title / NarrativeText / Table / ListItem）做结构化解析，而不是粗暴按字符数切块。
- **Stylometry（计量文体学）**：通过句长分布、词汇丰富度（TTR）、对话率、虚词频率在零 LLM 成本下精准刻画作者文笔与风格漂移。
- **Great Expectations / ydata-profiling**：针对 CSV/表格数据自动生成 Schema + 质量体检报告（缺失/基数/异常值）。

### 3.2 本地基础设施与第三方库适配性（.NET 10 + Alpine musl）

| 能力模块 | 候选方案 | Alpine musl 兼容性 | 决策与理由 |
| :--- | :--- | :--- | :--- |
| **PDF 版面与目录解析** | `UglyToad.PdfPig`（纯托管 C#） | **100% 兼容**（零原生依赖） | 规避 `pdfium`/`poppler` 在 Alpine musl 下的 ABI 兼容风险，直接提取页/行/坐标/书签 |
| **CSV / 表格画像** | 纯托管流式 CSV 解析器（或 `CsvHelper`） | **100% 兼容** | 流式单遍扫描即可完成 Schema 推断、缺失率与分位数统计，百万行内存 < 50MB |
| **HTML 网页去噪** | `AngleSharp`（或轻量状态机去噪器） | **100% 兼容** | 纯托管 DOM 提取正文密度最高节点，剔除导航/页脚/广告噪声 |
| **小说文体与风格分析** | 自研零依赖计量文体学策略（`StylometryStrategy`） | **100% 兼容** | 基于现有 `kb.db` 切片直接统计对话率、句长分布、感官/动作词密度，毫秒级出结果 |
| **持久化与编排** | 复用 `DurableWorkflowEngine` + `IPresetAndCurationRegistry` + `annotations.db` | **已上线验证** | 分析报告统一落盘 `workflows.db`，高价值洞察一键沉淀至 L2 `annotations.db` |

---

## 4. 核心架构与设计模式

### 4.1 多领域文档分析总体架构图

```mermaid
flowchart TD
    subgraph Input["多模态文档与外部 Agent 请求"]
        Req["分析请求 (docId/kbId + dimensions[] + useLlm)"]
        Agent["外部 Agent / 前端工作台"]
    end

    subgraph Classifier["领域分类与路由 (IDocumentProfileClassifier)"]
        Det["扩展名 + 内容特征 + 元数据自动识别"]
        P1["Novel"] & P2["Code"] & P3["Contract"] & P4["OfficialDoc"] & P5["Web"] & P6["Pdf"] & P7["Csv"]
    end

    subgraph Adapters["领域分析适配器族 (IDomainAnalyzerAdapter)"]
        NA["NovelAnalyzerAdapter"]
        CA["CodeAnalyzerAdapter"]
        LA["ContractAnalyzerAdapter"]
        DA["OfficialDocAnalyzerAdapter"]
        WA["WebAnalyzerAdapter"]
        PA["PdfAnalyzerAdapter"]
        SA["CsvProfilerAdapter"]
    end

    subgraph Dimensions["可插拔维度策略族 (IAnalysisDimensionStrategy)"]
        L0["L0 零Token统计层 (文体指纹/调用链/条款完备度/Schema画像)"]
        L1["L1 按需LLM精炼层 (描写手法/风险雷达/架构评审, 受预算保护)"]
    end

    subgraph Infra["复用底座与沉淀"]
        WFE["DurableWorkflowEngine (缓存/断点/预算)"]
        PRE["IPresetAndCurationRegistry (动态规则)"]
        ANN["L2 Annotations (笔记沉淀)"]
        TR["search_traces.db (全链路追踪)"]
    end

    Agent --> Req --> Classifier
    Det --> P1 & P2 & P3 & P4 & P5 & P6 & P7
    P1 --> NA; P2 --> CA; P3 --> LA; P4 --> DA; P5 --> WA; P6 --> PA; P7 --> SA
    Adapters --> L0 --> L1
    L0 & L1 --> WFE
    PRE --> L0
    WFE --> ANN & TR
```

### 4.2 多维分析流水线状态机（`DomainAnalysisStateMachine`）

```mermaid
stateDiagram-v2
    [*] --> Queued: 提交分析任务
    Queued --> Profiling: 识别文档品类 (Novel/Code/Contract/Csv...)
    Profiling --> RunningL0: 执行零Token确定性维度 (100%必跑)

    RunningL0 --> Completed: useLlm=false (零Token直接产出结构化报告)
    RunningL0 --> BudgetCheck: useLlm=true (基于L0结果估算精炼Token)

    BudgetCheck --> Degraded: 超出 maxTotalTokens (保留L0完整结果并标记预算受限)
    BudgetCheck --> RunningL1: 预算通过 (仅将L0筛出的高价值片段送LLM)

    RunningL1 --> Synthesizing: 合并 L0量化指标 + L1语义洞察
    RunningL1 --> Degraded: 上游LLM 429/超时熔断 (无损降级返回L0结果)
    Synthesizing --> Completed: 落盘报告 + 可选写入 L2 笔记 + 记录 Trace
```

### 4.3 小说“文笔/风格/描写手法”双层分析示例时序图

```mermaid
sequenceDiagram
    participant U as 用户 / 外部 Agent
    participant A as NovelAnalyzerAdapter
    participant L0 as StylometryDimension (0 Token)
    participant L1 as LlmStyleCritic (ai-gateway)
    participant DB as workflows.db / annotations.db

    U->>A: POST /api/workflows (domain_analysis, docId, dimensions=[stylometry, characters, craft])
    A->>L0: 扫描目标章节现有切片
    L0-->>A: 对话占比=42.3%, 平均句长=18.4字, 动作/感官描写密度, 节奏曲线
    A->>L1: 仅抽取 3 段代表性切片 + L0量化指标，请求点评文笔与描写手法
    L1-->>A: 结构化点评 (白描为主、快节奏对话推进、战斗场景画面感强...)
    A->>DB: 合并 L0+L1 落盘 + 可选写入 L2 笔记
    A-->>U: 返回完整多维调研报告
```

---

## 5. 抖动（Jitter）治理与交叉影响隔离

| 抖动源 / 风险 | 治理措施 |
| :--- | :--- |
| **超大 CSV / 扫描 PDF 内存峰值抖动** | CSV 严格采用单遍流式读取（`StreamReader` + 蓄水池抽样算分位数），PDF 按页流式释放对象，单任务内存上限可控 |
| **多维度同时执行导致响应超时** | 所有维度按 `L0`（同步快查 < 2s）与 `L1`（异步工作流）严格分层；L1 超时或 429 时**无损降级返回 L0 完整量化数据** |
| **不同文档类型策略互相污染** | 每个 `IDomainAnalyzerAdapter` 严格绑定 `DocumentContentProfile`，代码库绝不跑中文文体分析，小说绝不跑代码调用链 |
| **与现有功能的交叉影响** | 复用现有 `kb.db` 切片与 `DurableWorkflowEngine`（新增 `workflowType = "domain_analysis"`），不改动现有搜索、同步、图谱与前端基础契约 |

---

## 6. 软件工程全流程与分阶段实施路线图

- **Phase 1（统一抽象底座 + 小说计量文体学 & 合同风险扫描 L0）**：
  - 落地 `IDomainAnalyzerAdapter`、`IAnalysisDimensionStrategy` 与 `workflowType = "domain_analysis"`；
  - 首批落地 **小说文笔/风格指纹（对话率、句长分布、节奏/描写密度）** 与 **合同要素/条款完备度扫描（主体/金额/日期/违约/保密）**。
- **Phase 2（CSV 表格画像器 + 官方文档/网页结构化分析）**：
  - 落地 `CsvProfilerAdapter`（自动 Schema、缺失率、分位数与异常值检测）与 `OfficialDocAnalyzerAdapter`（配置项/错误码/Deprecated 索引）。
- **Phase 3（PDF 版面与引文分析 + L1 AI 深度点评闭环）**：
  - 集成纯托管 PDF 页/目录/图表 Caption 提取，并将 L0 量化指标与 L1 `ai-gateway` 语义点评统一输出到前端与外部 Agent 契约。
