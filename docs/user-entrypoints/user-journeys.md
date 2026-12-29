# ReferenceRAG 10 大典型用户使用路径指南

> 本文档将 ReferenceRAG 的全部核心能力梳理为 **3 大类、10 条标准用户使用路径**，便于前端交互设计、AI Agent 工具编排与端到端回归验收。

```mermaid
flowchart LR
    subgraph G1["一、检索与发现 (1~3)"]
        J1["1. 全局模糊/长句搜索"]
        J2["2. 全局纵览 → 精选搜索"]
        J3["3. 定向库/路径/文件搜索"]
    end

    subgraph G2["二、单文件深度调研 (4~7)"]
        J4["4. 单文本精细笔记编写"]
        J5["5. 单文件图谱优化"]
        J6["6. 单文件 搜→记→图 闭环"]
        J7["7. 单文件综合透视查询"]
    end

    subgraph G3["三、跨维研究与治理 (8~10)"]
        J8["8. 跨文件/跨维高维关联"]
        J9["9. 多项目子树优先级治理"]
        J10["10. 慢查询/降级/入库复盘"]
    end

    G1 --> G2 --> G3
```

---

## 一、检索与发现（路径 1 ~ 3）

| 路径 | 典型场景 | 标准调用链路 |
| :--- | :--- | :--- |
| **1. 全局模糊 / 长句搜索** | 记不清文件在哪，直接输入自然语言长句或口语词 | `POST /api/knowledge-base-search`（省略 `knowledgeBaseIds`，自动走 BM25 + Top-4 锚点 + 多跳 + PRF） |
| **2. 先看全局再精选搜索** | 先看有哪些库/项目目录及评分标记，再缩小范围搜索 | ① `GET /api/knowledge-bases/metadata-tree?maxDepth=2`<br>② `POST /api/knowledge-base-search`（传入选定 `knowledgeBaseIds` / `pathPrefix`） |
| **3. 定向范围精选搜索** | 明确知道目标知识库、项目目录或具体书籍/源码文件 | `POST /api/knowledge-base-search`（指定 `knowledgeBaseIds` + `pathPrefix` 或 `documentIds: ["<docId>"]`） |

---

## 二、单文件深度调研与沉淀（路径 4 ~ 7）

| 路径 | 典型场景 | 标准调用链路 |
| :--- | :--- | :--- |
| **4. 单文本精细笔记编写与优化** | 精读某本书或源码文件，对具体章节/段/句/行/词/字打分与写备注 | `POST /api/annotations`（`anchorDomain=file_text`, `granularity=sentence\|line\|...`，可选 `promoteToSearch=true` 反哺搜索） |
| **5. 单文件图谱优化** | 发现单文件实体识别存在称谓粘连、动词噪音或同人物别名 | 结合 `EntityResolutionPipeline` / `SqliteCurationStore`（安全前后缀剥离、停用词、别名归并）或对 `graph_node` 标 `anomaly`/`maps_to` |
| **6. 单文件「搜索 → 笔记 → 图谱」闭环** | 边搜边读 → 随手记录高光/坑点 → 顺手纠偏图谱实体 | `POST /api/knowledge-base-search`（限定 `documentIds`）→ `POST /api/annotations` / `POST /api/feedback` → 图谱策展更新 |
| **7. 单文件综合透视查询** | 一次看清某文件的元信息、画像、历史命中、评分与视口笔记 | `GET /api/knowledge-bases/metadata-tree?filePath=...` + `GET /api/feedback/hit-history?documentId=...` + `GET /api/annotations?targetId=...&fromLine=&toLine=` |

---

## 三、跨维度研究、治理与复盘（路径 8 ~ 10）

| 路径 | 典型场景 | 标准调用链路 |
| :--- | :--- | :--- |
| **8. 跨文件 / 跨维度高维关联研究** | 把「代码某行」↔「设计文档某段」↔「图谱人物节点」↔「BM25 词条」串成研究脉络 | `POST /api/annotations`（多对象建标）→ `POST /api/annotations/links`（`supports` / `contradicts` / `refines` / `maps_to`）→ `GET /api/annotations/{id}/graph?maxHops=2` |
| **9. 多项目 / 多文件源优先级治理** | 一个代码库挂了多个项目目录，希望主力项目优先、老归档降权 | ① `GET /api/knowledge-bases/metadata-tree?kbId=...`<br>② `POST /api/feedback`（`targetType=path_prefix\|connector\|kb`, `rating=+2/-1/-2`），标 1 次生效整棵子树 |
| **10. 慢查询 / 降级 / 入库异常复盘闭环** | 排查“为什么搜得慢 / 为什么漏召回 / 为什么某文件没入库” | `GET /api/performance/search-traces?status=degraded\|error` 或 `minTotalMs=300` / `pipelineType=ingestion` → `GET /api/performance/search-traces/{traceId}` → `GET /api/performance/search-traces/compare` |
