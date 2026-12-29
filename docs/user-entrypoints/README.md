# ReferenceRAG 用户入口与核心能力索引

> 本文档汇总 ReferenceRAG 当前面向用户、开发者与 AI Agent 的核心入口与能力体系。
> - **完整 10 大功能域与 API/CLI/前端使用手册**：见 [capabilities-and-usage-guide.md](./capabilities-and-usage-guide.md)
> - **10 条典型用户使用路径**：见 [user-journeys.md](./user-journeys.md)

---

## 1. 五大入口总览

| 入口域 | 核心能力 | 主要 REST API / 入口 | 关联架构文档 |
| :--- | :--- | :--- | :--- |
| **1. 入库与搜索** | 知识库/书架/代码库创建；目录同步（`.gitignore` + 构建产物剪枝 + 39MB 流式防 OOM）；全库/单书（`documentIds`）/路径（`pathPrefix`）/长句 PRF/模糊/代码符号检索 | `POST /api/knowledge-bases`<br>`POST /api/knowledge-bases/{id}/connectors`<br>`POST /api/knowledge-bases/{id}/jobs`<br>`POST /api/knowledge-bases/{id}/documents`<br>`POST /api/knowledge-base-search`<br>`POST /api/ai/query` | [入库到搜索全流程优化](../end-to-end-ingestion-to-search-optimization-and-observability-architecture.md)<br>[代码库知识化适配](../codebase-rag-adaptation-and-jitter-governance-architecture.md)<br>[多类型与混合库自适应](../multi-type-and-hybrid-kb-adaptive-pipeline-architecture.md) |
| **2. 知识库详细与评分树** | 按知识库/文件源/目录路径/单文件下钻查询综合元信息、文档画像分布（`Code`/`TechDoc`/`Narrative`/`StructuredData`）、图谱统计、5 层评分树与子树异常冒泡（支持 `maxDepth` / `maxNodes` 懒加载） | `GET /api/knowledge-bases/metadata-tree`<br>`GET /api/graph/stats` | [综合元信息与 5 层评分树查询](../kb-unified-metadata-tree-and-feedback-explorer-architecture.md) |
| **3. 反馈打分与精细文档笔记** | **L1 搜索评分反馈**：5 层级联（`kb`/`connector`/`path_prefix`/`document`/`chunk`）有界提权/降权 `[0.55x, 1.35x]` + 异步搜索命中历史<br>**L2 精细调研笔记**：10 级全维度定位（章节/段/句/行/词/字/切片/图谱/BM25）+ 高维有向关联图谱 + `promoteToSearch` 单向投影 | `POST/GET/DELETE /api/feedback`<br>`GET /api/feedback/hit-history`<br>`POST/GET/DELETE /api/annotations`<br>`POST /api/annotations/links`<br>`GET /api/annotations/{id}/graph` | [搜索命中记录与反馈评分融合](../search-hit-history-and-feedback-rerank-architecture.md)<br>[细粒度标注与高维关联系统](../fine-grained-annotation-and-multi-dimensional-anchor-architecture.md) |
| **4. 图谱优化与策展** | 按文档画像自动跳过 `Code`/`StructuredData` 中文 NER；安全称谓前后缀剥离（带存在性守卫）；动词/助词边界清洗；显式别名归并；超级节点与低 PMI 边剪枝 | `GET /api/graph/stats`<br>`EntityResolutionPipeline`<br>`SqliteCurationStore` | [知识图谱实体消歧与策展治理](../knowledge-graph-entity-resolution-and-curation-architecture.md) |
| **5. 链路追踪与复盘（横向底座）** | 搜索 + 入库全流程持久化追踪（独立 `search_traces.db` WAL + FSM 熔断）；慢查询（`>=300ms`）/降级/异常 100% 捕获；双链路阶段 Diff 对比 | `GET /api/performance/search-traces`<br>`GET /api/performance/search-traces/{traceId}`<br>`GET /api/performance/search-traces/compare`<br>`GET /api/performance/search-traces/health` | [搜索链路追踪持久化与抖动治理](../search-trace-persistence-and-jitter-governance-architecture.md) |

---

## 2. 自动化验收与跨节点运维脚本

- **长篇小说全场景搜索验收（精准 / 长句 PRF / 模糊 / 单书隔离 / 健康度）**：
  `scripts/accept-novel-search-suite.mjs`
- **代码库入库与符号检索验收**：
  `scripts/accept-codebase-search-suite.mjs`
- **LWT 节点间 SMB 跨机共享与挂载（位于 `WebToolForLinux`）**：
  `scripts/lwt-smb-peer-mount.mjs`
