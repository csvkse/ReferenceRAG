# ReferenceRAG 全功能全景与使用指南

> 本文档系统梳理 ReferenceRAG 当前已上线并经真机验收的 **10 大核心功能域**，给出每个功能的 **REST API、前端入口、自动化脚本与典型调用示例**，便于开发者、日常使用者与外部 AI Agent 即查即用。

---

## 一、功能全景速览

| 序号 | 功能域 | 核心价值 | 关键入口 / API |
| :---: | :--- | :--- | :--- |
| **1** | **入库与多模态检索** | 书库/文档/代码库统一入库（`.gitignore` + 防 OOM 流式切片），BM25 多跳/向量/混合/代码符号精准检索 | `POST /api/knowledge-base-search`<br>`POST /api/ai/query` |
| **2** | **综合元信息树与多项目识别** | 单遍快照毫秒级下钻目录树、5 层评分树、**多项目根与嵌套子项目自动识别**（清单 + 源码入口双层兜底） | `GET /api/knowledge-bases/metadata-tree`<br>`GET /api/knowledge-bases/{kbId}/projects` |
| **3** | **L1 评分反馈与 L2 精细笔记** | 5 级有界搜索加权 `[0.55x, 1.35x]` + 命中历史；10 级定位（章/段/句/行/切片/图谱）笔记与关联图谱 | `POST/GET /api/feedback`<br>`POST/GET /api/annotations` |
| **4** | **通用持久化工作流与低 Token AI 分析** | 独立 `workflows.db` WAL、崩溃自愈、`content_hash` 0-Token 缓存、`maxTotalTokens` 硬熔断、`dryRun` 预估、接入 `pfd71` AI 网关 Map-Reduce | `POST /api/workflows`（`ai_scoped_analysis` / `kb_sync` / `entity_census` / `domain_analysis` / `seeded_linkage`） |
| **5** | **定时调度与 4 模式增量扫描** | Cron/间隔/一次性定时任务（`Channel` 精准唤醒 + `Forbid` 防重入 + 退避重试）；连接器支持 `Manual`/`AutoWatch`/`Scheduled`/`Hybrid` 热切换 | `POST/GET /api/schedules`<br>`PUT /api/knowledge-bases/{kbId}/connectors/{cid}/scan-policy` |
| **6** | **零 Token 动态多维普查与时间轴** | **20 个内置探索预设**（支持多层级树分组）、自定义 `terms`/`customPattern`、多层级 `granularity`（`volume`/`chapter`/`chunk`/`paragraph`）、活跃曲线与同章共现 | `GET /api/knowledge-bases/{kbId}/documents/{docId}/census`<br>`GET /api/census-presets/tree` |
| **7** | **多领域文档智能画像（L0）** | 自动识别并分析小说文笔指纹（对话占比/句长/节奏/动作感官密度）、合同条款风险雷达、CSV Schema 画像、官方文档配置/错误码 | `GET /api/knowledge-bases/{kbId}/documents/{docId}/analyze` |
| **8** | **代码调用链与伏笔/跨文档联动** | 代码方法 `Callers`/`Callees`/影响文件；伏笔/概念生命周期分类（`UnresolvedEarly`/`ResolvedLate`/`LateEmerging`/`Continuous`）；跨文档对比与字典自进化 | `GET /api/knowledge-bases/{kbId}/code/callgraph`<br>`POST /api/knowledge-bases/{kbId}/documents/{docId}/foreshadow-check`<br>`POST /api/knowledge-bases/{kbId}/compare` |
| **9** | **统一动态字典与规则注册中心** | **10 大命名空间、25 条内置种子**（结构边界、Prompt 模板、项目标记、停用词、脱敏、后缀白名单等），双缓冲零锁快照、沙箱试跑、导入导出与秒级回滚 | `GET /api/rules`<br>`GET /api/rules/tree`<br>`POST /api/rules/test`<br>`PUT /api/rules/{ns}/{id}`<br>`POST /api/rules/{ns}/{id}/rollback` |
| **10** | **全链路追踪与前端工作台** | 搜索/入库/AI 分析全链路持久化（`search_traces.db`）与瀑布图对比；前端 AI 对话页内置「范围分析」「定时任务」「规则中心」三大抽屉 | `GET /api/performance/search-traces*`<br>前端 `#/chat` 顶栏三抽屉 |

---

## 二、高频场景使用示例（外部 Agent / 开发者速查）

### 1. 零 Token 快速摸底一本书或代码库
```bash
# 1) 查知识库综合元信息树 + 自动识别多项目与嵌套子项目（毫秒级）
GET /api/knowledge-bases/metadata-tree?kbId=<kbId>&maxDepth=3

# 2) 小说文笔/风格指纹 或 合同风险/CSV/官方文档画像（0 Token）
GET /api/knowledge-bases/<kbId>/documents/<docId>/analyze?profile=novel&maxChunks=300

# 3) 全书人物/物品/势力/剧情转折时间轴与共现（0 Token，支持 volume/chapter/chunk/paragraph）
GET /api/knowledge-bases/<kbId>/documents/<docId>/census?preset=character&granularity=chapter&binSize=500&topN=15
```

### 2. 低 Token 精准 AI 汇总（先 `dryRun` 预估，再执行并自动写 L2 笔记）
```json
POST /api/workflows
{
  "workflowType": "ai_scoped_analysis",
  "maxTotalTokens": 50000,
  "dryRun": false,
  "payload": {
    "goal": "按章总结核心剧情与主角行动",
    "knowledgeBaseId": "<kbId>",
    "documentIds": ["<docId>"],
    "startLine": 20780,
    "endLine": 21950,
    "maxUnits": 15,
    "useLlm": true,
    "saveToAnnotations": true
  }
}
```

### 3. 伏笔检测 + 动态字典自进化 + 跨文档对比
```json
POST /api/knowledge-bases/<kbId>/documents/<docId>/foreshadow-check
{
  "terms": "黄金圣龙,动力装甲,玫瑰,魔龙套装",
  "binSize": 500,
  "saveAsRule": true,
  "saveRuleId": "novel_foreshadow_set"
}
```

### 4. 运行时热扩展规则（零重启、防 ReDoS、支持回滚）
```bash
# 沙箱试跑（零落盘）
POST /api/rules/test

# 热添加项目标记（例如把 skill.md 识别为 Agent Skill 项目根）
PUT /api/rules/project.markers/manifest_skill
{ "displayName": "Agent Skill", "groupPath": "project/manifest", "ruleKind": "wordlist", "payload": "skill.md", "priority": 15, "enabled": true }

# 查看历史版本并秒级回滚
GET  /api/rules/prompt.templates/map_system/revisions
POST /api/rules/prompt.templates/map_system/rollback?revisionId=1
```

### 5. 一键通用自动化分析脚本
```bash
node --env-file=env/.env.prodfordev.71 \
  /data/lwt/works/csharp/web/ReferenceRAG/scripts/analyze-document-dimensions.mjs \
  --url http://127.0.0.1:5272/plugins/reference-rag \
  --kb <kbId> --doc <docId> --profile novel \
  --presets "character,item,faction" --bin-size 500 --top-n 8 --dry-run
```

---

## 三、前端交互入口
打开 ReferenceRAG 的 **AI 对话（Agent）** 页面（`#/chat`），顶栏右侧已集成三个快捷工作台抽屉：
- **范围分析**：可视化配置知识库/章节/行号/预算、`DryRun` 预估、实时进度条、AI 总结与「写入笔记」开关。
- **定时任务**：创建 Cron/间隔任务（`kb_sync` / `ai_scoped_analysis`）、立即执行、暂停/恢复与删除。
- **规则中心**：按 10 大命名空间浏览生效规则、沙箱试跑、导出 JSON 规则包与查看实时快照版本号。
